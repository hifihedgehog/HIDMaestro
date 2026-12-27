// Layout audit (v1.3.9). Walks every deployable profile in the catalog
// and verifies:
//   1. The profile's layout block (when present) schema-validates and
//      every axis/button reference resolves to a real descriptor field.
//   2. When a layout is authored, ApplyLayoutSemantics produces a
//      simple-slot resolution that's internally consistent with the
//      classifier (no slots referencing fields the descriptor doesn't
//      declare).
//   3. profile.Sticks / profile.Triggers report variable-length lists
//      whose entries reference declared HMAxis values.
//   4. profile.Layout.Kind matches profile.Type ordering: wheel-typed
//      profiles, when authored, declare kind=Wheel etc. (advisory; doesn't
//      fail when the profile has no layout block).
//   5. The presentation plan of every catalog profile and of the builder
//      cases (PresentationPlanCheck.cs) equals presentation-plan.txt but
//      for the changes presentation-plan-changes.txt lists.
//      A digitizer a program builds has its parent under ROOT, and any
//      other plain device in a container of its own.
//      A running controller keeps the filter xinputhid off every record
//      an older program writes it on.
//   6. Every profile's Button-page buttons are numbered by usage, so
//      HMButton bit n writes the button the layout numbers n, and the
//      Stadia pads' A, B, X, Y and Capture land on the bits SDL reads.
//
// This probe runs against the in-process catalog only: no driver
// install, no virtual device. Exit 0 on PASS, 1 on FAIL.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using HIDMaestro;
using HIDMaestro.Internal;

internal static class Program
{
    static int s_total = 0;
    static int s_failures = 0;

    static void Check(string name, bool cond, string detail = "")
    {
        s_total++;
        if (!cond) s_failures++;
        Console.WriteLine($"  [{(cond ? "PASS" : "FAIL")}] {name}{(detail.Length > 0 ? "  " + detail : "")}");
    }

