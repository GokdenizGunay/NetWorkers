using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using NetWorkers.Core;
using NetWorkers.Input;
using NetWorkers.Media;
using NetWorkers.Net;
using NetWorkers.Services;
using NetWorkers.Session;
using Xunit;
using Xunit.Abstractions;

namespace NetWorkers.Tests;

public class RuleTests
{
    [Theory]
    [InlineData("rapor.pdf", true)]
    [InlineData("klasör/alt/dosya.txt", true)]
    [InlineData("klasör\\alt\\dosya.txt", true)]
    [InlineData("../dışarı.txt", false)]
    [InlineData("a/../../dışarı.txt", false)]
    [InlineData("C:\\Windows\\system32\\kötü.dll", false)]
    [InlineData("\\\\sunucu\\pay\\x", false)]
    [InlineData("/kök.txt", false)]
    [InlineData("dosya.txt:gizli", false)]
    [InlineData("con.txt", false)]
    [InlineData("COM1", false)]
    [InlineData("nokta.", false)]
    [InlineData("boşluk ", false)]
    [InlineData("", false)]
    public void SafeRelativePath_RejectsEscapes(string path, bool valid) =>
        Assert.Equal(valid, FileTransferService.SafeRelativePath(path) != null);

    [Theory]
    [InlineData(SessionKind.RequestSupport, SupportRole.Both, SupportRole.Both, true)]
    [InlineData(SessionKind.RequestSupport, SupportRole.SupporterOnly, SupportRole.Both, false)]
    [InlineData(SessionKind.RequestSupport, SupportRole.ReceiverOnly, SupportRole.Both, true)]
    [InlineData(SessionKind.RequestSupport, SupportRole.Both, SupportRole.ReceiverOnly, false)]
    [InlineData(SessionKind.RequestSupport, SupportRole.Both, SupportRole.SupporterOnly, true)]
    [InlineData(SessionKind.RequestControl, SupportRole.ReceiverOnly, SupportRole.Both, false)]
    [InlineData(SessionKind.RequestControl, SupportRole.SupporterOnly, SupportRole.Both, true)]
    [InlineData(SessionKind.RequestControl, SupportRole.Both, SupportRole.SupporterOnly, false)]
    [InlineData(SessionKind.RequestControl, SupportRole.Both, SupportRole.ReceiverOnly, true)]
    public void RoleRules_MatchStatuses(SessionKind kind, SupportRole requester, SupportRole target, bool allowed) =>
        Assert.Equal(allowed, RoleRules.WhyNot(kind, requester, target) == null);

    [Fact]
    public void Permissions_Directions()
    {
        var p = new SessionPermissions { FilesDirection = ShareDirection.HostToSupporter, ClipboardDirection = ShareDirection.SupporterToHost, AudioDirection = ShareDirection.Both };
        Assert.True(p.FilesFromHost);
        Assert.False(p.FilesFromSupporter);
        Assert.False(p.ClipboardFromHost);
        Assert.True(p.ClipboardFromSupporter);
        Assert.True(p.AudioFromHost);
        Assert.True(p.AudioFromSupporter);
        var off = p with { Files = false, Audio = false };
        Assert.False(off.FilesFromHost);
        Assert.False(off.AudioFromSupporter);
    }

    [Theory]
    [InlineData("Ayşe", true)]
    [InlineData("a", false)]
    [InlineData("ad#1", false)]
    [InlineData("-baş", false)]
    [InlineData("iki  boşluk", false)]
    public void NameRules_Validate(string name, bool valid) => Assert.Equal(valid, NameRules.Validate(name) == null);
}

/// <summary>Ctrl+Alt+K yalnızca destek alanın fiziksel klavyesinden çalışmalı.</summary>
public class EmergencyHotkeyTests
{
    private const uint Ctrl = 0xA2, Alt = 0xA4, K = 0x4B, RCtrl = 0xA3, RAlt = 0xA5;

