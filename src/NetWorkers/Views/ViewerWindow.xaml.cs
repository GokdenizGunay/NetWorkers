using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using NetWorkers.Controls;
using NetWorkers.Core;
using NetWorkers.Input;
using NetWorkers.Media;
using NetWorkers.Services;
using NetWorkers.Session;
using Wpf.Ui.Controls;

namespace NetWorkers.Views;

/// <summary>
/// Destekçinin görüntüleme penceresi. Kareler çözücü iş parçacığında hazırlanır; arayüz yalnızca en son kareyi kopyalar. Fare hareketi anında
/// yerel olarak çizilir, böylece imleç ağ gecikmesini hissettirmez.
/// </summary>
public partial class ViewerWindow : FluentWindow
{
    private const int LocalCursorHoldMs = 400;

    private readonly ViewerSession _session;
    private readonly DispatcherTimer _statsTimer;
    private readonly DispatcherTimer _toastTimer;
    private readonly ViewerKeyboardHook _keyboard;
    private readonly ChatWindow _chat;
    private bool _ownerActive;
    private bool _pickingFolder;
    private readonly HashSet<(int Scan, bool Extended, int Vk)> _pressed = [];
    private IntPtr _handle;
    private WriteableBitmap? _bitmap;
    private int _renderQueued;
    private bool _firstFrame = true;
    private bool _loadingMonitors;
    private bool _speakerOn = true;
    private bool _micOn;
    private bool _permissionsKnown;
    private bool _closingFromSession;
    private SessionPermissions _permissions = new();
    private string? _captureMessage;
    private string? _encoder;
    private long _lastFrames;
    private long _lastBytes;
    private int _cursorHotX;
    private int _cursorHotY;
    private int _remoteX;
    private int _remoteY;
    private bool _remoteVisible;
    private bool _pointerInside;
    private long _lastLocalMove;
    private int _monitorWidth = 1920;
    private int _monitorHeight = 1080;
    private readonly TranslateTransform _cursorOffset = new();
    private readonly TranslateTransform _blueOffset = new();
    private long _pendingCursor;
    private int _cursorQueued;

    // Tam ekran
    private bool _fullscreen;
    private WindowPlacement _restorePlacement;

