// The programs a process started that still run, and the ones those started.
// HIDMaestro keeps none beside a program that has controllers: hmswd.exe
// runs for a moment inside a create or a removal and ends with it.
//
// conhost.exe is left out, since Windows starts it beside a console program,
// and so is a process older than the one asked about: it was started by an
// earlier process with the same number.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;

internal static class ChildProcesses
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PROCESSENTRY32W
    {
        public int dwSize, cntUsage, th32ProcessID;
        public IntPtr th32DefaultHeapID;
        public int th32ModuleID, cntThreads, th32ParentProcessID, pcPriClassBase, dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szExeFile;
    }

    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr CreateToolhelp32Snapshot(uint flags, int pid);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern bool Process32FirstW(IntPtr snapshot, ref PROCESSENTRY32W entry);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern bool Process32NextW(IntPtr snapshot, ref PROCESSENTRY32W entry);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);

    private const uint TH32CS_SNAPPROCESS = 2;

    /// <summary>The names of the programs <paramref name="process"/> started
    /// that still run, and of the ones those started.</summary>
    internal static List<string> Of(Process process)
    {
        var all = new List<PROCESSENTRY32W>();
        IntPtr snapshot = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
        if (snapshot == new IntPtr(-1)) throw new System.ComponentModel.Win32Exception();
        try
        {
            var e = new PROCESSENTRY32W { dwSize = Marshal.SizeOf<PROCESSENTRY32W>() };
            for (bool more = Process32FirstW(snapshot, ref e); more; more = Process32NextW(snapshot, ref e)) all.Add(e);
        }
        finally { CloseHandle(snapshot); }

        DateTime since = process.StartTime;
        bool Started(int pid)
        {
            try { using var p = Process.GetProcessById(pid); return p.StartTime >= since; }
            catch { return false; }
        }
        var names = new List<string>();
        var family = new HashSet<int> { process.Id };
        for (bool again = true; again; )
        {
            again = false;
            foreach (var p in all)
            {
                if (!family.Contains(p.th32ParentProcessID) || family.Contains(p.th32ProcessID) || !Started(p.th32ProcessID)) continue;
                family.Add(p.th32ProcessID);
                again = true;
                if (!p.szExeFile.Equals("conhost.exe", StringComparison.OrdinalIgnoreCase)) names.Add(p.szExeFile);
            }
        }
        return names;
    }
}
