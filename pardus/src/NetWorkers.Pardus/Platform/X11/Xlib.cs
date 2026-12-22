using System.Runtime.InteropServices;

namespace NetWorkers.Platform.X11;

/// <summary>
/// Kullanılan Xlib ve eklenti işlevleri. Her bileşen kendi X bağlantısını açar ve yalnızca kendi iş parçacığından kullanır;
/// Avalonia'nın bağlantısına dokunulmaz. Kütüphaneler masaüstü kurulu her Pardus sürümünde bulunur.
/// </summary>
internal static unsafe class Xlib
{
    private const string X11 = "libX11.so.6";
    private const string Xext = "libXext.so.6";
    private const string Xtst = "libXtst.so.6";
    private const string Xfixes = "libXfixes.so.3";
    private const string Xi = "libXi.so.6";
    private const string Xrandr = "libXrandr.so.2";
    private const string Libc = "libc.so.6";

    public const int ZPixmap = 2;
    public const int GenericEvent = 35;
    public const int KeyPress = 2;
    public const int KeyRelease = 3;
    public const int GrabModeAsync = 1;
    public const int GrabSuccess = 0;
    public const ulong AllPlanes = ulong.MaxValue;

    [DllImport(X11)] public static extern IntPtr XOpenDisplay(IntPtr name);
    [DllImport(X11)] public static extern int XCloseDisplay(IntPtr display);
    [DllImport(X11)] public static extern int XDefaultScreen(IntPtr display);
    [DllImport(X11)] public static extern IntPtr XRootWindow(IntPtr display, int screen);
    [DllImport(X11)] public static extern IntPtr XDefaultVisual(IntPtr display, int screen);
    [DllImport(X11)] public static extern int XDefaultDepth(IntPtr display, int screen);
    [DllImport(X11)] public static extern int XDisplayWidth(IntPtr display, int screen);
    [DllImport(X11)] public static extern int XDisplayHeight(IntPtr display, int screen);
    [DllImport(X11)] public static extern int XFlush(IntPtr display);
    [DllImport(X11)] public static extern int XSync(IntPtr display, bool discard);
    [DllImport(X11)] public static extern int XFree(IntPtr data);
    [DllImport(X11)] public static extern int XPending(IntPtr display);
    [DllImport(X11)] public static extern int XNextEvent(IntPtr display, XEvent* ev);
    [DllImport(X11)] public static extern int XConnectionNumber(IntPtr display);
    [DllImport(X11)] public static extern bool XQueryExtension(IntPtr display, string name, out int opcode, out int firstEvent, out int firstError);
    [DllImport(X11)] public static extern bool XGetEventData(IntPtr display, XGenericEventCookie* cookie);
    [DllImport(X11)] public static extern void XFreeEventData(IntPtr display, XGenericEventCookie* cookie);
    [DllImport(X11)] public static extern bool XQueryPointer(IntPtr display, IntPtr window, out IntPtr root, out IntPtr child,
        out int rootX, out int rootY, out int winX, out int winY, out uint mask);
    [DllImport(X11)] public static extern IntPtr XGetImage(IntPtr display, IntPtr drawable, int x, int y, uint width, uint height, ulong planeMask, int format);
    [DllImport(X11)] public static extern int XDestroyImage(IntPtr image);
    [DllImport(X11)] public static extern uint XKeysymToKeycode(IntPtr display, ulong keysym);
    [DllImport(X11)] public static extern int XGrabKeyboard(IntPtr display, IntPtr window, bool ownerEvents, int pointerMode, int keyboardMode, ulong time);
    [DllImport(X11)] public static extern int XUngrabKeyboard(IntPtr display, ulong time);
    [DllImport(X11)] public static extern IntPtr XSetErrorHandler(IntPtr handler);

