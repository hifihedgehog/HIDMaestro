// Section E's last part: what an older program's create leaves in the way of
// this release's next create of a controller the machine has seen before.
// SwDeviceClose keeps a software device's record. The next create under its
// key takes the record over, and Windows installs nothing for it. A program
// on v1.12.0 that creates a controller changes two things such a create
// starts from:
//
//   - Each of its creates installs its own driver with
//     UpdateDriverForPlugAndPlayDevices. The UMDF service HIDMaestro names
//     the DLL of that package from then on, and a device whose record is
//     taken over starts on it, whatever driver the record names. So the
//     create marks the record for a new install first
//     (DriverDeploy.RefreshRecord).
//   - A program on v1.3.16 to v2.4.3 that creates an Xbox 360 controller
//     writes UpperFilters=xinputhid on the record of every device under a
//     name that starts with HIDMAESTRO or VID_ whose ControllerIndex is its
//     own controller's or the one in the record of any XUSB companion
//     (SetHidParentUpperFilterXinputhid, which 2.4.3 keeps off a VID_ name
//     without &IG_00). xinputhid attaches to none of these devices, but
//     Windows.Gaming.Input and GameInput read the string on the record. The
//     first lists no plain device whose parent has it, and the second takes
//     an Xbox 360 pad whose companion has it for an Xbox One pad. A program
//     that runs already keeps what it read as the pad arrived. So the
//     create takes the value off the records it uses again
//     (DeviceOrchestrator.TakeXinputhidOffRecord), and the program of a
//     running controller takes it off as it appears (RecordFilterWatch).
//
//   E8. A v1.12.0 program creates a controller. Its one cleanup of the
//       records of absent devices runs there, before the records this part
//       makes. The new program creates an xbox-360-wired and disposes it.
//       The record of its companion stays, with the transport index a
//       dualshock-4-v2 takes next. An xbox-360-wired and an xbox-series-xs
//       run beside it, each with a companion of its own. The program
//       disposes the three and creates three more under other keys, on the
//       same indexes. Then the v1.12.0 program creates an xbox-360-wired.
//       Control: the records the first three left name the filter, those
//       of the devices above the two Xbox pads' HID parents too. The records
//       of the three that run lose it at once, their input arrives, and a
//       program that starts now lists each of them as one did before the
//       v1.12.0 program's create, Windows.Gaming.Input under its IDs and
//       GameInput under its IDs and family. The new program disposes them
//       and creates a pad of another key, which sets this release's driver
//       up again: a new install would take the filter off as well, and none
//       is due then. The next create under each of the first three keys
//       takes the old records. They name no filter then,
//       Windows.Gaming.Input lists the pad once as it did the first time,
//       and its input arrives.
//   E9. For a plain pad, an xinputhid pad, a wired Xbox pad and an Xbox 360
//       pad: the new program creates it, its input arrives, and the program
//       disposes it. The v1.12.0 program creates a pad of its own. Control:
//       the UMDF service names v1.12.0's driver. The next create under the
//       key takes the same instance, runs this release's driver, and its
//       input arrives as the first one's did. A create that did not install
//       the driver threw HMDriverVersionException, and so did every one
//       after it.
//
// "oldfilter" runs this part alone.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using Microsoft.Win32;

internal static partial class Program
{
    static void SectionEOldFilter()
    {
        if (!File.Exists(Path.Combine(AppContext.BaseDirectory, "legacy", "v1.12.0", "CoexistPeer.exe")))
        {
            Check("E8: the v1.12.0 peer is built", false, "build CoexistCheck.csproj");
            return;
        }
        string? mainVer = EmbeddedDriverVer("hidmaestro.inf"), xusbVer = EmbeddedDriverVer("hidmaestro_xusb.inf");
        if (mainVer == null || xusbVer == null)
        {
            Check("E8: the SDK embeds both INFs' DriverVer", false, $"hidmaestro.inf {mainVer ?? "none"}, hidmaestro_xusb.inf {xusbVer ?? "none"}");
            return;
        }
        // From a driver store that holds this release's packages alone, to
        // one that holds none of v1.12.0's.
        Uninstall();
        try
        {
            using var nu = PeerProcess.Start("E8-new");
            string ri = nu.Send("install");
            using var old = PeerProcess.Start("E8-v1.12.0", "v1.12.0");
            string o1 = old.Send("create pad F0E8 coexist-e8-old");
            Check("E8: this release's driver is installed, and the v1.12.0 program creates", Ok(ri) && Ok(o1), $"{ri} / {o1}");
            if (!Ok(ri) || !Ok(o1)) return;
            OldFilter(nu, old, mainVer);
            nu.Send("dispose");
            OldDriver(nu, old, mainVer, xusbVer);
        }
        finally { Uninstall(); }
    }

