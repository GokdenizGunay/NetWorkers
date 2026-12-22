using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32;

namespace NetWorkers.Setup;

/// <summary>
/// Yönetici (ya da SYSTEM) yetkisiyle yapılan işler. Dışarıdan yol almaz: hedefler sabittir, dosyalar exe'nin kendi içinden gelir.
/// Kullanıcının ortam değişkenlerine de güvenilmez. Yeni sürüm denenip onaylanana kadar eskisi yanında durur; hata olursa geri konur.
/// </summary>
internal static class Installer
{
    private const string ServiceName = "NetWorkers";
    private const string UninstallKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\NetWorkers";
    private static readonly string[] FirewallRules = ["NetWorkers (TCP)", "NetWorkers (UDP)"];

    private static readonly string ProgramFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
    public static readonly string InstallDir = Path.Combine(ProgramFiles, "NetWorkers");
    private static readonly string NewDir = InstallDir + ".new";
    private static readonly string OldDir = InstallDir + ".old";
    private static readonly string TrashDir = InstallDir + ".trash";
    private static readonly string AppExe = Path.Combine(InstallDir, "NetWorkers.exe");
    private static readonly string ServiceExe = Path.Combine(InstallDir, "NetWorkers.Service.exe");
    private static readonly string StartMenuLink = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms), "NetWorkers.lnk");
    private static readonly string DesktopLink = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory), "NetWorkers.lnk");

    private static Version ThisVersion => Normalize(typeof(Installer).Assembly.GetName().Version!);
    private static Version Normalize(Version v) => new(v.Major, v.Minor, Math.Max(v.Build, 0));

    private static Action<double, string> _report = (_, _) => { };
    private static uint _windowProcess;

    // ------------------------------------------------------------------ Girişler

    /// <summary>Kurulum penceresinin UAC ile başlattığı işçi. Pencereden yalnızca ne yapılacağını öğrenir, ona yalnızca ilerleme yazar.</summary>
    public static int RunWorker(string mode, string pipeName, bool desktop)
    {
        using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.Out, PipeOptions.None, TokenImpersonationLevel.Anonymous);
        pipe.Connect(10_000);
        Native.GetNamedPipeServerProcessId(pipe.SafePipeHandle, out _windowProcess);
        void Line(string text)
        {
            try
            {
                pipe.Write(Encoding.UTF8.GetBytes(text.Replace("\r", "").Replace("\n", " ") + "\n"));
            }
            catch (IOException)
            {
                // Pencere kapandı; iş yine de tamamlanır.
            }
        }
        _report = (percent, text) => Line($"step\t{(int)percent}\t{text}");
        try
        {
            if (!Native.IsElevated()) throw new InvalidOperationException("Onay verilmedi.");
            if (mode == "install") Install(desktop);
            else Uninstall();
            Line("ok");
            return 0;
        }
        catch (Exception ex)
        {
            Line("error\t" + ex.Message.Replace('\t', ' '));
            return 1;
        }
    }

    /// <summary>Hizmetin başlattığı sessiz güncelleme. Bitince uygulamayı kullanıcının oturumunda, onun yetkisiyle açar.</summary>
    public static int RunServiceUpdate(uint session)
    {
        using (var me = WindowsIdentity.GetCurrent())
            if (!me.IsSystem) return 1;
        var before = InstalledVersion();
        string[] args;
        try
        {
            Install(desktop: false);
            args = ["--after-setup", Environment.ProcessId.ToString(), "updated", before?.ToString(3) ?? "-"];
        }
        catch (Exception ex)
        {
            WriteLog(ex);
            args = ["--after-setup", Environment.ProcessId.ToString(), "failed", ThisVersion.ToString(3)];
        }
        if (File.Exists(AppExe)) Native.StartInSession(session, AppExe, args);
        return 0;
    }

    /// <summary>Hizmetin günlüğünün yanına (SYSTEM profili; yalnızca yöneticiler).</summary>
    private static void WriteLog(Exception ex)
    {
        try
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "NetWorkers", "logging");
            Directory.CreateDirectory(dir);
            File.AppendAllText(Path.Combine(dir, $"{DateTime.Now:yyyy-MM-dd}-setup.log"), $"{DateTime.Now:HH:mm:ss} {ex}\n");
        }
        catch (Exception inner) when (inner is IOException or UnauthorizedAccessException)
        {
        }
    }

    // ------------------------------------------------------------------ Kurulum

    private static void Install(bool desktop)
    {
        using var single = Lock();
        Recover();
        var previous = InstalledVersion();
        if (previous > ThisVersion) throw new InvalidOperationException($"Daha yeni bir sürüm kurulu (v{previous.ToString(3)}).");
        RefuseDuringSession();

        _report(2, "Dosyalar hazırlanıyor…");
        DeleteDirectory(NewDir);
        try
        {
            Payload.Extract(NewDir, p => _report(2 + p * 50, "Dosyalar hazırlanıyor…"));
        }
        catch
        {
            TryDeleteDirectory(NewDir);
            throw;
        }

        RefuseDuringSession();
        _report(55, "Açık NetWorkers kapatılıyor…");
        var swapped = false;
        try
        {
            StopService();
            StopApp();
            _report(62, "Dosyalar yerleştiriliyor…");
            if (Directory.Exists(InstallDir)) Move(InstallDir, OldDir);
            swapped = true;
            Move(NewDir, InstallDir);

            _report(68, "NetWorkers hazırlanıyor…");
            RegisterService();
            StartService();
            _report(76, "Yeni sürüm deneniyor…");
            CheckService();
            CheckApp();
            _report(86, "Ağ izni ekleniyor…");
            AddFirewallRules();
            _report(92, "Kısayollar ekleniyor…");
            Register(ThisVersion);
            Shortcut.Create(StartMenuLink, AppExe, InstallDir, "Yerel ağ uzaktan destek uygulaması");
            if (desktop) Shortcut.Create(DesktopLink, AppExe, InstallDir, "Yerel ağ uzaktan destek uygulaması");
        }
        catch (Exception ex)
        {
            _report(95, "Sorun çıktı, eski durum geri yükleniyor…");
            try
            {
                RollBack(swapped, previous, desktop);
            }
            catch (Exception inner)
            {
                throw new InvalidOperationException($"{ex.Message} Eski sürüm de geri yüklenemedi: {inner.Message}", ex);
            }
            throw new InvalidOperationException(ex.Message.TrimEnd('.') + ". " + (previous != null ? $"v{previous.ToString(3)} geri yüklendi." : "Yapılan değişiklikler geri alındı."), ex);
        }

        // Buradan sonrası geri alınmaz. Eski klasör önce yeniden adlandırılır: ".old" varsa kurulum yarım kalmış demektir.
        if (Directory.Exists(OldDir))
        {
            TryDeleteDirectory(TrashDir);
            try
            {
                Move(OldDir, Directory.Exists(TrashDir) ? TrashDir + Guid.NewGuid().ToString("N") : TrashDir);
            }
            catch (IOException)
            {
                TryDeleteDirectory(OldDir);
            }
            foreach (var trash in Directory.EnumerateDirectories(ProgramFiles, "NetWorkers.trash*")) TryDeleteDirectory(trash);
        }
        _report(100, "Tamamlandı");
    }

    private static void RollBack(bool swapped, Version? previous, bool desktop)
    {
        if (swapped)
        {
            StopService();
            StopApp();
            if (Directory.Exists(OldDir))
            {
                DeleteDirectory(InstallDir);
                Move(OldDir, InstallDir);
            }
            else if (previous == null)
            {
                DeleteDirectory(InstallDir);
            }
        }
        TryDeleteDirectory(NewDir);
        if (previous != null)
        {
            RegisterService();
            StartService();
            AddFirewallRules();
            Register(previous);
        }
        else
        {
            RemoveRegistrations();
        }
    }

    /// <summary>Önceki kurulum yarıda kesildiyse (elektrik kesintisi) son çalışan sürümü yerine koyar.</summary>
    private static void Recover()
    {
        if (Directory.Exists(OldDir))
        {
            StopService();
            StopApp();
            DeleteDirectory(InstallDir);
            Move(OldDir, InstallDir);
        }
        foreach (var trash in Directory.EnumerateDirectories(ProgramFiles, "NetWorkers.trash*")) TryDeleteDirectory(trash);
    }

    private static Version? InstalledVersion()
    {
        if (!File.Exists(AppExe)) return null;
        var info = FileVersionInfo.GetVersionInfo(AppExe);
        return new Version(info.FileMajorPart, info.FileMinorPart, info.FileBuildPart);
    }

    private static FileStream Lock()
    {
        try
        {
            return new FileStream(InstallDir + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
        }
        catch (IOException)
        {
            throw new InvalidOperationException("Başka bir NetWorkers kurulumu sürüyor.");
        }
    }

    // ------------------------------------------------------------------ Süreçler

    /// <summary>Yardımcı yalnızca destek oturumu sürerken, kullanıcının oturumunda çalışır (hizmet 0. oturumdadır).</summary>
    private static void RefuseDuringSession()
    {
        foreach (var (pid, path) in Native.Processes())
            if (string.Equals(path, ServiceExe, StringComparison.OrdinalIgnoreCase) && Native.SessionOf(pid) != 0)
                throw new InvalidOperationException("Destek oturumu sürüyor. Önce oturumu sonlandırın.");
    }

    /// <summary>Kurulu sürümün bütün süreçlerini ve bu oturumda açık kalmış taşınabilir NetWorkers'ı kapatır.</summary>
    private static void StopApp()
    {
        var self = Environment.ProcessPath!;
        var mySession = Native.SessionOf((uint)Environment.ProcessId);
        foreach (var (pid, path) in Native.Processes())
        {
            if (pid == (uint)Environment.ProcessId || pid == _windowProcess || string.Equals(path, self, StringComparison.OrdinalIgnoreCase)) continue;
            var installed = path.StartsWith(InstallDir + "\\", StringComparison.OrdinalIgnoreCase);
            var portable = mySession != 0 && Native.SessionOf(pid) == mySession && Path.GetFileName(path).StartsWith("NetWorkers", StringComparison.OrdinalIgnoreCase)
                           && !path.Contains(@"\NetWorkers-Setup-", StringComparison.OrdinalIgnoreCase) && IsNetWorkersApp(path);
            if (installed || portable) Native.Terminate(pid);
        }
    }

    private static bool IsNetWorkersApp(string path)
    {
        try
        {
            var info = FileVersionInfo.GetVersionInfo(path);
            return info.ProductName == "NetWorkers" && info.FileDescription == "NetWorkers";
        }
        catch (FileNotFoundException)
        {
            return false;
        }
    }

    // ------------------------------------------------------------------ Hizmet

    private static void RegisterService()
    {
        ServiceControl.CreateOrUpdate(ServiceName, "NetWorkers", $"\"{ServiceExe}\" --service",
            "Onaylanan destek oturumlarında UAC, kilit ve Ctrl+Alt+Del ekranlarının görülmesini ve kontrol edilmesini sağlar. Oturum yokken yalnızca bekler.");
    }

    private static void StartService() => ServiceControl.Start(ServiceName);

    private static void StopService() => ServiceControl.Stop(ServiceName);

    /// <summary>Hizmet gerçekten çalışıyor ve kanalını kendisi açmış olmalı.</summary>
    private static void CheckService()
    {
        for (var i = 0; i < 60; i++)
        {
            var pid = ServiceControl.ProcessId(ServiceName);
            if (pid == 0) break;
            if (Native.PipeServer("NetWorkers.Service") == pid)
            {
                Thread.Sleep(1000);
                if (ServiceControl.ProcessId(ServiceName) == pid) return;
                break;
            }
            Thread.Sleep(250);
        }
        throw new InvalidOperationException("NetWorkers başlatılamadı.");
    }

    /// <summary>Yeni sürümün arayüzü bu bilgisayarda açılabiliyor mu.</summary>
    private static void CheckApp()
    {
        var start = new ProcessStartInfo(AppExe, "--self-test") { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = InstallDir };
        CleanEnvironment(start);
        using var process = Process.Start(start)!;
        if (!process.WaitForExit(45_000))
        {
            process.Kill();
            throw new InvalidOperationException("Yeni sürüm açılamadı.");
        }
        if (process.ExitCode != 0) throw new InvalidOperationException("Yeni sürüm açılamadı.");
    }

    /// <summary>
    /// Kullanıcı kendi ortam değişkenlerini değiştirebilir (ör. DOTNET_STARTUP_HOOKS .NET süreçlerine kod yükletir). Yönetici yetkisiyle
    /// başlatılan süreçlere yalnızca bilinen değerler verilir.
    /// </summary>
    private static void CleanEnvironment(ProcessStartInfo start)
    {
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        start.Environment.Clear();
        start.Environment["SystemRoot"] = windows;
        start.Environment["windir"] = windows;
        start.Environment["SystemDrive"] = Path.GetPathRoot(windows)!.TrimEnd('\\');
        start.Environment["PATH"] = Environment.SystemDirectory + ";" + windows;
        start.Environment["ProgramData"] = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        start.Environment["ProgramFiles"] = ProgramFiles;
        start.Environment["TEMP"] = start.Environment["TMP"] = Path.Combine(windows, "Temp");
    }

    // ------------------------------------------------------------------ Güvenlik duvarı

    private static void AddFirewallRules()
    {
        // Windows Güvenlik Duvarı kapatılmış ya da yerine başka bir ürün kurulmuşsa eklenecek kural yoktur.
        if (ServiceControl.ProcessId("mpssvc") == 0) return;
        RemoveFirewallRules();
        foreach (var protocol in new[] { "TCP", "UDP" })
            if (Netsh($"advfirewall firewall add rule name=\"NetWorkers ({protocol})\" description=\"NetWorkers yerel ağ bağlantıları\" dir=in action=allow " +
                      $"program=\"{AppExe}\" protocol={protocol} profile=private,domain enable=yes") != 0)
                throw new InvalidOperationException("Ağ izni eklenemedi.");
    }

    private static void RemoveFirewallRules()
    {
        foreach (var rule in FirewallRules) Netsh($"advfirewall firewall delete rule name=\"{rule}\"");
    }

    private static int Netsh(string arguments)
    {
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "netsh.exe"), arguments)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Environment.SystemDirectory,
        };
        CleanEnvironment(start);
        using var process = Process.Start(start)!;
        return process.WaitForExit(30_000) ? process.ExitCode : -1;
    }

    // ------------------------------------------------------------------ Windows kaydı

    private static void Register(Version version)
    {
        using var key = Registry.LocalMachine.CreateSubKey(UninstallKey);
        var setup = Path.Combine(InstallDir, "NetWorkers.Setup.exe");
        key.SetValue("DisplayName", "NetWorkers");
        key.SetValue("DisplayVersion", version.ToString(3));
        key.SetValue("Publisher", "Gökdeniz G.");
        key.SetValue("DisplayIcon", AppExe);
        key.SetValue("InstallLocation", InstallDir);
        key.SetValue("UninstallString", $"\"{setup}\" --uninstall");
        key.SetValue("URLInfoAbout", "https://github.com/GokdenizGunay/NetWorkers");
        key.SetValue("NoModify", 1);
        key.SetValue("NoRepair", 1);
        key.SetValue("EstimatedSize", (int)(new DirectoryInfo(InstallDir).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length) / 1024), RegistryValueKind.DWord);
    }

    private static void RemoveRegistrations()
    {
        ServiceControl.Delete(ServiceName);
        RemoveFirewallRules();
        Registry.LocalMachine.DeleteSubKeyTree(UninstallKey, false);
        File.Delete(StartMenuLink);
        File.Delete(DesktopLink);
    }

    // ------------------------------------------------------------------ Kaldırma

    private static void Uninstall()
    {
        using var single = Lock();
        RefuseDuringSession();
        _report(10, "NetWorkers kapatılıyor…");
        StopService();
        StopApp();
        _report(35, "İzinler kaldırılıyor…");
        RemoveRegistrations();
        Registry.LocalMachine.DeleteSubKeyTree(@"SOFTWARE\NetWorkers", false);
        _report(60, "Dosyalar siliniyor…");
        MoveSelfAside();
        DeleteDirectory(InstallDir);
        foreach (var dir in Directory.EnumerateDirectories(ProgramFiles, "NetWorkers.*"))
            if (Path.GetFileName(dir) is "NetWorkers.new" or "NetWorkers.old" or "NetWorkers.update" || Path.GetFileName(dir).StartsWith("NetWorkers.trash"))
                TryDeleteDirectory(dir);
        _report(100, "Tamamlandı");
    }

    /// <summary>Kurulu kaldırma programı kendi klasörünü silebilsin: çalışan exe silinemez ama taşınabilir.</summary>
    private static void MoveSelfAside()
    {
        var self = Environment.ProcessPath!;
        if (!self.StartsWith(InstallDir + "\\", StringComparison.OrdinalIgnoreCase)) return;
        var aside = Path.Combine(ProgramFiles, $"NetWorkers.{Guid.NewGuid():N}.tmp");
        File.Move(self, aside);
        Native.DeleteOnReboot(aside);
    }

    // ------------------------------------------------------------------ Dosyalar

    /// <summary>Virüs tarayıcı ya da yeni kapanan süreç klasörü kısa süre tutabilir.</summary>
    private static void Retry(Action action)
    {
        for (var i = 0; ; i++)
        {
            try
            {
                action();
                return;
            }
            catch (Exception ex) when (i < 40 && ex is IOException or UnauthorizedAccessException)
            {
                if (i >= 40) throw;
                Thread.Sleep(250);
            }
        }
    }

    private static void Move(string from, string to) => Retry(() => Directory.Move(from, to));

    private static void DeleteDirectory(string path) => Retry(() =>
    {
        if (Directory.Exists(path)) Directory.Delete(path, true);
    });

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
