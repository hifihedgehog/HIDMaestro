using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace HIDMaestro.Internal.Usbip;

/// <summary>Lets go of the keys and buttons this process's USB/IP
/// keyboards, mice, touch devices and pens hold when it ends without
/// disposing them. The UMDF2 driver does that for a device of its own
/// (driver.c, OwnerGone). A USB/IP device lives in this process: Windows
/// closes its connection when the process ends, the host controller unplugs
/// it, and a key it held stays down.
///
/// <para>hmswd.exe holds a second descriptor of each such connection
/// (<c>WSADuplicateSocketW</c>), so the device outlives the process for as
/// long as the release takes. Once the process handle is signaled, it
/// answers the reads the host has out with the release reports, waits until
/// the host has taken them and closes the connection (hmswd.c, "Release on
/// exit"). What it needs for that is in one unnamed section: for each
/// device the connection, the reads that wait and the release
/// reports.</para>
///
/// <para>One helper serves all of the process's devices. It starts with the
/// first and ends with the last. The section stays mapped for the life of
/// the process, so a thread that ends late never writes to unmapped
/// memory.</para></summary>
internal static unsafe partial class UsbipReleaseHelper
{
    // The section, as hmswd.c lays it out (HOLD_*).
    private const int Magic = 0x484D5248;
    private const int Slots = 32;
    private const int SlotAt = 4096;
    private const int SlotSize = 0x13000;
    private const int Reads = 16;
    private const int HeadHelperPid = 4, HeadHelperEpoch = 8, HeadEndEpoch = 12;
    private const int SlotWant = 0, SlotHave = 4, SlotPartial = 8, SlotEndpoint = 12, SlotSide = 16, SlotReads = 32, SlotSocket = 160;
    // In a read's length: its answer was about to go out.
    private const int ReadAnswering = int.MinValue;
    private const int ReleaseAt = 1024, ReleaseCap = 0x9000, FrameMax = 1024;
    /// <summary>The most frames one release set holds, which fit
    /// <see cref="ReleaseCap"/> at <see cref="FrameMax"/> bytes
    /// each.</summary>
    private const int FramesMax = 32;

    private static readonly object s_lock = new();
    private static readonly bool[] s_taken = new bool[Slots];
    private static byte* s_view;
    private static IntPtr s_section, s_changed, s_ready;
    private static int s_users;
    private static int s_epoch;
    // Whether the helper of s_epoch was started and not told to end, and a
    // handle to it once it has reported in.
    private static bool s_running;
    private static IntPtr s_helper;
    // The epoch whose start failed.
    private static int s_failed;

    /// <summary>A slot for one device whose reports leave on
    /// <paramref name="endpoint"/>, or null when there is none: no section,
    /// or 32 such devices already, more than the host controller has ports.
    /// Starts the helper, off this thread, when it is the first.</summary>
    internal static Slot? Rent(int endpoint)
    {
        lock (s_lock)
        {
            if (!EnsureSection()) return null;
            int i = Array.IndexOf(s_taken, false);
            if (i < 0) return null;
            s_taken[i] = true;
            byte* s = s_view + SlotAt + (nint)i * SlotSize;
            Int(s, SlotPartial) = 0;
            Int(s, SlotEndpoint) = endpoint & 0x0F;
            Int(s, SlotSide) = 0;
            Int(s, ReleaseAt) = 0;
            Int(s, ReleaseAt + ReleaseCap) = 0;
            new Span<byte>(s + SlotReads, Reads * 8).Clear();
            s_users++;
            if (!s_running)
            {
                s_running = true;
                int epoch = ++s_epoch;
                Off(() => Start(epoch));
            }
            return new Slot(i, s, s_epoch);
        }
    }

    private static void Return(int slot)
    {
        lock (s_lock)
        {
            s_taken[slot] = false;
            if (--s_users == 0) TellEnd();
        }
    }

    // Caller holds s_lock.
    private static void TellEnd()
    {
        if (!s_running) return;
        s_running = false;
        Volatile.Write(ref Int(s_view, HeadEndEpoch), s_epoch);
        SetEvent(s_changed);
    }

