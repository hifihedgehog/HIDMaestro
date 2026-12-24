using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using HIDMaestro.Internal;
using HIDMaestro.Internal.Programs;
using HIDMaestro.Internal.Usbip;

/// <summary>A device that carries its rotation as an orientation: the Switch
/// 2 Pro composite's report 0x09, whose motion block SDL and Steam read since
/// November 2026. Each check drives the catalog's device with the commands a
/// host sends and reads its reports back with SDL's arithmetic.</summary>
internal static class Orientation
{
    static void Check(string what, bool ok, string detail = "") => Checks.Check(what, ok, detail);
    const double CountsPerDegree = 16.433679195430518, Dps = 180 / Math.PI;

    sealed class Pad
    {
        public readonly ProtocolEngine E;
        public readonly CompiledModel Model;
        readonly LayoutRunner _runner;
        readonly Builder _build;

        public Pad(string? json = null)
        {
            (E, Model, var runner, _) = Device.Build(json ?? Device.Catalog("switch2-pro-controller-composite"));
            _runner = runner!;
            _build = new Builder { Engine = E };
        }

        public Pad Send(string hex) { E.HandleCommand(Checks.Bytes(hex), Stopwatch.GetTimestamp()); return this; }

        /// <summary>The commands that start motion: mask and enable features
        /// 0x27, as SDL and Steam do, then the reports.</summary>
        public Pad Motion() => Send("0C 91 00 02 00 04 00 00 27 00 00 00").Send("0C 91 00 04 00 04 00 00 27 00 00 00").Reports();
        public Pad Reports() => Send("03 91 00 0D 00 08 00 00 01 00 FF FF FF FF FF FF");

        /// <summary>The state SubmitState builds from a rate in degrees a
        /// second and an acceleration in g, both in SDL's axes.</summary>
        public Pad Set(double x, double y, double z, double ax = 0, double ay = 1, double az = 0)
        {
            E.SetStateBlock(State(x, y, z, ax, ay, az));
            return this;
        }

        public byte[] Next()
        {
            int n = _runner.Visit(_build);
            return _build.Buffer[..n];
        }

        public byte[] Peek(byte id = 0x09)
        {
            var b = new byte[64];
            return b[..E.Peek(id, b)];
        }

        public void Run(int reports) { for (int i = 0; i < reports; i++) _runner.Visit(_build); }
    }

    static byte[] State(double x, double y, double z, double ax = 0, double ay = 1, double az = 0)
    {
        var b = new byte[24];
        void Word(int at, double v) => BitConverter.TryWriteBytes(b.AsSpan(at), (short)Math.Clamp(Math.Round(v), short.MinValue, short.MaxValue));
        Word(12, ax * 4096); Word(14, -az * 4096); Word(16, ay * 4096);
        Word(18, x * CountsPerDegree); Word(20, -z * CountsPerDegree); Word(22, y * CountsPerDegree);
        return b;
    }

    static byte[] Block(byte[] report) => report[16..46];
    static int Bits(byte[] block, int at, int bits)
    {
        long v = 0;
        for (int i = 0; i < bits; i++) if ((block[(at + i) >> 3] >> ((at + i) & 7) & 1) != 0) v |= 1L << i;
        return (int)v;
    }

    /// <summary>The unit quaternion x, y, z, w a motion block holds.</summary>
    static double[] Quaternion(byte[] block)
    {
        const double full = 0x1FFFFFF;
        int largest = Bits(block, 32, 2);
        var q = new double[4];
        q[largest] = 1;
        for (int i = 0; i < 3; i++) q[(largest + 1 + i) & 3] = Bits(block, new[] { 41, 72, 103 }[i], 25) / full * 2 - 1;
        double n = Math.Sqrt(q.Sum(v => v * v));
        return q.Select(v => v / n).ToArray();
    }