    public ViewerWindow(ViewerSession session)
    {
        InitializeComponent();
        _session = session;
        Title = $"{session.Peer.Label} – NetWorkers";
        TitleBar.Title = $"{session.Peer.Label} · Bağlantı kodu: {session.Peer.SessionCode}";
        QualityBox.SelectedIndex = (int)App.Settings.Quality;
        UpdateClipboardButton();

        session.Exchange.FramePublished += OnFramePublished;
        session.PermissionsChanged += p => Dispatcher.BeginInvoke(() => OnPermissions(p));
        session.MonitorsChanged += m => Dispatcher.BeginInvoke(() => OnMonitors(m));
        session.CaptureStateChanged += (message, encoder) => Dispatcher.BeginInvoke(() => OnCaptureState(message, encoder));
        RemoteCursor.RenderTransform = _cursorOffset;
        session.CursorMoved += OnCursorMoved;
        BlueHost.RenderTransform = _blueOffset;
        BluePointer.Width = BluePointer.Height = BlueCursors.Size;
        BluePointer.Opacity = BlueCursors.Opacity;
        BluePointer.Source = BlueCursors.Arrow;
        session.CursorChanged += image => Dispatcher.BeginInvoke(() => OnCursorShape(image));
        session.Audio.Problem += text => Dispatcher.BeginInvoke(() => ShowToast(text));
        session.Files.TransferAdded += info => Dispatcher.BeginInvoke(() =>
        {
            Transfers.Items2.Insert(0, info);
            TransfersPanel.Visibility = Visibility.Visible;
        });
        session.Files.Activity += text => Dispatcher.BeginInvoke(() => ShowToast(text));
        Transfers.CancelRequested += info => session.Files.Cancel(info);

        _chat = new ChatWindow(session, hideFromCapture: false, owner: this);
        _chat.UnreadChanged += ChatToggle.SetUnread;
        ChatToggle.Click += (_, _) => _chat.Toggle();
        session.OwnerActiveChanged += active => Dispatcher.BeginInvoke(() => OnOwnerActive(active));

        _keyboard = new ViewerKeyboardHook(() => _handle, () => _permissions.Keyboard && !Dialogs.IsOpen, OnHookKey);

        _statsTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher) { Interval = TimeSpan.FromSeconds(1) };
        _statsTimer.Tick += (_, _) => UpdateStats();
        _statsTimer.Start();
        _toastTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher) { Interval = TimeSpan.FromSeconds(4) };
        _toastTimer.Tick += (_, _) =>
        {
            _toastTimer.Stop();
            Anim.FadeOut(Toast, toY: 6, ms: 200);
        };

        SourceInitialized += (_, _) =>
        {
            ThemeService.UpdateWindow(this);
            _handle = new WindowInteropHelper(this).Handle;
            HwndSource.FromHwnd(_handle)?.AddHook(WndProc);
            FileDropTarget.Enable(_handle, SendPaths);
            _keyboard.Start();
        };
        Deactivated += (_, _) => ReleasePressedKeys();
        OnPermissions(_permissions);
    }

    // ------------------------------------------------------------------ Görüntü

    private void OnFramePublished()
    {
        // Arayüz yetişemezse kareler birikmesin: aynı anda tek bir çizim kuyrukta olur.
        if (Interlocked.Exchange(ref _renderQueued, 1) == 0)
            Dispatcher.BeginInvoke(DispatcherPriority.Render, RenderFrame);
    }

    private void RenderFrame()
    {
        Interlocked.Exchange(ref _renderQueued, 0);
        _session.Exchange.TryRead(CopyToBitmap);
        if (_firstFrame && _bitmap != null)
        {
            _firstFrame = false;
            UpdateStatePanel();
        }
    }

    private void CopyToBitmap(IntPtr bgra, int width, int height)
    {
        if (_bitmap == null || _bitmap.PixelWidth != width || _bitmap.PixelHeight != height)
        {
            _bitmap = new WriteableBitmap(width, height, 96, 96, PixelFormats.Bgr32, null);
            Video.Source = _bitmap;
        }
        _bitmap.WritePixels(new Int32Rect(0, 0, width, height), bgra, width * height * 4, width * 4);
    }

    private void OnMonitors(MonitorListPacket list)
    {
        _loadingMonitors = true;
        MonitorBox.ItemsSource = list.Monitors;
        MonitorBox.SelectedItem = list.Monitors.FirstOrDefault(m => m.Index == list.Current);
        MonitorBox.Visibility = list.Monitors.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        _loadingMonitors = false;
        if (MonitorBox.SelectedItem is MonitorEntry current) SetSurfaceSize(current.Width, current.Height);
    }

    private void SetSurfaceSize(int width, int height)
    {
        _monitorWidth = width;
        _monitorHeight = height;
        Surface.Width = width;
        Surface.Height = height;
        Video.Width = width;
        Video.Height = height;
    }

    private void OnMonitorSelected(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingMonitors || MonitorBox.SelectedItem is not MonitorEntry monitor) return;
        _session.SelectMonitor(monitor.Index);
    }

    private void OnQualitySelected(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded) return;
        var quality = (VideoQuality)QualityBox.SelectedIndex;
        App.Settings.Quality = quality;
        _session.SetQuality(quality);
    }

    private void OnCaptureState(string? message, string? encoder)
    {
        _captureMessage = message;
        if (encoder != null) _encoder = encoder;
        UpdateStatePanel();
    }

    private void UpdateStatePanel()
    {
        if (_captureMessage != null)
        {
            StateText.Text = _captureMessage;
            StateSpinner.Visibility = Visibility.Collapsed;
            StatePanel.Visibility = Visibility.Visible;
        }
        else if (_firstFrame)
        {
            StateText.Text = "Görüntü bekleniyor…";
            StateSpinner.Visibility = Visibility.Visible;
            StatePanel.Visibility = Visibility.Visible;
        }
        else
        {
            StatePanel.Visibility = Visibility.Collapsed;
        }
    }

    private void UpdateStats()
    {
        var frames = _session.FramesDecoded;
        var bytes = _session.VideoBytes;
        var fps = frames - _lastFrames;
        var mbps = (bytes - _lastBytes) * 8 / 1_000_000.0;
        _lastFrames = frames;
        _lastBytes = bytes;
        StatsText.Text = $"{fps} kare/sn · {mbps:0.0} Mbit/sn";
        StatsText.ToolTip = _encoder != null ? $"Kodlayıcı: {_encoder}" : null;
    }

    // ------------------------------------------------------------------ İzinler

    private void OnPermissions(SessionPermissions p)
    {
        var previous = _permissions;
        _permissions = p;
        // İlk izin paketi bir değişiklik değildir.
        if (IsLoaded && _permissionsKnown)
        {
            NotifyChange(previous.Keyboard, p.Keyboard, "Klavye erişimi");
            NotifyChange(previous.Mouse, p.Mouse, "Fare erişimi");
            NotifyChange(previous.Screen, p.Screen, "Ekran paylaşımı");
            NotifyChange(previous.SecureDesktop, p.SecureDesktop, "Güvenli masaüstüne erişim");
            if (previous.FilesFromSupporter != p.FilesFromSupporter || previous.FilesFromHost != p.FilesFromHost) ShowToast("Dosya aktarımı izni değişti.");
            if (previous.ClipboardFromHost != p.ClipboardFromHost || previous.ClipboardFromSupporter != p.ClipboardFromSupporter) ShowToast("Pano izni değişti.");
            if (previous.AudioFromHost != p.AudioFromHost || previous.AudioFromSupporter != p.AudioFromSupporter) ShowToast("Ses izni değişti.");
        }

        UpdateAccessText();
        _permissionsKnown = IsLoaded;
        SasButton.Visibility = p.SecureDesktop ? Visibility.Visible : Visibility.Collapsed;
        SasButton.IsEnabled = p.Keyboard;
        SendFileButton.IsEnabled = p.FilesFromSupporter;
        RemoteFilesButton.IsEnabled = p.FilesFromHost;
        SpeakerButton.IsEnabled = p.AudioFromHost;
        MicButton.IsEnabled = p.AudioFromSupporter;
        ClipButton.IsEnabled = p.ClipboardFromSupporter;
        UpdateCursorMode();
        ApplyMic();
        if (!p.Keyboard) ReleasePressedKeys();
        if (!p.Mouse) BlueHost.Visibility = Visibility.Collapsed;
    }

    private void UpdateAccessText()
    {
        AccessText.Text = _ownerActive
            ? "Cihaz sahibi kullanıyor, yalnızca izleme"
            : (_permissions.Keyboard, _permissions.Mouse) switch
            {
                (true, true) => "",
                (false, false) => "Yalnızca izleme",
                (true, false) => "Fare kapalı",
                _ => "Klavye kapalı",
            };
    }

    /// <summary>Cihaz sahibi araya girdi ya da 2 sn sonra kontrolü bıraktı.</summary>
    private void OnOwnerActive(bool active)
    {
        _ownerActive = active;
        UpdateAccessText();
        UpdateCursorMode();
        if (active) PlaceCursor(_remoteX, _remoteY, _remoteVisible);
        if (active && _pointerInside && _permissions.Mouse)
        {
            // Destekçi fareyi oynatmasa da mavi imleç olduğu yerde görünmeli.
            var at = Mouse.GetPosition(Surface);
            _session.SendPointerHint(Math.Clamp((int)at.X, 0, _monitorWidth - 1), Math.Clamp((int)at.Y, 0, _monitorHeight - 1), true);
            PlaceBlue();
        }
        else if (!active)
        {
            BlueHost.Visibility = Visibility.Collapsed;
        }
    }

    private void NotifyChange(bool before, bool after, string name)
    {
        if (before != after) ShowToast(after ? $"{name} açıldı." : $"{name} destek alan tarafından kapatıldı.");
    }

    private void ShowToast(string text)
    {
        ToastText.Text = text;
        Anim.FadeIn(Toast, fromY: 6, ms: 180);
        _toastTimer.Stop();
        _toastTimer.Start();
    }

    // ------------------------------------------------------------------ Fare

    private void UpdateCursorMode()
    {
        // Fare izni varken kendi imleci gizlenir; yerine uzak imlecin şekli, cihaz sahibi kullanırken de mavi imleç çizilir.
        Surface.Cursor = _permissions.Mouse && (_ownerActive || RemoteCursor.Source != null) ? Cursors.None : Cursors.Arrow;
    }

    private (int X, int Y) ToRemote(MouseEventArgs e)
    {
        var p = e.GetPosition(Surface);
        return (Math.Clamp((int)p.X, 0, _monitorWidth - 1), Math.Clamp((int)p.Y, 0, _monitorHeight - 1));
    }

    private void OnSurfaceMouseMove(object sender, MouseEventArgs e)
    {
        var (x, y) = ToRemote(e);
        _pointerInside = true;
        if (!_permissions.Mouse) return;
        if (_ownerActive)
        {
            _session.SendPointerHint(x, y, true);
            PlaceBlue();
            return;
        }
        _session.SendMouseMove(x, y);
        _lastLocalMove = Environment.TickCount64;
        PlaceCursor(x, y, true);
    }

    private void OnSurfaceMouseLeave(object sender, MouseEventArgs e)
    {
        _pointerInside = false;
        if (BlueHost.Visibility == Visibility.Visible)
        {
            BlueHost.Visibility = Visibility.Collapsed;
            _session.SendPointerHint(0, 0, false);
        }
    }

    /// <summary>Mavi imleci farenin olduğu yere koyar. Görüntüyle ölçeklenmez; pencere küçülse de aynı boyda kalır.</summary>
    private void PlaceBlue()
    {
        var at = Mouse.GetPosition(Viewport);
        var hot = BlueCursors.HotspotFor(BlueCursors.Size);
        _blueOffset.X = at.X - hot.X;
        _blueOffset.Y = at.Y - hot.Y;
        BlueHost.Visibility = Visibility.Visible;
    }

    private static int ButtonIndex(MouseButton button) => button switch
    {
        MouseButton.Left => 0,
        MouseButton.Right => 1,
        MouseButton.Middle => 2,
        MouseButton.XButton1 => 3,
        MouseButton.XButton2 => 4,
        _ => -1,
    };

    private void OnSurfaceMouseDown(object sender, MouseButtonEventArgs e)
    {
        Surface.Focus();
        if (!_permissions.Mouse) return;
        var (x, y) = ToRemote(e);
        Surface.CaptureMouse();
        _session.SendMouseButton(ButtonIndex(e.ChangedButton), true, x, y);
        e.Handled = true;
    }

    private void OnSurfaceMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_permissions.Mouse) return;
        var (x, y) = ToRemote(e);
        _session.SendMouseButton(ButtonIndex(e.ChangedButton), false, x, y);
        if (Mouse.LeftButton == MouseButtonState.Released && Mouse.RightButton == MouseButtonState.Released && Mouse.MiddleButton == MouseButtonState.Released)
            Surface.ReleaseMouseCapture();
        e.Handled = true;
    }

    private void OnSurfaceMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (!_permissions.Mouse) return;
        _session.SendWheel(e.Delta, false);
        e.Handled = true;
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        const int wmMouseHWheel = 0x020E;
        if (msg == wmMouseHWheel && _permissions.Mouse && _pointerInside)
        {
            _session.SendWheel((short)((wParam.ToInt64() >> 16) & 0xFFFF), true);
            handled = true;
        }
        return IntPtr.Zero;
    }

    /// <summary>Ağ iş parçacığında. Arayüz yetişemezse konumlar birikmez: yalnızca en günceli çizilir.</summary>
    private void OnCursorMoved(int x, int y, bool visible)
    {
        Volatile.Write(ref _pendingCursor, ((long)x << 32) | (uint)((y << 1) | (visible ? 1 : 0)));
        if (Interlocked.Exchange(ref _cursorQueued, 1) == 0)
            Dispatcher.BeginInvoke(DispatcherPriority.Input, ApplyPendingCursor);
    }

    private void ApplyPendingCursor()
    {
        Interlocked.Exchange(ref _cursorQueued, 0);
        var packed = Volatile.Read(ref _pendingCursor);
        var low = (int)packed;
        OnRemoteCursor((int)(packed >> 32), low >> 1, (low & 1) != 0);
    }

    private void OnRemoteCursor(int x, int y, bool visible)
    {
        _remoteX = x;
        _remoteY = y;
        _remoteVisible = visible;
        // Destekçi fareyi az önce oynattıysa yereldeki gecikmesiz konum geçerli; değilse (destek alan hareket ettiriyor) uzak konum.
        if (!_permissions.Mouse || _ownerActive || !_pointerInside || Environment.TickCount64 - _lastLocalMove > LocalCursorHoldMs)
            PlaceCursor(x, y, visible);
    }

    private void PlaceCursor(int x, int y, bool visible)
    {
        if (RemoteCursor.Source == null) return;
        // Dönüşüm yerleşim hesabı gerektirmez; yüksek fare hızında arayüzü yormaz.
        _cursorOffset.X = x - _cursorHotX;
        _cursorOffset.Y = y - _cursorHotY;
        RemoteCursor.Visibility = visible && _permissions.Screen ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnCursorShape(CursorImage image)
    {
        var bitmap = BitmapSource.Create(image.Width, image.Height, 96, 96, PixelFormats.Pbgra32, null, image.Pixels, image.Width * 4);
        bitmap.Freeze();
        RemoteCursor.Source = bitmap;
        _cursorHotX = image.HotX;
        _cursorHotY = image.HotY;
        UpdateCursorMode();
        PlaceCursor(_remoteX, _remoteY, _remoteVisible);
    }

    // ------------------------------------------------------------------ Klavye

    /// <summary>Kanca iş parçacığında çalışır: tuşu hemen kuyruğa ekler.</summary>
    private void OnHookKey(int scan, bool extended, int vk, bool up)
    {
        lock (_pressed)
        {
            if (up) _pressed.Remove((scan, extended, vk));
            else _pressed.Add((scan, extended, vk));
        }
        _session.SendKey(scan, extended, vk, up);
    }

    /// <summary>Pencere odağı kaybedince basılı kalan tuş karşıda takılı kalmasın.</summary>
    private void ReleasePressedKeys()
    {
        (int Scan, bool Extended, int Vk)[] keys;
        lock (_pressed)
        {
            keys = [.. _pressed];
            _pressed.Clear();
        }
        foreach (var (scan, extended, vk) in keys) _session.SendKey(scan, extended, vk, true);
    }

    // ------------------------------------------------------------------ Ses ve pano

    private void OnSpeakerClicked(object sender, RoutedEventArgs e)
    {
        _speakerOn = !_speakerOn;
        _session.Audio.Muted = !_speakerOn;
        SpeakerIcon.Symbol = _speakerOn ? SymbolRegular.Speaker224 : SymbolRegular.SpeakerMute24;
    }

    private void OnMicClicked(object sender, RoutedEventArgs e)
    {
        _micOn = !_micOn;
        ApplyMic();
    }

    private void ApplyMic()
    {
        var on = _micOn && _permissions.AudioFromSupporter;
        MicIcon.Symbol = on ? SymbolRegular.Mic24 : SymbolRegular.MicOff24;
        _session.ApplyAudioSources(false, on);
    }

    private void OnClipClicked(object sender, RoutedEventArgs e)
    {
        _session.ShareClipboard = !_session.ShareClipboard;
        UpdateClipboardButton();
    }

    private void UpdateClipboardButton()
    {
        ClipIcon.Symbol = _session.ShareClipboard ? SymbolRegular.ClipboardPaste24 : SymbolRegular.ClipboardError24;
        ClipButton.ToolTip = _session.ShareClipboard
            ? "Panonuz karşıya gönderiliyor (izin verildiyse). Kapatmak için tıklayın."
            : "Panonuz karşıya gönderilmiyor. Açmak için tıklayın.";
    }

    // ------------------------------------------------------------------ Dosyalar

    private void OnSendFileClicked(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Title = "Karşı cihaza gönderilecek dosyalar", Multiselect = true };
        if (dialog.ShowDialog(this) == true) SendPaths(dialog.FileNames);
    }

    /// <summary>Önce karşı cihazda nereye konulacağı seçilir. Eski sürümler ve Pardus seçimi desteklemez; orada varsayılan klasöre gider.</summary>
    private async void SendPaths(string[] paths)
    {
        if (!_permissions.FilesFromSupporter)
        {
            ShowToast("Destek alan dosya almaya izin vermiyor.");
            return;
        }
        if (_pickingFolder || paths.Length == 0) return;
        _pickingFolder = true;
        string? folder = null;
        try
        {
            if ((await _session.Files.ListRemoteAsync("", foldersOnly: true)).CanChooseFolder)
            {
                var view = new RemoteFilesView(_session.Files, pickFolder: true);
                Action? refresh = null;
                view.SelectionChanged += () => refresh?.Invoke();
                if (!await Dialogs.ShowAsync("Nereye gönderilsin?", view, "Gönder", "Vazgeç",
                        canSubmit: () => view.TargetFolder.Length > 0, bindRefresh: r => refresh = r, width: 640)) return;
                folder = view.TargetFolder;
            }
            else
            {
                ShowToast("Karşı cihaz klasör seçimini desteklemiyor.");
            }
        }
        finally
        {
            _pickingFolder = false;
            _session.Files.EndBrowse();
        }
        await Task.Run(() => _session.Files.SendPaths(paths, folder));
    }

    private async void OnRemoteFilesClicked(object sender, RoutedEventArgs e)
    {
        var view = new RemoteFilesView(_session.Files);
        Action? refresh = null;
        view.SelectionChanged += () => refresh?.Invoke();
        bool download;
        try
        {
            download = await Dialogs.ShowAsync("Uzak cihazdan dosya al", view, "İndir", "Kapat",
                canSubmit: () => view.HasSelection, bindRefresh: r => refresh = r, width: 640);
        }
        finally
        {
            _session.Files.EndBrowse();
        }
        if (download) _session.Files.RequestPull(view.SelectedPaths.ToList());
    }

    private void OnToggleTransfersClicked(object sender, RoutedEventArgs e) =>
        TransfersPanel.Visibility = TransfersPanel.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;

    private void OnCloseTransfersClicked(object sender, RoutedEventArgs e) => TransfersPanel.Visibility = Visibility.Collapsed;

    // ------------------------------------------------------------------ Tam ekran

    private void OnFullscreenClicked(object sender, RoutedEventArgs e) => SetFullscreen(!_fullscreen);

    private void SetFullscreen(bool on)
    {
        if (on == _fullscreen) return;
        _fullscreen = on;
        FullscreenIcon.Symbol = on ? SymbolRegular.FullScreenMinimize24 : SymbolRegular.FullScreenMaximize24;
        FullscreenLabel.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        var label = on ? "Tam ekrandan çık" : "Tam ekran";
        FullscreenButton.ToolTip = label;
        System.Windows.Automation.AutomationProperties.SetName(FullscreenButton, label);
        // Üst panel iki durumda da aynı yerdedir; tam ekranda yalnızca başlık çubuğu kalkar, görüntü panelin altından başlar.
        TitleBar.Visibility = on ? Visibility.Collapsed : Visibility.Visible;
        if (on)
        {
            // Konum Windows'tan alınır ve geri verilir: ekranı kaplamış pencerenin WPF'teki boyutlarıyla karışmaz, tam ekran kipi öncesindeki büyütülmüş hâl korunur.
            _restorePlacement = new WindowPlacement { Length = Marshal.SizeOf<WindowPlacement>() };
            GetWindowPlacement(_handle, ref _restorePlacement);
            WindowState = WindowState.Normal;
            WindowCornerPreference = WindowCornerPreference.DoNotRound;
            ResizeMode = ResizeMode.NoResize;
            Topmost = true;
            CoverCurrentMonitor();
        }
        else
        {
            Topmost = false;
            ResizeMode = ResizeMode.CanResize;
            WindowCornerPreference = WindowCornerPreference.Round;
            _restorePlacement.Length = Marshal.SizeOf<WindowPlacement>();
            SetWindowPlacement(_handle, ref _restorePlacement);
        }
    }

    private void CoverCurrentMonitor()
    {
        var monitor = MonitorFromWindow(_handle, 2 /* MONITOR_DEFAULTTONEAREST */);
        var info = new MonitorInfoNative { Size = Marshal.SizeOf<MonitorInfoNative>() };
        if (!GetMonitorInfo(monitor, ref info)) return;
        SetWindowPos(_handle, new IntPtr(-1), info.Left, info.Top, info.Right - info.Left, info.Bottom - info.Top, 0x0040 /* SWP_SHOWWINDOW */);
    }

    // ------------------------------------------------------------------ Kapanış

    private void OnSasClicked(object sender, RoutedEventArgs e)
    {
        _session.SendSecureAttention();
        Surface.Focus();
    }

    private void OnEndClicked(object sender, RoutedEventArgs e) => _session.End();

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_closingFromSession)
        {
            _closingFromSession = true;
            // Kapatma düğmesi oturumu sonlandırır; session.Ended kapanışı tamamlar.
            _session.End();
        }
        _chat.CloseForGood();
        _statsTimer.Stop();
        _toastTimer.Stop();
        _keyboard.Dispose();
        base.OnClosing(e);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowPlacement
    {
        public int Length, Flags, ShowCmd;
        public int MinX, MinY, MaxX, MaxY;
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfoNative
    {
        public int Size;
        public int Left, Top, Right, Bottom;
        public int WorkLeft, WorkTop, WorkRight, WorkBottom;
        public uint Flags;
    }

    [DllImport("user32.dll")] private static extern bool GetWindowPlacement(IntPtr hwnd, ref WindowPlacement placement);
    [DllImport("user32.dll")] private static extern bool SetWindowPlacement(IntPtr hwnd, ref WindowPlacement placement);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);
    [DllImport("user32.dll")] private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfoNative info);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
}
