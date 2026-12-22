using System.Collections.Concurrent;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using NetWorkers.Core;
using NetWorkers.Media;

namespace NetWorkers.Secure;

/// <summary>
/// Ekran ve giriş yardımcısına (SYSTEM, yalnızca onaylı oturum sürerken) bağlantı. Destekçiden gelen şifreli kontrol çerçeveleri olduğu
/// gibi yardımcıya iletilir; giriş olaylarını yardımcı uygular, kalan çerçeveler (sohbet, ekran seçimi…) çözülmüş olarak geri gelir.
/// </summary>
public sealed class HelperLink : IDisposable
{
    private readonly NamedPipeClientStream _pipe;
    private readonly BlockingCollection<byte[]> _frames = new(1024);
    private readonly object _writeGate = new();
    private readonly object _videoGate = new();
    private readonly AutoResetEvent _videoReady = new(false);
    private volatile bool _disposed;
    private Func<ArraySegment<byte>?>? _readRaw;
    private IntPtr _view;
    private long _viewSize;
    private (int Width, int Height) _frame;
    private bool _hasFrame;

    public DesktopState Desktop { get; private set; }
    public bool PanelInUse { get; private set; }
    /// <summary>Yardımcının uyguladığı Güvenli Masaüstü izni.</summary>
    public bool SecureAllowed { get; private set; } = true;

    public event Action<bool>? OwnerActiveChanged;
    public event Action<bool>? PanelInUseChanged;
    public event Action<bool>? PanelNeeded;
    public event Action<int, int, bool>? SupporterPointer;
    public event Action? DesktopChanged;
    /// <summary>Güvenli masaüstündeki imleç: sanal masaüstü konumu ve görünürlük.</summary>
    public event Action<int, int, bool>? CursorMoved;
    public event Action<CursorImage>? CursorChanged;
    /// <summary>Oturum yardımcı tarafında sonlandırıldı: Ctrl+Alt+K ya da güvenli masaüstündeki düğme.</summary>
    public event Action? StopRequested;
    public event Action<bool>? SecureAllowedChanged;

    private HelperLink(NamedPipeClientStream pipe) => _pipe = pipe;

