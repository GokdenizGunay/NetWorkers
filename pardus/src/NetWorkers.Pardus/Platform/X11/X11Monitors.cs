using NetWorkers.Media;

namespace NetWorkers.Platform.X11;

/// <summary>XRandR ile etkin ekranlar; birincil ekran ilk sıradadır. RandR yoksa tüm X ekranı tek ekran sayılır.</summary>
internal static unsafe class X11Monitors
{
    public static List<MonitorInfo> List()
    {
        var display = Xlib.Open();
        if (display == IntPtr.Zero) return [];
        try
        {
            var screen = Xlib.XDefaultScreen(display);
            var root = Xlib.XRootWindow(display, screen);
            var raw = new List<(int X, int Y, int W, int H, bool Primary)>();
            try
            {
                var monitors = Xlib.XRRGetMonitors(display, root, true, out var count);
                if (monitors != null)
                {
                    for (var i = 0; i < count; i++)
                    {
                        var m = monitors[i];
                        if (m.Width > 0 && m.Height > 0) raw.Add((m.X, m.Y, m.Width, m.Height, m.Primary != 0));
                    }
                    Xlib.XRRFreeMonitors(monitors);
                }
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
            {
            }
            if (raw.Count == 0)
                raw.Add((0, 0, Xlib.XDisplayWidth(display, screen), Xlib.XDisplayHeight(display, screen), true));
            if (!raw.Any(r => r.Primary)) raw[0] = raw[0] with { Primary = true };
            var ordered = raw.OrderByDescending(r => r.Primary).ThenBy(r => r.X).ThenBy(r => r.Y).ToList();
            return ordered.Select((r, i) => new MonitorInfo(i, r.X, r.Y, r.W, r.H, r.Primary)).ToList();
        }
        finally
        {
            Xlib.Close(display);
        }
    }
}
