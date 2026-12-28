// One answer at a time on each IN endpoint (UsbipEmulatedDevice.Answers.cs),
// what a new import is sent first, and the audio engine's streams apart from
// each other. In process, with the fake host of Program.Wake.cs.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

using HIDMaestro;
using HIDMaestro.Internal;
using HIDMaestro.Internal.Usbip;

internal static partial class Program
{
    static void AnswersOffline(ControllerProfile ds)
    {
        Console.WriteLine("\n-- One answer at a time on an endpoint, and streams apart --");
        int hold = UsbipEmulatedDevice.AnswerHoldMicros;
        try
        {
            // Long enough to look at what waits before its time is over.
            UsbipEmulatedDevice.AnswerHoldMicros = LongHoldMicros;
            Contained("a second report behind one on its way", () => SecondReportWaits(ds));
            Contained("a keyboard's reports behind one on its way", KeyboardReportsWaitInOrder);
            Contained("a host with one read", () => SingleReadHost(ds));
            Contained("a new report beside one that waited", () => NewReportBesideHeld("a game pad", ds, HandoffIndex + 46, every: false));
            Contained("a keyboard's new report beside one that waited", () => NewReportBesideHeld("a keyboard", KeyboardCopy("s43-keyboard-new-beside-held"), HandoffIndex + 47, every: true));
        }
        finally { UsbipEmulatedDevice.AnswerHoldMicros = hold; }
        Contained("two reads and a burst", () => BurstOverTwoReads(ds));
        Contained("a new import of a pad that reports on change", NewImportGetsLastReport);
        Contained("the first report of a pad that reports on change", FirstReportAtRest);
        Contained("a new start of a pad that reports on change", RestartGetsLastReport);
        Contained("a stream open as its import drops", () => StreamEndsWithImport(ds));
        Contained("a stream that closes beside another", () => StreamsApart(ds));
        Contained("a recording's start", () => RecordingStartsNow(ds));
        Contained("a microphone packet's size", () => MicrophonePacketSize(ds));
        Contained("an audio event after Dispose", () => NoFramesAfterDispose(ds));
        Contained("a transfer's start frame", () => StartFrameOnTheBusClock(ds));
        Contained("a key whose release went with the connection", KeysAfterAnEnd);
        Contained("a mouse button whose release went with the connection", ButtonAfterAnEnd);
    }

    /// <summary>A hold no stall of a busy PC outlasts.</summary>
    const int LongHoldMicros = 30_000_000;

    /// <summary>Two reads parked and two frames right after each other: the
    /// first frame goes to the older read. The second waits until the host's
    /// next read, which says the first arrived, and goes to the read that
    /// waited, not to the new one. A newer frame replaces one that waits.
    /// With no further read of the host's the frame goes out once the hold is
    /// over.</summary>
    static void SecondReportWaits(ControllerProfile ds)
    {
        using var rig = new HandoffRig(ds, HandoffIndex + 40);
        uint a = rig.SubmitIn(rig.PrimaryIn, 64), b = rig.SubmitIn(rig.PrimaryIn, 64);
        rig.Frame(61);
        var ra = rig.Next();
        rig.Frame(62);
        bool waits = WaitUntil(() => rig.NewestHeldMark == 62, Hang) && rig.ParkedReads == 1 && rig.Available == 0;
        rig.Frame(63);
        bool replaced = WaitUntil(() => rig.NewestHeldMark == 63, Hang) && rig.QueuedFrames == 1;
        long from = Stopwatch.GetTimestamp();
        uint c = rig.SubmitIn(rig.PrimaryIn, 64);
        // Sent on this thread by the read that came.
        bool atOnce = rig.Available > 0;
        var rb = rig.Next();
        Check("a report right behind another waits for the host's next read, then the read before that one gets the newest",
              ra.IsFrame(a, 61) && waits && replaced && atOnce && rb.IsFrame(b, 63) && rig.ParkedReads == 1,
              $"first read {ra}, second frame waits {waits}, newer one took its place {replaced}, sent as the read came {atOnce}, second read {rb}, {rig.ParkedReads} parked");
        // The hold runs from the answer before, which went out after the
        // clock here started.
        UsbipEmulatedDevice.AnswerHoldMicros = 400_000;
        rig.Frame(64);
        var rc = rig.NextWithin(Hang);
        double ms = Stopwatch.GetElapsedTime(from).TotalMilliseconds;
        UsbipEmulatedDevice.AnswerHoldMicros = LongHoldMicros;
        Check("a report whose host sends no read meanwhile goes out once the hold is over",
              rc.IsFrame(c, 64) && ms >= 400, $"{rc} after {ms:F0} ms");
    }

