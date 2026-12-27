// K. A left click right after a typed key (issue #81).
//
// Windows holds back the left clicks of a built-in touchpad or pointing
// stick for about 0.7 s after a typed letter or Space, and for as long as a
// letter is held. It takes a mouse in the computer's own container for a
// built-in one, so a virtual mouse made there loses clicks while the user
// types. HIDMaestro makes a mouse in a container of its own, as it does
// every device but a digitizer and an Xbox 360 pad.
//
//   - The parent and the HID child of a mouse are in a container that is not
//     the computer's (DEVPKEY_Device_InLocalMachineContainer), on UMDF2 the
//     parent in the controller's own. On USB/IP the parent is the USB device
//     on the mouse's port.
//   - A click arrives with no key before it, 100 ms after K, 100 ms after
//     Space and while K is held.
//   - The control: a mouse made under ROOT, in the computer's own container,
//     as every release through 2.4.2 made it. Where it loses its clicks after
//     K, the guard is at work on this PC and the click checks above prove the
//     fix. A PC that loses none says so. Anyone typing on the PC sets the
//     guard off too, so a try of the control's free clicks with a key press
//     in it is made again. UMDF2 driver only: on USB/IP every device has its
//     own container.
//   - One identity turns from a mouse into a game controller and back, as a
//     program's slot does: every life's device is of its own kind, and the
//     one before it is gone. UMDF2 driver only.
//
// Low-level hooks count the keys and the clicks and hold them, so nothing is
// typed into or clicked in another program's window. An injected event is
// let through and not counted.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using HIDMaestro;
using HIDMaestro.Internal;
using HIDMaestro.Internal.Usbip;

internal static class TypingGuard
{
    const int Repeats = 3;

    /// <summary>How long the guard is given to end before the next click:
    /// issue #81 saw a click arrive again 850 ms after a tap.</summary>
    const int GuardOverMs = 1500;

    enum Before { Nothing, K, Space, KHeld }

    internal static void Run(HMContext ctx, Action<string, bool, string> check)
    {
        Console.WriteLine("K. A left click right after a typed key (issue #81)");
        using var hooks = new Hooks();
        if (!hooks.Installed)
        {
            check("the low-level hooks are installed", false, $"Win32 error {hooks.Error}");
            return;
        }
        using var keyboard = ctx.CreateController(ctx.GetProfile("corsair-k55-rgb-pro-xt")!, "kbm-live-guard-keyboard");
        var sw = Stopwatch.StartNew();
        while (keyboard.KeyboardLeds == null && sw.ElapsedMilliseconds < 60_000) Thread.Sleep(10);

        var mouseProfile = ctx.GetProfile("logitech-g502-hero")!;
        using (var mouse = ctx.CreateController(mouseProfile, "kbm-live-guard-mouse"))
        {
            Containers(mouse, check);
            foreach (var before in new[] { Before.Nothing, Before.K, Before.Space, Before.KHeld })
            {
                int arrived = Clicks(hooks, keyboard, mouse, before, out int keys);
                check($"a left click {Words(before)} arrives", arrived == Repeats && (before == Before.Nothing || keys >= Repeats),
                      $"{arrived} of {Repeats} clicks, {keys} key presses seen");
            }
        }

        if (keyboard.Backend == HMBackend.Usbip)
        {
            Console.WriteLine("  [INFO] control: none on USB/IP, where every device has a container of its own");
            return;
        }
        PresentationPlan.MiceUnderRootForTest = true;
        try
        {
            using var old = ctx.CreateController(mouseProfile, "kbm-live-guard-control");
            bool local = InLocalMachineContainer(old.InstanceId!);
            int free = FreeClicks(hooks, old, out int tries, out int whole);
            int typed = Clicks(hooks, keyboard, old, Before.K, out _);
            check("the control mouse is in the computer's own container and clicks with no key before it", local && free == whole,
                  $"{old.InstanceId}, {free} of {whole} clicks in {tries} tries");
            if (whole < Repeats)
                Console.WriteLine($"  [INFO] control: someone typed in {tries - whole} of {tries} tries, so {whole} of {Repeats} free clicks were measured");
            Console.WriteLine(typed == 0
                ? $"  [INFO] control: a mouse in the computer's own container lost {Repeats} of {Repeats} clicks after K, so the guard is at work on this PC"
                : $"  [INFO] control: a mouse in the computer's own container kept {typed} of {Repeats} clicks after K, so the click checks prove nothing on this PC");
        }
        finally { PresentationPlan.MiceUnderRootForTest = false; }
        OneSlot(ctx, check);
    }

