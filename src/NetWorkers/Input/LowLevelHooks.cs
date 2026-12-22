using System.Diagnostics;
using System.Runtime.InteropServices;
using NetWorkers.Core;

namespace NetWorkers.Input;

/// <summary>
/// Düşük seviyeli klavye/fare kancası için ayrı iş parçacığı ve mesaj döngüsü. Kanca geri çağırımı arayüz iş parçacığında
/// çalışsaydı arayüzdeki her takılma sistemin tamamında klavye ve fareyi geciktirirdi. Windows, zaman aşımına uğrayan kancayı
/// sessizce kaldırabildiği için kanca periyodik olarak yenilenir.
/// </summary>
public abstract unsafe class HookThread : IDisposable
{
    protected const int WmKeyDown = 0x0100;
    protected const int WmKeyUp = 0x0101;
    protected const int WmSysKeyDown = 0x0104;
    protected const int WmSysKeyUp = 0x0105;
    protected const uint LlkhfExtended = 0x01;
    protected const uint LlkhfInjected = 0x10;
    protected const uint LlkhfUp = 0x80;
    protected const uint LlmhfInjected = 0x01;
    private const int WhKeyboardLl = 13;
    private const int WhMouseLl = 14;
    private const uint WmQuit = 0x0012;
    private const uint WmTimer = 0x0113;

    private readonly bool _keyboard;
    private readonly bool _mouse;
    private readonly HookProc _keyboardProc;
    private readonly HookProc _mouseProc;
    private readonly ManualResetEventSlim _ready = new();
    private Thread? _thread;
    private uint _threadId;
    private IntPtr _keyboardHook;
    private IntPtr _mouseHook;

    /// <summary>Kanca iş parçacığının ilk işi (yardımcıda: iş parçacığını etkin masaüstüne bağlamak).</summary>
    public Action? ThreadStarting { get; init; }

    protected HookThread(bool keyboard, bool mouse)
    {
        _keyboard = keyboard;
        _mouse = mouse;
        _keyboardProc = KeyboardCallback;
        _mouseProc = MouseCallback;
    }

    public void Start()
    {
        _thread = new Thread(Run) { IsBackground = true, Name = GetType().Name, Priority = ThreadPriority.Highest };
        _thread.Start();
        _ready.Wait(2000);
    }

    private void Run()
    {
        ThreadStarting?.Invoke();
        _threadId = GetCurrentThreadId();
        Warmup();
        Install();
        var timer = SetTimer(IntPtr.Zero, IntPtr.Zero, 30_000, IntPtr.Zero);
        _ready.Set();
        while (GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0)
        {
            if (msg.Message == WmTimer) Install();
        }
        KillTimer(IntPtr.Zero, timer);
        Uninstall(ref _keyboardHook);
        Uninstall(ref _mouseHook);
    }

    /// <summary>
    /// Kanca yolunu kurulumdan önce bir kez çalıştırır. Windows, süresinde dönmeyen kancayı o olay için atlar; ilk olayda kodun
    /// derlenmesi bu süreyi aşarsa destekçinin ilk tıklaması korumadan geçebilirdi. Sahte olay enjekte işaretlidir ve zararsızdır.
    /// </summary>
    private void Warmup()
    {
        var keyboard = Marshal.AllocHGlobal(Marshal.SizeOf<KbdLlHook>());
        var mouse = Marshal.AllocHGlobal(Marshal.SizeOf<MsLlHook>());
        try
        {
            Marshal.StructureToPtr(new KbdLlHook { Flags = LlkhfInjected | LlkhfUp }, keyboard, false);
            Marshal.StructureToPtr(new MsLlHook { X = -32000, Y = -32000, Flags = LlmhfInjected }, mouse, false);
            if (_keyboard) _keyboardProc(0, WmKeyUp, keyboard);
            if (_mouse) _mouseProc(0, 0x0202 /* WM_LBUTTONUP */, mouse);
        }
        finally
        {
            Marshal.FreeHGlobal(keyboard);
            Marshal.FreeHGlobal(mouse);
        }
    }

