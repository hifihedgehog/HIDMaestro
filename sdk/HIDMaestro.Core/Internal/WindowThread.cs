using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Threading;

namespace HIDMaestro.Internal;

/// <summary>
/// Lets a thread that owns a window call what removes devices. Windows asks
/// a program that registered a handle to a device with
/// RegisterDeviceNotification, and named a window, by sending that window
/// WM_DEVICECHANGE with DBT_DEVICEQUERYREMOVE, and "any application can deny
/// this request" (Learn), so the removal waits for the window's answer. A
/// thread blocked inside Dispose runs no window procedure. So on a thread
/// that owns a window the removal runs on a thread of its own, and the
/// caller waits for its end while it answers sent messages.
///
/// <para>Windows asks where the SDK does: DeviceManager.QueryRemoveSubtree,
/// for a device under ROOT, as a digitizer's is and every one of an older
/// release was. A software device's close asks no program.</para>
///
/// <para>Sent messages alone: PeekMessage with PM_QS_SENDMESSAGE and
/// PM_NOREMOVE dispatches them and takes nothing out of the queue, so no
/// posted message, input, timer or paint of the program runs inside its
/// call. They wait in the queue, as they did behind a blocked thread.</para>
///
/// <para>A thread with no window makes the call itself.</para>
///
/// <para>An answered message runs the program's window procedure, which may
/// call the SDK again on this thread. A Dispose it calls is handed to the
/// wait in progress and has ended when the outermost call returns
/// (mayFollow of <see cref="Run"/>), since waiting for it
/// inside the window procedure would hold back the very answer the first
/// removal waits for. If any other call needs the PnP lock the first removal
/// holds, it waits until Windows stops waiting for the window's answer, and
/// then both go on.</para>
///
/// <para>The window procedure can also run while its thread holds one of the
/// SDK's locks. On a thread of a single-threaded apartment the runtime's own
/// waits (WaitHandle, Monitor, Thread.Join) dispatch sent messages, and a
/// create makes such waits with the PnP lock held, as the one for hmswd.exe.
/// A removal on another thread would wait for that lock, and this thread for
/// the removal, for good. So a call made while the calling thread holds a
/// lock of the SDK's (<see cref="HoldsLock"/>) runs in place, where the
/// locks are the thread's own to take again, and where a guard against one
/// of them, as Usbip.UsbipRemoval.Remove has, sees it held. Windows' question
/// to a window of the thread then waits until Windows gives up on it.</para>
///
/// <para>So no lock is held across the wait, but for one. A create removes
/// what a closed program left of its identity, the prior life of its parent
/// and what it made itself before it failed, all while it holds the read side
/// of OwnerSweep.CreateGate. No removal of a controller's devices takes that
/// gate, nor does a Dispose that follows one, so those run on the other
/// thread too (inCreate of <see cref="Run"/>). They must not begin to take
/// it, not even for reading: a writer that waits for the create lets no new
/// reader in.</para>
///
/// <para>A create also waits for the PnP lock itself, behind a removal on
/// another thread or in another program, and Windows can be asking a window
/// of this thread about that removal's device. The runtime's waits answer in a
/// single-threaded apartment alone, so on any other thread that owns a window
/// that wait answers sent messages too (DeviceManager.TakePnpLock,
/// <see cref="WaitOne"/>). A Dispose the window procedure calls there would
/// wait for the same lock, so it returns at once and runs when the wait is
/// over, with the lock let go for it (<see cref="LockWait"/>).</para>
///
/// <para>What a removal counts on its thread for its caller, as
/// DeviceManager.RemovalsLeftHere, is on the calling thread once the call
/// returns (DeviceManager.RemovalTally).</para>
/// </summary>
internal static unsafe partial class WindowThread
{
    /// <summary>The outermost wait in progress on this thread, or
    /// null.</summary>
    [ThreadStatic] private static Removal? t_outermost;

    /// <summary>True when the calling thread is inside such a wait, or
    /// answers messages in its wait for the PnP lock, as a window procedure
    /// that either wait runs is. A call with mayFollow
    /// (<see cref="Run"/>) is put off there.</summary>
    internal static bool WaitsHere => t_outermost != null || PutsOffHere;

