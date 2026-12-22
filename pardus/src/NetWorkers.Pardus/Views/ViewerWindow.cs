using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using NetWorkers.Core;
using NetWorkers.Platform;
using NetWorkers.Platform.X11;
using NetWorkers.Session;

namespace NetWorkers.Views;

/// <summary>
/// Destekçi penceresi: uzak ekran, araç çubuğu (ekran, kalite, dosyalar, sohbet, pano, ses), aktarımlar. Fare ve klavye
/// yalnızca destek alanın verdiği izinler ölçüsünde gönderilir (karar yine de karşı tarafta verilir).
/// </summary>
public sealed class ViewerWindow : Window
{
    private readonly ViewerSession _session;
    private readonly RemoteSurface _surface = new() { Focusable = true };
    private readonly TextBlock _status = Ui.Text("Görüntü bekleniyor…", 13, brush: Ui.Muted);
    private readonly Border _ownerBanner;
    private readonly ComboBox _monitors = new() { MinWidth = 170 };
    private readonly ChatWindow _chat;
    private readonly TransfersPanel _transfers;
    private readonly HashSet<(int Scan, bool Extended, int Vk)> _pressed = [];
    private readonly Border _side;
    private X11KeyboardGrab? _grab;
    private SessionPermissions _permissions;
    private bool _ownerActive;
    private bool _framePending;
    private bool _closingFromSession;
    private bool _pointerInside;
    private bool _windowActive = true;
    private bool _updatingMonitors;
    private string? _captureMessage;
    private string? _encoder;

    public ViewerWindow(ViewerSession session)
    {
        _session = session;
        _permissions = session.CurrentPermissions;
        Title = $"{session.Peer.Label} · NetWorkers";
        Icon = Ui.WindowIcon;
        Width = 1280;
        Height = 800;
        MinWidth = 640;
        MinHeight = 420;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        this.Bind(BackgroundProperty, this.GetResourceObservable("NwWindow"));

        _chat = new ChatWindow(session);
        _transfers = new TransfersPanel(session.Files);
        _side = new Border { Width = 300, Child = _transfers, IsVisible = false, BorderThickness = new Thickness(1, 0, 0, 0) };
        _side.Bind(Border.BorderBrushProperty, _side.GetResourceObservable("NwCardBorder"));
        _side.Bind(Border.BackgroundProperty, _side.GetResourceObservable("NwCard"));

        _ownerBanner = new Border
        {
            Background = Ui.FrameBlue,
            Padding = new Thickness(12, 6),
            IsVisible = false,
            Child = Ui.Text("Cihaz sahibi kendi klavye ve faresini kullanıyor: kontrol duraklatıldı. Mavi imleç yalnızca konumunuzu gösterir.", 13, FontWeight.Medium, Ui.White, wrap: true),
        };

        Content = BuildLayout();
        WireSession();
        WireInput();

        Opened += (_, _) =>
        {
            StartKeyboardGrab();
            _surface.Focus();
        };
        Activated += (_, _) => _windowActive = true;
        Deactivated += (_, _) =>
        {
            // Klavye yakalaması pencere yöneticisine "odak kaybı" gibi görünür; yakalama sürerken bu yok sayılır.
            if (_grab?.IsGrabbed == true) return;
            _windowActive = false;
            ReleaseKeys();
        };
    }

