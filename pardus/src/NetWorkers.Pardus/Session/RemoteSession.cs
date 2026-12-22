using NetWorkers.Core;
using NetWorkers.Media;
using NetWorkers.Net;
using NetWorkers.Services;

namespace NetWorkers.Session;

/// <summary>Oturumun dört şifreli akışı.</summary>
public sealed record SessionLanes(SecureChannel Control, SecureChannel Video, SecureChannel Audio, SecureChannel Bulk);

/// <summary>Karşı taraf bilgisi; el sıkışmada doğrulanan kimlikten gelir.</summary>
public sealed record SessionPeer(string Id, string Name, string? DeviceCode, string SessionCode)
{
    public string Label => DeviceCode is { } code ? $"{Name}{Net.PeerInfo.Tag(code)}" : Name;
}

/// <summary>
/// Destek oturumunun iki tarafta ortak kısmı: akışlar, okuma iş parçacıkları, kontrol kuyruğu, kalp atışı ve kapanış.
/// Her akış kendi iş parçacığında okunur: büyük bir dosya parçası fare olayını bekletmez.
/// </summary>
public abstract class RemoteSession : IDisposable
{
    private readonly object _controlGate = new();
    private readonly Queue<byte[]> _controlQueue = new();
    private readonly List<Thread> _threads = [];
    private byte[]? _pendingMove;
    private byte[]? _pendingCursor;
    private int _ended;
    private long _lastControlTick = Environment.TickCount64;
    private readonly ManualResetEventSlim _controlReadDone = new();

    protected readonly SessionLanes Lanes;
    protected volatile bool Closing;

    public Guid Id { get; }
    public SessionPeer Peer { get; }
    public abstract bool IsHost { get; }

    public FileTransferService Files { get; }
    public AudioLink Audio { get; }
    public ClipboardLink? Clipboard { get; private set; }

    /// <summary>Karşıdan sohbet mesajı geldi (ağ iş parçacığında).</summary>
    public event Action<string>? ChatReceived;

    public const int MaxChatLength = 4000;

    /// <summary>Sohbet mesajı gönderir.</summary>
    public void SendChat(string text)
    {
        if (Closing || string.IsNullOrWhiteSpace(text)) return;
        SendPacket(new ChatPacket { Text = text.Length > MaxChatLength ? text[..MaxChatLength] : text });
    }

    /// <summary>Oturum bitti: açıklama ve kapanışı karşı tarafın başlatıp başlatmadığı. Bir kez tetiklenir, ağ iş parçacığındadır.</summary>
    public event Action<string?, bool>? Ended;

    protected RemoteSession(Guid id, SessionPeer peer, SessionLanes lanes, string saveFolder)
    {
        Id = id;
        Peer = peer;
        Lanes = lanes;
        Files = new FileTransferService(IsHost, () => CurrentPermissions, m => lanes.Bulk.Send(m.Span), saveFolder);
        Audio = new AudioLink(CanSendAudio, CanReceiveAudio, m => lanes.Audio.Send(m.Span));
    }

    /// <summary>Destek alanın belirlediği güncel izinler.</summary>
    public abstract SessionPermissions CurrentPermissions { get; }

    private bool CanSendAudio() => IsHost ? CurrentPermissions.AudioFromHost : CurrentPermissions.AudioFromSupporter;
    private bool CanReceiveAudio() => IsHost ? CurrentPermissions.AudioFromSupporter : CurrentPermissions.AudioFromHost;

    /// <summary>Destekçi kendi panosunun paylaşımını kapatabilir.</summary>
    protected virtual bool CanSendClipboard() => IsHost ? CurrentPermissions.ClipboardFromHost : CurrentPermissions.ClipboardFromSupporter;
    private bool CanReceiveClipboard() => IsHost ? CurrentPermissions.ClipboardFromSupporter : CurrentPermissions.ClipboardFromHost;

    /// <summary>Arayüz iş parçacığı verilirse pano eşitlemesi de başlar.</summary>
    public virtual void Start(IUiDispatcher? uiDispatcher)
    {
        if (uiDispatcher != null)
            Clipboard = new ClipboardLink(uiDispatcher, CanSendClipboard, CanReceiveClipboard, Files.EnqueueFrame);
        Files.Start();
        Spawn("ControlRead", () =>
        {
            ReadLoop(Lanes.Control, OnControlFrame, isControl: true);
            _controlReadDone.Set();
        }, ThreadPriority.AboveNormal);
        // Fare ve klavye olayları başka iş yüzünden beklemesin; bu iş parçacıkları çoğu zaman uykudadır.
        Spawn("ControlSend", ControlSendLoop, ThreadPriority.AboveNormal);
        Spawn("AudioRead", () => ReadLoop(Lanes.Audio, f => Audio.OnFrame(f)));
        Spawn("BulkRead", () => ReadLoop(Lanes.Bulk, OnBulkFrame));
        Spawn("Heartbeat", HeartbeatLoop);
    }

