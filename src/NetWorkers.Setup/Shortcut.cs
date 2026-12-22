using System.Runtime.InteropServices;

namespace NetWorkers.Setup;

/// <summary>.lnk oluşturur. NativeAOT'ta hazır COM sarmalayıcısı olmadığı için IShellLinkW doğrudan sanal tablosundan çağrılır.</summary>
internal static unsafe partial class Shortcut
{
    private static readonly Guid ShellLink = new("00021401-0000-0000-C000-000000000046");
    private static readonly Guid ShellLinkW = new("000214F9-0000-0000-C000-000000000046");
    private static readonly Guid PersistFile = new("0000010b-0000-0000-C000-000000000046");

    public static void Create(string link, string target, string directory, string description)
    {
        Marshal.ThrowExceptionForHR(CoInitializeEx(IntPtr.Zero, 2) is var init && init < 0 && init != unchecked((int)0x80010106) ? init : 0);
        void** shell = null;
        void** file = null;
        try
        {
            Marshal.ThrowExceptionForHR(CoCreateInstance(ShellLink, IntPtr.Zero, 1, ShellLinkW, (void**)&shell));
            var table = (void**)*shell;
            Set(table[20], shell, target);       // SetPath
            Set(table[9], shell, directory);     // SetWorkingDirectory
            Set(table[7], shell, description);   // SetDescription
            var id = PersistFile;
            Marshal.ThrowExceptionForHR(((delegate* unmanaged<void*, Guid*, void**, int>)table[0])(shell, &id, (void**)&file));
            fixed (char* path = link)
                Marshal.ThrowExceptionForHR(((delegate* unmanaged<void*, char*, int, int>)((void**)*file)[6])(file, path, 1)); // Save
        }
        finally
        {
            if (file != null) ((delegate* unmanaged<void*, uint>)((void**)*file)[2])(file);
            if (shell != null) ((delegate* unmanaged<void*, uint>)((void**)*shell)[2])(shell);
        }
    }

    private static void Set(void* method, void* self, string value)
    {
        fixed (char* text = value) Marshal.ThrowExceptionForHR(((delegate* unmanaged<void*, char*, int>)method)(self, text));
    }

    [LibraryImport("ole32.dll")] private static partial int CoInitializeEx(IntPtr reserved, uint mode);
    [LibraryImport("ole32.dll")] private static partial int CoCreateInstance(in Guid type, IntPtr outer, uint context, in Guid iface, void** result);
}