    // What a window procedure calls inside a wait for the PnP lock runs after
    // it where this thread answers itself, and in place otherwise.
    private static bool PutsOffHere => t_awaitsPnpLock && AnswersItself();

    /// <summary>The locks this thread holds that no other test of
    /// <see cref="HoldsLock"/> sees: the deploy lock, the registry ledger's
    /// and those of a WinUSB bind.</summary>
    [ThreadStatic] private static int t_locks;

    /// <summary>This thread took a lock that another thread's removal can
    /// wait for. <see cref="LockReleased"/> follows on the same
    /// thread.</summary>
    internal static void LockTaken() => t_locks++;

    /// <inheritdoc cref="LockTaken"/>
    internal static void LockReleased() => t_locks--;

    /// <summary>True while the calling thread holds a lock of the SDK's that
    /// a call on another thread would wait for. The create gate's read side
    /// covers a create from its lease to its last write, with every lock it
    /// takes and every wait it makes in between.</summary>
    /// <param name="inCreate">True for a create's own removal, which the
    /// read side of the create gate does not hold back.</param>
    internal static bool HoldsLock(bool inCreate = false) =>
        t_locks != 0
        || DeviceManager.PnpGateHeldHere
        || OwnerSweep.CreateGate.IsWriteLockHeld
        || (!inCreate && OwnerSweep.CreateGate.IsReadLockHeld)
        || Usbip.UsbipDriverInstaller.InstallLockHeldHere
        || Usbip.UsbipDriverInstaller.TransportLockHeldHere
        || DriverBuilder.ExtractLockHeldHere
        || Uninstall.RemovalGate.HeldHere;

    /// <summary>True while this thread waits for the PnP lock
    /// (<see cref="LockWait"/>), and the disposes that run once it has
    /// it.</summary>
    [ThreadStatic] private static bool t_awaitsPnpLock;
    [ThreadStatic] private static Queue<Action>? t_afterPnpLock;

    /// <summary>Makes every call run in place, as it did before this class,
    /// for a probe that times both ways in one run.</summary>
    internal static bool InPlaceForTest;

    /// <summary>How often a wait has woken for something other than the end
    /// of its removal, for the offline check.</summary>
    internal static long Wakes;

    /// <summary>Runs <paramref name="removal"/> to its end: on this thread
    /// when it owns no window or holds a lock of the SDK's, else on a thread
    /// of its own while this one answers sent messages. What it throws
    /// arrives here with its own stack.</summary>
    /// <param name="removal">The work. It runs once.</param>
    /// <param name="mayFollow">True for a call that returns nothing: made
    /// from a window procedure that runs inside another call's wait on this
    /// thread, it returns at once and its work runs right after that call's,
    /// before that call returns. An exception it throws then goes to the
    /// diag log, since its caller is gone. The same holds inside a wait for
    /// the PnP lock in which this thread answers messages itself
    /// (<see cref="LockWait"/>). False once the process is exiting, when the
    /// outer call may never return.</param>
    /// <param name="inCreate">True for a create's own removal, made with the
    /// read side of the create gate held and no other lock.</param>
    internal static void Run(Action removal, bool mayFollow = false, bool inCreate = false)
    {
        if (mayFollow && !ProcessExitSignal.Raised)
        {
            if (t_outermost is { } outer && outer.TryFollow(removal)) return;
            if (PutsOffHere)
            {
                (t_afterPnpLock ??= new()).Enqueue(removal);
                return;
            }
        }
        if (InPlaceForTest || HoldsLock(inCreate) || !OwnsWindow())
        {
            // To its end, the disposes it calls included, whatever this
            // thread was waiting for.
            bool awaits = t_awaitsPnpLock;
            t_awaitsPnpLock = false;
            try { removal(); }
            finally { t_awaitsPnpLock = awaits; }
            return;
        }
        new Removal(removal).RunAndWait();
    }

    // ── This thread's wait for the PnP lock ──

