using System.Runtime.InteropServices;
using System.Diagnostics;
using NetWorkers.Core;
using NetWorkers.Platform;
using NetWorkers.Session;

namespace NetWorkers.Media;

/// <summary>
/// Destek alan tarafın görüntü boru hattı: yakala → (gerekirse küçült) → H.264 → gönder. Tek iş parçacığında sırayla çalışır;
/// ağ yavaşlarsa gönderim bekler, bir sonraki turda en güncel kare alınır. Ekran değişmezken ağ ve kodlayıcı boşta kalır.
/// Kodlayıcı pakete gömülü OpenH264'tür (Windows izleyicisi H.264'ü çözer); açılamazsa JPEG'e dönülür.
/// </summary>
public sealed unsafe class ScreenStreamer : IDisposable
{
    private readonly Func<SessionPermissions> _permissions;
    private readonly Action<ReadOnlyMemory<byte>> _sendVideo;
    private readonly Action<Packet> _sendPacket;
    private readonly Action<int, int, bool> _sendCursor;
    private readonly Action<CursorImage> _sendCursorShape;
    private readonly Thread _thread;
    private readonly Thread _cursorThread;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private volatile bool _stop;
    private volatile bool _reinit = true;
    private volatile VideoQuality _quality;
    private volatile int _monitorIndex;
    private volatile MonitorInfo? _currentMonitor;

    private List<MonitorInfo> _monitors;
    private IScreenCapture? _capture;
    private int _videoWidth;
    private int _videoHeight;
    private byte[] _frameBuffer = new byte[256 * 1024];
    private string? _lastState;
    private bool _encoderAnnounced;
    private H264Encoder? _h264;
    private byte* _scaled;
    private bool _refreshPending;

    /// <summary>Son değişiklikten bu kadar sonra temizleyici anahtar kare gönderilir.</summary>
    private const int RefreshAfterMs = 300;

    public const string JpegEncoderName = "JPEG (Pardus)";

    private string EncoderName => _h264 != null ? H264Encoder.Name : JpegEncoderName;

    public event Action<MonitorInfo>? MonitorChanged;

    public MonitorInfo? CurrentMonitor => _currentMonitor;

    public ScreenStreamer(VideoQuality quality, Func<SessionPermissions> permissions, Action<ReadOnlyMemory<byte>> sendVideo,
        Action<Packet> sendPacket, Action<int, int, bool> sendCursor, Action<CursorImage> sendCursorShape)
    {
        _quality = quality;
        _permissions = permissions;
        _sendVideo = sendVideo;
        _sendPacket = sendPacket;
        _sendCursor = sendCursor;
        _sendCursorShape = sendCursorShape;
        _thread = new Thread(Run) { IsBackground = true, Name = "ScreenStreamer", Priority = ThreadPriority.AboveNormal };
        _cursorThread = new Thread(CursorLoop) { IsBackground = true, Name = "CursorTracker" };
        _monitors = PlatformServices.ListMonitors();
        _currentMonitor = _monitors.FirstOrDefault();
    }

    public void Start()
    {
        SendMonitorList();
        _thread.Start();
        _cursorThread.Start();
    }

    public void SelectMonitor(int index)
    {
        _monitorIndex = index;
        _reinit = true;
    }

    public void SetQuality(VideoQuality quality)
    {
        _quality = quality;
        _reinit = true;
    }

    private void SendMonitorList()
    {
        _sendPacket(new MonitorListPacket
        {
            Current = _monitorIndex,
            Monitors = _monitors.Select(m => new MonitorEntry
            {
                Index = m.Index,
                Name = m.Primary ? $"Ekran {m.Index + 1} (birincil)" : $"Ekran {m.Index + 1}",
                Width = m.Width,
                Height = m.Height,
                Primary = m.Primary,
            }).ToList(),
        });
    }

    private void Report(string? message)
    {
        if (message == _lastState && _encoderAnnounced) return;
        _lastState = message;
        _encoderAnnounced = true;
        _sendPacket(new CaptureStatePacket { Message = message, Encoder = EncoderName });
    }

    /// <summary>OpenH264 en fazla 30 kare/sn kabul eder; Windows'un yazılım kodlayıcısıyla aynı sınır. JPEG yedeği daha ağırdır.</summary>
    private int TargetFps(VideoQuality quality) => _h264 != null ? 30 : quality switch
    {
        VideoQuality.Smooth => 15,
        VideoQuality.High => 24,
        _ => 20,
    };

