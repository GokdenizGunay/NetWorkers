using System.Diagnostics;

namespace NetWorkers.Setup;

/// <summary>
/// Kurulum penceresini hazırlar. Pencere, uygulamanın kendisidir (NetWorkers.exe --setup): dosyalar geçici klasöre açılır ve her zaman
/// normal yetkiyle çalıştırılır. Yönetici yetkisi yalnızca --worker'dadır ve o, geçici klasörden hiçbir şey çalıştırmaz.
/// </summary>
internal static class Bootstrap
{
    private const string TempPrefix = "NetWorkers-Setup-";
    /// <summary>Pencere: kurulmadı, eski taşınabilir sürümü yerine koy (SetupWindow.ExitRestoreOld).</summary>
    private const int ExitRestoreOld = 10;

    public static int Run(string[] args)
    {
        // 1.1.0 ve 1.2.0 yönetici olarak çalışıp bu exe'yi de öyle başlatır. Kullanıcının yazabildiği geçici klasördeki dosyalar yönetici
        // yetkisiyle çalıştırılmasın diye önce normal yetkiye dönülür. UAC tamamen kapalıysa her şey zaten yöneticidir.
        if (Native.IsElevated() && !args.Contains("--relaunched"))
        {
            Native.StartAsShellUser(Environment.ProcessPath!, [.. args, "--relaunched"]);
            return 0;
        }

        string? old = null;
        for (var i = 0; i + 2 < args.Length; i++)
        {
            if (args[i] != "--updated-from" || !int.TryParse(args[i + 1], out var pid)) continue;
            WaitForExit(pid);
            old = ReplacedVersion(args[i + 2]);
            break;
        }

        CleanTemp();
        var temp = Path.Combine(Path.GetTempPath(), TempPrefix + Guid.NewGuid().ToString("N"));
        var self = Environment.ProcessPath!;
        var uninstall = !Payload.Exists || args.Contains("--uninstall");
        try
        {
            if (Payload.Exists) Payload.Extract(temp);
            else Copy(Path.GetDirectoryName(self)!, temp);

            var start = new ProcessStartInfo(Path.Combine(temp, "NetWorkers.exe")) { UseShellExecute = false, WorkingDirectory = temp };
            start.ArgumentList.Add("--setup");
            start.ArgumentList.Add(uninstall ? "uninstall" : "install");
            start.ArgumentList.Add("--source");
            start.ArgumentList.Add(self);
            start.ArgumentList.Add("--pid");
            start.ArgumentList.Add(Environment.ProcessId.ToString());
            if (old != null)
            {
                start.ArgumentList.Add("--old");
                start.ArgumentList.Add(old);
            }
            int code;
            using (var window = Process.Start(start)!)
            {
                window.WaitForExit();
                code = window.ExitCode;
            }
            if (old != null && (code == ExitRestoreOld || (code != 0 && !File.Exists(Path.Combine(Installer.InstallDir, "NetWorkers.exe"))))) RestoreOld(self, old);
        }
        finally
        {
            Delete(temp);
        }
        return 0;
    }

    /// <summary>Eski güncelleyici çalışan exe'yi "&lt;ad&gt;.old.exe" yapıp bu dosyayı onun yerine koyar; başka bir yol kabul edilmez.</summary>
    private static string? ReplacedVersion(string path)
    {
        var self = Environment.ProcessPath!;
        var expected = Path.Combine(Path.GetDirectoryName(self)!, Path.GetFileNameWithoutExtension(self) + ".old.exe");
        return string.Equals(Path.GetFullPath(path), expected, StringComparison.OrdinalIgnoreCase) && File.Exists(expected) ? expected : null;
    }

    /// <summary>Kullanıcı kurmaktan vazgeçti ya da kurulum olmadı: taşınabilir eski sürüm yerine döner ve açılır.</summary>
    private static void RestoreOld(string self, string old)
    {
        // Çalışan exe silinemez ama taşınabilir. Geçici klasör başka diskteyse yanında kalır.
        var aside = Path.Combine(Path.GetTempPath(), $"{TempPrefix}{Guid.NewGuid():N}.exe");
        try
        {
            if (string.Equals(Path.GetPathRoot(aside), Path.GetPathRoot(self), StringComparison.OrdinalIgnoreCase)) File.Move(self, aside);
            else File.Move(self, aside = old + ".tmp");
        }
        catch (IOException)
        {
            File.Move(self, aside = old + ".tmp");
        }
        File.Move(old, self);
        using var process = Process.Start(new ProcessStartInfo(self) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(self)! });
    }

    private static void WaitForExit(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            process.WaitForExit(20_000);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
        }
    }

    private static void Copy(string from, string to)
    {
        foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(to, Path.GetRelativePath(from, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }
    }

    /// <summary>Yarım kalmış eski kurulumların geçici dosyaları. Süren bir kurulumunkiler kilitli olduğu için silinemez.</summary>
    private static void CleanTemp()
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(Path.GetTempPath(), TempPrefix + "*.exe")) TryDelete(() => File.Delete(file));
            foreach (var dir in Directory.EnumerateDirectories(Path.GetTempPath(), TempPrefix + "*"))
                if (Directory.GetCreationTimeUtc(dir) < DateTime.UtcNow.AddHours(-1)) TryDelete(() => Directory.Delete(dir, true));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static void Delete(string directory)
    {
        for (var i = 0; i < 20 && Directory.Exists(directory); i++)
        {
            if (TryDelete(() => Directory.Delete(directory, true))) return;
            Thread.Sleep(250);
        }
    }

    private static bool TryDelete(Action delete)
    {
        try
        {
            delete();
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
