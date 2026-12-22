using System.ComponentModel;
using System.Windows;
using System.Windows.Threading;
using NetWorkers.Core;
using NetWorkers.Media;
using NetWorkers.Net;
using NetWorkers.Services;
using NetWorkers.Session;
using NetWorkers.Views;

namespace NetWorkers;

public partial class App : Application
{
    public static AppSettings Settings { get; private set; } = null!;
    public static Identity Identity { get; private set; } = null!;
    public static NetworkStatusService Network { get; private set; } = null!;
    public static PeerService? Peers { get; private set; }
    public static SessionManager? Sessions { get; private set; }
    public static bool IsExiting { get; private set; }
    public static UpdateService Updates { get; } = new();
    /// <summary>Güncelleme indirilirken uygulama kapatılamaz ve yeni oturum açılamaz.</summary>
    public static bool IsUpdating { get; set; }

    /// <summary>Giriş yapılmış ve ağa katılınmış.</summary>
    public static bool IsSignedIn { get; private set; }

    private Mutex? _mutex;
    private TrayService? _tray;
    private MainWindow? _window;
    private DispatcherTimer? _networkLossTimer;
    private IncomingRequestWindow? _requestWindow;
    private HostBarWindow? _hostBar;
    private ViewerWindow? _viewer;
    private bool _updateOffered;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        string? instance = null;
        var minimized = false;
        (int Pid, string Outcome, string Version, string[] Files)? afterSetup = null;
        for (var i = 0; i < e.Args.Length; i++)
        {
            if (e.Args[i] == "--instance" && i + 1 < e.Args.Length) instance = e.Args[++i];
            else if (e.Args[i] == "--after-setup" && i + 3 < e.Args.Length && int.TryParse(e.Args[i + 1], out var setupPid))
            {
                afterSetup = (setupPid, e.Args[i + 2], e.Args[i + 3], e.Args[(i + 4)..]);
                break;
            }
            else if (e.Args[i] == "--minimized") minimized = true;
            else if (e.Args[i] == "--log") AppPaths.LoggingEnabled = true;
        }

        if (e.Args is ["--self-test"])
        {
            RunSelfTest();
            return;
        }
        if (e.Args is ["--setup", ..])
        {
            ThemeService.Apply(AppThemeMode.System);
            new SetupWindow(e.Args[1..]).Show();
            return;
        }

        AppPaths.Initialize(instance);
        var mutexName = $@"Local\{AppPaths.AppId}-{AppPaths.Instance}";
        // Yerine geçilen taşınabilir sürümün dosyaları, kurulum programı kapanınca silinir.
        if (afterSetup is { Files.Length: > 0 } replaced)
            Task.Run(() =>
            {
                WaitForExit(replaced.Pid);
                UpdateService.RemoveReplaced(replaced.Files);
            });

        // Tek örnek: ikinci kez açılırsa çalışan örneğin penceresi öne gelir.
        var isFirst = false;
        try
        {
            _mutex = new Mutex(true, mutexName, out isFirst);
        }
        catch (UnauthorizedAccessException)
        {
            // Yönetici olarak çalışan örneğin kilidi: normal yetkili bu süreç ikinci örnektir.
        }
        if (!isFirst)
        {
            InstancePipe.Send("");
            Shutdown();
            return;
        }
        InstancePipe.Listen(_ => Dispatcher.BeginInvoke(ShowMainWindow));

        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += (_, args) => Log.Error("İşlenmeyen hata", args.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            Log.Error("Gözlenmeyen görev hatası", args.Exception);
            args.SetObserved();
        };

        Settings = AppSettings.Load(AppPaths.SettingsFile);
        Log.Info($"Başlatılıyor. Örnek: {AppPaths.Instance}");
        ThemeService.Apply(Settings.Theme);
        Identity = IdentityStore.LoadOrCreate(AppPaths.IdentityFile);
        MediaRuntime.Start();

        Network = new NetworkStatusService();
        _tray = new TrayService();
        _tray.OpenRequested += ShowMainWindow;
        _tray.ExitRequested += ExitApplication;
        Network.Changed += status => Dispatcher.BeginInvoke(() => OnNetworkChanged(status));

        Settings.PropertyChanged += OnSettingsChanged;

