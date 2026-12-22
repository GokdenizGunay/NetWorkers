using System.Collections.Concurrent;
using System.ComponentModel;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;
using NetWorkers.Core;
using NetWorkers.Input;
using NetWorkers.Media;
using NetWorkers.Secure;

namespace NetWorkers.Service;

/// <summary>
/// Tek bir Windows masaüstünde çalışan iş parçacıkları. Kanca, giriş ve yakalama iş parçacığının masaüstüne bağlıdır; etkin masaüstü
/// değişince (UAC, kilit, Ctrl+Alt+Del) yeni bir bağlam açılıp eskisi kapatılır. Kullanıcının masaüstünde görüntüyü uygulama yakalar.
/// </summary>
internal sealed class DesktopContext : IDisposable
{
    private readonly Helper _helper;
    private readonly BlockingCollection<Action> _input = [];
    private HostInputGuard? _guard;
    private EndBar? _bar;
    private volatile bool _disposed;

    public string Name { get; }
    public bool IsSecure => !string.Equals(Name, "Default", StringComparison.OrdinalIgnoreCase);

    public DesktopContext(Helper helper, string name)
    {
        _helper = helper;
        Name = name;
    }

    public void Start()
    {
        // Önceki masaüstünde basılı kalan tuşlar (ör. Ctrl+Alt) yenisinde takılı kalmasın.
        Post(_helper.Injector.ReleaseAll);
        Spawn("Input", InputLoop, ThreadPriority.Highest);
        _guard = new HostInputGuard(_helper.Arbiter) { ThreadStarting = AttachHook, ProtectedProcess = _helper.UiProcess };
        _guard.EmergencyStop += () => _helper.Stop(hotkey: true);
        _guard.LocalInput += (panelWasIdle, click) =>
        {
            if (panelWasIdle) _bar?.SetClickThrough(false);
            _helper.OnLocalInput(panelWasIdle, click);
        };
        if (!IsSecure) _guard.LocalClick += _helper.OnLocalClick;
        _guard.Start();
        if (!IsSecure) return;
        Spawn("Capture", CaptureLoop, ThreadPriority.AboveNormal);
        Spawn("Cursor", CursorLoop, ThreadPriority.AboveNormal);
        Spawn("Bar", BarLoop, ThreadPriority.Normal);
    }

    public void Post(Action action)
    {
        try
        {
            _input.Add(action);
        }
        catch (InvalidOperationException)
        {
            // Masaüstü değişti.
        }
    }

    public void SetPanelInUse(bool inUse) => _bar?.SetClickThrough(!inUse);

    private void Spawn(string name, Action body, ThreadPriority priority)
    {
        var thread = new Thread(() =>
        {
            try
            {
                Attach();
                body();
            }
            catch (Exception ex)
            {
                Log.Error($"{name} ({Name}) durdu", ex);
            }
        }) { IsBackground = true, Name = name, Priority = priority };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
    }

    private void InputLoop()
    {
        foreach (var action in _input.GetConsumingEnumerable()) action();
    }

    // ------------------------------------------------------------------ Güvenli masaüstünün görüntüsü

    private void CaptureLoop()
    {
        IScreenCapture? capture = null;
        MonitorInfo? monitor = null;
        var hasFrame = false;
        try
        {
            while (!_disposed)
            {
                if (!_helper.Secure || !_helper.Screen || _helper.Monitor is not { } wanted)
                {
                    capture?.Dispose();
                    capture = null;
                    Thread.Sleep(50);
                    continue;
                }
                if (capture == null || wanted != monitor)
                {
                    capture?.Dispose();
                    capture = null;
                    hasFrame = false;
                    monitor = wanted;
                    try
                    {
                        capture = ScreenCaptureFactory.Create(wanted);
                    }
                    catch (Exception ex)
                    {
                        Log.Info("Güvenli masaüstü yakalanamadı: " + ex.Message);
                        Thread.Sleep(200);
                        continue;
                    }
                }
                if (!_helper.Frames.WaitFree(50)) continue;
                switch (capture.Acquire(50))
                {
                    case CaptureResult.NewFrame:
                        if (_disposed) return;
                        _helper.Frames.TakeFull();
                        _helper.Frames.Write(_helper, capture);
                        hasFrame = true;
                        break;
                    case CaptureResult.NoChange when hasFrame && _helper.Frames.TakeFull():
                        _helper.Frames.Publish(_helper, capture.Width, capture.Height);
                        break;
                    case CaptureResult.Lost:
                        capture.Dispose();
                        capture = null;
                        Thread.Sleep(30);
                        break;
                }
            }
        }
        finally
        {
            capture?.Dispose();
        }
    }