    // XShm
    [DllImport(Xext)] public static extern bool XShmQueryExtension(IntPtr display);
    [DllImport(Xext)] public static extern IntPtr XShmCreateImage(IntPtr display, IntPtr visual, uint depth, int format, IntPtr data,
        XShmSegmentInfo* info, uint width, uint height);
    [DllImport(Xext)] public static extern bool XShmAttach(IntPtr display, XShmSegmentInfo* info);
    [DllImport(Xext)] public static extern bool XShmDetach(IntPtr display, XShmSegmentInfo* info);
    [DllImport(Xext)] public static extern bool XShmGetImage(IntPtr display, IntPtr drawable, IntPtr image, int x, int y, ulong planeMask);

    // XTest
    [DllImport(Xtst)] public static extern bool XTestQueryExtension(IntPtr display, out int eventBase, out int errorBase, out int major, out int minor);
    [DllImport(Xtst)] public static extern int XTestFakeMotionEvent(IntPtr display, int screen, int x, int y, ulong delay);
    [DllImport(Xtst)] public static extern int XTestFakeButtonEvent(IntPtr display, uint button, bool isPress, ulong delay);
    [DllImport(Xtst)] public static extern int XTestFakeKeyEvent(IntPtr display, uint keycode, bool isPress, ulong delay);

    // XFixes
    [DllImport(Xfixes)] public static extern bool XFixesQueryExtension(IntPtr display, out int eventBase, out int errorBase);
    [DllImport(Xfixes)] public static extern XFixesCursorImage* XFixesGetCursorImage(IntPtr display);

    // XInput2
    [DllImport(Xi)] public static extern int XIQueryVersion(IntPtr display, ref int major, ref int minor);
    [DllImport(Xi)] public static extern int XISelectEvents(IntPtr display, IntPtr window, XIEventMask* masks, int count);
    [DllImport(Xi)] public static extern XIDeviceInfo* XIQueryDevice(IntPtr display, int deviceId, out int count);
    [DllImport(Xi)] public static extern void XIFreeDeviceInfo(XIDeviceInfo* info);

    // XRandR
    [DllImport(Xrandr)] public static extern XRRMonitorInfo* XRRGetMonitors(IntPtr display, IntPtr window, bool getActive, out int count);
    [DllImport(Xrandr)] public static extern void XRRFreeMonitors(XRRMonitorInfo* monitors);
    [DllImport(X11)] public static extern IntPtr XGetAtomName(IntPtr display, IntPtr atom);

    // System V paylaşımlı bellek
    [DllImport(Libc, SetLastError = true)] public static extern int shmget(int key, nuint size, int flags);
    [DllImport(Libc, SetLastError = true)] public static extern IntPtr shmat(int id, IntPtr address, int flags);
    [DllImport(Libc, SetLastError = true)] public static extern int shmdt(IntPtr address);
    [DllImport(Libc, SetLastError = true)] public static extern int shmctl(int id, int cmd, IntPtr buf);
    [DllImport(Libc, SetLastError = true)] public static extern int poll(PollFd* fds, nuint count, int timeout);

    public const int IpcPrivate = 0;
    public const int IpcCreat = 0x200;
    public const int IpcRmid = 0;

    /// <summary>
    /// Xlib varsayılan hata işleyicisi süreci sonlandırır (ör. ekran çözünürlüğü değişirken XShmGetImage BadMatch verirse).
    /// Kendi bağlantılarımızdaki hata kaydedilip yok sayılır (yakalama bir sonraki turda yeniden kurulur); Avalonia'nın
    /// bağlantısındaki hatalar önceki işleyiciye (Avalonia'ya) iletilir.
    /// </summary>
    private static readonly delegate* unmanaged<IntPtr, IntPtr, int> Handler = &OnError;
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<IntPtr, byte> Own = new();
    private static IntPtr _previous;
    private static int _installed;
    public static volatile int LastErrorCode;

