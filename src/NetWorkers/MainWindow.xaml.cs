using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using NetWorkers.Controls;
using NetWorkers.Services;
using NetWorkers.Session;
using NetWorkers.Views;
using Wpf.Ui.Controls;

namespace NetWorkers;

public partial class MainWindow : FluentWindow
{
    private ShellView? _shell;
    private WelcomeView? _welcome;

    public MainWindow()
    {
        InitializeComponent();
        var settings = App.Settings;
        Width = Math.Max(MinWidth, settings.WindowWidth);
        Height = Math.Max(MinHeight, settings.WindowHeight);

        SourceInitialized += (_, _) => ThemeService.UpdateWindow(this);
        SizeChanged += (_, _) =>
        {
            if (WindowState == WindowState.Normal && IsLoaded)
            {
                settings.WindowWidth = Math.Round(ActualWidth);
                settings.WindowHeight = Math.Round(ActualHeight);
            }
        };

        // Ctrl+L: giriş ekranına dön (oturum yokken).
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.L && Keyboard.Modifiers == ModifierKeys.Control && App.IsSignedIn && App.Sessions?.Active == null)
            {
                e.Handled = true;
                ((App)Application.Current).EndSignIn(null);
            }
        };
    }

    public DialogHost Dialogs => WindowDialogs;

    /// <summary>Giriş ekranını gösterir; <paramref name="message"/> verilirse açıklayıcı bir uyarı açar.</summary>
    public void ShowLogin(string? message)
    {
        var welcome = new WelcomeView();
        var previous = (UIElement?)_shell ?? _welcome;
        _shell = null;
        _welcome = welcome;

        async void Swap()
        {
            Host.Children.Clear();
            Host.Children.Add(welcome);
            Anim.FadeIn(welcome, fromY: 18, ms: 320);
            if (message != null)
                await WindowDialogs.ShowAsync("Oturum kapatıldı", MakeMessage(message), "Tamam", secondaryText: null);
        }

        if (previous != null && Host.Children.Contains(previous))
            Anim.FadeOut(previous, toY: -16, ms: 220, done: Swap);
        else
            Swap();
    }

    private static UIElement MakeMessage(string text)
    {
        var block = new System.Windows.Controls.TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, FontSize = 14 };
        block.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
        return block;
    }

    /// <summary>Ön kontrol tamamlandı: giriş ekranı kaybolur, ana ekran belirir.</summary>
    public void ShowShell()
    {
        var welcome = _welcome;
        _welcome = null;
        _shell = new ShellView();
        var shell = _shell;

        void Show()
        {
            Host.Children.Clear();
            Host.Children.Add(shell);
            Anim.FadeIn(shell, fromY: 18, ms: 340);
        }

        if (welcome != null && Host.Children.Contains(welcome))
            Anim.FadeOut(welcome, toY: -24, ms: 260, done: Show);
        else
            Show();
    }

    public void OnSessionChanged(RemoteSession? session) => _shell?.SetActiveSession(session);

    /// <summary>Destek alan tarafta ana pencere yol kaplamasın.</summary>
    public void MinimizeForSession()
    {
        if (IsVisible) WindowState = WindowState.Minimized;
    }

    public void ShowSessionEnded(string peer, string? reason)
    {
        ((App)Application.Current).ShowMainWindow();
        _ = WindowDialogs.ShowAsync("Oturum sona erdi", MakeMessage(reason ?? $"{peer} oturumu sonlandırdı."), "Tamam", secondaryText: null);
    }

    // ------------------------------------------------------------------ Güncelleme

    /// <summary>Güncellemeden sonraki ilk açılışta: "Güncellendi" bilgisi.</summary>
    public void ShowUpdatedNotice(Version? previous)
    {
        var current = UpdateService.CurrentVersion.ToString(3);
        var text = previous != null
            ? $"NetWorkers, v{previous.ToString(3)} sürümünden v{current} sürümüne güncellendi."
            : $"NetWorkers, v{current} sürümüne güncellendi.";
        _ = WindowDialogs.ShowAsync("Güncellendi", MakeMessage(text), "Tamam", secondaryText: null, dismissable: false);
    }

    /// <summary>"Yeni sürüm var" diyaloğu; "Güncelle" ile indirme ve kurulum başlar. Ayarlar'daki elle denetim de bunu kullanır.</summary>
    public async Task PromptUpdateAsync(UpdateInfo update)
    {
        if (App.IsUpdating) return;
        var text = MakeMessage($"NetWorkers v{update.Version.ToString(3)} yayımlandı. Kullandığınız sürüm: v{UpdateService.CurrentVersion.ToString(3)}.\n\n" +
                               "Güncelleme indirilip kurulduktan sonra uygulama yeniden başlatılır.");
        if (await WindowDialogs.ShowAsync("Yeni sürüm var", text, "Güncelle", "Daha sonra", dismissable: false)) await RunUpdateAsync(update);
    }

    private async Task RunUpdateAsync(UpdateInfo update)
    {
        if (App.Sessions?.Active != null)
        {
            await WindowDialogs.ShowAsync("Oturum sürüyor", MakeMessage("Güncellemek için önce destek oturumunu sonlandırın."), "Tamam", secondaryText: null);
            return;
        }

        var bar = new System.Windows.Controls.ProgressBar { Height = 6, Minimum = 0, Maximum = 100, Margin = new Thickness(0, 4, 0, 10) };
        var status = MakeMessage("İndirme başlıyor…");
        var body = new System.Windows.Controls.StackPanel { Children = { bar, status } };
        App.IsUpdating = true;
        _ = WindowDialogs.ShowAsync($"v{update.Version.ToString(3)} indiriliyor", body, null, null, dismissable: false);
        try
        {
            var progress = new Progress<(long Received, long Total)>(p =>
            {
                var percent = p.Total > 0 ? p.Received * 100.0 / p.Total : 0;
                bar.Value = percent;
                ((System.Windows.Controls.TextBlock)status).Text = $"%{percent:0} · {p.Received / 1048576.0:0.0} / {p.Total / 1048576.0:0.0} MB";
            });
            var downloaded = await App.Updates.DownloadAsync(update, progress);
            ((System.Windows.Controls.TextBlock)status).Text = "Kuruluyor…";
            UpdateService.InstallAndStart(downloaded);
            App.IsUpdating = false;
            ((App)Application.Current).ExitApplication();
        }
        catch (Exception ex)
        {
            Core.Log.Error("Güncelleme başarısız", ex);
            App.IsUpdating = false;
            WindowDialogs.Dismiss();
            // Tekrar denemek klasöre yazma izni yoksa işe yaramaz.
            var noAccess = ex is UnauthorizedAccessException;
            var reason = noAccess
                ? "Uygulamanın bulunduğu klasöre yazma izni yok. Yeni sürümü elle indirip mevcut exe'nin yerine koyabilirsiniz."
                : ex is TimeoutException or System.Net.Http.HttpRequestException or System.IO.IOException
                    ? "İndirme sırasında internet bağlantısı kesildi. Mevcut sürüm değişmedi."
                    : "İndirilen dosya doğrulanamadı. Mevcut sürüm değişmedi.";
            if (await WindowDialogs.ShowAsync("Güncelleme başarısız", FailureBody(reason, update),
                    noAccess ? null : "Tekrar dene", noAccess ? "Kapat" : "Daha sonra", dismissable: false))
                await RunUpdateAsync(update);
        }
    }

    /// <summary>Hata mesajı ve altında "Manuel indir": son sürümün yayın sayfasını tarayıcıda açar.</summary>
    private UIElement FailureBody(string reason, UpdateInfo update)
    {
        var manual = new Wpf.Ui.Controls.Button
        {
            Content = "Manuel indir",
            Icon = new SymbolIcon(SymbolRegular.ArrowDownload20),
            Margin = new Thickness(0, 14, 0, 0),
            Padding = new Thickness(12, 6, 14, 6),
        };
        manual.Click += (_, _) =>
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(update.PageUrl) { UseShellExecute = true });
            WindowDialogs.Dismiss();
        };
        return new System.Windows.Controls.StackPanel { Children = { MakeMessage(reason), manual } };
    }

    /// <summary>Pencere şu anda kapanıyor (Closing olayı içinde); bu sırada Close() çağrılamaz.</summary>
    public bool IsClosing { get; private set; }

    protected override void OnClosing(CancelEventArgs e)
    {
        // Güncelleme indirilirken kapatılamaz.
        if (App.IsUpdating)
        {
            e.Cancel = true;
            return;
        }
        // Giriş yapılmışken kapatma düğmesi uygulamayı sonlandırmaz; gelen istekler için bildirim alanında çalışır.
        if (!App.IsExiting && App.IsSignedIn && App.Settings.RunInBackground)
        {
            e.Cancel = true;
            Hide();
            ((App)Application.Current).OnWindowHiddenToTray();
            return;
        }
        base.OnClosing(e);
        if (e.Cancel || App.IsExiting) return;
        IsClosing = true;
        ((App)Application.Current).ExitApplication();
    }
}
