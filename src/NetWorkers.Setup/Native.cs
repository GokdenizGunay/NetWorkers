using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace NetWorkers.Setup;

internal static unsafe partial class Native
{
    // ------------------------------------------------------------------ Yetki

    public static bool IsElevated()
    {
        if (!OpenProcessToken(-1, 0x0008, out var token)) throw new Win32Exception();
        try
        {
            uint elevated = 0;
            return GetTokenInformation(token, 20 /* TokenElevation */, &elevated, 4, out _) && elevated != 0;
        }
        finally
        {
            CloseHandle(token);
        }
    }

    /// <summary>Süreci Gezgin'in (normal) yetkisiyle başlatır.</summary>
    public static void StartAsShellUser(string exe, string[] args)
    {
        var token = IntPtr.Zero;
        var primary = IntPtr.Zero;
        GetWindowThreadProcessId(GetShellWindow(), out var pid);
        var shell = pid == 0 ? IntPtr.Zero : OpenProcess(0x1000, false, pid);
        try
        {
            if (shell == IntPtr.Zero) throw new InvalidOperationException("Kurulum dosyasını çift tıklayarak açın.");
            if (!OpenProcessToken(shell, 0x0002 | 0x0008, out token)
                || !DuplicateTokenEx(token, 0x0001 | 0x0002 | 0x0008 | 0x0080 | 0x0100, IntPtr.Zero, 2, 1, out primary)) throw new Win32Exception();
            var startup = new StartupInfo { Size = sizeof(StartupInfo) };
            fixed (char* line = CommandLine(exe, args))
                if (!CreateProcessWithTokenW(primary, 0, exe, line, 0, IntPtr.Zero, Path.GetDirectoryName(exe), &startup, out var info)) throw new Win32Exception();
                else info.Close();
        }
        finally
        {
            if (primary != IntPtr.Zero) CloseHandle(primary);
            if (token != IntPtr.Zero) CloseHandle(token);
            if (shell != IntPtr.Zero) CloseHandle(shell);
        }
    }

    /// <summary>SYSTEM'den: uygulamayı oturumdaki kullanıcının kendi yetkisi ve ortamıyla başlatır.</summary>
    public static void StartInSession(uint session, string exe, string[] args)
    {
        if (!WTSQueryUserToken(session, out var token)) return;
        var environment = IntPtr.Zero;
        try
        {
            CreateEnvironmentBlock(out environment, token, false);
            fixed (char* desktop = "winsta0\\default\0")
            fixed (char* line = CommandLine(exe, args))
            {
                var startup = new StartupInfo { Size = sizeof(StartupInfo), Desktop = desktop };
                if (CreateProcessAsUserW(token, exe, line, IntPtr.Zero, IntPtr.Zero, false, 0x400 /* UNICODE_ENVIRONMENT */, environment,
                        Path.GetDirectoryName(exe), &startup, out var info)) info.Close();
            }
        }
        finally
        {
            if (environment != IntPtr.Zero) DestroyEnvironmentBlock(environment);
            CloseHandle(token);
        }
    }

    private static char[] CommandLine(string exe, string[] args)
    {
        var line = new StringBuilder().Append('"').Append(exe).Append('"');
        foreach (var arg in args)
        {
            // Yollar ve bayraklar: tırnak içeremez; sondaki ters eğik çizgi kapanış tırnağını kaçırmamalı.
            line.Append(" \"").Append(arg.Replace("\"", "")).Append(arg.EndsWith('\\') ? "\\" : "").Append('"');
        }
        return [.. line.ToString(), '\0'];
    }

    // ------------------------------------------------------------------ Süreçler

