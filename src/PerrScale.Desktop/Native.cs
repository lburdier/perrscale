using System.Runtime.InteropServices;

namespace PerrScale.Desktop;

/// <summary>Déclarations Win32 utilisées par la capture, l'injection d'entrées et le presse-papiers.</summary>
internal static unsafe class Native
{
    [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] public struct POINT { public int X, Y; }

    // ---- Bureaux et stations Windows
    public const uint DESKTOP_ACCESS = 0x0001 | 0x0002 | 0x0004 | 0x0008 | 0x0010 | 0x0020 | 0x0040 | 0x0080 | 0x0100; // droits « generic all » d'un bureau
    [DllImport("user32", SetLastError = true)] public static extern nint OpenInputDesktop(uint flags, bool inherit, uint access);
    [DllImport("user32", SetLastError = true)] public static extern bool SetThreadDesktop(nint desktop);
    [DllImport("user32")] public static extern bool CloseDesktop(nint desktop);
    [DllImport("user32", CharSet = CharSet.Unicode, SetLastError = true)] public static extern bool GetUserObjectInformationW(nint handle, int index, char* buffer, int length, out int needed);
    [DllImport("user32")] public static extern nint SetThreadDpiAwarenessContext(nint context);
    public const nint DPI_AWARENESS_PER_MONITOR_V2 = -4;

    // ---- Écrans
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct MONITORINFOEX
    {
        public int Size;
        public RECT Monitor, Work;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Device;
    }
    public delegate bool MonitorEnumProc(nint monitor, nint hdc, ref RECT rect, nint data);
    [DllImport("user32")] public static extern bool EnumDisplayMonitors(nint hdc, nint clip, MonitorEnumProc callback, nint data);
    [DllImport("user32", CharSet = CharSet.Unicode)] public static extern bool GetMonitorInfoW(nint monitor, ref MONITORINFOEX info);
    [DllImport("user32")] public static extern int GetSystemMetrics(int index);

    // Noms commerciaux des écrans. Seuls les champs utiles sont nommés ; les tailles sont celles de wingdi.h.
    public const uint QDC_ONLY_ACTIVE_PATHS = 2, DISPLAYCONFIG_GET_SOURCE_NAME = 1, DISPLAYCONFIG_GET_TARGET_NAME = 2, DISPLAYCONFIG_OUTPUT_INTERNAL = 0x80000000;
    [StructLayout(LayoutKind.Explicit, Size = 72)]
    public struct DISPLAYCONFIG_PATH_INFO
    {
        [FieldOffset(0)] public long SourceAdapter;
        [FieldOffset(8)] public uint SourceId;
        [FieldOffset(20)] public uint TargetAdapterLow;
        [FieldOffset(24)] public int TargetAdapterHigh;
        [FieldOffset(28)] public uint TargetId;
    }
    [StructLayout(LayoutKind.Explicit, Size = 64)] public struct DISPLAYCONFIG_MODE_INFO;
    [StructLayout(LayoutKind.Sequential, Pack = 4)] public struct DISPLAYCONFIG_HEADER { public uint Type; public int Size; public long Adapter; public uint Id; }
    [StructLayout(LayoutKind.Sequential, Pack = 4)] public struct DISPLAYCONFIG_SOURCE_NAME { public DISPLAYCONFIG_HEADER Header; public fixed char Device[32]; }
    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    public struct DISPLAYCONFIG_TARGET_NAME
    {
        public DISPLAYCONFIG_HEADER Header;
        public uint Flags, Technology;
        public ushort Manufacturer, Product;
        public uint Connector;
        public fixed char FriendlyName[64];
        public fixed char DevicePath[128];
    }
    [DllImport("user32")] public static extern int GetDisplayConfigBufferSizes(uint flags, out int paths, out int modes);
    [DllImport("user32")] public static extern int QueryDisplayConfig(uint flags, ref int paths, DISPLAYCONFIG_PATH_INFO* path, ref int modes, DISPLAYCONFIG_MODE_INFO* mode, nint topology);
    [DllImport("user32")] public static extern int DisplayConfigGetDeviceInfo(void* request);
    public const int SM_XVIRTUALSCREEN = 76, SM_YVIRTUALSCREEN = 77, SM_CXVIRTUALSCREEN = 78, SM_CYVIRTUALSCREEN = 79;

    // ---- GDI
    [StructLayout(LayoutKind.Sequential)]
    public struct BITMAPINFOHEADER
    {
        public int Size, Width, Height;
        public short Planes, BitCount;
        public int Compression, SizeImage, XPels, YPels, ClrUsed, ClrImportant;
    }
    [DllImport("user32")] public static extern nint GetDC(nint window);
    [DllImport("user32")] public static extern int ReleaseDC(nint window, nint dc);
    [DllImport("gdi32")] public static extern nint CreateCompatibleDC(nint dc);
    [DllImport("gdi32")] public static extern bool DeleteDC(nint dc);
    [DllImport("gdi32", SetLastError = true)] public static extern nint CreateDIBSection(nint dc, ref BITMAPINFOHEADER info, uint usage, out byte* bits, nint section, uint offset);
    [DllImport("gdi32")] public static extern nint SelectObject(nint dc, nint obj);
    [DllImport("gdi32")] public static extern bool DeleteObject(nint obj);
    [DllImport("gdi32", SetLastError = true)] public static extern bool BitBlt(nint dst, int x, int y, int w, int h, nint src, int sx, int sy, uint rop);
    [DllImport("gdi32")] public static extern bool GdiFlush();
    public const uint SRCCOPY = 0x00CC0020, CAPTUREBLT = 0x40000000;