    /// <summary>Yeni kancayı kurup eskisini kaldırır (kancalar arasında boşluk kalmaz).</summary>
    private void Install()
    {
        var module = GetModuleHandle(null);
        if (_keyboard)
        {
            var old = _keyboardHook;
            _keyboardHook = SetWindowsHookEx(WhKeyboardLl, _keyboardProc, module, 0);
            if (_keyboardHook == IntPtr.Zero) Log.Error("Klavye kancası kurulamadı: " + Marshal.GetLastWin32Error());
            Uninstall(ref old);
        }
        if (_mouse)
        {
            var old = _mouseHook;
            _mouseHook = SetWindowsHookEx(WhMouseLl, _mouseProc, module, 0);
            if (_mouseHook == IntPtr.Zero) Log.Error("Fare kancası kurulamadı: " + Marshal.GetLastWin32Error());
            Uninstall(ref old);
        }
    }

    private static void Uninstall(ref IntPtr hook)
    {
        if (hook != IntPtr.Zero) UnhookWindowsHookEx(hook);
        hook = IntPtr.Zero;
    }

    private IntPtr KeyboardCallback(int code, IntPtr wParam, IntPtr lParam)
    {
        if (code >= 0)
        {
            // Kanca sistemdeki her olayda çalışır: yapı kopyalanmadan, bellek ayrılmadan okunur.
            ref readonly var data = ref *(KbdLlHook*)lParam;
            try
            {
                if (OnKeyboard((int)wParam, data.VkCode, data.ScanCode, data.Flags)) return 1;
            }
            catch (Exception ex)
            {
                Log.Error("Klavye kancası hatası", ex);
            }
        }
        return CallNextHookEx(IntPtr.Zero, code, wParam, lParam);
    }

    private IntPtr MouseCallback(int code, IntPtr wParam, IntPtr lParam)
    {
        if (code >= 0)
        {
            ref readonly var data = ref *(MsLlHook*)lParam;
            try
            {
                if (OnMouse((int)wParam, data.X, data.Y, data.Flags)) return 1;
            }
            catch (Exception ex)
            {
                Log.Error("Fare kancası hatası", ex);
            }
        }
        return CallNextHookEx(IntPtr.Zero, code, wParam, lParam);
    }

    /// <summary>true dönerse olay yutulur.</summary>
    protected virtual bool OnKeyboard(int message, uint vk, uint scan, uint flags) => false;

    /// <summary>true dönerse olay yutulur.</summary>
    protected virtual bool OnMouse(int message, int x, int y, uint flags) => false;

    public void Dispose()
    {
        if (_threadId != 0) PostThreadMessage(_threadId, WmQuit, IntPtr.Zero, IntPtr.Zero);
        _thread?.Join(500);
        GC.SuppressFinalize(this);
    }

    /// <summary>Kendi sürecinden başka korunacak süreç (yardımcıda: NetWorkers arayüzü).</summary>
    public uint ProtectedProcess { get; init; }

