using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using NetWorkers.Core;

namespace NetWorkers.Media;

/// <summary>
/// Oturumun ses bağlantısı. Sıkıştırmasız 48 kHz stereo PCM gönderilir: yerel ağda 1,5 Mbit/s önemsizdir ve kodek gecikmesi olmaz.
/// Bilgisayar sesi ile mikrofon ayrı akışlardır; alıcıda karıştırılır. Çalma tamponu büyürse eski ses atılır, gecikme birikmez.
/// </summary>
public sealed class AudioLink : IDisposable
{
    public const byte StreamSystem = 0;
    public const byte StreamMic = 1;
    private const int TargetRate = 48000;
    private const int FrameMs = 10;

    private readonly Func<bool> _canSend;
    private readonly Func<bool> _canReceive;
    private readonly Action<ReadOnlyMemory<byte>> _send;
    private readonly BlockingCollection<(byte[] Buffer, int Length)> _outgoing = new(new ConcurrentQueue<(byte[], int)>(), 64);
    private readonly Thread _sender;
    private readonly object _gate = new();
    private IAudioSource? _system;
    private IAudioSource? _mic;
    private WasapiOut? _output;
    private BufferedWaveProvider[]? _playback;
    private long _lastPlaybackTick;
    private volatile bool _muted;
    private volatile bool _disposed;

    /// <summary>Ses aygıtı hatası gibi kullanıcıya gösterilecek durum.</summary>
    public event Action<string>? Problem;

    public AudioLink(Func<bool> canSend, Func<bool> canReceive, Action<ReadOnlyMemory<byte>> send)
    {
        _canSend = canSend;
        _canReceive = canReceive;
        _send = send;
        _sender = new Thread(SendLoop) { IsBackground = true, Name = "AudioSend", Priority = ThreadPriority.AboveNormal };
        _sender.Start();
    }

    /// <summary>Gelen sesi yerelde sessize alır.</summary>
    public bool Muted
    {
        get => _muted;
        set => _muted = value;
    }

    public void SetSystemAudio(bool enabled)
    {
        lock (_gate)
        {
            if (enabled == (_system != null) || _disposed) return;
            if (!enabled)
            {
                _system!.Dispose();
                _system = null;
                return;
            }
            try
            {
                _system = ProcessLoopbackSource.IsSupported ? TryProcessLoopback() : null;
                _system ??= new WasapiSource(new WasapiLoopbackCapture(), StreamSystem, OnCaptured, ExcludeOwnPlayback: true, IsPlaybackActive);
                _system.Start();
            }
            catch (Exception ex)
            {
                Log.Error("Bilgisayar sesi yakalanamadı", ex);
                _system?.Dispose();
                _system = null;
                Problem?.Invoke("Bilgisayar sesi paylaşılamadı.");
            }
        }
    }

    private IAudioSource? TryProcessLoopback()
    {
        try
        {
            return new ProcessLoopbackSource(StreamSystem, OnCaptured);
        }
        catch (Exception ex)
        {
            Log.Info("İşlem hariç ses yakalama kullanılamıyor: " + ex.Message);
            return null;
        }
    }

    public void SetMicrophone(bool enabled)
    {
        lock (_gate)
        {
            if (enabled == (_mic != null) || _disposed) return;
            if (!enabled)
            {
                _mic!.Dispose();
                _mic = null;
                return;
            }
            try
            {
                _mic = new WasapiSource(new WasapiCapture(), StreamMic, OnCaptured, ExcludeOwnPlayback: false, null);
                _mic.Start();
            }
            catch (Exception ex)
            {
                Log.Error("Mikrofon açılamadı", ex);
                _mic?.Dispose();
                _mic = null;
                Problem?.Invoke("Mikrofon açılamadı. Windows gizlilik ayarlarını denetleyin.");
            }
        }
    }

    public bool SystemAudioEnabled
    {
        get
        {
            lock (_gate) return _system != null;
        }
    }

    public bool MicrophoneEnabled
    {
        get
        {
            lock (_gate) return _mic != null;
        }
    }

