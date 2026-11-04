using System.Collections.Specialized;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using NetWorkers.Controls;
using NetWorkers.Core;
using NetWorkers.Net;
using NetWorkers.Services;
using NetWorkers.Session;
using Wpf.Ui.Controls;
using TextBlock = System.Windows.Controls.TextBlock;

namespace NetWorkers.Views;

/// <summary>Ana ekran: bu cihazın kimliği ve durumu, ağdaki cihazlar. Bir cihaza tıklanınca "Destek iste" ve "Kontrol iste" seçenekleri açılır.</summary>
public partial class ShellView : UserControl
{
    private RemoteSession? _session;
    private bool _loadingRole;

    public ShellView()
    {
        InitializeComponent();
        var settings = App.Settings;
        MyName.Text = settings.DisplayName + PeerInfo.Tag(DeviceCode.Current);
        MyDevice.Text = DeviceCode.Label(DeviceCode.Current, settings.DisplayName);
        MyAvatar.Text = Initials(settings.DisplayName);
        MyAvatar.Key = App.Identity.Id;

        _loadingRole = true;
        RoleBox.SelectedIndex = (int)settings.Role;
        _loadingRole = false;

        if (App.Peers is { } peers)
        {
            PeerList.ItemsSource = peers.Peers;
            peers.Peers.CollectionChanged += OnPeersChanged;
            Unloaded += (_, _) => peers.Peers.CollectionChanged -= OnPeersChanged;
        }
        UpdateEmptyState();
        SetActiveSession(App.Sessions?.Active);
    }

    private static string Initials(string name)
    {
        var parts = name.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return "?";
        return parts.Length == 1
            ? parts[0][..Math.Min(2, parts[0].Length)].ToUpperInvariant()
            : $"{char.ToUpperInvariant(parts[0][0])}{char.ToUpperInvariant(parts[^1][0])}";
    }

    private void OnPeersChanged(object? sender, NotifyCollectionChangedEventArgs e) => UpdateEmptyState();

    private void UpdateEmptyState()
    {
        var count = App.Peers?.Peers.Count ?? 0;
        EmptyState.Visibility = count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ListTitle.Text = count == 0 ? "Ağdaki cihazlar" : $"Ağdaki cihazlar ({count})";
    }

