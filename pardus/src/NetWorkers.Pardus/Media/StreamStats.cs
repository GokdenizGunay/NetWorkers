using System.Diagnostics;
using NetWorkers.Core;

namespace NetWorkers.Media;

/// <summary>
/// Görüntü boru hattının aşama süreleri (yakalama, gizleme, karşılaştırma, kodlama). Oturum sırasında 5 saniyede bir,
/// o arada kare gönderildiyse log'a tek satır yazılır; ağır aşamayı görmek için.
/// </summary>
public static class StreamStats
{
    public enum Stage { Grab, Exclusion, Compare, Encode }

    private static readonly long[] Ticks = new long[4];
    private static long _frames, _bytes, _polls;
    private static long _windowStart = Stopwatch.GetTimestamp();

    public static long Now => Stopwatch.GetTimestamp();

    public static void Add(Stage stage, long startTimestamp) =>
        Interlocked.Add(ref Ticks[(int)stage], Stopwatch.GetTimestamp() - startTimestamp);

    public static void Poll() => Interlocked.Increment(ref _polls);

    public static void Frame(int bytes)
    {
        Interlocked.Increment(ref _frames);
        Interlocked.Add(ref _bytes, bytes);
    }

    /// <summary>Akış iş parçacığından çağrılır; süre dolduysa özet yazıp sayaçları sıfırlar.</summary>
    public static void MaybeLog(string encoder)
    {
        var now = Stopwatch.GetTimestamp();
        var elapsed = (now - _windowStart) / (double)Stopwatch.Frequency;
        if (elapsed < 5) return;
        var frames = Interlocked.Exchange(ref _frames, 0);
        var bytes = Interlocked.Exchange(ref _bytes, 0);
        var polls = Interlocked.Exchange(ref _polls, 0);
        var ms = new double[4];
        for (var i = 0; i < 4; i++) ms[i] = Interlocked.Exchange(ref Ticks[i], 0) * 1000.0 / Stopwatch.Frequency;
        _windowStart = now;
        if (frames == 0) return;
        var p = Math.Max(1, polls);
        Log.Info($"Akış: {frames / elapsed:0.0} kare/sn, {bytes * 8 / elapsed / 1e6:0.0} Mbit/sn, ort. kare {bytes / frames / 1024.0:0} KB ({encoder}) | " +
            $"tur başına ms: yakalama {ms[0] / p:0.0}, gizleme {ms[1] / p:0.0}, karşılaştırma {ms[2] / p:0.0} ({polls} tur) | kodlama {ms[3] / frames:0.0} ms/kare");
    }
}
