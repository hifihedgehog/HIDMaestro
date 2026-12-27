// "veto": a Dispose while another program keeps the controller's HID child
// open with no device notification registered, as Steam held the Sony
// personas' children on 2026-10-19. Windows lets such a handle veto a
// removal it queries (PNP_VetoOutstandingOpen), and until v2.0.0 a vetoed
// Dispose took 13 s and left the child's record with no Driver and no
// Service: every later create of that identity met problem 19
// (CM_PROB_REGISTRY), and no user-mode call could remove the record.
//
// A plain device's parent is a software device since 2.4.4, and the Dispose
// closes it. Windows then removes it with its children by surprise removal,
// which it asks no program about. A digitizer's parent is a root device, as
// a plain device's was up to 2.4.3. Its Dispose queries the removal first,
// as Safely Remove Hardware does, which changes nothing when a holder
// refuses it. Then a driver of protocol 5 fails its device when the Dispose
// asks, and Windows removes it by surprise removal as well. The persona is
// run on both, under ROOT through the library's test switch
// (PresentationPlan.MiceUnderRootForTest). Two holders are run on each, at
// an identity of its own made for this run:
//
//   still  never reads and lets go only when told. A create at the same
//          identity while it holds gets a new HID child that starts. Under
//          ROOT it is refused with the reason at its start wait's first
//          look: Windows keeps the previous life's devnodes until the last
//          handle closes, and a create at that instance id gets them back.
//   reads  reads its handle on a thread and closes it when a read fails, as
//          SDL's HIDAPI drivers do ("Read error, device is disconnected",
//          SDL_hidapi_luna.c, then HIDAPI_JoystickDisconnected).
//
// For each: the Dispose removes the parent while the handle is open, a
// create at the same identity once the holder let go starts its HID child
// with no problem code, and at the end no devnode and no record of the
// child is left without its driver. An Xbox 360 pad goes first with the same
// two holders: its Dispose closes two software devices, the HID parent and
// the XUSB companion above it, and both must be gone. Three Disposes with no
// holder are timed next. Then a record of a child without its driver, as such
// a removal left it, made in the registry on the child path of an identity of
// the run's own: the next create there must start its child on a path of its
// own (DeviceManager.ChildPrefixFor) and its Dispose must end within a hang
// bound. Last, dualshock-4-v2 and dualsense at their index's default
// identity, HM_0000 on the bench machine, whose record a vetoed removal of an
// older build broke on 2026-10-19. The persona is amazon-luna-usb, a gamepad
// (Generic Desktop 01:05).
//
// No check holds a step to how long it takes on a quiet machine. Each wait
// on Windows or the SDK is a hang detector past their own longest bounds
// (DisposeHangMs, CreateHangMs, WindowsHangMs), the create refused while a
// holder holds is judged by how its start wait ended, and the times are
// printed, so a loaded machine slows the run and fails nothing.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using HIDMaestro;
using HIDMaestro.Internal;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

internal static class Veto
{
    const string ProfileId = "amazon-luna-usb", PadId = "xbox-360-wired";
    const uint DN_STARTED = 0x8, DN_HAS_PROBLEM = 0x400;

    /// <summary>A hang detector for one Dispose, past the sum of the SDK's
    /// own bounds on its waits, under 200 s, while no other program holds
    /// the PnP lock: the driver's 2 s answer, the 5 s wait for the surprise
    /// removal, the parent's 120 s removal budget with the pnputil and devcon
    /// fallbacks after it (7 s each), a child's 2 s with its own, and
    /// Windows' wait of about 5.4 s on a holder that never reads. Load
    /// slows the steps inside those bounds. Unloaded, the Dispose of a root
    /// device took 200 ms with no holder and 7.5 s with one that never reads
    /// (the bench machine, 2026-10-19).</summary>
    static int DisposeHangMs => TimeoutScale.Apply(300_000);