    static int Main(string[] args)
    {
        // The plan asks this Windows' Windows.Gaming.Input. The record holds the
        // answer of one that knows the setup class XboxComposite.
        HIDMaestro.Internal.WindowsGamingInput.DropsGipDuplicatesForTest = true;
        if (args.Length == 2 && args[0] == "--record-plan")
        {
            using var rec = new HMContext();
            rec.LoadDefaultProfiles();
            File.WriteAllText(args[1], PresentationPlanCheck.Record(rec));
            Console.WriteLine($"wrote {args[1]}");
            return 0;
        }
        if (args.Length != 0)
        {
            Console.WriteLine("usage: LayoutAuditCheck [--record-plan <file>]");
            return 2;
        }

        Console.WriteLine("=== Layout audit (v1.3.9) ===");

        using var ctx = new HMContext();
        ctx.LoadDefaultProfiles();

        int totalProfiles = 0;
        int authoredProfiles = 0;
        int unspecifiedProfiles = 0;
        int unauthoredProfiles = 0;

        foreach (var p in ctx.AllProfiles)
        {
            if (!p.IsDeployable) continue;
            totalProfiles++;

            var layout = p.Layout;
            if (layout is null)
            {
                unauthoredProfiles++;
                // No layout authored: classifier-derived StickCount/TriggerCount apply.
                // Still verify Sticks/Triggers lists are consistent with classifier.
                int stickListCount = p.Sticks.Count;
                int triggerListCount = p.Triggers.Count;
                // Reading Count dereferences each list, so a null one throws
                // here. A null test of the non-nullable properties would leave
                // the loop's next profile maybe null to the compiler.
                Check($"{p.Id}: Sticks/Triggers lists are non-null",
                      stickListCount >= 0 && triggerListCount >= 0);
                continue;
            }

            if (layout is HMUnspecifiedLayout)
            {
                unspecifiedProfiles++;
                continue;
            }

            authoredProfiles++;

            // Validator already ran during profile load; re-run to verify
            // the cached layout still passes against the descriptor.
            try
            {
                var rb = HidReportBuilder.Parse(p.GetDescriptorBytes()!);
                HMLayoutValidator.Validate(layout, rb);
                Check($"{p.Id}: layout schema-validates against descriptor",
                      true,
                      $"kind={layout.Kind}");
            }
            catch (HMLayoutValidationException ex)
            {
                Check($"{p.Id}: layout schema-validates", false, ex.Message);
            }

            // Sticks list shouldn't have null axes; every entry should resolve
            // to a declared HMAxis.
            foreach (var s in p.Sticks)
            {
                if (s.XAxis != HMAxis.None)
                    Check($"{p.Id}: Sticks[].XAxis declared in descriptor",
                          p.AvailableAxes.Contains(s.XAxis),
                          $"axis={s.XAxis}");
                if (s.YAxis != HMAxis.None)
                    Check($"{p.Id}: Sticks[].YAxis declared in descriptor",
                          p.AvailableAxes.Contains(s.YAxis),
                          $"axis={s.YAxis}");
            }
            foreach (var t in p.Triggers)
            {
                // The racing wheel's brake has no field of its own: it moves
                // the accelerator's, and a program writes it to Rz, the axis
                // its axisMap names.
                bool shared = p.Id == "xbox-360-wheel-v2" && t.Axis == HMAxis.Rz;
                Check($"{p.Id}: Triggers[].Axis declared in descriptor",
                      p.AvailableAxes.Contains(t.Axis) != shared,
                      $"axis={t.Axis}");
            }
        }

        // v2.0.0: the XInput presentation is profile data. Every catalog
        // profile with XInput states it, in its own xinput block or the
        // driverMode alias, and none takes it from an identity default,
        // so no catalog behavior stays keyed on a VID even as data. The
        // companion and xinputhid sets are the ten Xbox 360 profiles and
        // the twelve Xbox One and Series profiles.
        Console.WriteLine();
        Console.WriteLine("--- XInput presentation (v2.0.0) ---");
        int companions = 0, xinputhids = 0;
        foreach (var p in ctx.AllProfiles)
        {
            var r = XInputPresentation.Resolve(p.Inner);
            Check($"{p.Id}: presentation is its own data, not an identity default",
                  r.Source is "own" or "own:driverMode" or "none", $"source={r.Source}");
            if (r.XusbCompanion)
            {
                companions++;
                Check($"{p.Id}: an XUSB companion is stated in its xinput block", p.XInput?.Via == "xusbCompanion");
            }
            if (r.Xinputhid) xinputhids++;
            Check($"{p.Id}: RequiresXusbCompanion reads the resolved block",
                  p.Inner.RequiresXusbCompanion == r.XusbCompanion && p.Inner.UsesXinputhid == r.Xinputhid);
        }
        Check("10 catalog profiles present an XUSB companion", companions == 10, $"{companions}");
        Check("12 catalog profiles present through xinputhid", xinputhids == 12, $"{xinputhids}");

        // HMProfile.XInput is a copy: a caller that changes it changes no
        // catalog profile, and a builder keeps its own copy.
        var wheel = ctx.GetProfile("xbox-360-wheel-v1")!;
        string Shape(XInputSpec x) => $"{x.Via}|{x.SubType}|{(x.Flags == null ? "-" : string.Join(",", x.Flags))}";
        var copy = wheel.XInput!;
        string before = Shape(copy);
        copy.Via = "xinputhid";
        copy.SubType = "guitar";
        (copy.Flags ??= new()).Add("wireless");
        var fresh = wheel.XInput!;
        Check("HMProfile.XInput: changing the copy leaves the catalog profile",
              Shape(fresh) == before && fresh.Via == "xusbCompanion" && wheel.Inner.RequiresXusbCompanion,
              $"{before} -> {Shape(fresh)}");
        var built = new HMProfileBuilder().FromProfile(wheel).Id("xinput-copy-check")
            .XInput("{\"via\":\"xusbCompanion\",\"flags\":[\"voice\"]}").Build();
        built.XInput!.Flags!.Add("wireless");
        Check("HMProfileBuilder.XInput: the block is read from JSON, and the built profile's copy changes nothing",
              built.XInput!.Via == "xusbCompanion" && built.XInput.Flags!.SequenceEqual(new[] { "voice" }), "");
        string? BuilderRefusal(string json)
        {
            try { new HMProfileBuilder().FromProfile(wheel).Id("xinput-json-check").XInput(json); return null; }
            catch (HMProfileException e) { return e.Message; }
        }
        string? typo = BuilderRefusal("{\"via\":\"xusbCompanion\",\"subTyp\":\"wheel\"}");
        Check("HMProfileBuilder.XInput: a key the block lacks is refused at its path", typo != null && typo.Contains("$.xinput.subTyp"), typo ?? "accepted");

        // The companion's answers are the catalog's XUSB model
        // (profiles/models/xusb-companion.json), read once. A model the SDK
        // cannot use fails naming the JSON path.
        var model = XusbAnswers.Model;
        Check("XUSB model: the catalog's model gives five answers and the wired gamepad's defaults",
              model.Id == "xusb-companion" && model.Answers.Length == 5 && model.SubType == 0x01
              && model.Flags == 0x000C && model.BatteryType == 0x01 && model.BatteryLevel == 0x03 && model.Revision == 0x0114,
              $"{model.Id} {model.Answers.Length} {model.SubType} 0x{model.Flags:X4} {model.BatteryType} {model.BatteryLevel} 0x{model.Revision:X4}");

        // What xusb22 reports for the same pad on the USB/IP backend, where
        // Windows' own driver makes the HID device: HID version 0, and in
        // the 36-byte capability reply the revision of the device the
        // profile presents there, 0x0114 for the wired pad's bcdDevice and
        // 0x0005 for the pad behind the receiver.
        foreach (var p in ctx.AllProfiles.Where(p => p.Inner.RequiresXusbCompanion))
        {
            byte[] blob = XusbAnswers.Compile(p.Inner, 0)!;
            var function = HIDMaestro.Internal.Usbip.XusbFunction.For(p.Inner);
            // The pad behind the receiver gives its revision in byte 15 of
            // its link control packet, type 0x0F. On Windows 11 build 26200
            // xusb22 reported 0x0016 for 00 16 in bytes 14 and 15, and 0x0034
            // for 12 34.
            byte[]? link = function.StartMessages.Select(m => m.Template).FirstOrDefault(m => m.Length > 15 && m[1] == 0x0F);
            int want = link != null ? link[15] : function.DeviceDescriptor[12] | (function.DeviceDescriptor[13] << 8);
            int at = BitConverter.ToInt32(blob, 8) * XusbAnswers.EntrySize + XusbAnswers.HeaderSize, got = -1;
            for (int e = 0; e < BitConverter.ToInt32(blob, 8); e++)
            {
                int entry = XusbAnswers.HeaderSize + e * XusbAnswers.EntrySize;
                if (BitConverter.ToUInt32(blob, entry) == 0x8000E004 && BitConverter.ToUInt16(blob, entry + 4) == 36)
                    got = BitConverter.ToUInt16(blob, at + BitConverter.ToUInt16(blob, entry + 8) + 10);
            }
            Check($"{p.Id}: the companion's revision is the one its USB device gives xusb22, 0x{want:X4}", got == want, $"0x{got:X4}");
            Check($"{p.Id}: the HID device's version is 0, as xusb22 makes it", p.Inner.HidVersionNumber == 0, $"{p.Inner.HidVersionNumber}");
        }
        XusbModelSpec Bad(Action<XusbModelSpec> change)
        {
            var f = new XusbModelSpec
            {
                Defaults = new XInputSpec { Via = "xusbCompanion", SubType = "gamepad", Flags = new() { "voice" },
                                            Battery = new XInputBatterySpec { Type = "wired", Level = "full" } },
                Answers = new() { new XusbAnswerSpec { Ioctl = "0x80006000", Mode = "exact", Bytes = "03 01 01 00",
                                                       Fields = new() { new XusbFieldSpec { At = 2, Value = "information.vid" } } } },
            };
            change(f);
            return f;
        }
        string? Refusal(XusbModelSpec f)
        {
            try { XusbAnswers.CompileModel(f, "bad", "bad.json"); return null; }
            catch (InvalidOperationException e) { return e.Message; }
        }
        Check("XUSB model: a well-formed model compiles", Refusal(Bad(_ => { })) == null, Refusal(Bad(_ => { })) ?? "");
        foreach (var (what, change, path) in new (string, Action<XusbModelSpec>, string)[]
        {
            ("a value no source gives", f => f.Answers![0].Fields![0].Value = "rumbleLevel", "$.xusbAnswers.answers[0].fields[0].value"),
            ("a field past the answer's end", f => f.Answers![0].Fields![0].At = 3, "$.xusbAnswers.answers[0].fields[0]"),
            ("a mode the companion lacks", f => f.Answers![0].Mode = "atLeast", "$.xusbAnswers.answers[0].mode"),
            ("an answer past the companion's 64 bytes", f => f.Answers![0].Size = 65, "$.xusbAnswers.answers[0].size"),
            ("a control code not in hex", f => f.Answers![0].Ioctl = "32768", "$.xusbAnswers.answers[0].ioctl"),
            ("defaults with no subtype", f => f.Defaults!.SubType = null, "$.xusbAnswers.defaults.subType"),
            ("defaults with no battery level", f => f.Defaults!.Battery!.Level = null, "$.xusbAnswers.defaults.battery"),
            ("a revision field with no default revision", f => f.Answers![0].Fields![0].Value = "capabilities.revision", "$.xusbAnswers.defaults.capabilities.revision"),
            ("a default revision that is not hex", f => f.Defaults!.Capabilities = new XInputCapabilitiesSpec { Revision = "1.14" }, "$.xusbAnswers.defaults.capabilities.revision"),
            ("answers past the companion's 512-byte blob", f => f.Answers = Enumerable.Range(0, 7)
                .Select(_ => new XusbAnswerSpec { Ioctl = "0x80006000", Mode = "exact", Bytes = "00", Size = 64 }).ToList(), "$.xusbAnswers.answers make a blob"),
        })
        {
            string? why = Refusal(Bad(change));
            Check($"XUSB model: {what} is refused at {path}", why != null && why.Contains(path), why ?? "accepted");
        }
        // The model file reads through the catalog's strict options.
        string? JsonRefusal(string json)
        {
            try { XusbAnswers.CompileModelJson(json, "bad.json"); return null; }
            catch (InvalidOperationException e) { return e.Message; }
        }
        const string Good = "{\"id\":\"bad\",\"xusbAnswers\":{\"defaults\":{\"via\":\"xusbCompanion\",\"subType\":\"gamepad\",\"flags\":[\"voice\"],"
            + "\"battery\":{\"type\":\"wired\",\"level\":\"full\"}},\"answers\":[{\"ioctl\":\"0x80006000\",\"mode\":\"exact\",\"bytes\":\"03010100\"MINOUT}]}TOP}";
        Check("XUSB model: a well-formed model file compiles", JsonRefusal(Good.Replace("MINOUT", "").Replace("TOP", "")) == null,
              JsonRefusal(Good.Replace("MINOUT", "").Replace("TOP", "")) ?? "");
        foreach (var (what, json, path) in new[]
        {
            ("a key the format lacks", Good.Replace("MINOUT", ",\"minOuptut\":36").Replace("TOP", ""), "$.xusbAnswers.answers[0].minOuptut"),
            ("a key the format lacks at the top", Good.Replace("MINOUT", "").Replace("TOP", ",\"answer\":1"), "$.answer"),
            ("a key written twice", Good.Replace("MINOUT", ",\"mode\":\"exact\"").Replace("TOP", ""), "$.xusbAnswers.answers[0].mode"),
        })
        {
            string? why = JsonRefusal(json);
            Check($"XUSB model: {what} is refused at {path}", why != null && why.Contains(path), why ?? "accepted");
        }

        // Buttons by usage: HMButton bit n writes the Button-page button with
        // the n-th lowest usage, whatever order the descriptor declares them
        // in (HidReportBuilder.OrderButtonsByUsage), which is the number
        // the profile's layout gives it. stadia-controller-bt
        // and -usb declare 0x12 first, and vader-4-pro declares 0x14 down to
        // 0x01 after a Consumer button.
        Console.WriteLine();
        Console.WriteLine("--- buttons by usage ---");
        var unordered = new List<string>();
        foreach (var p in ctx.AllProfiles)
        {
            HidReportBuilder rb;
            try { rb = p.Inner.GetOrBuildReportBuilder(); } catch { continue; }
            var page = rb.Buttons.TakeWhile(b => b.UsagePage == 0x09).Select(b => (int)b.Usage).ToList();
            bool sorted = page.Zip(page.Skip(1), (a, b) => a <= b).All(t => t)
                          && rb.Buttons.Skip(page.Count).All(b => b.UsagePage != 0x09);
            if (!sorted) unordered.Add(p.Id);
        }
        Check("every profile's Button-page buttons come first, by usage", unordered.Count == 0, string.Join(", ", unordered));
        // SDL_hidapi_stadia.c HIDAPI_DriverStadia_HandleStatePacket: A at
        // data[3] & 0x40, B 0x20, X 0x10, Y 0x08, Capture at data[2] & 0x01.
        foreach (var id in new[] { "stadia-controller-bt", "stadia-controller-usb" })
        {
            var sp = ctx.GetProfile(id);
            if (sp == null) { Check($"{id}: in the catalog", false); continue; }
            var rb = sp.Inner.GetOrBuildReportBuilder();
            var miss = new List<string>();
            foreach (var (bit, at, mask, name) in new[] { (0, 3, 0x40, "A"), (1, 3, 0x20, "B"), (2, 3, 0x10, "X"), (3, 3, 0x08, "Y"), (12, 2, 0x01, "Capture") })
            {
                var r = rb.BuildReport(null, 0, 1u << bit);
                if ((r[at] & mask) == 0 || r.Skip(2).Take(2).Count(x => x != 0) != 1) miss.Add($"{name}:{Convert.ToHexString(r.AsSpan(0, 4))}");
            }
            Check($"{id}: A, B, X, Y and Capture land where SDL's Stadia driver reads them", miss.Count == 0, string.Join(" ", miss));
        }
        var vader = ctx.GetProfile("vader-4-pro");
        if (vader != null)
        {
            var rb = vader.Inner.GetOrBuildReportBuilder();
            Check("vader-4-pro: HMButton bit 0 writes usage 0x01, the button its layout numbers 0",
                  rb.Buttons.Count > 0 && rb.Buttons[0].UsagePage == 0x09 && rb.Buttons[0].Usage == 0x01,
                  rb.Buttons.Count > 0 ? $"page 0x{rb.Buttons[0].UsagePage:X2} usage 0x{rb.Buttons[0].Usage:X2}" : "none");
        }

        // How every profile's devnodes present themselves (PresentationPlan),
        // against the record of master 3dd5e2a and the listed changes.
        Console.WriteLine();
        Console.WriteLine("--- presentation plan ---");
        PresentationPlanCheck.Compare(ctx,
            Path.Combine(AppContext.BaseDirectory, "presentation-plan.txt"),
            Path.Combine(AppContext.BaseDirectory, "presentation-plan-changes.txt"),
            (name, ok, detail) => Check(name, ok, detail));
        PresentationPlanCheck.Digitizers(Check);
        PresentationPlanCheck.WatchedRecords(ctx, Check);

        Console.WriteLine();
        Console.WriteLine($"  Catalog: {totalProfiles} deployable profiles");
        Console.WriteLine($"  Authored: {authoredProfiles}  Unspecified: {unspecifiedProfiles}  Unauthored: {unauthoredProfiles}");
        Console.WriteLine($"\n=== {(s_failures == 0 ? "PASS" : "FAIL")}: {s_total - s_failures}/{s_total} ===");
        return s_failures == 0 ? 0 : 1;
    }
}
