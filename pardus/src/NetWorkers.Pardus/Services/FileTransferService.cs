using System.Collections.Concurrent;
using CommunityToolkit.Mvvm.ComponentModel;
using NetWorkers.Core;
using NetWorkers.Session;

namespace NetWorkers.Services;

public enum TransferState
{
    Waiting,
    Running,
    Completed,
    Failed,
    Cancelled,
}

/// <summary>Arayüzde gösterilen bir dosya aktarımı.</summary>
public sealed partial class TransferInfo : ObservableObject
{
    public Guid Id { get; init; }
    public string Name { get; init; } = "";
    public long Size { get; init; }
    public bool IsOutgoing { get; init; }
    /// <summary>Alınan dosyanın kaydedildiği yol.</summary>
    [ObservableProperty] private string? _savedPath;
    [ObservableProperty] private long _transferred;
    [ObservableProperty] private TransferState _state;
    [ObservableProperty] private string? _message;

    public double Progress => Size > 0 ? Transferred * 100.0 / Size : State == TransferState.Completed ? 100 : 0;
    public bool IsActive => State is TransferState.Waiting or TransferState.Running;
    public string DirectionText => IsOutgoing ? "Gönderiliyor" : "Alınıyor";

    public string StatusText => State switch
    {
        TransferState.Waiting => "Sırada",
        TransferState.Running => $"{DirectionText} · {FormatSize(Transferred)} / {FormatSize(Size)}",
        TransferState.Completed => IsOutgoing ? $"Gönderildi · {FormatSize(Size)}" : $"Alındı · {FormatSize(Size)}",
        TransferState.Cancelled => Message ?? "İptal edildi",
        _ => Message ?? "Başarısız",
    };

    partial void OnTransferredChanged(long value)
    {
        OnPropertyChanged(nameof(Progress));
        OnPropertyChanged(nameof(StatusText));
    }

    partial void OnStateChanged(TransferState value)
    {
        OnPropertyChanged(nameof(Progress));
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(IsActive));
    }

    partial void OnMessageChanged(string? value) => OnPropertyChanged(nameof(StatusText));

    public static string FormatSize(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:0.#} KB",
        < 1024L * 1024 * 1024 => $"{bytes / 1048576.0:0.#} MB",
        _ => $"{bytes / 1073741824.0:0.##} GB",
    };
}

/// <summary>
/// Toplu veri akışı: dosyalar, uzak klasör listeleri ve pano. Dosya parçaları arasında bekleyen küçük paketler önce gönderilir;
/// büyük bir aktarım sürerken pano ya da klasör listesi gecikmez. Her gönderimde ve her alımda izin yeniden denetlenir;
/// destek alan izni kapatınca süren aktarım o anda durur.
/// </summary>
public sealed class FileTransferService : IDisposable
{
    private sealed record Outgoing(TransferInfo Info, string SourcePath, string RemotePath);

    private sealed class Incoming : IDisposable
    {
        public required TransferInfo Info { get; init; }
        public required FileStream Stream { get; init; }
        public required string TempPath { get; init; }
        public required string FinalPath { get; init; }
        public long LastReport;

        public void Dispose() => Stream.Dispose();
    }

    private readonly bool _isHost;
    private readonly Func<SessionPermissions> _permissions;
    private readonly Action<ReadOnlyMemory<byte>> _send;
    private readonly string _saveFolder;
    private readonly ConcurrentQueue<byte[]> _priority = new();
    private readonly ConcurrentQueue<Outgoing> _queue = new();
    private readonly ConcurrentDictionary<Guid, Incoming> _incoming = new();
    private readonly ConcurrentDictionary<Guid, TransferInfo> _active = new();
    private readonly AutoResetEvent _wake = new(false);
    private readonly Thread _thread;
    private readonly Dictionary<Guid, TaskCompletionSource<ListDirResponse>> _listings = [];
    private volatile bool _stop;
    private readonly byte[] _chunk = new byte[1 + 16 + Frame.FileChunkSize];

    /// <summary>Yeni aktarım başladı (ağ iş parçacığında).</summary>
    public event Action<TransferInfo>? TransferAdded;

    /// <summary>Kullanıcıya gösterilecek kısa etkinlik metni (destekçi klasörlere göz atıyor vb.).</summary>
    public event Action<string>? Activity;

    /// <summary>Destekçi dosyalara bakıyor: gösterilecek metin; bıraktığında null (ağ iş parçacığında).</summary>
    public event Action<string?>? BrowseChanged;

