// An OUT transfer's PCM at its arrival: HMAudioOutput.FramesSubmitted over
// UsbAudioEngine.OutSubmitted, beside FramesReceived, which carries the same
// PCM at the end of the transfer's window. On the wire through a client, and
// on audio engines of the probe's own.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;

using HIDMaestro;
using HIDMaestro.Internal;
using HIDMaestro.Internal.Usbip;

internal static partial class Program
{
    static void Arrivals(HMContext ctx, UsbipServer server)
    {
        Console.WriteLine("\n-- An OUT URB's PCM at its arrival --");
        var profile = ctx.GetProfile("dualsense-composite")!.Inner;
        ArrivalsOnTheWire(profile, server);
        ArrivalSubscription(profile);
        ArrivalAndEndTogether(profile);
        ArrivalsAndEndsInOrder(profile);
        ArrivalMemory(profile);
        ArrivalHandlerDisposes(profile);
    }

    /// <summary>Five URBs of 1.024 s each, so the last one's window ends five
    /// seconds after it came. All five arrivals are raised at once, and the
    /// ones the host then takes back raise nothing more.</summary>
    static void ArrivalsOnTheWire(ControllerProfile profile, UsbipServer server)
    {
        const int Urbs = 5, Pkts = 1024, Per = 4;
        var device = new UsbipEmulatedDevice(profile, Index);
        server.Register(device);
        try
        {
            using var cl = new Client(server.Port);
            cl.SendImport(device.BusId);
            cl.ReadExactly(8);
            cl.ReadExactly(312);
            var audio = new HMUsbAudio(profile, device);
            var heard = new List<(bool Arrival, byte[] Pcm)>();
            audio.Output.FramesSubmitted += (_, _) => throw new InvalidOperationException("a throwing FramesSubmitted handler");
            audio.Output.FramesSubmitted += (_, pcm) => { lock (heard) heard.Add((true, pcm.ToArray())); };
            audio.Output.FramesReceived += (_, pcm) => { lock (heard) heard.Add((false, pcm.ToArray())); };

            var sent = Enumerable.Range(0, Urbs).Select(u => MakePattern(Pkts * Per, (byte)(0x11 * (u + 1)))).ToArray();
            var seqs = new uint[Urbs];
            for (int u = 0; u < Urbs; u++)
            {
                seqs[u] = cl.NextSeq();
                cl.SendSubmitIsoOut(seqs[u], 1, sent[u], Pkts, Per);
            }
            int Arrived() { lock (heard) return heard.Count(h => h.Arrival); }
            int Ended() { lock (heard) return heard.Count(h => !h.Arrival); }
            WaitUntil(() => Arrived() >= Urbs, Hang);
            int endedMeanwhile = Ended();
            byte[][] arrivals;
            lock (heard) arrivals = heard.Where(h => h.Arrival).Select(h => h.Pcm).ToArray();
            Check("FramesSubmitted carries every OUT URB's bytes, in the order they came, past a handler that throws",
                  arrivals.Length == Urbs && arrivals.Zip(sent, (a, b) => a.SequenceEqual(b)).All(b => b),
                  $"{arrivals.Length} of {Urbs}");
            Check("it carries them at their arrival: FramesReceived had not yet carried the last one, whose window ends 5 s later",
                  endedMeanwhile < Urbs, $"{endedMeanwhile} of {Urbs} had ended");

            // The host takes back all but the first.
            var back = new List<int>();
            for (int u = Urbs - 1; u >= 1; u--)
            {
                uint unlink = cl.NextSeq();
                cl.SendUnlink(unlink, seqs[u]);
                if (cl.ReadRetUnlink(unlink) == -104) back.Add(u);
            }
            for (int u = 0; u < Urbs; u++)
                if (!back.Contains(u)) cl.ReadRet(seqs[u]);
            WaitUntil(() => Ended() >= Urbs - back.Count, Hang);
            byte[][] ends;
            lock (heard) ends = heard.Where(h => !h.Arrival).Select(h => h.Pcm).ToArray();
            Check("an OUT URB the host takes back after its arrival raises nothing more",
                  back.Count > 0 && ends.Length == Urbs - back.Count && Arrived() == Urbs
                  && back.All(u => !ends.Any(e => e.SequenceEqual(sent[u]))),
                  $"{back.Count} taken back, {ends.Length} ended, {Arrived()} arrivals");
            var st = cl.ControlIn(0x80, 0x00, 0, 0, 2);
            Check("the connection answers GET_STATUS after them", st.Status == 0 && st.Data.Length == 2, $"status {st.Status}");
        }
        catch (Exception e)
        {
            Check("the device answered", false, $"{e.GetType().Name}: {e.Message}");
        }
        finally
        {
            server.Unregister(device);
            device.Dispose();
            SharedMemoryIO.DestroyController(Index);
        }
    }

