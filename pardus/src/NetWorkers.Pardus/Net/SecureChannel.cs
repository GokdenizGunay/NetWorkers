using System.Buffers.Binary;
using System.IO;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using NetWorkers.Core;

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
    private readonly AesGcm _recvAes;
    private readonly object _sendLock = new();
    private readonly byte[] _readHeader = new byte[4];
    private readonly byte[] _sendNonce = new byte[12];
    private readonly byte[] _recvNonce = new byte[12];
    private byte[] _sendBuffer = new byte[64 * 1024];
    private byte[] _cipherBuffer = new byte[64 * 1024];
    private byte[] _plainBuffer = new byte[64 * 1024];
    private ulong _sendCounter;
    private ulong _recvCounter;
    private volatile bool _disposed;

    public string PeerId { get; }
    public HelloInfo PeerHello { get; }
    public System.Net.IPAddress RemoteAddress { get; }
    public bool IsInitiator { get; }

    /// <summary>Soket ayarları için (görüntü akışında küçük gönderim tamponu).</summary>
    public Socket Socket => _client.Client;

    /// <summary>
    /// Bu bağlantıya özgü kısa kod: iki tarafın ekranında aynı görünür. Sözlü karşılaştırılırsa araya giren biri
    /// olmadığı doğrulanır.
    /// </summary>
    public string SessionCode { get; }

    private SecureChannel(TcpClient client, byte[] sendKey, byte[] recvKey, string peerId, HelloInfo hello, bool initiator, string code)
    {
        _client = client;
        _stream = client.GetStream();
        _sendAes = new AesGcm(sendKey, TagSize);
        _recvAes = new AesGcm(recvKey, TagSize);
        PeerId = peerId;
        PeerHello = hello;
        IsInitiator = initiator;
        SessionCode = code;
        RemoteAddress = ((System.Net.IPEndPoint)client.Client.RemoteEndPoint!).Address;
        CryptographicOperations.ZeroMemory(sendKey);
        CryptographicOperations.ZeroMemory(recvKey);
    }

    public static async Task<SecureChannel> EstablishAsync(
        TcpClient client, Identity me, string myName, bool initiator, string? expectedPeerId, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        var stream = client.GetStream();

        using var eph = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var myHello = new HelloInfo
        {
            Pub = Convert.ToBase64String(me.PublicKey),
            Eph = Convert.ToBase64String(eph.ExportSubjectPublicKeyInfo()),
            Nonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
            Name = myName,
            Device = DeviceCode.Current,
        };
        var myHelloBytes = JsonSerializer.SerializeToUtf8Bytes(myHello);

        await WriteRawAsync(stream, myHelloBytes, token);
        var peerHelloBytes = await ReadRawAsync(stream, 8192, token);
        var peerHello = JsonSerializer.Deserialize<HelloInfo>(peerHelloBytes)
                        ?? throw new InvalidDataException("Geçersiz hello");
        if (peerHello.Proto != ProtocolName)
            throw new InvalidDataException($"Desteklenmeyen protokol: {peerHello.Proto}");

        var peerPub = Convert.FromBase64String(peerHello.Pub);
        var peerId = Identity.IdFromPublicKey(peerPub);
        if (peerId == me.Id) throw new InvalidDataException("Kendine bağlantı");
        if (expectedPeerId != null && peerId != expectedPeerId)
            throw new CryptographicException("Karşı tarafın kimliği beklenenle eşleşmiyor");

        var transcript = SHA256.HashData(initiator
            ? Concat(myHelloBytes, peerHelloBytes)
            : Concat(peerHelloBytes, myHelloBytes));

        // Kimlik doğrulama: transcript + rol baytı imzalanır.
        var mySig = me.SigningKey.SignData(Concat(transcript, [initiator ? (byte)1 : (byte)2]), HashAlgorithmName.SHA256);
        await WriteRawAsync(stream, mySig, token);
        var peerSig = await ReadRawAsync(stream, 256, token);

        using (var peerKey = ECDsa.Create())
        {
            peerKey.ImportSubjectPublicKeyInfo(peerPub, out _);
            if (!peerKey.VerifyData(Concat(transcript, [initiator ? (byte)2 : (byte)1]), peerSig, HashAlgorithmName.SHA256))
                throw new CryptographicException("El sıkışma imzası doğrulanamadı");
        }

        using var peerEph = ECDiffieHellman.Create();
        peerEph.ImportSubjectPublicKeyInfo(Convert.FromBase64String(peerHello.Eph), out _);
        var shared = eph.DeriveRawSecretAgreement(peerEph.PublicKey);
        var i2r = HKDF.DeriveKey(HashAlgorithmName.SHA256, shared, 32, transcript, "NetWorkers i2r"u8.ToArray());
        var r2i = HKDF.DeriveKey(HashAlgorithmName.SHA256, shared, 32, transcript, "NetWorkers r2i"u8.ToArray());
        CryptographicOperations.ZeroMemory(shared);

        var codeValue = BinaryPrimitives.ReadUInt32BigEndian(transcript) % 100_000_000;
        var code = $"{codeValue / 10000:0000} {codeValue % 10000:0000}";

        return initiator
            ? new SecureChannel(client, i2r, r2i, peerId, peerHello, true, code)
            : new SecureChannel(client, r2i, i2r, peerId, peerHello, false, code);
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
        try
        {
            _stream.ReadExactly(_readHeader);
        }
        catch (EndOfStreamException)
        {
            return null;
        }

        var len = BinaryPrimitives.ReadInt32BigEndian(_readHeader);
        if (len < TagSize || len > MaxFrame) throw new InvalidDataException($"Geçersiz çerçeve uzunluğu: {len}");
        if (_cipherBuffer.Length < len) _cipherBuffer = new byte[Math.Max(len, _cipherBuffer.Length * 2)];
        if (_plainBuffer.Length < len) _plainBuffer = new byte[Math.Max(len, _plainBuffer.Length * 2)];
        _stream.ReadExactly(_cipherBuffer, 0, len);

        var plainLength = len - TagSize;
        BinaryPrimitives.WriteUInt64BigEndian(_recvNonce.AsSpan(4), _recvCounter++);
        _recvAes.Decrypt(_recvNonce, _cipherBuffer.AsSpan(0, plainLength), _cipherBuffer.AsSpan(plainLength, TagSize),
            _plainBuffer.AsSpan(0, plainLength), _readHeader);
        return new ArraySegment<byte>(_plainBuffer, 0, plainLength);
    }

    private static byte[] Concat(byte[] a, byte[] b)
    {
        var r = new byte[a.Length + b.Length];
        a.CopyTo(r, 0);
        b.CopyTo(r, a.Length);
        return r;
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
    }

    public override string ToString() => $"{PeerHello.Name} ({PeerId[..8]}) @ {RemoteAddress}";
}
