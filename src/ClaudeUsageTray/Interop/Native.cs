using System.Runtime.InteropServices;

namespace ClaudeUsageTray.Interop;

/// <summary>Minimal Win32 surface used by the app (blittable signatures only, AOT/trim safe).</summary>
internal static unsafe class Native
{
    // ---- messages ----
    public const uint WM_NULL = 0x0000;
    public const uint WM_CONTEXTMENU = 0x007B;
    public const uint WM_APP = 0x8000;
    public const uint WM_TRAYICON = WM_APP + 0x51;
    public const uint WM_LBUTTONUP = 0x0202;
    public const uint NIN_SELECT = 0x0400;
    public const uint NIN_KEYSELECT = 0x0401;
    public const uint NIN_BALLOONUSERCLICK = 0x0405;

    // ---- Shell_NotifyIcon ----
    public const uint NIM_ADD = 0, NIM_MODIFY = 1, NIM_DELETE = 2, NIM_SETVERSION = 4;
    public const uint NIF_MESSAGE = 0x01, NIF_ICON = 0x02, NIF_TIP = 0x04, NIF_INFO = 0x10, NIF_SHOWTIP = 0x80;
    public const uint NIIF_INFO = 0x01, NIIF_WARNING = 0x02, NIIF_NOSOUND = 0x10;
    public const uint NOTIFYICON_VERSION_4 = 4;

    [StructLayout(LayoutKind.Sequential)]
    public struct NOTIFYICONDATAW
    {
        public uint cbSize;
        public nint hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public nint hIcon;
        public fixed char szTip[128];
        public uint dwState;
        public uint dwStateMask;
        public fixed char szInfo[256];
        public uint uVersion;
        public fixed char szInfoTitle[64];
        public uint dwInfoFlags;
        public Guid guidItem;
        public nint hBalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct NOTIFYICONIDENTIFIER
    {
        public uint cbSize;
        public nint hWnd;
        public uint uID;
        public Guid guidItem;
    }

    [DllImport("shell32.dll", EntryPoint = "Shell_NotifyIconW")]
    public static extern int Shell_NotifyIcon(uint dwMessage, NOTIFYICONDATAW* lpData);

    [DllImport("shell32.dll")]
    public static extern int Shell_NotifyIconGetRect(NOTIFYICONIDENTIFIER* identifier, RECT* iconLocation);

    public static void CopyTo(string? s, char* dest, int capacity)
    {
        s ??= string.Empty;
        int n = Math.Min(s.Length, capacity - 1);
        for (int i = 0; i < n; i++) dest[i] = s[i];
        dest[n] = '\0';
    }

    // ---- geometry ----
    [StructLayout(LayoutKind.Sequential)]
    public struct POINT { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    public struct RECT
    {
        public int Left, Top, Right, Bottom;
        public readonly int Width => Right - Left;
        public readonly int Height => Bottom - Top;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MONITORINFO
    {
        public uint cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    public const uint MONITOR_DEFAULTTONEAREST = 2;

    [DllImport("user32.dll")] public static extern int GetCursorPos(POINT* p);
    [DllImport("user32.dll")] public static extern nint MonitorFromPoint(POINT pt, uint flags);
    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")] public static extern int GetMonitorInfo(nint hMonitor, MONITORINFO* mi);
    [DllImport("user32.dll")] public static extern uint GetDpiForWindow(nint hwnd);
    [DllImport("shcore.dll")] public static extern int GetDpiForMonitor(nint hMonitor, int dpiType, uint* dpiX, uint* dpiY);
    [DllImport("user32.dll")] public static extern uint GetDpiForSystem();
    [DllImport("user32.dll")] public static extern int GetSystemMetricsForDpi(int index, uint dpi);
    public const int SM_CXSMICON = 49;

    // ---- window ----
    public const int GWL_EXSTYLE = -20;
    public const long WS_EX_TOOLWINDOW = 0x00000080;
    public const long WS_EX_APPWINDOW = 0x00040000;

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] public static extern nint GetWindowLongPtr(nint hwnd, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] public static extern nint SetWindowLongPtr(nint hwnd, int index, nint value);
    [DllImport("user32.dll")] public static extern int SetForegroundWindow(nint hwnd);
    [DllImport("user32.dll", EntryPoint = "PostMessageW")] public static extern int PostMessage(nint hwnd, uint msg, nint wParam, nint lParam);
    [DllImport("user32.dll", EntryPoint = "RegisterWindowMessageW", CharSet = CharSet.Unicode)] public static extern uint RegisterWindowMessage(string name);

