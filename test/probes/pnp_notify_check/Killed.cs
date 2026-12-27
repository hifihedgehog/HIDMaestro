// "killed": what a program that was ended leaves of a pad whose devices stand
// one below the other, and what the next pad of its identity finds.
//
// An Xbox 360 pad on UMDF2 is an XUSB companion, SWD\HIDMAESTRO\<token>, with
// the HID parent below it, SWD\VID_045E&PID_028E&REV_0114&IG_00\<token>. The
// HID parent of an Xbox One or Series pad on a cable is below the device with
// its setup class, SWD\HIDMAESTRO_GIP\<token>, and its companion beside that.
// All are software devices with SWDeviceLifetimeParentPresent, so they
// outlive their program, and the next program takes them down, the HID parent
// before the device above it (DeviceManager.InRemovalOrder). A software
// device that leaves by its own close keeps its record, and in it the
// ParentIdPrefix from which the HID device's path is made. When the device
// above goes first, Windows takes the HID parent out of the tree with it, and
// its removal as a child deletes the record, which the identity's next create
// then has to write again.
//
// A child process creates a pad under a key of this run's and is killed. In
// some of the cases this program has the pad's HID device open by then, and
// keeps it open. The pad's devices go in one of the two ways the library has:
// by a sweep, as before a program's first create, or by a create of the same
// key after the sweep, which finds them under its own identity. Then a pad is
// created under the key. With another profile, the killed program's HID
// parent, which has another name, must not come back beside it. With the same
// profile the names are the same, and the pad must be made once.
//
// Windows' own events tell what came, from before the removal to after the
// Dispose (CM_Register_Notification on every device instance).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using HIDMaestro;
using HIDMaestro.Internal;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

internal static class Killed
{
    /// <summary>The argument of the program that is killed.</summary>
    internal const string ChildArgument = "killed-child";

    const string PadId = "xbox-360-wired", WirelessId = "xbox-360-wireless", SeriesId = "xbox-series-xs";

    static int s_total, s_failures;

    static void Check(string name, bool ok, string detail = "")
    {
        s_total++;
        if (!ok) s_failures++;
        Console.WriteLine($"  [{(ok ? "PASS" : "FAIL")}] {name}{(detail.Length > 0 ? "  " + detail : "")}");
    }

    /// <summary>The program that is killed: a pad of
    /// <paramref name="profileId"/> under <paramref name="key"/>, held until
    /// the end. It prints the ID of the pad's HID parent.</summary>
    internal static int Child(string profileId, string key)
    {
        using var ctx = new HMContext(HMBackend.Umdf2);
        ctx.LoadDefaultProfiles();
        var c = ctx.CreateController(ctx.GetProfile(profileId)!, key);
        Console.WriteLine($"READY|{c.InstanceId}");
        Console.Out.Flush();
        // Killed from outside. A minute is for a parent that ended first.
        Thread.Sleep(60_000);
        c.Dispose();
        return 0;
    }

    internal static int Run(int watchMs)
    {
        Console.WriteLine("=== The pad of a killed program, and the next one of its identity ===");
        if (HMContext.MachineBackend == HMBackend.Usbip)
        {
            Console.WriteLine($"  [SKIP] {PadId}: the order in which a closed program's pad goes: on USB/IP Windows removes a pad's devices with their USB device");
            return 0;
        }
        using var ctx = new HMContext(HMBackend.Umdf2);
        ctx.LoadDefaultProfiles();
        ctx.InstallDriver();
        using var events = new InstanceEvents();
        DeviceOrchestrator.DiagTap = events.Say;
        foreach (bool held in new[] { false, true })
            foreach (string next in new[] { WirelessId, PadId })
                foreach (bool sweep in new[] { true, false })
                    Case(ctx, events, PadId, next, sweep, held, watchMs);
        // An older Windows.Gaming.Input has no use for the device with the
        // setup class, and the pad is made without it there.
        if (WindowsGamingInput.DropsGipDuplicates)
        {
            Case(ctx, events, SeriesId, SeriesId, sweep: true, held: false, watchMs);
            Case(ctx, events, SeriesId, PadId, sweep: false, held: false, watchMs);
        }
        DeviceOrchestrator.DiagTap = null;
        Console.WriteLine();
        Console.WriteLine($"=== {s_total - s_failures}/{s_total} checks passed ===");
        return s_failures == 0 ? 0 : 1;
    }