    private Control BuildLayout()
    {
        _monitors.SelectionChanged += (_, _) =>
        {
            if (!_updatingMonitors && _monitors.SelectedIndex >= 0) _session.SelectMonitor(_monitors.SelectedIndex);
        };
        var quality = Ui.Combo<VideoQuality>([(VideoQuality.Smooth, "Akıcı"), (VideoQuality.Balanced, "Dengeli"), (VideoQuality.High, "Yüksek kalite")],
            App.Settings.Quality, q => _session.SetQuality(q));

        var sendFiles = Ui.Button("Dosya gönder", () => _ = PickAndSendAsync(folders: false));
        var sendFolder = Ui.Button("Klasör gönder", () => _ = PickAndSendAsync(folders: true));
        var remote = Ui.Button("Uzak dosyalar", () => new RemoteFilesWindow(_session.Files, _session.Peer.Label).Show(this));
        var transfers = Ui.Button("Aktarımlar", () => _side.IsVisible = !_side.IsVisible);
        var chat = new ChatButton(_chat);
        var clipboard = new ToggleButton { Content = "Pano", IsChecked = true, Padding = new Thickness(12, 7), CornerRadius = new CornerRadius(8) };
        ToolTip.SetTip(clipboard, "Panomu paylaş (destek alan izin verdiyse)");
        clipboard.IsCheckedChanged += (_, _) => _session.ShareClipboard = clipboard.IsChecked == true;
        var mute = new ToggleButton { Content = "Sesi kapat", Padding = new Thickness(12, 7), CornerRadius = new CornerRadius(8) };
        mute.IsCheckedChanged += (_, _) => _session.Audio.Muted = mute.IsChecked == true;
        var mic = new ToggleButton { Content = "Mikrofon", Padding = new Thickness(12, 7), CornerRadius = new CornerRadius(8) };
        ToolTip.SetTip(mic, "Mikrofonumu karşıya gönder (destek alan izin verdiyse)");
        mic.IsCheckedChanged += (_, _) => _session.ApplyAudioSources(false, mic.IsChecked == true);
        var fullscreen = Ui.Button("Tam ekran", () => WindowState = WindowState == WindowState.FullScreen ? WindowState.Normal : WindowState.FullScreen);
        var end = Ui.Button("Bitir", () => _session.End(), Ui.Danger);

        var peer = Ui.V(0, Ui.Text(_session.Peer.Label, 14, FontWeight.SemiBold), Ui.Text("Bağlantı kodu " + _session.Peer.SessionCode, 11, brush: Ui.Muted));
        peer.VerticalAlignment = VerticalAlignment.Center;
        peer.Margin = new Thickness(0, 0, 8, 0);
        // Dar ekranlarda (1280 px tahta) araçlar alt satıra kayabilir; kişi adı solda, "Bitir" sağda sabit kalır.
        var tools = new WrapPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        foreach (var c in new Control[] { _monitors, quality, sendFiles, sendFolder, remote, transfers, chat, clipboard, mute, mic, fullscreen })
        {
            c.Margin = new Thickness(0, 2, 6, 2);
            c.VerticalAlignment = VerticalAlignment.Center;
            tools.Children.Add(c);
        }
        end.Margin = new Thickness(6, 2, 0, 2);
        end.VerticalAlignment = VerticalAlignment.Top;
        var row = new DockPanel();
        DockPanel.SetDock(peer, Dock.Left);
        DockPanel.SetDock(end, Dock.Right);
        row.Children.Add(peer);
        row.Children.Add(end);
        row.Children.Add(tools);
        var toolbar = new Border { Padding = new Thickness(10, 6), Child = Ui.V(4, row, _status) };
        toolbar.Bind(Border.BackgroundProperty, toolbar.GetResourceObservable("NwCard"));

        var root = new DockPanel();
        DockPanel.SetDock(toolbar, Dock.Top);
        root.Children.Add(toolbar);
        DockPanel.SetDock(_ownerBanner, Dock.Top);
        root.Children.Add(_ownerBanner);
        DockPanel.SetDock(_side, Dock.Right);
        root.Children.Add(_side);
        root.Children.Add(_surface);

        DragDrop.SetAllowDrop(_surface, true);
        _surface.AddHandler(DragDrop.DropEvent, (_, e) =>
        {
            var paths = e.Data.GetFiles()?.Select(f => f.TryGetLocalPath()).OfType<string>().ToList();
            if (paths is { Count: > 0 }) SendPaths(paths);
        });
        return root;
    }

    private void WireSession()
    {
        var s = _session;
        s.Exchange.FramePublished += () =>
        {
            if (_framePending) return;
            _framePending = true;
            Dispatcher.UIThread.Post(() =>
            {
                _framePending = false;
                if (_surface.Present(s.Exchange) && _captureMessage == null) UpdateStatus();
            }, DispatcherPriority.Render);
        };
        s.PermissionsChanged += p => Dispatcher.UIThread.Post(() =>
        {
            _permissions = p;
            if (!p.Keyboard) ReleaseKeys();
            UpdateCursor();
            UpdateStatus();
        });
        s.MonitorsChanged += m => Dispatcher.UIThread.Post(() =>
        {
            _updatingMonitors = true;
            _monitors.Items.Clear();
            foreach (var e in m.Monitors) _monitors.Items.Add($"{e.Name} · {e.Width}×{e.Height}");
            _monitors.SelectedIndex = Math.Clamp(m.Current, 0, Math.Max(0, m.Monitors.Count - 1));
            _monitors.IsVisible = m.Monitors.Count > 1;
            _updatingMonitors = false;
            if (m.Monitors.ElementAtOrDefault(m.Current) is { } current)
            {
                _surface.RemoteWidth = current.Width;
                _surface.RemoteHeight = current.Height;
                _surface.InvalidateVisual();
            }
        });
        s.CaptureStateChanged += (message, encoder) => Dispatcher.UIThread.Post(() =>
        {
            _captureMessage = message;
            _encoder = encoder ?? _encoder;
            UpdateStatus();
        });
        s.CursorMoved += (x, y, visible) => Dispatcher.UIThread.Post(() => _surface.SetCursorPosition(x, y, visible));
        s.CursorChanged += image => Dispatcher.UIThread.Post(() =>
        {
            _surface.SetCursorShape(image);
            UpdateCursor();
        });
        s.OwnerActiveChanged += active => Dispatcher.UIThread.Post(() =>
        {
            _ownerActive = active;
            _ownerBanner.IsVisible = active;
            if (active) ReleaseKeys();
            else
            {
                _surface.SetBluePointer(null);
                _session.SendPointerHint(0, 0, false);
            }
            UpdateCursor();
        });
        s.Audio.Problem += message => Dispatcher.UIThread.Post(() => _status.Text = message);
        s.Files.Activity += message => Dispatcher.UIThread.Post(() => _status.Text = message);
        s.Files.TransferAdded += _ => Dispatcher.UIThread.Post(() => _side.IsVisible = true);
    }

