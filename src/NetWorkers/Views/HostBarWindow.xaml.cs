using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using Microsoft.Win32;
using NetWorkers.Core;
using NetWorkers.Media;
using NetWorkers.Services;
using NetWorkers.Session;

namespace NetWorkers.Views;

/// <summary>
/// Destek alanın ekranının üstündeki panel: kırmızı "Sonlandır", mavi "Kontrolleri göster". Panelde yapılan her değişiklik anında uygulanır
/// ve destekçiye bildirilir. Pencere odak almaz; destekçinin tıklamaları buraya ulaşamaz (<see cref="Input.HostInputGuard"/>).
/// </summary>
public partial class HostBarWindow : Window
{
    private readonly HostSession _session;
    private readonly FrameOverlay _frame = new();
    private readonly ChatWindow _chat;
    private readonly DispatcherTimer _topmost;
    private MonitorInfo? _monitor;
    private bool _userMoved;
    private bool _closing;
    private bool _activitySeen;

    public HostBarWindow(HostSession session)
    {
        InitializeComponent();
        _session = session;
        PeerText.Text = $"{session.Peer.Label} bağlı";
        PeerText.ToolTip = session.Peer.Label;
        CodeText.Text = $"Ctrl+Alt+K ile her an sonlandırabilirsiniz · Bağlantı kodu: {session.Peer.SessionCode}";

        // Destek alanın sohbet penceresi ekran yakalamaya girmez: destekçi yalnızca kendisininkini görür.
        _chat = new ChatWindow(session, hideFromCapture: true, owner: null);
        _chat.UnreadChanged += ChatToggle.SetUnread;
        ChatToggle.Click += (_, _) => _chat.Toggle();
        session.OwnerActiveChanged += active => Dispatcher.BeginInvoke(() =>
            PeerText.Text = active ? "Kontrol sizde, destekçi izliyor" : $"{session.Peer.Label} bağlı");

        session.MonitorChanged += monitor => Dispatcher.BeginInvoke(() => OnMonitor(monitor));
        session.Files.TransferAdded += info => Dispatcher.BeginInvoke(() =>
        {
            Transfers.Items2.Insert(0, info);
            TransfersScroll.Visibility = Visibility.Visible;
            ShowControls(true);
        });
        session.Files.Activity += text => Dispatcher.BeginInvoke(() =>
        {
            ActivityText.Text = text;
            ActivityText.Visibility = Visibility.Visible;
            // İlk etkinlikte panel kendiliğinden açılır; destek alan kapatırsa her listelemede yeniden açılmaz.
            if (!_activitySeen) ShowControls(true);
            _activitySeen = true;
        });
        session.Audio.Problem += text => Dispatcher.BeginInvoke(() =>
        {
            ActivityText.Text = text;
            ActivityText.Visibility = Visibility.Visible;
        });
        Transfers.CancelRequested += info => session.Files.Cancel(info);

        SourceInitialized += OnSourceInitialized;
        SizeChanged += (_, _) => Reposition();

        _topmost = new DispatcherTimer(DispatcherPriority.Background, Dispatcher) { Interval = TimeSpan.FromSeconds(3) };
        _topmost.Tick += (_, _) =>
        {
            _frame.KeepOnTop();
            _chat.KeepOnTop();
            SetWindowPos(new WindowInteropHelper(this).Handle, HwndTopmost, 0, 0, 0, 0, SwpNoActivate | SwpNoMove | SwpNoSize);
        };
        _topmost.Start();
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        var handle = new WindowInteropHelper(this).Handle;
        var style = GetWindowLongPtr(handle, GwlExStyle).ToInt64();
        // Odak almaz (destek alanın o anki penceresi odağını korur) ve Alt+Tab listesinde görünmez.
        SetWindowLongPtr(handle, GwlExStyle, new IntPtr(style | WsExNoActivate | WsExToolWindow));
        // Panel yalnızca destek alana görünür; destekçinin görüntüsüne girmez. Eski Windows'ta WDA_MONITOR içeriği siyah gösterir.
        SetWindowDisplayAffinity(handle, Environment.OSVersion.Version.Build >= 19041 ? WdaExcludeFromCapture : WdaMonitor);
        // Panel yalnızca destek alana görünür; destekçinin görüntüsüne girmez.
        FileDropTarget.Enable(handle, SendPaths);
        OnMonitor(_session.CurrentMonitor ?? Monitors.List().First());
        Apply();
    }

    private void OnMonitor(MonitorInfo monitor)
    {
        if (_closing) return;
        _monitor = monitor;
        _userMoved = false;
        _frame.ShowOn(monitor);
        Reposition();
    }

    /// <summary>Paneli paylaşılan ekranın üst ortasına yerleştirir (fiziksel piksel).</summary>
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

    private void OnOpenFolderClicked(object sender, RoutedEventArgs e) => ShellView.OpenFolder(AppPaths.ReceivedFilesDir);

    /// <summary>Oturum bitti: çerçeve yumuşakça kaybolur, panel kapanır.</summary>
    public void CloseWithFade()
    {
        _closing = true;
        _topmost.Stop();
        _frame.Hide();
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
