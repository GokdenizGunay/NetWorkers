using System.IO;
using System.Net;
using NetWorkers.Core;
using NetWorkers.Net;
using NetWorkers.Session;
using Xunit;
using Xunit.Abstractions;

namespace NetWorkers.Pardus.Interop;

/// <summary>
/// Gerçek bir Pardus/ETAP makinesinde çalışan uygulamaya karşı (yalnızca NW_LIVE=1 iken): Windows destekçi kodu ağdaki tahtayı
/// bulur, kontrol ister (tahtada "Kabul et"e basılmalı), görüntüyü çözer ve tuş/fare olayları gönderir.
/// </summary>
public sealed class LiveEtapTests(ITestOutputHelper output)
{
    [Fact]
    public async Task Live_ControlEtap_SendsKeysAndDecodesScreen()
    {
        if (Environment.GetEnvironmentVariable("NW_LIVE") != "1") return;
        var identity = Identity.CreateNew();
        var folder = Path.Combine(Path.GetTempPath(), "nw-live");
        Directory.CreateDirectory(folder);
        using var sessions = new SessionManager(identity, () => "Canli Test", () => SupportRole.Both, () => VideoQuality.Balanced, null, folder, installGuard: false);
        sessions.Start();
        using var discovery = new DiscoveryService(identity, () => sessions.Port, () => new LocalPresence("Canli Test", SupportRole.Both, false));
        DiscoveredPeer? etap = null;
        discovery.PeerSeen += p =>
        {
            if (p.Name == (Environment.GetEnvironmentVariable("NW_LIVE_NAME") ?? "Akilli Tahta")) etap = p;
        };
        discovery.StartListening();
        discovery.BeginAnnouncing();
        var deadline = Environment.TickCount64 + 15_000;
        while (etap == null && Environment.TickCount64 < deadline) await Task.Delay(100);
        Assert.NotNull(etap);
        output.WriteLine($"Bulundu: {etap!.Name} {etap.DeviceCode} @ {etap.Address}:{etap.Port}");

        var outcome = await sessions.RequestAsync(etap.Id, etap.Address, etap.Port, SessionKind.RequestControl, CancellationToken.None);
        Assert.Equal(RequestStatus.Accepted, outcome.Status);
        var viewer = Assert.IsType<ViewerSession>(sessions.Active);
        string? encoder = null;
        viewer.CaptureStateChanged += (_, e) => encoder = e ?? encoder;
        var cursorShapes = 0;
        var cursorMoves = 0;
        viewer.CursorChanged += _ => cursorShapes++;
        viewer.CursorMoved += (_, _, _) => cursorMoves++;
        deadline = Environment.TickCount64 + 15_000;
        while (viewer.FramesDecoded < 2 && Environment.TickCount64 < deadline) await Task.Delay(100);
        output.WriteLine($"Kare: {viewer.FramesDecoded}, kodlayıcı: {encoder}, imleç şekli: {cursorShapes}, konum: {cursorMoves}");
        Assert.True(viewer.FramesDecoded >= 2);

        // xev penceresine (tahtada 380,250'de açık) odaklan, tuş gönder.
        viewer.SendMouseMove(600, 380);
        viewer.SendMouseButton(0, true, 600, 380);
        viewer.SendMouseButton(0, false, 600, 380);
        await Task.Delay(500);
        void Key(int scan, bool ext, int vk)
        {
            viewer.SendKey(scan, ext, vk, false);
            viewer.SendKey(scan, ext, vk, true);
        }
        Key(0x1E, false, 0x41); // A tuşu → a
        Key(0x17, false, 0x49); // I tuşu → Türkçe Q'da ı
        Key(0x28, false, 0xDE); // ' konumu → Türkçe Q'da i
        viewer.SendKey(0x2A, false, 0xA0, false); // Sol Shift
        Key(0x1E, false, 0x41); // A
        viewer.SendKey(0x2A, false, 0xA0, true);
        Key(0x48, true, 0x26); // Yukarı ok (E0)
        Key(0x38, true, 0xA5); // AltGr
        await Task.Delay(800);
        viewer.SendChat("Canli test mesaji");
        await Task.Delay(500);
        viewer.End("Canli test bitti");
        await Task.Delay(500);
    }
}
