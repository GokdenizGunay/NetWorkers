using System.Runtime.InteropServices;
using NetWorkers.Core;
using NetWorkers.Media;

namespace NetWorkers.Platform.X11;

/// <summary>İmleç konumu ve şekli (XFixes). Şekil yalnızca değiştiğinde (seri numarası) gönderilir.</summary>
internal sealed unsafe class X11CursorSource : ICursorSource
{
    private readonly IntPtr _display;
    private ulong _lastSerial = ulong.MaxValue;

    public X11CursorSource()
    {
        _display = Xlib.Open();
        if (_display == IntPtr.Zero) throw new InvalidOperationException("X sunucusuna bağlanılamadı");
        if (!Xlib.XFixesQueryExtension(_display, out _, out _))
        {
            Xlib.Close(_display);
            throw new InvalidOperationException("XFixes yok");
        }
    }

    public bool Poll(out int x, out int y, out bool visible, out CursorImage? shape)
    {
        shape = null;
        x = y = 0;
        visible = false;
        var image = Xlib.XFixesGetCursorImage(_display);
        if (image == null) return false;
        try
        {
            x = image->X;
            y = image->Y;
            visible = image->Width > 0 && image->Height > 0;
            if (visible && image->CursorSerial != _lastSerial)
            {
                _lastSerial = image->CursorSerial;
                int w = image->Width, h = image->Height;
                if (w <= 256 && h <= 256)
                {
                    // Her piksel bir "unsigned long" içinde öncelenmiş ARGB'dir; bellekte BGRA sırasına çevrilir.
                    var pixels = new byte[w * h * 4];
                    var src = (ulong*)image->Pixels;
                    for (var i = 0; i < w * h; i++)
                    {
                        var argb = (uint)src[i];
                        pixels[i * 4] = (byte)argb;
                        pixels[i * 4 + 1] = (byte)(argb >> 8);
                        pixels[i * 4 + 2] = (byte)(argb >> 16);
                        pixels[i * 4 + 3] = (byte)(argb >> 24);
                    }
                    shape = new CursorImage(Math.Min(image->XHot, (ushort)(w - 1)), Math.Min(image->YHot, (ushort)(h - 1)), w, h, pixels);
                }
            }
            return true;
        }
        finally
        {
            Xlib.XFree((IntPtr)image);
        }
    }

    public void Dispose() => Xlib.Close(_display);
}

/// <summary>
/// Destek alan tarafta fiziksel girişi izler (XInput2 ham olayları). XTest ile enjekte edilen olaylar ayrı sanal aygıttan
/// geldiği için kaynak aygıta bakılarak ayıklanır: cihaz sahibinin klavye/fare/dokunmatik kullanımı destekçinin kontrolünü
/// duraklatır ve Ctrl+Alt+K yalnızca fiziksel klavyeden çalışır. Hiçbir olay engellenmez ya da tüketilmez.
/// </summary>
internal sealed unsafe class X11InputGuard : IHostInputGuard
{
    private const int XiAllMasterDevices = 1;
    private const int XiAllDevices = 0;
    private const int RawKeyPress = 13;
    private const int RawKeyRelease = 14;
    private const int RawButtonPress = 15;
    private const int RawButtonRelease = 16;
    private const int RawMotion = 17;
    private const int RawTouchBegin = 22;
    private const int RawTouchUpdate = 23;
    private const int RawTouchEnd = 24;

    // evdev + 8
    private const int KeyLeftCtrl = 37;
    private const int KeyRightCtrl = 105;
    private const int KeyLeftAlt = 64;
    private const int KeyRightAlt = 108;
    private const int KeyK = 45;

    private readonly IntPtr _display;
    private readonly int _opcode;
    private readonly HashSet<int> _synthetic = [];
    private readonly Thread _thread;
    private volatile bool _stop;
    private bool _lctrl, _rctrl, _lalt, _ralt;
    private long _lastNotify;

    public event Action? EmergencyStop;
    public event Action? LocalInput;

