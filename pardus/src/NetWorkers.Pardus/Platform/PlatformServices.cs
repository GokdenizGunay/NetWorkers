using NetWorkers.Core;
using NetWorkers.Media;
using NetWorkers.Platform.X11;

namespace NetWorkers.Platform;

public enum CaptureResult
{
    NewFrame,
    Timeout,
    Lost,
}

/// <summary>Bir ekranın BGRA görüntüsünü yakalar. <see cref="Acquire"/> yalnızca görüntü değiştiyse <see cref="CaptureResult.NewFrame"/> döner.</summary>
public interface IScreenCapture : IDisposable
{
    string Name { get; }
    int Width { get; }
    int Height { get; }
    IntPtr Data { get; }
    int Stride { get; }
    CaptureResult Acquire(int timeoutMs);
}

/// <summary>Destekçinin girişini bu masaüstüne uygular. Basılı kalan tuş/düğmeler izlenir, bırakılabilir.</summary>
public interface IInputInjector : IDisposable
{
    void SetMonitor(MonitorInfo monitor);
    /// <summary>Ekran içi piksel konumuna taşır.</summary>
    void MoveTo(int x, int y);
    /// <summary>0: sol, 1: sağ, 2: orta, 3: X1, 4: X2.</summary>
    void Button(int button, bool down);
    /// <summary>120 = bir çentik (Windows birimi).</summary>
    void Wheel(int delta, bool horizontal);
    /// <summary>Windows tarama kodu (set 1) ve sanal tuş kodu.</summary>
    void Key(int scan, bool extended, int vk, bool up);
    void ReleaseAll();
}

public interface ICursorSource : IDisposable
{
    /// <summary>Masaüstüne göre imleç konumu; <paramref name="shape"/> yalnızca şekil değiştiğinde dolu döner.</summary>
    bool Poll(out int x, out int y, out bool visible, out CursorImage? shape);
}

/// <summary>
/// Destek alan tarafın fiziksel giriş izleyicisi: cihaz sahibinin klavye/faresini (destekçinin enjekte ettiği olaylardan ayırarak)
/// izler ve fiziksel Ctrl+Alt+K'yı yakalar. Hiçbir girişi engellemez.
/// </summary>
public interface IHostInputGuard : IDisposable
{
    event Action? EmergencyStop;
    event Action? LocalInput;
    void Start();
}

/// <summary>
/// Platforma özgü parçaların fabrikası. Pardus'ta X11 (XShm, XTest, XInput2, XFixes, XRandR) kullanılır. Linux dışında
/// (geliştirme ve birlikte çalışma testleri) yapay bir ekran ve olayları yalnızca kaydeden bir enjektör kullanılır.
/// </summary>
public static class PlatformServices
{
    public static bool IsX11 => OperatingSystem.IsLinux() && !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY"));