    private static (HostInputGuard Guard, Func<int> Count) Make()
    {
        var count = 0;
        var guard = new HostInputGuard();
        guard.EmergencyStop += () => Interlocked.Increment(ref count);
        return (guard, () =>
        {
            Thread.Sleep(50); // olay iş parçacığı havuzunda tetiklenir
            return Volatile.Read(ref count);
        });
    }

    [Fact]
    public void PhysicalCombination_Ends()
    {
        var (g, count) = Make();
        g.SimulateKey(Ctrl, false, false);
        g.SimulateKey(Alt, false, false);
        Assert.True(g.SimulateKey(K, false, false));
        Assert.Equal(1, count());
    }

    [Fact]
    public void InjectedCombination_FromSupporter_DoesNothing()
    {
        var (g, count) = Make();
        g.SimulateKey(Ctrl, false, true);
        g.SimulateKey(Alt, false, true);
        g.SimulateKey(K, false, true);
        Assert.Equal(0, count());
    }

    [Fact]
    public void MixedCombination_DoesNothing()
    {
        // Destekçi Ctrl+Alt'ı basılı tutarken destek alan K'ye basarsa tetiklenmez; tersi de.
        var (g, count) = Make();
        g.SimulateKey(RCtrl, false, true);
        g.SimulateKey(RAlt, false, true);
        Assert.False(g.SimulateKey(K, false, false));
        Assert.Equal(0, count());

        var (g2, count2) = Make();
        g2.SimulateKey(Ctrl, false, false);
        g2.SimulateKey(Alt, false, false);
        g2.SimulateKey(K, false, true);
        Assert.Equal(0, count2());
    }

    [Fact]
    public void ReleasedModifier_DoesNotTrigger()
    {
        var (g, count) = Make();
        g.SimulateKey(Ctrl, false, false);
        g.SimulateKey(Alt, false, false);
        g.SimulateKey(Alt, true, false);
        Assert.False(g.SimulateKey(K, false, false));
        Assert.Equal(0, count());
    }
}

public class OwnerPriorityTests
{
    [Fact]
    public void Arbiter_HoldsForTwoSeconds()
    {
        var arbiter = new LocalInputArbiter();
        Assert.False(arbiter.IsActive(10_000));
        arbiter.Note(10_000);
        Assert.True(arbiter.IsActive(10_000));
        Assert.True(arbiter.IsActive(11_999));
        Assert.False(arbiter.IsActive(12_000));
        arbiter.Note(11_500);
        Assert.True(arbiter.IsActive(13_000));
    }

    [Theory]
    [InlineData(500, 500)]
    [InlineData(10_000, 10_000)]
    [InlineData(99_000, LocalInputArbiter.MaxHoldMs)]
    [InlineData(-5, 0)]
    public void Arbiter_HoldIsAdjustableAndClamped(int requested, int expected)
    {
        var arbiter = new LocalInputArbiter { HoldMs = requested };
        Assert.Equal(expected, arbiter.HoldMs);
        arbiter.Note(10_000);
        if (expected > 0) Assert.True(arbiter.IsActive(10_000 + expected - 1));
        Assert.False(arbiter.IsActive(10_000 + expected));
    }

    [Fact]
    public void Arbiter_ZeroHold_NeverPausesSupporter_ButPanelStaysClickable()
    {
        var arbiter = new LocalInputArbiter { HoldMs = 0 };
        arbiter.Note(10_000);
        Assert.False(arbiter.IsActive(10_000));
        // Süre 0 olsa da cihaz sahibi panele tıklayabilmeli.
        Assert.True(arbiter.IsPanelInUse(10_000 + LocalInputArbiter.MinPanelHoldMs - 1));
        Assert.False(arbiter.IsPanelInUse(10_000 + LocalInputArbiter.MinPanelHoldMs));
    }

