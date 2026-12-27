// "once": a Dispose takes each device of a pad out once.
//
// hmswd.exe removes a software device by taking a new handle to it with
// SwDeviceCreate, giving it that handle's lifetime and closing the handle.
// With another description, other flags or other IDs than the ones the
// device was made with, Windows takes it out, makes it again and starts it
// before it hands the handle over (SwDeviceSetLifetime on Learn). Every
// software device went that way through 2.4.3: its driver started once more
// at the Dispose, and it was removed a second time.
//
// One pad for each kind of software device the library makes: an Xbox 360
// pad below its XUSB companion, an Xbox Series pad below the device with its
// setup class and with the companion beside it, one over Bluetooth, and a
// DualShock 4 over USB, over Bluetooth and without a product string, whose
// device has no description. Windows' own events are read from before the
// Dispose until the last device is gone. In them each device is removed
// once, none is enumerated or started, and no interface of the pad arrives
// again. An interface that arrives for the first time is none of the
// device's own: Windows' GameInput service adds one to every pad a moment
// after the pad has started, and that moment can fall into the Dispose.
//
// Then a Dispose beside another controller whose records have its index. A
// software device's record keeps the index of its last life, and a create
// writes the new one once the device exists, so for a moment the record of a
// controller that comes back on another index still has the old one. A
// Dispose on that index in that moment closed the new device through 2.4.3.
// The check holds the moment still: it writes the old index back on the
// records of a running pad and disposes the pad that has that index now.
// "once index" runs this part alone.
//
// "once 10" makes ten rounds of each pad in place of two. A word after it is
// a profile, or the start of the names of several, that takes the place of
// the six, and "all" is every profile but the keyboards, mice, touch
// devices and pens, and gamecube-adapter-hid, which never starts: Windows
// refuses its report descriptor, as it does the real adapter's. A path that
// ends in .exe is another hmswd.exe that does the removals, as an older
// release's.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using HIDMaestro;
using HIDMaestro.Internal;
using Microsoft.Win32;

internal static class Once
{
    static readonly string[] Pads = { "xbox-360-wired", "xbox-series-xs", "xbox-series-xs-bt", "dualshock-4-v2", "dualshock-4-v2-bt" };

    /// <summary>The pads whose Dispose looks for devices by their index: one
    /// below its companion, one below the device with its setup class, and
    /// one on a Bluetooth node.</summary>
    static readonly string[] ByIndex = { "xbox-360-wired", "xbox-series-xs", "xbox-series-xs-bt" };

    /// <summary>What a hang is, for a device that has to go.</summary>
    const int HangMs = 60_000;

    static int s_total, s_failures;

    static void Check(string name, bool ok, string detail = "")
    {
        s_total++;
        if (!ok) s_failures++;
        Console.WriteLine($"  [{(ok ? "PASS" : "FAIL")}] {name}{(detail.Length > 0 ? "  " + detail : "")}");
    }

    internal static int Run(string[] args)
    {
        int rounds = 2;
        string? helper = null;
        var words = new List<string>();
        foreach (string a in args)
            if (int.TryParse(a, out int n)) rounds = n;
            else if (a.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) helper = a;
            else words.Add(a);
        Console.WriteLine($"=== A Dispose takes each device of a pad out once{(helper != null ? $", with {helper}" : "")} ===");
        if (HMContext.MachineBackend == HMBackend.Usbip)
        {
            Console.WriteLine($"  [SKIP] {Pads[0]}: how often its Dispose removes a software device: on USB/IP a pad has none");
            return 0;
        }
        using var ctx = new HMContext(HMBackend.Umdf2);
        ctx.LoadDefaultProfiles();
        ctx.InstallDriver();
        using var events = new InstanceEvents();
        DeviceOrchestrator.DiagTap = events.Say;
        bool index = words.Remove("index");
        var nameless = new HMProfileBuilder().FromProfile(ctx.GetProfile("dualshock-4-v2")!).Id("dualshock-4-v2-nameless").ProductString("").DeviceDescription(null).Build();
        var pads = words.Count > 0 ? words.SelectMany(w => Named(ctx, w)).DistinctBy(p => p.Id)
            : index ? Enumerable.Empty<HMProfile>()
            : Pads.Select(id => ctx.GetProfile(id)!).Append(nameless);
        foreach (var pad in pads)
            Pad(ctx, events, pad, rounds, helper);
        if (index || words.Count == 0)
            foreach (string id in ByIndex) Beside(ctx, events, ctx.GetProfile(id)!);
        DeviceOrchestrator.DiagTap = null;
        Console.WriteLine();
        Console.WriteLine($"=== {s_total - s_failures}/{s_total} checks passed ===");
        return s_failures == 0 ? 0 : 1;
    }

