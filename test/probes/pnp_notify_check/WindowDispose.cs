// "window-offline" and "window": a call that removes devices, made on a
// thread that owns a window (WindowThread).
//
// A program that registers a handle to a device with
// RegisterDeviceNotification, and names a window, is asked by a message sent
// to that window before Windows removes the device (WM_DEVICECHANGE,
// DBT_DEVICEQUERYREMOVE). The window's thread answers only while it handles
// messages, which it does not while it is blocked inside Dispose.
//
// window-offline, no device and no elevation: which threads count as owning a
// window, that the wait answers sent messages and leaves posted ones, timers
// and a quit in the queue, that exceptions arrive with their stack, and that
// a Dispose the window procedure calls inside the wait ends without waiting
// for the removal that waits for the window.
//
// window, elevated and through the bench: an amazon-luna-usb persona as the
// software device it is, which Windows removes without asking, and under
// ROOT, where a digitizer's parent is and whose removal is asked for. Each is
// disposed on the thread of a message-only window that holds the HID child
// open and registered for its removal, once in place, as before
// (WindowThread.InPlaceForTest), and once as the SDK does it now. A third
// Dispose of each has the handle open and never registered, as a program has
// it that reads a pad on the thread it disposes on (SDL's hidapi). The
// times are printed. A check holds none of them to a quiet machine's time.
using System;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using HIDMaestro;
using HIDMaestro.Internal;
using Microsoft.Win32.SafeHandles;

internal static class WindowDispose
{
    const uint WM_TIMER = 0x0113, WM_QUIT = 0x0012, WM_DEVICECHANGE = 0x0219, WM_APP = 0x8000;
    const int DBT_DEVICEQUERYREMOVE = 0x8001, DBT_DEVICEREMOVEPENDING = 0x8003, DBT_DEVICEREMOVECOMPLETE = 0x8004;
    static readonly IntPtr HWND_MESSAGE = -3;

    static int s_total, s_failures;

    static void Check(string name, bool ok, string detail = "")
    {
        s_total++;
        if (!ok) s_failures++;
        Console.WriteLine($"  [{(ok ? "PASS" : "FAIL")}] {name}{(detail.Length > 0 ? "  " + detail : "")}");
    }

    static int Result()
    {
        Console.WriteLine();
        Console.WriteLine($"=== {s_total - s_failures}/{s_total} checks passed ===");
        return s_failures == 0 ? 0 : 1;
    }

    // ── A window of this thread, with a procedure per test ──

    delegate IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    static readonly WndProc s_proc = (h, m, w, l) => t_onMessage?.Invoke(m, w, l) ?? DefWindowProcW(h, m, w, l);
    [ThreadStatic] static Func<uint, IntPtr, IntPtr, IntPtr?>? t_onMessage;
    static readonly string s_class = RegisterClass();

    static string RegisterClass()
    {
        string name = $"HMWindowDispose{Environment.ProcessId}";
        var wc = new WNDCLASSEXW
        {
            cbSize = Marshal.SizeOf<WNDCLASSEXW>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(s_proc),
            hInstance = GetModuleHandleW(null),
            lpszClassName = name,
        };
        if (RegisterClassExW(ref wc) == 0) throw new InvalidOperationException($"RegisterClassEx: {Marshal.GetLastWin32Error()}");
        return name;
    }

    // Never shown: no WS_VISIBLE.
    static IntPtr MakeWindow(IntPtr parent, uint style = 0)
    {
        IntPtr h = CreateWindowExW(0, s_class, "", style, 0, 0, 10, 10, parent, IntPtr.Zero, GetModuleHandleW(null), IntPtr.Zero);
        return h != IntPtr.Zero ? h : throw new InvalidOperationException($"CreateWindowEx: {Marshal.GetLastWin32Error()}");
    }

