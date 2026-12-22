using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;
using NetWorkers.Core;
using NetWorkers.Net;
using NetWorkers.Secure;
using NetWorkers.Services;

namespace NetWorkers.Service;

/// <summary>
/// Hizmete tek bağlantı = destekçiyle tek kontrol akışı. Mühürlü akışın alma anahtarı buradan ya yalnızca yardımcıya gider
/// ya da uygulamaya bırakılır; bırakılan akış bir daha onay alamaz ve yardımcı başlatamaz.
/// </summary>
internal sealed class BrokerClient : IDisposable
{
    /// <summary>Yardımcı çalışmıyorken bu kadar süre mesaj gelmezse bağlantı kapatılır.</summary>
    private const int IdleTimeoutMs = 90_000;

    private readonly BrokerService _service;
    private readonly NamedPipeServerStream _pipe;
    private readonly uint _processId;
    private readonly string _userSid;
    private readonly object _writeGate = new();
    private readonly object _stateGate = new();
    private readonly CancellationTokenSource _closed = new();
    private readonly Timer _idle;

    private HandshakeState? _handshake;
    private bool _initiator;
    private string? _expectedPeer;
    private HandshakeResult? _peer;
    private FrameOpener? _opener;
    private bool _consented;
    private bool _busy;
    private CancellationTokenSource? _prompt;
    private SessionProcess? _helper;
    private bool _disposed;

    public uint Session { get; }

    private BrokerClient(BrokerService service, NamedPipeServerStream pipe, uint processId, uint session, string userSid)
    {
        _service = service;
        _pipe = pipe;
        _processId = processId;
        Session = session;
        _userSid = userSid;
        _idle = new Timer(_ => Dispose());
    }

