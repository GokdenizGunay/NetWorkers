using Avalonia;
using NetWorkers.Core;
using NetWorkers.Services;

namespace NetWorkers;

public static class Program
{
    public static string? Instance { get; private set; }
    public static bool StartInBackground { get; private set; }

    [STAThread]
    public static int Main(string[] args)
    {
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--instance" when i + 1 < args.Length:
                    Instance = args[++i];
                    break;
                case "--background" or "--minimized":
                    StartInBackground = true;
                    break;
                case "--log":
                    AppPaths.LoggingEnabled = true;
                    break;
                case "--write-device-seed":
                    // Paket kurulumunda root olarak çalışır (postinst); arayüz açılmaz.
                    return DeviceCode.WriteSeedFile();
                case "--device-code":
                    Console.WriteLine($"{DeviceCode.Current} ({DeviceCode.Source})");
                    return 0;
                case "--version":
                    Console.WriteLine(typeof(Program).Assembly.GetName().Version?.ToString(3));
                    return 0;
            }
        }

        AppPaths.Initialize(Instance);

        // Tek örnek: ikinci açılış çalışan örneğin penceresini öne getirir.
        if (InstanceSocket.TrySignalExisting())
            return 0;

        AppDomain.CurrentDomain.UnhandledException += (_, e) => Log.Error("İşlenmeyen hata", e.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            Log.Error("Gözlenmeyen görev hatası", e.Exception);
            e.SetObserved();
        };

        try
        {
            BuildAvaloniaApp().StartWithClassicDesktopLifetime(args, Avalonia.Controls.ShutdownMode.OnExplicitShutdown);
        }
        catch (Exception ex)
        {
            Log.Error("Uygulama çöktü", ex);
            throw;
        }
        finally
        {
            InstanceSocket.Stop();
        }
        return 0;
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .With(new X11PlatformOptions
            {
                // Etkileşimli tahtalarda dokunmatik ekran için XInput2 kullanılır.
                EnableMultiTouch = true,
                WmClass = "networkers",
            })
            .LogToTrace();
}
