using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using NetWorkers.Core;

namespace NetWorkers.Media;

/// <summary>
/// Windows'tan gelen H.264 görüntüyü OpenH264 ile çözer. Kütüphane pakete gömülüdür (Debian'ın derlediği libopenh264.so.7,
/// BSD-2); ek paket ya da internet gerekmez. Windows kodlayıcısı yüksek profil (CABAC, 8x8 dönüşüm), B karesiz ve
/// aşamalı (progressive) akış üretir; OpenH264 bunu çözer. "Gecikmesiz" çözme ile her girdi hemen bir kare verir.
/// </summary>
public sealed unsafe class H264Decoder : IDisposable
{
    private static IntPtr _library;
    private static delegate* unmanaged<IntPtr*, int> _create;
    private static delegate* unmanaged<IntPtr, void> _destroy;
    private static readonly object LoadGate = new();
    private static bool _loadTried;

    private IntPtr _decoder;
    private readonly IntPtr* _vtable;

    private H264Decoder(IntPtr decoder)
    {
        _decoder = decoder;
        _vtable = *(IntPtr**)decoder;
        var param = new DecodingParam
        {
            TargetDqLayer = 0xFF,
            EcActiveIdc = 0, // hata gizleme kapalı: TCP üzerinde kayıp yok, bozuk kare gösterilmesin
            VideoPropertySize = 8,
            VideoBsType = 0, // AVC
        };
        var initialize = (delegate* unmanaged<IntPtr, DecodingParam*, int>)_vtable[0];
        if (initialize(decoder, &param) != 0) throw new InvalidOperationException("OpenH264 başlatılamadı");
    }

    /// <summary>Kütüphane yüklenemezse null.</summary>
    public static H264Decoder? TryCreate()
    {
        if (!Load()) return null;
        IntPtr decoder;
        if (_create(&decoder) != 0 || decoder == IntPtr.Zero) return null;
        try
        {
            return new H264Decoder(decoder);
        }
        catch (Exception ex)
        {
            Log.Error("H.264 çözücü açılamadı", ex);
            _destroy(decoder);
            return null;
        }
    }

    private static bool Load()
    {
        lock (LoadGate)
        {
            if (_library != IntPtr.Zero) return true;
            if (_loadTried) return false;
            _loadTried = true;
            var lib = OpenH264Library.Handle;
            if (lib != IntPtr.Zero &&
                NativeLibrary.TryGetExport(lib, "WelsCreateDecoder", out var create) &&
                NativeLibrary.TryGetExport(lib, "WelsDestroyDecoder", out var destroy))
            {
                _library = lib;
                _create = (delegate* unmanaged<IntPtr*, int>)create;
                _destroy = (delegate* unmanaged<IntPtr, void>)destroy;
                return true;
            }
            Log.Error("OpenH264 çözücüsü bulunamadı");
            return false;
        }
    }

    /// <summary>Bir kodlanmış kareyi (Annex-B) çözer; çıkan kareyi <paramref name="exchange"/> ile yayımlar.</summary>
    public void Decode(ReadOnlySpan<byte> data, int width, int height, FrameExchange exchange)
    {
        ObjectDisposedException.ThrowIf(_decoder == IntPtr.Zero, this);
        var decode = (delegate* unmanaged<IntPtr, byte*, int, byte**, BufferInfo*, int>)_vtable[3]; // DecodeFrameNoDelay
        var planes = stackalloc byte*[3];
        BufferInfo info;
        int state;
        fixed (byte* src = data)
        {
            info = default;
            planes[0] = planes[1] = planes[2] = null;
            state = decode(_decoder, src, data.Length, planes, &info);
        }
        // dsErrorFree = 0. Hata durumunda bir sonraki anahtar kareye kadar kare gösterilmez.
        if (info.BufferStatus != 1 || planes[0] == null)
        {
            if (state != 0) throw new InvalidDataException($"H.264 karesi çözülemedi (durum 0x{state:X})");
            return;
        }
        var w = Math.Min(info.Width, width);
        var h = Math.Min(info.Height, height);
        if (w <= 0 || h <= 0) return;
        var target = exchange.BeginWrite(w, h);
        ColorConvert.I420ToBgra(planes[0], info.StrideY, planes[1], planes[2], info.StrideUv, w, h, target, w * 4);
        exchange.CommitWrite();
    }

