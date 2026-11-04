using System.ComponentModel;
using System.IO;
using System.Diagnostics;
using System.Security.Principal;

namespace NetWorkers.Core;

/// <summary>
/// Her açılışta yönetici yetkisi. Bildirim dosyasında "requireAdministrator" kullanılmaz: v1.0.0'ın güncelleyicisi yeni exe'yi yükseltmeden
/// başlatır ve o bildirimle başlatma başarısız olur, güncelleme yarıda kalırdı. Bunun yerine uygulama açılınca kendini yönetici olarak
/// yeniden başlatır. Kullanıcı UAC'yi reddederse uygulama normal yetkiyle çalışmaya devam eder.
/// </summary>
public static class Elevation
{
    /// <summary>Yeniden başlatılan örneğe verilir; yükseltme başarısız olsa bile döngüye girilmez.</summary>
    public const string TriedArgument = "--elevation-tried";

    /// <summary>Yükseltme yapılmaz (otomatik sınamalar için).</summary>
    public const string SkipArgument = "--no-elevate";

    public static bool IsElevated
    {
        get
        {
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
    }

    /// <summary>Uygulamayı yönetici olarak yeniden başlatır. Başlatıldıysa true: bu örnek kapanmalıdır. UAC reddedildiyse false.</summary>
    public static bool TryRelaunch(IEnumerable<string> args)
    {
        var path = Environment.ProcessPath;
        if (path == null) return false;
        var start = new ProcessStartInfo(path)
        {
            UseShellExecute = true,
            Verb = "runas",
            WorkingDirectory = Path.GetDirectoryName(path)!,
        };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        start.ArgumentList.Add(TriedArgument);
        try
        {
            return Process.Start(start) != null;
        }
        catch (Win32Exception ex)
        {
            // 1223: kullanıcı UAC onayını reddetti.
            if (ex.NativeErrorCode != 1223) Log.Error("Yönetici olarak başlatılamadı", ex);
            return false;
        }
        catch (InvalidOperationException ex)
        {
            Log.Error("Yönetici olarak başlatılamadı", ex);
            return false;
        }
    }
}

/// <summary>Tek örnek denetimi: yönetici örneğin kilidini normal yetkili süreç açamaz; bu da "çalışıyor" demektir.</summary>
public static class SingleInstance
{
    public static bool IsRunning(string mutexName)
    {
        try
        {
            if (!Mutex.TryOpenExisting(mutexName, out var existing)) return false;
            existing.Dispose();
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return true;
        }
    }
}
