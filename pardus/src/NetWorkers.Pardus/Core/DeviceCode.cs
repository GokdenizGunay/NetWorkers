using System.Security.Cryptography;
using System.Text;

namespace NetWorkers.Core;

/// <summary>
/// Cihaz kodu (ör. "spacecookie#2863"): bu bilgisayarı tanıtan, rastgele görünen kısa ad. Windows sürümüyle aynı sözcük
/// listeleri ve aynı özet kullanılır; anakart kimliği okunabildiğinde çift önyüklemeli bir bilgisayar Windows'ta ve Pardus'ta
/// aynı kodu gösterir. Kaynaklar, sırayla:
/// <list type="number">
/// <item>Anakart: SMBIOS sistem kimliği (UUID) ve seri numaraları. Bu dosyalar yalnızca root tarafından okunabildiği için
/// paket kurulurken bir kez okunur ve yalnızca tek yönlü özeti /var/lib/networkers/device-seed dosyasına yazılır.</item>
/// <item>Özet dosyası yoksa: kablolu/kablosuz ağ kartlarının donanım adresi (disk kopyalansa da değişmez).</item>
/// <item>Hiçbiri yoksa: /etc/machine-id.</item>
/// </list>
/// </summary>
public static class DeviceCode
{
    public const string SeedFile = "/var/lib/networkers/device-seed";

    private static readonly string[] First =
    [
        "space", "shadow", "silver", "amber", "lunar", "solar", "frost", "ember", "storm", "cloud",
        "pixel", "neon", "velvet", "crystal", "thunder", "misty", "golden", "cosmic", "rapid", "quiet",
        "swift", "wild", "brave", "lucky", "sunny", "stormy", "icy", "cozy", "fuzzy", "jolly",
        "crimson", "azure", "cobalt", "coral", "jade", "ruby", "onyx", "ivory", "maple", "cedar",
        "river", "ocean", "desert", "forest", "meadow", "canyon", "glacier", "island", "harbor", "summit",
        "turbo", "hyper", "mega", "ultra", "retro", "nova", "orbit", "rocket", "comet", "quantum",
        "echo", "zen", "drift", "spark",
    ];

    private static readonly string[] Second =
    [
        "cookie", "push", "fox", "otter", "falcon", "tiger", "panda", "koala", "raven", "wolf",
        "badger", "beaver", "dolphin", "penguin", "lynx", "hawk", "owl", "moose", "bison", "gecko",
        "anchor", "lantern", "compass", "beacon", "harbor", "bridge", "tower", "castle", "garden", "orchard",
        "wave", "breeze", "blaze", "flare", "spark", "pulse", "drift", "shift", "glide", "dash",
        "byte", "pixel", "socket", "circuit",
    ];

    private static readonly Lazy<(string Code, string Source)> Lazy = new(Compute);

    /// <summary>Bu cihazın kodu.</summary>
    public static string Current => Lazy.Value.Code;

    /// <summary>Kodun hangi kaynaktan türetildiği; günlük ve test için.</summary>
    public static string Source => Lazy.Value.Source;

    private static (string, string) Compute()
    {
        byte[] hash;
        string source;
        if (ReadSeedFile() is { } stored)
        {
            hash = stored;
            source = "anakart";
        }
        else if (NetworkCards() is { } macs)
        {
            hash = Digest("linux-mac:" + macs);
            source = "ağ kartı";
        }
        else
        {
            hash = Digest("linux:" + (MachineId() ?? Environment.MachineName));
            source = "machine-id";
        }
        Log.Info("Cihaz kodu kaynağı: " + source);
        return (FromHash(hash), source);
    }

    /// <summary>NetChat 26 ve Windows sürümüyle aynı önek.</summary>
    private static byte[] Digest(string seed) => SHA256.HashData(Encoding.UTF8.GetBytes("NetChat26/device/" + seed));

    internal static string FromHash(byte[] hash)
    {
        var first = First[hash[0] % First.Length];
        var second = Second[hash[1] % Second.Length];
        var number = (BitConverter.ToUInt32(hash, 2) % 10000).ToString("D4");
        return $"{first}{second}#{number}";
    }

    private static byte[]? ReadSeedFile()
    {
        try
        {
            if (!File.Exists(SeedFile)) return null;
            var hex = File.ReadAllText(SeedFile).Trim();
            if (hex.Length != 64) return null;
            return Convert.FromHexString(hex);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException)
        {
            return null;
        }
    }