    /// <summary>One wait of this thread for the PnP lock. Its holder can be a
    /// removal that waits for the answer of a window of this thread. So where
    /// this thread answers itself (<see cref="AnswersItself"/>), a Dispose
    /// the window procedure calls is left for the wait's end, as one inside
    /// <see cref="Run"/>'s wait is. In a single-threaded apartment it runs in
    /// place, in the runtime's wait.</summary>
    internal readonly struct LockWait
    {
        private readonly bool _outer;
        private readonly Queue<Action>? _outerDisposes;

        private LockWait(bool outer, Queue<Action>? outerDisposes) => (_outer, _outerDisposes) = (outer, outerDisposes);

        internal static LockWait Begin()
        {
            var wait = new LockWait(t_awaitsPnpLock, t_afterPnpLock);
            t_awaitsPnpLock = true;
            t_afterPnpLock = null;
            return wait;
        }

        /// <summary>Ends the wait. What it returns goes to
        /// <see cref="RunDisposes"/> once the lock is let go, and is null when
        /// no window procedure called a Dispose.</summary>
        internal Queue<Action>? End()
        {
            var disposes = t_afterPnpLock;
            t_awaitsPnpLock = _outer;
            t_afterPnpLock = _outerDisposes;
            return disposes;
        }
    }

    /// <summary>Runs the disposes a wait for the PnP lock left behind, with
    /// that lock let go. A Dispose takes the create gate no more than a
    /// create's own removal does, so each runs as one (inCreate of
    /// <see cref="Run"/>). What it counts is its own, not the count of the
    /// call that waited.</summary>
    internal static void RunDisposes(Queue<Action> disposes)
    {
        var (awaits, after, tally) = (t_awaitsPnpLock, t_afterPnpLock, DeviceManager.RemovalTally.Here);
        t_awaitsPnpLock = false;
        t_afterPnpLock = null;
        try
        {
            while (disposes.TryDequeue(out var next))
            {
                try { Run(next, inCreate: true); }
                catch (Exception e) { LogFollower(e); }
            }
        }
        finally
        {
            t_awaitsPnpLock = awaits;
            t_afterPnpLock = after;
            DeviceManager.RemovalTally.Here = tally;
        }
    }

    private static void LogFollower(Exception e) =>
        DeviceOrchestrator.LogDiag($"    a dispose a window procedure called inside another call's wait failed: {e.GetType().Name}: {e.Message}");

    /// <summary>True when this thread has to answer its windows' messages
    /// itself while it waits: it owns a window, and is not in a
    /// single-threaded apartment, where the runtime's own waits dispatch
    /// them.</summary>
    internal static bool AnswersItself() =>
        Thread.CurrentThread.GetApartmentState() != ApartmentState.STA && OwnsWindow();

    /// <summary>Dispatches the messages sent to this thread's windows and
    /// takes nothing out of its queue.</summary>
    internal static void Answer() => PeekMessageW(out _, IntPtr.Zero, 0, 0, PM_NOREMOVE | PM_QS_SENDMESSAGE);

    /// <summary>Mutex.WaitOne, which answers sent messages meanwhile on a
    /// thread that has to do so itself (<see cref="AnswersItself"/>). A free
    /// mutex is taken before anything is asked about the thread. An abandoned
    /// one is taken, with or without WaitOne's exception.</summary>
    internal static bool WaitOne(Mutex mutex, int timeoutMs)
    {
        if (mutex.WaitOne(0)) return true;
        if (timeoutMs == 0) return false;
        if (!AnswersItself()) return mutex.WaitOne(timeoutMs);
        uint r = AwaitAnswering(mutex.SafeWaitHandle.DangerousGetHandle(), timeoutMs);
        GC.KeepAlive(mutex);
        return r switch
        {
            WAIT_OBJECT_0 or WAIT_ABANDONED_0 => true,
            WAIT_TIMEOUT => false,
            // A wait Windows refused goes on without messages.
            _ => mutex.WaitOne(timeoutMs),
        };
    }