    /// <summary>The parents of one identity as a mouse, a game controller, a
    /// Bluetooth mouse, an XInput controller and the first mouse again. They
    /// share a token and a ParentIdPrefix, the XInput controller's under
    /// ROOT and the others under SWD.</summary>
    static void OneSlot(HMContext ctx, Action<string, bool, string> check)
    {
        var problems = new List<string>();
        var parents = new List<string>();
        var sw = Stopwatch.StartNew();
        List<string> Present(string? but = null) => parents.Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(p => !p.Equals(but, StringComparison.OrdinalIgnoreCase) && CM_Locate_DevNodeW(out _, p, 0) == 0).ToList();
        foreach (var (id, under) in new[]
        {
            ("logitech-g502-hero", @"SWD\VID_046D&PID_C08B\"),
            ("dualshock-4-v2", @"SWD\VID_054C&PID_09CC\"),
            ("microsoft-sculpt-touch-mouse", @"SWD\{00001124-0000-1000-8000-00805f9b34fb}_VID&0002045e_PID&077c\"),
            ("xbox-360-wired", @"ROOT\VID_045E&PID_028E&IG_00\"),
            ("logitech-g502-hero", @"SWD\VID_046D&PID_C08B\"),
        })
        {
            using var c = ctx.CreateController(ctx.GetProfile(id)!, "kbm-live-slot");
            parents.Add(c.InstanceId!);
            if (!c.InstanceId!.StartsWith(under, StringComparison.OrdinalIgnoreCase)) problems.Add($"{id} is at {c.InstanceId}");
            if (DeviceManager.GetHidChildId(c.InstanceId) == null) problems.Add($"{id} has no HID child");
            if (under.StartsWith("SWD", StringComparison.Ordinal) && InComputerContainer(c) is string where) problems.Add($"{where} is in the computer's own container");
            problems.AddRange(Present(but: c.InstanceId).Select(p => $"{p} is still present beside {id}"));
        }
        problems.AddRange(Present().Select(p => $"{p} is still present at the end"));
        check("one identity turns from a mouse into a game controller and back, each life's device alone", problems.Count == 0,
              problems.Count == 0 ? $"{parents.Count} lives in {sw.Elapsed.TotalSeconds:F1} s" : string.Join("; ", problems));
    }

    static string Words(Before before) => before switch
    {
        Before.Nothing => "with no key before it",
        Before.K => "100 ms after K",
        Before.Space => "100 ms after Space",
        _ => "while K is held",
    };

    /// <summary>The device Windows made for a controller: its UMDF2 parent,
    /// or the USB device on its USB/IP port. Null when Windows lists none:
    /// an empty ID names the root of the device tree, which is the computer
    /// itself.</summary>
    static string? DeviceOf(HMController c)
    {
        string? id = c.UsbipHandle is { } usb ? VhciClient.DeviceOnRootHubPort(usb.Device.VhciPort) : c.InstanceId;
        return string.IsNullOrEmpty(id) ? null : id;
    }

    /// <summary>The devices of one mouse are out of the computer's own
    /// container, and on the UMDF2 driver its parent is in the
    /// controller's.</summary>
    internal static void Containers(HMController mouse, Action<string, bool, string> check)
    {
        if (DeviceOf(mouse) is not { } parent)
        {
            check("Windows lists the mouse's device", false, $"none on {mouse.Backend}");
            return;
        }
        string? child = DeviceManager.GetHidChildId(parent);
        check("the mouse's device is not in the computer's own container", !InLocalMachineContainer(parent), $"{parent}, container {Container(parent):B}");
        check("nor is the device below it", child != null && !InLocalMachineContainer(child), child ?? "no device below it");
        if (mouse.Backend == HMBackend.Umdf2)
        {
            var own = DeviceIdentity.Resolve(mouse.IdentityKey, mouse.Index).ContainerId;
            check("it is in the controller's own container", Container(parent) == own, $"{own:B}");
        }
    }

    /// <summary>The first of a controller's parent and HID child that is in
    /// the computer's own container, or null.</summary>
    internal static string? InComputerContainer(HMController c)
    {
        if (DeviceOf(c) is not { } parent) return "a device Windows does not list";
        if (InLocalMachineContainer(parent)) return parent;
        string? child = DeviceManager.GetHidChildId(parent);
        return child != null && InLocalMachineContainer(child) ? child : null;
    }

    /// <summary>How many of <see cref="Repeats"/> left clicks came through
    /// whole, press and release, each after <paramref name="before"/>.</summary>
    static int Clicks(Hooks hooks, HMController keyboard, HMController mouse, Before before, out int keys)
    {
        int arrived = 0;
        keys = 0;
        for (int i = 0; i < Repeats; i++)
        {
            Thread.Sleep(GuardOverMs);
            hooks.Arm();
            try
            {
                var key = before == Before.Space ? HMKey.Space : HMKey.K;
                if (before != Before.Nothing)
                {
                    keyboard.SubmitKeyboard(HMKeyModifiers.None, new[] { key });
                    if (before != Before.KHeld)
                    {
                        Thread.Sleep(20);
                        keyboard.SubmitKeyboard(HMKeyModifiers.None, ReadOnlySpan<HMKey>.Empty);
                    }
                    // The key first: a click counts as after it only once
                    // Windows has it.
                    WaitFor(() => hooks.KeyDowns > 0, 3000);
                    Thread.Sleep(100);
                }
                mouse.SubmitMouse(new HMMouseState { Buttons = HMMouseButtons.Left });
                Thread.Sleep(30);
                mouse.SubmitMouse(default);
                if (WaitFor(() => hooks.Downs > 0 && hooks.Ups > 0, 2000)) arrived++;
                keys += hooks.KeyDowns > 0 ? 1 : 0;
            }
            finally
            {
                if (before == Before.KHeld)
                {
                    keyboard.SubmitKeyboard(HMKeyModifiers.None, ReadOnlySpan<HMKey>.Empty);
                    WaitFor(() => hooks.KeyUps > 0, 3000);
                }
                Thread.Sleep(100);
                hooks.Disarm();
            }
        }
        return arrived;
    }

    /// <summary>How many left clicks of the control came through with no key
    /// before them. The guard takes a click after anyone's key press, so a
    /// try with one in it says nothing and is made again, 20 tries at
    /// most.</summary>
    /// <param name="whole">The tries no one typed in, <see cref="Repeats"/>
    /// of them unless the typing never stopped.</param>
    static int FreeClicks(Hooks hooks, HMController mouse, out int tries, out int whole)
    {
        int arrived = 0;
        whole = 0;
        for (tries = 0; tries < 20 && whole < Repeats; tries++)
        {
            int before = hooks.Presses;
            Thread.Sleep(GuardOverMs);
            hooks.Arm();
            bool came;
            try
            {
                mouse.SubmitMouse(new HMMouseState { Buttons = HMMouseButtons.Left });
                Thread.Sleep(30);
                mouse.SubmitMouse(default);
                came = WaitFor(() => hooks.Downs > 0 && hooks.Ups > 0, 2000);
                Thread.Sleep(100);
            }
            finally { hooks.Disarm(); }
            if (hooks.Presses != before) continue;
            whole++;
            if (came) arrived++;
        }
        return arrived;
    }

    static bool WaitFor(Func<bool> done, int timeoutMs)
    {
        double scale = double.TryParse(Environment.GetEnvironmentVariable("HIDMAESTRO_TIMEOUT_SCALE"),
            System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double s) ? Math.Max(1.0, s) : 1.0;
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs * scale)
        {
            if (done()) return true;
            Thread.Sleep(2);
        }
        return done();
    }

    /// <summary>Low-level mouse and keyboard hooks on a thread of their own.
    /// While armed they count and hold the left button, K and Space of a real
    /// or virtual device.</summary>
    sealed class Hooks : IDisposable
    {
        volatile bool _armed;
        volatile int _downs, _ups, _keyDowns, _keyUps, _presses;
        readonly Thread _thread;
        readonly ManualResetEventSlim _ready = new();
        uint _threadId;
        IntPtr _mouse, _keyboard;
        HookProc? _mouseProc, _keyboardProc;   // kept alive for the hooks' lifetime

        internal int Downs => _downs;
        internal int Ups => _ups;
        internal int KeyDowns => _keyDowns;
        internal int KeyUps => _keyUps;
        /// <summary>Every key press on this PC since the hooks began, armed
        /// or not, whoever typed it.</summary>
        internal int Presses => _presses;
        internal bool Installed => _mouse != IntPtr.Zero && _keyboard != IntPtr.Zero;
        internal int Error { get; private set; }

        internal Hooks()
        {
            _thread = new Thread(Pump) { IsBackground = true, Name = "TypingGuardHooks", Priority = ThreadPriority.Highest };
            _thread.Start();
            _ready.Wait(5000);
        }

        internal void Arm() { _downs = _ups = _keyDowns = _keyUps = 0; _armed = true; }
        internal void Disarm() => _armed = false;

        void Pump()
        {
            _threadId = GetCurrentThreadId();
            _mouseProc = OnMouse;
            _keyboardProc = OnKeyboard;
            _mouse = SetWindowsHookEx(14 /* WH_MOUSE_LL */, _mouseProc, GetModuleHandle(null), 0);
            if (_mouse == IntPtr.Zero) Error = Marshal.GetLastWin32Error();
            _keyboard = SetWindowsHookEx(13 /* WH_KEYBOARD_LL */, _keyboardProc, GetModuleHandle(null), 0);
            if (_keyboard == IntPtr.Zero) Error = Marshal.GetLastWin32Error();
            _ready.Set();
            while (GetMessage(out _, IntPtr.Zero, 0, 0) > 0) { }
            if (_mouse != IntPtr.Zero) UnhookWindowsHookEx(_mouse);
            if (_keyboard != IntPtr.Zero) UnhookWindowsHookEx(_keyboard);
        }

        IntPtr OnMouse(int code, IntPtr wParam, IntPtr lParam)
        {
            // MSLLHOOKSTRUCT: pt, mouseData, flags (bit 0 injected), time.
            if (code >= 0 && _armed && (Marshal.ReadInt32(lParam, 12) & 1) == 0)
            {
                if (wParam == 0x0201 /* WM_LBUTTONDOWN */) { _downs++; return 1; }
                if (wParam == 0x0202 /* WM_LBUTTONUP */) { _ups++; return 1; }
            }
            return CallNextHookEx(_mouse, code, wParam, lParam);
        }

        IntPtr OnKeyboard(int code, IntPtr wParam, IntPtr lParam)
        {
            // KBDLLHOOKSTRUCT: vkCode, scanCode, flags (0x10 injected, 0x80 a
            // release), time.
            if (code >= 0)
            {
                int vk = Marshal.ReadInt32(lParam), flags = Marshal.ReadInt32(lParam, 8);
                if ((flags & 0x80) == 0) _presses++;
                if (_armed && (vk == 'K' || vk == 0x20) && (flags & 0x10) == 0)
                {
                    if ((flags & 0x80) == 0) _keyDowns++; else _keyUps++;
                    return 1;
                }
            }
            return CallNextHookEx(_keyboard, code, wParam, lParam);
        }

        public void Dispose()
        {
            _armed = false;
            if (_threadId != 0) PostThreadMessage(_threadId, 0x0012 /* WM_QUIT */, IntPtr.Zero, IntPtr.Zero);
            _thread.Join(2000);
        }
    }

    // ── Containers ──────────────────────────────────────────────────────

    static bool InLocalMachineContainer(string instanceId)
    {
        var b = Property(instanceId, 4 /* DEVPKEY_Device_InLocalMachineContainer */);
        return b is { Length: > 0 } && b[0] != 0;
    }

    static Guid Container(string instanceId) =>
        Property(instanceId, 2 /* DEVPKEY_Device_ContainerId */) is { Length: 16 } b ? new Guid(b) : Guid.Empty;

    static byte[]? Property(string instanceId, uint pid)
    {
        if (CM_Locate_DevNodeW(out uint inst, instanceId, 0) != 0) return null;
        var key = new DEVPROPKEY { Fmtid = new Guid("8c7ed206-3f8a-4827-b3ab-ae9e1faefc6c"), Pid = pid };
        uint size = 64;
        var buffer = new byte[size];
        if (CM_Get_DevNode_PropertyW(inst, ref key, out _, buffer, ref size, 0) != 0) return null;
        return buffer[..(int)size];
    }

    [StructLayout(LayoutKind.Sequential)]
    struct DEVPROPKEY { public Guid Fmtid; public uint Pid; }

    delegate IntPtr HookProc(int code, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    struct MSG { public IntPtr hwnd; public uint message; public IntPtr wParam, lParam; public uint time; public int x, y; }

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] static extern uint CM_Locate_DevNodeW(out uint devInst, string id, uint flags);
    [DllImport("cfgmgr32.dll")]
    static extern uint CM_Get_DevNode_PropertyW(uint devInst, ref DEVPROPKEY key, out uint type, byte[] buffer, ref uint size, uint flags);
    [DllImport("user32.dll", SetLastError = true)] static extern IntPtr SetWindowsHookEx(int id, HookProc fn, IntPtr module, uint thread);
    [DllImport("user32.dll")] static extern bool UnhookWindowsHookEx(IntPtr hook);
    [DllImport("user32.dll")] static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] static extern int GetMessage(out MSG msg, IntPtr hwnd, uint min, uint max);
    [DllImport("user32.dll")] static extern bool PostThreadMessage(uint thread, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern IntPtr GetModuleHandle(string? name);
}
