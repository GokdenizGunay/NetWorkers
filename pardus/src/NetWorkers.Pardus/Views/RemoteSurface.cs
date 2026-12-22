using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using NetWorkers.Media;

namespace NetWorkers.Views;

/// <summary>
/// Uzak ekranın çizildiği yüzey: son kare en-boy oranı korunarak sığdırılır; uzak imleç ve (cihaz sahibi kullanırken) mavi
/// imleç ayrıca çizilir. Kare kopyalama arayüz iş parçacığında, yalnızca yeni kare geldiğinde yapılır.
/// </summary>
public sealed unsafe class RemoteSurface : Control
{
    private WriteableBitmap? _frame;
    private WriteableBitmap? _cursor;
    private CursorImage? _cursorImage;
    private int _cursorX, _cursorY;
    private bool _cursorVisible;
    private (int X, int Y)? _bluePointer;

    /// <summary>Uzak ekranın gerçek boyutu (fare konumları bu ölçektedir); görüntü küçültülmüş olabilir.</summary>
    public int RemoteWidth { get; set; }
    public int RemoteHeight { get; set; }

    public bool HasFrame => _frame != null;

    /// <summary>Yeni kareyi kopyalar; kare yoksa false.</summary>
    public bool Present(FrameExchange exchange)
    {
        var updated = exchange.TryRead((data, width, height, stride) =>
        {
            if (_frame == null || _frame.PixelSize.Width != width || _frame.PixelSize.Height != height)
            {
                _frame?.Dispose();
                _frame = new WriteableBitmap(new PixelSize(width, height), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
            }
            using var fb = _frame.Lock();
            if (fb.RowBytes == stride)
            {
                Buffer.MemoryCopy(data, (void*)fb.Address, (long)fb.RowBytes * height, (long)stride * height);
            }
            else
            {
                for (var y = 0; y < height; y++)
                    Buffer.MemoryCopy(data + y * stride, (byte*)fb.Address + y * fb.RowBytes, fb.RowBytes, width * 4);
            }
        });
        if (updated) InvalidateVisual();
        return updated;
    }

    public void SetCursorShape(CursorImage image)
    {
        _cursorImage = image;
        _cursor?.Dispose();
        _cursor = new WriteableBitmap(new PixelSize(image.Width, image.Height), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
        using (var fb = _cursor.Lock())
        {
            fixed (byte* src = image.Pixels)
            {
                for (var y = 0; y < image.Height; y++)
                    Buffer.MemoryCopy(src + y * image.Width * 4, (byte*)fb.Address + y * fb.RowBytes, fb.RowBytes, image.Width * 4);
            }
        }
        InvalidateVisual();
    }

    public void SetCursorPosition(int x, int y, bool visible)
    {
        _cursorX = x;
        _cursorY = y;
        _cursorVisible = visible;
        InvalidateVisual();
    }

    /// <summary>Cihaz sahibi kullanırken destekçinin kendi konumu (yalnızca gösterilir).</summary>
    public void SetBluePointer((int X, int Y)? position)
    {
        _bluePointer = position;
        InvalidateVisual();
    }

    /// <summary>Görüntünün yüzey içindeki alanı (sığdırılmış).</summary>
    public Rect ImageRect
    {
        get
        {
            var w = RemoteWidth > 0 ? RemoteWidth : _frame?.PixelSize.Width ?? 16;
            var h = RemoteHeight > 0 ? RemoteHeight : _frame?.PixelSize.Height ?? 9;
            var bounds = Bounds;
            if (bounds.Width <= 0 || bounds.Height <= 0) return default;
            var scale = Math.Min(bounds.Width / w, bounds.Height / h);
            var dw = w * scale;
            var dh = h * scale;
            return new Rect((bounds.Width - dw) / 2, (bounds.Height - dh) / 2, dw, dh);
        }
    }

    /// <summary>Yüzeydeki noktayı uzak ekran pikseline çevirir; görüntünün dışındaysa null.</summary>
    public (int X, int Y)? ToRemote(Point p, bool clamp = false)
    {
        var rect = ImageRect;
        if (rect.Width <= 0 || RemoteWidth <= 0 || RemoteHeight <= 0) return null;
        var x = (p.X - rect.X) / rect.Width * RemoteWidth;
        var y = (p.Y - rect.Y) / rect.Height * RemoteHeight;
        if (!clamp && (x < 0 || y < 0 || x >= RemoteWidth || y >= RemoteHeight)) return null;
        return ((int)Math.Clamp(x, 0, RemoteWidth - 1), (int)Math.Clamp(y, 0, RemoteHeight - 1));
    }

    public override void Render(DrawingContext context)
    {
        context.FillRectangle(Brushes.Black, new Rect(Bounds.Size));
        if (_frame == null) return;
        var rect = ImageRect;
        using (context.PushRenderOptions(new RenderOptions { BitmapInterpolationMode = BitmapInterpolationMode.MediumQuality }))
            context.DrawImage(_frame, new Rect(0, 0, _frame.PixelSize.Width, _frame.PixelSize.Height), rect);

        var scale = RemoteWidth > 0 ? rect.Width / RemoteWidth : 1;
        if (_cursorVisible && _cursor != null && _cursorImage != null)
        {
            var x = rect.X + (_cursorX - _cursorImage.HotX) * scale;
            var y = rect.Y + (_cursorY - _cursorImage.HotY) * scale;
            var cs = Math.Max(scale, 0.75);
            context.DrawImage(_cursor, new Rect(0, 0, _cursorImage.Width, _cursorImage.Height),
                new Rect(x, y, _cursorImage.Width * cs, _cursorImage.Height * cs));
        }
        if (_bluePointer is { } blue)
        {
            var origin = new Point(rect.X + blue.X * scale, rect.Y + blue.Y * scale);
            context.DrawGeometry(new SolidColorBrush(Color.Parse("#B33B82F6")), new Pen(Brushes.White, 1.2), BlueArrow.Create(origin, 1.0));
        }
    }
}

/// <summary>Mavi ok imleci (iki tarafta da aynı şekil).</summary>
public static class BlueArrow
{
    public static Geometry Create(Point o, double s)
    {
        var g = new StreamGeometry();
        using var c = g.Open();
        c.BeginFigure(o, true);
        c.LineTo(new Point(o.X, o.Y + 20 * s));
        c.LineTo(new Point(o.X + 5 * s, o.Y + 15.5 * s));
        c.LineTo(new Point(o.X + 8.5 * s, o.Y + 23 * s));
        c.LineTo(new Point(o.X + 11.5 * s, o.Y + 21.5 * s));
        c.LineTo(new Point(o.X + 8 * s, o.Y + 14.5 * s));
        c.LineTo(new Point(o.X + 14 * s, o.Y + 14 * s));
        c.EndFigure(true);
        return g;
    }
}
