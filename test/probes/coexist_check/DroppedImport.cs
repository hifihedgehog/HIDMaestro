// What a program's own USB/IP device does after its connection drops, seen
// from outside the program. The SDK plugs such a device in again itself, a
// fraction of a second after the drop (UsbipBackend.PlugInAgain). It does so
// up to five times a minute and leaves the rest to the host controller's own
// attempt, which comes 30 s after a drop. Parts 4 and 5 of section V and
// parts 9 and c of section Z test that attempt, so their programs leave a
// dropped device to it (LeaveToHost). The parts here run the SDK's own
// plug-in:
//      Zg. A GameCube adapter bound to WinUSB loses its connection three
//          times. Each time it is back on its vhci port and on the same
//          devnode, on WinUSB, and a program that opens it reads the report
//          it read before the drop. The ledger holds what it held: one hold
//          of the program, on that devnode. No attempt of the host
//          controller's is left.
//      Zh. Another program plugs an adapter in and binds it at the moment
//          the first one's connection drops, five times. The first time the
//          first program is held up over the drop, so the other adapter has
//          its vhci port and the instance its serial names before it can
//          plug its own in again. The other times the create comes 40, 4
//          and 0 ms ahead of the drop and 3 ms after it, and either adapter
//          can be first. Each time both end up plugged in, on WinUSB, each
//          reads its own controller's report, and each program's one hold is
//          on its own adapter's devnode. Once the other program disposes its
//          adapter, its hold is gone and the first one's stays.
//      Zi. A program whose bound adapter lost its connection exits without
//          a dispose, 0 to 150 ms after the drop, so the exit meets the
//          plug-in at each of its steps. The program ends, its adapter
//          leaves and stays away, and nothing of the program is left: no
//          import, no attempt, no owner record and no hold in the ledger.
//          A round with no drop is the control.
//      V9. The same for a composite, with exits 0 to 250 ms after the drop.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32;

internal static partial class Program
{
    const ushort GcVid = 0x057E, GcPid = 0x0337;
    // usbConfiguration.winUsb.interfaceGuid of profiles/nintendo/gamecube-adapter.json.
    static readonly Guid GcWinUsb = new("7F216CFC-A59A-41F6-947D-E7BF407BCAD0");

    /// <summary>Have the program leave a device whose connection drops to
    /// the host controller's own attempt, as it does once it has plugged
    /// one in again five times in a minute. A program that does not take the
    /// command fails the part, which then runs nothing.</summary>
    static bool LeaveToHost(PeerProcess p, string part)
    {
        string r = p.Send("zleavetohost");
        if (!Ok(r)) Check($"{part}: the program leaves a dropped device to the host controller's own attempt", false, r);
        return Ok(r);
    }

    /// <summary>A program's GameCube adapter as Windows has it now.</summary>
    sealed record GcAdapter(int Port, string Bus, int Vhci, string Devnode);

    static GcAdapter? GcNow(int port, string bus)
    {
        int vhci = Vhci.Imported().FirstOrDefault(r => r.Port == port && r.BusId == bus).VhciPort;
        string? id = vhci > 0 ? Usb.OnVhciPort(GcVid, GcPid, vhci) : null;
        return id == null ? null : new GcAdapter(port, bus, vhci, id);
    }

    static bool OnWinUsb(string devnode)
    {
        const uint DN_STARTED = 0x8;
        return string.Equals(Usb.Service(devnode), "WinUSB", StringComparison.OrdinalIgnoreCase)
               && DevnodeStatus(devnode) is { Problem: 0 } s && (s.Status & DN_STARTED) != 0;
    }

    /// <summary>When the devnode last arrived (DEVPKEY_Device_LastArrivalDate),
    /// a FILETIME, or null while it is not there.</summary>
    static long? ArrivedAt(string devnode)
    {
        if (Native.CM_Locate_DevNodeW(out uint dev, devnode, 0) != 0) return null;
        var key = new DropPropKey { Fmtid = new Guid("83DA6326-97A6-4088-9453-A1923F573B29"), Pid = 102 };
        uint size = 8;
        return CM_Get_DevNode_PropertyW(dev, ref key, out _, out long time, ref size, 0) == 0 && size == 8 ? time : null;
    }

