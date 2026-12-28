using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Threading;

namespace HIDMaestro.Internal.Usbip;

// Which programs hold the host controller open. Windows takes a driver off a
// device only once every handle to the device is closed. It asks the driver
// to go before it looks at the handles, and a host controller that was asked
// takes no more devices. So the move off an older one looks at the handles
// itself, before Windows is asked to do anything.
internal static partial class VhciClient
{
    private const string HolderUnknown = "a program that Windows did not name";

    /// <summary>The programs that hold a host controller or its root hub
    /// open, this one included, such as <c>wusbip (process 1234)</c>, or null
    /// when none does. The hub goes with the host controller, so a handle to
    /// it counts the same. A list Windows does not give within five seconds
    /// counts as held.</summary>
    internal static string? HeldBy()
    {
        if (InterfaceList() is not string list) return null;
        var paths = new List<string>(list.Split('\0', StringSplitOptions.RemoveEmptyEntries));
        if (RootHubPath() is string hub) paths.Add(hub);
        return HoldersOf(paths, TimeoutScale.Apply(5_000));
    }

    /// <summary>The same for the devices at <paramref name="paths"/>. The
    /// look runs on a thread of its own: a handle of another program can be
    /// to a file whose server no longer answers.</summary>
    internal static string? HoldersOf(IReadOnlyList<string> paths, int budgetMs)
    {
        string? found = HolderUnknown;
        var worker = new Thread(() =>
        {
            try
            {
                var pids = ReadHolders(paths);
                Volatile.Write(ref found, pids == null ? HolderUnknown : pids.Count == 0 ? null : string.Join(" and ", pids.ConvertAll(
                    pid => pid == Environment.ProcessId ? "this program" : $"{ProgramName(pid)} (process {pid})")));
            }
            catch (Exception ex)
            {
                DeviceOrchestrator.LogDiag($"usbip: the programs that hold the host controller open were not read: {ex.GetType().Name}: {ex.Message}");
            }
        })
        { IsBackground = true, Name = "HMUsbipHolders" };
        worker.Start();
        return worker.Join(budgetMs) ? Volatile.Read(ref found) : HolderUnknown;
    }

