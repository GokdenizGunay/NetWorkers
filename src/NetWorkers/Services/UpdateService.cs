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
/// Güncelleme: GitHub'daki son yayını denetler. İndirme, doğrulama ve kurulum NetWorkers hizmetindedir (bkz. NetWorkers.Service):
/// uygulama hizmete dosya ya da adres veremez, yalnızca "resmi yayını kur" diyebilir.
/// 1.0.0-1.2.0 sürümleri yayındaki ilk .exe'yi (kurulum dosyasını) indirip kendi yerine koyar; o yolu kurulum programı karşılar.
/// </summary>
public sealed class UpdateService
{
    internal const string DefaultReleaseUrl = "https://api.github.com/repos/GokdenizGunay/NetWorkers/releases/latest";
    internal const string DownloadPrefix = "https://github.com/GokdenizGunay/NetWorkers/releases/download/";
    private const string ProductName = "NetWorkers";

    /// <summary>Bu kadar süre hiç veri gelmezse bağlantı kopmuş sayılır (sessizce donan bağlantılar hata vermez).</summary>
    private static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(30);

    // Sıra önemli: istemci, kimlik başlığında sürümü kullandığı için sürümden sonra oluşturulur.
    public static Version CurrentVersion { get; } = Normalize(typeof(App).Assembly.GetName().Version ?? new Version(0, 0, 0));

    private static readonly HttpClient Http = CreateClient();

    /// <summary>Yalnızca Program Files'a kurulu sürüm güncellenebilir (geliştirme derlemeleri değil).</summary>
    public static bool IsSupported =>
        Environment.ProcessPath is { } path && string.Equals(Path.GetDirectoryName(path), AppPaths.InstallDir, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Denetlenen adres. Deneme için HKLM\SOFTWARE\NetWorkers\UpdateFeed ile değiştirilebilir; orayı yalnızca yöneticiler yazabilir.
    /// </summary>
    internal static string? FeedOverride => Microsoft.Win32.Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\NetWorkers", "UpdateFeed", null) as string;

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
            var (result, update) = await FetchAsync(CancellationToken.None);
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

    internal static async Task<(UpdateCheckResult Result, UpdateInfo? Update)> FetchAsync(CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(15));
        using var response = await Http.GetAsync(FeedOverride ?? DefaultReleaseUrl, cts.Token);
        if (!response.IsSuccessStatusCode) return (UpdateCheckResult.Failed, null);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cts.Token));
        var result = ParseRelease(doc.RootElement, CurrentVersion, out var update);
        return (result, update);
    }

    /// <summary>Hizmetin kuracağı yayın: özeti olmalı ve dosya bu deponun yayınından gelmeli.</summary>
    internal static bool IsTrusted(UpdateInfo update, bool feedOverridden) =>
        update.Sha256 is { Length: 64 } && update.Size is > 0 and < 1L << 30
        && (feedOverridden || update.DownloadUrl.StartsWith(DownloadPrefix, StringComparison.Ordinal));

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
    /// Kurulum dosyasını verilen klasöre indirir ve doğrular; indirilen dosyanın yolunu döndürür.
    /// <see cref="IdleTimeout"/> boyunca veri gelmezse <see cref="TimeoutException"/> fırlatır. Başarısız olursa yarım dosya silinir.
    /// </summary>
    internal static async Task<string> DownloadAsync(UpdateInfo update, string dir, IProgress<(long Received, long Total)> progress, CancellationToken ct = default)
    {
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
                    if (update.Size > 0 && received > update.Size) throw new InvalidDataException("İndirilen dosya beklenenden büyük.");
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
    /// Eski taşınabilir sürümden (1.0.0-1.2.0) geçince geride kalan dosyaları siler: eski exe ve onun yerine inmiş kurulum dosyası.
    /// Komut satırından keyfi bir dosya sildirilemesin diye yalnızca kurulum klasörü dışındaki NetWorkers exe'leri kabul edilir.
    /// </summary>
    public static void RemoveReplaced(IEnumerable<string> files)
    {
        foreach (var file in files)
        {
            for (var i = 0; i < 40 && File.Exists(file); i++)
            {
                try
                {
                    if (!file.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || FileVersionInfo.GetVersionInfo(file).ProductName != ProductName) break;
                    File.Delete(file);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Kurulum programı kapanmak üzere.
                    Thread.Sleep(250);
                }
            }
            if (File.Exists(file)) Log.Error("Eski sürüm silinemedi: " + file);
        }
    }
}
