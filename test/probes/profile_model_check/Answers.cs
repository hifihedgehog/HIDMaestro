// Answer tables (design note, mechanism 4), the SDK side.
//
// One table for every answer a device gives on request: plain entries by
// the report ID a GET arrives on, message entries by the last SET on their
// own report, pages served in turn, an exact parameter before none, sizes,
// a minimum length, an echo, the request's report ID in byte 0, a CRC and a
// feature-read notification. The Sony answers live in eight named models the
// catalog's Sony profiles name, and the Valve composites, the DualShock 3
// and the PS Move carry their own entries. Here: matching on a profile that carries Sony report-ID answers
// and a DualSense-style test channel together, a parameter at an offset of
// its own, the Sony models, each refusal at load with its JSON path, the
// blob the UMDF2 driver reads, the identity defaults for a profile outside
// the catalog, and the profile HMDeviceExtractor reads from each catalog
// profile's device. The base fails every check: it has one match rule a
// table and its Sony answers in code, loads each refused table below, and
// skips the Valve table with its parameters moved.
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using HIDMaestro;
using HIDMaestro.Internal;
using HIDMaestro.Internal.Usbip;

internal static class Answers
{
    public static int Run()
    {
        var c = new Checks("answers");
        Section(c, "matching", Matching);
        Section(c, "a parameter at its own offset", ParamOffset);
        Section(c, "pages on a plain entry", PlainPages);
        Section(c, "the DualShock 3 and the PS Move", OwnAnswers);
        Section(c, "the DualShock 4", DualShock4Answers);
        Section(c, "the Sony models", SonyModels);
        Section(c, "refusals", Refusals);
        Section(c, "the blob", Blob);
        Section(c, "identity defaults", Identity);
        Section(c, "extraction", Extraction);
        Section(c, "the feature-read notification", Notify);
        return c.Failures;
    }

    /// <summary>Runs one group of checks. An SDK without the members the
    /// group calls fails the group once, naming what it lacks.</summary>
    static void Section(Checks c, string name, Action<Checks> body)
    {
        try { body(c); }
        catch (Exception e) when (e is TypeLoadException or MissingMemberException)
        {
            c.Check($"{name}: the SDK has the members these checks call", false, $"{e.GetType().Name}: {e.Message}");
        }
    }

    static JsonObject FromRepo(string file, string id)
    {
        string path = Path.Combine(Program.RepoRoot(), "profiles", file);
        var o = JsonNode.Parse(File.ReadAllText(path), documentOptions: new JsonDocumentOptions
            { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true })!.AsObject();
        o["id"] = id;
        return o;
    }

