// The guard's windows and the thread that keeps them in front.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;

internal sealed unsafe partial class GuardWindow
{
    const string ClassName = "HIDMaestroScreenGuard";
    const string Line = "HIDMaestro's tests are running. To stop them, hold Esc, or press here and hold.";
    const string Holding = "Keep holding to stop HIDMaestro's tests.";
    const int EscMs = 2000, PressMs = 3000;

    // The window procedures are static, and a process has one guard.
    static GuardWindow s_guard = null!;

    readonly int _battery, _hours;
    readonly string _pipe, _log;
    readonly object _sync = new();
    readonly List<IntPtr> _windows = new();
    readonly List<string> _changes = new();
    IntPtr _main, _font, _brush;
    RECT _text;
    volatile bool _ready, _locked;
    volatile int _exit = -1;
    // The window that took the front, while it has it.
    IntPtr _other; long _lostAt, _escSent;
    long _escSince, _pressSince; uint _pressId;
    int _keys, _clicks, _touches;

    public GuardWindow(int battery, string pipe, string log, int hours) { _battery = battery; _pipe = pipe; _log = log; _hours = hours; s_guard = this; }

    public int Run()
    {
        Process battery;
        try { battery = Process.GetProcessById(_battery); _ = battery.SafeHandle; }
        catch (Exception e) { Write($"could not start: the battery's process {_battery}: {e.Message}"); return 4; }
        Write($"guard {Environment.ProcessId} for battery {_battery}");

        fixed (char* name = ClassName)
        {
            _brush = CreateSolidBrush(0x00141010);
            var c = new WNDCLASSEXW
            {
                cbSize = (uint)sizeof(WNDCLASSEXW), lpfnWndProc = (IntPtr)(delegate* unmanaged<IntPtr, uint, nuint, nint, nint>)&WndProc,
                hInstance = GetModuleHandleW(null), hCursor = LoadCursorW(IntPtr.Zero, 32512), hbrBackground = _brush, lpszClassName = name,
            };
            if (RegisterClassExW(&c) == 0) { Write($"could not start: RegisterClassEx, Win32 {Marshal.GetLastPInvokeError()}"); return 4; }
        }
        Layout();
        if (_main == IntPtr.Zero) { Write($"could not start: no window, Win32 {Marshal.GetLastPInvokeError()}"); return 4; }
        WTSRegisterSessionNotification(_main, 0);
        SetTimer(_main, 1, 100, IntPtr.Zero);
        SetWinEventHook(3, 3, IntPtr.Zero, (IntPtr)(delegate* unmanaged<IntPtr, uint, IntPtr, int, int, uint, uint, void>)&OnForeground, 0, 0, 0);
        new Thread(Hooks) { IsBackground = true, Name = "input hooks" }.Start();
        // The handle was opened before the window, so the wait is on that
        // process and no later one with its number.
        new Thread(() =>
        {
            if (battery.WaitForExit(TimeSpan.FromHours(_hours))) End(0, "the battery's process has ended");
            else End(0, $"its time limit of {_hours} hours has passed");
        }) { IsBackground = true, Name = "battery" }.Start();
        new Thread(() => Pipe.Serve(_pipe, this)) { IsBackground = true, Name = "pipe" }.Start();

        CheckFront();
        while (GetMessageW(out MSG m, IntPtr.Zero, 0, 0) > 0) DispatchMessageW(in m);
        Write($"closed. It took {_keys} keys, {_clicks} clicks and {_touches} touches");
        return Math.Max(_exit, 0);
    }

    public void End(int code, string why)
    {
        if (Interlocked.CompareExchange(ref _exit, code, -1) != -1) return;
        Write(why);
        PostMessageW(_main, WM_APP, 0, 0);
    }

    // ── What the battery asks ──

    public object State(bool take)
    {
        IntPtr front = GetForegroundWindow();
        lock (_sync)
        {
            var changes = _changes.ToArray();
            if (take) _changes.Clear();
            return new { pid = Environment.ProcessId, ready = _ready, front = Ours(front), locked = _locked, program = Ours(front) ? "" : Describe(front), changes, keys = _keys, clicks = _clicks, touches = _touches };
        }
    }

