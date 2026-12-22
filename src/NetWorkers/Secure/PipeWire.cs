using System.Buffers.Binary;
using System.IO;
using System.Text;

namespace NetWorkers.Secure;

/// <summary>Uygulama ile NetWorkers hizmeti arasındaki mesajlar. Hizmet, uygulamadan gelen hiçbir bilgiye güvenmez.</summary>
public enum ServiceOp : byte
{
    // Uygulama → hizmet
    Ping = 1,
    StartHandshake,
    PeerHello,
    PeerSignature,
    Open,
    Release,
    /// <summary>Hizmetin kendi onay penceresini açar; yalnızca fiziksel fare ve klavye yanıtlayabilir.</summary>
    Consent,
    /// <summary>Az önce aynı kişi için verilmiş onayı bu bağlantıda kullanır ("Destek iste").</summary>
    UseConsent,
    Cancel,
    StartHelper,
    Update,

    // Hizmet → uygulama
    Pong = 101,
    Hello,
    Sign,
    Ready,
    Plain,
    Released,
    ConsentResult,
    HelperReady,
    UpdateProgress,
    Error,
}

/// <summary>Uygulama ile ekran ve giriş yardımcısı arasındaki mesajlar.</summary>
public enum HelperOp : byte
{
    // Uygulama → yardımcı
    Raw = 1,
    EndOfStream,
    Monitor,
    State,
    FrameDone,
    PanelReady,
    DisableSecure,
    /// <summary>Yalnızca cihaz sahibinin uygulama penceresine az önceki fiziksel tıklamasıyla geçerlidir.</summary>
    EnableSecure,

    // Yardımcı → uygulama
    Plain = 101,
    OwnerActive,
    PanelInUse,
    PanelNeeded,
    Pointer,
    Desktop,
    Section,
    Frame,
    CursorPosition,
    CursorShape,
    EmergencyStop,
    EndClicked,
    SecureState,
}

/// <summary>Yardımcının gördüğü masaüstü.</summary>
public enum DesktopState : byte
{
    /// <summary>Kullanıcının masaüstü; görüntüyü uygulama yakalar.</summary>
    Normal,
    /// <summary>UAC, kilit ya da Ctrl+Alt+Del ekranı; görüntü yardımcıdan gelir.</summary>
    Secure,
    /// <summary>Güvenli masaüstü açık ama izin kapalı.</summary>
    SecureBlocked,
}

/// <summary>Kanal çerçevesi: [4 bayt uzunluk][1 bayt tür][veri].</summary>
public static class PipeWire
{
    public const string ServicePipe = "NetWorkers.Service";

    /// <summary>Kontrol akışındaki en büyük şifreli çerçeve (JSON paketleri ve giriş olayları küçüktür).</summary>
    public const int MaxSealedFrame = 256 * 1024;
    private const int MaxMessage = 512 * 1024;

    public static void Write(Stream stream, byte type, ReadOnlySpan<byte> payload)
    {
        var buffer = new byte[5 + payload.Length];
        BinaryPrimitives.WriteInt32LittleEndian(buffer, payload.Length + 1);
        buffer[4] = type;
        payload.CopyTo(buffer.AsSpan(5));
        stream.Write(buffer);
    }

    /// <summary>Bir sonraki mesaj; karşı taraf kapattıysa null.</summary>
    public static (byte Type, byte[] Payload)? Read(Stream stream)
    {
        var header = new byte[5];
        try
        {
            stream.ReadExactly(header);
        }
        catch (EndOfStreamException)
        {
            return null;
        }
        var length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length < 1 || length > MaxMessage) throw new InvalidDataException("Geçersiz mesaj uzunluğu");
        var payload = new byte[length - 1];
        stream.ReadExactly(payload);
        return (header[4], payload);
    }

    public static byte[] Pack(Action<BinaryWriter> write)
    {
        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream, Encoding.UTF8, true)) write(writer);
        return stream.ToArray();
    }

    public static BinaryReader Unpack(byte[] payload) => new(new MemoryStream(payload, false), Encoding.UTF8);

    public static void WriteBytes(this BinaryWriter writer, byte[] data)
    {
        writer.Write(data.Length);
        writer.Write(data);
    }

    public static byte[] ReadByteArray(this BinaryReader reader)
    {
        var length = reader.ReadInt32();
        if (length < 0 || length > reader.BaseStream.Length - reader.BaseStream.Position) throw new InvalidDataException("Geçersiz alan");
        return reader.ReadBytes(length);
    }

    public static void WriteOptional(this BinaryWriter writer, string? value)
    {
        writer.Write(value != null);
        if (value != null) writer.Write(value);
    }

    public static string? ReadOptional(this BinaryReader reader) => reader.ReadBoolean() ? reader.ReadString() : null;
}
