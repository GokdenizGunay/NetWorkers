using System.Text.RegularExpressions;

namespace NetWorkers.Core;

/// <summary>
/// Uygulamanın veri klasörleri (XDG). "--instance X" argümanı ile aynı makinede birden fazla bağımsız örnek çalıştırılabilir
/// (test için).
/// </summary>
public static class AppPaths
{
    public const string AppName = "NetWorkers";
    /// <summary>Keşif paketlerindeki uygulama adı: Windows sürümüyle aynı olmalı.</summary>
    public const string AppId = "NetWorkers";

    public static string Instance { get; private set; } = "default";

    /// <summary>~/.config/networkers: ayarlar ve bu cihaza bağlı kimlik anahtarı.</summary>
    public static string DataDir { get; private set; } = Root;

    private static string Root => Path.Combine(ConfigHome, "networkers");

    public static string ConfigHome =>
        Environment.GetEnvironmentVariable("XDG_CONFIG_HOME") is { Length: > 0 } x
            ? x
            : Path.Combine(Home, ".config");

    public static string Home => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    public static string SettingsFile => Path.Combine(DataDir, "settings.json");
    public static string IdentityFile => Path.Combine(DataDir, "identity.key");

    /// <summary>Oturumda alınan dosyaların kaydedildiği klasör (İndirilenler/NetWorkers).</summary>
    public static string ReceivedFilesDir => Path.Combine(
        UserDir("DOWNLOAD", "Downloads"),
        Instance == "default" ? "NetWorkers" : $"NetWorkers-{Instance}");

    /// <summary>Ayrıntılı (bilgi) günlüğü yalnızca "--log" ile açılır; hatalar her zaman yazılır.</summary>
    public static bool LoggingEnabled { get; set; }

    public static void Initialize(string? instance)
    {
        if (!string.IsNullOrWhiteSpace(instance))
            Instance = string.Concat(instance.Where(c => char.IsLetterOrDigit(c) || c is '-' or '_'));
        if (string.IsNullOrEmpty(Instance)) Instance = "default";

        DataDir = Instance == "default" ? Root : Path.Combine(Root, "instances", Instance);
        Directory.CreateDirectory(DataDir);
        Restrict(Root, directory: true);
    }

    /// <summary>
    /// XDG kullanıcı klasörü (~/.config/user-dirs.dirs). Türkçe Pardus'ta "İndirilenler", "Masaüstü" gibi yerelleştirilmiş adlar
    /// kullanılır; dosya yoksa İngilizce varsayılan denenir.
    /// </summary>
    public static string UserDir(string key, string fallback)
    {
        try
        {
            var file = Path.Combine(ConfigHome, "user-dirs.dirs");
            if (File.Exists(file))
            {
                foreach (var line in File.ReadLines(file))
                {
                    var m = Regex.Match(line, $"^XDG_{key}_DIR=\"(.*)\"");
                    if (!m.Success) continue;
                    var value = m.Groups[1].Value.Replace("$HOME", Home);
                    if (value.Length > 0 && value != Home + "/") return value.TrimEnd('/');
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
        return Path.Combine(Home, fallback);
    }

    /// <summary>Dosyayı yalnızca sahibinin okuyabileceği hâle getirir (Linux'ta 0600 / 0700).</summary>
    public static void Restrict(string path, bool directory = false)
    {
        if (!OperatingSystem.IsLinux()) return;
        try
        {
            File.SetUnixFileMode(path, directory
                ? UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                : UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}

/// <summary>
/// Günlük: ~/.config/networkers/logging/{tarih}[-örnek].log
///  - Hatalar her zaman yazılır (yığın izi dahil). Ev klasörü yolu "~" ile maskelenir.
///  - Bilgi kayıtları (kişi adları içerebilir) yalnızca "--log" ile yazılır.
///  - Dosyalar 14 günden eskiyse silinir; tek dosya 5 MB'ı geçerse yeni kayıtlar yazılmaz.
/// </summary>
public static class Log
{
    private const long MaxFileSize = 5 * 1024 * 1024;
    private static readonly object Gate = new();
    private static bool _cleaned;

    public static string Directory => Path.Combine(AppPaths.ConfigHome, "networkers", "logging");

    private static string CurrentFile =>
        Path.Combine(Directory, $"{DateTime.Now:yyyy-MM-dd}{(AppPaths.Instance == "default" ? "" : "-" + AppPaths.Instance)}.log");

    public static void Info(string message)
    {
        if (AppPaths.LoggingEnabled) Write("INFO", message);
        else System.Diagnostics.Debug.WriteLine($"[INFO] {message}");
    }

    public static void Error(string message, Exception? ex = null) =>
        Write("ERROR", ex == null ? message : $"{message}: {ex.GetType().Name}: {ex.Message}{Environment.NewLine}{ex}");

    private static string Sanitize(string text)
    {
        var home = AppPaths.Home;
        return string.IsNullOrEmpty(home) || home == "/" ? text : text.Replace(home, "~", StringComparison.Ordinal);
    }

    private static void Write(string level, string message)
    {
        message = Sanitize(message);
        try
        {
            lock (Gate)
            {
                System.IO.Directory.CreateDirectory(Directory);
                if (!_cleaned)
                {
                    _cleaned = true;
                    foreach (var old in new DirectoryInfo(Directory).EnumerateFiles("*.log"))
                        if (old.LastWriteTime < DateTime.Now.AddDays(-14)) old.Delete();
                }
                var file = CurrentFile;
                if (File.Exists(file) && new FileInfo(file).Length > MaxFileSize) return;
                File.AppendAllText(file, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{level}] {message}{Environment.NewLine}");
            }
        }
        catch
        {
            // Günlük yazılamazsa uygulamayı etkilememeli.
        }
        if (Environment.GetEnvironmentVariable("NW_LOG_STDERR") == "1") Console.Error.WriteLine($"[{level}] {message}");
    }
}
