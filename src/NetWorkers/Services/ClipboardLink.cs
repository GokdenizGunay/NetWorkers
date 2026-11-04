using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using NetWorkers.Core;
using NetWorkers.Session;

namespace NetWorkers.Services;

/// <summary>
/// Pano eşitleme (metin ve resim). Windows'un pano bildirimini dinler; değişiklik izin verilen yöndeyse karşıya gönderilir.
/// Karşıdan gelen içeriğin özeti saklanır; böylece panoya yazıldığında oluşan bildirim geri gönderilmez (döngü olmaz).
/// </summary>
public sealed class ClipboardLink : IDisposable
{
    private const byte KindText = 1;
    private const byte KindImage = 2;
    private const int MaxBytes = 32 * 1024 * 1024;
    private const int WmClipboardUpdate = 0x031D;

    private readonly Dispatcher _dispatcher;
    private readonly Func<bool> _canSend;
    private readonly Func<bool> _canReceive;
    private readonly Action<byte[]> _send;
    private HwndSource? _source;
    private string? _lastHash;
    private DispatcherTimer? _debounce;

    public ClipboardLink(Dispatcher dispatcher, Func<bool> canSend, Func<bool> canReceive, Action<byte[]> send)
    {
        _dispatcher = dispatcher;
        _canSend = canSend;
        _canReceive = canReceive;
        _send = send;
        dispatcher.BeginInvoke(Attach);
    }

    private void Attach()
    {
        _source = new HwndSource(new HwndSourceParameters("NetWorkersClipboard") { Width = 0, Height = 0, WindowStyle = 0, ParentWindow = new IntPtr(-3) /* HWND_MESSAGE */ });
        _source.AddHook(WndProc);
        AddClipboardFormatListener(_source.Handle);
        _debounce = new DispatcherTimer(DispatcherPriority.Background, _dispatcher) { Interval = TimeSpan.FromMilliseconds(150) };
        _debounce.Tick += (_, _) =>
        {
            _debounce!.Stop();
            OnLocalChange();
        };
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmClipboardUpdate)
        {
            // Bazı uygulamalar panoya art arda birkaç biçim yazar; hepsi bitsin diye kısa bekle.
            _debounce?.Stop();
            _debounce?.Start();
        }
        return IntPtr.Zero;
    }

    private void OnLocalChange()
    {
        if (!_canSend()) return;
        try
        {
            if (Clipboard.ContainsText())
            {
                var text = Clipboard.GetText();
                var bytes = Encoding.UTF8.GetBytes(text);
                if (bytes.Length > 0) Send(KindText, bytes);
            }
            else if (Clipboard.ContainsImage() && Clipboard.GetImage() is { } image)
            {
                var encoder = new PngBitmapEncoder();
                image.Freeze();
                encoder.Frames.Add(BitmapFrame.Create(image));
                using var stream = new MemoryStream();
                encoder.Save(stream);
                Send(KindImage, stream.ToArray());
            }
        }
        catch (Exception ex) when (ex is COMException or ExternalException or InvalidOperationException)
        {
            // Pano başka bir uygulama tarafından kilitli olabilir; bu değişiklik atlanır.
            Log.Info("Pano okunamadı: " + ex.Message);
        }
    }

    private void Send(byte kind, byte[] content)
    {
        if (content.Length > MaxBytes) return;
        var hash = Hash(kind, content);
        if (hash == _lastHash) return;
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
        if (frame.Length < 3 || frame.Length > MaxBytes + 2 || !_canReceive()) return;
        var kind = frame[1];
        var content = frame[2..].ToArray();
        _dispatcher.BeginInvoke(() => Apply(kind, content));
    }

    private void Apply(byte kind, byte[] content)
    {
        if (!_canReceive()) return;
        try
        {
            _lastHash = Hash(kind, content);
            if (kind == KindText)
            {
                Clipboard.SetDataObject(Encoding.UTF8.GetString(content), true);
            }
            else if (kind == KindImage)
            {
                using var stream = new MemoryStream(content);
                var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
                Clipboard.SetImage(decoder.Frames[0]);
            }
        }
        catch (Exception ex) when (ex is COMException or ExternalException or NotSupportedException or FileFormatException)
        {
            Log.Info("Panoya yazılamadı: " + ex.Message);
        }
    }

    public void Dispose()
    {
        _dispatcher.BeginInvoke(() =>
        {
            _debounce?.Stop();
            if (_source != null)
            {
                RemoveClipboardFormatListener(_source.Handle);
                _source.Dispose();
                _source = null;
            }
        });
    }

    [DllImport("user32.dll", SetLastError = true)] private static extern bool AddClipboardFormatListener(IntPtr hwnd);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool RemoveClipboardFormatListener(IntPtr hwnd);
}