    public FileTransferService(bool isHost, Func<SessionPermissions> permissions, Action<ReadOnlyMemory<byte>> send, string saveFolder)
    {
        _isHost = isHost;
        _permissions = permissions;
        _send = send;
        _saveFolder = saveFolder;
        _thread = new Thread(SendLoop) { IsBackground = true, Name = "BulkSend" };
    }

    public void Start() => _thread.Start();

    public bool CanSend => _isHost ? _permissions().FilesFromHost : _permissions().FilesFromSupporter;
    public bool CanReceive => _isHost ? _permissions().FilesFromSupporter : _permissions().FilesFromHost;

    /// <summary>Pano gibi küçük bir çerçeveyi sıradaki dosya parçasından önce gönderir.</summary>
    public void EnqueueFrame(byte[] frame)
    {
        _priority.Enqueue(frame);
        _wake.Set();
    }

    private void EnqueuePacket(Packet packet) => EnqueueFrame(Frame.Encode(packet));

    // ------------------------------------------------------------------ Gönderme

    /// <summary>Dosya ve klasörleri gönderim sırasına ekler. Klasörler alt klasörleriyle gider.</summary>
    public void SendPaths(IEnumerable<string> paths)
    {
        foreach (var path in paths)
        {
            try
            {
                if (Directory.Exists(path))
                {
                    var root = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar);
                    var parent = Path.GetDirectoryName(root) ?? root;
                    foreach (var file in Directory.EnumerateFiles(root, "*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true }))
                        Add(file, Path.GetRelativePath(parent, file));
                }
                else if (File.Exists(path))
                {
                    Add(path, Path.GetFileName(path));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                Log.Info("Dosya sıraya eklenemedi: " + ex.Message);
                Activity?.Invoke("Dosya okunamadı: " + Path.GetFileName(path));
            }
        }
        _wake.Set();
    }

    private void Add(string source, string relative)
    {
        var info = new TransferInfo
        {
            Id = Guid.NewGuid(),
            Name = Path.GetFileName(source),
            Size = new FileInfo(source).Length,
            IsOutgoing = true,
            State = TransferState.Waiting,
        };
        _queue.Enqueue(new Outgoing(info, source, relative.Replace('\\', '/')));
        _active[info.Id] = info;
        TransferAdded?.Invoke(info);
    }

    /// <summary>Süren ya da sıradaki aktarımı iptal eder.</summary>
    public void Cancel(TransferInfo info)
    {
        if (!info.IsActive) return;
        info.Message = "İptal edildi";
        info.State = TransferState.Cancelled;
        if (!info.IsOutgoing && _incoming.TryRemove(info.Id, out var incoming)) Discard(incoming);
        EnqueuePacket(new FileCancel { Id = info.Id, Reason = "Karşı taraf iptal etti" });
    }

    private void SendLoop()
    {
        try
        {
            while (!_stop)
            {
                if (FlushPriority()) continue;
                if (_queue.TryDequeue(out var next))
                {
                    SendFile(next);
                    continue;
                }
                _wake.WaitOne(500);
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            Log.Info("Toplu veri akışı kapandı: " + ex.Message);
        }
    }

    private bool FlushPriority()
    {
        var sent = false;
        while (_priority.TryDequeue(out var frame))
        {
            _send(frame);
            sent = true;
        }
        return sent;
    }

    private void SendFile(Outgoing item)
    {
        var info = item.Info;
        if (info.State == TransferState.Cancelled) return;
        if (!CanSend)
        {
            info.Message = "Dosya aktarımı izni yok";
            info.State = TransferState.Failed;
            return;
        }

        FileStream stream;
        try
        {
            stream = new FileStream(item.SourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.SequentialScan);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            info.Message = "Dosya açılamadı";
            info.State = TransferState.Failed;
            Log.Info("Dosya açılamadı: " + ex.Message);
            return;
        }

        using (stream)
        {
            _send(Frame.Encode(new FileOffer { Id = info.Id, Path = item.RemotePath, Size = info.Size }));
            info.State = TransferState.Running;
            _chunk[0] = Frame.FileChunk;
            info.Id.TryWriteBytes(_chunk.AsSpan(1, 16));
            long total = 0;
            var lastReport = Environment.TickCount64;
            while (true)
            {
                FlushPriority();
                if (_stop || info.State == TransferState.Cancelled)
                {
                    return;
                }
                if (!CanSend)
                {
                    _send(Frame.Encode(new FileCancel { Id = info.Id, Reason = "Dosya aktarımı izni kapatıldı" }));
                    info.Message = "Dosya aktarımı izni kapatıldı";
                    info.State = TransferState.Cancelled;
                    return;
                }
                int read;
                try
                {
                    read = stream.Read(_chunk, 17, Frame.FileChunkSize);
                }
                catch (IOException ex)
                {
                    _send(Frame.Encode(new FileCancel { Id = info.Id, Reason = "Gönderen dosyayı okuyamadı" }));
                    info.Message = "Dosya okunamadı";
                    info.State = TransferState.Failed;
                    Log.Info("Dosya okunamadı: " + ex.Message);
                    return;
                }
                if (read == 0) break;
                _send(_chunk.AsMemory(0, 17 + read));
                total += read;
                if (Environment.TickCount64 - lastReport > 100)
                {
                    lastReport = Environment.TickCount64;
                    info.Transferred = total;
                }
            }
            info.Transferred = total;
            _send(Frame.Encode(new FileDone { Id = info.Id }));
            info.State = TransferState.Completed;
            _active.TryRemove(info.Id, out _);
        }
    }

    // ------------------------------------------------------------------ Alma

    /// <summary>Toplu veri akışından gelen dosya paketleri ve parçaları. Paket işlendiyse true.</summary>
    public bool OnPacket(Packet packet)
    {
        switch (packet)
        {
            case FileOffer offer:
                OnOffer(offer);
                return true;
            case FileDone done:
                OnDone(done);
                return true;
            case FileCancel cancel:
                OnCancel(cancel);
                return true;
            case ListDirRequest list:
                OnListRequest(list);
                return true;
            case ListDirResponse response:
                OnListResponse(response);
                return true;
            case PullRequest pull:
                OnPull(pull);
                return true;
            case ListDirEnd:
                if (_isHost) BrowseChanged?.Invoke(null);
                return true;
        }
        return false;
    }

    private void OnOffer(FileOffer offer)
    {
        var relative = SafeRelativePath(offer.Path);
        if (!CanReceive || relative == null || offer.Size < 0)
        {
            EnqueuePacket(new FileCancel { Id = offer.Id, Reason = CanReceive ? "Geçersiz dosya yolu" : "Karşı taraf dosya kabul etmiyor" });
            return;
        }

        var name = Path.GetFileName(relative);
        var info = new TransferInfo { Id = offer.Id, Name = name, Size = offer.Size, IsOutgoing = false, State = TransferState.Running };
        try
        {
            var final = UniquePath(Path.Combine(_saveFolder, relative));
            Directory.CreateDirectory(Path.GetDirectoryName(final)!);
            var temp = final + ".part";
            var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.Read, 256 * 1024);
            _incoming[offer.Id] = new Incoming { Info = info, Stream = stream, TempPath = temp, FinalPath = final };
            _active[offer.Id] = info;
            TransferAdded?.Invoke(info);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Log.Error("Dosya oluşturulamadı", ex);
            info.Message = "Dosya kaydedilemedi";
            info.State = TransferState.Failed;
            TransferAdded?.Invoke(info);
            EnqueuePacket(new FileCancel { Id = offer.Id, Reason = "Alıcı dosyayı kaydedemedi" });
        }
    }

    /// <summary>Dosya parçası: [tür][16 bayt kimlik][veri].</summary>
    public void OnChunk(ReadOnlySpan<byte> frame)
    {
        if (frame.Length < 17) return;
        var id = new Guid(frame.Slice(1, 16));
        if (!_incoming.TryGetValue(id, out var incoming)) return;
        if (!CanReceive)
        {
            Abort(incoming, "Dosya aktarımı izni kapatıldı");
            return;
        }
        try
        {
            var data = frame[17..];
            incoming.Stream.Write(data);
            var total = incoming.Stream.Position;
            if (total > incoming.Info.Size)
            {
                Abort(incoming, "Dosya bildirilen boyuttan büyük");
                return;
            }
            if (Environment.TickCount64 - incoming.LastReport > 100)
            {
                incoming.LastReport = Environment.TickCount64;
                incoming.Info.Transferred = total;
            }
        }
        catch (IOException ex)
        {
            Log.Error("Dosya yazılamadı", ex);
            Abort(incoming, "Dosya yazılamadı (disk dolu olabilir)");
        }
    }

    private void Abort(Incoming incoming, string reason)
    {
        if (!_incoming.TryRemove(incoming.Info.Id, out _)) return;
        Discard(incoming);
        incoming.Info.Message = reason;
        incoming.Info.State = TransferState.Failed;
        EnqueuePacket(new FileCancel { Id = incoming.Info.Id, Reason = reason });
    }

    private static void Discard(Incoming incoming)
    {
        try
        {
            incoming.Dispose();
            File.Delete(incoming.TempPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Info("Yarım dosya silinemedi: " + ex.Message);
        }
    }

    private void OnDone(FileDone done)
    {
        if (!_incoming.TryRemove(done.Id, out var incoming)) return;
        try
        {
            var total = incoming.Stream.Length;
            incoming.Dispose();
            if (total != incoming.Info.Size) throw new IOException("Dosya eksik alındı");
            File.Move(incoming.TempPath, incoming.FinalPath);
            incoming.Info.Transferred = total;
            incoming.Info.SavedPath = incoming.FinalPath;
            incoming.Info.State = TransferState.Completed;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Error("Dosya tamamlanamadı", ex);
            Discard(incoming);
            incoming.Info.Message = "Dosya kaydedilemedi";
            incoming.Info.State = TransferState.Failed;
        }
        _active.TryRemove(done.Id, out _);
    }

    private void OnCancel(FileCancel cancel)
    {
        if (_incoming.TryRemove(cancel.Id, out var incoming))
        {
            Discard(incoming);
            incoming.Info.Message = cancel.Reason ?? "Karşı taraf iptal etti";
            incoming.Info.State = TransferState.Cancelled;
        }
        else if (_active.TryRemove(cancel.Id, out var info) && info.IsActive)
        {
            info.Message = cancel.Reason ?? "Karşı taraf iptal etti";
            info.State = TransferState.Cancelled;
        }
    }

    // ------------------------------------------------------------------ Uzak klasörler

    /// <summary>Destek alanın klasörünü listeler (yalnızca destekçi kullanır).</summary>
    public async Task<ListDirResponse> ListRemoteAsync(string path)
    {
        var id = Guid.NewGuid();
        var source = new TaskCompletionSource<ListDirResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_listings) _listings[id] = source;
        EnqueuePacket(new ListDirRequest { RequestId = id, Path = path });
        var finished = await Task.WhenAny(source.Task, Task.Delay(TimeSpan.FromSeconds(15)));
        lock (_listings) _listings.Remove(id);
        return finished == source.Task ? source.Task.Result : new ListDirResponse { RequestId = id, Path = path, Error = "Karşı taraf yanıt vermedi." };
    }

    /// <summary>Seçilen uzak yolların bu cihaza gönderilmesini ister.</summary>
    public void RequestPull(IEnumerable<string> paths) => EnqueuePacket(new PullRequest { Paths = [.. paths] });

    /// <summary>Destekçi uzak dosya listesini kapattı; destek alandaki bildirim kalkar.</summary>
    public void EndBrowse() => EnqueuePacket(new ListDirEnd());

    private void OnListResponse(ListDirResponse response)
    {
        lock (_listings)
        {
            if (_listings.TryGetValue(response.RequestId, out var source)) source.TrySetResult(response);
        }
    }

    private void OnPull(PullRequest pull)
    {
        // Yalnızca destek alan yanıtlar: destekçi tarafın dosyaları bu yolla istenemez.
        if (!_isHost || !_permissions().FilesFromHost) return;
        Activity?.Invoke("Destekçi dosya alıyor: " + string.Join(", ", pull.Paths.Take(3).Select(p => Path.GetFileName(p.TrimEnd('\\')))));
        ThreadPool.QueueUserWorkItem(_ => SendPaths(pull.Paths));
    }

    private void OnListRequest(ListDirRequest request)
    {
        var response = new ListDirResponse { RequestId = request.RequestId, Path = request.Path };
        if (!_isHost || !_permissions().FilesFromHost)
        {
            response.Error = "Dosyalarınıza erişim izni yok.";
            EnqueuePacket(response);
            return;
        }
        BrowseChanged?.Invoke("Destekçi dosyalarınıza bakıyor: " + (request.Path.Length == 0 ? "Bu bilgisayar" : request.Path.Replace(AppPaths.Home, "~")));
        ThreadPool.QueueUserWorkItem(_ => EnqueuePacket(BuildListing(request, response)));
    }

    private static ListDirResponse BuildListing(ListDirRequest request, ListDirResponse response)
    {
        try
        {
            if (request.Path.Length == 0)
            {
                var home = AppPaths.Home;
                foreach (var (name, folder) in new[]
                         {
                             ("Masaüstü", AppPaths.UserDir("DESKTOP", "Desktop")),
                             ("Belgeler", AppPaths.UserDir("DOCUMENTS", "Documents")),
                             ("İndirilenler", AppPaths.UserDir("DOWNLOAD", "Downloads")),
                             ("Ev klasörü", home),
                         })
                {
                    if (Directory.Exists(folder) && !response.Entries.Any(e => e.FullPath == folder))
                        response.Entries.Add(new RemoteEntry { Name = name, FullPath = folder, IsDirectory = true });
                }
                // Takılı USB bellekler ve diskler (/media/kullanıcı/…), sonra kök dizin.
                var user = Environment.UserName;
                foreach (var media in new[] { Path.Combine("/media", user), Path.Combine("/run/media", user) })
                {
                    if (!Directory.Exists(media)) continue;
                    foreach (var mount in new DirectoryInfo(media).EnumerateDirectories())
                        response.Entries.Add(new RemoteEntry { Name = $"{mount.Name} (çıkarılabilir)", FullPath = mount.FullName, IsDirectory = true });
                }
                response.Entries.Add(new RemoteEntry { Name = "Dosya sistemi (/)", FullPath = "/", IsDirectory = true });
                return response;
            }

            var directory = new DirectoryInfo(request.Path);
            // Kök dizinin üstü "Bu bilgisayar" listesidir.
            response.Parent = directory.Parent?.FullName ?? "";
            var options = new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.System | FileAttributes.Hidden };
            foreach (var d in directory.EnumerateDirectories("*", options).OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase).Take(5000))
                response.Entries.Add(new RemoteEntry { Name = d.Name, FullPath = d.FullName, IsDirectory = true });
            foreach (var f in directory.EnumerateFiles("*", options).OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase).Take(5000))
                response.Entries.Add(new RemoteEntry { Name = f.Name, FullPath = f.FullName, Size = f.Length });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or System.Security.SecurityException)
        {
            response.Error = "Klasör açılamadı: " + ex.Message;
        }
        return response;
    }

    // ------------------------------------------------------------------ Güvenli yol

    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "con", "prn", "aux", "nul",
        "com1", "com2", "com3", "com4", "com5", "com6", "com7", "com8", "com9",
        "lpt1", "lpt2", "lpt3", "lpt4", "lpt5", "lpt6", "lpt7", "lpt8", "lpt9",
    };

    /// <summary>
    /// Karşıdan gelen göreli yolu doğrular. Kayıt klasörünün dışına çıkan, kök içeren ya da Windows'ta özel anlamı olan
    /// bir yol reddedilir (null). Geçerliyse sisteme uygun göreli yol döner.
    /// </summary>
    public static string? SafeRelativePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Length > 1024) return null;
        var parts = path.Split(['/', '\\']);
        if (parts.Length > 32) return null;
        foreach (var part in parts)
        {
            if (part.Length == 0 || part.Length > 255) return null;
            if (part is "." or "..") return null;
            if (part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return null;
            if (part.EndsWith('.') || part.EndsWith(' ')) return null;
            var stem = part.Split('.')[0];
            if (ReservedNames.Contains(stem)) return null;
        }
        return Path.Combine(parts);
    }

    /// <summary>Mevcut dosyanın üzerine yazmamak için gerekirse "ad (1).uzantı" üretir.</summary>
    private static string UniquePath(string path)
    {
        if (!File.Exists(path) && !File.Exists(path + ".part")) return path;
        var folder = Path.GetDirectoryName(path)!;
        var stem = Path.GetFileNameWithoutExtension(path);
        var extension = Path.GetExtension(path);
        for (var i = 1; ; i++)
        {
            var candidate = Path.Combine(folder, $"{stem} ({i}){extension}");
            if (!File.Exists(candidate) && !File.Exists(candidate + ".part")) return candidate;
        }
    }

    public void Dispose()
    {
        _stop = true;
        _wake.Set();
        if (_thread.IsAlive) _thread.Join(500);
        foreach (var incoming in _incoming.Values)
        {
            Discard(incoming);
            incoming.Info.Message = "Oturum sona erdi";
            incoming.Info.State = TransferState.Cancelled;
        }
        _incoming.Clear();
        foreach (var info in _active.Values.Where(i => i.IsActive))
        {
            info.Message = "Oturum sona erdi";
            info.State = TransferState.Cancelled;
        }
    }
}
