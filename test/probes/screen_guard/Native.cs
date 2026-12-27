// The Windows functions the guard's window calls.
using System;
using System.Runtime.InteropServices;

internal sealed unsafe partial class GuardWindow
{
    const uint WM_APP = 0x8000;

    [StructLayout(LayoutKind.Sequential)] struct RECT { public int L, T, R, B; }
    [StructLayout(LayoutKind.Sequential)] struct POINT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] struct MSG { public IntPtr hwnd; public uint message; public nuint wParam; public nint lParam; public uint time; public POINT pt; }
    [StructLayout(LayoutKind.Sequential)] struct MONITORINFO { public uint cbSize; public RECT rcMonitor, rcWork; public uint dwFlags; }
    [StructLayout(LayoutKind.Sequential)] struct PROPERTYKEY { public Guid fmtid; public uint pid; }
    [StructLayout(LayoutKind.Sequential)] struct KBDLLHOOKSTRUCT { public uint vkCode, scanCode, flags, time; public nuint dwExtraInfo; }
    [StructLayout(LayoutKind.Sequential)] struct MSLLHOOKSTRUCT { public POINT pt; public uint mouseData, flags, time; public nuint dwExtraInfo; }
    // INPUT on a 64-bit Windows: type 0 with an empty MOUSEINPUT, or type 1
    // with a KEYBDINPUT.
    [StructLayout(LayoutKind.Explicit, Size = 40)]
    struct INPUT { [FieldOffset(0)] public uint type; [FieldOffset(8)] public ushort wVk; [FieldOffset(12)] public uint dwFlags; [FieldOffset(24)] public nuint dwExtraInfo; }
    // What marks the guard's own keys for its own hook: "HMSG".
    const uint Own = 0x47534D48;
    [StructLayout(LayoutKind.Sequential)] struct PAINTSTRUCT { public IntPtr hdc; public int fErase; public RECT rcPaint; public int fRestore, fIncUpdate; public fixed byte rgbReserved[32]; }
    [StructLayout(LayoutKind.Sequential)]
    struct WNDCLASSEXW
    {
        public uint cbSize, style; public IntPtr lpfnWndProc; public int cbClsExtra, cbWndExtra;
        public IntPtr hInstance, hIcon, hCursor, hbrBackground; public char* lpszMenuName, lpszClassName; public IntPtr hIconSm;
    }

    [LibraryImport("kernel32.dll")] private static partial IntPtr GetModuleHandleW(char* name);
    [LibraryImport("kernel32.dll")] private static partial uint GetCurrentThreadId();
    [LibraryImport("user32.dll", SetLastError = true)] private static partial ushort RegisterClassExW(WNDCLASSEXW* c);
    [LibraryImport("user32.dll", SetLastError = true)] private static partial IntPtr CreateWindowExW(uint ex, char* cls, char* title, uint style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr data);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool DestroyWindow(IntPtr w);
    [LibraryImport("user32.dll")] private static partial nint DefWindowProcW(IntPtr w, uint msg, nuint wParam, nint lParam);
    [LibraryImport("user32.dll")] private static partial int GetMessageW(out MSG m, IntPtr w, uint min, uint max);
    [LibraryImport("user32.dll")] private static partial nint DispatchMessageW(in MSG m);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool PostMessageW(IntPtr w, uint msg, nuint wParam, nint lParam);
    [LibraryImport("user32.dll")] private static partial void PostQuitMessage(int code);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool ShowWindow(IntPtr w, int show);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool SetWindowPos(IntPtr w, nint after, int x, int y, int cx, int cy, uint flags);
    [LibraryImport("user32.dll")] private static partial nuint SetTimer(IntPtr w, nuint id, uint ms, IntPtr proc);
    [LibraryImport("user32.dll")] private static partial IntPtr GetForegroundWindow();
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool SetForegroundWindow(IntPtr w);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool BringWindowToTop(IntPtr w);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool AttachThreadInput(uint from, uint to, [MarshalAs(UnmanagedType.Bool)] bool attach);
    [LibraryImport("user32.dll")] private static partial uint GetWindowThreadProcessId(IntPtr w, out uint pid);
    [LibraryImport("user32.dll")] private static partial int GetClassNameW(IntPtr w, char* text, int n);
    [LibraryImport("user32.dll")] private static partial int InternalGetWindowText(IntPtr w, char* text, int n);
    [LibraryImport("user32.dll")] private static partial uint SendInput(uint n, INPUT* inputs, int size);
    [LibraryImport("user32.dll")] private static partial IntPtr SetWinEventHook(uint min, uint max, IntPtr module, IntPtr proc, uint pid, uint thread, uint flags);
    [LibraryImport("user32.dll", SetLastError = true)] private static partial IntPtr SetWindowsHookExW(int id, IntPtr proc, IntPtr module, uint thread);
    [LibraryImport("user32.dll")] private static partial nint CallNextHookEx(IntPtr hook, int code, nuint wParam, nint lParam);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool EnumDisplayMonitors(IntPtr dc, IntPtr clip, IntPtr proc, nint data);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool GetMonitorInfoW(IntPtr monitor, ref MONITORINFO info);
    [LibraryImport("user32.dll")] private static partial IntPtr LoadCursorW(IntPtr module, nint name);
    [LibraryImport("user32.dll")] private static partial IntPtr BeginPaint(IntPtr w, out PAINTSTRUCT ps);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool EndPaint(IntPtr w, in PAINTSTRUCT ps);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool GetClientRect(IntPtr w, out RECT r);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool ScreenToClient(IntPtr w, ref POINT p);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool InvalidateRect(IntPtr w, RECT* r, int erase);
    [LibraryImport("user32.dll")] private static partial int FillRect(IntPtr dc, in RECT r, IntPtr brush);
    [LibraryImport("user32.dll")] private static partial int DrawTextW(IntPtr dc, char* text, int n, ref RECT r, uint format);
    [LibraryImport("user32.dll")] private static partial uint GetDpiForWindow(IntPtr w);
    [LibraryImport("gdi32.dll")] private static partial IntPtr CreateSolidBrush(uint color);
    [LibraryImport("gdi32.dll")] private static partial IntPtr CreateFontW(int h, int w, int esc, int orient, int weight, uint italic, uint underline, uint strike, uint charset, uint outp, uint clip, uint quality, uint pitch, char* face);
    [LibraryImport("gdi32.dll")] private static partial IntPtr SelectObject(IntPtr dc, IntPtr o);
    [LibraryImport("gdi32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool DeleteObject(IntPtr o);
    [LibraryImport("gdi32.dll")] private static partial uint SetTextColor(IntPtr dc, uint color);
    [LibraryImport("gdi32.dll")] private static partial int SetBkMode(IntPtr dc, int mode);
    [LibraryImport("shell32.dll")] private static partial int SHGetPropertyStoreForWindow(IntPtr w, in Guid iid, out IntPtr store);
    [LibraryImport("ole32.dll")] private static partial int CoInitializeEx(IntPtr reserved, uint model);
    [LibraryImport("ole32.dll")] private static partial int CoCreateInstance(in Guid clsid, IntPtr outer, uint context, in Guid iid, out IntPtr o);
    [LibraryImport("wtsapi32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool WTSRegisterSessionNotification(IntPtr w, uint flags);
}
