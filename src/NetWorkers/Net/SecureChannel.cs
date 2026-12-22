using System.Buffers.Binary;
using System.IO;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using NetWorkers.Core;
using NetWorkers.Secure;

namespace NetWorkers.Net;

/// <summary>Bağlantı kurulurken iki tarafın açık olarak gönderdiği tanıtım mesajı.</summary>
public sealed class HelloInfo
{
    public string Proto { get; set; } = SecureChannel.ProtocolName;
    public string Pub { get; set; } = "";
    public string Eph { get; set; } = "";
    public string Nonce { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Device { get; set; }
}

/// <summary>
/// Uçtan uca şifreli TCP kanalı (NetChat 26'daki el sıkışma, oturum akışları için hızlandırılmış çerçeveleme).
///
/// El sıkışma:
///  1. Her iki taraf kalıcı kimlik açık anahtarını (ECDSA P-256), bu bağlantıya özel geçici
///     ECDH P-256 açık anahtarını ve rastgele bir nonce'u gönderir.
///  2. Transcript = SHA-256(başlatanın hello'su || yanıtlayanın hello'su).
///  3. Her taraf transcript'i kimlik anahtarıyla imzalar; karşı taraf imzayı doğrular.
///  4. Geçici ECDH ortak sırrından HKDF-SHA256 ile her yön için ayrı anahtar türetilir (ileri gizlilik).
///
/// Çerçeveler: [4 bayt uzunluk][AES-256-GCM şifreli veri][16 bayt etiket]. AES-GCM, AES-NI sayesinde saniyede
/// birkaç GB şifreler; gigabit ağda bile görüntü akışına hissedilir bir maliyet eklemez. Gönderim ve alımda ara
/// bellek yeniden kullanılır, kare başına bellek ayrılmaz.
/// Nonce, her yönde artan 64-bit sayaçtır; tekrar oynatma ve sıra değiştirme kimlik doğrulama hatasıyla sonuçlanır.
/// </summary>
public sealed class SecureChannel : IDisposable
{
    public const string ProtocolName = "NetWorkers/1";
    public const int MaxFrame = 64 * 1024 * 1024;
    private const int TagSize = 16;

    private readonly TcpClient _client;
    private readonly NetworkStream _stream;
    private readonly AesGcm _sendAes;
    private readonly object _sendLock = new();
    private readonly byte[] _sendNonce = new byte[12];
    private byte[] _sendBuffer = new byte[64 * 1024];
    private byte[] _rawBuffer = new byte[64 * 1024];
    private ulong _sendCounter;
    private volatile bool _disposed;

    // Üçünden biri doludur: çözme uygulamada, hizmette ya da (onaylı oturum sürerken) yardımcıda yapılır.
    private FrameOpener? _opener;
    private SecureBroker? _broker;
    private HelperLink? _helper;

    public string PeerId { get; }
    public HelloInfo PeerHello { get; }
    public System.Net.IPAddress RemoteAddress { get; }
    public bool IsInitiator { get; }

    /// <summary>Soket ayarları için (görüntü akışında küçük gönderim tamponu).</summary>
    public Socket Socket => _client.Client;

    /// <summary>Alma anahtarı bu süreçte değil, NetWorkers hizmetinde.</summary>
    public bool IsBrokered => _broker != null;

    internal SecureBroker? Broker => _broker;

    /// <summary>
    /// Bu bağlantıya özgü kısa kod: iki tarafın ekranında aynı görünür. Sözlü karşılaştırılırsa araya giren biri
    /// olmadığı doğrulanır.
    /// </summary>
    public string SessionCode { get; }

    private SecureChannel(TcpClient client, byte[] sendKey, string peerId, HelloInfo hello, bool initiator, string code, FrameOpener? opener, SecureBroker? broker)
    {
        _client = client;
        _stream = client.GetStream();
        _sendAes = new AesGcm(sendKey, TagSize);
        _opener = opener;
        _broker = broker;
        PeerId = peerId;
        PeerHello = hello;
        IsInitiator = initiator;
        SessionCode = code;
        RemoteAddress = ((System.Net.IPEndPoint)client.Client.RemoteEndPoint!).Address;
        CryptographicOperations.ZeroMemory(sendKey);
    }

