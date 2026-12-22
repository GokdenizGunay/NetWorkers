using System.Runtime.InteropServices;
using NetWorkers.Core;

namespace NetWorkers.Media;

/// <summary>
/// Pardus'tan Windows'a giden görüntü için H.264 kodlayıcı (OpenH264, pakete gömülü <c>libopenh264.so.7</c>). "Ekran içeriği"
/// kipinde çalışır: kareler arası sıkıştırma sayesinde yalnızca değişen bölgeler bit harcar, JPEG'e göre kare başına çok daha
/// az veri ve işlemci gerekir. Windows izleyicisi H.264'ü zaten çözer (codec baytı 1). B karesi yoktur; ilk kare anahtar
/// karedir, sonrası P karesidir (bağlantı TCP olduğundan kayıp olmaz).
/// </summary>
public sealed unsafe class H264Encoder : IDisposable
{
    // codec_app_def.h
    private const int ScreenContentRealTime = 1; // EUsageType
    private const int RcBitrateMode = 1; // RC_MODES
    private const int VideoFormatI420 = 23; // EVideoFormatType
    private const int OptionRcFrameSkip = 9; // ENCODER_OPTION_RC_FRAME_SKIP
    private const int FrameTypeIdr = 1, FrameTypeI = 2, FrameTypeSkip = 4;
    private const int MaxLayers = 128; // MAX_LAYER_NUM_OF_FRAME

    private static delegate* unmanaged<IntPtr*, int> _create;
    private static delegate* unmanaged<IntPtr, void> _destroy;
    private static readonly object LoadGate = new();
    private static bool _loaded, _loadTried;

    private IntPtr _encoder;
    private readonly IntPtr* _vtable;
    private readonly int _width, _height;
    private readonly byte* _yuv;
    private readonly FrameBsInfo* _info;
    private long _timestamp;

    public const string Name = "H.264 (OpenH264, Pardus)";

    public int Width => _width;
    public int Height => _height;

    private H264Encoder(IntPtr encoder, int width, int height, int bitrate, float fps, int rcMode)
    {
        if (sizeof(LayerBsInfo) != 40 || sizeof(FrameBsInfo) != 5144) throw new PlatformNotSupportedException("Beklenmeyen OpenH264 yapı düzeni");
        _encoder = encoder;
        _vtable = *(IntPtr**)encoder;
        _width = width;
        _height = height;
        var param = new EncParamBase
        {
            UsageType = ScreenContentRealTime,
            PicWidth = width,
            PicHeight = height,
            TargetBitrate = bitrate,
            RcMode = rcMode,
            MaxFrameRate = fps,
        };
        var initialize = (delegate* unmanaged<IntPtr, EncParamBase*, int>)_vtable[0];
        var rc = initialize(encoder, &param);
        if (rc != 0) throw new InvalidOperationException($"OpenH264 kodlayıcı başlatılamadı ({rc})");
        // Bit hızı aşılınca kare atlanmasın: atlanan son kare, ekran durunca destekçide eski görüntü bırakır.
        var skip = (byte)0;
        var setOption = (delegate* unmanaged<IntPtr, int, void*, int>)_vtable[7];
        setOption(encoder, OptionRcFrameSkip, &skip);

        _yuv = (byte*)NativeMemory.AlignedAlloc((nuint)(width * height * 3 / 2), 64);
        _info = (FrameBsInfo*)NativeMemory.AllocZeroed((nuint)sizeof(FrameBsInfo));
    }

    /// <summary>OpenH264 yoksa ya da başlatılamazsa null (çağıran JPEG'e döner).</summary>
    public static H264Encoder? TryCreate(int width, int height, int bitrate, float fps) => TryCreate(width, height, bitrate, fps, RcBitrateMode);

    internal static H264Encoder? TryCreate(int width, int height, int bitrate, float fps, int rcMode)
    {
        if (!Load()) return null;
        IntPtr encoder;
        if (_create(&encoder) != 0 || encoder == IntPtr.Zero) return null;
        try
        {
            return new H264Encoder(encoder, width, height, bitrate, fps, rcMode);
        }
        catch (Exception ex)
        {
            Log.Error("H.264 kodlayıcı açılamadı", ex);
            _destroy(encoder);
            return null;
        }
    }

    private static bool Load()
    {
        lock (LoadGate)
        {
            if (_loaded) return true;
            if (_loadTried) return false;
            _loadTried = true;
            var lib = OpenH264Library.Handle;
            if (lib == IntPtr.Zero ||
                !NativeLibrary.TryGetExport(lib, "WelsCreateSVCEncoder", out var create) ||
                !NativeLibrary.TryGetExport(lib, "WelsDestroySVCEncoder", out var destroy))
            {
                Log.Error("OpenH264 kodlayıcısı bulunamadı; görüntü JPEG ile gönderilecek");
                return false;
            }
            _create = (delegate* unmanaged<IntPtr*, int>)create;
            _destroy = (delegate* unmanaged<IntPtr, void>)destroy;
            _loaded = true;
            return true;
        }
    }

