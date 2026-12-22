using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using NetWorkers.Media;

namespace NetWorkers.Views;

/// <summary>
/// Paylaşılan ekranın çevresindeki yumuşak kenarlı mavi çerçeve. Ekranı kaplayan tek bir pencere yerine dört ince katmandır: tıklamalar
/// geçer, odak almaz, kaplanan alan küçük olduğu için oyun ve videoları etkilemez. Windows 10 2004 ve sonrasında ekran yakalamaya da
/// girmez; destekçi temiz görüntü görür. Boyutlar fiziksel piksel olduğundan WPF penceresi yerine doğrudan <see cref="HwndSource"/> kullanılır.
/// </summary>
public sealed class FrameOverlay
{
    private const byte ColorR = 0x1E;
    private const byte ColorG = 0x8F;
    private const byte ColorB = 0xFF;
    private const double MaxAlpha = 0.45;
    private const int FadeInMs = 600;
    private const int FadeOutMs = 350;

    private sealed record Strip(HwndSource Source, Image Image);

    private readonly List<Strip> _strips = [];
    private MonitorInfo? _monitor;
    private bool _visible = true;

    /// <summary>Çerçeveyi verilen ekranda yumuşakça gösterir; önceki ekrandaki yumuşakça kaybolur.</summary>
    public void ShowOn(MonitorInfo monitor)
    {
        if (_monitor == monitor) return;
        FadeOutAndClose();
        _monitor = monitor;

        var t = Math.Clamp(monitor.Height / 32, 28, 72);
        // Üst ve alt şeritler köşeleri içerir; yan şeritler aralarına oturur (bindirme olmaz, köşede renk koyulaşmaz).
        var rects = new (int X, int Y, int W, int H)[]
        {
            (0, 0, monitor.Width, t),
            (0, monitor.Height - t, monitor.Width, t),
            (0, t, t, monitor.Height - 2 * t),
            (monitor.Width - t, t, t, monitor.Height - 2 * t),
        };

        foreach (var (x, y, w, h) in rects)
        {
            var image = new Image { Source = RenderStrip(x, y, w, h, monitor.Width, monitor.Height, t), Stretch = Stretch.Fill, Opacity = 0, IsHitTestVisible = false };
            var source = new HwndSource(new HwndSourceParameters("NetWorkersFrame")
            {
                PositionX = monitor.X + x,
                PositionY = monitor.Y + y,
                Width = w,
                Height = h,
                WindowStyle = unchecked((int)WsPopup),
                ExtendedWindowStyle = (int)(WsExTransparent | WsExToolWindow | WsExNoActivate | WsExTopmost),
                UsesPerPixelOpacity = true,
            })
            {
                RootVisual = image,
            };
#if DEBUG
            // Geliştirici çerçeveyi ekran görüntüsünde doğrulayabilsin.
            if (Environment.GetEnvironmentVariable("NW_FRAME_CAPTURABLE") != "1")
#endif
            if (Environment.OSVersion.Version.Build >= 19041) SetWindowDisplayAffinity(source.Handle, WdaExcludeFromCapture);
            SetWindowPos(source.Handle, HwndTopmost, monitor.X + x, monitor.Y + y, w, h, SwpNoActivate | SwpShowWindow);
            _strips.Add(new Strip(source, image));
            if (_visible) Fade(image, 1);
        }
    }

    /// <summary>Kontrol cihaz sahibindeyken çerçeve yumuşakça kaybolur, destekçiye dönünce geri gelir.</summary>
    public void SetVisible(bool visible)
    {
        if (_visible == visible) return;
        _visible = visible;
        foreach (var strip in _strips) Fade(strip.Image, visible ? 1 : 0);
    }

    private static void Fade(Image image, double to) =>
        image.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(to, TimeSpan.FromMilliseconds(to > 0 ? FadeInMs : FadeOutMs))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        });

    /// <summary>Tam ekran uygulamalar öne geçerse çerçeveyi yeniden en üste alır.</summary>
    public void KeepOnTop()
    {
        foreach (var strip in _strips)
            SetWindowPos(strip.Source.Handle, HwndTopmost, 0, 0, 0, 0, SwpNoActivate | SwpNoMove | SwpNoSize);
    }

    public void Hide()
    {
        FadeOutAndClose();
        _monitor = null;
    }

    private void FadeOutAndClose()
    {
        foreach (var strip in _strips)
        {
            var fade = new DoubleAnimation(strip.Image.Opacity, 0, TimeSpan.FromMilliseconds(FadeOutMs));
            var finished = false;
            void Close()
            {
                if (finished) return;
                finished = true;
                strip.Source.Dispose();
            }
            fade.Completed += (_, _) => Close();
            strip.Image.BeginAnimation(UIElement.OpacityProperty, fade);
            // Animasyon saati ilerlemezse (ekran kilitli) katman ekranda kalmasın.
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(FadeOutMs + 250) };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                Close();
            };
            timer.Start();
        }
        _strips.Clear();
    }

    /// <summary>Şeridin öncelenmiş alfalı görüntüsü: ekranın kenarından içeriye doğru yumuşakça solar, köşelerde birleşir.</summary>
    private static BitmapSource RenderStrip(int x, int y, int w, int h, int screenW, int screenH, int thickness)
    {
        var pixels = new byte[w * h * 4];
        for (var row = 0; row < h; row++)
        {
            var sy = y + row;
            var edgeY = Math.Min(sy, screenH - 1 - sy);
            for (var col = 0; col < w; col++)
            {
                var sx = x + col;
                var edge = Math.Min(edgeY, Math.Min(sx, screenW - 1 - sx));
                if (edge >= thickness) continue;
                // Kenarda dolu, içeri doğru hızla azalan sönüm: keskin çizgi yerine ışıma görünümü.
                var f = 1.0 - edge / (double)thickness;
                var alpha = MaxAlpha * f * f * f;
                var i = (row * w + col) * 4;
                pixels[i] = (byte)(ColorB * alpha);
                pixels[i + 1] = (byte)(ColorG * alpha);
                pixels[i + 2] = (byte)(ColorR * alpha);
                pixels[i + 3] = (byte)(255 * alpha);
            }
        }
        var bitmap = BitmapSource.Create(w, h, 96, 96, PixelFormats.Pbgra32, null, pixels, w * 4);
        bitmap.Freeze();
        return bitmap;
    }

    private const uint WsPopup = 0x80000000;
    private const long WsExTopmost = 0x08;
    private const long WsExTransparent = 0x20;
    private const long WsExToolWindow = 0x80;
    private const long WsExNoActivate = 0x08000000;
    private const uint WdaExcludeFromCapture = 0x11;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpShowWindow = 0x0040;
    private static readonly IntPtr HwndTopmost = new(-1);

    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] private static extern bool SetWindowDisplayAffinity(IntPtr hwnd, uint affinity);
}
