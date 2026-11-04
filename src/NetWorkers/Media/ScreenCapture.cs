using System.Runtime.InteropServices;
using NetWorkers.Core;
using SharpGen.Runtime;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace NetWorkers.Media;

public enum CaptureResult
{
    /// <summary>Yeni kare hazır: <see cref="IScreenCapture.Data"/> geçerli.</summary>
    NewFrame,
    /// <summary>Süre içinde ekranda değişiklik olmadı.</summary>
    NoChange,
    /// <summary>Yakalama kaybedildi (çözünürlük değişti, UAC/kilit ekranı); yeniden oluşturulmalı.</summary>
    Lost,
}

public interface IScreenCapture : IDisposable
{
    int Width { get; }
    int Height { get; }
    /// <summary>Son karenin BGRA verisi; bir sonraki <see cref="Acquire"/> çağrısına kadar geçerli.</summary>
    IntPtr Data { get; }
    int Stride { get; }
    string Name { get; }
    CaptureResult Acquire(int timeoutMs);
}

/// <summary>
/// DXGI Desktop Duplication: GPU'daki masaüstü görüntüsünü doğrudan alır, ekran değişmedikçe CPU harcamaz. İmleç
/// karede yer almaz; ayrı gönderilir (<see cref="CursorTracker"/>).
/// </summary>
public sealed class DxgiCapture : IScreenCapture
{
    private readonly ID3D11Device _device;
    private readonly ID3D11DeviceContext _context;
    private readonly IDXGIOutputDuplication _duplication;
    private readonly ID3D11Texture2D _staging;
    private bool _mapped;
    private bool _hasFrame;
    private IntPtr _data;
    private int _stride;

    public int Width { get; }
    public int Height { get; }
    public IntPtr Data => _data;
    public int Stride => _stride;
    public string Name => "DXGI";

    public DxgiCapture(MonitorInfo monitor)
    {
        using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
        IDXGIAdapter1? adapter = null;
        IDXGIOutput? output = null;
        for (uint a = 0; output == null && factory.EnumAdapters1(a, out var candidate).Success; a++)
        {
            for (uint o = 0; candidate.EnumOutputs(o, out var candidateOutput).Success; o++)
            {
                if (candidateOutput.Description.DeviceName == monitor.DeviceName)
                {
                    adapter = candidate;
                    output = candidateOutput;
                    break;
                }
                candidateOutput.Dispose();
            }
            if (output == null) candidate.Dispose();
        }
        if (output == null || adapter == null) throw new InvalidOperationException("Ekran bağdaştırıcıda bulunamadı: " + monitor.DeviceName);

        using (adapter)
        using (output)
        {
            // Döndürülmüş ekranda kare döndürülmemiş gelir; bu durumda GDI yakalama kullanılır.
            if (output.Description.Rotation is not (ModeRotation.Identity or ModeRotation.Unspecified))
                throw new NotSupportedException("Döndürülmüş ekran");

            D3D11.D3D11CreateDevice(adapter, DriverType.Unknown, DeviceCreationFlags.BgraSupport,
                [FeatureLevel.Level_11_0, FeatureLevel.Level_10_1, FeatureLevel.Level_10_0], out _device!, out _context!).CheckError();
            using var output1 = output.QueryInterface<IDXGIOutput1>();
            _duplication = output1.DuplicateOutput(_device);
        }

        var desc = _duplication.Description.ModeDescription;
        Width = (int)desc.Width;
        Height = (int)desc.Height;
        _staging = _device.CreateTexture2D(new Texture2DDescription
        {
            Width = (uint)Width,
            Height = (uint)Height,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Staging,
            CPUAccessFlags = CpuAccessFlags.Read,
        });
    }

    public CaptureResult Acquire(int timeoutMs)
    {
        var result = _duplication.AcquireNextFrame((uint)Math.Max(0, timeoutMs), out var info, out var resource);
        if (result.Code == Vortice.DXGI.ResultCode.WaitTimeout.Code) return CaptureResult.NoChange;
        if (result.Failure) return CaptureResult.Lost;

        try
        {
            using (resource)
            {
                // Yalnızca imleç hareket ettiyse kare değişmemiştir. İlk kare her zaman alınır: ekran tamamen durgunken bağlanan
                // destekçi de görüntüyü görmeli.
                if (info.LastPresentTime == 0 && _hasFrame) return CaptureResult.NoChange;
                using var texture = resource!.QueryInterface<ID3D11Texture2D>();
                Unmap();
                _context.CopyResource(_staging, texture);
                _hasFrame = true;
            }
        }
        catch (SharpGenException ex)
        {
            Log.Info("Kare kopyalanamadı: " + ex.Message);
            return CaptureResult.Lost;
        }
        finally
        {
            try
            {
                _duplication.ReleaseFrame();
            }
            catch (SharpGenException)
            {
            }
        }

        var mapped = _context.Map(_staging, 0, MapMode.Read);
        _mapped = true;
        _data = mapped.DataPointer;
        _stride = (int)mapped.RowPitch;
        return CaptureResult.NewFrame;
    }

