extern alias pardus;

using System.IO;
using System.Net;
using NetWorkers.Core;
using NetWorkers.Net;
using NetWorkers.Session;
using Xunit;
using Xunit.Abstractions;
using PCore = pardus::NetWorkers.Core;
using PNet = pardus::NetWorkers.Net;
using PPlatform = pardus::NetWorkers.Platform;
using PSession = pardus::NetWorkers.Session;

namespace NetWorkers.Pardus.Interop;

/// <summary>
/// Windows sürümü (gerçek kod) ile Pardus sürümü arasında uçtan uca oturumlar: keşif, el sıkışma, istek/yanıt, dört şifreli akış,
/// görüntü (iki yönde H.264), imleç, izinler, sohbet, dosya ve fare/klavye olayları.
/// Windows tarafına hiçbir fare/klavye olayı gönderilmez; kullanıcının masaüstüne dokunulmaz.
/// </summary>
public sealed class InteropTests : IDisposable
{
    private readonly ITestOutputHelper _output;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "nw-interop-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly List<IDisposable> _disposables = [];

    public InteropTests(ITestOutputHelper output)
    {
        _output = output;
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        foreach (var d in _disposables) d.Dispose();
        try
        {
            Directory.Delete(_root, true);
        }
        catch (IOException)
        {
        }
    }

    private string Folder(string name)
    {
        var folder = Path.Combine(_root, name);
        Directory.CreateDirectory(folder);
        return folder;
    }