    /// <summary>End the helper and wait until it has ended, for a full
    /// removal, which has removed every device and deletes hmswd.exe
    /// next. A device created after it gets a new one.</summary>
    internal static void End()
    {
        IntPtr helper;
        lock (s_lock)
        {
            TellEnd();
            (helper, s_helper) = (s_helper, IntPtr.Zero);
        }
        if (helper == IntPtr.Zero) return;
        WaitForSingleObject(helper, (uint)TimeoutScale.Apply(5000));
        CloseHandle(helper);
        // A connection handed to that helper means nothing to the next.
        lock (s_lock)
            for (int i = 0; !s_running && i < Slots; i++)
            {
                byte* s = s_view + SlotAt + (nint)i * SlotSize;
                Volatile.Write(ref Int(s, SlotWant), 0);
                Volatile.Write(ref Int(s, SlotHave), 0);
            }
    }

    /// <summary>The process ID of the last helper that reported in, 0 before
    /// the first.</summary>
    internal static int HelperPid => s_view == null ? 0 : Volatile.Read(ref Int(s_view, HeadHelperPid));

    /// <summary>Whether the helper has ended although it was not told to,
    /// as when someone ends it in Task Manager. Nothing lets go of the
    /// program's keys then.</summary>
    internal static bool Lost
    {
        get { lock (s_lock) return s_running && s_helper != IntPtr.Zero && WaitForSingleObject(s_helper, 0) == 0; }
    }

    private static ref int Int(byte* at, int offset) => ref *(int*)(at + offset);

    // Threads of their own: a create waits for both (AwaitArmed), and a
    // program that creates on every pool thread it has would wait for a pool
    // thread that never comes free.
    private static void Off(Action work) =>
        new Thread(() => work()) { IsBackground = true, Name = "HMUsbipRelease" }.Start();

    private static bool EnsureSection()
    {
        if (s_view != null) return true;
        IntPtr section = CreateFileMappingW(new IntPtr(-1), IntPtr.Zero, PAGE_READWRITE, 0, SlotAt + Slots * SlotSize, IntPtr.Zero);
        IntPtr changed = CreateEventW(IntPtr.Zero, 0, 0, IntPtr.Zero), ready = CreateEventW(IntPtr.Zero, 0, 0, IntPtr.Zero);
        byte* view = section == IntPtr.Zero ? null : (byte*)MapViewOfFile(section, FILE_MAP_WRITE, 0, 0, 0);
        if (view == null || changed == IntPtr.Zero || ready == IntPtr.Zero)
        {
            DeviceOrchestrator.LogDiag($"usbip release on exit: no section or event, error {Marshal.GetLastPInvokeError()}");
            if (view != null) UnmapViewOfFile((IntPtr)view);
            foreach (var h in new[] { section, changed, ready }) if (h != IntPtr.Zero) CloseHandle(h);
            return false;
        }
        Int(view, 0) = Magic;
        (s_section, s_changed, s_ready) = (section, changed, ready);
        s_view = view;
        return true;
    }