    private void Unmap()
    {
        if (!_mapped) return;
        _context.Unmap(_staging, 0);
        _mapped = false;
    }

    public void Dispose()
    {
        Unmap();
        _staging.Dispose();
        _duplication.Dispose();
        _context.Dispose();
        _device.Dispose();
    }
}

/// <summary>
/// GDI BitBlt yakalama: DXGI kullanılamadığında (uzak masaüstü oturumu, döndürülmüş ekran, bazı sürücüler). Daha yavaştır;
/// değişmeyen kareler karşılaştırılarak gönderilmez.
/// </summary>
public sealed unsafe class GdiCapture : IScreenCapture
{
    private const int FrameIntervalMs = 40;
    private readonly MonitorInfo _monitor;
    private readonly IntPtr _screenDc;
    private readonly IntPtr _memDc;
    private readonly IntPtr _bitmap;
    private readonly IntPtr _previousBitmap;
    private readonly byte* _bits;
    private readonly byte[] _previous;
    private long _lastCapture;

    public int Width => _monitor.Width;
    public int Height => _monitor.Height;
    public IntPtr Data => (IntPtr)_bits;
    public int Stride => Width * 4;
    public string Name => "GDI";

    public GdiCapture(MonitorInfo monitor)
    {
        _monitor = monitor;
        _screenDc = GetDC(IntPtr.Zero);
        _memDc = CreateCompatibleDC(_screenDc);
        var info = new BitmapInfoHeader
        {
            Size = Marshal.SizeOf<BitmapInfoHeader>(),
            Width = monitor.Width,
            Height = -monitor.Height, // üstten alta
            Planes = 1,
            BitCount = 32,
        };
        _bitmap = CreateDIBSection(_screenDc, ref info, 0, out var bits, IntPtr.Zero, 0);
        if (_bitmap == IntPtr.Zero) throw new InvalidOperationException("Ekran yakalama belleği ayrılamadı");
        _bits = (byte*)bits;
        _previousBitmap = SelectObject(_memDc, _bitmap);
        _previous = new byte[monitor.Width * monitor.Height * 4];
    }

    public CaptureResult Acquire(int timeoutMs)
    {
        var wait = FrameIntervalMs - (Environment.TickCount64 - _lastCapture);
        if (wait > 0) Thread.Sleep((int)wait);
        _lastCapture = Environment.TickCount64;

        if (!BitBlt(_memDc, 0, 0, Width, Height, _screenDc, _monitor.X, _monitor.Y, 0x00CC0020 /* SRCCOPY */))
            return CaptureResult.Lost;
        var current = new ReadOnlySpan<byte>(_bits, _previous.Length);
        if (current.SequenceEqual(_previous)) return CaptureResult.NoChange;
        current.CopyTo(_previous);
        return CaptureResult.NewFrame;
    }

    public void Dispose()
    {
        SelectObject(_memDc, _previousBitmap);
        DeleteObject(_bitmap);
        DeleteDC(_memDc);
        ReleaseDC(IntPtr.Zero, _screenDc);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeader
    {
        public int Size, Width, Height;
        public short Planes, BitCount;
        public int Compression, SizeImage, XPels, YPels, ClrUsed, ClrImportant;
    }

    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hwnd, IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateDIBSection(IntPtr hdc, ref BitmapInfoHeader info, uint usage, out IntPtr bits, IntPtr section, uint offset);
    [DllImport("gdi32.dll")] private static extern bool BitBlt(IntPtr dest, int x, int y, int w, int h, IntPtr src, int sx, int sy, uint rop);
}

public static class ScreenCaptureFactory
{
    /// <summary>Önce DXGI, olmazsa GDI. Güvenli masaüstündeyken ikisi de başarısız olabilir.</summary>
    public static IScreenCapture Create(MonitorInfo monitor)
    {
        try
        {
            return new DxgiCapture(monitor);
        }
        catch (Exception ex)
        {
            Log.Info("DXGI yakalama kullanılamıyor: " + ex.Message);
        }
        return new GdiCapture(monitor);
    }
}
