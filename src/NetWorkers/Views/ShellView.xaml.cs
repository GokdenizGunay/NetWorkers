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

        var theme = new ComboBox { Width = 130 };
        theme.Items.Add("Sistem");
        theme.Items.Add("Açık");
        theme.Items.Add("Koyu");
        theme.SelectedIndex = (int)settings.Theme;
        theme.SelectionChanged += (_, _) => settings.Theme = (AppThemeMode)theme.SelectedIndex;
        System.Windows.Automation.AutomationProperties.SetName(theme, "Tema");

        var panel = new StackPanel();
        panel.Children.Add(Group("Genel",
            Row("Tema", null, theme),
            Row("Animasyonlar", null, Toggle("Animasyonlar", settings.AnimationsEnabled, v => settings.AnimationsEnabled = v)),
            Row("Arka planda çalış", "Pencere kapatılınca uygulama açık kalır", Toggle("Arka planda çalış", settings.RunInBackground, v => settings.RunInBackground = v)),
            Row("Windows ile başlat", null, Toggle("Windows ile başlat", settings.StartWithWindows, v => settings.StartWithWindows = v))));
        panel.Children.Add(Group("Destek oturumu", MakeHandoverRow()));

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

        await Dialogs.ShowAsync("Ayarlar", panel, null, "Kapat", width: 480);
    }

    /// <summary>Cihaz sahibi bıraktıktan kaç saniye sonra kontrolün destekçiye döneceği. 1 sn adımlarla, 0 ile üst sınır arası.</summary>
    private static UIElement MakeHandoverRow()
    {
        var settings = App.Settings;
        var value = new TextBlock { FontSize = 13, Width = 38, TextAlignment = TextAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
        value.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorPrimaryBrush");
        void Show(int seconds) => value.Text = $"{seconds} sn";
        Show(settings.HandoverSeconds);

        var slider = new Slider
        {
            Width = 130,
            Minimum = 0,
            Maximum = AppSettings.MaxHandoverSeconds,
            SmallChange = 1,
            LargeChange = 5,
            TickFrequency = 1,
            IsSnapToTickEnabled = true,
            Value = settings.HandoverSeconds,
            VerticalAlignment = VerticalAlignment.Center,
        };
        System.Windows.Automation.AutomationProperties.SetName(slider, "Destekçiye devretme süresi (saniye)");
        slider.ValueChanged += (_, args) =>
        {
            var seconds = (int)Math.Round(args.NewValue);
            Show(seconds);
            settings.HandoverSeconds = seconds;
        };

        var control = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal };
        control.Children.Add(slider);
        control.Children.Add(value);
        return Row("Şu süre sonra destekçiye devret", "Siz bıraktıktan sonra (0: beklemez)", control);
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

    /// <summary>Başlıklı kart: satırlar ince çizgiyle ayrılır.</summary>
    private static UIElement Group(string title, params UIElement[] rows)
    {
        var section = new StackPanel { Margin = new Thickness(0, 0, 0, 10) };
        var header = new TextBlock { Text = title, FontSize = 12.5, FontWeight = FontWeights.SemiBold, Margin = new Thickness(2, 0, 0, 4) };
        header.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
        section.Children.Add(header);

        var list = new StackPanel();
        for (var i = 0; i < rows.Length; i++)
        {
            if (i > 0)
            {
                var line = new Border { Height = 1 };
                line.SetResourceReference(Border.BackgroundProperty, "CardStrokeColorDefaultBrush");
                list.Children.Add(line);
            }
            list.Children.Add(rows[i]);
        }
        var card = new Border { CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1), Child = list };
        card.SetResourceReference(Border.BackgroundProperty, "CardBackgroundFillColorDefaultBrush");
        card.SetResourceReference(Border.BorderBrushProperty, "CardStrokeColorDefaultBrush");
        section.Children.Add(card);
        return section;
    }

    /// <summary>Solda başlık ve açıklama, sağda denetim.</summary>
    private static UIElement Row(string title, string? hint, UIElement control)
    {
        var grid = new Grid { Margin = new Thickness(14, 0, 12, 0), MinHeight = 40 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 4, 12, 4) };
        var head = new TextBlock { Text = title, FontSize = 13.5, TextWrapping = TextWrapping.Wrap };
        head.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorPrimaryBrush");
        text.Children.Add(head);
        var hintBlock = new TextBlock { Text = hint ?? "", FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 1, 0, 0), Visibility = hint == null ? Visibility.Collapsed : Visibility.Visible };
        hintBlock.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
        text.Children.Add(hintBlock);
        grid.Children.Add(text);

        if (control is FrameworkElement element) element.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(control, 1);
        grid.Children.Add(control);
        return grid;
    }

    private static ToggleSwitch Toggle(string name, bool value, Action<bool> changed)
    {
        var toggle = new ToggleSwitch { IsChecked = value };
        System.Windows.Automation.AutomationProperties.SetName(toggle, name);
        toggle.Checked += (_, _) => changed(true);
        toggle.Unchecked += (_, _) => changed(false);
        return toggle;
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
