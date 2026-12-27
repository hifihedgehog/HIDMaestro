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
//   - A program on v1.3.16 to v2.4.2 that creates an Xbox 360 controller
//     writes UpperFilters=xinputhid on the record of every parent named
//     VID_vvvv&PID_pppp whose ControllerIndex the record of an XUSB
//     companion has as well (SetHidParentUpperFilterXinputhid).
//     Windows.Gaming.Input lists no device below that filter, so the create
//     takes the value off first (DeviceOrchestrator.CreateSoftwareParent).
//
//   E8. A v1.12.0 program creates a controller. Its one cleanup of the
//       records of absent devices runs there, before the records this part
//       makes. The new program creates an xbox-360-wired and disposes it.
//       The record of its companion stays, with the transport index a
//       dualshock-4-v2 takes next. Then the v1.12.0 program creates an
//       xbox-360-wired. Control: the running DualShock 4's record names the
//       filter, and still does once the DualShock 4 is disposed. The new
//       program creates a pad of another key, which sets this release's
//       driver up again: a new install would take the filter off as well,
//       and none is due then. The next create under the DualShock 4's key
//       takes its record. It names no filter then, the parent runs without
//       it, Windows.Gaming.Input lists the pad as it did the first time,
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
using System.IO;
using System.Linq;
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

    static void OldFilter(PeerProcess nu, PeerProcess old, string mainVer)
    {
        // A DualShock 4 of the machine's own counts the same before and after.
        int Listed() => WgiPins.Raws().Count(r => r.HardwareVendorId == 0x054C && r.HardwareProductId == 0x09CC);
        int before = 0;
        WaitFor(() => (before = Listed()) > 0, 2000);

        string cx = nu.Send("create xbox - coexist-e8-slot");
        // The new program's own cleanup of absent records ends before the
        // dispose leaves one.
        string ps = nu.Send("phantomstats");
        string dx = nu.Send("dispose");
        string c1 = nu.Send("create profile dualshock-4-v2 coexist-e8");
        if (!Ok(cx) || !Ok(ps) || !Ok(dx) || !Ok(c1))
        {
            Check("E8: the new program creates", false, $"{cx} / {ps} / {dx} / {c1}");
            return;
        }
        string inst = PeerProcess.Field(c1, "instance")!;
        Check("E8: the new program's DualShock 4 is a software device on the transport index of the Xbox 360 controller before it",
              inst.StartsWith(@"SWD\VID_054C&PID_09CC\", StringComparison.OrdinalIgnoreCase)
              && PeerProcess.Field(c1, "transport") == PeerProcess.Field(cx, "transport"),
              $"{inst}, transport {PeerProcess.Field(c1, "transport")}, was {PeerProcess.Field(cx, "transport")}");
        Check("E8: its record names no filter", !NamesXinputhid(inst), $"UpperFilters {UpperFilters(inst)}");
        Check("E8: control: Windows.Gaming.Input lists it", WaitFor(() => Listed() == before + 1, ScaledMs(15_000)), $"{Listed()} listed, {before} before");

        string o2 = old.Send("create xbox - coexist-e8-old-xbox");
        Check("E8: control: the v1.12.0 program's Xbox 360 controller writes xinputhid on the running DualShock 4's record",
              Ok(o2) && Native.IsStarted(inst) && NamesXinputhid(inst), $"{o2}, UpperFilters {UpperFilters(inst)}");
        nu.Send("dispose");
        bool left = WaitFor(() => !Native.IsPresent(inst) && Listed() == before, ScaledMs(15_000));
        Check("E8: control: the record still names it once the DualShock 4 is disposed", left && NamesXinputhid(inst),
              $"{Native.StatusOf(inst)}, {Listed()} listed, UpperFilters {UpperFilters(inst)}");
        string c3 = nu.Send("create pad F0E9 coexist-e8-other");
        Check("E8: control: the UMDF service names this release's driver, so the next create installs nothing", Ok(c3) && ConfiguredVersion() == mainVer,
              $"{c3}, the service names {ConfiguredVersion()} (this release {mainVer})");

        string c2 = nu.Send("create profile dualshock-4-v2 coexist-e8");
        Check("E8: the next create under its key takes that record", Ok(c2) && string.Equals(PeerProcess.Field(c2, "instance"), inst, StringComparison.OrdinalIgnoreCase), c2);
        if (!Ok(c2)) return;
        Check("E8: and takes the filter off it", !NamesXinputhid(inst), $"UpperFilters {UpperFilters(inst)}");
        string[] stack = Native.StackOf(inst);
        Check("E8: the DualShock 4's parent runs without xinputhid",
              Native.IsStarted(inst) && stack.Length > 0 && !stack.Any(d => d.EndsWith(@"\xinputhid", StringComparison.OrdinalIgnoreCase)), string.Join(" ", stack));
        Check("E8: Windows.Gaming.Input lists it again", WaitFor(() => Listed() == before + 1, ScaledMs(15_000)), $"{Listed()} listed, {before} before");
        Check("E8: and its input arrives", InputArrives(nu, inst, xinput: false, out string at), at);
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
            int slot = -1;
            WaitFor(() =>
            {
                for (uint s = 0; s < 4; s++)
                    if (Native.XInputGetState(s, out var st) == 0 && st.Gamepad.sThumbLX > 25000 && (st.Gamepad.wButtons & 0x1000) != 0)
                    { slot = (int)s; return true; }
                return false;
            }, ScaledMs(15_000));
            at = slot < 0 ? "no XInput slot carries it" : $"XInput slot {slot}";
            return slot >= 0;
        }
        string? hid = null;
        WaitFor(() => (hid = Native.Subtree(instance).Skip(1).SelectMany(c => Native.InterfaceList(Native.HidGuid, c)).FirstOrDefault()) != null, ScaledMs(15_000));
        at = hid ?? "no HID interface";
        using var cap = hid == null ? null : HidCapture.Open(hid);
        return cap != null && Arrives(cap, ScaledMs(2000));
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
