using System.Diagnostics;
using System.Runtime.InteropServices;
using NetWorkers.Core;
using NetWorkers.Secure;
using NetWorkers.Session;

namespace NetWorkers.Media;

/// <summary>
/// Destek alan tarafın görüntü boru hattı: yakala → (gerekirse küçült) → kodla → gönder. Tek iş parçacığında sırayla çalışır;
/// ağ yavaşlarsa <see cref="SecureChannel"/> gönderimde bekler, bir sonraki turda en güncel kare alınır. Böylece kuyruk birikmez
/// ve gecikme büyümez. Kodlanmış kare hiç atılmadığı için görüntü bozulmaz. Ekran değişmezken ağ ve kodlayıcı boşta kalır.
/// </summary>
public sealed unsafe class ScreenStreamer : IDisposable
{
    private readonly Func<SessionPermissions> _permissions;
    private readonly Action<ReadOnlyMemory<byte>> _sendVideo;
    private readonly Action<Packet> _sendPacket;
    private readonly Action<int, int, bool> _sendCursor;
    private readonly Action<CursorImage> _sendCursorShape;
    private readonly HelperLink? _helper;
    private readonly Thread _thread;
    private readonly Thread _cursorThread;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private volatile bool _stop;
    private volatile bool _reinit = true;
    private volatile VideoQuality _quality;
    private volatile int _monitorIndex;
    private volatile MonitorInfo? _currentMonitor;

    private List<MonitorInfo> _monitors = [];
    private IScreenCapture? _capture;
    private IVideoEncoder? _encoder;
    private int _encoderTier;
    private int _videoWidth;
    private int _videoHeight;
    private bool _halved;
    private byte* _halfBuffer;
    private byte[] _frameBuffer = new byte[256 * 1024];
    private string? _lastState;
    private string? _lastEncoderName;
    private long _encoderStart;
    private int _encoderInputs;

    /// <summary>Paylaşılan ekran değişti (mavi çerçeve de oraya taşınır).</summary>
    public event Action<MonitorInfo>? MonitorChanged;

    public MonitorInfo? CurrentMonitor => _currentMonitor;

    public ScreenStreamer(VideoQuality quality, Func<SessionPermissions> permissions, Action<ReadOnlyMemory<byte>> sendVideo,
        Action<Packet> sendPacket, Action<int, int, bool> sendCursor, Action<CursorImage> sendCursorShape, HelperLink? helper = null)
    {
        _helper = helper;
        _quality = quality;
        _permissions = permissions;
        _sendVideo = sendVideo;
        _sendPacket = sendPacket;
        _sendCursor = sendCursor;
        _sendCursorShape = sendCursorShape;
        if (helper != null)
        {
            helper.DesktopChanged += () => _reinit = true;
            helper.CursorMoved += OnSecureCursor;
            helper.CursorChanged += sendCursorShape;
        }
        _thread = new Thread(Run) { IsBackground = true, Name = "ScreenStreamer", Priority = ThreadPriority.AboveNormal };
        _cursorThread = new Thread(CursorLoop) { IsBackground = true, Name = "CursorTracker" };
        _monitors = Monitors.List();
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
        if (message == _lastState) return;
        _lastState = message;
        _sendPacket(new CaptureStatePacket { Message = message, Encoder = _encoder?.Name });
    }

    private static int TargetFps(VideoQuality quality, bool hardware) => quality switch
    {
        VideoQuality.Smooth => 30,
        _ => hardware ? 60 : 30,
    };

    /// <summary>1080p için temel bit hızı; yerel ağda bant genişliği bol olduğundan netlik öncelikli.</summary>
    private static int TargetBitrate(VideoQuality quality, int width, int height)
    {
        var baseRate = quality switch
        {
            VideoQuality.Smooth => 8_000_000,
            VideoQuality.High => 50_000_000,
            _ => 20_000_000,
        };
        var scale = Math.Pow(width * (double)height / (1920.0 * 1080.0), 0.75);
        return (int)Math.Clamp(baseRate * scale, 2_000_000, 120_000_000);
    }

    private void Recreate()
    {
        _reinit = false;
        DisposeMedia();

        _monitors = Monitors.List();
        if (_monitorIndex >= _monitors.Count) _monitorIndex = 0;
        var monitor = _monitors.ElementAtOrDefault(_monitorIndex);
        if (monitor == null) throw new InvalidOperationException("Ekran bulunamadı");

        _capture = _helper is { Desktop: DesktopState.Secure } helper ? new HelperCapture(helper, monitor) : ScreenCaptureFactory.Create(monitor);
        _halved = _quality == VideoQuality.Smooth && _capture.Width > 1920;
        _videoWidth = (_halved ? _capture.Width / 2 : _capture.Width) & ~1;
        _videoHeight = (_halved ? _capture.Height / 2 : _capture.Height) & ~1;
        if (_halved) _halfBuffer = (byte*)NativeMemory.AlignedAlloc((nuint)(_videoWidth * _videoHeight * 4L), 64);

        CreateEncoder();

        if (_currentMonitor != monitor)
        {
            _currentMonitor = monitor;
            MonitorChanged?.Invoke(monitor);
        }
        SendMonitorList();
    }