    /// <summary>Eski Windows'ta geri besleme önlemi: karşıdan ses çalınırken bilgisayar sesi gönderilmez.</summary>
    private bool IsPlaybackActive() => Environment.TickCount64 - Interlocked.Read(ref _lastPlaybackTick) < 300;

    private void OnCaptured(byte stream, byte[] buffer, int length)
    {
        // buffer: [akış][PCM]. Havuzdan gelir; gönderici iş parçacığı geri verir.
        if (!_canSend() || !_outgoing.TryAdd((buffer, length)))
            System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
    }

    private void SendLoop()
    {
        try
        {
            foreach (var (buffer, length) in _outgoing.GetConsumingEnumerable())
            {
                try
                {
                    _send(buffer.AsMemory(0, length));
                }
                catch (Exception ex) when (ex is System.IO.IOException or ObjectDisposedException)
                {
                    // Bağlantı kapanıyor.
                }
                System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
            }
        }
        catch (ObjectDisposedException)
        {
        }
    }

    /// <summary>Karşıdan gelen ses çerçevesi: [akış][PCM].</summary>
    public void OnFrame(ReadOnlySpan<byte> frame)
    {
        if (frame.Length < 2 || _disposed || !_canReceive()) return;
        Interlocked.Exchange(ref _lastPlaybackTick, Environment.TickCount64);
        if (_muted) return;
        var stream = frame[0];
        if (stream > 1) return;
        var playback = EnsurePlayback();
        if (playback == null) return;
        var provider = playback[stream];
        // 200 ms'den fazla birikmişse (ağ takıldı) gecikme büyümesin diye tamponu boşalt.
        if (provider.BufferedDuration.TotalMilliseconds > 200) provider.ClearBuffer();
        var data = frame[1..];
        var rented = System.Buffers.ArrayPool<byte>.Shared.Rent(data.Length);
        data.CopyTo(rented);
        provider.AddSamples(rented, 0, data.Length);
        System.Buffers.ArrayPool<byte>.Shared.Return(rented);
    }

    private BufferedWaveProvider[]? EnsurePlayback()
    {
        if (_playback != null) return _playback;
        lock (_gate)
        {
            if (_playback != null || _disposed) return _playback;
            try
            {
                var format = new WaveFormat(TargetRate, 16, 2);
                var providers = new[]
                {
                    new BufferedWaveProvider(format) { DiscardOnBufferOverflow = true, BufferDuration = TimeSpan.FromMilliseconds(500) },
                    new BufferedWaveProvider(format) { DiscardOnBufferOverflow = true, BufferDuration = TimeSpan.FromMilliseconds(500) },
                };
                var mixer = new MixingSampleProvider(providers.Select(p => p.ToSampleProvider())) { ReadFully = true };
                var output = new WasapiOut(AudioClientShareMode.Shared, true, 40);
                output.Init(new SampleToWaveProvider16(mixer));
                output.Play();
                _output = output;
                _playback = providers;
            }
            catch (Exception ex)
            {
                Log.Error("Ses çıkışı açılamadı", ex);
                Problem?.Invoke("Ses çıkış aygıtı açılamadı.");
            }
            return _playback;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _system?.Dispose();
            _mic?.Dispose();
            _system = _mic = null;
            try
            {
                _output?.Stop();
                _output?.Dispose();
            }
            catch (Exception ex)
            {
                Log.Info("Ses çıkışı kapatılamadı: " + ex.Message);
            }
            _output = null;
        }
        _outgoing.CompleteAdding();
        _sender.Join(300);
    }

    // ------------------------------------------------------------------ Kaynaklar

    private interface IAudioSource : IDisposable
    {
        void Start();
    }

    /// <summary>Aygıtın biçimini 48 kHz stereo 16 bit'e çevirir ve 10 ms'lik çerçevelere böler.</summary>
    private sealed class FrameBuilder
    {
        private readonly byte _stream;
        private readonly Action<byte, byte[], int> _emit;
        private readonly int _channels;
        private readonly bool _isFloat;
        private readonly int _bytesPerSample;
        private readonly double _step;
        private readonly byte[] _pending = new byte[TargetRate * 4 * FrameMs / 1000];
        private int _pendingBytes;
        private double _position;
        private float _lastL;
        private float _lastR;