    static void Case(HMContext ctx, InstanceEvents events, string killedId, string nextId, bool sweep, bool held, int watchMs)
    {
        Console.WriteLine($"  -- {killedId}, its program killed{(held ? " while another has it open" : "")}, {(sweep ? "swept" : "taken down by the create")}, then {nextId} under the same key");
        string key = $"pnp-notify-killed-{Environment.ProcessId:x}-{Environment.TickCount64:x}";
        int failed = s_failures;
        string old = PadOfAKilledProgram(killedId, key, held, out SafeFileHandle? holder);
        string token = old[(old.LastIndexOf('\\') + 1)..], companion = $@"SWD\HIDMAESTRO\{token}";
        string AboveIn(string profileId) => profileId == SeriesId ? $@"SWD\HIDMAESTRO_GIP\{token}" : companion;
        static string Named(string profileId) => profileId == SeriesId ? "the device with its setup class" : "its XUSB companion";
        string above = AboveIn(killedId);
        string? oldChild = Veto.Children(old).FirstOrDefault();
        Check($"the pad outlives its program: its HID parent is in the tree with its HID device, below {Named(killedId)}",
              oldChild != null && Same(Above(old), above) && DeviceManager.IsPresent(companion) && held == (holder is { IsInvalid: false }),
              $"{oldChild ?? "nothing"} below {old} below {Above(old) ?? "nothing"}{(held ? ", open" : "")}");

        events.Clear();
        List<string> Left(params string?[] ids) => ids.Where(id => id != null && DeviceManager.IsPresent(id)).Select(id => id!).Distinct().ToList();
        string prefix = DeviceIdentity.ForKey(key, 0).ParentIdPrefix;
        void OwnClose() => Check("the HID parent left by its own close: its record is there, with the prefix of its HID device's path",
                                 Prefix(old) == prefix, $"{Prefix(old) ?? "no record of it, or none in it"}, identity {prefix}");
        if (sweep)
        {
            HMContext.RemoveAllVirtualControllers(HMCleanupScope.Orphaned, preserveInstall: true);
            var left = Left(old, above, companion);
            Check("the sweep takes the pad's software devices down", left.Count == 0, left.Count == 0 ? $"the HID parent: {events.Of(old)}" : $"left: {string.Join(", ", left)}");
            OwnClose();
        }
        string? parent = null;
        try
        {
            using var c = ctx.CreateController(ctx.GetProfile(nextId)!, key);
            parent = c.InstanceId!;
            string? child = Veto.Children(parent).FirstOrDefault();
            bool same = Same(parent, old);
            Check($"the next pad's HID parent has {(killedId == nextId ? "the old one's name" : "another name")}, below {Named(nextId)}, and its HID device starts",
                  same == (killedId == nextId) && Same(Above(parent), AboveIn(nextId)) && child != null && Veto.WaitStarted(child),
                  $"{child ?? "nothing"} below {parent} below {Above(parent)}");
            if (!sweep && !same) OwnClose();
            var sw = Stopwatch.StartNew();
            int came = same ? 1 : 0;
            while (sw.ElapsedMilliseconds < watchMs && events.Count(old, InstanceEvents.Enumerated) <= came) Thread.Sleep(20);
            var stale = same ? new() : Left(new[] { old, above }.Where(id => !Same(id, AboveIn(nextId))).ToArray());
            Check(same ? "the pad is made once" : "nothing of the killed program's pad comes back beside it",
                  events.Count(old, InstanceEvents.Enumerated) == came && stale.Count == 0,
                  $"{(stale.Count > 0 ? $"there: {string.Join(", ", stale)}; " : "")}the {(same ? "" : "old ")}HID parent: {events.Of(old)}; read for {sw.ElapsedMilliseconds} ms after the create");
        }
        catch (Exception e) when (e is HMResourceInUseException or InvalidOperationException)
        {
            Check("the next pad is made", false, $"{e.GetType().Name}: {e.Message}");
        }
        finally { holder?.Dispose(); }
        // The old HID device leaves when the last handle on it closes.
        var gone = Stopwatch.StartNew();
        while (gone.ElapsedMilliseconds < 60_000 && Left(old, parent, above, companion, oldChild).Count > 0) Thread.Sleep(20);
        var stay = Left(old, parent, above, companion, oldChild);
        Check("the Dispose leaves neither pad, and no record of the old HID device without its driver",
              stay.Count == 0 && (oldChild == null || !Veto.BrokenRecord(oldChild)),
              stay.Count == 0 ? $"record of the old HID device: {Veto.Record(oldChild)}" : $"left: {string.Join(", ", stay)}");
        if (parent != null)
        {
            // With the same name, the killed program's left once before it.
            int leaves = Same(parent, old) ? 2 : 1;
            while (gone.ElapsedMilliseconds < 60_000 && events.Count(parent, InstanceEvents.Removed) < leaves) Thread.Sleep(20);
            Check("the next pad's HID parent came once and left once",
                  events.Count(parent, InstanceEvents.Enumerated) == 1 && events.Count(parent, InstanceEvents.Removed) == leaves, events.Of(parent));
        }
        if (s_failures > failed) events.Print(token, prefix);
    }

