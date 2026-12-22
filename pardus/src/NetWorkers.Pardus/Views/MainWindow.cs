using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using NetWorkers.Core;
using NetWorkers.Net;
using NetWorkers.Platform;
using NetWorkers.Session;

namespace NetWorkers.Views;

/// <summary>Ana pencere: giriş, ağdaki cihazlar, ayarlar ve bilgi pencereleri.</summary>
public sealed class MainWindow : Window
{
    private readonly Grid _root = new();
    private readonly ContentControl _page = new();
    private readonly Panel _overlay = new() { IsVisible = false };
    private RemoteSession? _session;
    private Border? _sessionBanner;
    private CancellationTokenSource? _requestCts;

    public MainWindow()
    {
        Title = "NetWorkers";
        Icon = Ui.WindowIcon;
        Width = Math.Max(720, App.Settings.WindowWidth);
        Height = Math.Max(520, App.Settings.WindowHeight);
        MinWidth = 640;
        MinHeight = 480;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        this.Bind(BackgroundProperty, this.GetResourceObservable("NwWindow"));
        _root.Children.Add(_page);
        _overlay.Background = new SolidColorBrush(Color.Parse("#66000000"));
        _root.Children.Add(_overlay);
        Content = _root;
        SizeChanged += (_, e) =>
        {
            if (WindowState != WindowState.Normal) return;
            App.Settings.WindowWidth = e.NewSize.Width;
            App.Settings.WindowHeight = e.NewSize.Height;
        };
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);
        if (App.IsExiting) return;
        if (App.IsSignedIn && (App.Settings.RunInBackground || App.Sessions?.Active != null))
        {
            // Arka planda çalışmaya devam: gelen istekler alınır. Menüden yeniden açılınca pencere geri gelir.
            e.Cancel = true;
            Hide();
            if (!App.Settings.BackgroundHintShown)
            {
                App.Settings.BackgroundHintShown = true;
                Notifications.Show("NetWorkers arka planda çalışıyor",
                    "Gelen destek isteklerini almaya devam edeceksiniz. Pencereyi uygulama menüsünden yeniden açabilir, bildirim alanındaki simgeden tamamen kapatabilirsiniz.");
            }
            return;
        }
        e.Cancel = true;
        App.Instance.ExitApplication();
    }

    // ------------------------------------------------------------------ Giriş

    public void ShowLogin(string? reason)
    {
        CloseOverlay();
        var name = App.Settings.DisplayName;
        var returning = !string.IsNullOrWhiteSpace(name);
        var nameBox = new TextBox { Text = name, MaxLength = 32, Width = 300, IsVisible = !returning };
        var error = Ui.Text(reason ?? "", 13, brush: reason != null ? Ui.Danger : Ui.Muted, wrap: true);
        error.IsVisible = reason != null;
        error.MaxWidth = 340;
        var progress = new ProgressBar { IsIndeterminate = true, Width = 300, IsVisible = false };
        var greeting = Ui.Text(returning ? $"Tekrar hoşgeldin, {name}" : "Hoşgeldiniz", 20, FontWeight.SemiBold);
        greeting.HorizontalAlignment = HorizontalAlignment.Center;
        var sub = Ui.Text(returning ? "Ağa katılmak için devam edin." : "Ağdaki diğer cihazlar sizi bu adla görecek.", 13, brush: Ui.Muted, wrap: true);
        sub.HorizontalAlignment = HorizontalAlignment.Center;
        sub.TextAlignment = TextAlignment.Center;

        Button? go = null;
        Button? change = null;

        async void Continue()
        {
            var candidate = (nameBox.Text ?? "").Trim();
            if (NameRules.Validate(candidate) is { } invalid)
            {
                nameBox.IsVisible = true;
                error.Text = invalid;
                error.Foreground = Ui.Danger;
                error.IsVisible = true;
                return;
            }
            App.Settings.DisplayName = candidate;
            go!.IsEnabled = false;
            change!.IsVisible = false;
            nameBox.IsEnabled = false;
            progress.IsVisible = true;
            error.IsVisible = false;
            var result = await App.Instance.BeginSessionAsync();
            progress.IsVisible = false;
            go.IsEnabled = true;
            nameBox.IsEnabled = true;
            switch (result)
            {
                case PreflightResult.Ok:
                    App.Instance.CompleteSignIn();
                    break;
                case PreflightResult.NameTaken:
                    App.Instance.EndSignIn(null);
                    break;
            }
            if (result == PreflightResult.NameTaken)
            {
                // EndSignIn sayfayı yeniledi; uyarıyı yeni sayfada göster.
                ShowLogin($"\"{candidate}\" adı ağda başka bir cihazda kullanılıyor. Farklı bir ad seçin.");
            }
        }

        go = Ui.Button("Devam", Continue, primary: true, minWidth: 140);
        go.HorizontalAlignment = HorizontalAlignment.Center;
        change = Ui.Button("Adı değiştir", () =>
        {
            nameBox.IsVisible = true;
            change!.IsVisible = false;
            greeting.Text = "Adınızı değiştirin";
            nameBox.Focus();
        });
        change.IsVisible = returning;
        change.Background = Brushes.Transparent;
        change.HorizontalAlignment = HorizontalAlignment.Center;
        nameBox.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) Continue();
        };

        var logo = new Image { Source = Ui.Icon, Width = 72, Height = 72, HorizontalAlignment = HorizontalAlignment.Center };
        var title = Ui.Text("NetWorkers", 26, FontWeight.Bold);
        title.HorizontalAlignment = HorizontalAlignment.Center;
        var code = Ui.Text("Cihaz kodu: " + DeviceCode.Current, 12, brush: Ui.Muted);
        code.HorizontalAlignment = HorizontalAlignment.Center;
        var stack = Ui.V(12, logo, title, greeting, sub, nameBox, error, progress, go, change, code);
        foreach (var c in stack.Children) c.HorizontalAlignment = HorizontalAlignment.Center;
        var card = Ui.Card(stack, 32);
        card.HorizontalAlignment = HorizontalAlignment.Center;
        card.VerticalAlignment = VerticalAlignment.Center;
        card.MinWidth = 400;
        _page.Content = card;
        if (!returning) Dispatcher.UIThread.Post(() => nameBox.Focus());
        else Dispatcher.UIThread.Post(() => go.Focus());
    }

    // ------------------------------------------------------------------ Cihazlar

    public void ShowShell()
    {
        CloseOverlay();
        var me = App.Settings.DisplayName + PeerInfo.Tag(DeviceCode.Current);
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), Margin = new Thickness(20, 16, 20, 8) };
        var avatar = Ui.Avatar(Ui.Initials(App.Settings.DisplayName), App.Identity.Id, 44);
        header.Children.Add(avatar);
        var who = Ui.V(2, Ui.Text(me, 17, FontWeight.SemiBold), Ui.Text("Cihaz kodu: " + DeviceCode.Current, 12, brush: Ui.Muted));
        who.Margin = new Thickness(12, 0);
        who.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(who, 1);
        header.Children.Add(who);
        var role = Ui.Combo<SupportRole>(
            [(SupportRole.Both, "Destek verir ve alır"), (SupportRole.SupporterOnly, "Sadece destekçi"), (SupportRole.ReceiverOnly, "Sadece destek alıcı")],
            App.Settings.Role, r => App.Settings.Role = r);
        ToolTip.SetTip(role, "Durumunuz ağdaki diğer cihazlara duyurulur.");
        var settings = Ui.Button("Ayarlar", ShowSettings);
        var actions = Ui.H(8, role, settings);
        actions.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(actions, 2);
        header.Children.Add(actions);

        var list = new ItemsControl
        {
            ItemsSource = App.Peers?.Peers,
            ItemTemplate = new FuncDataTemplate<PeerInfo>((_, _) => BuildPeerRow(), supportsRecycling: false),
            Margin = new Thickness(20, 4, 20, 20),
        };
        var empty = Ui.V(8,
            Ui.Text("Ağda başka cihaz görünmüyor", 16, FontWeight.SemiBold),
            Ui.Text("Aynı ağdaki NetWorkers açık cihazlar burada otomatik olarak görünür. Görünmüyorsa iki cihazın da aynı ağda olduğundan "
                    + "ve güvenlik duvarının UDP 45464 ile TCP 45465 portlarına izin verdiğinden emin olun.", 13, brush: Ui.Muted, wrap: true),
            Ui.Button("Yeniden tara", () => _ = App.Peers?.RescanAsync()));
        empty.Margin = new Thickness(24);
        empty.MaxWidth = 560;
        empty.HorizontalAlignment = HorizontalAlignment.Left;

        void UpdateEmpty() => empty.IsVisible = App.Peers is not { Peers.Count: > 0 };
        if (App.Peers != null) App.Peers.Peers.CollectionChanged += (_, _) => UpdateEmpty();
        UpdateEmpty();

        var body = new DockPanel();
        var titleRow = Ui.Text("Ağdaki cihazlar", 14, FontWeight.SemiBold, Ui.Muted);
        titleRow.Margin = new Thickness(24, 8, 24, 4);
        DockPanel.SetDock(header, Dock.Top);
        body.Children.Add(header);

        if (PlatformServices.IsWayland)
        {
            var warn = Banner("Wayland oturumu algılandı. Ekran paylaşımı ve uzaktan kontrol için oturum açma ekranından \"Xorg\" / \"GNOME on Xorg\" oturumunu seçin. Başka cihazlara bağlanmak etkilenmez.", Ui.Warning);
            DockPanel.SetDock(warn, Dock.Top);
            body.Children.Add(warn);
        }

        _sessionBanner = Banner("", Ui.Accent);
        _sessionBanner.IsVisible = false;
        DockPanel.SetDock(_sessionBanner, Dock.Top);
        body.Children.Add(_sessionBanner);

        DockPanel.SetDock(titleRow, Dock.Top);
        body.Children.Add(titleRow);
        var scroll = new ScrollViewer { Content = Ui.V(0, empty, list) };
        body.Children.Add(scroll);
        _page.Content = body;
        OnSessionChanged(_session);
    }

    private static Border Banner(string text, IBrush color)
    {
        var t = Ui.Text(text, 13, FontWeight.Medium, Ui.White, wrap: true);
        return new Border { Background = color, CornerRadius = new CornerRadius(10), Padding = new Thickness(14, 10), Margin = new Thickness(20, 4, 20, 8), Child = t };
    }

    private Control BuildPeerRow()
    {
        var avatar = new Border { Width = 42, Height = 42, CornerRadius = new CornerRadius(21), Background = Ui.Accent };
        var initials = new TextBlock { Foreground = Ui.White, FontWeight = FontWeight.SemiBold, FontSize = 16, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        initials.Bind(TextBlock.TextProperty, new Binding(nameof(PeerInfo.Initials)));
        avatar.Child = initials;
        var name = Ui.Text("", 15, FontWeight.SemiBold);
        name.Bind(TextBlock.TextProperty, new Binding(nameof(PeerInfo.Label)));
        var status = Ui.Text("", 12, brush: Ui.Muted);
        status.Bind(TextBlock.TextProperty, new Binding(nameof(PeerInfo.StatusText)));
        var info = Ui.V(2, name, status);
        info.Margin = new Thickness(12, 0);
        info.VerticalAlignment = VerticalAlignment.Center;

        var support = Ui.Button("Destek iste", () => { }, primary: true);
        var control = Ui.Button("Kontrol iste", () => { });
        ToolTip.SetTip(support, "Ekranınızı bu cihaza açar; karşı taraf size destek verir.");
        ToolTip.SetTip(control, "Bu cihazın ekranına bağlanmak için izin ister.");
        var buttons = Ui.H(8, support, control);
        buttons.VerticalAlignment = VerticalAlignment.Center;

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };
        grid.Children.Add(avatar);
        Grid.SetColumn(info, 1);
        grid.Children.Add(info);
        Grid.SetColumn(buttons, 2);
        grid.Children.Add(buttons);
        var card = Ui.Card(grid, 12);
        card.Margin = new Thickness(0, 0, 0, 8);

        card.DataContextChanged += (_, _) =>
        {
            if (card.DataContext is not PeerInfo peer) return;
            avatar.Background = Ui.Avatar("", peer.Id).Background;
            support.Click += (_, _) => _ = RequestAsync(peer, SessionKind.RequestSupport);
            control.Click += (_, _) => _ = RequestAsync(peer, SessionKind.RequestControl);
            void Refresh()
            {
                support.IsEnabled = !peer.Busy && RoleRules.WhyNot(SessionKind.RequestSupport, App.Settings.Role, peer.Role) == null;
                control.IsEnabled = !peer.Busy && RoleRules.WhyNot(SessionKind.RequestControl, App.Settings.Role, peer.Role) == null;
            }
            peer.PropertyChanged += (_, _) => Refresh();
            App.Settings.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(AppSettings.Role)) Refresh();
            };
            Refresh();
        };
        return card;
    }

    private async Task RequestAsync(PeerInfo peer, SessionKind kind)
    {
        if (App.Sessions is not { } sessions) return;
        if (sessions.Active != null)
        {
            ShowMessage("Zaten bir oturumdasınız", "Yeni bir istek göndermeden önce süren oturumu bitirin.");
            return;
        }
        if (RoleRules.WhyNot(kind, App.Settings.Role, peer.Role) is { } why)
        {
            ShowMessage("İstek gönderilemez", why);
            return;
        }
        _requestCts?.Cancel();
        var cts = _requestCts = new CancellationTokenSource();
        var what = kind == SessionKind.RequestSupport ? "Destek isteği" : "Kontrol isteği";
        ShowOverlay(Ui.V(14,
            Ui.Text($"{what} gönderildi", 18, FontWeight.SemiBold),
            Ui.Text($"{peer.Label} yanıt veriyor… İstek 30 saniye içinde yanıtlanmazsa düşer.", 13, brush: Ui.Muted, wrap: true),
            new ProgressBar { IsIndeterminate = true },
            Ui.Button("Vazgeç", () => cts.Cancel())));
        var outcome = await sessions.RequestAsync(peer.Id, peer.Address, peer.Port, kind, cts.Token);
        if (_requestCts == cts) _requestCts = null;
        switch (outcome.Status)
        {
            case RequestStatus.Accepted:
            case RequestStatus.Cancelled:
                CloseOverlay();
                break;
            case RequestStatus.Declined:
                ShowMessage("İstek kabul edilmedi", outcome.Message ?? "İstek reddedildi.");
                break;
            default:
                ShowMessage("Bağlanılamadı", outcome.Message ?? "Cihaza ulaşılamadı.");
                break;
        }
    }

    // ------------------------------------------------------------------ Ayarlar

    private void ShowSettings()
    {
        var s = App.Settings;
        var handover = new NumericUpDown { Minimum = 0, Maximum = AppSettings.MaxHandoverSeconds, Value = s.HandoverSeconds, Increment = 1, FormatString = "0", Width = 140 };
        handover.ValueChanged += (_, _) => s.HandoverSeconds = (int)(handover.Value ?? 2);

        var folder = AppPaths.ReceivedFilesDir;
        var content = Ui.V(14,
            Ui.Text("Ayarlar", 20, FontWeight.SemiBold),
            Ui.Labeled("Görüntü kalitesi", Ui.Combo<VideoQuality>(
                [(VideoQuality.Smooth, "Akıcı"), (VideoQuality.Balanced, "Dengeli"), (VideoQuality.High, "Yüksek kalite")],
                s.Quality, q => s.Quality = q), "Ekranınız paylaşılırken kullanılır; destekçi oturumda değiştirebilir."),
            Ui.Labeled("Kontrolün geri dönme süresi (sn)", handover,
                "Ekranınız paylaşılırken kendi klavye ya da farenizi kullanırsanız destekçinin kontrolü durur; bu kadar süre giriş olmazsa geri döner."),
            Ui.Labeled("Tema", Ui.Combo<AppThemeMode>([(AppThemeMode.System, "Sistem"), (AppThemeMode.Light, "Açık"), (AppThemeMode.Dark, "Koyu")], s.Theme, t => s.Theme = t)),
            Ui.Labeled("Oturum açılınca başlat", Ui.Toggle("", s.StartAtLogin, v => s.StartAtLogin = v), "Gelen istekleri almak için arka planda başlar."),
            Ui.Labeled("Pencere kapatılınca arka planda çalış", Ui.Toggle("", s.RunInBackground, v => s.RunInBackground = v)),
            Ui.Labeled("Alınan dosyalar", Ui.Button("Klasörü aç", () => OpenFolder(folder)), folder.Replace(AppPaths.Home, "~")),
            Ui.Text($"NetWorkers {typeof(App).Assembly.GetName().Version?.ToString(3)} (Pardus) · Cihaz kodu {DeviceCode.Current} · Klavye kısayolu: oturumda Ctrl+Alt+K oturumu bitirir.", 12, brush: Ui.Muted, wrap: true),
            Ui.H(8,
                Ui.Button("Kapat", CloseOverlay, primary: true),
                Ui.Button("Çıkış yap", () => App.Instance.EndSignIn(null)),
                Ui.Button("Uygulamayı kapat", () => App.Instance.ExitApplication(), Ui.Danger)));
        ShowOverlay(content, 560);
    }

    public static void OpenFolder(string folder)
    {
        try
        {
            Directory.CreateDirectory(folder);
            Process.Start(new ProcessStartInfo(OperatingSystem.IsLinux() ? "xdg-open" : "explorer", $"\"{folder}\"") { UseShellExecute = false });
        }
        catch (Exception ex)
        {
            Log.Info("Klasör açılamadı: " + ex.Message);
        }
    }

    // ------------------------------------------------------------------ Oturum durumu ve iletiler

    public void OnSessionChanged(RemoteSession? session)
    {
        _session = session;
        if (_sessionBanner == null) return;
        _sessionBanner.IsVisible = session != null;
        if (session == null) return;
        var text = session.IsHost
            ? $"{session.Peer.Label} ekranınıza bağlı. Bağlantı kodu: {session.Peer.SessionCode}. Bitirmek için üst paneldeki \"Sonlandır\"a basın ya da Ctrl+Alt+K."
            : $"{session.Peer.Label} cihazına bağlısınız. Bağlantı kodu: {session.Peer.SessionCode}.";
        var row = new DockPanel();
        var end = Ui.Button("Bitir", () => session.End(), Ui.Danger);
        DockPanel.SetDock(end, Dock.Right);
        row.Children.Add(end);
        var t = Ui.Text(text, 13, FontWeight.Medium, Ui.White, wrap: true);
        t.VerticalAlignment = VerticalAlignment.Center;
        t.Margin = new Thickness(0, 0, 12, 0);
        row.Children.Add(t);
        _sessionBanner.Child = row;
    }

    public void MinimizeForSession()
    {
        if (IsVisible) WindowState = WindowState.Minimized;
    }

    public void ShowSessionEnded(string peer, string? reason)
    {
        if (!IsVisible) Notifications.Show("Oturum sona erdi", reason ?? $"{peer} ile oturum sona erdi.");
        // Windows sürümündeki gibi: oturumda küçültülen ana pencere, bilgi mesajıyla birlikte geri gelir.
        else App.Instance.ShowMainWindow();
        ShowMessage("Oturum sona erdi", reason != null ? $"{peer}: {reason}" : $"{peer} ile oturum sona erdi.");
    }

    public void ShowMessage(string title, string message) =>
        ShowOverlay(Ui.V(14, Ui.Text(title, 18, FontWeight.SemiBold), Ui.Text(message, 14, wrap: true), Ui.Button("Tamam", CloseOverlay, primary: true)));

    private void ShowOverlay(Control content, double width = 440)
    {
        var card = Ui.Card(content, 24);
        card.Width = width;
        card.HorizontalAlignment = HorizontalAlignment.Center;
        card.VerticalAlignment = VerticalAlignment.Center;
        _overlay.Children.Clear();
        _overlay.Children.Add(card);
        _overlay.IsVisible = true;
    }

    private void CloseOverlay()
    {
        _overlay.Children.Clear();
        _overlay.IsVisible = false;
    }
}

/// <summary>Masaüstü bildirimi (notify-send); yoksa sessizce geçilir.</summary>
public static class Notifications
{
    public static void Show(string title, string body)
    {
        if (!OperatingSystem.IsLinux()) return;
        try
        {
            var psi = new ProcessStartInfo("notify-send") { UseShellExecute = false };
            psi.ArgumentList.Add("--app-name=NetWorkers");
            psi.ArgumentList.Add("--icon=networkers");
            psi.ArgumentList.Add(title);
            psi.ArgumentList.Add(body);
            Process.Start(psi)?.Dispose();
        }
        catch (Exception ex)
        {
            Log.Info("Bildirim gösterilemedi: " + ex.Message);
        }
    }
}
