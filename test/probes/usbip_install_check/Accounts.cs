// M's programs under accounts of their own. This program runs as SYSTEM
// inside the sandbox, and SYSTEM may open every process that is not
// protected. A user's program may not: it has an administrator's elevated
// token, in which SeDebugPrivilege is present and switched off, so Windows
// refuses it the processes of services and of other accounts. M's programs
// that create controllers run that way.
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;
using Microsoft.Win32.SafeHandles;

internal static partial class Program
{
    // An administrator's account and a plain one, made in the sandbox.
    const string AdminAccount = "HMAdmin", PlainAccount = "HMPlain";

    /// <summary>A local account's tokens and environment. The elevated token
    /// is the plain one's own where the account has none.</summary>
    sealed record Account(SafeAccessTokenHandle Token, SafeAccessTokenHandle Elevated, IntPtr Environment);

    static readonly Dictionary<string, Account> s_accounts = new(StringComparer.Ordinal);

    /// <summary>The account <paramref name="name"/>, made with its profile
    /// at the first call.</summary>
    static Account AccountOf(string name)
    {
        if (s_accounts.TryGetValue(name, out var known)) return known;
        var took = Stopwatch.StartNew();
        // net.exe asks a question about a password of more than 14
        // characters.
        string password = "Hm1-" + Guid.NewGuid().ToString("N")[..10];
        string? group = name == AdminAccount ? new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null).Translate(typeof(NTAccount)).Value.Split('\\')[^1] : null;
        var made = Run("net.exe", 60_000, "user", name, password, "/add");
        if (made.Exit != 0) throw new InvalidOperationException($"net user {name}: {made.Exit} {made.Output.Trim()}");
        if (group != null && Run("net.exe", 60_000, "localgroup", group, name, "/add") is { Exit: not 0 } joined)
            throw new InvalidOperationException($"net localgroup {group} {name}: {joined.Exit} {joined.Output.Trim()}");

