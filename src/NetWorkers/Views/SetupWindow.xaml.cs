using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Windows;
using System.Windows.Interop;
using Microsoft.Win32;
using NetWorkers.Core;
using NetWorkers.Services;
using Wpf.Ui.Controls;

namespace NetWorkers.Views;

/// <summary>
/// Kurulum penceresi. Kurulum dosyası bu uygulamayı geçici klasöre açıp normal yetkiyle çalıştırır; pencere yalnızca gösterir ve sorar.
/// Yönetici işlerini, UAC onayından sonra kurulum dosyasının kendisi (--worker) yapar ve ilerlemeyi adlandırılmış kanaldan bildirir.
/// </summary>
public partial class SetupWindow : FluentWindow
{
    /// <summary>Kurulum programına: kurulmadı, taşınabilir eski sürümü yerine koy.</summary>
    private const int ExitRestoreOld = 10;

    private enum Page
    {
        Start,
        Working,
        Done,
        Failed,
    }

    private readonly string _source = "";
    private readonly int _setupPid;
    private readonly string? _oldExe;
    private readonly Version? _installed;
    private bool _uninstall;
    private Page _page;

    private static Version Current => UpdateService.CurrentVersion;

    public SetupWindow(string[] args)
    {
        InitializeComponent();
        SourceInitialized += (_, _) => ThemeService.UpdateWindow(this);
        // Son eklenen kanca önce çalışır: başlık çubuğununki Loaded'da eklenir, bu yüzden daha sonra.
        Loaded += (_, _) => Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.ContextIdle,
            () => HwndSource.FromHwnd(new WindowInteropHelper(this).Handle)?.AddHook(KeepSize));
        _uninstall = args is ["uninstall", ..];
        for (var i = 1; i + 1 < args.Length; i += 2)
        {
            if (args[i] == "--source") _source = args[i + 1];
            else if (args[i] == "--pid") _ = int.TryParse(args[i + 1], out _setupPid);
            else if (args[i] == "--old") _oldExe = args[i + 1];
        }
        _installed = InstalledVersion();
        ShowStart();
    }

    /// <summary>
    /// Boyut sabittir. WPF-UI'nin başlık çubuğu ResizeMode=CanMinimize iken de kenarları tutulabilir gösterir; NoResize ise simge durumuna
    /// küçültmeyi kapatır.
    /// </summary>
    private IntPtr KeepSize(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        switch (message)
        {
            case 0x0112 /* WM_SYSCOMMAND */ when (wParam.ToInt64() & 0xFFF0) is 0xF000 or 0xF030 /* SC_SIZE, SC_MAXIMIZE */:
                handled = true;
                break;
            case 0x0084 /* WM_NCHITTEST */:
                var point = PointFromScreen(new Point((short)(lParam.ToInt64() & 0xFFFF), (short)((lParam.ToInt64() >> 16) & 0xFFFF)));
                const int border = 10;
                if (point.X >= border && point.X < ActualWidth - border && point.Y >= border && point.Y < ActualHeight - border) break;
                handled = true;
                return 1; // HTCLIENT
        }
        return IntPtr.Zero;
    }

    private static Version? InstalledVersion()
    {
        var exe = Path.Combine(AppPaths.InstallDir, "NetWorkers.exe");
        return File.Exists(exe) ? UpdateService.ParseTag(FileVersionInfo.GetVersionInfo(exe).ProductVersion ?? "") : null;
    }

    // ------------------------------------------------------------------ Sayfalar

    private void ShowStart()
    {
        _page = Page.Start;
        ProgressPanel.Visibility = Visibility.Collapsed;
        SecondaryButton.Visibility = Visibility.Visible;
        SecondaryButton.Content = "Vazgeç";
        PrimaryButton.IsEnabled = true;
        PrimaryButton.Visibility = Visibility.Visible;
        DesktopBox.Visibility = SettingsBox.Visibility = Visibility.Collapsed;
        RemoveButton.Visibility = Visibility.Collapsed;
        var version = Current.ToString(3);

        if (_uninstall)
        {
            Headline.Text = "NetWorkers kaldırılsın mı?";
            Details.Text = "Alınan dosyalar silinmez.";
            SettingsBox.Visibility = Visibility.Visible;
            PrimaryButton.Content = "Kaldır";
            return;
        }
        if (_installed > Current)
        {
            Headline.Text = "Daha yeni bir sürüm kurulu";
            Details.Text = $"Kurulu: v{_installed.ToString(3)}. Bu dosya: v{version}.";
            PrimaryButton.Visibility = Visibility.Collapsed;
            SecondaryButton.Content = "Kapat";
            return;
        }

        if (_installed == null)
        {
            Headline.Text = _oldExe != null ? $"NetWorkers v{version} sürümüne geç" : $"NetWorkers v{version}";
            Details.Text = _oldExe != null
                ? "NetWorkers bu bilgisayara kurulur. Ayarlarınız korunur."
                : "NetWorkers bu bilgisayara kurulur.";
            DesktopBox.Visibility = Visibility.Visible;
            PrimaryButton.Content = "Kur";
        }
        else
        {
            var repair = _installed == Current;
            Headline.Text = repair ? $"NetWorkers v{version} zaten kurulu" : $"NetWorkers v{version} sürümüne güncelle";
            Details.Text = repair
                ? "Onarabilir ya da kaldırabilirsiniz."
                : $"Kurulu: v{_installed.ToString(3)}. Ayarlarınız korunur.";
            PrimaryButton.Content = repair ? "Onar" : "Güncelle";
            RemoveButton.Visibility = Visibility.Visible;
        }
    }

    private void ShowNote(string? text)
    {
        Note.Text = text ?? "";
        Note.Visibility = text == null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void OnRemoveClicked(object sender, RoutedEventArgs e)
    {
        _uninstall = true;
        ShowNote(null);
        ShowStart();
    }

    private async void OnPrimaryClicked(object sender, RoutedEventArgs e)
    {
        switch (_page)
        {
            case Page.Start:
            case Page.Failed:
                await RunAsync();
                break;
            case Page.Done:
                if (!_uninstall) StartInstalled();
                Exit(0);
                break;
        }
    }

    private void OnSecondaryClicked(object sender, RoutedEventArgs e) => Close();

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        // İşlem sürerken kapatılamaz: yarım kalan kurulum geri alınabilmeli.
        if (_page == Page.Working)
        {
            e.Cancel = true;
            return;
        }
        if (!_exiting) Exit(_page != Page.Done && _oldExe != null ? ExitRestoreOld : 0);
    }

    private bool _exiting;

    private void Exit(int code)
    {
        _exiting = true;
        Application.Current.Shutdown(code);
    }

    // ------------------------------------------------------------------ İşlem

    private async Task RunAsync()
    {
        ShowNote(null);
        _page = Page.Working;
        PrimaryButton.IsEnabled = SecondaryButton.IsEnabled = RemoveButton.IsEnabled = DesktopBox.IsEnabled = SettingsBox.IsEnabled = false;
        Headline.Text = _uninstall ? "NetWorkers kaldırılıyor"
            : _installed == Current ? "NetWorkers onarılıyor"
            : _installed != null || _oldExe != null ? "NetWorkers güncelleniyor"
            : "NetWorkers kuruluyor";
        Details.Visibility = Visibility.Collapsed;
        ProgressPanel.Visibility = Visibility.Visible;
        Bar.Value = 0;
        StepText.Text = "Onayınız bekleniyor…";
        string? error;
        try
        {
            error = await RunWorkerAsync();
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            // Kullanıcı UAC'yi reddetti.
            Restore();
            ShowStart();
            ShowNote("Onay vermediğiniz için devam edilmedi.");
            return;
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or InvalidOperationException)
        {
            error = ex.Message;
        }
        Restore();
        ProgressPanel.Visibility = Visibility.Collapsed;
        DesktopBox.Visibility = SettingsBox.Visibility = Visibility.Collapsed;
        RemoveButton.Visibility = Visibility.Collapsed;

        if (error != null)
        {
            _page = Page.Failed;
            Headline.Text = _uninstall ? "Kaldırılamadı" : "Kurulamadı";
            Details.Text = error;
            PrimaryButton.Content = "Tekrar dene";
            SecondaryButton.Content = _oldExe != null ? "Eski sürüme dön" : "Kapat";
            return;
        }

        _page = Page.Done;
        if (_uninstall)
        {
            RemoveStartupEntry();
            Headline.Text = "NetWorkers kaldırıldı";
            Details.Text = SettingsBox.IsChecked != true ? "Ayarlarınız korundu."
                : await Task.Run(RemoveSettings) ? "Ayarlarınız da silindi."
                : "Ayarların bir bölümü silinemedi: %AppData%\\NetWorkers";
            PrimaryButton.Content = "Kapat";
            SecondaryButton.Visibility = Visibility.Collapsed;
        }
        else
        {
            Headline.Text = $"NetWorkers v{Current.ToString(3)} hazır";
            Details.Text = "Kurulum tamamlandı.";
            PrimaryButton.Content = "NetWorkers'ı aç";
            SecondaryButton.Content = "Kapat";
            if (_oldExe != null) SecondaryButton.Visibility = Visibility.Collapsed;
        }

        void Restore()
        {
            PrimaryButton.IsEnabled = SecondaryButton.IsEnabled = RemoveButton.IsEnabled = DesktopBox.IsEnabled = SettingsBox.IsEnabled = true;
            Details.Visibility = Visibility.Visible;
        }
    }

    /// <summary>Yönetici işini başlatır; hata açıklamasını, başarılıysa null döndürür.</summary>
    private async Task<string?> RunWorkerAsync()
    {
        var name = "NetWorkers.Setup." + Guid.NewGuid().ToString("N");
        var security = new PipeSecurity();
        using (var me = WindowsIdentity.GetCurrent())
            security.AddAccessRule(new PipeAccessRule(me.User!, PipeAccessRights.FullControl, AccessControlType.Allow));
        // Standart kullanıcıda UAC başka bir yönetici hesabıyla onaylanabilir.
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), PipeAccessRights.ReadWrite, AccessControlType.Allow));
        await using var pipe = NamedPipeServerStreamAcl.Create(name, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 0, 0, security);

        var arguments = $"--worker {(_uninstall ? "uninstall" : "install")} --pipe {name}";
        if (!_uninstall && _installed == null && DesktopBox.IsChecked == true) arguments += " --desktop";
        using var worker = await Task.Run(() => Process.Start(new ProcessStartInfo(_source, arguments)
        {
            UseShellExecute = true,
            Verb = "runas",
            WorkingDirectory = Environment.SystemDirectory,
        })) ?? throw new InvalidOperationException("Kurulum başlatılamadı.");

        using var gone = new CancellationTokenSource();
        _ = worker.WaitForExitAsync().ContinueWith(_ => gone.CancelAfter(1000), TaskScheduler.Default);
        try
        {
            await pipe.WaitForConnectionAsync(gone.Token);
            using var reader = new StreamReader(pipe);
            while (await reader.ReadLineAsync(gone.Token) is { } line)
            {
                var parts = line.Split('\t', 3);
                if (parts[0] == "ok") return null;
                if (parts[0] == "error") return parts[1];
                if (parts is ["step", var percent, var text] && double.TryParse(percent, out var value))
                {
                    Bar.Value = value;
                    StepText.Text = text;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        return "Kurulum programı beklenmedik biçimde kapandı.";
    }

    private void StartInstalled()
    {
        var start = new ProcessStartInfo(Path.Combine(AppPaths.InstallDir, "NetWorkers.exe")) { WorkingDirectory = AppPaths.InstallDir };
        var previous = _installed ?? (_oldExe != null && File.Exists(_oldExe) ? UpdateService.ParseTag(FileVersionInfo.GetVersionInfo(_oldExe).ProductVersion ?? "") : null);
        start.ArgumentList.Add("--after-setup");
        start.ArgumentList.Add(_setupPid.ToString());
        start.ArgumentList.Add(previous != null && previous < Current ? "updated" : "installed");
        start.ArgumentList.Add(previous?.ToString(3) ?? "-");
        if (_oldExe != null)
        {
            start.ArgumentList.Add(_oldExe);
            start.ArgumentList.Add(_source);
        }
        Process.Start(start)?.Dispose();
    }

    /// <summary>
    /// %AppData%\NetWorkers'ı (ayarlar, cihaz kimliği, günlükler) siler. Bu pencerede, normal yetkiyle yapılır: yönetici, kullanıcının
    /// değiştirebildiği bir klasörde silme yapmaz ve başka bir yönetici hesabıyla onaylansa da doğru kullanıcının ayarları silinir.
    /// </summary>
    private static bool RemoveSettings()
    {
        for (var i = 0; i < 12; i++)
        {
            try
            {
                if (Directory.Exists(AppPaths.DataDir)) Directory.Delete(AppPaths.DataDir, recursive: true);
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Yeni kapanan uygulama dosyaları kısa süre tutabilir.
                Thread.Sleep(250);
            }
        }
        return false;
    }

    private static void RemoveStartupEntry()
    {
        using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", writable: true);
        key?.DeleteValue(AppPaths.AppId, false);
    }
}
