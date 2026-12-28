// Keyboards and mice without a device (issue #67).
//
//   1. HidDescriptorBuilder: recipes that worked before v1.12.0 build the
//      same bytes (each pinned below is what v1.11.0 built). The force
//      feedback block adds Block Load, PID Pool and PID State, gives the
//      X/Y stick an Input item for each axis, and moves no other axis. A stick
//      after buttons or a Simulation axis now gets its Generic Desktop page.
//      A descriptor saved with the block of 2.4.4 or older gets the three
//      reports and the two Input items with its profile (1b).
//   2. The Mouse, Keyboard, KeyboardNkro, ConsumerControl and VendorButtons
//      starters, and the guards on combining them.
//   3. The packers against bytes worked out by hand from each descriptor:
//      the starters, a Razer DeathAdder V2 and an Apple Magic Keyboard from
//      the catalog, relative movement split across reports, ErrorRollOver,
//      extra buttons in a second collection, and LED decoding. A relative
//      field whose range excludes zero, as the Corsair K70 low profile's
//      does, carries a click and a movement it cannot express as no motion,
//      and a long split lets its frames go once sent.
//   4. Every keyboard and mouse in the catalog parses, packs and reads back,
//      fits the 1024-byte input report lane, and is the only catalog profile that
//      delivers every report. Every profile with a mouse collection packs a
//      click and a movement back in one pass, and a long movement ends.
//
// Exit 0 PASS / 1 FAIL.

using System;
using System.Collections.Generic;
using System.Linq;
using HIDMaestro;
using HIDMaestro.Internal;

internal static class Program
{
    static int s_total, s_failures;

    static void Check(string name, bool ok, string detail = "")
    {
        s_total++;
        if (!ok) s_failures++;
        Console.WriteLine($"  [{(ok ? "PASS" : "FAIL")}] {name}{(detail.Length > 0 ? "  " + detail : "")}");
    }

    static string Hex(byte[] b) => Convert.ToHexString(b);

    static bool Throws<T>(Action a) where T : Exception
    {
        try { a(); return false; }
        catch (T) { return true; }
    }

    // What v1.11.0's HidDescriptorBuilder built for these recipes. The last
    // two were broken then (a stick on the Button and Simulation pages) and
    // are pinned at their corrected bytes.
    static readonly (string Name, Func<HidDescriptorBuilder> Build, string Hex)[] BuilderPins =
    {
        ("gamepad-canonical", () => new HidDescriptorBuilder().Gamepad().AddStick("Left", 16).AddStick("Right", 16)
            .AddTrigger("Left", 8).AddTrigger("Right", 8).AddHat().AddButtons(11),
         "05010905A101A10009300931150027FFFF0000950275108102C0A10009320935150027FFFF0000950275108102C005010933150026FF0095017508810205010934150026FF0095017508810205010939150025073500463B016614007508950181424500650005091901291015002501951075018102C0"),
        ("gamepad-8bit", () => new HidDescriptorBuilder().Gamepad().AddStick("Left", 8).AddStick("Right", 8)
            .AddTrigger("Left").AddTrigger("Right").AddHat(16).AddButtons(14),
         "05010905A101A10009300931150026FF00950275088102C0A10009320935150026FF00950275088102C005010933150026FF0095017508810205010934150026FF00950175088102050109391500250F35004651016614007508950181424500650005091901291015002501951075018102C0"),
        ("joystick-axes", () => new HidDescriptorBuilder().Joystick().AddStick("Left").AddAxis(HMAxis.Throttle, 8)
            .AddAxis(HMAxis.Rudder, 16, -32768, 32767).AddButtons(4),
         "05010904A101A10009300931150027FFFF0000950275108102C0050209BB150026FF00950175088102050209BA16008026FF7F95017510810205091901290815002501950875018102C0"),
        ("padforge-four-sticks", () =>
            {
                var b = new HidDescriptorBuilder().Joystick();
                for (int s = 0; s < 4; s++) b.AddStick(s == 0 ? "Left" : "Right", 16);
                return b.AddAxis(HMAxis.Vx, 16, 0, 65535).AddHat().AddHat().AddButtons(32);
            },
         "05010904A101A10009300931150027FFFF0000950275108102C0A10009320935150027FFFF0000950275108102C0A10009330934150027FFFF0000950275108102C0A10009360937150027FFFF0000950275108102C005010940150026FFFF95017510810205010939150025073500463B016614007508950181424500650005010939150025073500463B016614007508950181424500650005091901292015002501952075018102C0"),
        ("raw-then-stick", () => new HidDescriptorBuilder().Gamepad()
            .AddRaw(new byte[] { 0x05, 0x01, 0x09, 0x36, 0x15, 0x00, 0x26, 0xFF, 0x00, 0x75, 0x08, 0x95, 0x01, 0x81, 0x02 })
            .AddStick("Left").AddButtons(8),
         "05010905A10105010936150026FF00750895018102A10009300931150027FFFF0000950275108102C005091901290815002501950875018102C0"),
        ("buttons-then-stick (fixed)", () => new HidDescriptorBuilder().Gamepad().AddButtons(8).AddStick("Left").AddStick("Right"),
         "05010905A101050919012908150025019508750181020501A10009300931150027FFFF0000950275108102C0A10009320935150027FFFF0000950275108102C0C0"),
        ("simulation-axis-then-stick (fixed)", () => new HidDescriptorBuilder().Joystick().AddAxis(HMAxis.Throttle).AddStick("Left").AddButtons(2),
         "05010904A101050209BB150026FF009501750881020501A10009300931150027FFFF0000950275108102C005091901290815002501950875018102C0"),
    };

    static void Builder(HMContext ctx)
    {
        Console.WriteLine("\n== 1. HidDescriptorBuilder output ==");
        foreach (var (name, build, hex) in BuilderPins)
        {
            string got = Hex(build().Build());
            Check($"{name} builds the pinned bytes", got == hex, got == hex ? "" : got);
        }
        var pf = new HidDescriptorBuilder().Joystick().AddStick("Left", 16).AddStick("Right", 16)
            .AddTrigger("Left", 16).AddTrigger("Right", 16).AddHat().AddButtons(11).AddPidFfbBlock().Build();
        // The feature reports 0x12 and 0x13 and the input report 0x14 stand
        // between a Push and a Pop at the block's end. With them taken out and
        // X and Y put back into one item, the recipe is what v1.11.0 built.
        const string answers = "A4050F0989A1028512092215012529350145297508" + "9501B102098BA102098C098D098E15012503350145037508" + "9501B100C0"
            + "09AC150027FFFF0000350047FFFF000075109501B102C0" + "097FA10285130980" + "75109501B102098326FF0046FF0075089501B10209A909AA25014501"
            + "75019502B10275069501B103C0" + "0992A102851409221501252835014528750895018102" + "099F09A009A409A509A609941500250135004501" + "750195068102750295018103C0B4";
        string pfHex = Hex(pf);
        Check("the block ends with Block Load, PID Pool and PID State between a Push and a Pop",
              pfHex.EndsWith(answers + "C0", StringComparison.Ordinal), pfHex);
        byte[] before = Convert.FromHexString(pfHex.Replace(answers, "").Replace(XyItemEach, XyOneItem));
        string pfHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(before));
        Check("the rest of PadForge's custom recipe with the PID block is v1.11.0's 1,154 bytes",
              before.Length == 1154 && pfHash == "B6EBFF1CCE866CBABAC561B6103378181A7EF5403737EC99FA06985B557D3812",
              $"{before.Length} bytes, SHA-256 {pfHash[..16]}");
        EarlierBlock(ctx, before, pf);

