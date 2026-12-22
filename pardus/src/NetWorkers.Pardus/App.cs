using System.ComponentModel;
using System.Net.NetworkInformation;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using NetWorkers.Core;
using NetWorkers.Net;
using NetWorkers.Services;
using NetWorkers.Session;
using NetWorkers.Views;

namespace NetWorkers;

/// <summary>Arayüz iş parçacığı (Avalonia).</summary>
public sealed class AvaloniaDispatcher : IUiDispatcher
{
    public static readonly AvaloniaDispatcher Instance = new();

    public void Post(Action action) => Dispatcher.UIThread.Post(action);
}

/// <summary>
/// Uygulamanın yaşam döngüsü (Windows sürümündeki App ile aynı akış): giriş, ağa katılma, gelen istekler, oturum pencereleri,
/// arka planda çalışma ve çıkış.
/// </summary>
public sealed class App : Application
{
    public static App Instance => (App)Current!;
    public static AppSettings Settings { get; private set; } = null!;
    public static Identity Identity { get; private set; } = null!;
    public static PeerService? Peers { get; private set; }
    public static SessionManager? Sessions { get; private set; }
    public static bool IsSignedIn { get; private set; }
    public static bool IsExiting { get; private set; }

    private IClassicDesktopStyleApplicationLifetime? _lifetime;
    private MainWindow? _window;
    private IncomingRequestWindow? _requestWindow;
    private HostBarWindow? _hostBar;
    private ViewerWindow? _viewer;
    private TrayIcon? _tray;
    private DispatcherTimer? _rescan;