    /// <summary>Every report of a keyboard goes out, in order, one for each
    /// read the host sends.</summary>
    static void KeyboardReportsWaitInOrder()
    {
        using var rig = new HandoffRig(KeyboardCopy("s43-keyboard-answers-in-order"), HandoffIndex + 41);
        uint a = rig.SubmitIn(rig.PrimaryIn, 64), b = rig.SubmitIn(rig.PrimaryIn, 64);
        rig.Frame(61);
        var ra = rig.Next();
        bool two = rig.FrameQueued(62) && rig.FrameQueued(63) && rig.Available == 0 && rig.QueuedFrames == 2;
        uint c = rig.SubmitIn(rig.PrimaryIn, 64);
        var rb = rig.Next();
        bool one = rig.QueuedFrames == 1 && rig.Available == 0;
        rig.SubmitIn(rig.PrimaryIn, 64);
        var rc = rig.Next();
        Check("a keyboard's reports behind one on its way go out in order, one for each read",
              ra.IsFrame(a, 61) && two && rb.IsFrame(b, 62) && one && rc.IsFrame(c, 63) && rig.QueuedFrames == 0,
              $"{ra}, two wait {two}, {rb}, one waits {one}, {rc}");
    }

    /// <summary>The input pump comes late: one report has waited its whole
    /// hold, and a newer one is in the section. A game pad's parked read gets
    /// the newer one and nothing stays behind. A keyboard's gets the older
    /// one, and the next read the newer.</summary>
    static void NewReportBesideHeld(string what, ControllerProfile profile, int index, bool every)
    {
        // The hold is over within this check.
        UsbipEmulatedDevice.AnswerHoldMicros = 400_000;
        using var rig = new HandoffRig(profile, index);
        uint a = rig.SubmitIn(rig.PrimaryIn, 64), b = rig.SubmitIn(rig.PrimaryIn, 64);
        rig.Frame(61);
        var ra = rig.Next();
        rig.Frame(62);
        bool waits = WaitUntil(() => rig.NewestHeldMark == 62, Hang) && rig.Available == 0;
        // The pump reads the section under this lock.
        lock (rig.LifetimeLock)
        {
            rig.Frame(63);
            Thread.Sleep(UsbipEmulatedDevice.AnswerHoldMicros / 1000 + 50);
        }
        var rb = rig.NextWithin(Hang);
        bool taken = rig.WaitTaken();
        uint c = rig.SubmitIn(rig.PrimaryIn, 64);
        var rc = rig.NextWithin(every ? Hang : 100);
        Check(every ? $"{what} whose new report finds one that waited sends both, in order"
                    : $"{what} whose new report finds one that waited sends the new one at once and the old one never",
              ra.IsFrame(a, 61) && waits && taken && rb.IsFrame(b, (byte)(every ? 62 : 63)) && (every ? rc.IsFrame(c, 63) : rc.Data == null),
              $"first read {ra}, second frame waits {waits}, second read {rb}, next read {rc}");
    }

    /// <summary>A host that keeps a single read has no answer on its way
    /// when that read is parked, so a report goes to it at once, however soon
    /// after the last.</summary>
    static void SingleReadHost(ControllerProfile ds)
    {
        using var rig = new HandoffRig(ds, HandoffIndex + 42);
        uint a = rig.SubmitIn(rig.PrimaryIn, 64);
        // Past the time in which a host adds its second read.
        Thread.Sleep(40);
        rig.Frame(61);
        var ra = rig.Next();
        long from = Stopwatch.GetTimestamp();
        uint b = rig.SubmitIn(rig.PrimaryIn, 64);
        rig.Frame(62);
        var rb = rig.NextWithin(Hang);
        double ms = Stopwatch.GetElapsedTime(from).TotalMilliseconds;
        Check("a host with one read gets the next report without the hold",
              ra.IsFrame(a, 61) && rb.IsFrame(b, 62) && ms < LongHoldMicros / 1000.0, $"{ra}, then {rb} after {ms:F1} ms, the hold is {LongHoldMicros / 1000} ms");
    }

    /// <summary>The hold at its shipped length, over a host that keeps two
    /// reads and sends the next one as an answer arrives: 2,000 pairs of
    /// frames written back to back. The reads are answered in the order they
    /// came, no frame comes twice or behind a newer one, and the last frame
    /// written is the last one read.</summary>
    static void BurstOverTwoReads(ControllerProfile ds)
    {
        using var rig = new HandoffRig(ds, HandoffIndex + 43);
        var expected = new Queue<uint>();
        expected.Enqueue(rig.SubmitIn(rig.PrimaryIn, 64));
        expected.Enqueue(rig.SubmitIn(rig.PrimaryIn, 64));
        const int Pairs = 2000;
        int last = 0, got = 0, wrongRead = 0, wrongOrder = 0;
        void Take(HandoffRig.Message m)
        {
            int mark = m.Data![1] | m.Data[2] << 8;
            if (m.Seq != expected.Dequeue()) wrongRead++;
            if (mark <= last) wrongOrder++;
            last = mark;
            got++;
            expected.Enqueue(rig.SubmitIn(rig.PrimaryIn, 64));
        }
        for (int i = 1; i <= Pairs; i++)
        {
            rig.FrameMarked((ushort)(2 * i - 1));
            rig.FrameMarked((ushort)(2 * i));
            while (rig.Available > 0) Take(rig.Next());
        }
        while (last != 2 * Pairs)
        {
            var m = rig.NextWithin(Hang);
            if (m.Data == null) break;
            Take(m);
        }
        Check("back-to-back frames reach the reads in their order, none twice, and the last frame last",
              last == 2 * Pairs && wrongRead == 0 && wrongOrder == 0,
              $"{got} reports for {2 * Pairs} frames, last {last}, {wrongRead} on another read, {wrongOrder} out of order");
    }