    private void UpdateStatus()
    {
        if (_captureMessage != null)
        {
            _status.Text = _captureMessage;
            _status.Foreground = Ui.Warning;
            return;
        }
        _status.Foreground = Ui.Muted;
        var parts = new List<string>();
        if (!_surface.HasFrame) parts.Add("Görüntü bekleniyor…");
        if (!_permissions.Mouse && !_permissions.Keyboard) parts.Add("Yalnızca izleme (klavye ve fare izni yok)");
        else if (!_permissions.Mouse) parts.Add("Fare izni yok");
        else if (!_permissions.Keyboard) parts.Add("Klavye izni yok");
        if (_grab != null && _permissions.Keyboard)
            parts.Add(_grab.IsGrabbed ? "Klavye karşı tarafta (Alt+Tab dahil). Bırakmak için imleci pencereden çıkarın." : "Klavyeyi karşıya vermek için uzak ekrana tıklayın.");
        if (_encoder != null) parts.Add(_encoder);
        _status.Text = string.Join(" · ", parts);
    }

    private void UpdateCursor()
    {
        // Fare izni varken yerel imleç gizlenir; yerine uzak imleç (ya da cihaz sahibi kullanırken mavi imleç) çizilir.
        var hide = _permissions.Mouse && (_ownerActive || _surface.HasFrame);
        _surface.Cursor = hide ? new Cursor(StandardCursorType.None) : Cursor.Default;
    }

    // ------------------------------------------------------------------ Fare

    private void WireInput()
    {
        _surface.PointerEntered += (_, _) =>
        {
            _pointerInside = true;
            if (_windowActive && _grab != null) _grab.Wanted = _permissions.Keyboard;
        };
        _surface.PointerExited += (_, _) =>
        {
            _pointerInside = false;
            if (_grab != null) _grab.Wanted = false;
            if (_ownerActive)
            {
                _surface.SetBluePointer(null);
                _session.SendPointerHint(0, 0, false);
            }
        };
        _surface.PointerMoved += (_, e) =>
        {
            if (!_permissions.Mouse) return;
            var p = _surface.ToRemote(e.GetPosition(_surface), clamp: true);
            if (p is not { } remote) return;
            if (_ownerActive)
            {
                _surface.SetBluePointer(remote);
                _session.SendPointerHint(remote.X, remote.Y, true);
                return;
            }
            _session.SendMouseMove(remote.X, remote.Y);
        };
        _surface.PointerPressed += (_, e) =>
        {
            _windowActive = true;
            _surface.Focus();
            if (_grab != null && _permissions.Keyboard) _grab.Wanted = true;
            if (!_permissions.Mouse || _ownerActive) return;
            var point = e.GetCurrentPoint(_surface);
            if (_surface.ToRemote(point.Position) is not { } remote) return;
            var button = point.Properties.PointerUpdateKind switch
            {
                PointerUpdateKind.LeftButtonPressed => 0,
                PointerUpdateKind.RightButtonPressed => 1,
                PointerUpdateKind.MiddleButtonPressed => 2,
                PointerUpdateKind.XButton1Pressed => 3,
                PointerUpdateKind.XButton2Pressed => 4,
                _ => -1,
            };
            if (button >= 0) _session.SendMouseButton(button, true, remote.X, remote.Y);
            e.Handled = true;
        };
        _surface.PointerReleased += (_, e) =>
        {
            if (!_permissions.Mouse) return;
            var point = e.GetCurrentPoint(_surface);
            var remote = _surface.ToRemote(point.Position, clamp: true) ?? (0, 0);
            var button = point.Properties.PointerUpdateKind switch
            {
                PointerUpdateKind.LeftButtonReleased => 0,
                PointerUpdateKind.RightButtonReleased => 1,
                PointerUpdateKind.MiddleButtonReleased => 2,
                PointerUpdateKind.XButton1Released => 3,
                PointerUpdateKind.XButton2Released => 4,
                _ => -1,
            };
            // Bırakma her zaman gönderilir: karşıda basılı düğme kalmasın.
            if (button >= 0) _session.SendMouseButton(button, false, remote.X, remote.Y);
            e.Handled = true;
        };
        _surface.PointerWheelChanged += (_, e) =>
        {
            if (!_permissions.Mouse || _ownerActive) return;
            if (Math.Abs(e.Delta.Y) > 0.001) _session.SendWheel((int)Math.Round(e.Delta.Y * 120), false);
            // Avalonia'da pozitif yatay değer sola; Windows'ta sağadır.
            if (Math.Abs(e.Delta.X) > 0.001) _session.SendWheel((int)Math.Round(-e.Delta.X * 120), true);
            e.Handled = true;
        };

        // X klavye yakalaması yoksa (Wayland, geliştirme) Avalonia'nın tuş olayları kullanılır.
        _surface.KeyDown += (_, e) => OnAvaloniaKey(e, up: false);
        _surface.KeyUp += (_, e) => OnAvaloniaKey(e, up: true);
    }

