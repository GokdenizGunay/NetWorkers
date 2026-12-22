using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Windows.Threading;
using NetWorkers.Core;
using NetWorkers.Net;
using NetWorkers.Secure;

namespace NetWorkers.Session;

public enum RequestStatus
{
    Accepted,
    Declined,
    Cancelled,
    Unreachable,
}

public sealed record RequestOutcome(RequestStatus Status, string? Message = null);

/// <summary>Bu cihaza gelen ve yanıt bekleyen istek. Yanıt arayüzden verilir; hiçbir istek kendiliğinden kabul edilmez.</summary>
public sealed class IncomingRequest
{
    private readonly TaskCompletionSource<bool> _answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource _gone = new();

    public required SessionKind Kind { get; init; }
    public required SessionPeer Peer { get; init; }

    /// <summary>İstek için ayrılan süre; dolunca reddedilmiş sayılır.</summary>
    public TimeSpan Timeout { get; } = TimeSpan.FromSeconds(30);

    /// <summary>Onayı NetWorkers hizmetinin penceresi alıyor; uygulama ayrıca sormaz.</summary>
    public bool AskedByService { get; init; }

    /// <summary>Bu cihaz kabul ederse destek alan mı olacak (ekranı paylaşılacak).</summary>
    public bool WillShareMyScreen => Kind == SessionKind.RequestControl;

    /// <summary>İsteyen vazgeçti ya da süre doldu; arayüz kapanmalı.</summary>
    public CancellationToken Withdrawn => _gone.Token;

    internal Task<bool> Answer => _answer.Task;

    public void Accept() => _answer.TrySetResult(true);
    public void Decline() => _answer.TrySetResult(false);

    internal void Withdraw()
    {
        _answer.TrySetResult(false);
        try
        {
            _gone.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }
}

/// <summary>
/// Bağlantıları kabul eder, destek isteklerini yürütür ve oturumu kurar. Aynı anda tek oturum olur. İstek, karşı tarafın
/// kimliği kriptografik olarak doğrulandıktan sonra kullanıcıya gösterilir.
/// </summary>
public sealed class SessionManager : IDisposable
{
    public const int PreferredPort = 45465;
    private static readonly TimeSpan LaneTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan DeclineCooldown = TimeSpan.FromSeconds(3);

    private readonly Identity _identity;
    private readonly Func<string> _getName;
    private readonly Func<SupportRole> _getRole;
    private readonly Func<VideoQuality> _getQuality;
    private readonly Dispatcher? _dispatcher;
    private readonly string _saveFolder;
    private readonly bool _installGuard;
    private readonly Func<SecureBroker?>? _broker;
    private readonly Func<bool> _isDark;
    private readonly CancellationTokenSource _cts = new();
    private readonly ConcurrentDictionary<Guid, PendingLanes> _pending = new();
    private readonly ConcurrentDictionary<string, long> _declinedAt = new();
    private readonly object _gate = new();
    private TcpListener? _listener;
    private RemoteSession? _active;
    private bool _requestOpen;

    public int Port { get; private set; }

    /// <summary>Gelen istek (ağ iş parçacığında); arayüz Accept/Decline ile yanıtlar.</summary>
    public event Action<IncomingRequest>? IncomingRequested;

    /// <summary>Oturum kuruldu ve başlatılmak üzere (ağ iş parçacığında).</summary>
    public event Action<RemoteSession>? SessionStarted;

    /// <summary>Oturum bitti (ağ iş parçacığında).</summary>
    public event Action<RemoteSession, string?, bool>? SessionEnded;

    public RemoteSession? Active
    {
        get
        {
            lock (_gate) return _active;
        }
    }

    public SessionManager(Identity identity, Func<string> getName, Func<SupportRole> getRole, Func<VideoQuality> getQuality,
        Dispatcher? dispatcher, string saveFolder, bool installGuard = true, Func<SecureBroker?>? broker = null, Func<bool>? isDark = null)
    {
        _broker = broker;
        _isDark = isDark ?? (() => true);
        _identity = identity;
        _getName = getName;
        _getRole = getRole;
        _getQuality = getQuality;
        _dispatcher = dispatcher;
        _saveFolder = saveFolder;
        _installGuard = installGuard;
    }