    // Motion blocks of a real Pro Controller 2 on firmware 1.1.5, from the
    // link-layer capture rumble-procon-gccon.pcapng: the first four after its
    // host switched motion on, and eight from the rest of the capture.
    static readonly string[] Real =
    {
        "0340000C002835FE01FCAFFF00132A804DA9CBFF305D0A0D309DC40C0000", "0740000C00A468FC019A59FF009855806BD2F8FF608CC40CA048D00CF6FF",
        "0B40000C0008A0FA019AFEFE0009828057153300706D720CC09AE90CF2FF", "0F40000C007CE1F8019EA0FE00B7AE8025F672001070170CA08F030DF2FF",
        "7D3A000C00FA4C7C01C041F300D533895866EB01546BBE02C09E42100F00", "D94A000C007A6F8B01ACB2EF00691F784842EB00E874A70510C7E50E5600",
        "8D41000C0030A356010268A400A4A7D510BE550D7052FAFD708E90088700", "5A4B000C00E8D93F0154A99A000CF4AA706BA90B98073E022081850A9800",
        "2745000C0044C9B900DE9CD000D4455E3A3148FF843211FDC00E1610A000", "EC4D000C005A463C019981DE00977B7F50A707018869900530004A0EB100",
        "A845000C0080AFED00C991D70090B98740150A02BC21850360A56F0FBE00", "5C4C000C00A424D800471AD900A3648333C8EAFF6045F70310DF8E0FD600",
    };