    // Subclassing (comctl32)
    [DllImport("comctl32.dll")]
    public static extern int SetWindowSubclass(nint hwnd, delegate* unmanaged[Stdcall]<nint, uint, nint, nint, nuint, nuint, nint> proc, nuint id, nuint refData);
    [DllImport("comctl32.dll")]
    public static extern int RemoveWindowSubclass(nint hwnd, delegate* unmanaged[Stdcall]<nint, uint, nint, nint, nuint, nuint, nint> proc, nuint id);
    [DllImport("comctl32.dll")]
    public static extern nint DefSubclassProc(nint hwnd, uint msg, nint wParam, nint lParam);

    // ---- DWM ----
    public const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    public const int DWMWA_BORDER_COLOR = 34;
    public const int DWMWCP_ROUND = 2;
    public const uint DWMWA_COLOR_NONE = 0xFFFFFFFE;

    [DllImport("dwmapi.dll")] public static extern int DwmSetWindowAttribute(nint hwnd, int attr, void* value, int size);

    // ---- menus ----
    public const uint MF_STRING = 0x0000, MF_SEPARATOR = 0x0800, MF_CHECKED = 0x0008, MF_GRAYED = 0x0001, MF_DEFAULT = 0x1000;
    public const uint TPM_RIGHTBUTTON = 0x0002, TPM_RETURNCMD = 0x0100, TPM_BOTTOMALIGN = 0x0020, TPM_RIGHTALIGN = 0x0008, TPM_NONOTIFY = 0x0080;

    [DllImport("user32.dll")] public static extern nint CreatePopupMenu();
    [DllImport("user32.dll", EntryPoint = "AppendMenuW", CharSet = CharSet.Unicode)] public static extern int AppendMenu(nint hMenu, uint flags, nuint id, string? text);
    [DllImport("user32.dll")] public static extern int TrackPopupMenuEx(nint hMenu, uint flags, int x, int y, nint hwnd, nint tpm);
    [DllImport("user32.dll")] public static extern int DestroyMenu(nint hMenu);

    // Undocumented but stable (uxtheme ordinals 135/136): dark Win32 context menus.
    [DllImport("uxtheme.dll", EntryPoint = "#135")] private static extern int SetPreferredAppMode(int mode);
    [DllImport("uxtheme.dll", EntryPoint = "#136")] private static extern void FlushMenuThemes();

    public static void TryEnableDarkMenus()
    {
        try { SetPreferredAppMode(2 /* ForceDark */); FlushMenuThemes(); } catch { /* older builds */ }
    }

    // ---- GDI / icons ----
    [StructLayout(LayoutKind.Sequential)]
    public struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct ICONINFO
    {
        public int fIcon;
        public uint xHotspot;
        public uint yHotspot;
        public nint hbmMask;
        public nint hbmColor;
    }

    [DllImport("gdi32.dll")] public static extern nint CreateDIBSection(nint hdc, BITMAPINFOHEADER* bmi, uint usage, void** bits, nint section, uint offset);
    [DllImport("gdi32.dll")] public static extern nint CreateBitmap(int w, int h, uint planes, uint bitCount, void* bits);
    [DllImport("gdi32.dll")] public static extern int DeleteObject(nint obj);
    [DllImport("user32.dll")] public static extern nint CreateIconIndirect(ICONINFO* info);
    [DllImport("user32.dll")] public static extern int DestroyIcon(nint hIcon);

    // ---- memory ----
    [DllImport("kernel32.dll")] public static extern nint GetCurrentProcess();
    [DllImport("psapi.dll")] public static extern int EmptyWorkingSet(nint hProcess);

    // ---- DPAPI ----
    [StructLayout(LayoutKind.Sequential)]
    public struct DATA_BLOB { public uint cbData; public byte* pbData; }

    [DllImport("crypt32.dll", SetLastError = true)]
    public static extern int CryptProtectData(DATA_BLOB* dataIn, char* description, DATA_BLOB* entropy, nint reserved, nint prompt, uint flags, DATA_BLOB* dataOut);
    [DllImport("crypt32.dll", SetLastError = true)]
    public static extern int CryptUnprotectData(DATA_BLOB* dataIn, char** description, DATA_BLOB* entropy, nint reserved, nint prompt, uint flags, DATA_BLOB* dataOut);
    [DllImport("kernel32.dll")] public static extern nint LocalFree(nint mem);
    public const uint CRYPTPROTECT_UI_FORBIDDEN = 0x1;

    public static int LoWord(nint v) => (short)((long)v & 0xFFFF);
    public static int HiWord(nint v) => (short)(((long)v >> 16) & 0xFFFF);
}