    public override void Initialize()
    {
        Styles.Add(new FluentTheme());
        Styles.Add(AppStyles.Create());
        AppStyles.AddResources(Resources);
        Name = "NetWorkers";
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            _lifetime = desktop;
            desktop.ShutdownRequested += (_, _) => Cleanup();
            Start();
        }
        base.OnFrameworkInitializationCompleted();
    }

    private void Start()
    {
        Dispatcher.UIThread.UnhandledException += (_, e) =>
        {
            Log.Error("Arayüz hatası", e.Exception);
            e.Handled = true;
        };

        Settings = AppSettings.Load(AppPaths.SettingsFile);
        Log.Info($"Başlatılıyor. Örnek: {AppPaths.Instance}, X11: {Platform.PlatformServices.IsX11}, Wayland: {Platform.PlatformServices.IsWayland}");
        ApplyTheme();
        Identity = IdentityStore.LoadOrCreate(AppPaths.IdentityFile);
        Settings.PropertyChanged += OnSettingsChanged;
        InstanceSocket.ShowRequested += () => Dispatcher.UIThread.Post(ShowMainWindow);
        NetworkChange.NetworkAddressChanged += (_, _) => Dispatcher.UIThread.Post(() => _ = Peers?.RescanAsync());

        CreateTray();
        _window = new MainWindow();
        ClipboardLink.Bridge = _window.Clipboard is { } clipboard ? new AvaloniaClipboard(clipboard) : null;

        if (Program.StartInBackground && !string.IsNullOrWhiteSpace(Settings.DisplayName))
        {
            _ = SignInInBackgroundAsync();
            return;
        }
        _window.Show();
        _window.ShowLogin(null);
    }

    private void CreateTray()
    {
        try
        {
            var menu = new NativeMenu();
            var open = new NativeMenuItem("NetWorkers'ı aç");
            open.Click += (_, _) => ShowMainWindow();
            var exit = new NativeMenuItem("Çıkış");
            exit.Click += (_, _) => ExitApplication();
            menu.Items.Add(open);
            menu.Items.Add(new NativeMenuItemSeparator());
            menu.Items.Add(exit);
            _tray = new TrayIcon { Icon = Ui.WindowIcon, ToolTipText = "NetWorkers", Menu = menu, IsVisible = true };
            _tray.Clicked += (_, _) => ShowMainWindow();
            TrayIcon.SetIcons(this, [_tray]);
        }
        catch (Exception ex)
        {
            Log.Info("Bildirim alanı simgesi oluşturulamadı: " + ex.Message);
        }
    }

    public void ApplyTheme() => RequestedThemeVariant = Settings.Theme switch
    {
        AppThemeMode.Light => ThemeVariant.Light,
        AppThemeMode.Dark => ThemeVariant.Dark,
        _ => ThemeVariant.Default,
    };

    private void OnSettingsChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(AppSettings.Theme):
                ApplyTheme();
                break;
            case nameof(AppSettings.StartAtLogin):
                AutostartService.Apply(Settings.StartAtLogin);
                break;
            case nameof(AppSettings.HandoverSeconds):
                if (Sessions?.Active is HostSession host) host.HandoverMs = Settings.HandoverSeconds * 1000;
                break;
        }
    }

    // ------------------------------------------------------------------ Giriş

    private async Task SignInInBackgroundAsync()
    {
        var result = await BeginSessionAsync();
        if (result == PreflightResult.Ok)
        {
            CompleteSignIn();
            return;
        }
        EndSignIn(null);
        ShowMainWindow();
    }

    /// <summary>Ağı dinlemeye başlar ve ön kontrolü yapar (aynı kimlik, aynı ad); henüz ağa katılmaz.</summary>
    public async Task<PreflightResult> BeginSessionAsync()
    {
        EndServices();
        var sessions = new SessionManager(Identity, () => Settings.DisplayName, () => Settings.Role, () => Settings.Quality,
            AvaloniaDispatcher.Instance, AppPaths.ReceivedFilesDir);
        sessions.Start();
        var peers = new PeerService(Identity, Settings, AvaloniaDispatcher.Instance, () => sessions.Port);
        peers.DuplicateDetected += () => EndSignIn("Bu kimlik ağda başka bir örnekte zaten açık. Aynı kimlik aynı anda yalnızca bir yerde kullanılabilir.");
        sessions.IncomingRequested += request => Dispatcher.UIThread.Post(() => OnIncomingRequest(request));
        // Pencereler ilk paketlerden önce abone olsun diye oturum başlangıcı arayüzde beklenerek işlenir.
        sessions.SessionStarted += session => Dispatcher.UIThread.Invoke(() => OnSessionStarted(session));
        sessions.SessionEnded += (session, reason, byPeer) => Dispatcher.UIThread.Post(() => OnSessionEnded(session, reason, byPeer));
        Sessions = sessions;
        Peers = peers;
        Log.Info($"Oturum açılıyor: {Settings.DisplayName} ({Identity.Id[..8]}), TCP {sessions.Port}");
        var result = await peers.StartAsync();
        if (result == PreflightResult.DuplicateSession)
            EndSignIn("Bu kimlik ağda başka bir örnekte zaten açık. Aynı kimlik aynı anda yalnızca bir yerde kullanılabilir; son açılan örneğe izin verilmez.");
        return result;
    }

    public void CompleteSignIn()
    {
        if (Peers == null) return;
        Peers.Join();
        IsSignedIn = true;
        if (Settings.StartAtLogin) AutostartService.Apply(true);
        _rescan ??= new DispatcherTimer(TimeSpan.FromSeconds(30), DispatcherPriority.Background, (_, _) => _ = Peers?.RescanAsync());
        _rescan.Start();
        _window?.ShowShell();
    }

    public void EndSignIn(string? reason)
    {
        IsSignedIn = false;
        _rescan?.Stop();
        EndServices();
        Log.Info("Çıkış yapıldı" + (reason != null ? $": {reason}" : ""));
        if (reason != null) ShowMainWindow();
        _window?.ShowLogin(reason);
    }

    private void EndServices()
    {
        _requestWindow?.Close();
        _requestWindow = null;
        Sessions?.Dispose();
        Peers?.Dispose();
        Sessions = null;
        Peers = null;
    }

    // ------------------------------------------------------------------ Oturum

    private void OnIncomingRequest(IncomingRequest request)
    {
        _requestWindow?.Close();
        _requestWindow = new IncomingRequestWindow(request);
        _requestWindow.Closed += (_, _) => _requestWindow = null;
        _requestWindow.Show();
        _requestWindow.Activate();
    }

    private void OnSessionStarted(RemoteSession session)
    {
        if (Peers != null) Peers.Busy = true;
        if (_tray != null) _tray.ToolTipText = $"NetWorkers · Oturumda: {session.Peer.Label}";
        _window?.OnSessionChanged(session);
        switch (session)
        {
            case HostSession host:
                host.HandoverMs = Settings.HandoverSeconds * 1000;
                _window?.MinimizeForSession();
                _hostBar = new HostBarWindow(host);
                _hostBar.Show();
                break;
            case ViewerSession viewer:
                _viewer = new ViewerWindow(viewer);
                _viewer.Show();
                _viewer.Activate();
                break;
        }
    }

    private void OnSessionEnded(RemoteSession session, string? reason, bool byPeer)
    {
        if (Peers != null) Peers.Busy = false;
        if (_tray != null) _tray.ToolTipText = "NetWorkers";
        _window?.OnSessionChanged(null);
        _hostBar?.CloseAll();
        _hostBar = null;
        _viewer?.CloseFromSession();
        _viewer = null;
        if (byPeer || reason != null) _window?.ShowSessionEnded(session.Peer.Label, reason);
    }

    // ------------------------------------------------------------------ Pencere ve çıkış

    public void ShowMainWindow()
    {
        if (_window == null || IsExiting) return;
        if (!_window.IsVisible)
        {
            _window.Show();
            if (!IsSignedIn) _window.ShowLogin(null);
        }
        if (_window.WindowState == WindowState.Minimized) _window.WindowState = WindowState.Normal;
        _window.Activate();
    }

    public void ExitApplication()
    {
        if (IsExiting) return;
        IsExiting = true;
        Cleanup();
        _lifetime?.Shutdown();
    }

    private void Cleanup()
    {
        try
        {
            Settings?.Flush();
            EndServices();
        }
        catch (Exception ex)
        {
            Log.Error("Kapatma hatası", ex);
        }
        _tray?.Dispose();
        _tray = null;
    }
}