    public static void Run()
    {
        Console.WriteLine("-- a report that carries the device's rotation as an orientation (Switch 2 Pro, report 0x09)");
        var pad = new Pad().Set(100, 0, 0);
        pad.Reports();
        var still = pad.Next();
        Check("with motion off, report 0x09's motion length is 0 and its block is zeros", still.Length == 64 && still[0] == 0x09 && still[15..46].All(b => b == 0), Checks.Hex(still.AsSpan(12, 36)));

        // At rest from the first report on.
        pad = new Pad().Set(0, 0, 0).Motion();
        var first = pad.Next();
        var block = Block(first);
        Check("with motion on, the block is 30 bytes long and holds 0x0C in its byte 3, as a real pad's",
            first[15] == 30 && block[3] == 0x0C && Real.All(r => Checks.Bytes(r)[3] == 0x0C), Checks.Hex(first.AsSpan(12, 36)));
        Check("the first report counts its samples from 0", Bits(block, 0, 12) == Bits(block, 12, 12) - 1 && Bits(block, 12, 12) == 3, $"sample {Bits(block, 0, 12)}, step {Bits(block, 12, 12)}");
        var q0 = Quaternion(block);
        Check("a pad at rest stands at 1, 0, 0, 0, where a real pad starts", Bits(block, 32, 2) == 0 && Math.Abs(q0[0] - 1) < 1e-7 && q0.Skip(1).All(v => Math.Abs(v) < 1e-7),
            string.Join(", ", q0.Select(v => v.ToString("F7"))) + $", the real pad's first report {string.Join(", ", Quaternion(Checks.Bytes(Real[0])).Select(v => v.ToString("F4")))}");
        var steps = new List<int>();
        int sample = Bits(block, 0, 12);
        bool counted = true;
        for (int i = 0; i < 2000; i++)
        {
            var b = Block(pad.Next());
            int step = Bits(b, 12, 12), now = Bits(b, 0, 12);
            if (steps.Count < 9) steps.Add(step);
            counted &= now == ((sample + step) & 0xFFF) && step is 3 or 4;
            sample = now;
        }
        Check("each report's sample number is the last one's plus its step, past the 12-bit wrap", counted);
        Check("the steps repeat 3, 3, 3, 3, 4: 800 samples a second at 250 reports", steps.SequenceEqual(new[] { 3, 3, 3, 4, 3, 3, 3, 3, 4 }), "after the first: " + string.Join(", ", steps));

        Console.WriteLine("-- the rates SDL reads from report 0x09");
        double worst = 0, worstExact = 0;
        string at = "";
        var cases = new (double X, double Y, double Z)[]
        {
            (90, 0, 0), (-90, 0, 0), (0, 90, 0), (0, -90, 0), (0, 0, 90), (0, 0, -90), (1, 0, 0), (0, 1, 0), (0, 0, 1),
            (30, -20, 10), (-12, 25, 33), (1900, 0, 0), (0, 1900, 0), (0, 0, -1900),
        };
        foreach (var (x, y, z) in cases)
        {
            pad = new Pad().Set(x, y, z).Motion();
            var sdl = new SdlStandardMotion();
            var want = new[] { x, y, z }.Select(v => Math.Round(v * CountsPerDegree) / CountsPerDegree).ToArray();
            double size = Math.Sqrt(want.Sum(v => v * v));
            byte[] last = pad.Next();
            sdl.Read(last);
            for (int i = 0; i < 500; i++)
            {
                var r = pad.Next();
                sdl.Read(r);
                // SDL divides 800 by the step as whole numbers: 266 for 3,
                // a quarter of a percent low, and 200 for 4.
                double whole = 800.0 / sdl.Delta / (800 / sdl.Delta);
                for (int k = 0; k < 3; k++)
                {
                    double miss = Math.Abs(sdl.Gyro[k] * Dps * whole - want[k]) / Math.Max(size, 10);
                    if (miss > worst) { worst = miss; at = $"({x}, {y}, {z}) axis {k}: {sdl.Gyro[k] * Dps * whole:F3}"; }
                }
                // The turn between the two reports in double precision.
                double[] a = Quaternion(Block(last)), b = Quaternion(Block(r));
                double w = b.Zip(a, (p, q) => p * q).Sum();
                double dx = -b[3] * a[0] + b[0] * a[3] - b[1] * a[2] + b[2] * a[1];
                double dy = -b[3] * a[1] + b[1] * a[3] - b[2] * a[0] + b[0] * a[2];
                double dz = -b[3] * a[2] + b[2] * a[3] - b[0] * a[1] + b[1] * a[0];
                if (w < 0) { w = -w; dx = -dx; dy = -dy; dz = -dz; }
                double sin = Math.Sqrt(dx * dx + dy * dy + dz * dz), rate = 2 * Math.Atan2(sin, w) / (sdl.Delta / 800.0) * Dps / Math.Max(sin, 1e-12);
                double[] got = { dz * rate, -dx * rate, dy * rate };
                for (int k = 0; k < 3; k++) worstExact = Math.Max(worstExact, Math.Abs(got[k] - want[k]));
                last = r;
            }
        }
        Check($"{cases.Length} rates on each axis, both ways and combined, 500 reports each: SDL's decode reads the rate submitted, sign and size", worst < 0.003, $"worst {worst:P3} at {at}");
        Check("the turn between two reports is the rate submitted, to 0.01 degree a second", worstExact < 0.01, $"worst {worstExact:F4}");

        // Report 0x05 carries the gyro itself. A host that reads 0x09 gets
        // the same motion.
        pad = new Pad().Set(48, -31, 22, 0.25, 0.5, -0.75).Motion();
        var decoded = new SdlStandardMotion();
        var sum = new double[3];
        decoded.Read(pad.Next());
        for (int i = 0; i < 100; i++) { decoded.Read(pad.Next()); for (int k = 0; k < 3; k++) sum[k] += decoded.Gyro[k] * Dps / 100; }
        var five = pad.Send("03 91 00 0A 00 04 00 00 05 00 00 00").Next();
        double Raw(int o) => BitConverter.ToInt16(five, o) * 34.8 / short.MaxValue * Dps;
        double[] gyro5 = { Raw(0x37), Raw(0x3B), -Raw(0x39) };
        double[] accel5 = { BitConverter.ToInt16(five, 0x31) / 4096.0, BitConverter.ToInt16(five, 0x35) / 4096.0, -BitConverter.ToInt16(five, 0x33) / 4096.0 };
        Check("reports 0x05 and 0x09 carry the same rates", five[0] == 0x05 && Enumerable.Range(0, 3).All(k => Math.Abs(gyro5[k] - sum[k]) < 0.25),
            $"0x05 {string.Join(", ", gyro5.Select(v => v.ToString("F2")))}, 0x09 {string.Join(", ", sum.Select(v => v.ToString("F2")))}");
        Check("reports 0x05 and 0x09 carry the same acceleration", Enumerable.Range(0, 3).All(k => Math.Abs(accel5[k] - decoded.Accel[k] / 9.80665) < 0.0003) && Math.Abs(accel5[2] + 0.75) < 0.0003,
            $"0x05 {string.Join(", ", accel5.Select(v => v.ToString("F4")))}, 0x09 {string.Join(", ", decoded.Accel.Select(v => (v / 9.80665).ToString("F4")))}");
        // The real pad was in someone's hands, so single blocks read more or
        // less than gravity, and the middle one of them reads gravity.
        pad = new Pad().Set(0, 0, 0).Motion();
        var gravity = Real.Select(r => Gravity(Checks.Bytes(r))).Order().ToArray();
        Check("1 g is 0x10000000, the size of gravity in a real pad's blocks",
            BitConverter.ToInt32(Block(pad.Next()), 0x18) == 0x10000000 && Math.Abs(gravity[gravity.Length / 2] - 1) < 0.05,
            $"the real blocks read {gravity[0]:F3} to {gravity[^1]:F3} g, the middle one {gravity[gravity.Length / 2]:F3}");

        Console.WriteLine("-- the orientation over a run");
        pad = new Pad().Set(90, 0, 0).Motion();
        pad.Run(249);
        block = Block(pad.Next());
        var turned = Quaternion(block);
        Check("250 reports at 90 degrees a second are 800 samples and a quarter turn", Bits(block, 0, 12) == 799 && Math.Abs(turned[0] - Math.Sqrt(0.5)) < 1e-4 && Math.Abs(turned[1] - Math.Sqrt(0.5)) < 1e-4 && Math.Abs(turned[2]) < 1e-6 && Math.Abs(turned[3]) < 1e-6,
            $"sample {Bits(block, 0, 12)}, {string.Join(", ", turned.Select(v => v.ToString("F5")))}");
        pad = new Pad().Motion();
        var over = new SdlStandardMotion();
        var seen = new HashSet<int>();
        double run = 0, unit = 0;
        for (int i = 0; i < 60_000; i++)
        {
            double t = i * 0.004, x = 40 * Math.Sin(t * 0.7), y = 35 * Math.Cos(t * 0.31), z = 30 * Math.Sin(t * 0.13 + 1);
            var r = pad.Set(x, y, z).Next();
            over.Read(r);
            seen.Add(over.Largest);
            unit = Math.Max(unit, Math.Abs(Math.Sqrt(Quaternion(Block(r)).Sum(v => v * v)) - 1));
            if (i == 0) continue;
            double whole = 800.0 / over.Delta / (800 / over.Delta);
            run = Math.Max(run, new[] { over.Gyro[0] * Dps * whole - x, over.Gyro[1] * Dps * whole - y, over.Gyro[2] * Dps * whole - z }.Max(Math.Abs));
        }
        Check("four minutes of turning pass through all four largest components, and every report's rates read right", seen.Count == 4 && run < 0.15, $"largest components {string.Join(", ", seen.Order())}, worst {run:F3} degrees a second");

        Console.WriteLine("-- what starts it and what leaves it alone");
        pad = new Pad().Set(200, 50, -75).Motion();
        pad.Run(40);
        byte[] peek1 = Block(pad.Peek()), peek2 = Block(pad.Peek()), sent = Block(pad.Next()), after = Block(pad.Next());
        Check("a GET_REPORT reads the block of the report that goes out next and moves nothing", peek1.SequenceEqual(peek2) && peek1.SequenceEqual(sent) && !after.SequenceEqual(sent), $"{Checks.Hex(peek1)} then {Checks.Hex(sent)}");
        pad.Send("0C 91 00 05 00 04 00 00 04 00 00 00");
        var off = pad.Next();
        pad.Send("0C 91 00 04 00 04 00 00 04 00 00 00");
        var fresh = new Pad().Set(200, 50, -75).Motion();
        Check("motion switched off and on again starts the samples and the orientation over", off[15..46].All(b => b == 0) && Block(pad.Next()).SequenceEqual(Block(fresh.Next())), Checks.Hex(off.AsSpan(12, 36)));
        pad.Run(40);
        pad.E.ResetPort();
        fresh = new Pad().Set(200, 50, -75).Motion();
        Check("a port reset starts them over too", Block(pad.Motion().Next()).SequenceEqual(Block(fresh.Next())));
        // The switch itself starts them over, so no report has to go out
        // while motion is off.
        const string Off = "0C 91 00 05 00 04 00 00 04 00 00 00", On = "0C 91 00 04 00 04 00 00 04 00 00 00";
        const string Select5 = "03 91 00 0A 00 04 00 00 05 00 00 00", Select9 = "03 91 00 0A 00 04 00 00 09 00 00 00";
        var start = Block(new Pad().Set(200, 50, -75).Motion().Next());
        pad = new Pad().Set(200, 50, -75).Motion();
        pad.Run(40);
        var again = Block(pad.Send(Off).Send(On).Next());
        Check("motion switched off and on between two reports starts them over", again.SequenceEqual(start), $"{Checks.Hex(again.AsSpan(0, 16))}, from the start {Checks.Hex(start.AsSpan(0, 16))}");
        pad.Run(40);
        pad.Send(Select5).Run(3);
        pad.Send(Off).Run(3);
        pad.Send(On).Run(3);
        again = Block(pad.Send(Select9).Next());
        Check("so does motion switched off and on while the host reads report 0x05", again.SequenceEqual(start), Checks.Hex(again.AsSpan(0, 16)));
        pad.Run(40);
        var on = Block(pad.Peek());
        again = Block(pad.Send(On).Send("0C 91 00 05 00 04 00 00 02 00 00 00").Next());
        Check("motion switched on while it is on, and another feature switched off, leave them alone", again.SequenceEqual(on) && !on.SequenceEqual(start), Checks.Hex(again.AsSpan(0, 16)));
        var timed = JsonNode.Parse(Device.Catalog("switch2-pro-controller-composite"))!.AsObject();
        var protocol = timed["protocol"]!.AsObject();
        protocol["replies"] = JsonNode.Parse("""{ "channel": "input", "pending": 8 }""");
        protocol["commands"]!["rules"] = JsonNode.Parse("""
        [
          { "match": "03 .. .. 0D", "set": { "reportsOn": 1 } },
          { "match": "0C .. .. 02", "minLength": 9, "store": { "featureMask": { "byte": 8 } } },
          { "match": "0C .. .. 04", "minLength": 9, "or": { "featureEnabled": { "byte": 8, "mask": "featureMask" } } },
          { "match": "09 .. .. 07", "minLength": 9, "store": { "playerLeds": { "byte": 8 } } }
        ]
        """);
        protocol["timers"] = JsonNode.Parse("""[ { "name": "off", "while": "playerLeds==0x0F", "firstMs": 0, "periods": [ { "periodMs": 1000 } ], "set": { "featureEnabled": 0 } } ]""");
        pad = new Pad(timed.ToJsonString()).Set(200, 50, -75).Motion();
        pad.Run(40);
        pad.Send("09 91 00 07 00 04 00 00 0F 00 00 00").E.RunTimers(Stopwatch.GetTimestamp());
        again = Block(pad.Send("0C 91 00 04 00 04 00 00 27 00 00 00").Next());
        Check("a timer that switches motion off between two reports starts them over", again.SequenceEqual(start), Checks.Hex(again.AsSpan(0, 16)));

        OneFrame();

        Console.WriteLine("-- the block's form against a real pad's blocks");
        var form = pad.Model.Orientation!;
        int same = 0;
        var wrong = "";
        foreach (var hex in Real)
        {
            var real = Checks.Bytes(hex);
            var made = new byte[form.Size];
            form.Write(Quaternion(real), Bits(real, 0, 12), Bits(real, 12, 12), made);
            made[3] = 0x0C;
            if (made.AsSpan().SequenceEqual(real.AsSpan(0, form.Size))) same++;
            else wrong = $"{Checks.Hex(made)} for {hex[..32]}";
        }
        Check($"{Real.Length} real blocks, their orientation, sample and step written again, give the same {form.Size} bytes", same == Real.Length, wrong);

        // The mechanism itself, with none of its defaults taken from this pad.
        var other = JsonNode.Parse(Device.Catalog("switch2-pro-controller-composite"))!.AsObject();
        var o = other["protocol"]!["orientation"]!.AsObject();
        o.Remove("while");
        o.Remove("initial");
        o["samplesPerSecond"] = 1000;
        var always = new Pad(other.ToJsonString()).Set(0, 0, 0).Motion();
        block = Block(always.Next());
        Check("with no condition and no start, the device keeps it from its first report and stands at 0, 0, 0, 1", Bits(block, 32, 2) == 3 && Bits(block, 12, 12) == 4 && Math.Abs(Quaternion(block)[3] - 1) < 1e-7);

        pad = new Pad().Set(30, -20, 10).Motion();
        pad.Run(1000);
        long a0 = GC.GetAllocatedBytesForCurrentThread();
        pad.Run(100_000);
        long a1 = GC.GetAllocatedBytesForCurrentThread();
        Check("100,000 reports with an orientation allocate nothing", a1 - a0 == 0, $"{a1 - a0} bytes");
        var clock = Stopwatch.StartNew();
        pad.Run(1_000_000);
        double each = clock.Elapsed.TotalMilliseconds;
        Console.WriteLine($"  a report with an orientation takes {each:F0} ns to build, once every 4 ms");
    }

