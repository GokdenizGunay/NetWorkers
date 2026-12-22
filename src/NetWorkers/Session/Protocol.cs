using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Serialization;
using NetWorkers.Core;

namespace NetWorkers.Session;

/// <summary>Bağlantıyı açanın isteği: "Destek iste" açan ekranını paylaşır; "Kontrol iste" açan karşı ekranı yönetir.</summary>
public enum SessionKind
{
    /// <summary>İsteyen destek alır (ekranı paylaşılır), karşı taraf destekçi olur.</summary>
    RequestSupport,
    /// <summary>İsteyen destekçi olur, karşı tarafın ekranını görür ve yönetir.</summary>
    RequestControl,
}

/// <summary>Bir oturum dört ayrı şifreli TCP akışı kullanır; böylece büyük dosya ya da görüntü, fare ve klavyeyi geciktirmez.</summary>
public enum Lane
{
    Control,
    Video,
    Audio,
    Bulk,
}

/// <summary>Şifreli kanal üzerinden taşınan JSON paketlerinin temeli.</summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "t")]
[JsonDerivedType(typeof(LaneOpen), "lane")]
[JsonDerivedType(typeof(SessionRequest), "req")]
[JsonDerivedType(typeof(SessionResponse), "resp")]
[JsonDerivedType(typeof(SessionEnd), "end")]
[JsonDerivedType(typeof(PermissionsPacket), "perm")]
[JsonDerivedType(typeof(MonitorListPacket), "mons")]
[JsonDerivedType(typeof(SelectMonitor), "selmon")]
[JsonDerivedType(typeof(SetQuality), "qual")]
[JsonDerivedType(typeof(CaptureStatePacket), "cap")]
[JsonDerivedType(typeof(FileOffer), "foffer")]
[JsonDerivedType(typeof(FileDone), "fdone")]
[JsonDerivedType(typeof(FileCancel), "fcancel")]
[JsonDerivedType(typeof(ListDirRequest), "lsreq")]
[JsonDerivedType(typeof(ListDirResponse), "lsresp")]
[JsonDerivedType(typeof(ListDirEnd), "lsend")]
[JsonDerivedType(typeof(PullRequest), "pull")]
[JsonDerivedType(typeof(ChatPacket), "chat")]
[JsonDerivedType(typeof(OwnerActivityPacket), "owner")]
public abstract class Packet
{
}

/// <summary>Yeni bir TCP bağlantısının ilk paketi: hangi oturumun hangi akışı olduğu.</summary>
public sealed class LaneOpen : Packet
{
    public Guid SessionId { get; set; }
    public Lane Lane { get; set; }
}

public sealed class SessionRequest : Packet
{
    public SessionKind Kind { get; set; }
    public SupportRole Role { get; set; }
}

public sealed class SessionResponse : Packet
{
    public bool Accepted { get; set; }
    public string? Reason { get; set; }
}

public sealed class SessionEnd : Packet
{
    public string? Reason { get; set; }
}

public sealed class PermissionsPacket : Packet
{
    public SessionPermissions Permissions { get; set; } = new();
}

public sealed class MonitorEntry
{
    public int Index { get; set; }
    public string Name { get; set; } = "";
    public int Width { get; set; }
    public int Height { get; set; }
    public bool Primary { get; set; }
}

public sealed class MonitorListPacket : Packet
{
    public List<MonitorEntry> Monitors { get; set; } = [];
    public int Current { get; set; }
}

public sealed class SelectMonitor : Packet
{
    public int Index { get; set; }
}

public sealed class SetQuality : Packet
{
    public VideoQuality Quality { get; set; }
}

/// <summary>Ekran akışının durumu: destek alan paylaşımı duraklattı ya da güvenli masaüstü (UAC, kilit ekranı) yakalanamıyor.</summary>
public sealed class CaptureStatePacket : Packet
{
    public string? Message { get; set; }
    public string? Encoder { get; set; }
}

public sealed class FileOffer : Packet
{
    public Guid Id { get; set; }
    /// <summary>Alıcının klasörüne göre göreli yol (klasör gönderiminde alt klasörlerle).</summary>
    public string Path { get; set; } = "";
    public long Size { get; set; }
    /// <summary>Destekçinin destek alan cihazda seçtiği klasör; yoksa "İndirilenler". Eski sürümler ve Pardus bu alanı yok sayar.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Folder { get; set; }
}

