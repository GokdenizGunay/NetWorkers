using System.Runtime.InteropServices;
using NetWorkers.Core;
using NetWorkers.Media;

namespace NetWorkers.Platform.X11;

/// <summary>
/// X11 ekran yakalama. MIT-SHM varsa görüntü X sunucusundan paylaşımlı belleğe kopyalanır (1080p için birkaç ms); yoksa
/// XGetImage kullanılır. Yeni görüntü bir öncekiyle karşılaştırılır: ekran değişmediyse kare üretilmez, ağ ve kodlayıcı boşta kalır.
/// </summary>
internal sealed unsafe class X11Capture : IScreenCapture
{
    private readonly IntPtr _display;
    private readonly IntPtr _root;
    private readonly MonitorInfo _monitor;
    private readonly bool _shm;
    private XShmSegmentInfo* _shmInfo;
    private IntPtr _image;
    private readonly byte* _published;
    private readonly X11ExclusionPainter _exclusions;
    private bool _hasPublished;

    public string Name => _shm ? "X11 (MIT-SHM)" : "X11";
    public int Width { get; }
    public int Height { get; }
    public int Stride { get; }
    public IntPtr Data => (IntPtr)_published;

    public X11Capture(MonitorInfo monitor)
    {
        _monitor = monitor;
        _display = Xlib.Open();
        if (_display == IntPtr.Zero) throw new InvalidOperationException("X sunucusuna bağlanılamadı");
        var screen = Xlib.XDefaultScreen(_display);
        _root = Xlib.XRootWindow(_display, screen);
        _exclusions = new X11ExclusionPainter(_display, _root);
        Width = monitor.Width;
        Height = monitor.Height;
        Stride = Width * 4;

        try
        {
            _shm = Xlib.XShmQueryExtension(_display) && CreateShm(screen);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            _shm = false;
        }
        if (!_shm) Log.Info("MIT-SHM kullanılamıyor; XGetImage ile yakalanıyor.");
        _published = (byte*)NativeMemory.AlignedAlloc((nuint)(Stride * Height), 64);
    }

    private bool CreateShm(int screen)
    {
        var depth = Xlib.XDefaultDepth(_display, screen);
        if (depth is not (24 or 32)) return false;
        _shmInfo = (XShmSegmentInfo*)NativeMemory.AllocZeroed((nuint)sizeof(XShmSegmentInfo));
        _image = Xlib.XShmCreateImage(_display, Xlib.XDefaultVisual(_display, screen), (uint)depth, Xlib.ZPixmap, IntPtr.Zero, _shmInfo, (uint)Width, (uint)Height);
        if (_image == IntPtr.Zero) return FailShm();
        var header = (XImageHeader*)_image;
        if (header->BitsPerPixel != 32 || header->BytesPerLine != Width * 4) return FailShm();
        var id = Xlib.shmget(Xlib.IpcPrivate, (nuint)(header->BytesPerLine * Height), Xlib.IpcCreat | 0x180 /* 0600 */);
        if (id < 0) return FailShm();
        _shmInfo->ShmId = id;
        _shmInfo->ShmAddr = Xlib.shmat(id, IntPtr.Zero, 0);
        if (_shmInfo->ShmAddr == new IntPtr(-1))
        {
            Xlib.shmctl(id, Xlib.IpcRmid, IntPtr.Zero);
            _shmInfo->ShmAddr = IntPtr.Zero;
            return FailShm();
        }
        header->Data = _shmInfo->ShmAddr;
        _shmInfo->ReadOnly = 0;
        Xlib.LastErrorCode = 0;
        var attached = Xlib.XShmAttach(_display, _shmInfo);
        Xlib.XSync(_display, false);
        // Segment hemen silinmek üzere işaretlenir: süreç beklenmedik biçimde kapansa da bellek sızmaz.
        Xlib.shmctl(id, Xlib.IpcRmid, IntPtr.Zero);
        if (!attached || Xlib.LastErrorCode != 0)
        {
            // Uzak X (ör. ssh -X) paylaşımlı belleğe erişemez.
            Xlib.shmdt(_shmInfo->ShmAddr);
            _shmInfo->ShmAddr = IntPtr.Zero;
            return FailShm();
        }
        return true;
    }

    private bool FailShm()
    {
        if (_image != IntPtr.Zero)
        {
            ((XImageHeader*)_image)->Data = IntPtr.Zero;
            Xlib.XDestroyImage(_image);
            _image = IntPtr.Zero;
        }
        if (_shmInfo != null)
        {
            NativeMemory.Free(_shmInfo);
            _shmInfo = null;
        }
        return false;
    }

    public CaptureResult Acquire(int timeoutMs)
    {
        byte* source;
        int sourceStride;
        IntPtr fallback = IntPtr.Zero;
        Xlib.LastErrorCode = 0;
        Media.StreamStats.Poll();
        var t0 = Media.StreamStats.Now;
        if (_shm)
        {
            if (!Xlib.XShmGetImage(_display, _root, _image, _monitor.X, _monitor.Y, Xlib.AllPlanes) || Xlib.LastErrorCode != 0)
                return CaptureResult.Lost;
            var header = (XImageHeader*)_image;
            source = (byte*)header->Data;
            sourceStride = header->BytesPerLine;
        }
        else
        {
            fallback = Xlib.XGetImage(_display, _root, _monitor.X, _monitor.Y, (uint)Width, (uint)Height, Xlib.AllPlanes, Xlib.ZPixmap);
            if (fallback == IntPtr.Zero) return CaptureResult.Lost;
            var header = (XImageHeader*)fallback;
            if (header->BitsPerPixel != 32)
            {
                Xlib.XDestroyImage(fallback);
                throw new NotSupportedException("Yalnızca 24/32 bit renkli ekranlar desteklenir");
            }
            source = (byte*)header->Data;
            sourceStride = header->BytesPerLine;
        }

        Media.StreamStats.Add(Media.StreamStats.Stage.Grab, t0);
        try
        {
            var t1 = Media.StreamStats.Now;
            // Panel, çerçeve ve sohbet destekçinin görüntüsüne girmesin: kapladıkları alan altlarındaki içerikle yeniden çizilir.
            try
            {
                _exclusions.Paint(source, sourceStride, _monitor.X, _monitor.Y, Width, Height);
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
            {
            }
            Media.StreamStats.Add(Media.StreamStats.Stage.Exclusion, t1);
            var t2 = Media.StreamStats.Now;
            var rowBytes = Width * 4;
            var changed = !_hasPublished;
            for (var y = 0; y < Height; y++)
            {
                var src = new ReadOnlySpan<byte>(source + (long)y * sourceStride, rowBytes);
                var dst = new Span<byte>(_published + (long)y * Stride, rowBytes);
                if (!changed && src.SequenceEqual(dst)) continue;
                changed = true;
                src.CopyTo(dst);
            }
            Media.StreamStats.Add(Media.StreamStats.Stage.Compare, t2);
            if (!changed)
            {
                Thread.Sleep(Math.Max(1, timeoutMs));
                return CaptureResult.Timeout;
            }
            _hasPublished = true;
            return CaptureResult.NewFrame;
        }
        finally
        {
            if (fallback != IntPtr.Zero) Xlib.XDestroyImage(fallback);
        }
    }

    public void Dispose()
    {
        if (_shm && _shmInfo != null)
        {
            Xlib.XShmDetach(_display, _shmInfo);
            Xlib.XSync(_display, false);
            Xlib.shmdt(_shmInfo->ShmAddr);
            FailShm();
        }
        Xlib.Close(_display);
        NativeMemory.AlignedFree(_published);
    }
}