    /// <summary>A pad that sends a report only on a change has sent a new
    /// import nothing, so the import's first read gets the report the pad
    /// sent last, with what is held down.</summary>
    static void NewImportGetsLastReport()
    {
        // As USB/IP presents a Bluetooth Xbox pad.
        var bt = ControllerProfile.Parse(Encoding.UTF8.GetBytes(CatalogJson("xbox-series-xs-bt")))!.BluetoothHidForm();
        using var rig = new HandoffRig(bt, HandoffIndex + 44);
        uint a = rig.SubmitIn(rig.PrimaryIn, 64);
        rig.Frame(5);
        var ra = rig.NextWithin(Hang);
        rig.Device.DetachConnection(rig.Connection);
        bool claimed = rig.Device.TryClaimConnection(rig.Connection);
        uint b = rig.SubmitIn(rig.PrimaryIn, 64);
        var rb = rig.NextWithin(Hang);
        rig.SubmitIn(rig.PrimaryIn, 64);
        Thread.Sleep(20);
        bool once = rig.Available == 0;
        Check("a new import of a pad that reports on change gets its last report at the first read, once",
              ra.Seq == a && ra.Data is { Length: > 1 } && claimed && rb.Seq == b && rb.Data != null && rb.Data.SequenceEqual(ra.Data!) && once,
              $"before {ra}, claimed {claimed}, after {rb}, nothing more {once}");
    }

    /// <summary>A pad that sends a report only on a change has sent nothing
    /// before its first one. So a program's first report goes to the host
    /// with the pad at rest in it too, once: the report the host reads next
    /// is the next change.</summary>
    static void FirstReportAtRest()
    {
        // As USB/IP presents a Bluetooth Xbox pad.
        var bt = Catalog("xbox-series-xs-bt").BluetoothHidForm();
        byte[] rest = bt.ReportAtRest(), moved = (byte[])rest.Clone();
        moved[2] ^= 0x40;
        void On(string when, Action<HandoffRig> before)
        {
            using var rig = new HandoffRig(bt, HandoffIndex + 44);
            before(rig);
            uint a = rig.SubmitIn(rig.PrimaryIn, 64);
            rig.Frame(rest);
            var ra = rig.NextWithin(Hang);
            uint b = rig.SubmitIn(rig.PrimaryIn, 64);
            rig.Frame(rest);
            bool taken = rig.WaitTaken();
            rig.Frame(moved);
            var rb = rig.NextWithin(Hang);
            Check($"the first report of a pad that reports on change goes out once {when}, with the pad at rest",
                  ra.Seq == a && ra.Data.AsSpan().SequenceEqual(rest) && taken && rb.Seq == b && rb.Data.AsSpan().SequenceEqual(moved),
                  $"first read {ra}, next read {rb}");
        }
        On("on a new device", _ => { });
        On("after a port reset", ResetPort);
        On("on the import after one that read nothing", rig =>
        {
            ResetPort(rig);
            rig.Device.DetachConnection(rig.Connection);
            if (!rig.Device.TryClaimConnection(rig.Connection)) throw new InvalidOperationException("the device refused the new import");
        });
    }

    /// <summary>HID class starts such a pad anew, as when someone turns the
    /// device off and on in Device Manager: it asks for the report descriptor
    /// with no read parked, and knows nothing of what the pad sent. Its first
    /// read gets the last report, once.</summary>
    static void RestartGetsLastReport()
    {
        var bt = Catalog("xbox-series-xs-bt").BluetoothHidForm();
        byte[] held = bt.ReportAtRest(), moved = bt.ReportAtRest();
        held[2] ^= 0x40;
        moved[2] ^= 0x20;
        using var rig = new HandoffRig(bt, HandoffIndex + 44);
        uint a = rig.SubmitIn(rig.PrimaryIn, 64);
        rig.Frame(held);
        var ra = rig.NextWithin(Hang);
        uint start = rig.ControlIn(0x81, 0x06, 0x2200, rig.Device.Descriptors.HidInterfaceNumber, 4096);
        var descriptor = rig.Next();
        rig.Frame(held);
        bool taken = rig.WaitTaken();
        uint b = rig.SubmitIn(rig.PrimaryIn, 64), c = rig.SubmitIn(rig.PrimaryIn, 64);
        rig.Frame(moved);
        var rb = rig.NextWithin(Hang);
        var rc = rb.Data != null && rb.Data.AsSpan().SequenceEqual(held) ? rig.NextWithin(Hang) : default;
        Check("a pad that reports on change gives its last report again, once, when HID class starts it anew",
              ra.Seq == a && ra.Data.AsSpan().SequenceEqual(held) && descriptor.Seq == start && descriptor.Status == 0 && taken
              && rb.Seq == b && rb.Data.AsSpan().SequenceEqual(held) && rc.Seq == c && rc.Data.AsSpan().SequenceEqual(moved),
              $"before {ra}, descriptor {descriptor.Data?.Length} bytes status {descriptor.Status}, first read {rb} {Convert.ToHexString(rb.Data ?? Array.Empty<byte>())}, next {rc}");
    }

