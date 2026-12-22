using System.IO;
using System.Windows.Threading;
using NetWorkers.Core;
using NetWorkers.Media;
using NetWorkers.Net;

namespace NetWorkers.Session;

/// <summary>Destekçi taraf: görüntüyü çözer, fare ve klavyeyi karşıya iletir. İzinleri yalnızca yansıtır; kararı destek alan verir.</summary>
public sealed class ViewerSession : RemoteSession
{
    private readonly object _gate = new();
    private SessionPermissions _permissions = new();
    private H264Decoder? _decoder;
    private volatile bool _shareClipboard = true;
    private long _bytes;
    private long _frames;

    public override bool IsHost => false;

    public override SessionPermissions CurrentPermissions
    {
        get
        {
            lock (_gate) return _permissions;
        }
    }

    public FrameExchange Exchange { get; } = new();

    public event Action<SessionPermissions>? PermissionsChanged;
    public event Action<MonitorListPacket>? MonitorsChanged;
    public event Action<string?, string?>? CaptureStateChanged;
    public event Action<int, int, bool>? CursorMoved;
    public event Action<CursorImage>? CursorChanged;

    /// <summary>Cihaz sahibi kendi girişini kullanıyor: kontrol duraklatıldı.</summary>
    public event Action<bool>? OwnerActiveChanged;

    /// <summary>Çözülen toplam kare (test ve istatistik).</summary>
    public long FramesDecoded => Interlocked.Read(ref _frames);

    /// <summary>Alınan toplam görüntü verisi.</summary>
    public long VideoBytes => Interlocked.Read(ref _bytes);

    public ViewerSession(Guid id, SessionPeer peer, SessionLanes lanes, string saveFolder) : base(id, peer, lanes, saveFolder)
    {
    }

    public override void Start(Dispatcher? uiDispatcher)
    {
        base.Start(uiDispatcher);
        Spawn("VideoRead", () =>
        {
            ReadLoop(Lanes.Video, OnVideoFrame);
            // Çözücü yalnızca bu iş parçacığında kullanılır; döngü bitince burada bırakılır.
            _decoder?.Dispose();
            _decoder = null;
            Exchange.Dispose();
        }, ThreadPriority.AboveNormal);
    }

    /// <summary>Destekçi panosunu paylaşmayı yerelde kapatabilir (destek alan izin verse bile).</summary>
    public bool ShareClipboard
    {
        get => _shareClipboard;
        set => _shareClipboard = value;
    }

    protected override bool CanSendClipboard() => _shareClipboard && base.CanSendClipboard();

    private void OnVideoFrame(ReadOnlySpan<byte> frame)
    {
        if (frame.Length < 7) return;
        var codec = frame[0];
        var width = Frame.ReadU16(frame[2..]);
        var height = Frame.ReadU16(frame[4..]);
        var data = frame[6..];
        Interlocked.Add(ref _bytes, frame.Length);
        if (width <= 0 || height <= 0) return;
        try
        {
            if (codec == Frame.CodecH264)
            {
                _decoder ??= H264Decoder.TryCreate();
                if (_decoder == null)
                {
                    CaptureStateChanged?.Invoke("Bu Windows sürümünde H.264 çözücü yok. Media Feature Pack'i kurun.", null);
                    return;
                }
                _decoder.Decode(data, width, height, Exchange);
            }
            else if (codec == Frame.CodecJpeg)
            {
                JpegDecoder.Decode(data.ToArray(), width, height, Exchange);
            }
            Interlocked.Increment(ref _frames);
        }
        catch (Exception ex) when (ex is SharpGen.Runtime.SharpGenException or ArgumentException or InvalidDataException or ObjectDisposedException)
        {
            if (!Closing) Log.Info("Kare çözülemedi: " + ex.Message);
        }
    }

