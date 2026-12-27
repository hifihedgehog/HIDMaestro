// The presentation plan of every catalog profile and of the builder
// cases below, against the golden record presentation-plan.txt, which
// holds the decisions of master 3dd5e2a lifted into PresentationPlan with
// nothing changed. A field may differ from its golden line only when
// presentation-plan-changes.txt lists that profile, field and new value,
// with the lane that made the change and its reason, and every listed
// change must happen. The golden file is never written again to absorb a
// change: an intended change goes in the change list. A field no plan has
// any more goes in Retired.
//
//   LayoutAuditCheck --record-plan <file>   write the record, for the
//                                           commit that lifts the decisions

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using HIDMaestro;
using HIDMaestro.Internal;

internal static class PresentationPlanCheck
{
    /// <summary>The profiles the record covers, by id: every catalog
    /// profile, and the profiles a program builds in code that the plan
    /// must decide the same way.</summary>
    internal static List<(string Id, HMProfile Profile)> Cases(HMContext ctx)
    {
        var list = ctx.AllProfiles.Select(p => (p.Id, p)).ToList();

        // A Microsoft-VID custom profile with "xbox" in its name, the shape
        // output_perf_bench builds, which gets the XUSB companion.
        var wheel = new HidDescriptorBuilder()
            .Joystick()
            .AddStick("Left", bits: 16)
            .AddTrigger("Left", bits: 8)
            .AddTrigger("Right", bits: 8)
            .AddButtons(10)
            .AddPidFfbBlock();
        list.Add(("builder/045e-xbox", new HMProfileBuilder()
            .Id("xbox-dual-gate-wheel").Name("Xbox Dual Gate Wheel (bench)").Vendor("Bench")
            .Vid(0x045E).Pid(0xB719).ProductString("Xbox Dual Gate Wheel")
            .Type("wheel").Connection("usb").FromDescriptorBuilder(wheel).Build()));

        // The same without "xbox": a Microsoft-VID device that is no
        // XInput device.
        list.Add(("builder/045e-plain", new HMProfileBuilder()
            .Id("bench-wheel").Name("Bench Wheel").Vendor("Bench")
            .Vid(0x045E).Pid(0xB71A).ProductString("Bench Wheel")
            .Type("wheel").Connection("usb").FromDescriptorBuilder(wheel).Build()));

        // The battery's custom profile (HIDMaestroTest make-custom-profile,
        // PadForge's HMaestroProfileCatalog.BuildCustomProfile), BEEF:F000.
        var pad = new HidDescriptorBuilder()
            .Gamepad()
            .AddStick("Left", 16)
            .AddStick("Right", 16)
            .AddTrigger("Left", 16)
            .AddTrigger("Right", 16)
            .AddHat()
            .AddButtons(11);
        list.Add(("builder/beef-f000", new HMProfileBuilder()
            .Id("padforge-custom").Name("PadForge Custom (regression)").Vendor("Custom")
            .Vid(0xBEEF).Pid(0xF000).ProductString("PadForge Game Controller")
            .ManufacturerString("PadForge").Type("gamepad").Connection("usb")
            .FromDescriptorBuilder(pad).Build()));

        // A builder copy of each xinputhid catalog profile.
        foreach (var p in ctx.AllProfiles
                     .Where(p => string.Equals(p.DriverMode, "xinputhid", StringComparison.OrdinalIgnoreCase))
                     .OrderBy(p => p.Id, StringComparer.Ordinal).ToList())
            list.Add(("builder/copy-" + p.Id, new HMProfileBuilder().FromProfile(p).Build()));

        return list.OrderBy(c => c.Id, StringComparer.Ordinal).ToList();
    }

