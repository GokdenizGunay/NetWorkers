using System.Windows;
using System.Windows.Media;

namespace NetWorkers.Views;

/// <summary>
/// Destekçinin mavi oku: ince beyaz dış hat, yuvarlak köşeler. 24 birimlik alanda vektör olarak çizilir; her DPI'da nettir.
/// Köşeler kalın yuvarlak kalemle yumuşatılır: önce beyaz, üstüne biraz daha ince mavi aynı şekil. Normal Windows okundan biraz büyüktür.
/// </summary>
public static class BlueCursors
{
    public const double Size = 26;
    public const double Opacity = 0.7;
    private const double Units = 24;
    private const string ArrowPath = "M6.2 4.6V17.4L9.9 14.3 12.5 19.8 14.5 18.9 12 13.5H17Z";

    private static readonly Color Blue = Color.FromRgb(0x1E, 0x8F, 0xFF);
    private static ImageSource? _arrow;

    /// <summary>Görüntünün sol üstünden okun ucuna uzaklık, verilen genişlikteki görüntü için.</summary>
    public static Point HotspotFor(double size) => new(5.7 * size / Units, 4.1 * size / Units);

    public static ImageSource Arrow
    {
        get
        {
            if (_arrow != null) return _arrow;
            var geometry = Geometry.Parse(ArrowPath);
            var group = new DrawingGroup();
            // Alanı sabitler: tıklama noktası kaymaz.
            group.Children.Add(new GeometryDrawing(Brushes.Transparent, null, new RectangleGeometry(new Rect(0, 0, Units, Units))));
            group.Children.Add(new GeometryDrawing(Brushes.White, MakePen(Colors.White, 3), geometry));
            group.Children.Add(new GeometryDrawing(new SolidColorBrush(Blue), MakePen(Blue, 2), geometry));
            var image = new DrawingImage(group);
            image.Freeze();
            return _arrow = image;
        }
    }

    private static Pen MakePen(Color color, double thickness) => new(new SolidColorBrush(color), thickness)
    {
        LineJoin = PenLineJoin.Round,
        StartLineCap = PenLineCap.Round,
        EndLineCap = PenLineCap.Round,
    };
}
