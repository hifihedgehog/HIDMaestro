// feature-contract: the UMDF2 driver's FeatureAnswers under the version
// contract (the design note's mechanism 4 and decision (c)), natively.
//
// Both harnesses run scripts (native\harness\hm_script.c). The Sony matrix
// of case 5 (every UMDF2 Sony profile and the control, Bluetooth off and
// on, indexes 0, 1 and 15, every declared and Sony-coded feature ID at
// every buffer size from 0 to 65) runs on 9bd6279's driver with its
// configuration and Bluetooth value, and on the tree's driver at protocols
// 4 to 4 with the device node's identity tag and the FeatureAnswers the
// tree's SDK compiles for that index from the model the profile's identity
// gives it over that connection. The two must agree output for output, but
// for the outputs the contract adds: the version section's records, the
// instance ID query and where the hardware key opens. A mutation run, one
// byte of one answer changed, must not.
//
// Then the contract's cases, each held to what the design states and run
// on 9bd6279's driver too, which fails them:
//   - no section, a section of protocols 2 to 3 or 5 to 5, beside a
//     FeatureAnswers a killed program left: no GET is answered from it, each
//     Sony ID fails with STATUS_NOT_SUPPORTED and nothing is published
//   - protocols 4 to 4 with another token's tag: the start fails with
//     STATUS_DEVICE_CONFIGURATION_ERROR
//   - protocols 4 to 5 with the device node's tag: the blob answers
//   - the driver writes DriverProtocol 5 and DriverProtocolMin 4 at add
//   - the index before the first start: an identity entry naming index 1
//     and no hardware value gives index 1 and FunctionMode from Controller1
//   - an entry whose section carries another tag, with no hardware value,
//     fails the start and reads no v2.0.0 value
//   - a device node with no index or no Controller<index> key fails the
//     start in both drivers, and a key without a report descriptor the
//     HID driver's
//   - a key without the identity values gives zeros and no string, not
//     an Xbox 360 pad's
//   - HidAttrPid no longer replaces the ProductId
//   - no entry and a hardware value whose section carries another tag fails
//     the start
//   - a blob truncated, of format 3 or past a limit, and no
//     CachedInputReportIds, fail the start with DriverConfigError naming it
//   - a DualSense-style channel (SET 0x80, then three pages on 0x81) and the
//     Deck's unnumbered channel as HID class hands it over, with no leading
//     0, its parameter at the offset the entry names
//   - ps-move's calibration blocks in turn, the first again after the
//     third, and dualshock-3's memory page as the last SET selected it
//   - a GET no entry answers goes on to the PID block
//   - an extended frame goes out only at its report's declared length
//   - with a cached-ID list, GET_INPUT_REPORT answers the listed IDs alone
//   - GET_INPUT_REPORT as Windows hands it over, the ID in the input buffer
//     and the output buffer zeroed (PolledReports): each input report's ID
//     gets the latest report that went out under it, at its declared length,
//     and one that has not gone out fails with STATUS_NOT_SUPPORTED. The same
//     without report IDs, for a device's own input report 0x14, for the PID
//     State report, for a buffer shorter than the report, after a program's
//     end and at the next program's first report
//   - the force feedback state as an input report, beside the USB/IP
//     device's (PidStateContract.cs)
//   - the key a dualsense-bt then an xbox-360-wired create leave on one
//     index answers no Sony byte
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HIDMaestro;
using HIDMaestro.Internal;
using HIDMaestro.Internal.Usbip;
using static Case5Driver;

internal static class FeatureContract
{
    internal const uint NotSupported = 0xC00000BB, ConfigError = 0xC0000182, TooSmall = 0xC0000023, InvalidParameter = 0xC000000D;
    static readonly byte[] SonyIds = { 0x02, 0x05, 0x09, 0x12, 0x20, 0x22, 0xA3 };

    internal sealed class Checks
    {
        public int Failures;
        /// <summary>The mode each line names.</summary>
        public string Mode = "feature-contract";
        public void Check(string name, bool ok, string detail = "")
        {
            if (!ok) Failures++;
            Console.WriteLine($"  [{(ok ? "PASS" : "FAIL")}] {Mode}: {name}{(detail.Length > 0 ? "  " + detail : "")}");
        }
        public void Info(string line) => Console.WriteLine($"    {line}");
    }

