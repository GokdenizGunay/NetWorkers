using System.IO;
using System.Net;
using NetWorkers.Core;
using NetWorkers.Media;
using NetWorkers.Services;
using NetWorkers.Session;
using Xunit;
using Xunit.Abstractions;

namespace NetWorkers.Tests;

/// <summary>
/// Gerçek TCP, gerçek şifreleme, gerçek ekran yakalama ve kodlama ile iki taraflı oturum. Klavye/fare olayı gönderilmez; test
/// sırasında kullanıcının masaüstüne dokunulmaz.
/// </summary>
public sealed class SessionTests : IDisposable
{
    private readonly ITestOutputHelper _output;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "nw-tests-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly List<SessionManager> _managers = [];

    public SessionTests(ITestOutputHelper output)
    {
        _output = output;
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        foreach (var m in _managers) m.Dispose();
        try
        {
            Directory.Delete(_root, true);
        }
        catch (IOException)
        {
        }
    }

    private (SessionManager Manager, Identity Identity, string Folder) MakeSide(string name, SupportRole role = SupportRole.Both)
    {
        var identity = Identity.CreateNew();
        var folder = Path.Combine(_root, name);
        Directory.CreateDirectory(folder);
        var manager = new SessionManager(identity, () => name, () => role, () => VideoQuality.Balanced, null, folder, installGuard: false);
        manager.Start();
        _managers.Add(manager);
        return (manager, identity, folder);
    }