    /// <summary>Runs one test on a thread of its own. Its windows go with
    /// it.</summary>
    static void OnThread(Action body, ApartmentState apartment = ApartmentState.MTA)
    {
        Exception? failure = null;
        var t = new Thread(() => { try { body(); } catch (Exception e) { failure = e; } }) { IsBackground = true };
        t.SetApartmentState(apartment);
        t.Start();
        if (!t.Join(60_000)) { Check("the test's thread ends", false, "still running after 60 s: a deadlock"); return; }
        if (failure != null) Check("the test's thread ends without an exception", false, failure.ToString());
    }

    // ── Offline ──

    public static int RunOffline()
    {
        Console.WriteLine("=== A removal called on a thread that owns a window, offline ===");

        OnThread(() =>
        {
            int here = Environment.CurrentManagedThreadId, ran = 0;
            WindowThread.Run(() => ran = Environment.CurrentManagedThreadId);
            Check("a thread that never made a window runs the removal itself", !WindowThread.OwnsWindow() && ran == here);
            PeekMessageW(out _, IntPtr.Zero, 0, 0, 0);
            ran = 0;
            WindowThread.Run(() => ran = Environment.CurrentManagedThreadId);
            Check("a thread with a message queue and no window runs it itself too", IsGUIThread(0) != 0 && !WindowThread.OwnsWindow() && ran == here);
        });
        OnThread(() =>
        {
            IntPtr w = MakeWindow(IntPtr.Zero);
            bool owns = WindowThread.OwnsWindow();
            DestroyWindow(w);
            Check("a hidden top-level window counts, and no longer once destroyed", owns && !WindowThread.OwnsWindow());
        });
        OnThread(() =>
        {
            IntPtr w = MakeWindow(HWND_MESSAGE);
            bool owns = WindowThread.OwnsWindow();
            DestroyWindow(w);
            Check("a message-only window counts, and no longer once destroyed", owns && !WindowThread.OwnsWindow());
        });
        ChildOfAnotherThread();
        foreach (var apartment in new[] { ApartmentState.MTA, ApartmentState.STA })
            OnThread(() => Answers(apartment), apartment);
        OnThread(LeavesPosted);
        OnThread(Throws);
        OnThread(Reenters);
        OnThread(Races);
        OnThread(() =>
        {
            MakeWindow(HWND_MESSAGE);
            var flow = new AsyncLocal<int> { Value = 7 };
            int seen = 0;
            WindowThread.Run(() => seen = flow.Value);
            Check("the caller's execution context reaches the removal's thread", seen == 7);
        });
        return Result();
    }

    static void ChildOfAnotherThread()
    {
        IntPtr parent = IntPtr.Zero;
        using var made = new ManualResetEventSlim();
        using var end = new ManualResetEventSlim();
        var owner = new Thread(() =>
        {
            parent = MakeWindow(IntPtr.Zero);
            made.Set();
            // Creating and destroying the child sends the parent messages.
            while (!end.IsSet) { PeekMessageW(out _, IntPtr.Zero, 0, 0, 1); Thread.Sleep(1); }
        }) { IsBackground = true };
        owner.Start();
        made.Wait();
        OnThread(() =>
        {
            const uint WS_CHILD = 0x40000000;
            IntPtr child = MakeWindow(parent, WS_CHILD);
            Check("a child of another thread's window counts", WindowThread.OwnsWindow());
            DestroyWindow(child);
        });
        end.Set();
        owner.Join();
    }