    /// <summary>The end of an import and what the next one reads, one read
    /// at a time, until a read gets nothing. <paramref name="ours"/>: a
    /// plug-out of HIDMaestro's ends it. <paramref name="reset"/>: the host
    /// resets the port before it reads, as an enumeration does.
    /// The rest is <see cref="ReadOn"/>'s.</summary>
    static (List<string> Got, double FirstMs) NextImport(HandoffRig rig, byte[]? leds = null, bool ours = false, bool reset = false,
        Action? meanwhile = null, Action? written = null)
    {
        if (ours) typeof(UsbipServer.Connection).GetField("_plugoutAsked", Private)!.SetValue(rig.Connection, true);
        rig.Device.DetachConnection(rig.Connection);
        meanwhile?.Invoke();
        if (!rig.Device.TryClaimConnection(rig.Connection)) throw new InvalidOperationException("the device refused the new import");
        if (reset) ResetPort(rig);
        return ReadOn(rig, leds, written);
    }

    static void ResetPort(HandoffRig rig)
    {
        rig.ControlOut(0x23, 0x03, 4, 0, Array.Empty<byte>());
        rig.Next();
    }

    /// <summary>What the host reads from here on, one read at a time, until a
    /// read gets nothing. The program writes <paramref name="written"/> right
    /// after the first read. <paramref name="leds"/>: the keyboard's LED
    /// report, which the host sends 60 ms later, and nothing may come before
    /// it. FirstMs is the time to the first report from the LED report, or
    /// without one from the first read.</summary>
    static (List<string> Got, double FirstMs) ReadOn(HandoffRig rig, byte[]? leds = null, Action? written = null)
    {
        var got = new List<string>();
        double firstMs = 0;
        long from = Stopwatch.GetTimestamp();
        uint control = 0;
        rig.SubmitIn(rig.PrimaryIn, 64);
        bool Take(int ms)
        {
            var m = rig.NextWithin(ms);
            if (m.Data != null && m.Seq == control) m = rig.NextWithin(ms);
            if (m.Data == null) return false;
            if (got.Count == 0) firstMs = Stopwatch.GetElapsedTime(from).TotalMilliseconds;
            got.Add(Convert.ToHexString(m.Data));
            rig.SubmitIn(rig.PrimaryIn, 64);
            return true;
        }
        written?.Invoke();
        if (leds != null)
        {
            if (Take(60)) got.Add("before the LED report");
            from = Stopwatch.GetTimestamp();
            control = rig.NextSeq() + 1;
            rig.ControlOut(0x21, 0x09, (ushort)(0x0200 | (leds.Length > 1 ? leds[0] : 0)), rig.Device.Descriptors.HidInterfaceNumber, leds);
        }
        while (got.Count < 16 && Take(got.Count > 0 || leds != null ? 200 : 2000)) { }
        return (got, firstMs);
    }

    static ControllerProfile Catalog(string id) => ControllerProfile.Parse(Encoding.UTF8.GetBytes(CatalogJson(id)))!;