    /// <summary>One controller of E8: the command that creates it, the IDs
    /// Windows.Gaming.Input and GameInput list it under, the family GameInput
    /// gives it, its HID parent, and the records that may not name the
    /// filter: the HID parent's, and the one of the device above
    /// it.</summary>
    sealed record FilterPad(string Profile, string Create, ushort Vid, ushort Pid, string Family, string Instance, string[] Records)
    {
        public bool Xbox => Profile.StartsWith("xbox", StringComparison.Ordinal);
        public string Entry => $"{Vid:X4}:{Pid:X4}={Family}";
        public string Named => string.Join(", ", Records.Select(r => $"{r}: {UpperFilters(r)}"));
    }

    /// <summary>How many controllers of these IDs Windows.Gaming.Input
    /// lists here. One of the machine's own counts the same before and
    /// after.</summary>
    static int Listed(ushort vid, ushort pid) => WgiPins.Raws().Count(r => r.HardwareVendorId == vid && r.HardwareProductId == pid);

    /// <summary>The three controllers of E8, created under keys that start
    /// with <paramref name="key"/>, the DualShock 4 on
    /// <paramref name="transport"/>, or null when one was not made.</summary>
    static List<FilterPad>? FilterPads(PeerProcess nu, string key, string? transport)
    {
        var pads = new List<FilterPad>();
        foreach (var (profile, vid, pid, family) in new (string, ushort, ushort, string)[]
                 { ("dualshock-4-v2", 0x054C, 0x09CC, "Hid"), ("xbox-360-wired", 0x045E, 0x028E, "Xbox360"), ("xbox-series-xs", 0x045E, 0x0B12, "XboxOne") })
        {
            // A device that is gone leaves the list a moment later.
            int before = Settled(vid, pid);
            string create = $"create profile {profile} {key}{profile}", token = IdentityToken(key + profile);
            string c = nu.Send(create);
            if (!Ok(c)) { Check($"E8: the new program creates {profile}", false, c); return null; }
            string inst = PeerProcess.Field(c, "instance")!;
            if (profile == "dualshock-4-v2")
                Check("E8: the new program's DualShock 4 is a software device on the transport index of the Xbox 360 controller before it",
                      inst.StartsWith(@"SWD\VID_054C&PID_09CC\", StringComparison.OrdinalIgnoreCase) && PeerProcess.Field(c, "transport") == transport,
                      $"{inst}, transport {PeerProcess.Field(c, "transport")}, was {transport}");
            // A wired pad has a companion where Windows.Gaming.Input knows
            // the class of the device above it, and is left alone elsewhere.
            string? above = profile == "xbox-360-wired" ? $@"SWD\HIDMAESTRO\{token}"
                : profile == "xbox-series-xs" ? $@"SWD\HIDMAESTRO_GIP\{token}" : null;
            if (profile == "xbox-series-xs" && !Native.IsPresent(above!))
            {
                Console.WriteLine($"  [INFO] E8: {profile} has no companion on this Windows, so no older program writes on its records");
                continue;
            }
            var pad = new FilterPad(profile, create, vid, pid, family, inst, above == null ? new[] { inst } : new[] { inst, above });
            Check($"E8: control: Windows.Gaming.Input lists {profile} once, and its records name no filter",
                  WaitFor(() => Listed(vid, pid) == before + 1, ScaledMs(15_000)) && !pad.Records.Any(NamesXinputhid),
                  $"{Listed(vid, pid)} listed, {before} before, {pad.Named}");
            pads.Add(pad);
        }
        return pads;
    }

    /// <summary><see cref="Listed"/>, once it has stayed the same for half a
    /// second.</summary>
    static int Settled(ushort vid, ushort pid)
    {
        int count = Listed(vid, pid);
        for (int same = 0; same < 5; Thread.Sleep(100))
        {
            int now = Listed(vid, pid);
            same = now == count ? same + 1 : 0;
            count = now;
        }
        return count;
    }

    static void OldFilter(PeerProcess nu, PeerProcess old, string mainVer)
    {
        WaitFor(() => WgiPins.Raws().Any(), 2000);
        string cx = nu.Send("create xbox - coexist-e8-slot");
        // The new program's own cleanup of absent records ends before the
        // dispose leaves one.
        string ps = nu.Send("phantomstats");
        string dx = nu.Send("dispose");
        if (!Ok(cx) || !Ok(ps) || !Ok(dx))
        {
            Check("E8: the new program creates and disposes an Xbox 360 controller", false, $"{cx} / {ps} / {dx}");
            return;
        }
        string? transport = PeerProcess.Field(cx, "transport");
        if (FilterPads(nu, "coexist-e8-", transport) is not { } gone) return;
        nu.Send("dispose");
        Check("E8: the three controllers are gone, and their records stay",
              WaitFor(() => gone.SelectMany(p => p.Records).All(r => !Native.IsPresent(r)), ScaledMs(15_000))
              && gone.SelectMany(p => p.Records).All(r => !UpperFilters(r).Contains("no record")), string.Join(", ", gone.Select(p => p.Named)));
        if (FilterPads(nu, "coexist-e8-run-", transport) is not { } running) return;

        ListedInANewProgram(running, "E8: control: a program that starts now lists the running", "");
        string o2 = old.Send("create xbox - coexist-e8-old-xbox");
        foreach (var pad in gone)
            Check($"E8: control: the v1.12.0 program's Xbox 360 controller writes xinputhid on the records {pad.Profile} left",
                  Ok(o2) && pad.Records.All(NamesXinputhid), $"{o2}, {pad.Named}");
        foreach (var pad in running)
            Check($"E8: the records of the running {pad.Profile} lose it again", WaitFor(() => !pad.Records.Any(NamesXinputhid), ScaledMs(2000)), pad.Named);
        ListedInANewProgram(running, "E8: a program that starts now lists the running", " as one did before the v1.12.0 program's create");
        Check("E8: the input of the running dualshock-4-v2 arrives", InputArrives(nu, running[0].Instance, false, out string where), where);
        int xboxPads = running.Count(p => p.Xbox);
        Check($"E8: the input of the {xboxPads} running Xbox pads arrives", WaitFor(() => SlotsWithInput().Count == xboxPads, ScaledMs(15_000)),
              $"XInput slots {string.Join(", ", SlotsWithInput())}");
        nu.Send("dispose");
        WaitFor(() => running.SelectMany(p => p.Records).All(r => !Native.IsPresent(r)), ScaledMs(15_000));

        string c3 = nu.Send("create pad F0E9 coexist-e8-other");
        Check("E8: control: the UMDF service names this release's driver, so the next create installs nothing", Ok(c3) && ConfiguredVersion() == mainVer,
              $"{c3}, the service names {ConfiguredVersion()} (this release {mainVer})");
        foreach (var pad in gone)
        {
            int none = Settled(pad.Vid, pad.Pid);
            string again = nu.Send(pad.Create);
            Check($"E8: the next create of {pad.Profile} takes its records and the filter off them",
                  Ok(again) && string.Equals(PeerProcess.Field(again, "instance"), pad.Instance, StringComparison.OrdinalIgnoreCase)
                  && !pad.Records.Any(NamesXinputhid), $"{again}, {pad.Named}");
            if (!Ok(again)) continue;
            Check($"E8: Windows.Gaming.Input lists {pad.Profile} once again", WaitFor(() => Listed(pad.Vid, pad.Pid) == none + 1, ScaledMs(15_000)),
                  $"{Listed(pad.Vid, pad.Pid)} listed, {none} before");
            Check($"E8: and the input of {pad.Profile} arrives", InputArrives(nu, pad.Instance, pad.Xbox, out string at), at);
            nu.Send("dispose");
            WaitFor(() => pad.Records.All(r => !Native.IsPresent(r)), ScaledMs(15_000));
        }
    }

    static void OldDriver(PeerProcess nu, PeerProcess old, string mainVer, string xusbVer)
    {
        int n = 0;
        foreach (var (profile, xusb) in new[]
        {
            ("dualshock-4-v2", false), ("xbox-series-xs-bt", false), ("xbox-series-xs", true), ("xbox-360-wired", true),
        })
        {
            string create = $"create profile {profile} coexist-e9-{profile}";
            bool xinput = profile.StartsWith("xbox", StringComparison.Ordinal);
            string first = nu.Send(create);
            string inst = PeerProcess.Field(first, "instance") ?? "", at = "";
            Check($"E9: control: {profile} is made and its input arrives", Ok(first) && InputArrives(nu, inst, xinput, out at), $"{first} / {at}");
            nu.Send("dispose");
            string o = old.Send($"create pad F1E{++n:X} coexist-e9-old-{profile}");
            string configured = ConfiguredVersion();
            Check("E9: control: the UMDF service names the v1.12.0 program's driver after that program's create",
                  Ok(o) && configured.StartsWith("1.12.0.", StringComparison.Ordinal), $"{o} / the service names {configured}");

            var before = new HashSet<string>(Native.InterfaceList(XusbGuid, null), StringComparer.OrdinalIgnoreCase);
            string second = nu.Send(create);
            Check($"E9: the next create of {profile} makes the same instance on this release's driver",
                  Ok(second) && string.Equals(PeerProcess.Field(second, "instance"), inst, StringComparison.OrdinalIgnoreCase)
                  && Native.RunsDriver(inst, mainVer) && ConfiguredVersion() == mainVer,
                  $"{second} / it names {Native.DriverVersionOf(inst)}, the service {ConfiguredVersion()} (this release {mainVer}), the first create took {PeerProcess.Field(first, "ms")} ms");
            if (!Ok(second)) continue;
            Check($"E9: and the input of {profile} arrives again", InputArrives(nu, inst, xinput, out at), at);
            if (xusb)
            {
                int transport = int.Parse(PeerProcess.Field(second, "transport")!, System.Globalization.CultureInfo.InvariantCulture);
                string? face = null;
                WaitFor(() => (face = OwnedXusb(before, transport)) != null, ScaledMs(15_000));
                string? companion = face == null ? null : Native.InstanceOfInterface(face);
                Check($"E9: and the XUSB interface of {profile} is on this release's companion", companion != null && Native.RunsDriver(companion, xusbVer),
                      companion == null ? "no XUSB interface" : $"{companion} runs {Native.DriverVersionOf(companion)} (this release {xusbVer})");
            }
            nu.Send("dispose");
        }
    }

    /// <summary>Whether the input a program streams to its one controller
    /// arrives: in an XInput slot for an Xbox pad, whose HID interface
    /// answers no ReadFile below xinputhid, and at a reader of the first
    /// HID interface for any other.</summary>
    static bool InputArrives(PeerProcess p, string instance, bool xinput, out string at)
    {
        p.Send("stream 0 0.95 125 0");
        if (xinput)
        {
            var slots = new List<int>();
            WaitFor(() => (slots = SlotsWithInput()).Count > 0, ScaledMs(15_000));
            at = slots.Count == 0 ? "no XInput slot carries it" : $"XInput slot {string.Join(", ", slots)}";
            return slots.Count > 0;
        }
        string? hid = null;
        WaitFor(() => (hid = Native.Subtree(instance).Skip(1).SelectMany(c => Native.InterfaceList(Native.HidGuid, c)).FirstOrDefault()) != null, ScaledMs(15_000));
        at = hid ?? "no HID interface";
        using var cap = hid == null ? null : HidCapture.Open(hid);
        return cap != null && Arrives(cap, ScaledMs(2000));
    }

    /// <summary>The XInput slots that carry the streamed input.</summary>
    static List<int> SlotsWithInput() => Enumerable.Range(0, 4).Where(s =>
        Native.XInputGetState((uint)s, out var st) == 0 && st.Gamepad.sThumbLX > 25000 && (st.Gamepad.wButtons & 0x1000) != 0).ToList();

    /// <summary>Starts a program and checks that Windows.Gaming.Input lists
    /// each controller there, and GameInput as one of its family, where
    /// Windows has GameInput.</summary>
    static void ListedInANewProgram(List<FilterPad> pads, string check, string after)
    {
        using var p = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, "lists " + string.Join(" ", pads.Select(x => x.Entry)))
        {
            UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true,
        })!;
        string text = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        string[]? Line(string name) => text.Split('\n').FirstOrDefault(l => l.StartsWith(name + ":", StringComparison.Ordinal))
            ?[(name.Length + 1)..].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        string[] wgi = Line("wgi") ?? Array.Empty<string>();
        string[]? gameInput = Line("gameinput");
        foreach (var pad in pads)
        {
            string ids = pad.Entry[..9];
            static string Of(string[] list, string ids) => string.Join(" ", list.Where(e => e.StartsWith(ids, StringComparison.Ordinal)).DefaultIfEmpty("nothing"));
            Check($"{check} {pad.Profile}{after}", wgi.Contains(ids) && gameInput?.Contains(pad.Entry) != false,
                  $"Windows.Gaming.Input {Of(wgi, ids)}, GameInput {(gameInput == null ? "is not on this machine" : Of(gameInput, ids))}");
        }
    }

    /// <summary>"lists [entries]": prints the controllers
    /// Windows.Gaming.Input and GameInput list in this program, such as
    /// 045E:028E and 045E:028E=Xbox360. Neither list is whole as a program
    /// starts, so each is read until it has every entry given and has stayed
    /// the same for a second, for up to ten.</summary>
    static int Lists(string[] entries)
    {
        static List<string> Steady(Func<List<string>> read, IEnumerable<string> want)
        {
            var sw = Stopwatch.StartNew();
            var list = read();
            for (long since = 0; sw.ElapsedMilliseconds - since < ScaledMs(1000) && sw.ElapsedMilliseconds < ScaledMs(10_000);)
            {
                Thread.Sleep(20);
                var now = read();
                if (!now.SequenceEqual(list) || want.Except(now).Any()) since = sw.ElapsedMilliseconds;
                list = now;
            }
            return list;
        }
        var wgi = Steady(() => WgiPins.Raws().Select(r => $"{r.HardwareVendorId:X4}:{r.HardwareProductId:X4}").OrderBy(id => id, StringComparer.Ordinal).ToList(),
                         entries.Select(e => e[..9]));
        Console.WriteLine($"wgi: {string.Join(" ", wgi)}");
        if (GameInputList.Start()) Console.WriteLine($"gameinput: {string.Join(" ", Steady(GameInputList.Now, entries))}");
        return 0;
    }

    /// <summary>The DriverVer of the package whose DLL UMDF loads for the
    /// HIDMaestro service, or what the service names when that has
    /// none.</summary>
    static string ConfiguredVersion()
    {
        string dll = WudfImagePath();
        return DriverVerOf(Path.Combine(Path.GetDirectoryName(dll) ?? "", "hidmaestro.inf")) ?? dll;
    }

    /// <summary>The upper filters a devnode's record names, or "none".</summary>
    static string UpperFilters(string instanceId)
    {
        using var record = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Enum\{instanceId}");
        return record == null ? "none, no record" : record.GetValue("UpperFilters") is string[] { Length: > 0 } f ? string.Join(",", f) : "none";
    }

    static bool NamesXinputhid(string instanceId) =>
        UpperFilters(instanceId).Split(',').Contains("xinputhid", StringComparer.OrdinalIgnoreCase);
}
