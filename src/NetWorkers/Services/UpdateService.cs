using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using NetWorkers.Core;

namespace NetWorkers.Services;

/// <summary>GitHub'daki daha yeni bir yayın.</summary>
public sealed record UpdateInfo(Version Version, string DownloadUrl, long Size, string? Sha256, string PageUrl);

public enum UpdateCheckResult
{
    /// <summary>Yeni sürüm bulundu (<see cref="UpdateService.Available"/>).</summary>
    UpdateAvailable,
    UpToDate,
    /// <summary>Ağ yok, yayın okunamadı ya da yayında exe yok.</summary>
    Failed,
    /// <summary>Geliştirme derlemesi: güncellenecek tek dosyalık exe yok.</summary>
    NotSupported,
}

/// <summary>
/// Otomatik güncelleme (NetChat 26 ile aynı yöntem): GitHub'daki son yayını denetler, yeni sürümün .exe'sini indirir, doğrular ve
/// çalışan exe'nin yerine koyar. Çalışan exe silinemez ama yeniden adlandırılabilir: önce ".old.exe" yapılır, yeni exe aynı ada
/// taşınır, yeni sürüm "--updated-from" ile başlatılır ve eski exe'yi o siler.
/// </summary>
public sealed class UpdateService
{
    private const string DefaultReleaseUrl = "https://api.github.com/repos/GokdenizGunay/NetWorkers/releases/latest";
    private const string ProductName = "NetWorkers";
    private const string OldSuffix = ".old.exe";

    /// <summary>Denetlenen adres; yerel deneme için NETWORKERS_UPDATE_FEED ortam değişkeniyle değiştirilebilir.</summary>
    private static string LatestReleaseUrl => Environment.GetEnvironmentVariable("NETWORKERS_UPDATE_FEED") ?? DefaultReleaseUrl;

    /// <summary>Bu kadar süre hiç veri gelmezse bağlantı kopmuş sayılır (sessizce donan bağlantılar hata vermez).</summary>
    private static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(30);

    // Sıra önemli: istemci, kimlik başlığında sürümü kullandığı için sürümden sonra oluşturulur.
    public static Version CurrentVersion { get; } = Normalize(typeof(App).Assembly.GetName().Version ?? new Version(0, 0, 0));

    private static readonly HttpClient Http = CreateClient();

    /// <summary>Yalnızca yayımlanmış tek dosyalık exe güncellenebilir (geliştirme derlemeleri değil).</summary>
#pragma warning disable IL3000 // Tek dosyalık yayında boş dönmesi tam olarak aranan koşul.
    public static bool IsSupported =>
        Environment.ProcessPath is { } path && string.IsNullOrEmpty(typeof(App).Assembly.Location)
        && path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);
