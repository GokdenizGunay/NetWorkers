using System.Windows.Threading;
using NetWorkers.Core;
using NetWorkers.Input;
using NetWorkers.Media;
using NetWorkers.Net;
using NetWorkers.Secure;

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
    private readonly HelperLink? _helper;
    private volatile int _handoverMs = LocalInputArbiter.DefaultHoldMs;
    private readonly LocalInputArbiter _arbiter = new();
    private readonly ManualResetEventSlim _activityWake = new();
    private volatile bool _pointerVisible;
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

    /// <summary>Destekçinin mavi imleci: konum (paylaşılan ekrana göre) ve görünürlük (ağ iş parçacığında).</summary>
    public event Action<int, int, bool>? SupporterPointer;

    /// <summary>Gizli pencerelerin tıklama alması gerekip gerekmediği değişti.</summary>
    public event Action<bool>? PanelInUseChanged;

    /// <summary>Cihaz sahibi boştayken giriş yaptı (kanca iş parçacığında): true ise olay tıklamadır, panel hemen tıklanabilir olmalı.</summary>
    public event Action<bool>? PanelNeeded;

    /// <summary>Güvenli masaüstü izni değişti (yardımcının uyguladığı durum).</summary>
    public event Action<bool>? SecureDesktopChanged;

    /// <summary>NetWorkers hizmeti bu oturumda çalışıyor; güvenli masaüstü kullanılabilir.</summary>
    public bool HasHelper => _helper != null;

    public bool PanelInUse => _helper?.PanelInUse ?? _arbiter.IsPanelInUse(Environment.TickCount64);

    /// <summary>Cihaz sahibi bıraktıktan sonra kontrolün destekçiye dönmesi için geçen süre.</summary>
    public int HandoverMs
    {
        get => _helper != null ? _handoverMs : _arbiter.HoldMs;
        set
        {
            _handoverMs = Math.Clamp(value, 0, LocalInputArbiter.MaxHoldMs);
            SyncHelper();
            _arbiter.HoldMs = value;
            _activityWake.Set();
        }
    }

    /// <summary>Fiziksel girişi Windows olayı olmadan sınamak için.</summary>
    internal void SimulateLocalInput()
    {
        _arbiter.Note(Environment.TickCount64);
        _activityWake.Set();
    }

    private void OnLocalInput(bool panelWasIdle, bool click)
    {
        _activityWake.Set();
        if (panelWasIdle) PanelNeeded?.Invoke(click);
    }

    /// <param name="helper">
    /// Verilirse girişi, cihaz sahibinin önceliğini ve Ctrl+Alt+K'yi SYSTEM yetkili yardımcı uygular; bu süreç destekçinin girişini hiç görmez.
    /// </param>
    /// <param name="installGuard">Testler dışında her zaman true: Ctrl+Alt+K ve panel koruması.</param>
    public HostSession(Guid id, SessionPeer peer, SessionLanes lanes, string saveFolder, SessionPermissions permissions, VideoQuality quality, bool installGuard = true,
        HelperLink? helper = null)
        : base(id, peer, lanes, saveFolder)
    {
        _helper = helper;
        _permissions = permissions with { SecureDesktop = helper != null };
        _streamer = new ScreenStreamer(quality, () => CurrentPermissions, m => lanes.Video.Send(m.Span), SendPacket, SendCursorPosition, SendCursorShape, helper);
        _streamer.MonitorChanged += monitor =>
        {
            _injector.SetMonitor(monitor);
            helper?.SetMonitor(monitor);
            MonitorChanged?.Invoke(monitor);
        };
        if (_streamer.CurrentMonitor is { } current)
        {
            _injector.SetMonitor(current);
            helper?.SetMonitor(current);
        }
        if (helper != null)
        {
            helper.OwnerActiveChanged += active =>
            {
                SendPacket(new OwnerActivityPacket { Active = active });
                OwnerActiveChanged?.Invoke(active);
            };
            helper.PanelInUseChanged += inUse => PanelInUseChanged?.Invoke(inUse);
            helper.PanelNeeded += click => PanelNeeded?.Invoke(click);
            helper.SupporterPointer += (x, y, visible) => SupporterPointer?.Invoke(x, y, visible);
            helper.StopRequested += () => End();
            helper.SecureAllowedChanged += OnSecureAllowed;
            SyncHelper();
        }
        else if (installGuard)
        {
            _guard = new HostInputGuard(_arbiter);
            _guard.EmergencyStop += () => End();
            _guard.LocalInput += OnLocalInput;
        }
    }

    public override void Start(Dispatcher? uiDispatcher)
    {
        _guard?.Start();
        _helper?.Start();
        base.Start(uiDispatcher);
        SendPacket(new PermissionsPacket { Permissions = CurrentPermissions });
        _streamer.Start();
        if (_helper == null) Spawn("OwnerActivity", OwnerActivityLoop);
#if DEBUG
        // Fiziksel fareye dokunmadan cihaz sahibi önceliğini denemek için: bu dosya varken sahip kullanıyor sayılır.
        if (Environment.GetEnvironmentVariable("NW_FAKE_OWNER") is { } file)
            Spawn("FakeOwner", () =>
            {
                while (!Closing)
                {
                    if (System.IO.File.Exists(file)) SimulateLocalInput();
                    Thread.Sleep(200);
                }
            });
#endif
    }

    /// <summary>
    /// Durum değişimini bildirir ve kontrol alınırken destekçinin basılı bıraktığı tuşları bırakır. Düzenli yoklama yapmaz:
    /// kanca uyandırır, sonra yalnızca bir sonraki değişim anına kadar bekler.
    /// </summary>
    private void OwnerActivityLoop()
    {
        var active = false;
        var panelInUse = false;
        while (!Closing)
        {
            // Önce sıfırlanır: bu noktadan sonra gelen giriş beklemeyi hemen bitirir.
            _activityWake.Reset();
            var now = Environment.TickCount64;
            var isActive = _arbiter.IsActive(now);
            if (isActive != active)
            {
                active = isActive;
                if (active) _injector.ReleaseAll();
                else HidePointer();
                SendPacket(new OwnerActivityPacket { Active = active });
                OwnerActiveChanged?.Invoke(active);
            }
            var inUse = _arbiter.IsPanelInUse(now);
            if (inUse != panelInUse)
            {
                panelInUse = inUse;
                PanelInUseChanged?.Invoke(inUse);
            }
            var next = _arbiter.NextChangeIn(now);
            _activityWake.Wait(next < 0 ? 500 : Math.Min(next, 500));
        }
    }

    private void HidePointer()
    {
        if (!_pointerVisible) return;
        _pointerVisible = false;
        SupporterPointer?.Invoke(0, 0, false);
    }

    /// <summary>Kontrol duraklatılmışken gelen konum: hiçbir yere uygulanmaz, yalnızca çizilir.</summary>
    private void OnPointerHint(int x, int y, bool visible)
    {
        if (!visible || !_arbiter.IsActiveNow || !CurrentPermissions.Mouse)
        {
            HidePointer();
            return;
        }
        _pointerVisible = true;
        SupporterPointer?.Invoke(x, y, true);
    }

    /// <summary>Destek alanın panelden yaptığı değişiklik: anında uygulanır ve destekçiye bildirilir.</summary>
    public void UpdatePermissions(SessionPermissions permissions)
    {
        SessionPermissions previous;
        lock (_permissionGate)
        {
            previous = _permissions;
            // Güvenli masaüstü izni yalnızca yardımcının bildirdiği durumdan gelir.
            permissions = permissions with { SecureDesktop = previous.SecureDesktop };
            if (previous == permissions) return;
            _permissions = permissions;
        }
        SyncHelper();
        // İzin kapandığında basılı kalan tuş ya da düğme kalmasın.
        if ((previous.Keyboard && !permissions.Keyboard) || (previous.Mouse && !permissions.Mouse)) _injector.ReleaseAll();
        if (!permissions.Mouse) HidePointer();
        if (Closing) return;
        SendPacket(new PermissionsPacket { Permissions = permissions });
    }

    private void SyncHelper()
    {
        var permissions = CurrentPermissions;
        _helper?.SetState(permissions.Screen, permissions.Keyboard, permissions.Mouse, _handoverMs);
    }

    private void OnSecureAllowed(bool allowed)
    {
        SessionPermissions? updated = null;
        lock (_permissionGate)
            if (_permissions.SecureDesktop != allowed) updated = _permissions = _permissions with { SecureDesktop = allowed };
        if (updated != null) SendPacket(new PermissionsPacket { Permissions = updated });
        // Değişmese de bildirilir: yardımcı açma isteğini geri çevirdiyse düğme kapalı konuma döner.
        SecureDesktopChanged?.Invoke(allowed);
    }

    /// <summary>
    /// Güvenli Masaüstüne Erişim'i kapatır ya da açar. Yardımcı açma isteğini yalnızca cihaz sahibi NetWorkers penceresine az önce fiziksel
    /// olarak tıkladıysa kabul eder; sonuç <see cref="SecureDesktopChanged"/> ile gelir.
    /// </summary>
    public void SetSecureDesktop(bool allowed) => _helper?.SetSecure(allowed);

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
        if (frame[0] == Frame.PointerHint && _helper == null)
        {
            if (frame.Length >= 6) OnPointerHint(Frame.ReadU16(frame[1..]), Frame.ReadU16(frame[3..]), frame[5] != 0);
            return;
        }
        // Yardımcı varken giriş çerçeveleri buraya hiç ulaşmaz.
        if (_helper != null) return;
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
        _helper?.ReleaseView();
        _guard?.Dispose();
        _injector.ReleaseAll();
    }
}