    static IEnumerable<HMProfile> Named(HMContext ctx, string word) =>
        ctx.GetProfile(word) is { } one ? new[] { one }
        : ctx.AllProfiles.Where(p => p.IsDeployable && p.SupportsBackend(HMBackend.Umdf2) && !p.Inner.DeliversEveryReport(p.Inner.GetOrBuildKeyboardMousePacker())
                                     && p.Id != "gamecube-adapter-hid" && (word == "all" || p.Id.StartsWith(word, StringComparison.OrdinalIgnoreCase)))
                         .OrderBy(p => p.Id, StringComparer.Ordinal);

    /// <summary>The software devices of <paramref name="c"/> that are
    /// there: its HID parent, its companion and the device above a wired
    /// pad.</summary>
    static List<string> SoftwareDevices(HMController c)
    {
        string parent = c.InstanceId!, token = parent[(parent.LastIndexOf('\\') + 1)..];
        return new[] { parent, $@"SWD\HIDMAESTRO\{token}", $@"SWD\HIDMAESTRO_GIP\{token}" }.Where(DeviceManager.IsPresent).ToList();
    }

    static string RecordOf(string device) => $@"SYSTEM\CurrentControlSet\Enum\{device}\Device Parameters";

    static void WriteIndex(IEnumerable<string> devices, int index)
    {
        foreach (string d in devices)
        {
            using var record = Registry.LocalMachine.OpenSubKey(RecordOf(d), writable: true)
                ?? throw new InvalidOperationException($"{d} has no Device Parameters");
            record.SetValue("ControllerIndex", index, RegistryValueKind.DWord);
        }
    }

    static int ReadIndex(string device)
    {
        using var record = Registry.LocalMachine.OpenSubKey(RecordOf(device));
        return record?.GetValue("ControllerIndex") is int n ? n : -1;
    }

