using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using NetWorkers.Core;

namespace NetWorkers.Net;

/// <summary>El sıkışmanın sonucu: yön anahtarları ve doğrulanmış karşı taraf.</summary>
public sealed record HandshakeResult(byte[] SendKey, byte[] ReceiveKey, string PeerId, HelloInfo PeerHello, string SessionCode);

/// <summary>
/// El sıkışmanın ağdan bağımsız hesabı (bkz. <see cref="SecureChannel"/>). Normalde uygulamada çalışır; destek alan tarafın kontrol
/// akışında NetWorkers hizmetinde çalışır ve alma anahtarı uygulamaya hiç verilmez. Kimlik anahtarı burada gerekmez: imzayı çağıran atar.
/// </summary>
public sealed class HandshakeState : IDisposable
{
    public const int MaxHello = 8192;
    public const int MaxSignature = 256;

    private readonly ECDiffieHellman _ephemeral = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
    private readonly bool _initiator;
    private readonly string _myId;
    private byte[]? _transcript;
    private byte[]? _peerPublic;
    private HelloInfo? _peer;

    public byte[] Hello { get; }

    public HandshakeState(byte[] publicKey, string name, string? device, bool initiator)
    {
        _initiator = initiator;
        _myId = Identity.IdFromPublicKey(publicKey);
        Hello = JsonSerializer.SerializeToUtf8Bytes(new HelloInfo
        {
            Pub = Convert.ToBase64String(publicKey),
            Eph = Convert.ToBase64String(_ephemeral.ExportSubjectPublicKeyInfo()),
            Nonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
            Name = name,
            Device = device,
        });
    }

    /// <summary>Karşı tarafın tanıtımını okur; kimlik anahtarıyla imzalanacak veriyi döndürür.</summary>
    public byte[] AcceptPeer(byte[] peerHello, string? expectedPeerId)
    {
        if (_peer != null) throw new InvalidOperationException("Tanıtım zaten alındı");
        if (peerHello.Length > MaxHello) throw new InvalidDataException("Geçersiz hello");
        var peer = JsonSerializer.Deserialize<HelloInfo>(peerHello) ?? throw new InvalidDataException("Geçersiz hello");
        if (peer.Proto != SecureChannel.ProtocolName) throw new InvalidDataException($"Desteklenmeyen protokol: {peer.Proto}");

        _peerPublic = Convert.FromBase64String(peer.Pub ?? "");
        var peerId = Identity.IdFromPublicKey(_peerPublic);
        if (peerId == _myId) throw new InvalidDataException("Kendine bağlantı");
        if (expectedPeerId != null && peerId != expectedPeerId)
            throw new CryptographicException("Karşı tarafın kimliği beklenenle eşleşmiyor");

        _transcript = SHA256.HashData(_initiator ? [.. Hello, .. peerHello] : [.. peerHello, .. Hello]);
        _peer = peer;
        return [.. _transcript, _initiator ? (byte)1 : (byte)2];
    }

    /// <summary>Karşı tarafın imzasını doğrular ve yön anahtarlarını türetir.</summary>
    public HandshakeResult Finish(byte[] peerSignature)
    {
        if (_transcript == null || _peer == null || _peerPublic == null) throw new InvalidOperationException("Tanıtım alınmadı");
        using (var peerKey = ECDsa.Create())
        {
            peerKey.ImportSubjectPublicKeyInfo(_peerPublic, out _);
            if (!peerKey.VerifyData((byte[])[.. _transcript, _initiator ? (byte)2 : (byte)1], peerSignature, HashAlgorithmName.SHA256))
                throw new CryptographicException("El sıkışma imzası doğrulanamadı");
        }

        using var peerEphemeral = ECDiffieHellman.Create();
        peerEphemeral.ImportSubjectPublicKeyInfo(Convert.FromBase64String(_peer.Eph ?? ""), out _);
        var shared = _ephemeral.DeriveRawSecretAgreement(peerEphemeral.PublicKey);
        var i2r = HKDF.DeriveKey(HashAlgorithmName.SHA256, shared, 32, _transcript, "NetWorkers i2r"u8.ToArray());
        var r2i = HKDF.DeriveKey(HashAlgorithmName.SHA256, shared, 32, _transcript, "NetWorkers r2i"u8.ToArray());
        CryptographicOperations.ZeroMemory(shared);

        var codeValue = BinaryPrimitives.ReadUInt32BigEndian(_transcript) % 100_000_000;
        var code = $"{codeValue / 10000:0000} {codeValue % 10000:0000}";
        var peerId = Identity.IdFromPublicKey(_peerPublic);
        return _initiator
            ? new HandshakeResult(i2r, r2i, peerId, _peer, code)
            : new HandshakeResult(r2i, i2r, peerId, _peer, code);
    }

    public void Dispose() => _ephemeral.Dispose();
}

/// <summary>Bir yönde gelen çerçeveleri sırayla çözer: [4 bayt uzunluk][şifreli veri][16 bayt etiket]. Nonce artan sayaçtır.</summary>
public sealed class FrameOpener : IDisposable
{
    public const int TagSize = 16;

    private readonly AesGcm _aes;
    private readonly byte[] _nonce = new byte[12];
    private byte[] _plain = new byte[64 * 1024];

    /// <summary>Sıradaki çerçevenin sayacı.</summary>
    public ulong Counter { get; private set; }

    public FrameOpener(byte[] key, ulong counter = 0)
    {
        _aes = new AesGcm(key, TagSize);
        Counter = counter;
    }

    /// <param name="frame">Uzunluk başlığıyla birlikte çerçevenin tamamı.</param>
    /// <returns>Bir sonraki çağrıya kadar geçerli bellek.</returns>
    public ArraySegment<byte> Open(ReadOnlySpan<byte> frame)
    {
        if (frame.Length < 4 + TagSize || BinaryPrimitives.ReadInt32BigEndian(frame) != frame.Length - 4)
            throw new InvalidDataException("Geçersiz çerçeve");
        var length = frame.Length - 4 - TagSize;
        if (_plain.Length < length) _plain = new byte[Math.Max(length, _plain.Length * 2)];
        BinaryPrimitives.WriteUInt64BigEndian(_nonce.AsSpan(4), Counter);
        _aes.Decrypt(_nonce, frame.Slice(4, length), frame.Slice(4 + length, TagSize), _plain.AsSpan(0, length), frame[..4]);
        Counter++;
        return new ArraySegment<byte>(_plain, 0, length);
    }

    public void Dispose() => _aes.Dispose();
}