    /// <summary>Every ledger entry a program holds: its kind and what it is
    /// for, the instance ID of a WinUSB entry.</summary>
    static List<(string Kind, string Of)> HoldsOf(int pid)
    {
        var list = new List<(string, string)>();
        using var root = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\HIDMaestroRegistryLedger");
        if (root == null) return list;
        foreach (string k in root.GetSubKeyNames())
        {
            using var kind = root.OpenSubKey(k);
            if (kind == null) continue;
            foreach (string n in kind.GetSubKeyNames())
            {
                using var e = kind.OpenSubKey(n);
                using var h = e?.OpenSubKey("Holders");
                if (h == null || !h.GetValueNames().Any(v => v.StartsWith($"{pid}-", StringComparison.Ordinal))) continue;
                list.Add((k, e!.GetValue("InstanceId") as string ?? n));
            }
        }
        return list;
    }

    /// <summary>Whether the program holds the devnode in the ledger, once,
    /// alone, and no other devnode's WinUSB entry.</summary>
    static bool HoldsOnly(int pid, string devnode) =>
        HoldsOf(pid).Where(h => h.Kind == "WinUsb").Select(h => h.Of).ToList() is [var one]
        && one.Equals(devnode, StringComparison.OrdinalIgnoreCase)
        && WinUsbHolders(devnode) is [var holder] && holder.StartsWith($"{pid}-", StringComparison.Ordinal);

    static string HoldsText(PeerProcess p) => $"{p.Name} holds {string.Join(", ", HoldsOf(p.Pid).Where(h => h.Kind == "WinUsb").Select(h => h.Of).DefaultIfEmpty("none"))}";

    /// <summary>A GameCube adapter of the program, bound to WinUSB, with the
    /// state of that name submitted, or null after a failed check.</summary>
    static GcAdapter? BoundAdapter(PeerProcess p, string part, string state, HashSet<(int Port, string BusId)> touched)
    {
        string c = p.Send("create gc -");
        if (!Ok(c)) { Check($"{part}: {p.Name} creates a GameCube adapter", false, c); return null; }
        var (port, bus, vhci) = GcImport(p, c, touched);
        if (!WaitFor(() => GcNow(port, bus) != null, 15_000)) { Check($"{part}: the adapter of {p.Name} enumerates", false, $"vhci {vhci}"); return null; }
        string s = p.Send($"submit 0 {state} 1"), b = p.Send("bindwinusb");
        var now = GcNow(port, bus);
        bool on = Ok(s) && b is "OK bindwinusb Bound" or "OK bindwinusb AlreadyBound" && now != null && OnWinUsb(now.Devnode);
        if (!on) Check($"{part}: {p.Name} binds its adapter to WinUSB", false, $"{s}; {b}; {now?.Devnode ?? "no devnode"}");
        return on ? now : null;
    }

    /// <summary>The report a program that opens the adapter now reads: its
    /// WinUSB interface opened, the command every adapter driver sends first
    /// (0x13), and the first report after it. Null when the interface does
    /// not open or gives none.</summary>
    static byte[]? GcRead(string devnode)
    {
        const uint GENERIC_RW = 0xC0000000, FILE_SHARE_RW = 3, OPEN_EXISTING = 3, FILE_FLAG_OVERLAPPED = 0x40000000, PIPE_TRANSFER_TIMEOUT = 3;
        string? path = null;
        if (!WaitFor(() => (path = Native.InterfaceList(GcWinUsb, devnode).FirstOrDefault()) != null, 10_000)) return null;
        IntPtr file = Native.CreateFileW(path!, GENERIC_RW, FILE_SHARE_RW, IntPtr.Zero, OPEN_EXISTING, FILE_FLAG_OVERLAPPED, IntPtr.Zero);
        if (file == new IntPtr(-1)) return null;
        try
        {
            if (!WinUsb_Initialize(file, out IntPtr usb)) return null;
            try
            {
                uint ms = 500;
                WinUsb_SetPipePolicy(usb, 0x81, PIPE_TRANSFER_TIMEOUT, 4, ref ms);
                WinUsb_SetPipePolicy(usb, 0x02, PIPE_TRANSFER_TIMEOUT, 4, ref ms);
                if (!WinUsb_WritePipe(usb, 0x02, new byte[] { 0x13 }, 1, out _, IntPtr.Zero)) return null;
                var report = new byte[37];
                for (int i = 0; i < 10; i++)
                    if (WinUsb_ReadPipe(usb, 0x81, report, (uint)report.Length, out uint got, IntPtr.Zero) && got == report.Length && report[0] == 0x21)
                        return report;
                return null;
            }
            finally { WinUsb_Free(usb); }
        }
        finally { Native.CloseHandle(file); }
    }