        // The same pad with the block, called at each place in the recipe. An
        // input added after the block goes in front of it, so the place
        // changes no byte. The second recipe has a stick after buttons, which
        // states its usage page again.
        const string open = "05010905A101";
        string block = Hex(HidDescriptorBuilder.MinimumViablePidFfbBlock);
        foreach (var (name, calls) in new (string, Func<HidDescriptorBuilder, HidDescriptorBuilder>[])[]
        {
            ("gamepad-canonical", new Func<HidDescriptorBuilder, HidDescriptorBuilder>[] { b => b.AddStick("Left", 16), b => b.AddStick("Right", 16),
                b => b.AddTrigger("Left", 8), b => b.AddTrigger("Right", 8), b => b.AddHat(), b => b.AddButtons(11) }),
            ("buttons-then-stick (fixed)", new Func<HidDescriptorBuilder, HidDescriptorBuilder>[] { b => b.AddButtons(8), b => b.AddStick("Left"), b => b.AddStick("Right") }),
        })
        {
            string plain = BuilderPins.Single(p => p.Name == name).Hex;
            string want = open + "8501" + plain[open.Length..^2].Replace(XyOneItem, XyItemEach) + block + "C0";
            string without = Slots(Convert.FromHexString(plain), out int size, out _);
            var bytes = new List<string>();
            var slots = new List<string>();
            for (int at = 0; at <= calls.Length; at++)
            {
                var b = new HidDescriptorBuilder().Gamepad();
                for (int i = 0; i <= calls.Length; i++)
                {
                    if (i == at) b.AddPidFfbBlock();
                    if (i < calls.Length) calls[i](b);
                }
                byte[] built = b.Build();
                if (Hex(built) != want) bytes.Add($"with {at} controls before it: {Hex(built)}");
                string with = Slots(built, out int sizeWith, out byte id);
                if (with != without || sizeWith != size + 1 || id != 1) slots.Add($"with {at} controls before it: report 0x{id:X2} of {sizeWith} bytes, {with}, without it {size} bytes, {without}");
            }
            Check($"{name} with the block, called at any of {calls.Length + 1} places, differs in the X/Y stick, the report ID and the block alone", bytes.Count == 0, string.Join(" | ", bytes));
            Check($"{name}: sticks, triggers, hat and buttons are the same with the block, behind report ID 1", slots.Count == 0, string.Join(" | ", slots));
        }

        string one = Hex(new HidDescriptorBuilder().Gamepad().AddStick("Left").AddPidFfbBlock().AddButtons(8).Build());
        string two = Hex(new HidDescriptorBuilder().Gamepad().AddStick("Left").AddPidFfbBlock().AddButtons(8).AddPidFfbBlock().Build());
        Check("a second AddPidFfbBlock changes nothing", two == one, two);
        Check("AddPidFfbBlock on an empty builder throws InvalidOperationException",
              Throws<InvalidOperationException>(() => new HidDescriptorBuilder().AddPidFfbBlock()));

        // Raw bytes after the block stand behind it. While they leave its
        // collection open and its last report ID in effect, the next input
        // still goes in front of the block, on the page in effect there. Once
        // they end the collection or begin a report of their own, inputs go to
        // the end, as they did through 2.4.4.
        const string buttons = "05091901290815002501950875018102";
        string After(string raw) => Hex(new HidDescriptorBuilder().Gamepad().AddPidFfbBlock().AddRaw(Convert.FromHexString(raw)).AddStick("Left").AddButtons(8).Build());
        foreach (var (what, raw) in new[]
        {
            ("a feature item", "0600FF0901150026FF0075089504B102"),
            ("a collection of their own", "0600FF0901A102150026FF0075089504B102C0"),
        })
        {
            string got = After(raw);
            Check($"raw bytes after the block with {what} go in front of it with the later inputs", got == open + "8501" + raw + "0501" + XyItemEach + buttons + block + "C0", got);
        }
        const string pushedReport = "A40600FF851E0901150026FF00750895049102B4";
        string beside = After(pushedReport);
        Check("raw bytes after the block with a report of their own between a Push and a Pop follow it, and later inputs go in front of it",
              beside == open + "8501" + XyItemEach + buttons + block + pushedReport + "C0", beside);

        // Raw bytes that begin no report of their own are controls like the
        // builder's: the block's place among the calls changes nothing.
        foreach (var (what, calls) in new (string, Func<HidDescriptorBuilder, HidDescriptorBuilder>[])[]
        {
            ("a slider", new Func<HidDescriptorBuilder, HidDescriptorBuilder>[] { b => b.AddStick("Left"), b => b.AddButtons(8), b => b.AddRaw(Convert.FromHexString("05010937150026FF00750895018102")) }),
            ("a slider that counts on the hat's items", new Func<HidDescriptorBuilder, HidDescriptorBuilder>[] { b => b.AddStick("Left"), b => b.AddHat(8), b => b.AddRaw(Convert.FromHexString("09388102")) }),
            ("a collection around a stick", new Func<HidDescriptorBuilder, HidDescriptorBuilder>[] { b => b.AddRaw(Convert.FromHexString("0901A102")), b => b.AddStick("Left"), b => b.AddRaw(new byte[] { 0xC0 }), b => b.AddButtons(8) }),
            ("a page that a Push and a Pop keep", new Func<HidDescriptorBuilder, HidDescriptorBuilder>[] { b => b.AddStick("Left"), b => b.AddRaw(Convert.FromHexString("A40600FF")), b => b.AddRaw(Convert.FromHexString("0901150026FF00750895018102")), b => b.AddRaw(new byte[] { 0xB4 }), b => b.AddStick("Right") }),
            ("a second application collection", new Func<HidDescriptorBuilder, HidDescriptorBuilder>[] { b => b.AddStick("Left") }),
        })
        {
            byte[] With(int at, HidDescriptorBuilder b)
            {
                for (int i = 0; i <= calls.Length; i++)
                {
                    if (i == at) b.AddPidFfbBlock();
                    if (i < calls.Length) calls[i](b);
                }
                return b.Build();
            }
            HidDescriptorBuilder Pad() => what.StartsWith("a second")
                ? new HidDescriptorBuilder().Gamepad().AddButtons(8).AddRaw(Convert.FromHexString("C005010904A101"))
                : new HidDescriptorBuilder().Joystick();
            string last = Hex(With(calls.Length, Pad()));
            for (int at = 0; at < calls.Length; at++)
            {
                string got = Hex(With(at, Pad()));
                Check($"raw bytes with {what}: the block after {at} of {calls.Length} calls is the block after all", got == last, got);
            }
        }
        string both = Hex(new HidDescriptorBuilder().Gamepad().AddStick("Left").AddRaw(Convert.FromHexString("C005010904A101")).AddPidFfbBlock().AddButtons(8).Build());
        Check("a second application collection that raw bytes begin has a report ID of its own",
              both == open + "8501" + XyItemEach + "C005010904A1018502" + buttons + block + "C0", both);