    /// <summary>Windows keeps a key down whose keyboard went away, and lifts
    /// it when a keyboard reports it down and then up. So after a connection
    /// that ended while the host had a key down, or may have had, the next
    /// import reads that report before the ones written since, and so do the
    /// reads after a port reset. On a keyboard with LEDs everything waits
    /// after such an end until Windows sends the LED state. Nothing is read
    /// again after an end with every key up, and nothing after a plug-out of
    /// HIDMaestro's.</summary>
    static void KeysAfterAnEnd()
    {
        int index = HandoffIndex + 48;
        // Num Lock, Caps Lock and Scroll Lock off, as the host sends them.
        byte[] leds = Array.Empty<byte>();
        // One keyboard, its reports with K down, with M down and with none.
        void On(string id, Action<HandoffRig, KeyboardMousePacker, byte[], byte[], byte[]> run)
        {
            var profile = Catalog(id);
            var pack = profile.GetOrBuildKeyboardMousePacker();
            var b = new KeyboardMouseBuffers();
            byte[] Keys(params HMKey[] keys) => pack.PackKeyboard(HMKeyModifiers.None, keys, b).ToArray();
            using var rig = new HandoffRig(profile, index++);
            var led = pack.Map.Reports.First(r => r.Kind == HidReportKind.Output && r.Fields.Any(f => !f.Constant && HidField.PageOf(f.UsageAt(0)) == 0x08));
            leds = new byte[led.FrameBytes];
            leds[0] = led.ReportId;
            run(rig, pack, Keys(HMKey.K), Keys(HMKey.M), Keys());
        }
        const string One = "keychron-q6", WithMouse = "corsair-k70-rgb-mk2-low-profile";
        static void Take(HandoffRig rig, byte[] report)
        {
            rig.SubmitIn(rig.PrimaryIn, 64);
            rig.Report(report);
            var m = rig.NextWithin(Hang);
            if (m.Data == null || !m.Data.SequenceEqual(report)) throw new InvalidOperationException($"the first import read {m}");
        }
        static void Write(HandoffRig rig, byte[] report)
        {
            rig.Report(report);
            if (!rig.WaitTaken()) throw new InvalidOperationException("the input pump did not take a report");
        }
        // The LED state of a keyboard without report IDs.
        void Leds(HandoffRig rig)
        {
            rig.ControlOut(0x21, 0x09, 0x0200, rig.Device.Descriptors.HidInterfaceNumber, leds);
            rig.Next();
        }
        static string Hex(params byte[][] reports) => reports.Length == 0 ? "nothing" : string.Join(", ", reports.Select(r => Convert.ToHexString(r)));
        // after: the least FirstMs.
        static void Expect(string what, (List<string> Got, double FirstMs) next, int after, params byte[][] want) =>
            Check(what, next.Got.SequenceEqual(want.Select(w => Convert.ToHexString(w))) && next.FirstMs >= after,
                  $"read {(next.Got.Count == 0 ? "nothing" : string.Join(", ", next.Got))} after {next.FirstMs:F0} ms, wanted {Hex(want)}");

        On(One, (rig, _, k, m, up) =>
        {
            Take(rig, k);
            rig.SubmitIn(rig.PrimaryIn, 64);
            Expect("a key let go while the keyboard is away goes down and up on the next import, once Windows has sent the LED state",
                   NextImport(rig, leds, meanwhile: () => Write(rig, up)), 0, k, up);
        });
        On(WithMouse, (rig, pack, k, m, up) =>
        {
            Take(rig, k);
            rig.SubmitIn(rig.PrimaryIn, 64);
            uint extra = 0;
            bool sent = true;
            byte[] move = pack.PackMouse(new HMMouseState { X = 5, Y = 5 }, ref extra, ref sent, new KeyboardMouseBuffers())[0].ToArray();
            var (got, _) = NextImport(rig, leds, meanwhile: () =>
            {
                Write(rig, up);
                for (int i = 0; i < 20; i++) Write(rig, move);
            });
            Check("the same with 20 movements of the same device's mouse behind the release",
                  got.SequenceEqual(new[] { k, up }.Concat(Enumerable.Repeat(move, 7)).Select(r => Convert.ToHexString(r))),
                  $"read {string.Join(", ", got)}");
        });
        On(WithMouse, (rig, pack, k, m, up) =>
        {
            Take(rig, k);
            uint extra = 0;
            bool sent = true;
            byte[] move = pack.PackMouse(new HMMouseState { X = 5, Y = 5 }, ref extra, ref sent, new KeyboardMouseBuffers())[0].ToArray();
            Write(rig, up);
            for (int i = 0; i < 20; i++) Write(rig, move);
            var (got, _) = ReadOn(rig);
            Check("a key's release stays in a full queue while 20 movements of the same device's mouse pass through it",
                  got.SequenceEqual(new[] { up }.Concat(Enumerable.Repeat(move, 7)).Select(r => Convert.ToHexString(r))),
                  $"read {string.Join(", ", got)}");
        });
        foreach (bool reset in new[] { true, false })
            On(One, (rig, _, k, m, up) =>
            {
                Take(rig, k);
                Write(rig, up);
                if (reset) ResetPort(rig);
                // HID class starts the device again.
                rig.ControlIn(0x81, 0x06, 0x2200, rig.Device.Descriptors.HidInterfaceNumber, 4096);
                rig.Next();
                Expect($"a key whose release waited when HID class started the device again{(reset ? " after a port reset" : "")} goes down and up once Windows has sent the LED state",
                       ReadOn(rig, leds), 0, k, up);
            });
        On(One, (rig, _, k, m, up) =>
        {
            Take(rig, k);
            rig.SubmitIn(rig.PrimaryIn, 64);
            rig.ControlIn(0x81, 0x06, 0x2200, rig.Device.Descriptors.HidInterfaceNumber, 4096);
            rig.Next();
            rig.Report(up);
            var next = rig.NextWithin(Hang);
            Check("a read of the report descriptor while a read is parked holds back no report",
                  next.Data != null && next.Data.SequenceEqual(up), $"read {next}");
        });
        On(One, (rig, _, k, m, up) =>
        {
            Leds(rig);
            Take(rig, k);
            Write(rig, up);
            ResetPort(rig);
            var next = ReadOn(rig);
            Expect("a key whose release waited at a port reset goes up at the next reads when HID class goes on, with no wait",
                   next with { FirstMs = next.FirstMs < 200 ? 1 : 0 }, 1, k, up);
        });
        On(One, (rig, _, k, m, up) =>
        {
            Take(rig, k);
            rig.Report(up);
            bool queued = WaitUntil(() => rig.QueuedFrames == 1, Hang);
            var (got, _) = NextImport(rig, leds);
            Check("a press on its way with its release behind it goes down and up on the next import",
                  queued && got.SequenceEqual(new[] { Convert.ToHexString(k), Convert.ToHexString(up) }), $"release queued {queued}, read {(got.Count == 0 ? "nothing" : string.Join(", ", got))}");
        });
        On(One, (rig, _, k, m, up) =>
        {
            Take(rig, k);
            Take(rig, up);
            Expect("a key whose release was on its way goes down and up on the next import, a port reset in between", NextImport(rig, leds, reset: true), 0, k, up);
        });
        On(One, (rig, _, k, m, up) =>
        {
            Take(rig, k);
            rig.SubmitIn(rig.PrimaryIn, 64);
            // Two more imports end while their first read waits, the last
            // with a plug-out of HIDMaestro's.
            rig.Device.DetachConnection(rig.Connection);
            rig.Device.TryClaimConnection(rig.Connection);
            rig.SubmitIn(rig.PrimaryIn, 64);
            rig.Device.DetachConnection(rig.Connection);
            rig.Device.TryClaimConnection(rig.Connection);
            rig.SubmitIn(rig.PrimaryIn, 64);
            var (got, _) = NextImport(rig, leds, ours: true);
            rig.Report(up);
            var last = rig.NextWithin(Hang);
            Check("a key still held goes down on the next import that reads, and up with its release",
                  got.SequenceEqual(new[] { Convert.ToHexString(k) }) && last.Data != null && last.Data.SequenceEqual(up),
                  $"read {(got.Count == 0 ? "nothing" : string.Join(", ", got))}, then {last}");
        });
        On(One, (rig, _, k, m, up) =>
        {
            Take(rig, k);
            Take(rig, up);
            rig.SubmitIn(rig.PrimaryIn, 64);
            Expect("a key pressed and let go while the keyboard is away goes down and up on the next import, once Windows has sent the LED state",
                   NextImport(rig, leds, meanwhile: () => { Write(rig, m); Write(rig, up); }), 0, m, up);
        });
        On(One, (rig, _, k, m, up) =>
        {
            Take(rig, k);
            Take(rig, up);
            rig.SubmitIn(rig.PrimaryIn, 64);
            Expect("a key pressed after the next import's first read waits for the LED state too",
                   NextImport(rig, leds, reset: true, written: () => Write(rig, m)), 0, m);
        });
        On(One, (rig, _, k, m, up) =>
        {
            Take(rig, k);
            rig.SubmitIn(rig.PrimaryIn, 64);
            Expect("an import after a plug-out of HIDMaestro's reads nothing again", NextImport(rig, leds, ours: true, reset: true), 0);
        });
        On(WithMouse, (rig, pack, k, m, up) =>
        {
            // Play/Pause.
            Take(rig, pack.PackConsumer(new ushort[] { 0xCD }, new KeyboardMouseBuffers()).ToArray());
            rig.SubmitIn(rig.PrimaryIn, 64);
            Expect("a media key held as the connection ended is not pressed again", NextImport(rig, leds), 0);
        });
        On(One, (rig, _, k, m, up) =>
        {
            Take(rig, k);
            Take(rig, up);
            rig.SubmitIn(rig.PrimaryIn, 64);
            Expect("a key pressed while the keyboard is away goes down on the next import, once Windows has sent the LED state",
                   NextImport(rig, leds, meanwhile: () => Write(rig, k)), 0, k);
        });
        On(One, (rig, _, k, m, up) =>
        {
            Take(rig, k);
            Take(rig, up);
            rig.SubmitIn(rig.PrimaryIn, 64);
            rig.Device.DetachConnection(rig.Connection);
            Write(rig, k);
            rig.Device.TryClaimConnection(rig.Connection);
            Leds(rig);
            rig.SubmitIn(rig.PrimaryIn, 64);
            var first = rig.NextWithin(UsbipEmulatedDevice.LedWaitMs / 2);
            Check("a key pressed while the keyboard is away goes to the first read when the LED state came before it",
                  first.Data != null && first.Data.SequenceEqual(k), $"read {first}");
        });
        On(One, (rig, _, k, m, up) =>
        {
            Take(rig, k);
            rig.SubmitIn(rig.PrimaryIn, 64);
            Expect("reports written while the import waits for Windows follow in order",
                   NextImport(rig, leds, written: () => { Write(rig, up); Write(rig, m); Write(rig, up); }), 0, k, up, m, up);
        });
        On(One, (rig, _, k, m, up) =>
        {
            Take(rig, k);
            Take(rig, up);
            Expect("a keyboard whose LED report does not come goes on after its time", NextImport(rig), 950, k, up);
        });
        On(One, (rig, _, k, m, up) =>
        {
            Take(rig, k);
            Take(rig, up);
            rig.Device.DetachConnection(rig.Connection);
            rig.Device.TryClaimConnection(rig.Connection);
            rig.SubmitIn(rig.PrimaryIn, 64);
            rig.SubmitIn(rig.PrimaryIn, 64);
            bool quiet = rig.NextWithin(60).Data == null;
            bool owed = EndWait(rig);
            var a = rig.NextWithin(300);
            var b = rig.NextWithin(300);
            Check("a Dispose while the import waits sends the key down and up first",
                  quiet && owed && a.Data != null && a.Data.SequenceEqual(k) && b.Data != null && b.Data.SequenceEqual(up),
                  $"quiet {quiet}, owed {owed}, read {a}, then {b}");
        });
        On(One, (rig, _, k, m, up) =>
        {
            Take(rig, k);
            rig.Device.DetachConnection(rig.Connection);
            var dispose = System.Threading.Tasks.Task.Run(() => EndWait(rig));
            bool waits = !dispose.Wait(150);
            rig.Device.TryClaimConnection(rig.Connection);
            rig.SubmitIn(rig.PrimaryIn, 64);
            rig.SubmitIn(rig.PrimaryIn, 64);
            var read = System.Diagnostics.Stopwatch.StartNew();
            var a = rig.NextWithin(1000);
            double ms = read.Elapsed.TotalMilliseconds;
            bool owed = dispose.Wait(Hang) && dispose.Result;
            rig.Report(up);
            var b = rig.NextWithin(1000);
            Check("a Dispose while the keyboard is away waits for the next import and sends the key down and up on it",
                  waits && owed && a.Data != null && a.Data.SequenceEqual(k) && ms >= 45 && b.Data != null && b.Data.SequenceEqual(up),
                  $"waited {waits}, owed {owed}, read {a} {ms:F0} ms after the first read, then {b}");
        });
        On(One, (rig, _, k, m, up) =>
        {
            Take(rig, k);
            rig.Device.DetachConnection(rig.Connection);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            bool owed = EndWait(rig);
            double ms = sw.Elapsed.TotalMilliseconds;
            bool brief = EndWait(rig, false) && sw.Elapsed.TotalMilliseconds - ms < 500;
            Check("a Dispose goes on after two seconds when the keyboard does not come back, and at once when it may not wait",
                  owed && ms is >= 1900 and < 10_000 && brief, $"owed {owed}, went on after {ms:F0} ms, at once {brief}");
        });

        static bool EndWait(HandoffRig rig, bool wait = true) => rig.Device.EndStateWait(wait);
    }

