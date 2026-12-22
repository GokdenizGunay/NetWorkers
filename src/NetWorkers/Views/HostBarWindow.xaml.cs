using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using Microsoft.Win32;
using NetWorkers.Controls;
using NetWorkers.Core;
using NetWorkers.Media;
using NetWorkers.Services;
using NetWorkers.Session;

namespace NetWorkers.Views;

/// <summary>
/// Destek alanın ekranının üstündeki panel: kırmızı "Sonlandır", mavi "Kontrolleri göster". Panelde yapılan her değişiklik anında uygulanır
/// ve destekçiye bildirilir. Pencere odak almaz. Destekçi kontrol ederken panel ve sohbet tıklamalara geçirgendir: destekçi görmediği
/// pencereye takılmaz, imleci de değişmez. Cihaz sahibi fareye ya da klavyeye dokunduğu anda yeniden tıklanabilir olurlar.
/// </summary>
public partial class HostBarWindow : Window
{
    private readonly HostSession _session;
    private readonly FrameOverlay _frame = new();
    private readonly ChatWindow _chat;
    private readonly BluePointerOverlay _bluePointer = new();
    private long _pendingPointer;
    private int _pointerQueued;
    private readonly DispatcherTimer _topmost;
    private MonitorInfo? _monitor;
    private bool _userMoved;
    private bool _closing;
    private bool _noticeShown;
    private bool _ownerActive;
    private bool _glowing;

    public HostBarWindow(HostSession session)
    {
        InitializeComponent();
        _session = session;
        PeerText.Text = $"{session.Peer.Label} bağlı";
        PeerText.ToolTip = session.Peer.Label;
        CodeText.Text = $"Bitirmek için Ctrl+Alt+K · Kod: {session.Peer.SessionCode}";

        // Destek alanın sohbet penceresi ekran yakalamaya girmez: destekçi yalnızca kendisininkini görür.
        _chat = new ChatWindow(session, hideFromCapture: true, owner: null);
        _chat.UnreadChanged += ChatToggle.SetUnread;
        ChatToggle.Click += (_, _) => _chat.Toggle();
        session.OwnerActiveChanged += active => Dispatcher.BeginInvoke(() =>
        {
            _ownerActive = active;
            PeerText.Text = active ? "Kontrol sizde, destekçi izliyor" : $"{session.Peer.Label} bağlı";
            UpdateStatusDot();
        });

        session.MonitorChanged += monitor => Dispatcher.BeginInvoke(() => OnMonitor(monitor));
        session.Files.TransferAdded += info => Dispatcher.BeginInvoke(() =>
        {
            ShowTransfer(info);
            ShowControls(true);
        });
        session.Files.Activity += text => Dispatcher.BeginInvoke(() =>
        {
            ActivityText.Text = text;
            ActivityText.Visibility = Visibility.Visible;
        });
        session.Files.BrowseChanged += text => Dispatcher.BeginInvoke(() => ShowNotice(text));
        session.PanelInUseChanged += _ => Dispatcher.BeginInvoke(UpdateClickThrough);
        session.PanelNeeded += OnPanelNeeded;
        session.SupporterPointer += OnSupporterPointer;
        session.Audio.Problem += text => Dispatcher.BeginInvoke(() =>
        {
            ActivityText.Text = text;
            ActivityText.Visibility = Visibility.Visible;
        });
        Received.CancelRequested += info => session.Files.Cancel(info);
        Sent.CancelRequested += info => session.Files.Cancel(info);

        if (!session.HasHelper)
        {
            SecureSwitch.IsChecked = false;
            SecureSwitch.IsEnabled = false;
            SecureRow.ToolTip = "Kullanılamıyor. NetWorkers'ı yeniden kurmayı deneyin.";
        }
        session.SecureDesktopChanged += allowed => Dispatcher.BeginInvoke(() => SecureSwitch.IsChecked = allowed);

        ApplyTheme();
        ThemeService.Changed += ApplyTheme;
        Closed += (_, _) =>
        {
            ThemeService.Changed -= ApplyTheme;
            App.Settings.PropertyChanged -= OnSettingChanged;
        };
        ShowHandover(App.Settings.HandoverSeconds);
        HandoverSlider.Value = App.Settings.HandoverSeconds;
        // Süre ana ekrandaki ayarlardan da değişebilir.
        App.Settings.PropertyChanged += OnSettingChanged;

        SourceInitialized += OnSourceInitialized;
        SizeChanged += (_, _) => Reposition();

        _topmost = new DispatcherTimer(DispatcherPriority.Background, Dispatcher) { Interval = TimeSpan.FromSeconds(3) };
        _topmost.Tick += (_, _) =>
        {
            _frame.KeepOnTop();
            _bluePointer.KeepOnTop();
            _chat.KeepOnTop();
            SetWindowPos(new WindowInteropHelper(this).Handle, HwndTopmost, 0, 0, 0, 0, SwpNoActivate | SwpNoMove | SwpNoSize);
        };
        _topmost.Start();
    }