    private void CursorLoop()
    {
        var tracker = new CursorTracker();
        var last = (X: int.MinValue, Y: 0, Visible: false);
        while (!_disposed)
        {
            Thread.Sleep(12);
            if (!_helper.Secure || !_helper.Screen || !tracker.Poll(out var x, out var y, out var visible, out var shape)) continue;
            if (shape != null)
            {
                var data = new byte[16 + shape.Pixels.Length];
                BitConverter.TryWriteBytes(data, shape.HotX);
                BitConverter.TryWriteBytes(data.AsSpan(4), shape.HotY);
                BitConverter.TryWriteBytes(data.AsSpan(8), shape.Width);
                BitConverter.TryWriteBytes(data.AsSpan(12), shape.Height);
                shape.Pixels.CopyTo(data, 16);
                _helper.Send(HelperOp.CursorShape, data);
            }
            if (last == (x, y, visible)) continue;
            last = (x, y, visible);
            var position = new byte[9];
            BitConverter.TryWriteBytes(position, x);
            BitConverter.TryWriteBytes(position.AsSpan(4), y);
            position[8] = visible ? (byte)1 : (byte)0;
            _helper.TrySend(HelperOp.CursorPosition, position);
        }
    }

    private void BarLoop()
    {
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        using var bar = new EndBar(_helper.Peer, _helper.Monitor);
        bar.EndRequested += () => _helper.Stop(hotkey: false);
        _ = bar.Handle;
        _bar = bar;
        if (_disposed) return;
        bar.SetClickThrough(!_helper.Arbiter.IsPanelInUse(Environment.TickCount64));
        Application.Run(bar);
        _bar = null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _input.CompleteAdding();
        _guard?.Dispose();
        try
        {
            _bar?.BeginInvoke(() => _bar?.Close());
        }
        catch (InvalidOperationException)
        {
        }
    }

    // ------------------------------------------------------------------ Masaüstü tutamaçları

    /// <summary>Bu iş parçacığını bağlamın masaüstüne bağlar. Tutamaç süreç boyunca açık kalır; kapatılırsa iş parçacığı masaüstünü yitirir.</summary>
    private void Attach()
    {
        var desktop = OpenDesktop(Name, 0, false, 0x10000000 /* GENERIC_ALL */);
        if (desktop == IntPtr.Zero || !SetThreadDesktop(desktop)) throw new Win32Exception();
    }

    private void AttachHook()
    {
        try
        {
            Attach();
        }
        catch (Win32Exception ex)
        {
            // Masaüstü o arada kapandı; bir sonraki yoklama yeni bağlam açar.
            Log.Error($"Kanca {Name} masaüstüne bağlanamadı", ex);
        }
    }

    /// <summary>Girişi alan masaüstünün adı: Default, Winlogon (UAC, kilit, Ctrl+Alt+Del) ya da ekran koruyucu.</summary>
    public static string? InputDesktopName()
    {
        var desktop = OpenInputDesktop(0, false, 0x0001 /* READOBJECTS */);
        if (desktop == IntPtr.Zero) return null;
        try
        {
            var name = new StringBuilder(256);
            return GetUserObjectInformation(desktop, 2 /* UOI_NAME */, name, name.Capacity * 2, out _) ? name.ToString() : null;
        }
        finally
        {
            CloseDesktop(desktop);
        }
    }