    /// <summary>The processes with a handle to one of the devices. Every
    /// handle of a file's type is copied and asked two questions, which
    /// Windows answers itself, also while a read is pending on the handle:
    /// the device's type (FileFsDeviceInformation), and, for a device of the
    /// host controller's type, its name (FileVolumeNameInformation). The
    /// name of the file object would wait for such a read. Null when the
    /// list of handles is not to be had. A process that does not open its
    /// handles to this one is passed over.</summary>
    private static unsafe List<int>? ReadHolders(IReadOnlyList<string> paths)
    {
        var own = new HashSet<IntPtr>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var kinds = new HashSet<long>();
        byte* list = null;
        IntPtr process = IntPtr.Zero;
        try
        {
            foreach (string path in paths)
            {
                // No access is needed for the two questions. A root hub that
                // does not open leaves the look at the host controller, which
                // comes first.
                IntPtr h = CreateFileW(path, 0, FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
                if (h == INVALID_HANDLE_VALUE)
                {
                    if (own.Count > 0) continue;
                    throw new Win32Exception(Marshal.GetLastWin32Error(), $"CreateFile('{path}') failed.");
                }
                own.Add(h);
                if (DeviceKind(h) is not long kind || DeviceName(h) is not string name) return null;
                kinds.Add(kind);
                names.Add(name);
            }
            if (own.Count == 0) return new();

            nint size = 4 << 20;
            while (true)
            {
                list = (byte*)NativeMemory.Alloc((nuint)size);
                uint status = NtQuerySystemInformation(SystemExtendedHandleInformation, list, (uint)size, out uint needed);
                if (status == 0) break;
                NativeMemory.Free(list);
                list = null;
                if (status != StatusInfoLengthMismatch || size >= 1 << 30) return null;
                size = Math.Max(size * 2, (nint)needed + (1 << 20));
            }

            // SYSTEM_HANDLE_INFORMATION_EX: a count, a reserved word, then
            // for each handle the object, the process, the handle, 4 bytes of
            // access, 2 of trace index, 2 of object type, and 8 more.
            int word = IntPtr.Size, row = 3 * word + 16;
            nint count = *(nint*)list;
            byte* Row(nint i) => list + 2 * word + i * row;
            int self = Environment.ProcessId, file = -1;
            for (nint i = 0; i < count && file < 0; i++)
                if (*(nint*)(Row(i) + word) == self && own.Contains(*(IntPtr*)(Row(i) + 2 * word)))
                    file = *(ushort*)(Row(i) + 3 * word + 6);
            if (file < 0) return null;

            var held = new List<int>();
            nint last = -1;
            for (nint i = 0; i < count; i++)
            {
                byte* at = Row(i);
                if (*(ushort*)(at + 3 * word + 6) != file) continue;
                nint pid = *(nint*)(at + word);
                IntPtr handle = *(IntPtr*)(at + 2 * word);
                if (pid == TcpConnectionOwner.SystemProcessId || held.Contains((int)pid) || (pid == self && own.Contains(handle))) continue;
                if (pid != last)
                {
                    if (process != IntPtr.Zero) CloseHandle(process);
                    process = OpenProcess(0x40 /* PROCESS_DUP_HANDLE */, false, (uint)pid);
                    last = pid;
                }
                if (process == IntPtr.Zero
                    || !DuplicateHandle(process, handle, new IntPtr(-1), out IntPtr copy, 0, false, 2 /* DUPLICATE_SAME_ACCESS */)) continue;
                try
                {
                    if (DeviceKind(copy) is long kind && kinds.Contains(kind) && DeviceName(copy) is string name && names.Contains(name))
                        held.Add((int)pid);
                }
                finally { CloseHandle(copy); }
            }
            return held;
        }
        finally
        {
            if (process != IntPtr.Zero) CloseHandle(process);
            NativeMemory.Free(list);
            foreach (IntPtr h in own) CloseHandle(h);
        }
    }

    /// <summary>The device type and characteristics behind a handle, as one
    /// number, or null.</summary>
    private static unsafe long? DeviceKind(IntPtr h)
    {
        long info = 0;
        IntPtr* status = stackalloc IntPtr[2];
        return NtQueryVolumeInformationFile(h, status, &info, sizeof(long), 4 /* FileFsDeviceInformation */) == 0 ? info : null;
    }

    /// <summary>The name of the device behind a handle, such as
    /// <c>\Device\00000019</c>, or null.</summary>
    private static unsafe string? DeviceName(IntPtr h)
    {
        byte* info = stackalloc byte[1024];
        IntPtr* status = stackalloc IntPtr[2];
        if (NtQueryInformationFile(h, status, info, 1024, 58 /* FileVolumeNameInformation */) != 0) return null;
        int bytes = Math.Min(*(int*)info, 1020);
        return bytes <= 0 ? null : new string((char*)(info + 4), 0, bytes / 2);
    }

    private const int SystemExtendedHandleInformation = 64;
    private const uint StatusInfoLengthMismatch = 0xC0000004;

    [LibraryImport("ntdll.dll")]
    private static unsafe partial uint NtQuerySystemInformation(int infoClass, void* buffer, uint length, out uint needed);

    [LibraryImport("ntdll.dll")]
    private static unsafe partial uint NtQueryVolumeInformationFile(IntPtr file, IntPtr* status, void* buffer, int length, int infoClass);

    [LibraryImport("ntdll.dll")]
    private static unsafe partial uint NtQueryInformationFile(IntPtr file, IntPtr* status, void* buffer, int length, int infoClass);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial IntPtr OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint pid);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DuplicateHandle(IntPtr source, IntPtr handle, IntPtr target, out IntPtr copy, uint access,
        [MarshalAs(UnmanagedType.Bool)] bool inherit, uint options);
}
