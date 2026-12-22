using SkiaSharp;

namespace NetWorkers.Media;

/// <summary>
/// JPEG kodlama/çözme (Skia içindeki libjpeg-turbo). Pardus'tan Windows'a görüntü JPEG ile gider: Windows sürümünün çözücüsü
/// JPEG'i her zaman destekler ve ek kodek kurulumu gerekmez.
/// </summary>
public static unsafe class JpegCodec
{
    /// <summary>BGRA kaynağı (gerekirse küçülterek) JPEG'e kodlar.</summary>
    public static byte[]? Encode(IntPtr bgra, int width, int height, int stride, int targetWidth, int targetHeight, int quality)
    {
        var info = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Opaque);
        using var source = new SKPixmap(info, bgra, stride);
        var options = new SKJpegEncoderOptions(quality, SKJpegEncoderDownsample.Downsample420, SKJpegEncoderAlphaOption.Ignore);
        if (targetWidth == width && targetHeight == height)
        {
            using var data = source.Encode(options);
            return data?.ToArray();
        }
        using var scaled = new SKBitmap(new SKImageInfo(targetWidth, targetHeight, SKColorType.Bgra8888, SKAlphaType.Opaque));
        using (var dst = scaled.PeekPixels())
        {
            if (!source.ScalePixels(dst, SKFilterQuality.Low)) return null;
            using var data = dst.Encode(options);
            return data?.ToArray();
        }
    }

    /// <summary>BGRA görüntüyü hedef boyuta küçültür (H.264 kodlayıcıdan önce, büyük ekranlar için).</summary>
    public static void Scale(IntPtr bgra, int width, int height, int stride, IntPtr target, int targetWidth, int targetHeight)
    {
        using var source = new SKPixmap(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Opaque), bgra, stride);
        using var dst = new SKPixmap(new SKImageInfo(targetWidth, targetHeight, SKColorType.Bgra8888, SKAlphaType.Opaque), target, targetWidth * 4);
        if (!source.ScalePixels(dst, SKFilterQuality.Low)) throw new InvalidOperationException("Görüntü küçültülemedi");
    }

    /// <summary>JPEG kareyi çözüp <paramref name="exchange"/> ile yayımlar.</summary>
    public static void Decode(ReadOnlySpan<byte> jpeg, int width, int height, FrameExchange exchange)
    {
        using var data = SKData.CreateCopy(jpeg);
        using var codec = SKCodec.Create(data) ?? throw new ArgumentException("Geçersiz JPEG");
        var info = new SKImageInfo(codec.Info.Width, codec.Info.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
        var target = exchange.BeginWrite(info.Width, info.Height);
        var result = codec.GetPixels(info, (IntPtr)target, info.RowBytes, new SKCodecOptions());
        if (result is not (SKCodecResult.Success or SKCodecResult.IncompleteInput)) throw new ArgumentException("JPEG çözülemedi: " + result);
        exchange.CommitWrite();
    }
}