    private void OnRoleChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingRole) return;
        App.Settings.Role = (SupportRole)RoleBox.SelectedIndex;
    }

    private void OnRescanClicked(object sender, RoutedEventArgs e) => _ = App.Peers?.RescanAsync();

    // ------------------------------------------------------------------ Oturum bandı

    public void SetActiveSession(RemoteSession? session)
    {
        _session = session;
        if (session == null)
        {
            SessionBanner.Visibility = Visibility.Collapsed;
            return;
        }
        SessionText.Text = session.IsHost
            ? $"{session.Peer.Label} bu bilgisayara destek veriyor."
            : $"{session.Peer.Label} cihazına destek veriyorsunuz.";
        SessionBanner.Visibility = Visibility.Visible;
    }

    private void OnEndSessionClicked(object sender, RoutedEventArgs e) => _session?.End();

    // ------------------------------------------------------------------ Cihaz seçenekleri

    private static DialogHost Dialogs => ((MainWindow)Application.Current.MainWindow).Dialogs;

    private void OnPeerClicked(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not PeerInfo peer) return;

        var panel = new StackPanel();
        var address = new TextBlock { Text = $"{peer.DeviceCode ?? "Cihaz kodu yok"} · {peer.Address}", FontSize = 12.5, Margin = new Thickness(0, 0, 0, 14) };
        address.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
        panel.Children.Add(address);
        panel.Children.Add(MakeOption(peer, SessionKind.RequestSupport, SymbolRegular.PersonSupport24, "Destek iste",
            "Bu cihaz ekranınızı görür ve size yardım eder."));
        panel.Children.Add(MakeOption(peer, SessionKind.RequestControl, SymbolRegular.DesktopCursor24, "Kontrol iste",
            "Bu cihazın sahibi onaylarsa ekranını görür ve yönetirsiniz."));

        _ = Dialogs.ShowAsync(peer.Label, panel, null, "Kapat", width: 460);
    }

    private UIElement MakeOption(PeerInfo peer, SessionKind kind, SymbolRegular icon, string title, string description)
    {
        var why = peer.Busy ? "Bu cihaz şu anda başka bir oturumda."
            : App.Sessions?.Active != null ? "Zaten bir oturumdasınız."
            : RoleRules.WhyNot(kind, App.Settings.Role, peer.Role);

        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        var head = new TextBlock { Text = title, FontSize = 14, FontWeight = FontWeights.SemiBold };
        head.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorPrimaryBrush");
        var sub = new TextBlock { Text = why ?? description, FontSize = 12.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0) };
        sub.SetResourceReference(TextBlock.ForegroundProperty, why != null ? "SystemFillColorCautionBrush" : "TextFillColorSecondaryBrush");
        text.Children.Add(head);
        text.Children.Add(sub);

        var card = new CardAction
        {
            Icon = new SymbolIcon(icon) { FontSize = 24 },
            Content = text,
            Margin = new Thickness(0, 0, 0, 8),
            IsEnabled = why == null,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        card.Click += async (_, _) =>
        {
            Dialogs.Dismiss();
            await SendRequestAsync(peer, kind);
        };
        return card;
    }

    private async Task SendRequestAsync(PeerInfo peer, SessionKind kind)
    {
        if (App.Sessions is not { } sessions) return;

        var waiting = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal };
        waiting.Children.Add(new Spinner { Width = 24, Height = 24, VerticalAlignment = VerticalAlignment.Center });
        var label = new TextBlock
        {
            Text = $"{peer.Label} yanıtı bekleniyor. Karşı taraf onaylayana kadar bağlantı kurulmaz.",
            Margin = new Thickness(12, 0, 0, 0),
            MaxWidth = 340,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
            FontSize = 14,
        };
        label.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
        waiting.Children.Add(label);

        using var cancel = new CancellationTokenSource();
        var dialog = Dialogs.ShowAsync("İstek gönderildi", waiting, null, "İptal", dismissable: false);
        var request = sessions.RequestAsync(peer.Id, peer.Address, peer.Port, kind, cancel.Token);

        var first = await Task.WhenAny(dialog, request);
        if (first == dialog) await cancel.CancelAsync();
        var outcome = await request;
        Dialogs.Dismiss();

        if (outcome.Status is RequestStatus.Declined or RequestStatus.Unreachable)
        {
            var message = new TextBlock { Text = outcome.Message ?? "İstek tamamlanamadı.", FontSize = 14, TextWrapping = TextWrapping.Wrap };
            message.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
            await Dialogs.ShowAsync(outcome.Status == RequestStatus.Declined ? "İstek kabul edilmedi" : "Bağlanılamadı", message, "Tamam", secondaryText: null);
        }
    }

    // ------------------------------------------------------------------ Ayarlar

    private async void OnSettingsClicked(object sender, RoutedEventArgs e)
    {
        var settings = App.Settings;
        var panel = new StackPanel();

        panel.Children.Add(Caption("Tema"));
        var theme = new ComboBox { Margin = new Thickness(0, 0, 0, 12) };
        theme.Items.Add("Sistem");
        theme.Items.Add("Açık");
        theme.Items.Add("Koyu");
        theme.SelectedIndex = (int)settings.Theme;
        theme.SelectionChanged += (_, _) => settings.Theme = (AppThemeMode)theme.SelectedIndex;
        panel.Children.Add(theme);

        panel.Children.Add(Toggle("Animasyonlar", settings.AnimationsEnabled, v => settings.AnimationsEnabled = v));
        panel.Children.Add(Toggle("Pencere kapatılınca arka planda çalış", settings.RunInBackground, v => settings.RunInBackground = v));
        panel.Children.Add(Toggle("Windows ile başlat", settings.StartWithWindows, v => settings.StartWithWindows = v));

        panel.Children.Add(MakeUpdateSection());

        var folder = new Wpf.Ui.Controls.Button
        {
            Content = "Alınan dosyalar klasörünü aç",
            Icon = new SymbolIcon(SymbolRegular.FolderOpen20),
            Margin = new Thickness(0, 12, 0, 0),
        };
        folder.Click += (_, _) => OpenFolder(AppPaths.ReceivedFilesDir);
        panel.Children.Add(folder);

        var signOut = new Wpf.Ui.Controls.Button
        {
            Content = "Giriş ekranına dön",
            Icon = new SymbolIcon(SymbolRegular.SignOut20),
            Appearance = ControlAppearance.Transparent,
            Margin = new Thickness(0, 8, 0, 0),
            IsEnabled = App.Sessions?.Active == null,
        };
        signOut.Click += (_, _) =>
        {
            Dialogs.Dismiss();
            ((App)Application.Current).EndSignIn(null);
        };
        panel.Children.Add(signOut);

        await Dialogs.ShowAsync("Ayarlar", panel, null, "Kapat");
    }

    /// <summary>Sürüm bilgisi ve elle güncelleme denetimi.</summary>
    private static UIElement MakeUpdateSection()
    {
        var section = new StackPanel { Margin = new Thickness(0, 4, 0, 0) };
        section.Children.Add(Caption($"Sürüm {UpdateService.CurrentVersion.ToString(3)}"));
        var check = new Wpf.Ui.Controls.Button
        {
            Content = "Güncellemeleri denetle",
            Icon = new SymbolIcon(SymbolRegular.ArrowSync20),
        };
        var result = new TextBlock { FontSize = 12.5, Margin = new Thickness(2, 6, 0, 0), TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
        result.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
        check.Click += async (_, _) =>
        {
            check.IsEnabled = false;
            result.Text = "Denetleniyor…";
            result.Visibility = Visibility.Visible;
            var outcome = await App.Updates.CheckAsync();
            check.IsEnabled = true;
            result.Text = outcome switch
            {
                UpdateCheckResult.UpToDate => "En güncel sürümü kullanıyorsunuz.",
                UpdateCheckResult.NotSupported => "Geliştirme derlemesi güncellenemez.",
                UpdateCheckResult.UpdateAvailable => "Yeni sürüm bulundu.",
                _ => "Denetlenemedi. İnternet bağlantınızı kontrol edin.",
            };
            if (outcome == UpdateCheckResult.UpdateAvailable && App.Updates.Available is { } update)
                await ((MainWindow)Application.Current.MainWindow).PromptUpdateAsync(update);
        };
        section.Children.Add(check);
        section.Children.Add(result);
        return section;
    }

    private static TextBlock Caption(string text)
    {
        var block = new TextBlock { Text = text, FontSize = 12.5, Margin = new Thickness(2, 0, 0, 4) };
        block.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
        return block;
    }

    private static UIElement Toggle(string text, bool value, Action<bool> changed)
    {
        var grid = new Grid { Margin = new Thickness(0, 0, 0, 10) };
        var label = new TextBlock { Text = text, FontSize = 14, VerticalAlignment = VerticalAlignment.Center };
        label.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorPrimaryBrush");
        var toggle = new ToggleSwitch { IsChecked = value, HorizontalAlignment = HorizontalAlignment.Right };
        toggle.Checked += (_, _) => changed(true);
        toggle.Unchecked += (_, _) => changed(false);
        grid.Children.Add(label);
        grid.Children.Add(toggle);
        return grid;
    }

    public static void OpenFolder(string path)
    {
        try
        {
            Directory.CreateDirectory(path);
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            Log.Error("Klasör açılamadı", ex);
        }
    }
}
