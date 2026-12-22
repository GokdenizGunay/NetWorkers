using System.Security.Cryptography;
using System.Text;
using NetWorkers.Core;
using NetWorkers.Session;

namespace NetWorkers.Services;

/// <summary>Panoya erişim; arayüz katmanı (Avalonia) sağlar. Çağrılar arayüz iş parçacığında yapılır.</summary>
public interface IClipboardBridge
{
    Task<string?> GetTextAsync();
    Task SetTextAsync(string text);
    /// <summary>Panodaki resim PNG olarak; yoksa null.</summary>
    Task<byte[]?> GetPngAsync();
    Task<bool> SetPngAsync(byte[] png);
}

/// <summary>
/// Pano eşitleme (metin ve resim), Windows sürümüyle aynı çerçeve: [0x22][tür][içerik], tür 1 = UTF-8 metin, 2 = PNG.
/// X11'de pano değişikliği bildirimi Avalonia üzerinden alınamadığı için pano kısa aralıklarla okunur; içeriğin özeti
/// saklanır, aynı içerik iki kez gönderilmez ve karşıdan gelip panoya yazılan içerik geri gönderilmez (döngü olmaz).
/// </summary>
public sealed class ClipboardLink : IDisposable
{
    private const byte KindText = 1;
    private const byte KindImage = 2;
    private const int MaxBytes = 32 * 1024 * 1024;

    /// <summary>Uygulama açılışta bağlar; boşsa pano eşitlenmez (testler).</summary>
    public static IClipboardBridge? Bridge { get; set; }

    private readonly IUiDispatcher _dispatcher;
    private readonly Func<bool> _canSend;
    private readonly Func<bool> _canReceive;
    private readonly Action<byte[]> _send;
    private readonly Timer _timer;
    private string? _lastHash;
    private int _busy;
    private volatile bool _disposed;
    private bool _primed;

    public ClipboardLink(IUiDispatcher dispatcher, Func<bool> canSend, Func<bool> canReceive, Action<byte[]> send)
    {
        _dispatcher = dispatcher;
        _canSend = canSend;
        _canReceive = canReceive;
        _send = send;
        _timer = new Timer(_ => Tick(), null, 300, 700);
    }

    private void Tick()
    {
        if (_disposed || Bridge == null || !_canSend()) return;
        if (Interlocked.Exchange(ref _busy, 1) != 0) return;
        _dispatcher.Post(async () =>
        {
            try
            {
                await CheckAsync();
            }
            catch (Exception ex)
            {
                Log.Info("Pano okunamadı: " + ex.Message);
            }
            finally
            {
                Volatile.Write(ref _busy, 0);
            }
        });
    }

    private async Task CheckAsync()
    {
        var bridge = Bridge;
        if (bridge == null || _disposed) return;
        byte kind;
        byte[]? content = null;
        var text = await bridge.GetTextAsync();
        if (!string.IsNullOrEmpty(text))
        {
            kind = KindText;
            content = Encoding.UTF8.GetBytes(text);
        }
        else
        {
            kind = KindImage;
            content = await bridge.GetPngAsync();
        }
        if (content == null || content.Length == 0 || content.Length > MaxBytes) return;
        var hash = Hash(kind, content);
        // Oturum açıldığında panoda zaten duran içerik gönderilmez; yalnızca oturum sırasında kopyalanan gider.
        if (!_primed)
        {
            _primed = true;
            _lastHash = hash;
            return;
        }
        if (hash == _lastHash || !_canSend()) return;
        _lastHash = hash;
        var frame = new byte[2 + content.Length];
        frame[0] = Frame.Clipboard;
        frame[1] = kind;
        content.CopyTo(frame, 2);
        _send(frame);
    }

    private static string Hash(byte kind, ReadOnlySpan<byte> content)
    {
        Span<byte> digest = stackalloc byte[32];
        SHA256.HashData(content, digest);
        return $"{kind}:{Convert.ToHexString(digest)}";
    }

    /// <summary>Karşıdan gelen pano çerçevesi: [tür][biçim][içerik].</summary>
    public void OnFrame(ReadOnlySpan<byte> frame)
    {
        if (frame.Length < 3 || frame.Length > MaxBytes + 2 || !_canReceive() || Bridge == null) return;
        var kind = frame[1];
        var content = frame[2..].ToArray();
        _dispatcher.Post(async () =>
        {
            if (!_canReceive() || Bridge is not { } bridge) return;
            try
            {
                _primed = true;
                _lastHash = Hash(kind, content);
                if (kind == KindText) await bridge.SetTextAsync(Encoding.UTF8.GetString(content));
                else if (kind == KindImage) await bridge.SetPngAsync(content);
            }
            catch (Exception ex)
            {
                Log.Info("Panoya yazılamadı: " + ex.Message);
            }
        });
    }

    public void Dispose()
    {
        _disposed = true;
        _timer.Dispose();
    }
}
