// The devices, HID interfaces and registry keys this check compares, read
// with Windows' own calls and never through the SDK it is checking.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.Win32;

internal static unsafe class Win
{
    [StructLayout(LayoutKind.Sequential)] struct DEVPROPKEY { public Guid f; public uint p; }
    static DEVPROPKEY Key(string f, uint p) => new() { f = new Guid(f), p = p };
    const string Dev = "a45c254e-df1c-4efd-8020-67d146a850e0", Dates = "83da6326-97a6-4088-9453-a1923f573b29", Drv = "a8b865dd-2e3d-4094-ad97-e593a70c75d6";

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] static extern uint CM_Locate_DevNodeW(out uint dev, string? id, uint flags);
    [DllImport("cfgmgr32.dll")] static extern uint CM_Get_Child(out uint child, uint dev, uint flags);
    [DllImport("cfgmgr32.dll")] static extern uint CM_Get_Sibling(out uint next, uint dev, uint flags);
    [DllImport("cfgmgr32.dll")] static extern uint CM_Get_Parent(out uint parent, uint dev, uint flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] static extern uint CM_Get_Device_IDW(uint dev, char[] buf, int len, uint flags);
    [DllImport("cfgmgr32.dll")] static extern uint CM_Get_DevNode_PropertyW(uint dev, ref DEVPROPKEY key, out uint type, byte[]? buf, ref uint size, uint flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] static extern uint CM_Get_Device_Interface_PropertyW(string path, ref DEVPROPKEY key, out uint type, byte[]? buf, ref uint size, uint flags);
    [DllImport("cfgmgr32.dll")] static extern uint CM_Get_DevNode_Status(out uint status, out uint problem, uint dev, uint flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] static extern uint CM_Get_Device_ID_List_SizeW(out uint len, string? filter, uint flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] static extern uint CM_Get_Device_ID_ListW(string? filter, char[] buf, uint len, uint flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] static extern uint CM_Get_Device_Interface_List_SizeW(out uint len, ref Guid g, string? id, uint flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] static extern uint CM_Get_Device_Interface_ListW(ref Guid g, string? id, char[] buf, uint len, uint flags);
    [DllImport("cfgmgr32.dll")] internal static extern uint CMP_WaitNoPendingInstallEvents(uint ms);
    [DllImport("newdev.dll", CharSet = CharSet.Unicode, SetLastError = true)] internal static extern bool UpdateDriverForPlugAndPlayDevicesW(IntPtr window, string hardwareId, string inf, uint flags, out bool restart);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern IntPtr CreateFileW(string p, uint a, uint s, IntPtr sa, uint d, uint f, IntPtr t);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool ReadFile(IntPtr h, byte[] buf, int n, out int read, IntPtr ov);
    [DllImport("kernel32.dll")] static extern bool CancelIoEx(IntPtr h, IntPtr ov);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
    [StructLayout(LayoutKind.Sequential)] struct HIDD_ATTRIBUTES { public int Size; public ushort Vid, Pid, Ver; }
    [DllImport("hid.dll")] [return: MarshalAs(UnmanagedType.U1)] static extern bool HidD_GetAttributes(IntPtr h, ref HIDD_ATTRIBUTES a);
    [DllImport("hid.dll")] [return: MarshalAs(UnmanagedType.U1)] static extern bool HidD_GetPreparsedData(IntPtr h, out IntPtr pp);
    [DllImport("hid.dll")] [return: MarshalAs(UnmanagedType.U1)] static extern bool HidD_FreePreparsedData(IntPtr pp);
    [DllImport("hid.dll")] [return: MarshalAs(UnmanagedType.U1)] static extern bool HidD_GetProductString(IntPtr h, byte[] buf, int len);
    [DllImport("hid.dll")] static extern int HidP_GetCaps(IntPtr pp, ushort[] caps);
    [DllImport("hid.dll")] static extern int HidP_GetUsageValue(int type, ushort page, ushort link, ushort usage, out uint value, IntPtr pp, byte[] report, uint len);

    static readonly Guid HidGuid = new("4D1E55B2-F16F-11CF-88CB-001111000030");
    static readonly IntPtr Bad = new(-1);

    internal static string? Id(uint dev) { var b = new char[400]; return CM_Get_Device_IDW(dev, b, b.Length, 0) == 0 ? new string(b).TrimEnd('\0') : null; }
    internal static bool Present(string id) => CM_Locate_DevNodeW(out _, id, 0) == 0;

    internal static List<string> Ids(string? enumerator)
    {
        uint flags = enumerator == null ? 0u : 1u;
        for (int i = 0; i < 4; i++)
        {
            if (CM_Get_Device_ID_List_SizeW(out uint n, enumerator, flags) != 0) return new();
            var b = new char[n + 200];
            if (CM_Get_Device_ID_ListW(enumerator, b, (uint)b.Length, flags) == 0)
                return new string(b).Split('\0', StringSplitOptions.RemoveEmptyEntries).ToList();
        }
        return new();
    }

    static string Prop(uint dev, DEVPROPKEY k)
    {
        uint size = 0;
        CM_Get_DevNode_PropertyW(dev, ref k, out _, null, ref size, 0);
        if (size == 0) return "";
        var b = new byte[size];
        if (CM_Get_DevNode_PropertyW(dev, ref k, out uint type, b, ref size, 0) != 0) return "";
        return type switch
        {
            0x12 => Encoding.Unicode.GetString(b, 0, (int)size).TrimEnd('\0'),
            0x2012 => string.Join(';', Encoding.Unicode.GetString(b, 0, (int)size).Split('\0', StringSplitOptions.RemoveEmptyEntries)),
            0x10 => DateTime.FromFileTimeUtc(BitConverter.ToInt64(b)).ToString("HH:mm:ss.fff"),
            0x0D => new Guid(b).ToString(),
            0x07 => BitConverter.ToUInt32(b).ToString(),
            _ => Convert.ToHexString(b),
        };
    }

    internal static List<string> Children(string id)
    {
        var l = new List<string>();
        if (CM_Locate_DevNodeW(out uint dev, id, 0) != 0) return l;
        if (CM_Get_Child(out uint c, dev, 0) != 0) return l;
        do { string? s = Id(c); if (s != null) l.Add(s); } while (CM_Get_Sibling(out c, c, 0) == 0);
        return l;
    }

    internal static List<string> Tree(string id)
    {
        var l = new List<string> { id };
        foreach (string c in Children(id)) l.AddRange(Tree(c));
        return l;
    }

    internal static string? Parent(string id) =>
        CM_Locate_DevNodeW(out uint dev, id, 1) == 0 && CM_Get_Parent(out uint p, dev, 0) == 0 ? Id(p) : null;

    internal static string HardwareIds(string id) => CM_Locate_DevNodeW(out uint dev, id, 1) == 0 ? Prop(dev, Key(Dev, 3)) : "";
    internal static string Service(string id) => CM_Locate_DevNodeW(out uint dev, id, 1) == 0 ? Prop(dev, Key(Dev, 6)) : "";

    /// <summary>Everything about one devnode that a restart, a driver change
    /// or a removal would alter.</summary>
    internal static void AddDevice(IDictionary<string, string> to, string id)
    {
        string k = "dev " + id + " : ";
        if (CM_Locate_DevNodeW(out uint dev, id, 0) != 0)
        {
            to[k + "present"] = CM_Locate_DevNodeW(out dev, id, 1) == 0 ? "no, record only" : "no record";
            if (!to[k + "present"].StartsWith("no, record")) return;
        }
        else to[k + "present"] = "yes";
        if (CM_Get_DevNode_Status(out uint st, out uint pr, dev, 0) == 0) { to[k + "status"] = $"0x{st:X8}"; to[k + "problem"] = pr.ToString(); }
        to[k + "hardware ids"] = Prop(dev, Key(Dev, 3));
        to[k + "compatible ids"] = Prop(dev, Key(Dev, 4));
        to[k + "service"] = Prop(dev, Key(Dev, 6));
        to[k + "description"] = Prop(dev, Key(Dev, 2));
        to[k + "friendly name"] = Prop(dev, Key(Dev, 14));
        to[k + "class"] = Prop(dev, Key(Dev, 9));
        to[k + "upper filters"] = Prop(dev, Key(Dev, 19));
        to[k + "lower filters"] = Prop(dev, Key(Dev, 20));
        to[k + "container"] = Prop(dev, Key("8c7ed206-3f8a-4827-b3ab-ae9e1faefc6c", 2));
        to[k + "inf"] = Prop(dev, Key(Drv, 5));
        to[k + "driver version"] = Prop(dev, Key(Drv, 3));
        to[k + "installed"] = Prop(dev, Key(Dates, 100));
        to[k + "last arrival"] = Prop(dev, Key(Dates, 102));
        to[k + "last removal"] = Prop(dev, Key(Dates, 103));
    }

    internal static void AddRegistry(IDictionary<string, string> to, RegistryKey root, string path, string? label = null)
    {
        label ??= path;
        RegistryKey? k;
        try { k = root.OpenSubKey(path); } catch (Exception e) { to["reg " + label] = e.GetType().Name; return; }
        if (k == null) return;
        using (k)
        {
            to["reg " + label] = "key";
            foreach (string v in k.GetValueNames())
            {
                object? o = k.GetValue(v, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
                string s = o switch { byte[] b => $"{b.Length} bytes {Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(b))[..12]} {Convert.ToHexString(b[..Math.Min(24, b.Length)])}", string[] a => string.Join(';', a), null => "", _ => o.ToString()! };
                to["reg " + label + " @" + v] = k.GetValueKind(v) + " " + s;
            }
            foreach (string s in k.GetSubKeyNames()) AddRegistry(to, k, s, label + "\\" + s);
        }
    }

    internal static List<string> HidPaths(string? instance = null)
    {
        Guid g = HidGuid;
        for (int i = 0; i < 4; i++)
        {
            if (CM_Get_Device_Interface_List_SizeW(out uint n, ref g, instance, 0) != 0 || n <= 1) return new();
            var b = new char[n + 200];
            if (CM_Get_Device_Interface_ListW(ref g, instance, b, (uint)b.Length, 0) == 0)
                return new string(b).Split('\0', StringSplitOptions.RemoveEmptyEntries).ToList();
        }
        return new();
    }

    internal static string? InstanceOf(string path)
    {
        var k = Key("78c34fc8-104a-4aca-9ea4-524d52996e57", 256);
        uint size = 0;
        CM_Get_Device_Interface_PropertyW(path, ref k, out _, null, ref size, 0);
        if (size == 0) return null;
        var b = new byte[size];
        return CM_Get_Device_Interface_PropertyW(path, ref k, out _, b, ref size, 0) == 0 ? Encoding.Unicode.GetString(b, 0, (int)size).TrimEnd('\0') : null;
    }

    internal sealed class HidDevice : IDisposable
    {
        internal readonly string Path; internal readonly IntPtr H; internal readonly IntPtr Pp;
        internal readonly ushort[] Caps = new ushort[32]; internal readonly int OpenError;
        internal readonly ushort Vid, Pid, Ver; internal readonly string Product = "";
        internal HidDevice(string path, bool read)
        {
            Path = path;
            H = CreateFileW(path, read ? 0x80000000u : 0u, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
            if (H == Bad) { OpenError = Marshal.GetLastWin32Error(); return; }
            var a = new HIDD_ATTRIBUTES { Size = sizeof(HIDD_ATTRIBUTES) };
            if (HidD_GetAttributes(H, ref a)) (Vid, Pid, Ver) = (a.Vid, a.Pid, a.Ver);
            if (HidD_GetPreparsedData(H, out Pp)) HidP_GetCaps(Pp, Caps);
            var s = new byte[256];
            if (HidD_GetProductString(H, s, s.Length)) Product = Encoding.Unicode.GetString(s).Split('\0')[0];
        }
        internal bool Ok => H != Bad;
        internal int InputLength => Caps[2];
        // HIDP_CAPS: Usage, UsagePage, InputReportByteLength, Output, Feature,
        // Reserved[17], NumberLinkCollectionNodes, NumberInputButtonCaps,
        // NumberInputValueCaps, NumberInputDataIndices, output 3, feature 3.
        public override string ToString() => !Ok ? $"open failed {OpenError}" :
            $"{Vid:X4}:{Pid:X4} v{Ver:X4} usage {Caps[1]:X2}/{Caps[0]:X2} in {Caps[2]} out {Caps[3]} feature {Caps[4]} buttons {Caps[23]} values {Caps[24]} indices {Caps[25]} \"{Product}\"";
        internal uint? Value(byte[] report, ushort page, ushort usage) =>
            HidP_GetUsageValue(0, page, 0, usage, out uint v, Pp, report, (uint)report.Length) == 0x00110000 ? v : null;
        public void Dispose() { if (Pp != IntPtr.Zero) HidD_FreePreparsedData(Pp); if (Ok) CloseHandle(H); }

        /// <summary>Reads until <paramref name="want"/> says a report is the
        /// one asked for, running <paramref name="tick"/> every 8 ms.</summary>
        internal (bool Hit, int Reports, int Distinct, int Error) Read(int ms, Action tick, Func<byte[], bool> want)
        {
            bool hit = false, stop = false; int count = 0, error = 0; var seen = new HashSet<string>();
            int len = InputLength;
            if (!Ok || len == 0) return (false, 0, 0, OpenError == 0 ? -1 : OpenError);
            var t = new Thread(() =>
            {
                var b = new byte[len];
                while (!Volatile.Read(ref stop))
                {
                    if (!ReadFile(H, b, len, out int n, IntPtr.Zero)) { if (!Volatile.Read(ref stop)) error = Marshal.GetLastWin32Error(); break; }
                    count++;
                    lock (seen) seen.Add(Convert.ToHexString(b, 0, n));
                    if (want(b)) Volatile.Write(ref hit, true);
                }
            }) { IsBackground = true };
            t.Start();
            long end = Environment.TickCount64 + ms;
            while (!Volatile.Read(ref hit) && Environment.TickCount64 < end && error == 0) { tick(); Thread.Sleep(8); }
            Volatile.Write(ref stop, true);
            for (int i = 0; i < 100 && !t.Join(10); i++) CancelIoEx(H, IntPtr.Zero);
            lock (seen) return (hit, count, seen.Count, error);
        }
    }

    [StructLayout(LayoutKind.Sequential)] internal struct XSTATE { public uint Packet; public ushort Buttons; public byte Lt, Rt; public short Lx, Ly, Rx, Ry; }
    [DllImport("xinput1_4.dll")] internal static extern uint XInputGetState(uint slot, out XSTATE s);
}
