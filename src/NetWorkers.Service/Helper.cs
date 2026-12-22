using System.Collections.Concurrent;
using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;
using NetWorkers.Core;
using NetWorkers.Input;
using NetWorkers.Media;
using NetWorkers.Net;
using NetWorkers.Secure;
using NetWorkers.Session;

namespace NetWorkers.Service;

/// <summary>
/// Ekran ve giriş yardımcısı (SYSTEM, kullanıcının oturumunda, yalnızca onaylı oturum sürerken). Destekçinin mühürlü kontrol akışını
/// çözer ve girişleri etkin masaüstüne uygular. Uygulamadan yalnızca kısıtlayıcı bilgiler alır (izinler, paylaşılan ekran, bekleme süresi);
/// giriş olayı ya da "güvenli masaüstünü aç" komutu alamaz.
/// </summary>
internal sealed class Helper
{
    // Hizmetle stdin/stdout mesajları
    public const byte Bootstrap = 1;
    public const byte Ready = 1;
    public const byte SecureAttention = 2;

    /// <summary>Destekçi her saniye "yaşıyorum" gönderir. Bu kadar süre geçerli çerçeve gelmezse yardımcı kapanır.</summary>
    private const int StreamTimeoutMs = 12_000;
    private const int UiClickMs = 1500;

    private readonly NamedPipeServerStream _pipe;
    private readonly Stream _service;
    private readonly FrameOpener _opener;
    private readonly SafeProcessHandle _ui;
    private readonly BlockingCollection<(HelperOp Op, byte[] Payload)> _outgoing = new(512);
    private readonly ManualResetEventSlim _activityWake = new();
    private readonly ManualResetEventSlim _panelReady = new();
    private readonly object _desktopGate = new();
    private DesktopContext? _desktop;
    private DesktopState? _reported;
    private long _lastFrame = Environment.TickCount64;
    private volatile bool _stopped;
    private volatile bool _pointerVisible;
    private bool _ctrl, _alt, _sasKeyDown;
    private int _exiting;
    private long _uiClick;

    public uint UiProcess { get; }
    public string Peer { get; }
    public InputInjector Injector { get; } = new();
    public LocalInputArbiter Arbiter { get; } = new();
    public MonitorInfo? Monitor { get; private set; }
    public bool Screen { get; private set; }
    private bool _keyboard, _mouse;
    public bool Secure { get; private set; } = true;
    public SharedFrame Frames { get; }

    private Helper(NamedPipeServerStream pipe, Stream service, FrameOpener opener, uint uiProcess, SafeProcessHandle ui, string peer, int handoverMs)
    {
        _pipe = pipe;
        _service = service;
        _opener = opener;
        UiProcess = uiProcess;
        _ui = ui;
        Peer = peer;
        Arbiter.HoldMs = handoverMs;
        Frames = new SharedFrame(ui);
    }

    // ------------------------------------------------------------------ Başlangıç

    public static int Run()
    {
        var input = Console.OpenStandardInput();
        var output = Console.OpenStandardOutput();
        if (PipeWire.Read(input) is not { Type: Bootstrap } message) return 1;
        using var reader = PipeWire.Unpack(message.Payload);
        var key = reader.ReadByteArray();
        var opener = new FrameOpener(key, reader.ReadUInt64());
        CryptographicOperations.ZeroMemory(key);
        var uiProcess = reader.ReadUInt32();
        var user = new SecurityIdentifier(reader.ReadString());
        var peer = reader.ReadString();
        var handoverMs = reader.ReadInt32();
        CryptographicOperations.ZeroMemory(message.Payload);

        var ui = OpenProcess(0x0040 /* DUP_HANDLE */, false, uiProcess);
        if (ui.IsInvalid) throw new Win32Exception();

        var name = "NetWorkers.Helper." + Guid.NewGuid().ToString("N");
        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(user, PipeAccessRights.ReadWrite, AccessControlType.Allow));
        using var pipe = NamedPipeServerStreamAcl.Create(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance, 64 * 1024, 64 * 1024, security);
        PipeWire.Write(output, Ready, Encoding.UTF8.GetBytes(name));
        output.Flush();