    protected override void OnPacket(Packet packet)
    {
        switch (packet)
        {
            case PermissionsPacket p:
                lock (_gate) _permissions = p.Permissions;
                PermissionsChanged?.Invoke(p.Permissions);
                break;
            case MonitorListPacket monitors:
                MonitorsChanged?.Invoke(monitors);
                break;
            case OwnerActivityPacket owner:
                OwnerActiveChanged?.Invoke(owner.Active);
                break;
            case CaptureStatePacket state:
                CaptureStateChanged?.Invoke(state.Message, state.Encoder);
                break;
        }
    }

    protected override void OnBinaryControl(ReadOnlySpan<byte> frame)
    {
        switch (frame[0])
        {
            case Frame.CursorPos when frame.Length >= 10:
                CursorMoved?.Invoke(Frame.ReadI32(frame[1..]), Frame.ReadI32(frame[5..]), frame[9] != 0);
                break;
            case Frame.CursorShape when frame.Length >= 9:
                var hotX = Frame.ReadU16(frame[1..]);
                var hotY = Frame.ReadU16(frame[3..]);
                var width = Frame.ReadU16(frame[5..]);
                var height = Frame.ReadU16(frame[7..]);
                if (width > 256 || height > 256 || frame.Length != 9 + width * height * 4) return;
                CursorChanged?.Invoke(new CursorImage(hotX, hotY, width, height, frame[9..].ToArray()));
                break;
        }
    }

    // ------------------------------------------------------------------ Destekçinin girişi

    public void SelectMonitor(int index) => SendPacket(new SelectMonitor { Index = index });

    public void SetQuality(VideoQuality quality) => SendPacket(new SetQuality { Quality = quality });

    public void SendMouseMove(int x, int y)
    {
        if (Closing || !CurrentPermissions.Mouse) return;
        var frame = new byte[5];
        frame[0] = Frame.MouseMove;
        Frame.WriteU16(frame.AsSpan(1), x);
        Frame.WriteU16(frame.AsSpan(3), y);
        EnqueueMove(frame);
    }

    /// <summary>Kontrol duraklatılmışken konum: destek alanda yalnızca mavi imleç olarak görünür. Ağ yetişemezse ara konumlar atlanır.</summary>
    public void SendPointerHint(int x, int y, bool visible)
    {
        if (Closing || !CurrentPermissions.Mouse) return;
        var frame = new byte[6];
        frame[0] = Frame.PointerHint;
        Frame.WriteU16(frame.AsSpan(1), x);
        Frame.WriteU16(frame.AsSpan(3), y);
        frame[5] = visible ? (byte)1 : (byte)0;
        EnqueueMove(frame);
    }

    public void SendMouseButton(int button, bool down, int x, int y)
    {
        if (Closing || !CurrentPermissions.Mouse) return;
        var frame = new byte[7];
        frame[0] = Frame.MouseButton;
        frame[1] = (byte)button;
        frame[2] = down ? (byte)1 : (byte)0;
        Frame.WriteU16(frame.AsSpan(3), x);
        Frame.WriteU16(frame.AsSpan(5), y);
        EnqueueControl(frame);
    }

    public void SendWheel(int delta, bool horizontal)
    {
        if (Closing || !CurrentPermissions.Mouse) return;
        var frame = new byte[4];
        frame[0] = Frame.Wheel;
        Frame.WriteU16(frame.AsSpan(1), (ushort)(short)delta);
        frame[3] = horizontal ? (byte)1 : (byte)0;
        EnqueueControl(frame);
    }

    /// <summary>Karşıda Ctrl+Alt+Del ekranını açar.</summary>
    public void SendSecureAttention()
    {
        if (Closing || !CurrentPermissions.Keyboard || !CurrentPermissions.SecureDesktop) return;
        EnqueueControl([Frame.SecureAttention]);
    }

    public void SendKey(int scan, bool extended, int vk, bool up)
    {
        if (Closing || !CurrentPermissions.Keyboard) return;
        var frame = new byte[6];
        frame[0] = Frame.Key;
        Frame.WriteU16(frame.AsSpan(1), scan);
        frame[3] = (byte)((extended ? 1 : 0) | (up ? 2 : 0));
        Frame.WriteU16(frame.AsSpan(4), vk);
        EnqueueControl(frame);
    }
}