        string behindEmpty = Hex(new HidDescriptorBuilder().Joystick().AddRaw(Convert.FromHexString("C005010904A101")).AddButtons(8).AddPidFfbBlock().Build());
        Check("an empty collection in front of it has one too",
              behindEmpty == "05010904A1018501C005010904A1018502" + buttons + block + "C0", behindEmpty);

        // The pad's input report is its own, not the block's PID State, which
        // stands first when the pad has only a report behind the block.
        var vendorOnly = HidReportBuilder.Parse(new HidDescriptorBuilder().Gamepad().AddPidFfbBlock().AddRaw(Convert.FromHexString("0600FF85050901150026FF00750895048102")).Build());
        Check("a pad with a vendor report alone has that report as its input", vendorOnly.InputReportId == 5 && vendorOnly.InputReportBitSize == 32, $"0x{vendorOnly.InputReportId:X2}, {vendorOnly.InputReportBitSize} bits");
        foreach (var (what, raw) in new[]
        {
            ("a report of their own", "0600FF851E0901150026FF00750895048102"),
            ("a report of their own in a collection", "0600FF851E0901A102150026FF00750895048102C0"),
            ("two, the first between a Push and a Pop", "A4850AB40600FF851E0901150026FF00750895048102"),
        })
        {
            string got = After(raw);
            Check($"raw bytes after the block with {what} have the later inputs in their report", got == open + "8501" + block + raw + "0501" + XyItemEach + buttons + "C0", got);
        }
        byte[] next = Convert.FromHexString("C005010904A1018502");
        string mixed = Hex(new HidDescriptorBuilder().Gamepad().AddStick("Left").AddPidFfbBlock().AddRaw(next).AddButtons(8).Build());
        Check("raw bytes that end the block's collection and begin another send later inputs to the end",
              mixed == open + "8501" + XyItemEach + block + Hex(next) + buttons + "C0", mixed);

        // An Input item in raw bytes that states no count has the stick's, two.
        byte[] inherits = Convert.FromHexString("093209358102");
        string Behind(bool with)
        {
            var b = new HidDescriptorBuilder().Gamepad().AddStick("Left").AddRaw(inherits);
            if (with) b.AddPidFfbBlock();
            return Slots(b.AddButtons(8).Build(), out _, out _);
        }
        Check("raw bytes that count on the stick's Report Count find it with the block too", Behind(true) == Behind(false), $"{Behind(true)}, without the block {Behind(false)}");

        // The report ID the pad's first report gets.
        const string raw4 = "0901150026FF00750895048102", vendorPad = "0600FF0901A1018505" + raw4 + "C0";
        foreach (var (what, build, want) in new (string, Func<HidDescriptorBuilder>, string)[]
        {
            ("raw bytes begin a report behind the stick", () => new HidDescriptorBuilder().Gamepad().AddStick("Left").AddRaw(Convert.FromHexString("0600FF8502" + raw4)), open + "8501" + XyItemEach + "0600FF8502" + raw4),
            ("that report has ID 1", () => new HidDescriptorBuilder().Gamepad().AddStick("Left").AddRaw(Convert.FromHexString("0600FF8501" + raw4)), open + "8502" + XyItemEach + "0600FF8501" + raw4),
            ("another collection in front has a report ID", () => new HidDescriptorBuilder().AddRaw(Convert.FromHexString(vendorPad)).Gamepad().AddStick("Left"), vendorPad + open + "8501" + XyItemEach),
            ("raw bytes give the stick an ID", () => new HidDescriptorBuilder().Gamepad().AddRaw(new byte[] { 0x85, 0x05 }).AddStick("Left"), open + "8505" + XyItemEach),
            ("raw bytes do so in front of the collection", () => new HidDescriptorBuilder().AddRaw(new byte[] { 0x85, 0x05 }).Gamepad().AddStick("Left"), "8505" + open + XyItemEach),
        })
        {
            string got = Hex(build().AddPidFfbBlock().Build());
            Check($"the first report's ID when {what}", got == want + block + "C0", got[..^(block.Length + 2)]);
        }