    static string Port1(byte[]? report) => report == null ? "no report" : Convert.ToHexString(report, 1, 9);

    // Zg

    static void ZComesBackBound()
    {
        var touched = new HashSet<(int Port, string BusId)>();
        try
        {
            using var a = PeerProcess.Start("Zg");
            if (!ZGuarded(a, "Zg") || BoundAdapter(a, "Zg", "xbox-a", touched) is not { } own) return;
            byte[]? before = GcRead(own.Devnode);
            Check("Zg: a program that opens the bound adapter reads it", before != null, $"{own.Devnode} on vhci {own.Vhci}, port 1 {Port1(before)}");
            Check("Zg: the program's one WinUSB hold is on it", HoldsOnly(a.Pid, own.Devnode), HoldsText(a));
            for (int round = 1; round <= 3; round++)
            {
                string at = $"Zg: drop {round}:";
                long? arrived = ArrivedAt(own.Devnode);
                int reset = Tcp.ResetServerEnd(own.Port, a.Pid);
                var sw = Stopwatch.StartNew();
                GcAdapter? now = null;
                bool back = WaitFor(() => (now = GcNow(own.Port, own.Bus)) != null && ArrivedAt(now.Devnode) is { } t && t != arrived, 10_000);
                long backMs = sw.ElapsedMilliseconds;
                Check($"{at} the adapter is plugged in again on its vhci port and its devnode", reset == 1 && back && now == own,
                      $"{reset} reset, {(back ? $"{now!.Devnode} on vhci {now.Vhci} after {backMs} ms" : "not back")}, was {own.Devnode} on {own.Vhci}");
                if (!back) return;
                bool on = WaitFor(() => OnWinUsb(own.Devnode), 10_000);
                Check($"{at} it is on WinUSB, started", on, $"{Usb.Service(own.Devnode) ?? "no driver"}, {sw.ElapsedMilliseconds} ms after the drop");
                byte[]? after = GcRead(own.Devnode);
                Check($"{at} a program that opens it again reads the report it read before", before != null && after != null && after.AsSpan().SequenceEqual(before),
                      $"port 1 {Port1(before)} before, {Port1(after)} after");
                Check($"{at} the program's one WinUSB hold is still on it", HoldsOnly(a.Pid, own.Devnode), HoldsText(a));
                int left = Vhci.Stop("127.0.0.1", own.Port, own.Bus);
                Check($"{at} no attempt of the host controller's is left", left == 0, $"{left} canceled by the probe");
            }
            string d = a.Send("dispose");
            Check("Zg: once disposed and gone, the devnode has the reinstall flag and its entry is gone",
                  Ok(d) && WaitFor(() => HasLeft(own.Devnode) && ((ConfigFlags(own.Devnode) ?? 0) & 0x20) != 0 && !WinUsbEntryExists(own.Devnode), 35_000),
                  $"{d}; left {HasLeft(own.Devnode)}, ConfigFlags 0x{ConfigFlags(own.Devnode) ?? 0:X}, entry {WinUsbEntryExists(own.Devnode)}");
        }
        finally
        {
            foreach (var (port, busId) in touched) Vhci.Stop("127.0.0.1", port, busId);
        }
    }