    public X11InputGuard()
    {
        _display = Xlib.Open();
        if (_display == IntPtr.Zero) throw new InvalidOperationException("X sunucusuna bağlanılamadı");
        try
        {
            if (!Xlib.XQueryExtension(_display, "XInputExtension", out _opcode, out _, out _))
                throw new InvalidOperationException("XInput eklentisi yok");
            int major = 2, minor = 2;
            if (Xlib.XIQueryVersion(_display, ref major, ref minor) != 0 || major < 2)
                throw new InvalidOperationException("XInput 2 yok");
            FindSyntheticDevices();

            var root = Xlib.XRootWindow(_display, Xlib.XDefaultScreen(_display));
            var mask = stackalloc byte[4];
            foreach (var e in new[] { RawKeyPress, RawKeyRelease, RawButtonPress, RawButtonRelease, RawMotion, RawTouchBegin, RawTouchUpdate, RawTouchEnd })
                mask[e >> 3] |= (byte)(1 << (e & 7));
            var em = new XIEventMask { DeviceId = XiAllMasterDevices, MaskLen = 4, Mask = mask };
            Xlib.XISelectEvents(_display, root, &em, 1);
            Xlib.XFlush(_display);
        }
        catch
        {
            Xlib.Close(_display);
            throw;
        }
        _thread = new Thread(Loop) { IsBackground = true, Name = "X11InputGuard", Priority = ThreadPriority.AboveNormal };
    }

    /// <summary>XTest'in sanal aygıtları ("Virtual core XTEST pointer/keyboard"): destekçinin olayları bunlardan gelir.</summary>
    private void FindSyntheticDevices()
    {
        var info = Xlib.XIQueryDevice(_display, XiAllDevices, out var count);
        if (info == null) return;
        for (var i = 0; i < count; i++)
        {
            var name = Marshal.PtrToStringUTF8(info[i].Name) ?? "";
            if (name.Contains("XTEST", StringComparison.OrdinalIgnoreCase)) _synthetic.Add(info[i].DeviceId);
        }
        Xlib.XIFreeDeviceInfo(info);
        Log.Info($"XTest aygıtları: {string.Join(", ", _synthetic)}");
    }

    public void Start() => _thread.Start();

    private void Loop()
    {
        var fd = new PollFd { Fd = Xlib.XConnectionNumber(_display), Events = 1 /* POLLIN */ };
        XEvent ev;
        while (!_stop)
        {
            if (Xlib.XPending(_display) == 0)
            {
                Xlib.poll(&fd, 1, 200);
                continue;
            }
            Xlib.XNextEvent(_display, &ev);
            if (ev.Type != Xlib.GenericEvent || ev.Cookie.Extension != _opcode) continue;
            if (!Xlib.XGetEventData(_display, &ev.Cookie)) continue;
            try
            {
                var raw = (XIRawEvent*)ev.Cookie.Data;
                if (!_synthetic.Contains(raw->SourceId)) OnPhysical(ev.Cookie.EvType, raw->Detail);
            }
            finally
            {
                Xlib.XFreeEventData(_display, &ev.Cookie);
            }
        }
    }

    private void OnPhysical(int type, int detail)
    {
        if (type is RawKeyPress or RawKeyRelease)
        {
            var down = type == RawKeyPress;
            switch (detail)
            {
                case KeyLeftCtrl: _lctrl = down; break;
                case KeyRightCtrl: _rctrl = down; break;
                case KeyLeftAlt: _lalt = down; break;
                case KeyRightAlt: _ralt = down; break;
                case KeyK when down && (_lctrl || _rctrl) && (_lalt || _ralt):
                    EmergencyStop?.Invoke();
                    break;
            }
        }
        // Yüksek hızlı farelerde saniyede yüzlerce olay gelir; bildirim seyreltilir.
        var now = Environment.TickCount64;
        if (type is RawKeyPress or RawButtonPress or RawTouchBegin || now - _lastNotify >= 20)
        {
            _lastNotify = now;
            LocalInput?.Invoke();
        }
    }