    private static async Task WaitUntil(Func<bool> condition, int timeoutMs = 10_000, string? what = null)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!condition())
        {
            if (Environment.TickCount64 > deadline) throw new TimeoutException(what ?? "Koşul sağlanmadı");
            await Task.Delay(20);
        }
    }

    /// <summary>A isteyen, B yanıtlayan; B otomatik kabul eder. HostSession, ViewerSession döner.</summary>
    private async Task<(HostSession Host, ViewerSession Viewer, string HostFolder, string ViewerFolder)> ConnectAsync(SessionKind kind = SessionKind.RequestControl)
    {
        var a = MakeSide("a");
        var b = MakeSide("b");
        b.Manager.IncomingRequested += r => r.Accept();
        var outcome = await a.Manager.RequestAsync(b.Identity.Id, IPAddress.Loopback, b.Manager.Port, kind, CancellationToken.None);
        Assert.Equal(RequestStatus.Accepted, outcome.Status);
        await WaitUntil(() => a.Manager.Active != null && b.Manager.Active != null, what: "İki taraf oturumu açmalı");
        return a.Manager.Active is HostSession host
            ? (host, (ViewerSession)b.Manager.Active!, a.Folder, b.Folder)
            : ((HostSession)b.Manager.Active!, (ViewerSession)a.Manager.Active!, b.Folder, a.Folder);
    }

    [Theory]
    [InlineData(SessionKind.RequestControl, false)]
    [InlineData(SessionKind.RequestSupport, true)]
    public async Task Roles_FollowRequestKind(SessionKind kind, bool requesterIsHost)
    {
        var a = MakeSide("a");
        var b = MakeSide("b");
        b.Manager.IncomingRequested += r => r.Accept();
        var outcome = await a.Manager.RequestAsync(b.Identity.Id, IPAddress.Loopback, b.Manager.Port, kind, CancellationToken.None);
        Assert.Equal(RequestStatus.Accepted, outcome.Status);
        await WaitUntil(() => a.Manager.Active != null && b.Manager.Active != null);
        Assert.Equal(requesterIsHost, a.Manager.Active!.IsHost);
        Assert.Equal(!requesterIsHost, b.Manager.Active!.IsHost);
        Assert.Equal(a.Manager.Active.Peer.SessionCode, b.Manager.Active.Peer.SessionCode);
    }

    [Fact]
    public async Task Decline_IsReported_AndNoSessionStarts()
    {
        var a = MakeSide("a");
        var b = MakeSide("b");
        b.Manager.IncomingRequested += r => r.Decline();
        var outcome = await a.Manager.RequestAsync(b.Identity.Id, IPAddress.Loopback, b.Manager.Port, SessionKind.RequestControl, CancellationToken.None);
        Assert.Equal(RequestStatus.Declined, outcome.Status);
        Assert.Null(a.Manager.Active);
        Assert.Null(b.Manager.Active);
    }

    [Fact]
    public async Task RoleRestriction_IsEnforcedByReceiver()
    {
        // Arayüzü atlayan istemci "Sadece destekçi" cihazın ekranını isteyemez: kullanıcıya hiç sorulmaz.
        var a = MakeSide("a");
        var b = MakeSide("b", SupportRole.SupporterOnly);
        var asked = false;
        b.Manager.IncomingRequested += r =>
        {
            asked = true;
            r.Accept();
        };
        var outcome = await a.Manager.RequestAsync(b.Identity.Id, IPAddress.Loopback, b.Manager.Port, SessionKind.RequestControl, CancellationToken.None);
        Assert.Equal(RequestStatus.Declined, outcome.Status);
        Assert.False(asked);
    }

    [Fact]
    public async Task Cancel_ByRequester_WithdrawsDialog()
    {
        var a = MakeSide("a");
        var b = MakeSide("b");
        IncomingRequest? incoming = null;
        b.Manager.IncomingRequested += r => incoming = r;
        using var cancel = new CancellationTokenSource();
        var request = a.Manager.RequestAsync(b.Identity.Id, IPAddress.Loopback, b.Manager.Port, SessionKind.RequestControl, cancel.Token);
        await WaitUntil(() => incoming != null);
        await cancel.CancelAsync();
        var outcome = await request;
        Assert.Equal(RequestStatus.Cancelled, outcome.Status);
        await WaitUntil(() => incoming!.Withdrawn.IsCancellationRequested, 3000, "İstek penceresi kapanmalı");
        Assert.Null(b.Manager.Active);
    }

    [Fact]
    public async Task SecondRequest_WhileBusy_IsRefused()
    {
        var (host, _, _, _) = await ConnectAsync();
        var c = MakeSide("c");
        var hostManager = _managers.First(m => m.Active == host);
        var outcome = await c.Manager.RequestAsync(host.Peer.Id == "" ? "" : GetIdentityOf(hostManager), IPAddress.Loopback, hostManager.Port, SessionKind.RequestControl, CancellationToken.None);
        Assert.Equal(RequestStatus.Declined, outcome.Status);
    }

    private readonly Dictionary<SessionManager, string> _ids = [];

    private static string GetIdentityOf(SessionManager manager) =>
        // Beklenen kimlik doğrulanır; testte karşı tarafın gerçek kimliğini el sıkışmadan alırız.
        ((Identity)typeof(SessionManager).GetField("_identity", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(manager)!).Id;

    [Fact]
    public async Task Video_Flows_FromRealScreen()
    {
        var (host, viewer, _, _) = await ConnectAsync();
        string? encoder = null;
        viewer.CaptureStateChanged += (_, e) => encoder = e ?? encoder;
        MonitorListPacket? monitors = null;
        viewer.MonitorsChanged += m => monitors = m;

        await WaitUntil(() => viewer.FramesDecoded > 0, 15_000, "İlk kare gelmeli");
        var received = false;
        await WaitUntil(() =>
        {
            viewer.Exchange.TryRead((_, w, h) =>
            {
                received = w > 0 && h > 0;
                _output.WriteLine($"Kare boyutu {w}x{h}");
            });
            return received;
        }, what: "Kare okunabilmeli");
        _output.WriteLine($"Kodlayıcı: {encoder}, kare: {viewer.FramesDecoded}, veri: {viewer.VideoBytes / 1024} KB");
        Assert.True(viewer.VideoBytes > 1000);
    }

    [Fact]
    public async Task PausingScreen_StopsVideo_AndNotifiesViewer()
    {
        var (host, viewer, _, _) = await ConnectAsync();
        string? state = null;
        viewer.CaptureStateChanged += (m, _) => state = m;
        await WaitUntil(() => viewer.FramesDecoded > 0, 15_000);

        host.UpdatePermissions(host.CurrentPermissions with { Screen = false });
        await WaitUntil(() => state != null, what: "Duraklatma bildirilmeli");
        Assert.Contains("kapattı", state);
        await Task.Delay(300);
        var before = viewer.VideoBytes;
        await Task.Delay(500);
        Assert.Equal(before, viewer.VideoBytes);
    }

    [Fact]
    public async Task Permissions_ReachViewer_InRealTime()
    {
        var (host, viewer, _, _) = await ConnectAsync();
        SessionPermissions? seen = null;
        viewer.PermissionsChanged += p => seen = p;
        var change = host.CurrentPermissions with { Keyboard = false, FilesDirection = ShareDirection.HostToSupporter, AudioDirection = ShareDirection.Both };
        host.UpdatePermissions(change);
        await WaitUntil(() => seen == change, 2000, "İzin değişikliği destekçiye ulaşmalı");
        Assert.False(viewer.CurrentPermissions.Keyboard);
    }

    private static string MakeFile(string folder, string name, int size)
    {
        var path = Path.Combine(folder, name);
        var data = new byte[size];
        Random.Shared.NextBytes(data);
        File.WriteAllBytes(path, data);
        return path;
    }

    [Fact]
    public async Task File_PushFromSupporter_Arrives_Identical()
    {
        var (host, viewer, hostFolder, _) = await ConnectAsync();
        var source = MakeFile(_root, "büyük dosya.bin", 8 * 1024 * 1024 + 123);
        viewer.Files.SendPaths([source]);
        var target = Path.Combine(hostFolder, "büyük dosya.bin");
        await WaitUntil(() => File.Exists(target), 15_000, "Dosya kaydedilmeli");
        Assert.True(File.ReadAllBytes(source).AsSpan().SequenceEqual(File.ReadAllBytes(target)));
        Assert.Empty(Directory.GetFiles(hostFolder, "*.part"));
    }

    [Fact]
    public async Task File_Push_Blocked_WhenDirectionForbids()
    {
        var (host, viewer, hostFolder, _) = await ConnectAsync();
        host.UpdatePermissions(host.CurrentPermissions with { FilesDirection = ShareDirection.HostToSupporter });
        await WaitUntil(() => !viewer.CurrentPermissions.FilesFromSupporter, 2000);

        // Değiştirilmiş istemciyi taklit eder: izin yokken doğrudan teklif gönderir; destek alan reddetmeli.
        viewer.Files.EnqueueFrame(Frame.Encode(new FileOffer { Id = Guid.NewGuid(), Path = "zorla.bin", Size = 4 }));
        await Task.Delay(400);
        Assert.False(File.Exists(Path.Combine(hostFolder, "zorla.bin")));
    }

    [Fact]
    public async Task File_ToFolderChosenBySupporter_ArrivesThere()
    {
        var (_, viewer, hostFolder, _) = await ConnectAsync();
        var target = Directory.CreateDirectory(Path.Combine(_root, "Hedef klasör")).FullName;
        MakeFile(target, "zaten var.txt", 10);
        Directory.CreateDirectory(Path.Combine(target, "alt"));

        var listing = await viewer.Files.ListRemoteAsync(target, foldersOnly: true);
        Assert.True(listing.CanChooseFolder);
        Assert.Equal(["alt"], listing.Entries.Select(e => e.Name));

        viewer.Files.SendPaths([MakeFile(_root, "belge.bin", 50_000)], target);
        await WaitUntil(() => File.Exists(Path.Combine(target, "belge.bin")), 5000, "Dosya seçilen klasöre konmalı");
        Assert.False(File.Exists(Path.Combine(hostFolder, "belge.bin")));
    }

    [Fact]
    public async Task File_FolderChoice_NeedsMousePermission()
    {
        var (host, viewer, hostFolder, _) = await ConnectAsync();
        var target = Directory.CreateDirectory(Path.Combine(_root, "Başlangıç")).FullName;
        host.UpdatePermissions(host.CurrentPermissions with { Mouse = false });
        await WaitUntil(() => !viewer.CurrentPermissions.Mouse, 2000);

        var listing = await viewer.Files.ListRemoteAsync("", foldersOnly: true);
        Assert.False(listing.CanChooseFolder);
        Assert.Empty(listing.Entries);
        TransferInfo? outgoing = null;
        viewer.Files.TransferAdded += t => outgoing = t;
        viewer.Files.SendPaths([MakeFile(_root, "zararlı.bin", 100)], target);
        await WaitUntil(() => outgoing is { State: TransferState.Cancelled or TransferState.Completed }, 3000);
        await Task.Delay(300);
        Assert.Empty(Directory.GetFiles(target));

        // Klasör seçilmezse "Alınan dosyalar"a gitmeyi sürdürür.
        viewer.Files.SendPaths([MakeFile(_root, "olağan.bin", 100)]);
        await WaitUntil(() => File.Exists(Path.Combine(hostFolder, "olağan.bin")), 3000);
    }

    [Theory]
    [InlineData(@"\\sunucu\paylaşım")]
    [InlineData(@"\\?\C:\Windows")]
    [InlineData("//sunucu/x")]
    [InlineData("göreli")]
    [InlineData("C:göreli")]
    [InlineData(@"C:\yok-böyle-bir-klasör")]
    public void File_TargetFolder_RejectsUnsafePaths(string path) => Assert.Null(FileTransferService.TargetFolder(path));

    [Fact]
    public async Task File_PathTraversal_FromPeer_IsRejected()
    {
        var (host, viewer, hostFolder, _) = await ConnectAsync();
        viewer.Files.EnqueueFrame(Frame.Encode(new FileOffer { Id = Guid.NewGuid(), Path = "../../dışarı.bin", Size = 4 }));
        await Task.Delay(400);
        Assert.False(File.Exists(Path.Combine(hostFolder, "..", "..", "dışarı.bin")));
        Assert.Empty(Directory.GetFiles(hostFolder, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task File_TurningPermissionOff_StopsRunningTransfer()
    {
        var (host, viewer, hostFolder, _) = await ConnectAsync();
        var source = MakeFile(_root, "uzun.bin", 200 * 1024 * 1024);
        TransferInfo? outgoing = null;
        viewer.Files.TransferAdded += t => outgoing = t;
        viewer.Files.SendPaths([source]);
        await WaitUntil(() => outgoing != null, 3000);
        host.UpdatePermissions(host.CurrentPermissions with { Files = false });
        await WaitUntil(() => !outgoing!.IsActive, 10_000, "Aktarım durmalı");
        Assert.NotEqual(TransferState.Completed, outgoing!.State);
        await WaitUntil(() => Directory.GetFiles(hostFolder, "*.part").Length == 0, 3000, "Yarım dosya silinmeli");
        Assert.False(File.Exists(Path.Combine(hostFolder, "uzun.bin")));
    }

    [Fact]
    public async Task RemoteBrowse_And_Pull_Work_AndRespectPermission()
    {
        var (host, viewer, _, viewerFolder) = await ConnectAsync();
        var remoteDir = Path.Combine(_root, "uzak");
        Directory.CreateDirectory(Path.Combine(remoteDir, "alt"));
        MakeFile(remoteDir, "a.txt", 1000);
        MakeFile(Path.Combine(remoteDir, "alt"), "b.txt", 2000);

        var listing = await viewer.Files.ListRemoteAsync(remoteDir);
        Assert.Null(listing.Error);
        Assert.Contains(listing.Entries, e => e.Name == "alt" && e.IsDirectory);
        Assert.Contains(listing.Entries, e => e.Name == "a.txt" && e.Size == 1000);

        var roots = await viewer.Files.ListRemoteAsync("");
        Assert.NotEmpty(roots.Entries);

        viewer.Files.RequestPull([remoteDir]);
        await WaitUntil(() => File.Exists(Path.Combine(viewerFolder, "uzak", "alt", "b.txt")), 5000, "Klasör alt klasörüyle gelmeli");
        Assert.Equal(1000, new FileInfo(Path.Combine(viewerFolder, "uzak", "a.txt")).Length);

        // Yalnızca "Destekçiden bana" açıkken destekçi dosya alamaz ve klasörlere bakamaz.
        host.UpdatePermissions(host.CurrentPermissions with { FilesDirection = ShareDirection.SupporterToHost });
        await WaitUntil(() => !viewer.CurrentPermissions.FilesFromHost, 2000);
        var denied = await viewer.Files.ListRemoteAsync(remoteDir);
        Assert.NotNull(denied.Error);
        viewer.Files.RequestPull([Path.Combine(remoteDir, "a.txt")]);
        await Task.Delay(300);
        Assert.False(File.Exists(Path.Combine(viewerFolder, "a.txt")));
    }

    [Fact]
    public async Task HostFiles_CannotBeBrowsed_ByHostFromViewer()
    {
        // Destek alan, destekçinin klasörlerine bakamaz: listeleme yalnızca destek alan tarafta yanıtlanır.
        var (host, viewer, _, _) = await ConnectAsync();
        var result = await host.Files.ListRemoteAsync(_root);
        Assert.NotNull(result.Error);
    }

    [Fact]
    public async Task End_ByHost_ClosesBothSides()
    {
        var (host, viewer, _, _) = await ConnectAsync();
        (string? Reason, bool ByPeer)? viewerEnded = null;
        viewer.Ended += (r, p) => viewerEnded = (r, p);
        host.End("Bağlantı kapatıldı.");
        await WaitUntil(() => viewerEnded != null, 3000, "Destekçi kapanmalı");
        Assert.True(viewerEnded!.Value.ByPeer);
        Assert.Equal("Bağlantı kapatıldı.", viewerEnded.Value.Reason);
        await WaitUntil(() => _managers.All(m => m.Active == null), 3000);
    }

    [Fact]
    public async Task End_ByViewer_ClosesBothSides_AndNewSessionPossible()
    {
        var (host, viewer, _, _) = await ConnectAsync();
        var hostEnded = false;
        host.Ended += (_, byPeer) => hostEnded = byPeer;
        viewer.End();
        await WaitUntil(() => hostEnded, 3000);
        await WaitUntil(() => _managers.All(m => m.Active == null), 3000);

        var a = _managers[0];
        var b = _managers[1];
        var outcome = await a.RequestAsync(GetIdentityOf(b), IPAddress.Loopback, b.Port, SessionKind.RequestControl, CancellationToken.None);
        Assert.Equal(RequestStatus.Accepted, outcome.Status);
    }

    [Fact]
    public async Task Audio_DefaultDirection_HostPlaysNothing_ViewerPlays()
    {
        var (host, viewer, _, _) = await ConnectAsync();
        Assert.True(host.CurrentPermissions.AudioFromHost);
        Assert.False(host.CurrentPermissions.AudioFromSupporter);
        string? problem = null;
        viewer.Audio.Problem += p => problem = p;
        host.Audio.OnFrame(new byte[1921]); // izin yok: yok sayılır
        viewer.Audio.OnFrame(new byte[1921]); // sessiz çerçeve: çalma yolu açılır
        await Task.Delay(150);
        Assert.Null(problem);
    }

    [Fact]
    public void Audio_Send_IsGatedByPermission()
    {
        var sent = 0;
        var allowed = false;
        using var link = new AudioLink(() => allowed, () => true, _ => Interlocked.Increment(ref sent));
        Assert.False(link.MicrophoneEnabled);
        Assert.Equal(0, Volatile.Read(ref sent));
        allowed = true;
    }

    /// <summary>
    /// Regresyon: bilgisayar sesi açıkken arayüz (STA) iş parçacığından sonlandırılınca ses nesnesi hata veriyor, kapanış yarıda
    /// kalıyor ve panel ekranda duruyordu.
    /// </summary>
    [Fact]
    public async Task End_FromStaThread_WithSystemAudioOn_StillFinishes()
    {
        var (host, viewer, _, _) = await ConnectAsync();
        host.ApplyAudioSources(true, false);
        await WaitUntil(() => host.Audio.SystemAudioEnabled, 3000);
        var ended = false;
        host.Ended += (_, _) => ended = true;
        var thread = new Thread(() => host.End());
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        Assert.True(ended, "Kapanış olayı hemen tetiklenmeli");
        await WaitUntil(() => _managers.All(m => m.Active == null), 3000);
        await WaitUntil(() => !host.Audio.SystemAudioEnabled, 3000, "Ses arka planda kapanmalı");
    }

    [Fact]
    public async Task Chat_ReachesBothSides_AndLongMessagesAreCut()
    {
        var (host, viewer, _, _) = await ConnectAsync();
        string? atHost = null, atViewer = null;
        host.ChatReceived += t => atHost = t;
        viewer.ChatReceived += t => atViewer = t;
        viewer.SendChat("merhaba, ekranı görüyorum");
        host.SendChat("  tamam ğüşıöç  ");
        await WaitUntil(() => atHost != null && atViewer != null, 3000, "Mesajlar ulaşmalı");
        Assert.Equal("merhaba, ekranı görüyorum", atHost);
        Assert.Equal("tamam ğüşıöç", atViewer);

        atHost = null;
        viewer.SendChat(new string('x', RemoteSession.MaxChatLength + 500));
        await WaitUntil(() => atHost != null, 3000);
        Assert.Equal(RemoteSession.MaxChatLength, atHost!.Length);
    }

    [Fact]
    public async Task Handover_FollowsSetting()
    {
        var (host, viewer, _, _) = await ConnectAsync();
        host.HandoverMs = 600;
        var states = new List<(bool Active, long At)>();
        viewer.OwnerActiveChanged += a =>
        {
            lock (states) states.Add((a, Environment.TickCount64));
        };
        var start = Environment.TickCount64;
        host.SimulateLocalInput();
        await WaitUntil(() =>
        {
            lock (states) return states.Count >= 2;
        }, 4000, "Kontrol ayarlanan sürede dönmeli");
        lock (states)
        {
            var held = states[1].At - start;
            _output.WriteLine($"Kontrol {held} ms sonra geri döndü");
            Assert.InRange(held, 500, 1100);
        }

        // Süre 0: destekçi hiç bekletilmez.
        host.HandoverMs = 0;
        lock (states) states.Clear();
        host.SimulateLocalInput();
        await Task.Delay(300);
        lock (states) Assert.Empty(states);
    }

    [Fact]
    public async Task BluePointer_ShownOnlyWhileOwnerActive()
    {
        var (host, viewer, _, _) = await ConnectAsync();
        host.HandoverMs = 800;
        var hints = new List<(int X, int Y, bool Visible)>();
        host.SupporterPointer += (x, y, visible) =>
        {
            lock (hints) hints.Add((x, y, visible));
        };

        // Destekçi kontrol ederken konum bildirimi mavi imleç çıkarmaz.
        viewer.SendPointerHint(10, 20, true);
        await Task.Delay(200);
        lock (hints) Assert.Empty(hints);

        host.SimulateLocalInput();
        await WaitUntil(() => host.PanelInUse, 1000);
        await Task.Delay(100);
        viewer.SendPointerHint(300, 400, true);
        await WaitUntil(() =>
        {
            lock (hints) return hints.Count == 1;
        }, 2000, "Mavi imleç görünmeli");
        lock (hints) Assert.Equal((300, 400, true), hints[0]);

        // Kontrol destekçiye dönünce kaybolur.
        await WaitUntil(() =>
        {
            lock (hints) return hints.Count >= 2;
        }, 2500, "Mavi imleç kaybolmalı");
        lock (hints) Assert.False(hints[^1].Visible);
    }

    [Fact]
    public async Task Browse_ShowsNoticeUntilSupporterCloses()
    {
        var (host, viewer, _, _) = await ConnectAsync();
        var events = new List<string?>();
        host.Files.BrowseChanged += text =>
        {
            lock (events) events.Add(text);
        };
        var listing = await viewer.Files.ListRemoteAsync("");
        Assert.Null(listing.Error);
        lock (events)
        {
            var text = Assert.Single(events);
            Assert.Contains("Destekçi dosyalarınıza bakıyor", text);
            Assert.Contains("Bu bilgisayar", text);
        }
        viewer.Files.EndBrowse();
        await WaitUntil(() =>
        {
            lock (events) return events.Count == 2;
        }, 3000, "Bildirim kalkmalı");
        lock (events) Assert.Null(events[1]);
    }

    [Fact]
    public async Task LocalInput_PausesControl_ThenReturnsAfterTwoSeconds()
    {
        var (host, viewer, _, _) = await ConnectAsync();
        var states = new List<(bool Active, long At)>();
        viewer.OwnerActiveChanged += a =>
        {
            lock (states) states.Add((a, Environment.TickCount64));
        };
        var start = Environment.TickCount64;
        host.SimulateLocalInput();
        await WaitUntil(() =>
        {
            lock (states) return states.Count >= 2;
        }, 4000, "Kontrol durmalı ve geri dönmeli");
        lock (states)
        {
            Assert.True(states[0].Active);
            Assert.False(states[1].Active);
            var held = states[1].At - start;
            _output.WriteLine($"Kontrol {held} ms sonra geri döndü");
            Assert.InRange(held, 1900, 2600);
        }
    }

    [Fact]
    public void Audio_Sources_OpenWithoutError()
    {
        string? problem = null;
        var frames = 0;
        using var link = new AudioLink(() => true, () => true, _ => Interlocked.Increment(ref frames));
        link.Problem += p => problem = p;
        Task.Run(() => link.SetSystemAudio(true)).Wait();
        _output.WriteLine($"Bilgisayar sesi açık: {link.SystemAudioEnabled}; sorun: {problem ?? "yok"}");
        Assert.Null(problem);
        Assert.True(link.SystemAudioEnabled);
        Thread.Sleep(300);
        Task.Run(() => link.SetSystemAudio(false)).Wait();
        Assert.False(link.SystemAudioEnabled);
    }
}