    static void Answers(ApartmentState apartment)
    {
        IntPtr w = MakeWindow(HWND_MESSAGE);
        int here = Environment.CurrentManagedThreadId, ranOn = 0, answeredOn = 0;
        t_onMessage = (m, _, _) =>
        {
            if (m != WM_APP) return null;
            answeredOn = Environment.CurrentManagedThreadId;
            return 42;
        };
        // The control: the same send against a thread blocked in the call.
        IntPtr result = 0, blocked = 1;
        WindowThread.InPlaceForTest = true;
        try
        {
            WindowThread.Run(() =>
            {
                var sender = new Thread(() => blocked = SendMessageTimeoutW(w, WM_APP, 0, 0, 0, 300, out _));
                sender.Start();
                while (sender.IsAlive) Sleep(5);
            });
        }
        finally { WindowThread.InPlaceForTest = false; }
        answeredOn = 0;
        IntPtr sent = 0;
        WindowThread.Run(() =>
        {
            ranOn = Environment.CurrentManagedThreadId;
            sent = SendMessageTimeoutW(w, WM_APP, 0, 0, 0, 30_000, out result);
        });
        Check($"{apartment}: a message sent to the window is answered on its own thread while the removal runs on another, and is not while the call blocks it",
              blocked == 0 && sent != 0 && result == 42 && answeredOn == here && ranOn != here,
              $"in place: {(blocked == 0 ? "no answer in 300 ms" : "answered")}, now: {(sent != 0 ? "answered" : "no answer in 30 s")}");
        DestroyWindow(w);
    }

    static void LeavesPosted()
    {
        IntPtr w = MakeWindow(HWND_MESSAGE);
        int sent = 0, others = 0;
        t_onMessage = (m, _, _) =>
        {
            if (m == WM_APP) sent++;
            if (m is WM_APP + 1 or WM_TIMER) others++;
            return m >= WM_APP ? 0 : null;
        };
        PostMessageW(w, WM_APP + 1, 0, 0);
        SetTimer(w, 1, 10, IntPtr.Zero);
        PostQuitMessage(9);
        long wakes = Volatile.Read(ref WindowThread.Wakes);
        var cpu = Process.GetCurrentProcess().TotalProcessorTime;
        WindowThread.Run(() =>
        {
            for (int i = 0; i < 20; i++)
            {
                PostMessageW(w, WM_APP + 1, 0, 0);
                SendMessageTimeoutW(w, WM_APP, 0, 0, 0, 30_000, out _);
                Sleep(20);
            }
        });
        wakes = Volatile.Read(ref WindowThread.Wakes) - wakes;
        double busy = (Process.GetCurrentProcess().TotalProcessorTime - cpu).TotalMilliseconds;
        int during = others, posted = 0, timers = 0, quit = 0;
        while (PeekMessageW(out MSG msg, IntPtr.Zero, 0, 0, 1) != 0)
        {
            if (msg.message == WM_APP + 1) posted++;
            else if (msg.message == WM_TIMER) { timers++; KillTimer(w, 1); }
            else if (msg.message == WM_QUIT) { quit++; if (quit > 1) break; }
        }
        Check("posted messages, a timer and a quit stay in the queue through the wait, each once, and every sent one is answered",
              during == 0 && sent == 20 && posted == 21 && timers == 1 && quit == 1,
              $"{during} ran inside, {sent} sent answered, after it {posted} posted, {timers} timer, {quit} quit");
        Check("the wait wakes for sent messages and not for what is queued", wakes is >= 1 and <= 100, $"{wakes} wakes for 20 sent messages, {busy:F0} ms of processor time");
        DestroyWindow(w);
    }

    static void Thrower() => throw new InvalidOperationException("from the removal");

    static void Throws()
    {
        IntPtr w = MakeWindow(HWND_MESSAGE);
        Exception? made = null, got = null;
        try { WindowThread.Run(() => { try { Thrower(); } catch (Exception e) { made = e; throw; } }); }
        catch (Exception e) { got = e; }
        Check("an exception of the removal arrives as the same object with the stack that threw it",
              got != null && ReferenceEquals(made, got) && got.StackTrace!.Contains(nameof(Thrower), StringComparison.Ordinal));
        DestroyWindow(w);
    }