    protected void Spawn(string name, ThreadStart body, ThreadPriority priority = ThreadPriority.Normal)
    {
        var thread = new Thread(body) { IsBackground = true, Name = name, Priority = priority };
        lock (_threads) _threads.Add(thread);
        thread.Start();
    }

    protected delegate void FrameHandler(ReadOnlySpan<byte> frame);

    /// <param name="isControl">
    /// Kontrol akışı kapanışta karşı taraf bağlantıyı kapatana kadar okunmaya devam eder; okunmamış veriyle kapanan soket
    /// sıfırlama (RST) gönderir ve "oturum bitti" mesajı karşıya ulaşmadan silinebilir.
    /// </param>
    protected void ReadLoop(SecureChannel channel, FrameHandler handler, bool isControl = false)
    {
        try
        {
            while (!Closing || isControl)
            {
                var frame = channel.Receive();
                if (frame is not { } segment) break;
                if (segment.Count > 0) handler(segment);
            }
        }
        catch (Exception ex) when (!Closing && ex is IOException or ObjectDisposedException or InvalidDataException or System.Security.Cryptography.CryptographicException)
        {
            Log.Info($"Akış kapandı: {ex.Message}");
        }
        catch (Exception ex) when (Closing && ex is IOException or ObjectDisposedException or System.Security.Cryptography.CryptographicException)
        {
            return;
        }
        catch (Exception ex)
        {
            Log.Error("Akış okunurken hata", ex);
        }
        if (Closing) return;
        // Karşı taraf kapatırken diğer akışlar kontrol akışından önce kopabilir; asıl kapanış nedeni oradan gelir.
        if (!isControl) Thread.Sleep(500);
        if (!Closing) Finish("Bağlantı kesildi.", byPeer: true, notify: false);
    }

    private void OnControlFrame(ReadOnlySpan<byte> frame)
    {
        if (Closing) return;
        Interlocked.Exchange(ref _lastControlTick, Environment.TickCount64);
        switch (frame[0])
        {
            case Frame.Heartbeat:
                return;
            case Frame.Json:
                Packet? packet = null;
                try
                {
                    packet = Frame.Decode(frame);
                }
                catch (System.Text.Json.JsonException ex)
                {
                    Log.Error("Paket çözülemedi", ex);
                }
                if (packet is SessionEnd end)
                {
                    Finish(end.Reason, byPeer: true, notify: false);
                    return;
                }
                if (packet is ChatPacket chat)
                {
                    var text = chat.Text.Trim();
                    if (text.Length > 0) ChatReceived?.Invoke(text.Length > MaxChatLength ? text[..MaxChatLength] : text);
                    return;
                }
                if (packet != null) OnPacket(packet);
                return;
            default:
                OnBinaryControl(frame);
                return;
        }
    }

    private void OnBulkFrame(ReadOnlySpan<byte> frame)
    {
        switch (frame[0])
        {
            case Frame.FileChunk:
                Files.OnChunk(frame);
                break;
            case Frame.Clipboard:
                Clipboard?.OnFrame(frame);
                break;
            case Frame.Json:
                Packet? packet = null;
                try
                {
                    packet = Frame.Decode(frame);
                }
                catch (System.Text.Json.JsonException ex)
                {
                    Log.Error("Paket çözülemedi", ex);
                }
                if (packet != null) Files.OnPacket(packet);
                break;
        }
    }

    protected abstract void OnPacket(Packet packet);
    protected abstract void OnBinaryControl(ReadOnlySpan<byte> frame);

    // ------------------------------------------------------------------ Kontrol kuyruğu

    protected void SendPacket(Packet packet) => EnqueueControl(Frame.Encode(packet));

    /// <summary>Sıralı kontrol çerçevesi. Bekleyen fare konumu önce gönderilir; tıklama doğru yerde olur.</summary>
    protected void EnqueueControl(byte[] frame)
    {
        lock (_controlGate)
        {
            if (_pendingMove != null)
            {
                _controlQueue.Enqueue(_pendingMove);
                _pendingMove = null;
            }
            _controlQueue.Enqueue(frame);
            Monitor.Pulse(_controlGate);
        }
    }

