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

    /// <summary>What a look at the system's handles found.</summary>
    /// <param name="HeldBy">The programs that hold a host controller or its
    /// root hub open, this one included, such as <c>wusbip (process
    /// 1234)</c>, or null when none was found to.</param>
    /// <param name="Protected">The processes whose handles Windows lets no
    /// program read (<see cref="IsProtected"/>).</param>
    /// <param name="Guarded">The other processes whose handles could not be
    /// read.</param>
    internal sealed record HandleLook(string? HeldBy, IReadOnlyList<int> Protected, IReadOnlyList<int> Guarded)
    {
        internal static readonly HandleLook Nothing = new(null, Array.Empty<int>(), Array.Empty<int>());
        internal static readonly HandleLook Unknown = Nothing with { HeldBy = HolderUnknown };
    }

    /// <summary>One look for the programs that hold a host controller or its
    /// root hub open. The hub goes with the host controller, so a handle to
    /// it counts the same. A list Windows does not give within five seconds
    /// counts as held.</summary>
    internal static HandleLook LookForHolders()
    {
        if (InterfaceList() is not string list) return HandleLook.Nothing;
        var paths = new List<string>(list.Split('\0', StringSplitOptions.RemoveEmptyEntries));
        if (RootHubPath() is string hub) paths.Add(hub);
        return LookForHolders(paths, TimeoutScale.Apply(5_000));
    }

    /// <summary>The same for the devices at <paramref name="paths"/>. The
    /// look runs on a thread of its own: a handle of another program can be
    /// to a file whose server no longer answers. That thread alone has
    /// SeDebugPrivilege, and only while it reads.</summary>
    internal static HandleLook LookForHolders(IReadOnlyList<string> paths, int budgetMs)
    {
        HandleLook found = HandleLook.Unknown;
        var worker = new Thread(() =>
        {
            try
            {
                List<int>? held;
                List<int> refused = new(), closed;
                TakeDebugPrivilege();
                try
                {
                    held = ReadHolders(paths, refused);
                    closed = refused.FindAll(IsProtected);
                }
                finally { RevertToSelf(); }
                if (held == null) return;
                Volatile.Write(ref found, new(held.Count == 0 ? null : string.Join(" and ", held.ConvertAll(Named)),
                    closed, refused.FindAll(pid => !closed.Contains(pid))));
            }
            catch (Exception ex)
            {
                DeviceOrchestrator.LogDiag($"usbip: the programs that hold the host controller open were not read: {ex.GetType().Name}: {ex.Message}");
            }
        })
        { IsBackground = true, Name = "HMUsbipHolders" };
        worker.Start();
        return worker.Join(budgetMs) ? Volatile.Read(ref found) : HandleLook.Unknown;
    }

    /// <summary>A process as a message names it.</summary>
    internal static string Named(int pid) => pid == Environment.ProcessId ? "this program" : $"{ProgramName(pid)} (process {pid})";

    /// <summary>Switches SeDebugPrivilege on in a copy of the process's
    /// token that this thread alone runs under, until RevertToSelf. An
    /// administrator has no right to the handles of a service or of another
    /// account's program. With the privilege, which an elevated program has
    /// and Windows leaves off, it reads those of every process that is not
    /// protected. Where a policy took the privilege away, the look goes on
    /// without it.</summary>
    private static void TakeDebugPrivilege()
    {
        if (!ImpersonateSelf(2 /* SecurityImpersonation */)) return;
        IntPtr token = IntPtr.Zero;
        try
        {
            if (!OpenThreadToken(new IntPtr(-2) /* this thread */, 0x20 | 0x8 /* TOKEN_ADJUST_PRIVILEGES, TOKEN_QUERY */, true, out token)) return;
            var debug = new TokenPrivilege { Count = 1, Attributes = 2 /* SE_PRIVILEGE_ENABLED */ };
            if (LookupPrivilegeValueW(null, "SeDebugPrivilege", out debug.Luid)) AdjustTokenPrivileges(token, false, ref debug, 0, IntPtr.Zero, IntPtr.Zero);
        }
        finally { if (token != IntPtr.Zero) CloseHandle(token); }
    }

    /// <summary>Whether Windows itself keeps every program out of a process:
    /// a protected one, as its core processes and the service of an
    /// antivirus are, or one in isolated user mode, as LsaIso.exe, which
    /// runs on every PC with virtualization-based security. Both are flags
    /// of PROCESS_EXTENDED_BASIC_INFORMATION (phnt ntpsapi.h, and Learn's
    /// page on isolated user mode for the second). A process that does not
    /// say counts as neither.</summary>
    private static unsafe bool IsProtected(int pid)
    {
        IntPtr process = OpenProcess(0x1000 /* PROCESS_QUERY_LIMITED_INFORMATION */, false, (uint)pid);
        if (process == IntPtr.Zero) return false;
        try
        {
            var info = new ProcessExtendedBasicInformation { Size = sizeof(ProcessExtendedBasicInformation) };
            return NtQueryInformationProcess(process, 0 /* ProcessBasicInformation */, &info, (uint)sizeof(ProcessExtendedBasicInformation), out _) == 0
                && (info.Flags & (0x01 /* IsProtectedProcess */ | 0x80 /* IsSecureProcess */)) != 0;
        }
        finally { CloseHandle(process); }
    }

    /// <summary>The processes with a handle to one of the devices. Every
    /// handle of a file's type is copied and asked two questions, which
    /// Windows answers itself, also while a read is pending on the handle:
    /// the device's type (FileFsDeviceInformation), and, for a device of the
    /// host controller's type, its name (FileVolumeNameInformation). The
    /// name of the file object would wait for such a read. Null when the
    /// list of handles is not to be had. A process that lets nobody copy
    /// its handles goes to <paramref name="refused"/>.</summary>
    private static unsafe List<int>? ReadHolders(IReadOnlyList<string> paths, List<int> refused)
    {
        var own = new HashSet<IntPtr>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var kinds = new HashSet<long>();
        byte* list = null;
        IntPtr process = IntPtr.Zero;
        bool open = true;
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
            // The list has them, so they are done with. Another program that
            // looks meanwhile would take this one for a holder.
            foreach (IntPtr h in own) CloseHandle(h);
            open = false;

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
                    // Not one that has ended since the list was made.
                    if (process == IntPtr.Zero && Marshal.GetLastPInvokeError() != ErrorInvalidParameter) refused.Add((int)pid);
                }
                if (process == IntPtr.Zero) continue;
                IntPtr copy;
                uint copied = NtDuplicateObject(process, handle, new IntPtr(-1), &copy, 0, 0, 2 /* DUPLICATE_SAME_ACCESS */);
                if (copied != 0)
                {
                    // A driver can take the right out of the handle to the
                    // process. A closed handle and a process that is ending
                    // answer otherwise.
                    if (copied == StatusAccessDenied && !refused.Contains((int)pid)) refused.Add((int)pid);
                    continue;
                }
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
            if (open) foreach (IntPtr h in own) CloseHandle(h);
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
    private const uint StatusInfoLengthMismatch = 0xC0000004, StatusAccessDenied = 0xC0000022;
    private const int ErrorInvalidParameter = 87;

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessExtendedBasicInformation
    {
        public nint Size;
        public int ExitStatus;
        public nint Peb, Affinity;
        public int Priority;
        public nint Id, Parent;
        public uint Flags;
    }

    /// <summary>TOKEN_PRIVILEGES with one privilege, whose LUID sits at
    /// offset 4.</summary>
    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct TokenPrivilege
    {
        public uint Count;
        public long Luid;
        public uint Attributes;
    }

    [LibraryImport("ntdll.dll")]
    private static unsafe partial uint NtQuerySystemInformation(int infoClass, void* buffer, uint length, out uint needed);

    [LibraryImport("ntdll.dll")]
    private static unsafe partial uint NtQueryVolumeInformationFile(IntPtr file, IntPtr* status, void* buffer, int length, int infoClass);

    [LibraryImport("ntdll.dll")]
    private static unsafe partial uint NtQueryInformationFile(IntPtr file, IntPtr* status, void* buffer, int length, int infoClass);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial IntPtr OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint pid);

    [LibraryImport("ntdll.dll")]
    private static unsafe partial uint NtDuplicateObject(IntPtr source, IntPtr handle, IntPtr target, IntPtr* copy, uint access, uint attributes, uint options);

    [LibraryImport("ntdll.dll")]
    private static unsafe partial uint NtQueryInformationProcess(IntPtr process, int infoClass, void* buffer, uint length, out uint needed);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ImpersonateSelf(int level);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool RevertToSelf();

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool OpenThreadToken(IntPtr thread, uint access, [MarshalAs(UnmanagedType.Bool)] bool openAsSelf, out IntPtr token);

    [LibraryImport("advapi32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool LookupPrivilegeValueW(string? system, string name, out long luid);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AdjustTokenPrivileges(IntPtr token, [MarshalAs(UnmanagedType.Bool)] bool disableAll, ref TokenPrivilege state,
        uint length, IntPtr previous, IntPtr returned);
}