        // A program that numbers the effects in reports of its own, as it had
        // to through 2.4.4, or uses the IDs for something else.
        string bare = block.Replace(answers, "");
        foreach (var (what, raw) in new[]
        {
            ("Block Load and PID Pool under other IDs", "050F0989A102852209221501252975089501B102C0" + "097FA102852309801500" + "27FFFF000075109501B102C0"),
            ("a feature report 0x12 of another kind", "0600FF85120901150026FF0075089504B102"),
        })
            foreach (bool inFront in new[] { false, true })
            {
                var b = new HidDescriptorBuilder().Gamepad().AddRaw(new byte[] { 0x85, 0x01 }).AddStick("Left");
                if (inFront) b.AddRaw(Convert.FromHexString(raw)).AddPidFfbBlock();
                else b.AddPidFfbBlock().AddRaw(Convert.FromHexString(raw));
                string got = Hex(b.Build());
                Check($"a program's own {what} {(inFront ? "in front of" : "behind")} the block stand alone",
                      got == open + "8501" + XyItemEach + (inFront ? raw + bare : bare + raw) + "C0", got);
            }
    }

    /// <summary>A descriptor that a program saved while the block had no
    /// Block Load, PID Pool or PID State (2.4.4 and older) gets them with its
    /// profile.</summary>
    static void EarlierBlock(HMContext ctx, byte[] before, byte[] now)
    {
        Console.WriteLine("\n== 1b. A force feedback block of an earlier release ==");
        static HMProfile Of(byte[] d) => new HMProfileBuilder().Id("earlier-block").Name("Earlier block").Vid(0xBEEF).Pid(0xF0B1).Descriptor(d).Build();
        // The reports as a host sees them: each field's place, size, range
        // and usages. X and Y may share an Input item or have one each, so a
        // field of several values is listed value by value.
        static string Reports(byte[] d)
        {
            var lines = new List<string>();
            foreach (var r in HidReportMap.Parse(d).Reports)
                foreach (var f in r.Fields)
                    for (int i = 0; i < f.Count; i++)
                        lines.Add($"{f.Kind} 0x{f.ReportId:X2} {f.BitOffset + i * f.BitSize}+{f.BitSize} [{f.LogicalMin},{f.LogicalMax}] c{f.Constant} v{f.Variable} "
                            + (f.Variable ? $"{f.UsageAt(i):X8}" : string.Join(",", f.Usages.Select(u => $"{u.Min:X8}-{u.Max:X8}"))));
            lines.Sort(StringComparer.Ordinal);
            return string.Join("\n", lines);
        }
        static string Differs(string a, string b)
        {
            var x = a.Split('\n'); var y = b.Split('\n');
            return "missing: " + string.Join(" | ", y.Except(x).Take(3)) + "; extra: " + string.Join(" | ", x.Except(y).Take(3));
        }

        var profile = Of(before);
        byte[] got = profile.GetDescriptorBytes()!;
        string a = Reports(got), b = Reports(now);
        Check("a saved descriptor with the block of 2.4.4 has every report of today's when its profile is built", a == b, Differs(a, b));
        Check("X stands before Y in it, an Input item each", XAndYItems(got) == "30 | 31", XAndYItems(got));
        Check("the profile's descriptor text is what its device gets", profile.DescriptorHex == Convert.ToHexString(got));
        var ids = PidReportIdExtractor.Extract(got);
        Check("it declares Block Load and PID Pool, for 40 effects", ids.DeclaresBlockLoad && ids.DeclaresPool && ids.EffectNumbers == 40, ids.ToString());
        Check("today's descriptor stays byte for byte", Of(now).GetDescriptorBytes()!.AsSpan().SequenceEqual(now));
        Check("and so does the completed one", Of(got).GetDescriptorBytes()!.AsSpan().SequenceEqual(got));

        // A copy that is given the same saved bytes keeps the keys that go
        // with them, as any copy given its own descriptor does.
        var copy = new HMProfileBuilder().FromProfile(new HMProfileBuilder().FromProfile(profile).Id("with-map").ButtonMap(new[] { 1, 0, 2 }).Build())
            .Id("same-bytes").DescriptorHex(Convert.ToHexString(before)).Build();
        Check("the saved bytes set again on a copy drop none of its keys", copy.Inner.ButtonMap is { Length: 3 });

        // Whatever a program put behind the block, in the same collection.
        byte[] vendor = Convert.FromHexString("0600FF851E0901150026FF006614005500750895048102");
        byte[] tail = Of(before[..^1].Concat(vendor).Append((byte)0xC0).ToArray()).GetDescriptorBytes()!;
        string want = Reports(now[..^1].Concat(vendor).Append((byte)0xC0).ToArray());
        Check("with a report of the program's own behind the block, that one stays and the three follow it", Reports(tail) == want, Differs(Reports(tail), want));
        Check("a Unit that is in effect there is set back for the three", Hex(tail).Contains("A46500050F0989"), Hex(tail[^260..]));

        // A mouse of the program's own in a collection in front of the pad.
        byte[] mouse = new HidDescriptorBuilder().Mouse(reportId: 2).Build();
        byte[] beside = Of(mouse.Concat(before).ToArray()).GetDescriptorBytes()!;
        Check("a mouse in front of the pad keeps its X and Y in one Input item, and the pad gets one for each",
              beside.AsSpan().StartsWith(mouse) && XAndYItems(beside) == "30 31 | 30 | 31", XAndYItems(beside));

        // Blocks that are not ours: another report ID, a report of another
        // length, and one of the three IDs in use.
        byte[] otherId = Convert.FromHexString(Hex(before).Replace("851A", "853A"));
        byte[] taken = before[..^1].Concat(Convert.FromHexString("0600FF85130901150026FF0075089504B102")).Append((byte)0xC0).ToArray();
        Check("a block with another report ID stays as it is", !otherId.AsSpan().SequenceEqual(before) && Of(otherId).GetDescriptorBytes()!.AsSpan().SequenceEqual(otherId));
        Check("a block beside a feature report 0x13 of the program's own stays as it is", Of(taken).GetDescriptorBytes()!.AsSpan().SequenceEqual(taken));
        byte[] numbers = before[..^1].Concat(Convert.FromHexString("050F0989A102852209221501252975089501B102C0")).Append((byte)0xC0).ToArray();
        Check("and so does one beside a Block Load of the program's own under another ID", Of(numbers).GetDescriptorBytes()!.AsSpan().SequenceEqual(numbers));
        // The SideWinder Force Feedback 2 has the block's report IDs in the
        // catalog, and reports of its own lengths.
        byte[] stick = ctx.GetProfile("sidewinder-force-feedback-2")!.GetDescriptorBytes()!;
        byte[] cut = Convert.FromHexString(Hex(stick).Replace("8512", "8532").Replace("8513", "8533"));
        Check("a real stick's own force feedback reports stay as they are", !cut.AsSpan().SequenceEqual(stick) && Of(cut).GetDescriptorBytes()!.AsSpan().SequenceEqual(cut));
    }

    /// <summary>The Input items that hold X or Y, each as its usages.</summary>
    static string XAndYItems(byte[] d) => string.Join(" | ", HidReportMap.Parse(d).Reports.Where(r => r.Kind == HidReportKind.Input)
        .SelectMany(r => r.Fields).Where(f => f.Usages.Any(u => u.Min is 0x00010030 or 0x00010031))
        .Select(f => string.Join(" ", f.Usages.Select(u => $"{u.Min & 0xFFFF:X2}"))));

    // One 16-bit stick on X and Y: both axes in one Input item, and an item
    // each.
    const string XyOneItem = "A10009300931150027FFFF0000950275108102C0", XyItemEach = "A100150027FFFF00009501751009308102093181029502C0";

    /// <summary>Which axis the library takes for which part of a pad, and
    /// where in the report it is.</summary>
    static string Slots(byte[] descriptor, out int size, out byte id)
    {
        var b = HidReportBuilder.Parse(descriptor);
        size = b.InputReportByteSize;
        id = b.InputReportId;
        static string At(HidReportBuilder.InputField? f) => f == null ? "none" : $"{f.UsagePage:X2}:{f.Usage:X2}@{f.BitOffset}+{f.BitSize}[{f.LogicalMin},{f.LogicalMax}]";
        return $"left {At(b.LeftStickX)} {At(b.LeftStickY)} right {At(b.RightStickX)} {At(b.RightStickY)}"
            + $" triggers {At(b.LeftTrigger)} {At(b.RightTrigger)} hat {At(b.HatSwitch)} buttons {string.Join(' ', b.Buttons.Select(At))}";
    }

    static void Starters()
    {
        Console.WriteLine("\n== 2. Keyboard and mouse starters ==");
        var mouse = HidReportMap.Parse(new HidDescriptorBuilder().Mouse().Build());
        var mc = mouse.Collections.Single();
        Check("Mouse() is one Generic Desktop / Mouse collection", mc.UsagePage == 1 && mc.Usage == 2);
        var mr = mouse.Find(HidReportKind.Input, 0)!;
        Check("its report is 7 bytes: buttons, X, Y, wheel, pan", mr.FrameBytes == 7, $"{mr.FrameBytes}");
        var x = mr.Fields.First(f => f.Usages.Any(u => u.Min == 0x00010030));
        Check("X and Y are relative 16-bit, -32767 to 32767", x.Relative && x.BitSize == 16 && x.LogicalMin == -32767 && x.LogicalMax == 32767);
        var abs = HidReportMap.Parse(new HidDescriptorBuilder().Mouse(absolute: true, wheel: false, pan: false).Build());
        var ax = abs.Find(HidReportKind.Input, 0)!.Fields.First(f => f.Usages.Any(u => u.Min == 0x00010030));
        Check("the absolute form runs 0 to 32767", !ax.Relative && ax.LogicalMin == 0 && ax.LogicalMax == 32767);

        var kb = HidReportMap.Parse(new HidDescriptorBuilder().Keyboard().Build());
        Check("Keyboard() input is the 8-byte boot report", kb.Find(HidReportKind.Input, 0)!.FrameBytes == 8);
        Check("and its LED output report is one byte", kb.Find(HidReportKind.Output, 0)?.FrameBytes == 1);
        var nkro = HidReportMap.Parse(new HidDescriptorBuilder().KeyboardNkro().Build());
        Check("KeyboardNkro() input is 29 bytes", nkro.Find(HidReportKind.Input, 0)!.FrameBytes == 29);

        var multi = new HidDescriptorBuilder().Mouse(reportId: 1).VendorButtons(3, 2).ConsumerControl(1, 3);
        var mm = HidReportMap.Parse(multi.Build());
        Check("a mouse, vendor buttons and consumer controls make three collections",
              mm.Collections.Count == 3 && mm.Collections[1].UsagePage == 0xFF00 && mm.Collections[2].UsagePage == 0x0C);
        Check("InputReportByteSize is the first collection's data", multi.InputReportByteSize == 7, $"{multi.InputReportByteSize}");

        Check("two collections without report IDs are refused",
              Throws<InvalidOperationException>(() => new HidDescriptorBuilder().Mouse().Keyboard()));
        Check("a repeated report ID is refused",
              Throws<ArgumentException>(() => new HidDescriptorBuilder().Mouse(reportId: 1).Keyboard(reportId: 1)));
        Check("a starter inside an open Gamepad collection is refused",
              Throws<InvalidOperationException>(() => new HidDescriptorBuilder().Gamepad().Mouse()));
        Check("a Gamepad collection after a starter is refused",
              Throws<InvalidOperationException>(() => new HidDescriptorBuilder().Mouse().Gamepad()));
        Check("vendor buttons need a report ID",
              Throws<ArgumentException>(() => new HidDescriptorBuilder().VendorButtons(3, 0)));

        // Usage pages as hid-core.c (hid_add_usage, then
        // hid_concatenate_last_usage_page) and hid-tools assign them.
        static uint[] UsagesOf(byte[] d) => HidReportMap.Parse(d).Find(HidReportKind.Input, 0)!.Fields[0]
            .Usages.SelectMany(r => Enumerable.Range(0, r.Count).Select(k => r.Min + (uint)k)).ToArray();
        byte[] Wrap(params byte[] items) =>
            new byte[] { 0x05, 0x01, 0x09, 0x02, 0xA1, 0x01 }
            .Concat(items)
            .Concat(new byte[] { 0x15, 0x00, 0x25, 0x01, 0x75, 0x01, 0x95, 0x02, 0x81, 0x02, 0xC0 }).ToArray();
        var mixed = UsagesOf(Wrap(0x09, 0x30, 0x05, 0x09, 0x09, 0x01));
        Check("a usage declared under an earlier page keeps it (01:30, then 09:01)",
              mixed.SequenceEqual(new uint[] { 0x00010030, 0x00090001 }), string.Join(",", mixed.Select(u => u.ToString("X8"))));
        var late = UsagesOf(Wrap(0x05, 0x09, 0x09, 0x30, 0x09, 0x31, 0x05, 0x01));
        Check("a page declared after its usages completes them (01:30, 01:31)",
              late.SequenceEqual(new uint[] { 0x00010030, 0x00010031 }), string.Join(",", late.Select(u => u.ToString("X8"))));
        var range = UsagesOf(Wrap(0x05, 0x09, 0x19, 0x01, 0x29, 0x02));
        Check("a Usage Minimum / Maximum pair takes the page in force (09:01, 09:02)",
              range.SequenceEqual(new uint[] { 0x00090001, 0x00090002 }), string.Join(",", range.Select(u => u.ToString("X8"))));
        var alt = UsagesOf(Wrap(0xA9, 0x01, 0x09, 0x30, 0xA9, 0x00, 0xA9, 0x01, 0x09, 0x31, 0xA9, 0x00));
        Check("of two alternative usage sets only the first counts (01:30)",
              alt.SequenceEqual(new uint[] { 0x00010030 }), string.Join(",", alt.Select(u => u.ToString("X8"))));
    }

    static KeyboardMousePacker Packer(byte[] d) => new KeyboardMousePacker(d);

    static List<byte[]> Mouse(KeyboardMousePacker p, HMMouseState s)
    {
        uint extra = 0; bool sent = false;
        return Copy(p.PackMouse(in s, ref extra, ref sent, new KeyboardMouseBuffers()));
    }

    // The packer hands back its buffers, which its next call on the same
    // set reuses, so a check that keeps frames copies them.
    static List<byte[]> Copy(List<byte[]> frames) => frames.Select(f => f.ToArray()).ToList();

    static byte[] Kb(KeyboardMousePacker p, HMKeyModifiers m, ReadOnlySpan<HMKey> keys) =>
        p.PackKeyboard(m, keys, new KeyboardMouseBuffers()).ToArray();

    static byte[] Cc(KeyboardMousePacker p, ReadOnlySpan<ushort> usages) =>
        p.PackConsumer(usages, new KeyboardMouseBuffers()).ToArray();

    static void Packers(HMContext ctx)
    {
        Console.WriteLine("\n== 3. Packing ==");
        var kb = Packer(new HidDescriptorBuilder().Keyboard().Build());
        Check("Shift+A+B is 02 00 04 05 00 00 00 00",
              Hex(Kb(kb, HMKeyModifiers.LeftShift, new[] { HMKey.A, HMKey.B })) == "0200040500000000");
        Check("a modifier passed as a key lands on its bit",
              Hex(Kb(kb, HMKeyModifiers.None, new[] { HMKey.LeftShift })) == "0200000000000000");
        Check("seven keys roll over: ErrorRollOver in all six slots",
              Hex(Kb(kb, HMKeyModifiers.None, new[] { HMKey.A, HMKey.B, HMKey.C, HMKey.D, HMKey.E, HMKey.F, HMKey.G })) == "0000010101010101");
        // An array whose usages start at A (0x04) with Logical Minimum 0: 0
        // selects A, so an empty slot must hold a value past the range.
        var fromA = Packer(new byte[]
        {
            0x05, 0x01, 0x09, 0x06, 0xA1, 0x01,
            0x05, 0x07, 0x19, 0x04, 0x29, 0x65, 0x15, 0x00, 0x25, 0x61, 0x75, 0x08, 0x95, 0x02, 0x81, 0x00,
            0xC0,
        });
        Check("an array starting at A leaves empty slots past its range (A, then 0x62)",
              Hex(Kb(fromA, HMKeyModifiers.None, new[] { HMKey.A })) == "0062"
              && Hex(Kb(fromA, HMKeyModifiers.None, ReadOnlySpan<HMKey>.Empty)) == "6262");

        // A keyboard without report IDs receives the LED byte alone, and both
        // backends carry a report's first byte in the packet's report ID
        // (HMOutputPacket.ReportId), so the LED byte arrives there.
        Check("Num Lock and Caps Lock decode from the LED byte, carried as the packet's report ID",
              kb.DecodeLeds(0x03, ReadOnlySpan<byte>.Empty) == (HMKeyboardLeds.NumLock | HMKeyboardLeds.CapsLock));
        var kb2 = Packer(new HidDescriptorBuilder().Keyboard(reportId: 2).Build());
        Check("with Report ID 2 the LED byte follows the ID",
              kb2.DecodeLeds(2, new byte[] { 0x03 }) == (HMKeyboardLeds.NumLock | HMKeyboardLeds.CapsLock));
        Check("a report ID the LED report does not use decodes to nothing", kb2.DecodeLeds(5, new byte[] { 0x03 }) == null);

        var nkro = Packer(new HidDescriptorBuilder().KeyboardNkro().Build());
        var n = Kb(nkro, HMKeyModifiers.LeftControl, new[] { HMKey.A, HMKey.Z });
        Check("NKRO: Ctrl, then A as bit 12 and Z as bit 37",
              n.Length == 29 && n[0] == 0x01 && n[1] == 0x10 && n[4] == 0x20 && n.Where((b, i) => i is not (0 or 1 or 4)).All(b => b == 0),
              Hex(n));

        var m = Packer(new HidDescriptorBuilder().Mouse().Build());
        var f = Mouse(m, new HMMouseState { Buttons = HMMouseButtons.Left | HMMouseButtons.Forward, X = 10, Y = -5, Wheel = 1, Pan = -1 });
        Check("left+forward, +10, -5, wheel up, pan left is 11 0A00 FBFF 01 FF",
              f.Count == 1 && Hex(f[0]) == "110A00FBFF01FF", string.Join(",", f.Select(Hex)));
        var big = Mouse(m, new HMMouseState { X = 70000 });
        Check("+70000 counts go as 32767, 32767 and 4466",
              big.Count == 3 && Hex(big[0]) == "00FF7F00000000" && Hex(big[1]) == "00FF7F00000000" && Hex(big[2]) == "00721100000000",
              string.Join(",", big.Select(Hex)));
        var neg = Mouse(m, new HMMouseState { Y = -70000, Buttons = HMMouseButtons.Right });
        Check("-70000 counts go as -32767, -32767 and -4466, the button held in each",
              neg.Count == 3 && neg.All(fr => fr[0] == 0x02)
              && BitConverter.ToInt16(neg[0], 3) == -32767 && BitConverter.ToInt16(neg[2], 3) == -4466);

        var nw = Packer(new HidDescriptorBuilder().Mouse(wheel: false, pan: false).Build());
        Check("a wheel or pan value on a mouse without them sends one report and stops",
              Mouse(nw, new HMMouseState { X = 1, Wheel = 5, Pan = -3 }).Count == 1);

        var am = Packer(new HidDescriptorBuilder().Mouse(absolute: true, wheel: false, pan: false).Build());
        Check("an absolute position past the range clamps to 32767",
              BitConverter.ToInt16(Mouse(am, new HMMouseState { X = 40000, Y = 1000 })[0], 1) == 32767);
        Check("and is never split", Mouse(am, new HMMouseState { X = 1_000_000 }).Count == 1);

        var mv = new HidDescriptorBuilder().Mouse(reportId: 1).VendorButtons(3, 2).Build();
        var pv = Packer(mv);
        uint extra = 0; bool sent = false;
        var pvb = new KeyboardMouseBuffers();
        var s1 = new HMMouseState { Buttons = HMMouseButtons.Left | HMMouseButtons.Button6 | HMMouseButtons.Button8 };
        var fr1 = Copy(pv.PackMouse(in s1, ref extra, ref sent, pvb));
        Check("buttons 6 and 8 go to the vendor collection as its buttons 1 and 3",
              fr1.Count == 2 && Hex(fr1[0]) == "0101000000000000" && Hex(fr1[1]) == "0205", string.Join(",", fr1.Select(Hex)));
        var fr2 = Copy(pv.PackMouse(in s1, ref extra, ref sent, pvb));
        Check("an unchanged extra-button state sends no second report", fr2.Count == 1);
        var s3 = new HMMouseState { Buttons = HMMouseButtons.Left };
        var fr3 = Copy(pv.PackMouse(in s3, ref extra, ref sent, pvb));
        Check("releasing them sends it once more, cleared", fr3.Count == 2 && Hex(fr3[1]) == "0200");
        Check("the packer counts 5 + 3 buttons", pv.ButtonCount == 8);

        // One controller packs every frame into the same buffers. Each frame
        // starts clear, and a split movement followed by a short one sends
        // only the short one's report.
        var shared = new KeyboardMouseBuffers();
        string r1 = Hex(kb.PackKeyboard(HMKeyModifiers.LeftShift, new[] { HMKey.A, HMKey.B }, shared));
        string r2 = Hex(kb.PackKeyboard(HMKeyModifiers.None, ReadOnlySpan<HMKey>.Empty, shared));
        string r3 = Hex(kb.PackKeyboard(HMKeyModifiers.None, new[] { HMKey.C }, shared));
        Check("one buffer set packs Shift+A+B, nothing, then C, each from clear",
              r1 == "0200040500000000" && r2 == "0000000000000000" && r3 == "0000060000000000", $"{r1} {r2} {r3}");
        uint e2 = 0; bool s2 = false;
        var long1 = Copy(m.PackMouse(new HMMouseState { X = 70000 }, ref e2, ref s2, shared));
        var short1 = Copy(m.PackMouse(new HMMouseState { X = 1 }, ref e2, ref s2, shared));
        Check("on the same buffers +70000 still goes as three reports, and +1 after it as one",
              long1.Count == 3 && short1.Count == 1 && Hex(short1[0]) == "00010000000000",
              $"{long1.Count}: {string.Join(",", short1.Select(Hex))}");

        var cc = Packer(new HidDescriptorBuilder().ConsumerControl().Build());
        Check("Volume Increment is E9 00", Hex(Cc(cc, new ushort[] { 0x00E9 })) == "E900");
        Check("no usage is 00 00", Hex(Cc(cc, Array.Empty<ushort>())) == "0000");

        // Two catalog devices, worked out from their own descriptors.
        var da = ctx.GetProfile("razer-deathadder-v2")!;
        var dap = da.Inner.GetOrBuildKeyboardMousePacker();
        var daf = Mouse(dap, new HMMouseState { Buttons = HMMouseButtons.Left, X = 300, Y = -2, Wheel = -1 });
        Check("DeathAdder V2: buttons, two vendor bytes, wheel, then 16-bit X and Y",
              daf.Count == 1 && Hex(daf[0]) == "010000FF2C01FEFF", string.Join(",", daf.Select(Hex)));

        // The Xiaomi receiver puts buttons, wheel and pan in report 1 and the
        // 12-bit X and Y in report 2 (Linux selftest test_mouse.py).
        var xm = ctx.GetProfile("xiaomi-mi-wireless-mouse")!.Inner.GetOrBuildKeyboardMousePacker();
        var xf = Mouse(xm, new HMMouseState { Buttons = HMMouseButtons.Left, X = 5, Y = -5, Wheel = 1 });
        Check("Xiaomi: report 1 carries the button and wheel, report 2 X = 5 and Y = -5 in 12 bits",
              xf.Count == 2 && Hex(xf[0]) == "01010100" && Hex(xf[1]) == "0205B0FF", string.Join(",", xf.Select(Hex)));

        var mk = ctx.GetProfile("apple-magic-keyboard-touch-id-numeric")!;
        var mkp = mk.Inner.GetOrBuildKeyboardMousePacker();
        string mkf = Hex(Kb(mkp, HMKeyModifiers.LeftGui, new[] { HMKey.Space }));
        Check("Magic Keyboard: Cmd+Space is report 1: modifiers, reserved, six keys, the extras byte",
              mkf == "0108002C000000000000", mkf);
        Check("its consumer report 0x52 carries Play/Pause on bit 0 and Next Track on bit 3",
              Hex(Cc(mkp, new ushort[] { 0x00CD })) == "5201" && Hex(Cc(mkp, new ushort[] { 0x00B5 })) == "5208");
        Check("its LED report is report 1", mkp.DecodeLeds(1, new byte[] { 0x02 }) == HMKeyboardLeds.CapsLock);

        // corsair-k70-rgb-mk2-low-profile's report 5: the ID, 32 buttons,
        // relative X and Y of 16 bits declared 1 to 32767 as the keyboard
        // declares them, and an 8-bit wheel of -127 to 127. A click moves
        // nothing and a movement left or up has no value in that range:
        // each is one report with X and Y at 0, no motion. Until v2.0.0
        // each split forever.
        var k70 = ctx.GetProfile("corsair-k70-rgb-mk2-low-profile")!.Inner.GetOrBuildKeyboardMousePacker();
        var click = Bounded(() => Mouse(k70, new HMMouseState { Buttons = HMMouseButtons.Left }));
        Check("K70 low profile: a click is one report, X and Y at 0",
              click is { Count: 1 } && Hex(click[0]) == "05010000000000000000", Show(click));
        var back = Bounded(() => Mouse(k70, new HMMouseState { X = -5, Y = -5, Wheel = -1 }));
        Check("a movement left and up, which X and Y cannot carry, is one report with no motion, the wheel still -1",
              back is { Count: 1 } && Hex(back[0]) == "050000000000000000FF", Show(back));
        var far = Bounded(() => Mouse(k70, new HMMouseState { X = 40000 }));
        Check("+40000 goes as 32767 and 7233",
              far is { Count: 2 } && Hex(far[0]) == "0500000000FF7F000000" && Hex(far[1]) == "0500000000411C000000", Show(far));
        Check("+5 and +5 is one report, as before", Hex(Mouse(k70, new HMMouseState { X = 5, Y = 5 })[0]) == "05000000000500050000");

        // A field whose range starts above one, worked by hand: 10 to 100.
        // +5 cannot be carried exactly. The report carries 10 and owes
        // nothing back, so the split ends.
        var narrow = Packer(new byte[]
        {
            0x05, 0x01, 0x09, 0x02, 0xA1, 0x01, 0x09, 0x01, 0xA1, 0x00,
            0x05, 0x09, 0x19, 0x01, 0x29, 0x08, 0x15, 0x00, 0x25, 0x01, 0x95, 0x08, 0x75, 0x01, 0x81, 0x02,
            0x05, 0x01, 0x09, 0x30, 0x15, 0x0A, 0x25, 0x64, 0x75, 0x08, 0x95, 0x01, 0x81, 0x06,
            0xC0, 0xC0,
        });
        var over = Bounded(() => Mouse(narrow, new HMMouseState { X = 5 }));
        Check("on a 10-to-100 field +5 is one report carrying 10", over is { Count: 1 } && Hex(over[0]) == "000A", Show(over));

        // A long split leaves its frames once a submit has sent them.
        var trim = new KeyboardMouseBuffers();
        uint te = 0; bool ts = false;
        int parts = m.PackMouse(new HMMouseState { X = 1_000_000 }, ref te, ref ts, trim).Count;
        trim.TrimMotion();
        Check($"+1,000,000 goes as {parts} reports, and the buffers keep {KeyboardMouseBuffers.MotionFramesKept} frames afterward",
              parts == 31 && trim.Motion.Count == KeyboardMouseBuffers.MotionFramesKept && trim.Frames.Count == 0,
              $"{parts} reports, {trim.Motion.Count} kept");
    }

    static string Show(List<byte[]>? frames) =>
        frames == null ? "did not finish in 3 s" : string.Join(",", frames.Select(Hex));

    // A split that never ends would hold this probe and then run it out of
    // memory, so the packs that once did run on a thread with a deadline. A
    // missed deadline fails the check and ends the probe at once.
    static List<byte[]>? Bounded(Func<List<byte[]>> pack)
    {
        List<byte[]>? result = null;
        var t = new System.Threading.Thread(() => { try { result = pack(); } catch { } }) { IsBackground = true };
        t.Start();
        if (t.Join(3000)) return result;
        Check("a mouse pack finishes", false, "still splitting after 3 s");
        Console.WriteLine($"\n=== {s_total - s_failures}/{s_total} checks passed ===");
        Environment.Exit(1);
        return null;
    }

    static void Catalog(HMContext ctx)
    {
        Console.WriteLine("\n== 4. The catalog's keyboards and mice ==");
        var all = ctx.AllProfiles.ToList();
        var kbm = all.Where(p => p.Inner.IsKeyboardOrMouse).ToList();
        Console.WriteLine($"  {all.Count} profiles, {kbm.Count(p => p.Type == "mouse")} mice and {kbm.Count(p => p.Type == "keyboard")} keyboards");
        Check("103 keyboard and mouse profiles", kbm.Count == 103, $"{kbm.Count}");

        int bad = 0;
        foreach (var p in kbm)
        {
            var packer = p.Inner.GetOrBuildKeyboardMousePacker();
            bool isMouse = p.Type == "mouse";
            string? problem = null;
            if (isMouse && !packer.HasMouse) problem = "no mouse collection";
            else if (!isMouse && !packer.HasKeyboard) problem = "no keyboard collection";
            foreach (var r in packer.Map.Reports)
                if (r.Kind == HidReportKind.Input && r.FrameBytes > SharedMemoryIO.WIDE_FRAME_CAP)
                    problem ??= $"input report {r.ReportId} is {r.FrameBytes} bytes";
            if (problem == null)
            {
                try
                {
                    if (isMouse)
                    {
                        var frames = Mouse(packer, new HMMouseState { Buttons = HMMouseButtons.Left, X = 3, Y = -3, Wheel = 1 });
                        problem = ReadBackMouse(packer, frames);
                    }
                    else
                    {
                        var frame = Kb(packer, HMKeyModifiers.LeftShift, new[] { HMKey.A });
                        problem = ReadBackKeyboard(packer, frame);
                    }
                }
                catch (Exception ex) { problem = ex.Message; }
            }
            if (problem != null) { bad++; Console.WriteLine($"    {p.Id}: {problem}"); }
        }
        Check("each one has its collection, fits the extended lane, and packs what it reads back", bad == 0, $"{bad} failed");

        // Every catalog profile with a mouse collection, keyboards included:
        // a click and a movement left and up are one pass over its mouse
        // reports, as a movement of +1 is, and a movement past every
        // field's range ends.
        int mice = 0, runaway = 0;
        foreach (var p in all.Where(p => p.IsDeployable))
        {
            var packer = p.Inner.GetOrBuildKeyboardMousePacker();
            if (!packer.HasMouse) continue;
            mice++;
            int pass = Bounded(() => Mouse(packer, new HMMouseState { X = 1 }))!.Count;
            var clickFrames = Bounded(() => Mouse(packer, new HMMouseState { Buttons = HMMouseButtons.Left }))!;
            var backFrames = Bounded(() => Mouse(packer, new HMMouseState { X = -3, Y = -3, Wheel = -1, Pan = -1 }))!;
            var longFrames = Bounded(() => Mouse(packer, new HMMouseState { X = 70000, Y = -70000 }))!;
            if (clickFrames.Count != pass || backFrames.Count != pass || longFrames.Count < pass)
            {
                runaway++;
                Console.WriteLine($"    {p.Id}: one pass is {pass}, a click {clickFrames.Count}, a move back {backFrames.Count}, a long move {longFrames.Count}");
            }
        }
        Check($"all {mice} profiles with a mouse collection pack a click and a move back in one pass, and a long move ends",
              runaway == 0 && mice > 0, $"{runaway} did not");

        var deliverAll = all.Where(p => p.Inner.IsKeyboardOrMouse
            || (string.Equals(p.Type, "other", StringComparison.OrdinalIgnoreCase) && p.IsDeployable
                && (p.Inner.GetOrBuildKeyboardMousePacker() is var k && (k.HasMouse || k.HasKeyboard)))).ToList();
        Check("no other catalog profile delivers every report",
              deliverAll.Count == kbm.Count, string.Join(", ", deliverAll.Except(kbm).Select(p => p.Id)));
        Check("no keyboard or mouse id collides with another profile",
              all.Select(p => p.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count() == all.Count);
    }

    static string? ReadBackMouse(KeyboardMousePacker p, List<byte[]> frames)
    {
        bool left = false; int? xv = null;
        foreach (var frame in frames)
        {
            var r = p.Map.Reports.First(x => x.Kind == HidReportKind.Input && x.ReportId == (p.Map.UsesReportIds ? frame[0] : 0));
            var data = r.ReportId != 0 ? frame.AsSpan(1) : frame.AsSpan();
            foreach (var f in r.Fields)
            {
                if (f.Constant || !f.Variable) continue;
                for (int e = 0; e < f.Count; e++)
                {
                    uint u = f.UsageAt(e);
                    if (u == 0x00090001 && HidReportMap.ReadData(data, f, e) == 1) left = true;
                    if (u == 0x00010030) xv ??= HidReportMap.ReadData(data, f, e);
                }
            }
        }
        if (!left) return "button 1 did not read back";
        if (xv is null) return "no X field";
        // A field of 8 bits or more holds 3 exactly. A smaller one clamps.
        return xv == 3 || xv > 0 ? null : $"X read back as {xv}";
    }

    static string? ReadBackKeyboard(KeyboardMousePacker p, byte[] frame)
    {
        var r = p.Map.Reports.First(x => x.Kind == HidReportKind.Input && x.ReportId == (p.Map.UsesReportIds ? frame[0] : 0));
        var data = r.ReportId != 0 ? frame.AsSpan(1) : frame.AsSpan();
        bool shift = false, a = false;
        foreach (var f in r.Fields)
        {
            if (f.Constant) continue;
            for (int e = 0; e < f.Count; e++)
            {
                if (f.Variable)
                {
                    uint u = f.UsageAt(e);
                    int v = HidReportMap.ReadData(data, f, e);
                    if (u == 0x000700E1 && v == 1) shift = true;
                    if (u == 0x00070004 && v == 1) a = true;
                }
                else
                {
                    int v = HidReportMap.ReadData(data, f, e) - f.LogicalMin;
                    if (v >= 0 && f.UsageAt(v) == 0x00070004) a = true;
                }
            }
        }
        if (!shift) return "Left Shift did not read back";
        return a ? null : "A did not read back";
    }

    static int Main()
    {
        Console.WriteLine("=== Keyboards and mice, offline (issue #67) ===");
        using var ctx = new HMContext();
        ctx.LoadDefaultProfiles();
        Builder(ctx);
        Starters();
        Packers(ctx);
        Catalog(ctx);
        Console.WriteLine($"\n=== {s_total - s_failures}/{s_total} checks passed ===");
        return s_failures == 0 ? 0 : 1;
    }
}
