using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using NetWorkers.Core;

namespace NetWorkers.Platform
{

/// <summary>
/// Destekçinin görüntüsünde görünmemesi gereken pencereler (sohbet penceresi). Arayüz pencereleri
/// açılınca X pencere kimliklerini kaydeder, kapanınca siler. Windows sürümündeki "yakalamadan hariç tut" özelliğinin karşılığı.
/// </summary>
public static class CaptureExclusion
{
    private static readonly ConcurrentDictionary<IntPtr, byte> Windows = new();

    public static void Add(IntPtr window)
    {
        if (window != IntPtr.Zero) Windows[window] = 0;
    }

    public static void Remove(IntPtr window) => Windows.TryRemove(window, out _);

    public static IntPtr[] Snapshot() => [.. Windows.Keys];
}

}

namespace NetWorkers.Platform.X11
{
    /// <summary>
    /// Yakalanan karede kendi pencerelerimizin kapladığı alanları, altlarındaki pencerelerin içeriğiyle yeniden çizer.
    /// X11'de bir pencere ekran yakalamasından çıkarılamaz; ancak birleştirici (compositor) çalışırken her üst düzey pencerenin
    /// görüntüsü ayrı bir pixmap'te durur (XComposite). Bu alanlar için yığın sırasıyla (alttan üste, saydamlık karıştırılarak)
    /// altta kalan pencereler çizilir; sonuç, pencerelerimiz hiç yokmuş gibi görünür. Birleştirici yoksa alan kenar
    /// piksellerden doldurulur.
    /// <para>
    /// Maliyet: her X sorgusu sunucudan yanıt bekler. Pencere yığını (konumlar, eşlenme durumu) bu yüzden önbellekte tutulur ve
    /// yalnızca kök penceredeki yapı olayları (taşıma, boyut, eşleme, yığın sırası) gelince ya da en geç her saniye yenilenir.
    /// Durgun masaüstünde kare başına yalnızca alttaki pencerelerin görüntüsü okunur.
    /// </para>
    /// </summary>
    internal sealed unsafe class X11ExclusionPainter
    {
        private const int IsViewable = 2;
        private const int InputOnly = 2;
        private const long SubstructureNotifyMask = 1L << 19;
        private const long PropertyChangeMask = 1L << 22;
        private const int CreateNotify = 16, DestroyNotify = 17, UnmapNotify = 18, MapNotify = 19, ReparentNotify = 21,
            ConfigureNotify = 22, GravityNotify = 24, CirculateNotify = 26, PropertyNotify = 28;

        [DllImport("libX11.so.6")] private static extern int XQueryTree(IntPtr d, IntPtr w, out IntPtr root, out IntPtr parent, out IntPtr children, out uint count);
        [DllImport("libX11.so.6")] private static extern int XGetWindowAttributes(IntPtr d, IntPtr w, out WindowAttributes a);
        [DllImport("libX11.so.6")] private static extern int XFreePixmap(IntPtr d, IntPtr pixmap);
        [DllImport("libX11.so.6")] private static extern IntPtr XInternAtom(IntPtr d, string name, bool onlyIfExists);
        [DllImport("libX11.so.6")] private static extern int XSelectInput(IntPtr d, IntPtr w, long mask);
        [DllImport("libX11.so.6")] private static extern int XGetWindowProperty(IntPtr d, IntPtr w, IntPtr property, long offset, long length, bool delete,
            IntPtr reqType, out IntPtr actualType, out int actualFormat, out ulong items, out ulong bytesAfter, out IntPtr prop);
        [DllImport("libXcomposite.so.1")] private static extern bool XCompositeQueryExtension(IntPtr d, out int eventBase, out int errorBase);
        [DllImport("libXcomposite.so.1")] private static extern IntPtr XCompositeNameWindowPixmap(IntPtr d, IntPtr w);

        [StructLayout(LayoutKind.Sequential)]
        private struct WindowAttributes
        {
            public int X, Y, Width, Height, BorderWidth, Depth;
            public IntPtr Visual, Root;
            public int Class, BitGravity, WinGravity, BackingStore;
            public ulong BackingPlanes, BackingPixel;
            public int SaveUnder;
            public IntPtr Colormap;
            public int MapInstalled, MapState;
            public long AllEventMasks, YourEventMask, DoNotPropagateMask;
            public int OverrideRedirect;
            public IntPtr Screen;
        }