    /// <summary>
    /// Kodlayıcı boyutundaki BGRA kareyi kodlar. Çıktı (Annex-B, tüm NAL birimleri art arda) <paramref name="output"/> ile verilir;
    /// kodlayıcı kareyi atlarsa çağrılmaz ve false döner.
    /// </summary>
    public bool Encode(byte* bgra, int stride, EncodedFrameHandler output)
    {
        ObjectDisposedException.ThrowIf(_encoder == IntPtr.Zero, this);
        var ySize = _width * _height;
        var y = _yuv;
        var u = _yuv + ySize;
        var v = u + ySize / 4;
        ColorConvert.BgraToI420(bgra, stride, _width, _height, y, u, v);

        var picture = new SourcePicture
        {
            ColorFormat = VideoFormatI420,
            PicWidth = _width,
            PicHeight = _height,
            TimeStamp = _timestamp,
        };
        picture.Stride[0] = _width;
        picture.Stride[1] = _width / 2;
        picture.Stride[2] = _width / 2;
        picture.Data0 = (IntPtr)y;
        picture.Data1 = (IntPtr)u;
        picture.Data2 = (IntPtr)v;
        _timestamp += 33;

        NativeMemory.Clear(_info, (nuint)sizeof(FrameBsInfo));
        var encode = (delegate* unmanaged<IntPtr, SourcePicture*, FrameBsInfo*, int>)_vtable[4];
        var rc = encode(_encoder, &picture, _info);
        if (rc != 0) throw new InvalidOperationException($"H.264 kodlanamadı ({rc})");
        if (_info->FrameType == FrameTypeSkip || _info->LayerNum <= 0) return false;

        // Katmanların NAL'ları kodlayıcının iç arabelleğinde art arda durur; yine de katman katman toplanır.
        var total = 0;
        var layers = Math.Min(_info->LayerNum, MaxLayers);
        var layer = (LayerBsInfo*)_info->Layers;
        for (var i = 0; i < layers; i++)
        {
            for (var n = 0; n < layer[i].NalCount; n++) total += layer[i].NalLengthInByte[n];
        }
        if (total <= 0) return false;
        var buffer = _scratch.Length >= total ? _scratch : _scratch = new byte[total * 2];
        var offset = 0;
        for (var i = 0; i < layers; i++)
        {
            var size = 0;
            for (var n = 0; n < layer[i].NalCount; n++) size += layer[i].NalLengthInByte[n];
            new ReadOnlySpan<byte>(layer[i].BsBuf, size).CopyTo(buffer.AsSpan(offset));
            offset += size;
        }
        var key = _info->FrameType is FrameTypeIdr or FrameTypeI;
        output(buffer.AsSpan(0, total), key);
        return true;
    }

    private byte[] _scratch = new byte[256 * 1024];

    /// <summary>
    /// Bir sonraki kare anahtar kare (IDR) olur. "Ekran içeriği" kipi çok küçük farkları değişmemiş sayıp atlayabildiği için
    /// hareket bitince bir anahtar kare, kapanan pencerelerin silik izlerini temizler.
    /// </summary>
    public void ForceKeyFrame()
    {
        ObjectDisposedException.ThrowIf(_encoder == IntPtr.Zero, this);
        var force = (delegate* unmanaged<IntPtr, byte, int>)_vtable[6]; // ForceIntraFrame(bool bIDR)
        force(_encoder, 1);
    }

    public void Dispose()
    {
        if (_encoder == IntPtr.Zero) return;
        var uninitialize = (delegate* unmanaged<IntPtr, int>)_vtable[3];
        uninitialize(_encoder);
        _destroy(_encoder);
        _encoder = IntPtr.Zero;
        NativeMemory.AlignedFree(_yuv);
        NativeMemory.Free(_info);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EncParamBase
    {
        public int UsageType;
        public int PicWidth;
        public int PicHeight;
        public int TargetBitrate;
        public int RcMode;
        public float MaxFrameRate;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SourcePicture
    {
        public int ColorFormat;
        public fixed int Stride[4];
        public IntPtr Data0, Data1, Data2, Data3;
        public int PicWidth;
        public int PicHeight;
        public long TimeStamp;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LayerBsInfo
    {
        public byte TemporalId;
        public byte SpatialId;
        public byte QualityId;
        public int FrameType;
        public byte LayerType;
        public int SubSeqId;
        public int NalCount;
        public int* NalLengthInByte;
        public byte* BsBuf;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FrameBsInfo
    {
        public int LayerNum;
        private int _alignment; // sLayerInfo 8 bayt sınırında başlar
        public fixed byte Layers[MaxLayers * 40]; // SLayerBSInfo[128]; 64 bitte 40 bayt, 8 bayt hizalı
        public int FrameType;
        public int FrameSizeInBytes;
        public long TimeStamp;
    }
}

/// <summary>Kodlanmış kare: Annex-B veri ve anahtar kare olup olmadığı.</summary>
public delegate void EncodedFrameHandler(ReadOnlySpan<byte> data, bool isKeyFrame);