    /// <summary>Fare konumu: yalnızca en günceli önemlidir, ağ yetişemezse ara konumlar atlanır.</summary>
    protected void EnqueueMove(byte[] frame)
    {
        lock (_controlGate)
        {
            _pendingMove = frame;
            Monitor.Pulse(_controlGate);
        }
    }

    protected void EnqueueCursor(byte[] frame)
    {
        lock (_controlGate)
        {
            _pendingCursor = frame;
            Monitor.Pulse(_controlGate);
        }
    }

    private void ControlSendLoop()
    {
        try
        {
            while (!Closing)
            {
                byte[]? next;
                lock (_controlGate)
                {
                    while (_controlQueue.Count == 0 && _pendingMove == null && _pendingCursor == null && !Closing)
                        Monitor.Wait(_controlGate, 500);
                    if (_controlQueue.Count > 0)
                    {
                        next = _controlQueue.Dequeue();
                    }
                    else if (_pendingMove != null)
                    {
                        next = _pendingMove;
                        _pendingMove = null;
                    }
                    else
                    {
                        next = _pendingCursor;
                        _pendingCursor = null;
                    }
                }
                if (next != null) Lanes.Control.Send(next);
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            if (!Closing) Finish("Bağlantı kesildi.", byPeer: true, notify: false);
        }
    }

    private void HeartbeatLoop()
    {
        var beat = new[] { Frame.Heartbeat };
        while (!Closing)
        {
            Thread.Sleep(1000);
            if (Closing) return;
            EnqueueControl(beat);
            if (Environment.TickCount64 - Interlocked.Read(ref _lastControlTick) > 8000)
            {
                Finish("Bağlantı zaman aşımına uğradı.", byPeer: true, notify: false);
                return;
            }
        }
    }

    // ------------------------------------------------------------------ Kapanış

    /// <summary>Yerel ses kaynaklarını açar/kapatır. Ses aygıtları arayüz iş parçacığında (STA) açılmamalıdır.</summary>
    public void ApplyAudioSources(bool systemAudio, bool microphone)
    {
        Task.Run(() =>
        {
            Audio.SetSystemAudio(systemAudio);
            Audio.SetMicrophone(microphone);
        });
    }

    /// <summary>Oturumu bu taraftan sonlandırır; karşıya bildirilir.</summary>
    public void End(string? reason = null) => Finish(reason, byPeer: false, notify: true);

    private void Finish(string? reason, bool byPeer, bool notify)
    {
        if (Interlocked.Exchange(ref _ended, 1) != 0) return;
        Closing = true;
        if (notify)
        {
            try
            {
                // Kuyruğu beklemeden doğrudan gönderilir.
                Lanes.Control.Send(Frame.Encode(new SessionEnd { Reason = reason }));
                Lanes.Control.Socket.Shutdown(System.Net.Sockets.SocketShutdown.Send);
                // Karşı taraf mesajı alıp kapatana kadar kısa bir süre bekle.
                _controlReadDone.Wait(200);
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or System.Net.Sockets.SocketException)
            {
            }
        }
        lock (_controlGate) Monitor.PulseAll(_controlGate);
        Safely("Giriş bırakılamadı", OnClosing);
        Safely("Akışlar kapatılamadı", () =>
        {
            Lanes.Control.Dispose();
            Lanes.Video.Dispose();
            Lanes.Audio.Dispose();
            Lanes.Bulk.Dispose();
        });

        // Bağlantı artık kapalı: panel, çerçeve ve pencereler hemen kapansın. Ses aygıtı ve kodlayıcıların bırakılması saniyeler
        // sürebilir ve MTA iş parçacığında yapılmalıdır; hata alsa bile kapanışı engelleyemez.
        try
        {
            Ended?.Invoke(reason, byPeer);
        }
        finally
        {
            Task.Run(() =>
            {
                Safely("Dosya aktarımı kapatılamadı", Files.Dispose);
                Safely("Ses kapatılamadı", Audio.Dispose);
                if (Clipboard is { } clipboard) Safely("Pano kapatılamadı", clipboard.Dispose);
                Safely("Oturum kaynakları bırakılamadı", OnClosed);
            });
        }
    }

    private static void Safely(string what, Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            Log.Error(what, ex);
        }
    }

    /// <summary>Akışlar kapanmadan önce (giriş bırakma gibi).</summary>
    protected virtual void OnClosing()
    {
    }

    /// <summary>Akışlar kapandıktan sonra (kaynak bırakma).</summary>
    protected virtual void OnClosed()
    {
    }

    public void Dispose()
    {
        End();
        GC.SuppressFinalize(this);
    }
}