    /// <summary>Which profiles a program builds have their parent in a
    /// container of their own, by type and descriptor. A digitizer's stays
    /// under ROOT\HIDClass, and so does the parent of an "other" profile
    /// whose descriptor is a touch device or a pen, the shape a program built
    /// before those types existed. An "other" profile that is a pad, a mouse
    /// or a keyboard is a plain device like any.</summary>
    internal static void Digitizers(Action<string, bool, string> check)
    {
        var touchscreen = new HidDescriptorBuilder().Touchscreen();
        var touchpad = new HidDescriptorBuilder().Touchpad();
        var pen = new HidDescriptorBuilder().Pen();
        var pad = new HidDescriptorBuilder().Gamepad().AddStick("Left", 16).AddButtons(11);
        foreach (var (type, what, descriptor, underRoot) in new[]
        {
            ("touchscreen", "a touch screen", touchscreen, true),
            ("touchpad", "a touchpad", touchpad, true),
            ("pen", "a pen", pen, true),
            ("other", "a touch screen", touchscreen, true),
            ("other", "a touchpad", touchpad, true),
            ("other", "a pen", pen, true),
            ("other", "a pad", pad, false),
            ("other", "a mouse", new HidDescriptorBuilder().Mouse(), false),
            ("other", "a keyboard", new HidDescriptorBuilder().Keyboard(), false),
            ("gamepad", "a pad", pad, false),
        })
        {
            var plan = PresentationPlan.Of(new HMProfileBuilder()
                .Id("check-place").Name("Check Place").Vendor("Bench").Vid(0x1209).Pid(0x0010)
                .ProductString("Check Place").Type(type).Connection("usb").FromDescriptorBuilder(descriptor).Build().Inner);
            check($"plan of {what} of type {type}: its parent is {(underRoot ? @"under ROOT\HIDClass" : "a software device in its own container")}",
                  underRoot
                      ? plan.Path == PresentationPlan.CreatePath.Root && plan.Enumerator == "HIDClass"
                        && plan.HardwareIds.SequenceEqual(new[] { @"root\VID_1209&PID_0010", @"root\HIDMaestro" })
                      : plan.Path == PresentationPlan.CreatePath.OwnContainer && plan.Enumerator == "VID_1209&PID_0010"
                        && plan.HardwareIds.SequenceEqual(new[] { @"root\VID_1209&PID_0010&REV_0100", @"root\VID_1209&PID_0010", @"root\HIDMaestro" }),
                  $"{plan.Path}, {plan.Enumerator}, {string.Join(" ", plan.HardwareIds)}");
        }
    }

    /// <summary>The golden record's fields that the plan has no longer, each
    /// with the reason.</summary>
    static readonly (string Field, string Why)[] s_retired =
    {
        ("upperFilterTripwire",
         "it put the string xinputhid on the HID parent of a pad with an XUSB companion, so that Windows.Gaming.Input left the pad to the companion. " +
         "Since 2.4.4 that parent is below the companion, whose setup class XnaComposite counts the HID device to it, and no plan asks for the string there"),
    };

    internal static string Record(HMContext ctx) =>
        string.Concat(Cases(ctx).Select(c => PresentationPlan.Of(c.Profile.Inner).Describe(c.Id)));

    /// <summary>The records a running controller keeps free of the filter
    /// xinputhid (RecordFilterWatch.RecordsOf). A program on v1.3.16 to
    /// v2.4.3 writes it on names that start with HIDMAESTRO or VID_: the HID
    /// parent's, an Xbox 360 pad's companion and the device above a wired
    /// Xbox One or Series pad's parent. The parent of a Bluetooth Xbox pad has
    /// it from the INF, and a companion below such a parent keeps it on
    /// purpose. Returns the number of failures.</summary>
    internal static int WatchedRecords(HMContext ctx, Action<string, bool, string> check)
    {
        const string token = "HM_0123456789ABCDEF";
        var wrong = new List<string>();
        int plain = 0, pads360 = 0, wired = 0, none = 0;
        foreach (var (id, profile) in Cases(ctx))
        {
            var plan = PresentationPlan.Of(profile.Inner);
            string? parent = plan.ParentId(token);
            var want = new List<string>();
            if (parent != null && !plan.HardwareIds.Contains(@"root\HIDMaestroXinputBus")
                && (parent.StartsWith(@"SWD\VID_", StringComparison.Ordinal) || parent.StartsWith(@"SWD\HIDMAESTRO", StringComparison.Ordinal)))
            {
                want.Add(parent);
                if (plan.CompanionHardwareIds.Contains(@"root\HIDMaestroXusbPad")) { want.Add($@"SWD\HIDMAESTRO\{token}"); pads360++; }
                else if (plan.CompanionHardwareIds.Count > 0) { want.Add($@"SWD\HIDMAESTRO_GIP\{token}"); wired++; }
                else plain++;
            }
            else none++;
            var got = parent == null ? new List<string>() : RecordFilterWatch.RecordsOf(plan, parent, token).ToList();
            if (!got.SequenceEqual(want)) wrong.Add($"{id}: {string.Join(" ", got)}, not {string.Join(" ", want)}");
        }
        bool ok = wrong.Count == 0 && plain > 0 && pads360 > 0 && none > 0;
        check("a running controller keeps xinputhid off every record an older program writes it on", ok,
              ok ? $"{plain} with one record, {pads360} with their XUSB companion's, {wired} with the one of the device above, {none} with none" : string.Join("; ", wrong.Take(5)));
        return ok ? 0 : 1;
    }