    // Zh

    static void ZOtherArrivesAtTheDrop()
    {
        var touched = new HashSet<(int Port, string BusId)>();
        try
        {
            using var a = PeerProcess.Start("Zh-dropped");
            if (!ZGuarded(a, "Zh") || BoundAdapter(a, "Zh", "xbox-a", touched) is not { } own) return;
            byte[]? mine = GcRead(own.Devnode);
            Check("Zh: a program that opens the first adapter reads it", mine != null, $"{own.Devnode} on vhci {own.Vhci}, port 1 {Port1(mine)}");
            using var b = PeerProcess.Start("Zh-other");
            // Its first create sweeps and starts its server, so the ones
            // below plug in at once.
            string warm = b.Send("create gc -"), cold = b.Send("dispose");
            if (mine == null || !Ok(warm) || !Ok(cold)) { Check("Zh: the other program creates and disposes an adapter", Ok(warm) && Ok(cold), $"{warm} / {cold}"); return; }

            // The other program attaches some 5 ms after the command, and the
            // SDK plugs the dropped one in some 5 ms after the drop. Five
            // drops are what the SDK answers in a minute. The held one comes
            // first, while the first adapter has the lowest free vhci port,
            // which is the one an attach gets.
            foreach (int? lead in new int?[] { null, 40, 4, 0, -3 })
            {
                string at = lead == null ? "Zh: the other create while the first program is held up over the drop:"
                          : $"Zh: the other create {(lead >= 0 ? $"{lead} ms ahead of" : $"{-lead} ms after")} the drop:";
                var was = GcNow(own.Port, own.Bus);
                if (was == null) { Check($"{at} the first adapter is plugged in", false, "no import"); return; }
                long? arrived = ArrivedAt(was.Devnode);
                int reset;
                string cb;
                var sw = Stopwatch.StartNew();
                if (lead is { } ms)
                {
                    if (ms >= 0) { b.Post("create gc -"); WaitShort(ms); }
                    reset = Tcp.ResetServerEnd(own.Port, a.Pid);
                    sw.Restart();
                    if (ms < 0) { WaitShort(-ms); b.Post("create gc -"); }
                    cb = b.Receive("create gc -");
                }
                else
                {
                    using var frozen = Process.GetProcessById(a.Pid);
                    uint stop = NtSuspendProcess(frozen.Handle), go;
                    try
                    {
                        reset = Tcp.ResetServerEnd(own.Port, a.Pid);
                        sw.Restart();
                        WaitFor(() => !Vhci.Imported().Any(r => r.Port == own.Port && r.BusId == own.Bus), 5_000);
                        cb = b.Send("create gc -");
                    }
                    finally { go = NtResumeProcess(frozen.Handle); }
                    if (stop != 0 || go != 0) { Check($"{at} the first program is held up and let go", false, $"0x{stop:X8}, 0x{go:X8}"); return; }
                }
                if (!Ok(cb)) { Check($"{at} the other program creates its adapter", false, cb); return; }
                var (portB, busB, _) = GcImport(b, cb, touched);
                string bb = b.Send("bindwinusb");

                GcAdapter? first = null, other = null;
                bool both = WaitFor(() => (first = GcNow(own.Port, own.Bus)) != null && (other = GcNow(portB, busB)) != null
                                          && first.Vhci != other.Vhci && first.Devnode != other.Devnode
                                          && (first.Devnode != was.Devnode || ArrivedAt(first.Devnode) is { } t && t != arrived)
                                          && OnWinUsb(first.Devnode) && OnWinUsb(other.Devnode), 30_000);
                string where = $"{reset} reset, {bb}; the first one {(first == null ? "not plugged in" : $"on vhci {first.Vhci} as {first.Devnode}, {Usb.Service(first.Devnode) ?? "no driver"}")}, " +
                               $"the other {(other == null ? "not plugged in" : $"on vhci {other.Vhci} as {other.Devnode}, {Usb.Service(other.Devnode) ?? "no driver"}")}, was vhci {was.Vhci}, {sw.ElapsedMilliseconds} ms";
                Check($"{at} both adapters are plugged in, each on WinUSB", reset == 1 && Ok(bb) && both, where);
                if (first == null || other == null) return;
                if (lead == null)
                    Check($"{at} the other adapter has the vhci port and the devnode the first one had", other.Vhci == was.Vhci && other.Devnode == was.Devnode,
                          $"vhci {other.Vhci} as {other.Devnode}, was {was.Vhci} as {was.Devnode}");
                // A binding that followed its adapter to another devnode lets
                // the one it left go after it.
                Check($"{at} each program's one WinUSB hold is on its own adapter's devnode",
                      WaitFor(() => HoldsOnly(a.Pid, first.Devnode) && HoldsOnly(b.Pid, other.Devnode), 30_000), $"{HoldsText(a)}; {HoldsText(b)}");
                byte[]? ra = GcRead(first.Devnode), rb = GcRead(other.Devnode);
                Check($"{at} a program that opens each reads that controller's report", ra != null && rb != null && ra.AsSpan().SequenceEqual(mine) && !rb.AsSpan().SequenceEqual(mine),
                      $"port 1 {Port1(ra)} and {Port1(rb)}");

                string db = b.Send("dispose");
                Check($"{at} once the other adapter is disposed, its devnode is flagged with no entry and the first one keeps its binding and hold",
                      Ok(db) && WaitFor(() => HasLeft(other.Devnode) && ((ConfigFlags(other.Devnode) ?? 0) & 0x20) != 0 && !WinUsbEntryExists(other.Devnode), 35_000)
                      && GcNow(own.Port, own.Bus) == first && OnWinUsb(first.Devnode) && HoldsOnly(a.Pid, first.Devnode),
                      $"{db}; left {HasLeft(other.Devnode)}, ConfigFlags 0x{ConfigFlags(other.Devnode) ?? 0:X}, entry {WinUsbEntryExists(other.Devnode)}; {HoldsText(a)}");
                int left = Vhci.Stop("127.0.0.1", own.Port, own.Bus) + Vhci.Stop("127.0.0.1", portB, busB);
                Check($"{at} no attempt of the host controller's is left", left == 0, $"{left} canceled by the probe");
            }
            string d = a.Send("dispose");
            Check("Zh: once the first program disposes its adapter, neither program holds anything",
                  Ok(d) && WaitFor(() => HoldsOf(a.Pid).Count == 0 && HoldsOf(b.Pid).Count == 0, 35_000), $"{d}; {HoldsText(a)}; {HoldsText(b)}");
        }
        finally
        {
            foreach (var (port, busId) in touched) Vhci.Stop("127.0.0.1", port, busId);
        }
    }

