using System.ServiceProcess;
using NetWorkers.Core;

namespace NetWorkers.Service;

/// <summary>
/// Aynı exe üç rolde çalışır: SYSTEM hizmeti (oturum 0), onay penceresi ve oturum sürerken ekran/giriş yardımcısı (kullanıcının oturumu).
/// Son ikisini yalnızca hizmet, kendi yetkisiyle başlatır. Bir kullanıcı elle çalıştırırsa kendi yetkisinden fazlasını elde etmez.
/// </summary>
internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            switch (args)
            {
                case ["--service"]:
                    ServiceBase.Run(new BrokerService());
                    return 0;
                case ["--prompt"]:
                    return Prompt.Run();
                case ["--helper"]:
                    return Helper.Run();
                default:
                    return 1;
            }
        }
        catch (Exception ex)
        {
            Log.Error("Hizmet süreci durdu", ex);
            return 1;
        }
    }
}
