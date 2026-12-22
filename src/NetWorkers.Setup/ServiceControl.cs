using System.ComponentModel;
using System.Runtime.InteropServices;

namespace NetWorkers.Setup;

/// <summary>Windows hizmet yöneticisi.</summary>
internal static unsafe partial class ServiceControl
{
    private const int NotFound = 1060;
    private const int AlreadyRunning = 1056;
    private const int NotActive = 1062;

    private static T With<T>(string name, uint access, Func<IntPtr, T> action, T missing)
    {
        var manager = OpenSCManager(null, null, 0x0001);
        if (manager == IntPtr.Zero) throw new Win32Exception();
        try
        {
            var service = OpenService(manager, name, access);
            if (service == IntPtr.Zero)
            {
                var error = Marshal.GetLastPInvokeError();
                return error == NotFound ? missing : throw new Win32Exception(error);
            }
            try
            {
                return action(service);
            }
            finally
            {
                CloseServiceHandle(service);
            }
        }
        finally
        {
            CloseServiceHandle(manager);
        }
    }

    public static void CreateOrUpdate(string name, string displayName, string commandLine, string description)
    {
        const uint all = 0xF01FF;
        var updated = With(name, all, service =>
        {
            if (!ChangeServiceConfig(service, 0x10, 2, 1, commandLine, null, IntPtr.Zero, null, "LocalSystem", null, displayName)) throw new Win32Exception();
            Describe(service, description);
            return true;
        }, false);
        if (updated) return;

        var manager = OpenSCManager(null, null, 0x0002);
        if (manager == IntPtr.Zero) throw new Win32Exception();
        try
        {
            var service = CreateService(manager, name, displayName, all, 0x10 /* OWN_PROCESS */, 2 /* AUTO_START */, 1 /* ERROR_NORMAL */, commandLine,
                null, IntPtr.Zero, null, null, null);
            if (service == IntPtr.Zero) throw new Win32Exception();
            Describe(service, description);
            CloseServiceHandle(service);
        }
        finally
        {
            CloseServiceHandle(manager);
        }
    }

    private static void Describe(IntPtr service, string description)
    {
        fixed (char* text = description)
        {
            var value = (IntPtr)text;
            ChangeServiceConfig2(service, 1, &value);
        }
        // Çökerse yeniden başlar.
        var actions = stackalloc uint[] { 1, 5000, 1, 30000, 0, 0 };
        var failure = new FailureActions { ResetPeriod = 86400, Count = 3, Actions = (IntPtr)actions };
        ChangeServiceConfig2(service, 2, &failure);
    }

    public static void Start(string name) => With(name, 0x0010, service =>
        StartService(service, 0, IntPtr.Zero) || Marshal.GetLastPInvokeError() == AlreadyRunning ? true : throw new Win32Exception(), false);

    public static void Stop(string name) => With(name, 0x0020 | 0x0004, service =>
    {
        if (!ControlService(service, 1, out _))
        {
            var error = Marshal.GetLastPInvokeError();
            if (error == NotActive) return true;
            if (error is not (1061 or 1053)) throw new Win32Exception(error);
        }
        for (var i = 0; i < 80; i++)
        {
            if (!QueryServiceStatusEx(service, 0, out var status, sizeof(Status), out _)) throw new Win32Exception();
            if (status.State == 1) return true;
            Thread.Sleep(250);
        }
        // Takılmış hizmetin süreci StopApp'te sonlandırılır.
        return false;
    }, true);

    public static uint ProcessId(string name) => With(name, 0x0004, service =>
        QueryServiceStatusEx(service, 0, out var status, sizeof(Status), out _) && status.State is 4 or 2 ? status.ProcessId : 0u, 0u);

    public static void Delete(string name) => With(name, 0x10000, service => DeleteService(service) || Marshal.GetLastPInvokeError() == 1072 ? true : throw new Win32Exception(), true);

    [StructLayout(LayoutKind.Sequential)]
    private struct Status
    {
        public uint Type, State, Accepted, ExitCode, SpecificCode, CheckPoint, WaitHint, ProcessId, Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FailureActions
    {
        public uint ResetPeriod;
        public IntPtr RebootMessage, Command;
        public uint Count;
        public IntPtr Actions;
    }

    [LibraryImport("advapi32.dll", EntryPoint = "OpenSCManagerW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial IntPtr OpenSCManager(string? machine, string? database, uint access);
    [LibraryImport("advapi32.dll", EntryPoint = "OpenServiceW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial IntPtr OpenService(IntPtr manager, string name, uint access);
    [LibraryImport("advapi32.dll", EntryPoint = "CreateServiceW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial IntPtr CreateService(IntPtr manager, string name, string display, uint access, uint type, uint start, uint error, string path,
        string? group, IntPtr tag, string? dependencies, string? account, string? password);
    [LibraryImport("advapi32.dll", EntryPoint = "ChangeServiceConfigW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ChangeServiceConfig(IntPtr service, uint type, uint start, uint error, string? path, string? group, IntPtr tag,
        string? dependencies, string? account, string? password, string? display);
    [LibraryImport("advapi32.dll", EntryPoint = "ChangeServiceConfig2W", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ChangeServiceConfig2(IntPtr service, int level, void* info);
    [LibraryImport("advapi32.dll", EntryPoint = "StartServiceW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool StartService(IntPtr service, int count, IntPtr args);
    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ControlService(IntPtr service, uint control, out Status status);
    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool QueryServiceStatusEx(IntPtr service, int level, out Status status, int size, out int needed);
    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeleteService(IntPtr service);
    [LibraryImport("advapi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseServiceHandle(IntPtr handle);
}