    /// <summary>Wait a few milliseconds to the millisecond, which
    /// Thread.Sleep does not.</summary>
    static void WaitShort(int ms)
    {
        for (long start = Stopwatch.GetTimestamp(); Stopwatch.GetElapsedTime(start).TotalMilliseconds < ms;) Thread.SpinWait(50);
    }

    // Zi and V9

    static void ZExitAfterDrop()
    {
        foreach (int after in new[] { -1, 0, 20, 40, 70, 150 })
        {
            var touched = new HashSet<(int Port, string BusId)>();
            try
            {
                using var p = PeerProcess.Start("Zi");
                if (!ZGuarded(p, "Zi") || BoundAdapter(p, "Zi", "neutral", touched) is not { } own) return;
                ExitsClean(p, "Zi", own.Port, own.Bus, own.Devnode, after);
            }
            finally
            {
                foreach (var (port, busId) in touched) Vhci.Stop("127.0.0.1", port, busId);
            }
        }
    }

    static void VExitAfterDrop(HashSet<(int Port, string BusId)> touched)
    {
        foreach (int after in new[] { -1, 0, 15, 30, 45, 60, 90, 140, 250 })
        {
            using var p = PeerProcess.Start("V9");
            string c = p.Send("create composite -");
            if (!Ok(c)) { Check("V9: the program creates a composite", false, c); return; }
            string bus = "1-" + (int.Parse(PeerProcess.Field(c, "transport")!) + 1);
            int port = RecordUsbipPort(p.Pid);
            touched.Add((port, bus));
            ExitsClean(p, "V9", port, bus, PeerProcess.Field(c, "instance")!, after);
        }
    }

