using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.ServiceProcess;
using NetWorkers.Core;
using NetWorkers.Secure;

namespace NetWorkers.Service;

/// <summary>
/// SYSTEM hizmeti. Kendi başına hiçbir şey yakalamaz ve ağ dinlemez; yalnızca kanalda bekler. Kurallar:
///  - Uygulama güvenilmez sayılır: aynı kullanıcının başka bir programı da kanala bağlanabilir ya da uygulamanın içine girebilir.
///  - Destekçinin kontrol akışının el sıkışmasını hizmet yapar ve alma anahtarını vermez. Yardımcı yalnızca bu akıştan, destekçinin
///    kimliğiyle şifrelenmiş girişleri uygular; uygulama kendi giriş olayını ekleyemez.
///  - Yardımcı ancak cihazın başındaki kişi hizmetin kendi penceresinde fiziksel fare ya da klavyeyle onay verdikten sonra başlar.
/// </summary>
internal sealed class BrokerService : ServiceBase
{
    private const int MaxClients = 32;

    private readonly CancellationTokenSource _stop = new();
    private readonly List<BrokerClient> _clients = [];
    private readonly Dictionary<string, (string PeerId, long Expires)> _tickets = [];
    private readonly object _gate = new();
    private BrokerClient? _active;
    private bool _prompting;
    private bool _updating;
    private int _declines;
    private long _promptAllowedAt;

    public BrokerService()
    {
        ServiceName = "NetWorkers";
        CanHandleSessionChangeEvent = true;
        CanShutdown = true;
        AutoLog = false;
    }

    protected override void OnStart(string[] args)
    {
        SecureAttention.Restore();
        new Thread(Listen) { IsBackground = true, Name = "Listen" }.Start();
        Task.Delay(TimeSpan.FromMinutes(1), _stop.Token).ContinueWith(_ => RemoveDownload(), TaskContinuationOptions.NotOnCanceled);
    }