    static Dictionary<string, string> Parse(string text)
    {
        var d = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var raw in text.Split('\n'))
        {
            string line = raw.TrimEnd('\r');
            if (line.Length == 0) continue;
            int eq = line.IndexOf('=');
            d[line.Substring(0, eq)] = line.Substring(eq + 1);
        }
        return d;
    }

    /// <summary>Compares the record with the golden file and the change
    /// list, prints every difference, and returns the number of
    /// failures.</summary>
    internal static int Compare(HMContext ctx, string goldenPath, string changesPath, Action<string, bool, string> check)
    {
        var golden = Parse(File.ReadAllText(goldenPath));
        var now = Parse(Record(ctx));
        // "<id> <field>=<value> | <lane> | <reason>", or "<id> <field>=<absent>"
        // for a line the change removes.
        var listed = new Dictionary<string, (string Value, string Why)>(StringComparer.Ordinal);
        if (File.Exists(changesPath))
            foreach (var raw in File.ReadAllLines(changesPath))
            {
                string line = raw.Trim();
                if (line.Length == 0 || line.StartsWith('#')) continue;
                string[] parts = line.Split(" | ");
                if (parts.Length != 3) throw new FormatException($"{changesPath}: '{line}' is not '<id> <field>=<value> | <lane> | <reason>'.");
                int eq = parts[0].IndexOf('=');
                listed.Add(parts[0].Substring(0, eq), (parts[0].Substring(eq + 1), parts[1] + ": " + parts[2]));
            }

        int fails = 0, changed = 0;
        foreach (var (field, why) in s_retired)
        {
            var dropped = golden.Keys.Where(k => k.EndsWith(" " + field, StringComparison.Ordinal)).ToList();
            foreach (string key in dropped) golden.Remove(key);
            var left = now.Keys.Concat(listed.Keys).Where(k => k.EndsWith(" " + field, StringComparison.Ordinal)).ToList();
            bool gone = dropped.Count > 0 && left.Count == 0;
            if (!gone) fails++;
            check($"plan field {field}: retired, and no plan or listed change has it", gone, gone ? why : string.Join(", ", left.Take(5)));
        }
        foreach (string key in golden.Keys.Union(now.Keys).Union(listed.Keys).OrderBy(k => k, StringComparer.Ordinal))
        {
            string was = golden.TryGetValue(key, out var g) ? g : "<absent>";
            string isNow = now.TryGetValue(key, out var n) ? n : "<absent>";
            bool hasEntry = listed.TryGetValue(key, out var entry);
            if (was == isNow)
            {
                if (hasEntry) { check($"plan {key}: the listed change to '{entry.Value}' did not happen", false, ""); fails++; }
                continue;
            }
            bool ok = hasEntry && entry.Value == isNow;
            if (ok) changed++;
            else fails++;
            check($"plan {key}: '{was}' -> '{isNow}'", ok, ok ? entry.Why : (hasEntry ? $"listed as '{entry.Value}'" : "not in the change list"));
        }
        Console.WriteLine($"  plan record: {now.Count} lines, {changed} listed change(s), {fails} failure(s)");
        return fails;
    }
}
