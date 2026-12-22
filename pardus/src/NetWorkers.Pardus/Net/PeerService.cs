using System.Collections.ObjectModel;
using System.Net;
using CommunityToolkit.Mvvm.ComponentModel;
using NetWorkers.Core;

namespace NetWorkers.Net;

/// <summary>Ağda görülen bir cihaz.</summary>
public sealed partial class PeerInfo : ObservableObject
{
    public required string Id { get; init; }
    [ObservableProperty] private string _name = "";
    [ObservableProperty] private string? _deviceCode;
    [ObservableProperty] private SupportRole _role;
    [ObservableProperty] private bool _busy;
    [ObservableProperty] private string _deviceTag = "";

    public IPAddress Address { get; set; } = IPAddress.None;
    public int Port { get; set; }
    public long LastSeen { get; set; }

    /// <summary>Ekranda görünen ad: "ayşe#5543".</summary>
    public string Label => Name + DeviceTag;

    public string Initials
    {
        get
        {
            var parts = Name.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0) return "?";
            return parts.Length == 1
                ? parts[0][..Math.Min(2, parts[0].Length)].ToUpperInvariant()
                : $"{char.ToUpperInvariant(parts[0][0])}{char.ToUpperInvariant(parts[^1][0])}";
        }
    }

    public string StatusText => Busy
        ? "Oturumda"
        : Role switch
        {
            SupportRole.SupporterOnly => "Sadece destekçi",
            SupportRole.ReceiverOnly => "Sadece destek alıcı",
            _ => "Destek verebilir ve alabilir",
        };

    partial void OnNameChanged(string value)
    {
        OnPropertyChanged(nameof(Label));
        OnPropertyChanged(nameof(Initials));
    }

    partial void OnDeviceTagChanged(string value) => OnPropertyChanged(nameof(Label));
    partial void OnBusyChanged(bool value) => OnPropertyChanged(nameof(StatusText));
    partial void OnRoleChanged(SupportRole value) => OnPropertyChanged(nameof(StatusText));

    /// <summary>Cihaz kodunun numara kısmı: "megacircuit#5543" → "#5543".</summary>
    public static string Tag(string? deviceCode)
    {
        if (string.IsNullOrEmpty(deviceCode)) return "";
        var hash = deviceCode.LastIndexOf('#');
        return hash >= 0 ? deviceCode[hash..] : "#" + deviceCode;
    }
}

public enum PreflightResult
{
    Ok,
    NameTaken,
    DuplicateSession,
}

/// <summary>
/// Cihaz listesi ve ağa katılma. Girişte ağ önce sessizce dinlenir (NetChat 26 ile aynı ön kontrol): aynı kimlik başka yerde açıksa
/// ya da ad kullanılıyorsa ağa katılmadan kullanıcıya sorulur.
/// </summary>
public sealed class PeerService : IDisposable
{
    private static readonly TimeSpan OfflineAfter = TimeSpan.FromSeconds(10);

    private readonly Identity _identity;
    private readonly AppSettings _settings;
    private readonly IUiDispatcher _dispatcher;
    private readonly DiscoveryService _discovery;
    private readonly Timer _sweep;
    private bool _duplicate;
    private bool _joined;
    private bool _started;
    private volatile bool _busy;

    public ObservableCollection<PeerInfo> Peers { get; } = [];

    /// <summary>Oturum açıkken aynı kimlik ağda daha önce açılmış başka bir örnekte görüldü.</summary>
    public event Action? DuplicateDetected;

    public PeerService(Identity identity, AppSettings settings, IUiDispatcher dispatcher, Func<int> getTcpPort)
    {
        _identity = identity;
        _settings = settings;
        _dispatcher = dispatcher;
        _discovery = new DiscoveryService(identity, getTcpPort, () => new LocalPresence(_settings.DisplayName, _settings.Role, _busy));
        _discovery.PeerSeen += peer => dispatcher.Post(() => OnPeerSeen(peer));
        _discovery.PeerLeft += id => dispatcher.Post(() => Remove(id));
        _discovery.DuplicateSession += () => dispatcher.Post(() =>
        {
            _duplicate = true;
            if (_joined) DuplicateDetected?.Invoke();
        });
        _sweep = new Timer(_ => dispatcher.Post(Sweep));
        _settings.PropertyChanged += OnSettingsChanged;
    }