        if (!LogonUserW(name, ".", password, 2 /* LOGON32_LOGON_INTERACTIVE */, 0 /* LOGON32_PROVIDER_DEFAULT */, out var token))
            throw new Win32Exception(Marshal.GetLastWin32Error(), $"LogonUser({name}) failed.");
        // The logon of an administrator gives the token of its unelevated
        // programs, and the elevated one is linked to it.
        var elevated = token;
        if (GetTokenInformation(token, 18 /* TokenElevationType */, out IntPtr type, sizeof(int), out _) && (int)type == 3 /* TokenElevationTypeLimited */
            && GetTokenInformation(token, 19 /* TokenLinkedToken */, out IntPtr linked, IntPtr.Size, out _))
            elevated = new SafeAccessTokenHandle(linked);
        var profile = new PROFILEINFOW { dwSize = Marshal.SizeOf<PROFILEINFOW>(), dwFlags = 1 /* PI_NOUI */, lpUserName = name };
        if (!LoadUserProfileW(token, ref profile)) throw new Win32Exception(Marshal.GetLastWin32Error(), $"LoadUserProfile({name}) failed.");
        if (!CreateEnvironmentBlock(out IntPtr environment, token, false)) throw new Win32Exception(Marshal.GetLastWin32Error(), $"CreateEnvironmentBlock({name}) failed.");
        Note($"M: account {name} was ready after {took.ElapsedMilliseconds} ms");
        return s_accounts[name] = new Account(token, elevated, environment);
    }

    /// <summary>Starts a program under an account, with no window.</summary>
    static Process StartAs(string account, bool elevated, string exe, IEnumerable<string> args)
    {
        var a = AccountOf(account);
        // An empty desktop name gives the program a window station of its
        // own. SYSTEM's is closed to other accounts.
        var si = new STARTUPINFOW { cb = Marshal.SizeOf<STARTUPINFOW>(), lpDesktop = "" };
        string line = string.Join(' ', args.Prepend(exe).Select(x => $"\"{x}\""));
        if (!CreateProcessAsUserW(elevated ? a.Elevated : a.Token, exe, (line + "\0").ToCharArray(), IntPtr.Zero, IntPtr.Zero, false,
                                  0x08000000 | 0x00000400 /* CREATE_NO_WINDOW | CREATE_UNICODE_ENVIRONMENT */, a.Environment,
                                  Path.GetDirectoryName(exe), ref si, out var pi))
            throw new Win32Exception(Marshal.GetLastWin32Error(), $"CreateProcessAsUser({account}, {exe}) failed.");
        var program = Process.GetProcessById(pi.dwProcessId);
        CloseHandle(pi.hThread);
        CloseHandle(pi.hProcess);
        return program;
    }

    /// <summary>A manual event that every account may open and set.</summary>
    static EventWaitHandle SharedEvent(string name, bool set)
    {
        var e = new EventWaitHandle(set, EventResetMode.ManualReset, name);
        uint error = SetSecurityInfo(e.SafeWaitHandle, 6 /* SE_KERNEL_OBJECT */, 4 /* DACL_SECURITY_INFORMATION */,
                                     IntPtr.Zero, IntPtr.Zero, IntPtr.Zero /* no list: open to everyone */, IntPtr.Zero);
        if (error != 0) throw new Win32Exception((int)error, $"SetSecurityInfo({name}) failed.");
        return e;
    }

    /// <summary>A folder that every account may read and write.</summary>
    static void SharedFolder(string path)
    {
        var open = new DirectorySecurity();
        open.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.WorldSid, null), FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        open.CreateDirectory(path);
    }

    /// <summary>Switches SeDebugPrivilege off in this program's token, as
    /// Windows hands it to an elevated program. .NET switches it on the first
    /// time System.Diagnostics.Process asks about a program, and only then,
    /// so that comes first here and it stays off afterward.</summary>
    static void DebugPrivilegeOff()
    {
        using (Process.GetProcessById(Environment.ProcessId)) { }
        using var me = WindowsIdentity.GetCurrent(TokenAccessLevels.Query | TokenAccessLevels.AdjustPrivileges);
        if (!LookupPrivilegeValueW(null, "SeDebugPrivilege", out long luid)) return;
        // TOKEN_PRIVILEGES with one entry, whose attributes are 0.
        var off = new byte[16];
        BitConverter.TryWriteBytes(off, 1);
        BitConverter.TryWriteBytes(off.AsSpan(4), luid);
        AdjustTokenPrivileges(me.AccessToken, false, off, 0, IntPtr.Zero, IntPtr.Zero);
    }

    /// <summary>SeDebugPrivilege in this program's token: "on", "off" or
    /// "absent".</summary>
    static string DebugPrivilege()
    {
        using var me = WindowsIdentity.GetCurrent(TokenAccessLevels.Query);
        var held = new byte[4096];
        if (!GetTokenInformation(me.AccessToken, 3 /* TokenPrivileges */, held, held.Length, out _) || !LookupPrivilegeValueW(null, "SeDebugPrivilege", out long luid))
            return "unreadable";
        // TOKEN_PRIVILEGES: a count, then 8 bytes of LUID and 4 of attributes
        // for each.
        int count = BitConverter.ToInt32(held, 0);
        for (int i = 0; i < count; i++)
            if (BitConverter.ToInt64(held, 4 + 12 * i) == luid)
                return (BitConverter.ToUInt32(held, 12 + 12 * i) & 2 /* SE_PRIVILEGE_ENABLED */) != 0 ? "on" : "off";
        return "absent";
    }

    /// <summary>What Windows says when this program opens another one to
    /// copy its handles: 0, or the error.</summary>
    static int OpenForHandles(int pid)
    {
        IntPtr h = OpenProcess(0x40 /* PROCESS_DUP_HANDLE */, false, pid);
        if (h == IntPtr.Zero) return Marshal.GetLastWin32Error();
        CloseHandle(h);
        return 0;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct STARTUPINFOW
    {
        public int cb;
        public string? lpReserved, lpDesktop, lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public short wShowWindow, cbReserved2;
        public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct PROCESS_INFORMATION
    {
        public IntPtr hProcess, hThread;
        public int dwProcessId, dwThreadId;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct PROFILEINFOW
    {
        public int dwSize, dwFlags;
        public string lpUserName;
        public string? lpProfilePath, lpDefaultPath, lpServerName, lpPolicyPath;
        public IntPtr hProfile;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool LogonUserW(string user, string domain, string password, int type, int provider, out SafeAccessTokenHandle token);
    [DllImport("advapi32.dll", SetLastError = true)]
    static extern bool GetTokenInformation(SafeAccessTokenHandle token, int infoClass, out IntPtr info, int length, out int needed);
    [DllImport("advapi32.dll", SetLastError = true)]
    static extern bool GetTokenInformation(SafeAccessTokenHandle token, int infoClass, byte[] info, int length, out int needed);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool LookupPrivilegeValueW(string? system, string name, out long luid);
    [DllImport("advapi32.dll", SetLastError = true)]
    static extern bool AdjustTokenPrivileges(SafeAccessTokenHandle token, bool disableAll, byte[] state, int length, IntPtr previous, IntPtr needed);
    [DllImport("userenv.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool LoadUserProfileW(SafeAccessTokenHandle token, ref PROFILEINFOW profile);
    [DllImport("userenv.dll", SetLastError = true)]
    static extern bool CreateEnvironmentBlock(out IntPtr environment, SafeAccessTokenHandle token, bool inherit);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool CreateProcessAsUserW(SafeAccessTokenHandle token, string application, char[] commandLine, IntPtr processAttributes, IntPtr threadAttributes,
        bool inheritHandles, uint flags, IntPtr environment, string? directory, ref STARTUPINFOW startupInfo, out PROCESS_INFORMATION process);
    [DllImport("advapi32.dll")]
    static extern uint SetSecurityInfo(SafeWaitHandle handle, int type, uint info, IntPtr owner, IntPtr group, IntPtr dacl, IntPtr sacl);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll")]
    static extern bool CloseHandle(IntPtr h);
}
