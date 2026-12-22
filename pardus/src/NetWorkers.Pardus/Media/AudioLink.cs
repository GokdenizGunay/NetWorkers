using System.Buffers;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using NetWorkers.Core;

namespace NetWorkers.Media;

/// <summary>
/// Oturumun ses bağlantısı (Windows sürümüyle aynı biçim): sıkıştırmasız 48 kHz stereo 16 bit PCM, 10 ms'lik çerçeveler,
/// [akış][PCM]. Pardus'ta PulseAudio istemci kütüphanesi (PipeWire'da pipewire-pulse) kullanılır. Bilgisayar sesi varsayılan
/// çıkışın "monitor" kaynağından alınır; karşıdan gelen ses çalınırken bilgisayar sesi gönderilmez, böylece geri besleme olmaz.
/// </summary>
public sealed class AudioLink : IDisposable
{
    public const byte StreamSystem = 0;
    public const byte StreamMic = 1;
    private const int Rate = 48000;
    private const int FrameBytes = Rate * 4 / 100; // 10 ms

    private readonly Func<bool> _canSend;
    private readonly Func<bool> _canReceive;
    private readonly Action<ReadOnlyMemory<byte>> _send;
    private readonly BlockingCollection<(byte[] Buffer, int Length)> _outgoing = new(new ConcurrentQueue<(byte[], int)>(), 64);
    private readonly Thread _sender;
    private readonly object _gate = new();
    private Capture? _system;
    private Capture? _mic;
    private readonly Playback?[] _playback = new Playback?[2];
    private long _lastPlaybackTick;
    private volatile bool _muted;
    private volatile bool _disposed;

    public event Action<string>? Problem;

    public AudioLink(Func<bool> canSend, Func<bool> canReceive, Action<ReadOnlyMemory<byte>> send)
    {
        _canSend = canSend;
        _canReceive = canReceive;
        _send = send;
        _sender = new Thread(SendLoop) { IsBackground = true, Name = "AudioSend", Priority = ThreadPriority.AboveNormal };
        _sender.Start();
    }

    public bool Muted
    {
        get => _muted;
        set => _muted = value;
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

    public void SetSystemAudio(bool enabled) => SetSource(ref _system, enabled, StreamSystem, "@DEFAULT_MONITOR@", "Bilgisayar sesi paylaşılamadı.");

    public void SetMicrophone(bool enabled) => SetSource(ref _mic, enabled, StreamMic, null, "Mikrofon açılamadı.");

    private void SetSource(ref Capture? slot, bool enabled, byte stream, string? device, string problem)
    {
        lock (_gate)
        {
            if (enabled == (slot != null) || _disposed) return;
            if (!enabled)
            {
                slot!.Dispose();
                slot = null;
                return;
            }
            try
            {
                slot = new Capture(stream, device, OnCaptured, stream == StreamSystem ? IsPlaybackActive : null);
            }
            catch (Exception ex)
            {
                Log.Error(problem, ex);
                slot = null;
                Problem?.Invoke(problem);
            }
        }
    }

    private bool IsPlaybackActive() => Environment.TickCount64 - Interlocked.Read(ref _lastPlaybackTick) < 300;

    private void OnCaptured(byte[] buffer, int length)
    {
        if (!_canSend() || !_outgoing.TryAdd((buffer, length))) ArrayPool<byte>.Shared.Return(buffer);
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
                catch (Exception ex) when (ex is IOException or ObjectDisposedException)
                {
                }
                ArrayPool<byte>.Shared.Return(buffer);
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
        var playback = _playback[stream];
        if (playback == null)
        {
            lock (_gate)
            {
                if (_disposed) return;
                playback = _playback[stream];
                if (playback == null)
                {
                    try
                    {
                        playback = _playback[stream] = new Playback(stream == StreamSystem ? "Karşı bilgisayarın sesi" : "Karşı tarafın mikrofonu");
                    }
                    catch (Exception ex)
                    {
                        Log.Error("Ses çıkışı açılamadı", ex);
                        Problem?.Invoke("Ses çıkış aygıtı açılamadı.");
                        _muted = true;
                        return;
                    }
                }
            }
        }
        playback.Enqueue(frame[1..]);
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
            foreach (var p in _playback) p?.Dispose();
        }
        _outgoing.CompleteAdding();
        _sender.Join(300);
    }

    // ------------------------------------------------------------------ PulseAudio "simple" API

    private static class Pulse
    {
        private const string Lib = "libpulse-simple.so.0";
        public const int StreamPlayback = 1;
        public const int StreamRecord = 2;
        public const int SampleS16Le = 3;

        [StructLayout(LayoutKind.Sequential)]
        public struct SampleSpec
        {
            public int Format;
            public uint Rate;
            public byte Channels;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct BufferAttr
        {
            public uint MaxLength, TLength, PreBuf, MinReq, FragSize;
        }

