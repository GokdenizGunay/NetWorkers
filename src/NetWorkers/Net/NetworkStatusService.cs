using System.IO;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace NetWorkers.Net;

public enum ConnectionKind
{
    None,
    Wired,
    Wireless,
}

public sealed record NetworkStatus(ConnectionKind Kind, string? AdapterName, string? Address)
{
    public bool IsConnected => Kind != ConnectionKind.None;
}

/// <summary>Cihazın yerel ağa nasıl bağlı olduğunu (Wi-Fi / kablolu / yok) izler.</summary>
public sealed class NetworkStatusService : IDisposable
{
    private static readonly string[] VirtualHints =
        ["virtual", "hyper-v", "vmware", "virtualbox", "vethernet", "loopback", "tap-", "tunnel", "wsl", "bluetooth", "npcap", "pseudo", "teredo"];

    private Timer? _debounce;

    public NetworkStatus Current { get; private set; } = Detect();

    public event Action<NetworkStatus>? Changed;

    public NetworkStatusService()
    {
        NetworkChange.NetworkAddressChanged += OnNetworkChanged;
        NetworkChange.NetworkAvailabilityChanged += OnNetworkChanged;
#if DEBUG
        // Ağ kablosuna dokunmadan bağlantı kaybını denemek için: bu dosya varken ağ yok sayılır.
        if (FakeOfflineFile != null)
            _debugPoll = new Timer(_ =>
            {
                var status = Detect();
                if (status == Current) return;
                Current = status;
                Changed?.Invoke(status);
            }, null, 500, 500);
#endif
    }

#if DEBUG
    private static readonly string? FakeOfflineFile = Environment.GetEnvironmentVariable("NW_FAKE_OFFLINE");
    private readonly Timer? _debugPoll;
#endif

    private void OnNetworkChanged(object? sender, EventArgs e)
    {
        // Bağlantı değişirken birden çok olay gelir; kısa bir süre bekleyip tek seferde değerlendir.
        _debounce?.Dispose();
        _debounce = new Timer(_ =>
        {
            var status = Detect();
            if (status != Current)
            {
                Current = status;
                Changed?.Invoke(status);
            }
        }, null, 700, Timeout.Infinite);
    }

    public static NetworkStatus Detect()
    {
#if DEBUG
        if (FakeOfflineFile != null && File.Exists(FakeOfflineFile)) return new NetworkStatus(ConnectionKind.None, null, null);
#endif
        try
        {
            var candidates = new List<(NetworkInterface Nic, string Address, bool HasGateway, bool LinkLocal)>();
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel or NetworkInterfaceType.Ppp)
                    continue;
                var desc = (nic.Description + " " + nic.Name).ToLowerInvariant();
                if (VirtualHints.Any(desc.Contains)) continue;

                var props = nic.GetIPProperties();
                // DHCP olmayan hatta (iki bilgisayar doğrudan kabloyla) Windows 169.254.x.x verir; bu da bağlı bir yerel ağdır.
                var addresses = props.UnicastAddresses.Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork).ToList();
                var ipv4 = addresses.FirstOrDefault(a => !IsLinkLocal(a.Address)) ?? addresses.FirstOrDefault();
                if (ipv4 == null) continue;

                var hasGateway = props.GatewayAddresses.Any(g =>
                    g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(System.Net.IPAddress.Any));
                candidates.Add((nic, ipv4.Address.ToString(), hasGateway, IsLinkLocal(ipv4.Address)));
            }

            var best = candidates.OrderBy(c => c.LinkLocal).ThenByDescending(c => c.HasGateway).FirstOrDefault();
            if (best.Nic == null) return new NetworkStatus(ConnectionKind.None, null, null);

            var kind = best.Nic.NetworkInterfaceType == NetworkInterfaceType.Wireless80211
                ? ConnectionKind.Wireless
                : ConnectionKind.Wired;
            return new NetworkStatus(kind, best.Nic.Name, best.Address);
        }
        catch (NetworkInformationException)
        {
            return new NetworkStatus(ConnectionKind.None, null, null);
        }
    }

    private static bool IsLinkLocal(System.Net.IPAddress address)
    {
        var bytes = address.GetAddressBytes();
        return bytes[0] == 169 && bytes[1] == 254;
    }

    public void Dispose()
    {
        NetworkChange.NetworkAddressChanged -= OnNetworkChanged;
        NetworkChange.NetworkAvailabilityChanged -= OnNetworkChanged;
        _debounce?.Dispose();
    }
}