/// <summary>Tema renkleri ve ortak stiller.</summary>
public static class AppStyles
{
    public static void AddResources(IResourceDictionary resources)
    {
        var light = new ResourceDictionary
        {
            ["NwWindow"] = new SolidColorBrush(Color.Parse("#F4F6FA")),
            ["NwCard"] = new SolidColorBrush(Colors.White),
            ["NwCardBorder"] = new SolidColorBrush(Color.Parse("#E3E7EE")),
            ["NwPanel"] = new SolidColorBrush(Color.Parse("#F2FFFFFF")),
            ["NwSubtle"] = new SolidColorBrush(Color.Parse("#EEF1F6")),
        };
        var dark = new ResourceDictionary
        {
            ["NwWindow"] = new SolidColorBrush(Color.Parse("#16181D")),
            ["NwCard"] = new SolidColorBrush(Color.Parse("#20232A")),
            ["NwCardBorder"] = new SolidColorBrush(Color.Parse("#2E323B")),
            ["NwPanel"] = new SolidColorBrush(Color.Parse("#F2202329")),
            ["NwSubtle"] = new SolidColorBrush(Color.Parse("#2A2E36")),
        };
        resources.ThemeDictionaries[ThemeVariant.Light] = light;
        resources.ThemeDictionaries[ThemeVariant.Dark] = dark;
    }

    public static Styles Create()
    {
        var styles = new Styles();
        // Dolgulu düğmelerin üzerine gelince rengi kaybolmasın.
        foreach (var state in new[] { ":pointerover", ":pressed" })
        {
            var style = new Style(x => x.OfType<Button>().Class("filled").Class(state).Template().OfType<Avalonia.Controls.Presenters.ContentPresenter>());
            style.Setters.Add(new Setter(Avalonia.Controls.Presenters.ContentPresenter.BackgroundProperty, new Avalonia.Data.TemplateBinding(Button.BackgroundProperty)));
            style.Setters.Add(new Setter(Avalonia.Controls.Presenters.ContentPresenter.ForegroundProperty, Brushes.White));
            style.Setters.Add(new Setter(Visual.OpacityProperty, state == ":pressed" ? 0.8 : 0.9));
            styles.Add(style);
        }
        return styles;
    }
}
