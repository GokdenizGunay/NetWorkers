using System.Windows.Threading;
using NetWorkers.Core;
using NetWorkers.Input;
using NetWorkers.Media;
using NetWorkers.Net;

namespace NetWorkers.Session;

/// <summary>
/// Destek alan taraf: ekranı paylaşır, destekçinin girişini izinler dahilinde uygular. Bütün izin kararları burada verilir;
/// destekçinin gönderdiği her olay uygulanmadan önce güncel izinlerle denetlenir.
/// </summary>
public sealed class HostSession : RemoteSession
{
    private readonly object _permissionGate = new();
    private readonly ScreenStreamer _streamer;
    private readonly InputInjector _injector = new();
    private readonly HostInputGuard? _guard;
    private readonly LocalInputArbiter _arbiter = new();
    private SessionPermissions _permissions;

    public override bool IsHost => true;

    public override SessionPermissions CurrentPermissions
    {
        get
        {
            lock (_permissionGate) return _permissions;
        }
    }

    /// <summary>Paylaşılan ekran değişti (mavi çerçeve de oraya taşınır).</summary>
    public event Action<MonitorInfo>? MonitorChanged;

    public MonitorInfo? CurrentMonitor => _streamer.CurrentMonitor;

    /// <summary>Cihaz sahibi kontrolü aldı/bıraktı.</summary>
    public event Action<bool>? OwnerActiveChanged;

    /// <summary>Fiziksel girişi Windows olayı olmadan sınamak için.</summary>
    internal void SimulateLocalInput() => _arbiter.Note(Environment.TickCount64);

    /// <param name="installGuard">Testler dışında her zaman true: Ctrl+Alt+K ve panel koruması.</param>
    public HostSession(Guid id, SessionPeer peer, SessionLanes lanes, string saveFolder, SessionPermissions permissions, VideoQuality quality, bool installGuard = true)
        : base(id, peer, lanes, saveFolder)
    {
        _permissions = permissions;
        _streamer = new ScreenStreamer(quality, () => CurrentPermissions, m => lanes.Video.Send(m.Span), SendPacket, SendCursorPosition, SendCursorShape);
        _streamer.MonitorChanged += monitor =>
        {
            _injector.SetMonitor(monitor);
            MonitorChanged?.Invoke(monitor);
        };
        if (_streamer.CurrentMonitor is { } current) _injector.SetMonitor(current);
        if (installGuard)
        {
            _guard = new HostInputGuard(_arbiter);
            _guard.EmergencyStop += () => End("Destek alan oturumu Ctrl+Alt+K ile sonlandırdı.");
        }
    }

    public override void Start(Dispatcher? uiDispatcher)
    {
        _guard?.Start();
        base.Start(uiDispatcher);
        SendPacket(new PermissionsPacket { Permissions = CurrentPermissions });
        _streamer.Start();
        Spawn("OwnerActivity", OwnerActivityLoop);
    }

    /// <summary>Durum değişimini bildirir ve kontrol alınırken destekçinin basılı bıraktığı tuşları bırakır.</summary>
    private void OwnerActivityLoop()
    {
        var active = false;
        while (!Closing)
        {
            Thread.Sleep(50);
            var now = _arbiter.IsActiveNow;
            if (now == active) continue;
            active = now;
            if (active) _injector.ReleaseAll();
            SendPacket(new OwnerActivityPacket { Active = active });
            OwnerActiveChanged?.Invoke(active);
        }
    }

    /// <summary>Destek alanın panelden yaptığı değişiklik: anında uygulanır ve destekçiye bildirilir.</summary>
    public void UpdatePermissions(SessionPermissions permissions)
    {
        SessionPermissions previous;
        lock (_permissionGate)
        {
            previous = _permissions;
            if (previous == permissions) return;
            _permissions = permissions;
        }
        // İzin kapandığında basılı kalan tuş ya da düğme kalmasın.
        if ((previous.Keyboard && !permissions.Keyboard) || (previous.Mouse && !permissions.Mouse)) _injector.ReleaseAll();
        if (Closing) return;
        SendPacket(new PermissionsPacket { Permissions = permissions });
    }

    protected override void OnPacket(Packet packet)
    {
        switch (packet)
        {
            case SelectMonitor select:
                _streamer.SelectMonitor(select.Index);
                break;
            case SetQuality quality:
                _streamer.SetQuality(quality.Quality);
                break;
        }
    }

    protected override void OnBinaryControl(ReadOnlySpan<byte> frame)
    {
        // Cihaz sahibi kullanıyorsa destekçi yalnızca izler; olay anında atılır, bildirim beklenmez.
        if (_arbiter.IsActiveNow) return;
        var permissions = CurrentPermissions;
        switch (frame[0])
        {
            case Frame.MouseMove when frame.Length >= 5 && permissions.Mouse:
                _injector.MoveTo(Frame.ReadU16(frame[1..]), Frame.ReadU16(frame[3..]));
                break;
            case Frame.MouseButton when frame.Length >= 7 && permissions.Mouse:
                _injector.MoveTo(Frame.ReadU16(frame[3..]), Frame.ReadU16(frame[5..]));
                _injector.Button(frame[1], frame[2] != 0);
                break;
            case Frame.Wheel when frame.Length >= 4 && permissions.Mouse:
                _injector.Wheel((short)Frame.ReadU16(frame[1..]), frame[3] != 0);
                break;
            case Frame.Key when frame.Length >= 6 && permissions.Keyboard:
                var flags = frame[3];
                _injector.Key(Frame.ReadU16(frame[1..]), (flags & 1) != 0, Frame.ReadU16(frame[4..]), (flags & 2) != 0);
                break;
        }
    }

    private void SendCursorPosition(int x, int y, bool visible)
    {
        if (Closing) return;
        var frame = new byte[10];
        frame[0] = Frame.CursorPos;
        Frame.WriteI32(frame.AsSpan(1), x);
        Frame.WriteI32(frame.AsSpan(5), y);
        frame[9] = visible ? (byte)1 : (byte)0;
        EnqueueCursor(frame);
    }

    private void SendCursorShape(CursorImage image)
    {
        if (Closing) return;
        var frame = new byte[9 + image.Pixels.Length];
        frame[0] = Frame.CursorShape;
        Frame.WriteU16(frame.AsSpan(1), image.HotX);
        Frame.WriteU16(frame.AsSpan(3), image.HotY);
        Frame.WriteU16(frame.AsSpan(5), image.Width);
        Frame.WriteU16(frame.AsSpan(7), image.Height);
        image.Pixels.CopyTo(frame, 9);
        EnqueueControl(frame);
    }

    protected override void OnClosing() => _injector.ReleaseAll();

    protected override void OnClosed()
    {
        _streamer.Dispose();
        _guard?.Dispose();
        _injector.ReleaseAll();
    }
}