    [Fact]
    public void Arbiter_ReportsNextChange()
    {
        var arbiter = new LocalInputArbiter { HoldMs = 500 };
        Assert.Equal(-1, arbiter.NextChangeIn(10_000));
        arbiter.Note(10_000);
        Assert.Equal(400, arbiter.NextChangeIn(10_100));
        Assert.Equal(1500, arbiter.NextChangeIn(10_500));
        Assert.Equal(-1, arbiter.NextChangeIn(12_000));
    }

    [Fact]
    public void BlueArrow_Draws()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                var source = NetWorkers.Views.BlueCursors.Arrow;
                Assert.Equal(24, source.Width, 1);
                Assert.Equal(24, source.Height, 1);
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        Assert.Null(failure);
    }

    [Fact]
    public void Guard_ReportsLocalInputOnlyWhenStateCanChange()
    {
        var arbiter = new LocalInputArbiter();
        var guard = new HostInputGuard(arbiter);
        var reports = new List<(bool PanelWasIdle, bool Click)>();
        guard.LocalInput += (idle, click) => reports.Add((idle, click));
        guard.SimulateKey(0x41, false, injected: true);
        Assert.Empty(reports);
        guard.SimulateKey(0x41, false, injected: false);
        Assert.Equal([(true, false)], reports);
        // Etkinken her olayda uyandırmaz.
        guard.SimulateKey(0x41, true, injected: false);
        Assert.Single(reports);
    }

    [Fact]
    public void Guard_CountsOnlyPhysicalInput()
    {
        var arbiter = new LocalInputArbiter();
        var guard = new HostInputGuard(arbiter);
        guard.SimulateKey(0x41, false, injected: true);
        Assert.False(arbiter.IsActiveNow);
        guard.SimulateKey(0x41, false, injected: false);
        Assert.True(arbiter.IsActiveNow);
    }
}

