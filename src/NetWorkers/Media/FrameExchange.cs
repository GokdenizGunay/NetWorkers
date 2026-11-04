using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;

namespace NetWorkers.Media;

/// <summary>
/// Çözücü iş parçacığı ile arayüz arasında üçlü arabellek: yazan ve okuyan birbirini beklemez, ekranda her zaman en son
/// kare gösterilir; ara kareler sessizce atlanır.
/// </summary>
public sealed unsafe class FrameExchange : IDisposable
{
    private readonly object _gate = new();
    private readonly byte*[] _buffers = new byte*[3];
    private int _back;
    private int _pending = 1;
    private int _front = 2;
    private bool _hasNew;
    private int _width;
    private int _height;
    private bool _disposed;

    /// <summary>Yeni kare yayımlandığında (çözücü iş parçacığında).</summary>
    public event Action? FramePublished;

    /// <summary>Yazılacak arabelleği döndürür; boyut değiştiyse arabellekler yeniden ayrılır.</summary>
    public byte* BeginWrite(int width, int height)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (width != _width || height != _height)
            {
                Free();
                var bytes = (nuint)(width * height * 4);
                for (var i = 0; i < 3; i++) _buffers[i] = (byte*)NativeMemory.AlignedAlloc(bytes, 64);
                _width = width;
                _height = height;
                _hasNew = false;
            }
            return _buffers[_back];
        }
    }

    public void CommitWrite()
    {
        lock (_gate)
        {
            (_back, _pending) = (_pending, _back);
            _hasNew = true;
        }
        FramePublished?.Invoke();
    }

    /// <summary>Son kareyi okur. Geri çağırım süresince arabellek yazan taraftan güvendedir.</summary>
    public bool TryRead(FrameReader reader)
    {
        lock (_gate)
        {
            if (!_hasNew || _disposed) return false;
            (_front, _pending) = (_pending, _front);
            _hasNew = false;
            // Okuma tek bir kopyalamadır (~1 ms); boyut değişimiyle yarışmaması için kilit içinde yapılır.
            reader((IntPtr)_buffers[_front], _width, _height);
            return true;
        }
    }

    public delegate void FrameReader(IntPtr bgra, int width, int height);

    private void Free()
    {
        for (var i = 0; i < 3; i++)
        {
            if (_buffers[i] != null) NativeMemory.AlignedFree(_buffers[i]);
            _buffers[i] = null;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            Free();
        }
    }
}

/// <summary>Son çare kodlayıcı: H.264 bulunmayan sistemlerde (Windows N sürümleri) her kareyi JPEG gönderir.</summary>
public sealed class JpegEncoder : IVideoEncoder
{
    private readonly int _width;
    private readonly int _height;
    private readonly EncoderParameters _parameters;
    private readonly ImageCodecInfo _codec = ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);
    private readonly MemoryStream _stream = new();
    private long _outputFrames;

    public byte Codec => Session.Frame.CodecJpeg;
    public string Name => "JPEG";
    public long OutputFrames => _outputFrames;

    public JpegEncoder(int width, int height, int quality)
    {
        _width = width;
        _height = height;
        _parameters = new EncoderParameters(1);
        _parameters.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, (long)quality);
    }

    public void Encode(IntPtr bgra, int stride, long timestamp100ns, EncodedFrameHandler output)
    {
        using var bitmap = new Bitmap(_width, _height, stride, PixelFormat.Format32bppRgb, bgra);
        _stream.SetLength(0);
        bitmap.Save(_stream, _codec, _parameters);
        _outputFrames++;
        output(_stream.GetBuffer().AsSpan(0, (int)_stream.Length), true);
    }

    public void EncodeRepeat(long timestamp100ns, EncodedFrameHandler output)
    {
    }

    public void Dispose() => _parameters.Dispose();
}

public static unsafe class JpegDecoder
{
    public static void Decode(ReadOnlyMemory<byte> data, int width, int height, FrameExchange exchange)
    {
        using var stream = new MemoryStream(data.ToArray(), false);
        using var bitmap = new Bitmap(stream);
        var locked = bitmap.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            var target = exchange.BeginWrite(width, height);
            for (var row = 0; row < height; row++)
                Buffer.MemoryCopy((byte*)locked.Scan0 + row * locked.Stride, target + row * width * 4, width * 4L, width * 4L);
            exchange.CommitWrite();
        }
        finally
        {
            bitmap.UnlockBits(locked);
        }
    }
}