    // ── The front ──

    bool Ours(IntPtr h) { lock (_sync) return _windows.Contains(h); }

    // Runs on the window's thread, at each change Windows reports and ten
    // times a second.
    void CheckFront()
    {
        if (_locked) return;
        IntPtr h = GetForegroundWindow();
        if (Ours(h)) { Back(); return; }
        if (h != IntPtr.Zero && h != _other)
        {
            string what = Describe(h);
            Write((_ready ? "in front: " : "in front at the start: ") + what);
            if (_ready) lock (_sync) _changes.Add($"{DateTime.Now:HH:mm:ss.fff} {what}");
            if (_other == IntPtr.Zero) _lostAt = Environment.TickCount64;
            _other = h;
        }
        TakeFront();
        if (Ours(GetForegroundWindow())) Back();
        else CloseFlyout();
    }

    void Back()
    {
        if (_other != IntPtr.Zero) Write($"back in front after {Environment.TickCount64 - _lostAt} ms");
        _other = IntPtr.Zero;
        if (!_ready) { _ready = true; Write("ready: in front of the desktop"); }
    }

    // Windows lets a program take the front when it had the last input. An
    // empty mouse input, which moves and presses nothing, is one. If that is
    // not enough, the thread shares the input state of the window in front.
    void TakeFront()
    {
        SetWindowPos(_main, -1, 0, 0, 0, 0, 0x0001 | 0x0002);
        if (SetForegroundWindow(_main) && GetForegroundWindow() == _main) return;
        var none = new INPUT();
        SendInput(1, &none, sizeof(INPUT));
        if (SetForegroundWindow(_main) && GetForegroundWindow() == _main) return;
        IntPtr h = GetForegroundWindow();
        uint mine = GetCurrentThreadId(), theirs = h == IntPtr.Zero ? 0 : GetWindowThreadProcessId(h, out _);
        if (theirs == 0 || theirs == mine || !AttachThreadInput(mine, theirs, true)) return;
        try { BringWindowToTop(_main); SetForegroundWindow(_main); }
        finally { AttachThreadInput(mine, theirs, false); }
    }

    // Start, Search, Quick Settings, the notification center and Task View.
    // Windows refuses the front to every program while Start or Search is
    // open. Esc closes each of them and presses nothing in it.
    static readonly string[] s_flyouts = { "StartMenuExperienceHost", "SearchHost", "SearchApp", "ShellExperienceHost", "ShellHost" };

    void CloseFlyout()
    {
        IntPtr h = GetForegroundWindow();
        long now = Environment.TickCount64;
        if (h == IntPtr.Zero || Ours(h) || now - _escSent < 300) return;
        var (program, c) = Owner(h);
        if (!s_flyouts.Contains(program, StringComparer.OrdinalIgnoreCase) && !(program == "explorer" && c == "XamlExplorerHostIslandWindow")) return;
        _escSent = now;
        INPUT* esc = stackalloc INPUT[2];
        esc[0] = new INPUT { type = 1, wVk = 0x1B, dwExtraInfo = Own };
        esc[1] = new INPUT { type = 1, wVk = 0x1B, dwFlags = 2, dwExtraInfo = Own };
        SendInput(2, esc, sizeof(INPUT));
        Write($"sent Esc to close {program}");
    }

    // The program, the window's class, and the title of a window of Windows'
    // own shell. The title of another program's window can hold what the
    // user is reading, so it stays out.
    static readonly string[] s_shell = { "explorer", "ShellExperienceHost", "ShellHost", "StartMenuExperienceHost", "SearchHost", "SearchApp", "TextInputHost", "LockApp", "GameBar" };

    static (string Program, string Class) Owner(IntPtr h)
    {
        GetWindowThreadProcessId(h, out uint pid);
        string program;
        try { using var p = Process.GetProcessById((int)pid); program = p.ProcessName; } catch { program = $"process {pid}"; }
        char* text = stackalloc char[128];
        return (program, new(text, 0, GetClassNameW(h, text, 128)));
    }