public sealed class FileDone : Packet
{
    public Guid Id { get; set; }
}

public sealed class FileCancel : Packet
{
    public Guid Id { get; set; }
    public string? Reason { get; set; }
}

/// <summary>Destekçinin uzak klasör içeriği isteği; Path boşsa sürücüler ve bilinen klasörler döner.</summary>
public sealed class ListDirRequest : Packet
{
    public Guid RequestId { get; set; }
    public string Path { get; set; } = "";
    /// <summary>Gönderilecek dosyalara hedef seçiliyor: yalnızca klasörler istenir.</summary>
    public bool FoldersOnly { get; set; }
}

public sealed class RemoteEntry
{
    public string Name { get; set; } = "";
    public string FullPath { get; set; } = "";
    public bool IsDirectory { get; set; }
    public long Size { get; set; }
}

public sealed class ListDirResponse : Packet
{
    public Guid RequestId { get; set; }
    public string Path { get; set; } = "";
    public string? Parent { get; set; }
    public List<RemoteEntry> Entries { get; set; } = [];
    public string? Error { get; set; }
    /// <summary>Karşı taraf <see cref="FileOffer.Folder"/> alanını uyguluyor; eski sürümlerden gelmez.</summary>
    public bool CanChooseFolder { get; set; }
}

/// <summary>Destekçi uzak dosya listesini kapattı.</summary>
public sealed class ListDirEnd : Packet
{
}

/// <summary>Destekçinin, seçtiği uzak dosya ve klasörleri kendisine göndermesini isteği.</summary>
public sealed class PullRequest : Packet
{
    public List<string> Paths { get; set; } = [];
}

public sealed class ChatPacket : Packet
{
    public string Text { get; set; } = "";
}

/// <summary>Cihaz sahibi kendi klavye/faresini kullanıyor: destekçinin kontrolü duraklatıldı ya da geri verildi.</summary>
public sealed class OwnerActivityPacket : Packet
{
    public bool Active { get; set; }
}

/// <summary>Akış çerçevelerinin ilk baytı.</summary>
public static class Frame
{
    // Kontrol akışı
    public const byte Json = 1;
    public const byte MouseMove = 2;
    public const byte MouseButton = 3;
    public const byte Wheel = 4;
    public const byte Key = 5;
    public const byte CursorPos = 6;
    public const byte CursorShape = 7;
    public const byte Heartbeat = 8;
    /// <summary>Destekçi duraklatılmışken farenin konumu: uygulanmaz, yalnızca mavi imleç olarak çizilir.</summary>
    public const byte PointerHint = 9;
    /// <summary>Ctrl+Alt+Del isteği. Yalnızca güvenli masaüstü izni açıkken, destek alanın hizmeti tarafından uygulanır.</summary>
    public const byte SecureAttention = 10;
    // Toplu veri akışı
    public const byte FileChunk = 0x21;
    public const byte Clipboard = 0x22;
    // Görüntü
    public const byte CodecH264 = 1;
    public const byte CodecJpeg = 2;

    public const int FileChunkSize = 512 * 1024;

    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
    };

    public static byte[] Encode(Packet packet)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(packet, Options);
        var buf = new byte[1 + json.Length];
        buf[0] = Json;
        json.CopyTo(buf, 1);
        return buf;
    }

    public static Packet? Decode(ReadOnlySpan<byte> frame) => JsonSerializer.Deserialize<Packet>(frame[1..], Options);

    public static void WriteU16(Span<byte> s, int v) => BinaryPrimitives.WriteUInt16LittleEndian(s, (ushort)v);
    public static int ReadU16(ReadOnlySpan<byte> s) => BinaryPrimitives.ReadUInt16LittleEndian(s);
    public static void WriteI32(Span<byte> s, int v) => BinaryPrimitives.WriteInt32LittleEndian(s, v);
    public static int ReadI32(ReadOnlySpan<byte> s) => BinaryPrimitives.ReadInt32LittleEndian(s);
}