    /// <summary>The removal holds a lock, as a removal holds the PnP lock,
    /// and sends to the window, as Windows does. The window procedure calls
    /// two disposes that need the lock and one call that does not.</summary>
    static void Reenters()
    {
        IntPtr w = MakeWindow(HWND_MESSAGE);
        var gate = new object();
        var order = new System.Collections.Concurrent.ConcurrentQueue<string>();
        t_onMessage = (m, _, _) =>
        {
            if (m != WM_APP) return null;
            WindowThread.Run(() => { lock (gate) order.Enqueue("second"); }, mayFollow: true);
            WindowThread.Run(() => throw new InvalidOperationException("a follower's"), mayFollow: true);
            WindowThread.Run(() => { lock (gate) order.Enqueue("third"); }, mayFollow: true);
            WindowThread.Run(() => order.Enqueue("inside"));
            order.Enqueue("answer");
            return 1;
        };
        IntPtr sent = 0;
        Exception? thrown = null;
        try
        {
            WindowThread.Run(() =>
            {
                lock (gate) sent = SendMessageTimeoutW(w, WM_APP, 0, 0, 0, 30_000, out _);
                order.Enqueue("first");
            }, mayFollow: true);
        }
        catch (Exception e) { thrown = e; }
        string got = string.Join(", ", order);
        Check("a dispose the window procedure calls inside the wait returns at once and has ended when the outer call returns, and any other call runs there",
              sent != 0 && thrown == null && got == "inside, answer, first, second, third", got + (thrown != null ? $", {thrown.Message}" : ""));
        order.Clear();
        t_onMessage = null;
        WindowThread.Run(() => order.Enqueue("next"), mayFollow: true);
        Check("the next call of the thread is a call of its own", order.Count == 1);
        DestroyWindow(w);
    }

    /// <summary>A message that arrives as the removal ends: its dispose is
    /// taken by the wait or runs on its own, and is never lost.</summary>
    static void Races()
    {
        const int Rounds = 2000;
        IntPtr w = MakeWindow(HWND_MESSAGE);
        int runs = 0, followers = 0;
        t_onMessage = (m, _, _) =>
        {
            if (m != WM_APP) return null;
            WindowThread.Run(() => Interlocked.Increment(ref followers), mayFollow: true);
            return 1;
        };
        for (int i = 0; i < Rounds; i++)
        {
            WindowThread.Run(() => { SendNotifyMessageW(w, WM_APP, 0, 0); runs++; }, mayFollow: true);
            PeekMessageW(out _, IntPtr.Zero, 0, 0, 0);
        }
        Check($"{Rounds} removals that end as a message arrives all return, and every dispose called from the message runs once",
              runs == Rounds && followers == Rounds, $"{runs} removals, {followers} disposes");
        DestroyWindow(w);
    }

    // ── Live ──

    static int HangMs => TimeoutScale.Apply(120_000);

    public static int Run()
    {
        Console.WriteLine("=== A Dispose on the thread that owns the program's window ===");
        using var ctx = new HMContext();
        ctx.LoadDefaultProfiles();
        ctx.InstallDriver();
        var profile = ctx.GetProfile("amazon-luna-usb") ?? throw new InvalidOperationException("no amazon-luna-usb");
        using (var first = ctx.CreateController(profile))
            if (first.Backend == HMBackend.Usbip)
            {
                Console.WriteLine("  [SKIP] amazon-luna-usb: on USB/IP the Dispose unplugs the device, which Windows asks no program about");
                return 0;
            }
        string key = $"pnp-window-{Environment.ProcessId:x}-{Environment.TickCount64:x}";
        foreach (bool underRoot in new[] { false, true })
        {
            PresentationPlan.MiceUnderRootForTest = underRoot;
            try
            {
                string kind = underRoot ? "root" : "software";
                Console.WriteLine($"  -- a {kind} device");
                long before = Dispose(ctx, profile, $"{key}-{kind}-before", underRoot, registered: true, inPlace: true, out _);
                long now = Dispose(ctx, profile, $"{key}-{kind}-now", underRoot, registered: true, inPlace: false, out int asked);
                long open = Dispose(ctx, profile, $"{key}-{kind}-open", underRoot, registered: false, inPlace: false, out _);
                Console.WriteLine($"     Dispose on the window's thread: {before} ms in place, {now} ms with its messages answered, {open} ms with the handle open and not registered");
                if (underRoot)
                    Check("the window answers Windows' question inside the Dispose", asked > 0, $"{asked} asked");
                // Windows gives up on an answer after seconds. A Dispose in
                // place that took none has nothing to compare.
                if (before >= 3000)
                    Check("answering the window's messages makes the Dispose faster than the same one in place", now < before, $"{now} ms against {before} ms");
                else
                    Console.WriteLine($"     info: the Dispose in place waited for no answer here, so there is no wait to save on a {kind} device");
            }
            finally { PresentationPlan.MiceUnderRootForTest = false; }
        }
        return Result();
    }