    public void Dispose()
    {
        if (_decoder == IntPtr.Zero) return;
        var uninitialize = (delegate* unmanaged<IntPtr, int>)_vtable[1];
        uninitialize(_decoder);
        _destroy(_decoder);
        _decoder = IntPtr.Zero;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DecodingParam
    {
        public IntPtr FileNameRestructed;
        public uint CpuLoad;
        public byte TargetDqLayer;
        public int EcActiveIdc;
        public byte ParseOnly;
        public uint VideoPropertySize;
        public int VideoBsType;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BufferInfo
    {
        public int BufferStatus;
        public ulong InBsTimeStamp;
        public ulong OutYuvTimeStamp;
        public int Width;
        public int Height;
        public int Format;
        public int StrideY;
        public int StrideUv;
        // pDst[3]
        public IntPtr Dst0, Dst1, Dst2;
    }
}

/// <summary>Pakete gömülü OpenH264 kütüphanesi (çözücü ve kodlayıcı aynı dosyada). Bir kez yüklenir.</summary>
internal static class OpenH264Library
{
    private static readonly Lazy<IntPtr> Loaded = new(LoadLibrary);

    public static IntPtr Handle => Loaded.Value;

    private static IntPtr LoadLibrary()
    {
        var candidates = OperatingSystem.IsWindows()
            ? new[] { Path.Combine(AppContext.BaseDirectory, "openh264.dll"), "openh264.dll" }
            : new[]
            {
                Path.Combine(AppContext.BaseDirectory, "libopenh264.so.7"),
                "/usr/lib/networkers/libopenh264.so.7",
                "libopenh264.so.7",
                "libopenh264.so.8",
            };
        foreach (var name in candidates)
        {
            if (!NativeLibrary.TryLoad(name, out var lib)) continue;
            if (NativeLibrary.TryGetExport(lib, "WelsCreateDecoder", out _))
            {
                Log.Info("OpenH264: " + name);
                return lib;
            }
            NativeLibrary.Free(lib);
        }
        Log.Error("OpenH264 kütüphanesi bulunamadı");
        return IntPtr.Zero;
    }
}

/// <summary>YUV → BGRA (BT.709, sınırlı aralık; Windows kodlayıcısıyla aynı katsayılar).</summary>
public static unsafe class ColorConvert
{
    public static void I420ToBgra(byte* y, int yStride, byte* u, byte* v, int uvStride, int width, int height, byte* bgra, int bgraStride)
    {
        var bands = Math.Clamp(Environment.ProcessorCount, 1, 8);
        var rowsPerBand = ((height + bands - 1) / bands + 1) & ~1;
        Parallel.For(0, bands, band =>
        {
            var start = band * rowsPerBand;
            var end = Math.Min(height, start + rowsPerBand);
            for (var row = start; row < end; row++)
            {
                var srcY = y + row * yStride;
                var srcU = u + row / 2 * uvStride;
                var srcV = v + row / 2 * uvStride;
                var dst = bgra + row * bgraStride;
                for (var x = 0; x < width; x++)
                {
                    var c = 74 * (srcY[x] - 16);
                    var cu = srcU[x >> 1] - 128;
                    var cv = srcV[x >> 1] - 128;
                    dst[x * 4] = Clamp((c + 135 * cu + 32) >> 6);
                    dst[x * 4 + 1] = Clamp((c - 14 * cu - 34 * cv + 32) >> 6);
                    dst[x * 4 + 2] = Clamp((c + 115 * cv + 32) >> 6);
                    dst[x * 4 + 3] = 255;
                }
            }
        });
    }

    /// <summary>
    /// BGRA → I420 (BT.709, sınırlı aralık): çözücü tarafındaki dönüşümün tersi; Windows izleyicisi de aynı katsayıları kullanır.
    /// Renk (U/V) 2×2 piksel ortalamasından alınır. Genişlik ve yükseklik çift olmalıdır.
    /// </summary>
    public static void BgraToI420(byte* bgra, int stride, int width, int height, byte* y, byte* u, byte* v)
    {
        var pairs = height / 2;
        var bands = Math.Clamp(Environment.ProcessorCount, 1, 8);
        var pairsPerBand = (pairs + bands - 1) / bands;
        var chromaWidth = width / 2;
        Parallel.For(0, bands, band =>
        {
            var start = band * pairsPerBand;
            var end = Math.Min(pairs, start + pairsPerBand);
            for (var pair = start; pair < end; pair++)
            {
                var row0 = bgra + (long)pair * 2 * stride;
                var row1 = row0 + stride;
                var y0 = y + (long)pair * 2 * width;
                var y1 = y0 + width;
                var uRow = u + (long)pair * chromaWidth;
                var vRow = v + (long)pair * chromaWidth;
                for (var cx = 0; cx < chromaWidth; cx++)
                {
                    var p00 = row0 + cx * 8;
                    var p01 = p00 + 4;
                    var p10 = row1 + cx * 8;
                    var p11 = p10 + 4;
                    y0[cx * 2] = Luma(p00);
                    y0[cx * 2 + 1] = Luma(p01);
                    y1[cx * 2] = Luma(p10);
                    y1[cx * 2 + 1] = Luma(p11);
                    var b = p00[0] + p01[0] + p10[0] + p11[0];
                    var g = p00[1] + p01[1] + p10[1] + p11[1];
                    var r = p00[2] + p01[2] + p10[2] + p11[2];
                    // Toplamlar 4 pikselin toplamı: katsayılar 256 ile, sonuç 1024'e bölünür.
                    uRow[cx] = Clamp(((-26 * r - 87 * g + 112 * b + 512) >> 10) + 128);
                    vRow[cx] = Clamp(((112 * r - 102 * g - 10 * b + 512) >> 10) + 128);
                }
            }
        });
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte Luma(byte* p) => (byte)(((47 * p[2] + 157 * p[1] + 16 * p[0] + 128) >> 8) + 16);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte Clamp(int value) => (byte)(value < 0 ? 0 : value > 255 ? 255 : value);
}