        public FrameBuilder(byte stream, WaveFormat format, Action<byte, byte[], int> emit)
        {
            _stream = stream;
            _emit = emit;
            _channels = Math.Max(1, format.Channels);
            _isFloat = format.Encoding == WaveFormatEncoding.IeeeFloat ||
                       (format is WaveFormatExtensible ext && ext.SubFormat == NAudio.MediaFoundation.AudioSubtypes.MFAudioFormat_Float);
            _bytesPerSample = format.BitsPerSample / 8;
            _step = format.SampleRate / (double)TargetRate;
        }

        private float Read(byte[] data, int offset) => _isFloat
            ? BitConverter.ToSingle(data, offset)
            : _bytesPerSample switch
            {
                2 => BitConverter.ToInt16(data, offset) / 32768f,
                3 => (data[offset] << 8 | data[offset + 1] << 16 | data[offset + 2] << 24) / 2147483648f,
                4 => BitConverter.ToInt32(data, offset) / 2147483648f,
                _ => 0f,
            };

        public void Add(byte[] data, int length)
        {
            var frameBytes = _bytesPerSample * _channels;
            var frames = length / frameBytes;
            if (_bytesPerSample is not (2 or 3 or 4) || frames == 0) return;

            // Doğrusal aradeğerleme; aygıt zaten 48 kHz ise doğrudan kopyadır.
            while (_position < frames)
            {
                var index = (int)_position;
                var fraction = (float)(_position - index);
                var offset = index * frameBytes;
                var l = Read(data, offset);
                var r = _channels > 1 ? Read(data, offset + _bytesPerSample) : l;
                float outL, outR;
                if (index + 1 < frames)
                {
                    var next = offset + frameBytes;
                    var nextL = Read(data, next);
                    var nextR = _channels > 1 ? Read(data, next + _bytesPerSample) : nextL;
                    outL = l + (nextL - l) * fraction;
                    outR = r + (nextR - r) * fraction;
                }
                else
                {
                    outL = l;
                    outR = r;
                }
                _lastL = l;
                _lastR = r;
                Append(outL);
                Append(outR);
                _position += _step;
            }
            _position -= frames;
        }

        private void Append(float sample)
        {
            var value = (short)Math.Clamp((int)(sample * 32767f), short.MinValue, short.MaxValue);
            _pending[_pendingBytes++] = (byte)value;
            _pending[_pendingBytes++] = (byte)(value >> 8);
            if (_pendingBytes < _pending.Length) return;
            var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(_pending.Length + 1);
            buffer[0] = _stream;
            _pending.CopyTo(buffer, 1);
            _emit(_stream, buffer, _pending.Length + 1);
            _pendingBytes = 0;
        }
    }

    private sealed class WasapiSource : IAudioSource
    {
        private readonly WasapiCapture _capture;
        private readonly FrameBuilder _builder;
        private readonly Func<bool>? _isPlaybackActive;

        public WasapiSource(WasapiCapture capture, byte stream, Action<byte, byte[], int> emit, bool ExcludeOwnPlayback, Func<bool>? isPlaybackActive)
        {
            _capture = capture;
            _isPlaybackActive = ExcludeOwnPlayback ? isPlaybackActive : null;
            _builder = new FrameBuilder(stream, capture.WaveFormat, emit);
            capture.DataAvailable += (_, e) =>
            {
                if (_isPlaybackActive?.Invoke() == true) return;
                _builder.Add(e.Buffer, e.BytesRecorded);
            };
            capture.RecordingStopped += (_, e) =>
            {
                if (e.Exception != null) Log.Info("Ses yakalama durdu: " + e.Exception.Message);
            };
        }

        public void Start() => _capture.StartRecording();

        public void Dispose()
        {
            try
            {
                _capture.StopRecording();
            }
            catch (Exception ex)
            {
                Log.Info("Ses yakalama durdurulamadı: " + ex.Message);
            }
            _capture.Dispose();
        }
    }