    internal static HelperLink Connect(string pipeName)
    {
        var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Anonymous);
        try
        {
            pipe.Connect(5000);
        }
        catch
        {
            pipe.Dispose();
            throw;
        }
        return new HelperLink(pipe);
    }

    internal void Attach(Func<ArraySegment<byte>?> readRaw) => _readRaw = readRaw;

    /// <summary>Soketten okunan şifreli çerçeveleri yardımcıya taşır ve yardımcının mesajlarını okumaya başlar (olay abonelikleri hazır olunca).</summary>
    internal void Start()
    {
        var readRaw = _readRaw ?? throw new InvalidOperationException("Kanal bağlı değil");
        new Thread(ReadLoop) { IsBackground = true, Name = "HelperRead", Priority = ThreadPriority.AboveNormal }.Start();
        new Thread(() =>
        {
            try
            {
                while (!_disposed && readRaw() is { } raw) Send(HelperOp.Raw, raw);
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidDataException or InvalidOperationException)
            {
                Log.Info("Kontrol akışı kapandı: " + ex.Message);
            }
            Send(HelperOp.EndOfStream);
        }) { IsBackground = true, Name = "HelperPump", Priority = ThreadPriority.AboveNormal }.Start();
    }

    /// <summary>Çözülmüş bir sonraki çerçeve; bağlantı bittiyse null.</summary>
    internal ArraySegment<byte>? NextFrame()
    {
        try
        {
            return _frames.Take();
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    private void ReadLoop()
    {
        try
        {
            while (PipeWire.Read(_pipe) is { } message) Handle((HelperOp)message.Type, message.Payload);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidDataException or InvalidOperationException)
        {
            if (!_disposed) Log.Info("Yardımcı bağlantısı kapandı: " + ex.Message);
        }
        catch (Exception ex)
        {
            Log.Error("Yardımcı mesajı işlenemedi", ex);
        }
        _frames.CompleteAdding();
        _videoReady.Set();
    }

    private void Handle(HelperOp op, byte[] data)
    {
        switch (op)
        {
            case HelperOp.Plain:
                _frames.Add(data);
                break;
            case HelperOp.OwnerActive:
                OwnerActiveChanged?.Invoke(data[0] != 0);
                break;
            case HelperOp.PanelInUse:
                PanelInUse = data[0] != 0;
                PanelInUseChanged?.Invoke(PanelInUse);
                break;
            case HelperOp.PanelNeeded:
                PanelNeeded?.Invoke(data[0] != 0);
                if (data[0] != 0) Send(HelperOp.PanelReady);
                break;
            case HelperOp.Pointer:
                SupporterPointer?.Invoke(BitConverter.ToInt32(data, 0), BitConverter.ToInt32(data, 4), data[8] != 0);
                break;
            case HelperOp.Desktop:
                Desktop = (DesktopState)data[0];
                lock (_videoGate) _hasFrame = false;
                DesktopChanged?.Invoke();
                break;
            case HelperOp.Section:
                MapSection((IntPtr)BitConverter.ToInt64(data, 0), BitConverter.ToInt64(data, 8));
                break;
            case HelperOp.Frame:
                lock (_videoGate)
                {
                    _frame = (BitConverter.ToInt32(data, 0), BitConverter.ToInt32(data, 4));
                    _hasFrame = _view != IntPtr.Zero && (long)_frame.Width * _frame.Height * 4 <= _viewSize;
                }
                _videoReady.Set();
                break;
            case HelperOp.CursorPosition:
                CursorMoved?.Invoke(BitConverter.ToInt32(data, 0), BitConverter.ToInt32(data, 4), data[8] != 0);
                break;
            case HelperOp.CursorShape:
                CursorChanged?.Invoke(new CursorImage(BitConverter.ToInt32(data, 0), BitConverter.ToInt32(data, 4),
                    BitConverter.ToInt32(data, 8), BitConverter.ToInt32(data, 12), data[16..]));
                break;
            case HelperOp.EmergencyStop or HelperOp.EndClicked:
                Task.Run(() => StopRequested?.Invoke());
                break;
            case HelperOp.SecureState:
                SecureAllowed = data[0] != 0;
                SecureAllowedChanged?.Invoke(SecureAllowed);
                break;
        }
    }

    // ------------------------------------------------------------------ Güvenli masaüstünün görüntüsü

    private void MapSection(IntPtr handle, long size)
    {
        lock (_videoGate)
        {
            if (_view != IntPtr.Zero) UnmapViewOfFile(_view);
            _view = MapViewOfFile(handle, 0x0004 /* FILE_MAP_READ */, 0, 0, (nuint)size);
            _viewSize = _view == IntPtr.Zero ? 0 : size;
            _hasFrame = false;
            CloseHandle(handle);
        }
    }

    internal bool WaitFrame(int timeoutMs, out int width, out int height, out IntPtr data)
    {
        _videoReady.WaitOne(timeoutMs);
        lock (_videoGate)
        {
            (width, height) = _frame;
            data = _view;
            var has = _hasFrame && !_disposed;
            _hasFrame = false;
            return has;
        }
    }

    /// <summary>Okunan kare işlendi; yardımcı yenisini yazabilir. <paramref name="full"/>: ekran değişmese de yeni kare gönder.</summary>
    internal void FrameDone(bool full) => Send(HelperOp.FrameDone, [full ? (byte)1 : (byte)0]);

    // ------------------------------------------------------------------ Komutlar

    public void SetMonitor(MonitorInfo monitor)
    {
        var data = new byte[16];
        BitConverter.TryWriteBytes(data.AsSpan(0), monitor.X);
        BitConverter.TryWriteBytes(data.AsSpan(4), monitor.Y);
        BitConverter.TryWriteBytes(data.AsSpan(8), monitor.Width);
        BitConverter.TryWriteBytes(data.AsSpan(12), monitor.Height);
        Send(HelperOp.Monitor, data);
    }

    public void SetState(bool screen, bool keyboard, bool mouse, int handoverMs)
    {
        var data = new byte[7];
        data[0] = screen ? (byte)1 : (byte)0;
        data[1] = keyboard ? (byte)1 : (byte)0;
        data[2] = mouse ? (byte)1 : (byte)0;
        BitConverter.TryWriteBytes(data.AsSpan(3), handoverMs);
        Send(HelperOp.State, data);
    }

    public void SetSecure(bool allowed) => Send(allowed ? HelperOp.EnableSecure : HelperOp.DisableSecure);

    private void Send(HelperOp op, ReadOnlySpan<byte> payload = default)
    {
        try
        {
            lock (_writeGate)
            {
                if (!_disposed) PipeWire.Write(_pipe, (byte)op, payload);
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            // Yardımcı kapandı; okuma döngüsü oturumu bitirir.
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _pipe.Dispose();
        _videoReady.Set();
        lock (_videoGate)
        {
            // Görünüm bilerek bırakılmaz: kodlayıcı son kareyi hâlâ okuyor olabilir. ReleaseView akış durunca çağrılır.
            _hasFrame = false;
        }
    }

    /// <summary>Görüntü akışı durduktan sonra paylaşılan belleği bırakır.</summary>
    internal void ReleaseView()
    {
        lock (_videoGate)
        {
            if (_view != IntPtr.Zero) UnmapViewOfFile(_view);
            _view = IntPtr.Zero;
            _viewSize = 0;
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr MapViewOfFile(IntPtr mapping, uint access, uint high, uint low, nuint size);
    [DllImport("kernel32.dll")] private static extern bool UnmapViewOfFile(IntPtr view);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);
}

/// <summary>Güvenli masaüstünün yardımcıdan gelen görüntüsü.</summary>
internal sealed class HelperCapture : IScreenCapture
{
    private readonly HelperLink _link;
    private bool _holding;

    public int Width { get; }
    public int Height { get; }
    public IntPtr Data { get; private set; }
    public int Stride => Width * 4;
    public string Name => "Güvenli masaüstü";

    public HelperCapture(HelperLink link, MonitorInfo monitor)
    {
        _link = link;
        Width = monitor.Width;
        Height = monitor.Height;
        // Akış yeniden kurulduysa ekran değişmese de bir kare gerekir.
        link.FrameDone(full: true);
    }

    public CaptureResult Acquire(int timeoutMs)
    {
        if (_holding) _link.FrameDone(full: false);
        _holding = false;
        if (!_link.WaitFrame(Math.Max(timeoutMs, 1), out var width, out var height, out var data))
            return _link.Desktop == DesktopState.Secure ? CaptureResult.NoChange : CaptureResult.Lost;
        _holding = true;
        if (width != Width || height != Height) return CaptureResult.Lost;
        Data = data;
        return CaptureResult.NewFrame;
    }

    public void Dispose()
    {
        if (_holding) _link.FrameDone(full: false);
    }
}
