using Microsoft.Win32;
using NetWorkers.Core;

namespace NetWorkers.Services;

/// <summary>Windows oturumu açıldığında uygulamayı arka planda başlatma (HKCU\...\Run).</summary>
public static class StartupService
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    private static string ValueName => AppPaths.Instance == "default" ? AppPaths.AppId : $"{AppPaths.AppId}-{AppPaths.Instance}";

    public static void Apply(bool enabled)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: true) ?? Registry.CurrentUser.CreateSubKey(RunKey);
            if (enabled)
            {
                var exe = Environment.ProcessPath ?? "";
                var args = "--minimized" + (AppPaths.Instance == "default" ? "" : $" --instance {AppPaths.Instance}");
                key.SetValue(ValueName, $"\"{exe}\" {args}");
            }
            else if (key.GetValue(ValueName) != null)
            {
                key.DeleteValue(ValueName, false);
            }
        }
        catch (Exception ex)
        {
            Log.Error("Başlangıç ayarı uygulanamadı", ex);
        }
    }
}