    public static List<(uint Pid, string Path)> Processes()
    {
        var result = new List<(uint, string)>();
        var buffer = new char[1024];
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                var pid = (uint)process.Id;
                var handle = OpenProcess(0x1000, false, pid);
                if (handle == IntPtr.Zero) continue;
                var length = buffer.Length;
                fixed (char* path = buffer)
                    if (QueryFullProcessImageNameW(handle, 0, path, ref length)) result.Add((pid, new string(path, 0, length)));
                CloseHandle(handle);
            }
        }
        return result;
    }

    public static uint SessionOf(uint pid) => ProcessIdToSessionId(pid, out var session) ? session : uint.MaxValue;

    public static void Terminate(uint pid)
    {
        var handle = OpenProcess(0x0001 | 0x00100000 /* TERMINATE | SYNCHRONIZE */, false, pid);
        if (handle == IntPtr.Zero) return;
        TerminateProcess(handle, 0);
        WaitForSingleObject(handle, 5000);
        CloseHandle(handle);
    }

    /// <summary>Adlandırılmış kanalı açan süreç; kanal yoksa 0.</summary>
    public static uint PipeServer(string name)
    {
        // SECURITY_SQOS_PRESENT | SECURITY_ANONYMOUS: karşı taraf bu sürecin kimliğine bürünemez.
        using var pipe = CreateFileW(@"\\.\pipe\" + name, 0x80000000, 0, IntPtr.Zero, 3, 0x00100000, IntPtr.Zero);
        return !pipe.IsInvalid && GetNamedPipeServerProcessId(pipe.DangerousGetHandle(), out var pid) ? pid : 0;
    }

    public static bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint pid) => GetNamedPipeServerProcessId(pipe.DangerousGetHandle(), out pid);

    public static void DeleteOnReboot(string path) => MoveFileExW(path, null, 4);

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfo
    {
        public int Size;
        public char* Reserved, Desktop, Title;
        public int X, Y, XSize, YSize, XChars, YChars, Fill, Flags;
        public short ShowWindow, Reserved2Size;
        public IntPtr Reserved2, StdInput, StdOutput, StdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInfo
    {
        public IntPtr Process, Thread;
        public int ProcessId, ThreadId;

        public readonly void Close()
        {
            CloseHandle(Process);
            CloseHandle(Thread);
        }
    }

    [LibraryImport("user32.dll", EntryPoint = "MessageBoxW", StringMarshalling = StringMarshalling.Utf16)] public static partial int MessageBox(IntPtr owner, string text, string title, uint type);
    [LibraryImport("user32.dll")] private static partial IntPtr GetShellWindow();
    [LibraryImport("user32.dll")] private static partial uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [LibraryImport("kernel32.dll", EntryPoint = "FindResourceW", StringMarshalling = StringMarshalling.Utf16)] public static partial IntPtr FindResource(IntPtr module, string name, nint type);
    [LibraryImport("kernel32.dll")] public static partial IntPtr LoadResource(IntPtr module, IntPtr info);
    [LibraryImport("kernel32.dll")] public static partial IntPtr LockResource(IntPtr resource);
    [LibraryImport("kernel32.dll")] public static partial uint SizeofResource(IntPtr module, IntPtr info);
    [LibraryImport("kernel32.dll", SetLastError = true)] private static partial IntPtr OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint pid);
    [LibraryImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool CloseHandle(IntPtr handle);
    [LibraryImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool TerminateProcess(IntPtr process, uint code);
    [LibraryImport("kernel32.dll")] private static partial uint WaitForSingleObject(IntPtr handle, uint timeout);
    [LibraryImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool ProcessIdToSessionId(uint pid, out uint session);
    [LibraryImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool QueryFullProcessImageNameW(IntPtr process, uint flags, char* path, ref int size);
    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool MoveFileExW(string from, string? to, uint flags);
    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);
    [LibraryImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool GetNamedPipeServerProcessId(IntPtr pipe, out uint pid);
    [LibraryImport("advapi32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);
    [LibraryImport("advapi32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool GetTokenInformation(IntPtr token, int kind, void* info, int size, out int needed);
    [LibraryImport("advapi32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool DuplicateTokenEx(IntPtr token, uint access, IntPtr attributes, int level, int type, out IntPtr copy);
    [LibraryImport("advapi32.dll", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CreateProcessWithTokenW(IntPtr token, uint logon, string application, char* line, uint flags, IntPtr environment, string? directory, StartupInfo* startup, out ProcessInfo info);
    [LibraryImport("advapi32.dll", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CreateProcessAsUserW(IntPtr token, string application, char* line, IntPtr processAttributes, IntPtr threadAttributes,
        [MarshalAs(UnmanagedType.Bool)] bool inherit, uint flags, IntPtr environment, string? directory, StartupInfo* startup, out ProcessInfo info);
    [LibraryImport("wtsapi32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool WTSQueryUserToken(uint session, out IntPtr token);
    [LibraryImport("userenv.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool CreateEnvironmentBlock(out IntPtr environment, IntPtr token, [MarshalAs(UnmanagedType.Bool)] bool inherit);
    [LibraryImport("userenv.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool DestroyEnvironmentBlock(IntPtr environment);
}
