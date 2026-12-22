using System.Runtime.InteropServices;

namespace NetWorkers.Media;

/// <summary>Okunan karenin BGRA verisi; geri çağırım süresince geçerlidir.</summary>
public unsafe delegate void FrameReader(byte* data, int width, int height, int stride);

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

    public int Width
    {
        get
        {
            lock (_gate) return _width;
        }
    }

    public int Height
    {
        get
        {
            lock (_gate) return _height;
        }
    }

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
            if (_disposed) return;
            (_back, _pending) = (_pending, _back);
            _hasNew = true;
        }
        FramePublished?.Invoke();
    }

    /// <summary>Yeni kare varsa okur. Geri çağırım süresince arabellek yazan taraftan güvendedir.</summary>
    public bool TryRead(FrameReader reader)
    {
        byte* buffer;
        int width, height;
        lock (_gate)
        {
            if (_disposed || !_hasNew) return false;
            (_front, _pending) = (_pending, _front);
            _hasNew = false;
            buffer = _buffers[_front];
            width = _width;
            height = _height;
            // Okuma sırasında yazan taraf yalnızca _back'e yazar; _front'a dokunmaz.
            reader(buffer, width, height, width * 4);
        }
        return true;
    }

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