    /// <summary>
    /// Windows'un işlem hariç ses yakalaması (build 20348+): NetWorkers'ın kendi çaldığı ses yakalanmaz, böylece destekçinin sesi
    /// ona geri dönmez. Bu özellik olmayan sürümlerde normal yakalama ve basit bir kapı kullanılır.
    /// </summary>
    private sealed class ProcessLoopbackSource : IAudioSource
    {
        private const uint ClsctxAudioStreamCaptureEvent = 0x00040000;
        private const uint LoopbackFlag = 0x00020000;
        private const string VirtualDeviceLoopback = "VAD\\Process_Loopback";

        public static bool IsSupported => Environment.OSVersion.Version.Build >= 20348;

        private readonly FrameBuilder _builder;
        private readonly IAudioClient _client;
        private readonly IAudioCaptureClient _capture;
        private readonly EventWaitHandle _event = new AutoResetEvent(false);
        private readonly Thread _thread;
        private volatile bool _stop;

        public ProcessLoopbackSource(byte stream, Action<byte, byte[], int> emit)
        {
            var format = new WaveFormat(TargetRate, 16, 2);
            _builder = new FrameBuilder(stream, format, emit);
            _client = Activate();

            var wave = new WaveFormatEx { Format = 1, Channels = 2, SamplesPerSec = TargetRate, BitsPerSample = 16, BlockAlign = 4, AvgBytesPerSec = TargetRate * 4 };
            Marshal.ThrowExceptionForHR(_client.Initialize(0, ClsctxAudioStreamCaptureEvent | LoopbackFlag, 200_000, 0, ref wave, IntPtr.Zero));
            Marshal.ThrowExceptionForHR(_client.SetEventHandle(_event.SafeWaitHandle.DangerousGetHandle()));
            var iid = typeof(IAudioCaptureClient).GUID;
            Marshal.ThrowExceptionForHR(_client.GetService(ref iid, out var service));
            _capture = (IAudioCaptureClient)service;
            _thread = new Thread(Loop) { IsBackground = true, Name = "ProcessLoopback", Priority = ThreadPriority.AboveNormal };
        }

        private static IAudioClient Activate()
        {
            var parameters = new ActivationParams
            {
                ActivationType = 1, // AUDIOCLIENT_ACTIVATION_TYPE_PROCESS_LOOPBACK
                TargetProcessId = (uint)Environment.ProcessId,
                ProcessLoopbackMode = 1, // PROCESS_LOOPBACK_MODE_EXCLUDE_TARGET_PROCESS_TREE
            };
            var size = Marshal.SizeOf<ActivationParams>();
            var native = Marshal.AllocHGlobal(size);
            var prop = Marshal.AllocHGlobal(Marshal.SizeOf<PropVariantBlob>());
            try
            {
                Marshal.StructureToPtr(parameters, native, false);
                Marshal.StructureToPtr(new PropVariantBlob { Vt = 65 /* VT_BLOB */, Size = (uint)size, Data = native }, prop, false);
                var handler = new ActivationHandler();
                var iid = typeof(IAudioClient).GUID;
                Marshal.ThrowExceptionForHR(ActivateAudioInterfaceAsync(VirtualDeviceLoopback, ref iid, prop, handler, out var operation));
                if (!handler.Done.Wait(3000)) throw new TimeoutException("Ses arayüzü etkinleştirilemedi");
                Marshal.ThrowExceptionForHR(operation.GetActivateResult(out var hr, out var activated));
                Marshal.ThrowExceptionForHR(hr);
                return (IAudioClient)activated;
            }
            finally
            {
                Marshal.FreeHGlobal(prop);
                Marshal.FreeHGlobal(native);
            }
        }

        public void Start()
        {
            Marshal.ThrowExceptionForHR(_client.Start());
            _thread.Start();
        }