#pragma warning restore IL3000

    /// <summary>Bulunan daha yeni sürüm; yoksa null.</summary>
    public UpdateInfo? Available { get; private set; }

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromMinutes(30) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"NetWorkers/{CurrentVersion}");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return client;
    }

    private static Version Normalize(Version v) => new(v.Major, v.Minor, Math.Max(v.Build, 0));

    /// <summary>Etiketten sürüm (ör. "v1.1.0" → 1.1.0).</summary>
    public static Version? ParseTag(string tag)
    {
        var match = Regex.Matches(tag, @"(\d+)\.(\d+)\.(\d+)").LastOrDefault();
        return match == null ? null : new Version(int.Parse(match.Groups[1].Value), int.Parse(match.Groups[2].Value), int.Parse(match.Groups[3].Value));
    }

    /// <summary>Son yayını denetler; yeni sürüm varsa <see cref="Available"/> dolar.</summary>
    public async Task<UpdateCheckResult> CheckAsync()
    {
        if (!IsSupported) return UpdateCheckResult.NotSupported;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            using var response = await Http.GetAsync(LatestReleaseUrl, cts.Token);
            if (!response.IsSuccessStatusCode) return UpdateCheckResult.Failed;
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cts.Token));
            var result = ParseRelease(doc.RootElement, CurrentVersion, out var update);
            Available = update;
            if (update != null) Log.Info($"Yeni sürüm bulundu: {update.Version}");
            return result;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or KeyNotFoundException or InvalidOperationException)
        {
            Log.Info("Güncelleme denetlenemedi: " + ex.Message);
            return UpdateCheckResult.Failed;
        }
    }

    /// <summary>GitHub yayın yanıtını yorumlar.</summary>
    internal static UpdateCheckResult ParseRelease(JsonElement root, Version current, out UpdateInfo? update)
    {
        update = null;
        if (ParseTag(root.GetProperty("tag_name").GetString() ?? "") is not { } version) return UpdateCheckResult.Failed;
        if (version <= current) return UpdateCheckResult.UpToDate;

        foreach (var asset in root.GetProperty("assets").EnumerateArray())
        {
            var name = asset.GetProperty("name").GetString() ?? "";
            if (!name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) continue;
            string? sha = asset.TryGetProperty("digest", out var digest) && digest.GetString() is { } d && d.StartsWith("sha256:")
                ? d["sha256:".Length..]
                : null;
            update = new UpdateInfo(version, asset.GetProperty("browser_download_url").GetString() ?? "",
                asset.GetProperty("size").GetInt64(), sha, root.GetProperty("html_url").GetString() ?? "");
            return UpdateCheckResult.UpdateAvailable;
        }
        return UpdateCheckResult.Failed;
    }

    /// <summary>
    /// Yeni exe'yi geçici klasöre indirir ve doğrular; indirilen dosyanın yolunu döndürür.
    /// <see cref="IdleTimeout"/> boyunca veri gelmezse <see cref="TimeoutException"/> fırlatır. Başarısız olursa yarım dosya silinir.
    /// </summary>
    public async Task<string> DownloadAsync(UpdateInfo update, IProgress<(long Received, long Total)> progress, CancellationToken ct = default)
    {
        var dir = Path.Combine(Path.GetTempPath(), "NetWorkers-update");
        Directory.CreateDirectory(dir);
        var target = Path.Combine(dir, $"NetWorkers-{update.Version}.exe");

        // Her veri parçasında yeniden kurulan "hareketsizlik" zamanlayıcısı.
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
        idle.CancelAfter(IdleTimeout);
        try
        {
            using (var response = await Http.GetAsync(update.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, idle.Token))
            {
                response.EnsureSuccessStatusCode();
                var total = response.Content.Headers.ContentLength ?? update.Size;
                await using var input = await response.Content.ReadAsStreamAsync(idle.Token);
                await using var output = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true);
                var buffer = new byte[1 << 16];
                long received = 0;
                int read;
                while ((read = await input.ReadAsync(buffer, idle.Token)) > 0)
                {
                    idle.CancelAfter(IdleTimeout);
                    await output.WriteAsync(buffer.AsMemory(0, read), idle.Token);
                    received += read;
                    progress.Report((received, total));
                }
            }
            Verify(target, update);
            return target;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            TryDelete(target);
            throw new TimeoutException("Bağlantı kesildi: bir süredir veri gelmiyor.");
        }
        catch
        {
            TryDelete(target);
            throw;
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Error("Yarım güncelleme dosyası silinemedi", ex);
        }
    }

    private static void Verify(string path, UpdateInfo update)
    {
        var length = new FileInfo(path).Length;
        if (update.Size > 0 && length != update.Size) throw new InvalidDataException("İndirilen dosya eksik.");
        if (update.Sha256 != null)
        {
            using var stream = File.OpenRead(path);
            var hash = Convert.ToHexString(SHA256.HashData(stream));
            if (!hash.Equals(update.Sha256, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("İndirilen dosya doğrulanamadı.");
        }
        var info = FileVersionInfo.GetVersionInfo(path);
        if (info.ProductName != ProductName || ParseTag(info.ProductVersion ?? "") != update.Version)
            throw new InvalidDataException("İndirilen dosya beklenen NetWorkers sürümü değil.");
    }

    /// <summary>
    /// Yeni exe'yi çalışan exe'nin yerine koyar ve başlatır. Başarılıysa çağıran uygulamayı kapatmalıdır.
    /// Klasöre yazılamıyorsa (ör. Program Files) hata fırlatır ve hiçbir şeyi değiştirmez.
    /// </summary>
    public static void InstallAndStart(string downloaded)
    {
        var current = Environment.ProcessPath ?? throw new InvalidOperationException("Uygulama yolu bulunamadı.");
        var old = Path.Combine(Path.GetDirectoryName(current)!, Path.GetFileNameWithoutExtension(current) + OldSuffix);
        if (File.Exists(old)) File.Delete(old);

        File.Move(current, old);
        try
        {
            File.Move(downloaded, current);
        }
        catch
        {
            File.Move(old, current);
            throw;
        }

        var start = new ProcessStartInfo(current) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(current)! };
        start.ArgumentList.Add("--updated-from");
        start.ArgumentList.Add(Environment.ProcessId.ToString());
        start.ArgumentList.Add(old);
        if (AppPaths.Instance != "default")
        {
            start.ArgumentList.Add("--instance");
            start.ArgumentList.Add(AppPaths.Instance);
        }
        if (AppPaths.LoggingEnabled) start.ArgumentList.Add("--log");
        Process.Start(start);
    }

    /// <summary>
    /// Güncellemeden sonra yeni sürümde: eski sürüm kapanınca eski exe'yi siler. Silmeden önce okunan eski sürümü döndürür
    /// (bilinmiyorsa null). Komut satırından keyfi bir dosya sildirilemesin diye yalnızca bu exe'nin yanındaki ".old.exe" kabul edilir.
    /// </summary>
    public static Version? FinishUpdate(int oldPid, string oldExe)
    {
        try
        {
            using var old = Process.GetProcessById(oldPid);
            old.WaitForExit(15000);
        }
        catch (ArgumentException)
        {
            // Zaten kapanmış.
        }

        var current = Environment.ProcessPath ?? "";
        var expected = Path.Combine(Path.GetDirectoryName(current) ?? "", Path.GetFileNameWithoutExtension(current) + OldSuffix);
        if (!string.Equals(Path.GetFullPath(oldExe), expected, StringComparison.OrdinalIgnoreCase))
        {
            Log.Error("Beklenmeyen eski sürüm yolu yok sayıldı.");
            return null;
        }

        Version? previous = null;
        try
        {
            if (File.Exists(oldExe)) previous = ParseTag(FileVersionInfo.GetVersionInfo(oldExe).ProductVersion ?? "");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
        for (var i = 0; i < 20 && File.Exists(oldExe); i++)
        {
            try
            {
                File.Delete(oldExe);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(250);
            }
        }
        if (File.Exists(oldExe)) Log.Error("Eski sürüm silinemedi: " + oldExe);
        else Log.Info($"Güncelleme tamamlandı: {CurrentVersion}");
        return previous;
    }
}
