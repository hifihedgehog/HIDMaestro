// Keyboards and mice through Raw Input (issue #67).
//
//   A. Four mice with one VID and PID and four identity keys are four Raw
//      Input devices, each with its own path, and the same four paths come
//      back when they are created again in another order.
//   B. A burst of 600 one-count movements arrives whole: every report, in
//      order, faster than Windows reads them.
//   C. Four threads driving their own mouse at 250 Hz at once lose nothing.
//      Each mouse moves by its own step, so a message that Windows merged
//      from several mice still counts as each mouse's own reports. A run
//      during which a relative mouse outside the test moved goes again.
//   D. An absolute mouse reaches Raw Input as MOUSE_MOVE_ABSOLUTE.
//   E. Buttons past five arrive through a second, vendor collection.
//   F. Two keyboards, one without report IDs and one with Report ID 2. A
//      key reaches Raw Input as make then break (F24, which nothing on
//      Windows binds). Each holds the LED state Windows sent it on arrival.
//      Scroll Lock pressed on one reaches Windows, and Windows sends both
//      the new state.
//   G. A consumer usage arrives as a generic HID report.
//   H. Every keyboard and mouse in the catalog starts, appears to Raw Input
//      as its kind, acknowledges delivery, and is in a container of its own.
//   I. An output or feature report written through HidD_SetFeature,
//      HidD_SetOutputReport or WriteFile reaches OutputReceived split at
//      its first byte, with Report ID 5 and with no report IDs.
//   J. Dispose with a key held sends the key up first. A consumer killed
//      while holding F24, mouse button 6 and an absolute pointer leaves
//      F24 and button 6 up and the pointer where it was, through the
//      release frames the UMDF2 driver sends when the consumer's owner pipe
//      closes. On USB/IP the devices go with the consumer's process and no
//      frame follows: they leave Raw Input and F24 stops repeating. A child
//      process of this probe is the consumer, and no process stays beside
//      it on either backend. The cleanup that follows
//      removes all three of its devices, the keyboard included, which
//      Windows does not let a program disable. Then a consumer exits with
//      F24 held and disposes nothing, and another ends on an unhandled
//      exception, while a second thread of each goes on submitting the key:
//      F24 goes up before the keyboard goes, and stays up.
//   K. A left click right after a typed key arrives (issue #81,
//      TypingGuard.cs): the mouse is in a container of its own. A mouse in
//      the computer's own container is the control. It runs before J,
//      whose cleanup removes the control keyboard.
//   L. A key or button held as a USB/IP connection drops goes up once the
//      program lets go of it, and one pressed while the device is away
//      arrives (DropHeld.cs). It runs alone, with --drop-held.
//
// The burst moves the cursor 300 counts and back, and D puts it at the
// center of the screen. The probe puts the cursor back at the end. K alone
// clicks and types, the left button, K and Space, and holds each one in a
// low-level hook, so no program gets it. L holds mouse button 5 the same
// way. Every other section leaves mouse buttons 1 to 5 alone, and its only
// keys are F24 and Scroll Lock, pressed twice so its state ends where it
// began.
// Requires elevation. Exit 0 PASS / 1 FAIL / 2 when another SDK
// consumer is running.
//
// --leds-diag prints a timeline of the LED reports two keyboards receive,
// with each one's output ring read from its first slot, read or not.
// --owner-exit runs section J's killed consumer alone, and --typing-guard
// section K alone.
// --order N, --dispose-ack N, --key-lag and --held-on-kill are measurements on
// either backend, described in Bench.cs. The first two need no Raw Input.
// --return-timing N measures how soon Windows reads a device that is back
// after a drop, described in DropHeld.cs.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using HIDMaestro;
using Microsoft.Win32;

internal static class Program
{
    static int s_total, s_failures;

    static void Check(string name, bool ok, string detail = "")
    {
        s_total++;
        if (!ok) s_failures++;
        Console.WriteLine($"  [{(ok ? "PASS" : "FAIL")}] {name}{(detail.Length > 0 ? "  " + detail : "")}");
    }

    /// <summary>Another program that holds machine-wide HIDMaestro state
    /// (probe_common\SdkConsumers.cs).</summary>
    static string? FindLiveSdkConsumer() => SdkConsumers.Find();

    static HMProfile Custom(ushort pid, string name, string type, HidDescriptorBuilder d) =>
        new HMProfileBuilder().Id($"kbm-live-{pid:x4}").Name(name).Vendor("HIDMaestro")
            .Vid(0xBEEF).Pid(pid).ProductString(name).ManufacturerString("HIDMaestro")
            .Type(type).Connection("usb").FromDescriptorBuilder(d).Build();

    static string Tag(ushort vid, ushort pid) => $"VID_{vid:X4}&PID_{pid:X4}";

    [DllImport("CfgMgr32.dll", CharSet = CharSet.Unicode)]
    static extern uint CM_Locate_DevNodeW(out uint devInst, string deviceId, uint flags);

    /// <summary>The UMDF2 driver's devices whose hardware IDs carry this
    /// VID and PID, live or phantom: software devices under
    /// SWD\VID_v&amp;PID_p, and the control mouse of section K, which is
    /// under ROOT\HIDCLASS as every keyboard and mouse of an older release
    /// was.</summary>
    static List<string> DriverDevices(string tag)
    {
        var ids = new List<string>();
        foreach (string parent in new[] { @"ROOT\HIDCLASS", $@"SWD\{tag}" })
        {
            using var key = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Enum\{parent}");
            if (key == null) continue;
            foreach (var inst in key.GetSubKeyNames())
            {
                using var sub = key.OpenSubKey(inst);
                if (sub?.GetValue("HardwareID") is string[] hw
                    && hw.Any(h => h.Contains(tag, StringComparison.OrdinalIgnoreCase)))
                    ids.Add($@"{parent}\{inst}");
            }
        }
        return ids;
    }

    /// <summary>The device is neither live nor phantom, the test
    /// DeviceManager.RemoveDevice ends with.</summary>
    static bool DeviceGone(string instanceId) =>
        CM_Locate_DevNodeW(out _, instanceId, 0) != 0 && CM_Locate_DevNodeW(out _, instanceId, 1) != 0;

    /// <summary>The devices of this VID and PID either backend presents,
    /// live or phantom: the UMDF2 driver's (<see cref="DriverDevices"/>),
    /// and a USB/IP persona's USB device,
    /// USB\VID_v&amp;PID_p\&lt;serial&gt;.</summary>
    static List<string> PresentedDevices(string tag)
    {
        var ids = DriverDevices(tag);
        using var key = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Enum\USB\{tag}");
        if (key != null)
            foreach (var inst in key.GetSubKeyNames()) ids.Add($@"USB\{tag}\{inst}");
        return ids;
    }