    public static int Run(string nativeDir, string goldenDir)
    {
        string tree = Path.Combine(nativeDir, "driver_harness_tree.exe"), oracle = Path.Combine(nativeDir, "driver_harness_oracle.exe");
        foreach (var exe in new[] { tree, oracle })
            if (!File.Exists(exe)) { Console.WriteLine($"  [FAIL] feature-contract: {exe} is not built"); return 1; }
        string work = Path.Combine(AppContext.BaseDirectory, "feature-contract", $"run-{Environment.ProcessId}");
        Directory.CreateDirectory(work);
        var c = new Checks();
        try
        {
            var catalog = ProfileDatabase.LoadEmbedded().All;
            var keptPlan = File.ReadAllText(Path.Combine(goldenDir, "case5-plan.txt"), Encoding.UTF8);
            Matrix(c, catalog, keptPlan, tree, oracle, work);
            Cases(c, catalog, tree, oracle, work);
            Unconfigured(c, catalog, tree, oracle, work);
            InputLengths(c, catalog, tree, oracle, work);
            PolledReports(c, catalog, tree, oracle, work);
            PidStateContract.Run(c, catalog, tree, oracle, work);
        }
        catch (Exception e)
        {
            c.Check("runs", false, $"{e.GetType().Name}: {e.Message}");
        }
        finally
        {
            try { Directory.Delete(work, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
        Console.WriteLine($"  feature-contract: {(c.Failures == 0 ? "PASS" : $"FAIL, {c.Failures}")}");
        return c.Failures;
    }

    /// <summary>The driver's own walk of each descriptor's input reports
    /// (driver.c BuildInputLengths) against the SDK's (HidReportMap's
    /// FrameBytes), on every UMDF2 catalog profile: an extended-lane frame of
    /// each input report at the SDK's length must go out at that length. A
    /// shape the two walks read differently drops every extended frame of
    /// that report on UMDF2. A report longer than the
    /// extended lane's 80 bytes never travels it. At e34be99b the harness
    /// ran the walk on four profiles (case 5's extended-lengths).</summary>
    static void InputLengths(Checks c, IReadOnlyList<ControllerProfile> catalog, string tree, string oracle, string work)
    {
        var profiles = catalog.Where(p => !p.RequiresUsbipBackend && p.HasDescriptor)
            .OrderBy(p => p.Id, StringComparer.Ordinal).ToList();
        var config = Case5Driver.InstanceConfig(profiles, work);
        var plan = new StringBuilder();
        var script = new StringBuilder();
        // One stream a frame: the declared length must go out, and one byte
        // more must not, so a walk that read the report longer fails too.
        var asked = new List<(string Stream, string Profile, byte Id, int Length, bool Declared)>();
        foreach (var p in profiles)
        {
            plan.Append(Block("plain", p, config[p.Id], p.Id));
            var map = HidReportMap.Parse(p.GetDescriptorBytes()!);
            foreach (var r in map.Reports.Where(r => r.Kind == HidReportKind.Input).GroupBy(r => r.ReportId).Select(g => g.First()))
            {
                int len = r.FrameBytes;
                if (len <= 0 || len > 80) continue;
                byte first = map.UsesReportIds ? r.ReportId : (byte)0x5A;
                string Frame(int n) => string.Concat(Enumerable.Range(0, n).Select(i => i == 0 ? first.ToString("X2") : ((byte)(i * 7)).ToString("X2")));
                foreach (int n in len < 80 ? new[] { len, len + 1 } : new[] { len })
                {
                    string name = $"lengths/{p.Id}/{first:X2}/{n}";
                    script.Append($"stream {name}\ndevice {p.Id} 0 driver\nread {n}\nframe - {Frame(n)}\nremove\n");
                    asked.Add((name, p.Id, first, n, n == len));
                }
            }
        }
        var run = RunScript(tree, plan.ToString(), script.ToString(), work, "lengths");
        var dropped = new List<string>();
        var leaked = new List<string>();
        foreach (var (name, profile, id, n, declared) in asked)
        {
            var done = (run.TryGetValue(name, out var outs) ? Of(outs, "read") : new List<byte[]>()).Where(x => Status(x) == 0).ToList();
            if (declared && !(done.Count == 1 && Info(done[0]) == n && Body(done[0])[0] == id))
                dropped.Add($"{profile} 0x{id:X2} at {n}: {(done.Count == 0 ? "no read" : $"{Info(done[0])} bytes")}");
            if (!declared && done.Count != 0)
                leaked.Add($"{profile} 0x{id:X2} at {n}: {Info(done[0])} bytes went out");
        }
        int declaredCount = asked.Count(a => a.Declared);
        c.Check($"each UMDF2 catalog profile's input reports, {declaredCount} on {profiles.Count} profiles, go out on the extended lane at the length the SDK reads",
                dropped.Count == 0, dropped.Count == 0 ? "" : $"{dropped.Count} dropped: {string.Join("; ", dropped.Take(8))}");
        c.Check($"and a frame one byte longer, {asked.Count - declaredCount} of them, goes out for none", leaked.Count == 0,
                leaked.Count == 0 ? "" : $"{leaked.Count} went out: {string.Join("; ", leaked.Take(8))}");
        // The control: 9bd6279's driver had no length bound and sends the
        // longer frames, so the check above tells a bound from none.
        var o = RunScript(oracle, plan.ToString(), script.ToString(), work, "lengths-oracle");
        int oracleLeaks = asked.Count(a => !a.Declared && o.TryGetValue(a.Stream, out var outs) && Of(outs, "read").Any(x => Status(x) == 0));
        c.Check("9bd6279's driver, which has no bound, sends the longer frames, so the check fails without one", oracleLeaks > 0,
                $"{oracleLeaks} of {asked.Count - declaredCount} went out");
    }

    // ── GET_INPUT_REPORT ─────────────────────────────────────────────────

    /// <summary>One line of a case's script, and for a request the answer it
    /// must get: the report in hex, "" for a success with no bytes, or the
    /// status it fails with.</summary>
    sealed record Step(string Line, string? Want = null);

    /// <summary>A case of <see cref="PolledReports"/>: its stream, the
    /// plan's profile, its steps in order, and with <paramref name="Reads"/>
    /// what the stream's READ_REPORTs must carry. <paramref name="Prepare"/>
    /// is the script line ahead of the device.</summary>
    sealed record PolledCase(string Stream, string Device, string Name, Step[] Steps, string[]? Reads = null, string Prepare = "");

    /// <summary>A joystick whose input report 0x14 is the PID State report:
    /// report 1 with X and Y, then a Logical Collection of usage 0x92 on the
    /// PID page whose report 0x14 holds the effect block index and five of
    /// the six flags, without the Actuator Override Switch. The SideWinder
    /// Force Feedback 2 is the one catalog profile that declares the report,
    /// as report 2 with the flags first.</summary>
    const string PidStateDescriptor =
        "05010904A101" + "8501" + "09300931" + "150026FF00" + "75089502" + "8102"
        + "050F0992A102" + "8514" + "0922" + "15012528" + "75089501" + "8102"
        + "099F09A009A409A60994" + "15002501" + "75019505" + "8102" + "95038103" + "C0" + "C0";

    /// <summary>A joystick with rumble as the Xbox pads over Bluetooth
    /// declare it, a Set Effect collection on the PID page, and an input
    /// report 0x14 of its own: X and Y in report 1, Z and Rz in 0x14, and
    /// one magnitude in output report 3.</summary>
    const string RumbleDescriptor =
        "05010904A101" + "8501" + "09300931" + "150026FF00" + "75089502" + "8102" + "8514" + "09320935" + "8102"
        + "050F0921A102" + "8503" + "0970" + "2564" + "9501" + "9102" + "C0" + "C0";

    /// <summary>IOCTL_UMDF_HID_GET_INPUT_REPORT, what HidD_GetInputReport
    /// reaches, as Windows hands it to the driver: the report ID in byte 0
    /// of the input buffer and the output buffer zeroed (vhidmini2,
    /// umdf2/util.c, RequestGetHidXferPacket_ToReadFromDevice). 9bd6279's
    /// driver read the ID from the output buffer, found 0, and answered with
    /// the last report of any ID, so it must fail every case here. So must
    /// it fail the GET_FEATURE of a report on a canonical PID ID that is the
    /// device's own: it served the PID block on any descriptor.</summary>
    static void PolledReports(Checks c, IReadOnlyList<ControllerProfile> catalog, string tree, string oracle, string work)
    {
        const string Refused = "C00000BB", TooShort = "C0000206", NoDevice = "C000000E";
        static string Fill(byte b, int n) => string.Concat(Enumerable.Repeat(b.ToString("X2"), n));
        static string Report(byte id, int length, byte fill) => id.ToString("X2") + Fill(fill, length - 1);
        static Step Do(string line) => new(line);
        static Step Data(string data) => new($"frame {data} -");
        static Step Extended(string report) => new($"frame - {report}");
        static Step Ask(byte id, int length, string want) => new($"getinput {id:X2} {length} -", want);
        static Step Feature(byte id, string want) => new($"getfeature {id:X2} 64 -", want);

        // Five input reports: 01 (21 bytes) on the data lane, 02 (5), 03
        // (64), 0E (64) and 05 (10).
        var keys = catalog.First(p => p.Id == "corsair-k70-rgb-mk2-low-profile");
        // No report IDs, one input report of 18 bytes.
        var xbox = catalog.First(p => p.Id == "xbox-360-wired");
        // 07 (15) on the data lane, 02 (64) and 14 (64), and no PID page.
        var wheel = catalog.First(p => p.Id == "thrustmaster-t300rs-ps3");
        // 01 (10), which the data lane sends at 78 bytes, and 31 (78).
        var ds = catalog.First(p => p.Id == "dualsense-bt");
        // Input reports 01 and 02, the PID State report: Device Paused,
        // Actuators Enabled, Safety Switch, Actuator Override Switch and
        // Actuator Power from bit 0, three bits of padding, Effect Playing,
        // and seven bits of effect block index. Create New Effect is
        // feature report 11.
        var sidewinder = catalog.First(p => p.Id == "sidewinder-force-feedback-2");
        // Feature reports 11, 12, 13 and 14 of its own, and no PID page.
        var ds4 = catalog.First(p => p.Id == "dualshock-4-v1");
        var pid = Load(work, new JsonObject
        {
            ["id"] = "test-pid-state", ["name"] = "PID State test", ["vendor"] = "Test", ["vid"] = "0x1209", ["pid"] = "0x0001",
            ["type"] = "joystick", ["descriptor"] = PidStateDescriptor,
        });
        var rumble = Load(work, new JsonObject
        {
            ["id"] = "test-pid-rumble", ["name"] = "PID rumble test", ["vendor"] = "Test", ["vid"] = "0x1209", ["pid"] = "0x0002",
            ["type"] = "joystick", ["descriptor"] = RumbleDescriptor,
        });
        var config = InstanceConfig(new List<ControllerProfile> { keys, xbox, wheel, ds, sidewinder, ds4, pid, rumble }, work);
        // A descriptor with one more item whose data is cut off: the
        // driver's walk stops there, and a PID page could follow. Without
        // InputReportId, which holds the descriptor it was read from, the
        // driver finds the first input report in the descriptor.
        List<RegValue> Cut(ControllerProfile p) => With(With(config[p.Id], "ReportDescriptor", RegBinary,
            p.GetDescriptorBytes()!.Append((byte)0x26).ToArray()), "InputReportId", RegBinary, null);
        // The PID State descriptor with 0x1FFFFFFF bytes of padding ahead of
        // the State report's items: 0xFFFFFFF8 bits, to which the first
        // item's eight add up to 0 in 32 bits.
        byte[] huge = Convert.FromHexString(PidStateDescriptor.Replace("8514", "8514" + "750897FFFFFF1F8103"));
        var hugeValues = With(With(config[pid.Id], "ReportDescriptor", RegBinary, huge), "InputReportId", RegBinary, null);

        var (ram, effects, managed, shared) = FeatureStubTable.PidPool(sidewinder) ?? throw new InvalidOperationException("the SideWinder gives no PID Pool answer");
        string sidewinderPool = $"13{(byte)ram:X2}{ram >> 8:X2}{effects:X2}{(managed ? 1 : 0) | (shared ? 2 : 0):X2}";
        var cases = new List<PolledCase>
        {
            new("polled-ids", "keys", "five input reports: each ID gets its own latest report, one that has not gone out or that the descriptor does not declare is refused", new[]
            {
                Ask(0x01, 21, Refused), Ask(0x02, 5, Refused),
                Data(Fill(0xA1, 20)), Extended(Report(0x02, 5, 0xB1)), Extended(Report(0x05, 10, 0xC1)),
                Ask(0x01, 64, Report(0x01, 21, 0xA1)), Ask(0x02, 64, Report(0x02, 5, 0xB1)), Ask(0x05, 64, Report(0x05, 10, 0xC1)),
                Ask(0x03, 64, Refused), Ask(0x0E, 64, Refused), Ask(0x14, 64, Refused), Ask(0x20, 64, Refused), Ask(0x00, 64, Refused),
                Extended(Report(0x02, 5, 0xB2)),
                Ask(0x01, 64, Report(0x01, 21, 0xA1)), Ask(0x02, 64, Report(0x02, 5, 0xB2)), Ask(0x05, 64, Report(0x05, 10, 0xC1)),
                Data(Fill(0xA2, 20)),
                Ask(0x02, 64, Report(0x02, 5, 0xB2)), Ask(0x01, 64, Report(0x01, 21, 0xA2)), Ask(0x03, 64, Refused),
            }),
            new("polled-short-buffer", "keys", "a buffer one byte shorter than the report fails with STATUS_INVALID_BUFFER_SIZE, and one of its length gets it", new[]
            {
                Extended(Report(0x02, 5, 0xB1)), Data(Fill(0xA1, 20)),
                Ask(0x02, 4, TooShort), Ask(0x02, 5, Report(0x02, 5, 0xB1)),
                Ask(0x01, 20, TooShort), Ask(0x01, 21, Report(0x01, 21, 0xA1)),
            }),
            // The last request brings 0x14 in the output buffer, which is a
            // byte of the caller's there and no ID.
            new("polled-no-ids", "xbox", "a descriptor without report IDs: refused before a report, then the latest", new[]
            {
                Ask(0x00, 18, Refused),
                Data(Fill(0xA1, 18)), Ask(0x00, 18, Fill(0xA1, 18)),
                Data(Fill(0xA2, 18)), Ask(0x00, 18, Fill(0xA2, 18)), Ask(0x00, 17, TooShort),
                new Step("getinput 00 18 14", Fill(0xA2, 18)),
            }),
            new("polled-own-14", "wheel", "an input report 0x14 on a descriptor without the PID page: refused until it goes out, then its own bytes", new[]
            {
                Ask(0x14, 64, Refused),
                Data(Fill(0xD1, 14)), Ask(0x14, 64, Refused), Ask(0x07, 64, Report(0x07, 15, 0xD1)),
                Extended(Report(0x14, 64, 0xE1)), Data(Fill(0xD2, 14)),
                Ask(0x14, 64, Report(0x14, 64, 0xE1)), Ask(0x07, 64, Report(0x07, 15, 0xD2)), Ask(0x02, 64, Refused),
            }),
            new("polled-own-rumble", "rumble", "an input report 0x14 on a descriptor with the PID page for rumble alone: the same, and no published state in it", new[]
            {
                Ask(0x14, 64, Refused),
                Data("1122"), Ask(0x14, 64, Refused), Ask(0x01, 64, "011122"),
                Extended("143344"), Ask(0x14, 64, "143344"), Ask(0x01, 64, "011122"),
                Do("pidstate 5 0x13"), Ask(0x14, 64, "143344"),
            }),
            // Flags 13 are Device Paused, Actuators Enabled and Actuator
            // Power, the first, second and fourth of the descriptor's five.
            new("polled-pid-state", "pid", "a PID State input report: zeros with no state published, then the published state in the descriptor's layout, beside report 1", new[]
            {
                Ask(0x14, 3, "140000"),
                Data("1122"), Ask(0x14, 64, "140000"), Ask(0x14, 2, TooShort),
                Do("pidstate 5 0x13 send"),
                Ask(0x14, 64, "14050B"), Ask(0x01, 64, "011122"),
            }),
            new("polled-pid-sent", "pid", "a PID State report the program sends itself answers until the next program's first report, and then the published state again", new[]
            {
                Do("pidstate 6 0x02 send"), Ask(0x14, 64, "140602"),
                Extended("140715"), Data("1122"), Ask(0x14, 64, "140715"), Ask(0x01, 64, "011122"),
                Do("pidstate 7 0x20 send"), Ask(0x14, 64, "140715"),
                Do("sdkexit"), Ask(0x14, 64, "140715"),
                Data("3344"), Ask(0x14, 64, "140710"), Ask(0x01, 64, "013344"),
            }),
            // The pool is the one its create publishes.
            new("polled-pid-sidewinder", "sidewinder", "the SideWinder Force Feedback 2's PID State report 2, flags first, its index above Effect Playing, and no report 0x14", new[]
            {
                Ask(0x02, 3, "021200"),
                Do("pidstate 5 0x13 send"), Ask(0x02, 64, "02130A"),
                Do("pidstate 5 0x33 send"), Ask(0x02, 64, "02130B"),
                Do("pidstate 127 0x0C send"), Ask(0x02, 64, "020CFE"),
                Ask(0x01, 64, Refused), Ask(0x14, 64, Refused),
                Feature(0x11, ""), Feature(0x13, sidewinderPool),
            }, Prepare: PidStateContract.Prepare(sidewinder)),
            new("polled-pid-sidewinder-earlier", "sidewinder", "the same with SDK 2.4.4, which makes the section at its first publish: zeros before it, and no pool", new[]
            {
                Ask(0x02, 3, "020000"), Do("pidearlier"),
                Do("pidstate 5 0x13"), Ask(0x02, 64, "02130A"),
                Do("pidstate 127 0x0C"), Ask(0x02, 64, "020CFE"),
                Ask(0x01, 64, Refused), Ask(0x14, 64, Refused),
                Feature(0x11, ""), Feature(0x13, NoDevice),
            }),
            new("polled-pid-huge", "pid-huge", "a PID State report whose items the descriptor puts past any report's length: no published state in it, nothing written past it", new[]
            {
                Do("pidstate 127 0x3F"), Ask(0x14, 64, Refused), Data("1122"), Ask(0x14, 64, Refused), Ask(0x01, 64, "011122"),
            }),
            // A program that publishes PID state on such a profile changes
            // nothing: the reports are the DualShock 4's.
            new("feature-own-11", "ds4", "feature reports 0x11, 0x13 and 0x14 on a descriptor without the PID page fail when no answer covers them", new[]
            {
                Feature(0x11, Refused), Feature(0x13, Refused), Feature(0x14, Refused),
                Do("pidstate 5 0x13"),
                Feature(0x11, Refused), Feature(0x13, Refused), Feature(0x14, Refused),
            }),
            new("polled-pid-unread", "keys-cut", "a descriptor whose walk stops early and that declares no input report 0x14: 0x14 stays the PID State report", new[]
            {
                Ask(0x14, 3, "140000"),
                Do("pidstate 5 0x13"), Data(Fill(0xA1, 20)),
                Ask(0x14, 64, "140513"), Ask(0x01, 64, Report(0x01, 21, 0xA1)),
            }),
            new("polled-own-unread", "wheel-cut", "one that declares an input report 0x14 before that point: the device's own", new[]
            {
                Ask(0x14, 64, Refused),
                Extended(Report(0x14, 64, 0xE1)), Data(Fill(0xD1, 14)),
                Ask(0x14, 64, Report(0x14, 64, 0xE1)), Ask(0x07, 64, Report(0x07, 15, 0xD1)),
            }),
            new("polled-padded", "ds", "a report the data lane sends longer than the descriptor declares: its declared length", new[]
            {
                Data(Fill(0xA1, 9)),
                Ask(0x01, 10, Report(0x01, 10, 0xA1)), Ask(0x01, 78, Report(0x01, 10, 0xA1)), Ask(0x31, 78, Refused),
                Extended(Report(0x31, 78, 0xF1)),
                Ask(0x31, 78, Report(0x31, 78, 0xF1)), Ask(0x01, 78, Report(0x01, 10, 0xA1)),
            }),
            // Report 05 is still unread when the program ends, so it goes
            // out ahead of the release frames. Nothing releases it, and its
            // last report stands.
            new("polled-release", "keys", "after a program's end each released report answers its release frame, and one with none its last", new[]
            {
                Do("read 64"), Data(Fill(0xA1, 20)), Do("read 64"), Extended(Report(0x02, 5, 0xB1)), Extended(Report(0x05, 10, 0xC1)),
                Do("release " + Report(0x01, 21, 0)), Do("release " + Report(0x02, 5, 0)),
                Ask(0x01, 64, Report(0x01, 21, 0xA1)), Ask(0x02, 64, Report(0x02, 5, 0xB1)),
                Do("sdkexit"),
                Ask(0x01, 64, Report(0x01, 21, 0)), Ask(0x02, 64, Report(0x02, 5, 0)), Ask(0x05, 64, Report(0x05, 10, 0xC1)), Ask(0x03, 64, Refused),
                Do("read 64"), Do("read 64"), Do("read 64"),
                Ask(0x01, 64, Report(0x01, 21, 0)), Ask(0x05, 64, Report(0x05, 10, 0xC1)),
            }, new[] { Report(0x01, 21, 0xA1), Report(0x02, 5, 0xB1), Report(0x05, 10, 0xC1), Report(0x01, 21, 0), Report(0x02, 5, 0) }),
            // Between a zeroed section and the next program's first report
            // the data lane's report is all zero, as at v2.0.3.
            new("polled-zeroed", "keys", "a zeroed section: the data lane's report is all zero and the others are refused, until the next program's first report", new[]
            {
                Data(Fill(0xA1, 20)), Extended(Report(0x02, 5, 0xB1)),
                Do("sdkmap"),
                Ask(0x01, 64, Report(0x01, 21, 0)), Ask(0x02, 64, Refused),
                Extended(Report(0x05, 10, 0xC1)),
                Ask(0x01, 64, Refused), Ask(0x02, 64, Refused), Ask(0x05, 64, Report(0x05, 10, 0xC1)),
            }),
            // The input event comes before the owner pipe in the worker's
            // wait, so a next program's frame can be read before the end of
            // the last one is handled. The release frame is the next
            // program's: its SDK zeroed the last one's away.
            new("polled-next-early", "keys", "a next program's frame read before the last one's end is handled answers after it, beside that program's next frame", new[]
            {
                Data(Fill(0xA1, 20)), Extended(Report(0x02, 5, 0xB1)), Do("release " + Report(0x01, 21, 0)),
                Do("sdkexitqueued"), Do("sdkmapqueued"), Do("release " + Report(0x05, 10, 0)),
                Extended(Report(0x05, 10, 0xC1)),
                Ask(0x05, 64, Report(0x05, 10, 0xC1)), Ask(0x01, 64, Refused), Ask(0x02, 64, Refused),
                Do("turn"),
                Ask(0x05, 64, Report(0x05, 10, 0xC1)), Ask(0x01, 64, Refused), Ask(0x02, 64, Refused),
                Extended(Report(0x02, 5, 0xB2)),
                Ask(0x05, 64, Report(0x05, 10, 0xC1)), Ask(0x02, 64, Report(0x02, 5, 0xB2)), Ask(0x01, 64, Refused),
            }),
            new("polled-next-early-zeroed", "keys", "the same after the worker has read the zeroed section", new[]
            {
                Data(Fill(0xA1, 20)), Extended(Report(0x02, 5, 0xB1)),
                Do("sdkexitqueued"), Do("sdkmap"),
                Ask(0x01, 64, Report(0x01, 21, 0)), Ask(0x02, 64, Refused),
                Extended(Report(0x05, 10, 0xC1)), Extended(Report(0x02, 5, 0xB2)),
                Do("turn"), Data(Fill(0xA2, 20)),
                Ask(0x05, 64, Report(0x05, 10, 0xC1)), Ask(0x02, 64, Report(0x02, 5, 0xB2)), Ask(0x01, 64, Report(0x01, 21, 0xA2)),
            }),
            // The last program's own frame, read once its pipe has closed:
            // its SDK's zeroing has not happened, so the frame is its own.
            new("polled-last-late", "keys", "the last program's frame read before its end is handled is released with it", new[]
            {
                Data(Fill(0xA1, 20)), Do("release " + Report(0x02, 5, 0)),
                Do("sdkexitqueued"), Extended(Report(0x02, 5, 0xB1)),
                Ask(0x02, 64, Report(0x02, 5, 0xB1)), Ask(0x01, 64, Report(0x01, 21, 0xA1)),
                Do("turn"),
                Ask(0x02, 64, Report(0x02, 5, 0)), Ask(0x01, 64, Report(0x01, 21, 0xA1)),
                Extended(Report(0x05, 10, 0xC1)),
                Ask(0x02, 64, Refused), Ask(0x01, 64, Refused), Ask(0x05, 64, Report(0x05, 10, 0xC1)),
            }),
        };
        // A program from 2.1.0 on counts from above the SeqNo the last one
        // left, and one before it from 0.
        foreach (var (stream, count, start) in new[] { ("polled-next-above", "counts on", ""), ("polled-next-from-zero", "counts from 0", "sdkrestart") })
            cases.Add(new(stream, "keys", $"a next program that {count}: the last one's reports answer until its first report, which ends them all", new[]
            {
                Data(Fill(0xA1, 20)), Extended(Report(0x02, 5, 0xB1)),
                Do("sdkexit"),
                Ask(0x01, 64, Report(0x01, 21, 0xA1)), Ask(0x02, 64, Report(0x02, 5, 0xB1)),
                Do(start), Extended(Report(0x05, 10, 0xC1)),
                Ask(0x01, 64, Refused), Ask(0x02, 64, Refused), Ask(0x05, 64, Report(0x05, 10, 0xC1)),
                Extended(Report(0x02, 5, 0xB2)),
                Ask(0x05, 64, Report(0x05, 10, 0xC1)), Ask(0x02, 64, Report(0x02, 5, 0xB2)),
            }));

        string plan = Block("polled", keys, config[keys.Id], "keys") + Block("polled", xbox, config[xbox.Id], "xbox")
            + Block("polled", wheel, config[wheel.Id], "wheel") + Block("polled", wheel, Cut(wheel), "wheel-cut")
            + Block("polled", keys, Cut(keys), "keys-cut") + Block("polled", rumble, config[rumble.Id], "rumble")
            + Block("polled", ds, config[ds.Id], "ds") + Block("polled", sidewinder, config[sidewinder.Id], "sidewinder")
            + Block("polled", ds4, config[ds4.Id], "ds4") + Block("polled", pid, config[pid.Id], "pid")
            + Block("polled", pid, hugeValues, "pid-huge");
        string script = string.Concat(cases.Select(k => $"stream {k.Stream}\nversion tag-own\n{k.Prepare}device {k.Device} 0 driver\n"
            + string.Concat(k.Steps.Where(s => s.Line.Length > 0).Select(s => s.Line + "\n")) + "remove\n"));

        var t = RunScript(tree, plan, script, work, "polled-tree");
        foreach (var k in cases)
        {
            var (ok, detail) = Polled(k, t);
            c.Check(k.Name, ok, detail);
        }
        var o = RunScript(oracle, plan, script, work, "polled-oracle");
        var passed = cases.Where(k => Polled(k, o).Ok).Select(k => k.Name).ToList();
        c.Check($"9bd6279's driver fails each of these {cases.Count} cases", passed.Count == 0,
                passed.Count == 0 ? "" : $"it passes: {string.Join("; ", passed)}");
    }

    /// <summary>A case's answers against its steps, request by request, and
    /// its reads.</summary>
    static (bool Ok, string Detail) Polled(PolledCase k, Dictionary<string, List<(string Tag, byte[] Data)>> run)
    {
        static string Answer(byte[] x) => Status(x) == 0
            ? Convert.ToHexString(Body(x)[..Math.Min((int)Info(x), Body(x).Length)]) : Status(x).ToString("X8");
        static string Cut(string s) => s.Length <= 12 ? s : $"{s[..8]}... ({s.Length / 2} bytes)";
        if (!run.TryGetValue(k.Stream, out var outs)) return (false, "the run has no such stream");
        var asked = k.Steps.Where(s => s.Want != null).ToList();
        var got = outs.Where(o => o.Tag is "getinput" or "getfeature").Select(o => Answer(o.Data)).ToList();
        if (got.Count != asked.Count) return (false, $"{got.Count} answers to {asked.Count} requests");
        for (int i = 0; i < got.Count; i++)
            if (got[i] != asked[i].Want)
                return (false, $"request {i + 1}, {asked[i].Line}: {Cut(got[i])}, not {Cut(asked[i].Want!)}");
        if (k.Reads != null)
        {
            var reads = Of(outs, "read").Select(Answer).ToList();
            if (!reads.SequenceEqual(k.Reads))
                return (false, $"reads {string.Join(" ", reads.Select(Cut))}, not {string.Join(" ", k.Reads.Select(Cut))}");
        }
        return (true, $"{got.Count} answers");
    }

    // ── plans and scripts ────────────────────────────────────────────────

    /// <summary>The values a plan holds for each profile, by name.</summary>
    internal static Dictionary<string, List<RegValue>> PlanValues(string plan)
    {
        var map = new Dictionary<string, List<RegValue>>(StringComparer.Ordinal);
        List<RegValue>? cur = null;
        foreach (var raw in plan.Split('\n'))
        {
            var w = raw.TrimEnd('\r').Split(' ');
            if (w[0] == "profile") cur = map.TryAdd(w[2], new()) ? map[w[2]] : null;
            else if (w[0] == "value" && cur != null)
                cur.Add(new RegValue(w[1], int.Parse(w[2]), w[3] == "-" ? Array.Empty<byte>() : Convert.FromHexString(w[3])));
            else if (w[0] == "end") cur = null;
        }
        return map;
    }

    internal static List<RegValue> With(List<RegValue> values, string name, int kind, byte[]? data)
    {
        var list = values.Where(v => v.Name != name).ToList();
        if (data != null) list.Add(new RegValue(name, kind, data));
        return list;
    }

    internal const int RegBinary = 3, RegDword = 4;

    internal static string Block(string group, ControllerProfile p, List<RegValue> values, string name, params string[] flags)
    {
        var sb = new StringBuilder();
        AddProfile(sb, group, p, values, name);
        string text = sb.ToString();
        return flags.Length == 0 ? text : text[..^"end\n".Length] + string.Concat(flags.Select(f => f + "\n")) + "end\n";
    }

    /// <summary>The harness on a plan and a script, its streams read whole.</summary>
    internal static Dictionary<string, List<(string Tag, byte[] Data)>> RunScript(string exe, string plan, string script, string work, string label)
    {
        string planFile = Path.Combine(work, label + ".plan"), scriptFile = Path.Combine(work, label + ".script"), output = Path.Combine(work, label + ".bin");
        File.WriteAllText(planFile, "hm-driver-plan 1\n" + plan, new UTF8Encoding(false));
        File.WriteAllText(scriptFile, "hm-driver-script 1\n" + script, new UTF8Encoding(false));
        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = Path.GetDirectoryName(exe)!,
        };
        foreach (var a in new[] { "--script", planFile, scriptFile, output }) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi) ?? throw new InvalidOperationException($"could not start {exe}");
        var err = p.StandardError.ReadToEndAsync();
        p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        if (p.ExitCode != 0) throw new InvalidOperationException($"{Path.GetFileName(exe)} exited {p.ExitCode}: {err.Result.Trim()}");
        var streams = new Dictionary<string, List<(string, byte[])>>(StringComparer.Ordinal);
        using var br = new BinaryReader(File.OpenRead(output), Encoding.ASCII);
        List<(string, byte[])>? cur = null;
        for (;;)
        {
            int kind = br.BaseStream.ReadByte();
            if (kind == 'S') { string name = Encoding.ASCII.GetString(br.ReadBytes(br.ReadUInt16())); streams[name] = cur = new(); }
            else if (kind == 'O')
            {
                string tag = Encoding.ASCII.GetString(br.ReadBytes(br.ReadByte()));
                cur!.Add((tag, br.ReadBytes(checked((int)br.ReadUInt32()))));
            }
            else if (kind == 'N') { br.ReadBytes(br.ReadByte()); br.ReadBytes(checked((int)br.ReadUInt32())); }
            else if (kind == 'E') break;
            else throw new InvalidDataException($"{output}: record kind {kind}");
        }
        return streams;
    }

    /// <summary>The IDs case 5's Sony matrix asks, in its order
    /// (hm_case_sony.c CollectIds): the Sony-coded IDs, then every other
    /// declared feature ID and report 0, ascending.</summary>
    static List<byte> MatrixIds(ControllerProfile p)
    {
        var map = p.GetOrBuildReportMap();
        var rest = new SortedSet<byte>(map.Reports.Where(r => r.Kind == HidReportKind.Feature).Select(r => r.ReportId)) { 0 };
        foreach (var id in SonyIds) rest.Remove(id);
        return SonyIds.Concat(rest).ToList();
    }

    static string GetFeature(ControllerProfile p, byte id, int size) =>
        $"getfeature {(p.GetOrBuildReportMap().UsesReportIds ? id : (byte)0):X2} {size} {id:X2}\n";

    /// <summary>A copy of a catalog profile that takes the model its
    /// identity gives it over a connection, as one made outside the catalog
    /// does.</summary>
    static ControllerProfile OverConnection(ControllerProfile p, bool bluetooth)
    {
        var copy = p.Clone();
        copy.Connection = bluetooth ? "bluetooth" : "usb";
        copy.DeviceModelFrom = null;
        copy.ResolvedCache = ModelRegistry.Resolve(copy, ModelRegistry.Catalog, outsideCatalog: true);
        return copy;
    }

    // Outputs the contract adds or moves, left out of the comparison.
    static readonly HashSet<string> Bookkeeping = new(StringComparer.Ordinal)
        { "section.version", "section.ack", "fdo.queryproperty", "registry.open" };

    static List<(string Tag, byte[] Data)> Compared(List<(string Tag, byte[] Data)> outs) =>
        outs.Where(o => !Bookkeeping.Contains(o.Tag)).ToList();

    // ── the Sony matrix ──────────────────────────────────────────────────

    /// <summary>9bd6279's outputs as the tree has them on a descriptor
    /// without the PID page. That driver served the PID block on any
    /// descriptor: a GET_FEATURE of 0x11 that no answer covers succeeded
    /// with nothing written, and one of 0x13 failed with
    /// STATUS_NO_SUCH_DEVICE. Both fail with STATUS_NOT_SUPPORTED now, and
    /// nothing else may differ.</summary>
    static List<(string Tag, byte[] Data)> WithoutPid(List<(string Tag, byte[] Data)> outs, List<byte> ids, ref int moved)
    {
        const uint NoSuchDevice = 0xC000000E;
        var list = new List<(string Tag, byte[] Data)>(outs);
        int request = 0;
        for (int i = 0; i < list.Count; i++)
        {
            if (list[i].Tag != "getfeature") continue;
            byte id = ids[request++ / 66];
            byte[] x = list[i].Data;
            if (!(id == 0x11 && Status(x) == 0 && Info(x) == 0) && !(id == 0x13 && Status(x) == NoSuchDevice)) continue;
            x = (byte[])x.Clone();
            BinaryPrimitives.WriteUInt32LittleEndian(x.AsSpan(4), NotSupported);
            list[i] = (list[i].Tag, x);
            moved++;
        }
        return list;
    }

    /// <summary>The second DualShock 4's report 0xA3 (GP2040-CE
    /// PS4Driver.cpp output_0xa3).</summary>
    static readonly byte[] SecondDualShock4Firmware = Convert.FromHexString(
        "A34A756E2020392032303137000000000031323A33363A34310000000000000000000108B40100000007A0102000A00200");

    /// <summary>9bd6279's outputs as the tree has them on a DualShock 4. A
    /// real pad gives three answers otherwise than that driver's table:
    /// report 0x02 is 37 bytes, as its descriptor declares, where a buffer
    /// of 41 or more got 41, report 0x12 has the Bluetooth device class
    /// 08 25 00 at 7 to 9, where it had zeros, and a 09CC's report 0xA3 is
    /// its own, where it was the 05C4's. Nothing else may differ.</summary>
    static List<(string Tag, byte[] Data)> AsDualShock4(ControllerProfile p, List<(string Tag, byte[] Data)> outs, List<byte> ids, ref int corrected)
    {
        if (p.ProductId is not (0x05C4 or 0x09CC)) return outs;
        var list = new List<(string Tag, byte[] Data)>(outs);
        int request = 0;
        for (int i = 0; i < list.Count; i++)
        {
            if (list[i].Tag != "getfeature") continue;
            byte id = ids[request++ / 66];
            if (Status(list[i].Data) != 0) continue;
            byte[] x = (byte[])list[i].Data.Clone();
            if (id == 0x02 && Info(x) == 41) BinaryPrimitives.WriteUInt32LittleEndian(x.AsSpan(8), 37);
            else if (id == 0x12) new byte[] { 0x08, 0x25, 0x00 }.CopyTo(x, 12 + 7);
            else if (id == 0xA3 && p.ProductId == 0x09CC) SecondDualShock4Firmware.CopyTo(x, 12);
            else continue;
            list[i] = (list[i].Tag, x);
            corrected++;
        }
        return list;
    }

    static void Matrix(Checks c, IReadOnlyList<ControllerProfile> catalog, string keptPlan, string tree, string oracle, string work)
    {
        var kept = PlanValues(keptPlan);
        // A profile whose live feature report answers GET_FEATURE with its
        // state is left out: its answer is the frame the SDK wrote, which
        // ds3-engine and host-contract compare (DD-5). So is one with
        // answers of its own, dualshock-3 and ps-move: 9bd6279's table gave
        // them the DualSense's, and Cases asks them for their own.
        var sony = catalog.Where(p => p.VendorId == 0x054C && !p.RequiresUsbipBackend && DeviceOrchestrator.LiveFeatureReportValue(p) == null
                                      && p.FeatureStubs == null)
            .OrderBy(p => p.Id, StringComparer.Ordinal).ToList();
        var control = catalog.First(p => p.Id == "heusinkveld-ultimate-pedals");
        var treeConfig = InstanceConfig(sony.Append(control).ToList(), work);
        var oPlan = new StringBuilder();
        var tPlan = new StringBuilder();
        var script = new StringBuilder();
        var tScript = new StringBuilder();
        var subjects = sony.Select(p => (p, Group: "sony")).Append((control, Group: "control")).ToList();
        foreach (var (p, _) in subjects)
            if (UsbipEmulatedDevice.PidCandidatesFor(p.GetDescriptorBytes()) != null) throw new InvalidOperationException($"{p.Id} has PID reports");
        string? mutated = null;
        foreach (var (p, group) in subjects)
        {
            if (!kept.TryGetValue(p.Id, out var keptValues)) throw new InvalidOperationException($"the kept plan has no {p.Id}");
            foreach (int bt in group == "control" ? new[] { 0 } : new[] { 0, 1 })
            {
                oPlan.Append(Block(group, p, With(keptValues, "Bluetooth", RegDword, BitConverter.GetBytes(bt)), $"{p.Id}#bt{bt}"));
                var variant = group == "control" ? p : OverConnection(p, bt == 1);
                foreach (int index in group == "control" ? new[] { 0 } : new[] { 0, 1, 15 })
                {
                    byte[] blob = DeviceOrchestrator.FeatureAnswersBlob(variant, index);
                    string name = $"{p.Id}#bt{bt}#idx{index}";
                    tPlan.Append(Block(group, p, With(treeConfig[p.Id], "FeatureAnswers", RegBinary, blob), name));
                    string stream = group == "control" ? $"sony/{p.Id}/control-nopid-idx{index}" : $"sony/{p.Id}/bt{bt}-idx{index}";
                    var body = new StringBuilder();
                    foreach (byte id in MatrixIds(p))
                        for (int size = 0; size <= 65; size++) body.Append(GetFeature(p, id, size));
                    body.Append("remove\n");
                    script.Append($"stream {stream}\ndevice {p.Id}#bt{bt} {index} driver\n").Append(body);
                    tScript.Append($"stream {stream}\nversion tag-own\ndevice {name} {index} driver\n").Append(body);
                    if (p.Id == "dualsense" && bt == 0 && index == 0)
                    {
                        // The mutation: the first byte of the last page in
                        // the arena, 0xA3's last byte, flipped.
                        var bad = (byte[])blob.Clone();
                        bad[^1] ^= 0xFF;
                        mutated = Block(group, p, With(treeConfig[p.Id], "FeatureAnswers", RegBinary, bad), name)
                            + $"\n#stream {stream}\nversion tag-own\ndevice {name} {index} driver\n" + body;
                    }
                }
            }
        }
        var o = RunScript(oracle, oPlan.ToString(), script.ToString(), work, "matrix-oracle");
        var t = RunScript(tree, tPlan.ToString(), tScript.ToString(), work, "matrix-tree");
        int same = 0, outputs = 0, moved = 0, corrected = 0;
        var differ = new List<string>();
        // A descriptor that declares no feature report has every GET_FEATURE
        // refused by HidClass before a driver sees it (commit 1c126ed), so
        // 9bd6279's answers there, which the harness reaches through the
        // caller's first buffer byte, are no device's. The tree's driver
        // answers none of them.
        var unreachable = subjects.Where(x => !x.Item1.GetOrBuildReportMap().Reports.Any(r => r.Kind == HidReportKind.Feature))
            .Select(x => x.Item1.Id).ToHashSet(StringComparer.Ordinal);
        var refusedAll = new List<string>();
        foreach (var (name, os) in o)
        {
            if (!t.TryGetValue(name, out var ts)) { differ.Add($"{name}: not in the tree's run"); continue; }
            if (unreachable.Contains(name.Split('/')[1]))
            {
                var g = Of(ts, "getfeature");
                if (g.All(x => Status(x) == NotSupported || (Status(x) == TooSmall && Info(x) == 0)) && Of(ts, "ring").Count == 0)
                    refusedAll.Add(name);
                else differ.Add($"{name}: the tree answers a GET on a descriptor with no feature report");
                continue;
            }
            var subject = subjects.First(x => x.Item1.Id == name.Split('/')[1]).Item1;
            var ids = MatrixIds(subject);
            var a = Compared(AsDualShock4(subject, WithoutPid(os, ids, ref moved), ids, ref corrected));
            var b = Compared(ts);
            int at = Enumerable.Range(0, Math.Min(a.Count, b.Count)).FirstOrDefault(i => a[i].Tag != b[i].Tag || !a[i].Data.AsSpan().SequenceEqual(b[i].Data), -1);
            int opensA = os.Count(x => x.Tag == "registry.open"), opensB = ts.Count(x => x.Tag == "registry.open");
            if (at < 0 && a.Count == b.Count && opensA == opensB) { same++; outputs += a.Count; continue; }
            differ.Add(at >= 0 ? $"{name}: output {at} {a[at].Tag} {Convert.ToHexString(a[at].Data)} against {b[at].Tag} {Convert.ToHexString(b[at].Data)}"
                               : $"{name}: {a.Count} outputs against {b.Count}, hardware key opened {opensA} and {opensB} times");
        }
        foreach (var d in differ.Take(8)) c.Info(d);
        c.Check($"9bd6279's Sony table and the tree's FeatureAnswers under the contract agree on every stream of the matrix whose descriptor declares a feature report",
                differ.Count == 0 && o.Count == t.Count && o.Count == subjects.Sum(s => s.Group == "control" ? 1 : 6) && same > 0,
                $"{same} identical, {outputs} outputs compared, {differ.Count} differ");
        c.Check("among them are the feature reports 0x11 and 0x13 of a device without the PID page, which that driver took for the PID block's", moved > 0,
                $"{moved} answers");
        // On each of a pad's six streams: 0x02 in buffers of 41 to 65, 0x12
        // in 16 to 65, and a 09CC's 0xA3 in 49 to 65.
        var pads = sony.Where(p => p.ProductId is 0x05C4 or 0x09CC).ToList();
        c.Check($"and {string.Join(", ", pads.Select(p => p.Id))} differ from that table in the length of 0x02, the device class of 0x12 and a 09CC's 0xA3, and in nothing else",
                pads.Count > 0 && corrected == pads.Sum(p => 6 * (25 + 50 + (p.ProductId == 0x09CC ? 17 : 0))), $"{corrected} answers");
        c.Check($"on {string.Join(" and ", unreachable.OrderBy(x => x, StringComparer.Ordinal))}, whose descriptors declare no feature report, the tree answers no GET and publishes nothing",
                refusedAll.Count == unreachable.Count * 6, $"{refusedAll.Count} streams");

        // The mutation must show.
        var parts = mutated!.Split("\n#", 2);
        var m = RunScript(tree, parts[0], parts[1], work, "matrix-mutation");
        var (mn, ms) = m.Single();
        var ok = Compared(o[mn]);
        var mm = Compared(ms);
        int firstBad = Enumerable.Range(0, Math.Min(ok.Count, mm.Count)).FirstOrDefault(i => !ok[i].Data.AsSpan().SequenceEqual(mm[i].Data), -1);
        c.Check("one answer byte changed in dualsense's blob: the comparison fails", firstBad >= 0,
                firstBad >= 0 ? $"{mn} output {firstBad} differs" : "no difference");
    }

    // ── the contract's cases ─────────────────────────────────────────────

    internal static uint Status(byte[] completion) => BinaryPrimitives.ReadUInt32LittleEndian(completion.AsSpan(4));
    internal static uint Info(byte[] completion) => BinaryPrimitives.ReadUInt32LittleEndian(completion.AsSpan(8));
    internal static ReadOnlySpan<byte> Body(byte[] completion) => completion.AsSpan(12);

    internal static List<byte[]> Of(List<(string Tag, byte[] Data)> s, string tag) => s.Where(x => x.Tag == tag).Select(x => x.Data).ToList();

    static uint Added(List<(string Tag, byte[] Data)> s) => BinaryPrimitives.ReadUInt32LittleEndian(Of(s, "device.add")[0]);

    /// <summary>A profile loaded from JSON the check writes, as a program's
    /// own file loads.</summary>
    static ControllerProfile Load(string work, JsonObject json)
    {
        string dir = Path.Combine(work, "profiles-" + json["id"]!.GetValue<string>());
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "p.json"), json.ToJsonString());
        using var ctx = new HMContext();
        ctx.LoadProfilesFromDirectory(dir);
        var issue = ctx.ProfileLoadIssues.FirstOrDefault();
        return ctx.GetProfile(json["id"]!.GetValue<string>())?.Inner
            ?? throw new InvalidOperationException($"{json["id"]} did not load: {issue?.JsonPath} {issue?.Reason}");
    }

    static JsonObject Repo(string file) =>
        JsonNode.Parse(File.ReadAllText(Path.Combine(Program.ProbeDir(), "..", "..", "..", "profiles", file)),
            documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true })!.AsObject();

    /// <summary>FeatureAnswers with its header's length written again.</summary>
    static byte[] Sized(byte[] blob)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(blob, (uint)blob.Length);
        return blob;
    }

    /// <summary>A blob of 65 plain one-byte answers, one past the driver's
    /// entries.</summary>
    static byte[] PastEntries()
    {
        const int n = 65;
        var blob = new byte[16 + n * 16 + n];
        BinaryPrimitives.WriteUInt32LittleEndian(blob.AsSpan(4), 4);
        BinaryPrimitives.WriteUInt16LittleEndian(blob.AsSpan(8), n);
        for (int i = 0; i < n; i++)
        {
            var e = blob.AsSpan(16 + i * 16, 16);
            e[0] = 0x05; e[7] = 1; e[8] = 1;
            BinaryPrimitives.WriteUInt16LittleEndian(e[12..], (ushort)i);
        }
        return Sized(blob);
    }

    static void Cases(Checks c, IReadOnlyList<ControllerProfile> catalog, string tree, string oracle, string work)
    {
        var ds = catalog.First(p => p.Id == "dualsense-bt");
        var xbox = catalog.First(p => p.Id == "xbox-360-wired");
        var move = catalog.First(p => p.Id == "ps-move");
        var ds3 = catalog.First(p => p.Id == "dualshock-3");
        var config = InstanceConfig(new List<ControllerProfile> { ds, xbox, move, ds3 }, work);
        var dsValues = config[ds.Id];
        byte[] dsBlob = DeviceOrchestrator.FeatureAnswersBlob(ds, 1);
        var vIdx1 = With(With(dsValues, "FeatureAnswers", RegBinary, dsBlob), "FunctionMode", RegDword, BitConverter.GetBytes(1));
        byte[] format3 = (byte[])dsBlob.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(format3.AsSpan(4), 3);

        // The test channel and the Deck's table (Answers.cs in
        // profile_model_check holds the same shapes on the SDK side).
        var chan = Repo(@"sony\dualsense.json");
        chan["id"] = "test-channel";
        chan.Remove("deviceModelFrom");
        string Page(byte status, byte fill) => "810104" + status.ToString("X2") + string.Concat(Enumerable.Repeat(fill.ToString("X2"), 4));
        chan["featureStubs"] = new JsonObject
        {
            ["reports"] = new JsonArray(
                new JsonObject { ["id"] = "0x05", ["size"] = 41, ["minLength"] = 41, ["data"] = "05AABB", ["notify"] = true },
                new JsonObject
                {
                    ["id"] = "0x81", ["size"] = 64,
                    ["message"] = new JsonObject { ["onReport"] = "0x80", ["at"] = 1, ["value"] = "0104" },
                    ["pages"] = new JsonArray(Page(3, 0x11), Page(3, 0x22), Page(2, 0x33)),
                }),
        };
        var channel = Load(work, chan);
        var deckJson = Repo(@"valve\steam-deck-composite.json");
        var deck = new JsonObject
        {
            ["id"] = "test-deck-channel", ["name"] = "Deck channel test", ["vendor"] = "Valve", ["vid"] = "0x28DE", ["pid"] = "0x1205",
            ["type"] = "gamepad", ["descriptor"] = deckJson["descriptor"]!.GetValue<string>(),
            ["featureStubs"] = deckJson["featureStubs"]!.DeepClone(),
        };
        var deckProfile = Load(work, deck);
        var chanConfig = InstanceConfig(new List<ControllerProfile> { channel, deckProfile }, work);

        // The key a dualsense-bt create and then an xbox-360-wired create
        // leave on one index.
        var after = KeyAfter(new[] { ds, xbox }, work);

        var plan = new StringBuilder()
            .Append(Block("sony", ds, dsValues, "ds"))
            .Append(Block("sony", ds, With(dsValues, "FeatureAnswers", RegBinary, DeviceOrchestrator.FeatureAnswersBlob(ds, 0)), "ds0"))
            .Append(Block("sony", ds, vIdx1, "ds-nohw", "nohwindex"))
            .Append(Block("sony", ds, vIdx1, "ds-noid", "noidentity"))
            .Append(Block("sony", ds, With(dsValues, "FeatureAnswers", RegBinary, Sized(dsBlob[..^1])), "ds-truncated"))
            .Append(Block("sony", ds, With(dsValues, "FeatureAnswers", RegBinary, format3), "ds-format3"))
            .Append(Block("sony", ds, With(dsValues, "FeatureAnswers", RegBinary, PastEntries()), "ds-past"))
            .Append(Block("sony", ds, With(dsValues, "CachedInputReportIds", RegBinary, null), "ds-nocached"))
            .Append(Block("sony", ds, With(dsValues, "CachedInputReportIds", RegBinary, new byte[] { 0x31 }), "ds-cached31"))
            .Append(Block("sony", channel, chanConfig[channel.Id], "channel"))
            .Append(Block("steam", deckProfile, chanConfig[deckProfile.Id], "deck"))
            .Append(Block("sony", move, config[move.Id], "move"))
            .Append(Block("sony", ds3, config[ds3.Id], "ds3"))
            .Append(Block("xusb", xbox, after, "xbox-after-ds"))
            .ToString();
        var s = new StringBuilder();
        string Asks(params byte[] ids) => string.Concat(ids.Select(id => $"getfeature {id:X2} 64 {id:X2}\n"));
        foreach (var v in new[] { "absent", "max3", "range5" })
            s.Append($"stream stale-{v}\nversion {v}\ndevice ds 0 driver\n").Append(Asks(SonyIds)).Append("remove\n");
        s.Append("stream tag-other\nversion tag-other\ndevice ds 0 driver\n");
        s.Append("stream range45\nversion range45\ndevice ds0 0 driver\n").Append(Asks(0x05)).Append("remove\n");
        s.Append("stream index1-no-hardware-value\nversion tag-own\ndevice ds-nohw 1 driver\n").Append(Asks(0x09)).Append("remove\n");
        s.Append("stream entry-other-tag\nversion tag-other\ndevice ds-nohw 1 driver\n");
        s.Append("stream no-entry-other-tag\nversion tag-other\ndevice ds-noid 1 driver\n");
        foreach (var bad in new[] { "ds-truncated", "ds-format3", "ds-past", "ds-nocached" })
            s.Append($"stream blob-{bad}\nversion tag-own\ndevice {bad} 0 driver\n");
        s.Append("stream channel\nversion tag-own\ndevice channel 0 driver\n")
         .Append("getfeature 81 64 81\nsetfeature 800104\n").Append(Asks(0x81, 0x81, 0x81, 0x81))
         .Append("setfeature 800104\n").Append(Asks(0x81)).Append("setfeature 800999\n").Append(Asks(0x81, 0x05)).Append("remove\n");
        s.Append("stream deck\nversion tag-own\ndevice deck 0 driver\n")
         .Append("setfeature 8300\ngetfeature 00 64 00\nsetfeature AE1401\ngetfeature 00 64 00\nsetfeature AE14FF\ngetfeature 00 64 00\nremove\n");
        // A page selected as a HID host writes it, the ID before the 48 bytes
        // the console sends (DsHidMini docs/MOTION.md, Page select and read).
        string Select(byte page) => $"setfeature EF000000000301{page:X2}" + new string('0', 82) + "\n";
        s.Append("stream move\nversion tag-own\ndevice move 0 driver\n")
         .Append(string.Concat(Enumerable.Repeat("getfeature 10 49 10\n", 4))).Append("getfeature 04 16 04\nsetfeature 05").Append(new string('0', 44))
         .Append("\ngetfeature 10 49 10\ngetfeature 05 23 05\nremove\n");
        s.Append("stream ds3\nversion tag-own\ndevice ds3 0 driver\n")
         .Append("getfeature 01 49 01\ngetfeature EF 49 EF\n").Append(Select(0xA0)).Append("getfeature EF 49 EF\ngetfeature EF 49 EF\n")
         .Append(Select(0x90)).Append("getfeature EF 49 EF\ngetfeature 02 49 02\ngetfeature EE 49 EE\nremove\n");
        string Ext(byte id, int len) => string.Concat(Enumerable.Range(0, len).Select(i => i == 0 ? id.ToString("X2") : ((byte)(i * 5)).ToString("X2")));
        s.Append("stream extended\nversion tag-own\ndevice ds0 0 driver\n")
         .Append($"read 78\nframe - {Ext(0x31, 78)}\nread 78\nframe - {Ext(0x31, 77)}\nframe - {Ext(0x32, 78)}\nremove\n");
        s.Append("stream cached\nversion tag-own\ndevice ds-cached31 0 driver\n")
         .Append($"frame 0102030405060708 -\ngetinput 31 78 -\ngetinput 01 78 -\nframe - {Ext(0x31, 78)}\ngetinput 31 78 -\n")
         .Append("frame 0102030405060708 -\ngetinput 31 78 -\ngetinput 01 78 -\nremove\n");
        s.Append("stream xbox-after-ds\nversion tag-own\ndevice xbox-after-ds 0 driver\n").Append(Asks(0x05, 0x09, 0x20)).Append("remove\n");
        // A program that starts again on the index while the device stays:
        // the worker idles into a recycle, and the new program writes two
        // frames before the worker's next turn, the second with the SeqNo
        // the old program's last frame carried.
        s.Append("stream recycle-same-seq\nversion tag-own\ndevice ds0 0 driver\n")
         .Append("read 78\nframe 01A1000000000000 -\nread 78\nframe 01A2000000000000 -\nidle 8\nsdkrestart\n")
         .Append("read 78\nframequeued 01B1000000000000 -\nframe 01B2000000000000 -\ngetinput 01 78 01\nremove\n");
        // The same with no recycle between: the old program's owner pipe
        // closes and the new program starts at once, inside the idle window.
        s.Append("stream exit-same-seq\nversion tag-own\ndevice ds0 0 driver\n")
         .Append("read 78\nframe 01A1000000000000 -\nread 78\nframe 01A2000000000000 -\nsdkexit\nsdkrestart\n")
         .Append("read 78\nframequeued 01B1000000000000 -\nframe 01B2000000000000 -\ngetinput 01 78 01\nremove\n");
        // The old program's last frame went to a read that came after it,
        // and the new program's first frame comes before any read: the read
        // that follows takes it from the cache, after a recycle and after
        // the owner pipe's close.
        foreach (var (name, gap) in new[] { ("recycle-late-read", "idle 8\n"), ("exit-late-read", "sdkexit\n") })
            s.Append($"stream {name}\nversion tag-own\ndevice ds0 0 driver\n")
             .Append("read 78\nframe 01A1000000000000 -\nframe 01A2000000000000 -\nread 78\n")
             .Append(gap).Append("sdkrestart\nframe 01B1000000000000 -\nread 78\nremove\n");

        var t = RunScript(tree, plan, s.ToString(), work, "cases-tree");
        var o = RunScript(oracle, plan, s.ToString(), work, "cases-oracle");
        int oracleFails = 0;
        foreach (var (label, run) in new[] { ("tree", t), ("9bd6279", o) })
        {
            bool isTree = label == "tree";
            var results = Expectations(run);
            foreach (var (name, ok, detail) in results)
            {
                if (isTree) c.Check(name, ok, detail);
                else if (!ok) oracleFails++;
            }
            if (!isTree)
                c.Check($"9bd6279's driver fails {oracleFails} of these {results.Count} cases", oracleFails > 0,
                        string.Join("; ", results.Where(r => r.Ok).Select(r => r.Name)) is { Length: > 0 } passed ? $"it passes: {passed}" : "");
        }
    }

    /// <summary>A device node without its own configuration (the design
    /// note's defects table): with no index, neither an identity entry nor a
    /// ControllerIndex in its hardware key, or with no Controller&lt;index&gt;
    /// key, both drivers fail the start with
    /// STATUS_DEVICE_CONFIGURATION_ERROR, where 9bd6279's read Controller0,
    /// which another controller owns, or started as an Xbox 360 pad on
    /// defaults, or read SOFTWARE\HIDMaestro. A key without a report
    /// descriptor fails the HID driver's start too, since no default one is
    /// left. A key without the identity values gives zeros and no string,
    /// where 9bd6279's driver gave an Xbox 360 pad's 045E:028E, version
    /// 0x0114 and "Controller (XBOX 360 For Windows)". HidAttrPid, which
    /// nothing writes, no longer replaces the ProductId. The configured
    /// devices beside them start, in the same script.</summary>
    static void Unconfigured(Checks c, IReadOnlyList<ControllerProfile> catalog, string tree, string oracle, string work)
    {
        var ds = catalog.First(p => p.Id == "dualsense-bt");
        var xbox = catalog.First(p => p.Id == "xbox-360-wired");
        var config = InstanceConfig(new List<ControllerProfile> { ds, xbox }, work);
        var dsValues = config[ds.Id];
        var xboxValues = config[xbox.Id];
        var plan = new StringBuilder()
            .Append(Block("sony", ds, dsValues, "ds"))
            .Append(Block("sony", ds, dsValues, "ds-noindex", "nohwindex", "noidentity"))
            .Append(Block("sony", ds, dsValues, "ds-nokey", "nokey"))
            .Append(Block("sony", ds, With(dsValues, "FunctionMode", RegDword, BitConverter.GetBytes(1)), "ds-parent", "nokey", "parentkey"))
            .Append(Block("sony", ds, With(dsValues, "ReportDescriptor", RegBinary, null), "ds-nodescriptor"))
            .Append(Block("sony", ds, With(With(With(With(With(dsValues, "VendorId", RegDword, null), "ProductId", RegDword, null),
                "VersionNumber", RegDword, null), "ProductString", 1, null), "ManufacturerString", 1, null), "ds-noidentityvalues"))
            .Append(Block("sony", ds, With(dsValues, "ManufacturerString", 1, null), "ds-oldsdk"))
            .Append(Block("sony", ds, With(dsValues, "ManufacturerString", 1, new byte[2]), "ds-nomaker"))
            .Append(Block("sony", ds, With(dsValues, "ManufacturerString", 1, Encoding.Unicode.GetBytes("Unended")), "ds-unended"))
            .Append(Block("sony", ds, With(dsValues, "ManufacturerString", 1, Encoding.Unicode.GetBytes(LongMaker + "\0")), "ds-longmaker"))
            .Append(Block("sony", ds, With(dsValues, "SerialString", 1, new byte[2]), "ds-noserial"))
            .Append(Block("sony", ds, With(dsValues, "SerialString", 1, Encoding.Unicode.GetBytes(OwnSerial)), "ds-ownserial"))
            .Append(Block("sony", ds, With(dsValues, "SerialString", 1, Encoding.Unicode.GetBytes(LongMaker[..SerialNumberSpec.MaxLength] + "\0")), "ds-longserial"))
            .Append(Block("sony", ds, With(dsValues, "HidAttrPid", RegDword, BitConverter.GetBytes(1)), "ds-attrpid"))
            .Append(Block("xusb", xbox, xboxValues, "xbox"))
            .Append(Block("xusb", xbox, xboxValues, "xbox-noindex", "nohwindex", "noidentity"))
            .Append(Block("xusb", xbox, xboxValues, "xbox-nokey", "nokey"))
            .Append(Block("xusb", xbox, xboxValues, "xbox-parent", "nokey", "parentkey"))
            .ToString();
        // IOCTL_HID_GET_DEVICE_ATTRIBUTES, HID_CTL_CODE(9) (hidport.h:190).
        const string Attributes = "ioctl 0x000B0027 - 32\n";
        var s = new StringBuilder();
        // A v1 program's device nodes (no version section), then the same
        // under the tree's SDK, which writes the contract.
        foreach (var v in new[] { "absent", "sdk" })
        {
            s.Append($"stream configured-{v}\nversion {v}\ndevice ds 2 driver\n").Append(Attributes).Append("remove\n");
            s.Append($"stream companion-configured-{v}\nversion {v}\ndevice xbox 2 companion\nremove\n");
            s.Append($"stream no-index-{v}\nversion {v}\ndevice ds-noindex 0 driver\n");
            s.Append($"stream companion-no-index-{v}\nversion {v}\ndevice xbox-noindex 0 companion\n");
            s.Append($"stream no-key-{v}\nversion {v}\ndevice ds-nokey 2 driver\n");
            s.Append($"stream companion-no-key-{v}\nversion {v}\ndevice xbox-nokey 2 companion\n");
        }
        s.Append("stream parent-key\nversion absent\ndevice ds-parent 2 driver\n");
        s.Append("stream companion-parent-key\nversion absent\ndevice xbox-parent 2 companion\n");
        s.Append("stream no-descriptor\nversion absent\ndevice ds-nodescriptor 2 driver\n");
        s.Append("stream no-identity-values\nversion absent\ndevice ds-noidentityvalues 2 driver\n").Append(Attributes)
         .Append($"ioctl 0x{GetString:X8} 0E000000 256\nioctl 0x{GetString:X8} 0F000000 256\nremove\n");
        foreach (string d in new[] { "ds", "ds-oldsdk", "ds-nomaker", "ds-unended", "ds-longmaker", "ds-noserial", "ds-ownserial", "ds-longserial" })
        {
            s.Append($"stream strings-{d}\nversion absent\ndevice {d} 2 driver\n");
            foreach (var (code, id) in StringRequests) s.Append($"ioctl 0x{code:X8} {id:X2}000000 256\n");
            s.Append("remove\n");
        }
        s.Append("stream hidattrpid\nversion absent\ndevice ds-attrpid 2 driver\n").Append(Attributes).Append("remove\n");

        var t = RunScript(tree, plan, s.ToString(), work, "unconfigured-tree");
        var o = RunScript(oracle, plan, s.ToString(), work, "unconfigured-oracle");
        int oracleFails = 0;
        foreach (var (label, run) in new[] { ("tree", t), ("9bd6279", o) })
        {
            bool isTree = label == "tree";
            var results = UnconfiguredExpectations(run, ds);
            foreach (var (name, ok, detail) in results)
            {
                if (isTree) c.Check(name, ok, detail);
                else if (!ok) oracleFails++;
            }
            if (!isTree)
                c.Check($"9bd6279's driver fails {oracleFails} of these {results.Count} cases", oracleFails > 0,
                        string.Join("; ", results.Where(r => r.Ok).Select(r => r.Name)) is { Length: > 0 } passed ? $"it passes: {passed}" : "");
        }
    }

    // IOCTL_HID_GET_STRING, HID_CTL_CODE(4) (hidport.h), whose numbers are
    // the HID class's: 14 the manufacturer, 15 the product and 16 the
    // serial. IOCTL_HID_GET_INDEXED_STRING, HID_OUT_CTL_CODE(120)
    // (hidclass.h), whose numbers are those of the strings in a USB device's
    // descriptor, 1 to 3 on the devices the SDK derives.
    const uint GetString = 0x000B0013, GetIndexedString = 0x000B01E2;
    static readonly (uint Code, byte Id)[] StringRequests =
    {
        (GetString, 14), (GetString, 15), (GetString, 16),
        (GetIndexedString, 1), (GetIndexedString, 2), (GetIndexedString, 3), (GetIndexedString, 4), (GetIndexedString, 0),
    };
    const string OwnSerial = "9B300YCAC60001";
    /// <summary>126 characters, the longest string a USB descriptor holds.</summary>
    static readonly string LongMaker = string.Concat(Enumerable.Range(0, 126).Select(i => (char)('A' + i % 26)));

    static List<(string Name, bool Ok, string Detail)> UnconfiguredExpectations(Dictionary<string, List<(string Tag, byte[] Data)>> r, ControllerProfile ds)
    {
        var res = new List<(string, bool, string)>();
        void Add(string name, Func<(bool, string)> f)
        {
            try { var (ok, d) = f(); res.Add((name, ok, d)); }
            catch (Exception e) { res.Add((name, false, $"{e.GetType().Name}: {e.Message}")); }
        }
        string Pid(string stream)
        {
            var a = Of(r[stream], "ioctl")[0];
            return Status(a) == 0 ? $"{BinaryPrimitives.ReadUInt16LittleEndian(Body(a)[4..]):X4}:{BinaryPrimitives.ReadUInt16LittleEndian(Body(a)[6..]):X4}" : Status(a).ToString("X8");
        }
        string want = $"{ds.VendorId:X4}:{ds.ProductId:X4}";
        foreach (var (v, under) in new[] { ("absent", "a v1 program's device node"), ("sdk", "under the contract") })
        {
            Add($"{under}, configured at index 2: the driver starts with the profile's attributes {want}", () =>
                (Added(r[$"configured-{v}"]) == 0 && Pid($"configured-{v}") == want, $"add {Added(r[$"configured-{v}"]):X8}, attributes {Pid($"configured-{v}")}"));
            Add($"{under}, configured at index 2: the companion starts", () =>
                (Added(r[$"companion-configured-{v}"]) == 0, Added(r[$"companion-configured-{v}"]).ToString("X8")));
            Add($"{under}, no index beside Controller0: the driver's start fails with STATUS_DEVICE_CONFIGURATION_ERROR",
                () => (Added(r[$"no-index-{v}"]) == ConfigError, Added(r[$"no-index-{v}"]).ToString("X8")));
            Add($"{under}, no index beside Controller0: the companion's start fails with STATUS_DEVICE_CONFIGURATION_ERROR",
                () => (Added(r[$"companion-no-index-{v}"]) == ConfigError, Added(r[$"companion-no-index-{v}"]).ToString("X8")));
            Add($"{under}, index 2 and no Controller2: the driver's start fails with STATUS_DEVICE_CONFIGURATION_ERROR",
                () => (Added(r[$"no-key-{v}"]) == ConfigError, Added(r[$"no-key-{v}"]).ToString("X8")));
            Add($"{under}, index 2 and no Controller2: the companion's start fails with STATUS_DEVICE_CONFIGURATION_ERROR",
                () => (Added(r[$"companion-no-key-{v}"]) == ConfigError, Added(r[$"companion-no-key-{v}"]).ToString("X8")));
        }
        Add("the values and FunctionMode 1 in SOFTWARE\\HIDMaestro and no Controller2: the driver's start fails",
            () => (Added(r["parent-key"]) == ConfigError, Added(r["parent-key"]).ToString("X8")));
        Add("the values in SOFTWARE\\HIDMaestro and no Controller2: the companion's start fails",
            () => (Added(r["companion-parent-key"]) == ConfigError, Added(r["companion-parent-key"]).ToString("X8")));
        Add("Controller2 without ReportDescriptor: the start fails, with no default descriptor to fall back on",
            () => (Added(r["no-descriptor"]) == ConfigError, Added(r["no-descriptor"]).ToString("X8")));
        Add("Controller2 without VendorId, ProductId, VersionNumber, ProductString and ManufacturerString: attributes 0000:0000 version 0, no strings", () =>
        {
            var io = Of(r["no-identity-values"], "ioctl");
            var a = io[0];
            ushort ver = BinaryPrimitives.ReadUInt16LittleEndian(Body(a)[8..]);
            bool ok = Added(r["no-identity-values"]) == 0 && Pid("no-identity-values") == "0000:0000" && ver == 0 && Info(io[1]) == 0 && Info(io[2]) == 0;
            return (ok, $"attributes {Pid("no-identity-values")} version {ver:X4}, strings {Status(io[1]):X8} {Info(io[1])} bytes and {Status(io[2]):X8} {Info(io[2])} bytes");
        });
        // The address the SDK wrote for the pad, which it made on index 0
        // (InstanceConfig).
        string product = ds.ProductString, serial = ds.SerialNumber!.For(0, 0);
        // What each of StringRequests gives, null for a request that fails.
        foreach (var (device, what, answers) in new (string, string, string?[])[]
        {
            ("ds", "the manufacturer, the product and the serial by either number, and no string for index 4 and 0",
                new[] { ds.ManufacturerString, product, serial, ds.ManufacturerString, product, serial, null, null }),
            ("ds-oldsdk", "without ManufacturerString, as an SDK before 2.4.4 leaves it, the product string for the manufacturer and for every index",
                new[] { product, product, serial, product, product, product, product, product }),
            ("ds-nomaker", "with an empty ManufacturerString, no manufacturer",
                new[] { null, product, serial, null, product, serial, null, null }),
            ("ds-unended", "with a ManufacturerString that lacks its null, the name with one",
                new[] { "Unended", product, serial, "Unended", product, serial, null, null }),
            ("ds-longmaker", "a manufacturer of 126 characters whole",
                new[] { LongMaker, product, serial, LongMaker, product, serial, null, null }),
            ("ds-noserial", "with an empty SerialString, no serial number",
                new[] { ds.ManufacturerString, product, null, ds.ManufacturerString, product, null, null, null }),
            ("ds-ownserial", "with a SerialString that lacks its null, that serial number with one",
                new[] { ds.ManufacturerString, product, OwnSerial, ds.ManufacturerString, product, OwnSerial, null, null }),
            ("ds-longserial", "the longest serial number a profile takes whole",
                new[] { ds.ManufacturerString, product, LongMaker[..SerialNumberSpec.MaxLength], ds.ManufacturerString, product, LongMaker[..SerialNumberSpec.MaxLength], null, null }),
        })
            Add($"the strings of {device}: {what}", () =>
            {
                var got = Of(r[$"strings-{device}"], "ioctl").Select(x => Status(x) == 0 ? Encoding.Unicode.GetString(Body(x)[..(int)Info(x)]) : Status(x) == InvalidParameter ? null : Status(x).ToString("X8")).ToList();
                return (got.SequenceEqual(answers.Select(x => x == null ? null : x + "\0")), string.Join(" | ", got.Select(x => x?.TrimEnd('\0') ?? "fails")));
            });
        Add($"HidAttrPid 0x0001 beside the profile's ProductId: the attributes stay {want}",
            () => (Added(r["hidattrpid"]) == 0 && Pid("hidattrpid") == want, $"add {Added(r["hidattrpid"]):X8}, attributes {Pid("hidattrpid")}"));
        return res;
    }

    /// <summary>What each case of the script must show.</summary>
    static List<(string Name, bool Ok, string Detail)> Expectations(Dictionary<string, List<(string Tag, byte[] Data)>> r)
    {
        var res = new List<(string, bool, string)>();
        void Add(string name, Func<(bool, string)> f)
        {
            try { var (ok, d) = f(); res.Add((name, ok, d)); }
            catch (Exception e) { res.Add((name, false, $"{e.GetType().Name}: {e.Message}")); }
        }
        foreach (var v in new[] { "absent", "max3", "range5" })
            Add($"a section {v switch { "absent" => "absent", "max3" => "of protocols 2 to 3", _ => "of protocols 5 to 5" }} beside a left FeatureAnswers: every Sony ID fails with STATUS_NOT_SUPPORTED and nothing is published", () =>
            {
                var g = Of(r[$"stale-{v}"], "getfeature");
                bool ok = g.Count == SonyIds.Length && g.All(x => Status(x) == NotSupported) && Of(r[$"stale-{v}"], "ring").Count == 0;
                return (ok, string.Join(" ", g.Select(x => Status(x).ToString("X8"))));
            });
        Add("protocols 4 to 4 with another token's tag: the start fails with STATUS_DEVICE_CONFIGURATION_ERROR",
            () => (Added(r["tag-other"]) == ConfigError, Added(r["tag-other"]).ToString("X8")));
        Add("protocols 4 to 5 with the device node's tag: report 0x05 answers from the blob, 41 bytes", () =>
        {
            var g = Of(r["range45"], "getfeature").Single();
            return (Status(g) == 0 && Info(g) == 41 && Body(g)[0] == 0x05, $"{Status(g):X8} {Info(g)}");
        });
        Add("the driver writes DriverProtocol 5 and DriverProtocolMin 4 at add", () =>
        {
            var v = Of(r["range45"], "section.version")[0];
            int proto = BinaryPrimitives.ReadInt32LittleEndian(v.AsSpan(20)), min = BinaryPrimitives.ReadInt32LittleEndian(v.AsSpan(36));
            return (proto == 5 && min == 4, $"{proto} {min}");
        });
        Add("an identity entry naming index 1 and no hardware value: index 1 at the first add, its MAC byte 1, FunctionMode from Controller1", () =>
        {
            var s = r["index1-no-hardware-value"];
            var g = Of(s, "getfeature").Single();
            return (Added(s) == 0 && Status(g) == 0 && Body(g)[6] == 1 && Of(s, "fdo.filter").Count == 0,
                    $"add {Added(s):X8}, 0x09 {Status(g):X8} byte 6 {(Status(g) == 0 ? Body(g)[6] : -1)}, filter {Of(s, "fdo.filter").Count}");
        });
        // The entry is a killed program's, so the device node is a v1
        // program's, and its hardware key holds no index: it has no index of
        // its own and fails its start. Through 928d03b6 it read index 0 and
        // started on Controller0, no key of its own.
        Add("an identity entry whose section carries another token's tag, and no hardware value: the start fails and reads no v2.0.0 value", () =>
        {
            var s = r["entry-other-tag"];
            return (Added(s) == ConfigError && Of(s, "getfeature").Count == 0, $"add {Added(s):X8}");
        });
        Add("no identity entry and a hardware value whose section carries another tag: the start fails",
            () => (Added(r["no-entry-other-tag"]) == ConfigError, Added(r["no-entry-other-tag"]).ToString("X8")));
        foreach (var (bad, error) in new[] { ("ds-truncated", 1), ("ds-format3", 1), ("ds-past", 1), ("ds-nocached", 2) })
            Add($"{bad}: the start fails with STATUS_DEVICE_CONFIGURATION_ERROR and DriverConfigError {error}", () =>
            {
                var s = r[$"blob-{bad}"];
                var v = Of(s, "section.version")[0];
                int word = BinaryPrimitives.ReadInt32LittleEndian(v.AsSpan(56));
                return (Added(s) == ConfigError && word == error, $"add {Added(s):X8}, error word {word}");
            });
        Add("the channel: GET 0x81 before a SET goes to the PID block and fails, SET 0x80 01 04 then three pages and the last again, a SET restarts them, another action fails, 0x05 still answers", () =>
        {
            var g = Of(r["channel"], "getfeature");
            string Show(byte[] x) => Status(x) == 0 ? Convert.ToHexString(Body(x)[..5]) : Status(x).ToString("X8");
            var shown = g.Select(Show).ToList();
            bool ok = Status(g[0]) == NotSupported && shown[1] == "8101040311" && shown[2] == "8101040322" && shown[3] == "8101040233"
                   && shown[4] == "8101040233" && shown[5] == "8101040311" && Status(g[6]) == NotSupported && Status(g[7]) == 0 && Body(g[7])[0] == 0x05;
            return (ok, string.Join(" ", shown));
        });
        Add("ps-move: four GETs of 0x10 give blocks 00, 01, 82 and 00, a SET of 0x05 leaves the next at 01, 0x04 gives the address, and a GET of 0x05 fails", () =>
        {
            var g = Of(r["move"], "getfeature");
            string Show(byte[] x) => Status(x) == 0 ? $"{Convert.ToHexString(Body(x)[..2])}/{Info(x)}" : Status(x).ToString("X8");
            var shown = g.Select(Show).ToList();
            bool ok = shown.Take(4).SequenceEqual(new[] { "1000/49", "1001/49", "1082/49", "1000/49" })
                      && Status(g[4]) == 0 && Convert.ToHexString(Body(g[4])[..16]) == "040000004D4802082500000000000000"
                      && shown[5] == "1001/49" && Status(g[6]) == NotSupported;
            return (ok, string.Join(" ", shown));
        });
        Add("dualshock-3: 0x01 identifies the pad, 0xEF gives the page the last SET selected each time it is asked, and 0x02 and 0xEE fail", () =>
        {
            var g = Of(r["ds3"], "getfeature");
            string Show(byte[] x) => Status(x) == 0 ? $"{Convert.ToHexString(Body(x)[..8])}/{Info(x)}" : Status(x).ToString("X8");
            var shown = g.Select(Show).ToList();
            bool ok = shown.Take(5).SequenceEqual(new[] { "00010400080C0102/49", "00EF040008030010/49", "00EF0400080301A0/49", "00EF0400080301A0/49", "00EF040008030190/49" })
                      && Status(g[5]) == NotSupported && Status(g[6]) == NotSupported;
            return (ok, string.Join(" ", shown));
        });
        // HID class hands a minidriver an unnumbered report without the
        // caller's leading 0, in both directions (Wine 2df1ee2 hidclass.sys
        // device.c:485, vhidmini2 197ba21 vhidmini.c:765-767): SDL's
        // [00 83 00 ...] arrives as [83 00 ...], and a string request
        // [00 AE len index] as [AE len index], its index at byte 2 as the
        // Deck's table says. At 807a3d4a the driver dropped the first byte
        // of that buffer, so 0x83 at byte 0 never matched.
        Add("the Deck's unnumbered channel as HID class hands it over: 0x83 answers, and 0xAE answers by its index at byte 2", () =>
        {
            var g = Of(r["deck"], "getfeature");
            string Show(byte[] x) => Status(x) == 0 ? Convert.ToHexString(Body(x)[..4]) : Status(x).ToString("X8");
            bool ok = Status(g[0]) == 0 && Body(g[0])[0] == 0x83 && Body(g[0])[1] == 0x2D
                   && Status(g[1]) == 0 && Body(g[1])[2] == 0x01 && Status(g[2]) == 0 && Body(g[2])[2] == 0xFF;
            return (ok, string.Join(" ", g.Select(Show)));
        });
        // The recycle forgets the last SeqNo: the new program's second frame
        // carries the SeqNo the old program's last did, and is new data.
        // At efe5b20a the recycle reset SharedMemSeqNo while the gate read
        // SeenSeqNo, so that frame was skipped and its read stayed pending.
        Add("a recycle after a program starts again on the index forgets the last SeqNo: the frame that repeats it is read", () =>
        {
            var all = Of(r["recycle-same-seq"], "read");
            string Show(byte[] x) => Status(x) == 0 ? Convert.ToHexString(Body(x)[..Math.Min(4, Body(x).Length)]) : Status(x).ToString("X8");
            var g = Of(r["recycle-same-seq"], "getinput");
            bool Holds(byte[] x, byte b) => Status(x) == 0 && Body(x).IndexOf(b) is >= 0 and < 4;
            bool ok = all.Count == 3 && Holds(all[0], 0xA1) && Holds(all[1], 0xA2) && Holds(all[2], 0xB2)
                      && g.Count == 1 && Holds(g[0], 0xB2);
            return (ok, $"reads {string.Join(" ", all.Select(Show))}, polled {string.Join(" ", g.Select(Show))}");
        });
        // A program that ends, and one that starts on the index before any
        // recycle: the owner pipe's close forgets the last SeqNo. At
        // 811f796e only the recycle did, so the new program's frame that
        // repeated the old last SeqNo was skipped.
        Add("a program's end forgets the last SeqNo with no recycle: the next program's frame that repeats it is read", () =>
        {
            var all = Of(r["exit-same-seq"], "read");
            string Show(byte[] x) => Status(x) == 0 ? Convert.ToHexString(Body(x)[..Math.Min(4, Body(x).Length)]) : Status(x).ToString("X8");
            var g = Of(r["exit-same-seq"], "getinput");
            bool Holds(byte[] x, byte b) => Status(x) == 0 && Body(x).IndexOf(b) is >= 0 and < 4;
            bool ok = all.Count == 3 && Holds(all[0], 0xA1) && Holds(all[1], 0xA2) && Holds(all[2], 0xB2)
                      && g.Count == 1 && Holds(g[0], 0xB2);
            return (ok, $"reads {string.Join(" ", all.Select(Show))}, polled {string.Join(" ", g.Select(Show))}");
        });
        // The delivered gate is forgotten with the SeqNo. At f00f0482 it
        // kept the old program's last, so a read after the new program's
        // first frame parked until the new SeqNo passed the old one.
        foreach (var (name, what) in new[] { ("recycle-late-read", "a recycle"), ("exit-late-read", "a program's end") })
            Add($"after {what} the next program's first frame goes to a read that comes after it, from the cache", () =>
            {
                var all = Of(r[name], "read");
                string Show(byte[] x) => Status(x) == 0 ? Convert.ToHexString(Body(x)[..Math.Min(4, Body(x).Length)]) : Status(x).ToString("X8");
                bool Holds(byte[] x, byte b) => Status(x) == 0 && Body(x).IndexOf(b) is >= 0 and < 4;
                bool ok = all.Count == 3 && Holds(all[0], 0xA1) && Holds(all[1], 0xA2) && Holds(all[2], 0xB1);
                return (ok, $"reads {string.Join(" ", all.Select(Show))}");
            });
        Add("an extended frame goes out only at its report's declared length: 0x31 at 78 does, 0x31 at 77 and 0x32 at 78 do not", () =>
        {
            var reads = Of(r["extended"], "read").Where(x => Status(x) == 0).ToList();
            bool ok = reads.Count == 1 && Info(reads[0]) == 78 && Body(reads[0])[0] == 0x31;
            return (ok, string.Join(" ", reads.Select(x => $"{Info(x)}:{(Info(x) > 0 ? Body(x)[0].ToString("X2") : "-")}")));
        });
        Add("with CachedInputReportIds 31 GET_INPUT_REPORT of 0x31 is refused before a 0x31 frame, then answers it, a later 0x01 frame aside, and 0x01 is refused", () =>
        {
            var g = Of(r["cached"], "getinput");
            bool Is31(byte[] x) => Status(x) == 0 && Info(x) == 78 && Body(x)[0] == 0x31;
            bool ok = g.Count == 5 && Status(g[0]) == NotSupported && Status(g[1]) == NotSupported && Is31(g[2]) && Is31(g[3])
                   && Status(g[4]) == NotSupported;
            return (ok, string.Join(" ", g.Select(x => Status(x) == 0 ? $"{Body(x)[0]:X2}:{Info(x)}" : Status(x).ToString("X8"))));
        });
        Add("the key dualsense-bt then xbox-360-wired leave on one index answers 0x05, 0x09 and 0x20 with no Sony byte", () =>
        {
            var g = Of(r["xbox-after-ds"], "getfeature");
            return (g.Count == 3 && g.All(x => Status(x) == NotSupported), string.Join(" ", g.Select(x => Status(x).ToString("X8"))));
        });
        return res;
    }

    // ── the key two creates leave ────────────────────────────────────────

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    static extern int RegLoadAppKeyW(string file, out IntPtr key, int samDesired, int options, int reserved);
    [DllImport("advapi32.dll")]
    static extern int RegOverridePredefKey(IntPtr key, IntPtr newKey);
    [DllImport("advapi32.dll")]
    static extern int RegCloseKey(IntPtr key);

    /// <summary>Controller0's values after WriteInstanceConfig runs for each
    /// profile in turn on index 0, in a hive of the check's own, as case 5
    /// runs it (Case5Driver.InstanceConfig).</summary>
    static List<RegValue> KeyAfter(ControllerProfile[] profiles, string work)
    {
        int rc = RegLoadAppKeyW(Path.Combine(work, "after.hive"), out IntPtr appKey, 0xF003F, 0, 0);
        if (rc != 0) throw new InvalidOperationException($"RegLoadAppKeyW failed with {rc}");
        try
        {
            if ((rc = RegOverridePredefKey(unchecked((IntPtr)(int)0x80000002), appKey)) != 0)
                throw new InvalidOperationException($"RegOverridePredefKey failed with {rc}");
            try
            {
                using (var machine = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion"))
                    if (machine != null) throw new InvalidOperationException("HKLM is not redirected: nothing was written");
                var write = typeof(DeviceOrchestrator).GetMethod("WriteInstanceConfig", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
                foreach (var p in profiles)
                {
                    string type = p.Type;
                    p.Type = "keyboard";
                    try { write.Invoke(null, new object[] { 0, p, DeviceIdentity.ForIndex(0) }); }
                    finally { p.Type = type; }
                }
                using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\HIDMaestro\Controller0")!;
                var values = new List<RegValue>();
                foreach (string name in key.GetValueNames().OrderBy(n => n, StringComparer.Ordinal))
                {
                    var kind = key.GetValueKind(name);
                    object v = key.GetValue(name)!;
                    values.Add(kind switch
                    {
                        Microsoft.Win32.RegistryValueKind.DWord => new RegValue(name, RegDword, BitConverter.GetBytes((int)v)),
                        Microsoft.Win32.RegistryValueKind.Binary => new RegValue(name, RegBinary, (byte[])v),
                        Microsoft.Win32.RegistryValueKind.String => new RegValue(name, 1, Encoding.Unicode.GetBytes((string)v + "\0")),
                        _ => throw new InvalidOperationException($"{name} is {kind}"),
                    });
                }
                return values;
            }
            finally { RegOverridePredefKey(unchecked((IntPtr)(int)0x80000002), IntPtr.Zero); }
        }
        finally { RegCloseKey(appKey); }
    }
}
