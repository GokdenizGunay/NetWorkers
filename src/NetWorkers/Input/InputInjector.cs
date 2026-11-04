using System.Runtime.InteropServices;
using NetWorkers.Media;

namespace NetWorkers.Input;

/// <summary>
/// Destekçinin girişini Windows'a uygular (SendInput). Cihazın kendi klavye ve faresi hiçbir zaman engellenmez; iki kaynak
/// aynı anda çalışır. Basılı kalan tuş/düğmeler izlenir; izin kapanınca ya da oturum bitince bırakılır.
/// </summary>
public sealed class InputInjector
{
    private const int InputMouse = 0;
    private const int InputKeyboard = 1;
    private const uint MouseMove = 0x0001;
    private const uint MouseLeftDown = 0x0002;
    private const uint MouseLeftUp = 0x0004;
    private const uint MouseRightDown = 0x0008;
    private const uint MouseRightUp = 0x0010;
    private const uint MouseMiddleDown = 0x0020;
    private const uint MouseMiddleUp = 0x0040;
    private const uint MouseXDown = 0x0080;
    private const uint MouseXUp = 0x0100;
    private const uint MouseWheel = 0x0800;
    private const uint MouseHWheel = 0x1000;
    private const uint MouseVirtualDesk = 0x4000;
    private const uint MouseAbsolute = 0x8000;
    private const uint KeyExtended = 0x0001;
    private const uint KeyUp = 0x0002;
    private const uint KeyScanCode = 0x0008;

    private readonly object _gate = new();
    private readonly HashSet<(int Scan, bool Extended, int Vk)> _downKeys = [];
    private readonly HashSet<int> _downButtons = [];
    private MonitorInfo? _monitor;

    public void SetMonitor(MonitorInfo monitor)
    {
        lock (_gate) _monitor = monitor;
    }

    /// <summary>Ekran içi piksel konumuna taşır.</summary>
    public void MoveTo(int x, int y)
    {
        MonitorInfo? monitor;
        lock (_gate) monitor = _monitor;
        if (monitor == null) return;
        var (ax, ay) = ToAbsolute(monitor, x, y);
        SendMouse(ax, ay, 0, MouseMove | MouseAbsolute | MouseVirtualDesk);
    }

    private static (int X, int Y) ToAbsolute(MonitorInfo monitor, int x, int y)
    {
        var vx = GetSystemMetrics(76);
        var vy = GetSystemMetrics(77);
        var vw = Math.Max(1, GetSystemMetrics(78) - 1);
        var vh = Math.Max(1, GetSystemMetrics(79) - 1);
        var px = monitor.X + Math.Clamp(x, 0, monitor.Width - 1);
        var py = monitor.Y + Math.Clamp(y, 0, monitor.Height - 1);
        return ((int)((px - vx) * 65535L / vw), (int)((py - vy) * 65535L / vh));
    }

    /// <summary>0: sol, 1: sağ, 2: orta, 3: X1, 4: X2.</summary>
    public void Button(int button, bool down)
    {
        lock (_gate)
        {
            if (down) _downButtons.Add(button);
            else _downButtons.Remove(button);
        }
        SendButton(button, down);
    }

    private static void SendButton(int button, bool down)
    {
        var (flags, data) = button switch
        {
            0 => (down ? MouseLeftDown : MouseLeftUp, 0),
            1 => (down ? MouseRightDown : MouseRightUp, 0),
            2 => (down ? MouseMiddleDown : MouseMiddleUp, 0),
            3 => (down ? MouseXDown : MouseXUp, 1),
            4 => (down ? MouseXDown : MouseXUp, 2),
            _ => (0u, 0),
        };
        if (flags != 0) SendMouse(0, 0, data, flags);
    }

    public void Wheel(int delta, bool horizontal) => SendMouse(0, 0, delta, horizontal ? MouseHWheel : MouseWheel);

    /// <summary>Tuşu donanım tarama koduyla gönderir; böylece destek alanın klavye düzeni geçerlidir.</summary>
    public void Key(int scan, bool extended, int vk, bool up)
    {
        lock (_gate)
        {
            if (up) _downKeys.Remove((scan, extended, vk));
            else _downKeys.Add((scan, extended, vk));
        }
        SendKey(scan, extended, vk, up);
    }

    private static void SendKey(int scan, bool extended, int vk, bool up)
    {
        var input = new Input { Type = InputKeyboard };
        if (scan != 0)
        {
            input.Union.Keyboard.Scan = (ushort)scan;
            input.Union.Keyboard.Flags = KeyScanCode;
        }
        else
        {
            input.Union.Keyboard.Vk = (ushort)vk;
        }
        if (extended) input.Union.Keyboard.Flags |= KeyExtended;
        if (up) input.Union.Keyboard.Flags |= KeyUp;
        SendInput(1, ref input, Marshal.SizeOf<Input>());
    }

    /// <summary>Basılı kalan her şeyi bırakır (izin kapandı, bağlantı koptu).</summary>
    public void ReleaseAll()
    {
        (int Scan, bool Extended, int Vk)[] keys;
        int[] buttons;
        lock (_gate)
        {
            keys = [.. _downKeys];
            buttons = [.. _downButtons];
            _downKeys.Clear();
            _downButtons.Clear();
        }
        foreach (var k in keys) SendKey(k.Scan, k.Extended, k.Vk, true);
        foreach (var b in buttons) SendButton(b, false);
    }

    private static void SendMouse(int x, int y, int data, uint flags)
    {
        var input = new Input { Type = InputMouse };
        input.Union.Mouse.X = x;
        input.Union.Mouse.Y = y;
        input.Union.Mouse.Data = data;
        input.Union.Mouse.Flags = flags;
        SendInput(1, ref input, Marshal.SizeOf<Input>());
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInput
    {
        public int X, Y;
        public int Data;
        public uint Flags;
        public uint Time;
        public IntPtr ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KeyboardInput
    {
        public ushort Vk, Scan;
        public uint Flags;
        public uint Time;
        public IntPtr ExtraInfo;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MouseInput Mouse;
        [FieldOffset(0)] public KeyboardInput Keyboard;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Input
    {
        public int Type;
        public InputUnion Union;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint count, ref Input input, int size);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);
}
