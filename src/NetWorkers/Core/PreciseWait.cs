using System.Runtime.InteropServices;

namespace NetWorkers.Core;

/// <summary>
/// Yüksek çözünürlüklü bekleme (Windows 10 1803+). Thread.Sleep sistem saatinin adımlarına bağlıdır (yaklaşık 15,6 ms); bu sınıf sistem
/// geneli zamanlayıcı ayarını değiştirmeden, boşta beklerken CPU harcamadan yaklaşık 1 ms hassasiyet verir.
/// </summary>
public sealed class PreciseWait : IDisposable
{
    private const uint HighResolution = 0x2;
    private const uint TimerAllAccess = 0x1F0003;
    private IntPtr _timer = CreateWaitableTimerExW(IntPtr.Zero, IntPtr.Zero, HighResolution, TimerAllAccess);

    public void Wait(int ms)
    {
        if (ms <= 0) return;
        if (_timer != IntPtr.Zero)
        {
            var due = -10_000L * ms;
            if (SetWaitableTimer(_timer, ref due, 0, IntPtr.Zero, IntPtr.Zero, false))
            {
                WaitForSingleObject(_timer, (uint)ms + 100);
                return;
            }
        }
        Thread.Sleep(ms);
    }

    public void Dispose()
    {
        if (_timer != IntPtr.Zero) CloseHandle(_timer);
        _timer = IntPtr.Zero;
    }

    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr CreateWaitableTimerExW(IntPtr attributes, IntPtr name, uint flags, uint access);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool SetWaitableTimer(IntPtr timer, ref long due, int period, IntPtr routine, IntPtr arg, bool resume);
    [DllImport("kernel32.dll")] private static extern uint WaitForSingleObject(IntPtr handle, uint ms);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);
}