    private void CreateEncoder()
    {
        _encoder?.Dispose();
        _encoder = null;
        var bitrate = TargetBitrate(_quality, _videoWidth, _videoHeight);
        if (_encoderTier == 0)
        {
            _encoder = H264Encoder.TryCreateHardware(_videoWidth, _videoHeight, TargetFps(_quality, true), bitrate);
            if (_encoder == null) _encoderTier = 1;
        }
        if (_encoder == null && _encoderTier <= 1)
        {
            _encoder = H264Encoder.TryCreateSoftware(_videoWidth, _videoHeight, TargetFps(_quality, false), bitrate);
            if (_encoder == null) _encoderTier = 2;
        }
        _encoder ??= new JpegEncoder(_videoWidth, _videoHeight, _quality == VideoQuality.High ? 85 : 70);
        _encoderInputs = 0;
        _encoderStart = _clock.ElapsedMilliseconds;
        Log.Info($"Görüntü: {_videoWidth}x{_videoHeight}, kodlayıcı: {_encoder.Name}, yakalama: {_capture?.Name}");
        if (_encoder.Name != _lastEncoderName)
        {
            _lastEncoderName = _encoder.Name;
            _sendPacket(new CaptureStatePacket { Message = _lastState, Encoder = _encoder.Name });
        }
    }

    private void Run()
    {
        const int maxRepeats = 8;
        const int repeatIntervalMs = 120;
        var hasFrame = false;
        var repeats = maxRepeats;
        long lastEncode = 0;
        var failures = 0;
        long firstFrameDeadline = 0;
        // Thread.Sleep yaklaşık 15,6 ms adımlarla uyanır; 60 kare/sn için bu, kare atlamak demektir.
        using var pacer = new PreciseWait();

        while (!_stop)
        {
            try
            {
                if (!_permissions().Screen)
                {
                    Report("Destek alan ekran paylaşımını kapattı.");
                    Thread.Sleep(100);
                    continue;
                }
                if (_helper is { Desktop: DesktopState.SecureBlocked })
                {
                    DisposeCapture();
                    Report("Destek alan bu ekranı paylaşmıyor.");
                    Thread.Sleep(100);
                    continue;
                }
                Report(failures > 3 ? _lastState : null);

                if (_reinit || _capture == null || _encoder == null)
                {
                    Recreate();
                    hasFrame = false;
                    repeats = maxRepeats;
                    firstFrameDeadline = _clock.ElapsedMilliseconds + 1000;
                }

                var tier = _encoderTier;
                var fps = TargetFps(_quality, tier == 0);
                var interval = 1000 / fps;
                var started = _clock.ElapsedMilliseconds;
                var result = _capture!.Acquire(interval);

                if (result == CaptureResult.Lost)
                {
                    DisposeCapture();
                    // Masaüstü değişirken yardımcının bildirimi gelene kadar boşuna yeniden kurulmasın.
                    if (_helper != null) Thread.Sleep(30);
                    continue;
                }

                var now = _clock.ElapsedTicks * 10_000_000L / Stopwatch.Frequency;
                if (result == CaptureResult.NewFrame)
                {
                    EncodeFrame(_capture.Data, _capture.Stride, now);
                    hasFrame = true;
                    repeats = 0;
                    lastEncode = _clock.ElapsedMilliseconds;
                    failures = 0;
                    CheckEncoderHealth();
                }
                else if (!hasFrame && _capture is DxgiCapture && _currentMonitor is { } monitor && _clock.ElapsedMilliseconds >= firstFrameDeadline)
                {
                    // Ekran kapalıyken DXGI hiç kare vermez; destekçi "bekleniyor"da kalmasın diye bir kare GDI ile alınır.
                    firstFrameDeadline = _clock.ElapsedMilliseconds + 2000;
                    using var gdi = new GdiCapture(monitor);
                    if (gdi.Width == _capture.Width && gdi.Height == _capture.Height && gdi.Acquire(0) == CaptureResult.NewFrame)
                    {
                        EncodeFrame(gdi.Data, gdi.Stride, now);
                        hasFrame = true;
                        repeats = 0;
                        lastEncode = _clock.ElapsedMilliseconds;
                    }
                }
                else if (hasFrame && repeats < maxRepeats && _clock.ElapsedMilliseconds - lastEncode >= repeatIntervalMs)
                {
                    _encoder!.EncodeRepeat(now, OnEncoded);
                    repeats++;
                    lastEncode = _clock.ElapsedMilliseconds;
                }

                var spent = (int)(_clock.ElapsedMilliseconds - started);
                if (result == CaptureResult.NewFrame && spent < interval) pacer.Wait(interval - spent);
            }
            catch (ThreadInterruptedException)
            {
                break;
            }
            catch (Exception ex) when (ex is System.IO.IOException or ObjectDisposedException)
            {
                // Bağlantı kapandı; oturum kapanışı akışı durduracak.
                if (_stop) break;
                Thread.Sleep(50);
            }
            catch (Exception ex)
            {
                failures++;
                Log.Info("Ekran yakalama hatası: " + ex.Message);
                DisposeMedia();
                if (failures == 2 && _encoderTier < 2 && ex is not InvalidOperationException) _encoderTier++;
                if (failures > 3) Report("Ekran şu anda görüntülenemiyor.");
                Thread.Sleep(Math.Min(250 * failures, 1000));
            }
        }
        DisposeMedia();
    }