    /// <summary>Start the helper. It runs detached, with no window and no
    /// console, and inherits four handles and nothing else, so it holds no
    /// pipe or file of this process open.</summary>
    private static void Start(int epoch)
    {
        IntPtr self = GetCurrentProcess();
        var handles = stackalloc IntPtr[4];
        new Span<IntPtr>(handles, 4).Clear();
        try
        {
            // Held until the helper runs: "release" starts the same file
            // again.
            using var pin = SwdDeviceFactory.PinHelper(out string path);
            if (DuplicateHandle(self, s_section, self, out handles[0], 0, 1, DUPLICATE_SAME_ACCESS) == 0
                || DuplicateHandle(self, s_changed, self, out handles[1], 0, 1, DUPLICATE_SAME_ACCESS) == 0
                || DuplicateHandle(self, s_ready, self, out handles[2], 0, 1, DUPLICATE_SAME_ACCESS) == 0
                || DuplicateHandle(self, self, self, out handles[3], SYNCHRONIZE, 1, 0) == 0)
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError());
            string line = $"\"{path}\" release {handles[0]:x} {handles[1]:x} {handles[2]:x} {handles[3]:x} {epoch}";
            // Out of this process's job when the job allows it: one that ends
            // its processes with it would end the helper first.
            int error = Run(path, line, handles, CREATE_BREAKAWAY_FROM_JOB);
            if (error == ERROR_ACCESS_DENIED) error = Run(path, line, handles, 0);
            if (error != 0) throw new System.ComponentModel.Win32Exception(error);
            int pid = AwaitHelper(epoch, TimeoutScale.Apply(5000));
            if (pid == 0) throw new TimeoutException("it did not report in");
            IntPtr helper = OpenProcess(SYNCHRONIZE, 0, (uint)pid);
            lock (s_lock) (helper, s_helper) = (s_helper, helper);
            if (helper != IntPtr.Zero) CloseHandle(helper);
        }
        catch (Exception e)
        {
            // The devices work without it. ReleasesOnConsumerExit is false.
            DeviceOrchestrator.LogDiag($"usbip release on exit: hmswd.exe did not start: {e.GetType().Name}: {e.Message}");
            Volatile.Write(ref s_failed, epoch);
        }
        finally
        {
            for (int i = 0; i < 4; i++) if (handles[i] != IntPtr.Zero) CloseHandle(handles[i]);
        }
    }

    private static int Run(string path, string line, IntPtr* handles, uint flags)
    {
        nuint size = 0;
        InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref size);
        IntPtr list = Marshal.AllocHGlobal((nint)size);
        try
        {
            if (InitializeProcThreadAttributeList(list, 1, 0, ref size) == 0) return Marshal.GetLastPInvokeError();
            var start = new STARTUPINFOEXW { cb = sizeof(STARTUPINFOEXW), lpAttributeList = list };
            char[] writable = (line + '\0').ToCharArray();
            fixed (char* command = writable)
            {
                if (UpdateProcThreadAttribute(list, 0, PROC_THREAD_ATTRIBUTE_HANDLE_LIST, handles, (nuint)(4 * sizeof(IntPtr)), IntPtr.Zero, IntPtr.Zero) == 0
                    || CreateProcessW(path, command, IntPtr.Zero, IntPtr.Zero, 1, DETACHED_PROCESS | EXTENDED_STARTUPINFO_PRESENT | flags,
                                      IntPtr.Zero, Environment.SystemDirectory, ref start, out PROCESS_INFORMATION started) == 0)
                    return Marshal.GetLastPInvokeError();
                CloseHandle(started.hThread);
                CloseHandle(started.hProcess);
            }
            return 0;
        }
        finally { Marshal.FreeHGlobal(list); }
    }

    /// <summary>The helper's process ID once the one of
    /// <paramref name="epoch"/> waits, or 0 when it did not start or did not
    /// report in within <paramref name="ms"/>.</summary>
    private static int AwaitHelper(int epoch, int ms) =>
        Until(() => Volatile.Read(ref Int(s_view, HeadHelperEpoch)) == epoch || Volatile.Read(ref s_failed) == epoch, ms)
        && Volatile.Read(ref s_failed) != epoch ? Volatile.Read(ref Int(s_view, HeadHelperPid)) : 0;

    /// <summary>Wait for a state the helper writes before it signals. The
    /// event wakes one of the threads that wait, so each looks again every
    /// 10 ms. With <paramref name="ask"/> the helper is signaled again each
    /// time: a helper that is about to end can have taken the first
    /// signal.</summary>
    private static bool Until(Func<bool> state, int ms, bool ask = false)
    {
        long end = Environment.TickCount64 + ms;
        while (!state())
        {
            if (Environment.TickCount64 >= end) return state();
            uint woke = WaitForSingleObject(s_ready, 10);
            if (woke == uint.MaxValue) Thread.Sleep(1);
            if (woke != 0 && ask) SetEvent(s_changed);
        }
        return true;
    }

    /// <summary>One device's part of the section.</summary>
    internal sealed class Slot
    {
        private readonly int _number;
        private readonly byte* _s;
        private readonly int _epoch;
        private readonly object _gate = new();
        private readonly ManualResetEventSlim _settled = new();
        private UsbipServer.Connection? _connection;
        private int _handed;
        private bool _returned;

        internal Slot(int number, byte* at, int epoch)
        {
            _number = number;
            _s = at;
            _epoch = epoch;
        }

        /// <summary>Whether the helper holds the device's
        /// connection.</summary>
        internal bool Armed { get; private set; }

        /// <summary>Wait until the first connection is handed over or could
        /// not be, for up to <paramref name="ms"/>.</summary>
        internal bool AwaitArmed(int ms)
        {
            _settled.Wait(ms);
            return Armed;
        }

        /// <summary>The device is imported on <paramref name="connection"/>.
        /// The helper takes it off this thread, which has the import to
        /// answer. <paramref name="changed"/> gets the outcome.</summary>
        internal void Take(UsbipServer.Connection connection, Action<bool> changed)
        {
            lock (_gate)
            {
                if (_returned) return;
                _connection = connection;
            }
            Off(() =>
            {
                int pid = AwaitHelper(_epoch, TimeoutScale.Apply(6000));
                lock (_gate)
                {
                    if (_returned || _connection != connection) return;
                    if (pid != 0 && connection.DuplicateFor(pid, _s + SlotSocket))
                    {
                        int handed = _handed = _handed == int.MaxValue ? 1 : _handed + 1;
                        Volatile.Write(ref Int(_s, SlotWant), handed);
                        SetEvent(s_changed);
                        Until(() => Volatile.Read(ref Int(_s, SlotHave)) is var have && (have == handed || have == -1), TimeoutScale.Apply(1000), ask: true);
                        Armed = Volatile.Read(ref Int(_s, SlotHave)) == handed;
                    }
                    if (!Armed) DeviceOrchestrator.LogDiag($"usbip release on exit: hmswd.exe does not hold the connection of slot {_number}");
                    changed(Armed);
                    _settled.Set();
                }
            });
        }

        /// <summary><paramref name="connection"/> has ended, and its reads
        /// with it.</summary>
        internal void Drop(UsbipServer.Connection connection, Action<bool> changed)
        {
            lock (_gate)
            {
                if (_returned || _connection != connection) return;
                LetGo();
                changed(false);
            }
        }

        // Caller holds _gate.
        private void LetGo()
        {
            _connection = null;
            Armed = false;
            if (Volatile.Read(ref Int(_s, SlotWant)) != 0)
            {
                Volatile.Write(ref Int(_s, SlotWant), 0);
                SetEvent(s_changed);
                // The next device in the slot starts from an empty one.
                Until(() => Volatile.Read(ref Int(_s, SlotHave)) is 0 or -1, TimeoutScale.Apply(250), ask: true);
            }
            ClearReads();
            Int(_s, SlotPartial) = 0;
        }

        /// <summary>The device is gone.</summary>
        internal void Return()
        {
            lock (_gate)
            {
                if (_returned) return;
                LetGo();
                _returned = true;
                _settled.Set();
            }
            UsbipReleaseHelper.Return(_number);
        }

        /// <summary>A read of the host's waits for a report. Called on the
        /// connection's reader alone.</summary>
        internal void Park(uint seqnum, int length)
        {
            for (int at = SlotReads; at < SlotReads + Reads * 8; at += 8)
            {
                if (Volatile.Read(ref Int(_s, at)) != 0) continue;
                Int(_s, at + 4) = length;
                Volatile.Write(ref Int(_s, at), (int)seqnum);
                return;
            }
        }

        /// <summary>A read's answer goes out next. A process that ends
        /// before <see cref="Unpark"/> leaves a read that is answered or is
        /// not, so the helper sends its report on that read and on the next
        /// one. The host controller drops an answer to a read it no longer
        /// has (usbip-win2 request_list.cpp remove_request finds none, and
        /// wsk_receive_irp.cpp drain_payload skips its bytes).</summary>
        internal void Answering(uint seqnum)
        {
            for (int at = SlotReads; at < SlotReads + Reads * 8; at += 8)
                if (Volatile.Read(ref Int(_s, at)) == (int)seqnum) { Volatile.Write(ref Int(_s, at + 4), Int(_s, at + 4) | ReadAnswering); return; }
        }

        /// <summary>A read's answer is on the wire, or the host took the
        /// read back.</summary>
        internal void Unpark(uint seqnum)
        {
            for (int at = SlotReads; at < SlotReads + Reads * 8; at += 8)
                if (Volatile.Read(ref Int(_s, at)) == (int)seqnum) { Volatile.Write(ref Int(_s, at), 0); return; }
        }

        internal void ClearReads()
        {
            for (int at = SlotReads; at < SlotReads + Reads * 8; at += 8) Volatile.Write(ref Int(_s, at), 0);
        }

        /// <summary>Whether the reader has taken part of a command off the
        /// connection. The helper then only closes it: the bytes that follow
        /// are not the start of a command.</summary>
        internal void SetPartial(bool partial) => Volatile.Write(ref Int(_s, SlotPartial), partial ? 1 : 0);

        /// <summary>The reports that let go of everything the device holds,
        /// each report's frames whole or not at all as in the driver's
        /// slots (<see cref="SharedMemoryIO.PickReleaseFrames"/>). Written
        /// to the set not in use and then switched to, so a process that
        /// ends here leaves a whole set. The caller is the controller's only
        /// writer.</summary>
        internal void Keep(IReadOnlyList<byte[]> frames, bool withIds)
        {
            int side = 1 - Volatile.Read(ref Int(_s, SlotSide));
            byte* set = _s + ReleaseAt + side * ReleaseCap;
            Span<bool> take = frames.Count <= 64 ? stackalloc bool[frames.Count] : new bool[frames.Count];
            SharedMemoryIO.PickReleaseFrames(frames, withIds, FramesMax, FrameMax, take);
            int at = 4, count = 0;
            for (int i = 0; i < frames.Count; i++)
            {
                if (!take[i]) continue;
                byte[] f = frames[i];
                Int(set, at) = f.Length;
                f.CopyTo(new Span<byte>(set + at + 4, f.Length));
                at += 4 + ((f.Length + 3) & ~3);
                count++;
            }
            Int(set, 0) = count;
            Volatile.Write(ref Int(_s, SlotSide), side);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct STARTUPINFOEXW
    {
        public int cb;
        public IntPtr lpReserved, lpDesktop, lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public short wShowWindow, cbReserved2;
        public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError, lpAttributeList;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION
    {
        public IntPtr hProcess, hThread;
        public int dwProcessId, dwThreadId;
    }

    private const uint PAGE_READWRITE = 4, FILE_MAP_WRITE = 2, SYNCHRONIZE = 0x00100000, DUPLICATE_SAME_ACCESS = 2;
    private const uint DETACHED_PROCESS = 0x8, EXTENDED_STARTUPINFO_PRESENT = 0x00080000, CREATE_BREAKAWAY_FROM_JOB = 0x01000000;
    private const nuint PROC_THREAD_ATTRIBUTE_HANDLE_LIST = 0x00020002;
    private const int ERROR_ACCESS_DENIED = 5;

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial IntPtr CreateFileMappingW(IntPtr file, IntPtr security, uint protect, uint sizeHigh, uint sizeLow, IntPtr name);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial IntPtr MapViewOfFile(IntPtr section, uint access, uint offsetHigh, uint offsetLow, nuint bytes);

    [LibraryImport("kernel32.dll")]
    private static partial int UnmapViewOfFile(IntPtr view);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial IntPtr CreateEventW(IntPtr security, int manualReset, int initialState, IntPtr name);

    [LibraryImport("kernel32.dll")]
    private static partial int SetEvent(IntPtr handle);

    [LibraryImport("kernel32.dll")]
    private static partial uint WaitForSingleObject(IntPtr handle, uint ms);

    [LibraryImport("kernel32.dll")]
    private static partial int CloseHandle(IntPtr handle);

    [LibraryImport("kernel32.dll")]
    private static partial IntPtr OpenProcess(uint access, int inherit, uint pid);

    [LibraryImport("kernel32.dll")]
    private static partial IntPtr GetCurrentProcess();

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial int DuplicateHandle(IntPtr fromProcess, IntPtr from, IntPtr toProcess, out IntPtr to, uint access, int inherit, uint options);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial int InitializeProcThreadAttributeList(IntPtr list, int count, int flags, ref nuint size);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial int UpdateProcThreadAttribute(IntPtr list, uint flags, nuint attribute, void* value, nuint size, IntPtr previous, IntPtr returnSize);

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial int CreateProcessW(string application, char* commandLine, IntPtr processSecurity, IntPtr threadSecurity, int inheritHandles,
        uint flags, IntPtr environment, string directory, ref STARTUPINFOEXW startup, out PROCESS_INFORMATION process);
}