    /// <summary>Az önce bu sürümü kuran indirilmiş kurulum dosyası artık gerekmez.</summary>
    private void RemoveDownload()
    {
        lock (_gate)
        {
            if (_updating) return;
            try
            {
                var dir = AppPaths.InstallDir + ".update";
                if (Directory.Exists(dir)) Directory.Delete(dir, true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Info("İndirilen kurulum dosyası silinemedi: " + ex.Message);
            }
        }
    }

    protected override void OnStop()
    {
        _stop.Cancel();
        BrokerClient[] clients;
        lock (_gate) clients = [.. _clients];
        foreach (var client in clients) client.Dispose();
    }

    protected override void OnShutdown() => OnStop();

    protected override void OnSessionChange(SessionChangeDescription change)
    {
        // Hızlı kullanıcı değiştirme ya da oturum kapatma: onayı veren kişi artık ekranın başında değil.
        if (change.Reason is SessionChangeReason.ConsoleDisconnect or SessionChangeReason.SessionLogoff or SessionChangeReason.RemoteConnect
            or SessionChangeReason.RemoteDisconnect or SessionChangeReason.ConsoleConnect)
        {
            BrokerClient[] clients;
            lock (_gate) clients = [.. _clients.Where(c => c.Session == change.SessionId || c.Session != ActiveSession)];
            foreach (var client in clients) client.Dispose();
        }
    }

    public static uint ActiveSession => WTSGetActiveConsoleSessionId();

    // ------------------------------------------------------------------ Kanal

    private void Listen()
    {
        NamedPipeServerStream? waiting = null;
        var first = true;
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                waiting ??= CreatePipe(first);
                first = false;
                waiting.WaitForConnectionAsync(_stop.Token).GetAwaiter().GetResult();
                var connected = waiting;
                waiting = null;
                // Yeni uç, bağlı olan elden çıkmadan açılır: ad hiçbir an sahipsiz kalmaz.
                waiting = CreatePipe(false);
                Accept(connected);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // İlk açılışta ad alınmışsa başka bir program hizmet yerine geçmeye çalışıyordur; hizmet onun kanalına katılmaz.
                Log.Error("Hizmet kanalı açılamadı", ex);
                waiting?.Dispose();
                waiting = null;
                _stop.Token.WaitHandle.WaitOne(1000);
            }
        }
        waiting?.Dispose();
    }

    private static NamedPipeServerStream CreatePipe(bool first)
    {
        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.InteractiveSid, null), PipeAccessRights.ReadWrite, AccessControlType.Allow));
        var options = PipeOptions.Asynchronous | (first ? PipeOptions.FirstPipeInstance : 0);
        return NamedPipeServerStreamAcl.Create(PipeWire.ServicePipe, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
            PipeTransmissionMode.Byte, options, 16 * 1024, 16 * 1024, security);
    }

    private void Accept(NamedPipeServerStream pipe)
    {
        var client = BrokerClient.TryCreate(this, pipe);
        lock (_gate)
        {
            if (client != null && _clients.Count < MaxClients)
            {
                _clients.Add(client);
                client.Start();
                return;
            }
        }
        if (client != null) client.Dispose();
        else pipe.Dispose();
    }

    public void Remove(BrokerClient client)
    {
        lock (_gate)
        {
            _clients.Remove(client);
            if (_active == client) _active = null;
        }
    }

    // ------------------------------------------------------------------ Tek oturum, tek onay penceresi

    /// <summary>Aynı anda tek yardımcı çalışır.</summary>
    public bool TryActivate(BrokerClient client)
    {
        lock (_gate)
        {
            if (_active != null || _updating) return false;
            _active = client;
            return true;
        }
    }

    public void Deactivate(BrokerClient client)
    {
        lock (_gate)
        {
            if (_active == client) _active = null;
        }
    }

    public bool TryBeginUpdate()
    {
        lock (_gate)
        {
            if (_active != null || _updating || _prompting) return false;
            return _updating = true;
        }
    }

    public void EndUpdate()
    {
        lock (_gate) _updating = false;
    }

    /// <summary>
    /// Onay penceresini gösterir. Art arda reddedilen istekler giderek daha uzun bekletilir; bir program pencereyi yağdırarak kişiyi
    /// bıktıramaz.
    /// </summary>
    public bool Ask(BrokerClient client, PromptData data, CancellationToken cancel)
    {
        long wait;
        lock (_gate)
        {
            if (_prompting || _updating || (_active != null && _active != client)) return false;
            wait = _promptAllowedAt - Environment.TickCount64;
            if (wait > 5000) return false;
            _prompting = true;
        }
        try
        {
            if (wait > 0 && cancel.WaitHandle.WaitOne((int)wait)) return false;
            using var process = SessionProcess.Start(client.Session, "--prompt");
            using var closing = cancel.Register(process.Input.Dispose);
            try
            {
                PipeWire.Write(process.Input, 1, data.Encode());
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
                return false;
            }
            var approved = process.WaitForExit(Prompt.TimeoutMs + 10_000) == Prompt.Approved && !cancel.IsCancellationRequested;
            lock (_gate)
            {
                _declines = approved ? 0 : _declines + 1;
                _promptAllowedAt = approved ? 0 : Environment.TickCount64 + Cooldown(_declines);
            }
            return approved;
        }
        finally
        {
            lock (_gate) _prompting = false;
        }
    }

    internal static int Cooldown(int declines) => Math.Min(60_000, 1500 << Math.Clamp(declines - 1, 0, 6));

    // ------------------------------------------------------------------ "Destek iste" biletleri

    public byte[] IssueTicket(string peerId)
    {
        var ticket = RandomNumberGenerator.GetBytes(16);
        lock (_gate)
        {
            foreach (var old in _tickets.Where(t => t.Value.Expires < Environment.TickCount64).Select(t => t.Key).ToList()) _tickets.Remove(old);
            _tickets[Convert.ToHexString(ticket)] = (peerId, Environment.TickCount64 + 60_000);
        }
        return ticket;
    }

    public bool RedeemTicket(byte[] ticket, string peerId)
    {
        lock (_gate)
            return _tickets.Remove(Convert.ToHexString(ticket), out var entry) && entry.PeerId == peerId && entry.Expires >= Environment.TickCount64;
    }

    [DllImport("kernel32.dll")] private static extern uint WTSGetActiveConsoleSessionId();
}