    /// <summary>The same block on a UMDF2 device. Its reports wait in the
    /// input section, which holds one frame, so a frame written before the
    /// driver took the last one replaces it. A report carries the turn since
    /// the one before it over one report's samples, so a host that never got
    /// that one read two turns as one.</summary>
    static void OneFrame()
    {
        Console.WriteLine("-- an orientation on a UMDF2 device, whose reports wait in the section's one frame");
        string Json(string? on) => Umdf2.Profile(o =>
        {
            o["stateBlock"] = JsonNode.Parse("""{ "size": 24, "fields": [ { "byte": 0, "type": "button-mask", "buttons": [ "#0", "#1" ] } ] }""");
            o["inputReports"] = JsonNode.Parse("""
            [ { "name": "motion", "reportId": "0x30", "size": 49, "program": [ { "const": { "0": "30", "15": "1E" } }, { "copy": "0-1", "to": 3 }, { "copy": "24-39", "to": 16 } ] } ]
            """);
            o["protocol"]!["input"]!["clock"]!["periodMs"] = 4;
            var kept = JsonNode.Parse(Device.Catalog("switch2-pro-controller-composite"))!["protocol"]!["orientation"]!.DeepClone().AsObject();
            if (on == null) kept.Remove("while");
            else kept["while"] = on;
            o["protocol"]!["orientation"] = kept;
        });
        const int Wait = ProtocolHost.DeliveryTimeoutMs;
        const double Rate = 90;
        (ProtocolHost Host, ReplyOverReport.Section Channel) Make(string? on = null)
        {
            var p = ControllerProfile.Parse(Encoding.UTF8.GetBytes(Json(on)))!;
            p.ValidateDeviceModel();
            var ch = new ReplyOverReport.Section();
            var host = new ProtocolHost(p, CompiledProtocol.Compile(p, null)!, 7980, ch, new object());
            host.OnState(State(Rate, 0, 0));
            return (host, ch);
        }
        // What SDL reads from the reports the driver took: the rate of each
        // but the first, and whether each one's sample number is the last
        // one's plus its step.
        void Judge(string what, ReplyOverReport.Section ch, int least, Func<List<byte[]>, bool>? also = null)
        {
            var reports = ch.Read.Where(r => r.Length > 0 && r[0] == 0x30).ToList();
            var sdl = new SdlStandardMotion();
            double low = double.MaxValue, high = 0;
            int gaps = 0, last = -1;
            foreach (var r in reports)
            {
                sdl.Read(r);
                if (last >= 0)
                {
                    double rate = sdl.Gyro[0] * Dps * (800.0 / sdl.Delta / (800 / sdl.Delta));
                    low = Math.Min(low, rate);
                    high = Math.Max(high, rate);
                    if (sdl.Sample != ((last + sdl.Delta) & 0xFFF)) gaps++;
                }
                last = sdl.Sample;
            }
            Check(what, reports.Count >= least && Math.Abs(low - Rate) < 0.2 && Math.Abs(high - Rate) < 0.2 && gaps == 0 && (also == null || also(reports)),
                $"{reports.Count} reports read, rates {low:F2} to {high:F2} where {Rate} went in, {gaps} gaps in the samples");
        }

        // The test profile's command, which sets its register and is replied
        // to.
        var command = new byte[49];
        command[0] = 0x01;
        command[10] = 0x48;

        var (host, ch) = Make();
        using (host)
        {
            for (int i = 0; i < 500; i++) { host.Tick(Wait); ch.DriverReads(); }
            Judge("a driver that takes every report: each tick sends one, and SDL reads the rate", ch, 500);
        }
        (host, ch) = Make();
        using (host)
        {
            for (int i = 0; i < 900; i++) { host.Tick(Wait); if (i % 3 == 2) ch.DriverReads(); }
            Judge("a driver that takes one report in three ticks: SDL reads the rate from each", ch, 300);
        }
        // Tick(0) is a tick whose wait for the driver is over.
        (host, ch) = Make();
        using (host)
        {
            for (int i = 0; i < 20; i++) { host.Tick(Wait); ch.DriverReads(); }
            for (int i = 0; i < 100; i++) host.Tick(0);
            var pressed = State(Rate, 0, 0);
            pressed[0] = 1;
            host.OnState(pressed);
            host.Tick(0);
            ch.DriverReads();
            for (int i = 0; i < 20; i++) { host.Tick(Wait); ch.DriverReads(); }
            Judge("reports nothing reads give way to newer ones, and the first one read after 101 of them holds the newest buttons and one report's turn", ch, 41, r => r[19][3] == 0 && r[20][3] == 1);
        }
        (host, ch) = Make();
        using (host)
        {
            for (int i = 0; i < 60; i++)
            {
                host.Tick(Wait);
                // A command's reply, before the driver has taken the report.
                if (i % 5 == 4) host.OnOutput(command, command.Length, Wait);
                ch.DriverReads();
            }
            int replies = ch.Read.Count(r => r.Length > 0 && r[0] == 0x21);
            Judge("a reply waits for the report before it, and the host reads both", ch, 60, _ => replies == 12);
            // A caller that does not wait: the reply is out and untaken, so
            // the tick's report is not sent, and its turn goes into the next.
            host.OnOutput(command, command.Length, Wait);
            int before = ch.Writes;
            host.Tick(0);
            bool withheld = ch.Writes == before;
            ch.DriverReads();
            for (int i = 0; i < 5; i++) { host.Tick(Wait); ch.DriverReads(); }
            Judge("a report built behind a reply and not sent takes its turn back", ch, 65, _ => withheld);
        }
        (host, ch) = Make();
        ch.Acknowledges = false;
        using (host)
        {
            for (int i = 0; i < 10; i++) host.Tick(Wait);
            Check("with a driver that acknowledges nothing, every tick sends its report", ch.Writes == 10, $"{ch.Writes} of 10");
        }
        (host, ch) = Make("seen");
        using (host)
        {
            for (int i = 0; i < 10; i++) host.Tick(Wait);
            int off = ch.Writes;
            ch.DriverReads();
            ch.Read.Clear();
            host.OnOutput(command, command.Length, Wait);
            for (int i = 0; i < 90; i++) { host.Tick(Wait); if (i % 3 == 2) ch.DriverReads(); }
            Judge("with motion off a report holds no turn, so each tick sends the newest, and with it on SDL reads the rate from each report", ch, 29, _ => off == 10);
        }
    }

    static double Gravity(byte[] block)
    {
        double s = 0;
        for (int i = 0; i < 3; i++) { double v = BitConverter.ToInt32(block, 0x10 + 4 * i) / (double)0x10000000; s += v * v; }
        return Math.Sqrt(s);
    }
}