        using (var timeout = new CancellationTokenSource(10_000)) pipe.WaitForConnectionAsync(timeout.Token).GetAwaiter().GetResult();
        // Oturumu başlatan uygulamadan başkası bağlanamaz.
        if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var client) || client != uiProcess) return 1;

        new Helper(pipe, output, opener, uiProcess, ui, peer, handoverMs).Serve(input);
        return 0;
    }

    private void Serve(Stream service)
    {
        new Thread(WriteLoop) { IsBackground = true, Name = "Write", Priority = ThreadPriority.AboveNormal }.Start();
        new Thread(() => ServiceLoop(service)) { IsBackground = true, Name = "Service" }.Start();
        CheckDesktop();
        new Thread(DesktopLoop) { IsBackground = true, Name = "Desktop", Priority = ThreadPriority.AboveNormal }.Start();
        new Thread(ActivityLoop) { IsBackground = true, Name = "Activity", Priority = ThreadPriority.AboveNormal }.Start();
        try
        {
            while (PipeWire.Read(_pipe) is { } message) Handle((HelperOp)message.Type, message.Payload);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidDataException or CryptographicException or InvalidOperationException)
        {
            Log.Info("Uygulama bağlantısı bitti: " + ex.Message);
        }
        Exit();
    }

    /// <summary>Basılı tuşları bırakıp süreci kapatır.</summary>
    private void Exit()
    {
        _stopped = true;
        if (Interlocked.Exchange(ref _exiting, 1) != 0)
        {
            Thread.Sleep(Timeout.Infinite);
            return;
        }
        ReleaseInput(wait: true);
        Environment.Exit(0);
    }

    private void ServiceLoop(Stream service)
    {
        try
        {
            while (PipeWire.Read(service) is { } message)
                throw new InvalidDataException("Beklenmeyen mesaj " + message.Type);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException)
        {
        }
        Exit();
    }

    // ------------------------------------------------------------------ Uygulamaya giden mesajlar

    private void WriteLoop()
    {
        try
        {
            foreach (var (op, payload) in _outgoing.GetConsumingEnumerable()) PipeWire.Write(_pipe, (byte)op, payload);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            Exit();
        }
    }

    /// <summary>Sırayla gönderir; uygulama okumuyorsa bekler.</summary>
    public void Send(HelperOp op, params byte[] payload) => _outgoing.Add((op, payload));

    /// <summary>Hiç beklemez (kanca iş parçacığı ve atlanabilir bilgiler için).</summary>
    public void TrySend(HelperOp op, params byte[] payload) => _outgoing.TryAdd((op, payload));

    // ------------------------------------------------------------------ Uygulamadan gelen mesajlar

    private void Handle(HelperOp op, byte[] data)
    {
        switch (op)
        {
            case HelperOp.Raw:
                if (data.Length > PipeWire.MaxSealedFrame) throw new InvalidDataException("Çerçeve çok büyük");
                // Etiket doğrulanmazsa (uygulama kendi verisini ekledi ya da sırayı bozdu) istisna yardımcıyı kapatır.
                OnFrame(_opener.Open(data));
                break;
            case HelperOp.EndOfStream:
                throw new InvalidDataException("Akış bitti");
            case HelperOp.Monitor when data.Length == 16:
                var x = BitConverter.ToInt32(data, 0);
                var y = BitConverter.ToInt32(data, 4);
                var width = BitConverter.ToInt32(data, 8);
                var height = BitConverter.ToInt32(data, 12);
                // Yalnızca gerçekten var olan bir ekran seçilebilir.
                if (Monitors.List().FirstOrDefault(m => m.X == x && m.Y == y && m.Width == width && m.Height == height) is { } monitor)
                {
                    Monitor = monitor;
                    Injector.SetMonitor(monitor);
                }
                break;
            case HelperOp.State when data.Length == 7:
                Screen = data[0] != 0;
                var released = (_keyboard && data[1] == 0) || (_mouse && data[2] == 0);
                _keyboard = data[1] != 0;
                _mouse = data[2] != 0;
                Arbiter.HoldMs = BitConverter.ToInt32(data, 3);
                _activityWake.Set();
                if (released) ReleaseInput();
                if (!_mouse) HidePointer();
                break;
            case HelperOp.FrameDone when data.Length == 1:
                Frames.Done(data[0] != 0);
                break;
            case HelperOp.PanelReady:
                _panelReady.Set();
                break;
            case HelperOp.DisableSecure:
                SetSecure(false);
                break;
            case HelperOp.EnableSecure:
                // Uygulamaya güvenilmez: destekçi ya da başka bir program bu isteği kendi başına yaptıramasın.
                if (Environment.TickCount64 - Interlocked.Exchange(ref _uiClick, 0) < UiClickMs) SetSecure(true);
                Send(HelperOp.SecureState, Secure ? (byte)1 : (byte)0);
                break;
            default:
                throw new InvalidDataException("Beklenmeyen mesaj");
        }
    }

    // ------------------------------------------------------------------ Destekçinin çerçeveleri

    private void OnFrame(ReadOnlySpan<byte> frame)
    {
        Volatile.Write(ref _lastFrame, Environment.TickCount64);
        if (frame.Length == 0) return;
        switch (frame[0])
        {
            case Frame.PointerHint:
                if (frame.Length >= 6) OnPointerHint(Frame.ReadU16(frame[1..]), Frame.ReadU16(frame[3..]), frame[5] != 0);
                break;
            case Frame.MouseMove or Frame.MouseButton or Frame.Wheel or Frame.Key or Frame.SecureAttention:
                OnInput(frame);
                break;
            default:
                Send(HelperOp.Plain, frame.ToArray());
                break;
        }
    }

    private void OnInput(ReadOnlySpan<byte> frame)
    {
        // Cihaz sahibi kullanıyorsa ya da oturumu sonlandırdıysa olay anında atılır.
        if (_stopped || Arbiter.IsActiveNow) return;
        DesktopContext? desktop;
        lock (_desktopGate) desktop = _desktop;
        if (desktop == null || (desktop.IsSecure && !Secure)) return;
        var injector = Injector;
        switch (frame[0])
        {
            case Frame.MouseMove when frame.Length >= 5 && _mouse:
                int mx = Frame.ReadU16(frame[1..]), my = Frame.ReadU16(frame[3..]);
                desktop.Post(() => injector.MoveTo(mx, my));
                break;
            case Frame.MouseButton when frame.Length >= 7 && _mouse:
                int button = frame[1], bx = Frame.ReadU16(frame[3..]), by = Frame.ReadU16(frame[5..]);
                var down = frame[2] != 0;
                desktop.Post(() =>
                {
                    injector.MoveTo(bx, by);
                    injector.Button(button, down);
                });
                break;
            case Frame.Wheel when frame.Length >= 4 && _mouse:
                var delta = (short)Frame.ReadU16(frame[1..]);
                var horizontal = frame[3] != 0;
                desktop.Post(() => injector.Wheel(delta, horizontal));
                break;
            case Frame.Key when frame.Length >= 6 && _keyboard:
                int scan = Frame.ReadU16(frame[1..]), vk = Frame.ReadU16(frame[4..]);
                bool extended = (frame[3] & 1) != 0, up = (frame[3] & 2) != 0;
                if (IsSecureAttention(scan, extended, vk, up)) break;
                desktop.Post(() => injector.Key(scan, extended, vk, up));
                break;
            case Frame.SecureAttention when _keyboard:
                RequestSecureAttention();
                break;
        }
    }

    /// <summary>
    /// Windows, enjekte edilmiş Ctrl+Alt+Del'i yok sayar. Destekçi bu üçlüyü (ya da kendi Windows'unun yutmadığı Ctrl+Alt+End'i) gönderirse
    /// istek hizmete iletilir. Eski NetWorkers ve Pardus sürümleri de böylece çalışır.
    /// </summary>
    private bool IsSecureAttention(int scan, bool extended, int vk, bool up)
    {
        switch (scan)
        {
            case 0x1D:
                _ctrl = !up;
                return false;
            case 0x38:
                _alt = !up;
                return false;
        }
        if (vk is not (0x2E or 0x23) && !(extended && scan is 0x53 or 0x4F)) return false;
        if (up)
        {
            var swallowed = _sasKeyDown;
            _sasKeyDown = false;
            return swallowed;
        }
        if (_sasKeyDown) return true;
        if (!_ctrl || !_alt || !Secure) return false;
        _sasKeyDown = true;
        RequestSecureAttention();
        return true;
    }

    private void RequestSecureAttention()
    {
        if (!Secure) return;
        ReleaseInput();
        lock (_service)
        {
            PipeWire.Write(_service, SecureAttention, default);
            _service.Flush();
        }
    }

    private void OnPointerHint(int x, int y, bool visible)
    {
        if (!visible || !Arbiter.IsActiveNow || !_mouse || _stopped)
        {
            HidePointer();
            return;
        }
        _pointerVisible = true;
        var data = new byte[9];
        BitConverter.TryWriteBytes(data, x);
        BitConverter.TryWriteBytes(data.AsSpan(4), y);
        data[8] = 1;
        TrySend(HelperOp.Pointer, data);
    }

    private void HidePointer()
    {
        if (!_pointerVisible) return;
        _pointerVisible = false;
        TrySend(HelperOp.Pointer, new byte[9]);
    }

    private void ReleaseInput(bool wait = false)
    {
        DesktopContext? desktop;
        lock (_desktopGate) desktop = _desktop;
        if (desktop == null) return;
        using var done = new ManualResetEventSlim();
        desktop.Post(() =>
        {
            Injector.ReleaseAll();
            if (wait) done.Set();
        });
        if (wait) done.Wait(300);
    }

    // ------------------------------------------------------------------ Güvenli masaüstü izni

    private void SetSecure(bool allowed)
    {
        if (Secure == allowed) return;
        Secure = allowed;
        ReleaseInput();
        Send(HelperOp.SecureState, allowed ? (byte)1 : (byte)0);
        lock (_desktopGate) ReportDesktop();
    }

    // ------------------------------------------------------------------ Etkin masaüstü

    private void DesktopLoop()
    {
        while (true)
        {
            Thread.Sleep(40);
            CheckDesktop();
            if (Environment.TickCount64 - Volatile.Read(ref _lastFrame) > StreamTimeoutMs)
            {
                Log.Info("Destekçiden veri gelmiyor");
                Exit();
            }
        }
    }

    private void CheckDesktop()
    {
        var name = DesktopContext.InputDesktopName();
        if (name == null || name == _desktop?.Name) return;
        DesktopContext? old;
        lock (_desktopGate)
        {
            old = _desktop;
            _desktop = new DesktopContext(this, name);
            ReportDesktop();
        }
        _desktop.Start();
        old?.Dispose();
    }

    private void ReportDesktop()
    {
        if (_desktop == null) return;
        var state = !_desktop.IsSecure ? DesktopState.Normal : Secure ? DesktopState.Secure : DesktopState.SecureBlocked;
        if (state == _reported) return;
        _reported = state;
        Send(HelperOp.Desktop, (byte)state);
    }

    // ------------------------------------------------------------------ Cihaz sahibinin önceliği

    /// <summary>Fiziksel sol tıklama (kanca iş parçacığında).</summary>
    public void OnLocalClick(IntPtr window)
    {
        GetWindowThreadProcessId(window, out var process);
        Interlocked.Exchange(ref _uiClick, process == UiProcess ? Environment.TickCount64 : 0);
    }

    /// <summary>Fiziksel giriş (kanca iş parçacığında).</summary>
    public void OnLocalInput(bool panelWasIdle, bool click)
    {
        _activityWake.Set();
        if (!panelWasIdle) return;
        _panelReady.Reset();
        TrySend(HelperOp.PanelNeeded, click ? (byte)1 : (byte)0);
        // Tıklama iletilmeden önce panel tıklanabilir hale gelsin; uygulama takılırsa kişi bekletilmez.
        if (click) _panelReady.Wait(30);
    }

    /// <summary>
    /// Ctrl+Alt+K ya da güvenli masaüstündeki düğme: destekçinin girişi hemen kesilir. Uygulama oturumu kapatamazsa yardımcı iki saniye
    /// sonra kendiliğinden çıkar ve hizmet bağlantıyı bitirir.
    /// </summary>
    public void Stop(bool hotkey)
    {
        if (_stopped) return;
        _stopped = true;
        ReleaseInput();
        TrySend(hotkey ? HelperOp.EmergencyStop : HelperOp.EndClicked);
        new Thread(() =>
        {
            Thread.Sleep(2000);
            Exit();
        }) { IsBackground = true }.Start();
    }

    private void ActivityLoop()
    {
        var active = false;
        var panelInUse = false;
        while (true)
        {
            _activityWake.Reset();
            var now = Environment.TickCount64;
            var isActive = Arbiter.IsActive(now);
            if (isActive != active)
            {
                active = isActive;
                if (active) ReleaseInput();
                else HidePointer();
                Send(HelperOp.OwnerActive, active ? (byte)1 : (byte)0);
            }
            var inUse = Arbiter.IsPanelInUse(now);
            if (inUse != panelInUse)
            {
                panelInUse = inUse;
                Send(HelperOp.PanelInUse, inUse ? (byte)1 : (byte)0);
                lock (_desktopGate) _desktop?.SetPanelInUse(inUse);
            }
            var next = Arbiter.NextChangeIn(now);
            _activityWake.Wait(next < 0 ? 500 : Math.Clamp(next, 1, 500));
        }
    }

    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, uint processId);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint processId);
}