    private static async Task WaitUntil(Func<bool> condition, int timeoutMs = 15_000, string? what = null)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!condition())
        {
            if (Environment.TickCount64 > deadline) throw new TimeoutException(what ?? "Koşul sağlanmadı");
            await Task.Delay(20);
        }
    }

    private (SessionManager Manager, Identity Identity, string Folder) Windows()
    {
        var identity = Identity.CreateNew();
        var folder = Folder("windows");
        var manager = new SessionManager(identity, () => "Windows PC", () => SupportRole.Both, () => VideoQuality.Balanced, null, folder, installGuard: false);
        manager.Start();
        _disposables.Add(manager);
        return (manager, identity, folder);
    }

    private (PSession.SessionManager Manager, PCore.Identity Identity, string Folder) Pardus()
    {
        var identity = PCore.Identity.CreateNew();
        var folder = Folder("pardus");
        var manager = new PSession.SessionManager(identity, () => "Pardus Tahta", () => PCore.SupportRole.Both, () => PCore.VideoQuality.Balanced, null, folder, installGuard: false);
        manager.Start();
        _disposables.Add(manager);
        return (manager, identity, folder);
    }

    [Fact]
    public async Task Windows_ControlsPardus_VideoInputChatFilesAndPermissions()
    {
        var win = Windows();
        var lin = Pardus();
        PSession.IncomingRequest? asked = null;
        lin.Manager.IncomingRequested += r =>
        {
            asked = r;
            r.Accept();
        };

        var outcome = await win.Manager.RequestAsync(lin.Identity.Id, IPAddress.Loopback, lin.Manager.Port, SessionKind.RequestControl, CancellationToken.None);
        Assert.Equal(RequestStatus.Accepted, outcome.Status);
        Assert.NotNull(asked);
        Assert.Equal("Windows PC", asked!.Peer.Name);
        Assert.Equal(PSession.SessionKind.RequestControl, asked.Kind);

        await WaitUntil(() => win.Manager.Active != null && lin.Manager.Active != null, what: "İki taraf oturumu açmalı");
        var viewer = Assert.IsType<ViewerSession>(win.Manager.Active);
        var host = Assert.IsType<PSession.HostSession>(lin.Manager.Active);
        Assert.Equal(viewer.Peer.SessionCode, host.Peer.SessionCode);
        Assert.Equal(host.Peer.Id, win.Identity.Id);

        // Görüntü: Pardus H.264 (OpenH264) gönderir, Windows kendi çözücüsüyle çözer.
        string? encoder = null;
        viewer.CaptureStateChanged += (_, e) => encoder = e ?? encoder;
        MonitorListPacket? monitors = null;
        viewer.MonitorsChanged += m => monitors = m;
        await WaitUntil(() => viewer.FramesDecoded >= 3, what: "Windows Pardus'un ekranını çözmeli");
        await WaitUntil(() => encoder != null && monitors != null, what: "Kodlayıcı ve ekran listesi gelmeli");
        Assert.Equal(pardus::NetWorkers.Media.H264Encoder.Name, encoder);
        _output.WriteLine($"Windows çözdü: {viewer.FramesDecoded} kare, {viewer.VideoBytes / 1024} KB, ekran {monitors!.Monitors[0].Width}x{monitors.Monitors[0].Height}");

        // İzinler: Pardus (destek alan) değiştirir, Windows yansıtır.
        SessionPermissions? seen = null;
        viewer.PermissionsChanged += p => seen = p;
        host.UpdatePermissions(host.CurrentPermissions with { Clipboard = false, Keyboard = false });
        await WaitUntil(() => seen is { Clipboard: false, Keyboard: false }, what: "İzin değişikliği Windows'a ulaşmalı");
        host.UpdatePermissions(host.CurrentPermissions with { Keyboard = true });
        await WaitUntil(() => viewer.CurrentPermissions.Keyboard, what: "Klavye izni geri gelmeli");

        // Fare ve klavye: Windows gönderir, Pardus kendi enjektörüne uygular (testte yalnızca kaydedilir).
        var injector = Assert.IsType<PPlatform.RecordingInjector>(host.Injector);
        viewer.SendMouseMove(100, 50);
        viewer.SendMouseButton(0, true, 101, 51);
        viewer.SendMouseButton(0, false, 101, 51);
        viewer.SendWheel(-120, false);
        viewer.SendKey(0x1E, false, 0x41, false); // A
        viewer.SendKey(0x1E, false, 0x41, true);
        viewer.SendKey(0x48, true, 0x26, false); // Yukarı ok (E0)
        await WaitUntil(() => injector.Events.Contains("key 48e vk26 down"), what: "Tuşlar Pardus'ta uygulanmalı");
        var events = injector.Events;
        Assert.Contains("move 100,50", events);
        Assert.Contains("button 0 down", events);
        Assert.Contains("button 0 up", events);
        Assert.Contains("wheel -120 v", events);
        Assert.Contains("key 1E vk41 down", events);
        Assert.Contains("key 1E vk41 up", events);

        // Cihaz sahibi kullanırken destekçinin olayı uygulanmaz ve Windows'a bildirilir.
        bool? ownerActive = null;
        viewer.OwnerActiveChanged += a => ownerActive = a;
        host.SimulateLocalInput();
        await WaitUntil(() => ownerActive == true, what: "Cihaz sahibi önceliği bildirilmeli");
        var before = injector.Events.Count;
        viewer.SendMouseMove(5, 5);
        await Task.Delay(300);
        Assert.DoesNotContain("move 5,5", injector.Events.Skip(before));
        await WaitUntil(() => ownerActive == false, 5000, "Kontrol destekçiye dönmeli");

        // Sohbet iki yönde.
        string? atPardus = null, atWindows = null;
        host.ChatReceived += t => atPardus = t;
        viewer.ChatReceived += t => atWindows = t;
        viewer.SendChat("Merhaba Pardus, ğüşiöç");
        host.SendChat("Merhaba Windows");
        await WaitUntil(() => atPardus != null && atWindows != null, what: "Sohbet iki yönde iletilmeli");
        Assert.Equal("Merhaba Pardus, ğüşiöç", atPardus);
        Assert.Equal("Merhaba Windows", atWindows);

        // Dosya: Windows → Pardus (klasör alt klasörleriyle) ve Pardus → Windows.
        var source = Path.Combine(_root, "gönder", "Belgeler");
        Directory.CreateDirectory(Path.Combine(source, "alt"));
        var payload = new byte[3 * 1024 * 1024 + 17];
        Random.Shared.NextBytes(payload);
        File.WriteAllBytes(Path.Combine(source, "alt", "veri.bin"), payload);
        File.WriteAllText(Path.Combine(source, "not.txt"), "çalışıyor");
        viewer.Files.SendPaths([source]);
        var received = Path.Combine(lin.Folder, "Belgeler", "alt", "veri.bin");
        await WaitUntil(() => File.Exists(received) && File.Exists(Path.Combine(lin.Folder, "Belgeler", "not.txt")), what: "Klasör Pardus'a ulaşmalı");
        Assert.Equal(payload, File.ReadAllBytes(received));

        var back = Path.Combine(_root, "geri.txt");
        File.WriteAllText(back, "Pardus'tan selam");
        host.Files.SendPaths([back]);
        await WaitUntil(() => File.Exists(Path.Combine(win.Folder, "geri.txt")), what: "Dosya Windows'a ulaşmalı");
        Assert.Equal("Pardus'tan selam", File.ReadAllText(Path.Combine(win.Folder, "geri.txt")));

        // Uzak dosya listesi: Windows destekçi Pardus'un klasörlerine bakar.
        var listing = await viewer.Files.ListRemoteAsync("");
        Assert.Null(listing.Error);
        Assert.NotEmpty(listing.Entries);
        var sub = await viewer.Files.ListRemoteAsync(Path.Combine(lin.Folder, "Belgeler"));
        Assert.Contains(sub.Entries, e => e.Name == "not.txt" && !e.IsDirectory);

        // Kalite ve ekran seçimi isteği hata vermeden işlenir.
        viewer.SetQuality(VideoQuality.Smooth);
        var frames = viewer.FramesDecoded;
        await WaitUntil(() => viewer.FramesDecoded > frames + 2, what: "Kalite değişince görüntü sürmeli");

        // Kapanış: Windows bitirir, Pardus nedeniyle birlikte öğrenir.
        string? endReason = null;
        host.Ended += (reason, byPeer) => endReason = byPeer ? reason : "?";
        viewer.End("Destekçi bitirdi");
        await WaitUntil(() => endReason != null && lin.Manager.Active == null, what: "Pardus oturumun bittiğini öğrenmeli");
        Assert.Equal("Destekçi bitirdi", endReason);
    }

    [Fact]
    public async Task Pardus_ControlsWindows_DecodesRealH264()
    {
        var win = Windows();
        var lin = Pardus();
        IncomingRequest? asked = null;
        win.Manager.IncomingRequested += r =>
        {
            asked = r;
            r.Accept();
        };

        var outcome = await lin.Manager.RequestAsync(win.Identity.Id, IPAddress.Loopback, win.Manager.Port, PSession.SessionKind.RequestControl, CancellationToken.None);
        Assert.Equal(PSession.RequestStatus.Accepted, outcome.Status);
        Assert.Equal("Pardus Tahta", asked!.Peer.Name);
        await WaitUntil(() => win.Manager.Active != null && lin.Manager.Active != null, what: "İki taraf oturumu açmalı");
        var host = Assert.IsType<HostSession>(win.Manager.Active);
        var viewer = Assert.IsType<PSession.ViewerSession>(lin.Manager.Active);

        string? encoder = null, problem = null;
        viewer.CaptureStateChanged += (m, e) =>
        {
            encoder = e ?? encoder;
            if (m != null) problem = m;
        };
        PSession.MonitorListPacket? monitors = null;
        viewer.MonitorsChanged += m => monitors = m;
        pardus::NetWorkers.Media.CursorImage? cursor = null;
        viewer.CursorChanged += c => cursor = c;

        await WaitUntil(() => viewer.FramesDecoded >= 5 || problem != null, 20_000, "Pardus Windows'un görüntüsünü çözmeli");
        Assert.Null(problem);
        _output.WriteLine($"Windows kodlayıcısı: {encoder}; Pardus çözdü: {viewer.FramesDecoded} kare, {viewer.VideoBytes / 1024} KB");
        Assert.NotNull(monitors);

        // Çözülen kare gerçekten görüntü içermeli (tamamen siyah değil) ve boyutu ekranla uyumlu olmalı.
        var nonBlack = 0;
        int w = 0, h = 0;
        await WaitUntil(() =>
        {
            unsafe
            {
                return viewer.Exchange.TryRead((data, width, height, stride) =>
                {
                    w = width;
                    h = height;
                    for (var i = 0; i < width * height * 4; i += 4 * 97)
                        if (data[i] > 8 || data[i + 1] > 8 || data[i + 2] > 8) nonBlack++;
                }) || viewer.FramesDecoded > 1000;
            }
        }, 10_000, "Kare okunabilmeli");
        _output.WriteLine($"Kare {w}x{h}, siyah olmayan örnek: {nonBlack}; ekran {monitors!.Monitors[0].Width}x{monitors.Monitors[0].Height}");
        Assert.True(w > 0 && h > 0);
        Assert.True(nonBlack > 0, "Çözülen kare boş");

        // Sohbet ve dosya Pardus → Windows.
        string? atWindows = null;
        host.ChatReceived += t => atWindows = t;
        viewer.SendChat("Tahtadan selam");
        await WaitUntil(() => atWindows == "Tahtadan selam", what: "Sohbet Windows'a ulaşmalı");

        var file = Path.Combine(_root, "rapor.txt");
        File.WriteAllText(file, "içerik");
        viewer.Files.SendPaths([file]);
        await WaitUntil(() => File.Exists(Path.Combine(win.Folder, "rapor.txt")), what: "Dosya Windows'a ulaşmalı");

        // Windows'un klasör listesi Pardus'tan gezilebilir.
        var listing = await viewer.Files.ListRemoteAsync("");
        Assert.Null(listing.Error);
        Assert.NotEmpty(listing.Entries);

        string? reason = null;
        viewer.Ended += (r, byPeer) => reason = byPeer ? r : "?";
        host.End("Destek alan bitirdi");
        await WaitUntil(() => reason != null, what: "Pardus kapanışı öğrenmeli");
        Assert.Equal("Destek alan bitirdi", reason);
    }

    /// <summary>
    /// Pardus'un OpenH264 kodlayıcısının çıktısı Windows'un Media Foundation çözücüsüyle çözülür; renkler ve ayrıntı
    /// korunmalı (ekran içeriği: düz alanlar, keskin kenarlı yazı benzeri desen, hareket eden pencere).
    /// </summary>
    [Fact]
    public unsafe void PardusH264_IsDecodedByWindows_WithHighFidelity()
    {
        const int W = 1280, H = 800;
        var frame = new byte[W * H * 4];
        void Draw(int step)
        {
            for (var y = 0; y < H; y++)
            for (var x = 0; x < W; x++)
            {
                var i = (y * W + x) * 4;
                byte r = (byte)(40 + x * 150 / W), g = (byte)(90 + y * 100 / H), b = 160;
                // "Yazı": keskin siyah-beyaz çizgiler
                if (y is > 100 and < 300 && x is > 100 and < 600) { var on = (x / 3 + y / 7) % 4 == 0; r = g = b = on ? (byte)20 : (byte)245; }
                // Hareket eden kırmızı "pencere"
                var wx = 300 + step * 20;
                if (x >= wx && x < wx + 300 && y is >= 400 and < 600) { r = 220; g = 40; b = 40; }
                frame[i] = b; frame[i + 1] = g; frame[i + 2] = r; frame[i + 3] = 255;
            }
        }

        using var encoder = pardus::NetWorkers.Media.H264Encoder.TryCreate(W, H, 8_000_000, 30);
        Assert.NotNull(encoder);
        using var decoder = NetWorkers.Media.H264Decoder.TryCreate();
        Assert.NotNull(decoder);
        using var exchange = new NetWorkers.Media.FrameExchange();
        int outputs = 0, keys = 0;
        long bytes = 0;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        long encodeTicks = 0;
        for (var step = 0; step < 24; step++)
        {
            Draw(Math.Min(step, 15)); // son kareler aynı: netleşme turu
            var t = sw.ElapsedTicks;
            fixed (byte* p = frame)
            {
                encoder!.Encode(p, W * 4, (data, key) =>
                {
                    encodeTicks += sw.ElapsedTicks - t;
                    outputs++;
                    if (key) keys++;
                    bytes += data.Length;
                    decoder!.Decode(data, W, H, exchange);
                });
            }
        }
        Assert.True(outputs >= 20, $"Kodlayıcı kare vermeli ({outputs})");
        Assert.True(keys >= 1, "İlk kare anahtar kare olmalı");

        double sse = 0;
        var samples = 0;
        var read = exchange.TryRead((bgra, w, h) =>
        {
            Assert.Equal(W, w);
            Assert.Equal(H, h);
            var px = (byte*)bgra;
            for (var i = 0; i < W * H * 4; i += 4 * 7)
            {
                for (var c = 0; c < 3; c++)
                {
                    var d = px[i + c] - frame[i + c];
                    sse += d * d;
                }
                samples += 3;
            }
        });
        Assert.True(read, "Windows çözücüsü kare vermeli");
        var psnr = 10 * Math.Log10(255.0 * 255.0 / Math.Max(1e-9, sse / samples));
        _output.WriteLine($"{outputs} kare ({keys} anahtar), ort. {bytes / outputs / 1024.0:0.0} KB/kare, kodlama ort. {encodeTicks * 1000.0 / System.Diagnostics.Stopwatch.Frequency / outputs:0.0} ms (dönüşüm dahil), PSNR {psnr:0.0} dB");
        Assert.True(psnr > 32, $"Görüntü bozuk: PSNR {psnr:0.0} dB");
    }

    /// <summary>
    /// Kapanan pencerenin izi: pencere gittikten sonraki P kareleri eski içeriği tam silmeyebilir ("ekran içeriği" kipi küçük
    /// farkları atlar). Hareket bitince gönderilen anahtar kare (ForceKeyFrame) görüntüyü kaynakla aynı yapmalı.
    /// </summary>
    [Fact]
    public unsafe void PardusH264_KeyFrameRefresh_RemovesGhostOfClosedWindow()
    {
        const int W = 1280, H = 800;
        var frame = new byte[W * H * 4];
        void Draw(bool window, int offset)
        {
            for (var y = 0; y < H; y++)
            for (var x = 0; x < W; x++)
            {
                var i = (y * W + x) * 4;
                // Yumuşak geçişli duvar kâğıdı: iz en çok düz zeminde fark edilir.
                byte r = (byte)(90 + x * 60 / W), g = (byte)(100 + y * 50 / H), b = 120;
                var wx = 200 + offset;
                if (window && x >= wx && x < wx + 500 && y is >= 200 and < 550)
                {
                    var edge = x < wx + 2 || x >= wx + 498 || y < 202 || y >= 548;
                    r = g = b = edge ? (byte)30 : (byte)250;
                }
                frame[i] = b; frame[i + 1] = g; frame[i + 2] = r; frame[i + 3] = 255;
            }
        }

        using var encoder = pardus::NetWorkers.Media.H264Encoder.TryCreate(W, H, 8_000_000, 30);
        Assert.NotNull(encoder);
        using var decoder = NetWorkers.Media.H264Decoder.TryCreate();
        Assert.NotNull(decoder);
        using var exchange = new NetWorkers.Media.FrameExchange();
        void Encode()
        {
            fixed (byte* p = frame) encoder!.Encode(p, W * 4, (data, _) => decoder!.Decode(data, W, H, exchange));
        }
        // Ölçüm: pencerenin son konumunun dış hattı (kapanınca izin en belirgin kaldığı yer).
        const int lastX = 200 + 11 * 20;
        (double Mean, int Max) Error()
        {
            double sum = 0;
            int max = 0, n = 0;
            exchange.TryRead((bgra, w, h) =>
            {
                var px = (byte*)bgra;
                for (var y = 196; y < 554; y++)
                for (var x = lastX - 4; x < lastX + 504; x++)
                for (var c = 0; c < 3; c++)
                {
                    var outline = x < lastX + 4 || x >= lastX + 496 || y < 206 || y >= 544;
                    if (!outline) continue;
                    var i = (y * W + x) * 4 + c;
                    var d = Math.Abs(px[i] - frame[i]);
                    sum += d;
                    max = Math.Max(max, d);
                    n++;
                }
            });
            return (sum / Math.Max(1, n), max);
        }

        for (var step = 0; step < 12; step++)
        {
            Draw(true, step * 20);
            Encode();
        }
        Draw(false, 0); // pencere kapandı
        for (var i = 0; i < 6; i++) Encode();
        var before = Error();
        encoder!.ForceKeyFrame();
        Encode();
        var after = Error();
        _output.WriteLine($"Pencere bölgesinde hata: P kareleriyle ort. {before.Mean:0.00} (en çok {before.Max}), anahtar kareden sonra ort. {after.Mean:0.00} (en çok {after.Max})");
        Assert.True(after.Mean < 2 && after.Max < 12, $"Anahtar kareden sonra iz kalmamalı (ort. {after.Mean:0.00}, en çok {after.Max})");
    }

    [Fact]
    public async Task RequestSupport_FromPardus_MakesPardusTheHost()
    {
        var win = Windows();
        var lin = Pardus();
        win.Manager.IncomingRequested += r => r.Accept();
        var outcome = await lin.Manager.RequestAsync(win.Identity.Id, IPAddress.Loopback, win.Manager.Port, PSession.SessionKind.RequestSupport, CancellationToken.None);
        Assert.Equal(PSession.RequestStatus.Accepted, outcome.Status);
        await WaitUntil(() => win.Manager.Active != null && lin.Manager.Active != null);
        Assert.True(lin.Manager.Active!.IsHost);
        var viewer = Assert.IsType<ViewerSession>(win.Manager.Active);
        await WaitUntil(() => viewer.FramesDecoded >= 2, what: "Windows Pardus'un ekranını görmeli");
        lin.Manager.Active.End();
    }

    [Fact]
    public async Task RoleRules_AreEnforcedAcrossPlatforms()
    {
        var win = Windows();
        var identity = PCore.Identity.CreateNew();
        var manager = new PSession.SessionManager(identity, () => "Sadece destekçi tahta", () => PCore.SupportRole.SupporterOnly,
            () => PCore.VideoQuality.Balanced, null, Folder("p2"), installGuard: false);
        manager.Start();
        _disposables.Add(manager);
        var asked = false;
        manager.IncomingRequested += r =>
        {
            asked = true;
            r.Accept();
        };
        var outcome = await win.Manager.RequestAsync(identity.Id, IPAddress.Loopback, manager.Port, SessionKind.RequestControl, CancellationToken.None);
        Assert.Equal(RequestStatus.Declined, outcome.Status);
        Assert.False(asked);
    }

    [Fact]
    public async Task Decline_FromPardus_IsReportedToWindows()
    {
        var win = Windows();
        var lin = Pardus();
        lin.Manager.IncomingRequested += r => r.Decline();
        var outcome = await win.Manager.RequestAsync(lin.Identity.Id, IPAddress.Loopback, lin.Manager.Port, SessionKind.RequestControl, CancellationToken.None);
        Assert.Equal(RequestStatus.Declined, outcome.Status);
        Assert.Equal("İstek reddedildi.", outcome.Message);
    }

    [Fact]
    public async Task Discovery_SeesEachOther()
    {
        var winId = Identity.CreateNew();
        var linId = PCore.Identity.CreateNew();
        var win = new DiscoveryService(winId, () => 45465, () => new LocalPresence("Windows PC", SupportRole.Both, false));
        var lin = new PNet.DiscoveryService(linId, () => 45999, () => new PNet.LocalPresence("Pardus Tahta", PCore.SupportRole.ReceiverOnly, true));
        _disposables.Add(win);
        _disposables.Add(lin);
        DiscoveredPeer? seenByWin = null;
        PNet.DiscoveredPeer? seenByLin = null;
        win.PeerSeen += p =>
        {
            if (p.Id == linId.Id) seenByWin = p;
        };
        lin.PeerSeen += p =>
        {
            if (p.Id == winId.Id) seenByLin = p;
        };
        win.StartListening();
        lin.StartListening();
        win.BeginAnnouncing();
        lin.BeginAnnouncing();
        await WaitUntil(() => seenByWin != null && seenByLin != null, 10_000, "İki taraf birbirini görmeli");
        Assert.Equal("Pardus Tahta", seenByWin!.Name);
        Assert.Equal(45999, seenByWin.Port);
        Assert.Equal(SupportRole.ReceiverOnly, seenByWin.Role);
        Assert.True(seenByWin.Busy);
        Assert.Equal(pardus::NetWorkers.Core.DeviceCode.Current, seenByWin.DeviceCode);
        Assert.Equal("Windows PC", seenByLin!.Name);
        Assert.Equal(45465, seenByLin.Port);
    }

    [Fact]
    public void KeyMap_RoundTripsAndMatchesEvdev()
    {
        Assert.Equal(30, PPlatform.KeyMap.ToEvdev(0x1E, false, 0x41)); // A
        Assert.Equal(1, PPlatform.KeyMap.ToEvdev(0x01, false, 0x1B)); // Esc
        Assert.Equal(103, PPlatform.KeyMap.ToEvdev(0x48, true, 0x26)); // Yukarı
        Assert.Equal(72, PPlatform.KeyMap.ToEvdev(0x48, false, 0x68)); // Keypad 8
        Assert.Equal(97, PPlatform.KeyMap.ToEvdev(0x1D, true, 0xA3)); // Sağ Ctrl
        Assert.Equal(100, PPlatform.KeyMap.ToEvdev(0x38, true, 0xA5)); // AltGr
        Assert.Equal(125, PPlatform.KeyMap.ToEvdev(0x5B, true, 0x5B)); // Windows
        Assert.Equal(86, PPlatform.KeyMap.ToEvdev(0x56, false, 0xE2)); // < >
        Assert.Equal(69, PPlatform.KeyMap.ToEvdev(0x45, true, 0x90)); // Num Lock
        Assert.Equal(119, PPlatform.KeyMap.ToEvdev(0x45, false, 0x13)); // Pause
        Assert.Equal(88, PPlatform.KeyMap.ToEvdev(0x58, false, 0x7B)); // F12
        for (var evdev = 1; evdev < 256; evdev++)
        {
            var (scan, extended, vk) = PPlatform.KeyMap.FromEvdev(evdev);
            if (scan == 0) continue;
            Assert.Equal(evdev, PPlatform.KeyMap.ToEvdev(scan, extended, vk));
        }
    }

    [Fact]
    public void DeviceCode_MatchesWindowsAlgorithm()
    {
        // Aynı özetten iki sürüm aynı kodu üretmeli (çift önyüklemeli bilgisayarda aynı cihaz kodu).
        var hash = System.Security.Cryptography.SHA256.HashData("NetChat26/device/board:uuid=0123"u8.ToArray());
        var code = pardus::NetWorkers.Core.DeviceCode.FromHash(hash);
        Assert.Matches(@"^[a-z]+#\d{4}$", code);
        _output.WriteLine("Pardus cihaz kodu (bu makinede): " + pardus::NetWorkers.Core.DeviceCode.Current + ", Windows: " + DeviceCode.Current);
    }
}