        [DllImport(Lib)]
        public static extern IntPtr pa_simple_new(string? server, string name, int dir, string? dev, string streamName,
            ref SampleSpec spec, IntPtr map, ref BufferAttr attr, out int error);

        [DllImport(Lib)] public static extern int pa_simple_write(IntPtr s, byte[] data, nuint bytes, out int error);
        [DllImport(Lib)] public static extern int pa_simple_read(IntPtr s, byte[] data, nuint bytes, out int error);
        [DllImport(Lib)] public static extern void pa_simple_free(IntPtr s);

        public static IntPtr Open(int dir, string? device, string streamName, BufferAttr attr)
        {
            var spec = new SampleSpec { Format = SampleS16Le, Rate = Rate, Channels = 2 };
            var s = pa_simple_new(null, "NetWorkers", dir, device, streamName, ref spec, IntPtr.Zero, ref attr, out var error);
            if (s == IntPtr.Zero) throw new IOException($"PulseAudio bağlantısı kurulamadı (hata {error})");
            return s;
        }
    }

    /// <summary>Bir kaynaktan (monitor ya da mikrofon) 10 ms'lik çerçeveler okur.</summary>
    private sealed class Capture : IDisposable
    {
        private readonly IntPtr _handle;
        private readonly Thread _thread;
        private readonly byte _stream;
        private readonly Action<byte[], int> _emit;
        private readonly Func<bool>? _suppress;
        private volatile bool _stop;

        public Capture(byte stream, string? device, Action<byte[], int> emit, Func<bool>? suppress)
        {
            _stream = stream;
            _emit = emit;
            _suppress = suppress;
            var attr = new Pulse.BufferAttr { MaxLength = uint.MaxValue, TLength = uint.MaxValue, PreBuf = uint.MaxValue, MinReq = uint.MaxValue, FragSize = FrameBytes };
            _handle = Pulse.Open(Pulse.StreamRecord, device, stream == StreamSystem ? "Bilgisayar sesi (paylaşım)" : "Mikrofon (paylaşım)", attr);
            _thread = new Thread(Loop) { IsBackground = true, Name = "AudioCapture", Priority = ThreadPriority.AboveNormal };
            _thread.Start();
        }

        private void Loop()
        {
            var pcm = new byte[FrameBytes];
            while (!_stop)
            {
                if (Pulse.pa_simple_read(_handle, pcm, FrameBytes, out _) < 0) break;
                if (_stop) break;
                if (_suppress?.Invoke() == true) continue;
                var buffer = ArrayPool<byte>.Shared.Rent(FrameBytes + 1);
                buffer[0] = _stream;
                Buffer.BlockCopy(pcm, 0, buffer, 1, FrameBytes);
                _emit(buffer, FrameBytes + 1);
            }
        }

        public void Dispose()
        {
            _stop = true;
            // pa_simple_read en fazla 10 ms bekler.
            _thread.Join(500);
            Pulse.pa_simple_free(_handle);
        }
    }

    /// <summary>
    /// Karşıdan gelen bir akışı çalar. Çalma ayrı iş parçacığındadır: ağ okuması ses aygıtını beklemez. Kuyruk 200 ms'yi
    /// geçerse (ağ takıldı) eski ses atılır, gecikme birikmez.
    /// </summary>
    private sealed class Playback : IDisposable
    {
        private readonly IntPtr _handle;
        private readonly BlockingCollection<byte[]> _queue = new(new ConcurrentQueue<byte[]>());
        private readonly Thread _thread;

        public Playback(string streamName)
        {
            var attr = new Pulse.BufferAttr { MaxLength = uint.MaxValue, TLength = (uint)(FrameBytes * 6), PreBuf = (uint)(FrameBytes * 2), MinReq = uint.MaxValue, FragSize = uint.MaxValue };
            _handle = Pulse.Open(Pulse.StreamPlayback, null, streamName, attr);
            _thread = new Thread(Loop) { IsBackground = true, Name = "AudioPlayback", Priority = ThreadPriority.AboveNormal };
            _thread.Start();
        }

        public void Enqueue(ReadOnlySpan<byte> pcm)
        {
            if (_queue.IsAddingCompleted) return;
            if (_queue.Count > 20)
                while (_queue.TryTake(out _))
                {
                }
            try
            {
                _queue.Add(pcm.ToArray());
            }
            catch (InvalidOperationException)
            {
            }
        }

        private void Loop()
        {
            try
            {
                foreach (var pcm in _queue.GetConsumingEnumerable())
                    if (Pulse.pa_simple_write(_handle, pcm, (nuint)pcm.Length, out _) < 0) break;
            }
            catch (ObjectDisposedException)
            {
            }
        }

        public void Dispose()
        {
            _queue.CompleteAdding();
            _thread.Join(500);
            Pulse.pa_simple_free(_handle);
        }
    }
}