/// <summary>Güvenli masaüstünün son karesi: yardımcının yazdığı, uygulamanın yalnızca okuyabildiği paylaşılan bellek.</summary>
internal sealed unsafe class SharedFrame(SafeProcessHandle ui)
{
    private readonly AutoResetEvent _wake = new(false);
    private byte* _view;
    private long _size;
    private volatile bool _free;
    private volatile bool _full;

    /// <summary>Uygulama kareyi bıraktı.</summary>
    public void Done(bool full)
    {
        if (full) _full = true;
        _free = true;
        _wake.Set();
    }

    public bool WaitFree(int timeoutMs) => _free || (_wake.WaitOne(timeoutMs) && _free);

    /// <summary>Ekran değişmese de bir kare isteniyor mu.</summary>
    public bool TakeFull()
    {
        var full = _full;
        _full = false;
        return full;
    }

    public void Write(Helper helper, IScreenCapture capture)
    {
        var size = (long)capture.Width * capture.Height * 4;
        if (size > _size) Allocate(helper, size);
        var row = capture.Width * 4;
        for (var y = 0; y < capture.Height; y++)
            Buffer.MemoryCopy((byte*)capture.Data + (long)y * capture.Stride, _view + (long)y * row, row, row);
        Publish(helper, capture.Width, capture.Height);
    }