    private void EncodeFrame(IntPtr source, int stride, long timestamp)
    {
        if (_halved)
        {
            ColorConvert.HalveBgra((byte*)source, stride, _videoWidth, _videoHeight, _halfBuffer, _videoWidth * 4);
            source = (IntPtr)_halfBuffer;
            stride = _videoWidth * 4;
        }
        _encoder!.Encode(source, stride, timestamp, OnEncoded);
        _encoderInputs++;
    }

    /// <summary>Girdi aldığı hâlde çıktı vermeyen donanım kodlayıcıyı bırakıp bir alt seçeneğe geçer.</summary>
    private void CheckEncoderHealth()
    {
        if (_encoder == null || _encoder.OutputFrames > 0 || _encoderTier >= 2) return;
        if (_encoderInputs < 20 || _clock.ElapsedMilliseconds - _encoderStart < 1500) return;
        Log.Error($"Kodlayıcı çıktı vermiyor ({_encoder.Name}); bir alt seçeneğe geçiliyor.");
        _encoderTier++;
        _reinit = true;
    }

    private void OnEncoded(ReadOnlySpan<byte> data, bool key)
    {
        var total = 6 + data.Length;
        if (_frameBuffer.Length < total) _frameBuffer = new byte[total * 2];
        _frameBuffer[0] = _encoder!.Codec;
        _frameBuffer[1] = key ? (byte)1 : (byte)0;
        Frame.WriteU16(_frameBuffer.AsSpan(2), _videoWidth);
        Frame.WriteU16(_frameBuffer.AsSpan(4), _videoHeight);
        data.CopyTo(_frameBuffer.AsSpan(6));
        _sendVideo(_frameBuffer.AsMemory(0, total));
    }

    private void OnSecureCursor(int x, int y, bool visible)
    {
        if (_stop || !_permissions().Screen || _currentMonitor is not { } monitor) return;
        var (rx, ry) = (x - monitor.X, y - monitor.Y);
        _sendCursor(rx, ry, visible && rx >= 0 && ry >= 0 && rx < monitor.Width && ry < monitor.Height);
    }

    private void CursorLoop()
    {
        var tracker = new CursorTracker();
        int lastX = int.MinValue, lastY = int.MinValue;
        var lastVisible = false;
        while (!_stop)
        {
            try
            {
                Thread.Sleep(15);
                if (!_permissions().Screen) continue;
                if (_helper is { } helper && helper.Desktop != DesktopState.Normal)
                {
                    // Masaüstüne dönünce şekil ve konum yeniden gönderilir.
                    tracker = new CursorTracker();
                    lastX = int.MinValue;
                    continue;
                }
                var monitor = _currentMonitor;
                if (monitor == null || !tracker.Poll(out var x, out var y, out var visible, out var shape)) continue;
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
    }

    private void DisposeMedia()
    {
        DisposeCapture();
        _encoder?.Dispose();
        _encoder = null;
        if (_halfBuffer != null)
        {
            NativeMemory.AlignedFree(_halfBuffer);
            _halfBuffer = null;
        }
    }

    public void Dispose()
    {
        _stop = true;
        if (_thread.IsAlive && !_thread.Join(1500)) Log.Info("Yakalama iş parçacığı zamanında durmadı.");
        _cursorThread.Join(300);
    }
}
