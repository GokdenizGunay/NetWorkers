using System.IO;

namespace NetWorkers.Core;

/// <summary>
/// Uygulamanın veri klasörleri. "--instance X" argümanı ile aynı makinede birden fazla
/// bağımsız örnek çalıştırılabilir (test için).
/// </summary>
public static class AppPaths
{
    public const string AppName = "NetWorkers";
    public const string AppId = "NetWorkers";

    /// <summary>C:\Program Files\NetWorkers. Yalnızca yöneticiler yazabilir.</summary>
    public static string InstallDir { get; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), AppName);

    public static string Instance { get; private set; } = "default";

    /// <summary>%AppData%\NetWorkers: ayarlar ve bu cihaza bağlı kimlik anahtarı.</summary>
    public static string DataDir { get; private set; } = Root;

    private static string Root => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "NetWorkers");

    public static string SettingsFile => Path.Combine(DataDir, "settings.json");
    public static string IdentityFile => Path.Combine(DataDir, "identity.bin");

    /// <summary>Hedef klasör seçilmediğinde alınan dosyaların konduğu yer: İndirilenler.</summary>
    public static string DownloadsDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");

    /// <summary>Ayrıntılı (bilgi) günlüğü yalnızca "--log" ile açılır; hatalar her zaman yazılır (bkz. <see cref="Log"/>).</summary>
    public static bool LoggingEnabled { get; set; }

    public static void Initialize(string? instance)
    {
        if (!string.IsNullOrWhiteSpace(instance))
            Instance = string.Concat(instance.Where(c => char.IsLetterOrDigit(c) || c is '-' or '_'));
        if (string.IsNullOrEmpty(Instance)) Instance = "default";

        DataDir = Instance == "default" ? Root : Path.Combine(Root, "instances", Instance);
        Directory.CreateDirectory(DataDir);
    }
}

/// <summary>
/// Günlük: %AppData%\NetWorkers\logging\{tarih}[-örnek].log
///  - Hatalar her zaman yazılır (yığın izi dahil). Kullanıcı klasörü yolu "%USERPROFILE%" ile maskelenir.
///  - Bilgi kayıtları (kişi adları içerebilir) yalnızca "--log" ile yazılır.
///  - Dosyalar 14 günden eskiyse silinir; tek dosya 5 MB'ı geçerse yeni kayıtlar yazılmaz.
/// </summary>
public static class Log
{
    private const long MaxFileSize = 5 * 1024 * 1024;
    private static readonly object Gate = new();
    private static bool _cleaned;

    /// <summary>Kurulumun yönetici yetkisiyle çalıştırdığı denemede kapalıdır: yönetici, kullanıcının değiştirebildiği klasöre yazmasın.</summary>
    public static bool Disabled { get; set; }

    public static string Directory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "NetWorkers", "logging");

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
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return string.IsNullOrEmpty(home) ? text : text.Replace(home, "%USERPROFILE%", StringComparison.OrdinalIgnoreCase);
    }

    private static void Write(string level, string message)
    {
        if (Disabled) return;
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
        System.Diagnostics.Debug.WriteLine($"[{level}] {message}");
    }
}
