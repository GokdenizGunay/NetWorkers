using System.Security.Cryptography;
using System.Text.Json;

namespace NetWorkers.Core;

/// <summary>
/// Cihazın kalıcı kimliği: bir ECDSA P-256 anahtar çifti (Windows sürümüyle aynı).
/// Kullanıcı kimliği (Id) açık anahtarın SHA-256 özetinden türetilir; böylece bir kimlik
/// yalnızca ilgili özel anahtara sahip olan tarafından kullanılabilir.
/// </summary>
public sealed class Identity
{
    public ECDsa SigningKey { get; }
    public byte[] PublicKey { get; }
    public string Id { get; }

    private Identity(ECDsa key)
    {
        SigningKey = key;
        PublicKey = key.ExportSubjectPublicKeyInfo();
        Id = IdFromPublicKey(PublicKey);
    }

    public static string IdFromPublicKey(byte[] spki) =>
        Convert.ToHexString(SHA256.HashData(spki), 0, 16).ToLowerInvariant();

    public static Identity CreateNew() => new(ECDsa.Create(ECCurve.NamedCurves.nistP256));

    public static Identity FromPkcs8(byte[] pkcs8)
    {
        var key = ECDsa.Create();
        key.ImportPkcs8PrivateKey(pkcs8, out _);
        return new Identity(key);
    }

    public byte[] ExportPkcs8() => SigningKey.ExportPkcs8PrivateKey();
}

/// <summary>
/// Kimlik anahtarının saklanması. Profil dosyası ve şifre yoktur: özel anahtar yalnızca bu bilgisayarda, kullanıcının ev
/// klasöründe yalnızca kendisinin okuyabildiği (0600) bir dosyada, üretildiği cihazın koduyla birlikte tutulur.
/// Ev klasörü başka bir cihaza kopyalanırsa (cihaz kodu değişir) yeni bir kimlik üretilir; böylece iki bilgisayar aynı
/// kimlikle ağa çıkamaz.
/// </summary>
public static class IdentityStore
{
    private sealed record Stored(string Device, string Key);

    public static Identity LoadOrCreate(string path)
    {
        var device = DeviceCode.Current;
        try
        {
            if (File.Exists(path))
            {
                var stored = JsonSerializer.Deserialize<Stored>(File.ReadAllBytes(path));
                if (stored != null && stored.Device == device) return Identity.FromPkcs8(Convert.FromBase64String(stored.Key));
                Log.Info("Kimlik başka bir cihaza ait; yeni kimlik üretiliyor.");
            }
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException or IOException or FormatException or UnauthorizedAccessException)
        {
            Log.Error("Kimlik okunamadı; yeni kimlik üretiliyor", ex);
        }

        var identity = Identity.CreateNew();
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new Stored(device, Convert.ToBase64String(identity.ExportPkcs8())));
        var temp = path + ".tmp";
        // Dosya içerik yazılmadan önce 0600 yapılır: anahtar hiçbir an başkalarınca okunabilir olmaz.
        using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            AppPaths.Restrict(temp);
            stream.Write(bytes);
        }
        File.Move(temp, path, overwrite: true);
        CryptographicOperations.ZeroMemory(bytes);
        return identity;
    }
}

/// <summary>Ad kuralları (NetChat 26 ile aynı): 2-32 karakter; harf, rakam, boşluk ve . _ - kullanılabilir.</summary>
public static class NameRules
{
    public const string HashWarning = "Adda # kullanılamaz.";

    public static string? Validate(string name)
    {
        var trimmed = name.Trim();
        if (trimmed.Length == 0) return "Bir ad girin.";
        if (trimmed.Length < 2) return "Ad en az 2 karakter olmalı.";
        if (trimmed.Length > 32) return "Ad en fazla 32 karakter olabilir.";
        if (trimmed.Contains('#')) return HashWarning;
        if (!char.IsLetterOrDigit(trimmed[0])) return "Ad bir harf veya rakamla başlamalı.";
        if (trimmed.Any(c => !(char.IsLetterOrDigit(c) || c is ' ' or '.' or '_' or '-')))
            return "Yalnızca harf, rakam, boşluk ve . _ - karakterleri kullanılabilir.";
        if (trimmed.Contains("  ")) return "Art arda birden fazla boşluk kullanılamaz.";
        return null;
    }
}