    // ---- Pointeur
    [StructLayout(LayoutKind.Sequential)] public struct CURSORINFO { public int Size, Flags; public nint Cursor; public POINT Position; }
    [StructLayout(LayoutKind.Sequential)] public struct ICONINFO { public bool IsIcon; public int HotX, HotY; public nint Mask, Color; }
    [StructLayout(LayoutKind.Sequential)] public struct BITMAP { public int Type, Width, Height, WidthBytes; public short Planes, BitsPixel; public nint Bits; }
    [DllImport("user32")] public static extern bool GetCursorInfo(ref CURSORINFO info);
    [DllImport("user32")] public static extern bool GetIconInfo(nint icon, out ICONINFO info);
    [DllImport("gdi32")] public static extern int GetObjectW(nint obj, int size, out BITMAP bitmap);
    [DllImport("user32")] public static extern bool DrawIconEx(nint dc, int x, int y, nint icon, int w, int h, uint step, nint brush, uint flags);

    // ---- Entrées
    [StructLayout(LayoutKind.Sequential)] public struct MOUSEINPUT { public int X, Y; public int Data; public uint Flags, Time; public nint Extra; }
    [StructLayout(LayoutKind.Sequential)] public struct KEYBDINPUT { public ushort Vk, Scan; public uint Flags, Time; public nint Extra; }
    [StructLayout(LayoutKind.Explicit)] public struct INPUTUNION { [FieldOffset(0)] public MOUSEINPUT Mouse; [FieldOffset(0)] public KEYBDINPUT Keyboard; }
    [StructLayout(LayoutKind.Sequential)] public struct INPUT { public uint Type; public INPUTUNION U; }
    [DllImport("user32", SetLastError = true)] public static extern uint SendInput(uint count, INPUT* inputs, int size);
    public const uint MOUSE_MOVE = 0x1, MOUSE_LEFTDOWN = 0x2, MOUSE_LEFTUP = 0x4, MOUSE_RIGHTDOWN = 0x8, MOUSE_RIGHTUP = 0x10, MOUSE_MIDDLEDOWN = 0x20,
        MOUSE_MIDDLEUP = 0x40, MOUSE_XDOWN = 0x80, MOUSE_XUP = 0x100, MOUSE_WHEEL = 0x800, MOUSE_HWHEEL = 0x1000, MOUSE_VIRTUALDESK = 0x4000, MOUSE_ABSOLUTE = 0x8000;
    public const uint KEY_EXTENDED = 0x1, KEY_UP = 0x2, KEY_UNICODE = 0x4, KEY_SCANCODE = 0x8;

    // ---- Presse-papiers
    [DllImport("user32")] public static extern uint GetClipboardSequenceNumber();
    [DllImport("user32", SetLastError = true)] public static extern bool OpenClipboard(nint owner);
    [DllImport("user32")] public static extern bool CloseClipboard();
    [DllImport("user32")] public static extern bool EmptyClipboard();
    [DllImport("user32")] public static extern nint GetClipboardData(uint format);
    [DllImport("user32")] public static extern nint SetClipboardData(uint format, nint handle);
    [DllImport("user32")] public static extern bool IsClipboardFormatAvailable(uint format);
    [DllImport("user32", CharSet = CharSet.Unicode)] public static extern uint RegisterClipboardFormatW(string name);
    [DllImport("kernel32")] public static extern nint GlobalAlloc(uint flags, nuint size);
    [DllImport("kernel32")] public static extern nint GlobalFree(nint handle);
    [DllImport("kernel32")] public static extern byte* GlobalLock(nint handle);
    [DllImport("kernel32")] public static extern bool GlobalUnlock(nint handle);
    [DllImport("kernel32")] public static extern nuint GlobalSize(nint handle);
    public const uint CF_DIB = 8, CF_UNICODETEXT = 13;

    // ---- Alimentation et session
    [DllImport("user32", SetLastError = true)] public static extern bool LockWorkStation();
    [DllImport("powrprof", SetLastError = true)] public static extern bool SetSuspendState(bool hibernate, bool force, bool disableWake);
    [DllImport("kernel32")] public static extern uint SetThreadExecutionState(uint flags);
    public const uint ES_CONTINUOUS = 0x80000000, ES_SYSTEM_REQUIRED = 0x1, ES_DISPLAY_REQUIRED = 0x2;
}
