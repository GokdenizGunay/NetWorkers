using System.Runtime.InteropServices;

[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]

namespace NetWorkers.Setup;

/// <summary>
/// Kurulum exe'sinin rolleri:
///  - parametresiz, "--updated-from" (eski sürümlerin güncelleyicisi) ya da "--uninstall": normal yetkiyle pencereyi açar (<see cref="Bootstrap"/>).
///  - "--worker": UAC onayından sonra yönetici işlerini yapar (<see cref="Installer"/>).
///  - "--service-update": NetWorkers hizmeti başlatır; pencere ve UAC olmadan günceller.
/// </summary>
internal static class Program
{
    private static int Main(string[] args)
    {
        try
        {
            switch (args)
            {
                case ["--worker", var mode, "--pipe", var pipe, .. var rest] when mode is "install" or "uninstall":
                    return Installer.RunWorker(mode, pipe, rest.Contains("--desktop"));
                case ["--service-update", var session] when uint.TryParse(session, out var id):
                    return Installer.RunServiceUpdate(id);
                default:
                    return Bootstrap.Run(args);
            }
        }
        catch (Exception ex)
        {
            if (args is ["--service-update", ..]) return 1;
            Native.MessageBox(IntPtr.Zero, "Kurulum başlatılamadı.\n\n" + ex.Message, "NetWorkers", 0x10);
            return 1;
        }
    }
}
