// How a stream starts: with the sound of its own time, whole, and on the bus
// clock the root hub has at that moment, whether SET_INTERFACE opens it or
// only its traffic does. The engine alone, in process and in real time, with
// this thread as the host. Then a device whose question to Windows for that
// clock is held, which must stop none of its reads, control requests and
// sound.

using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;

using HIDMaestro;
using HIDMaestro.Internal;
using HIDMaestro.Internal.Usbip;

internal static partial class Program
{
    static void StreamStartsOffline(ControllerProfile ds)
    {
        Console.WriteLine("\n-- How a stream starts --");
        Contained("the bus clock of a stream", () => ClockAtEachStart(ds));
        Contained("the bus clock before the first answer", () => ClockBeforeTheAnswer(ds));
        foreach (bool setInterface in new[] { true, false })
            Contained("a held question for the bus clock", () => HeldClockQuestion(ds, setInterface));
        foreach (var (what, parked, packets) in new[]
        {
            ("a recording that only its traffic opens", false, 10),
            ("a recording on an interface SET_INTERFACE has parked", true, 10),
            ("a recording on a parked interface, 150 ms a transfer", true, 150),
            ("a recording that only its traffic opens, 220 ms a transfer", false, 220),
        })
            Contained(what, () => StreamIsWhole(ds, what, isIn: true, parked, packets));
        Contained("a recording soon after another", () => SecondRecording(ds));
        foreach (var (what, parked, packets) in new[]
        {
            ("a playback on an interface SET_INTERFACE has parked", true, 10),
            ("a playback that only its traffic opens, 220 ms a transfer", false, 220),
        })
            Contained(what, () => StreamIsWhole(ds, what, isIn: false, parked, packets));
    }

    /// <summary>Submits one transfer as the host does.</summary>
    static void HostTransfer(UsbAudioEngine engine, byte iface, bool isIn, uint seq, int packets, byte[] pcm)
    {
        int capacity = isIn ? 196 : pcm.Length / packets;
        var urb = engine.RentUrb(packets, pcm.Length);
        urb.Seqnum = seq;
        urb.IsIn = isIn;
        urb.TransferBufferLength = packets * capacity;
        urb.InterfaceNumber = iface;
        urb.AltSetting = 1;
        for (int i = 0; i < packets; i++) urb.Packets[i] = ((uint)(i * capacity), (uint)capacity);
        pcm.CopyTo(urb.OutPayload, 0);
        engine.SubmitIso(urb);
    }

