using NetWorkers.Core;
using NetWorkers.Media;
using NetWorkers.Net;
using NetWorkers.Platform;

namespace NetWorkers.Session;

/// <summary>
/// Destek alan taraf: ekranı paylaşır, destekçinin girişini izinler dahilinde uygular. Bütün izin kararları burada verilir;
/// destekçinin gönderdiği her olay uygulanmadan önce güncel izinlerle denetlenir.
/// </summary>
public sealed class HostSession : RemoteSession
{
    private readonly object _permissionGate = new();
    private readonly ScreenStreamer _streamer;
    private readonly IInputInjector _injector;
    private readonly IHostInputGuard? _guard;
    private readonly LocalInputArbiter _arbiter = new();
    private readonly ManualResetEventSlim _activityWake = new();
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

    /// <summary>
    /// Destekçinin tıklayamayacağı alanlar (panel, sohbet). Ekran koordinatlarıyla (paylaşılan ekrana göre değil, masaüstüne göre)
    /// verilir. X11'de enjekte edilen tıklamayı pencere düzeyinde ayırt etmek mümkün olmadığı için karar burada verilir.
    /// </summary>
    public Func<int, int, bool>? IsProtectedPoint { get; set; }

    /// <summary>Cihaz sahibi bıraktıktan sonra kontrolün destekçiye dönmesi için geçen süre.</summary>
    public int HandoverMs
    {
        get => _arbiter.HoldMs;
        set
        {
            _arbiter.HoldMs = value;
            _activityWake.Set();
        }
    }

    /// <summary>Fiziksel girişi olay olmadan sınamak için.</summary>
    internal void SimulateLocalInput()
    {
        _arbiter.Note(Environment.TickCount64);
        _activityWake.Set();
    }

    /// <summary>Testte enjekte edilen olayları gözlemek için.</summary>
    internal IInputInjector Injector => _injector;

    /// <param name="installGuard">Testler dışında her zaman true: Ctrl+Alt+K ve cihaz sahibi önceliği.</param>
    public HostSession(Guid id, SessionPeer peer, SessionLanes lanes, string saveFolder, SessionPermissions permissions, VideoQuality quality, bool installGuard = true)
        : base(id, peer, lanes, saveFolder)
    {
        _permissions = permissions;
        _injector = PlatformServices.CreateInjector();
        _streamer = new ScreenStreamer(quality, () => CurrentPermissions, m => lanes.Video.Send(m.Span), SendPacket, SendCursorPosition, SendCursorShape);
        _streamer.MonitorChanged += monitor =>
        {
            _injector.SetMonitor(monitor);
            MonitorChanged?.Invoke(monitor);
        };
        if (_streamer.CurrentMonitor is { } current) _injector.SetMonitor(current);
        if (installGuard)
        {
            _guard = PlatformServices.CreateGuard();
            if (_guard != null)
            {
                _guard.EmergencyStop += () => End("Destek alan oturumu Ctrl+Alt+K ile sonlandırdı.");
                _guard.LocalInput += () =>
                {
                    _arbiter.Note(Environment.TickCount64);
                    _activityWake.Set();
                };
            }
        }
    }

    public override void Start(IUiDispatcher? uiDispatcher)
    {
        _guard?.Start();
        base.Start(uiDispatcher);
        SendPacket(new PermissionsPacket { Permissions = CurrentPermissions });
        _streamer.Start();
        Spawn("OwnerActivity", OwnerActivityLoop);
    }

    /// <summary>
    /// Durum değişimini bildirir ve kontrol alınırken destekçinin basılı bıraktığı tuşları bırakır. Düzenli yoklama yapmaz:
    /// giriş izleyicisi uyandırır, sonra yalnızca bir sonraki değişim anına kadar bekler.
    /// </summary>
    private void OwnerActivityLoop()
    {
        var active = false;
        while (!Closing)
        {
            _activityWake.Reset();
            var now = Environment.TickCount64;
            var isActive = _arbiter.IsActive(now);
            if (isActive != active)
            {
                active = isActive;
                if (active) _injector.ReleaseAll();
                SendPacket(new OwnerActivityPacket { Active = active });
                OwnerActiveChanged?.Invoke(active);
            }
            var next = _arbiter.NextChangeIn(now);
            _activityWake.Wait(next < 0 ? 500 : Math.Min(next, 500));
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

    private bool Protected(int x, int y)
    {
        if (IsProtectedPoint is not { } check || CurrentMonitor is not { } m) return false;
        return check(m.X + x, m.Y + y);
    }

    protected override void OnBinaryControl(ReadOnlySpan<byte> frame)
    {
        // Duraklatılmış destekçinin konum ipucu Pardus'ta gösterilmez (tahtada mavi ok yok).
        if (frame[0] == Frame.PointerHint) return;
        // Cihaz sahibi kullanıyorsa destekçi yalnızca izler; olay anında atılır.
        if (_arbiter.IsActiveNow) return;
        var permissions = CurrentPermissions;
        switch (frame[0])
        {
            case Frame.MouseMove when frame.Length >= 5 && permissions.Mouse:
                _injector.MoveTo(Frame.ReadU16(frame[1..]), Frame.ReadU16(frame[3..]));
                break;
            case Frame.MouseButton when frame.Length >= 7 && permissions.Mouse:
                var bx = Frame.ReadU16(frame[3..]);
                var by = Frame.ReadU16(frame[5..]);
                var down = frame[2] != 0;
                // Panelin ya da sohbetin üstüne basma işlenmez; bırakma her zaman işlenir ki düğme basılı kalmasın.
                if (down && Protected(bx, by)) break;
                _injector.MoveTo(bx, by);
                _injector.Button(frame[1], down);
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
        _injector.Dispose();
    }
}

/// <summary>
/// Cihaz sahibinin son fiziksel girişine göre kimin kontrolde olduğu (Windows sürümüyle aynı kurallar).
/// </summary>
public sealed class LocalInputArbiter
{
    public const int DefaultHoldMs = 2000;
    public const int MaxHoldMs = 30_000;

    private long _lastInput = long.MinValue / 2;
    private volatile int _holdMs = DefaultHoldMs;

    public int HoldMs
    {
        get => _holdMs;
        set => _holdMs = Math.Clamp(value, 0, MaxHoldMs);
    }

    public void Note(long now) => Volatile.Write(ref _lastInput, now);

    public bool IsActive(long now) => now - Volatile.Read(ref _lastInput) < _holdMs;

    public bool IsActiveNow => IsActive(Environment.TickCount64);

    /// <summary>Bir sonraki durum değişimine kalan süre; değişim beklenmiyorsa -1.</summary>
    public int NextChangeIn(long now)
    {
        var age = now - Volatile.Read(ref _lastInput);
        return age < _holdMs ? (int)(_holdMs - age) : -1;
    }
}
