using System.Runtime.InteropServices;

namespace NetWorkers.Media;

/// <summary>Sistem imlecinin görüntüsü (öncelenmiş alfa BGRA) ve sıcak noktası.</summary>
public sealed record CursorImage(int HotX, int HotY, int Width, int Height, byte[] Pixels);

/// <summary>
/// İmleç konumunu ve şeklini izler. İmleç kareye gömülmez; ayrı gönderildiği için ekran durgunken imleç hareketi
/// görüntü kodlamaz ve destekçi tarafında gecikmesiz çizilebilir.
/// </summary>
public sealed unsafe class CursorTracker
{
    private IntPtr _lastHandle;

    /// <summary>Şu anki durum. <paramref name="shape"/> yalnızca şekil değiştiğinde dolu döner.</summary>
    public bool Poll(out int x, out int y, out bool visible, out CursorImage? shape)
    {
        shape = null;
        x = y = 0;
        visible = false;
        var info = new CursorInfo { Size = Marshal.SizeOf<CursorInfo>() };
        if (!GetCursorInfo(ref info)) return false;
        x = info.X;
        y = info.Y;
        visible = (info.Flags & 1) != 0 && info.Handle != IntPtr.Zero;
        if (visible && info.Handle != _lastHandle)
        {
            _lastHandle = info.Handle;
            shape = Render(info.Handle);
        }
        return true;
    }

    /// <summary>
    /// İmleci siyah ve beyaz zemine çizip iki sonuçtan alfayı hesaplar. Böylece maskeli eski imleçler de
    /// (yazı imleci gibi) doğru görünür.
    /// </summary>
    private static CursorImage? Render(IntPtr cursor)
    {
        if (!GetIconInfo(cursor, out var icon)) return null;
        try
        {
            if (GetObject(icon.Mask, Marshal.SizeOf<BitmapHeader>(), out BitmapHeader header) == 0) return null;
            var width = header.Width;
            var height = icon.Color == IntPtr.Zero ? header.Height / 2 : header.Height;
            if (width <= 0 || height <= 0 || width > 256 || height > 256) return null;

            var black = Draw(cursor, width, height, 0x00000000);
            var white = Draw(cursor, width, height, 0x00FFFFFF);
            if (black == null || white == null) return null;

            var pixels = new byte[width * height * 4];
            for (var i = 0; i < pixels.Length; i += 4)
            {
                var alpha = 255 - Math.Clamp(Math.Max(white[i] - black[i], Math.Max(white[i + 1] - black[i + 1], white[i + 2] - black[i + 2])), 0, 255);
                pixels[i] = black[i];
                pixels[i + 1] = black[i + 1];
                pixels[i + 2] = black[i + 2];
                pixels[i + 3] = (byte)alpha;
            }
            return new CursorImage(icon.HotspotX, icon.HotspotY, width, height, pixels);
        }
        finally
        {
            if (icon.Mask != IntPtr.Zero) DeleteObject(icon.Mask);
            if (icon.Color != IntPtr.Zero) DeleteObject(icon.Color);
        }
    }

    private static byte[]? Draw(IntPtr cursor, int width, int height, uint background)
    {
        var screen = GetDC(IntPtr.Zero);
        var mem = CreateCompatibleDC(screen);
        var info = new BitmapInfoHeader { Size = Marshal.SizeOf<BitmapInfoHeader>(), Width = width, Height = -height, Planes = 1, BitCount = 32 };
        var bitmap = CreateDIBSection(screen, ref info, 0, out var bits, IntPtr.Zero, 0);
        try
        {
            if (bitmap == IntPtr.Zero) return null;
            var previous = SelectObject(mem, bitmap);
            new Span<uint>((void*)bits, width * height).Fill(background);
            DrawIconEx(mem, 0, 0, cursor, width, height, 0, IntPtr.Zero, 3 /* DI_NORMAL */);
            var result = new byte[width * height * 4];
            Marshal.Copy(bits, result, 0, result.Length);
            SelectObject(mem, previous);
            return result;
        }
        finally
        {
            if (bitmap != IntPtr.Zero) DeleteObject(bitmap);
            DeleteDC(mem);
            ReleaseDC(IntPtr.Zero, screen);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CursorInfo
    {
        public int Size;
        public int Flags;
        public IntPtr Handle;
        public int X, Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IconInfo
    {
        public bool IsIcon;
        public int HotspotX, HotspotY;
        public IntPtr Mask, Color;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapHeader
    {
        public int Type, Width, Height, WidthBytes;
        public short Planes, BitsPixel;
        public IntPtr Bits;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeader
    {
        public int Size, Width, Height;
        public short Planes, BitCount;
        public int Compression, SizeImage, XPels, YPels, ClrUsed, ClrImportant;
    }

    [DllImport("user32.dll")] private static extern bool GetCursorInfo(ref CursorInfo info);
    [DllImport("user32.dll")] private static extern bool GetIconInfo(IntPtr icon, out IconInfo info);
    [DllImport("user32.dll")] private static extern bool DrawIconEx(IntPtr hdc, int x, int y, IntPtr icon, int w, int h, int step, IntPtr brush, int flags);
    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hwnd, IntPtr hdc);
    [DllImport("gdi32.dll", EntryPoint = "GetObjectW")] private static extern int GetObject(IntPtr obj, int size, out BitmapHeader header);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateDIBSection(IntPtr hdc, ref BitmapInfoHeader info, uint usage, out IntPtr bits, IntPtr section, uint offset);
}