        /// <summary>Kök altındaki bir pencerenin önbellekteki durumu.</summary>
        private sealed class Entry
        {
            /// <summary>"Hiç bakılmadı": saat farkı hesabında taşma olmayacak kadar eski bir an.</summary>
            public const long NotChecked = -1_000_000;

            public IntPtr Window;
            public int X, Y, Width, Height, Depth;
            public bool Viewable;
            public bool InputOnly;
            public bool Shown = true;
            public long ShownCheckedAt = NotChecked;
        }

        private readonly IntPtr _display;
        private readonly IntPtr _root;
        private readonly bool _composite;
        private readonly Dictionary<IntPtr, IntPtr> _topLevelOf = [];
        private readonly Dictionary<IntPtr, Entry> _entries = [];
        private readonly List<Entry> _stack = [];
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private bool _stackDirty = true;
        private bool _restack;
        private long _stackBuiltAt;
        private bool _listening;
        private bool _loggedFallback;
        private int _width, _height;
        private IntPtr _atomWmState, _atomNetWmState, _atomHidden, _atomDesktop, _atomCurrentDesktop, _atomRootPixmap, _atomEsetroot;
        private long _currentDesktop = -1;

        public X11ExclusionPainter(IntPtr display, IntPtr root)
        {
            _display = display;
            _root = root;
            try
            {
                _composite = XCompositeQueryExtension(display, out _, out _);
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
            {
                _composite = false;
            }
        }

        // ------------------------------------------------------------------ X olayları ve yığın önbelleği

        private void Listen()
        {
            if (_listening) return;
            _listening = true;
            XSelectInput(_display, _root, SubstructureNotifyMask | PropertyChangeMask);
        }

        /// <summary>Bekleyen olayları okur (yanıt beklemez) ve önbelleği günceller.</summary>
        private void DrainEvents()
        {
            XEvent ev;
            while (Xlib.XPending(_display) > 0)
            {
                Xlib.XNextEvent(_display, &ev);
                var raw = (byte*)&ev;
                var window = *(IntPtr*)(raw + 40);
                switch (ev.Type)
                {
                    case ConfigureNotify:
                        if (_entries.TryGetValue(window, out var e))
                        {
                            e.X = *(int*)(raw + 48);
                            e.Y = *(int*)(raw + 52);
                            var border = *(int*)(raw + 64);
                            e.Width = *(int*)(raw + 56) + 2 * border;
                            e.Height = *(int*)(raw + 60) + 2 * border;
                        }
                        else
                        {
                            _stackDirty = true;
                        }
                        // "above" alanı yığın sırasının değiştiğini söyleyebilir; sırayı tek sorguyla yeniden okumak yeterli.
                        _restack = true;
                        break;
                    case MapNotify:
                    case UnmapNotify:
                        if (_entries.TryGetValue(window, out var m))
                        {
                            m.Viewable = ev.Type == MapNotify;
                            m.ShownCheckedAt = Entry.NotChecked;
                        }
                        else
                        {
                            _stackDirty = true;
                        }
                        break;
                    case CirculateNotify:
                        _restack = true;
                        break;
                    case CreateNotify:
                    case DestroyNotify:
                    case ReparentNotify:
                    case GravityNotify:
                        _stackDirty = true;
                        break;
                    case PropertyNotify:
                        // Kökteki özellikler: etkin pencere, istemci listesi, çalışma alanı, duvar kâğıdı. Simge durumuna küçültme
                        // gibi istemci durumu değişiklikleri çoğu zaman bunlardan biriyle birlikte gelir.
                        _currentDesktop = -2;
                        foreach (var entry in _stack) entry.ShownCheckedAt = Entry.NotChecked;
                        break;
                }
            }
        }

        private void RebuildStack()
        {
            _stackDirty = false;
            _restack = false;
            _stackBuiltAt = _clock.ElapsedMilliseconds;
            if (XQueryTree(_display, _root, out _, out _, out var list, out var count) == 0 || list == IntPtr.Zero)
            {
                _stack.Clear();
                return;
            }
            var seen = new HashSet<IntPtr>();
            _stack.Clear();
            for (var i = 0; i < count; i++)
            {
                var w = ((IntPtr*)list)[i];
                seen.Add(w);
                if (!_entries.TryGetValue(w, out var e))
                {
                    Xlib.LastErrorCode = 0;
                    if (XGetWindowAttributes(_display, w, out var a) == 0 || Xlib.LastErrorCode != 0) continue;
                    e = new Entry
                    {
                        Window = w,
                        X = a.X,
                        Y = a.Y,
                        Width = a.Width + 2 * a.BorderWidth,
                        Height = a.Height + 2 * a.BorderWidth,
                        Depth = a.Depth,
                        Viewable = a.MapState == IsViewable,
                        InputOnly = a.Class == InputOnly,
                    };
                    _entries[w] = e;
                }
                _stack.Add(e);
            }
            Xlib.XFree(list);
            foreach (var gone in _entries.Keys.Where(k => !seen.Contains(k)).ToList()) _entries.Remove(gone);
        }

        /// <summary>Yalnızca sıra değiştiyse: tek sorgu, mevcut kayıtlar yeniden kullanılır.</summary>
        private void Restack()
        {
            _restack = false;
            if (XQueryTree(_display, _root, out _, out _, out var list, out var count) == 0 || list == IntPtr.Zero) return;
            _stack.Clear();
            var missing = false;
            for (var i = 0; i < count; i++)
            {
                if (_entries.TryGetValue(((IntPtr*)list)[i], out var e)) _stack.Add(e);
                else missing = true;
            }
            Xlib.XFree(list);
            if (missing) RebuildStack();
        }

        private void RefreshStack()
        {
            Listen();
            DrainEvents();
            // Olay kaçırılırsa (ör. özellik değişikliği kökte görünmezse) en geç bir saniyede bir tam tazeleme.
            if (_clock.ElapsedMilliseconds - _stackBuiltAt > 1000)
            {
                _entries.Clear();
                RebuildStack();
            }
            else if (_stackDirty)
            {
                RebuildStack(); // yalnızca yeni pencereler sorgulanır
            }
            else if (_restack)
            {
                Restack();
            }
        }

        // ------------------------------------------------------------------ Pencere özellikleri

        private IntPtr Atom(ref IntPtr cache, string name)
        {
            if (cache == IntPtr.Zero) cache = XInternAtom(_display, name, false);
            return cache;
        }

        /// <summary>Bir pencere özelliğinin 32 bitlik değerleri (yoksa boş).</summary>
        private long[] Property32(IntPtr window, IntPtr atom)
        {
            Xlib.LastErrorCode = 0;
            if (XGetWindowProperty(_display, window, atom, 0, 64, false, IntPtr.Zero, out var type, out var format, out var items, out _, out var prop) != 0
                || Xlib.LastErrorCode != 0)
            {
                return [];
            }
            try
            {
                if (prop == IntPtr.Zero || type == IntPtr.Zero || format != 32 || items == 0) return [];
                // Xlib 32 bitlik özellikleri istemci tarafında long (64 bit) dizisi olarak verir.
                var values = new long[items];
                for (var i = 0; i < (int)items; i++) values[i] = ((long*)prop)[i];
                return values;
            }
            finally
            {
                if (prop != IntPtr.Zero) Xlib.XFree(prop);
            }
        }

        /// <summary>Çerçevenin altındaki istemci penceresi (WM_STATE taşıyan); bulunamazsa sıfır.</summary>
        private IntPtr ClientOf(IntPtr window, int depth = 0)
        {
            if (Property32(window, Atom(ref _atomWmState, "WM_STATE")).Length > 0) return window;
            if (depth >= 2) return IntPtr.Zero;
            if (XQueryTree(_display, window, out _, out _, out var children, out var count) == 0 || children == IntPtr.Zero) return IntPtr.Zero;
            try
            {
                for (var i = (int)count - 1; i >= 0; i--)
                {
                    var found = ClientOf(((IntPtr*)children)[i], depth + 1);
                    if (found != IntPtr.Zero) return found;
                }
            }
            finally
            {
                Xlib.XFree(children);
            }
            return IntPtr.Zero;
        }

        /// <summary>
        /// Birleştiricili pencere yöneticileri (Muffin/Mutter) simge durumundaki ve başka çalışma alanındaki pencereleri eşlenmiş
        /// (IsViewable) bırakıp yalnızca çizmez. Bunlar ekranda görünmediği için yeniden çizime katılmamalı. Sonuç önbelleklenir.
        /// </summary>
        private bool IsShownOnScreen(Entry entry)
        {
            var now = _clock.ElapsedMilliseconds;
            if (now - entry.ShownCheckedAt < 1000) return entry.Shown;
            entry.ShownCheckedAt = now;
            entry.Shown = QueryShown(entry.Window);
            return entry.Shown;
        }

        private bool QueryShown(IntPtr window)
        {
            var client = ClientOf(window);
            if (client == IntPtr.Zero) return true; // Yönetilmeyen (override-redirect) pencere: eşlenmişse görünür.
            var wmState = Property32(client, Atom(ref _atomWmState, "WM_STATE"));
            if (wmState.Length > 0 && wmState[0] == 3) return false; // IconicState
            var hidden = Atom(ref _atomHidden, "_NET_WM_STATE_HIDDEN");
            foreach (var state in Property32(client, Atom(ref _atomNetWmState, "_NET_WM_STATE")))
            {
                if ((IntPtr)state == hidden) return false;
            }
            if (_currentDesktop == -2)
            {
                var current = Property32(_root, Atom(ref _atomCurrentDesktop, "_NET_CURRENT_DESKTOP"));
                _currentDesktop = current.Length > 0 ? current[0] : -1;
            }
            if (_currentDesktop >= 0)
            {
                var desktop = Property32(client, Atom(ref _atomDesktop, "_NET_WM_DESKTOP"));
                if (desktop.Length > 0 && (desktop[0] & 0xFFFFFFFF) != 0xFFFFFFFF && desktop[0] != _currentDesktop) return false;
            }
            return true;
        }

        /// <summary>İstemci penceresinin kök altındaki atası (pencere yöneticisinin çerçevesi ya da kendisi).</summary>
        private IntPtr TopLevel(IntPtr window)
        {
            if (_topLevelOf.TryGetValue(window, out var cached)) return cached;
            var current = window;
            for (var i = 0; i < 16; i++)
            {
                if (XQueryTree(_display, current, out _, out var parent, out var children, out _) == 0) return IntPtr.Zero;
                if (children != IntPtr.Zero) Xlib.XFree(children);
                if (parent == _root || parent == IntPtr.Zero) break;
                current = parent;
            }
            // Yeniden üst pencere atanması (WM yeniden başlarsa) nadirdir; önbellek pencere kapanınca temizlenir.
            _topLevelOf[window] = current;
            return current;
        }

        /// <summary>Kök pencerenin duvar kâğıdı pixmap'i (masaüstü ortamı yayımladıysa).</summary>
        private IntPtr WallpaperPixmap()
        {
            foreach (var atom in new[] { Atom(ref _atomRootPixmap, "_XROOTPMAP_ID"), Atom(ref _atomEsetroot, "ESETROOT_PMAP_ID") })
            {
                if (atom == IntPtr.Zero) continue;
                if (XGetWindowProperty(_display, _root, atom, 0, 1, false, IntPtr.Zero, out _, out var format, out var items, out _, out var prop) != 0) continue;
                try
                {
                    if (prop != IntPtr.Zero && format == 32 && items >= 1) return *(IntPtr*)prop;
                }
                finally
                {
                    if (prop != IntPtr.Zero) Xlib.XFree(prop);
                }
            }
            return IntPtr.Zero;
        }

        private void PaintWallpaper(byte* buffer, int stride, int screenX, int screenY, (int X, int Y, int W, int H) rect)
        {
            var pixmap = WallpaperPixmap();
            if (pixmap == IntPtr.Zero) return;
            Xlib.LastErrorCode = 0;
            var image = Xlib.XGetImage(_display, pixmap, screenX, screenY, (uint)rect.W, (uint)rect.H, Xlib.AllPlanes, Xlib.ZPixmap);
            if (image == IntPtr.Zero) return;
            try
            {
                var header = (XImageHeader*)image;
                if (Xlib.LastErrorCode != 0 || header->BitsPerPixel != 32) return;
                for (var y = 0; y < rect.H; y++)
                {
                    var src = (uint*)((byte*)header->Data + (long)y * header->BytesPerLine);
                    var dst = (uint*)(buffer + (long)(rect.Y + y) * stride) + rect.X;
                    for (var x = 0; x < rect.W; x++) dst[x] = src[x] | 0xFF000000;
                }
            }
            finally
            {
                Xlib.XDestroyImage(image);
            }
        }

        // ------------------------------------------------------------------ Boyama

        /// <param name="buffer">Ekran görüntüsü (BGRA, monitörün sol üstünden).</param>
        public void Paint(byte* buffer, int stride, int monitorX, int monitorY, int width, int height)
        {
            _width = width;
            _height = height;
            var excluded = CaptureExclusion.Snapshot();
            if (excluded.Length == 0)
            {
                _topLevelOf.Clear();
                return;
            }
            foreach (var key in _topLevelOf.Keys.Where(k => !excluded.Contains(k)).ToList()) _topLevelOf.Remove(key);

            var ours = new HashSet<IntPtr>();
            foreach (var w in excluded)
            {
                var top = TopLevel(w);
                if (top != IntPtr.Zero) ours.Add(top);
            }

            RefreshStack();

            var recompose = new List<(int X, int Y, int W, int H)>();
            var fill = new List<(int X, int Y, int W, int H)>();
            var below = new List<Entry>(_stack.Count);
            foreach (var e in _stack)
            {
                if (!e.Viewable || e.InputOnly) continue;
                if (ours.Contains(e.Window))
                {
                    var x0 = Math.Max(e.X, monitorX) - monitorX;
                    var y0 = Math.Max(e.Y, monitorY) - monitorY;
                    var x1 = Math.Min(e.X + e.Width, monitorX + width) - monitorX;
                    var y1 = Math.Min(e.Y + e.Height, monitorY + height) - monitorY;
                    if (x1 > x0 && y1 > y0) (_composite ? recompose : fill).Add((x0, y0, x1 - x0, y1 - y0));
                }
                else
                {
                    below.Add(e);
                }
            }

            foreach (var rect in recompose)
            {
                if (!Recompose(buffer, stride, monitorX, monitorY, rect, below)) FillFromEdges(buffer, stride, width, height, rect);
            }
            foreach (var rect in fill) FillFromEdges(buffer, stride, width, height, rect);
        }

        private bool Recompose(byte* buffer, int stride, int monitorX, int monitorY, (int X, int Y, int W, int H) rect, List<Entry> below)
        {
            // Taban: Cinnamon duvar kâğıdını pencere olarak değil birleştiricide çizer. Önce yakın piksellerden yaklaşık bir zemin,
            // üstüne kök pencerenin duvar kâğıdı görüntüsü (_XROOTPMAP_ID), en üste de alttan üste pencereler.
            FillFromEdges(buffer, stride, _width, _height, rect);
            var screenX = monitorX + rect.X;
            var screenY = monitorY + rect.Y;
            PaintWallpaper(buffer, stride, screenX, screenY, rect);

            var painted = false;
            foreach (var e in below)
            {
                var ix0 = Math.Max(screenX, e.X);
                var iy0 = Math.Max(screenY, e.Y);
                var ix1 = Math.Min(screenX + rect.W, e.X + e.Width);
                var iy1 = Math.Min(screenY + rect.H, e.Y + e.Height);
                if (ix1 <= ix0 || iy1 <= iy0) continue;
                if (!IsShownOnScreen(e)) continue;

                Xlib.LastErrorCode = 0;
                var pixmap = XCompositeNameWindowPixmap(_display, e.Window);
                if (pixmap == IntPtr.Zero) continue;
                IntPtr image = IntPtr.Zero;
                try
                {
                    image = Xlib.XGetImage(_display, pixmap, ix0 - e.X, iy0 - e.Y, (uint)(ix1 - ix0), (uint)(iy1 - iy0), Xlib.AllPlanes, Xlib.ZPixmap);
                    if (image == IntPtr.Zero || Xlib.LastErrorCode != 0)
                    {
                        // Önbellekteki konum eskimiş olabilir (pencere bu arada taşındı/kapandı): bir sonraki karede tam tazeleme.
                        _stackDirty = true;
                        continue;
                    }
                    var header = (XImageHeader*)image;
                    if (header->BitsPerPixel != 32) continue;
                    var argb = e.Depth == 32;
                    for (var y = 0; y < iy1 - iy0; y++)
                    {
                        var src = (uint*)((byte*)header->Data + (long)y * header->BytesPerLine);
                        var dst = (uint*)(buffer + (long)(iy0 - monitorY + y) * stride) + (ix0 - monitorX);
                        for (var x = 0; x < ix1 - ix0; x++)
                        {
                            var s = src[x];
                            if (!argb)
                            {
                                dst[x] = s | 0xFF000000;
                                continue;
                            }
                            var alpha = s >> 24;
                            if (alpha == 0) continue;
                            if (alpha == 255)
                            {
                                dst[x] = s;
                                continue;
                            }
                            // Öncelenmiş alfa ile "üstüne" karıştırma (gölgeler, yarı saydam paneller).
                            var d = dst[x];
                            var inv = 255 - alpha;
                            var b = (s & 0xFF) + ((d & 0xFF) * inv + 127) / 255;
                            var g = ((s >> 8) & 0xFF) + (((d >> 8) & 0xFF) * inv + 127) / 255;
                            var r = ((s >> 16) & 0xFF) + (((d >> 16) & 0xFF) * inv + 127) / 255;
                            dst[x] = 0xFF000000 | (Math.Min(r, 255) << 16) | (Math.Min(g, 255) << 8) | Math.Min(b, 255);
                        }
                    }
                    painted = true;
                }
                finally
                {
                    if (image != IntPtr.Zero) Xlib.XDestroyImage(image);
                    XFreePixmap(_display, pixmap);
                }
            }
            if (!painted && !_loggedFallback)
            {
                _loggedFallback = true;
                Log.Info("Pencere birleştirici görüntüsü alınamadı; panel alanı kenarlardan dolduruluyor.");
            }
            return painted;
        }

        /// <summary>
        /// Alanı, hemen bitişiğindeki satır/sütundan uzatarak doldurur. Ekranın içine bakan kenar seçilir: üstteki şerit alttaki
        /// satırdan, alttaki şerit üstteki satırdan doldurulur.
        /// </summary>
        private static void FillFromEdges(byte* buffer, int stride, int width, int height, (int X, int Y, int W, int H) rect)
        {
            var wide = rect.W >= rect.H;
            int sx = 0, sy = 0;
            if (wide)
            {
                var belowRow = rect.Y + rect.H;
                var aboveRow = rect.Y - 1;
                var preferBelow = rect.Y + rect.H / 2 < height / 2;
                sy = preferBelow ? (belowRow < height ? belowRow : Math.Max(0, aboveRow)) : (aboveRow >= 0 ? aboveRow : Math.Min(height - 1, belowRow));
            }
            else
            {
                var rightCol = rect.X + rect.W;
                var leftCol = rect.X - 1;
                var preferRight = rect.X + rect.W / 2 < width / 2;
                sx = preferRight ? (rightCol < width ? rightCol : Math.Max(0, leftCol)) : (leftCol >= 0 ? leftCol : Math.Min(width - 1, rightCol));
            }
            for (var y = rect.Y; y < rect.Y + rect.H; y++)
            {
                var row = (uint*)(buffer + (long)y * stride);
                if (wide)
                {
                    var src = (uint*)(buffer + (long)sy * stride);
                    new ReadOnlySpan<uint>(src + rect.X, rect.W).CopyTo(new Span<uint>(row + rect.X, rect.W));
                }
                else
                {
                    var value = row[sx];
                    new Span<uint>(row + rect.X, rect.W).Fill(value);
                }
            }
        }
    }
}