    /// <summary>The same for a mouse button. The movement in the two reports
    /// is not made again.</summary>
    static void ButtonAfterAnEnd()
    {
        var mouse = Catalog("logitech-g502-hero");
        var pack = mouse.GetOrBuildKeyboardMousePacker();
        var b = new KeyboardMouseBuffers();
        byte[] Move(HMMouseButtons buttons, int x, int y)
        {
            uint extra = 0;
            bool sent = true;
            return pack.PackMouse(new HMMouseState { Buttons = buttons, X = x, Y = y }, ref extra, ref sent, b)[0].ToArray();
        }
        byte[] down = Move(HMMouseButtons.Left, 25, -7), up = Move(HMMouseButtons.None, 3, 4);
        using var rig = new HandoffRig(mouse, HandoffIndex + 70);
        rig.SubmitIn(rig.PrimaryIn, down.Length);
        rig.Report(down);
        var first = rig.NextWithin(Hang);
        rig.SubmitIn(rig.PrimaryIn, down.Length);
        rig.Report(up);
        var second = rig.NextWithin(Hang);
        var (got, ms) = NextImport(rig);
        string still = Convert.ToHexString(Move(HMMouseButtons.Left, 0, 0)), rest = Convert.ToHexString(Move(HMMouseButtons.None, 0, 0));
        // Every button is up now, and the host has read that.
        var free = NextImport(rig, reset: true, written: () => rig.Report(up));
        Check("a mouse with every button up at the end and at the next import's first read moves at once",
              free.Got.SequenceEqual(new[] { Convert.ToHexString(up) }) && free.FirstMs < 200,
              $"read {(free.Got.Count == 0 ? "nothing" : string.Join(", ", free.Got))} after {free.FirstMs:F0} ms");
        Check("a mouse button whose release was on its way when the connection ended goes down and up on the next import, half a second after its first read and with no movement",
              first.Data != null && first.Data.SequenceEqual(down) && second.Data != null && second.Data.SequenceEqual(up) && got.SequenceEqual(new[] { still, rest }) && ms >= 450,
              $"first {first}, then {second}, next import read {(got.Count == 0 ? "nothing" : string.Join(", ", got))} after {ms:F0} ms");
    }