        _window = new MainWindow();
        MainWindow = _window;
        // Windows ile başlatıldıysa ve ad biliniyorsa doğrudan arka planda ağa katılır; böylece gelen istekler alınabilir.
        if (minimized && !string.IsNullOrWhiteSpace(Settings.DisplayName))
        {
            _ = SignInInBackgroundAsync();
            _ = CheckForUpdatesAsync();
            return;
        }
        _window.Show();
        _window.ShowLogin(null);
        if (afterSetup is { } setup) _window.ShowSetupOutcome(setup.Outcome, setup.Version);
        _ = CheckForUpdatesAsync();
    }

    private static void WaitForExit(int pid)
    {
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(pid);
            process.WaitForExit(20_000);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception)
        {
            // Zaten kapanmış.
        }
    }

    /// <summary>Kurulum programı yeni sürümü yerine koyduktan sonra çalıştırır: arayüz bu bilgisayarda açılabiliyor mu.</summary>
    private void RunSelfTest()
    {
        Log.Disabled = true;
        try
        {
            Settings = new AppSettings();
            ThemeService.Apply(AppThemeMode.Dark);
            _ = new MainWindow();
            Environment.Exit(0);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            Environment.Exit(1);
        }
    }

    // ------------------------------------------------------------------ Güncelleme

    /// <summary>Açılıştaki otomatik denetim.</summary>
    private async Task CheckForUpdatesAsync()
    {
        await Updates.CheckAsync();
        if (Updates.Available == null) return;
        if (_window is { IsVisible: true }) OfferPendingUpdate();
        else _tray?.ShowBalloon("Yeni NetWorkers sürümü var", "Güncellemek için uygulamayı açın.");
    }

    /// <summary>
    /// Bekleyen güncellemeyi bir kez sorar. Oturum sürerken ya da pencere görünmezken sorulmaz: destek oturumunun ortasında açılır
    /// pencere çıkmasın. Oturum bitince ya da pencere açılınca yeniden denenir.
    /// </summary>
    private async void OfferPendingUpdate()
    {
        if (_updateOffered || IsUpdating || IsExiting || Updates.Available is not { } update || Sessions?.Active != null) return;
        if (_window is not { IsVisible: true } window) return;
        _updateOffered = true;
        await window.Dialogs.WhenClosedAsync();
        if (Sessions?.Active != null)
        {
            _updateOffered = false;
            return;
        }
        await window.PromptUpdateAsync(update);
    }

    private void OnSettingsChanged(object? sender, PropertyChangedEventArgs args)
    {
        switch (args.PropertyName)
        {
            case nameof(AppSettings.Theme):
                ThemeService.Apply(Settings.Theme);
                break;
            case nameof(AppSettings.StartWithWindows):
                StartupService.Apply(Settings.StartWithWindows);
                break;
            case nameof(AppSettings.HandoverSeconds):
                if (Sessions?.Active is HostSession active) active.HandoverMs = Settings.HandoverSeconds * 1000;
                break;
        }
    }

    private async Task SignInInBackgroundAsync()
    {
        var result = await BeginSessionAsync();
        if (result == PreflightResult.Ok)
        {
            CompleteSignIn();
            return;
        }
        // Ad çakışması gibi bir durum kullanıcıya sorulmalı.
        EndSignIn(null);
        ShowMainWindow();
    }

    // ------------------------------------------------------------------ Giriş

    /// <summary>Ağ servislerini kurar ve ön kontrolü yapar (aynı kimlik / aynı ad).</summary>
    public async Task<PreflightResult> BeginSessionAsync()
    {
        EndServices();
        var sessions = new SessionManager(Identity, () => Settings.DisplayName, () => Settings.Role, () => Settings.Quality, Dispatcher, AppPaths.DownloadsDir,
            broker: Secure.SecureBroker.TryConnect, isDark: () => ThemeService.IsDark);
        sessions.Start();
        var peers = new PeerService(Identity, Settings, Dispatcher, () => sessions.Port);
        peers.DuplicateDetected += () => EndSignIn("Bu kimlik ağda başka bir örnekte zaten açık. Aynı kimlik aynı anda yalnızca bir yerde kullanılabilir.");
        sessions.IncomingRequested += request => Dispatcher.BeginInvoke(() => OnIncomingRequest(request));
        sessions.SessionStarted += session => Dispatcher.Invoke(() => OnSessionStarted(session));
        sessions.SessionEnded += (session, reason, byPeer) => Dispatcher.BeginInvoke(() => OnSessionEnded(session, reason, byPeer));
        Sessions = sessions;
        Peers = peers;

        Log.Info($"Oturum açılıyor: {Settings.DisplayName} ({Identity.Id[..8]})");
        var result = await peers.StartAsync();
        if (result == PreflightResult.DuplicateSession)
            EndSignIn("Bu kimlik ağda başka bir örnekte zaten açık. Aynı kimlik aynı anda yalnızca bir yerde kullanılabilir; son açılan örneğe izin verilmez.");
        return result;
    }

    /// <summary>Ön kontrol tamam: ağa katıl ve ana ekranı göster.</summary>
    public void CompleteSignIn()
    {
        if (Peers == null) return;
        Peers.Join();
        IsSignedIn = true;
        if (Settings.StartWithWindows) StartupService.Apply(true);
        _window?.ShowShell();
    }

    /// <summary>Giriş ekranına döner; <paramref name="reason"/> verilirse açıklama gösterilir.</summary>
    public void EndSignIn(string? reason)
    {
        _networkLossTimer?.Stop();
        IsSignedIn = false;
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

    private void OnNetworkChanged(NetworkStatus status)
    {
        if (!IsSignedIn) return;
        if (status.IsConnected)
        {
            _networkLossTimer?.Stop();
            // Ağa yeniden bağlanıldığında diğer cihazları beklemeden bul.
            _ = Peers?.RescanAsync();
            return;
        }
        // Kısa kesintiler (ör. DHCP yenilemesi) oturumu kapatmasın.
        _networkLossTimer ??= new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        _networkLossTimer.Tick -= OnNetworkLossTimeout;
        _networkLossTimer.Tick += OnNetworkLossTimeout;
        _networkLossTimer.Start();
    }

    private void OnNetworkLossTimeout(object? sender, EventArgs e)
    {
        _networkLossTimer?.Stop();
        if (IsSignedIn && !Network.Current.IsConnected)
            EndSignIn("Ağ bağlantısı kesildi. Yeniden bağlandığınızda tekrar giriş yapabilirsiniz.");
    }

    // ------------------------------------------------------------------ İstek ve oturum

    private void OnIncomingRequest(IncomingRequest request)
    {
        // Güncelleme bitince uygulama yeniden başlar; yeni oturum açılmamalı.
        if (IsUpdating)
        {
            request.Decline();
            return;
        }
        // Onayı hizmetin penceresi alıyor.
        if (request.AskedByService) return;
        _requestWindow?.Close();
        _requestWindow = new IncomingRequestWindow(request);
        _requestWindow.Closed += (_, _) => _requestWindow = null;
        _requestWindow.Show();
    }

    private void OnSessionStarted(RemoteSession session)
    {
        if (Peers != null) Peers.Busy = true;
        _tray?.SetStatus($"Oturumda: {session.Peer.Label}");
        _window?.OnSessionChanged(session);
        switch (session)
        {
            case HostSession host:
                // Pencereler ilk paketlerden önce hazır olsun; akış Start ile başlar.
                _window?.MinimizeForSession();
                host.HandoverMs = Settings.HandoverSeconds * 1000;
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
        _tray?.SetStatus(null);
        _window?.OnSessionChanged(null);
        _hostBar?.CloseWithFade();
        _hostBar = null;
        _viewer?.Close();
        _viewer = null;
        // Sonlandıran kendisiyse ve ayrıca bir neden yoksa bilgi penceresi gerekmez.
        if (byPeer || reason != null) _window?.ShowSessionEnded(session.Peer.Label, reason);
        OfferPendingUpdate();
    }

    // ------------------------------------------------------------------ Pencere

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
        // Başka bir uygulama odaktaysa öne getirmek için kısa süreli Topmost hilesi.
        _window.Topmost = true;
        _window.Topmost = false;
        _window.Focus();
        OfferPendingUpdate();
    }

    /// <summary>Pencere kapatıldığında arka planda çalışmaya devam edildiğini bir kez bildirir.</summary>
    public void OnWindowHiddenToTray()
    {
        if (Settings.BackgroundHintShown) return;
        Settings.BackgroundHintShown = true;
        _tray?.ShowBalloon(AppPaths.AppName + " arka planda çalışıyor",
            "Gelen destek isteklerini almaya devam edeceksiniz. Tamamen kapatmak için bildirim alanındaki simgeye sağ tıklayın.");
    }

    public void ExitApplication()
    {
        if (IsExiting || IsUpdating) return;
        IsExiting = true;
        try
        {
            EndServices();
        }
        catch (Exception ex)
        {
            Log.Error("Kapatma hatası", ex);
        }
        _tray?.Dispose();
        _tray = null;
        try
        {
            // Pencerenin kendi kapanışı sırasında çağrıldıysa tekrar kapatılamaz; Shutdown yine çalışmalı.
            if (_window is { IsClosing: false }) _window.Close();
        }
        catch (InvalidOperationException ex)
        {
            Log.Error("Pencere kapatılamadı", ex);
        }
        Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        Settings?.Flush();
        _tray?.Dispose();
        try
        {
            if (!IsExiting) EndServices();
            _mutex?.ReleaseMutex();
        }
        catch (Exception ex) when (ex is ApplicationException or ObjectDisposedException)
        {
        }
        base.OnExit(e);
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Log.Error("Arayüz hatası", e.Exception);
        e.Handled = true;
    }
}