    [UnmanagedCallersOnly]
    private static int OnError(IntPtr display, IntPtr error)
    {
        if (!Own.ContainsKey(display) && _previous != IntPtr.Zero)
            return ((delegate* unmanaged<IntPtr, IntPtr, int>)_previous)(display, error);
        // XErrorEvent: type(4) pad(4) display(8) resourceid(8) serial(8) error_code(1)
        LastErrorCode = *((byte*)error + 32);
        return 0;
    }

    public static void InstallErrorHandler()
    {
        if (Interlocked.Exchange(ref _installed, 1) == 0) _previous = XSetErrorHandler((IntPtr)Handler);
    }

    /// <summary>Kendi X bağlantısını açar; hataları bu bağlantıda süreci kapatmaz.</summary>
    public static IntPtr Open()
    {
        InstallErrorHandler();
        var display = XOpenDisplay(IntPtr.Zero);
        if (display != IntPtr.Zero) Own[display] = 0;
        return display;
    }

    public static void Close(IntPtr display)
    {
        if (display == IntPtr.Zero) return;
        XCloseDisplay(display);
        Own.TryRemove(display, out _);
    }
}

[StructLayout(LayoutKind.Sequential)]
internal struct XShmSegmentInfo
{
    public IntPtr ShmSeg;
    public int ShmId;
    public IntPtr ShmAddr;
    public int ReadOnly;
}

/// <summary>XImage'in kullanılan alanları (x86-64 düzeni).</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct XImageHeader
{
    public int Width, Height, XOffset, Format;
    public IntPtr Data;
    public int ByteOrder, BitmapUnit, BitmapBitOrder, BitmapPad, Depth, BytesPerLine, BitsPerPixel;
    public ulong RedMask, GreenMask, BlueMask;
}

[StructLayout(LayoutKind.Explicit, Size = 192)]
internal struct XEvent
{
    [FieldOffset(0)] public int Type;
    [FieldOffset(0)] public XGenericEventCookie Cookie;
    [FieldOffset(0)] public XKeyEvent Key;
}

[StructLayout(LayoutKind.Sequential)]
internal struct XKeyEvent
{
    public int Type;
    public ulong Serial;
    public int SendEvent;
    public IntPtr Display;
    public IntPtr Window, Root, Subwindow;
    public ulong Time;
    public int X, Y, XRoot, YRoot;
    public uint State;
    public uint Keycode;
    public int SameScreen;
}

[StructLayout(LayoutKind.Sequential)]
internal struct XGenericEventCookie
{
    public int Type;
    public ulong Serial;
    public int SendEvent;
    public IntPtr Display;
    public int Extension;
    public int EvType;
    public uint Cookie;
    public IntPtr Data;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct XIEventMask
{
    public int DeviceId;
    public int MaskLen;
    public byte* Mask;
}

/// <summary>XIRawEvent'in başı.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct XIRawEvent
{
    public int Type;
    public ulong Serial;
    public int SendEvent;
    public IntPtr Display;
    public int Extension;
    public int EvType;
    public ulong Time;
    public int DeviceId;
    public int SourceId;
    public int Detail;
    public int Flags;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct XIDeviceInfo
{
    public int DeviceId;
    public IntPtr Name;
    public int Use;
    public int Attachment;
    public int Enabled;
    public int NumClasses;
    public IntPtr Classes;
}

[StructLayout(LayoutKind.Sequential)]
internal struct XFixesCursorImage
{
    public short X, Y;
    public ushort Width, Height;
    public ushort XHot, YHot;
    public ulong CursorSerial;
    public IntPtr Pixels;
    public IntPtr Atom;
    public IntPtr Name;
}

[StructLayout(LayoutKind.Sequential)]
internal struct XRRMonitorInfo
{
    public IntPtr Name;
    public int Primary;
    public int Automatic;
    public int NOutput;
    public int X, Y, Width, Height, MWidth, MHeight;
    public IntPtr Outputs;
}

[StructLayout(LayoutKind.Sequential)]
internal struct PollFd
{
    public int Fd;
    public short Events;
    public short REvents;
}