    /// <summary>The device is gone as its backend removes it: a root device
    /// neither live nor phantom, a software device and a USB/IP persona's
    /// USB device no longer present. Windows keeps the record of a software
    /// device its program closed, and of a USB device once unplugged, as a
    /// real one's.</summary>
    static bool Removed(string instanceId) =>
        instanceId.StartsWith(@"USB\", StringComparison.OrdinalIgnoreCase)
        || instanceId.StartsWith(@"SWD\", StringComparison.OrdinalIgnoreCase)
            ? CM_Locate_DevNodeW(out _, instanceId, 0) != 0
            : DeviceGone(instanceId);

    /// <summary>A Raw Input device of this VID and PID. The path of a
    /// Bluetooth one carries them in another form, and the control mouse's
    /// under HIDCLASS not at all.</summary>
    static bool Is(string path, string tag)
    {
        if (path.Contains(tag, StringComparison.OrdinalIgnoreCase)) return true;
        var a = RawInputSink.Attributes(path);
        return a is { } v && Tag(v.Vid, v.Pid).Equals(tag, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>A hang bound for a wait that ends on its condition: a
    /// minute at the run's timeout scale. Windows lists a device, reads it
    /// and delivers its input in well under a second, but a loaded machine
    /// can take far longer with no defect.</summary>
    /// <summary>The run's timeout scale, HIDMAESTRO_TIMEOUT_SCALE, at least 1.</summary>
    static readonly double Scale = Math.Max(1.0,
        double.TryParse(Environment.GetEnvironmentVariable("HIDMAESTRO_TIMEOUT_SCALE"),
            System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double scale) ? scale : 1.0);

    static readonly int HangMs = (int)(60_000 * Math.Max(1.0,
        double.TryParse(Environment.GetEnvironmentVariable("HIDMAESTRO_TIMEOUT_SCALE"),
            System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double scale) ? scale : 1.0));

    /// <summary>Raw Input devices that appeared since <paramref name="before"/>,
    /// waited for at least <see cref="HangMs"/>.</summary>
    static List<(IntPtr Handle, uint Type, string Name)> WaitNew(HashSet<string> before, Func<(IntPtr Handle, uint Type, string Name), bool> want, int count, int timeoutMs)
    {
        timeoutMs = Math.Max(timeoutMs, HangMs);
        var sw = Stopwatch.StartNew();
        List<(IntPtr, uint, string)> found = new();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            found = RawInputSink.Devices().Where(d => !before.Contains(d.Name) && want(d)).ToList();
            if (found.Count >= count) return found;
            Thread.Sleep(100);
        }
        return found;
    }

    /// <summary>Windows reads a collection by the time Raw Input lists it.
    /// With --ready-timing, the first event submitted after the listing
    /// arrived in each of 30 lives of a keyboard, a mouse, a vendor
    /// collection and a consumer control, at most 27 ms after the listing
    /// (p95 26 ms), and every keyboard already held the LED state Windows
    /// sends one it has opened. So a keyboard waits for that state, up to
    /// the 1000 ms this waited before, and anything else 300 ms. A report
    /// sent before Windows reads the collection is lost, as a real device's
    /// is, and other work on the machine delays that read with no defect,
    /// so the wait is some 11 times the slowest of those readings.</summary>
    static void Readable(params HMController[] keyboards)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < HangMs && keyboards.Any(k => k.KeyboardLeds == null)) Thread.Sleep(10);
        if (keyboards.Length == 0) Thread.Sleep(300);
    }

    static HashSet<string> Names() => RawInputSink.Devices().Select(d => d.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>Which Raw Input mouse a controller drives: move it one count
    /// and back.</summary>
    static IntPtr Owner(RawInputSink sink, HMController c, IEnumerable<IntPtr> candidates)
    {
        var set = candidates.ToHashSet();
        for (int attempt = 0; attempt < 3; attempt++)
        {
            // A retry follows a move Windows did not report within 1500 ms.
            if (attempt > 0) Thread.Sleep(150);
            sink.Clear();
            c.SubmitMouse(new HMMouseState { X = 7 });
            IntPtr hit = IntPtr.Zero;
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < 1500 && hit == IntPtr.Zero)
            {
                foreach (var m in sink.Mice)
                    if (set.Contains(m.Device) && m.X > 0) { hit = m.Device; break; }
                Thread.Sleep(10);
            }
            c.SubmitMouse(new HMMouseState { X = -7 });
            if (hit != IntPtr.Zero) return hit;
        }
        return IntPtr.Zero;
    }

    /// <summary>Section C's steps: the first two mice move X by 1 and by
    /// 64, the other two move Y by 1 and by 64. A message that Windows
    /// merged from several mice splits back into each mouse's reports, as
    /// long as fewer than <see cref="FourBase"/> reports of one mouse share
    /// a message.</summary>
    static readonly (int X, int Y)[] s_fourSteps = { (1, 0), (64, 0), (0, 1), (0, 64) };
    const int FourBase = 64;
    static bool s_noise, s_noiseAbs;

    internal readonly record struct FourTally(int[] Out, int[] Back, int Misrouted, int Mixed, int Bad);

    /// <summary>Section C's count of each mouse's reports, out and back,
    /// read from the step sizes on whatever device Windows put a message.
    /// Misrouted counts messages that carry no report of the mouse they
    /// arrived on: Windows keeps one of the merged moves' devices on a
    /// merged message, so only a frame that went to the wrong controller
    /// makes one. Bad counts messages no mix of the steps makes. Messages of
    /// other devices are left out.</summary>
    internal static FourTally TallyFour(IEnumerable<(IntPtr Device, int X, int Y)> messages, IntPtr[] devs)
    {
        var outN = new int[4]; var backN = new int[4];
        int misrouted = 0, mixed = 0, bad = 0;
        foreach (var m in messages)
        {
            int dev = Array.IndexOf(devs, m.Device);
            if (dev < 0) continue;
            int sign = m.X != 0 ? Math.Sign(m.X) : Math.Sign(m.Y);
            if (sign == 0 || (m.X != 0 && m.Y != 0 && Math.Sign(m.X) != Math.Sign(m.Y))) { bad++; continue; }
            int ax = Math.Abs(m.X), ay = Math.Abs(m.Y);
            int[] n = { ax % FourBase, ax / FourBase, ay % FourBase, ay / FourBase };
            if (n[1] >= FourBase || n[3] >= FourBase) { bad++; continue; }
            var counts = sign > 0 ? outN : backN;
            int kinds = 0;
            for (int i = 0; i < 4; i++)
            {
                counts[i] += n[i];
                if (n[i] > 0) kinds++;
            }
            if (kinds > 1) mixed++;
            if (n[dev] == 0) misrouted++;
        }
        return new FourTally(outN, backN, misrouted, mixed, bad);
    }

    /// <summary>Waits for the four mice's messages to stop arriving: 300 ms
    /// after every report is counted, or 1500 ms of quiet when some are
    /// missing, at most <paramref name="timeoutMs"/>.</summary>
    static FourTally SettleFour(RawInputSink sink, IntPtr[] devs, int timeoutMs)
    {
        var sw = Stopwatch.StartNew();
        int last = -1;
        long quietSince = 0;
        FourTally t;
        while (true)
        {
            t = TallyFour(sink.Mice.Select(m => (m.Device, m.X, m.Y)), devs);
            int n = sink.Mice.Count(m => devs.Contains(m.Device));
            if (n != last) { last = n; quietSince = sw.ElapsedMilliseconds; }
            bool complete = t.Out.All(c => c == 250) && t.Back.All(c => c == 250);
            long quiet = sw.ElapsedMilliseconds - quietSince;
            if ((complete && quiet > 300) || quiet > 1500 || sw.ElapsedMilliseconds > timeoutMs) return t;
            Thread.Sleep(20);
        }
    }

    /// <summary>Section C's four threads: each mouse sends 250 reports of
    /// its own step at 250 Hz, all four pause once every one is out, then
    /// each sends 250 back, so no merged message mixes the two ways.</summary>
    static void RunFour(List<HMController> pads)
    {
        using var turn = new Barrier(4);
        var threads = pads.Select((p, i) => new Thread(() =>
        {
            var (sx, sy) = s_fourSteps[i];
            long step = Stopwatch.Frequency / 250;
            var next = Stopwatch.GetTimestamp();
            for (int n = 0; n < 500; n++)
            {
                if (n == 250)
                {
                    turn.SignalAndWait();
                    Thread.Sleep(100);
                    next = Stopwatch.GetTimestamp();
                }
                int d = n < 250 ? 1 : -1;
                p.SubmitMouse(new HMMouseState { X = d * sx, Y = d * sy });
                next += step;
                while (Stopwatch.GetTimestamp() < next) Thread.Sleep(0);
            }
        })).ToList();
        threads.ForEach(t => t.Start());
        threads.ForEach(t => t.Join());
    }

    /// <summary>Relative moves in the sink from mice outside the test
    /// (RAWMOUSE usFlags without MOUSE_MOVE_ABSOLUTE, 0x01).</summary>
    static int ForeignRelativeMoves(RawInputSink sink, IntPtr[] devs) =>
        sink.Mice.Count(m => !devs.Contains(m.Device) && (m.Flags & 0x01) == 0 && (m.X != 0 || m.Y != 0));

    /// <summary>Waits until no relative mouse outside the test has moved for
    /// <paramref name="stillMs"/>, at most <paramref name="timeoutMs"/>.</summary>
    static void WaitStill(RawInputSink sink, IntPtr[] devs, int stillMs, int timeoutMs)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            sink.Clear();
            Thread.Sleep(stillMs);
            if (ForeignRelativeMoves(sink, devs) == 0) return;
        }
    }

    /// <summary>Runs of equal (X, Y) pairs: "64,0x120 65,0x1".</summary>
    static string Runs2(IEnumerable<(int X, int Y)> values)
    {
        var parts = new List<string>();
        (int, int)? cur = null; int n = 0;
        foreach (var v in values)
        {
            if (cur == v) { n++; continue; }
            if (cur is (int cx, int cy)) parts.Add($"{cx},{cy}x{n}");
            cur = v; n = 1;
        }
        if (cur is (int lx, int ly)) parts.Add($"{lx},{ly}x{n}");
        return string.Join(" ", parts);
    }

    /// <summary>--tally-selftest: TallyFour on made-up messages, each with
    /// the fault it must catch or the merge it must accept.</summary>
    static int TallySelfTest()
    {
        var devs = new[] { (IntPtr)11, (IntPtr)12, (IntPtr)13, (IntPtr)14 };
        List<(IntPtr, int, int)> Clean()
        {
            var l = new List<(IntPtr, int, int)>();
            foreach (int d in new[] { 1, -1 })
                for (int k = 0; k < 250; k++)
                    for (int i = 0; i < 4; i++)
                        l.Add((devs[i], d * s_fourSteps[i].X, d * s_fourSteps[i].Y));
            return l;
        }
        bool Passes(FourTally t) => t.Out.All(c => c == 250) && t.Back.All(c => c == 250) && t.Misrouted == 0 && t.Bad == 0;
        int failures = 0;
        void Expect(string name, List<(IntPtr, int, int)> msgs, bool pass)
        {
            var t = TallyFour(msgs, devs);
            bool ok = Passes(t) == pass;
            if (!ok) failures++;
            Console.WriteLine($"  [{(ok ? "PASS" : "FAIL")}] {name}  out {string.Join(",", t.Out)} back {string.Join(",", t.Back)} misrouted {t.Misrouted} mixed {t.Mixed} bad {t.Bad}");
        }
        Expect("every report on its own device passes", Clean(), true);
        var merged = Clean();
        merged.RemoveAt(0); merged.RemoveAt(0); merged.RemoveAt(0);        // mice 1 to 3's first reports
        merged.Insert(0, (devs[2], 1 + 64, 1));                              // as one message on mouse 3
        Expect("a message Windows merged from three mice passes", merged, true);
        var sameMouse = Clean();
        sameMouse.RemoveAt(4); sameMouse.RemoveAt(0);                        // mouse 1's first two reports
        sameMouse.Insert(0, (devs[0], 2, 0));
        Expect("a message Windows merged from one mouse passes", sameMouse, true);
        var lost = Clean();
        lost.RemoveAt(2);
        Expect("a lost report fails", lost, false);
        var twice = Clean();
        twice.Add((devs[3], 0, 64));
        Expect("a report delivered twice fails", twice, false);
        var wrong = Clean();
        wrong[0] = (devs[2], 1, 0);                                          // mouse 1's report on mouse 3
        Expect("a report on another mouse's device fails", wrong, false);
        var foreign = Clean();
        foreign[1] = (devs[1], 64 + 700, 0);                                 // another device's move inside
        Expect("another device's move inside a test message fails", foreign, false);
        Console.WriteLine($"\n=== tally selftest: {(failures == 0 ? "PASS" : $"FAIL ({failures})")} ===");
        return failures == 0 ? 0 : 1;
    }

    /// <summary>"2x120 4x31 -2x200": each run of equal values and its length.</summary>
    static string Runs(IEnumerable<int> values)
    {
        var parts = new List<string>();
        int? cur = null; int n = 0;
        foreach (int v in values)
        {
            if (v == cur) { n++; continue; }
            if (cur is int c) parts.Add($"{c}x{n}");
            cur = v; n = 1;
        }
        if (cur is int last) parts.Add($"{last}x{n}");
        return string.Join(" ", parts);
    }

    /// <summary>Wait for a device's X deltas to stop arriving, and return
    /// how many came, their sum and the highest running total. Windows
    /// merges consecutive moves, so fewer than <paramref name="expectCount"/>
    /// messages carry every count: the wait also ends 300 ms after the
    /// counts are complete, back to 0 from <paramref name="peak"/>. A lost
    /// count keeps them incomplete, and the wait then runs to 1500 ms of
    /// quiet as before.</summary>
    static (int Count, long Sum, long Peak) Settle(RawInputSink sink, IntPtr device, int expectCount, long peak, int timeoutMs)
    {
        var sw = Stopwatch.StartNew();
        int lastCount = -1;
        long quietSince = sw.ElapsedMilliseconds;
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            var (n, s, pk) = Totals(sink, device);
            if (n != lastCount) { lastCount = n; quietSince = sw.ElapsedMilliseconds; }
            bool complete = n >= expectCount || (s == 0 && pk == peak);
            if (complete && sw.ElapsedMilliseconds - quietSince > 300) break;
            if (sw.ElapsedMilliseconds - quietSince > 1500) break;
            Thread.Sleep(20);
        }
        return Totals(sink, device);
    }

    static (int Count, long Sum, long Peak) Totals(RawInputSink sink, IntPtr device)
    {
        long sum = 0, peak = 0; int count = 0;
        foreach (var m in sink.Mice.Where(m => m.Device == device))
        {
            sum += m.X; count++;
            peak = Math.Max(peak, sum);
        }
        return (count, sum, peak);
    }

    static int Main()
    {
        Console.WriteLine("=== Keyboards and mice through Raw Input (issue #67) ===");
        // --tally-selftest checks section C's count on made-up messages, with
        // no device. --four-mice runs sections A to C alone, and --noise or
        // --noise-abs moves a fifth mouse all through C. --dispose-key N runs
        // J's dispose case alone N times.
        if (Environment.GetCommandLineArgs().Contains("--tally-selftest")) return TallySelfTest();
        s_noise = Environment.GetCommandLineArgs().Contains("--noise");
        s_noiseAbs = Environment.GetCommandLineArgs().Contains("--noise-abs");
        bool fourOnly = Environment.GetCommandLineArgs().Contains("--four-mice");
        // The --hold-diag child runs beside its own parent, which holds
        // HIDMaestro state.
        string[] argv = Environment.GetCommandLineArgs();
        // --typing-guard makes and disposes devices of its own only, so it
        // runs beside another program too.
        string? consumer = argv.Contains("--hold-child") || argv.Contains("--exit-child") || argv.Contains("--held-shift-child") || argv.Contains("--typing-guard")
            ? null : FindLiveSdkConsumer();
        if (consumer != null)
        {
            Console.WriteLine($"  [SKIP] {consumer} is running and shares the SDK's devices.");
            return 2;
        }
        int orderAt = Array.IndexOf(argv, "--order"), ackAt = Array.IndexOf(argv, "--dispose-ack");
        if (orderAt > 0 || ackAt > 0 || argv.Contains("--held-shift-child") || argv.Contains("--key-lag"))
        {
            int at = orderAt > 0 ? orderAt : ackAt;
            int count = at > 0 && at + 1 < argv.Length && int.TryParse(argv[at + 1], out int c) ? c : 1;
            using var bctx = new HMContext();
            bctx.LoadDefaultProfiles();
            bctx.InstallDriver();
            return argv.Contains("--key-lag") ? Bench.KeyLag(bctx, 6)
                 : orderAt > 0 ? Bench.Order(bctx, count)
                 : ackAt > 0 ? Bench.DisposeAck(bctx, count)
                 : Bench.HoldShiftChild(bctx);
        }

        // The dropped connections go to the session at the console by
        // themselves.
        int returnsAt = Array.IndexOf(argv, "--return-timing");
        bool drops = argv.Contains("--drop-held");
        if ((drops || returnsAt > 0) && RawInputSink.NoRawInputHere(out _))
            return DropHeld.InUsersSession(string.Join(" ", argv.Skip(1)));

        // Every check here reads Raw Input. Exit 3, which the battery reads as
        // a skip, unlike the running consumer's 2.
        if (RawInputSink.NoRawInputHere(out string why))
        {
            Console.WriteLine($"  [SKIP] {why}.");
            return 3;
        }

        if (argv.Contains("--held-on-kill")) return Bench.HeldOnKill();

        using var ctx = new HMContext();
        ctx.LoadDefaultProfiles();
        ctx.InstallDriver();

        if (returnsAt > 0)
            return DropHeld.ReturnTiming(ctx, returnsAt + 1 < argv.Length && int.TryParse(argv[returnsAt + 1], out int returns) ? returns : 10);
        if (drops)
        {
            DropHeld.Run(ctx, argv.Contains("--pass-button"), Check);
            Console.WriteLine($"=== {s_total - s_failures}/{s_total} checks passed ===");
            return s_failures == 0 ? 0 : 1;
        }

        if (Environment.GetCommandLineArgs().Contains("--typing-guard"))
        {
            TypingGuard.Run(ctx, Check);
            Console.WriteLine($"=== {s_total - s_failures}/{s_total} checks passed ===");
            return s_failures == 0 ? 0 : 1;
        }

        if (Environment.GetCommandLineArgs().Contains("--diag"))
        {
            var p = Custom(0xF0B0, "HIDMaestro Live Mouse", "mouse", new HidDescriptorBuilder().Mouse());
            var beforeD = Names();
            using var one = ctx.CreateController(p, "kbm-live-diag");
            Thread.Sleep(4000);
            Console.WriteLine($"instance {one.IdentityKey}");
            Console.WriteLine("New Raw Input devices:");
            foreach (var d in RawInputSink.Devices().Where(d => !beforeD.Contains(d.Name)))
                Console.WriteLine($"  type {d.Type} {d.Name}");
            Console.WriteLine("All Raw Input devices:");
            foreach (var d in RawInputSink.Devices())
                Console.WriteLine($"  type {d.Type} {RawInputSink.Attributes(d.Name)?.ToString() ?? "(no attributes)"} {d.Name}");
            Console.Out.Flush();
            Thread.Sleep(25000);
            return 0;
        }

        if (Environment.GetCommandLineArgs().Contains("--leds-diag"))
        {
            // When Windows sends a new keyboard its LED state: a timeline of
            // every LED report two keyboards receive, from the first's
            // creation, with the second created 8 s later.
            var clock = Stopwatch.StartNew();
            var p1 = Custom(0xF0B3, "HIDMaestro Live Keyboard", "keyboard", new HidDescriptorBuilder().Keyboard());
            var p2 = Custom(0xF0B5, "HIDMaestro Live Keyboard 2", "keyboard", new HidDescriptorBuilder().Keyboard(reportId: 2));
            var b1 = Names();
            Console.WriteLine($"{clock.ElapsedMilliseconds,6} ms  create keyboard 1");
            using var k1 = ctx.CreateController(p1, "kbm-live-keyboard");
            Console.WriteLine($"{clock.ElapsedMilliseconds,6} ms  created; KeyboardLeds={k1.KeyboardLeds?.ToString() ?? "null"}");
            k1.KeyboardLedsChanged += (_, l) => Console.WriteLine($"{clock.ElapsedMilliseconds,6} ms  keyboard 1 LEDs {l}");
            var l1 = WaitNew(b1, d => d.Type == RawInputSink.RIM_TYPEKEYBOARD && Is(d.Name, Tag(0xBEEF, 0xF0B3)), 1, 15000);
            Console.WriteLine($"{clock.ElapsedMilliseconds,6} ms  Raw Input lists keyboard 1 ({l1.Count})");
            while (clock.ElapsedMilliseconds < 8000) Thread.Sleep(50);
            var b2 = Names();
            Console.WriteLine($"{clock.ElapsedMilliseconds,6} ms  create keyboard 2");
            using var k2 = ctx.CreateController(p2, "kbm-live-keyboard-2");
            Console.WriteLine($"{clock.ElapsedMilliseconds,6} ms  created; KeyboardLeds={k2.KeyboardLeds?.ToString() ?? "null"}");
            foreach (var (k, name) in new[] { (k1, "keyboard 1"), (k2, "keyboard 2") })
            {
                // The ring from its first slot: what the driver published,
                // read or not.
                IntPtr view = HIDMaestro.Internal.SharedMemoryIO.EnsureOutputMapping(k.Index);
                uint seq = 0;
                var data = new byte[256];
                int n = 0;
                while (HIDMaestro.Internal.SharedMemoryIO.TryReadOutputFrame(view, ref seq, out byte src, out byte rid, out int size, data))
                {
                    n++;
                    Console.WriteLine($"{clock.ElapsedMilliseconds,6} ms  {name} ring slot {seq}: source {src} id 0x{rid:X2} [{Convert.ToHexString(data, 0, size)}]");
                }
                if (n == 0) Console.WriteLine($"{clock.ElapsedMilliseconds,6} ms  {name} ring empty (head {System.Runtime.InteropServices.Marshal.ReadInt32(view, 0)})");
            }
            k2.KeyboardLedsChanged += (_, l) => Console.WriteLine($"{clock.ElapsedMilliseconds,6} ms  keyboard 2 LEDs {l}");
            var l2 = WaitNew(b2, d => d.Type == RawInputSink.RIM_TYPEKEYBOARD && Is(d.Name, Tag(0xBEEF, 0xF0B5)), 1, 15000);
            Console.WriteLine($"{clock.ElapsedMilliseconds,6} ms  Raw Input lists keyboard 2 ({l2.Count})");
            while (clock.ElapsedMilliseconds < 16000) Thread.Sleep(50);
            Console.WriteLine($"{clock.ElapsedMilliseconds,6} ms  end; keyboard 1 {k1.KeyboardLeds?.ToString() ?? "null"}, keyboard 2 {k2.KeyboardLeds?.ToString() ?? "null"}");
            return 0;
        }

        if (Environment.GetCommandLineArgs().Contains("--hold-child"))
        {
            // Child of section J: hold F24, mouse button 6 and an absolute
            // pointer at the center of the screen until killed.
            var b0 = Names();
            var k = ctx.CreateController(Custom(0xF0B6, "HIDMaestro Live Hold Keyboard", "keyboard",
                new HidDescriptorBuilder().Keyboard()), "kbm-live-hold");
            var m = ctx.CreateController(Custom(0xF0B8, "HIDMaestro Live Hold Mouse", "mouse",
                new HidDescriptorBuilder().Mouse(reportId: 1).VendorButtons(3, 2)), "kbm-live-hold-mouse");
            var a = ctx.CreateController(Custom(0xF0B9, "HIDMaestro Live Hold Pointer", "mouse",
                new HidDescriptorBuilder().Mouse(absolute: true, wheel: false, pan: false)), "kbm-live-hold-pointer");
            WaitNew(b0, d => d.Type == RawInputSink.RIM_TYPEKEYBOARD && Is(d.Name, Tag(0xBEEF, 0xF0B6)), 1, 15000);
            WaitNew(b0, d => d.Type == RawInputSink.RIM_TYPEHID && Is(d.Name, Tag(0xBEEF, 0xF0B8)), 1, 15000);
            WaitNew(b0, d => d.Type == RawInputSink.RIM_TYPEMOUSE && Is(d.Name, Tag(0xBEEF, 0xF0B9)), 1, 15000);
            Readable(k);
            Readable();
            k.SubmitKeyboard(HMKeyModifiers.None, new[] { HMKey.F24 });
            m.SubmitMouse(new HMMouseState { Buttons = HMMouseButtons.Button6 });
            a.SubmitMouse(new HMMouseState { X = 16384, Y = 16384 });
            Console.WriteLine($"HELD release-on-exit {(k.ReleasesOnConsumerExit ? "on" : "off")} backend {k.Backend}");
            Console.Out.Flush();
            Thread.Sleep(Timeout.Infinite);
            return 0;
        }

        if (Environment.GetCommandLineArgs().Contains("--exit-child"))
        {
            // Child of section J: hold F24 until the parent closes this
            // program's input, then exit with nothing disposed and a thread
            // that still submits the key. With --crash it ends on an
            // unhandled exception instead, on a thread of its own, and opens
            // no error dialog.
            var b0 = Names();
            var k = ctx.CreateController(Custom(0xF0BC, "HIDMaestro Live Exit Keyboard", "keyboard",
                new HidDescriptorBuilder().Keyboard()), "kbm-live-exit");
            WaitNew(b0, d => d.Type == RawInputSink.RIM_TYPEKEYBOARD && Is(d.Name, Tag(0xBEEF, 0xF0BC)), 1, 15000);
            Readable(k);
            var f24 = new[] { HMKey.F24 };
            k.SubmitKeyboard(HMKeyModifiers.None, f24);
            new Thread(() =>
            {
                while (true)
                {
                    k.SubmitKeyboard(HMKeyModifiers.None, f24);
                    Thread.Sleep(1);
                }
            }) { IsBackground = true }.Start();
            Console.WriteLine($"HELD backend {k.Backend}");
            Console.Out.Flush();
            Console.In.ReadToEnd();
            if (Environment.GetCommandLineArgs().Contains("--crash"))
            {
                SetErrorMode(0x8003);
                new Thread(() => throw new InvalidOperationException("S70 ends this child on an unhandled exception")).Start();
                Thread.Sleep(Timeout.Infinite);
            }
            Environment.Exit(0);
        }

        if (Environment.GetCommandLineArgs().Contains("--timing"))
        {
            // Five lives of one mouse: CreateController, until Raw Input
            // lists it, Dispose, until Raw Input drops it.
            var p = Custom(0xF0BA, "HIDMaestro Live Timing Mouse", "mouse", new HidDescriptorBuilder().Mouse());
            string tag = Tag(0xBEEF, 0xF0BA);
            for (int life = 1; life <= 5; life++)
            {
                var b0 = Names();
                var sw = Stopwatch.StartNew();
                var m = ctx.CreateController(p, "kbm-live-timing");
                long create = sw.ElapsedMilliseconds;
                while (sw.ElapsedMilliseconds < 15000 && !RawInputSink.Devices().Any(d => !b0.Contains(d.Name) && Is(d.Name, tag))) Thread.Sleep(5);
                long listed = sw.ElapsedMilliseconds;
                sw.Restart();
                m.Dispose();
                long dispose = sw.ElapsedMilliseconds;
                while (sw.ElapsedMilliseconds < 15000 && RawInputSink.Devices().Any(d => Is(d.Name, tag))) Thread.Sleep(5);
                Console.WriteLine($"life {life}: CreateController {create} ms, listed at {listed} ms, Dispose {dispose} ms, gone at {sw.ElapsedMilliseconds} ms");
            }
            return 0;
        }

        if (Environment.GetCommandLineArgs().Contains("--ready-timing"))
            return ReadyTiming(ctx);

        int dk = Array.IndexOf(Environment.GetCommandLineArgs(), "--dispose-key");
        int rk = Array.IndexOf(Environment.GetCommandLineArgs(), "--release-key");
        if (dk > 0 || rk > 0)
        {
            // Section J's dispose case alone, N times (1 by default), each
            // case's attempts printed. --release-key runs the same sequence
            // with F24 released by a report and no removal.
            string[] a = Environment.GetCommandLineArgs();
            int at = dk > 0 ? dk : rk;
            int cases = at + 1 < a.Length && int.TryParse(a[at + 1], out int n) ? n : 1;
            using var dsink = new RawInputSink(true, (0x01, 0x06));
            int passed = 0;
            using (var control = ControlKeyboard(ctx, out IntPtr cd))
            {
                if (cd == IntPtr.Zero) { Console.WriteLine("  Raw Input did not list the control keyboard"); return 1; }
                for (int i = 1; i <= cases; i++)
                {
                    var r = DisposeWithKeyHeld(ctx, dsink, control, cd, remove: dk > 0);
                    if (r.Up && r.Control) passed++;
                    Console.WriteLine($"  case {i}: {(r.Up && r.Control ? "PASS" : "FAIL")}, {r.Detail}");
                }
            }
            WaitGone(Tag(0xBEEF, 0xF0BB), 10000);
            Console.WriteLine($"=== {passed}/{cases} cases passed ===");
            return passed == cases ? 0 : 1;
        }

        int ac = Array.IndexOf(Environment.GetCommandLineArgs(), "--after-catalog");
        if (ac > 0)
        {
            // Section H and then J's dispose case, N times (1 by default): the
            // order in which the case lost input on October 26.
            string[] a = Environment.GetCommandLineArgs();
            int cases = ac + 1 < a.Length && int.TryParse(a[ac + 1], out int n) ? n : 1;
            using var hsink = new RawInputSink(true, (0x01, 0x06));
            int clean = 0;
            for (int i = 1; i <= cases; i++)
            {
                Catalog(ctx);
                using (var control = ControlKeyboard(ctx, out IntPtr cd))
                {
                    if (cd == IntPtr.Zero) { Console.WriteLine("  Raw Input did not list the control keyboard"); return 1; }
                    var r = DisposeWithKeyHeld(ctx, hsink, control, cd);
                    if (r.Up && r.Control && r.Attempts == 1) clean++;
                    Console.WriteLine($"  case {i}: {(r.Up && r.Control ? "PASS" : "FAIL")}, {r.Detail}");
                }
                WaitGone(Tag(0xBEEF, 0xF0BB), 10000);
            }
            Console.WriteLine($"=== {clean}/{cases} cases passed on their first attempt ===");
            return 0;
        }

        int kd = Array.IndexOf(Environment.GetCommandLineArgs(), "--key-diag");
        if (kd > 0 && kd + 1 < Environment.GetCommandLineArgs().Length)
        {
            // F24 make and break on a catalog keyboard, as Raw Input sees it.
            string id = Environment.GetCommandLineArgs()[kd + 1];
            var p = ctx.GetProfile(id) ?? throw new ArgumentException(id);
            using var ksink = new RawInputSink((0x01, 0x06));
            var b0 = Names();
            using var k = ctx.CreateController(p, "kbm-live-key");
            var dev = WaitNew(b0, d => d.Type == RawInputSink.RIM_TYPEKEYBOARD && Is(d.Name, Tag(p.VendorId, p.ProductId)), 1, 15000);
            Console.WriteLine($"Raw Input keyboards: {dev.Count}");
            Thread.Sleep(1000);
            ksink.Clear();
            k.SubmitKeyboard(HMKeyModifiers.None, new[] { HMKey.F24 });
            k.SubmitKeyboard(HMKeyModifiers.None, ReadOnlySpan<HMKey>.Empty);
            Thread.Sleep(500);
            var keys = ksink.Keys.Where(x => dev.Count == 1 && x.Device == dev[0].Handle).ToList();
            Console.WriteLine($"F24: {string.Join(", ", keys.Select(x => $"vk 0x{x.VKey:X2} flags {x.Flags}"))}{(keys.Count == 0 ? "no key message" : "")}");
            return 0;
        }

        int wd = Array.IndexOf(Environment.GetCommandLineArgs(), "--wheel-diag");
        if (wd > 0 && wd + 1 < Environment.GetCommandLineArgs().Length)
        {
            // What Windows sets on a mouse whose descriptor has a wheel
            // Resolution Multiplier, and what one wheel count becomes.
            string id = Environment.GetCommandLineArgs()[wd + 1];
            var p = ctx.GetProfile(id) ?? throw new ArgumentException(id);
            using var wsink = new RawInputSink((0x01, 0x02));
            var b0 = Names();
            using var m = ctx.CreateController(p, "kbm-live-wheel");
            var outs = new System.Collections.Concurrent.ConcurrentQueue<string>();
            m.OutputReceived += (_, pkt) => outs.Enqueue($"{pkt.Source} 0x{pkt.ReportId:X2} [{Convert.ToHexString(pkt.Data.Span)}]");
            var dev = WaitNew(b0, d => d.Type == RawInputSink.RIM_TYPEMOUSE && Is(d.Name, Tag(p.VendorId, p.ProductId)), 1, 15000);
            Console.WriteLine($"Raw Input mice: {dev.Count}");
            Thread.Sleep(1500);
            IntPtr view = HIDMaestro.Internal.SharedMemoryIO.EnsureOutputMapping(m.Index);
            uint seq = 0; var data = new byte[256];
            while (HIDMaestro.Internal.SharedMemoryIO.TryReadOutputFrame(view, ref seq, out byte src, out byte rid, out int size, data))
                Console.WriteLine($"ring slot {seq}: source {src} id 0x{rid:X2} [{Convert.ToHexString(data, 0, size)}]");
            foreach (int w in new[] { 1, -1, 4, -4 })
            {
                wsink.Clear();
                m.SubmitMouse(new HMMouseState { Wheel = w });
                Thread.Sleep(300);
                var ev = wsink.Mice.Where(x => dev.Count == 1 && x.Device == dev[0].Handle && (x.ButtonFlags & 0x0400) != 0).ToList();
                Console.WriteLine($"Wheel {w,2}: {string.Join(", ", ev.Select(x => $"delta {x.ButtonData}"))}{(ev.Count == 0 ? "no wheel message" : "")}");
            }
            foreach (var (mx, my) in new[] { (10, -5), (-10, 5), (300, 0), (-300, 0) })
            {
                wsink.Clear();
                m.SubmitMouse(new HMMouseState { X = mx, Y = my });
                Thread.Sleep(300);
                var ev = wsink.Mice.Where(x => dev.Count == 1 && x.Device == dev[0].Handle).ToList();
                Console.WriteLine($"Move {mx},{my}: sum {ev.Sum(x => x.X)},{ev.Sum(x => x.Y)} in {ev.Count} messages");
            }
            return 0;
        }

        if (argv.Contains("--owner-exit"))
        {
            // Section J's killed consumer alone.
            using var osink = new RawInputSink(true, (0x01, 0x02), (0x01, 0x06), (0xFF00, 0x01), (0x0C, 0x01));
            OwnerExit(ctx, osink);
            Console.WriteLine($"\n=== {s_total - s_failures}/{s_total} checks passed ===");
            return s_failures == 0 ? 0 : 1;
        }

        using var sink = new RawInputSink(true, (0x01, 0x02), (0x01, 0x06), (0xFF00, 0x01), (0x0C, 0x01));

        // Every check below reads input through Raw Input, which a program
        // that holds the keyboard and mouse keeps from this one. Mouse
        // Without Borders holds both while it drives its other computer,
        // and takes them when the cursor crosses a screen edge, so the
        // cursor stays in a square at the primary screen's center for the
        // whole run. Raw Input reports every count whatever the clip. Each
        // input section starts once a key of the control keyboard reaches
        // Raw Input. B to D move the real cursor, which goes back where it
        // was at the end.
        bool haveCursor = GetCursorPos(out POINT cursor);
        int cx = GetSystemMetrics(0) / 2, cy = GetSystemMetrics(1) / 2;
        s_square = new RECT { Left = cx - 100, Top = cy - 100, Right = cx + 100, Bottom = cy + 100 };
        SetCursorPos(cx, cy);
        ClipCursor(ref s_square);
        try
        {
            s_control = ControlKeyboard(ctx, out s_controlDevice);
            Check("Raw Input lists the control keyboard", s_controlDevice != IntPtr.Zero);
            Reach(sink, "A to C");
            FourMiceSections(ctx, sink);
            if (!fourOnly)
            {
                Reach(sink, "D");
                Absolute(ctx, sink);
                Reach(sink, "E");
                ExtraButtons(ctx, sink);
                Reach(sink, "F");
                Keyboard(ctx, sink);
                Consumer(ctx, sink);
                OutputSplit(ctx);
                Catalog(ctx);
                Reach(sink, "K");
                TypingGuard.Run(ctx, Check);
                Reach(sink, "J");
                OwnerExit(ctx, sink);
            }
        }
        catch (Exception ex)
        {
            Check("the probe ran without throwing", false, ex.ToString());
        }
        finally
        {
            ClipCursor(IntPtr.Zero);
            if (haveCursor) SetCursorPos(cursor.X, cursor.Y);
            // J's cleanup has removed the control keyboard's device by now.
            try { s_control?.Dispose(); }
            catch (Exception ex) { Check("the control keyboard disposes", false, ex.Message); }
            WaitGone(Tag(0xBEEF, 0xF0BB), 10000);
        }

        Console.WriteLine($"\n=== {s_total - s_failures}/{s_total} checks passed ===");
        return s_failures == 0 ? 0 : 1;
    }

    // ── A, B and C ───────────────────────────────────────────────────────

    /// <summary>The square the cursor stays in for the run, the control
    /// keyboard, and its Raw Input handle (zero when Raw Input does not list
    /// it).</summary>
    static RECT s_square;
    static HMController? s_control;
    static IntPtr s_controlDevice;

    /// <summary>Waits until keyboard input reaches this program before an
    /// input section: the control keyboard presses F22 once a second until
    /// Raw Input brings it, for up to five minutes. A program that holds the
    /// keyboard, or a secure desktop, keeps it away until then. The cursor's
    /// square is set again first, since Windows drops a clip on some desktop
    /// changes.</summary>
    static void Reach(RawInputSink sink, string section)
    {
        ClipCursor(ref s_square);
        if (s_control == null || s_controlDevice == IntPtr.Zero) return;
        var sw = Stopwatch.StartNew();
        while (true)
        {
            long t = Stopwatch.GetTimestamp();
            Press(s_control, HMKey.F22);
            var w = Stopwatch.StartNew();
            bool arrived = false;
            while (w.ElapsedMilliseconds < 1000 && !(arrived = sink.Keys.Any(k => k.Device == s_controlDevice && k.VKey == 0x85 && (k.Flags & 1) == 0 && k.Ticks >= t)))
                Thread.Sleep(5);
            if (arrived) break;
            if (sw.Elapsed.TotalMinutes >= 5)
            {
                Check($"keyboard input reaches this program before section {section}", false,
                      $"F22 of the control keyboard did not reach Raw Input in 5 min; this program's hook saw it {(sink.HookKeys.Any(k => k.VKey == 0x85 && k.Ticks >= t) ? "arrive" : "not arrive")}");
                return;
            }
        }
        if (sw.ElapsedMilliseconds >= 1000)
            Console.WriteLine($"  [INFO] keyboard input reached this program after {sw.Elapsed.TotalSeconds:F0} s, and section {section} started then");
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern int GetSystemMetrics(int index);
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool ClipCursor(ref RECT r);
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool ClipCursor(IntPtr none);
    struct RECT { public int Left, Top, Right, Bottom; }

    static void FourMiceSections(HMContext ctx, RawInputSink sink)
    {
        Console.WriteLine("\n== A. Four mice, one VID and PID, four identity keys ==");
        var profile = Custom(0xF0B0, "HIDMaestro Live Mouse", "mouse", new HidDescriptorBuilder().Mouse());
        string tag = Tag(0xBEEF, 0xF0B0);
        string[] keys = { "kbm-live-mouse-1", "kbm-live-mouse-2", "kbm-live-mouse-3", "kbm-live-mouse-4" };

        var before = Names();
        var pads = keys.Select(k => ctx.CreateController(profile, k)).ToList();
        var mice = WaitNew(before, d => d.Type == RawInputSink.RIM_TYPEMOUSE && Is(d.Name, tag), 4, 15000);
        Check("Raw Input lists four new mice", mice.Count == 4, $"{mice.Count}");
        Check("each with its own device path", mice.Select(m => m.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() == 4);
        var pathByKey = new Dictionary<string, string>();
        for (int i = 0; i < pads.Count; i++)
        {
            var h = Owner(sink, pads[i], mice.Select(m => m.Handle));
            pathByKey[keys[i]] = mice.FirstOrDefault(m => m.Handle == h).Name ?? "";
        }
        Check("each controller drives one of them", pathByKey.Values.Where(v => v.Length > 0).Distinct().Count() == 4);

        Console.WriteLine("\n== B. 600 one-count movements as fast as SubmitMouse returns ==");
        var first = pads[0];
        var dev = mice.First(m => m.Name == pathByKey[keys[0]]).Handle;
        Thread.Sleep(200);
        sink.Clear();
        var sw = Stopwatch.StartNew();
        for (int i = 0; i < 300; i++) first.SubmitMouse(new HMMouseState { X = 1 });
        for (int i = 0; i < 300; i++) first.SubmitMouse(new HMMouseState { X = -1 });
        sw.Stop();
        var (count, sum, peak) = Settle(sink, dev, 600, 300, 8000);
        Console.WriteLine($"  sent in {sw.ElapsedMilliseconds} ms ({600_000.0 / Math.Max(1, sw.ElapsedMilliseconds):F0} reports/s), DeliversEveryReport={first.DeliversEveryReport}");
        Console.WriteLine($"  Raw Input delivered {count} messages; Windows merges consecutive moves (RAWMOUSE has MOUSE_MOVE_NOCOALESCE for that reason)");
        Check("the controller delivers every report", first.DeliversEveryReport);
        Check("SubmitMouse paces reports to one per millisecond", sw.ElapsedMilliseconds >= 590, $"{sw.ElapsedMilliseconds} ms");
        Check("every count arrived: 300 out, then 300 back", peak == 300 && sum == 0, $"peak {peak}, sum {sum}");

        Console.WriteLine("\n== C. Four threads, one mouse each, 250 Hz for a second each way ==");
        Thread.Sleep(200);
        var devs = keys.Select(k => mice.First(m => m.Name == pathByKey[k]).Handle).ToArray();
        // --noise moves a fifth, relative mouse through C's first run, and
        // --noise-abs an absolute one through every run, as another pointing
        // device did on the gate run of October 26.
        HMController? noise = !s_noise && !s_noiseAbs ? null
            : ctx.CreateController(s_noiseAbs
                ? Custom(0xF0B2, "HIDMaestro Live Noise Pointer", "mouse",
                         new HidDescriptorBuilder().Mouse(absolute: true, wheel: false, pan: false))
                : profile, "kbm-live-mouse-noise");
        if (noise != null) Thread.Sleep(1000);
        // Raw Input merges a run of relative moves from several mice into one
        // message on one of their devices (seen October 26). Each test
        // mouse's own step (s_fourSteps) splits such a message back into each
        // mouse's reports. A relative mouse outside the test is another
        // matter: its move can land in a test message and a test move in its
        // message, and no count then recovers each mouse's reports. A run
        // during which one moved goes again once it is still. An absolute
        // pointer's moves never merge with relative ones.
        const int CRuns = 5;
        FourTally tally = default;
        bool clean = false;
        int foreign = 0, runs = 0;
        for (int run = 1; run <= CRuns && !clean; run++)
        {
            runs = run;
            WaitStill(sink, devs, 2000, 30000);
            sink.Clear();
            using var noiseStop = new ManualResetEventSlim();
            var noiseThread = noise == null || (!s_noiseAbs && run > 1) ? null : new Thread(() =>
            {
                for (int n = 0; !noiseStop.IsSet; n++)
                    noise!.SubmitMouse(s_noiseAbs
                        ? new HMMouseState { X = 8000 + n % 64 * 200, Y = 8000 + n % 32 * 300 }
                        : new HMMouseState { X = (n & 1) == 0 ? 7 : -7, Y = (n & 2) == 0 ? 5 : -5 });
            });
            noiseThread?.Start();
            RunFour(pads);
            tally = SettleFour(sink, devs, 6000);
            noiseStop.Set();
            noiseThread?.Join();
            foreign = ForeignRelativeMoves(sink, devs);
            clean = foreign == 0;
            Console.WriteLine($"  run {run}: {sink.Mice.Count(m => devs.Contains(m.Device))} messages from the four mice, " +
                              $"{tally.Mixed} of them merged by Windows from several mice; {foreign} relative moves of other mice" +
                              (clean ? "" : ", so C runs again"));
        }
        noise?.Dispose();
        Check("a run of C with no relative mouse outside the test moving", clean, $"{foreign} such moves in run {runs} of up to {CRuns}");
        if (clean)
        {
            for (int i = 0; i < 4; i++)
                Check($"mouse {i + 1}: every report arrived, 250 out and 250 back", tally.Out[i] == 250 && tally.Back[i] == 250,
                      $"{tally.Out[i]} out, {tally.Back[i]} back");
            Check("every message carries a report of the mouse it arrived on", tally.Misrouted == 0 && tally.Bad == 0,
                  $"{tally.Misrouted} without one, {tally.Bad} that no step sizes make");
            if (tally.Out.Any(n => n != 250) || tally.Back.Any(n => n != 250) || tally.Misrouted != 0 || tally.Bad != 0)
                for (int i = 0; i < 4; i++)
                    Console.WriteLine($"    mouse {i + 1} messages (X,Y): " + Runs2(sink.Mice.Where(m => m.Device == devs[i]).Select(m => (m.X, m.Y))));
        }

        Console.WriteLine("\n== A, again: the same keys in reverse order ==");
        foreach (var p in pads) p.Dispose();
        WaitGone(tag, 10000);
        before = Names();
        var again = keys.Reverse().Select(k => (Key: k, Pad: ctx.CreateController(profile, k))).ToList();
        var mice2 = WaitNew(before, d => d.Type == RawInputSink.RIM_TYPEMOUSE && Is(d.Name, tag), 4, 15000);
        int same = 0;
        foreach (var (k, p) in again)
        {
            var h = Owner(sink, p, mice2.Select(m => m.Handle));
            string path = mice2.FirstOrDefault(m => m.Handle == h).Name ?? "";
            if (string.Equals(path, pathByKey[k], StringComparison.OrdinalIgnoreCase)) same++;
        }
        Check("each identity key brings back its own device path", same == 4, $"{same} of 4");
        foreach (var (_, p) in again) p.Dispose();
        WaitGone(tag, 10000);
    }

    static void WaitGone(string tag, int timeoutMs)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs
               && RawInputSink.Devices().Any(d => Is(d.Name, tag)))
            Thread.Sleep(100);
    }

    // ── D ────────────────────────────────────────────────────────────────

    static void Absolute(HMContext ctx, RawInputSink sink)
    {
        Console.WriteLine("\n== D. An absolute mouse ==");
        var profile = Custom(0xF0B1, "HIDMaestro Live Absolute Mouse", "mouse",
                             new HidDescriptorBuilder().Mouse(absolute: true, wheel: false, pan: false));
        string tag = Tag(0xBEEF, 0xF0B1);
        var before = Names();
        using var pad = ctx.CreateController(profile, "kbm-live-absolute");
        var dev = WaitNew(before, d => d.Type == RawInputSink.RIM_TYPEMOUSE && Is(d.Name, tag), 1, 15000);
        Check("Raw Input lists it as a mouse", dev.Count == 1);
        if (dev.Count == 1)
        {
            Readable();
            sink.Clear();
            pad.SubmitMouse(new HMMouseState { X = 16384, Y = 16384 });
            var sw = Stopwatch.StartNew();
            RawInputSink.Mouse? m = null;
            while (sw.ElapsedMilliseconds < HangMs && m == null)
            {
                m = sink.Mice.FirstOrDefault(x => x.Device == dev[0].Handle);
                Thread.Sleep(20);
            }
            Check("the report arrives flagged MOUSE_MOVE_ABSOLUTE", m != null && (m.Flags & 0x01) != 0, m == null ? "none" : $"flags 0x{m.Flags:X}");
            Check("at the middle of the 0-65535 range", m != null && Math.Abs(m.X - 32768) < 64 && Math.Abs(m.Y - 32768) < 64,
                  m == null ? "" : $"{m.X}, {m.Y}");
        }
        pad.Dispose();
        WaitGone(tag, 10000);
    }

    // ── E ────────────────────────────────────────────────────────────────

    static void ExtraButtons(HMContext ctx, RawInputSink sink)
    {
        Console.WriteLine("\n== E. Buttons past five ==");
        var profile = Custom(0xF0B2, "HIDMaestro Live Eight-Button Mouse", "mouse",
                             new HidDescriptorBuilder().Mouse(reportId: 1).VendorButtons(3, 2));
        string tag = Tag(0xBEEF, 0xF0B2);
        var before = Names();
        using var pad = ctx.CreateController(profile, "kbm-live-buttons");
        // Windows enumerates the two collections on their own, so each one
        // is waited for: the vendor one can arrive before the mouse.
        var vendor = WaitNew(before, d => d.Type == RawInputSink.RIM_TYPEHID && Is(d.Name, tag), 1, 15000);
        var mouse = WaitNew(before, d => d.Type == RawInputSink.RIM_TYPEMOUSE && Is(d.Name, tag), 1, 15000);
        Check("the mouse collection is a Raw Input mouse", mouse.Count == 1);
        Check("the vendor collection is a Raw Input HID device of its own", vendor.Count == 1);
        if (vendor.Count == 1)
        {
            Readable();
            sink.Clear();
            pad.SubmitMouse(new HMMouseState { Buttons = HMMouseButtons.Button6 | HMMouseButtons.Button8 });
            pad.SubmitMouse(new HMMouseState());
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < HangMs && sink.Reports.Count(r => r.Device == vendor[0].Handle) < 2) Thread.Sleep(20);
            var reports = sink.Reports.Where(r => r.Device == vendor[0].Handle).Select(r => Convert.ToHexString(r.Report)).ToList();
            Check("buttons 6 and 8 arrive as report 2, 0x05, then the release",
                  reports.Count >= 2 && reports[0] == "0205" && reports[^1] == "0200", string.Join(",", reports));
        }
        pad.Dispose();
        WaitGone(tag, 10000);
    }

    // ── F ────────────────────────────────────────────────────────────────

    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern short GetKeyState(int vk);
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    struct POINT { public int X, Y; }
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool GetCursorPos(out POINT p);
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool SetCursorPos(int x, int y);
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern short GetAsyncKeyState(int vk);
    const int VK_SCROLL = 0x91, VK_NUMLOCK = 0x90, VK_CAPITAL = 0x14;
    static bool ScrollLockOn() => (GetKeyState(VK_SCROLL) & 1) != 0;

    /// <summary>The modifiers Windows holds down on this desktop, from any
    /// keyboard, a removed one included.</summary>
    static HMKeyModifiers HeldModifiers()
    {
        (int Vk, HMKeyModifiers Mod)[] map =
        {
            (0xA2, HMKeyModifiers.LeftControl), (0xA0, HMKeyModifiers.LeftShift), (0xA4, HMKeyModifiers.LeftAlt), (0x5B, HMKeyModifiers.LeftGui),
            (0xA3, HMKeyModifiers.RightControl), (0xA1, HMKeyModifiers.RightShift), (0xA5, HMKeyModifiers.RightAlt), (0x5C, HMKeyModifiers.RightGui),
        };
        var held = HMKeyModifiers.None;
        foreach (var (vk, mod) in map)
            if ((GetAsyncKeyState(vk) & 0x8000) != 0) held |= mod;
        return held;
    }

    /// <summary>Every virtual key Windows holds down on this desktop.</summary>
    static string HeldKeys()
    {
        var down = new List<string>();
        for (int vk = 1; vk < 256; vk++)
            if ((GetAsyncKeyState(vk) & 0x8000) != 0) down.Add($"0x{vk:X2}");
        return down.Count == 0 ? "none" : string.Join(" ", down);
    }

    /// <summary>The lock LEDs Windows holds right now.</summary>
    static HMKeyboardLeds LockState() =>
        ((GetKeyState(VK_NUMLOCK) & 1) != 0 ? HMKeyboardLeds.NumLock : 0)
        | ((GetKeyState(VK_CAPITAL) & 1) != 0 ? HMKeyboardLeds.CapsLock : 0)
        | ((GetKeyState(VK_SCROLL) & 1) != 0 ? HMKeyboardLeds.ScrollLock : 0);

    /// <summary>Wait for an LED report whose Scroll Lock bit is <paramref name="on"/>.</summary>
    static bool WaitLeds(System.Collections.Concurrent.ConcurrentQueue<HMKeyboardLeds> q, bool on, int timeoutMs)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (q.Any(l => l.HasFlag(HMKeyboardLeds.ScrollLock) == on)) return true;
            Thread.Sleep(20);
        }
        return false;
    }

    static void PressScrollLock(HMController pad)
    {
        pad.SubmitKeyboard(HMKeyModifiers.None, new[] { HMKey.ScrollLock });
        pad.SubmitKeyboard(HMKeyModifiers.None, ReadOnlySpan<HMKey>.Empty);
    }

    sealed class Watched
    {
        public readonly System.Collections.Concurrent.ConcurrentQueue<HMKeyboardLeds> Leds = new();
        public readonly System.Collections.Concurrent.ConcurrentQueue<string> Outputs = new();
        public void Attach(HMController c)
        {
            c.KeyboardLedsChanged += (_, l) => Leds.Enqueue(l);
            c.OutputReceived += (_, pkt) => Outputs.Enqueue($"{pkt.Source} 0x{pkt.ReportId:X2} [{Convert.ToHexString(pkt.Data.Span)}]");
        }
        public void Clear()
        {
            while (Leds.TryDequeue(out _)) { }
            while (Outputs.TryDequeue(out _)) { }
        }
        public string Seen => Outputs.IsEmpty ? "no output report" : string.Join("; ", Outputs);
    }

    static void Keyboard(HMContext ctx, RawInputSink sink)
    {
        Console.WriteLine("\n== F. Keyboards, one without report IDs and one with Report ID 2 ==");
        var p1 = Custom(0xF0B3, "HIDMaestro Live Keyboard", "keyboard", new HidDescriptorBuilder().Keyboard());
        var p2 = Custom(0xF0B5, "HIDMaestro Live Keyboard 2", "keyboard", new HidDescriptorBuilder().Keyboard(reportId: 2));
        string tag1 = Tag(0xBEEF, 0xF0B3), tag2 = Tag(0xBEEF, 0xF0B5);
        var before = Names();
        var w1 = new Watched();
        var w2 = new Watched();
        using var k1 = ctx.CreateController(p1, "kbm-live-keyboard");
        w1.Attach(k1);
        using var k2 = ctx.CreateController(p2, "kbm-live-keyboard-2");
        w2.Attach(k2);
        var dev1 = WaitNew(before, d => d.Type == RawInputSink.RIM_TYPEKEYBOARD && Is(d.Name, tag1), 1, 15000);
        var dev2 = WaitNew(before, d => d.Type == RawInputSink.RIM_TYPEKEYBOARD && Is(d.Name, tag2), 1, 15000);
        Check("Raw Input lists both as keyboards", dev1.Count == 1 && dev2.Count == 1, $"{dev1.Count}, {dev2.Count}");
        if (dev1.Count == 1 && dev2.Count == 1)
        {
            Readable(k1, k2);
            sink.Clear();
            k1.SubmitKeyboard(HMKeyModifiers.None, new[] { HMKey.F24 });
            k1.SubmitKeyboard(HMKeyModifiers.None, ReadOnlySpan<HMKey>.Empty);
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < HangMs && !sink.Keys.Any(k => k.Device == dev1[0].Handle && (k.Flags & 1) == 1)) Thread.Sleep(20);
            var keys = sink.Keys.Where(k => k.Device == dev1[0].Handle).ToList();
            // Windows repeats a held key after the keyboard delay, 250 ms at
            // the shortest. When other work holds this thread that long
            // between the two submits, the make repeats before the break,
            // and those repeats pass. No make, no break, a break before a
            // make or another key still fails.
            Check("F24 arrives as make then break (VK_F24)",
                  keys.Count >= 2 && keys.All(k => k.VKey == 0x87) && keys.Take(keys.Count - 1).All(k => (k.Flags & 1) == 0)
                  && (keys[^1].Flags & 1) == 1,
                  string.Join(", ", keys.Select(k => $"vk 0x{k.VKey:X2} flags {k.Flags}")));

            // Windows sends each keyboard the lock state as it arrives,
            // before CreateController returns.
            var held = LockState();
            Check($"each keyboard holds the state Windows sent it on arrival ({held})",
                  k1.KeyboardLeds == held && k2.KeyboardLeds == held,
                  $"{k1.KeyboardLeds?.ToString() ?? "null"}, {k2.KeyboardLeds?.ToString() ?? "null"}");

            // A key a keyboard left down when its program ended stays down
            // for every keyboard, and with Ctrl down Scroll Lock reads as
            // Break and toggles nothing. Keyboard 1 lets go of the modifiers
            // Windows holds, as a key-up from any keyboard does.
            string keysBefore = HeldKeys();
            var stale = HeldModifiers();
            if (stale != HMKeyModifiers.None)
            {
                k1.SubmitKeyboard(stale, ReadOnlySpan<HMKey>.Empty);
                k1.SubmitKeyboard(HMKeyModifiers.None, ReadOnlySpan<HMKey>.Empty);
                var mw = Stopwatch.StartNew();
                while (mw.ElapsedMilliseconds < 2000 && HeldModifiers() != HMKeyModifiers.None) Thread.Sleep(20);
            }
            Check("Windows holds no modifier down before the Scroll Lock press",
                  HeldModifiers() == HMKeyModifiers.None,
                  stale == HMKeyModifiers.None ? $"keys down: {keysBefore}"
                      : $"keys down: {keysBefore}, {stale} let go, {HeldModifiers()} still down");

            // Scroll Lock pressed on keyboard 1: Windows toggles the lock and
            // sends the new state to every keyboard. Pressed twice, so the
            // state ends where it began.
            bool initial = ScrollLockOn();
            w1.Clear();
            w2.Clear();
            PressScrollLock(k1);
            bool got1 = WaitLeds(w1.Leds, !initial, HangMs), got2 = WaitLeds(w2.Leds, !initial, HangMs);
            var want = held ^ HMKeyboardLeds.ScrollLock;
            Check($"Scroll Lock {(initial ? "off" : "on")}: the keyboard without report IDs reads {want}",
                  got1 && k1.KeyboardLeds == want, w1.Seen);
            Check($"Scroll Lock {(initial ? "off" : "on")}: the keyboard with Report ID 2 reads {want}",
                  got2 && k2.KeyboardLeds == want, w2.Seen);

            // A first press that brought no LED report toggled nothing, so a
            // second one would leave the lock toggled. It is not sent, and
            // the run does not wait out three more bounds.
            if (got1 || got2)
            {
                w1.Clear();
                w2.Clear();
                PressScrollLock(k1);
                bool back1 = WaitLeds(w1.Leds, initial, HangMs), back2 = WaitLeds(w2.Leds, initial, HangMs);
                var rw = Stopwatch.StartNew();
                while (rw.ElapsedMilliseconds < HangMs && ScrollLockOn() != initial) Thread.Sleep(20);
                Check($"pressing it again restores Scroll Lock {(initial ? "on" : "off")} on both",
                      back1 && back2 && ScrollLockOn() == initial && k1.KeyboardLeds == held && k2.KeyboardLeds == held,
                      $"{w1.Seen} | {w2.Seen}");
            }
            else
                Check($"pressing it again restores Scroll Lock {(initial ? "on" : "off")} on both", false,
                      $"not pressed: the first press brought neither keyboard an LED report, keys down: {HeldKeys()}");
        }
        k1.Dispose();
        k2.Dispose();
        WaitGone(tag1, 10000);
        WaitGone(tag2, 10000);
    }

    // ── G ────────────────────────────────────────────────────────────────

    static void Consumer(HMContext ctx, RawInputSink sink)
    {
        Console.WriteLine("\n== G. Consumer controls ==");
        var profile = Custom(0xF0B4, "HIDMaestro Live Consumer Control", "keyboard", new HidDescriptorBuilder().ConsumerControl());
        string tag = Tag(0xBEEF, 0xF0B4);
        var before = Names();
        using var pad = ctx.CreateController(profile, "kbm-live-consumer");
        var dev = WaitNew(before, d => d.Type == RawInputSink.RIM_TYPEHID && Is(d.Name, tag), 1, 15000);
        Check("Raw Input lists the consumer collection", dev.Count == 1);
        if (dev.Count == 1)
        {
            Readable();
            sink.Clear();
            // 0x0069 Red Menu Button: a usage Windows binds to nothing.
            pad.SubmitConsumer(new ushort[] { 0x0069 });
            pad.SubmitConsumer(ReadOnlySpan<ushort>.Empty);
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < HangMs && sink.Reports.Count(r => r.Device == dev[0].Handle) < 2) Thread.Sleep(20);
            var reports = sink.Reports.Where(r => r.Device == dev[0].Handle).Select(r => Convert.ToHexString(r.Report)).ToList();
            // Raw Input's RAWHID report starts with the report ID, 0 here.
            Check("usage 0x0069 arrives, then the release", reports.Count == 2 && reports[0] == "006900" && reports[1] == "000000",
                  string.Join(",", reports));
        }
        pad.Dispose();
        WaitGone(tag, 10000);
    }

    // ── I ────────────────────────────────────────────────────────────────

    /// <summary>A vendor collection with one 8-byte input, output and
    /// feature report, with Report ID <paramref name="reportId"/> or none.</summary>
    static byte[] VendorDescriptor(byte reportId)
    {
        var d = new List<byte> { 0x06, 0x00, 0xFF, 0x09, 0x01, 0xA1, 0x01 };
        if (reportId != 0) d.AddRange(new byte[] { 0x85, reportId });
        d.AddRange(new byte[]
        {
            0x15, 0x00, 0x26, 0xFF, 0x00, 0x75, 0x08, 0x95, 0x08,
            0x09, 0x02, 0x81, 0x02,     // Input
            0x09, 0x03, 0x91, 0x02,     // Output
            0x09, 0x04, 0xB1, 0x02,     // Feature
            0xC0,
        });
        return d.ToArray();
    }

    static void OutputSplit(HMContext ctx)
    {
        Console.WriteLine("\n== I. How an output or feature report reaches OutputReceived ==");
        // 0x21 first: clear of the PID report IDs the driver acts on.
        byte[] body = { 0x21, 0x22, 0x23, 0x24, 0x25, 0x26, 0x27, 0x28 };
        foreach (byte rid in new byte[] { 0, 5 })
        {
            ushort pid = (ushort)(0xF0C0 + rid);
            var profile = new HMProfileBuilder().Id($"kbm-live-{pid:x4}").Name($"HIDMaestro Live Vendor {rid}").Vendor("HIDMaestro")
                .Vid(0xBEEF).Pid(pid).ProductString($"HIDMaestro Live Vendor {rid}").ManufacturerString("HIDMaestro")
                .Type("other").Connection("usb").Descriptor(VendorDescriptor(rid)).InputReportSize(8 + (rid != 0 ? 1 : 0)).Build();
            string tag = Tag(0xBEEF, pid);
            var before = Names();
            var got = new System.Collections.Concurrent.ConcurrentQueue<HMOutputPacket>();
            using (var pad = ctx.CreateController(profile, $"kbm-live-vendor-{rid}"))
            {
                pad.OutputReceived += (_, pkt) => got.Enqueue(new HMOutputPacket(pkt.Source, pkt.ReportId, pkt.Data.ToArray(), pkt.SeqNo));
                var dev = WaitNew(before, d => d.Type == RawInputSink.RIM_TYPEHID && Is(d.Name, tag), 1, 15000);
                if (dev.Count != 1) { Check($"Report ID {rid}: the vendor collection appears", false); continue; }
                Thread.Sleep(500);
                IntPtr h = RawInputSink.OpenReadWrite(dev[0].Name);
                if (h == new IntPtr(-1)) { Check($"Report ID {rid}: the vendor collection opens for writing", false); continue; }
                try
                {
                    // What an application hands Windows: the Report ID
                    // first, 0 when the descriptor declares none.
                    var buf = new byte[9];
                    buf[0] = rid;
                    body.CopyTo(buf, 1);
                    var calls = new (string Name, HMOutputSource Source, Func<bool> Call)[]
                    {
                        ("HidD_SetFeature", HMOutputSource.HidFeature, () => RawInputSink.SetFeature(h, buf)),
                        ("HidD_SetOutputReport", HMOutputSource.HidOutput, () => RawInputSink.SetOutputReport(h, buf)),
                        ("WriteFile", HMOutputSource.HidOutput, () => RawInputSink.Write(h, buf)),
                    };
                    // Report ID 0: the device receives the 8 bytes alone, and
                    // the packet carries the first in ReportId.
                    byte wantId = rid != 0 ? rid : body[0];
                    string wantData = Convert.ToHexString(rid != 0 ? body : body[1..]);
                    foreach (var (name, source, call) in calls)
                    {
                        while (got.TryDequeue(out _)) { }
                        bool sent = call();
                        var sw = Stopwatch.StartNew();
                        HMOutputPacket p = default;
                        bool have = false;
                        while (sw.ElapsedMilliseconds < HangMs && !(have = got.TryDequeue(out p))) Thread.Sleep(10);
                        Check($"Report ID {rid}, {name}: ReportId 0x{wantId:X2}, Data {wantData}",
                              sent && have && p.Source == source && p.ReportId == wantId && Convert.ToHexString(p.Data.Span) == wantData,
                              !sent ? "the call failed" : !have ? "no packet" : $"{p.Source} 0x{p.ReportId:X2} {Convert.ToHexString(p.Data.Span)}");
                    }
                }
                finally { RawInputSink.Close(h); }
            }
            WaitGone(tag, 10000);
        }
    }

    // ── J ────────────────────────────────────────────────────────────────

    /// <summary>The dispose case's control: a keyboard of its own, listed by
    /// Raw Input and holding the LED state Windows sends it, or a zero
    /// handle when Raw Input does not list it.</summary>
    static HMController ControlKeyboard(HMContext ctx, out IntPtr device)
    {
        var cp = Custom(0xF0BB, "HIDMaestro Live Control Keyboard", "keyboard", new HidDescriptorBuilder().Keyboard());
        var before = Names();
        var control = ctx.CreateController(cp, "kbm-live-control");
        var cd = WaitNew(before, d => d.Type == RawInputSink.RIM_TYPEKEYBOARD && Is(d.Name, Tag(0xBEEF, 0xF0BB)), 1, 15000);
        device = cd.Count == 1 ? cd[0].Handle : IntPtr.Zero;
        if (device != IntPtr.Zero) Readable(control);
        return control;
    }

    /// <summary>A keyboard with F24 down is disposed, and F24's break must
    /// reach Windows' keyboard input. The witness is this program's own
    /// low-level keyboard hook: Windows calls the newest hook first, so it
    /// sees each key before a program that hooked earlier can hold it from
    /// Raw Input, as Mouse Without Borders holds every key while it drives
    /// its other computer. On October 26 the hook saw every key of seven
    /// attempts over 45 s while Raw Input brought none. The control
    /// keyboard presses F22 just before the Dispose and F23 once it
    /// returns. When the hook sees neither, keyboard input went to another
    /// desktop, such as a secure one, and the case runs again 5 s later, up
    /// to seven times in all. Once the hook sees both, a missing break
    /// fails. With <paramref name="remove"/> false the keyboard releases F24
    /// by a report and stays until the wait ends, the same sequence with no
    /// removal. Each attempt prints when each key reached the hook and Raw
    /// Input, in ms from the F22 press.</summary>
    static (bool Up, bool Control, int Attempts, string Detail) DisposeWithKeyHeld(HMContext ctx, RawInputSink sink,
        HMController control, IntPtr controlDevice, bool remove = true)
    {
        if (!sink.HooksKeyboard) throw new ArgumentException("the dispose case reads the sink's keyboard hook");
        var kp = Custom(0xF0B7, "HIDMaestro Live Dispose Keyboard", "keyboard", new HidDescriptorBuilder().Keyboard());
        string ktag = Tag(0xBEEF, 0xF0B7);
        bool up = false, ctlOk = false;
        int attempt = 0;
        var log = new List<string>();
        while (!ctlOk && attempt < 7)
        {
            if (attempt++ > 0) Thread.Sleep(5000);
            var before = Names();
            var kb = ctx.CreateController(kp, "kbm-live-dispose");
            var kd = WaitNew(before, d => d.Type == RawInputSink.RIM_TYPEKEYBOARD && Is(d.Name, ktag), 1, 15000);
            if (kd.Count != 1)
            {
                kb.Dispose();
                WaitGone(ktag, 10000);
                log.Add($"attempt {attempt}: Raw Input did not list the keyboard");
                return (false, false, attempt, string.Join("; ", log));
            }
            Readable(kb);
            kb.SubmitKeyboard(HMKeyModifiers.None, new[] { HMKey.F24 });
            Thread.Sleep(100);
            sink.Clear();
            long t0 = Stopwatch.GetTimestamp();
            Press(control, HMKey.F22);
            long tGo = Stopwatch.GetTimestamp();
            if (remove) kb.Dispose();
            else kb.SubmitKeyboard(HMKeyModifiers.None, ReadOnlySpan<HMKey>.Empty);
            long tBack = Stopwatch.GetTimestamp();
            Press(control, HMKey.F23);
            // A press waits for the driver's acknowledgement of its make, up
            // to 200 ms, so a press near 200 ms is a frame the driver did not
            // deliver.
            long tF23 = Stopwatch.GetTimestamp();
            // A hook's key carries no device and flags 0x80 on a break. Only
            // the disposed keyboard sends F24, and only the control F22 and F23.
            bool HookUp(RawInputSink.Key k) => k.VKey == 0x87 && (k.Flags & 0x80) != 0;
            bool HookBefore(RawInputSink.Key k) => k.VKey == 0x85 && (k.Flags & 0x80) == 0;
            bool HookAfter(RawInputSink.Key k) => k.VKey == 0x86 && (k.Flags & 0x80) == 0;
            bool Up() => sink.HookKeys.Any(HookUp);
            bool Controls() => sink.HookKeys.Any(HookBefore) && sink.HookKeys.Any(HookAfter);
            // 4 s for both controls, then the break has the hang bound.
            var sw = Stopwatch.StartNew();
            while (!(Up() && Controls()) && sw.ElapsedMilliseconds < (Controls() ? HangMs : 4000))
                Thread.Sleep(20);
            if (!remove) kb.Dispose();
            (up, ctlOk) = (Up(), Controls());
            // Raw Input's view, for the record: another program's hook can
            // hold any of these from it.
            bool RawUp(RawInputSink.Key k) => k.Device == kd[0].Handle && k.VKey == 0x87 && (k.Flags & 1) == 1;
            bool RawBefore(RawInputSink.Key k) => k.Device == controlDevice && k.VKey == 0x85 && (k.Flags & 1) == 0;
            bool RawAfter(RawInputSink.Key k) => k.Device == controlDevice && k.VKey == 0x86 && (k.Flags & 1) == 0;
            string Ms(long ticks) => ((ticks - t0) * 1000.0 / Stopwatch.Frequency).ToString("F1", System.Globalization.CultureInfo.InvariantCulture);
            string Hook(Func<RawInputSink.Key, bool> f) => sink.HookKeys.FirstOrDefault(f) is { } h ? Ms(h.Ticks) + ((h.Flags & 0x10) != 0 ? " injected" : "") : "-";
            string Raw(Func<RawInputSink.Key, bool> f) => sink.Keys.FirstOrDefault(f) is { } k ? Ms(k.Ticks) : "-";
            log.Add($"attempt {attempt}: the hook saw F24 up {YesNo(up)}, F22 {YesNo(sink.HookKeys.Any(HookBefore))}, F23 {YesNo(sink.HookKeys.Any(HookAfter))} " +
                    $"(ms from F22: F22 pressed by {Ms(tGo)}, {(remove ? "Dispose" : "release")} to {Ms(tBack)}, F23 pressed by {Ms(tF23)}; " +
                    $"hook F22 at {Hook(HookBefore)}, F24 up at {Hook(HookUp)}, F23 at {Hook(HookAfter)}; " +
                    $"Raw Input F22 at {Raw(RawBefore)}, F24 up at {Raw(RawUp)}, F23 at {Raw(RawAfter)})");
            WaitGone(ktag, 10000);
        }
        return (up, ctlOk, attempt, string.Join("; ", log));
    }

    static void Press(HMController keyboard, HMKey key)
    {
        keyboard.SubmitKeyboard(HMKeyModifiers.None, new[] { key });
        keyboard.SubmitKeyboard(HMKeyModifiers.None, ReadOnlySpan<HMKey>.Empty);
    }

    static string YesNo(bool b) => b ? "yes" : "no";

    static void OwnerExit(HMContext ctx, RawInputSink sink)
    {
        Console.WriteLine("\n== J. A consumer that goes away with input held ==");

        // Dispose with a key down sends the key up first.
        if (s_control != null && s_controlDevice != IntPtr.Zero)
        {
            var r = DisposeWithKeyHeld(ctx, sink, s_control, s_controlDevice);
            Check("Dispose with F24 held, its control: this program's keyboard hook sees F22 before and F23 after", r.Control,
                  r.Control ? $"attempt {r.Attempts}" : $"{r.Detail}: keyboard input did not reach this desktop");
            Check("Dispose with F24 held sends F24 up first", r.Up, r.Detail);
        }

        // A consumer killed with F24, button 6 and the pointer held.
        var child = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, "--hold-child")
        {
            RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true,
        })!;
        string? line;
        while ((line = child.StandardOutput.ReadLine()) != null && !line.StartsWith("HELD")) { }
        if (line == null)
        {
            Check("the child holds its input", false, "it exited first");
            return;
        }
        // On UMDF2 the driver watches the consumer's owner pipe and sends the
        // release frames when it closes. On USB/IP the device runs in the
        // consumer's process and goes with it: the host controller unplugs
        // it, and nothing is left to send a frame.
        bool usbipChild = line.EndsWith(" backend Usbip");
        Check(usbipChild ? "the device goes with the consumer, so nothing announces a release on exit"
                         : "the driver watches the consumer's exit",
              line.StartsWith(usbipChild ? "HELD release-on-exit off" : "HELD release-on-exit on"), line);
        // hmswd.exe runs inside a create and ends with it, and the cleanup of
        // earlier devices may still run in the consumer.
        var beside = ChildProcesses.Of(child);
        for (var wait = Stopwatch.StartNew(); beside.Count > 0 && wait.ElapsedMilliseconds < HangMs; beside = ChildProcesses.Of(child)) Thread.Sleep(50);
        // The control: this process has started that one.
        using var self = Process.GetCurrentProcess();
        bool sees = ChildProcesses.Of(self).Contains(Path.GetFileName(Environment.ProcessPath!), StringComparer.OrdinalIgnoreCase);
        Check("no process stays beside a consumer with a keyboard and two mice", sees && beside.Count == 0 && !child.HasExited,
              child.HasExited ? "the consumer ended" : $"beside it: {(beside.Count == 0 ? "none" : string.Join(", ", beside))}, control {(sees ? "seen" : "NOT seen")}");
        var held = new[] { 0xF0B6, 0xF0B8, 0xF0B9 }.SelectMany(p => PresentedDevices(Tag(0xBEEF, (ushort)p)))
                                                   .Where(id => CM_Locate_DevNodeW(out _, id, 0) == 0).ToList();
        var devs = RawInputSink.Devices();
        IntPtr Find(uint type, ushort pid) => devs.FirstOrDefault(d => d.Type == type && Is(d.Name, Tag(0xBEEF, pid))).Handle;
        IntPtr hk = Find(RawInputSink.RIM_TYPEKEYBOARD, 0xF0B6), hv = Find(RawInputSink.RIM_TYPEHID, 0xF0B8),
               hp = Find(RawInputSink.RIM_TYPEMOUSE, 0xF0B9);
        // Until F24 repeats: Windows repeats a held key after the keyboard
        // delay, 250 to 1000 ms.
        int Repeats() => sink.Keys.Count(k => k.Device == hk && k.VKey == 0x87 && (k.Flags & 1) == 0);
        var heldFor = Stopwatch.StartNew();
        while (heldFor.ElapsedMilliseconds < 1500 && Repeats() < 3) Thread.Sleep(20);
        int repeats = Repeats();
        long heldMs = heldFor.ElapsedMilliseconds;
        // The same window's controls, on either backend: Raw Input lists all
        // three devices, and F24 repeats there while the child holds it. A
        // check below that sees nothing after the kill means nothing without
        // them.
        Check("before the kill, Raw Input lists the keyboard, the vendor collection and the pointer",
              hk != IntPtr.Zero && hv != IntPtr.Zero && hp != IntPtr.Zero,
              $"keyboard {(hk != IntPtr.Zero ? "listed" : "not listed")}, vendor {(hv != IntPtr.Zero ? "listed" : "not listed")}, pointer {(hp != IntPtr.Zero ? "listed" : "not listed")}");
        Check("before the kill, F24 repeats at Raw Input while the child holds it", repeats >= 1, $"{repeats} in {heldMs} ms");
        sink.Clear();
        var listedAtKill = RawInputSink.Devices().Select(d => d.Handle).ToHashSet();
        bool allListedAtKill = hk != IntPtr.Zero && hv != IntPtr.Zero && hp != IntPtr.Zero
                               && listedAtKill.Contains(hk) && listedAtKill.Contains(hv) && listedAtKill.Contains(hp);
        var clock = Stopwatch.StartNew();
        child.Kill();
        child.WaitForExit();
        // On UMDF2 the driver's release frames: F24 up, button 6 up and the
        // pointer where it was. On USB/IP the three devices leave with the
        // consumer and nothing sends a frame: Windows keeps F24 down (measured
        // with --held-on-kill, 2026-11-18) and its repeat stops with the
        // device. Then 500 ms, ten of Windows' key repeats, for a key that
        // goes down again or a pointer that moves after them.
        // On USB/IP a repeat made before the device went can reach this
        // program's message pump late on a loaded machine. The window for
        // "nothing after the kill" opens a drain of 250 ms at the run's
        // timeout scale after Raw Input stops listing the devices.
        long drainMs = (long)(250 * Scale);
        long released = -1, quietFrom = long.MaxValue;
        while (clock.ElapsedMilliseconds < HangMs)
        {
            bool done = usbipChild
                ? allListedAtKill && !RawInputSink.Devices().Any(d => d.Handle == hk || d.Handle == hv || d.Handle == hp)
                : sink.Keys.Any(k => k.Device == hk && k.VKey == 0x87 && (k.Flags & 1) == 1)
                  && sink.Reports.Any(r => r.Device == hv && Convert.ToHexString(r.Report) == "0200")
                  && sink.Mice.Any(x => x.Device == hp);
            if (released < 0 && done)
            {
                released = clock.ElapsedMilliseconds;
                quietFrom = Stopwatch.GetTimestamp() + drainMs * Stopwatch.Frequency / 1000;
            }
            if (released >= 0 && clock.ElapsedMilliseconds - released >= (usbipChild ? drainMs : 0) + 500) break;
            Thread.Sleep(20);
        }
        var keys = sink.Keys.Where(k => k.Device == hk && k.VKey == 0x87).ToList();
        int up = keys.FindIndex(k => (k.Flags & 1) == 1);
        Console.WriteLine($"  held: {repeats} F24 repeats in {heldMs} ms; after the kill: {string.Join(" ", keys.Select(k => (k.Flags & 1) == 1 ? "up" : "down"))}");
        var vendor = sink.Reports.Where(r => r.Device == hv).Select(r => Convert.ToHexString(r.Report)).ToList();
        if (usbipChild)
        {
            Check("the three devices, listed at the kill, leave Raw Input with the consumer", released >= 0,
                  !allListedAtKill ? "not all listed at the kill" : released >= 0 ? $"{released} ms after the kill" : "still listed");
            int late = keys.Count(k => k.Ticks > quietFrom) + sink.Reports.Count(r => r.Device == hv && r.Ticks > quietFrom);
            Check("no F24 and no vendor report once the devices are gone",
                  released >= 0 && late == 0,
                  released < 0 ? "the devices did not go" : $"{late} after the devices went and {drainMs} ms more, {keys.Count} F24 messages since the kill");
            // Windows keeps F24 down there. The run leaves no key down.
            Bench.LetGo(0x87);
        }
        else
        {
            Check("F24 goes up when the consumer is killed, and stops repeating",
                  up >= 0 && keys.Skip(up + 1).All(k => (k.Flags & 1) == 1), $"{keys.Count} F24 messages");
            Check("button 6 goes up (vendor report 2, 0x00)", vendor.Contains("0200"), string.Join(",", vendor));
        }
        var moves = sink.Mice.Where(x => x.Device == hp).ToList();
        Check("the absolute pointer stays where it was",
              moves.All(x => Math.Abs(x.X - 32768) < 64 && Math.Abs(x.Y - 32768) < 64),
              moves.Count == 0 ? "no report" : string.Join(", ", moves.Select(x => $"{x.X},{x.Y}")));

        // The cleanup removes every device the dead consumer left, the
        // keyboard included, which Windows does not let a program disable:
        // it has to go the way Dispose removes it.
        var cleanup = Stopwatch.StartNew();
        HMContext.RemoveAllVirtualControllers();
        long cleanupMs = cleanup.ElapsedMilliseconds;
        var left = held.Where(id => !Removed(id)).ToList();
        while (left.Count > 0 && cleanup.ElapsedMilliseconds < cleanupMs + HangMs)
        {
            Thread.Sleep(100);
            left = held.Where(id => !Removed(id)).ToList();
        }
        // On USB/IP the host controller removed the three with the consumer,
        // before the cleanup ran, so the check states what it sees.
        Check(usbipChild ? "the dead consumer's keyboard and both mice, present before the kill, are gone after the cleanup"
                         : "the cleanup removes the dead consumer's keyboard and both mice",
              held.Count == 3 && left.Count == 0,
              left.Count > 0 ? "left: " + string.Join(", ", left) : $"{held.Count} devices, {cleanupMs} ms");
        WaitGone(Tag(0xBEEF, 0xF0B6), 10000);
        ExitWithKeyHeld(sink, crash: false);
        ExitWithKeyHeld(sink, crash: true);
    }

    // How .NET ends a process on an unhandled exception.
    const int UnhandledExit = unchecked((int)0xE0434352);

    [DllImport("kernel32.dll")] static extern uint SetErrorMode(uint mode);

    /// <summary>A consumer that exits with F24 held and disposes nothing, or
    /// with <paramref name="crash"/> ends on an unhandled exception, while a
    /// second thread of it goes on submitting the key.</summary>
    static void ExitWithKeyHeld(RawInputSink sink, bool crash)
    {
        sink.Clear();
        using var child = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, crash ? "--exit-child --crash" : "--exit-child")
        {
            RedirectStandardOutput = true, RedirectStandardInput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true,
        })!;
        // The runtime writes the exception there.
        child.ErrorDataReceived += (_, _) => { };
        child.BeginErrorReadLine();
        string? line;
        while ((line = child.StandardOutput.ReadLine()) != null && !line.StartsWith("HELD")) { }
        if (line == null)
        {
            Check("the child that exits holds F24", false, "it exited first");
            return;
        }
        IntPtr hk = RawInputSink.Devices().FirstOrDefault(d => d.Type == RawInputSink.RIM_TYPEKEYBOARD && Is(d.Name, Tag(0xBEEF, 0xF0BC))).Handle;
        // F24's events from this keyboard, true for down.
        bool[] F24() => sink.Keys.Where(k => k.Device == hk && k.VKey == 0x87).Select(k => (k.Flags & 1) == 0).ToArray();
        bool Within(bool down, long ms)
        {
            var wait = Stopwatch.StartNew();
            while (!F24().Contains(down) && wait.ElapsedMilliseconds < ms) Thread.Sleep(10);
            return F24().Contains(down);
        }
        bool held = hk != IntPtr.Zero && Within(true, HangMs), early = F24().Contains(false);
        child.StandardInput.Close();
        var exit = Stopwatch.StartNew();
        bool ended = child.WaitForExit(HangMs);
        long exitMs = exit.ElapsedMilliseconds;
        if (!ended) { child.Kill(); child.WaitForExit(); }
        // The exit handler removes the keyboard. After a crash it stays on
        // UMDF2 for the next sweep, and on USB/IP it goes with the process.
        if (crash) HMContext.RemoveAllVirtualControllers();
        WaitGone(Tag(0xBEEF, 0xF0BC), 10000);
        bool up = Within(false, (long)(1000 * Scale));
        bool[] events = F24();
        int ups = events.Count(d => !d);
        bool still = Bench.IsDown(0x87);
        // One up, and nothing after it.
        bool stays = up && ups == 1 && !events[^1] && !still;
        Check($"a consumer that {(crash ? "ends on an unhandled exception with F24 held" : "exits with F24 held and disposes nothing")} lets it go, and no thread of it presses it again",
              held && !early && ended && child.ExitCode == (crash ? UnhandledExit : 0) && stays,
              $"{line[5..]}, F24 down before the exit {YesNo(held)}, up before it {YesNo(early)}, ups after it {ups}, last event {(events.Length == 0 ? "none" : events[^1] ? "down" : "up")}, still down in Windows {YesNo(still)}, exit code {child.ExitCode} after {exitMs} ms");
        if (!stays) Bench.LetGo(0x87);
    }

    // ── --ready-timing ───────────────────────────────────────────────────

    /// <summary>Thirty lives of a keyboard, a mouse, a mouse with a vendor
    /// collection and a consumer control, held together. Each life prints,
    /// per device, how long after Raw Input lists it the first of a
    /// repeated event arrives, and whether the keyboard already holds the
    /// LED state Windows sends it.</summary>
    static int ReadyTiming(HMContext ctx)
    {
        using var sink = new RawInputSink((0x01, 0x02), (0x01, 0x06), (0xFF00, 0x01), (0x0C, 0x01));
        var kp = Custom(0xF0D0, "HIDMaestro Ready Keyboard", "keyboard", new HidDescriptorBuilder().Keyboard());
        var mp = Custom(0xF0D1, "HIDMaestro Ready Mouse", "mouse", new HidDescriptorBuilder().Mouse());
        var vp = Custom(0xF0D2, "HIDMaestro Ready Buttons", "mouse", new HidDescriptorBuilder().Mouse(reportId: 1).VendorButtons(3, 2));
        var cp = Custom(0xF0D3, "HIDMaestro Ready Consumer", "keyboard", new HidDescriptorBuilder().ConsumerControl());
        var all = new List<long>[4] { new(), new(), new(), new() };
        int ledsAtList = 0;
        for (int life = 1; life <= 30; life++)
        {
            var before = Names();
            var k = ctx.CreateController(kp, "kbm-ready-k");
            var m = ctx.CreateController(mp, "kbm-ready-m");
            var v = ctx.CreateController(vp, "kbm-ready-v");
            var c = ctx.CreateController(cp, "kbm-ready-c");
            try
            {
                var lk = WaitNew(before, d => d.Type == RawInputSink.RIM_TYPEKEYBOARD && Is(d.Name, Tag(0xBEEF, 0xF0D0)), 1, 15000);
                var lm = WaitNew(before, d => d.Type == RawInputSink.RIM_TYPEMOUSE && Is(d.Name, Tag(0xBEEF, 0xF0D1)), 1, 15000);
                var lv = WaitNew(before, d => d.Type == RawInputSink.RIM_TYPEHID && Is(d.Name, Tag(0xBEEF, 0xF0D2)), 1, 15000);
                var lc = WaitNew(before, d => d.Type == RawInputSink.RIM_TYPEHID && Is(d.Name, Tag(0xBEEF, 0xF0D3)), 1, 15000);
                if (lk.Count + lm.Count + lv.Count + lc.Count != 4) { Console.WriteLine($"life {life}: not all listed"); continue; }
                if (k.KeyboardLeds != null) ledsAtList++;
                sink.Clear();
                var t = new long[4] { -1, -1, -1, -1 };
                var clock = Stopwatch.StartNew();
                while (clock.ElapsedMilliseconds < 3000 && t.Any(x => x < 0))
                {
                    if (t[0] < 0) { k.SubmitKeyboard(HMKeyModifiers.None, new[] { HMKey.F24 }); k.SubmitKeyboard(HMKeyModifiers.None, ReadOnlySpan<HMKey>.Empty); }
                    if (t[1] < 0) { m.SubmitMouse(new HMMouseState { X = 1 }); m.SubmitMouse(new HMMouseState { X = -1 }); }
                    if (t[2] < 0) { v.SubmitMouse(new HMMouseState { Buttons = HMMouseButtons.Button6 }); v.SubmitMouse(new HMMouseState()); }
                    if (t[3] < 0) { c.SubmitConsumer(new ushort[] { 0x0069 }); c.SubmitConsumer(ReadOnlySpan<ushort>.Empty); }
                    Thread.Sleep(5);
                    long now = clock.ElapsedMilliseconds;
                    if (t[0] < 0 && sink.Keys.Any(x => x.Device == lk[0].Handle)) t[0] = now;
                    if (t[1] < 0 && sink.Mice.Any(x => x.Device == lm[0].Handle)) t[1] = now;
                    if (t[2] < 0 && sink.Reports.Any(x => x.Device == lv[0].Handle)) t[2] = now;
                    if (t[3] < 0 && sink.Reports.Any(x => x.Device == lc[0].Handle)) t[3] = now;
                }
                for (int i = 0; i < 4; i++) all[i].Add(t[i]);
                Console.WriteLine($"life {life}: keyboard {t[0]} ms, mouse {t[1]} ms, vendor {t[2]} ms, consumer {t[3]} ms after listing");
            }
            finally
            {
                ctx.DisposeControllersInParallel(new[] { k, m, v, c });
                foreach (ushort pid in new ushort[] { 0xF0D0, 0xF0D1, 0xF0D2, 0xF0D3 }) WaitGone(Tag(0xBEEF, pid), 10000);
            }
        }
        string[] names = { "keyboard", "mouse", "vendor", "consumer" };
        for (int i = 0; i < 4; i++)
        {
            var s = all[i].OrderBy(x => x).ToList();
            if (s.Count == 0) continue;
            Console.WriteLine($"{names[i]}: p50 {s[s.Count / 2]} ms, p95 {s[(int)Math.Ceiling(s.Count * 0.95) - 1]} ms, max {s[^1]} ms over {s.Count}");
        }
        Console.WriteLine($"keyboard LED state present when listed: {ledsAtList} of 30");
        return 0;
    }

    // ── H ────────────────────────────────────────────────────────────────

    static void Catalog(HMContext ctx)
    {
        var profiles = ctx.AllProfiles.Where(p => p.Inner.IsKeyboardOrMouse).OrderBy(p => p.Id, StringComparer.Ordinal).ToList();
        Console.WriteLine($"\n== H. The catalog's {profiles.Count} keyboards and mice ==");
        var failures = new List<string>();
        var sw = Stopwatch.StartNew();
        foreach (var p in profiles)
        {
            string tag = Tag(p.VendorId, p.ProductId);
            uint want = p.Type == "mouse" ? RawInputSink.RIM_TYPEMOUSE : RawInputSink.RIM_TYPEKEYBOARD;
            var before = Names();
            HMController? pad = null;
            try
            {
                pad = ctx.CreateController(p, "kbm-live-catalog");
                var dev = WaitNew(before, d => d.Type == want && Is(d.Name, tag), 1, 10000);
                if (dev.Count == 0) { failures.Add($"{p.Id}: no new Raw Input {(want == 0 ? "mouse" : "keyboard")}"); continue; }
                // Two reports, so the second waits on the first's delivery.
                if (p.Type == "mouse")
                {
                    pad.SubmitMouse(new HMMouseState());
                    pad.SubmitMouse(new HMMouseState());
                }
                else
                {
                    pad.SubmitKeyboard(HMKeyModifiers.None, ReadOnlySpan<HMKey>.Empty);
                    pad.SubmitKeyboard(HMKeyModifiers.None, ReadOnlySpan<HMKey>.Empty);
                }
                var aw = Stopwatch.StartNew();
                while (!pad.DeliversEveryReport && aw.ElapsedMilliseconds < HangMs) Thread.Sleep(20);
                if (!pad.DeliversEveryReport) failures.Add($"{p.Id}: no delivery acknowledgement");
                if (TypingGuard.InComputerContainer(pad) is string where)
                    failures.Add($"{p.Id}: {where} is in the computer's own container");
            }
            catch (Exception ex) { failures.Add($"{p.Id}: {ex.GetType().Name}: {ex.Message}"); }
            finally
            {
                pad?.Dispose();
                WaitGone(tag, 8000);
            }
        }
        foreach (var f in failures) Console.WriteLine($"    {f}");
        Check($"every one starts, reaches Raw Input as its kind and acknowledges delivery, each in a container of its own ({sw.Elapsed.TotalSeconds:F0} s)",
              failures.Count == 0, $"{failures.Count} failed");
    }
}