    public void Dispose()
    {
        _stop = true;
        if (_thread.IsAlive) _thread.Join(500);
        Xlib.Close(_display);
    }
}

/// <summary>
/// Destekçi tarafında klavyeyi yakalar (XGrabKeyboard): imleç uzak ekranın üzerindeyken Alt+Tab, Super gibi kısayollar
/// pencere yöneticisine değil karşı tarafa gider. Tuşlar fiziksel kodlarıyla (evdev → Windows tarama kodu) iletilir.
/// </summary>
internal sealed unsafe class X11KeyboardGrab : IDisposable
{
    private readonly IntPtr _window;
    private readonly Action<int, bool, int, bool> _onKey;
    private readonly Thread _thread;
    private readonly object _gate = new();
    private IntPtr _display;
    private volatile bool _wanted;
    private volatile bool _stop;
    private bool _grabbed;

    /// <summary>Klavye şu anda yakalanmış.</summary>
    public bool IsGrabbed
    {
        get
        {
            lock (_gate) return _grabbed;
        }
    }

    /// <summary>Yakalama durumu değişti (yakalama iş parçacığında).</summary>
    public event Action<bool>? GrabChanged;

    /// <param name="onKey">tarama kodu, genişletilmiş, sanal tuş, bırakma</param>
    public X11KeyboardGrab(IntPtr window, Action<int, bool, int, bool> onKey)
    {
        _window = window;
        _onKey = onKey;
        _display = Xlib.Open();
        if (_display == IntPtr.Zero) throw new InvalidOperationException("X sunucusuna bağlanılamadı");
        _thread = new Thread(Loop) { IsBackground = true, Name = "KeyboardGrab", Priority = ThreadPriority.AboveNormal };
        _thread.Start();
    }

    /// <summary>Yakalamayı ister ya da bırakır; asıl işlem yakalama iş parçacığında yapılır.</summary>
    public bool Wanted
    {
        get => _wanted;
        set => _wanted = value;
    }

    private void Loop()
    {
        var fd = new PollFd { Fd = Xlib.XConnectionNumber(_display), Events = 1 };
        XEvent ev;
        long nextTry = 0;
        while (!_stop)
        {
            if (_wanted != _grabbed)
            {
                if (_wanted && Environment.TickCount64 >= nextTry)
                {
                    var result = Xlib.XGrabKeyboard(_display, _window, false, Xlib.GrabModeAsync, Xlib.GrabModeAsync, 0);
                    Xlib.XFlush(_display);
                    if (result == Xlib.GrabSuccess) SetGrabbed(true);
                    else nextTry = Environment.TickCount64 + 250; // başka bir uygulama (menü) klavyeyi tutuyor
                }
                else if (!_wanted)
                {
                    Xlib.XUngrabKeyboard(_display, 0);
                    Xlib.XFlush(_display);
                    SetGrabbed(false);
                }
            }

            if (Xlib.XPending(_display) == 0)
            {
                Xlib.poll(&fd, 1, 30);
                continue;
            }
            Xlib.XNextEvent(_display, &ev);
            if (ev.Type is Xlib.KeyPress or Xlib.KeyRelease && _grabbed)
            {
                var evdev = (int)ev.Key.Keycode - 8;
                var (scan, extended, vk) = KeyMap.FromEvdev(evdev);
                if (scan != 0 || vk != 0) _onKey(scan, extended, vk, ev.Type == Xlib.KeyRelease);
            }
        }
        if (_grabbed)
        {
            Xlib.XUngrabKeyboard(_display, 0);
            Xlib.XFlush(_display);
            SetGrabbed(false);
        }
    }

    private void SetGrabbed(bool value)
    {
        lock (_gate) _grabbed = value;
        GrabChanged?.Invoke(value);
    }

    public void Dispose()
    {
        _wanted = false;
        _stop = true;
        if (_thread.IsAlive) _thread.Join(500);
        Xlib.Close(_display);
        _display = IntPtr.Zero;
    }
}