    /// <summary>Wayland oturumu: ekran paylaşımı XWayland üzerinden yalnızca X uygulamalarını görür.</summary>
    public static bool IsWayland =>
        OperatingSystem.IsLinux() &&
        (string.Equals(Environment.GetEnvironmentVariable("XDG_SESSION_TYPE"), "wayland", StringComparison.OrdinalIgnoreCase)
         || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")));

    /// <summary>Testler için: Linux'ta da yapay parçaları zorlar.</summary>
    public static bool ForceSynthetic { get; set; } = Environment.GetEnvironmentVariable("NW_SYNTHETIC") == "1";

    private static bool UseX11 => IsX11 && !ForceSynthetic;

    public static List<MonitorInfo> ListMonitors()
    {
        if (UseX11)
        {
            try
            {
                var list = X11Monitors.List();
                if (list.Count > 0) return list;
            }
            catch (Exception ex)
            {
                Log.Error("Ekranlar listelenemedi", ex);
            }
        }
        return [new MonitorInfo(0, 0, 0, SyntheticCapture.DefaultWidth, SyntheticCapture.DefaultHeight, true)];
    }

    public static IScreenCapture CreateCapture(MonitorInfo monitor) =>
        UseX11 ? new X11Capture(monitor) : new SyntheticCapture(monitor);

    public static IInputInjector CreateInjector()
    {
        if (UseX11)
        {
            try
            {
                return new XTestInjector();
            }
            catch (Exception ex)
            {
                Log.Error("XTest açılamadı; destekçinin girişi uygulanamayacak", ex);
            }
        }
        return new RecordingInjector();
    }

    public static ICursorSource? CreateCursorSource()
    {
        if (!UseX11) return null;
        try
        {
            return new X11CursorSource();
        }
        catch (Exception ex)
        {
            Log.Info("İmleç izlenemiyor: " + ex.Message);
            return null;
        }
    }

    public static IHostInputGuard? CreateGuard()
    {
        if (!UseX11) return null;
        try
        {
            return new X11InputGuard();
        }
        catch (Exception ex)
        {
            Log.Error("Giriş izleyicisi (XInput2) başlatılamadı", ex);
            return null;
        }
    }
}

/// <summary>X11 olmadan (testler): olayları uygulamaz, yalnızca kaydeder.</summary>
public sealed class RecordingInjector : IInputInjector
{
    private readonly object _gate = new();
    private readonly List<string> _events = [];

    public IReadOnlyList<string> Events
    {
        get
        {
            lock (_gate) return [.. _events];
        }
    }

    private void Add(string e)
    {
        lock (_gate)
        {
            _events.Add(e);
            if (_events.Count > 10_000) _events.RemoveAt(0);
        }
    }

    public void SetMonitor(MonitorInfo monitor) => Add($"monitor {monitor.Index}");
    public void MoveTo(int x, int y) => Add($"move {x},{y}");
    public void Button(int button, bool down) => Add($"button {button} {(down ? "down" : "up")}");
    public void Wheel(int delta, bool horizontal) => Add($"wheel {delta} {(horizontal ? "h" : "v")}");
    public void Key(int scan, bool extended, int vk, bool up) => Add($"key {scan:X2}{(extended ? "e" : "")} vk{vk:X2} {(up ? "up" : "down")}");
    public void ReleaseAll() => Add("release");
    public void Dispose()
    {
    }
}

/// <summary>X11 olmadan (testler): hareketli bir desen üretir.</summary>
public sealed unsafe class SyntheticCapture : IScreenCapture
{
    public const int DefaultWidth = 1280;
    public const int DefaultHeight = 720;

    private readonly byte* _buffer;
    private long _next;
    private int _tick;

    public SyntheticCapture(MonitorInfo monitor)
    {
        Width = monitor.Width;
        Height = monitor.Height;
        Stride = Width * 4;
        _buffer = (byte*)System.Runtime.InteropServices.NativeMemory.AllocZeroed((nuint)(Stride * Height));
    }

    public string Name => "yapay";
    public int Width { get; }
    public int Height { get; }
    public IntPtr Data => (IntPtr)_buffer;
    public int Stride { get; }

    public CaptureResult Acquire(int timeoutMs)
    {
        var now = Environment.TickCount64;
        if (now < _next)
        {
            Thread.Sleep((int)Math.Min(timeoutMs, _next - now));
            return CaptureResult.Timeout;
        }
        _next = now + 100;
        _tick++;
        for (var y = 0; y < Height; y++)
        {
            var row = _buffer + y * Stride;
            for (var x = 0; x < Width; x++)
            {
                row[x * 4] = (byte)(x + _tick * 4);
                row[x * 4 + 1] = (byte)y;
                row[x * 4 + 2] = (byte)((x ^ y) + _tick);
                row[x * 4 + 3] = 255;
            }
        }
        return CaptureResult.NewFrame;
    }

    public void Dispose() => System.Runtime.InteropServices.NativeMemory.Free(_buffer);
}