    static string Describe(IntPtr h)
    {
        if (h == IntPtr.Zero) return "no window";
        var (program, c) = Owner(h);
        char* text = stackalloc char[128];
        string title = s_shell.Contains(program, StringComparer.OrdinalIgnoreCase) ? new(text, 0, InternalGetWindowText(h, text, 128)) : "";
        return $"{program} ({c}{(title == "" ? "" : $", \"{title}\"")})";
    }

    // ── The windows ──

    // One window for each monitor, since Windows takes a window as full
    // screen on the monitor it covers exactly.
    void Layout()
    {
        var monitors = new List<(RECT R, bool Primary)>();
        var h = GCHandle.Alloc(monitors);
        try { EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr)(delegate* unmanaged<IntPtr, IntPtr, RECT*, nint, int>)&OnMonitor, GCHandle.ToIntPtr(h)); }
        finally { h.Free(); }
        monitors = monitors.OrderByDescending(m => m.Primary).ToList();
        for (int i = 0; i < monitors.Count; i++)
        {
            RECT r = monitors[i].R;
            if (i < _windows.Count) { SetWindowPos(_windows[i], -1, r.L, r.T, r.R - r.L, r.B - r.T, 0x0010 | 0x0040); continue; }
            fixed (char* name = ClassName) fixed (char* title = "HIDMaestro's tests")
            {
                IntPtr w = CreateWindowExW(0x00000008, name, title, 0x80000000, r.L, r.T, r.R - r.L, r.B - r.T, IntPtr.Zero, IntPtr.Zero, GetModuleHandleW(null), IntPtr.Zero);
                if (w == IntPtr.Zero) return;
                lock (_sync) _windows.Add(w);
                if (i == 0) _main = w;
                FullScreen(w);
                ShowWindow(w, 5);
            }
        }
        while (_windows.Count > Math.Max(monitors.Count, 1))
        {
            IntPtr last = _windows[^1];
            lock (_sync) _windows.RemoveAt(_windows.Count - 1);
            DestroyWindow(last);
        }
        foreach (IntPtr w in _windows) InvalidateRect(w, null, 1);
    }

    [UnmanagedCallersOnly]
    static int OnMonitor(IntPtr monitor, IntPtr dc, RECT* rect, nint data)
    {
        var info = new MONITORINFO { cbSize = (uint)sizeof(MONITORINFO) };
        if (GetMonitorInfoW(monitor, ref info)) ((List<(RECT, bool)>)GCHandle.FromIntPtr(data).Target!).Add((info.rcMonitor, (info.dwFlags & 1) != 0));
        return 1;
    }

    // PKEY_EdgeGesture_DisableTouchWhenFullscreen (propkey.h) turns the edge
    // swipes of a touchscreen off while the window is in front and full
    // screen. ITaskbarList2::MarkFullscreenWindow puts the taskbar behind it.
    static void FullScreen(IntPtr w)
    {
        Guid store = new("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99");
        if (SHGetPropertyStoreForWindow(w, in store, out IntPtr p) >= 0)
        {
            var key = new PROPERTYKEY { fmtid = new("32CE38B2-2C9A-41B1-9BC5-B3784394AA44"), pid = 2 };
            byte* value = stackalloc byte[24];
            new Span<byte>(value, 24).Clear();
            *(ushort*)value = 11;       // VT_BOOL
            *(short*)(value + 8) = -1;  // VARIANT_TRUE
            int hr = ((delegate* unmanaged<IntPtr, PROPERTYKEY*, byte*, int>)(*(IntPtr**)p)[6])(p, &key, value);
            if (hr >= 0) hr = ((delegate* unmanaged<IntPtr, int>)(*(IntPtr**)p)[7])(p);
            if (hr < 0) s_guard.Write($"the edge swipes stay on: 0x{hr:X8}");
            Marshal.Release(p);
        }
        Guid clsid = new("56FDF344-FD6D-11D0-958A-006097C9A090"), iid = new("602D4995-B13A-429B-A66E-1935E44F4317");
        CoInitializeEx(IntPtr.Zero, 2);
        if (CoCreateInstance(in clsid, IntPtr.Zero, 1, in iid, out IntPtr t) >= 0)
        {
            if (((delegate* unmanaged<IntPtr, int>)(*(IntPtr**)t)[3])(t) >= 0)
                ((delegate* unmanaged<IntPtr, IntPtr, int, int>)(*(IntPtr**)t)[8])(t, w, 1);
            Marshal.Release(t);
        }
    }

    void Paint(IntPtr w)
    {
        IntPtr dc = BeginPaint(w, out PAINTSTRUCT ps);
        GetClientRect(w, out RECT r);
        FillRect(dc, in r, _brush);
        if (w == _main)
        {
            uint dpi = GetDpiForWindow(w);
            if (_font != IntPtr.Zero) DeleteObject(_font);
            fixed (char* face = "Segoe UI") _font = CreateFontW(-(int)(20 * dpi / 96), 0, 0, 0, 400, 0, 0, 0, 1, 0, 0, 5, 0, face);
            IntPtr old = SelectObject(dc, _font);
            SetTextColor(dc, 0x00E6E6E6);
            SetBkMode(dc, 1);
            string s = _escSince != 0 || _pressSince != 0 ? Holding : Line;
            fixed (char* p = s) DrawTextW(dc, p, s.Length, ref r, 0x0001 | 0x0004 | 0x0020);
            SelectObject(dc, old);
            // Where a press on the text counts: the middle of the screen.
            int margin = (r.B - r.T) / 12;
            _text = new RECT { L = r.L + (r.R - r.L) / 5, R = r.R - (r.R - r.L) / 5, T = (r.T + r.B) / 2 - margin, B = (r.T + r.B) / 2 + margin };
        }
        EndPaint(w, in ps);
    }

    // ── Closing it ──

    // Esc held, or a press held on the text: what no test does. Called with
    // the first press and with its release, and by the timer in between.
    void Hold(ref long since, bool down)
    {
        long was = since;
        if (down && was == 0) since = Environment.TickCount64;
        if (!down) since = 0;
        if ((was == 0) != (since == 0)) InvalidateRect(_main, null, 0);
    }

    void CheckHold()
    {
        long now = Environment.TickCount64, esc = Volatile.Read(ref _escSince), press = Volatile.Read(ref _pressSince);
        if (esc != 0 && now - esc >= EscMs) End(3, "a person closed it with Esc");
        else if (press != 0 && now - press >= PressMs) End(3, "a person closed it with a press on its text");
    }

    bool OnText(int x, int y)
    {
        var p = new POINT { X = x, Y = y };
        ScreenToClient(_main, ref p);
        return p.X >= _text.L && p.X < _text.R && p.Y >= _text.T && p.Y < _text.B;
    }

    [UnmanagedCallersOnly]
    static nint WndProc(IntPtr w, uint msg, nuint wParam, nint lParam)
    {
        var g = s_guard;
        switch (msg)
        {
            case WM_APP: PostQuitMessage(0); return 0;
            case 0x000F: g.Paint(w); return 0;                              // WM_PAINT
            case 0x0014: return 1;                                          // WM_ERASEBKGND
            case 0x0113: g.CheckFront(); g.CheckHold(); return 0;           // WM_TIMER
            case 0x007E: g.Layout(); return 0;                              // WM_DISPLAYCHANGE
            case 0x02E0: InvalidateRect(w, null, 1); return 0;              // WM_DPICHANGED
            case 0x02B1:                                                    // WM_WTSSESSION_CHANGE
                if (wParam == 7) { g._locked = true; g.Write("the session is locked"); }
                if (wParam == 8) { g._locked = false; g.Write("the session is unlocked"); g.CheckFront(); }
                return 0;
            case 0x0246:                                                    // WM_POINTERDOWN
                Interlocked.Increment(ref g._touches);
                if (g._pressSince == 0 && g.OnText((short)lParam, (short)(lParam >> 16))) { g._pressId = (ushort)wParam; g.Hold(ref g._pressSince, true); }
                return 0;
            case 0x0245:                                                    // WM_POINTERUPDATE
                if (g._pressSince != 0 && g._pressId == (ushort)wParam && !g.OnText((short)lParam, (short)(lParam >> 16))) g.Hold(ref g._pressSince, false);
                return 0;
            case 0x0247:                                                    // WM_POINTERUP
            case 0x024C:                                                    // WM_POINTERCAPTURECHANGED
                if (g._pressId == (ushort)wParam) g.Hold(ref g._pressSince, false);
                return 0;
            case 0x0319: return 1;                                          // WM_APPCOMMAND, taken
            case 0x0010: case 0x0112: case 0x007B: case 0x0119: case 0x0240:
                return 0;                                                   // WM_CLOSE, WM_SYSCOMMAND, WM_CONTEXTMENU, WM_GESTURE, WM_TOUCH
        }
        // Keys and the mouse.
        if (msg is >= 0x0100 and <= 0x0109 or >= 0x0200 and <= 0x020E) return 0;
        return DefWindowProcW(w, msg, wParam, lParam);
    }

    [UnmanagedCallersOnly]
    static void OnForeground(IntPtr hook, uint ev, IntPtr w, int obj, int child, uint thread, uint time) => s_guard.CheckFront();

    // ── Keys and clicks ──

    // Hooks on a thread that does nothing else, so Windows never waits for
    // it. They take the keys Windows acts on before the window in front gets
    // them, the Windows key and Alt+Tab among them, and a click on a window
    // Windows keeps above every other. The lock keys go on: Windows sets the
    // lights of each keyboard from their state, which tests read, and the
    // guard's window takes the key itself.
    void Hooks()
    {
        IntPtr module = GetModuleHandleW(null);
        IntPtr keys = SetWindowsHookExW(13, (IntPtr)(delegate* unmanaged<int, nuint, KBDLLHOOKSTRUCT*, nint>)&OnKey, module, 0);
        if (keys == IntPtr.Zero) Write($"no keyboard hook, Win32 {Marshal.GetLastPInvokeError()}");
        IntPtr mouse = SetWindowsHookExW(14, (IntPtr)(delegate* unmanaged<int, nuint, MSLLHOOKSTRUCT*, nint>)&OnMouse, module, 0);
        if (mouse == IntPtr.Zero) Write($"no mouse hook, Win32 {Marshal.GetLastPInvokeError()}");
        while (GetMessageW(out MSG m, IntPtr.Zero, 0, 0) > 0) DispatchMessageW(in m);
    }

    [UnmanagedCallersOnly]
    static nint OnKey(int code, nuint wParam, KBDLLHOOKSTRUCT* k)
    {
        if (code != 0 || (k->dwExtraInfo == Own && (k->flags & 0x10) != 0)) return CallNextHookEx(IntPtr.Zero, code, wParam, (nint)k);
        var g = s_guard;
        bool down = (k->flags & 0x80) == 0;
        if (down) Interlocked.Increment(ref g._keys);
        if (k->vkCode == 0x1B) g.Hold(ref g._escSince, down);
        return k->vkCode is 0x14 or 0x90 or 0x91 ? CallNextHookEx(IntPtr.Zero, code, wParam, (nint)k) : 1;
    }

    [UnmanagedCallersOnly]
    static nint OnMouse(int code, nuint wParam, MSLLHOOKSTRUCT* m)
    {
        if (code != 0 || wParam == 0x0200) return CallNextHookEx(IntPtr.Zero, code, wParam, (nint)m);
        var g = s_guard;
        if (wParam is 0x0201 or 0x0204 or 0x0207 or 0x020B) Interlocked.Increment(ref g._clicks);
        if (wParam == 0x0201 && g.OnText(m->pt.X, m->pt.Y)) { g._pressId = 0; g.Hold(ref g._pressSince, true); }
        if (wParam == 0x0202) g.Hold(ref g._pressSince, false);
        return 1;
    }

    public void Write(string s)
    {
        lock (s_file)
            for (int i = 0; i < 50; i++)
                try
                {
                    using var f = new FileStream(_log, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                    using var w = new StreamWriter(f);
                    w.WriteLine($"{DateTime.Now:HH:mm:ss.fff} {s}");
                    return;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Thread.Sleep(10); }
    }
    static readonly object s_file = new();
}