    /// <summary>A pad K has an index and goes, a pad X takes the index, and K
    /// comes back on another one. K's records get their old index back, as
    /// they have it during K's create, and X is disposed.</summary>
    static void Beside(HMContext ctx, InstanceEvents events, HMProfile profile)
    {
        string name = $"{profile.Id}: a Dispose leaves another pad alone whose records have its index";
        string stem = $"pnp-notify-index-{Environment.ProcessId:x}-{Environment.TickCount64:x}";
        HMController? k = null, x = null;
        var records = new List<string>();
        int own = -1;
        try
        {
            k = ctx.CreateController(profile, stem + "-k");
            int old = k.TransportIndex;
            k.Dispose();
            k = null;
            x = ctx.CreateController(profile, stem + "-x");
            k = ctx.CreateController(profile, stem + "-k");
            own = k.TransportIndex;
            if (x.TransportIndex != old || own == old)
            {
                Check(name, false, $"not judged: K was on index {old}, X is on {x.TransportIndex}, and K is back on {own}");
                return;
            }
            var software = SoftwareDevices(k);
            var devices = software.Concat(Veto.Children(k.InstanceId!)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var others = SoftwareDevices(x).Concat(Veto.Children(x.InstanceId!)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            bool started = devices.Count > 1 && devices.Concat(others).All(Veto.WaitStarted);
            records = software;
            WriteIndex(records, old);

            events.Clear();
            var gone = x;
            x = null;
            gone.Dispose();
            // The events come through Windows' own queue, after the change
            // they tell of.
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < HangMs && others.Any(d => DeviceManager.IsPresent(d) || events.Count(d, InstanceEvents.Removed) == 0)) Thread.Sleep(10);
            Thread.Sleep(200);

            var hurt = devices.Where(d => !DeviceManager.IsPresent(d) || events.Count(d, InstanceEvents.Removed) > 0 || !Veto.WaitStarted(d)).ToList();
            var stayed = others.Where(DeviceManager.IsPresent).ToList();
            var moved = records.Where(d => ReadIndex(d) != old).ToList();
            var met = records.Where(d => events.Lines($"{d} has this index on its record").Count == 1).ToList();
            bool ok = started && hurt.Count == 0 && stayed.Count == 0 && moved.Count == 0 && met.Count == records.Count;
            Check(name, ok,
                  $"index {old}, the other pad on {own}: {devices.Count - hurt.Count} of its {devices.Count} devices still started, "
                  + $"{met.Count} of its {records.Count} records met on the way, {others.Count - stayed.Count} of {others.Count} own devices gone"
                  + (started ? "" : " | not every device had started before the Dispose")
                  + string.Concat(hurt.Select(d => $" | {d}: {events.Of(d)}")) + string.Concat(stayed.Select(d => $" | own {d} is still there"))
                  + string.Concat(moved.Select(d => $" | {d} no longer has index {old}")));
            if (!ok) events.Print(k.InstanceId![(k.InstanceId!.LastIndexOf('\\') + 1)..], DeviceIdentity.ForKey(stem + "-k", 0).ParentIdPrefix);
        }
        catch (Exception ex) { Check(name, false, $"{ex.GetType().Name}: {ex.Message}"); }
        finally
        {
            // Its own index again, by which its Dispose finds its devices.
            try { WriteIndex(records, own); } catch (Exception ex) { Check($"{profile.Id}: the records get their index back", false, ex.Message); }
            try { x?.Dispose(); } catch { }
            try { k?.Dispose(); } catch { }
        }
        var left = records.Where(DeviceManager.IsPresent).ToList();
        if (left.Count > 0) Check($"{profile.Id}: the other pad's own Dispose removes its devices", false, string.Join(", ", left));
    }

    static void Pad(HMContext ctx, InstanceEvents events, HMProfile profile, int rounds, string? helper)
    {
        string profileId = profile.Id;
        string key = $"pnp-notify-once-{Environment.ProcessId:x}-{Environment.TickCount64:x}";
        string prefix = DeviceIdentity.ForKey(key, 0).ParentIdPrefix, token = "";
        var devices = new List<string>();
        var again = new List<string>();
        var arrived = new List<string>();
        var times = new List<double>();
        int late = 0;
        for (int round = 1; round <= rounds; round++)
        {
            events.Clear();
            HMController c;
            try { c = ctx.CreateController(profile, key); }
            catch (Exception ex)
            {
                Check($"{profileId}: the create of round {round}", false, ex.Message);
                return;
            }
            string parent = c.InstanceId!;
            token = parent[(parent.LastIndexOf('\\') + 1)..];
            devices = new[] { parent, $@"SWD\HIDMAESTRO\{token}", $@"SWD\HIDMAESTRO_GIP\{token}" }
                .Concat(Veto.Children(parent)).Where(DeviceManager.IsPresent).ToList();
            bool started = devices.Count > 1 && devices.All(Veto.WaitStarted);

            var there = events.Clear(token, prefix);
            var sw = Stopwatch.StartNew();
            SwdDeviceFactory.HelperPathForTest = helper;
            try { c.Dispose(); }
            finally { SwdDeviceFactory.HelperPathForTest = null; }
            times.Add(sw.Elapsed.TotalMilliseconds);
            // The events come through Windows' own queue, after the change
            // they tell of.
            while (sw.ElapsedMilliseconds < HangMs && devices.Any(d => DeviceManager.IsPresent(d) || events.Count(d, InstanceEvents.Removed) == 0)) Thread.Sleep(10);
            Thread.Sleep(200);

            int before = again.Count + arrived.Count;
            if (!started) again.Add($"round {round}: not every device had started before the Dispose");
            foreach (string d in devices)
                if (events.Count(d, InstanceEvents.Removed) != 1 || events.Count(d, InstanceEvents.Enumerated) + events.Count(d, InstanceEvents.Started) > 0 || DeviceManager.IsPresent(d))
                    again.Add($"round {round}, {d}: {events.Of(d)}{(DeviceManager.IsPresent(d) ? ", still there" : "")}");
            var back = events.CameBack(there, token, prefix);
            arrived.AddRange(back.Select(i => $"round {round}, {i}"));
            late += events.Interfaces(InstanceEvents.Arrived, token, prefix).Count - back.Count;
            if (before == 0 && again.Count + arrived.Count > 0) events.Print(token, prefix);
        }
        times.Sort();
        Check($"{profileId}: its Dispose removes each device once and starts none again", again.Count == 0,
              $"{devices.Count} devices, {rounds} rounds, Dispose {times[times.Count / 2]:0} ms (median, {times[0]:0} to {times[^1]:0}){string.Concat(again.Select(a => " | " + a))}");
        Check($"{profileId}: no interface of it arrives again during its Dispose", arrived.Count == 0,
              arrived.Count == 0 ? $"{events.Interfaces(InstanceEvents.Left, token, prefix).Count} left in the last round, {late} arrived for the first time in {rounds} rounds" : string.Join(" | ", arrived));
    }
}