        private void Loop()
        {
            var managed = new byte[8192];
            while (!_stop)
            {
                _event.WaitOne(100);
                try
                {
                    while (!_stop && _capture.GetNextPacketSize(out var packet) == 0 && packet > 0)
                    {
                        if (_capture.GetBuffer(out var data, out var frames, out var flags, out _, out _) != 0) break;
                        var bytes = (int)frames * 4;
                        if (managed.Length < bytes) managed = new byte[bytes];
                        if ((flags & 2) != 0) Array.Clear(managed, 0, bytes); // AUDCLNT_BUFFERFLAGS_SILENT
                        else Marshal.Copy(data, managed, 0, bytes);
                        _capture.ReleaseBuffer(frames);
                        _builder.Add(managed, bytes);
                    }
                }
                catch (COMException ex)
                {
                    Log.Info("Ses yakalama hatası: " + ex.Message);
                    return;
                }
            }
        }

        public void Dispose()
        {
            _stop = true;
            _event.Set();
            if (_thread.IsAlive) _thread.Join(300);
            try
            {
                _client.Stop();
            }
            catch (COMException)
            {
            }
            Marshal.ReleaseComObject(_capture);
            Marshal.ReleaseComObject(_client);
            _event.Dispose();
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ActivationParams
        {
            public int ActivationType;
            public uint TargetProcessId;
            public int ProcessLoopbackMode;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PropVariantBlob
        {
            public ushort Vt;
            public ushort Reserved1, Reserved2, Reserved3;
            public uint Size;
            public IntPtr Data;
        }

        [StructLayout(LayoutKind.Sequential, Pack = 2)]
        private struct WaveFormatEx
        {
            public ushort Format;
            public ushort Channels;
            public uint SamplesPerSec;
            public uint AvgBytesPerSec;
            public ushort BlockAlign;
            public ushort BitsPerSample;
            public ushort ExtraSize;
        }

        [ComImport, Guid("41D949AB-9862-444A-80F6-C261334DA5EB"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IActivateAudioInterfaceCompletionHandler
        {
            [PreserveSig] int ActivateCompleted(IActivateAudioInterfaceAsyncOperation operation);
        }

        [ComImport, Guid("72A22D78-CDE4-431D-B8CC-843A71199B6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IActivateAudioInterfaceAsyncOperation
        {
            [PreserveSig] int GetActivateResult(out int result, [MarshalAs(UnmanagedType.IUnknown)] out object activated);
        }

        [ComImport, Guid("94ea2b94-e9cc-49e0-c0ff-ee64ca8f5b90"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAgileObject
        {
        }

        private sealed class ActivationHandler : IActivateAudioInterfaceCompletionHandler, IAgileObject
        {
            public ManualResetEventSlim Done { get; } = new();

            public int ActivateCompleted(IActivateAudioInterfaceAsyncOperation operation)
            {
                Done.Set();
                return 0;
            }
        }

        [ComImport, Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioClient
        {
            [PreserveSig] int Initialize(int shareMode, uint flags, long bufferDuration, long periodicity, ref WaveFormatEx format, IntPtr session);
            [PreserveSig] int GetBufferSize(out uint frames);
            [PreserveSig] int GetStreamLatency(out long latency);
            [PreserveSig] int GetCurrentPadding(out uint padding);
            [PreserveSig] int IsFormatSupported(int shareMode, IntPtr format, out IntPtr closest);
            [PreserveSig] int GetMixFormat(out IntPtr format);
            [PreserveSig] int GetDevicePeriod(out long defaultPeriod, out long minimumPeriod);
            [PreserveSig] int Start();
            [PreserveSig] int Stop();
            [PreserveSig] int Reset();
            [PreserveSig] int SetEventHandle(IntPtr handle);
            [PreserveSig] int GetService(ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object service);
        }

        [ComImport, Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioCaptureClient
        {
            [PreserveSig] int GetBuffer(out IntPtr data, out uint frames, out uint flags, out ulong position, out ulong qpc);
            [PreserveSig] int ReleaseBuffer(uint frames);
            [PreserveSig] int GetNextPacketSize(out uint frames);
        }

        [DllImport("Mmdevapi.dll", CharSet = CharSet.Unicode)]
        private static extern int ActivateAudioInterfaceAsync(string device, ref Guid iid, IntPtr parameters,
            IActivateAudioInterfaceCompletionHandler handler, out IActivateAudioInterfaceAsyncOperation operation);
    }
}