    /// <summary>The engine wakes its pump for an arrival only while
    /// OutSubmitted has a subscriber, and FramesSubmitted subscribes only
    /// while it has one itself.</summary>
    static void ArrivalSubscription(ControllerProfile profile)
    {
        using var engine = new UsbAudioEngine(profile, (_, _, _) => { });
        var output = new HMUsbAudio(profile, engine).Output;
        var field = typeof(UsbAudioEngine).GetField(nameof(UsbAudioEngine.OutSubmitted), Private)!;
        bool Wanted() => field.GetValue(engine) != null;
        Action<HMAudioOutput, ReadOnlyMemory<byte>> first = (_, _) => { }, second = (_, _) => { };
        bool before = Wanted();
        output.FramesSubmitted += first;
        output.FramesSubmitted += second;
        bool two = Wanted();
        output.FramesSubmitted -= first;
        bool one = Wanted();
        output.FramesSubmitted -= second;
        bool none = Wanted();
        output.FramesSubmitted -= second;
        output.FramesSubmitted += first;
        bool again = Wanted();
        Check("the engine reports arrivals only while FramesSubmitted has a subscriber",
              !before && two && one && !none && again, $"before {before}, two {two}, one {one}, none {none}, again {again}");
    }

    static UsbAudioEngine.PendingIso OutUrb(UsbAudioEngine engine, uint seq, int packets, byte[] pcm)
    {
        var urb = engine.RentUrb(packets, pcm.Length);
        urb.Seqnum = seq;
        urb.IsIn = false;
        urb.TransferBufferLength = pcm.Length;
        // Alternate setting 0: no stream state is inferred, and no event of
        // it is raised.
        urb.AltSetting = 0;
        for (int i = 0; i < packets; i++) urb.Packets[i] = ((uint)(i * (pcm.Length / packets)), (uint)(pcm.Length / packets));
        pcm.CopyTo(urb.OutPayload, 0);
        return urb;
    }

    /// <summary>An URB that is due at once can come between the pass's look
    /// for arrivals and its look for due URBs. The pump then raises both
    /// events as it completes the URB, the arrival first. One whose arrival
    /// is raised already gets the end alone, and an empty one gets
    /// neither.</summary>
    static void ArrivalAndEndTogether(ControllerProfile profile)
    {
        using var engine = new UsbAudioEngine(profile, (_, _, _) => { });
        var order = new List<string>();
        engine.OutSubmitted += pcm => order.Add("arrival " + pcm.Span[0]);
        engine.OutFrames += pcm => order.Add("end " + pcm.Span[0]);
        var complete = typeof(UsbAudioEngine).GetMethod("CompleteIso", Private)!;
        void Complete(byte first, bool announced)
        {
            var urb = OutUrb(engine, first, 1, new byte[] { first, 0, 0, 0 });
            urb.Announced = announced;
            complete.Invoke(engine, new object[] { urb });
        }
        Complete(1, announced: false);
        Complete(2, announced: true);
        Complete(3, announced: false);
        var empty = OutUrb(engine, 4, 1, Array.Empty<byte>());
        complete.Invoke(engine, new object[] { empty });
        Check("an OUT URB completed before its arrival was raised raises both, the arrival first, and none raises an arrival twice",
              order.SequenceEqual(new[] { "arrival 1", "end 1", "end 2", "arrival 3", "end 3" }), string.Join(", ", order));
    }