    private void OnSettingsChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(AppSettings.DisplayName) or nameof(AppSettings.Role)) _ = _discovery.AnnounceAsync();
    }

    /// <summary>Destek oturumu açıldı/kapandı: diğer cihazlara hemen duyurulur.</summary>
    public bool Busy
    {
        get => _busy;
        set
        {
            if (_busy == value) return;
            _busy = value;
            _ = _discovery.AnnounceAsync();
        }
    }

    public async Task<PreflightResult> StartAsync()
    {
        if (!_started)
        {
            _started = true;
            try
            {
                _discovery.StartListening();
            }
            catch (Exception ex) when (ex is System.Net.Sockets.SocketException or ObjectDisposedException)
            {
                Log.Error("Keşif servisi başlatılamadı", ex);
            }
        }
        // Ağdaki diğer oturumların probe'a yanıt vermesi için kısa bir süre bekle.
        await Task.Delay(1500);
        if (_duplicate) return PreflightResult.DuplicateSession;
        return IsNameTaken(_settings.DisplayName) ? PreflightResult.NameTaken : PreflightResult.Ok;
    }

    public void Join()
    {
        if (_joined) return;
        _joined = true;
        _discovery.BeginAnnouncing();
        _sweep.Change(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2));
    }

    /// <summary>Bu ad ağda başka bir cihazda kullanılıyor mu (büyük/küçük harf duyarsız).</summary>
    public bool IsNameTaken(string name) =>
        Peers.Any(p => string.Equals(p.Name.Trim(), name.Trim(), StringComparison.OrdinalIgnoreCase));

    public Task RescanAsync() => _discovery.ProbeAsync();

    private void OnPeerSeen(DiscoveredPeer seen)
    {
        var peer = Peers.FirstOrDefault(p => p.Id == seen.Id);
        if (peer == null)
        {
            peer = new PeerInfo { Id = seen.Id };
            InsertSorted(peer, seen.Name);
        }
        var nameChanged = peer.Name != seen.Name;
        peer.Name = seen.Name;
        peer.Address = seen.Address;
        peer.Port = seen.Port;
        peer.Role = seen.Role;
        peer.Busy = seen.Busy;
        peer.LastSeen = Environment.TickCount64;
        if (peer.DeviceCode != seen.DeviceCode)
        {
            peer.DeviceCode = seen.DeviceCode;
            peer.DeviceTag = PeerInfo.Tag(seen.DeviceCode);
        }
        if (nameChanged && _joined) Reorder(peer);
    }

    private void InsertSorted(PeerInfo peer, string name)
    {
        var index = 0;
        while (index < Peers.Count && string.Compare(Peers[index].Name, name, StringComparison.OrdinalIgnoreCase) < 0) index++;
        Peers.Insert(index, peer);
    }

    private void Reorder(PeerInfo peer)
    {
        Peers.Remove(peer);
        InsertSorted(peer, peer.Name);
    }

    private void Remove(string id)
    {
        var peer = Peers.FirstOrDefault(p => p.Id == id);
        if (peer != null) Peers.Remove(peer);
    }

    private void Sweep()
    {
        var limit = Environment.TickCount64 - (long)OfflineAfter.TotalMilliseconds;
        foreach (var peer in Peers.Where(p => p.LastSeen < limit).ToList()) Peers.Remove(peer);
    }

    public void Dispose()
    {
        _settings.PropertyChanged -= OnSettingsChanged;
        _sweep.Dispose();
        _discovery.Dispose();
    }
}