    /// <summary>
    /// Yalnızca ekranın başındaki oturumda, o oturumun kullanıcısıyla çalışan kurulu NetWorkers kabul edilir. Bu bir güven sınırı değildir
    /// (aynı kullanıcının programı uygulamanın içine girebilir); asıl koruma mühürlü akış ve fiziksel onaydır.
    /// </summary>
    public static BrokerClient? TryCreate(BrokerService service, NamedPipeServerStream pipe)
    {
        if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var pid) || !GetNamedPipeClientSessionId(pipe.SafePipeHandle, out var session)) return null;
        if (session == 0 || session != BrokerService.ActiveSession) return null;
        using var process = OpenProcess(0x1000 /* QUERY_LIMITED_INFORMATION */, false, pid);
        if (process.IsInvalid) return null;
        var path = new StringBuilder(1024);
        var length = path.Capacity;
        if (!QueryFullProcessImageName(process, 0, path, ref length)
            || !string.Equals(path.ToString(), Path.Combine(AppContext.BaseDirectory, "NetWorkers.exe"), StringComparison.OrdinalIgnoreCase))
        {
            Log.Info("Kurulu NetWorkers olmayan bir program hizmete bağlanmaya çalıştı");
            return null;
        }
        if (!WTSQueryUserToken(session, out var sessionToken)) return null;
        using (sessionToken)
        {
            if (!OpenProcessToken(process, 0x0008 /* QUERY */, out var clientToken)) return null;
            using (clientToken)
            using (var owner = new WindowsIdentity(sessionToken.DangerousGetHandle()))
            using (var client = new WindowsIdentity(clientToken.DangerousGetHandle()))
                return owner.User is { } user && user == client.User ? new BrokerClient(service, pipe, pid, session, user.Value) : null;
        }
    }

    public void Start()
    {
        _idle.Change(IdleTimeoutMs, Timeout.Infinite);
        new Thread(Loop) { IsBackground = true, Name = "Client" }.Start();
    }

    private void Loop()
    {
        try
        {
            while (PipeWire.Read(_pipe) is { } message)
            {
                lock (_stateGate)
                    if (_helper == null && !_busy) _idle.Change(IdleTimeoutMs, Timeout.Infinite);
                try
                {
                    Handle((ServiceOp)message.Type, message.Payload);
                }
                catch (Exception ex) when (ex is Win32Exception or TimeoutException or HttpRequestException)
                {
                    // İşlem yapılamadı ama akış sağlam: uygulama bırakıp sınırlı yolla sürdürebilir.
                    Log.Error("İstek yapılamadı: " + (ServiceOp)message.Type, ex);
                    Reply(ServiceOp.Error, Encoding.UTF8.GetBytes(ex.Message));
                }
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidDataException or InvalidOperationException or CryptographicException
                                       or FormatException or System.Text.Json.JsonException or ArgumentException or OperationCanceledException)
        {
            Log.Info("Bağlantı kapatıldı: " + ex.Message);
            try
            {
                Reply(ServiceOp.Error, Encoding.UTF8.GetBytes(ex.Message));
            }
            catch (Exception inner) when (inner is IOException or ObjectDisposedException or InvalidOperationException)
            {
            }
        }
        catch (Exception ex)
        {
            Log.Error("Bağlantı hatası", ex);
        }
        Dispose();
    }

    private void Reply(ServiceOp op, ReadOnlySpan<byte> payload)
    {
        lock (_writeGate) PipeWire.Write(_pipe, (byte)op, payload);
    }

    private static Exception WrongState() => new InvalidOperationException("Beklenmeyen istek");

    private void Handle(ServiceOp op, byte[] payload)
    {
        lock (_stateGate)
        {
            if (op == ServiceOp.Cancel)
            {
                _prompt?.Cancel();
                return;
            }
            // Onay penceresi açıkken ya da güncelleme sürerken başka iş yapılmaz.
            if (_busy) throw WrongState();
        }
        switch (op)
        {
            case ServiceOp.Ping:
                Reply(ServiceOp.Pong, Encoding.UTF8.GetBytes(UpdateService.CurrentVersion.ToString(3)));
                break;
            case ServiceOp.StartHandshake when _handshake == null && _peer == null:
                using (var reader = PipeWire.Unpack(payload))
                {
                    _initiator = reader.ReadBoolean();
                    _handshake = new HandshakeState(reader.ReadByteArray(), reader.ReadString(), reader.ReadOptional(), _initiator);
                    _expectedPeer = reader.ReadOptional();
                }
                Reply(ServiceOp.Hello, _handshake.Hello);
                break;
            case ServiceOp.PeerHello when _handshake != null:
                Reply(ServiceOp.Sign, _handshake.AcceptPeer(payload, _expectedPeer));
                break;
            case ServiceOp.PeerSignature when _handshake != null:
                Complete(payload);
                break;
            case ServiceOp.Open when _opener != null && _helper == null:
                Reply(ServiceOp.Plain, payload.Length <= PipeWire.MaxSealedFrame ? _opener.Open(payload) : throw new InvalidDataException("Çerçeve çok büyük"));
                break;
            case ServiceOp.Release when _opener != null && _peer != null && _helper == null:
                var key = _peer.ReceiveKey;
                Reply(ServiceOp.Released, PipeWire.Pack(w =>
                {
                    w.WriteBytes(key);
                    w.Write(_opener.Counter);
                }));
                Forget();
                break;
            case ServiceOp.Consent when _opener != null && _peer != null && !_consented && _helper == null:
                Ask(payload is [1, ..]);
                break;
            case ServiceOp.UseConsent when _initiator && _opener != null && _peer != null && !_consented && _helper == null:
                _consented = _service.RedeemTicket(payload, _peer.PeerId);
                Reply(ServiceOp.ConsentResult, _consented ? [1] : []);
                break;
            case ServiceOp.StartHelper when _opener != null && _peer != null && _consented && _helper == null && payload.Length == 4:
                StartHelper(BitConverter.ToInt32(payload));
                break;
            case ServiceOp.Update when _handshake == null && _peer == null:
                Update();
                break;
            default:
                throw WrongState();
        }
    }

    private void Complete(byte[] signature)
    {
        _peer = _handshake!.Finish(signature);
        _handshake.Dispose();
        _handshake = null;
        _opener = new FrameOpener(_peer.ReceiveKey);
        // Alma anahtarı bilerek verilmez.
        Reply(ServiceOp.Ready, PipeWire.Pack(w =>
        {
            w.Write(_peer.PeerId);
            w.Write(_peer.PeerHello.Name ?? "");
            w.WriteOptional(_peer.PeerHello.Device);
            w.Write(_peer.SessionCode);
            w.WriteBytes(_peer.SendKey);
        }));
    }

    /// <summary>Anahtar uygulamaya verildi: bu akış artık onay ve yardımcı için kullanılamaz.</summary>
    private void Forget()
    {
        _opener?.Dispose();
        _opener = null;
        _consented = false;
    }

    // ------------------------------------------------------------------ Onay

    private void Ask(bool dark)
    {
        var peer = _peer!;
        var data = new PromptData(PromptData.Clean(peer.PeerHello.Name, 40, "Adsız cihaz"), PromptData.Clean(peer.PeerHello.Device, 24, ""),
            _initiator ? "" : peer.SessionCode, dark, _initiator ? PromptKind.RequestSupport : PromptKind.Incoming);
        var prompt = CancellationTokenSource.CreateLinkedTokenSource(_closed.Token);
        lock (_stateGate)
        {
            _busy = true;
            _prompt = prompt;
            _idle.Change(Timeout.Infinite, Timeout.Infinite);
        }
        // Ayrı iş parçacığında: pencere açıkken uygulama vazgeçebilmeli, bağlantının kopması da pencereyi kapatmalı.
        Task.Run(() =>
        {
            var approved = false;
            try
            {
                approved = _service.Ask(this, data, prompt.Token);
            }
            catch (Exception ex)
            {
                Log.Error("Onay penceresi açılamadı", ex);
            }
            byte[] answer = [1];
            lock (_stateGate)
            {
                _prompt = null;
                prompt.Dispose();
                if (_disposed) return;
                if (!approved)
                {
                    answer = [];
                }
                else if (_initiator)
                {
                    // "Destek iste": bu bağlantı yalnızca kimliği doğrulamak içindi; onay asıl oturumun bağlantısına biletle taşınır.
                    answer = _service.IssueTicket(peer.PeerId);
                }
                else
                {
                    _consented = true;
                }
                _busy = false;
                _idle.Change(IdleTimeoutMs, Timeout.Infinite);
            }
            try
            {
                Reply(ServiceOp.ConsentResult, answer);
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
            {
                Dispose();
            }
        });
    }

    // ------------------------------------------------------------------ Yardımcı

    private void StartHelper(int handoverMs)
    {
        if (!_service.TryActivate(this)) throw new TimeoutException("Başka bir oturum sürüyor");
        SessionProcess? helper = null;
        try
        {
            helper = SessionProcess.Start(Session, "--helper");
            var peer = _peer!;
            PipeWire.Write(helper.Input, Helper.Bootstrap, PipeWire.Pack(w =>
            {
                w.WriteBytes(peer.ReceiveKey);
                w.Write(_opener!.Counter);
                w.Write(_processId);
                w.Write(_userSid);
                w.Write(PromptData.Clean(peer.PeerHello.Name, 40, "Adsız cihaz"));
                w.Write(handoverMs);
            }));
            var started = helper;
            var ready = Task.Run(() => PipeWire.Read(started.Output));
            if (!ready.Wait(15_000) || ready.Result is not { Type: Helper.Ready } message) throw new TimeoutException("Yardımcı başlamadı");
            lock (_stateGate)
            {
                if (_disposed) throw new ObjectDisposedException(nameof(BrokerClient));
                _helper = helper;
                _opener?.Dispose();
                _opener = null;
                _idle.Change(Timeout.Infinite, Timeout.Infinite);
            }
            CryptographicOperations.ZeroMemory(peer.ReceiveKey);
            new Thread(() => WatchHelper(started)) { IsBackground = true, Name = "Helper" }.Start();
            Reply(ServiceOp.HelperReady, message.Payload);
        }
        catch (Exception ex) when (_helper == null)
        {
            helper?.Dispose();
            _service.Deactivate(this);
            if (ex is IOException or AggregateException) throw new TimeoutException("Yardımcı başlamadı", ex);
            throw;
        }
    }

    private void WatchHelper(SessionProcess helper)
    {
        try
        {
            while (PipeWire.Read(helper.Output) is { } message)
                if (message.Type == Helper.SecureAttention) SecureAttention.Send();
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidDataException)
        {
        }
        Dispose();
    }

    // ------------------------------------------------------------------ Güncelleme

    /// <summary>
    /// Resmi yayındaki yeni sürümü kurar. Uygulamadan adres, dosya ya da sürüm alınmaz; dosya yalnızca yöneticilerin yazabildiği klasöre
    /// iner ve özeti doğrulanır. Eski sürüme dönülemez.
    /// </summary>
    private void Update()
    {
        if (!_service.TryBeginUpdate()) throw new TimeoutException("Oturum sürerken güncellenemez.");
        lock (_stateGate)
        {
            _busy = true;
            _idle.Change(Timeout.Infinite, Timeout.Infinite);
        }
        Task.Run(async () =>
        {
            var launched = false;
            try
            {
                var (result, update) = await UpdateService.FetchAsync(_closed.Token);
                if (result != UpdateCheckResult.UpdateAvailable || update == null) throw new InvalidDataException("Yeni sürüm bulunamadı.");
                if (!UpdateService.IsTrusted(update, UpdateService.FeedOverride != null)) throw new InvalidDataException("Yayın doğrulanamadı.");

                var dir = AppPaths.InstallDir + ".update";
                if (Directory.Exists(dir)) Directory.Delete(dir, true);
                Directory.CreateDirectory(dir);
                var setup = await UpdateService.DownloadAsync(update, dir, new Progress(this), _closed.Token);
                using var process = Process.Start(new ProcessStartInfo(setup, ["--service-update", Session.ToString()])
                {
                    UseShellExecute = false,
                    WorkingDirectory = Environment.SystemDirectory,
                });
                launched = true;
                Reply(ServiceOp.UpdateProgress, new byte[16].Also(b => BitConverter.TryWriteBytes(b, -1L)));
                // Kurulum programı hizmeti durduracak; durdurmazsa bir süre sonra yeniden denenebilmeli.
                await Task.Delay(TimeSpan.FromMinutes(3));
            }
            catch (Exception ex)
            {
                if (!launched) Log.Error("Güncelleme yapılamadı", ex);
                if (!launched && !_disposed)
                    try
                    {
                        Reply(ServiceOp.Error, Encoding.UTF8.GetBytes(ex is HttpRequestException or OperationCanceledException ? "Yayına ulaşılamadı." : ex.Message));
                    }
                    catch (Exception inner) when (inner is IOException or ObjectDisposedException or InvalidOperationException)
                    {
                    }
            }
            _service.EndUpdate();
            Dispose();
        });
    }

    private sealed class Progress(BrokerClient client) : IProgress<(long Received, long Total)>
    {
        private long _next;

        public void Report((long Received, long Total) value)
        {
            if (Environment.TickCount64 < _next && value.Received < value.Total) return;
            _next = Environment.TickCount64 + 100;
            var data = new byte[16];
            BitConverter.TryWriteBytes(data, value.Received);
            BitConverter.TryWriteBytes(data.AsSpan(8), value.Total);
            client.Reply(ServiceOp.UpdateProgress, data);
        }
    }

    public void Dispose()
    {
        SessionProcess? helper;
        lock (_stateGate)
        {
            if (_disposed) return;
            _disposed = true;
            helper = _helper;
        }
        _closed.Cancel();
        _idle.Dispose();
        helper?.Dispose();
        _pipe.Dispose();
        _handshake?.Dispose();
        _service.Remove(this);
    }

    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint processId);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetNamedPipeClientSessionId(SafePipeHandle pipe, out uint sessionId);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, uint processId);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool QueryFullProcessImageName(SafeProcessHandle process, uint flags, StringBuilder path, ref int size);
    [DllImport("wtsapi32.dll", SetLastError = true)] private static extern bool WTSQueryUserToken(uint session, out SafeAccessTokenHandle token);
    [DllImport("advapi32.dll", SetLastError = true)] private static extern bool OpenProcessToken(SafeProcessHandle process, uint access, out SafeAccessTokenHandle token);
}

internal static class Extensions
{
    public static T Also<T>(this T value, Action<T> action)
    {
        action(value);
        return value;
    }
}
