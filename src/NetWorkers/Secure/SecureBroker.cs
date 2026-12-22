using System.ComponentModel;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;
using NetWorkers.Core;
using NetWorkers.Net;

namespace NetWorkers.Secure;

/// <summary>
/// NetWorkers hizmetine bir bağlantı. Her bağlantı tek bir TCP akışının el sıkışmasını taşır; oturum boyunca açık kalır ve kapandığında
/// hizmet yardımcıyı da kapatır. Hizmet kurulu değilse <see cref="TryConnect"/> null döner ve uygulama eski, sınırlı yolla çalışır.
/// </summary>
public sealed class SecureBroker : IDisposable
{
    private readonly NamedPipeClientStream _pipe;
    private readonly object _gate = new();
    private volatile bool _disposed;

    private SecureBroker(NamedPipeClientStream pipe) => _pipe = pipe;

    public static SecureBroker? TryConnect()
    {
        var pid = ServiceProcessId();
        if (pid == 0) return null;
        // Anonymous: kanalın öbür ucu bu kullanıcının kimliğine bürünemez.
        var pipe = new NamedPipeClientStream(".", PipeWire.ServicePipe, PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Anonymous);
        try
        {
            pipe.Connect(1000);
            // Aynı adla kanal açan başka bir program hizmet yerine geçemesin.
            if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out var server) || server != pid) throw new IOException("Kanal NetWorkers hizmetine ait değil");
            return new SecureBroker(pipe);
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or UnauthorizedAccessException)
        {
            Log.Error("NetWorkers hizmetine bağlanılamadı", ex);
            pipe.Dispose();
            return null;
        }
    }

    public static bool IsServiceRunning => ServiceProcessId() != 0;

    // ------------------------------------------------------------------ El sıkışma

    internal byte[] StartHandshake(byte[] publicKey, string name, string? device, bool initiator, string? expectedPeerId) =>
        Ask(ServiceOp.StartHandshake, PipeWire.Pack(w =>
        {
            w.Write(initiator);
            w.WriteBytes(publicKey);
            w.Write(name);
            w.WriteOptional(device);
            w.WriteOptional(expectedPeerId);
        }), ServiceOp.Hello);

    internal byte[] PeerHello(byte[] hello) => Ask(ServiceOp.PeerHello, hello, ServiceOp.Sign);

    internal (byte[] SendKey, string PeerId, HelloInfo PeerHello, string SessionCode) PeerSignature(byte[] signature)
    {
        using var reader = PipeWire.Unpack(Ask(ServiceOp.PeerSignature, signature, ServiceOp.Ready));
        var peerId = reader.ReadString();
        var hello = new HelloInfo { Name = reader.ReadString(), Device = reader.ReadOptional() };
        var code = reader.ReadString();
        return (reader.ReadByteArray(), peerId, hello, code);
    }

    internal ArraySegment<byte> Open(ArraySegment<byte> raw) => Ask(ServiceOp.Open, raw, ServiceOp.Plain);

    internal FrameOpener Release()
    {
        using var reader = PipeWire.Unpack(Ask(ServiceOp.Release, default, ServiceOp.Released));
        return new FrameOpener(reader.ReadByteArray(), reader.ReadUInt64());
    }

    // ------------------------------------------------------------------ Onay ve yardımcı

    /// <summary>Hizmetin onay penceresini gösterir. Onaylandıysa biletini, değilse null döndürür.</summary>
    public async Task<byte[]?> RequestConsentAsync(bool dark, CancellationToken cancel)
    {
        await using var registration = cancel.Register(Cancel);
        var answer = await Task.Run(() => Ask(ServiceOp.Consent, [dark ? (byte)1 : (byte)0], ServiceOp.ConsentResult));
        return answer.Length > 0 ? answer : null;
    }

    /// <summary>Aynı kişi için az önce alınmış onayı bu bağlantıya taşır.</summary>
    internal void UseConsent(byte[] ticket)
    {
        if (Ask(ServiceOp.UseConsent, ticket, ServiceOp.ConsentResult).Length == 0) throw new IOException("Onay geçersiz");
    }

    private void Cancel()
    {
        try
        {
            Send(ServiceOp.Cancel, default);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
        }
    }

    internal HelperLink StartHelper(int handoverMs)
    {
        var name = System.Text.Encoding.UTF8.GetString(Ask(ServiceOp.StartHelper, BitConverter.GetBytes(handoverMs), ServiceOp.HelperReady));
        return HelperLink.Connect(name);
    }

    // ------------------------------------------------------------------ Güncelleme

    /// <summary>
    /// Hizmetten resmi yayındaki yeni sürümü kurmasını ister. İndirmeyi ve doğrulamayı hizmet yapar; dosya ya da adres verilemez.
    /// Kurulum başlayınca döner: uygulama kapanmalıdır.
    /// </summary>
    public void Update(IProgress<(long Received, long Total)> progress)
    {
        lock (_gate)
        {
            Send(ServiceOp.Update, default);
            while (true)
            {
                var (type, payload) = Next();
                if (type != ServiceOp.UpdateProgress) throw new InvalidDataException("Beklenmeyen yanıt");
                var received = BitConverter.ToInt64(payload, 0);
                var total = BitConverter.ToInt64(payload, 8);
                if (received < 0) return;
                progress.Report((received, total));
            }
        }
    }

    // ------------------------------------------------------------------ Aktarım

    private byte[] Ask(ServiceOp op, ReadOnlySpan<byte> payload, ServiceOp expected)
    {
        lock (_gate)
        {
            Send(op, payload);
            var (type, answer) = Next();
            return type == expected ? answer : throw new InvalidDataException($"Beklenmeyen yanıt: {type}");
        }
    }

    private (ServiceOp Type, byte[] Payload) Next()
    {
        var message = PipeWire.Read(_pipe) ?? throw new IOException("NetWorkers hizmeti bağlantıyı kapattı");
        var type = (ServiceOp)message.Type;
        if (type == ServiceOp.Error) throw new IOException(System.Text.Encoding.UTF8.GetString(message.Payload));
        return (type, message.Payload);
    }

    /// <summary>Yanıt beklenirken de (iptal) gönderilebilir; tek yazma çağrısı olduğu için çerçeveler karışmaz.</summary>
    private void Send(ServiceOp op, ReadOnlySpan<byte> payload)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        PipeWire.Write(_pipe, (byte)op, payload);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _pipe.Dispose();
    }

    // ------------------------------------------------------------------ Hizmetin süreci

    private static uint ServiceProcessId()
    {
        var manager = OpenSCManager(null, null, 0x0001 /* SC_MANAGER_CONNECT */);
        if (manager == IntPtr.Zero) return 0;
        try
        {
            var service = OpenService(manager, "NetWorkers", 0x0004 /* SERVICE_QUERY_STATUS */);
            if (service == IntPtr.Zero) return 0;
            try
            {
                return QueryServiceStatusEx(service, 0, out var status, Marshal.SizeOf<ServiceStatus>(), out _) && status.State == 4 /* RUNNING */
                    ? status.ProcessId
                    : 0;
            }
            finally
            {
                CloseServiceHandle(service);
            }
        }
        finally
        {
            CloseServiceHandle(manager);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatus
    {
        public uint Type, State, Accepted, ExitCode, SpecificCode, CheckPoint, WaitHint, ProcessId, Flags;
    }

    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint processId);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern IntPtr OpenSCManager(string? machine, string? database, uint access);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern IntPtr OpenService(IntPtr manager, string name, uint access);
    [DllImport("advapi32.dll", SetLastError = true)] private static extern bool QueryServiceStatusEx(IntPtr service, int level, out ServiceStatus status, int size, out int needed);
    [DllImport("advapi32.dll")] private static extern bool CloseServiceHandle(IntPtr handle);
}
