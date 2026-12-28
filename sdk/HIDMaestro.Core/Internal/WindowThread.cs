using System;
using System.Collections.Generic;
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
/// <para>What a removal counts on its thread for its caller, as
/// DeviceManager.RemovalsLeftHere, is on the calling thread once the call
/// returns (DeviceManager.RemovalTally).</para>
/// </summary>
internal static unsafe partial class WindowThread
{
    /// <summary>The outermost wait in progress on this thread, or
    /// null.</summary>
    [ThreadStatic] private static Removal? t_outermost;

    /// <summary>True when the calling thread is inside such a wait, as a
    /// window procedure that the wait runs is.</summary>
    internal static bool WaitsHere => t_outermost != null;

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
    /// diag log, since its caller is gone. False once the process is
    /// exiting, when the outer call may never return.</param>
    /// <param name="inCreate">True for a create's own removal, made with the
    /// read side of the create gate held and no other lock.</param>
    internal static void Run(Action removal, bool mayFollow = false, bool inCreate = false)
    {
        if (mayFollow && t_outermost is { } outer && !ProcessExitSignal.Raised && outer.TryFollow(removal)) return;
        if (InPlaceForTest || HoldsLock(inCreate) || !OwnsWindow())
        {
            removal();
            return;
        }
        new Removal(removal).RunAndWait();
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
                catch (Exception e) { DeviceOrchestrator.LogDiag($"    a dispose a window procedure called inside another call's wait failed: {e.GetType().Name}: {e.Message}"); }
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
            try
            {
                // Sent before this wait, and perhaps seen by a GetQueueStatus
                // of the program's, which a wait for new input would not
                // return for.
                Answer();
                int quick = 0;
                long since = Environment.TickCount64;
                while (!done)
                {
                    uint r = MsgWaitForMultipleObjectsEx(1, &ended, Infinite, QS_SENDMESSAGE, MWMO_INPUTAVAILABLE);
                    if (r != WAIT_OBJECT_0 + 1)
                    {
                        // The end, or a wait Windows refused, which the
                        // finally below waits out without messages.
                        done = r == WAIT_OBJECT_0;
                        break;
                    }
                    Interlocked.Increment(ref Wakes);
                    Answer();
                    // The wait also returns for a system event no sent
                    // message goes with (Learn), and PeekMessage limited to
                    // sent messages may leave that one pending. A hundred
                    // returns within 100 ms put a millisecond between the
                    // next ones, so no such event keeps a core busy.
                    if (++quick < 100) continue;
                    long now = Environment.TickCount64;
                    if (now - since < 100) done = WaitForSingleObject(ended, 1) == WAIT_OBJECT_0;
                    else quick = 0;
                    since = now;
                }
            }
            finally
            {
                if (!done) WaitForSingleObject(ended, Infinite);
            }
        }

        private static void Answer() => PeekMessageW(out _, IntPtr.Zero, 0, 0, PM_NOREMOVE | PM_QS_SENDMESSAGE);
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

    private const uint Infinite = 0xFFFFFFFF, WAIT_OBJECT_0 = 0;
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