    static bool Same(string? one, string? other) => string.Equals(one, other, StringComparison.OrdinalIgnoreCase);

    /// <summary>Has another program create a pad and kills it. Returns the ID
    /// of the pad's HID parent. With <paramref name="held"/>, this program
    /// opens the pad's HID device first.</summary>
    static string PadOfAKilledProgram(string profileId, string key, bool held, out SafeFileHandle? holder)
    {
        holder = null;
        using var child = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, $"{ChildArgument} {profileId} {key}")
                                        { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true })!;
        try
        {
            string? line;
            while ((line = child.StandardOutput.ReadLine()) != null)
                if (line.StartsWith("READY|", StringComparison.Ordinal))
                {
                    string parent = line["READY|".Length..];
                    if (held && Veto.Children(parent).FirstOrDefault() is { } hid) holder = Veto.OpenChild(hid);
                    return parent;
                }
            throw new InvalidOperationException($"{ChildArgument} {profileId} ended without a pad");
        }
        finally
        {
            child.Kill();
            child.WaitForExit();
        }
    }

    /// <summary>The ParentIdPrefix in a device's record, null with no record
    /// or no such value.</summary>
    static string? Prefix(string id)
    {
        using var k = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Enum\{id}");
        return k?.GetValue("ParentIdPrefix") as string;
    }

    /// <summary>The device above one in the tree, null with none.</summary>
    internal static string? Above(string id)
    {
        var name = new char[201];
        return CM_Locate_DevNodeW(out uint dev, id, 0) == 0 && CM_Get_Parent(out uint up, dev, 0) == 0
               && CM_Get_Device_IDW(up, name, name.Length, 0) == 0 ? new string(name, 0, Array.IndexOf(name, '\0')) : null;
    }

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] static extern uint CM_Locate_DevNodeW(out uint dev, string id, uint flags);
    [DllImport("cfgmgr32.dll")] static extern uint CM_Get_Parent(out uint parent, uint dev, uint flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] static extern uint CM_Get_Device_IDW(uint dev, char[] id, int length, uint flags);
}