    static long Dispose(HMContext ctx, HMProfile profile, string key, bool underRoot, bool registered, bool inPlace, out int asked)
    {
        string how = !registered ? "handle open, not registered" : inPlace ? "in place" : "messages answered";
        var c = ctx.CreateController(profile, key);
        string parent = c.InstanceId!;
        string? child = Veto.Children(parent).FirstOrDefault();
        bool started = child != null && Veto.WaitStarted(child);
        SafeFileHandle? handle = started ? Veto.OpenChild(child!) : null;
        IntPtr w = MakeWindow(HWND_MESSAGE), notification = IntPtr.Zero;
        bool disposing = false;
        int queries = 0;
        var clock = Stopwatch.StartNew();
        var seen = new System.Collections.Generic.List<string>();
        t_onMessage = (m, wParam, lParam) =>
        {
            if (m != WM_DEVICECHANGE) return null;
            string name = (int)wParam switch
            {
                DBT_DEVICEQUERYREMOVE => "QUERYREMOVE",
                DBT_DEVICEREMOVEPENDING => "REMOVEPENDING",
                DBT_DEVICEREMOVECOMPLETE => "REMOVECOMPLETE",
                _ => $"{(int)wParam:X4}",
            };
            seen.Add($"{name} at {clock.ElapsedMilliseconds} ms{(disposing ? "" : " after it")}");
            if ((int)wParam == DBT_DEVICEQUERYREMOVE && disposing) queries++;
            // As Learn's "Processing a Request to Remove a Device" has it.
            if ((int)wParam is DBT_DEVICEQUERYREMOVE or DBT_DEVICEREMOVEPENDING or DBT_DEVICEREMOVECOMPLETE) handle?.Dispose();
            return 1;
        };
        if (registered && handle is { IsInvalid: false })
        {
            var filter = new DEV_BROADCAST_HANDLE { dbch_size = Marshal.SizeOf<DEV_BROADCAST_HANDLE>(), dbch_devicetype = 6, dbch_handle = handle.DangerousGetHandle() };
            notification = RegisterDeviceNotificationW(w, ref filter, 0);
        }
        Check($"{how}: the pad starts {(underRoot ? "under ROOT" : "as a software device")} and the window's thread holds it open{(registered ? " and registered" : "")}",
              handle is { IsInvalid: false } && (!registered || notification != IntPtr.Zero)
              && parent.StartsWith(underRoot ? @"ROOT\" : @"SWD\", StringComparison.OrdinalIgnoreCase), parent);

        WindowThread.InPlaceForTest = inPlace;
        clock.Restart();
        disposing = true;
        long ms;
        // A Dispose in place on this thread cannot be given up from it, so
        // one that never ends ends the probe.
        using var hang = new Timer(_ =>
        {
            Console.WriteLine($"  [FAIL] {how}: the Dispose had not ended after {HangMs} ms, a deadlock");
            Environment.Exit(1);
        }, null, HangMs, Timeout.Infinite);
        try { c.Dispose(); }
        finally
        {
            ms = clock.ElapsedMilliseconds;
            disposing = false;
            WindowThread.InPlaceForTest = false;
        }
        // What came too late for the Dispose.
        while (PeekMessageW(out MSG msg, IntPtr.Zero, 0, 0, 1) != 0) DispatchMessageW(ref msg);
        handle?.Dispose();
        if (notification != IntPtr.Zero) UnregisterDeviceNotification(notification);
        t_onMessage = null;
        DestroyWindow(w);
        var gone = Stopwatch.StartNew();
        while (gone.ElapsedMilliseconds < HangMs && (Veto.Present(parent) || (child != null && Veto.Present(child)))) Sleep(25);
        Check($"{how}: the Dispose ends inside the hang detector and the device is gone once the handle is closed",
              ms < HangMs && !Veto.Present(parent) && (child == null || !Veto.Present(child)),
              $"{ms} ms, messages [{string.Join(", ", seen)}]");
        asked = queries;
        return ms;
    }

    // ── Interop ──

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct WNDCLASSEXW
    {
        public int cbSize; public uint style; public IntPtr lpfnWndProc; public int cbClsExtra, cbWndExtra;
        public IntPtr hInstance, hIcon, hCursor, hbrBackground;
        public string? lpszMenuName; public string lpszClassName; public IntPtr hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct MSG { public IntPtr hwnd; public uint message; public IntPtr wParam, lParam; public uint time; public int x, y; }

    // dbt.h, DBT_DEVTYP_HANDLE (6).
    [StructLayout(LayoutKind.Sequential)]
    struct DEV_BROADCAST_HANDLE
    {
        public int dbch_size, dbch_devicetype, dbch_reserved;
        public IntPtr dbch_handle, dbch_hdevnotify;
        public Guid dbch_eventguid;
        public int dbch_nameoffset;
        public int dbch_data;
    }

    // Not Thread.Sleep: on an STA thread the runtime's own waits handle some
    // messages, and the control needs a thread that handles none.
    [DllImport("kernel32.dll")] static extern void Sleep(uint ms);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern IntPtr GetModuleHandleW(string? name);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern ushort RegisterClassExW(ref WNDCLASSEXW wc);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr CreateWindowExW(uint exStyle, string cls, string title, uint style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);
    [DllImport("user32.dll")] static extern bool DestroyWindow(IntPtr hwnd);
    [DllImport("user32.dll")] static extern IntPtr DefWindowProcW(IntPtr hwnd, uint msg, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] static extern int PeekMessageW(out MSG msg, IntPtr hwnd, uint min, uint max, uint remove);
    [DllImport("user32.dll")] static extern IntPtr DispatchMessageW(ref MSG msg);
    [DllImport("user32.dll")] static extern bool PostMessageW(IntPtr hwnd, uint msg, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] static extern void PostQuitMessage(int code);
    [DllImport("user32.dll")] static extern IntPtr SendMessageTimeoutW(IntPtr hwnd, uint msg, IntPtr w, IntPtr l, uint flags, uint ms, out IntPtr result);
    [DllImport("user32.dll")] static extern bool SendNotifyMessageW(IntPtr hwnd, uint msg, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] static extern IntPtr SetTimer(IntPtr hwnd, IntPtr id, uint ms, IntPtr proc);
    [DllImport("user32.dll")] static extern bool KillTimer(IntPtr hwnd, IntPtr id);
    [DllImport("user32.dll")] static extern int IsGUIThread(int convert);
    [DllImport("user32.dll", SetLastError = true)] static extern IntPtr RegisterDeviceNotificationW(IntPtr recipient, ref DEV_BROADCAST_HANDLE filter, uint flags);
    [DllImport("user32.dll")] static extern bool UnregisterDeviceNotification(IntPtr handle);
}