    /// <summary>1080p için temel bit hızı (yerel ağ; netlik öncelikli), çözünürlükle ölçeklenir.</summary>
    private static int TargetBitrate(VideoQuality quality, int width, int height)
    {
        var baseRate = quality switch
        {
            VideoQuality.Smooth => 6_000_000,
            VideoQuality.High => 24_000_000,
            _ => 12_000_000,
        };
        var scale = Math.Pow(width * (double)height / (1920.0 * 1080.0), 0.75);
        return (int)Math.Clamp(baseRate * scale, 1_500_000, 60_000_000);
    }

    private static int JpegQuality(VideoQuality quality) => quality switch
    {
        VideoQuality.Smooth => 55,
        VideoQuality.High => 85,
        _ => 72,
    };

    /// <summary>
    /// Görüntünün en büyük genişliği. Etkileşimli tahtalar çoğu zaman 4K'dır; JPEG ile 4K kare hem yavaş kodlanır hem ağı
    /// doldurur. Destekçi tarafı görüntüyü pencereye sığdırdığı için küçültme fare konumlarını etkilemez.
    /// </summary>
    private static int MaxWidth(VideoQuality quality) => quality switch
    {
        VideoQuality.Smooth => 1280,
        VideoQuality.High => 2560,
        _ => 1920,
    };

    private void Recreate()
    {
        _reinit = false;
        DisposeCapture();

        _monitors = PlatformServices.ListMonitors();
        if (_monitorIndex >= _monitors.Count) _monitorIndex = 0;
        var monitor = _monitors.ElementAtOrDefault(_monitorIndex) ?? throw new InvalidOperationException("Ekran bulunamadı");

        _capture = PlatformServices.CreateCapture(monitor);
        var max = MaxWidth(_quality);
        var scale = _capture.Width > max ? max / (double)_capture.Width : 1.0;
        _videoWidth = Math.Max(2, (int)Math.Round(_capture.Width * scale) & ~1);
        _videoHeight = Math.Max(2, (int)Math.Round(_capture.Height * scale) & ~1);
        if (_videoWidth != _capture.Width || _videoHeight != _capture.Height)
            _scaled = (byte*)NativeMemory.AlignedAlloc((nuint)(_videoWidth * _videoHeight * 4L), 64);
        _h264 = H264Encoder.TryCreate(_videoWidth, _videoHeight, TargetBitrate(_quality, _videoWidth, _videoHeight), 30);
        _encoderAnnounced = false;
        Log.Info($"Görüntü: {_videoWidth}x{_videoHeight}, kodlayıcı: {EncoderName}, yakalama: {_capture.Name}");

        if (_currentMonitor != monitor)
        {
            _currentMonitor = monitor;
            MonitorChanged?.Invoke(monitor);
        }
        SendMonitorList();
    }

    private void Run()
    {
        var failures = 0;
        long lastFrame = 0;
        while (!_stop)
        {
            try
            {
                if (!_permissions().Screen)
                {
                    Report("Ekran paylaşımı destek alan tarafından duraklatıldı.");
                    Thread.Sleep(100);
                    continue;
                }
                Report(failures > 3 ? _lastState : null);

                if (_reinit || _capture == null) Recreate();

                var interval = 1000 / TargetFps(_quality);
                var result = _capture!.Acquire(interval);
                if (result == CaptureResult.Lost)
                {
                    // Çözünürlük değişti ya da ekran çıkarıldı: ekranlar yeniden okunur.
                    _reinit = true;
                    Thread.Sleep(200);
                    continue;
                }
                if (result == CaptureResult.NewFrame)
                {
                    _refreshPending = _h264 != null;
                }
                else if (_refreshPending && _clock.ElapsedMilliseconds - lastFrame >= RefreshAfterMs)
                {
                    // Hareket bitti: aynı kare bir kez anahtar kare olarak gönderilir; P karelerinde kalan silik izler silinir.
                    _refreshPending = false;
                    _h264?.ForceKeyFrame();
                }
                else
                {
                    // Durgun ekranda bile ara sıra kare gönderilir: yeni bağlanan ya da çözücüsünü yeniden kuran taraf boş kalmasın.
                    if (_clock.ElapsedMilliseconds - lastFrame < 2000) continue;
                }

                var started = _clock.ElapsedMilliseconds;
                var t = StreamStats.Now;
                Encode();
                StreamStats.Add(StreamStats.Stage.Encode, t);
                StreamStats.MaybeLog(EncoderName);
                lastFrame = _clock.ElapsedMilliseconds;
                failures = 0;
                var spent = (int)(lastFrame - started);
                if (spent < interval) Thread.Sleep(interval - spent);
            }
            catch (ThreadInterruptedException)
            {
                break;
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
                if (_stop) break;
                Thread.Sleep(50);
            }
            catch (Exception ex)
            {
                failures++;
                Log.Info("Ekran yakalama hatası: " + ex.Message);
                DisposeCapture();
                if (failures > 3) Report("Ekran şu anda yakalanamıyor.");
                Thread.Sleep(Math.Min(250 * failures, 1000));
            }
        }
        DisposeCapture();
    }

