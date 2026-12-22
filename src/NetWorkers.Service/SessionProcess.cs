using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using NetWorkers.Core;

namespace NetWorkers.Service;

/// <summary>
/// Hizmetin kendi SYSTEM yetkisiyle kullanıcının oturumunda başlattığı süreç (onay penceresi ya da yardımcı). Veriler komut satırından
/// değil stdin'den gider. Süreç bir iş nesnesine bağlıdır: hizmet kapanırsa Windows onu da kapatır. UIAccess, pencerelerin normal
/// programların "her zaman üstte" pencerelerinin altında kalmamasını sağlar.
/// </summary>
internal sealed class SessionProcess : IDisposable
{
    private readonly SafeProcessHandle _process;
    private readonly SafeFileHandle _job;

    public FileStream Input { get; }
    public FileStream Output { get; }

    private SessionProcess(SafeProcessHandle process, SafeFileHandle job, FileStream input, FileStream output)
    {
        _process = process;
        _job = job;
        Input = input;
        Output = output;
    }

    public static SessionProcess Start(uint session, string role)
    {
        var exe = Environment.ProcessPath ?? throw new InvalidOperationException();
        var token = IntPtr.Zero;
        var primary = IntPtr.Zero;
        var attributes = IntPtr.Zero;
        var handleList = IntPtr.Zero;
        SafeFileHandle? childIn = null, childOut = null, input = null, output = null, job = null;
        var info = default(ProcessInformation);
        try
        {
            Check(OpenProcessToken(GetCurrentProcess(), 0x0002 | 0x0008 /* DUPLICATE | QUERY */, out token));
            Check(DuplicateTokenEx(token, 0x02000000 /* MAXIMUM_ALLOWED */, IntPtr.Zero, 2, 1 /* primary */, out primary));
            Check(SetTokenInformation(primary, 12 /* TokenSessionId */, ref session, 4));
            uint uiAccess = 1;
            Check(SetTokenInformation(primary, 26 /* TokenUIAccess */, ref uiAccess, 4));

            CreateInheritablePipe(out childIn, out input, childReads: true);
            CreateInheritablePipe(out output, out childOut, childReads: false);

            job = CreateJobObject(IntPtr.Zero, null);
            if (job.IsInvalid) throw new Win32Exception();
            var limits = new JobLimits { LimitFlags = 0x2000 /* KILL_ON_JOB_CLOSE */ };
            Check(SetInformationJobObject(job, 9, ref limits, Marshal.SizeOf<JobLimits>()));

            // Yalnızca iki boru ucu devralınır.
            nint size = 0;
            InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref size);
            attributes = Marshal.AllocHGlobal(size);
            Check(InitializeProcThreadAttributeList(attributes, 1, 0, ref size));
            handleList = Marshal.AllocHGlobal(IntPtr.Size * 2);
            Marshal.WriteIntPtr(handleList, 0, childIn.DangerousGetHandle());
            Marshal.WriteIntPtr(handleList, IntPtr.Size, childOut.DangerousGetHandle());
            Check(UpdateProcThreadAttribute(attributes, 0, 0x00020002 /* HANDLE_LIST */, handleList, IntPtr.Size * 2, IntPtr.Zero, IntPtr.Zero));

            var startup = new StartupInfoEx
            {
                Size = Marshal.SizeOf<StartupInfoEx>(),
                Desktop = @"winsta0\default",
                Flags = 0x100 /* USESTDHANDLES */,
                StdInput = childIn.DangerousGetHandle(),
                StdOutput = childOut.DangerousGetHandle(),
                AttributeList = attributes,
            };
            // CREATE_SUSPENDED | EXTENDED_STARTUPINFO_PRESENT: iş nesnesine bağlanmadan tek satır kod çalışmaz.
            Check(CreateProcessAsUser(primary, exe, new System.Text.StringBuilder($"\"{exe}\" {role}"), IntPtr.Zero, IntPtr.Zero, true,
                0x00000004 | 0x00080000, IntPtr.Zero, Path.GetDirectoryName(exe), ref startup, out info));
            var process = new SafeProcessHandle(info.Process, true);
            if (!AssignProcessToJobObject(job, info.Process) || ResumeThread(info.Thread) == uint.MaxValue)
            {
                var error = new Win32Exception();
                TerminateProcess(info.Process, 1);
                process.Dispose();
                throw error;
            }
            var result = new SessionProcess(process, job, new FileStream(input, FileAccess.Write, 0), new FileStream(output, FileAccess.Read, 0));
            input = output = job = null;
            return result;
        }
        finally
        {
            if (info.Thread != IntPtr.Zero) CloseHandle(info.Thread);
            if (attributes != IntPtr.Zero)
            {
                DeleteProcThreadAttributeList(attributes);
                Marshal.FreeHGlobal(attributes);
            }
            Marshal.FreeHGlobal(handleList);
            childIn?.Dispose();
            childOut?.Dispose();
            input?.Dispose();
            output?.Dispose();
            job?.Dispose();
            if (primary != IntPtr.Zero) CloseHandle(primary);
            if (token != IntPtr.Zero) CloseHandle(token);
        }
    }

    /// <summary>Çıkış kodu; süre içinde bitmediyse null.</summary>
    public int? WaitForExit(int timeoutMs) =>
        WaitForSingleObject(_process, timeoutMs) == 0 && GetExitCodeProcess(_process, out var code) ? (int)code : null;

    public void Dispose()
    {
        // stdin'in kapanması "kapan" demektir: yardımcı basılı tuşları bırakıp çıkar. Çıkmazsa iş nesnesiyle sonlandırılır.
        TryClose(Input);
        WaitForSingleObject(_process, 700);
        _job.Dispose();
        WaitForSingleObject(_process, 2000);
        TryClose(Output);
        _process.Dispose();
    }

    private static void TryClose(FileStream stream)
    {
        try
        {
            stream.Dispose();
        }
        catch (IOException)
        {
        }
    }

    private static void CreateInheritablePipe(out SafeFileHandle read, out SafeFileHandle write, bool childReads)
    {
        Check(CreatePipe(out read, out write, IntPtr.Zero, 0));
        Check(SetHandleInformation(childReads ? read : write, 1 /* INHERIT */, 1));
    }

    private static void Check(bool ok)
    {
        if (!ok) throw new Win32Exception();
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfoEx
    {
        public int Size;
        public string? Reserved, Desktop, Title;
        public int X, Y, XSize, YSize, XChars, YChars, Fill, Flags;
        public short ShowWindow, Reserved2Size;
        public IntPtr Reserved2, StdInput, StdOutput, StdError;
        public IntPtr AttributeList;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public IntPtr Process, Thread;
        public int ProcessId, ThreadId;
    }

    /// <summary>JOBOBJECT_EXTENDED_LIMIT_INFORMATION</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct JobLimits
    {
        public long PerProcessTime, PerJobTime;
        public uint LimitFlags;
        public nuint MinWorkingSet, MaxWorkingSet;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass, SchedulingClass;
        public ulong Io1, Io2, Io3, Io4, Io5, Io6;
        public nuint ProcessMemory, JobMemory, PeakProcessMemory, PeakJobMemory;
    }

    [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentProcess();
    [DllImport("advapi32.dll", SetLastError = true)] private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);
    [DllImport("advapi32.dll", SetLastError = true)] private static extern bool DuplicateTokenEx(IntPtr token, uint access, IntPtr attributes, int level, int type, out IntPtr copy);
    [DllImport("advapi32.dll", SetLastError = true)] private static extern bool SetTokenInformation(IntPtr token, int kind, ref uint value, int size);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcessAsUser(IntPtr token, string application, System.Text.StringBuilder commandLine, IntPtr processAttributes, IntPtr threadAttributes,
        bool inherit, uint flags, IntPtr environment, string? directory, ref StartupInfoEx startup, out ProcessInformation info);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool CreatePipe(out SafeFileHandle read, out SafeFileHandle write, IntPtr attributes, int size);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool SetHandleInformation(SafeFileHandle handle, uint mask, uint flags);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern SafeFileHandle CreateJobObject(IntPtr attributes, string? name);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool SetInformationJobObject(SafeFileHandle job, int kind, ref JobLimits info, int size);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool AssignProcessToJobObject(SafeFileHandle job, IntPtr process);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool InitializeProcThreadAttributeList(IntPtr list, int count, int flags, ref nint size);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool UpdateProcThreadAttribute(IntPtr list, uint flags, nint attribute, IntPtr value, nint size, IntPtr previous, IntPtr returned);
    [DllImport("kernel32.dll")] private static extern void DeleteProcThreadAttributeList(IntPtr list);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern uint ResumeThread(IntPtr thread);
    [DllImport("kernel32.dll")] private static extern bool TerminateProcess(IntPtr process, uint code);
    [DllImport("kernel32.dll")] private static extern int WaitForSingleObject(SafeProcessHandle handle, int timeout);
    [DllImport("kernel32.dll")] private static extern bool GetExitCodeProcess(SafeProcessHandle process, out uint code);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);
}