    /// <summary>Hafif saydam zemin: arkadaki pencere sezilir, yazılar okunur kalır.</summary>
    private void ApplyTheme()
    {
        var brush = new SolidColorBrush(ThemeService.IsDark ? Color.FromArgb(0xE0, 0x1F, 0x1F, 0x1F) : Color.FromArgb(0xE6, 0xF3, 0xF4, 0xF6));
        brush.Freeze();
        BarRoot.Background = brush;
        Notice.Background = brush;
    }

    private void ShowHandover(int seconds) => HandoverText.Text = $"{seconds} sn";

    private void OnHandoverChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        var seconds = (int)Math.Round(e.NewValue);
        ShowHandover(seconds);
        if (IsLoaded) App.Settings.HandoverSeconds = seconds;
    }

    private void OnSettingChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(AppSettings.HandoverSeconds)) Dispatcher.BeginInvoke(() => HandoverSlider.Value = App.Settings.HandoverSeconds);
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        var handle = new WindowInteropHelper(this).Handle;
        var style = GetWindowLongPtr(handle, GwlExStyle).ToInt64();
        // Odak almaz (destek alanın o anki penceresi odağını korur) ve Alt+Tab listesinde görünmez.
        SetWindowLongPtr(handle, GwlExStyle, new IntPtr(style | WsExNoActivate | WsExToolWindow));
        // Panel yalnızca destek alana görünür; destekçinin görüntüsüne girmez. Eski Windows'ta WDA_MONITOR içeriği siyah gösterir.
#if DEBUG
        // Geliştirici paneli ekran görüntüsünde doğrulayabilsin.
        if (Environment.GetEnvironmentVariable("NW_FRAME_CAPTURABLE") != "1")