    /// <summary>300 URBs of a millisecond, submitted all at once, and 300
    /// more, one at a time, most of them due as they come. Each arrival is
    /// raised once and before the URB's end, both in submit order.</summary>
    static void ArrivalsAndEndsInOrder(ControllerProfile profile)
    {
        const int Each = 300;
        using var engine = new UsbAudioEngine(profile, (_, _, _) => { });
        var log = new List<(bool Arrival, int Urb)>();
        engine.OutSubmitted += pcm => { lock (log) log.Add((true, BitConverter.ToInt32(pcm.Span))); };
        engine.OutFrames += pcm => { lock (log) log.Add((false, BitConverter.ToInt32(pcm.Span))); };
        for (int i = 0; i < Each; i++) engine.SubmitIso(OutUrb(engine, (uint)i + 1, 1, BitConverter.GetBytes(i)));
        int Ends() { lock (log) return log.Count(e => !e.Arrival); }
        WaitUntil(() => Ends() >= Each, Hang);
        for (int i = Each; i < 2 * Each; i++)
        {
            engine.SubmitIso(OutUrb(engine, (uint)i + 1, 1, BitConverter.GetBytes(i)));
            Thread.Sleep(1);
        }
        WaitUntil(() => Ends() >= 2 * Each, Hang);
        (bool Arrival, int Urb)[] seen;
        lock (log) seen = log.ToArray();
        var arrivals = seen.Where(e => e.Arrival).Select(e => e.Urb).ToArray();
        var ends = seen.Where(e => !e.Arrival).Select(e => e.Urb).ToArray();
        var all = Enumerable.Range(0, 2 * Each).ToArray();
        var arrivedAt = new Dictionary<int, int>();
        bool ahead = true;
        for (int i = 0; i < seen.Length; i++)
            if (seen[i].Arrival) arrivedAt[seen[i].Urb] = i;
            else if (!arrivedAt.ContainsKey(seen[i].Urb)) ahead = false;
        Check($"{2 * Each} OUT URBs: each arrival raised once and before the URB's end, both in submit order",
              arrivals.SequenceEqual(all) && ends.SequenceEqual(all) && ahead,
              $"{arrivals.Length} arrivals, {ends.Length} ends, every arrival ahead {ahead}");
    }

    /// <summary>The host takes the URB back and the next submit fills it
    /// again while the arrival's handler still reads: the handler's memory is
    /// the pump's own.</summary>
    static void ArrivalMemory(ControllerProfile profile)
    {
        const int Pkts = 1000, Per = 4;
        using var engine = new UsbAudioEngine(profile, (_, _, _) => { });
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var done = new ManualResetEventSlim();
        byte[] atStart = Array.Empty<byte>(), atEnd = Array.Empty<byte>();
        engine.OutSubmitted += pcm =>
        {
            atStart = pcm.ToArray();
            entered.Set();
            release.Wait(Hang);
            atEnd = pcm.ToArray();
            done.Set();
        };
        var sent = MakePattern(Pkts * Per, 0x37);
        var urb = OutUrb(engine, 1, Pkts, sent);
        engine.SubmitIso(urb);
        bool inHandler = entered.Wait(Hang);
        var took = engine.TryUnlink(1, 2, null);
        var next = engine.RentUrb(Pkts, sent.Length);
        MakePattern(sent.Length, 0xA5).CopyTo(next.OutPayload, 0);
        release.Set();
        bool ended = done.Wait(Hang);
        Check("the arrival handler's memory holds while the host takes the URB back and the next submit fills it",
              inHandler && ended && took == UsbAudioEngine.UnlinkResult.Removed && ReferenceEquals(next, urb)
              && atStart.SequenceEqual(sent) && atEnd.SequenceEqual(sent),
              $"in the handler {inHandler}, unlink {took}, the same URB again {ReferenceEquals(next, urb)}, " +
              $"bytes at the start {atStart.SequenceEqual(sent)}, at the end {atEnd.SequenceEqual(sent)}");
    }

    /// <summary>A handler of the arrival that disposes the engine: Dispose
    /// does not wait for the pump the handler runs on, and no event follows
    /// it.</summary>
    static void ArrivalHandlerDisposes(ControllerProfile profile)
    {
        var engine = new UsbAudioEngine(profile, (_, _, _) => { });
        var pump = (Thread)typeof(UsbAudioEngine).GetField("_thread", Private)!.GetValue(engine)!;
        using var returned = new ManualResetEventSlim();
        int arrivals = 0, ends = 0;
        bool own = false;
        engine.OutSubmitted += _ =>
        {
            if (Interlocked.Increment(ref arrivals) > 1) return;
            own = engine.RunsOnCurrentThread;
            engine.Dispose();
            returned.Set();
        };
        engine.OutFrames += _ => Interlocked.Increment(ref ends);
        engine.SubmitIso(OutUrb(engine, 1, 100, new byte[400]));
        engine.SubmitIso(OutUrb(engine, 2, 100, new byte[400]));
        bool ran = returned.Wait(Hang);
        bool pumpEnded = WaitUntil(() => !pump.IsAlive, Hang);
        engine.Dispose();
        Check("an arrival handler that disposes its engine runs on the pump, returns, and is the last event",
              ran && own && pumpEnded && Volatile.Read(ref arrivals) == 1 && Volatile.Read(ref ends) == 0,
              $"returned {ran}, on the pump {own}, pump ended {pumpEnded}, {arrivals} arrival(s), {ends} end(s)");
    }
}