public class SecureChannelTests
{
    private static async Task<(SecureChannel A, SecureChannel B)> PairAsync(Identity a, Identity b, string? expected = null)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port);
        var server = await listener.AcceptTcpClientAsync();
        listener.Stop();
        var ta = SecureChannel.EstablishAsync(client, a, "A", true, expected, CancellationToken.None);
        var tb = SecureChannel.EstablishAsync(server, b, "B", false, null, CancellationToken.None);
        await Task.WhenAll(ta, tb);
        return (ta.Result, tb.Result);
    }

    /// <summary>Sohbet mesajı hatta şifreli gider: iki uç arasındaki baytlarda metin ve paket türü görünmez, alıcı metni çözer.</summary>
    [Fact]
    public async Task ChatMessage_IsNotReadableOnTheWire()
    {
        const string secret = "Gizli sohbet mesajı: parola 12345";
        var target = new TcpListener(IPAddress.Loopback, 0);
        target.Start();
        var front = new TcpListener(IPAddress.Loopback, 0);
        front.Start();

        var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)front.LocalEndpoint).Port);
        using var relayIn = await front.AcceptTcpClientAsync();
        using var relayOut = new TcpClient();
        await relayOut.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)target.LocalEndpoint).Port);
        var server = await target.AcceptTcpClientAsync();
        front.Stop();
        target.Stop();

        var wire = new System.IO.MemoryStream();
        async Task Pump(TcpClient from, TcpClient to)
        {
            var buffer = new byte[4096];
            try
            {
                int read;
                while ((read = await from.GetStream().ReadAsync(buffer)) > 0)
                {
                    lock (wire) wire.Write(buffer, 0, read);
                    await to.GetStream().WriteAsync(buffer.AsMemory(0, read));
                }
            }
            catch (Exception ex) when (ex is System.IO.IOException or ObjectDisposedException)
            {
            }
        }
        _ = Pump(relayIn, relayOut);
        _ = Pump(relayOut, relayIn);

        var ta = SecureChannel.EstablishAsync(client, Identity.CreateNew(), "A", true, null, CancellationToken.None);
        var tb = SecureChannel.EstablishAsync(server, Identity.CreateNew(), "B", false, null, CancellationToken.None);
        await Task.WhenAll(ta, tb);
        using var a = ta.Result;
        using var b = tb.Result;
        lock (wire) wire.SetLength(0); // El sıkışma açık anahtarları taşır; yalnızca sonrası denetlenir.

        a.Send(NetWorkers.Session.Frame.Encode(new NetWorkers.Session.ChatPacket { Text = secret }));
        var received = b.Receive();
        var packet = Assert.IsType<NetWorkers.Session.ChatPacket>(NetWorkers.Session.Frame.Decode(received!.Value));
        Assert.Equal(secret, packet.Text);

        byte[] bytes;
        lock (wire) bytes = wire.ToArray();
        Assert.True(bytes.Length > 0);
        Assert.Equal(-1, bytes.AsSpan().IndexOf(System.Text.Encoding.UTF8.GetBytes("parola")));
        Assert.Equal(-1, bytes.AsSpan().IndexOf(System.Text.Encoding.UTF8.GetBytes("chat")));
    }

    [Fact]
    public async Task RoundTrip_AuthenticatesAndMatchesCode()
    {
        var a = Identity.CreateNew();
        var b = Identity.CreateNew();
        var (ca, cb) = await PairAsync(a, b, b.Id);
        Assert.Equal(b.Id, ca.PeerId);
        Assert.Equal(a.Id, cb.PeerId);
        Assert.Equal(ca.SessionCode, cb.SessionCode);

        foreach (var size in new[] { 1, 100, 70_000, 5_000_000 })
        {
            var data = new byte[size];
            Random.Shared.NextBytes(data);
            var send = Task.Run(() => ca.Send(data));
            var got = cb.Receive();
            await send;
            Assert.NotNull(got);
            Assert.True(got.Value.AsSpan().SequenceEqual(data));
        }
        ca.Dispose();
        Assert.Null(cb.Receive());
        cb.Dispose();
    }

    [Fact]
    public async Task WrongExpectedPeer_IsRejected()
    {
        var a = Identity.CreateNew();
        var b = Identity.CreateNew();
        var c = Identity.CreateNew();
        await Assert.ThrowsAnyAsync<Exception>(() => PairAsync(a, b, c.Id));
    }

    [Fact]
    public void Throughput_IsNotABottleneck()
    {
        // AES-GCM saniyede en az 1 GB şifrelemeli; yoksa gigabit ağda darboğaz olurdu.
        var key = new byte[32];
        using var aes = new System.Security.Cryptography.AesGcm(key, 16);
        var plain = new byte[1 << 20];
        var cipher = new byte[1 << 20];
        var tag = new byte[16];
        var nonce = new byte[12];
        var watch = System.Diagnostics.Stopwatch.StartNew();
        for (var i = 0; i < 1000; i++)
        {
            BitConverter.TryWriteBytes(nonce, i);
            aes.Encrypt(nonce, plain, cipher, tag);
        }
        var gbps = 1000.0 / 1024 / watch.Elapsed.TotalSeconds;
        Assert.True(gbps > 1, $"AES-GCM: {gbps:0.0} GB/s");
    }
}

