using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using NetWorkers.Controls;
using NetWorkers.Core;
using NetWorkers.Net;

namespace NetWorkers.Views;

/// <summary>
/// Giriş ekranı (NetChat 26 ile aynı düzen; profil dosyası ve şifre yok). İlk girişte ad sorulur; sonraki açılışlarda başlık
/// "Tekrar hoşgeldin ad" olur, giriş düğmesi vurgulu, yanında saydam "Adı değiştir" düğmesi bulunur.
/// </summary>
public partial class WelcomeView : UserControl
{
    private UIElement? _current;
    private bool _firstRun;

    public WelcomeView()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += (_, _) => App.Network.Changed -= OnNetworkChanged;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        ShowStatus(App.Network.Current);
        App.Network.Changed += OnNetworkChanged;

        _firstRun = string.IsNullOrWhiteSpace(App.Settings.DisplayName);
        UpdateTitle();
        UpdateSignInAvailability();

        Anim.FadeIn(TitleText, fromY: 14, ms: 420);
        Anim.FadeIn(SubtitleText, fromY: 14, ms: 420, delayMs: 90);
        Anim.FadeIn(StatusPanel, fromY: 14, ms: 420, delayMs: 180);
        if (_firstRun)
        {
            PrepareNamePanel();
            _current = NamePanel;
            Anim.FadeIn(NamePanel, fromY: 14, ms: 420, delayMs: 300, done: () => NameBox.Focus());
        }
        else
        {
            _current = HomePanel;
            Anim.FadeIn(HomePanel, fromY: 14, ms: 420, delayMs: 300, done: () => LoginButton.Focus());
        }
    }

    private void UpdateTitle()
    {
        TitleText.Text = _firstRun ? "NetWorkers" : $"Tekrar hoşgeldin {App.Settings.DisplayName}";
    }

    private void OnNetworkChanged(NetworkStatus status) => Dispatcher.BeginInvoke(() => ShowStatus(status));

    private void ShowStatus(NetworkStatus status)
    {
        WifiIcon.Visibility = status.Kind == ConnectionKind.Wireless ? Visibility.Visible : Visibility.Collapsed;
        WiredIcon.Visibility = status.Kind == ConnectionKind.Wired ? Visibility.Visible : Visibility.Collapsed;
        OfflineIcon.Visibility = status.Kind == ConnectionKind.None ? Visibility.Visible : Visibility.Collapsed;
        StatusText.Text = status.IsConnected ? "Çevrimiçi" : "Çevrimdışı";
        StatusPanel.ToolTip = status.Kind switch
        {
            ConnectionKind.Wireless => $"Wi-Fi ile bağlı · {status.AdapterName} · {status.Address}",
            ConnectionKind.Wired => $"Kablolu bağlantı · {status.AdapterName} · {status.Address}",
            _ => "Bir yerel ağa bağlı değilsiniz",
        };
        UpdateSignInAvailability();
    }

    /// <summary>Ağ yokken giriş yapılamaz; ağ gelince düğme yeniden açılır.</summary>
    private void UpdateSignInAvailability()
    {
        var connected = App.Network.Current.IsConnected;
        LoginButton.IsEnabled = connected;
        LoginButton.ToolTip = connected ? null : "Giriş için bir ağa bağlanın";
        // İlk girişte "Devam" doğrudan ağa katılır; ad değiştirmek için ağ gerekmez.
        NameSaveButton.IsEnabled = connected || !_firstRun;
    }

    /// <summary>Paneller arasında yumuşak geçiş.</summary>
    private void ShowPanel(UIElement target, Action? afterShown = null)
    {
        if (_current == target) return;
        var previous = _current;
        _current = target;
        void Show()
        {
            target.Visibility = Visibility.Visible;
            Anim.FadeIn(target, fromY: 12, ms: 260);
            afterShown?.Invoke();
        }
        if (previous != null) Anim.FadeOut(previous, toY: -8, ms: 160, done: Show);
        else Show();
    }

    private static void SetError(TextBlock block, string? message)
    {
        block.Text = message ?? "";
        if (message == null) block.Visibility = Visibility.Collapsed;
        else if (block.Visibility != Visibility.Visible) Anim.FadeIn(block, fromY: -4, ms: 180);
    }

    /// <summary>Ad kutusuna # yazıldığı anda uyarı gösterir (# cihaz etiketinde kullanılır: "ayşe#5543").</summary>
    private static void WarnOnHash(System.Windows.Controls.TextBox box, TextBlock error)
    {
        if (box.Text.Contains('#')) SetError(error, NameRules.HashWarning);
        else if (error.Text == NameRules.HashWarning) SetError(error, null);
    }

    // ------------------------------------------------------------------ Ad

    private void PrepareNamePanel()
    {
        NameTitle.Text = _firstRun ? "Adınız" : "Adı değiştir";
        NameSaveButton.Content = _firstRun ? "Devam" : "Kaydet";
        NameBackButton.Visibility = _firstRun ? Visibility.Collapsed : Visibility.Visible;
        NameBox.Text = _firstRun ? "" : App.Settings.DisplayName;
        SetError(NameError, null);
    }

    private void OnShowRenameClicked(object sender, RoutedEventArgs e)
    {
        PrepareNamePanel();
        ShowPanel(NamePanel, () =>
        {
            NameBox.Focus();
            NameBox.SelectAll();
        });
    }

    private void OnNameBackClicked(object sender, RoutedEventArgs e) => ShowPanel(HomePanel);

    private void OnNameChanged(object sender, TextChangedEventArgs e) => WarnOnHash(NameBox, NameError);

    private void OnNameKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) OnNameSaveClicked(sender, e);
    }

    private async void OnNameSaveClicked(object sender, RoutedEventArgs e)
    {
        // Enter tuşu da buraya gelir.
        if (!NameSaveButton.IsEnabled) return;
        var name = NameBox.Text.Trim();
        var error = NameRules.Validate(name);
        if (error != null)
        {
            SetError(NameError, error);
            return;
        }
        SetError(NameError, null);
        App.Settings.DisplayName = name;
        if (_firstRun)
        {
            // İlk girişte ad alındıktan sonra doğrudan ağa katılır.
            _firstRun = false;
            UpdateTitle();
            await BeginAsync();
            return;
        }
        UpdateTitle();
        ShowPanel(HomePanel, () => LoginButton.Focus());
    }

    // ------------------------------------------------------------------ Ağa katılma

    private async void OnSignInClicked(object sender, RoutedEventArgs e)
    {
        if (App.Network.Current.IsConnected) await BeginAsync();
    }

    /// <summary>Ağı denetler (aynı kimlik / aynı ad); sorun yoksa ana ekrana geçer.</summary>
    private async Task BeginAsync()
    {
        ShowPanel(BusyPanel);
        var app = (App)Application.Current;
        try
        {
            var result = await app.BeginSessionAsync();
            switch (result)
            {
                case PreflightResult.Ok:
                    app.CompleteSignIn();
                    break;
                case PreflightResult.NameTaken:
                    TakenText.Text = $"Ağda \"{App.Settings.DisplayName}\" adını kullanan başka biri var. Ağa katılmak için farklı bir ad seçin.";
                    TakenBox.Text = App.Settings.DisplayName;
                    SetError(TakenError, null);
                    ShowPanel(TakenPanel, () =>
                    {
                        TakenBox.Focus();
                        TakenBox.SelectAll();
                    });
                    break;
                // DuplicateSession: App giriş ekranını yeniden açıp uyarıyı gösterdi.
            }
        }
        catch (Exception ex) when (ex is System.Net.Sockets.SocketException or System.IO.IOException)
        {
            Log.Error("Ağa katılınamadı", ex);
            app.EndSignIn("Ağa katılınamadı: " + ex.Message);
        }
    }

    private void OnTakenKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) OnTakenContinueClicked(sender, e);
    }

    private void OnTakenChanged(object sender, TextChangedEventArgs e) => WarnOnHash(TakenBox, TakenError);

    private void OnTakenContinueClicked(object sender, RoutedEventArgs e)
    {
        var name = TakenBox.Text.Trim();
        var error = NameRules.Validate(name) ?? (App.Peers?.IsNameTaken(name) == true ? "Bu ad da ağda kullanılıyor." : null);
        if (error != null)
        {
            SetError(TakenError, error);
            return;
        }
        App.Settings.DisplayName = name;
        ((App)Application.Current).CompleteSignIn();
    }

    private void OnTakenCancelClicked(object sender, RoutedEventArgs e) => ((App)Application.Current).EndSignIn(null);
}