    /// <summary>Waits for <paramref name="handle"/> and answers sent messages
    /// meanwhile. Returns what the wait for it returned: WAIT_OBJECT_0,
    /// WAIT_ABANDONED_0, WAIT_TIMEOUT once <paramref name="timeoutMs"/>, which
    /// may be Timeout.Infinite, has passed in full, or another value when
    /// Windows refused the wait.</summary>
    private static uint AwaitAnswering(IntPtr handle, int timeoutMs)
    {
        long freq = Stopwatch.Frequency;
        long until = timeoutMs == Timeout.Infinite ? long.MaxValue : Stopwatch.GetTimestamp() + timeoutMs * freq / 1000;
        // Sent before this wait, and perhaps seen by a GetQueueStatus of the
        // program's, which a wait for new input would not return for.
        Answer();
        int quick = 0;
        long since = Environment.TickCount64;
        while (true)
        {
            uint left = Infinite;
            if (timeoutMs != Timeout.Infinite)
                left = (uint)Math.Clamp(((until - Stopwatch.GetTimestamp()) * 1000 + freq - 1) / freq, 0, int.MaxValue);
            uint r = MsgWaitForMultipleObjectsEx(1, &handle, left, QS_SENDMESSAGE, MWMO_INPUTAVAILABLE);
            // A wait can return a timer tick before its time.
            if (r == WAIT_TIMEOUT && left != 0) continue;
            if (r != WAIT_OBJECT_0 + 1) return r;
            Interlocked.Increment(ref Wakes);
            Answer();
            // The wait also returns for a system event no sent message goes
            // with (Learn), and PeekMessage limited to sent messages may leave
            // that one pending. A hundred returns within 100 ms put a
            // millisecond between the next ones, so no such event keeps a core
            // busy.
            if (++quick < 100) continue;
            long now = Environment.TickCount64;
            if (now - since < 100)
            {
                r = WaitForSingleObject(handle, 1);
                if (r is WAIT_OBJECT_0 or WAIT_ABANDONED_0) return r;
            }
            else quick = 0;
            since = now;
        }
    }

    private sealed class Removal(Action first)
    {
        private readonly Queue<Action> _following = new();
        private readonly ManualResetEvent _ended = new(false);
        private readonly DeviceManager.RemovalTally _before = DeviceManager.RemovalTally.Here;
        private DeviceManager.RemovalTally _after;
        private ExceptionDispatchInfo? _failure;
        private bool _closed;

        /// <summary>Queues work behind this removal. False once its thread
        /// has taken the last of it.</summary>
        internal bool TryFollow(Action next)
        {
            lock (_following)
            {
                if (_closed) return false;
                _following.Enqueue(next);
                return true;
            }
        }

        internal void RunAndWait()
        {
            // A thread of its own, not the pool's: a pool whose threads a
            // program keeps busy would hold the removal back. It carries the
            // caller's execution context.
            var worker = new Thread(Work) { IsBackground = true, Name = "HMRemoval" };
            try { worker.Start(); }
            catch (Exception e) when (e is OutOfMemoryException or ThreadStartException)
            {
                // Nothing has run yet, so the call runs in place.
                first();
                return;
            }
            bool outermost = t_outermost == null;
            if (outermost) t_outermost = this;
            try { AwaitEnd(); }
            finally
            {
                if (outermost) t_outermost = null;
                _ended.Dispose();
                DeviceManager.RemovalTally.Add(_before, _after);
            }
            _failure?.Throw();
        }

        private void Work()
        {
            DeviceManager.RemovalTally.Here = _before;
            try { first(); }
            catch (Exception e) { _failure = ExceptionDispatchInfo.Capture(e); }
            // Before the disposes that follow, which are other calls'.
            _after = DeviceManager.RemovalTally.Here;
            while (true)
            {
                Action next;
                lock (_following)
                {
                    if (_following.Count == 0)
                    {
                        _closed = true;
                        break;
                    }
                    next = _following.Dequeue();
                }
                try { next(); }
                catch (Exception e) { LogFollower(e); }
            }
            _ended.Set();
        }

        /// <summary>Waits for the thread's end and answers sent messages
        /// meanwhile. An exception a window procedure lets out of
        /// PeekMessage leaves only once the removal has ended.</summary>
        private void AwaitEnd()
        {
            IntPtr ended = _ended.SafeWaitHandle.DangerousGetHandle();
            bool done = false;
            try { done = AwaitAnswering(ended, Timeout.Infinite) == WAIT_OBJECT_0; }
            finally
            {
                // A wait Windows refused goes on without messages.
                if (!done) WaitForSingleObject(ended, Infinite);
            }
        }
    }

    // ── Whether this thread owns a window ──

    private struct Search { public uint Thread; public int Found; }