    /// <summary>A hang detector for one create, past its own bounds: the
    /// previous life's removal (120 s), the wait for Windows' pending
    /// installs (30 s), up to three rounds of the registration gate and the
    /// start waits.</summary>
    static int CreateHangMs => TimeoutScale.Apply(600_000);

    /// <summary>A hang detector for a wait on Windows: a child that
    /// starts, an interface that appears, a devnode that leaves, a read that
    /// fails. Each takes milliseconds to seconds unloaded.</summary>
    static int WindowsHangMs => TimeoutScale.Apply(300_000);

    static int s_total, s_failures;

    static void Check(string name, bool ok, string detail = "")
    {
        s_total++;
        if (!ok) s_failures++;
        Console.WriteLine($"  [{(ok ? "PASS" : "FAIL")}] {name}{(detail.Length > 0 ? "  " + detail : "")}");
    }

    /// <param name="padAlone">The Xbox 360 pad's part alone.</param>
    public static int Run(bool padAlone)
    {
        Console.WriteLine("=== A Dispose while another program keeps the HID child open ===");
        using var ctx = new HMContext();
        ctx.LoadDefaultProfiles();
        ctx.InstallDriver();
        var profile = ctx.GetProfile(ProfileId) ?? throw new InvalidOperationException($"no {ProfileId}");
        // A controller on the USB/IP backend is unplugged, which no handle
        // refuses.
        using (var first = ctx.CreateController(profile))
            if (first.Backend == HMBackend.Usbip)
            {
                Console.WriteLine($"  [SKIP] {ProfileId}: the SDK's removal test: on USB/IP the Dispose unplugs the device, and no program's handle refuses that");
                return 0;
            }
        string run = $"pnp-notify-veto-{Environment.ProcessId:x}-{Environment.TickCount64:x}";

        // An Xbox 360 pad is two software devices, its HID parent below its
        // XUSB companion, and the Dispose closes both.
        var pad = ctx.GetProfile(PadId) ?? throw new InvalidOperationException($"no {PadId}");
        Hold(ctx, pad, run + "-pad-still", reads: false, underRoot: false);
        Hold(ctx, pad, run + "-pad-reads", reads: true, underRoot: false);
        if (padAlone) return Result();

        var times = new List<long>();
        for (int i = 0; i < 3; i++)
        {
            var free = ctx.CreateController(profile, run + "-free");
            var sw = Stopwatch.StartNew();
            free.Dispose();
            times.Add(sw.ElapsedMilliseconds);
        }
        // The time is a performance figure, printed. The check is a hang
        // detector past the SDK's own bounds on a Dispose (DisposeHangMs).
        times.Sort();
        Console.WriteLine($"  info: Disposes with no holder took {string.Join(", ", times)} ms");
        Check("three Disposes with no holder end, each inside the hang detector", times[2] < DisposeHangMs,
              $"{string.Join(", ", times)} ms, hang detector {DisposeHangMs} ms");

        foreach (bool underRoot in new[] { false, true })
        {
            PresentationPlan.MiceUnderRootForTest = underRoot;
            try
            {
                string where = underRoot ? "-root" : "";
                Hold(ctx, profile, run + where + "-still", reads: false, underRoot);
                Hold(ctx, profile, run + where + "-reads", reads: true, underRoot);
                Broken(ctx, profile, run + where + "-broken");
            }
            finally { PresentationPlan.MiceUnderRootForTest = false; }
        }

        // The default identity of index 0, HM_0000, whose child record a
        // vetoed removal of an older build left without its driver on the
        // bench machine on 2026-10-19. Elsewhere these pass as plain
        // creates.
        foreach (string id in new[] { "dualshock-4-v2", "dualsense" })
            Starts(ctx, ctx.GetProfile(id) ?? throw new InvalidOperationException($"no {id}"), null, $"{id} at its index's default identity");
        return Result();
    }

