using System.Runtime.InteropServices;
using NetWorkers.Core;
using SharpGen.Runtime;
using Vortice.MediaFoundation;

namespace NetWorkers.Media;

/// <summary>Kodlanmış kareyi alan geri çağırım.</summary>
public delegate void EncodedFrameHandler(ReadOnlySpan<byte> data, bool isKeyFrame);

public interface IVideoEncoder : IDisposable
{
    byte Codec { get; }
    string Name { get; }
    /// <summary>Bu kodlayıcıdan şimdiye kadar çıkan kare sayısı (takılan donanım kodlayıcıyı anlamak için).</summary>
    long OutputFrames { get; }
    void Encode(IntPtr bgra, int stride, long timestamp100ns, EncodedFrameHandler output);
    /// <summary>Ekran durunca son kareyi yeniden kodlar: görüntü kalitesi birkaç karede tam netliğe oturur.</summary>
    void EncodeRepeat(long timestamp100ns, EncodedFrameHandler output);
}

[ComImport, Guid("901db4c7-31ce-41a2-85dc-8fa0bf41b8da"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface ICodecApi
{
    [PreserveSig] int IsSupported(ref Guid api);
    [PreserveSig] int IsModifiable(ref Guid api);
    [PreserveSig] int GetParameterRange(ref Guid api, IntPtr min, IntPtr max, IntPtr step);
    [PreserveSig] int GetParameterValues(ref Guid api, IntPtr values, IntPtr count);
    [PreserveSig] int GetDefaultValue(ref Guid api, IntPtr value);
    [PreserveSig] int GetValue(ref Guid api, IntPtr value);
    [PreserveSig] int SetValue(ref Guid api, [MarshalAs(UnmanagedType.Struct)] ref object value);
}

internal static class CodecApi
{
    public static readonly Guid LowLatencyMode = new("9c27891a-ed7a-40e1-88e8-b22727a024ee");
    public static readonly Guid RateControlMode = new("1c0608e9-370c-4710-8a58-cb6181c42423");
    public static readonly Guid MeanBitRate = new("f7222374-2144-4815-b550-a37f8e12ee52");
    public static readonly Guid QualityVsSpeed = new("98332df8-03cd-476b-89fa-3f9e442dec9f");
    public static readonly Guid GopSize = new("95f31b26-95a4-41aa-9303-246a7fc6eef1");
    public static readonly Guid BFrames = new("8d390aac-dc5c-4200-b57f-814d04babab2");

    /// <summary>Ayar desteklenmiyorsa sessizce geçilir: her kodlayıcı her ayarı tanımaz, varsayılanlar da çalışır.</summary>
    public static void TrySet(IMFTransform transform, Guid api, object value)
    {
        IntPtr unknown = IntPtr.Zero;
        try
        {
            var iid = typeof(ICodecApi).GUID;
            if (Marshal.QueryInterface(transform.NativePointer, in iid, out unknown) != 0) return;
            var codec = (ICodecApi)Marshal.GetObjectForIUnknown(unknown);
            var key = api;
            var variant = value;
            codec.SetValue(ref key, ref variant);
            Marshal.ReleaseComObject(codec);
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException)
        {
            Log.Info($"Kodlayıcı ayarı uygulanamadı ({api}): {ex.Message}");
        }
        finally
        {
            if (unknown != IntPtr.Zero) Marshal.Release(unknown);
        }
    }
}

public static class MediaRuntime
{
    private static int _started;

    /// <summary>Media Foundation'ı bir kez başlatır. N sürümlerinde (Media Feature Pack yoksa) false döner.</summary>
    public static bool Start()
    {
        if (Interlocked.Exchange(ref _started, 1) != 0) return true;
        try
        {
            return MediaFactory.MFStartup(true).Success;
        }
        catch (Exception ex) when (ex is DllNotFoundException or SharpGenException or TypeInitializationException)
        {
            Log.Error("Media Foundation başlatılamadı", ex);
            return false;
        }
    }
}

/// <summary>
/// Media Foundation H.264 kodlayıcı. Donanım (NVENC, Quick Sync, AMF) varsa onu kullanır; kare başına birkaç ms ve neredeyse
/// sıfır CPU. Donanım kodlayıcılar eşzamansızdır (olay tabanlı), yazılım kodlayıcı eşzamanlıdır; ikisi aynı arayüzdedir.
/// Düşük gecikme kipinde B-kare ve ileri bakış yoktur: her giriş karesi hemen çıkar.
/// </summary>
public sealed unsafe class H264Encoder : IVideoEncoder
{
    private const int MftEnumSync = 0x1;
    private const int MftEnumAsync = 0x2;
    private const int MftEnumHardware = 0x4;
    private const int MftEnumSortAndFilter = 0x40;
    private const int MetNeedInput = 601;
    private const int MetHaveOutput = 602;
    private const int RingSize = 4;

    private readonly IMFTransform _transform;
    private readonly bool _async;
    private readonly int _width;
    private readonly int _height;
    private readonly int _fps;
    private readonly int _frameBytes;
    private readonly IMFSample[] _samples = new IMFSample[RingSize];
    private readonly IMFMediaBuffer[] _buffers = new IMFMediaBuffer[RingSize];
    private readonly SemaphoreSlim _needInput = new(0);
    private readonly SemaphoreSlim _haveOutput = new(0);
    private readonly Thread? _eventThread;
    private volatile bool _closing;
    private IMFSample? _outputSample;
    private IMFMediaBuffer? _outputBuffer;
    private bool _providesSamples;
    private byte[]? _sequenceHeader;
    private byte[] _prefixed = [];
    private int _ring;
    private int _lastRing = -1;
    private long _outputFrames;

    public byte Codec => Session.Frame.CodecH264;
    public string Name { get; }
    public long OutputFrames => Interlocked.Read(ref _outputFrames);

    private H264Encoder(IMFTransform transform, bool isAsync, string name, int width, int height, int fps, int bitrate)
    {
        _transform = transform;
        _async = isAsync;
        Name = name;
        _width = width;
        _height = height;
        _fps = fps;
        _frameBytes = width * height * 3 / 2;

        if (isAsync) transform.Attributes.Set(TransformAttributeKeys.TransformAsyncUnlock, 1u);

        Configure(bitrate);
        SetTypes(bitrate);

        var info = transform.GetOutputStreamInfo(0);
        _providesSamples = (info.Flags & ((int)OutputStreamInfoFlags.OutputStreamProvidesSamples | (int)OutputStreamInfoFlags.OutputStreamCanProvideSamples)) != 0;
        if (!_providesSamples)
        {
            _outputSample = MediaFactory.MFCreateSample();
            _outputBuffer = MediaFactory.MFCreateMemoryBuffer(Math.Max(info.Size, Math.Max(_frameBytes, 1 << 20)));
            _outputSample.AddBuffer(_outputBuffer);
        }

        for (var i = 0; i < RingSize; i++)
        {
            _buffers[i] = MediaFactory.MFCreateMemoryBuffer(_frameBytes);
            _samples[i] = MediaFactory.MFCreateSample();
            _samples[i].AddBuffer(_buffers[i]);
        }

        if (isAsync)
        {
            _eventThread = new Thread(EventLoop) { IsBackground = true, Name = "H264Events" };
            _eventThread.Start();
        }

        transform.ProcessMessage(TMessageType.MessageNotifyBeginStreaming, UIntPtr.Zero);
        transform.ProcessMessage(TMessageType.MessageNotifyStartOfStream, UIntPtr.Zero);
    }

    private void Configure(int bitrate)
    {
        CodecApi.TrySet(_transform, CodecApi.LowLatencyMode, true);
        CodecApi.TrySet(_transform, CodecApi.RateControlMode, 2u /* eAVEncCommonRateControlMode_UnconstrainedVBR */);
        CodecApi.TrySet(_transform, CodecApi.MeanBitRate, (uint)bitrate);
        CodecApi.TrySet(_transform, CodecApi.BFrames, 0u);
        // TCP güvenilir olduğu için periyodik anahtar kareye gerek yok; bant genişliğini sıçratmasın.
        CodecApi.TrySet(_transform, CodecApi.GopSize, 0u);
        CodecApi.TrySet(_transform, CodecApi.QualityVsSpeed, 40u);
    }

    private void SetTypes(int bitrate)
    {
        ulong size = ((ulong)(uint)_width << 32) | (uint)_height;
        ulong rate = ((ulong)(uint)_fps << 32) | 1u;

        using (var output = MediaFactory.MFCreateMediaType())
        {
            output.Set(MediaTypeAttributeKeys.MajorType, MediaTypeGuids.Video);
            output.Set(MediaTypeAttributeKeys.Subtype, VideoFormatGuids.H264);
            output.Set(MediaTypeAttributeKeys.AvgBitrate, (uint)bitrate);
            output.Set(MediaTypeAttributeKeys.FrameSize, size);
            output.Set(MediaTypeAttributeKeys.FrameRate, rate);
            output.Set(MediaTypeAttributeKeys.PixelAspectRatio, (1UL << 32) | 1UL);
            output.Set(MediaTypeAttributeKeys.InterlaceMode, 2u /* progressive */);
            output.Set(MediaTypeAttributeKeys.Mpeg2Profile, 100u /* High */);
            _transform.SetOutputType(0, output, 0);
        }

        using var input = MediaFactory.MFCreateMediaType();
        input.Set(MediaTypeAttributeKeys.MajorType, MediaTypeGuids.Video);
        input.Set(MediaTypeAttributeKeys.Subtype, VideoFormatGuids.NV12);
        input.Set(MediaTypeAttributeKeys.FrameSize, size);
        input.Set(MediaTypeAttributeKeys.FrameRate, rate);
        input.Set(MediaTypeAttributeKeys.PixelAspectRatio, (1UL << 32) | 1UL);
        input.Set(MediaTypeAttributeKeys.InterlaceMode, 2u);
        input.Set(MediaTypeAttributeKeys.DefaultStride, (uint)_width);
        _transform.SetInputType(0, input, 0);

        // Bazı kodlayıcılar SPS/PPS'i yalnızca çıktı türünde verir; anahtar kareye eklemek için saklanır.
        try
        {
            using var current = _transform.GetOutputCurrentType(0);
            _sequenceHeader = current.GetBlob(MediaTypeAttributeKeys.MpegSequenceHeader);
        }
        catch (SharpGenException)
        {
            _sequenceHeader = null;
        }
    }

    /// <summary>Donanım kodlayıcıları sırayla dener; hiçbiri açılmazsa null.</summary>
    public static IVideoEncoder? TryCreateHardware(int width, int height, int fps, int bitrate) =>
        TryCreate(MftEnumAsync | MftEnumHardware | MftEnumSortAndFilter, true, width, height, fps, bitrate);

    /// <summary>Windows'un yazılım H.264 kodlayıcısı.</summary>
    public static IVideoEncoder? TryCreateSoftware(int width, int height, int fps, int bitrate) =>
        TryCreate(MftEnumSync | MftEnumSortAndFilter, false, width, height, fps, bitrate);

    private static IVideoEncoder? TryCreate(int flags, bool isAsync, int width, int height, int fps, int bitrate)
    {
        if (!MediaRuntime.Start()) return null;
        try
        {
            var input = new RegisterTypeInfo { GuidMajorType = MediaTypeGuids.Video, GuidSubtype = VideoFormatGuids.NV12 };
            var output = new RegisterTypeInfo { GuidMajorType = MediaTypeGuids.Video, GuidSubtype = VideoFormatGuids.H264 };
            using var activates = MediaFactory.MFTEnumEx(TransformCategoryGuids.VideoEncoder, (uint)flags, input, output);
            foreach (var activate in activates)
            {
                string name = "H.264";
                IMFTransform? transform = null;
                try
                {
                    try
                    {
                        name = activate.GetString(TransformAttributeKeys.MftFriendlyNameAttribute);
                    }
                    catch (SharpGenException)
                    {
                    }
                    transform = activate.ActivateObject<IMFTransform>();
                    return new H264Encoder(transform, isAsync, name, width, height, fps, bitrate);
                }
                catch (Exception ex) when (ex is SharpGenException or COMException or InvalidCastException)
                {
                    Log.Info($"Kodlayıcı açılamadı ({name}): {ex.Message}");
                    transform?.Dispose();
                }
            }
        }
        catch (Exception ex) when (ex is SharpGenException or COMException)
        {
            Log.Info("H.264 kodlayıcı listelenemedi: " + ex.Message);
        }
        return null;
    }

    private void EventLoop()
    {
        try
        {
            using var generator = _transform.QueryInterface<IMFMediaEventGenerator>();
            while (!_closing)
            {
                using var ev = generator.GetEvent(0);
                switch ((int)ev.EventType)
                {
                    case MetNeedInput:
                        _needInput.Release();
                        break;
                    case MetHaveOutput:
                        _haveOutput.Release();
                        break;
                }
            }
        }
        catch (SharpGenException)
        {
            // Kodlayıcı kapatıldı.
        }
        catch (ObjectDisposedException)
        {
        }
    }

    public void Encode(IntPtr bgra, int stride, long timestamp100ns, EncodedFrameHandler output)
    {
        var index = NextRing();
        _buffers[index].Lock(out var data, out _, out _);
        try
        {
            var y = (byte*)data;
            ColorConvert.BgraToNv12((byte*)bgra, stride, _width, _height, y, y + _width * _height);
        }
        finally
        {
            _buffers[index].Unlock();
        }
        Submit(index, timestamp100ns, output);
    }

    public void EncodeRepeat(long timestamp100ns, EncodedFrameHandler output)
    {
        if (_lastRing < 0) return;
        var from = _lastRing;
        var index = NextRing();
        _buffers[from].Lock(out var src, out _, out _);
        _buffers[index].Lock(out var dst, out _, out _);
        try
        {
            Buffer.MemoryCopy((void*)src, (void*)dst, _frameBytes, _frameBytes);
        }
        finally
        {
            _buffers[index].Unlock();
            _buffers[from].Unlock();
        }
        Submit(index, timestamp100ns, output);
    }

    private int NextRing()
    {
        var index = _ring;
        _ring = (_ring + 1) % RingSize;
        return index;
    }

    private void Submit(int index, long timestamp, EncodedFrameHandler output)
    {
        _lastRing = index;
        _buffers[index].CurrentLength = _frameBytes;
        var sample = _samples[index];
        sample.SampleTime = timestamp;
        sample.SampleDuration = 10_000_000L / _fps;

        if (_async)
        {
            // Kodlayıcı giriş isteyene kadar bekle; bu sırada biten kareleri al.
            while (!_needInput.Wait(1))
            {
                DrainAsync(output, 0);
                if (_closing) return;
            }
            _transform.ProcessInput(0, sample, 0);
            DrainAsync(output, 12);
        }
        else
        {
            _transform.ProcessInput(0, sample, 0);
            while (TakeOutput(output))
            {
            }
        }
    }

    /// <summary>Hazır kareleri alır; ilk kare için en fazla <paramref name="firstWaitMs"/> bekler (kodlayıcı genelde birkaç ms'de bitirir).</summary>
    private void DrainAsync(EncodedFrameHandler output, int firstWaitMs)
    {
        var wait = firstWaitMs;
        while (_haveOutput.Wait(wait))
        {
            TakeOutput(output);
            wait = 0;
        }
    }

    private bool TakeOutput(EncodedFrameHandler output)
    {
        var buffer = new OutputDataBuffer { StreamID = 0, Sample = _providesSamples ? null! : _outputSample! };
        if (_outputBuffer != null) _outputBuffer.CurrentLength = 0;
        var result = _transform.ProcessOutput(ProcessOutputFlags.None, 1, ref buffer, out _);
        if (result.Code == Vortice.MediaFoundation.ResultCode.TransformNeedMoreInput.Code) return false;
        if (result.Code == Vortice.MediaFoundation.ResultCode.TransformStreamChange.Code)
        {
            using var type = _transform.GetOutputAvailableType(0, 0);
            _transform.SetOutputType(0, type, 0);
            return true;
        }
        result.CheckError();

        var sample = buffer.Sample;
        try
        {
            using var contiguous = sample.ConvertToContiguousBuffer();
            contiguous.Lock(out var data, out _, out var length);
            try
            {
                Emit(new ReadOnlySpan<byte>((void*)data, length), output);
            }
            finally
            {
                contiguous.Unlock();
            }
            Interlocked.Increment(ref _outputFrames);
        }
        finally
        {
            if (_providesSamples) sample?.Dispose();
            buffer.Events?.Dispose();
        }
        return true;
    }

    private void Emit(ReadOnlySpan<byte> data, EncodedFrameHandler output)
    {
        var (key, hasSps) = Inspect(data);
        if (key && !hasSps && _sequenceHeader is { Length: > 0 } header)
        {
            var total = header.Length + data.Length;
            if (_prefixed.Length < total) _prefixed = new byte[total];
            header.CopyTo(_prefixed, 0);
            data.CopyTo(_prefixed.AsSpan(header.Length));
            output(_prefixed.AsSpan(0, total), true);
            return;
        }
        output(data, key);
    }

    /// <summary>Annex-B akışın başındaki NAL türlerine bakar: anahtar kare mi, SPS içeriyor mu.</summary>
    internal static (bool Key, bool HasSps) Inspect(ReadOnlySpan<byte> data)
    {
        bool key = false, sps = false;
        var limit = Math.Min(data.Length - 4, 512);
        for (var i = 0; i < limit; i++)
        {
            if (data[i] != 0 || data[i + 1] != 0 || data[i + 2] != 1) continue;
            switch (data[i + 3] & 0x1F)
            {
                case 7:
                    sps = true;
                    key = true;
                    break;
                case 5:
                    key = true;
                    break;
                case 1:
                    return (key, sps);
            }
            i += 3;
        }
        return (key, sps);
    }

    public void Dispose()
    {
        _closing = true;
        try
        {
            _transform.ProcessMessage(TMessageType.MessageNotifyEndStreaming, UIntPtr.Zero);
        }
        catch (SharpGenException)
        {
        }
        if (_async)
        {
            // Olay iş parçacığını uyandırmak için kodlayıcıyı kapat.
            try
            {
                MediaFactory.MFShutdownObject(_transform);
            }
            catch (SharpGenException)
            {
            }
            _eventThread?.Join(500);
        }
        foreach (var s in _samples) s?.Dispose();
        foreach (var b in _buffers) b?.Dispose();
        _outputSample?.Dispose();
        _outputBuffer?.Dispose();
        _transform.Dispose();
    }
}

/// <summary>Windows H.264 çözücüsü; NV12 çıktısını doğrudan <see cref="FrameExchange"/> arabelleğine BGRA olarak yazar.</summary>
public sealed unsafe class H264Decoder : IDisposable
{
    private const int MftEnumSync = 0x1;
    private const int MftEnumSortAndFilter = 0x40;

    private readonly IMFTransform _transform;
    private IMFSample _inputSample;
    private IMFMediaBuffer _inputBuffer;
    private int _inputCapacity;
    private IMFSample? _outputSample;
    private IMFMediaBuffer? _outputBuffer;
    private int _stride;
    private int _frameHeight;
    private bool _outputReady;
    private long _time;

    private H264Decoder(IMFTransform transform)
    {
        _transform = transform;
        try
        {
            // MF_LOW_LATENCY: çözücü kare biriktirmez, her girişe hemen çıktı verir.
            transform.Attributes.Set(CodecApi.LowLatencyMode, 1u);
        }
        catch (SharpGenException ex)
        {
            Log.Info("Çözücü düşük gecikme kipi: " + ex.Message);
        }

        using (var input = MediaFactory.MFCreateMediaType())
        {
            input.Set(MediaTypeAttributeKeys.MajorType, MediaTypeGuids.Video);
            input.Set(MediaTypeAttributeKeys.Subtype, VideoFormatGuids.H264);
            transform.SetInputType(0, input, 0);
        }
        SelectOutput();

        _inputCapacity = 1 << 20;
        _inputBuffer = MediaFactory.MFCreateMemoryBuffer(_inputCapacity);
        _inputSample = MediaFactory.MFCreateSample();
        _inputSample.AddBuffer(_inputBuffer);

        transform.ProcessMessage(TMessageType.MessageNotifyBeginStreaming, UIntPtr.Zero);
        transform.ProcessMessage(TMessageType.MessageNotifyStartOfStream, UIntPtr.Zero);
    }

    public static H264Decoder? TryCreate()
    {
        if (!MediaRuntime.Start()) return null;
        try
        {
            var input = new RegisterTypeInfo { GuidMajorType = MediaTypeGuids.Video, GuidSubtype = VideoFormatGuids.H264 };
            using var activates = MediaFactory.MFTEnumEx(TransformCategoryGuids.VideoDecoder, MftEnumSync | MftEnumSortAndFilter, input, null);
            foreach (var activate in activates)
            {
                IMFTransform? transform = null;
                try
                {
                    transform = activate.ActivateObject<IMFTransform>();
                    return new H264Decoder(transform);
                }
                catch (Exception ex) when (ex is SharpGenException or COMException or InvalidCastException)
                {
                    Log.Info("Çözücü açılamadı: " + ex.Message);
                    transform?.Dispose();
                }
            }
        }
        catch (Exception ex) when (ex is SharpGenException or COMException)
        {
            Log.Info("H.264 çözücü listelenemedi: " + ex.Message);
        }
        return null;
    }

    /// <summary>Çıktı türünü NV12 yapar. Akış başında ve çözünürlük değişince çağrılır.</summary>
    private void SelectOutput()
    {
        for (var i = 0; ; i++)
        {
            IMFMediaType type;
            try
            {
                type = _transform.GetOutputAvailableType(0, i);
            }
            catch (SharpGenException)
            {
                _outputReady = false;
                return;
            }
            using (type)
            {
                if (type.GetGUID(MediaTypeAttributeKeys.Subtype) != VideoFormatGuids.NV12) continue;
                _transform.SetOutputType(0, type, 0);
                break;
            }
        }

        using var current = _transform.GetOutputCurrentType(0);
        var size = current.GetUInt64(MediaTypeAttributeKeys.FrameSize);
        var width = (int)(size >> 32);
        _frameHeight = (int)(size & 0xFFFFFFFF);
        _stride = current.GetUInt32(MediaTypeAttributeKeys.DefaultStride, out var stride).Success ? (int)stride : width;
        if (_stride <= 0) _stride = width;

        var info = _transform.GetOutputStreamInfo(0);
        _outputSample?.Dispose();
        _outputBuffer?.Dispose();
        _outputBuffer = MediaFactory.MFCreateMemoryBuffer(Math.Max(info.Size, _stride * _frameHeight * 3 / 2));
        _outputSample = MediaFactory.MFCreateSample();
        _outputSample.AddBuffer(_outputBuffer);
        _outputReady = true;
    }

    /// <summary>Bir kodlanmış kareyi çözer; çıkan her kare için hedef arabelleğe yazıp <paramref name="exchange"/> ile yayımlar.</summary>
    public void Decode(ReadOnlySpan<byte> data, int width, int height, FrameExchange exchange)
    {
        if (data.Length > _inputCapacity)
        {
            _inputCapacity = data.Length * 2;
            _inputSample.Dispose();
            _inputBuffer.Dispose();
            _inputBuffer = MediaFactory.MFCreateMemoryBuffer(_inputCapacity);
            _inputSample = MediaFactory.MFCreateSample();
            _inputSample.AddBuffer(_inputBuffer);
        }

        _inputBuffer.Lock(out var dst, out _, out _);
        data.CopyTo(new Span<byte>((void*)dst, _inputCapacity));
        _inputBuffer.Unlock();
        _inputBuffer.CurrentLength = data.Length;
        _inputSample.SampleTime = _time += 166_666;

        _transform.ProcessInput(0, _inputSample, 0);
        while (TakeOutput(width, height, exchange))
        {
        }
    }

    private bool TakeOutput(int width, int height, FrameExchange exchange)
    {
        if (!_outputReady) SelectOutput();
        var buffer = new OutputDataBuffer { StreamID = 0, Sample = _outputSample! };
        if (_outputBuffer != null) _outputBuffer.CurrentLength = 0;
        var result = _transform.ProcessOutput(ProcessOutputFlags.None, 1, ref buffer, out _);
        if (result.Code == Vortice.MediaFoundation.ResultCode.TransformNeedMoreInput.Code) return false;
        if (result.Code == Vortice.MediaFoundation.ResultCode.TransformStreamChange.Code)
        {
            SelectOutput();
            return true;
        }
        result.CheckError();

        _outputBuffer!.Lock(out var data, out _, out _);
        try
        {
            // Çözücü yüksekliği 16'ya hizalar (1080 → 1088); UV düzlemi hizalı yüksekliğin ardından başlar.
            var y = (byte*)data;
            var uv = y + _stride * _frameHeight;
            var target = exchange.BeginWrite(width, height);
            ColorConvert.Nv12ToBgra(y, _stride, uv, _stride, width, height, target, width * 4);
            exchange.CommitWrite();
        }
        finally
        {
            _outputBuffer.Unlock();
        }
        buffer.Events?.Dispose();
        return true;
    }

    public void Dispose()
    {
        try
        {
            _transform.ProcessMessage(TMessageType.MessageNotifyEndStreaming, UIntPtr.Zero);
        }
        catch (SharpGenException)
        {
        }
        _inputSample.Dispose();
        _inputBuffer.Dispose();
        _outputSample?.Dispose();
        _outputBuffer?.Dispose();
        _transform.Dispose();
    }
}