    protected bool IsProtectedWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return false;
        GetWindowThreadProcessId(hwnd, out var pid);
        return pid == (uint)Environment.ProcessId || (ProtectedProcess != 0 && pid == ProtectedProcess);
    }

    private delegate IntPtr HookProc(int code, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct KbdLlHook
    {
        public uint VkCode, ScanCode, Flags, Time;
        public IntPtr ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MsLlHook
    {
        public int X, Y;
        public uint MouseData, Flags, Time;
        public IntPtr ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Msg
    {
        public IntPtr Hwnd;
        public uint Message;
        public IntPtr WParam, LParam;
        public uint Time;
        public int X, Y;
    }

    [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr SetWindowsHookEx(int id, HookProc proc, IntPtr module, uint thread);
    [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(IntPtr hook);
    [DllImport("user32.dll")] private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr wParam, IntPtr lParam);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandle(string? name);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] private static extern int GetMessage(out Msg msg, IntPtr hwnd, uint min, uint max);
    [DllImport("user32.dll")] private static extern bool PostThreadMessage(uint thread, uint message, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern IntPtr SetTimer(IntPtr hwnd, IntPtr id, uint ms, IntPtr proc);
    [DllImport("user32.dll")] private static extern bool KillTimer(IntPtr hwnd, IntPtr id);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("user32.dll")] protected static extern IntPtr GetForegroundWindow();
}

/// <summary>
/// Cihaz sahibinin önceliği: fiziksel klavye ya da fare kullanıldığında destekçinin kontrolü durur, ekran izlenmeye devam eder.
/// <see cref="HoldMs"/> boyunca fiziksel giriş olmazsa kontrol kendiliğinden geri döner. Sohbet yazmak da fiziksel giriştir.
/// Süre 0 ise destekçi hiç bekletilmez. Panelin tıklanabilir kalması ayrı izlenir: süre 0 olsa da cihaz sahibi paneli kullanabilmelidir.
/// </summary>
public sealed class LocalInputArbiter
{
    public const int DefaultHoldMs = 2000;
    public const int MaxHoldMs = 30_000;
    public const int MinPanelHoldMs = 2000;

    private long _lastInput = long.MinValue / 2;
    private volatile int _holdMs = DefaultHoldMs;

    public int HoldMs
    {
        get => _holdMs;
        set => _holdMs = Math.Clamp(value, 0, MaxHoldMs);
    }

    private int PanelHoldMs => Math.Max(_holdMs, MinPanelHoldMs);

    public void Note(long now) => Volatile.Write(ref _lastInput, now);

    public bool IsActive(long now) => now - Volatile.Read(ref _lastInput) < _holdMs;

    public bool IsActiveNow => IsActive(Environment.TickCount64);

    /// <summary>Cihaz sahibi az önce giriş yaptı: gizli pencereler tıklamaları almalı.</summary>
    public bool IsPanelInUse(long now) => now - Volatile.Read(ref _lastInput) < PanelHoldMs;

    /// <summary>Bir sonraki durum değişimine kalan süre; değişim beklenmiyorsa -1.</summary>
    public int NextChangeIn(long now)
    {
        var age = now - Volatile.Read(ref _lastInput);
        if (age < _holdMs) return (int)(_holdMs - age);
        return age < PanelHoldMs ? (int)(PanelHoldMs - age) : -1;
    }
}

/// <summary>
/// Destek alan tarafın güvenlik kancası.
///  - Ctrl+Alt+K: yalnızca fiziksel klavyeden gelirse oturumu sonlandırır. Destekçinin gönderdiği tuşlar Windows'ta "enjekte" diye
///    işaretlidir (LLKHF_INJECTED); aynı kombinasyonu destekçi basarsa hiçbir etkisi olmaz. Değiştirici tuşlar da yalnızca
///    fiziksel olaylardan izlenir, karışık kombinasyon tetiklemez.
///  - Destekçinin enjekte ettiği tıklama ve tuşlar NetWorkers pencerelerine ulaşamaz: destekçi izin panelini kendisi
///    değiştiremez, "Sonlandır"a basamaz ve yeni bir istek onaylayamaz.
/// Fiziksel giriş hiçbir zaman engellenmez.
/// Destekçi kontrol ederken panel ve sohbet tıklamaları altına geçirir (WS_EX_TRANSPARENT), kanca onlara hiç rastlamaz.
/// </summary>
public sealed class HostInputGuard : HookThread
{
    private const uint VkK = 0x4B;
    private const uint VkLControl = 0xA2;
    private const uint VkRControl = 0xA3;
    private const uint VkLMenu = 0xA4;
    private const uint VkRMenu = 0xA5;
    private const uint VkControl = 0x11;
    private const uint VkMenu = 0x12;
    private const int WmMouseMove = 0x0200;

    private readonly LocalInputArbiter? _arbiter;
    private bool _ctrl;
    private bool _alt;

    /// <summary>Fiziksel Ctrl+Alt+K basıldı (kanca iş parçacığında; hemen dönmelidir).</summary>
    public event Action? EmergencyStop;

    /// <summary>Fiziksel giriş durumu değiştirebilir: panel boşta mıydı, olay tıklama mı (kanca iş parçacığında; hemen dönmelidir).</summary>
    public event Action<bool, bool>? LocalInput;

    /// <summary>Fiziksel sol tıklamanın altındaki pencere (kanca iş parçacığında; hemen dönmelidir).</summary>
    public event Action<IntPtr>? LocalClick;

    public HostInputGuard(LocalInputArbiter? arbiter = null) : base(keyboard: true, mouse: true)
    {
        _arbiter = arbiter;
    }

    private void NoteLocal(bool click)
    {
        if (_arbiter == null) return;
        var now = Environment.TickCount64;
        var wasActive = _arbiter.IsActive(now);
        var panelWasIdle = !_arbiter.IsPanelInUse(now);
        _arbiter.Note(now);
        if (!wasActive || panelWasIdle) LocalInput?.Invoke(panelWasIdle, click);
    }

    protected override bool OnKeyboard(int message, uint vk, uint scan, uint flags)
    {
        var injected = (flags & LlkhfInjected) != 0;
        if (injected) return IsProtectedWindow(GetForegroundWindow());

        NoteLocal(false);
        var down = message is WmKeyDown or WmSysKeyDown;
        switch (vk)
        {
            case VkLControl or VkRControl or VkControl:
                _ctrl = down;
                break;
            case VkLMenu or VkRMenu or VkMenu:
                _alt = down;
                break;
            case VkK when down && _ctrl && _alt:
                ThreadPool.QueueUserWorkItem(_ => EmergencyStop?.Invoke());
                return true;
        }
        return false;
    }

    /// <summary>Kanca mantığını Windows olayı olmadan sınamak için.</summary>
    internal bool SimulateKey(uint vk, bool up, bool injected) =>
        OnKeyboard(up ? WmKeyUp : WmKeyDown, vk, 0, injected ? LlkhfInjected : 0);

    protected override bool OnMouse(int message, int x, int y, uint flags)
    {
        if ((flags & LlmhfInjected) == 0)
        {
            NoteLocal(message != WmMouseMove);
            if (message is 0x0201 or 0x0202 /* WM_LBUTTONDOWN, WM_LBUTTONUP */) LocalClick?.Invoke(WindowFromPoint(new Point { X = x, Y = y }));
            return false;
        }
        if (message == WmMouseMove) return false;
        var point = new Point { X = x, Y = y };
        return IsProtectedWindow(WindowFromPoint(point));
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Point
    {
        public int X, Y;
    }

    [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(Point point);
}

/// <summary>
/// Destekçi tarafın klavye kancası: görüntüleme penceresi öndeyken tüm tuşlar (Win, Alt+Tab dahil) yerel sisteme
/// uğramadan karşı tarafa gider. Pencere arkadayken kanca hiçbir şeye dokunmaz.
/// </summary>
public sealed class ViewerKeyboardHook : HookThread
{
    private readonly Func<IntPtr> _window;
    private readonly Func<bool> _enabled;
    private readonly Action<int, bool, int, bool> _key;

    /// <param name="window">Görüntüleme penceresinin tutamacı.</param>
    /// <param name="enabled">Klavye izni var mı.</param>
    /// <param name="key">Tarama kodu, genişletilmiş mi, sanal tuş, bırakıldı mı.</param>
    public ViewerKeyboardHook(Func<IntPtr> window, Func<bool> enabled, Action<int, bool, int, bool> key) : base(keyboard: true, mouse: false)
    {
        _window = window;
        _enabled = enabled;
        _key = key;
    }

    protected override bool OnKeyboard(int message, uint vk, uint scan, uint flags)
    {
        if ((flags & LlkhfInjected) != 0) return false;
        if (GetForegroundWindow() != _window() || !_enabled()) return false;
        _key((int)scan, (flags & LlkhfExtended) != 0, (int)vk, (flags & LlkhfUp) != 0);
        return true;
    }
}
