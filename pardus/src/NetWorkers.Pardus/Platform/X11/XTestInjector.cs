using NetWorkers.Media;

namespace NetWorkers.Platform.X11;

/// <summary>
/// Destekçinin girişini XTest ile uygular. XTest olayları X sunucusunda ayrı bir sanal aygıttan ("Virtual core XTEST")
/// gelir; cihaz sahibinin fiziksel klavye ve faresi hiçbir zaman engellenmez ve <see cref="X11InputGuard"/> ikisini ayırt eder.
/// </summary>
internal sealed class XTestInjector : IInputInjector
{
    private readonly object _gate = new();
    private readonly IntPtr _display;
    private readonly int _screen;
    private readonly HashSet<uint> _downKeys = [];
    private readonly HashSet<uint> _downButtons = [];
    private MonitorInfo? _monitor;
    private int _wheelV;
    private int _wheelH;
    private bool _disposed;

    public XTestInjector()
    {
        _display = Xlib.Open();
        if (_display == IntPtr.Zero) throw new InvalidOperationException("X sunucusuna bağlanılamadı");
        if (!Xlib.XTestQueryExtension(_display, out _, out _, out _, out _))
        {
            Xlib.Close(_display);
            throw new InvalidOperationException("X sunucusunda XTest eklentisi yok");
        }
        _screen = Xlib.XDefaultScreen(_display);
    }

    public void SetMonitor(MonitorInfo monitor)
    {
        lock (_gate) _monitor = monitor;
    }

    public void MoveTo(int x, int y)
    {
        lock (_gate)
        {
            if (_disposed || _monitor is not { } m) return;
            var px = m.X + Math.Clamp(x, 0, m.Width - 1);
            var py = m.Y + Math.Clamp(y, 0, m.Height - 1);
            Xlib.XTestFakeMotionEvent(_display, _screen, px, py, 0);
            Xlib.XFlush(_display);
        }
    }

    /// <summary>Windows düğme sırası (sol, sağ, orta, X1, X2) → X düğmeleri (1, 3, 2, 8, 9).</summary>
    private static uint XButton(int button) => button switch
    {
        0 => 1,
        1 => 3,
        2 => 2,
        3 => 8,
        4 => 9,
        _ => 0,
    };

    public void Button(int button, bool down)
    {
        var b = XButton(button);
        if (b == 0) return;
        lock (_gate)
        {
            if (_disposed) return;
            if (down) _downButtons.Add(b);
            else if (!_downButtons.Remove(b)) return;
            Xlib.XTestFakeButtonEvent(_display, b, down, 0);
            Xlib.XFlush(_display);
        }
    }

    /// <summary>Windows'ta 120 birim bir çentiktir; X'te her çentik 4/5 (dikey) ya da 6/7 (yatay) düğmesine bir tıklamadır.</summary>
    public void Wheel(int delta, bool horizontal)
    {
        lock (_gate)
        {
            if (_disposed) return;
            ref var acc = ref horizontal ? ref _wheelH : ref _wheelV;
            acc += delta;
            while (Math.Abs(acc) >= 120)
            {
                var positive = acc > 0;
                acc -= positive ? 120 : -120;
                // Windows: pozitif dikey = yukarı, pozitif yatay = sağa.
                uint button = horizontal ? (positive ? 7u : 6u) : (positive ? 4u : 5u);
                Xlib.XTestFakeButtonEvent(_display, button, true, 0);
                Xlib.XTestFakeButtonEvent(_display, button, false, 0);
            }
            Xlib.XFlush(_display);
        }
    }

    public void Key(int scan, bool extended, int vk, bool up)
    {
        var evdev = KeyMap.ToEvdev(scan, extended, vk);
        if (evdev == 0) return;
        var keycode = (uint)(evdev + 8);
        lock (_gate)
        {
            if (_disposed) return;
            if (up)
            {
                if (!_downKeys.Remove(keycode)) return;
            }
            else
            {
                _downKeys.Add(keycode);
            }
            Xlib.XTestFakeKeyEvent(_display, keycode, !up, 0);
            Xlib.XFlush(_display);
        }
    }

    public void ReleaseAll()
    {
        lock (_gate)
        {
            if (_disposed) return;
            foreach (var k in _downKeys) Xlib.XTestFakeKeyEvent(_display, k, false, 0);
            foreach (var b in _downButtons) Xlib.XTestFakeButtonEvent(_display, b, false, 0);
            _downKeys.Clear();
            _downButtons.Clear();
            _wheelH = _wheelV = 0;
            Xlib.XFlush(_display);
        }
    }

    public void Dispose()
    {
        ReleaseAll();
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            Xlib.Close(_display);
        }
    }
}