    private void Encode()
    {
        var capture = _capture!;
        if (_h264 != null)
        {
            var source = (byte*)capture.Data;
            var stride = capture.Stride;
            if (_scaled != null)
            {
                JpegCodec.Scale(capture.Data, capture.Width, capture.Height, capture.Stride, (IntPtr)_scaled, _videoWidth, _videoHeight);
                source = _scaled;
                stride = _videoWidth * 4;
            }
            _h264.Encode(source, stride, OnEncoded);
            return;
        }
        var jpeg = JpegCodec.Encode(capture.Data, capture.Width, capture.Height, capture.Stride, _videoWidth, _videoHeight, JpegQuality(_quality));
        if (jpeg == null) throw new InvalidOperationException("JPEG kodlanamadı");
        var total = 6 + jpeg.Length;
        if (_frameBuffer.Length < total) _frameBuffer = new byte[total * 2];
        _frameBuffer[0] = Frame.CodecJpeg;
        _frameBuffer[1] = 1; // her JPEG karesi bağımsızdır
        Frame.WriteU16(_frameBuffer.AsSpan(2), _videoWidth);
        Frame.WriteU16(_frameBuffer.AsSpan(4), _videoHeight);
        jpeg.CopyTo(_frameBuffer, 6);
        _sendVideo(_frameBuffer.AsMemory(0, total));
        StreamStats.Frame(total);
    }

    private void OnEncoded(ReadOnlySpan<byte> data, bool key)
    {
        var total = 6 + data.Length;
        if (_frameBuffer.Length < total) _frameBuffer = new byte[total * 2];
        _frameBuffer[0] = Frame.CodecH264;
        _frameBuffer[1] = key ? (byte)1 : (byte)0;
        Frame.WriteU16(_frameBuffer.AsSpan(2), _videoWidth);
        Frame.WriteU16(_frameBuffer.AsSpan(4), _videoHeight);
        data.CopyTo(_frameBuffer.AsSpan(6));
        _sendVideo(_frameBuffer.AsMemory(0, total));
        StreamStats.Frame(total);
    }

    private void CursorLoop()
    {
        using var source = PlatformServices.CreateCursorSource();
        if (source == null) return;
        int lastX = int.MinValue, lastY = int.MinValue;
        var lastVisible = false;
        while (!_stop)
        {
            try
            {
                Thread.Sleep(15);
                if (!_permissions().Screen) continue;
                var monitor = _currentMonitor;
                if (monitor == null || !source.Poll(out var x, out var y, out var visible, out var shape)) continue;
                if (shape != null) _sendCursorShape(shape);
                var rx = x - monitor.X;
                var ry = y - monitor.Y;
                visible = visible && rx >= 0 && ry >= 0 && rx < monitor.Width && ry < monitor.Height;
                if (rx == lastX && ry == lastY && visible == lastVisible) continue;
                lastX = rx;
                lastY = ry;
                lastVisible = visible;
                _sendCursor(rx, ry, visible);
            }
            catch (ThreadInterruptedException)
            {
                break;
            }
            catch (Exception ex)
            {
                Log.Info("İmleç izleme hatası: " + ex.Message);
                Thread.Sleep(200);
            }
        }
    }

    private void DisposeCapture()
    {
        _capture?.Dispose();
        _capture = null;
        _h264?.Dispose();
        _h264 = null;
        if (_scaled != null) NativeMemory.AlignedFree(_scaled);
        _scaled = null;
    }

    public void Dispose()
    {
        _stop = true;
        if (_thread.IsAlive && !_thread.Join(1500)) Log.Info("Yakalama iş parçacığı zamanında durmadı.");
        if (_cursorThread.IsAlive) _cursorThread.Join(300);
    }
}
