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
// for the removal that waits for the window. Then the ways a create and the
// window meet. Each removal a create makes must let the window answer, and so
// must its wait for the PnP lock behind another removal. The exit's removal,
// called on the window's thread as NativeAOT calls it, must too.
// And a create waits while it holds the SDK's locks, with the runtime's own
// waits, which on a thread of a single-threaded apartment hand the window
// what is sent to it: a call its procedure makes then must return.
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
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using HIDMaestro;
using HIDMaestro.Internal;
using HIDMaestro.Internal.Uninstall;
using HIDMaestro.Internal.Usbip;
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
    /// it. A thread that hangs keeps the locks it holds.</summary>
    static void OnThread(Action body, ApartmentState apartment = ApartmentState.MTA, int boundMs = 60_000,
                         [CallerArgumentExpression(nameof(body))] string test = "")
    {
        Exception? failure = null;
        var t = new Thread(() => { try { body(); } catch (Exception e) { failure = e; } }) { IsBackground = true };
        t.SetApartmentState(apartment);
        t.Start();
        string name = test.Length > 60 ? "the test's thread ends" : $"{test}: its thread ends";
        if (!t.Join(boundMs)) { Check(name, false, $"still running after {boundMs / 1000} s: a deadlock"); return; }
        if (failure != null) Check($"{name} without an exception", false, failure.ToString());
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

        foreach (var apartment in new[] { ApartmentState.MTA, ApartmentState.STA })
        {
            OnThread(() => WaitsForTheLock(apartment), apartment);
            OnThread(() => Exits(apartment), apartment);
        }
        OnThread(WaitsForAnotherProgram);
        OnThread(WaitRunsOut);
        OnThread(SecondWaitRunsOut);

        foreach (var apartment in new[] { ApartmentState.MTA, ApartmentState.STA })
            OnThread(() => CreatesRemovals(apartment), apartment);
        OnThread(LocksKeepACallInPlace);
        OnThread(SetDisposedDuringARemoval);
        OnThread(RefusedUnderThePnpLock);
        OnThread(NestedTakeLeavesTheClock, ApartmentState.STA);
        // Last, since a thread that hangs in one of these keeps its locks,
        // and every later test that needs one would fail with it.
        OnThread(CleanupInsideACreate, ApartmentState.STA, HangBoundMs);
        OnThread(DisposeInsideACreate, ApartmentState.STA, HangBoundMs);
        OnThread(ContextDisposeInsideACreate, ApartmentState.STA, HangBoundMs);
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

    // A create's wait for the PnP lock, behind a removal of another thread or
    // of another program whose device a window of the create's thread is asked
    // about, and the exit's removal. A window that is not answered for fails
    // its check after AskedMs, and one that is takes no time that matters.
    const int AskedMs = 20_000;

    /// <summary>The PnP lock's machine-wide half as the SDK takes it, on a
    /// mutex of this process, and another program that holds it.</summary>
    sealed class OtherProgram : IDisposable
    {
        readonly string _name = $@"Local\HMWindowDispose{Environment.ProcessId}.{Environment.TickCount64}";
        readonly Mutex _keeps;
        Thread? _holder;

        internal OtherProgram()
        {
            _keeps = new Mutex(false, _name);
            DeviceManager.PnpLockTryHook = ms => DeviceManager.Acquire(new Mutex(false, _name), ms) is { } m
                ? new Scope(() => { m.ReleaseMutex(); m.Dispose(); })
                : null;
        }

        /// <summary>Holds the mutex on a thread of its own from before this
        /// returns until <paramref name="work"/> has ended. Then it lets go,
        /// or ends with the mutex held, as a killed program does.</summary>
        internal void Hold(Action work, bool abandons = false)
        {
            using var held = new ManualResetEventSlim();
            _holder = new Thread(() =>
            {
                var m = new Mutex(false, _name);
                m.WaitOne();
                held.Set();
                work();
                if (!abandons) m.ReleaseMutex();
            }) { IsBackground = true };
            _holder.Start();
            held.Wait();
        }

        internal void Join() => _holder?.Join();

        public void Dispose()
        {
            DeviceManager.PnpLockTryHook = null;
            Join();
            _keeps.Dispose();
        }
    }

    /// <summary>A window whose procedure answers Windows' question, and calls
    /// <paramref name="called"/> as it does.</summary>
    static IntPtr AskedWindow(Action called)
    {
        t_onMessage = (m, wParam, _) =>
        {
            if (m != WM_DEVICECHANGE || (int)wParam != DBT_DEVICEQUERYREMOVE) return null;
            called();
            return 1;
        };
        return MakeWindow(HWND_MESSAGE);
    }

    /// <summary>Whether a thread that holds nothing gets the PnP lock at
    /// once.</summary>
    static bool LockIsFree()
    {
        bool got = false;
        var t = new Thread(() =>
        {
            try { using var hold = DeviceManager.TryHoldPnpLock(0, out _); got = hold != null; }
            catch (Exception e) { Console.WriteLine($"  {e}"); }
        });
        t.Start();
        t.Join();
        return got && !DeviceManager.PnpGateHeldHere;
    }

    /// <summary>Behind another thread of the program. In a single-threaded
    /// apartment the runtime's wait answers, and a Dispose called there runs
    /// in place, so none is called.</summary>
    static void WaitsForTheLock(ApartmentState apartment)
    {
        bool sta = apartment == ApartmentState.STA;
        Check($"{apartment}: a thread with no window answers nothing itself", !WindowThread.AnswersItself());
        int here = Environment.CurrentManagedThreadId, ranOn = 0;
        string disposed = "called", asked = "not asked";
        var order = new ConcurrentQueue<string>();
        IntPtr w = AskedWindow(() =>
        {
            order.Enqueue("answer");
            if (sta) { disposed = "ended"; return; }
            WindowThread.Run(() =>
            {
                using var pnp = DeviceManager.HoldPnpLock();
                ranOn = Environment.CurrentManagedThreadId;
                for (int i = 0; i < 10; i++) DeviceManager.CountRemovalLeft();
                disposed = "ended";
                order.Enqueue("dispose");
            }, mayFollow: true);
            // To its end inside the procedure, with the dispose it calls.
            WindowThread.Run(() =>
            {
                WindowThread.Run(() => order.Enqueue("inner"), mayFollow: true);
                order.Enqueue("outer");
            });
        });
        Check($"{apartment}: a thread with a window answers itself {(sta ? "in no wait, since the runtime's do" : "")}".TrimEnd(), WindowThread.AnswersItself() == !sta);
        PostMessageW(w, WM_APP + 1, 0, 0);
        string then = "";
        bool holds = false, free = false;
        long left = DeviceManager.RemovalsLeftHere;
        HeldRemoval.Hooked(new HeldRemoval.Machine(holder: false), () =>
        {
            using var held = new ManualResetEventSlim();
            var remover = new Thread(() =>
            {
                using var pnp = DeviceManager.HoldPnpLock();
                held.Set();
                asked = Asks(w, AskedMs);
                order.Enqueue("removal");
            }) { IsBackground = true };
            remover.Start();
            held.Wait();
            using (CreateGate())
            using (DeviceManager.HoldPnpLock())
            {
                then = disposed;
                holds = DeviceManager.PnpGateHeldHere;
                order.Enqueue("create");
            }
            remover.Join();
            free = LockIsFree();
            return true;
        });
        string got = string.Join(", ", order), want = sta ? "answer, removal, create" : "answer, inner, outer, removal, dispose, create";
        Check($"{apartment}: a create waits for the PnP lock behind another thread's removal -> its window answers Windows' question{(sta ? "" : ", and a Dispose it calls then has ended, on another thread, as the create goes on")}",
              asked == "answered" && then == "ended" && holds && free && got == want && (sta || ranOn != here),
              $"{asked}, {got}");
        Check($"{apartment}: what that Dispose left counts for itself, and a posted message stays in the queue",
              DeviceManager.RemovalsLeftHere == left && PeekMessageW(out MSG queued, w, WM_APP + 1, WM_APP + 1, 1) != 0 && queued.message == WM_APP + 1);
        t_onMessage = null;
        DestroyWindow(w);
    }

    /// <summary>Behind another program, which lets go or ends with the lock
    /// held.</summary>
    static void WaitsForAnotherProgram()
    {
        foreach (bool abandons in new[] { false, true })
        {
            string disposed = "called", asked = "not asked", then = "";
            IntPtr w = AskedWindow(() => WindowThread.Run(() =>
            {
                using var pnp = DeviceManager.HoldPnpLock();
                disposed = "ended";
            }, mayFollow: true));
            using (var other = new OtherProgram())
            {
                other.Hold(() => asked = Asks(w, AskedMs), abandons);
                using (CreateGate())
                using (DeviceManager.HoldPnpLock())
                    then = disposed;
                Check($"a create waits for the PnP lock behind another program's removal, which then {(abandons ? "ends with the lock held" : "lets go")} -> the window answers, and a Dispose it calls has ended as the create goes on",
                      asked == "answered" && then == "ended" && LockIsFree(), $"{asked}, the Dispose {then}");
            }
            t_onMessage = null;
            DestroyWindow(w);
        }
    }

    /// <summary>A take whose bound passes while the window's thread
    /// answers.</summary>
    static void WaitRunsOut()
    {
        const int BoundMs = 300;
        bool ran = false, during = false;
        IntPtr w = AskedWindow(() =>
        {
            WindowThread.Run(() => ran = true, mayFollow: true);
            during = ran;
        });
        using var end = new ManualResetEventSlim();
        using (var other = new OtherProgram())
        {
            string asked = "";
            other.Hold(() =>
            {
                asked = Asks(w, AskedMs);
                for (int i = 0; i < 200; i++) SendNotifyMessageW(w, WM_APP, 0, 0);
                end.Wait();
            });
            long start = Stopwatch.GetTimestamp();
            var hold = DeviceManager.TryHoldPnpLock(BoundMs, out long waited);
            double passed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            bool refused = hold == null && !DeviceManager.PnpGateHeldHere;
            hold?.Dispose();
            end.Set();
            other.Join();
            Check($"a take with {BoundMs} ms to wait answers messages, gives up no earlier, runs the Dispose the window called, and leaves the lock free",
                  asked == "answered" && refused && ran && !during && passed >= BoundMs && waited >= BoundMs * Stopwatch.Frequency / 1000 && LockIsFree(),
                  $"{asked}, {(refused ? "refused" : "taken")} after {passed:F0} ms, {waited * 1000.0 / Stopwatch.Frequency:F0} ms counted, the Dispose {(ran ? "ran" : "did not run")}");
        }
        t_onMessage = null;
        DestroyWindow(w);
    }

    /// <summary>The take after the Dispose finds the lock held again, for
    /// longer than its bound has left. The Dispose here makes the other
    /// program take it.</summary>
    static void SecondWaitRunsOut()
    {
        const int BoundMs = 1000;
        IntPtr w = 0;
        using var end = new ManualResetEventSlim();
        using (var other = new OtherProgram())
        {
            string asked = "not asked";
            int disposes = 0;
            w = AskedWindow(() => WindowThread.Run(() =>
            {
                disposes++;
                other.Hold(end.Wait);
            }, mayFollow: true));
            other.Hold(() => asked = Asks(w, AskedMs));
            long refusals = DeviceManager.LockTakesRefusedHere, from = DeviceManager.OtherProgramWaitTicks();
            Exception? thrown = null;
            bool wentOn = false, locked;
            using (CreateGate())
            using (DeviceManager.BoundPnpLockWaits(BoundMs))
            {
                try { using (DeviceManager.HoldPnpLock()) wentOn = true; }
                catch (Exception e) { thrown = e; }
                locked = DeviceManager.PnpGateHeldHere;
            }
            double waited = (DeviceManager.OtherProgramWaitTicks() - from) * 1000.0 / Stopwatch.Frequency;
            refusals = DeviceManager.LockTakesRefusedHere - refusals;
            end.Set();
            other.Join();
            Check("another program takes the lock again before the create's second take, for longer than the bound has left -> the create is refused once, as for any take past its bound, and nothing stays locked",
                  asked == "answered" && disposes == 1 && !wentOn && thrown is DeviceManager.PnpLockBusyException && refusals == 1 && !locked && LockIsFree(),
                  $"{asked}, {thrown?.GetType().Name ?? "taken"}, {refusals} refusal, {waited:F0} ms waited of {BoundMs}");
            Check("both takes together wait the bound once", waited >= BoundMs - 1, $"{waited:F0} ms");
        }
        t_onMessage = null;
        DestroyWindow(w);
    }

    /// <summary>The exit handler on the thread that owns the window, where
    /// NativeAOT runs it. The removal is the check's, and asks the
    /// window.</summary>
    static void Exits(ApartmentState apartment)
    {
        int here = Environment.CurrentManagedThreadId, ranOn = 0;
        string asked = "not asked";
        IntPtr w = AskedWindow(() => { });
        var removal = OwnerSweep.ExitRemoval;
        try
        {
            OwnerSweep.ExitRemoval = () =>
            {
                ranOn = Environment.CurrentManagedThreadId;
                asked = Asks(w, AskedMs);
                throw new InvalidOperationException("the check's removal");
            };
            OwnerSweep.CleanUpAtExit();
            Check($"{apartment}: the exit's removal on the thread that owns the window -> the window answers Windows' question, and what the removal throws ends there",
                  asked == "answered" && ranOn != here, $"{asked}, on {(ranOn == here ? "the window's" : "another")} thread");

            OwnerSweep.ExitRemoval = () => ranOn = Environment.CurrentManagedThreadId;
            using (CreateGate()) OwnerSweep.CleanUpAtExit();
            bool inCreate = ranOn == here;

            const BindingFlags Private = BindingFlags.Instance | BindingFlags.Static | BindingFlags.NonPublic;
            var controller = (HMController)RuntimeHelpers.GetUninitializedObject(typeof(HMController));
            var submits = new object();
            typeof(HMController).GetField("_submitLock", Private)!.SetValue(controller, submits);
            var sendsAll = (HashSet<HMController>)typeof(HMController).GetField("s_deliverEvery", Private)!.GetValue(null)!;
            lock (sendsAll) sendsAll.Add(controller);
            bool inSubmit, after;
            try
            {
                lock (submits) { OwnerSweep.CleanUpAtExit(); inSubmit = ranOn == here; }
                OwnerSweep.CleanUpAtExit();
                after = ranOn != here;
            }
            finally { lock (sendsAll) sendsAll.Remove(controller); }
            Check($"{apartment}: an exit called inside a create or inside a submit, which its removal would wait for, runs it on that thread",
                  inCreate && inSubmit && after, $"inside a create: {(inCreate ? "in place" : "not")}, inside a submit: {(inSubmit ? "in place" : "not")}, else on {(after ? "another thread" : "the same")}");
        }
        finally { OwnerSweep.ExitRemoval = removal; }
        t_onMessage = null;
        DestroyWindow(w);
    }

    // The removals a create makes, and what a window procedure calls while
    // its thread is inside one.

    // Each of these tests takes under three seconds.
    const int HangBoundMs = 15_000;

    sealed class Scope(Action end) : IDisposable
    {
        public void Dispose() => end();
    }

    static IDisposable CreateGate()
    {
        OwnerSweep.CreateGate.EnterReadLock();
        return new Scope(OwnerSweep.CreateGate.ExitReadLock);
    }

    /// <summary>Windows' question to a window that registered a handle to
    /// the device: a thread of Windows' sends it, and the removal's call
    /// returns once the window has answered or Windows has given up. The
    /// calling thread handles no message meanwhile.</summary>
    static string Asks(IntPtr window, int timeoutMs = 2000)
    {
        string answer = "";
        var windows = new Thread(() =>
        {
            // Windows checks the structure behind this message, and sends
            // none without it.
            var about = new DEV_BROADCAST_HANDLE { dbch_size = Marshal.SizeOf<DEV_BROADCAST_HANDLE>(), dbch_devicetype = 6 };
            IntPtr data = Marshal.AllocHGlobal(about.dbch_size);
            Marshal.StructureToPtr(about, data, false);
            var clock = Stopwatch.StartNew();
            bool sent = SendMessageTimeoutW(window, WM_DEVICECHANGE, DBT_DEVICEQUERYREMOVE, data, 0, (uint)timeoutMs, out _) != 0;
            int error = Marshal.GetLastWin32Error();
            answer = sent ? "answered" : $"no answer in {clock.ElapsedMilliseconds} ms (Win32 error {error})";
            Marshal.FreeHGlobal(data);
        }) { IsBackground = true };
        windows.Start();
        while (windows.IsAlive) Sleep(5);
        return answer;
    }

    /// <summary>A parent on the create's child path, the simulated machine's
    /// one.</summary>
    sealed class Rival(HeldRemoval.Machine machine) : DeviceManager.IRivalSource
    {
        internal const string Prefix = "1&5e1d&0";
        public string[] Enumerators(string enumRoot) => enumRoot == "ROOT" ? new[] { "HIDCLASS" } : Array.Empty<string>();
        public string[] Instances(string enumRoot, string enumerator) =>
            enumRoot == "ROOT" ? new[] { HeldRemoval.Parent.Split('\\')[2] } : Array.Empty<string>();
        public string? ParentIdPrefix(string instanceId) => Prefix;
        public bool Live(string instanceId) => machine.Nodes[HeldRemoval.Parent].InTree;
        public bool Owned(string instanceId) => true;
        public OwnerCensus.Owner Classify(string instanceId) => OwnerCensus.Owner.Dead;
        public void Remove(string instanceId) => RemoveParent();
        public bool RecordExists(string instanceId) => machine.Nodes[HeldRemoval.Parent].Record;
        public bool SetParentIdPrefix(string instanceId, string prefix) => true;
    }

    static bool RemoveParent() => DeviceManager.RemoveDevice(HeldRemoval.Parent, timeoutMs: 2000, fast: false, forceFallbacks: true);

    /// <summary>Each removal a create makes, of a device under ROOT that a
    /// window of its thread is registered for. The window procedure answers
    /// Windows' question, and disposes another controller as it does.</summary>
    static void CreatesRemovals(ApartmentState apartment)
    {
        IntPtr w = MakeWindow(HWND_MESSAGE);
        int here = Environment.CurrentManagedThreadId, answeredOn = 0;
        string disposed = "";
        t_onMessage = (m, wParam, _) =>
        {
            if (m != WM_DEVICECHANGE || (int)wParam != DBT_DEVICEQUERYREMOVE) return null;
            answeredOn = Environment.CurrentManagedThreadId;
            disposed = "called";
            WindowThread.Run(() =>
            {
                using var pnp = DeviceManager.HoldPnpLock();
                disposed = "ended";
            }, mayFollow: true);
            return 1;
        };
        // create returns how far the other controller's Dispose was as the
        // create went on.
        void Removal(string what, Func<IDisposable> gate, Func<HeldRemoval.Machine, string> create)
        {
            string asked = "not asked", then;
            answeredOn = 0;
            disposed = "not called";
            var machine = new HeldRemoval.Machine(holder: false);
            machine.DuringQuery = () => asked = Asks(w);
            using (gate()) then = HeldRemoval.Hooked(machine, () => create(machine));
            var device = machine.Nodes[HeldRemoval.Parent];
            Check($"{apartment}: a create removes {what} -> the window answers Windows' question about it, and a Dispose it calls then has ended as the create goes on",
                  asked == "answered" && answeredOn == here && then == "ended" && !device.InTree,
                  $"{asked}, the device {device}, the other controller's Dispose {then}");
        }

        string token = DeviceIdentity.ForIndex(15).Token;
        var devices = new List<string> { HeldRemoval.Parent };
        var swept = typeof(OwnerSweep).GetField("s_sessionSwept", BindingFlags.Static | BindingFlags.NonPublic)!;
        object was = swept.GetValue(null)!;
        var sweep = OwnerSweep.SessionSweep;
        // No program holds a pipe, whatever runs on this machine.
        MachineClaims.IsHeldHook = _ => false;
        DeviceManager.InstallQueueHook = _ => 0;
        try
        {
            Removal("what closed programs left, before a program's first create takes a lock", () => new Scope(() => { }), _ =>
            {
                swept.SetValue(null, 0);
                OwnerSweep.SessionSweep = () => RemoveParent();
                OwnerSweep.SessionSweepOnce();
                return disposed;
            });
            Removal("what a closed program left of its identity", CreateGate, _ =>
            {
                string atSetup = "unknown, since the create did not go on";
                HeldRemoval.CreateLease(_ =>
                {
                    atSetup = disposed;
                    throw new InvalidOperationException("the check's setup makes no device");
                }, _ => { }, new OwnerCensus.DeviceGroup(token, 15, devices, OwnerCensus.Owner.Dead, null));
                return atSetup;
            });
            Removal("the device an earlier Dispose of its key left", CreateGate, _ =>
            {
                using var lease = HeldRemoval.OfflineLease(15);
                lease.DevicesStayed = true;
                var census = new OwnerCensus();
                census.Devices.Add(new(token, 15, devices, OwnerCensus.Owner.Self, null));
                return ControllerLease.ReleaseStayed(token, census) ? disposed : "unknown, since the lease stays";
            });
            Removal("the prior life of its parent", CreateGate, _ =>
            {
                using var hold = DeviceManager.EnterRegistrationGate(HeldRemoval.Parent, DeviceManager.RegistrationKind.Root,
                    () => RemoveParent() ? DeviceManager.RemovalOutcome.Removed : DeviceManager.RemovalOutcome.NotGone, null, out var decision);
                return hold != null ? disposed : $"unknown, since the gate says {decision}";
            });
            Removal("a parent whose child has the path of its own child", CreateGate, machine =>
            {
                DeviceManager.RivalSourceHook = new Rival(machine);
                try { return DeviceManager.ClearParentIdPrefixRivals("ROOT", "HIDCLASS", token, Rival.Prefix) ? disposed : "unknown, since the rival stays"; }
                finally { DeviceManager.RivalSourceHook = null; }
            });
            Removal("its own device, whose start failed", CreateGate, _ =>
            {
                HeldRemoval.CreateLease(created =>
                {
                    created?.Invoke(HeldRemoval.Parent);
                    throw new InvalidOperationException("the check's device does not start");
                }, id => { if (id != null) RemoveParent(); });
                return disposed;
            });

            // Another program keeps the device, which the removal counts on
            // the thread it runs on. The create reads the count on its own.
            var held = new HeldRemoval.Machine(holder: true);
            (bool Released, Exception? Thrown) kept;
            using (CreateGate())
                kept = HeldRemoval.Hooked(held, () => HeldRemoval.CreateLease(created =>
                {
                    created?.Invoke(HeldRemoval.Parent);
                    throw new InvalidOperationException("the check's device does not start");
                }, id => { if (id != null) RemoveParent(); }));
            Check($"{apartment}: a create whose device does not start, and which another program then keeps -> the lease stays with it, as on a thread with no window",
                  !kept.Released && held.Refusals == 1 && held.Nodes[HeldRemoval.Parent].InTree,
                  $"the lease {(kept.Released ? "given back" : "kept")}, {held.Refusals} refusal, the device {held.Nodes[HeldRemoval.Parent]}");
        }
        finally
        {
            DeviceManager.InstallQueueHook = null;
            MachineClaims.IsHeldHook = null;
            OwnerSweep.SessionSweep = sweep;
            swept.SetValue(null, was);
            t_onMessage = null;
        }
        DestroyWindow(w);
    }

    /// <summary>Each lock of the SDK's that a call on another thread would
    /// wait for keeps a call on the thread that holds it.</summary>
    static void LocksKeepACallInPlace()
    {
        IntPtr w = MakeWindow(HWND_MESSAGE);
        int here = Environment.CurrentManagedThreadId;
        bool InPlace(bool inCreate)
        {
            int on = 0;
            WindowThread.Run(() => on = Environment.CurrentManagedThreadId, inCreate: inCreate);
            return on == here;
        }
        static FieldInfo Field(Type t, string name) => t.GetField(name, BindingFlags.Static | BindingFlags.NonPublic) ?? throw new MissingFieldException(t.Name, name);
        static Func<IDisposable> Entered(Type t, string name) => () =>
        {
            object gate = Field(t, name).GetValue(null)!;
            Monitor.Enter(gate);
            return new Scope(() => Monitor.Exit(gate));
        };
        (string Name, Func<IDisposable> Take)[] locks =
        {
            ("PnP", DeviceManager.HoldPnpLock),
            ("create gate, writing", () =>
            {
                OwnerSweep.CreateGate.EnterWriteLock();
                return new Scope(OwnerSweep.CreateGate.ExitWriteLock);
            }),
            ("transport install", Entered(typeof(UsbipDriverInstaller), "s_lock")),
            ("transport work", () =>
            {
                var holds = Field(typeof(UsbipDriverInstaller), "t_holdsTransportLock");
                holds.SetValue(null, true);
                return new Scope(() => holds.SetValue(null, false));
            }),
            ("payload extract", Entered(typeof(DriverBuilder), "s_extractLock")),
            ("removal gate", () =>
            {
                var holder = Field(typeof(RemovalGate), "s_holder");
                holder.SetValue(null, Environment.CurrentManagedThreadId);
                return new Scope(() => holder.SetValue(null, 0));
            }),
            ("deploy", () =>
            {
                var deploy = new DriverDeploy.DeployLock(new Mutex(true));
                return new Scope(() => { deploy.ReleaseMutex(); deploy.Dispose(); });
            }),
            ("registry ledger", () =>
            {
                var ledger = (LedgerLock)Activator.CreateInstance(typeof(LedgerLock), BindingFlags.Instance | BindingFlags.NonPublic, null, new object[] { new Mutex(true) }, null)!;
                return new Scope(() => { ledger.ReleaseMutex(); ledger.Dispose(); });
            }),
        };
        var wrong = new List<string>();
        HeldRemoval.Hooked(new HeldRemoval.Machine(holder: false), () =>
        {
            foreach (var (name, take) in locks)
            {
                using (take())
                    if (!InPlace(inCreate: false) || !InPlace(inCreate: true)) wrong.Add($"{name}: not in place");
                if (InPlace(inCreate: false)) wrong.Add($"{name}: in place once released");
            }
            using (CreateGate())
            {
                if (!InPlace(inCreate: false)) wrong.Add("create gate, reading: not in place");
                if (InPlace(inCreate: true)) wrong.Add("create gate, reading: a create's own removal in place");
            }
            if (InPlace(inCreate: false)) wrong.Add("create gate, reading: in place once released");
            return true;
        });
        Check($"a call made with any of {locks.Length + 1} locks held runs on the thread that holds it, and on another once it is let go; a create's own removal runs on another under the create gate's read side",
              wrong.Count == 0, wrong.Count == 0 ? string.Join(", ", locks.Select(l => l.Name)) + ", create gate, reading" : string.Join("; ", wrong));

        // What a removal counts for its caller, and what the next one, a
        // Dispose the window procedure called, counts for itself.
        long left = DeviceManager.RemovalsLeftHere;
        t_onMessage = (m, _, _) =>
        {
            if (m != WM_APP) return null;
            WindowThread.Run(() => { for (int i = 0; i < 10; i++) DeviceManager.CountRemovalLeft(); }, mayFollow: true);
            return 1;
        };
        WindowThread.Run(() =>
        {
            DeviceManager.CountRemovalLeft();
            SendMessageTimeoutW(w, WM_APP, 0, 0, 0, 30_000, out _);
        });
        t_onMessage = null;
        Check("a removal that left its device in place counts on the thread that called it, and one a Dispose behind it left does not",
              DeviceManager.RemovalsLeftHere - left == 1, $"{DeviceManager.RemovalsLeftHere - left} counted");
        DestroyWindow(w);
    }

    /// <summary>A field of an object made without its constructor.</summary>
    static void Set(object o, string field, object? value) =>
        (o.GetType().GetField(field, BindingFlags.Instance | BindingFlags.NonPublic) ?? throw new MissingFieldException(o.GetType().Name, field)).SetValue(o, value);

    /// <summary>DisposeControllersInParallel, called by the window procedure
    /// as it answers Windows' question about a device the create removes, or
    /// another thread does while the create waits for the PnP lock. The
    /// controllers have no device: each is one on USB/IP whose handle was
    /// never made, on an index nothing uses, and the context lists it until
    /// its Dispose has run.</summary>
    static void SetDisposedDuringARemoval()
    {
        foreach (bool inLockWait in new[] { false, true })
        foreach (int count in new[] { 1, 3 })
        {
            IntPtr w = MakeWindow(HWND_MESSAGE);
            int here = Environment.CurrentManagedThreadId;
            var context = (HMContext)RuntimeHelpers.GetUninitializedObject(typeof(HMContext));
            var listed = new Dictionary<int, HMController>();
            var gate = new object();
            Set(context, "_lock", gate);
            Set(context, "_controllers", listed);
            var set = Enumerable.Range(0, count).Select(i =>
            {
                var c = (HMController)RuntimeHelpers.GetUninitializedObject(typeof(HMController));
                foreach (string name in new[] { "_submitLock", "_pidStateLock", "_outputCtsLock" }) Set(c, name, new object());
                Set(c, "_outputCtsClosed", true);
                Set(c, "_context", context);
                Set(c, "_deliverEvery", true);
                Set(c, "<Slot>k__BackingField", i);
                Set(c, "<Index>k__BackingField", 4000 + i);
                Set(c, "<UsbipHandle>k__BackingField", RuntimeHelpers.GetUninitializedObject(typeof(UsbipBackendHandle)));
                return listed[i] = c;
            }).ToArray();
            bool inside = false;
            int early = 0, there = 0, calls = 0, keysDown = -1;
            Exception? thrown = null;
            t_onMessage = (m, wParam, _) =>
            {
                if (m != WM_DEVICECHANGE || (int)wParam != DBT_DEVICEQUERYREMOVE) return null;
                inside = true;
                try
                {
                    context.DisposeControllersInParallel(set, (c, _) =>
                    {
                        if (Volatile.Read(ref inside)) Interlocked.Increment(ref early);
                        lock (gate) if (listed.ContainsValue(c)) Interlocked.Increment(ref there);
                        Interlocked.Increment(ref calls);
                        throw new InvalidOperationException("the check's callback");
                    });
                }
                catch (Exception e) { thrown = e; }
                keysDown = set.Count(c => (bool)typeof(HMController).GetField("_deliverEvery", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(c)!
                                          && !(bool)typeof(HMController).GetField("_disposed", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(c)!);
                Volatile.Write(ref inside, false);
                return 1;
            };
            string asked = "not asked";
            int atReturn = -1;
            var machine = new HeldRemoval.Machine(holder: false) { DuringQuery = () => asked = Asks(w, AskedMs) };
            using (CreateGate())
                HeldRemoval.Hooked(machine, () =>
                {
                    if (inLockWait)
                    {
                        using var held = new ManualResetEventSlim();
                        var remover = new Thread(() =>
                        {
                            using var pnp = DeviceManager.HoldPnpLock();
                            held.Set();
                            RemoveParent();
                        }) { IsBackground = true };
                        remover.Start();
                        held.Wait();
                        using (DeviceManager.HoldPnpLock()) atReturn = listed.Count;
                        remover.Join();
                        return true;
                    }
                    WindowThread.Run(() => RemoveParent(), inCreate: true);
                    atReturn = listed.Count;
                    return true;
                });
            t_onMessage = null;
            DestroyWindow(w);
            string what = $"{(count == 1 ? "one controller" : $"{count} controllers")} from the window procedure while the create {(inLockWait ? "waits for the PnP lock behind a removal" : "removes a device")}";
            Check($"DisposeControllersInParallel of {what} -> each callback comes once its controller is gone, all before the create goes on",
                  asked == "answered" && calls == count && early == 0 && there == 0 && atReturn == 0,
                  $"{asked}, {calls} callbacks, {early} before the call returned, {there} with the controller still there, {atReturn} controllers left as the create goes on");
            Check($"{what}: the keys are up when the call returns, and what the callbacks throw later is in the diagnostic log, not in the window procedure",
                  keysDown == 0 && thrown == null && machine.Lines.Any(l => l.Contains("the check's callback", StringComparison.Ordinal)),
                  $"{keysDown} with keys down, {thrown?.GetType().Name ?? "nothing"} thrown");
        }
    }

    /// <summary>What needs a lock that comes before the PnP lock is refused
    /// on a thread that holds the PnP lock.</summary>
    static void RefusedUnderThePnpLock()
    {
        var was = DriverDeploy.Machine;
        var deploys = new NoFastPath();
        DriverDeploy.Machine = deploys;
        string Outcome(Action call)
        {
            try { call(); return "ran"; }
            catch (Exception e) { return e.GetType().Name; }
        }
        try
        {
            string install = "", transport = "", free = "";
            HeldRemoval.Hooked(new HeldRemoval.Machine(holder: false), () =>
            {
                using (DeviceManager.HoldPnpLock())
                {
                    install = Outcome(() => DriverDeploy.Run());
                    transport = Outcome(() => UsbipDriverInstaller.TransportWork.Run(_ => true, null));
                }
                free = Outcome(() => DriverDeploy.Run());
                return true;
            });
            Check("an install of either driver called on a thread that holds the PnP lock is refused before it waits for the deploy or the transport lock, and the deploy is tried once the lock is let go",
                  install == nameof(LockRecursionException) && transport == nameof(LockRecursionException) && free == nameof(NotSupportedException) && deploys.Locks == 1,
                  $"the driver: {install}, the host controller: {transport}, with the lock let go: {free}, {deploys.Locks} take of the deploy lock");
        }
        finally { DriverDeploy.Machine = was; }
    }

    /// <summary>A machine whose driver has to be deployed, and whose deploy
    /// lock ends the deploy there.</summary>
    sealed class NoFastPath : DriverDeploy.DeployMachine
    {
        internal int Locks;
        internal override bool FastPath() => false;
        internal override IDisposable Lock() { Locks++; throw new NotSupportedException("the check deploys nothing"); }
    }

    /// <summary>The clock of waits for another program's hold of the PnP
    /// lock, when a window procedure that runs inside such a wait takes the
    /// lock too. The wait is the runtime's own, on an event the check sets
    /// once the window procedure is done.</summary>
    static void NestedTakeLeavesTheClock()
    {
        IntPtr w = MakeWindow(HWND_MESSAGE);
        using var free = new ManualResetEvent(false);
        long nested = -1;
        t_onMessage = (m, _, _) =>
        {
            if (m != WM_APP) return null;
            long before = DeviceManager.OtherProgramWaitTicks();
            using (DeviceManager.HoldPnpLock()) { }
            nested = DeviceManager.OtherProgramWaitTicks() - before;
            free.Set();
            return 1;
        };
        int depth = 0;
        long from = DeviceManager.OtherProgramWaitTicks(), start = Stopwatch.GetTimestamp();
        DeviceManager.PnpLockHook = () =>
        {
            if (++depth > 1) return new Scope(() => { });
            new Thread(() => SendMessageTimeoutW(w, WM_APP, 0, 0, 0, 30_000, out _)) { IsBackground = true }.Start();
            free.WaitOne(30_000);
            return new Scope(() => { });
        };
        try { using (DeviceManager.HoldPnpLock()) { } }
        finally { DeviceManager.PnpLockHook = null; }
        long counted = DeviceManager.OtherProgramWaitTicks() - from, passed = Stopwatch.GetTimestamp() - start;
        t_onMessage = null;
        DestroyWindow(w);
        Check("STA: a take of the PnP lock the window procedure makes inside a wait for another program's hold leaves that wait's clock alone, which counts no more than the time that passed",
              depth == 2 && nested >= 0 && counted > 0 && counted <= passed,
              $"{depth} takes, {counted * 1000.0 / Stopwatch.Frequency:F1} ms counted in {passed * 1000.0 / Stopwatch.Frequency:F1} ms");
        long after = DeviceManager.OtherProgramWaitTicks();
        Sleep(20);
        Check("and the clock stands still once the wait is over", DeviceManager.OtherProgramWaitTicks() == after);
    }

    /// <summary>Runs <paramref name="called"/> in the window procedure while
    /// this thread holds the lock <paramref name="take"/> takes, inside the
    /// SDK's own wait for hmswd.exe, which a create makes with that lock.
    /// The child here is a ping of two seconds, and the message is sent
    /// 300 ms into it. False when the wait ended without the message.</summary>
    static bool DuringACreatesWait(Func<IDisposable> take, Action called)
    {
        IntPtr w = MakeWindow(HWND_MESSAGE);
        bool waiting = true, ran = false;
        t_onMessage = (m, _, _) =>
        {
            if (m != WM_APP || !waiting) return null;
            ran = true;
            called();
            return 1;
        };
        var ping = new ProcessStartInfo(System.IO.Path.Combine(Environment.SystemDirectory, "PING.EXE"), "-n 3 127.0.0.1")
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true,
        };
        using (take())
        {
            new Thread(() => { Sleep(300); SendMessageTimeoutW(w, WM_APP, 0, 0, 0, 30_000, out _); }) { IsBackground = true }.Start();
            SwdDeviceFactory.Run(ping, "check", "no device", 30_000);
        }
        waiting = false;
        t_onMessage = null;
        DestroyWindow(w);
        return ran;
    }

    /// <summary>A Dispose of another controller, called by the window
    /// procedure while its thread waits for hmswd.exe with the PnP lock
    /// held, which the removal needs too.</summary>
    static void DisposeInsideACreate()
    {
        var machine = new HeldRemoval.Machine(holder: false);
        int here = Environment.CurrentManagedThreadId, ranOn = 0;
        bool seesLock = false, removed = false;
        bool ran = HeldRemoval.Hooked(machine, () => DuringACreatesWait(DeviceManager.HoldPnpLock, () =>
            WindowThread.Run(() =>
            {
                ranOn = Environment.CurrentManagedThreadId;
                seesLock = DeviceManager.PnpGateHeldHere;
                removed = DeviceManager.RemoveDevice(HeldRemoval.Parent, timeoutMs: 2000, fast: false, forceFallbacks: true);
            }, mayFollow: true)));
        Check("STA: a Dispose the window procedure calls while its thread waits inside a create with the PnP lock held removes its device and returns, on that thread, where the removal's own guards see the lock",
              ran && removed && ranOn == here && seesLock,
              $"message handled inside the wait: {ran}, removed: {removed}, on the {(ranOn == here ? "same" : "another")} thread, lock seen: {seesLock}");
    }

    /// <summary>The same for a context with several controllers, whose
    /// Dispose spreads them over the thread pool.</summary>
    static void ContextDisposeInsideACreate()
    {
        var spread = typeof(HMContext).GetMethod("DisposeConcurrently", BindingFlags.Static | BindingFlags.NonPublic)!;
        var controllers = Enumerable.Range(0, 6).Select(_ => (HMController)RuntimeHelpers.GetUninitializedObject(typeof(HMController))).ToArray();
        int here = Environment.CurrentManagedThreadId;
        var threads = new ConcurrentQueue<int>();
        bool ran = HeldRemoval.Hooked(new HeldRemoval.Machine(holder: false), () => DuringACreatesWait(DeviceManager.HoldPnpLock, () =>
            spread.Invoke(null, new object[] { controllers, (Action<HMController>)(_ =>
            {
                Sleep(20);
                using var pnp = DeviceManager.HoldPnpLock();
                threads.Enqueue(Environment.CurrentManagedThreadId);
            }) })));
        Check("STA: a context of six controllers disposed there -> each is removed on that thread, and the Dispose returns",
              ran && threads.Count == 6 && threads.All(t => t == here), $"message handled inside the wait: {ran}, {threads.Count} removed, {threads.Count(t => t == here)} on that thread");
    }

    /// <summary>The full cleanup, which waits for every create of the
    /// program to end, called from inside one.</summary>
    static void CleanupInsideACreate()
    {
        int here = Environment.CurrentManagedThreadId, ranOn = 0;
        Exception? thrown = null;
        bool ran = DuringACreatesWait(CreateGate, () =>
        {
            try
            {
                WindowThread.Run(() =>
                {
                    ranOn = Environment.CurrentManagedThreadId;
                    OwnerSweep.CreateGate.EnterWriteLock();
                    OwnerSweep.CreateGate.ExitWriteLock();
                });
            }
            catch (Exception e) { thrown = e; }
        });
        Check("STA: the full cleanup the window procedure calls while its thread is inside a create, which the cleanup would wait for, is refused at once",
              ran && thrown is LockRecursionException && ranOn == here,
              $"message handled inside the wait: {ran}, {thrown?.GetType().Name ?? "nothing thrown"}, on the {(ranOn == here ? "same" : "another")} thread");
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
    [DllImport("user32.dll", SetLastError = true)] static extern IntPtr SendMessageTimeoutW(IntPtr hwnd, uint msg, IntPtr w, IntPtr l, uint flags, uint ms, out IntPtr result);
    [DllImport("user32.dll")] static extern bool SendNotifyMessageW(IntPtr hwnd, uint msg, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] static extern IntPtr SetTimer(IntPtr hwnd, IntPtr id, uint ms, IntPtr proc);
    [DllImport("user32.dll")] static extern bool KillTimer(IntPtr hwnd, IntPtr id);
    [DllImport("user32.dll")] static extern int IsGUIThread(int convert);
    [DllImport("user32.dll", SetLastError = true)] static extern IntPtr RegisterDeviceNotificationW(IntPtr recipient, ref DEV_BROADCAST_HANDLE filter, uint flags);
    [DllImport("user32.dll")] static extern bool UnregisterDeviceNotification(IntPtr handle);
}
