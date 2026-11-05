using System.Runtime.InteropServices;

namespace NetWorkers.Views;

/// <summary>
/// Saydam (katmanlı) pencereyi tıklamalara ve imlece karşı geçirgen yapar. Destekçi görmediği pencerelere takılmasın diye kullanılır:
/// Windows bu pencereyi isabet denetiminde atlar, fare olayları ve imleç şekli altındaki pencereden gelir.
/// </summary>
internal static class ClickThrough
{
    private const int GwlExStyle = -20;
    private const long WsExTransparent = 0x20;

    public static void Apply(IntPtr hwnd, bool on)
    {
        if (hwnd == IntPtr.Zero) return;
        var style = GetWindowLongPtr(hwnd, GwlExStyle).ToInt64();
        var next = on ? style | WsExTransparent : style & ~WsExTransparent;
        if (next != style) SetWindowLongPtr(hwnd, GwlExStyle, new IntPtr(next));
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern IntPtr GetWindowLongPtr(IntPtr hwnd, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] private static extern IntPtr SetWindowLongPtr(IntPtr hwnd, int index, IntPtr value);
}