public unsafe class ColorTests(ITestOutputHelper output)
{
    private static byte[] Gradient(int w, int h)
    {
        var data = new byte[w * h * 4];
        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w; x++)
            {
                var i = (y * w + x) * 4;
                data[i] = (byte)(x * 255 / w);
                data[i + 1] = (byte)(y * 255 / h);
                data[i + 2] = (byte)((x + y) * 255 / (w + h));
                data[i + 3] = 255;
            }
        }
        return data;
    }

    [Theory]
    [InlineData(640, 360)]
    [InlineData(1366, 768)]
    [InlineData(1920, 1080)]
    [InlineData(17 * 2, 16)]
    public void Nv12_RoundTrip_IsClose(int w, int h)
    {
        var src = Gradient(w, h);
        var nv12 = new byte[w * h * 3 / 2];
        var back = new byte[w * h * 4];
        fixed (byte* s = src, n = nv12, b = back)
        {
            ColorConvert.BgraToNv12(s, w * 4, w, h, n, n + w * h);
            ColorConvert.Nv12ToBgra(n, w, n + w * h, w, w, h, b, w * 4);
        }
        long sum = 0;
        var max = 0;
        for (var i = 0; i < src.Length; i++)
        {
            if (i % 4 == 3) continue;
            var d = Math.Abs(src[i] - back[i]);
            sum += d;
            max = Math.Max(max, d);
        }
        var mean = sum / (src.Length * 0.75);
        output.WriteLine($"{w}x{h}: ortalama fark {mean:0.00}, en fazla {max}");
        Assert.True(mean < 4, $"ortalama fark {mean}");
        for (var i = 3; i < back.Length; i += 4) Assert.Equal(255, back[i]);
    }

    [Fact]
    public void Halve_AveragesPixels()
    {
        const int w = 64, h = 32;
        var src = new byte[w * h * 4];
        src.AsSpan().Fill(200);
        var dst = new byte[w / 2 * (h / 2) * 4];
        fixed (byte* s = src, d = dst) ColorConvert.HalveBgra(s, w * 4, w / 2, h / 2, d, w / 2 * 4);
        Assert.All(dst, v => Assert.Equal(200, v));
    }

    [Fact]
    public void Convert_1080p_IsFastEnoughFor60Fps()
    {
        const int w = 1920, h = 1080;
        var src = Gradient(w, h);
        var nv12 = new byte[w * h * 3 / 2];
        var back = new byte[w * h * 4];
        var encode = System.Diagnostics.Stopwatch.StartNew();
        fixed (byte* s = src, n = nv12)
        {
            for (var i = 0; i < 60; i++) ColorConvert.BgraToNv12(s, w * 4, w, h, n, n + w * h);
        }
        encode.Stop();
        var decode = System.Diagnostics.Stopwatch.StartNew();
        fixed (byte* n = nv12, b = back)
        {
            for (var i = 0; i < 60; i++) ColorConvert.Nv12ToBgra(n, w, n + w * h, w, w, h, b, w * 4);
        }
        decode.Stop();
        output.WriteLine($"BGRA→NV12 {encode.Elapsed.TotalMilliseconds / 60:0.00} ms, NV12→BGRA {decode.Elapsed.TotalMilliseconds / 60:0.00} ms");
        // Sınır bilinçli olarak geniş: diğer sınamalar da işlemciyi kullanıyor olabilir.
        Assert.True(encode.Elapsed.TotalMilliseconds / 60 < 16);
        Assert.True(decode.Elapsed.TotalMilliseconds / 60 < 16);
    }
}