    /// <summary>An import that drops takes its streams with it: IsStreaming
    /// reads false and StreamingChanged says so at once.</summary>
    static void StreamEndsWithImport(ControllerProfile ds)
    {
        using var rig = new HandoffRig(ds, HandoffIndex + 45);
        var engine = AudioOf(rig.Device);
        var audio = new HMUsbAudio(ds, engine);
        var raised = new System.Collections.Concurrent.ConcurrentQueue<bool>();
        audio.Output.StreamingChanged += (_, on) => raised.Enqueue(on);
        engine.SetAltSetting(InterfaceOf(ds, "audioStreamingOut"), 1);
        bool open = audio.Output.IsStreaming && WaitUntil(() => raised.Count == 1, Hang);
        rig.Device.DetachConnection(rig.Connection);
        bool closed = !audio.Output.IsStreaming;
        bool told = WaitUntil(() => raised.Count == 2, Hang) && raised.SequenceEqual(new[] { true, false });
        Check("a stream ends with its import, and the program hears of it", open && closed && told,
              $"open {open}, closed {closed}, raised {string.Join(", ", raised)}");
    }

    static byte InterfaceOf(ControllerProfile profile, string function) =>
        UsbPresentation.Resolve(profile).Spec.Interfaces.First(i => i.Function == function).InterfaceNumber;

