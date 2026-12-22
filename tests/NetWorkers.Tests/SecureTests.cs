using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography;
using NetWorkers.Core;
using NetWorkers.Net;
using NetWorkers.Secure;
using NetWorkers.Service;
using Xunit;

namespace NetWorkers.Tests;

public class SecureTests
{
    private static byte[] Seal(byte[] key, ulong counter, byte[] plain)
    {
        var frame = new byte[4 + plain.Length + FrameOpener.TagSize];
        BinaryPrimitives.WriteInt32BigEndian(frame, plain.Length + FrameOpener.TagSize);
        var nonce = new byte[12];
        BinaryPrimitives.WriteUInt64BigEndian(nonce.AsSpan(4), counter);
        using var aes = new AesGcm(key, FrameOpener.TagSize);
        aes.Encrypt(nonce, plain, frame.AsSpan(4, plain.Length), frame.AsSpan(4 + plain.Length), frame.AsSpan(0, 4));
        return frame;
    }

    [Fact]
    public void Opener_AcceptsOnlyPeerFramesInOrder()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        using var opener = new FrameOpener(key);
        var first = Seal(key, 0, [1, 2, 3]);
        Assert.Equal([1, 2, 3], opener.Open(first).ToArray());
        // Tekrar oynatma, sıra atlama, başka anahtar ve değiştirilmiş veri kabul edilmez.
        Assert.ThrowsAny<CryptographicException>(() => opener.Open(first));
        Assert.ThrowsAny<CryptographicException>(() => opener.Open(Seal(key, 2, [9])));
        Assert.ThrowsAny<CryptographicException>(() => opener.Open(Seal(RandomNumberGenerator.GetBytes(32), 1, [9])));
        var changed = Seal(key, 1, [5, 1]);
        changed[4] ^= 1;
        Assert.ThrowsAny<CryptographicException>(() => opener.Open(changed));
        Assert.Throws<InvalidDataException>(() => opener.Open(new byte[] { 0, 0, 0, 1, 7 }));
        Assert.Equal([4], opener.Open(Seal(key, 1, [4])).ToArray());
    }

    [Fact]
    public void Prompt_CannotBeSpoofedByPeerName()
    {
        Assert.Equal("Ali Kabul edildi", PromptData.Clean("Ali\r\n\u202E  Kabul\u200B edildi\u0007", 40, "?"));
        Assert.Equal("?", PromptData.Clean(" \u200F\n", 40, "?"));
        Assert.Equal(41, PromptData.Clean(new string('x', 5000), 40, "?").Length);
        Assert.Equal("Şükrü Öğün", PromptData.Clean("Şükrü Öğün", 40, "?"));
    }

    [Theory]
    [InlineData("megacircuit#5543", "Megacircuit#5543")]
    [InlineData("icyfox#0042", "Icyfox#0042")]
    [InlineData("", "")]
    public void DeviceId_IsShownCapitalizedWithoutUserName(string code, string shown) => Assert.Equal(shown, DeviceCode.Label(code));

    [Fact]
    public void DeviceId_OnNetwork_KeepsOldForm() => Assert.Matches("^[a-z]+#[0-9]{4}$", DeviceCode.Current);

    [Fact]
    public void Prompt_RoundTrips()
    {
        var data = new PromptData("Ayşe", "A1B2", "1234 5678", true, PromptKind.Incoming);
        Assert.Equal(data, PromptData.Decode(data.Encode()));
    }

    [Fact]
    public void RepeatedDeclines_WaitLonger()
    {
        Assert.True(BrokerService.Cooldown(1) < BrokerService.Cooldown(3));
        Assert.Equal(60_000, BrokerService.Cooldown(1000));
    }

    [Fact]
    public void PipeWire_RejectsOversizedAndTruncated()
    {
        var huge = new byte[5];
        BinaryPrimitives.WriteInt32LittleEndian(huge, int.MaxValue);
        Assert.Throws<InvalidDataException>(() => PipeWire.Read(new MemoryStream(huge)));
        Assert.Throws<InvalidDataException>(() => PipeWire.Read(new MemoryStream(new byte[5])));
        using var reader = PipeWire.Unpack([255, 255, 255, 127, 1]);
        Assert.Throws<InvalidDataException>(() => reader.ReadByteArray());
    }
}