    // ------------------------------------------------------------------ Kurulumda (root) anakart özeti

    private static readonly HashSet<Guid> PlaceholderUuids =
    [
        Guid.Empty,
        new("FFFFFFFF-FFFF-FFFF-FFFF-FFFFFFFFFFFF"),
        new("03000200-0400-0500-0006-000700080009"),
        new("00020003-0004-0005-0006-000700080009"),
        new("12345678-1234-5678-90AB-CDDEEFAABBCC"),
    ];

    private static readonly string[] PlaceholderSerials =
    [
        "to be filled by o.e.m.", "default string", "system serial number", "base board serial number",
        "not specified", "not applicable", "none", "n/a", "na", "oem", "o.e.m.", "invalid", "unknown",
        "chassis serial number", "serial number", "0123456789", "123456789", "1234567890",
    ];

    private static bool IsRealSerial(string? serial)
    {
        var s = serial?.Trim();
        if (string.IsNullOrEmpty(s) || s.Length < 4) return false;
        if (PlaceholderSerials.Contains(s.ToLowerInvariant())) return false;
        return s.Distinct().Count() > 1;
    }

    private static string? Dmi(string name)
    {
        try
        {
            var path = "/sys/class/dmi/id/" + name;
            return File.Exists(path) ? File.ReadAllText(path).Trim() : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Windows sürümündeki anakart dizesinin aynısı ("uuid=…|sys=…|board=…"); okunamazsa null.</summary>
    internal static string? BoardSeed()
    {
        var parts = new List<string>();
        if (Guid.TryParse(Dmi("product_uuid"), out var uuid) && !PlaceholderUuids.Contains(uuid)) parts.Add("uuid=" + uuid.ToString("N"));
        var sys = Dmi("product_serial");
        if (IsRealSerial(sys)) parts.Add("sys=" + sys!.Trim());
        var board = Dmi("board_serial");
        if (IsRealSerial(board)) parts.Add("board=" + board!.Trim());
        return parts.Count > 0 ? "board:" + string.Join('|', parts) : null;
    }

    /// <summary>
    /// Paket kurulumunda root olarak çalışır: anakart kimliğinin tek yönlü özetini herkesin okuyabileceği dosyaya yazar.
    /// Donanım bilgisinin kendisi yazılmaz.
    /// </summary>
    public static int WriteSeedFile()
    {
        var seed = BoardSeed();
        if (seed == null)
        {
            Console.Error.WriteLine("networkers: anakart kimliği okunamadı; ağ kartı adresi kullanılacak.");
            return 0;
        }
        Directory.CreateDirectory(Path.GetDirectoryName(SeedFile)!);
        var temp = SeedFile + ".tmp";
        File.WriteAllText(temp, Convert.ToHexString(Digest(seed)).ToLowerInvariant() + "\n");
        File.SetUnixFileMode(temp, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        File.Move(temp, SeedFile, overwrite: true);
        return 0;
    }

    // ------------------------------------------------------------------ Yedekler

    /// <summary>PCI/SDIO üzerindeki fiziksel ağ kartlarının kalıcı donanım adresleri (USB ve sanal kartlar hariç).</summary>
    private static string? NetworkCards()
    {
        try
        {
            const string root = "/sys/class/net";
            if (!Directory.Exists(root)) return null;
            var macs = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var dir in Directory.EnumerateDirectories(root))
            {
                var device = Path.Combine(dir, "device");
                if (!Directory.Exists(device)) continue;
                var subsystem = new DirectoryInfo(Path.Combine(device, "subsystem")).LinkTarget ?? "";
                if (subsystem.EndsWith("/usb", StringComparison.Ordinal)) continue;
                var addressFile = Path.Combine(dir, "address");
                if (!File.Exists(addressFile)) continue;
                var mac = File.ReadAllText(addressFile).Trim().ToLowerInvariant();
                if (mac.Length != 17 || mac == "00:00:00:00:00:00") continue;
                // Yerel yönetilen (rastgele) adresler kalıcı değildir.
                if ((Convert.ToByte(mac[..2], 16) & 0x02) != 0) continue;
                macs.Add(mac);
            }
            return macs.Count > 0 ? macs.Min : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException)
        {
            return null;
        }
    }

    private static string? MachineId()
    {
        foreach (var path in new[] { "/etc/machine-id", "/var/lib/dbus/machine-id" })
        {
            try
            {
                if (File.Exists(path) && File.ReadAllText(path).Trim() is { Length: > 0 } id) return id;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
        return null;
    }
}