    public void Start()
    {
        try
        {
            _listener = new TcpListener(IPAddress.Any, PreferredPort);
            _listener.Start();
        }
        catch (SocketException)
        {
            // Port meşgul (ör. aynı makinede ikinci örnek): rastgele bir port kullan.
            _listener = new TcpListener(IPAddress.Any, 0);
            _listener.Start();
        }
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        Log.Info($"TCP dinleniyor: {Port}");
        _ = AcceptLoopAsync(_listener, _cts.Token);
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(ct);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException ex)
            {
                Log.Info("Accept hatası: " + ex.Message);
                await Task.Delay(300, CancellationToken.None);
                continue;
            }
            _ = Task.Run(() => HandleIncomingAsync(client, ct), CancellationToken.None);
        }
    }

    private static void Configure(TcpClient client)
    {
        client.NoDelay = true;
        client.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
    }

    // ------------------------------------------------------------------ Gelen bağlantı

    private async Task HandleIncomingAsync(TcpClient client, CancellationToken ct)
    {
        SecureChannel? channel = null;
        try
        {
            Configure(client);
            channel = await SecureChannel.EstablishAsync(client, _identity, _getName(), false, null, ct, _broker?.Invoke());
            client.ReceiveTimeout = (int)LaneTimeout.TotalMilliseconds;
            var open = ReadPacket(channel) as LaneOpen ?? throw new InvalidDataException("Akış tanıtımı bekleniyordu");
            if (open.Lane != Lane.Control) channel.ReleaseFromBroker();
            if (open.Lane == Lane.Control)
            {
                var request = ReadPacket(channel) as SessionRequest ?? throw new InvalidDataException("İstek bekleniyordu");
                client.ReceiveTimeout = 0;
                // Destekçi biz olacaksak yetkili hiçbir şey yapılmaz; anahtar uygulamada durabilir.
                if (request.Kind != SessionKind.RequestControl) channel.ReleaseFromBroker();
                await HandleRequestAsync(channel, open.SessionId, request, ct);
            }
            else
            {
                client.ReceiveTimeout = 0;
                if (!_pending.TryGetValue(open.SessionId, out var pending) || !pending.TryAttach(open.Lane, channel))
                    throw new InvalidDataException("Bilinmeyen oturum akışı");
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or CryptographicException or OperationCanceledException
                                       or SocketException or System.Text.Json.JsonException or FormatException or ObjectDisposedException)
        {
            Log.Info("Gelen bağlantı kapatıldı: " + ex.Message);
            if (channel != null) channel.Dispose();
            else client.Dispose();
        }
    }

    private static Packet? ReadPacket(SecureChannel channel)
    {
        var frame = channel.Receive() ?? throw new IOException("Bağlantı kapandı");
        if (frame.Count == 0 || frame[0] != Frame.Json) throw new InvalidDataException("Beklenmeyen çerçeve");
        return Frame.Decode(frame);
    }

    private async Task HandleRequestAsync(SecureChannel channel, Guid sessionId, SessionRequest request, CancellationToken ct)
    {
        var peer = new SessionPeer(channel.PeerId, channel.PeerHello.Name, channel.PeerHello.Device, channel.SessionCode);

        // Cihaz durumu istekte de denetlenir: arayüzü atlayan bir istemci "Sadece destekçi" cihazın ekranını isteyemez.
        var refuse = RoleRules.WhyNot(request.Kind, request.Role, _getRole()) != null
            ? "Cihazın durumu bu isteğe uygun değil."
            : null;
        lock (_gate)
        {
            if (refuse == null && (_active != null || _requestOpen)) refuse = "Cihaz şu anda başka bir oturumda.";
            if (refuse == null && _declinedAt.TryGetValue(peer.Id, out var last) && Environment.TickCount64 - last < DeclineCooldown.TotalMilliseconds)
                refuse = "İstek reddedildi.";
            if (refuse == null) _requestOpen = true;
        }
        if (refuse != null)
        {
            channel.Send(Frame.Encode(new SessionResponse { Accepted = false, Reason = refuse }));
            channel.Dispose();
            return;
        }

        var incoming = new IncomingRequest { Kind = request.Kind, Peer = peer, AskedByService = channel.IsBrokered };
        PendingLanes? lanes = null;
        try
        {
            using var watch = new CancellationTokenSource();
            _ = WatchRequesterAsync(channel, incoming, watch.Token);
            var answered = incoming.Answer;
            IncomingRequested?.Invoke(incoming);
            if (channel.Broker is { } broker && !answered.IsCompleted) _ = AskServiceAsync(broker, incoming);

            var finished = await Task.WhenAny(answered, Task.Delay(incoming.Timeout, ct));
            var accepted = finished == answered && answered.Result;
            watch.Cancel();
            if (finished != answered) incoming.Withdraw();

            if (!accepted)
            {
                _declinedAt[peer.Id] = Environment.TickCount64;
                channel.Send(Frame.Encode(new SessionResponse { Accepted = false, Reason = finished == answered ? "İstek reddedildi." : "İstek yanıtlanmadı." }));
                channel.Dispose();
                return;
            }

            lanes = new PendingLanes(peer.Id);
            _pending[sessionId] = lanes;
            channel.Send(Frame.Encode(new SessionResponse { Accepted = true }));
            var (video, audio, bulk) = await lanes.WaitAsync(LaneTimeout, ct);
            Launch(sessionId, peer, request.Kind, initiator: false, new SessionLanes(channel, video, audio, bulk));
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or OperationCanceledException or ObjectDisposedException)
        {
            Log.Info("İstek tamamlanamadı: " + ex.Message);
            incoming.Withdraw();
            channel.Dispose();
            lanes?.Dispose();
        }
        finally
        {
            _pending.TryRemove(sessionId, out _);
            lock (_gate) _requestOpen = false;
        }
    }

    private async Task AskServiceAsync(SecureBroker broker, IncomingRequest incoming)
    {
        try
        {
            if (await broker.RequestConsentAsync(_isDark(), incoming.Withdrawn) != null) incoming.Accept();
            else incoming.Decline();
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidDataException or InvalidOperationException)
        {
            Log.Error("Onay alınamadı", ex);
            incoming.Decline();
        }
    }

    /// <summary>
    /// "Destek iste": ekranı paylaşacak olan bu cihazdır, onayı istek gönderilmeden alınır. Karşı cihazın kimliği hizmette doğrulanır;
    /// bilet yalnızca o kimlikle kurulacak bağlantıda geçerlidir.
    /// </summary>
    private async Task<byte[]?> ConsentForSupportAsync(IPEndPoint endpoint, string peerId, SecureBroker broker, CancellationToken ct)
    {
        using var client = new TcpClient(AddressFamily.InterNetwork);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct, _cts.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            await client.ConnectAsync(endpoint, timeout.Token);
        }
        catch
        {
            broker.Dispose();
            throw;
        }
        using var channel = await SecureChannel.EstablishAsync(client, _identity, _getName(), true, peerId, _cts.Token, broker);
        client.Client.Shutdown(SocketShutdown.Both);
        return await broker.RequestConsentAsync(_isDark(), ct);
    }

    /// <summary>Yanıt beklenirken isteyen vazgeçerse (bağlantıyı kapatırsa) istek penceresi kapanır.</summary>
    private static async Task WatchRequesterAsync(SecureChannel channel, IncomingRequest incoming, CancellationToken stop)
    {
        try
        {
            while (!stop.IsCancellationRequested)
            {
                await Task.Delay(200, stop);
                if (channel.Socket.Poll(0, SelectMode.SelectRead) || !channel.Socket.Connected)
                {
                    incoming.Withdraw();
                    return;
                }
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
        {
        }
    }

    // ------------------------------------------------------------------ Giden istek

    /// <summary>İstek gönderir, yanıtı bekler ve kabul edilirse oturumu kurar.</summary>
    public async Task<RequestOutcome> RequestAsync(string peerId, IPAddress address, int port, SessionKind kind, CancellationToken ct)
    {
        lock (_gate)
        {
            if (_active != null) return new RequestOutcome(RequestStatus.Declined, "Zaten bir oturumdasınız.");
        }

        var endpoint = new IPEndPoint(address, port);
        var sessionId = Guid.NewGuid();
        SecureChannel? control = null;
        await using var cancelled = ct.Register(() => control?.Dispose());
        try
        {
            var broker = kind == SessionKind.RequestSupport ? _broker?.Invoke() : null;
            if (broker != null)
            {
                var ticket = await ConsentForSupportAsync(endpoint, peerId, broker, ct);
                if (ticket == null) return new RequestOutcome(RequestStatus.Cancelled);
                broker = _broker!() ?? throw new IOException("NetWorkers hizmetine ulaşılamadı");
                control = await OpenLaneAsync(endpoint, peerId, sessionId, Lane.Control, ct, broker);
                broker.UseConsent(ticket);
            }
            else
            {
                control = await OpenLaneAsync(endpoint, peerId, sessionId, Lane.Control, ct);
            }
            control.Send(Frame.Encode(new SessionRequest { Kind = kind, Role = _getRole() }));

            // Karşı cihaz kapanır ya da ağdan düşerse sonsuza dek beklenmesin (kullanıcı süresi 30 sn).
            control.Socket.ReceiveTimeout = 45_000;
            var channel = control;
            var response = await Task.Run(() => ReadPacket(channel), CancellationToken.None) as SessionResponse
                           ?? throw new InvalidDataException("Yanıt bekleniyordu");
            control.Socket.ReceiveTimeout = 0;
            if (!response.Accepted)
            {
                control.Dispose();
                return new RequestOutcome(RequestStatus.Declined, response.Reason ?? "İstek reddedildi.");
            }

            var video = await OpenLaneAsync(endpoint, peerId, sessionId, Lane.Video, ct);
            var audio = await OpenLaneAsync(endpoint, peerId, sessionId, Lane.Audio, ct);
            var bulk = await OpenLaneAsync(endpoint, peerId, sessionId, Lane.Bulk, ct);
            var peer = new SessionPeer(control.PeerId, control.PeerHello.Name, control.PeerHello.Device, control.SessionCode);
            Launch(sessionId, peer, kind, initiator: true, new SessionLanes(control, video, audio, bulk));
            return new RequestOutcome(RequestStatus.Accepted);
        }
        catch (Exception ex) when (ct.IsCancellationRequested && ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
        {
            control?.Dispose();
            return new RequestOutcome(RequestStatus.Cancelled);
        }
        catch (Exception ex) when (ex is IOException or SocketException or InvalidDataException or CryptographicException or OperationCanceledException
                                       or System.Text.Json.JsonException or FormatException or ObjectDisposedException)
        {
            Log.Info("İstek gönderilemedi: " + ex.Message);
            control?.Dispose();
            return new RequestOutcome(RequestStatus.Unreachable, "Cihaza ulaşılamadı. Güvenlik duvarı bağlantıyı engelliyor olabilir.");
        }
    }

    private async Task<SecureChannel> OpenLaneAsync(IPEndPoint endpoint, string peerId, Guid sessionId, Lane lane, CancellationToken ct, SecureBroker? broker = null)
    {
        var client = new TcpClient(AddressFamily.InterNetwork);
        try
        {
            Configure(client);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct, _cts.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            await client.ConnectAsync(endpoint, timeout.Token);
            var channel = await SecureChannel.EstablishAsync(client, _identity, _getName(), true, peerId, _cts.Token, broker);
            channel.Send(Frame.Encode(new LaneOpen { SessionId = sessionId, Lane = lane }));
            return channel;
        }
        catch
        {
            client.Dispose();
            broker?.Dispose();
            throw;
        }
    }

    // ------------------------------------------------------------------ Oturum

    private void Launch(Guid id, SessionPeer peer, SessionKind kind, bool initiator, SessionLanes lanes)
    {
        // "Destek iste"yi başlatan ve "Kontrol iste"yi kabul eden ekranını paylaşır.
        var isHost = kind == SessionKind.RequestSupport ? initiator : !initiator;

        // Görüntü akışı için küçük tampon: ağ yavaşlarsa kuyruk yerine kare atlanır.
        try
        {
            lanes.Video.Socket.SendBufferSize = 256 * 1024;
        }
        catch (SocketException)
        {
        }

        HelperLink? helper = null;
        if (isHost && lanes.Control.IsBrokered)
        {
            try
            {
                helper = lanes.Control.StartHelper(Input.LocalInputArbiter.DefaultHoldMs);
            }
            catch (Exception ex) when (ex is IOException or TimeoutException or InvalidDataException or UnauthorizedAccessException)
            {
                Log.Error("Yardımcı başlatılamadı; oturum güvenli masaüstü olmadan sürüyor", ex);
                lanes.Control.ReleaseFromBroker();
            }
        }

        RemoteSession session = isHost
            ? new HostSession(id, peer, lanes, _saveFolder, new SessionPermissions(), _getQuality(), _installGuard, helper)
            : new ViewerSession(id, peer, lanes, _saveFolder);

        lock (_gate)
        {
            if (_active != null)
            {
                session.End("Cihaz şu anda başka bir oturumda.");
                return;
            }
            _active = session;
        }
        session.Ended += (reason, byPeer) =>
        {
            lock (_gate)
            {
                if (_active == session) _active = null;
            }
            SessionEnded?.Invoke(session, reason, byPeer);
        };
        try
        {
            // Olayı önce yayımla: arayüz abonelikleri ilk paketlerden önce hazır olsun.
            SessionStarted?.Invoke(session);
            session.Start(_dispatcher);
        }
        catch (Exception ex)
        {
            // Çerçeve ya da panel kurulamadıysa oturum sürdürülmez: destek alan görmeden ekran paylaşılamaz.
            Log.Error("Oturum başlatılamadı", ex);
            session.End("Oturum başlatılamadı.");
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        try
        {
            _listener?.Stop();
        }
        catch (SocketException)
        {
        }
        Active?.End();
    }

    /// <summary>İstek kabul edildikten sonra açılmasını beklenen akışlar.</summary>
    private sealed class PendingLanes(string peerId) : IDisposable
    {
        private readonly TaskCompletionSource<SecureChannel> _video = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<SecureChannel> _audio = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<SecureChannel> _bulk = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Akış yalnızca isteği yapan kimlikten kabul edilir.</summary>
        public bool TryAttach(Lane lane, SecureChannel channel)
        {
            if (channel.PeerId != peerId) return false;
            return lane switch
            {
                Lane.Video => _video.TrySetResult(channel),
                Lane.Audio => _audio.TrySetResult(channel),
                Lane.Bulk => _bulk.TrySetResult(channel),
                _ => false,
            };
        }

        public async Task<(SecureChannel Video, SecureChannel Audio, SecureChannel Bulk)> WaitAsync(TimeSpan timeout, CancellationToken ct)
        {
            var all = Task.WhenAll(_video.Task, _audio.Task, _bulk.Task);
            if (await Task.WhenAny(all, Task.Delay(timeout, ct)) != all) throw new TimeoutException("Oturum akışları açılmadı");
            return (_video.Task.Result, _audio.Task.Result, _bulk.Task.Result);
        }

        public void Dispose()
        {
            foreach (var task in new[] { _video.Task, _audio.Task, _bulk.Task })
                if (task.IsCompletedSuccessfully) task.Result.Dispose();
        }
    }
}