#endif
        SetWindowDisplayAffinity(handle, Environment.OSVersion.Version.Build >= 19041 ? WdaExcludeFromCapture : WdaMonitor);
        FileDropTarget.Enable(handle, SendPaths);
        OnMonitor(_session.CurrentMonitor ?? Monitors.List().First());
        Apply();
    }

    /// <summary>Ağ iş parçacığında. Arayüz yetişemezse konumlar birikmez: yalnızca en günceli uygulanır. Gizleme -1 ile gösterilir.</summary>
    private void OnSupporterPointer(int x, int y, bool visible)
    {
        Volatile.Write(ref _pendingPointer, visible ? ((long)x << 32) | (uint)y : -1);
        if (Interlocked.Exchange(ref _pointerQueued, 1) == 0)
            Dispatcher.BeginInvoke(DispatcherPriority.Input, ApplyPendingPointer);
    }

    private void ApplyPendingPointer()
    {
        Interlocked.Exchange(ref _pointerQueued, 0);
        if (_closing) return;
        var packed = Volatile.Read(ref _pendingPointer);
        if (packed < 0 || _monitor is not { } monitor) _bluePointer.Hide();
        else _bluePointer.MoveTo(monitor.X + (int)(packed >> 32), monitor.Y + (int)packed);
    }

    /// <summary>Kanca iş parçacığında: boştayken gelen tıklama, olay pencereye ulaşmadan önce paneli tıklanabilir yapar. Arayüz meşgulse beklemez.</summary>
    private void OnPanelNeeded(bool isClick)
    {
        var operation = Dispatcher.BeginInvoke(DispatcherPriority.Send, () => SetClickThrough(false));
        if (isClick) operation.Wait(TimeSpan.FromMilliseconds(30));
    }

    /// <summary>Yeşil: kontrol destekçide. Açık gri: kontrol sahibinde (o kullanıyor ya da destekçinin klavye ve fare izni kapalı); mavi çerçeve de görünmez.</summary>
    private void UpdateStatusDot()
    {
        var permissions = _session.CurrentPermissions;
        var supporter = !_ownerActive && (permissions.Mouse || permissions.Keyboard);
        StatusDot.Fill = supporter ? SupporterDot : OwnerDot;
        _frame.SetVisible(supporter);
        Glow(supporter);
    }

    /// <summary>Kontrol destekçideyken panelin çevresinde mavi dış ışıma, değilse olağan gölge.</summary>
    private void Glow(bool on)
    {
        if (_glowing == on) return;
        _glowing = on;
        var time = TimeSpan.FromMilliseconds(300);
        BarGlow.BeginAnimation(DropShadowEffect.ColorProperty, new ColorAnimation(on ? GlowColor : Colors.Black, time));
        BarGlow.BeginAnimation(DropShadowEffect.OpacityProperty, new DoubleAnimation(on ? 0.95 : 0.35, time));
        BarGlow.BeginAnimation(DropShadowEffect.BlurRadiusProperty, new DoubleAnimation(on ? 18 : 14, time));
        BarGlow.BeginAnimation(DropShadowEffect.ShadowDepthProperty, new DoubleAnimation(on ? 0 : 2, time));
    }

    /// <summary>Işıma katmanından panelin kapladığı alanı çıkarır; yalnızca dışarı taşan bölüm görünür.</summary>
    private void OnBarSizeChanged(object sender, SizeChangedEventArgs e)
    {
        var margin = BarRoot.Margin;
        var outer = new System.Windows.Rect(0, 0, e.NewSize.Width + margin.Left + margin.Right, e.NewSize.Height + margin.Top + margin.Bottom);
        var clip = new GeometryGroup { FillRule = FillRule.EvenOdd };
        clip.Children.Add(new RectangleGeometry(outer));
        clip.Children.Add(new RectangleGeometry(new System.Windows.Rect(margin.Left, margin.Top, e.NewSize.Width, e.NewSize.Height), 10, 10));
        clip.Freeze();
        GlowLayer.Clip = clip;
    }

    private static readonly SolidColorBrush SupporterDot = Frozen(0x2E, 0xCC, 0x71);
    private static readonly Color GlowColor = Color.FromRgb(0x1E, 0x8F, 0xFF);
    private static readonly SolidColorBrush OwnerDot = Frozen(0xC8, 0xCC, 0xD1);

    private static SolidColorBrush Frozen(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    private void UpdateClickThrough() => SetClickThrough(_session.CurrentPermissions.Mouse && !_session.PanelInUse);

    private void SetClickThrough(bool on)
    {
        if (_closing) return;
        ClickThrough.Apply(new WindowInteropHelper(this).Handle, on);
        _chat.SetClickThrough(on);
    }

    /// <summary>Destekçi dosyalara bakarken üstte kalan bildirim; null kaldırır.</summary>
    private void ShowNotice(string? text)
    {
        if (text == null)
        {
            if (_noticeShown) Anim.FadeOut(Notice, toY: -6, ms: 160);
            _noticeShown = false;
            return;
        }
        NoticeText.Text = text;
        if (!_noticeShown) Anim.FadeIn(Notice, fromY: -8, ms: 180);
        _noticeShown = true;
    }

    private void OnNoticeSettingsClicked(object sender, RoutedEventArgs e) => ShowControls(true);

    private void OnMonitor(MonitorInfo monitor)
    {
        if (_closing) return;
        _monitor = monitor;
        _userMoved = false;
        _frame.ShowOn(monitor);
        Reposition();
    }

    /// <summary>Paneli paylaşılan ekranın üst ortasına yerleştirir (fiziksel piksel). Üstteki boşluk pencerenin kendi saydam kenarıdır.</summary>
    private void Reposition()
    {
        if (_monitor is not { } monitor || _userMoved) return;
        var handle = new WindowInteropHelper(this).Handle;
        if (handle == IntPtr.Zero || !GetWindowRect(handle, out var rect)) return;
        var width = rect.Right - rect.Left;
        SetWindowPos(handle, HwndTopmost, monitor.X + (monitor.Width - width) / 2, monitor.Y, 0, 0, SwpNoActivate | SwpNoSize);
    }

    private void OnDragStart(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) return;
        _userMoved = true;
        try
        {
            DragMove();
        }
        catch (InvalidOperationException)
        {
            // Düğme bu arada bırakıldıysa.
        }
    }

    private void OnToggleClicked(object sender, RoutedEventArgs e) => ShowControls(ControlsPanel.Visibility != Visibility.Visible);

    private void ShowControls(bool show)
    {
        if (show == (ControlsPanel.Visibility == Visibility.Visible)) return;
        ControlsPanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        ToggleButton.Content = show ? "Kontrolleri gizle" : "Kontrolleri göster";
    }

    private void OnEndClicked(object sender, RoutedEventArgs e) => _session.End();

    private void OnSecureClicked(object sender, RoutedEventArgs e) => _session.SetSecureDesktop(SecureSwitch.IsChecked == true);

    private void OnChanged(object sender, RoutedEventArgs e) => Apply();

    private static ShareDirection Direction(bool? fromMe, bool? toMe) =>
        fromMe == true ? ShareDirection.HostToSupporter : toMe == true ? ShareDirection.SupporterToHost : ShareDirection.Both;

    /// <summary>Paneldeki seçimleri izinlere çevirip uygular.</summary>
    private void Apply()
    {
        var permissions = new SessionPermissions
        {
            Screen = ScreenSwitch.IsChecked == true,
            Keyboard = KeyboardSwitch.IsChecked == true,
            Mouse = MouseSwitch.IsChecked == true,
            Files = FilesSwitch.IsChecked == true,
            FilesDirection = Direction(FilesFromMe.IsChecked, FilesToMe.IsChecked),
            Clipboard = ClipSwitch.IsChecked == true,
            ClipboardDirection = Direction(ClipFromMe.IsChecked, ClipToMe.IsChecked),
            Audio = AudioSwitch.IsChecked == true,
            AudioDirection = Direction(AudioFromMe.IsChecked, AudioToMe.IsChecked),
        };

        FilesChoices.Visibility = permissions.Files ? Visibility.Visible : Visibility.Collapsed;
        ClipChoices.Visibility = permissions.Clipboard ? Visibility.Visible : Visibility.Collapsed;
        AudioChoices.Visibility = permissions.Audio ? Visibility.Visible : Visibility.Collapsed;
        AudioSources.Visibility = permissions.AudioFromHost ? Visibility.Visible : Visibility.Collapsed;
        SendButton.IsEnabled = permissions.FilesFromHost;

        _session.UpdatePermissions(permissions);
        UpdateClickThrough();
        UpdateStatusDot();
        if (!permissions.FilesFromHost) ShowNotice(null);
        _session.ApplyAudioSources(permissions.AudioFromHost && SystemAudioBox.IsChecked == true, permissions.AudioFromHost && MicBox.IsChecked == true);
    }

    private void OnSendFileClicked(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Title = "Destekçiye gönderilecek dosyalar", Multiselect = true };
        if (dialog.ShowDialog() == true) SendPaths(dialog.FileNames);
    }

    private void SendPaths(string[] paths)
    {
        if (_session.CurrentPermissions.FilesFromHost)
            Task.Run(() => _session.Files.SendPaths(paths));
    }

    /// <summary>Alınanlar kendi listesinde kalır; gönderilenler bitince listeden çıkar.</summary>
    private void ShowTransfer(TransferInfo info)
    {
        if (!info.IsOutgoing)
        {
            Received.Items2.Insert(0, info);
            ReceivedScroll.Visibility = Visibility.Visible;
            NoReceivedText.Visibility = Visibility.Collapsed;
            return;
        }
        Sent.Items2.Insert(0, info);
        SentScroll.Visibility = Visibility.Visible;
        info.PropertyChanged += OnSentChanged;
        if (!info.IsActive) RemoveSentLater(info);
    }

    private void OnSentChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(TransferInfo.IsActive) && sender is TransferInfo { IsActive: false } info) Dispatcher.BeginInvoke(() => RemoveSentLater(info));
    }

    private async void RemoveSentLater(TransferInfo info)
    {
        info.PropertyChanged -= OnSentChanged;
        await Task.Delay(TimeSpan.FromSeconds(5));
        Sent.Items2.Remove(info);
        if (Sent.Items2.Count == 0) SentScroll.Visibility = Visibility.Collapsed;
    }

    /// <summary>Oturum bitti: çerçeve yumuşakça kaybolur, panel kapanır.</summary>
    public void CloseWithFade()
    {
        _closing = true;
        _session.PanelNeeded -= OnPanelNeeded;
        _topmost.Stop();
        _frame.Hide();
        _bluePointer.Dispose();
        _chat.CloseForGood();
        Close();
    }

    private const uint WdaMonitor = 0x01;
    private const uint WdaExcludeFromCapture = 0x11;
    private const int GwlExStyle = -20;
    private const long WsExToolWindow = 0x80;
    private const long WsExNoActivate = 0x08000000;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoActivate = 0x0010;
    private static readonly IntPtr HwndTopmost = new(-1);

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left, Top, Right, Bottom;
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern IntPtr GetWindowLongPtr(IntPtr hwnd, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] private static extern IntPtr SetWindowLongPtr(IntPtr hwnd, int index, IntPtr value);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out Rect rect);
    [DllImport("user32.dll")] private static extern bool SetWindowDisplayAffinity(IntPtr hwnd, uint affinity);
}