    /// <param name="broker">
    /// Verilirse el sıkışmayı NetWorkers hizmeti yapar ve karşıdan gelen çerçevelerin anahtarı hizmette kalır. Kanal, broker'ın sahibi olur.
    /// </param>
    public static async Task<SecureChannel> EstablishAsync(
        TcpClient client, Identity me, string myName, bool initiator, string? expectedPeerId, CancellationToken ct, SecureBroker? broker = null)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        var stream = client.GetStream();
        try
        {
            if (broker != null)
            {
                await WriteRawAsync(stream, broker.StartHandshake(me.PublicKey, myName, DeviceCode.Current, initiator, expectedPeerId), token);
                var toSign = broker.PeerHello(await ReadRawAsync(stream, HandshakeState.MaxHello, token));
                await WriteRawAsync(stream, me.SigningKey.SignData(toSign, HashAlgorithmName.SHA256), token);
                var ready = broker.PeerSignature(await ReadRawAsync(stream, HandshakeState.MaxSignature, token));
                return new SecureChannel(client, ready.SendKey, ready.PeerId, ready.PeerHello, initiator, ready.SessionCode, null, broker);
            }

            using var state = new HandshakeState(me.PublicKey, myName, DeviceCode.Current, initiator);
            await WriteRawAsync(stream, state.Hello, token);
            var signed = state.AcceptPeer(await ReadRawAsync(stream, HandshakeState.MaxHello, token), expectedPeerId);
            await WriteRawAsync(stream, me.SigningKey.SignData(signed, HashAlgorithmName.SHA256), token);
            var result = state.Finish(await ReadRawAsync(stream, HandshakeState.MaxSignature, token));
            var opener = new FrameOpener(result.ReceiveKey);
            CryptographicOperations.ZeroMemory(result.ReceiveKey);
            return new SecureChannel(client, result.SendKey, result.PeerId, result.PeerHello, initiator, result.SessionCode, opener, null);
        }
        catch
        {
            broker?.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Alma anahtarını hizmetten bu sürece alır (dosya, ses, görüntü akışları ve destekçi tarafı için). Hizmet bu kanaldan artık giriş
    /// kabul etmez; anahtarı eline geçiren bir program yetki kazanamaz.
    /// </summary>
    public void ReleaseFromBroker()
    {
        if (_broker is not { } broker) return;
        _opener = broker.Release();
        _broker = null;
        broker.Dispose();
    }

    /// <summary>Onaylanmış oturumda gelen çerçeveleri ekran ve giriş yardımcısına bağlar.</summary>
    public HelperLink StartHelper(int handoverMs)
    {
        var broker = _broker ?? throw new InvalidOperationException("Hizmet bağlı değil");
        var link = broker.StartHelper(handoverMs);
        _helper = link;
        link.Attach(ReadRawFrame);
        return link;
    }

    /// <summary>Çerçeveyi şifreleyip gönderir. Ağ yavaşsa gönderen iş parçacığı burada bekler (görüntüde doğal kare atlama sağlar).</summary>
    public void Send(ReadOnlySpan<byte> plaintext)
    {
        if (plaintext.Length > MaxFrame - TagSize) throw new ArgumentException("Çerçeve çok büyük");
        lock (_sendLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var total = 4 + plaintext.Length + TagSize;
            if (_sendBuffer.Length < total) _sendBuffer = new byte[Math.Max(total, _sendBuffer.Length * 2)];
            var frame = _sendBuffer.AsSpan(0, total);
            BinaryPrimitives.WriteInt32BigEndian(frame, plaintext.Length + TagSize);
            BinaryPrimitives.WriteUInt64BigEndian(_sendNonce.AsSpan(4), _sendCounter++);
            _sendAes.Encrypt(_sendNonce, plaintext,
                frame.Slice(4, plaintext.Length),
                frame.Slice(4 + plaintext.Length, TagSize),
                frame[..4]);
            _stream.Write(frame);
        }
    }

    /// <summary>
    /// Bir sonraki çerçeveyi okur ve çözer; bağlantı kapanırsa null döner. Dönen bellek yalnızca bir sonraki
    /// <see cref="Receive"/> çağrısına kadar geçerlidir. Tek bir iş parçacığından çağrılmalıdır.
    /// </summary>
    public ArraySegment<byte>? Receive()
    {
        if (_helper is { } helper) return helper.NextFrame();
        if (ReadRawFrame() is not { } raw) return null;
        return _broker is { } broker ? broker.Open(raw) : _opener!.Open(raw);
    }

    /// <summary>Şifreli çerçeveyi başlığıyla birlikte okur.</summary>
    private ArraySegment<byte>? ReadRawFrame()
    {
        try
        {
            _stream.ReadExactly(_rawBuffer, 0, 4);
        }
        catch (EndOfStreamException)
        {
            return null;
        }

        var len = BinaryPrimitives.ReadInt32BigEndian(_rawBuffer);
        var max = _broker != null ? PipeWire.MaxSealedFrame : MaxFrame;
        if (len < TagSize || len > max) throw new InvalidDataException($"Geçersiz çerçeve uzunluğu: {len}");
        if (_rawBuffer.Length < len + 4)
        {
            var larger = new byte[Math.Max(len + 4, _rawBuffer.Length * 2)];
            _rawBuffer.AsSpan(0, 4).CopyTo(larger);
            _rawBuffer = larger;
        }
        _stream.ReadExactly(_rawBuffer, 4, len);
        return new ArraySegment<byte>(_rawBuffer, 0, len + 4);
    }

    private static async Task WriteRawAsync(Stream stream, byte[] data, CancellationToken ct)
    {
        var buf = new byte[4 + data.Length];
        BinaryPrimitives.WriteInt32BigEndian(buf, data.Length);
        data.CopyTo(buf, 4);
        await stream.WriteAsync(buf, ct);
    }

    private static async Task<byte[]> ReadRawAsync(Stream stream, int max, CancellationToken ct)
    {
        var header = new byte[4];
        await stream.ReadExactlyAsync(header, ct);
        var len = BinaryPrimitives.ReadInt32BigEndian(header);
        if (len <= 0 || len > max) throw new InvalidDataException("Geçersiz el sıkışma çerçevesi");
        var data = new byte[len];
        await stream.ReadExactlyAsync(data, ct);
        return data;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        // Önce soketi kapat: başka iş parçacığında bekleyen Read/Write hemen dönsün; AES nesneleri ancak kilit alınınca bırakılır.
        try { _client.Close(); } catch { }
        lock (_sendLock)
        {
            _sendAes.Dispose();
        }
        _helper?.Dispose();
        _broker?.Dispose();
    }

    public override string ToString() => $"{PeerHello.Name} ({PeerId[..8]}) @ {RemoteAddress}";
}