public unsafe class CodecTests(ITestOutputHelper output)
{
    private static byte[] MakeFrame(int w, int h, int t)
    {
        var data = new byte[w * h * 4];
        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w; x++)
            {
                var i = (y * w + x) * 4;
                // Metni andıran keskin çizgiler ve hareketli blok.
                var line = y % 24 < 2 && x % 200 < 170;
                var block = x > 100 + t * 8 && x < 300 + t * 8 && y > 100 && y < 300;
                byte v = (byte)(line ? 20 : block ? 60 : 235);
                data[i] = v;
                data[i + 1] = v;
                data[i + 2] = block ? (byte)200 : v;
                data[i + 3] = 255;
            }
        }
        return data;
    }

    private void RoundTrip(IVideoEncoder encoder, int w, int h)
    {
        output.WriteLine("Kodlayıcı: " + encoder.Name);
        using (encoder)
        using (var exchange = new FrameExchange())
        {
            using var decoder = H264Decoder.TryCreate();
            Assert.NotNull(decoder);
            var encoded = new List<byte[]>();
            var keys = 0;
            var encodeWatch = new System.Diagnostics.Stopwatch();
            var decodeWatch = new System.Diagnostics.Stopwatch();
            byte[]? last = null;
            for (var t = 0; t < 30; t++)
            {
                last = MakeFrame(w, h, t);
                fixed (byte* p = last)
                {
                    var frame = t;
                    encodeWatch.Start();
                    encoder.Encode((IntPtr)p, w * 4, t * 166_666L, (data, key) =>
                    {
                        encoded.Add(data.ToArray());
                        if (key) keys++;
                    });
                    encodeWatch.Stop();
                }
            }
            for (var t = 30; t < 45 && encoded.Count < 30; t++)
            {
                encoder.EncodeRepeat(t * 166_666L, (data, key) => encoded.Add(data.ToArray()));
                Thread.Sleep(10);
            }

            Assert.True(encoded.Count > 0, "Kodlayıcı çıktı vermedi");
            Assert.True(keys >= 1, "İlk kare anahtar kare olmalı");

            decodeWatch.Start();
            foreach (var packet in encoded) decoder!.Decode(packet, w, h, exchange);
            decodeWatch.Stop();

            var decoded = new byte[w * h * 4];
            var got = exchange.TryRead((bgra, width, height) =>
            {
                Assert.Equal(w, width);
                Assert.Equal(h, height);
                Marshal.Copy(bgra, decoded, 0, decoded.Length);
            });
            Assert.True(got, "Çözücü kare üretmedi");

            var total = encoded.Sum(e => e.Length);
            // İlk kareyle kıyasla: içerik gerçekten geri gelmiş mi (siyah/bozuk değil).
            var nonBlack = 0;
            for (var i = 0; i < decoded.Length; i += 4) if (decoded[i] > 100) nonBlack++;
            output.WriteLine($"{encoded.Count} paket, {total / 1024} KB, kare başına kodlama {encodeWatch.Elapsed.TotalMilliseconds / 30:0.0} ms, çözme {decodeWatch.Elapsed.TotalMilliseconds / Math.Max(1, encoded.Count):0.0} ms");
            Assert.True(nonBlack > w * h / 2, "Çözülen görüntü bozuk");

            // Netlik: arka plan beyaza yakın, çizgi koyu kalmalı.
            var background = decoded[(50 * w + 10) * 4];
            var line = decoded[(24 * w + 10) * 4];
            output.WriteLine($"Arka plan {background}, çizgi {line}");
            Assert.InRange(background, 200, 255);
            Assert.InRange(line, 0, 90);
        }
    }

    [Fact]
    public void Software_RoundTrip()
    {
        var encoder = H264Encoder.TryCreateSoftware(1280, 720, 30, 8_000_000);
        Assert.NotNull(encoder);
        RoundTrip(encoder!, 1280, 720);
    }

    [Fact]
    public void Hardware_RoundTrip()
    {
        var encoder = H264Encoder.TryCreateHardware(1920, 1080, 60, 20_000_000);
        if (encoder == null)
        {
            output.WriteLine("Donanım kodlayıcı yok.");
            return;
        }
        RoundTrip(encoder, 1920, 1080);
    }

    [Fact]
    public void Odd_Resolution_1366x768()
    {
        var encoder = H264Encoder.TryCreateHardware(1366, 768, 60, 20_000_000) ?? H264Encoder.TryCreateSoftware(1366, 768, 30, 8_000_000);
        Assert.NotNull(encoder);
        RoundTrip(encoder!, 1366, 768);
    }

    [Fact]
    public void Jpeg_RoundTrip()
    {
        const int w = 640, h = 360;
        using var encoder = new JpegEncoder(w, h, 80);
        using var exchange = new FrameExchange();
        var frame = MakeFrame(w, h, 0);
        byte[]? packet = null;
        fixed (byte* p = frame) encoder.Encode((IntPtr)p, w * 4, 0, (data, _) => packet = data.ToArray());
        Assert.NotNull(packet);
        JpegDecoder.Decode(packet, w, h, exchange);
        Assert.True(exchange.TryRead((_, width, height) =>
        {
            Assert.Equal(w, width);
            Assert.Equal(h, height);
        }));
    }
}