    /// <summary>The program exits without a dispose, <paramref name="after"/>
    /// ms after its device's connection drops, or with no drop below 0. What
    /// is left is read a second after the exit, longer than the plug-in
    /// takes.</summary>
    static void ExitsClean(PeerProcess p, string part, int port, string bus, string devnode, int after)
    {
        string at = after < 0 ? $"{part}: an exit with no drop:" : $"{part}: an exit {after} ms after the drop:";
        int pid = p.Pid;
        // A create returns once the device is plugged in, before Windows has
        // enumerated it.
        Check($"{at} the device is there before", WaitFor(() => Native.IsPresent(devnode), 15_000) && Vhci.Imported().Any(r => r.Port == port && r.BusId == bus), devnode);
        int reset = after < 0 ? 1 : Tcp.ResetServerEnd(port, pid);
        if (after > 0) Thread.Sleep(after);
        var sw = Stopwatch.StartNew();
        string q = p.Send("quit");
        bool exited = p.WaitExit(30_000);
        Check($"{at} the program ends", reset == 1 && Ok(q) && exited && p.ExitCode == 0, $"{reset} reset, {q}, exited {exited} in {sw.ElapsedMilliseconds} ms");
        if (!exited) return;
        Thread.Sleep(1000);
        var imports = Vhci.Imported().Where(r => r.Port == port && r.BusId == bus).ToList();
        int left = Vhci.Stop("127.0.0.1", port, bus);
        Check($"{at} no import and no attempt of the host controller's is left", imports.Count == 0 && left == 0, $"{imports.Count} import(s), {left} canceled by the probe");
        Check($"{at} its device is gone", WaitFor(() => HasLeft(devnode), 15_000), devnode);
        var holds = HoldsOf(pid);
        bool record = Native.OwnerRecords().ContainsValue(pid);
        Check($"{at} no owner record and no hold in the ledger is left", !record && holds.Count == 0,
              $"record {record}, holds {string.Join(", ", holds.Select(h => $@"{h.Kind}\{h.Of}").DefaultIfEmpty("none"))}");
        if (part == "Zi")
            Check($"{at} the devnode has the reinstall flag and no entry", ((ConfigFlags(devnode) ?? 0) & 0x20) != 0 && !WinUsbEntryExists(devnode),
                  $"ConfigFlags 0x{ConfigFlags(devnode) ?? 0:X}, entry {WinUsbEntryExists(devnode)}");
    }

    [DllImport("ntdll.dll")]
    static extern uint NtSuspendProcess(IntPtr process);
    [DllImport("ntdll.dll")]
    static extern uint NtResumeProcess(IntPtr process);

    [StructLayout(LayoutKind.Sequential)]
    struct DropPropKey { public Guid Fmtid; public uint Pid; }

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    static extern uint CM_Get_DevNode_PropertyW(uint dev, ref DropPropKey key, out uint type, out long value, ref uint size, uint flags);

    [DllImport("winusb.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool WinUsb_Initialize(IntPtr file, out IntPtr usb);
    [DllImport("winusb.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool WinUsb_Free(IntPtr usb);
    [DllImport("winusb.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool WinUsb_SetPipePolicy(IntPtr usb, byte pipe, uint policy, uint length, ref uint value);
    [DllImport("winusb.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool WinUsb_WritePipe(IntPtr usb, byte pipe, byte[] data, uint length, out uint sent, IntPtr overlapped);
    [DllImport("winusb.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool WinUsb_ReadPipe(IntPtr usb, byte pipe, byte[] data, uint length, out uint got, IntPtr overlapped);
}
