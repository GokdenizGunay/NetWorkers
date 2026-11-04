using System.Runtime.InteropServices;

namespace NetWorkers.Media;

/// <summary>Bir ekranın sanal masaüstündeki konumu (fiziksel piksel; uygulama PerMonitorV2 DPI uyumludur).</summary>
public sealed record MonitorInfo(int Index, string DeviceName, int X, int Y, int Width, int Height, bool Primary);

public static class Monitors
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MonitorInfoEx
    {
        public int Size;
        public Rect Monitor;
        public Rect Work;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Device;
    }

    private delegate bool MonitorEnumProc(IntPtr monitor, IntPtr hdc, IntPtr rect, IntPtr data);

    [DllImport("user32.dll")]
    private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, MonitorEnumProc callback, IntPtr data);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfoEx info);

    /// <summary>Bağlı ekranlar: birincil ekran önce, sonra soldan sağa.</summary>
    public static List<MonitorInfo> List()
    {
        var raw = new List<MonitorInfoEx>();
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (handle, _, _, _) =>
        {
            var info = new MonitorInfoEx { Size = Marshal.SizeOf<MonitorInfoEx>() };
            if (GetMonitorInfo(handle, ref info)) raw.Add(info);
            return true;
        }, IntPtr.Zero);

        return raw
            .OrderByDescending(m => (m.Flags & 1) != 0)
            .ThenBy(m => m.Monitor.Left)
            .ThenBy(m => m.Monitor.Top)
            .Select((m, i) => new MonitorInfo(i, m.Device, m.Monitor.Left, m.Monitor.Top,
                m.Monitor.Right - m.Monitor.Left, m.Monitor.Bottom - m.Monitor.Top, (m.Flags & 1) != 0))
            .ToList();
    }
}