    /// <summary>A profile loaded from JSON through the loader, so its own
    /// keys meet the load checks. Null, with the issue, when refused.</summary>
    static (HMProfile? Profile, Api.Issue? Issue) Load(JsonObject json)
    {
        string dir = Path.Combine(Path.GetTempPath(), $"hm-profile-answers-{Environment.ProcessId}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "p.json"), json.ToJsonString());
            using var ctx = new HMContext();
            ctx.LoadProfilesFromDirectory(dir);
            List<Api.Issue> issues;
            try { issues = Api.Issues(ctx, "ProfileLoadIssues"); }
            catch (MissingMemberException) { issues = new(); }
            return (ctx.GetProfile(json["id"]!.GetValue<string>()), issues.FirstOrDefault(i => i.Kind == "Refused"));
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    static byte[]? Get(FeatureStubTable t, byte id, int length, out bool notify)
    {
        int n = t.Lookup(id, length, out notify);
        return n < 0 ? null : t.Answer(n).ToArray();
    }

    static string Hex(byte[]? b) => b == null ? "stall" : Convert.ToHexString(b);

    // ── Matching ─────────────────────────────────────────────────────────

    /// <summary>dualsense with its own table: two of the Sony report-ID
    /// answers and dualsense-tester's test channel (ff340fe ds.util.ts:
    /// SET 0x80 [device][action], then GET 0x81 polled, each answer
    /// 81 device action status and 56 bytes, status 3 for a page with more
    /// to come and 2 for the last, ds.util.ts:164-176, 223-240 and
    /// ds.type.ts:240-246).</summary>
    static JsonObject TestChannelProfile()
    {
        var o = FromRepo(@"sony\dualsense.json", "user-test-channel");
        o.Remove("deviceModelFrom");
        string Page(byte status, byte fill) => "81" + "01" + "04" + status.ToString("X2") + string.Concat(Enumerable.Repeat(fill.ToString("X2"), 4));
        o["featureStubs"] = new JsonObject
        {
            ["reports"] = new JsonArray(
                new JsonObject { ["id"] = "0x09", ["size"] = 20, ["minLength"] = 20, ["data"] = "0902484D000000", ["notify"] = true,
                                 ["patch"] = new JsonArray(new JsonObject { ["at"] = 6, ["length"] = 1, ["encoding"] = "uint8", ["source"] = "index" }) },
                new JsonObject { ["id"] = "0x05", ["size"] = 41, ["minLength"] = 41, ["data"] = "05AABB", ["notify"] = true },
                new JsonObject
                {
                    ["id"] = "0x81", ["size"] = 64,
                    ["message"] = new JsonObject { ["onReport"] = "0x80", ["at"] = 1, ["value"] = "0104" },
                    ["pages"] = new JsonArray(Page(3, 0x11), Page(3, 0x22), Page(2, 0x33)),
                },
                new JsonObject
                {
                    ["id"] = "0x81", ["size"] = 64,
                    ["message"] = new JsonObject { ["onReport"] = "0x80", ["at"] = 1, ["value"] = "0102" },
                    ["data"] = "81010202",
                }),
        };
        return o;
    }

    static void Matching(Checks c)
    {
        var (p, issue) = Load(TestChannelProfile());
        c.Check("a profile with Sony report-ID answers and a test channel loads", p != null, issue?.ToString() ?? "");
        if (p == null) return;
        FeatureStubTable? t = null;
        c.Run("its table builds for index 7", () => (t = FeatureStubTable.From(p.Inner, 7, null, _ => null)) != null);
        if (t == null) return;
        c.Run("report 0x09 answers with the index in its MAC and publishes", () =>
        {
            var a = Get(t, 0x09, 64, out bool n);
            return (a != null && a.Length == 20 && a[6] == 7 && n, Hex(a));
        });
        c.Run("report 0x81 stalls before any SET", () => (Get(t, 0x81, 64, out _) == null, ""));
        c.Run("SET 0x80 01 04, then three GETs of 0x81 serve the three pages, and a fourth the last again", () =>
        {
            t.OnSetFeature(0x80, new byte[] { 0x80, 0x01, 0x04, 0x00 });
            var a = Get(t, 0x81, 64, out _); var b = Get(t, 0x81, 64, out _);
            var d = Get(t, 0x81, 64, out _); var e = Get(t, 0x81, 64, out _);
            bool ok = a?[3] == 3 && a[4] == 0x11 && b?[3] == 3 && b[4] == 0x22 && d?[3] == 2 && d[4] == 0x33 && e?[4] == 0x33;
            return (ok, $"{Hex(a?[..8])} {Hex(b?[..8])} {Hex(d?[..8])} {Hex(e?[..8])}");
        });
        c.Run("a SET on 0x80 starts the pages again", () =>
        {
            t.OnSetFeature(0x80, new byte[] { 0x80, 0x01, 0x04 });
            var a = Get(t, 0x81, 64, out _);
            return (a?[4] == 0x11, Hex(a?[..8]));
        });
        c.Run("another action answers its own entry", () =>
        {
            t.OnSetFeature(0x80, new byte[] { 0x80, 0x01, 0x02 });
            var a = Get(t, 0x81, 64, out _);
            return (a != null && a[2] == 0x02 && a[3] == 0x02, Hex(a?[..8]));
        });
        c.Run("a SET on another report leaves the channel's message", () =>
        {
            t.OnSetFeature(0x05, new byte[] { 0x05, 0x01, 0x04 });
            var a = Get(t, 0x81, 64, out _);
            return (a != null && a[2] == 0x02, Hex(a?[..8]));
        });
        c.Run("an action no entry names stalls, and report 0x05 still answers", () =>
        {
            t.OnSetFeature(0x80, new byte[] { 0x80, 0x09, 0x09 });
            return (Get(t, 0x81, 64, out _) == null && Get(t, 0x05, 64, out _) is { Length: 41 }, "");
        });
        c.Run("report 0x05 refuses a buffer shorter than its minLength", () => (t.Lookup(0x05, 40, out _) == -2, ""));

        // An unnumbered channel: steam-deck-composite as the catalog ships
        // it, its message at byte 0 of a SET on report 0.
        using var ctx = new HMContext();
        ctx.LoadDefaultProfiles();
        var deck = FeatureStubTable.From(ctx.GetProfile("steam-deck-composite")!.Inner, 0, null, _ => null)!;
        c.Run("a descriptor without report IDs: SET 0x83 on report 0, GET report 0 answers 0x83's attributes", () =>
        {
            deck.OnSetFeature(0, new byte[] { 0x83, 0x00 });
            var a = Get(deck, 0, 64, out bool n);
            return (a != null && a[0] == 0x83 && a[1] == 0x2D && n, Hex(a?[..4]));
        });
        c.Run("and a GET naming another report is report 0's on that descriptor", () =>
        {
            var a = Get(deck, 0x42, 64, out _);
            return (a != null && a[0] == 0x83, Hex(a?[..4]));
        });
    }

    // ── A parameter at an offset of its own ──────────────────────────────

    static void ParamOffset(Checks c)
    {
        // steam-deck-composite with its 0xAE entries' parameters at byte 3,
        // one past Valve's framing.
        var o = FromRepo(@"valve\steam-deck-composite.json", "user-param-at-3");
        foreach (var r in o["featureStubs"]!["reports"]!.AsArray())
            if (r!["param"] is JsonObject param) param["at"] = 3;
        var (p, issue) = Load(o);
        c.Check("a table with its parameters at byte 3 loads", p != null, issue?.ToString() ?? "");
        if (p == null) return;
        c.Run("SET AE 14 FF 01 answers index 1, read at byte 3, and SET AE 14 01 FF the entry for any index", () =>
        {
            var t = FeatureStubTable.From(p.Inner, 0, null, _ => null)!;
            t.OnSetFeature(0, new byte[] { 0xAE, 0x14, 0xFF, 0x01 });
            var a = Get(t, 0, 64, out _);
            t.OnSetFeature(0, new byte[] { 0xAE, 0x14, 0x01, 0xFF });
            var b = Get(t, 0, 64, out _);
            return (a?[2] == 0x01 && b?[2] == 0xFF, $"{Hex(a?[..4])} {Hex(b?[..4])}");
        });
    }

    // ── Pages on a plain entry ───────────────────────────────────────────

    /// <summary>A plain entry's pages go round with the GETs, and no SET
    /// changes the next one. A message entry's stay on the last, which
    /// Matching checks.</summary>
    static void PlainPages(Checks c)
    {
        var o = TestChannelProfile();
        o["id"] = "user-plain-pages";
        Reports(o)[1]!.AsObject().Remove("data");
        Reports(o)[1]!["pages"] = new JsonArray("05A1", "05A2", "05A3");
        var (p, issue) = Load(o);
        c.Check("a profile with three pages on a plain entry loads", p != null, issue?.ToString() ?? "");
        if (p == null) return;
        c.Run("seven GETs serve pages 1 2 3 1 2 3 1", () =>
        {
            var t = FeatureStubTable.From(p.Inner, 0, null, _ => null)!;
            string got = string.Join(" ", Enumerable.Range(0, 7).Select(_ => Get(t, 0x05, 64, out bool _)![1].ToString("X2")));
            return (got == "A1 A2 A3 A1 A2 A3 A1", got);
        });
        c.Run("a refused short GET, another report's GET and a SET leave the next page", () =>
        {
            var t = FeatureStubTable.From(p.Inner, 0, null, _ => null)!;
            Get(t, 0x05, 64, out _);
            int refused = t.Lookup(0x05, 40, out _);
            Get(t, 0x09, 64, out _);
            t.OnSetFeature(0x05, new byte[] { 0x05, 0x01 });
            t.OnSetFeature(0x80, new byte[] { 0x80, 0x01, 0x04 });
            var a = Get(t, 0x05, 64, out _);
            return (refused == -2 && a?[1] == 0xA2, $"{refused} {Hex(a?[..2])}");
        });
        c.Run("the blob the UMDF2 driver reads holds the three pages in one plain entry", () =>
        {
            var blob = FeatureStubTable.From(p.Inner, 0, null, _ => null)!.ToBlob();
            var e = blob.AsSpan(FeatureStubTable.BlobHeader + FeatureStubTable.BlobEntry, FeatureStubTable.BlobEntry);
            int arena = FeatureStubTable.BlobHeader + 4 * FeatureStubTable.BlobEntry + BinaryPrimitives.ReadUInt16LittleEndian(e[12..]);
            bool ok = e[0] == 0x05 && (e[1] & FeatureStubTable.FlagMessage) == 0 && e[7] == 3 && e[8] == 41
                      && blob[arena + 1] == 0xA1 && blob[arena + 41 + 1] == 0xA2 && blob[arena + 82 + 1] == 0xA3;
            return (ok, Convert.ToHexString(e));
        });
    }

    // ── The DualShock 3 and the PS Move ──────────────────────────────────

    /// <summary>The two Sony pads that speak none of the DualSense's
    /// reports, read as the programs that read a real one do: psmoveapi
    /// (psmove.c:935-1022 at 97d97e9) and RPCS3 (ps_move_handler.cpp:292-345
    /// at 9508444) for the Move, DsHidMini's probe and docs/MOTION.md
    /// (b9f9dcb) for the DualShock 3. Each report the descriptor declares
    /// and no source answers must fail.</summary>
    static void OwnAnswers(Checks c)
    {
        using var ctx = new HMContext();
        ctx.LoadDefaultProfiles();
        static string Answered(FeatureStubTable t, HMProfile p) => string.Join(" ", p.Inner.GetOrBuildReportMap().Reports
            .Where(r => r.Kind == HidReportKind.Feature).Select(r => r.ReportId).Distinct().OrderBy(x => x)
            .Where(id => Get(t, id, 64, out _) != null).Select(id => $"0x{id:X2}"));

        var move = ctx.GetProfile("ps-move")!;
        c.Run("ps-move answers 0x04 and 0x10 of its eight feature reports, and 0x05 no longer", () =>
        {
            var t = FeatureStubTable.From(move.Inner, 0, null, _ => null)!;
            string got = Answered(t, move);
            return (got == "0x04 0x10", got);
        });
        c.Run("ps-move 0x04: 16 bytes, the index at byte 1, 08 25 00 at 7, on indices 0, 1 and 15", () =>
        {
            foreach (int index in new[] { 0, 1, 15 })
            {
                var a = Get(FeatureStubTable.From(move.Inner, index, null, _ => null)!, 0x04, 16, out bool n);
                if (Hex(a) != $"04{index:X2}00004D4802082500000000000000" || !n) return (false, $"index {index}: {Hex(a)}");
            }
            return (true, "");
        });
        c.Run("ps-move 0x10: from any block a program starts at, three reads give blocks 00, 01 and 82", () =>
        {
            for (int start = 0; start < 3; start++)
            {
                var t = FeatureStubTable.From(move.Inner, 0, null, _ => null)!;
                for (int k = 0; k < start; k++) Get(t, 0x10, 49, out _);
                var read = Enumerable.Range(0, 3).Select(_ => Get(t, 0x10, 49, out bool _)!).ToList();
                if (read.Any(a => a.Length != 49 || a[0] != 0x10)
                    || !read.Select(a => a[1]).OrderBy(x => x).SequenceEqual(new byte[] { 0x00, 0x01, 0x82 }))
                    return (false, $"from {start}: {string.Join(" ", read.Select(a => Hex(a[..2])))}");
            }
            return (true, "");
        });

        var ds3 = ctx.GetProfile("dualshock-3")!;
        c.Run("dualshock-3 answers 0x01 and 0xEF of its four feature reports, and 0x02 no longer", () =>
        {
            var t = FeatureStubTable.From(ds3.Inner, 0, null, _ => null)!;
            string got = Answered(t, ds3);
            return (got == "0x01 0xEF", got);
        });
        c.Run("dualshock-3 0x01: 49 bytes from 00 01, type 18 at 8 to 11, calibration fields 00 01 02", () =>
        {
            var a = Get(FeatureStubTable.From(ds3.Inner, 0, null, _ => null)!, 0x01, 49, out bool n);
            return (a is { Length: 49 } && n && Hex(a[..5]) == "0001040008" && Hex(a[8..12]) == "18181818" && Hex(a[0x25..0x29]) == "03000102", Hex(a));
        });
        c.Run("dualshock-3 0xEF: the plain answer first, then each of the sixteen pages a SET selects, held until the next", () =>
        {
            var t = FeatureStubTable.From(ds3.Inner, 0, null, _ => null)!;
            var plain = Get(t, 0xEF, 49, out _);
            if (plain is not { Length: 49 } || Hex(plain[..8]) != "00EF040008030010") return (false, Hex(plain));
            for (int page = 0; page < 0x100; page += 0x10)
            {
                var set = new byte[49];
                set[0] = 0xEF; set[5] = 0x03; set[6] = 0x01; set[7] = (byte)page;
                t.OnSetFeature(0xEF, set);
                for (int k = 0; k < 2; k++)
                    if (Get(t, 0xEF, 49, out _) is not { Length: 49 } a || Hex(a[..8]) != $"00EF0400080301{page:X2}" || a[0x30] != 0x05)
                        return (false, $"page {page:X2}");
            }
            return (true, "");
        });
        c.Run("dualshock-3 page A0 holds the zero and the 1 g step of the profile's own motion words, and the gyro's zero with no trim", () =>
        {
            var t = FeatureStubTable.From(ds3.Inner, 0, null, _ => null)!;
            var set = new byte[49];
            set[0] = 0xEF; set[5] = 0x03; set[6] = 0x01; set[7] = 0xA0;
            t.OnSetFeature(0xEF, set);
            var a = Get(t, 0xEF, 49, out _)!;
            int U(int at) => a[at] << 8 | a[at + 1];
            // The accelerometer words of the profile's report 0x01: 0 g is
            // the field's center, and -1 g its resolution below that.
            var fields = ds3.Inner.ExtendedReport!.Fields.Where(f => f.Semantic is "accelX" or "accelY" or "accelZ").ToList();
            bool accel = fields.Count == 3 && fields.All(f => f.Center == U(0x11) && f.Center - f.Resolution == U(0x13))
                         && U(0x15) == U(0x11) && U(0x19) == U(0x11) && U(0x17) == U(0x13) && U(0x1B) == U(0x13);
            var gyro = ds3.Inner.ExtendedReport!.Fields.Single(f => f.Semantic == "gyroYaw");
            return (accel && gyro.Center == U(0x1D) && U(0x1F) == 0, Hex(a[0x11..0x21]));
        });
        c.Run("dualshock-3 page F0 carries no pad's serial", () =>
        {
            var t = FeatureStubTable.From(ds3.Inner, 0, null, _ => null)!;
            t.OnSetFeature(0xEF, new byte[] { 0xEF, 0, 0, 0, 0, 0x03, 0x01, 0xF0 });
            var a = Get(t, 0xEF, 49, out _)!;
            return (a[8..0x30].All(b => b == 0), Hex(a));
        });
    }

    // ── The Sony models ──────────────────────────────────────────────────

    /// <summary>Each Sony pad in the catalog but the DualShock 3 and the PS
    /// Move names its model and answers the seven Sony report IDs: the index at byte 6 of 0x09 and 0x12, and on
    /// Bluetooth a CRC-32 over A3 and the answer in the last four bytes of
    /// 0x05, 0x09 and 0x20. Byte for byte against 9bd6279's tables is the
    /// oracle's (case 4 on USB/IP, case 5 on UMDF2).</summary>
    static void SonyModels(Checks c)
    {
        using var ctx = new HMContext();
        ctx.LoadDefaultProfiles();
        var sony = ctx.AllProfiles.Where(p => p.VendorId == 0x054C && p.Inner.Resolved.Model.FeatureStubs != null).ToList();
        c.Check("fifteen Sony catalog profiles carry answers", sony.Count == 15, string.Join(", ", sony.Select(p => p.Id)));
        // The two whose real pad speaks none of the DualSense's reports.
        var own = sony.Where(p => p.Inner.FeatureStubs != null).ToList();
        c.Check("dualshock-3 and ps-move carry their own, and each is its identity's model", own.Select(p => p.Id).OrderBy(x => x, StringComparer.Ordinal)
                .SequenceEqual(new[] { "dualshock-3", "ps-move" }) && own.All(p => p.Inner.DeviceModelFrom == null && p.Inner.Resolved.IdentityModel == p.Id
                && ((IReadOnlyDictionary<string, string>)Api.Prop(p, "DeviceModelSource")!)["answers"] == "own"),
                string.Join(", ", own.Select(p => $"{p.Id} {p.Inner.Resolved.IdentityModel ?? "none"}")));
        foreach (var p in sony.Except(own))
        {
            c.Run($"{p.Id}: takes its answers from the model it names", () =>
            {
                var src = (IReadOnlyDictionary<string, string>)Api.Prop(p, "DeviceModelSource")!;
                return (src["answers"].StartsWith("named:sony-", StringComparison.Ordinal), src["answers"]);
            });
            if (!p.Inner.GetOrBuildReportMap().UsesReportIds)
            {
                // HidClass asks a descriptor without report IDs on report 0
                // alone, which no Sony entry answers, as no Sony table did.
                c.Run($"{p.Id}: its descriptor has no report IDs, so every GET is report 0's and stalls", () =>
                {
                    var t = FeatureStubTable.From(p.Inner, 0, null, _ => null)!;
                    return new byte[] { 0x00, 0x02, 0x05, 0x09, 0x12, 0x20, 0x22, 0xA3 }.All(id => t.Lookup(id, 64, out _) == -1);
                });
                continue;
            }
            bool bt = string.Equals(p.Inner.Connection, "bluetooth", StringComparison.OrdinalIgnoreCase);
            c.Run($"{p.Id}: index at byte 6 of 0x09 and 0x12{(bt ? ", CRC over A3 on 0x05, 0x09 and 0x20" : "")}", () =>
            {
                foreach (int index in new[] { 0, 1, 15 })
                {
                    var t = FeatureStubTable.From(p.Inner, index, null, _ => null)!;
                    foreach (byte id in new byte[] { 0x02, 0x05, 0x09, 0x12, 0x20, 0x22, 0xA3 })
                    {
                        var a = Get(t, id, 64, out bool n);
                        if (a == null || a[0] != id || !n) return (false, $"index {index} report 0x{id:X2}: {Hex(a)}");
                        if (id is 0x09 or 0x12 && a[6] != index) return (false, $"index {index} report 0x{id:X2} byte 6 is {a[6]}");
                        if (bt && id is 0x05 or 0x09 or 0x20)
                        {
                            uint crc = 0xFFFFFFFF;
                            foreach (byte x in new byte[] { 0xA3 }.Concat(a.Take(a.Length - 4)))
                            {
                                crc ^= x;
                                for (int k = 0; k < 8; k++) crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
                            }
                            if (BinaryPrimitives.ReadUInt32LittleEndian(a.AsSpan(a.Length - 4)) != ~crc)
                                return (false, $"index {index} report 0x{id:X2}: CRC");
                        }
                    }
                }
                return (true, "");
            });
        }
    }

    // ── The DualShock 4 ──────────────────────────────────────────────────

    /// <summary>The answers in which a real DualShock 4 differs from
    /// 9bd6279's table. Report 0x02 is 37 bytes, as hid-playstation.c,
    /// ViGEmBus and GP2040-CE have it. Report 0x12 has the device class
    /// 08 25 00 (ViGEmBus, GP2040-CE). Report 0xA3 is each generation's own:
    /// the first pad's in ViGEmBus and WinUHid, the second's in GP2040-CE,
    /// whose hardware word 0xB408 a real 09CC has under Linux.</summary>
    static void DualShock4Answers(Checks c)
    {
        const string First = "A34175672020332032303133000000000030373A30313A3132000000000000000000010031030000004900050000800300";
        const string Second = "A34A756E2020392032303137000000000031323A33363A34310000000000000000000108B40100000007A0102000A00200";
        using var ctx = new HMContext();
        ctx.LoadDefaultProfiles();
        foreach (var (id, firmware) in new[]
                 {
                     ("dualshock-4-v1", First), ("dualshock-4-v1-full", First), ("dualshock-4-v2", Second),
                     ("dualshock-4-v2-composite", Second), ("dualshock-4-v2-bt", Second),
                 })
        {
            var p = ctx.GetProfile(id)!;
            FeatureStubTable Table(int index) => FeatureStubTable.From(p.Inner, index, null, _ => null)!;
            c.Run($"{id} 0x02: 37 bytes in a buffer of 37, 41 or 64, and none in 36", () =>
            {
                var t = Table(0);
                var got = new[] { 37, 41, 64 }.Select(n => Get(t, 0x02, n, out _)?.Length ?? -1).ToList();
                return (got.All(n => n == 37) && Get(t, 0x02, 36, out _) == null, string.Join(" ", got));
            });
            c.Run($"{id} 0x12: the address, 08 25 00 at 7 and no host, on indices 0, 1 and 15", () =>
            {
                foreach (int index in new[] { 0, 1, 15 })
                {
                    var a = Get(Table(index), 0x12, 64, out bool n);
                    if (Hex(a) != $"1202484D0000{index:X2}082500000000000000" || !n) return (false, $"index {index}: {Hex(a)}");
                }
                return (true, "");
            });
            c.Run($"{id} 0xA3: the {(firmware == First ? "first" : "second")} generation's 49 bytes, no CRC", () =>
            {
                var a = Get(Table(0), 0xA3, 64, out bool n);
                return (Hex(a) == firmware && n, Hex(a));
            });
            c.Run($"{id}: each feature report it answers has the length its descriptor declares", () =>
            {
                var t = Table(0);
                var answered = new List<string>();
                foreach (var r in p.Inner.GetOrBuildReportMap().Reports.Where(r => r.Kind == HidReportKind.Feature).GroupBy(r => r.ReportId).Select(g => g.First()))
                {
                    var a = Get(t, r.ReportId, 64, out _);
                    if (a == null) continue;
                    if (a.Length != r.FrameBytes) return (false, $"0x{r.ReportId:X2}: {a.Length} against {r.FrameBytes}");
                    answered.Add($"0x{r.ReportId:X2}/{a.Length}");
                }
                return (answered.Count >= 3, string.Join(" ", answered));
            });
        }
    }

    // ── Refusals at load ─────────────────────────────────────────────────

    static void Refusals(Checks c)
    {
        var cases = new List<(string Name, Action<JsonObject> Edit, string Path, string Reason)>
        {
            ("an id the descriptor does not declare", o => Reports(o)[1]!["id"] = "0x7E", "$.featureStubs.reports[1].id", "does not declare"),
            ("an onReport the descriptor does not declare", o => Reports(o)[2]!["message"]!["onReport"] = "0x7E", "$.featureStubs.reports[2].message.onReport", "not a feature report"),
            ("a message past a SET's 64 bytes", o => Reports(o)[2]!["message"]!["at"] = 63, "$.featureStubs.reports[2].message.at", "outside a SET's 64 bytes"),
            ("a message past its report's size", o => { Reports(o)[2]!["message"]!["onReport"] = "0x05"; Reports(o)[2]!["message"]!["at"] = 40; },
             "$.featureStubs.reports[2].message.at", "are not inside report 0x05's 41 bytes"),
            ("pages beside data on a plain entry", o => Reports(o)[1]!["pages"] = new JsonArray("05"), "$.featureStubs.reports[1].pages", "one of the three"),
            ("a patch on a plain entry's pages", o => { Reports(o)[0]!.AsObject().Remove("data"); Reports(o)[0]!["pages"] = new JsonArray("09", "09"); }, "$.featureStubs.reports[0].patch", "takes no pages"),
            ("a CRC on four bytes", o => { Reports(o)[1]!["size"] = 4; Reports(o)[1]!["minLength"] = 4; Reports(o)[1]!["data"] = "05"; Reports(o)[1]!["crc32"] = new JsonObject { ["seed"] = "A3" }; }, "$.featureStubs.reports[1].crc32", "five bytes"),
            ("a CRC with sizes", o => { Reports(o)[0]!.AsObject().Remove("minLength"); Reports(o)[0]!["sizes"] = new JsonArray(20, 16); Reports(o)[0]!["crc32"] = new JsonObject { ["seed"] = "A3" }; }, "$.featureStubs.reports[0].crc32", "sizes"),
            ("a minLength past the size", o => Reports(o)[1]!["minLength"] = 42, "$.featureStubs.reports[1].minLength", "not 0 to"),
            ("an echo with data", o => Reports(o)[3]!["echo"] = true, "$.featureStubs.reports[3].echo", "takes no data"),
            ("a replyHead it does not know", o => Reports(o)[1]!["replyHead"] = "reportId", "$.featureStubs.reports[1].replyHead", "requestReportId"),
            ("a key a message does not take", o => Reports(o)[2]!["message"]!["value2"] = "01", "$.featureStubs.reports[2].message.value2", "value2"),
            ("a parameter on a plain entry", o => Reports(o)[1]!["param"] = new JsonObject { ["at"] = 3, ["value"] = "01" }, "$.featureStubs.reports[1].param", "message"),
            ("five reports carrying messages", o =>
            {
                foreach (string on in new[] { "0x08", "0x09", "0x20", "0x22" })
                    Reports(o).Add(new JsonObject { ["id"] = "0x81", ["size"] = 64, ["data"] = "81",
                        ["message"] = new JsonObject { ["onReport"] = on, ["at"] = 1, ["value"] = "01" } });
            }, "$.featureStubs.reports", "past the 4"),
            ("sixty-five answers", o =>
            {
                for (int i = 0; i < 61; i++) Reports(o).Add(new JsonObject { ["id"] = "0x22", ["size"] = 64, ["data"] = "22" });
            }, "$.featureStubs.reports", "past the 64"),
        };
        foreach (var (name, edit, path, reason) in cases)
        {
            var o = TestChannelProfile();
            o["id"] = "user-refused";
            edit(o);
            var (p, issue) = Load(o);
            c.Check($"{name}: refused at {path}, naming {reason}", p == null && issue != null && issue.Path == path
                    && issue.Reason.Contains(reason, StringComparison.Ordinal), issue == null ? "loaded" : $"{issue.Path}: {issue.Reason}");
        }
        // A taken model keeps an answer for a report the descriptor lacks.
        using var ctx = new HMContext();
        ctx.LoadDefaultProfiles();
        c.Run("ps-classic takes sony-dualsense though its descriptor has no report IDs, with each of the seven answers noted once and kept", () =>
        {
            var p = ctx.GetProfile("ps-classic")!;
            var r = p.Inner.Resolved;
            return (r.Problem == null && r.Model.FeatureStubs != null && r.Notes.Count == 7, $"{r.Notes.Count} notes");
        });
    }

    static JsonArray Reports(JsonObject o) => o["featureStubs"]!["reports"]!.AsArray();

    // ── The blob ─────────────────────────────────────────────────────────

    static void Blob(Checks c)
    {
        var (p, _) = Load(TestChannelProfile());
        if (p == null) { c.Check("the blob's profile loads", false); return; }
        c.Run("the FeatureAnswers blob: header, entries and arena as driver.h lays them out", () =>
        {
            var t = FeatureStubTable.From(p.Inner, 7, null, _ => null)!;
            byte[] b = t.ToBlob();
            uint length = BinaryPrimitives.ReadUInt32LittleEndian(b);
            uint format = BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(4));
            int count = BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(8));
            bool head = length == b.Length && format == 4 && count == 4 && b[10] == 1 && b[12] == 0x80;
            var e2 = b.AsSpan(16 + 2 * 16, 16);
            bool entry = e2[0] == 0x81 && e2[1] == 0x01 && e2[2] == 0 && e2[3] == 1 && e2[4] == 2 && e2[7] == 3 && e2[8] == 64;
            int arena = 16 + 4 * 16;
            var e0 = b.AsSpan(16, 16);
            int off0 = BinaryPrimitives.ReadUInt16LittleEndian(e0[12..]);
            bool mac = e0[0] == 0x09 && b[arena + off0 + 6] == 7 && e0[8] == 20 && e0[9] == 20 && (e0[1] & 0x10) != 0;
            return (head && entry && mac, $"length {length} format {format} count {count}");
        });
        c.Run("a profile with no answers writes the empty blob: the header alone", () =>
        {
            byte[] b = FeatureStubTable.EmptyBlob();
            return b.Length == 16 && BinaryPrimitives.ReadUInt32LittleEndian(b) == 16 && BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(4)) == 4;
        });
    }

    // ── Identity defaults for a profile outside the catalog ──────────────

    static void Identity(Checks c)
    {
        HMProfile Build(ushort vid, ushort pid, string connection) => new HMProfileBuilder()
            .Id($"user-{vid:x4}-{pid:x4}-{connection}").Vid(vid).Pid(pid).Connection(connection)
            .Descriptor(ProfileDatabase.LoadEmbedded().All.First(x => x.Id == "dualsense").GetDescriptorBytes()!).Build();
        foreach (var (vid, pid, conn, model) in new (ushort, ushort, string, string)[]
                 {
                     (0x054C, 0x0CE6, "usb", "sony-dualsense"), (0x054C, 0x0CE6, "bluetooth", "sony-dualsense-bt"),
                     (0x054C, 0x09CC, "usb", "sony-dualshock4-v2"), (0x054C, 0x09CC, "bluetooth", "sony-dualshock4-v2-bt"),
                     (0x054C, 0x05C4, "usb", "sony-dualshock4"), (0x054C, 0x05C4, "bluetooth", "sony-dualshock4-bt"),
                     (0x054C, 0x0BA0, "usb", "sony-dualshock4"), (0x054C, 0x0DF2, "usb", "sony-dualsense-edge"),
                     (0x054C, 0x0DF2, "bluetooth", "sony-dualsense-edge-bt"), (0x054C, 0x0268, "usb", "sony-dualshock-3"),
                     (0x054C, 0x03D5, "usb", "sony-ps-move"),
                 })
        {
            c.Run($"a profile built in code as {vid:X4}:{pid:X4} over {conn} takes {model} by identity", () =>
            {
                var p = Build(vid, pid, conn);
                var src = (IReadOnlyDictionary<string, string>)Api.Prop(p, "DeviceModelSource")!;
                string want = model.EndsWith("-bt", StringComparison.Ordinal) ? model[..^3] : model;
                return (src["answers"] == $"identity:{model}", src["answers"]);
            });
        }
        c.Run("ResolveDeviceModel names the model a bare Sony profile's identity gives, in a new profile with its notes naming the entry", () =>
        {
            var p = Build(0x054C, 0x09CC, "bluetooth");
            var r = HMDeviceExtractor.ResolveDeviceModel(p);
            return (!ReferenceEquals(r, p) && r.Inner.DeviceModelFrom == "sony-dualshock4-v2-bt"
                    && (r.Notes ?? "").Contains("sony-dualshock4-v2-bt", StringComparison.Ordinal)
                    && ((IReadOnlyDictionary<string, string>)Api.Prop(r, "DeviceModelSource")!)["answers"] == "named:sony-dualshock4-v2-bt"
                    && HMDeviceExtractor.ToJson(r).Contains("\"deviceModelFrom\": \"sony-dualshock4-v2-bt\"", StringComparison.Ordinal),
                    r.Inner.DeviceModelFrom ?? "none");
        });
        c.Run("a profile outside the catalog with no Sony identity takes no answers", () =>
        {
            var p = Build(0x1234, 0x0CE6, "usb");
            return (!(bool)Api.Prop(p, "HasDeviceModel")!, "");
        });
    }

    // ── Extraction ───────────────────────────────────────────────────────

    /// <summary>A profile HMDeviceExtractor reads from a catalog profile's
    /// device must give that device's answers on the same index (S93's
    /// extract lane, offline). The device here is what Windows reports for
    /// the controller the profile creates: its identity, its descriptor,
    /// and the IDs its plan gives the HID child's parent, from which the
    /// extractor reads the bus as hidapi does. At b7b19bf7 the extractor
    /// read the bus from the device path, which for a HIDMaestro Bluetooth
    /// controller is HID\HIDCLASS\..., so the profile it read said usb and
    /// took the answers without the CRC: S93 failed dualsense-bt,
    /// dualsense-bt-full, dualsense-edge-bt and dualshock-4-v2-bt
    /// there.</summary>
    static void Extraction(Checks c)
    {
        using var ctx = new HMContext();
        ctx.LoadDefaultProfiles();
        const int Index = 1;
        string serial = $"HM-CTL-{Index:D4}";
        var withAnswers = ctx.AllProfiles.Where(p => !p.Inner.RequiresUsbipBackend && p.HasDeviceModel
                                                     && p.Inner.Resolved.Model.FeatureStubs != null)
            .OrderBy(p => p.Id, StringComparer.Ordinal).ToList();
        c.Check("the catalog has UMDF2 profiles with answers to extract", withAnswers.Count > 0, withAnswers.Count.ToString());
        foreach (var p in withAnswers)
        {
            c.Run($"{p.Id}: the profile extracted from its device states its bus and names the model its identity gives", () =>
            {
                var x = Extracted(p);
                return (x.Connection == p.Inner.Connection
                        && x.Inner.BluetoothTransport == (p.Inner.Connection == "bluetooth" ? p.Inner.BluetoothTransport ?? "classic" : null)
                        && x.Inner.DeviceModelFrom == p.Inner.Resolved.IdentityModel,
                        $"{x.Connection} {x.Inner.BluetoothTransport ?? "-"} {x.Inner.DeviceModelFrom ?? "none"}, the device {p.Inner.Connection} {p.Inner.BluetoothTransport ?? "-"} {p.Inner.Resolved.IdentityModel ?? "none"}");
            });
            c.Run($"{p.Id}: the extracted profile answers each feature report as the device does on index {Index}", () =>
            {
                var x = Extracted(p);
                var mine = FeatureStubTable.From(p.Inner, Index, serial, _ => null);
                var theirs = FeatureStubTable.From(x.Inner, Index, serial, _ => null);
                var differ = new List<string>();
                foreach (byte r in p.Inner.GetOrBuildReportMap().Reports.Where(r => r.Kind == HidReportKind.Feature).Select(r => r.ReportId).Distinct())
                {
                    string a = mine == null ? "stall" : Hex(Get(mine, r, 65, out _));
                    string b = theirs == null ? "stall" : Hex(Get(theirs, r, 65, out _));
                    if (a != b) differ.Add($"0x{r:X2}");
                }
                return (differ.Count == 0, string.Join(" ", differ));
            });
        }
        // The pool of a force feedback device. Through 2.4.4 a profile read
        // from one started with the library's own limits.
        var stick = ctx.AllProfiles.First(x => x.Id == "sidewinder-force-feedback-2");
        byte most = (byte)PidReportIdExtractor.Extract(stick.Inner.GetDescriptorBytes()).EffectNumbers;
        foreach (var (what, answer, want) in new (string, byte[]?, (ushort, byte, bool, bool)?)[]
        {
            ("1,350 bytes and 15 effects", new byte[] { 0x13, 0x46, 0x05, 0x0F, 0x03 }, (1350, 15, true, true)),
            ("the same in the longer buffer Windows asks for", new byte[] { 0x13, 0x46, 0x05, 0x0F, 0x03, 0x00, 0x00, 0x00 }, (1350, 15, true, true)),
            ("more than a controller can say", new byte[] { 0x13, 0xFF, 0xFF, 0xFF, 0x01 }, (SharedMemoryIO.PID_MAX_RAM, most, true, false)),
            ("bits outside its two flags", new byte[] { 0x13, 0x10, 0x00, 0x04, 0xFC }, (16, 4, false, false)),
            ("what a controller starts with", new byte[] { 0x13, 0xFF, 0x7F, most, 0x03 }, null),
            ("no effect", new byte[] { 0x13, 0x46, 0x05, 0x00, 0x03 }, null),
            ("no memory", new byte[] { 0x13, 0x00, 0x00, 0x0F, 0x03 }, null),
            ("another report's number", new byte[] { 0x12, 0x46, 0x05, 0x0F, 0x03 }, null),
            ("four bytes", new byte[] { 0x13, 0x46, 0x05, 0x0F }, null),
            ("nothing", null, null),
        })
            c.Run($"a force feedback device that answers its pool report with {what} gives the profile {(want is { } w ? $"{w.Item1} bytes and {w.Item2} effects" : "no pool")}, saved and loaded too", () =>
            {
                var device = Device(stick);
                device.PidPoolAnswer = answer;
                var x = FromDevice(device, BusFromIds(Array.Empty<string>(), Array.Empty<string>()));
                string json = HMDeviceExtractor.ToJson(x);
                var loaded = Load(JsonNode.Parse(json)!.AsObject()).Profile;
                var mine = FeatureStubTable.PidPool(x.Inner);
                var theirs = loaded == null ? null : FeatureStubTable.PidPool(loaded.Inner);
                return (loaded != null && mine == want && theirs == want && json.Contains("featureStubs", StringComparison.Ordinal) == (want != null),
                        $"{mine}, loaded {theirs}");
            });
        // The driver answers with five bytes, so a longer report keeps the
        // library's limits: 14 bits of padding in place of the last 6.
        c.Run("a force feedback device whose pool report is longer than five bytes gives the profile no pool", () =>
        {
            var device = Device(stick);
            string hex = Convert.ToHexString(device.ReconstructedDescriptor);
            int at = hex.IndexOf("09A909AA", StringComparison.Ordinal), pad = at < 0 ? -1 : hex.IndexOf("7506", at, StringComparison.Ordinal);
            if (pad < 0) return (false, "the descriptor has no such padding");
            device.ReconstructedDescriptor = Convert.FromHexString(hex[..pad] + "750E" + hex[(pad + 4)..]);
            device.PidPoolAnswer = new byte[] { 0x13, 0x46, 0x05, 0x0F, 0x03, 0x00 };
            var x = FromDevice(device, BusFromIds(Array.Empty<string>(), Array.Empty<string>()));
            int length = x.Inner.GetOrBuildReportMap().Find(HidReportKind.Feature, 0x13)?.FrameBytes ?? 0;
            return (length == 6 && FeatureStubTable.PidPool(x.Inner) == null, $"{length} bytes, {FeatureStubTable.PidPool(x.Inner)}");
        });
        // The control: dualsense-bt's device read as usb, the bus the device
        // path gave at b7b19bf7, names the USB model, whose answers carry no
        // CRC, so the comparison above tells the two apart.
        c.Run("control: dualsense-bt's device read as usb names sony-dualsense and answers 0x05, 0x09 and 0x20 otherwise", () =>
        {
            var p = ctx.AllProfiles.First(x => x.Id == "dualsense-bt");
            var x = FromDevice(Device(p), BusFromIds(Array.Empty<string>(), Array.Empty<string>()));
            var mine = FeatureStubTable.From(p.Inner, Index, serial, _ => null)!;
            var theirs = FeatureStubTable.From(x.Inner, Index, serial, _ => null)!;
            var differ = new byte[] { 0x05, 0x08, 0x09, 0x20, 0x22 }
                .Where(r => Hex(Get(mine, r, 65, out _)) != Hex(Get(theirs, r, 65, out _))).Select(r => $"0x{r:X2}").ToList();
            return (x.Inner.DeviceModelFrom == "sony-dualsense" && string.Join(" ", differ) == "0x05 0x09 0x20",
                    $"{x.Inner.DeviceModelFrom} {string.Join(" ", differ)}");
        });
        c.Run("a saved extracted profile keeps its Bluetooth transport and vendor ID source", () =>
        {
            var p = ctx.AllProfiles.First(x => x.Id == "dualsense-bt");
            var x = FromDevice(Device(p), BusFromIds(
                new[] { @"BTHLEDevice\{00001812-0000-1000-8000-00805f9b34fb}" },
                new[] { @"BTHLEDevice\{00001812-0000-1000-8000-00805f9b34fb}_Dev_VID&01054c_PID&0ce6" }));
            string json = HMDeviceExtractor.ToJson(x);
            return (json.Contains("\"bluetoothTransport\": \"le\"", StringComparison.Ordinal)
                    && json.Contains("\"bluetoothVendorIdSource\": \"bluetooth\"", StringComparison.Ordinal),
                    string.Join(" ", json.Split('\n').Where(l => l.Contains("\"connection\"", StringComparison.Ordinal)
                                                              || l.Contains("\"bluetooth", StringComparison.Ordinal)).Select(l => l.Trim())));
        });
        // Through 2.4.3 every extracted profile reported 1.00.
        foreach (ushort version in new ushort[] { 0x0000, 0x0100, 0x0811 })
            c.Run($"a device of version 0x{version:X4} extracts with that version, and its JSON loads with it", () =>
            {
                var device = Device(ctx.AllProfiles.First(x => x.Id == "dualshock-4-v2-bt"));
                device.VersionNumber = version;
                var x = FromDevice(device, BusFromIds(Array.Empty<string>(), Array.Empty<string>()));
                string json = HMDeviceExtractor.ToJson(x);
                ushort? loaded = Load(JsonNode.Parse(json)!.AsObject()).Profile?.Inner.VersionNumber;
                return (x.Inner.VersionNumber == version && loaded == version, $"{x.Inner.VersionNumber:X4}, loaded {loaded:X4}");
            });
        c.Run("a device whose parent names USB, or no bus, extracts as usb", () =>
        {
            var usb = BusFromIds(new[] { @"USB\Class_03&SubClass_00&Prot_00", @"USB\Class_03" }, Array.Empty<string>());
            var none = BusFromIds(Array.Empty<string>(), new[] { @"root\VID_054C&PID_0CE6", @"root\HIDMaestro" });
            bool Usb(object b) => (string?)Api.Prop(b, "Connection") == "usb" && Api.Prop(b, "BluetoothTransport") == null
                                  && Api.Prop(b, "BluetoothVendorIdSource") == null;
            return (Usb(usb) && Usb(none), $"{usb} {none}");
        });
    }

    /// <summary>What Windows reports for the controller a profile
    /// creates.</summary>
    static HidDeviceEnumerator.RawHidDevice Device(HMProfile p) => new()
    {
        DevicePath = @"\\?\HID#HIDCLASS#check",
        VendorId = p.VendorId,
        ProductId = p.ProductId,
        VersionNumber = p.Inner.HidVersionNumber ?? p.Inner.VersionNumber ?? 0x0100,
        ProductString = p.ProductString,
        ManufacturerString = p.Inner.ManufacturerString,
        TopLevelUsagePage = 0x01,
        TopLevelUsage = 0x05,
        ReconstructedDescriptor = p.Inner.GetDescriptorBytes()!,
        // What the controller answers for its pool, which a profile gives or
        // the library does.
        PidPoolAnswer = FeatureStubTable.PidPool(p.Inner) is { } pool
            ? new byte[] { 0x13, (byte)pool.Ram, (byte)(pool.Ram >> 8), pool.Effects, (byte)((pool.DeviceManaged ? 1 : 0) | (pool.SharedBlocks ? 2 : 0)) }
            : null,
    };

    /// <summary>The profile the extractor reads from the controller a
    /// profile creates, on the bus the plan's IDs for the HID child's
    /// parent give.</summary>
    static HMProfile Extracted(HMProfile p)
    {
        var plan = PresentationPlan.Of(p.Inner);
        return FromDevice(Device(p), BusFromIds(plan.CompatibleIds, plan.HardwareIds));
    }

    // HidDeviceEnumerator.BusFromIds and HMDeviceExtractor.FromDevice are new
    // in v2.0.0, read by reflection so the check runs against an SDK without
    // them and fails the section by name.
    static object BusFromIds(IReadOnlyList<string> compatibleIds, IReadOnlyList<string> hardwareIds) =>
        (typeof(HidDeviceEnumerator).GetMethod("BusFromIds", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)
            ?? throw new MissingMemberException(nameof(HidDeviceEnumerator), "BusFromIds"))
        .Invoke(null, new object[] { compatibleIds, hardwareIds })!;

    static HMProfile FromDevice(HidDeviceEnumerator.RawHidDevice raw, object bus) =>
        (HMProfile)(typeof(HMDeviceExtractor).GetMethod("FromDevice", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)
            ?? throw new MissingMemberException(nameof(HMDeviceExtractor), "FromDevice"))
        .Invoke(null, new[] { raw, bus })!;

    // ── The feature-read notification ────────────────────────────────────

    /// <summary>Before v2.0.0 the usbip backend published a feature-read
    /// notification on every answered GET, and a table had no notify key.
    /// notify defaults to true on usbip, so a user's table from v1.7 to
    /// before v2.0.0 keeps its notifications, and to false on UMDF2, where the
    /// driver notified only the Sony reads the Sony models now name. At
    /// b2797055 a usbip table without notify published none.</summary>
    static void Notify(Checks c)
    {
        // A usbip table from before v2.0.0: plain answers keyed by report ID, no notify.
        JsonObject V1(string id, bool? notify)
        {
            var o = FromRepo(@"sony\dualsense-composite.json", id);
            o.Remove("deviceModelFrom");
            string table = "{\"reports\":[{\"id\":\"0x05\",\"size\":41,\"data\":\"05" + new string('0', 80) + "\""
                + (notify is bool n ? $",\"notify\":{(n ? "true" : "false")}" : "")
                + "},{\"id\":\"0x20\",\"size\":64,\"data\":\"20" + new string('0', 126) + "\"}]}";
            o["featureStubs"] = JsonNode.Parse(table);
            return o;
        }
        var (p, issue) = Load(V1("user-v1-table", null));
        c.Run("a usbip table with no notify keys loads", () => (p != null, issue?.ToString() ?? ""));
        if (p == null) return;
        var t = FeatureStubTable.From(p.Inner, 0, null, _ => null)!;
        c.Run("every GET it answers publishes the feature-read notification, as the releases before v2.0.0 did", () =>
        {
            bool a5 = Get(t, 0x05, 64, out bool n5) != null, a20 = Get(t, 0x20, 64, out bool n20) != null;
            return (a5 && a20 && n5 && n20, $"0x05 answered {a5} notify {n5}, 0x20 answered {a20} notify {n20}");
        });
        var (q, _) = Load(V1("user-v1-off", false));
        c.Run("notify: false on usbip publishes none", () =>
        {
            var u = FeatureStubTable.From(q!.Inner, 0, null, _ => null)!;
            return (Get(u, 0x05, 64, out bool notify) != null && !notify, "");
        });
        c.Run("on UMDF2 an answer without notify publishes none", () =>
        {
            var umdf = FromRepo(@"heusinkveld\ultimate-pedals.json", "user-umdf-answer");
            umdf["descriptor"] = FromRepo(@"sony\dualsense.json", "x")["descriptor"]!.DeepClone();
            umdf["featureStubs"] = JsonNode.Parse("{\"reports\":[{\"id\":\"0x05\",\"size\":41,\"data\":\"" + new string('0', 80) + "\"}]}");
            umdf.Remove("layout");
            var (u, why) = Load(umdf);
            if (u == null) return (false, why?.ToString() ?? "not loaded");
            var ut = FeatureStubTable.From(u.Inner, 0, null, _ => null)!;
            return (Get(ut, 0x05, 64, out bool notify) != null && !notify, "");
        });
        // The same with v1.x's table-level match: the schema and the design
        // note say an absent notify publishes nothing on UMDF2. At 41f4d725
        // a table-level match published on every GET there.
        c.Run("on UMDF2 a table with v1.x's table-level match and no notify publishes none", () =>
        {
            var umdf = FromRepo(@"heusinkveld\ultimate-pedals.json", "user-umdf-legacy");
            umdf["descriptor"] = FromRepo(@"sony\dualsense.json", "x")["descriptor"]!.DeepClone();
            umdf["featureStubs"] = JsonNode.Parse("{\"match\":\"reportId\",\"reports\":[{\"id\":\"0x05\",\"size\":41,\"data\":\"" + new string('0', 80) + "\"}]}");
            umdf.Remove("layout");
            var (u, why) = Load(umdf);
            if (u == null) return (false, why?.ToString() ?? "not loaded");
            var ut = FeatureStubTable.From(u.Inner, 0, null, _ => null)!;
            return (Get(ut, 0x05, 64, out bool notify) != null && !notify, $"notify {notify}");
        });
    }
}