    static int Result()
    {
        Console.WriteLine();
        Console.WriteLine($"=== {s_total - s_failures}/{s_total} checks passed ===");
        return s_failures == 0 ? 0 : 1;
    }

    static void Hold(HMContext ctx, HMProfile profile, string key, bool reads, bool underRoot)
    {
        string kind = reads ? "reading holder" : "holder that never reads";
        Console.WriteLine($"  -- {kind}, identity {key}");
        var c = ctx.CreateController(profile, key);
        string parent = c.InstanceId!;
        string? companion = profile.Id == PadId ? Killed.Above(parent) : null;
        Check($"the parent is {(underRoot ? "a root device" : companion != null ? "a software device below its XUSB companion" : "a software device")}",
              parent.StartsWith(underRoot ? @"ROOT\" : @"SWD\", StringComparison.OrdinalIgnoreCase)
              && companion?.StartsWith(@"SWD\HIDMAESTRO\", StringComparison.OrdinalIgnoreCase) != false, $"{parent}{(companion != null ? " below " + companion : "")}");
        string? child = Children(parent).FirstOrDefault();
        Check("the controller's HID child starts", child != null && WaitStarted(child),
              child == null ? "no child" : $"{child}: {Describe(Status(child))}");

        SafeFileHandle? holder = child == null ? null : OpenChild(child);
        Check("the holder opened the HID child with no device notification", holder is { IsInvalid: false });
        System.Threading.Thread? reader = null;
        int readError = 0;
        long closedAt = -1;
        var clock = Stopwatch.StartNew();
        if (reads && holder is { IsInvalid: false } h)
        {
            reader = new System.Threading.Thread(() =>
            {
                var buf = new byte[512];
                while (ReadFile(h, buf, (uint)buf.Length, out _, IntPtr.Zero)) { }
                readError = Marshal.GetLastWin32Error();
                h.Dispose();
                closedAt = clock.ElapsedMilliseconds;
            }) { IsBackground = true };
            reader.Start();
        }

        long disposeAt = clock.ElapsedMilliseconds;
        var sw = Stopwatch.StartNew();
        c.Dispose();
        long disposeMs = sw.ElapsedMilliseconds;
        if (reader != null)
        {
            reader.Join(WindowsHangMs);
            Check("the reading holder's read failed and it closed its handle", closedAt >= 0,
                  closedAt >= 0 ? $"Win32 {readError}, {closedAt - disposeAt} ms after the Dispose began" : "still reading");
        }
        // A software device's close waits for no holder: 152 ms on the
        // development laptop on 2026-12-27. Under ROOT a holder that never
        // lets go has Windows refuse the removal query only
        // after waiting for it, 5,376 ms on the bench machine on 2026-10-19, and
        // the surprise removal after it took 2,081 ms. A reading holder lets go
        // inside that wait. Before v2.0.0 this Dispose took 13 s and broke the
        // child's record, which the record checks below catch. The bound is
        // the hang detector (DisposeHangMs): Windows' own wait for the holder
        // stretches with other work.
        Check($"the Dispose removed the parent{(companion != null ? " and its companion" : "")} while the handle was open, inside the hang detector",
              !Present(parent) && (companion == null || !Present(companion)) && disposeMs < DisposeHangMs,
              $"{disposeMs} ms (hang detector {DisposeHangMs} ms), parent {Describe(Status(parent))}, {(companion != null ? $"companion {Describe(Status(companion))}, " : "")}child record {Record(child)}");

        if (!reads && !underRoot)
            Starts(ctx, profile, key, "a create at the same identity while the holder still holds");
        if (!reads && underRoot)
        {
            // Refused at once means at the start wait's first look: every look
            // the create takes at the identity's devnode finds the previous
            // life still Windows' to remove (DN_WILL_BE_REMOVED,
            // DeviceOrchestrator.RemovalPending), so its wait ends there
            // rather than polling to its budget, and the refusal names the
            // holder. Load slows each step and changes no look. The time is
            // printed: 4.9 s on the Celeron on 2026-10-26, most of it the
            // previous life's removal waiting for a REMOVED notification the
            // held devnode does not send.
            const string refusal = "a create at the same identity while the holder still holds is refused at its start wait's first look, which finds the previous life still Windows' to remove, and says why";
            var looks = new List<bool>();
            var pending = DeviceOrchestrator.RemovalPending;
            DeviceOrchestrator.RemovalPending = id =>
            {
                bool p = pending(id);
                if (string.Equals(id, parent, StringComparison.OrdinalIgnoreCase)) lock (looks) looks.Add(p);
                return p;
            };
            Exception? thrown = null;
            bool created = false;
            sw.Restart();
            var creator = new System.Threading.Thread(() =>
            {
                try
                {
                    ctx.CreateController(profile, key).Dispose();
                    created = true;
                }
                catch (Exception e) { thrown = e; }
            }) { IsBackground = true };
            creator.Start();
            bool ended = creator.Join(CreateHangMs);
            long ms = sw.ElapsedMilliseconds;
            DeviceOrchestrator.RemovalPending = pending;
            bool[] seen;
            lock (looks) seen = looks.ToArray();
            Check(refusal, ended && !created && thrown != null && seen.Length > 0 && seen.All(p => p)
                           && thrown.Message.Contains("holds its HID child open", StringComparison.Ordinal),
                  !ended ? $"the create had not ended when the {CreateHangMs} ms hang detector did"
                  : created ? $"the create succeeded in {ms} ms"
                  : $"{ms} ms, its looks at the previous life [{string.Join(", ", seen)}], {thrown!.GetType().Name}: {thrown.Message}");
        }
        if (!reads)
        {
            holder?.Dispose();
            var gone = Stopwatch.StartNew();
            while (gone.ElapsedMilliseconds < WindowsHangMs && DeviceOrchestrator.RemovalPending(parent))
                System.Threading.Thread.Sleep(25);
            Console.WriteLine($"     the holder let go, and the previous life's devnode left {gone.ElapsedMilliseconds} ms later");
        }

        const string second = "a create at the same identity, once the holder let go, starts its HID child with no problem code";
        HMController? again = null;
        try
        {
            sw.Restart();
            again = ctx.CreateController(profile, key);
            long createMs = sw.ElapsedMilliseconds;
            string? child2 = Children(again.InstanceId!).FirstOrDefault();
            var (p2, s2, prob2) = child2 == null ? (false, 0u, 0u) : Status(child2);
            Check(second, child2 != null && p2 && (s2 & DN_STARTED) != 0 && (s2 & DN_HAS_PROBLEM) == 0,
                  $"{child2 ?? "no child"}: {Describe(p2, s2, prob2)}, create {createMs} ms");
        }
        catch (Exception e)
        {
            Check(second, false, $"{e.GetType().Name}: {e.Message}");
        }

        holder?.Dispose();
        string? last = again != null ? Children(again.InstanceId!).FirstOrDefault() ?? child : child;
        again?.Dispose();
        var settle = Stopwatch.StartNew();
        while (settle.ElapsedMilliseconds < WindowsHangMs && (Present(parent) || (last != null && Present(last))))
            System.Threading.Thread.Sleep(100);
        Check("at the end the identity's devnodes are gone", !Present(parent) && (last == null || !Present(last)),
              $"parent {Describe(Status(parent))}, child {(last == null ? "none" : Describe(Status(last)))}");
        Check("no record of the identity's HID child is left without its driver", last == null || !BrokenRecord(last),
              last == null ? "" : Record(last));
    }

    /// <summary>A record as an older build's vetoed removal left it on
    /// 2026-10-19: the identity's HID child record, out of the tree, with
    /// the persona's hardware ids and no Driver, Service or ClassGUID. Made
    /// here in the registry at an identity of this run's own, on the path the
    /// persona's child has, since a vetoed removal of this build no longer
    /// leaves one. The next create at that identity must start its child on a
    /// path of its own, its Dispose must not wait on the record, and the
    /// record is deleted after.</summary>
    static void Broken(HMContext ctx, HMProfile profile, string key)
    {
        Console.WriteLine($"  -- a record an older build left without its driver, identity {key}");
        string prefix = DeviceIdentity.ForKey(key, 0).ParentIdPrefix;
        string record = $@"HID\{PresentationPlan.Of(profile.Inner).Enumerator}\{prefix}&0000";
        using (var k = Registry.LocalMachine.CreateSubKey($@"SYSTEM\CurrentControlSet\Enum\{record}"))
        {
            k.SetValue("HardwareID", new[] { "HID\\VID_1949&PID_0419", "HID\\HIDMaestro", "HID_DEVICE_SYSTEM_GAME", "HID_DEVICE" },
                       RegistryValueKind.MultiString);
            k.SetValue("Capabilities", 0xE0, RegistryValueKind.DWord);
            k.SetValue("ConfigFlags", 0, RegistryValueKind.DWord);
        }
        Check("the identity's child record is out of the tree with no driver", BrokenRecord(record), $"{record}: {Record(record)}");
        Starts(ctx, profile, key, "the next create at that identity", notOn: record);
        try { Registry.LocalMachine.DeleteSubKeyTree($@"SYSTEM\CurrentControlSet\Enum\{record}", throwOnMissingSubKey: false); }
        catch (Exception e) { Console.WriteLine($"     the record was not deleted: {e.GetType().Name}"); }
        Check("the record made for the check is deleted", Record(record) == "gone", Record(record));
    }

    /// <summary>A create that must start its HID child with no problem code
    /// and leave no record without its driver, and a Dispose with no holder
    /// that ends inside the hang detector (DisposeHangMs).</summary>
    static void Starts(HMContext ctx, HMProfile profile, string? key, string what, string? notOn = null)
    {
        var sw = Stopwatch.StartNew();
        HMController? c = null;
        try { c = ctx.CreateController(profile, key); }
        catch (Exception e) { Check($"{what} starts its HID child with no problem code", false, $"{e.GetType().Name}: {e.Message}"); return; }
        long createMs = sw.ElapsedMilliseconds;
        string? child = Children(c.InstanceId!).FirstOrDefault();
        bool started = child != null && WaitStarted(child);
        var st = child == null ? (false, 0u, 0u) : Status(child);
        Check($"{what} starts its HID child with no problem code", started && st.Item3 == 0
              && (notOn == null || !string.Equals(child, notOn, StringComparison.OrdinalIgnoreCase)),
              $"{child ?? "no child"}: {Describe(st)}, create {createMs} ms");
        sw.Restart();
        c.Dispose();
        long disposeMs = sw.ElapsedMilliseconds;
        Check($"{what}: its Dispose with no holder ends inside the hang detector and leaves no record without its driver",
              disposeMs < DisposeHangMs && (child == null || !BrokenRecord(child)),
              $"{disposeMs} ms (hang detector {DisposeHangMs} ms), child record {Record(child)}");
    }

    /// <summary>A record of a HIDMaestro HID child that is not in the tree
    /// and has no Driver value.</summary>
    internal static bool BrokenRecord(string id)
    {
        if (Present(id)) return false;
        using var k = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Enum\{id}");
        if (k == null) return false;
        bool ours = k.GetValue("HardwareID") is string[] hw && hw.Any(h => h.Contains("HIDMaestro", StringComparison.OrdinalIgnoreCase));
        return ours && string.IsNullOrEmpty(k.GetValue("Driver") as string);
    }

    internal static string Record(string? id)
    {
        if (id == null) return "none";
        using var k = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Enum\{id}");
        if (k == null) return "gone";
        return $"Driver='{k.GetValue("Driver")}' Service='{k.GetValue("Service")}' ConfigFlags={k.GetValue("ConfigFlags")}";
    }

    internal static SafeFileHandle? OpenChild(string child)
    {
        var guid = new Guid("4D1E55B2-F16F-11CF-88CB-001111000030");
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < WindowsHangMs)
        {
            if (CM_Get_Device_Interface_List_SizeW(out uint len, ref guid, child, 0) == 0 && len > 1)
            {
                var buf = new char[len];
                if (CM_Get_Device_Interface_ListW(ref guid, child, buf, len, 0) == 0)
                {
                    string path = new string(buf).Split('\0', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
                    var h = CreateFileW(path, 0xC0000000, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
                    if (!h.IsInvalid) return h;
                    h.Dispose();
                }
            }
            System.Threading.Thread.Sleep(50);
        }
        return null;
    }

    /// <summary>The child's start, within the hang detector
    /// (WindowsHangMs): a start waits for the driver host, which other work
    /// on the machine slows. Problem 19 (CM_PROB_REGISTRY) ends the wait:
    /// no child starts on a record without its driver.</summary>
    internal static bool WaitStarted(string id)
    {
        var sw = Stopwatch.StartNew();
        while (true)
        {
            var st = Status(id);
            if (st.Present && (st.Status & DN_STARTED) != 0) return true;
            if (st.Present && st.Problem == 19 || sw.ElapsedMilliseconds > WindowsHangMs) return false;
            System.Threading.Thread.Sleep(50);
        }
    }

    internal static List<string> Children(string parent)
    {
        var list = new List<string>();
        if (CM_Locate_DevNodeW(out uint p, parent, 0) != 0 || CM_Get_Child(out uint c, p, 0) != 0) return list;
        do
        {
            var buf = new char[400];
            if (CM_Get_Device_IDW(c, buf, buf.Length, 0) == 0) list.Add(new string(buf, 0, Array.IndexOf(buf, '\0')));
        }
        while (CM_Get_Sibling(out c, c, 0) == 0);
        return list;
    }

    internal static bool Present(string id) => CM_Locate_DevNodeW(out _, id, 0) == 0;

    static (bool Present, uint Status, uint Problem) Status(string id)
    {
        // A child Windows enumerated but could not configure is not found
        // by a normal locate. A phantom locate finds it, and the status call
        // fails only for a devnode that is not in the tree.
        if (CM_Locate_DevNodeW(out uint d, id, 1) != 0) return (false, 0, 0);
        return CM_Get_DevNode_Status(out uint s, out uint prob, d, 0) == 0 ? (true, s, prob) : (false, 0, 0);
    }

    static string Describe((bool Present, uint Status, uint Problem) s) => Describe(s.Present, s.Status, s.Problem);

    static string Describe(bool present, uint status, uint problem) =>
        !present ? "not in the tree" : $"in the tree, status 0x{status:X8}, problem {problem}";

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] static extern uint CM_Locate_DevNodeW(out uint dn, string id, uint flags);
    [DllImport("cfgmgr32.dll")] static extern uint CM_Get_Child(out uint dn, uint parent, uint flags);
    [DllImport("cfgmgr32.dll")] static extern uint CM_Get_Sibling(out uint dn, uint dev, uint flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] static extern uint CM_Get_Device_IDW(uint dn, char[] buf, int len, uint flags);
    [DllImport("cfgmgr32.dll")] static extern uint CM_Get_DevNode_Status(out uint status, out uint problem, uint dn, uint flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] static extern uint CM_Get_Device_Interface_List_SizeW(out uint len, ref Guid g, string id, uint flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] static extern uint CM_Get_Device_Interface_ListW(ref Guid g, string id, char[] buf, uint len, uint flags);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool ReadFile(SafeFileHandle h, byte[] buf, uint len, out uint read, IntPtr ov);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern SafeFileHandle CreateFileW(string p, uint a, uint s, IntPtr sa, uint c, uint f, IntPtr t);
}