    /// <summary>The hub's filter can change between two streams of one
    /// device, as its hub restarts. The engine here still holds the other
    /// filter's clock when a stream starts. The start asks for the clock, and
    /// from the answer on the transfers must be on the one the hub has
    /// now.</summary>
    static void ClockAtEachStart(ControllerProfile ds)
    {
        var clock = typeof(UsbAudioEngine).GetField("_frameClock", Private)!;
        long from = Stopwatch.GetTimestamp();
        bool follows = UsbipDriverInstaller.BusTimeIsInterruptTime();
        double ms = Stopwatch.GetElapsedTime(from).TotalMilliseconds;
        Console.WriteLine($"  this PC's hub gives {(follows ? "Windows' interrupt time" : "another count")}, read in {ms:F2} ms");
        foreach (string function in new[] { "audioStreamingIn", "audioStreamingOut" })
            foreach (string start in new[] { "SET_INTERFACE opens", "only its traffic opens", "starts on a parked interface" })
            {
                using var answered = new SemaphoreSlim(0);
                int frame = 0;
                long at = 0;
                using var engine = new UsbAudioEngine(ds, (urb, _, _) =>
                {
                    QueryInterruptTime(out ulong now);
                    frame = urb.StartFrame;
                    at = (long)(now / 10_000);
                    answered.Release();
                });
                byte iface = InterfaceOf(ds, function);
                if (start == "starts on a parked interface")
                {
                    engine.SetAltSetting(iface, 1);
                    engine.SetAltSetting(iface, 0);
                }
                clock.SetValue(engine, follows ? 2 : 1);
                if (start == "SET_INTERFACE opens") engine.SetAltSetting(iface, 1);
                const int Packets = 10;
                bool isIn = function == "audioStreamingIn";
                byte[] pcm = isIn ? Array.Empty<byte>() : new byte[Packets * 384];
                HostTransfer(engine, iface, isIn, 1, Packets, pcm);
                bool came = answered.Wait(Hang) && ClockAnswered(engine);
                HostTransfer(engine, iface, isIn, 2, Packets, pcm);
                came &= answered.Wait(Hang);
                // A second for a pump that lost the processor in between.
                int age = unchecked((int)(uint)at - frame);
                Check($"{(isIn ? "a recording" : "a playback")} that {start} is on the bus clock the hub has then",
                      came && (follows ? age is >= Packets and < 1000 : frame == 0),
                      came ? $"start frame {frame}, {age} ms before its answer" : "no answer");
            }
    }

    /// <summary>Waits until every question for the bus clock has its
    /// answer.</summary>
    static bool ClockAnswered(UsbAudioEngine engine)
    {
        var questions = typeof(UsbAudioEngine).GetField("_clockQuestions", Private)!;
        return WaitUntil(() => (int)questions.GetValue(engine)! == 0, Hang);
    }

    /// <summary>The question for the hub's filter, held as Windows holds it
    /// while it installs another device, until <see cref="Release"/>. The
    /// answer is then the other clock, whose start frame is 0. A question on
    /// a thread that must not wait is noted and not held.</summary>
    sealed class ClockHold : IDisposable
    {
        readonly ManualResetEventSlim _release = new();
        readonly ManualResetEventSlim _asked = new();
        Thread? _asker;

        public ClockHold() => UsbAudioEngine.FrameClockAnswer = () =>
        {
            Volatile.Write(ref _asker, Thread.CurrentThread);
            _asked.Set();
            if (!MustNotWait(Thread.CurrentThread)) _release.Wait(Hang);
            return 2;
        };

        public Func<Thread, bool> MustNotWait = _ => false;

        /// <summary>Waits until a thread asks.</summary>
        public bool Asked() => _asked.Wait(Hang);

        public Thread? Asker => Volatile.Read(ref _asker);

        /// <summary>A thread that must not wait asked.</summary>
        public bool Misplaced => Asker is { } t && MustNotWait(t);

        public void Release() => _release.Set();

        public void Dispose()
        {
            _release.Set();
            UsbAudioEngine.FrameClockAnswer = null;
        }
    }

    /// <summary>A stream that starts before the first answer is on Windows'
    /// interrupt time, and on the clock of the answer once it is
    /// there.</summary>
    static void ClockBeforeTheAnswer(ControllerProfile ds)
    {
        const int Packets = 10;
        using var hold = new ClockHold();
        var host = Thread.CurrentThread;
        hold.MustNotWait = t => t == host;
        using var answered = new SemaphoreSlim(0);
        int frame = 0;
        long at = 0;
        using var engine = new UsbAudioEngine(ds, (urb, _, _) =>
        {
            QueryInterruptTime(out ulong now);
            frame = urb.StartFrame;
            at = (long)(now / 10_000);
            answered.Release();
        });
        byte iface = InterfaceOf(ds, "audioStreamingIn");
        HostTransfer(engine, iface, true, 1, Packets, Array.Empty<byte>());
        bool came = hold.Asked() && answered.Wait(Hang);
        int first = frame, age = unchecked((int)(uint)at - frame);
        hold.Release();
        came &= ClockAnswered(engine);
        HostTransfer(engine, iface, true, 2, Packets, Array.Empty<byte>());
        came &= answered.Wait(Hang);
        Check("a stream that starts before the first answer is on Windows' interrupt time, and on the answered clock after it",
              came && first != 0 && age is >= Packets and < 1000 && frame == 0,
              came ? $"start frame {first}, {age} ms before its answer, then {frame}" : "no answer");
    }

    /// <summary>A thread in place of the connection's reader starts the
    /// microphone and the speaker while the question for the hub's filter is
    /// held. Once it is, the thread sends another transfer of each, an input
    /// read and a volume request. All of them must be answered with the
    /// question still held. The wait ends with the last answer, or with a
    /// question on the reader or the audio pump, which would keep them
    /// waiting, so the check needs no time limit of its own.</summary>
    static void HeldClockQuestion(ControllerProfile ds, bool setInterface)
    {
        const int Packets = 10;
        using var hold = new ClockHold();
        using var rig = new HandoffRig(ds, HandoffIndex + (setInterface ? 70 : 71));
        var engine = AudioOf(rig.Device);
        var pump = (Thread)typeof(UsbAudioEngine).GetField("_thread", Private)!.GetValue(engine)!;
        byte mic = InterfaceOf(ds, "audioStreamingIn"), speaker = InterfaceOf(ds, "audioStreamingOut");
        byte EndpointOf(byte iface) => rig.Device.Descriptors.Endpoints.First(e => e.Value.InterfaceNumber == iface && e.Value.TransferType == 1).Key;
        byte micEp = EndpointOf(mic), speakerEp = EndpointOf(speaker);

        void Transfers()
        {
            rig.SubmitIsoIn(micEp, Packets, 196);
            rig.SubmitIsoOut(speakerEp, Packets, 392);
        }
        uint read = 0;
        var reader = new Thread(() =>
        {
            if (setInterface)
            {
                rig.ControlOut(0x01, 0x0B, 1, mic, Array.Empty<byte>());
                rig.ControlOut(0x01, 0x0B, 1, speaker, Array.Empty<byte>());
            }
            Transfers();
            if (!hold.Asked()) return;
            Transfers();
            rig.ControlOut(0x21, 0x01, 0x0200, 0x0200, new byte[] { 0x00, 0xF0 });   // SET_CUR(volume)
            Volatile.Write(ref read, rig.SubmitIn(rig.PrimaryIn, 64));
            rig.Frame(71);
        }) { IsBackground = true, Name = "S43 reader" };
        hold.MustNotWait = t => t == reader || t == pump;

        int expected = setInterface ? 8 : 6;
        var got = new System.Collections.Generic.List<HandoffRig.Message>();
        reader.Start();
        bool ended = WaitUntil(() =>
        {
            while (rig.Available > 0) got.Add(rig.Next());
            return got.Count >= expected || hold.Misplaced;
        }, Hang);
        string? asker = hold.Asker?.Name;
        bool misplaced = hold.Misplaced;
        bool readAnswered = got.Any(m => m.IsFrame(Volatile.Read(ref read), 71));
        hold.Release();
        bool counted = reader.Join(Hang) && ClockAnswered(engine)
            && (int)typeof(UsbAudioEngine).GetField("_frameClock", Private)!.GetValue(engine)! == 2;
        Check($"while Windows holds the question for the hub's filter, reads, control requests and both sound streams go on ({(setInterface ? "SET_INTERFACE opens the streams" : "only traffic opens the streams")})",
              ended && !misplaced && readAnswered && got.Count == expected && got.All(m => m.Status == 0) && counted,
              misplaced ? $"asked on {asker}, which must not wait, with {got.Count} of {expected} answered"
                        : $"{got.Count} of {expected} answered, the read {readAnswered}, the late answer counts {counted}");
    }

    /// <summary>An import asks for the clock before a stream starts, and
    /// answers the host while Windows holds the question.</summary>
    static void HeldClockQuestionAtImport(UsbipServer server, ControllerProfile ds)
    {
        using var hold = new ClockHold();
        var (device, cl) = Attach(server, ds);
        bool asked = hold.Asked();
        var descriptor = cl.ControlIn(0x80, 0x06, 0x0100, 0, 18);
        uint seq = cl.NextSeq();
        cl.SendSubmitIsoOut(seq, 1, new byte[10 * 392], 10, 392);
        var played = cl.ReadRet(seq);
        hold.Release();
        bool counted = ClockAnswered(AudioOf(device));
        Check("an import asks for the hub's filter at once, and answers the host while Windows holds the question",
              asked && descriptor.Status == 0 && played.Status == 0 && counted,
              $"asked {asked}, descriptor status {descriptor.Status}, sound status {played.Status}, answered in the end {counted}");
        server.Unregister(device);
        device.Dispose();
        SharedMemoryIO.DestroyController(TeardownIndex);
        cl.Dispose();
    }

    /// <summary>A stream of numbered frames from its first transfer until
    /// well after its traffic counts as an open stream. A microphone's
    /// program has fed for a while when the recording starts, and goes on
    /// feeding ahead of it. Every frame from the start on must arrive, in
    /// order, none from before it, and the stream opens once.</summary>
    static void StreamIsWhole(ControllerProfile ds, string what, bool isIn, bool parked, int packets)
    {
        const int PerMs = 48;
        const byte Before = 0x11, During = 0x22;
        byte iface = InterfaceOf(ds, isIn ? "audioStreamingIn" : "audioStreamingOut");
        int frameBytes = isIn ? 4 : 8;
        // Past the 200 ms after which traffic on a parked interface counts,
        // and past the 200 ms after which a stream with none is over.
        int transfers = Math.Max(4, 500 / packets);
        // How far ahead the program feeds: more than one transfer takes, so
        // sound waits in the ring as each transfer arrives. The ring holds
        // 256 ms.
        int ahead = Math.Max(60, packets + 20);

        for (int attempt = 1; ; attempt++)
        {
            var heard = new MemoryStream();
            var raised = new ConcurrentQueue<byte>();
            using var answered = new SemaphoreSlim(0);
            using var engine = new UsbAudioEngine(ds, (_, data, _) =>
            {
                if (isIn) lock (heard) heard.Write(data);
                answered.Release();
            });
            if (!isIn) engine.OutFrames += pcm => { lock (heard) heard.Write(pcm.Span); };
            engine.AltSettingChanged += (i, alt) => { if (i == iface) raised.Enqueue(alt); };
            if (parked)
            {
                engine.SetAltSetting(iface, 1);
                engine.SetAltSetting(iface, 0);
                WaitUntil(() => raised.Count == 2, Hang);
                raised.Clear();
            }

            // Frame n holds n, and the mark of the time it belongs to.
            int next = 1;
            byte[] Frames(int count, byte mark)
            {
                var b = new byte[count * frameBytes];
                for (int f = 0; f < count; f++, next++)
                {
                    b[f * frameBytes] = (byte)next;
                    b[f * frameBytes + 1] = (byte)(next >> 8);
                    b[f * frameBytes + 2] = (byte)(next >> 16);
                    b[f * frameBytes + 3] = mark;
                }
                return b;
            }
            void Feed()
            {
                int room = ahead * PerMs - engine.MicBufferedBytes / frameBytes;
                if (isIn && room > 0) engine.SubmitMicSamples(Frames(room, During));
            }
            // How late each transfer comes after the end of the one before
            // it, by the engine's own rule for the ends. Below zero while
            // this thread keeps up, since one is always in flight.
            var clock = Stopwatch.StartNew();
            double end = 0, late = double.MinValue;
            uint seq = 0;
            void Transfer()
            {
                byte[] pcm = isIn ? Array.Empty<byte>() : Frames(packets * PerMs, During);
                double now = clock.Elapsed.TotalMilliseconds;
                if (seq == 0) end = now;
                late = Math.Max(late, now - end);
                end = Math.Max(end, now - 50) + packets;
                HostTransfer(engine, iface, isIn, ++seq, packets, pcm);
            }

            if (isIn)
            {
                engine.SubmitMicSamples(Frames(200 * PerMs, Before));
                next = 1;
            }
            // Two transfers in flight, as Windows' driver keeps them.
            Transfer();
            Feed();
            Transfer();
            bool all = true;
            for (int n = 0; n < transfers && all; n++)
            {
                all = answered.Wait(Hang);
                Transfer();
                Feed();
            }
            byte alt = engine.GetAltSetting(iface);
            late = Math.Max(late, clock.Elapsed.TotalMilliseconds - end);
            // All that was raised while the stream ran, or the first one from
            // an event thread that comes late.
            var events = raised.ToArray();
            if (events.Length == 0 && WaitUntil(() => !raised.IsEmpty, 2000)) events = raised.Take(1).ToArray();
            byte[] got;
            lock (heard) got = heard.ToArray();

            // This thread or the pump lost the processor for so long that
            // the traffic had a pause: the run says nothing, and another one
            // follows.
            if (late > 40 && attempt < 10)
            {
                Console.WriteLine($"  {what}: a transfer came {late:F0} ms late, once more");
                continue;
            }
            int before = 0, missing = 0, sound = 0, last = 0;
            for (int at = 0; at + frameBytes <= got.Length; at += frameBytes)
            {
                int number = got[at] | got[at + 1] << 8 | got[at + 2] << 16;
                if (number == 0) continue; // silence
                if (got[at + 3] == Before) { before++; continue; }
                missing += Math.Abs(number - last - 1);
                last = number;
                sound++;
            }
            Check($"{what} is whole from its first transfer, with nothing from before it",
                  all && before == 0 && missing == 0 && sound >= transfers * packets * PerMs * 9 / 10,
                  $"{sound / (double)PerMs:F0} ms heard in {transfers * packets} ms, {before / (double)PerMs:F0} ms from before it, {missing / (double)PerMs:F0} ms missing");
            Check($"{what} opens once and stays open", alt == 1 && events.SequenceEqual(new byte[] { 1 }),
                  $"setting {alt}, raised {string.Join(", ", events)}");
            return;
        }
    }

    /// <summary>Two recordings that only their traffic tells apart. The
    /// second comes 220 ms after the first ended, so the first is over,
    /// while the pump sleeps for up to 250 ms and has not closed it. What the
    /// program fed in the pause is from before the second one.</summary>
    static void SecondRecording(ControllerProfile ds)
    {
        byte iface = InterfaceOf(ds, "audioStreamingIn");
        var heard = new MemoryStream();
        var raised = new ConcurrentQueue<byte>();
        using var answered = new SemaphoreSlim(0);
        using var engine = new UsbAudioEngine(ds, (_, data, _) =>
        {
            lock (heard) heard.Write(data);
            answered.Release();
        });
        engine.AltSettingChanged += (i, alt) => { if (i == iface) raised.Enqueue(alt); };
        uint seq = 0;
        bool Record(int transfers)
        {
            for (int n = 0; n < transfers; n++) HostTransfer(engine, iface, isIn: true, ++seq, 10, Array.Empty<byte>());
            bool all = true;
            for (int n = 0; n < transfers; n++) all &= answered.Wait(Hang);
            return all;
        }
        bool first = Record(3);
        long end = Stopwatch.GetTimestamp();
        lock (heard) heard.SetLength(0);
        engine.SubmitMicSamples(Enumerable.Repeat((byte)0x11, 192 * 100).ToArray());
        while (Stopwatch.GetElapsedTime(end).TotalMilliseconds < 220) Thread.Sleep(1);
        bool second = Record(3);
        byte[] got;
        lock (heard) got = heard.ToArray();
        WaitUntil(() => raised.Count >= 3, 2000);
        var events = raised.Take(3).ToArray();
        int before = got.Count(b => b != 0);
        Check("a recording soon after another one's end starts without the sound fed between them",
              first && second && got.Length == 3 * 1920 && before == 0 && events.SequenceEqual(new byte[] { 1, 0, 1 }),
              $"{before / 192.0:F0} ms from before it, raised {string.Join(", ", events)}");
    }
}
