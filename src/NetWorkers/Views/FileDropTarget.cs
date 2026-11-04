using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Interop;

namespace NetWorkers.Views;

/// <summary>
/// Dosya bırakma. Uygulama yönetici olarak çalıştığında Windows, normal yetkili Dosya Gezgini'nden gelen OLE sürükle-bırakı engeller.
/// Eski WM_DROPFILES yolu ise pencere bazında açılabilir; bu yüzden WPF'in AllowDrop özelliği yerine o kullanılır.
/// </summary>
public static class FileDropTarget
{
    private const int WmDropFiles = 0x0233;
    private const uint WmCopyData = 0x004A;
    private const uint WmCopyGlobalData = 0x0049;
    private const uint MsgFltAllow = 1;

    public static void Enable(IntPtr hwnd, Action<string[]> dropped)
    {
        foreach (var message in new[] { (uint)WmDropFiles, WmCopyData, WmCopyGlobalData })
            ChangeWindowMessageFilterEx(hwnd, message, MsgFltAllow, IntPtr.Zero);
        DragAcceptFiles(hwnd, true);
        HwndSource.FromHwnd(hwnd)?.AddHook((IntPtr _, int msg, IntPtr wParam, IntPtr _, ref bool handled) =>
        {
            if (msg != WmDropFiles) return IntPtr.Zero;
            handled = true;
            dropped(Read(wParam));
            return IntPtr.Zero;
        });
    }

    private static string[] Read(IntPtr drop)
    {
        try
        {
            var count = DragQueryFile(drop, 0xFFFFFFFF, null, 0);
            var paths = new string[count];
            for (uint i = 0; i < count; i++)
            {
                var builder = new StringBuilder((int)DragQueryFile(drop, i, null, 0) + 1);
                DragQueryFile(drop, i, builder, (uint)builder.Capacity);
                paths[i] = builder.ToString();
            }
            return paths;
        }
        finally
        {
            DragFinish(drop);
        }
    }

    [DllImport("user32.dll")] private static extern bool ChangeWindowMessageFilterEx(IntPtr hwnd, uint message, uint action, IntPtr status);
    [DllImport("shell32.dll")] private static extern void DragAcceptFiles(IntPtr hwnd, bool accept);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, EntryPoint = "DragQueryFileW")] private static extern uint DragQueryFile(IntPtr drop, uint index, StringBuilder? file, uint size);
    [DllImport("shell32.dll")] private static extern void DragFinish(IntPtr drop);
}
