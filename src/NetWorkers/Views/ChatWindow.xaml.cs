using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using NetWorkers.Services;
using NetWorkers.Session;

namespace NetWorkers.Views;

/// <summary>Sohbetteki bir satır.</summary>
public sealed record ChatLine(string Text, bool IsMine, DateTime Time)
{
    public string TimeText => Time.ToString("HH:mm");
}

/// <summary>
/// Yarı saydam, yüzer sohbet penceresi. Açıkken hep öndedir. Destek alan tarafında ekran yakalamaya girmez: destekçi karşının sohbet
/// penceresini görmez, kendisininkini kullanır. Pencere kapatılmaz, gizlenir; mesajlar oturum boyunca kalır.
/// </summary>
public partial class ChatWindow : Window
{
    private const int MaxLines = 500;

    private readonly RemoteSession _session;
    private readonly bool _hideFromCapture;
    private readonly Window? _owner;
    private readonly ObservableCollection<ChatLine> _lines = [];
    private bool _closing;
    private bool _placed;
    private bool _clickThrough;
    private int _unread;

    /// <summary>Okunmamış mesaj sayısı değişti.</summary>
    public event Action<int>? UnreadChanged;

    public ChatWindow(RemoteSession session, bool hideFromCapture, Window? owner)
    {
        InitializeComponent();
        _session = session;
        _hideFromCapture = hideFromCapture;
        _owner = owner;
        TitleText.Text = session.Peer.Label;
        Lines.ItemsSource = _lines;
        ApplyTheme();
        ThemeService.Changed += ApplyTheme;
        Closed += (_, _) => ThemeService.Changed -= ApplyTheme;
        session.ChatReceived += OnReceived;
        SourceInitialized += OnSourceInitialized;
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        var handle = new WindowInteropHelper(this).Handle;
        var style = GetWindowLongPtr(handle, GwlExStyle).ToInt64();
        SetWindowLongPtr(handle, GwlExStyle, new IntPtr(style | WsExToolWindow));
#if DEBUG
        if (Environment.GetEnvironmentVariable("NW_FRAME_CAPTURABLE") != "1")
#endif
        if (_hideFromCapture)
            SetWindowDisplayAffinity(handle, Environment.OSVersion.Version.Build >= 19041 ? WdaExcludeFromCapture : WdaMonitor);
        ClickThrough.Apply(handle, _clickThrough);
    }

    /// <summary>Destekçi kontrol ederken pencere tıklamaları ve imleci altındakine bırakır.</summary>
    public void SetClickThrough(bool on)
    {
        _clickThrough = on;
        ClickThrough.Apply(new WindowInteropHelper(this).Handle, on);
    }

    private void ApplyTheme()
    {
        Root.Background = new SolidColorBrush(ThemeService.IsDark ? Color.FromArgb(0xC8, 0x1F, 0x1F, 0x1F) : Color.FromArgb(0xD2, 0xF3, 0xF4, 0xF6));
    }

    public void Toggle()
    {
        if (IsVisible)
        {
            Hide();
            return;
        }
        if (!_placed)
        {
            _placed = true;
            // Sahip pencere bu noktada gösterilmiştir; tam ekran destekçi penceresinin de üstünde kalır.
            if (_owner is { IsVisible: true }) Owner = _owner;
            var area = SystemParameters.WorkArea;
            Left = area.Right - Width - 24;
            Top = area.Bottom - Height - 24;
        }
        Show();
        Activate();
        Input.Focus();
        SetUnread(0);
        ScrollToEnd();
    }

    /// <summary>Tam ekran uygulamalar öne geçerse yeniden en üste alır.</summary>
    public void KeepOnTop()
    {
        if (!IsVisible) return;
        SetWindowPos(new WindowInteropHelper(this).Handle, new IntPtr(-1), 0, 0, 0, 0, SwpNoActivate | SwpNoMove | SwpNoSize);
    }

    private void SetUnread(int count)
    {
        if (_unread == count) return;
        _unread = count;
        UnreadChanged?.Invoke(count);
    }

    private void OnReceived(string text) => Dispatcher.BeginInvoke(() =>
    {
        if (_closing) return;
        Add(new ChatLine(text, false, DateTime.Now));
        if (!IsVisible) SetUnread(_unread + 1);
    });

    private void Add(ChatLine line)
    {
        if (_lines.Count >= MaxLines) _lines.RemoveAt(0);
        _lines.Add(line);
        ScrollToEnd();
    }

    private void ScrollToEnd() => Dispatcher.BeginInvoke(Scroller.ScrollToEnd, System.Windows.Threading.DispatcherPriority.Background);

    private void Send()
    {
        var text = Input.Text.Trim();
        if (text.Length == 0) return;
        _session.SendChat(text);
        Add(new ChatLine(text, true, DateTime.Now));
        Input.Text = "";
        Input.Focus();
    }

    private void OnSendClicked(object sender, RoutedEventArgs e) => Send();

    private void OnInputKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        Send();
    }

    private void OnHideClicked(object sender, RoutedEventArgs e) => Hide();

    private void OnDragStart(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) return;
        try
        {
            DragMove();
        }
        catch (InvalidOperationException)
        {
            // Düğme bu arada bırakıldıysa.
        }
    }

    /// <summary>Oturum bitti: pencere gerçekten kapanır.</summary>
    public void CloseForGood()
    {
        _closing = true;
        _session.ChatReceived -= OnReceived;
        Close();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_closing)
        {
            e.Cancel = true;
            Hide();
            return;
        }
        base.OnClosing(e);
    }

    private const int GwlExStyle = -20;
    private const long WsExToolWindow = 0x80;
    private const uint WdaMonitor = 0x01;
    private const uint WdaExcludeFromCapture = 0x11;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoActivate = 0x0010;

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern IntPtr GetWindowLongPtr(IntPtr hwnd, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] private static extern IntPtr SetWindowLongPtr(IntPtr hwnd, int index, IntPtr value);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] private static extern bool SetWindowDisplayAffinity(IntPtr hwnd, uint affinity);
}