    /// <summary>Each direction keeps its own time: a stream that closes
    /// leaves the other's cursor where it is.</summary>
    static void StreamsApart(ControllerProfile ds)
    {
        using var engine = new UsbAudioEngine(ds, (_, _, _) => { });
        var t = typeof(UsbAudioEngine);
        FieldInfo speaker = t.GetField("_outCursor", Private)!, microphone = t.GetField("_inCursor", Private)!;
        byte outs = InterfaceOf(ds, "audioStreamingOut"), ins = InterfaceOf(ds, "audioStreamingIn");
        (long, long) After(byte closes)
        {
            speaker.SetValue(engine, 1000L);
            microphone.SetValue(engine, 2000L);
            engine.SetAltSetting(closes, 0);
            return ((long)speaker.GetValue(engine)!, (long)microphone.GetValue(engine)!);
        }
        var mic = After(ins);
        var spk = After(outs);
        Check("a stream that closes leaves the other stream's time alone", mic == (1000, 0) && spk == (0, 2000),
              $"microphone closed: speaker {mic.Item1}, microphone {mic.Item2}. Speaker closed: {spk.Item1}, {spk.Item2}");
    }

    /// <summary>What was fed while nobody recorded is gone when a recording
    /// starts, in whole frames, and what is fed while one runs stays.</summary>
    static void RecordingStartsNow(ControllerProfile ds)
    {
        using var engine = new UsbAudioEngine(ds, (_, _, _) => { });
        byte ins = InterfaceOf(ds, "audioStreamingIn");
        engine.SubmitMicSamples(new byte[4000]);
        int before = engine.MicBufferedBytes;
        engine.SetAltSetting(ins, 1);
        int opened = engine.MicBufferedBytes;
        engine.SubmitMicSamples(new byte[400]);
        engine.SetAltSetting(ins, 1);
        int again = engine.MicBufferedBytes;
        engine.SetAltSetting(ins, 0);
        engine.SubmitMicSamples(new byte[6]);
        engine.SetAltSetting(ins, 1);
        int partial = engine.MicBufferedBytes;
        Check("a recording starts without the sound from before it, and a frame cut in two keeps its place",
              before == 4000 && opened == 0 && again == 400 && partial == 2,
              $"{before} bytes before, {opened} once open, {again} after a second open, {partial} of a cut frame");
    }

    static void MicrophonePacketSize(ControllerProfile ds)
    {
        using var engine = new UsbAudioEngine(ds, (_, _, _) => { });
        int Of(params uint[] lengths)
        {
            var urb = engine.RentUrb(lengths.Length, 0);
            for (int i = 0; i < lengths.Length; i++) urb.Packets[i] = ((uint)(i * 200), lengths[i]);
            return UsbAudioEngine.MicBytesPerPacket(urb, 192);
        }
        int even = Of(196, 196, 196), last = Of(196, 196, 100), first = Of(100, 196);
        Check("a microphone packet carries one interval and never more than the transfer's shortest packet holds",
              even == 192 && last == 100 && first == 100, $"{even}, {last}, {first}");
    }

    /// <summary>A transfer that completes after Dispose raises nothing.</summary>
    static void NoFramesAfterDispose(ControllerProfile ds)
    {
        var engine = new UsbAudioEngine(ds, (_, _, _) => { });
        int raised = 0;
        engine.OutFrames += _ => raised++;
        engine.OutSubmitted += _ => raised++;
        var complete = typeof(UsbAudioEngine).GetMethod("CompleteIso", Private)!;
        complete.Invoke(engine, new object[] { OutUrb(engine, 1, 1, new byte[] { 1, 0, 0, 0 }) });
        int before = raised;
        engine.Dispose();
        complete.Invoke(engine, new object[] { OutUrb(engine, 2, 1, new byte[] { 2, 0, 0, 0 }) });
        Check("no audio event comes after Dispose", before == 2 && raised == 2, $"{before} before, {raised} in all");
    }

    [DllImport("kernelbase.dll")]
    static extern void QueryInterruptTime(out ulong interruptTime);

    /// <summary>A transfer says it began as many milliseconds ago as it has
    /// packets, on Windows' interrupt time, which is the bus time the root
    /// hub's filter gives. Beside a filter that counts otherwise it says
    /// 0.</summary>
    static void StartFrameOnTheBusClock(ControllerProfile ds)
    {
        using var engine = new UsbAudioEngine(ds, (_, _, _) => { });
        var clock = typeof(UsbAudioEngine).GetField("_frameClock", Private)!;
        var complete = typeof(UsbAudioEngine).GetMethod("CompleteIso", Private)!;
        (int Frame, long From, long To) One(bool isIn, int packets)
        {
            var urb = OutUrb(engine, 9, packets, new byte[packets * 4]);
            urb.IsIn = isIn;
            QueryInterruptTime(out ulong a);
            complete.Invoke(engine, new object[] { urb });
            QueryInterruptTime(out ulong b);
            return (urb.StartFrame, (long)(a / 10_000), (long)(b / 10_000));
        }
        static bool Fits((int Frame, long From, long To) x, int packets) =>
            x.Frame >= unchecked((int)(uint)x.From) - packets && x.Frame <= unchecked((int)(uint)x.To) - packets;
        clock.SetValue(engine, 1);
        var mic = One(true, 10);
        var speaker = One(false, 10);
        clock.SetValue(engine, 2);
        var other = One(true, 10);
        Check("a transfer's start frame is on the bus clock of the root hub's filter, and 0 where the hub counts otherwise",
              Fits(mic, 10) && Fits(speaker, 10) && other.Frame == 0,
              $"microphone {mic.Frame} at {mic.To}, speaker {speaker.Frame} at {speaker.To}, other filter {other.Frame}");
    }
}
