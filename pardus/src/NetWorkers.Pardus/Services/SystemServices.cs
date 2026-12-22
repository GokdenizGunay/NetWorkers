using System.Net.Sockets;
using System.Text;
using Avalonia.Input;
using Avalonia.Input.Platform;
using NetWorkers.Core;

namespace NetWorkers.Services;

/// <summary>
/// Tek örnek denetimi: kullanıcıya özel çalışma klasöründe (XDG_RUNTIME_DIR) bir Unix soketi. İkinci açılış bu sokete bağlanır
/// ve çalışan örneğin penceresini öne getirir.
/// </summary>
public static class InstanceSocket
{
    private static Socket? _listener;

    public static event Action? ShowRequested;

    private static string Path =>
        System.IO.Path.Combine(
            Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR") is { Length: > 0 } run ? run : System.IO.Path.GetTempPath(),
            $"networkers-{Environment.UserName}-{AppPaths.Instance}.sock");

    /// <summary>Çalışan örnek varsa ona haber verir ve true döner; yoksa dinlemeye başlar.</summary>
    public static bool TrySignalExisting()
    {
        var path = Path;
        try
        {
            using var client = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            client.Connect(new UnixDomainSocketEndPoint(path));
            client.Send(Encoding.UTF8.GetBytes("show\n"));
            return true;
        }
        catch (SocketException)
        {
            // Çalışan örnek yok (eski soket dosyası kalmış olabilir).
        }

        try
        {
            if (File.Exists(path)) File.Delete(path);
            var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            listener.Bind(new UnixDomainSocketEndPoint(path));
            listener.Listen(4);
            AppPaths.Restrict(path);
            _listener = listener;
            _ = AcceptLoop(listener);
        }
        catch (Exception ex) when (ex is SocketException or IOException or UnauthorizedAccessException)
        {
            Log.Error("Tek örnek soketi açılamadı", ex);
        }
        return false;
    }

    private static async Task AcceptLoop(Socket listener)
    {
        while (true)
        {
            try
            {
                using var client = await listener.AcceptAsync();
                var buffer = new byte[64];
                await client.ReceiveAsync(buffer);
                ShowRequested?.Invoke();
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            catch (SocketException)
            {
                return;
            }
        }
    }

    public static void Stop()
    {
        try
        {
            _listener?.Dispose();
            if (_listener != null && File.Exists(Path)) File.Delete(Path);
        }
        catch (IOException)
        {
        }
        _listener = null;
    }
}

/// <summary>Oturum açılışında başlatma: ~/.config/autostart/networkers.desktop.</summary>
public static class AutostartService
{
    private static string File => System.IO.Path.Combine(AppPaths.ConfigHome, "autostart", "networkers.desktop");

    public static void Apply(bool enabled)
    {
        if (!OperatingSystem.IsLinux()) return;
        try
        {
            if (!enabled)
            {
                if (System.IO.File.Exists(File)) System.IO.File.Delete(File);
                return;
            }
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(File)!);
            System.IO.File.WriteAllText(File,
                """
                [Desktop Entry]
                Type=Application
                Name=NetWorkers
                Comment=Yerel ağ uzaktan destek (arka planda)
                Exec=networkers --background
                Icon=networkers
                Terminal=false
                X-GNOME-Autostart-enabled=true
                NoDisplay=true

                """);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Error("Otomatik başlatma ayarlanamadı", ex);
        }
    }
}

/// <summary>Avalonia panosu üzerinden <see cref="IClipboardBridge"/>.</summary>
public sealed class AvaloniaClipboard(IClipboard clipboard) : IClipboardBridge
{
    private static readonly string[] PngFormats = ["image/png", "PNG"];

    public Task<string?> GetTextAsync() => clipboard.GetTextAsync();

    public Task SetTextAsync(string text) => clipboard.SetTextAsync(text);

    public async Task<byte[]?> GetPngAsync()
    {
        var formats = await clipboard.GetFormatsAsync();
        foreach (var format in PngFormats)
        {
            if (!formats.Contains(format)) continue;
            if (await clipboard.GetDataAsync(format) is byte[] bytes && bytes.Length > 8) return bytes;
        }
        return null;
    }

    public async Task<bool> SetPngAsync(byte[] png)
    {
        var data = new DataObject();
        data.Set(OperatingSystem.IsLinux() ? "image/png" : "PNG", png);
        await clipboard.SetDataObjectAsync(data);
        return true;
    }
}