    public void Publish(Helper helper, int width, int height)
    {
        _free = false;
        var data = new byte[8];
        BitConverter.TryWriteBytes(data, width);
        BitConverter.TryWriteBytes(data.AsSpan(4), height);
        helper.Send(HelperOp.Frame, data);
    }

    private void Allocate(Helper helper, long size)
    {
        var section = CreateFileMapping(-1, IntPtr.Zero, 4 /* PAGE_READWRITE */, (uint)(size >> 32), (uint)size, null);
        if (section == IntPtr.Zero) throw new Win32Exception();
        try
        {
            var view = MapViewOfFile(section, 6 /* READ | WRITE */, 0, 0, (nuint)size);
            if (view == IntPtr.Zero) throw new Win32Exception();
            if (!DuplicateHandle(-1, section, ui, out var remote, 4 /* FILE_MAP_READ */, false, 0)) throw new Win32Exception();
            if (_view != null) UnmapViewOfFile((IntPtr)_view);
            _view = (byte*)view;
            _size = size;
            var data = new byte[16];
            BitConverter.TryWriteBytes(data, remote.ToInt64());
            BitConverter.TryWriteBytes(data.AsSpan(8), size);
            helper.Send(HelperOp.Section, data);
        }
        finally
        {
            CloseHandle(section);
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern IntPtr CreateFileMapping(nint file, IntPtr attributes, uint protect, uint high, uint low, string? name);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr MapViewOfFile(IntPtr mapping, uint access, uint high, uint low, nuint size);
    [DllImport("kernel32.dll")] private static extern bool UnmapViewOfFile(IntPtr view);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool DuplicateHandle(nint source, IntPtr handle, SafeProcessHandle target, out IntPtr copy, uint access, bool inherit, uint options);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);
}