    [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr OpenInputDesktop(uint flags, bool inherit, uint access);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern IntPtr OpenDesktop(string name, uint flags, bool inherit, uint access);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool SetThreadDesktop(IntPtr desktop);
    [DllImport("user32.dll")] private static extern bool CloseDesktop(IntPtr desktop);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetUserObjectInformationW", SetLastError = true)]
    private static extern bool GetUserObjectInformation(IntPtr handle, int index, StringBuilder name, int size, out int needed);
}

/// <summary>
/// UAC, kilit ve Ctrl+Alt+Del ekranlarında üstte duran küçük şerit: kimin bağlı olduğunu gösterir ve oturumu sonlandırır. Destekçiye
/// gönderilen görüntüde yer almaz; destekçinin tıklamaları altına geçer.
/// </summary>
internal sealed class EndBar : Form
{
    private readonly string _text;
    private readonly float _scale;
    private readonly Font _font;
    private Rectangle _button;
    private bool _hover;
    private IntPtr _hwnd;

    public event Action? EndRequested;

    private int S(float value) => (int)Math.Round(value * _scale);

    public EndBar(string peer, MonitorInfo? monitor)
    {
        _text = $"{peer} bağlı · Ctrl+Alt+K";
        var screen = Screen.AllScreens.FirstOrDefault(s => s.DeviceName == monitor?.DeviceName) ?? Screen.PrimaryScreen ?? Screen.AllScreens[0];
        _scale = Prompt.DpiOf(screen) / 96f;
        AutoScaleMode = AutoScaleMode.None;
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = false;
        TopMost = true;
        DoubleBuffered = true;
        Text = "NetWorkers oturumu";
        BackColor = Color.FromArgb(0x20, 0x22, 0x26);
        _font = new Font("Segoe UI", 13 * _scale, FontStyle.Regular, GraphicsUnit.Pixel);
        var width = TextRenderer.MeasureText(_text, _font).Width;
        ClientSize = new Size(S(16) + width + S(12) + S(96) + S(8), S(44));
        _button = new Rectangle(ClientSize.Width - S(104), S(7), S(96), S(30));
        Location = new Point(screen.Bounds.X + (screen.Bounds.Width - Width) / 2, screen.Bounds.Y + S(10));
        MouseMove += (_, e) => SetHover(_button.Contains(e.Location));
        MouseLeave += (_, _) => SetHover(false);
        MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left && _button.Contains(e.Location)) EndRequested?.Invoke();
        };
    }

    private void SetHover(bool on)
    {
        if (_hover == on) return;
        _hover = on;
        Invalidate();
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= 0x08000000 | 0x00000080 | 0x00080000 | 0x00000008; // NOACTIVATE | TOOLWINDOW | LAYERED | TOPMOST
            return cp;
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        _hwnd = Handle;
        SetLayeredWindowAttributes(Handle, 0, 255, 2);
        SetWindowDisplayAffinity(Handle, 0x11 /* EXCLUDEFROMCAPTURE */);
        var round = 2;
        DwmSetWindowAttribute(Handle, 33, ref round, 4);
    }

    public void SetClickThrough(bool on)
    {
        // Kanca iş parçacığından da çağrılır.
        if (_hwnd == IntPtr.Zero) return;
        var style = GetWindowLongPtr(_hwnd, -20).ToInt64();
        var next = on ? style | 0x20 : style & ~0x20L;
        if (next != style) SetWindowLongPtr(_hwnd, -20, (IntPtr)next);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        TextRenderer.DrawText(g, _text, _font, new Rectangle(S(16), 0, _button.X - S(16), Height), Color.White,
            TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);
        using var path = PromptButton.Rounded(_button, S(5));
        using var brush = new SolidBrush(_hover ? Color.FromArgb(0xE0, 0x4A, 0x4A) : Color.FromArgb(0xC4, 0x2B, 0x2B));
        g.FillPath(brush, path);
        TextRenderer.DrawText(g, "Sonlandır", _font, _button, Color.White, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
    }

    [DllImport("user32.dll")] private static extern bool SetLayeredWindowAttributes(IntPtr hwnd, uint key, byte alpha, uint flags);
    [DllImport("user32.dll")] private static extern bool SetWindowDisplayAffinity(IntPtr hwnd, uint affinity);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern IntPtr GetWindowLongPtr(IntPtr hwnd, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] private static extern IntPtr SetWindowLongPtr(IntPtr hwnd, int index, IntPtr value);
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
}
