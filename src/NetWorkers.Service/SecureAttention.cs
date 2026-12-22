using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using NetWorkers.Core;

namespace NetWorkers.Service;

/// <summary>
/// Ctrl+Alt+Del'i yazılımdan üretir. Windows bunu yalnızca ilke (SoftwareSASGeneration) izin verirse yapar. İlke hiç ayarlanmamışsa
/// çağrı süresince açılıp eski haline getirilir; yönetici açıkça kapatmışsa dokunulmaz.
/// </summary>
internal static class SecureAttention
{
    private const string PolicyKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System";
    private const string PolicyValue = "SoftwareSASGeneration";
    private const string StateKey = @"SOFTWARE\NetWorkers";
    private const string Marker = "RestoreSasPolicy";
    private static readonly object Gate = new();
    private static long _last;

    public static void Send()
    {
        lock (Gate)
        {
            if (Environment.TickCount64 - _last < 1000) return;
            _last = Environment.TickCount64;
            try
            {
                using var policy = Registry.LocalMachine.OpenSubKey(PolicyKey, writable: true) ?? throw new Win32Exception("İlke anahtarı açılamadı");
                switch (policy.GetValue(PolicyValue))
                {
                    case 1 or 3:
                        SendSAS(false);
                        break;
                    case null:
                        using (var state = Registry.LocalMachine.CreateSubKey(StateKey)) state.SetValue(Marker, 1);
                        policy.SetValue(PolicyValue, 1, RegistryValueKind.DWord);
                        try
                        {
                            SendSAS(false);
                            // Winlogon ilkeyi isteği işlerken okur.
                            Thread.Sleep(500);
                        }
                        finally
                        {
                            Restore();
                        }
                        break;
                    default:
                        Log.Info("Ctrl+Alt+Del yönetici ilkesiyle kapalı");
                        break;
                }
            }
            catch (Exception ex) when (ex is Win32Exception or UnauthorizedAccessException or IOException or DllNotFoundException)
            {
                Log.Error("Ctrl+Alt+Del gönderilemedi", ex);
            }
        }
    }

    /// <summary>Geçici açılan ilkeyi kapatır. Hizmet o sırada durdurulduysa bir sonraki açılışta da çağrılır.</summary>
    public static void Restore()
    {
        using var state = Registry.LocalMachine.OpenSubKey(StateKey, writable: true);
        if (state?.GetValue(Marker) == null) return;
        using (var policy = Registry.LocalMachine.OpenSubKey(PolicyKey, writable: true)) policy?.DeleteValue(PolicyValue, false);
        state.DeleteValue(Marker, false);
    }

    [DllImport("sas.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern void SendSAS(bool asUser);
}