    // ------------------------------------------------------------------ Klavye

    private void StartKeyboardGrab()
    {
        if (!PlatformServices.IsX11) return;
        try
        {
            var handle = TryGetPlatformHandle();
            if (handle == null || handle.Handle == IntPtr.Zero) return;
            _grab = new X11KeyboardGrab(handle.Handle, (scan, extended, vk, up) => Dispatcher.UIThread.Post(() => OnKey(scan, extended, vk, up)));
            _grab.GrabChanged += _ => Dispatcher.UIThread.Post(() =>
            {
                if (_grab?.IsGrabbed != true) ReleaseKeys();
                UpdateStatus();
            });
            UpdateStatus();
        }
        catch (Exception ex)
        {
            Log.Info("Klavye yakalanamıyor: " + ex.Message);
            _grab = null;
        }
    }

    private void OnAvaloniaKey(KeyEventArgs e, bool up)
    {
        if (_grab?.IsGrabbed == true) return;
        var evdev = PhysicalKeys.ToEvdev(e.PhysicalKey);
        if (evdev == 0) return;
        var (scan, extended, vk) = KeyMap.FromEvdev(evdev);
        if (scan == 0 && vk == 0) return;
        OnKey(scan, extended, vk, up);
        e.Handled = true;
    }

    private void OnKey(int scan, bool extended, int vk, bool up)
    {
        if (!_permissions.Keyboard || _ownerActive)
        {
            if (!up) return;
        }
        if (up)
        {
            if (!_pressed.Remove((scan, extended, vk))) return;
        }
        else
        {
            _pressed.Add((scan, extended, vk));
        }
        _session.SendKey(scan, extended, vk, up);
    }

    /// <summary>Basılı gönderilmiş tuşları bırakır (odak kaybı, izin kapanması).</summary>
    private void ReleaseKeys()
    {
        foreach (var (scan, extended, vk) in _pressed.ToList()) _session.SendKey(scan, extended, vk, true);
        _pressed.Clear();
    }

    // ------------------------------------------------------------------ Dosyalar

    private async Task PickAndSendAsync(bool folders)
    {
        if (!_session.Files.CanSend)
        {
            _status.Text = "Destek alan dosya gönderimine izin vermiyor.";
            return;
        }
        var paths = new List<string>();
        if (folders)
        {
            var picked = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Gönderilecek klasör", AllowMultiple = true });
            paths.AddRange(picked.Select(f => f.TryGetLocalPath()).OfType<string>());
        }
        else
        {
            var picked = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = "Gönderilecek dosyalar", AllowMultiple = true });
            paths.AddRange(picked.Select(f => f.TryGetLocalPath()).OfType<string>());
        }
        if (paths.Count > 0) SendPaths(paths);
    }

    private void SendPaths(List<string> paths)
    {
        if (!_session.Files.CanSend)
        {
            _status.Text = "Destek alan dosya gönderimine izin vermiyor.";
            return;
        }
        _side.IsVisible = true;
        Task.Run(() => _session.Files.SendPaths(paths));
    }

    // ------------------------------------------------------------------ Kapanış

    public void CloseFromSession()
    {
        _closingFromSession = true;
        Close();
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);
        if (!_closingFromSession) _session.End();
    }

    protected override void OnClosed(EventArgs e)
    {
        _grab?.Dispose();
        _grab = null;
        _chat.CloseForReal();
        base.OnClosed(e);
    }
}