    /// <summary>True when the calling thread owns a window of any kind: a
    /// top-level one, a message-only one, as SDL's and COM's are, or a child
    /// of another thread's. Loads nothing: in a process without user32.dll
    /// no thread owns one, nor does a thread that never called it.</summary>
    internal static bool OwnsWindow()
    {
        if (GetModuleHandleW("user32.dll") == IntPtr.Zero || IsGUIThread(0) == 0) return false;
        var search = new Search { Thread = GetCurrentThreadId() };
        EnumThreadWindows(search.Thread, &Match, &search);
        if (search.Found != 0) return true;
        if (OwnsMessageOnlyWindow(search.Thread)) return true;
        EnumChildWindows(GetDesktopWindow(), &Match, &search);
        return search.Found != 0;
    }

    /// <summary>No enumeration lists message-only windows (Learn), so they
    /// are walked with FindWindowEx. A window destroyed under the walk ends
    /// it, and it starts again. A walk that never gets through counts as an
    /// owner, which costs a thread and nothing else.</summary>
    private static bool OwnsMessageOnlyWindow(uint thread)
    {
        for (int pass = 0; pass < 8; pass++)
        {
            IntPtr window = IntPtr.Zero;
            for (int i = 0; i < 100_000; i++)
            {
                window = FindWindowExW(HWND_MESSAGE, window, IntPtr.Zero, IntPtr.Zero);
                if (window == IntPtr.Zero) break;
                if (GetWindowThreadProcessId(window, IntPtr.Zero) == thread) return true;
            }
            if (window == IntPtr.Zero && Marshal.GetLastPInvokeError() != ERROR_INVALID_WINDOW_HANDLE) return false;
        }
        return true;
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvStdcall) })]
    private static int Match(IntPtr window, Search* search)
    {
        if (GetWindowThreadProcessId(window, IntPtr.Zero) != search->Thread) return 1;
        search->Found = 1;
        return 0;
    }

    private const uint Infinite = 0xFFFFFFFF, WAIT_OBJECT_0 = 0, WAIT_ABANDONED_0 = 0x80, WAIT_TIMEOUT = 0x102;
    private const uint QS_SENDMESSAGE = 0x0040, MWMO_INPUTAVAILABLE = 0x0004;
    private const uint PM_NOREMOVE = 0x0000, PM_QS_SENDMESSAGE = QS_SENDMESSAGE << 16;
    private const int ERROR_INVALID_WINDOW_HANDLE = 1400;
    private static readonly IntPtr HWND_MESSAGE = -3;

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public IntPtr Window;
        public uint Message;
        public UIntPtr WParam;
        public IntPtr LParam;
        public uint Time;
        public int X, Y;
    }

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial IntPtr GetModuleHandleW(string name);

    [LibraryImport("kernel32.dll")]
    private static partial uint GetCurrentThreadId();

    [LibraryImport("kernel32.dll")]
    private static partial uint WaitForSingleObject(IntPtr handle, uint milliseconds);

    [LibraryImport("user32.dll")]
    private static partial int IsGUIThread(int convert);

    [LibraryImport("user32.dll")]
    private static partial uint MsgWaitForMultipleObjectsEx(uint count, IntPtr* handles, uint milliseconds, uint wakeMask, uint flags);

    [LibraryImport("user32.dll")]
    private static partial int PeekMessageW(out MSG message, IntPtr window, uint filterMin, uint filterMax, uint remove);

    [LibraryImport("user32.dll")]
    private static partial int EnumThreadWindows(uint thread, delegate* unmanaged[Stdcall]<IntPtr, Search*, int> callback, Search* search);

    [LibraryImport("user32.dll")]
    private static partial int EnumChildWindows(IntPtr parent, delegate* unmanaged[Stdcall]<IntPtr, Search*, int> callback, Search* search);

    [LibraryImport("user32.dll")]
    private static partial IntPtr GetDesktopWindow();

    [LibraryImport("user32.dll", SetLastError = true)]
    private static partial IntPtr FindWindowExW(IntPtr parent, IntPtr after, IntPtr className, IntPtr windowName);

    [LibraryImport("user32.dll")]
    private static partial uint GetWindowThreadProcessId(IntPtr window, IntPtr processId);
}
