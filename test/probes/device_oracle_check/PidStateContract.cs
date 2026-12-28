// The force feedback state as an input report, part of feature-contract:
// what a game's reads get when the program publishes the state of its
// effects (HMController.PublishPidState), on the UMDF2 driver and on the
// USB/IP device.
//
// Both sides run the same steps. The driver runs them as a script in the
// harness (native\harness\hm_script.c), whose PID state section the case
// holds against the bytes the SDK's own SharedMemoryIO writes. The USB/IP
// device is built without its constructor, as in case 6, with its import's
// first state, and reads a section in this process's memory. Each answer is
// held to what the case states, so the two agree and neither is the other's
// reference alone. Each case runs on a descriptor with
// HidDescriptorBuilder.AddPidFfbBlock's block and on the SideWinder Force
// Feedback 2, whose State report orders its items otherwise.
//
//   - 40 effects published three times before a read: 40 reports, each
//     effect's newest state, with the device's newest flags
//   - one effect published at every read holds up no other
//   - states and frames that both wait take turns, and frames with no state
//     between them follow each other
//   - a state goes to a read that waits at once, with no frame after it
//   - a Device Reset takes back the states no read has carried, and its own,
//     number 0, comes first
//   - a pool made smaller than what the game holds: a full answer names a
//     number nobody holds, and its release frees nothing
//   - the 40-byte section of SDK 2.4.4: no state goes out by itself, and the
//     driver takes nothing past the old layout for set (driver alone)
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using HIDMaestro;
using HIDMaestro.Internal;
using HIDMaestro.Internal.Usbip;
using static Case5Driver;
using static FeatureContract;

internal static class PidStateContract
{
    enum Do { Read, State, Frame, Create, Free, Reset, Pool }

    /// <summary>One step. A is the effect's number, the frame's fill byte or
    /// the pool's effects, B the state's flags.</summary>
    readonly record struct Step(Do What, int A = 0, int B = 0);

    /// <summary>What a read gets: a state, or the frame of a fill
    /// byte.</summary>
    readonly record struct Want(bool State, int A, int B = 0);

    /// <summary>A case: its steps, what its reads carry in order, how many
    /// reads get nothing, and the number and load status of the Block Load
    /// report after each Create New Effect.</summary>
    sealed record Case(string Stream, string Name, Step[] Steps, Want[] Reads, int Parked = 0, (int Number, int Status)[]? Loads = null);

    sealed record Outcome(List<string> Reads, int Parked, List<string> Loads);

    const int Ready = 0x12, Playing = 0x20, Paused = 0x01;   // Ready: Actuators Enabled and Actuator Power
    const int Success = 1, Full = 2;

    static Step Read => new(Do.Read);
    static Step State(int n, int flags) => new(Do.State, n, flags);
    static Step Frame(int fill) => new(Do.Frame, fill);
    static Want S(int n, int flags) => new(true, n, flags);
    static Want F(int fill) => new(false, fill);
    static IEnumerable<T> Times<T>(int n, Func<int, T> f) => Enumerable.Range(1, n).Select(f);

    /// <summary>Every case starts with the read that gets the state of a
    /// device that has just come.</summary>
    static List<Case> Build()
    {
        var first = S(0, Ready);
        static int Flags(int round, int n) => Ready | ((round + n) % 2 == 0 ? Playing : 0);
        var many = new List<Step> { Read };
        for (int round = 1; round <= 3; round++)
            many.AddRange(Times(40, n => State(n, Flags(round, n) | (round == 3 && n == 40 ? Paused : 0))));
        many.AddRange(Times(41, _ => Read));
        many.Add(Frame(0xA1));

        static Step[] Creates(int n) => Times(n, _ => new Step(Do.Create)).ToArray();
        return new()
        {
            new("many", "40 effects published three times before a read: 40 reports, each effect's newest state with the device's newest flags, then the frame",
                many.ToArray(),
                Times(40, n => S(n, Flags(3, n) | Paused)).Prepend(first).Append(F(0xA1)).ToArray()),
            new("fair", "one effect published at every read holds up no other",
                new[]
                {
                    Read, State(5, Ready | Playing), State(40, Ready), Read, State(5, Ready), Read, State(5, Ready | Playing), Read,
                    State(9, Ready), State(5, Ready), Read, Read, Read,
                },
                new[] { first, S(5, Ready | Playing), S(40, Ready), S(5, Ready | Playing), S(9, Ready), S(5, Ready) }, Parked: 1),
            new("turns", "states and frames without a pause take turns",
                Times(4, i => new[] { State(i, Ready | Playing), Frame(0xA0 + i), Read }).SelectMany(x => x).Prepend(Read).Concat(Times(4, _ => Read)).ToArray(),
                new[]
                {
                    first, F(0xA1), S(1, Ready | Playing), F(0xA3), S(2, Ready | Playing), F(0xA4), S(3, Ready | Playing), S(4, Ready | Playing),
                }, Parked: 1),
            new("frames", "frames without a state between them follow each other, and the next state then goes first",
                new[]
                {
                    Read, State(1, Ready), Read, Frame(0xB1), Read, Frame(0xB2), Read, Frame(0xB3), Read, State(2, Ready), Frame(0xB4), Read, Read,
                    // The same to reads that wait.
                    Read, Read, Read, State(3, Ready), Frame(0xB5), Frame(0xB6),
                },
                new[] { first, S(1, Ready), F(0xB1), F(0xB2), F(0xB3), S(2, Ready), F(0xB4), S(3, Ready), F(0xB5), F(0xB6) }),
            new("waiting", "a state goes to a read that waits at once, with no frame after it",
                new[] { Read, Read, State(7, Ready | Playing), Read, State(7, Ready), Read, Read, State(9, Ready), State(8, Ready) },
                new[] { first, S(7, Ready | Playing), S(7, Ready), S(9, Ready), S(8, Ready) }),
            new("reset", "a Device Reset takes back the states no read has carried, its own comes first, and the next state goes out as before",
                new[]
                {
                    Read, State(0, Ready | Playing | Paused), State(1, Ready | Playing), State(2, Ready), State(40, Ready | Playing | Paused), new(Do.Reset),
                    Read, Read, Frame(0xC1), State(1, Ready | Playing), Read, Read, new(Do.Reset), Read,
                },
                new[] { first, S(0, Ready), F(0xC1), S(1, Ready | Playing), S(0, Ready) }, Parked: 1),
            new("pool", "a pool of 8 while the game holds 16 effects: a full answer names 17, which nobody holds, and its release frees nothing",
                new Step[] { new(Do.Pool, 16) }.Concat(Creates(16)).Append(new(Do.Pool, 8)).Append(new(Do.Create)).Append(new(Do.Free, 17))
                    .Append(new(Do.Create)).Append(new(Do.Free, 3)).Append(new(Do.Create)).Append(new(Do.Free, 12)).Append(new(Do.Create)).ToArray(),
                Array.Empty<Want>(), Loads: Times(16, n => (n, Success)).Concat(new[] { (17, Full), (17, Full), (3, Success), (12, Full) }).ToArray()),
        };
    }

    /// <summary>A profile with force feedback, and what the two runs need of
    /// it.</summary>
    sealed class Subject
    {
        public readonly ControllerProfile Profile;
        public readonly string Name;
        public readonly PidReportIdExtractor.PidReportIds Ids;
        public readonly PidStateInput Layout;
        public readonly byte FrameId;
        public readonly int FrameLength;
        readonly int _create, _free, _control;

        public Subject(ControllerProfile p, string name)
        {
            Profile = p;
            Name = name;
            Ids = PidReportIdExtractor.Extract(p.GetDescriptorBytes());
            var map = p.GetOrBuildReportMap();
            Layout = PidStateInput.Find(map) ?? throw new InvalidOperationException($"{p.Id} declares no PID State input report");
            (FrameId, FrameLength, _) = DeviceOrchestrator.DriverInputReport(p);
            int Length(HidReportKind kind, byte id) => map.Reports.First(r => r.Kind == kind && r.ReportId == id).FrameBytes;
            _create = Length(HidReportKind.Feature, Ids.CreateNewEffectReportId);
            _free = Length(HidReportKind.Output, Ids.BlockFreeReportId);
            _control = Length(HidReportKind.Output, Ids.DeviceControlReportId);
        }

        static byte[] Report(int length, byte id, int value)
        {
            var b = new byte[length];
            b[0] = id;
            if (length > 1) b[1] = (byte)value;
            return b;
        }

        public byte[] Create => Report(_create, Ids.CreateNewEffectReportId, 1);
        public byte[] Free(int n) => Report(_free, Ids.BlockFreeReportId, n);
        /// <summary>Device Control with Device Reset, 4.</summary>
        public byte[] Reset => Report(_control, Ids.DeviceControlReportId, 4);
        public byte[] Body(int fill) => Enumerable.Repeat((byte)fill, FrameLength - 1).ToArray();
        public string Expected(Want w) => Convert.ToHexString(w.State ? Layout.Compose((byte)w.A, (byte)w.B) : Body(w.A).Prepend(FrameId).ToArray());
    }

    // The RAM and the memory management of every pool the cases publish.
    const int PoolRam = 0x1000, PoolManagement = 3;

    static byte[] PidBytes(IntPtr view)
    {
        var b = new byte[SharedMemoryIO.PID_STATE_SIZE];
        Marshal.Copy(view, b, 0, b.Length);
        return b;
    }

    /// <summary>The create's step on the section, as the harness takes it:
    /// the values SharedMemoryIO.PreparePidState wrote.</summary>
    internal static string Prepare(ControllerProfile p)
    {
        using var section = new Section(p);
        var b = PidBytes(section.View);
        return $"pidprepare {b[SharedMemoryIO.PID_OFFSET_POOL_RAMSIZE] | b[SharedMemoryIO.PID_OFFSET_POOL_RAMSIZE + 1] << 8} "
             + $"{b[SharedMemoryIO.PID_OFFSET_POOL_MAXSIM]} {b[SharedMemoryIO.PID_OFFSET_POOL_MEMMGMT]} "
             + $"{b[SharedMemoryIO.PID_OFFSET_BL_INDEX_MAX]} {b[SharedMemoryIO.PID_OFFSET_STATE_AT_RESET]}\n";
    }

    static string Send(Subject s, int n) => s.Layout.CanSend((byte)n) ? " send" : "";

    public static void Run(Checks c, IReadOnlyList<ControllerProfile> catalog, string tree, string oracle, string work)
    {
        var block = new HMProfileBuilder().Id("test-pid-block").Name("PID block test").Vendor("Test")
            .Vid(0x1209).Pid(0x0003).ProductString("PID block test").ManufacturerString("Test")
            .Type("joystick").Connection("usb")
            .FromDescriptorBuilder(new HidDescriptorBuilder().Joystick().AddStick("Left", 16).AddButtons(8).AddPidFfbBlock())
            .Build().Inner;
        var subjects = new[] { new Subject(block, "the builder's block"), new Subject(catalog.First(p => p.Id == "sidewinder-force-feedback-2"), "the SideWinder") };
        var config = InstanceConfig(subjects.Select(s => s.Profile).ToList(), work);
        string plan = string.Concat(subjects.Select(s => Block("pid", s.Profile, config[s.Profile.Id], s.Profile.Id)));
        var cases = Build();

        var script = new StringBuilder();
        foreach (var s in subjects)
        {
            foreach (var k in cases) script.Append(Script(s, $"{k.Stream}/{s.Profile.Id}", Prepare(s.Profile), k.Steps));
            script.Append(Script(s, $"section/{s.Profile.Id}", Prepare(s.Profile), SectionSteps, "pidsection\n"));
            script.Append(Script(s, $"earlier/{s.Profile.Id}", "", EarlierSteps, "pidsection\n", earlier: true));
        }
        var t = RunScript(tree, plan, script.ToString(), work, "pid-state-tree");
        var o = RunScript(oracle, plan, script.ToString(), work, "pid-state-oracle");

        foreach (var s in subjects)
        {
            var got = PidSection(t, $"section/{s.Profile.Id}");
            var want = WrittenBySdk(s);
            int at = Enumerable.Range(0, want.Length).FirstOrDefault(i => got.Length != want.Length || got[i] != want[i], -1);
            c.Check($"the harness writes the PID state section as the SDK does, on {s.Name}", at < 0,
                    at < 0 ? $"{want.Length} bytes" : $"first difference at {at}: {Convert.ToHexString(got)}, not {Convert.ToHexString(want)}");
        }
        var passed = new List<string>();
        foreach (var k in cases)
            foreach (var s in subjects)
            {
                string stream = $"{k.Stream}/{s.Profile.Id}";
                var driver = FromDriver(t, stream, k.Steps);
                var usbip = OnUsbip(s, k.Steps);
                var (ok, detail) = Held(k, s, driver);
                c.Check($"driver, {s.Name}: {k.Name}", ok, detail);
                (ok, detail) = Held(k, s, usbip);
                // The RAM left, which the case does not state, is the
                // driver's too.
                if (ok && driver != null && !usbip.Loads.SequenceEqual(driver.Loads))
                    (ok, detail) = (false, $"Block Loads {string.Join(" ", usbip.Loads)}, the driver's {string.Join(" ", driver.Loads)}");
                c.Check($"USB/IP device, {s.Name}: {k.Name}", ok, detail);
                if (Held(k, s, FromDriver(o, stream, k.Steps)).Ok) passed.Add(stream);
            }
        c.Check($"9bd6279's driver fails each of these {cases.Count} cases on both", passed.Count == 0,
                passed.Count == 0 ? "" : $"it passes: {string.Join(", ", passed)}");
        foreach (var s in subjects)
        {
            var (ok, detail) = Held(Earlier, s, FromDriver(t, $"earlier/{s.Profile.Id}", EarlierSteps));
            var past = PidSection(t, $"earlier/{s.Profile.Id}");
            if (ok && past.Skip(34).Any(b => b != 0)) (ok, detail) = (false, $"past the old layout the driver left {Convert.ToHexString(past[34..])}");
            c.Check($"driver, {s.Name}: {Earlier.Name}", ok, detail);
        }
    }

    // ── the section, and an earlier SDK ──────────────────────────────────

    static readonly Step[] SectionSteps =
    {
        State(1, Ready | Playing), State(40, Ready | Playing), State(33, Ready), new(Do.Pool, 16), State(40, Ready | Paused), State(0, Ready),
    };

    static byte[] PidSection(Dictionary<string, List<(string Tag, byte[] Data)>> run, string stream) =>
        run.TryGetValue(stream, out var outs) && Of(outs, "section.pid") is { Count: > 0 } l ? l[^1] : Array.Empty<byte>();

    static byte[] WrittenBySdk(Subject s)
    {
        using var section = new Section(s.Profile);
        uint seq = 0;
        foreach (var x in SectionSteps)
            if (x.What == Do.Pool) section.Pool(ref seq, x.A);
            else SharedMemoryIO.WritePidState(section.View, ref seq, (byte)x.A, (byte)x.B, s.Layout.CanSend((byte)x.A));
        return PidBytes(section.View);
    }

    /// <summary>A program of SDK 2.4.4 publishes as it always did. The frames
    /// are the control: the same reads get them.</summary>
    static readonly Step[] EarlierSteps = new Step[] { new(Do.Pool, 16), Read, State(5, Ready | Playing), Frame(0xD1), Read, new(Do.Reset), Frame(0xD2) }
        .Concat(Times(17, _ => new Step(Do.Create))).Concat(new[] { State(6, Ready), Read, new Step(Do.Reset), Read, Frame(0xD3) }).ToArray();

    static readonly Case Earlier = new("earlier", "the 40-byte section of SDK 2.4.4: only the frames go out, 16 effects load and the 17th finds the pool full",
        EarlierSteps, new[] { F(0xD1), F(0xD2), F(0xD3) }, Parked: 1, Loads: Times(16, n => (n, Success)).Append((17, Full)).ToArray());

    // ── the driver ───────────────────────────────────────────────────────

    static string Script(Subject s, string stream, string before, Step[] steps, string after = "", bool earlier = false)
    {
        var b = new StringBuilder($"stream {stream}\nversion tag-own\n{before}device {s.Profile.Id} 0 driver\n");
        if (earlier) b.Append("pidearlier\n");
        foreach (var x in steps)
            b.Append(x.What switch
            {
                Do.Read => "read 64",
                Do.State => $"pidstate {x.A} 0x{x.B:X2}{(earlier ? "" : Send(s, x.A))}",
                Do.Frame => $"frame {Convert.ToHexString(s.Body(x.A))} -",
                Do.Create => $"setfeature {Convert.ToHexString(s.Create)}\ngetfeature {s.Ids.BlockLoadReportId:X2} 64 -",
                Do.Free => $"write {Convert.ToHexString(s.Free(x.A))}",
                Do.Reset => $"write {Convert.ToHexString(s.Reset)}",
                _ => $"pidpool {PoolRam} {x.A} {PoolManagement}",
            }).Append('\n');
        return b.Append(after).Append("remove\n").ToString();
    }

    static Outcome? FromDriver(Dictionary<string, List<(string Tag, byte[] Data)>> run, string stream, Step[] steps)
    {
        if (!run.TryGetValue(stream, out var outs)) return null;
        static string Answer(byte[] x) => Status(x) == 0 ? Convert.ToHexString(Body(x)[..(int)Info(x)]) : Status(x).ToString("X8");
        // A read that still waits at the device's removal has no record.
        var reads = Of(outs, "read").Select(Answer).ToList();
        return new(reads, steps.Count(x => x.What == Do.Read) - reads.Count, Of(outs, "getfeature").Select(Answer).ToList());
    }

    static (bool Ok, string Detail) Held(Case k, Subject s, Outcome? got)
    {
        if (got == null) return (false, "the run has no such stream");
        var want = k.Reads.Select(s.Expected).ToList();
        for (int i = 0; i < Math.Max(want.Count, got.Reads.Count); i++)
        {
            string g = i < got.Reads.Count ? got.Reads[i] : "nothing", w = i < want.Count ? want[i] : "nothing";
            if (g != w) return (false, $"read {i + 1}: {g}, not {w}");
        }
        if (got.Parked != k.Parked) return (false, $"{got.Parked} reads got nothing, not {k.Parked}");
        var loads = k.Loads ?? Array.Empty<(int, int)>();
        if (got.Loads.Count != loads.Length) return (false, $"{got.Loads.Count} Block Loads, not {loads.Length}");
        for (int i = 0; i < loads.Length; i++)
        {
            string w = $"{s.Ids.BlockLoadReportId:X2}{loads[i].Number:X2}{loads[i].Status:X2}";
            if (!got.Loads[i].StartsWith(w, StringComparison.Ordinal)) return (false, $"Block Load {i + 1}: {got.Loads[i]}, not {w}");
        }
        return (true, loads.Length > 0 ? $"{want.Count} reads, {loads.Length} Block Loads" : $"{want.Count} reads");
    }

    // ── the USB/IP device ────────────────────────────────────────────────

    const BindingFlags Instance = BindingFlags.Instance | BindingFlags.NonPublic, Static = BindingFlags.Static | BindingFlags.NonPublic;

    static T Cache<T>(string field) => (T)(typeof(SharedMemoryIO).GetField(field, Static)
        ?? throw new MissingFieldException(nameof(SharedMemoryIO), field)).GetValue(null)!;

    /// <summary>A PID state section in this process's memory, under index 0,
    /// after the create's own step (SharedMemoryIO.PreparePidState).</summary>
    sealed class Section : IDisposable
    {
        public readonly IntPtr View = Marshal.AllocHGlobal(SharedMemoryIO.PID_STATE_SIZE);

        public Section(ControllerProfile p)
        {
            Marshal.Copy(new byte[SharedMemoryIO.PID_STATE_SIZE], 0, View, SharedMemoryIO.PID_STATE_SIZE);
            lock (SharedMemoryIO.PidStateLock) Cache<Dictionary<int, IntPtr>>("s_pidStateViews")[0] = View;
            lock (Cache<Dictionary<int, IntPtr>>("s_inputViews")) Cache<Dictionary<int, long>>("s_inputAckGenerations")[0] = 0;
            SharedMemoryIO.PreparePidState(0, p);
        }

        public void Pool(ref uint seq, int effects) =>
            SharedMemoryIO.WritePidPool(View, ref seq, PoolRam, (byte)effects, (PoolManagement & 1) != 0, (PoolManagement & 2) != 0);

        public void Dispose()
        {
            lock (SharedMemoryIO.PidStateLock) Cache<Dictionary<int, IntPtr>>("s_pidStateViews").Remove(0);
            lock (Cache<Dictionary<int, IntPtr>>("s_inputViews")) Cache<Dictionary<int, long>>("s_inputAckGenerations").Remove(0);
            Marshal.FreeHGlobal(View);
        }
    }

    static IntPtr Zeroed(int size)
    {
        IntPtr p = Marshal.AllocHGlobal(size);
        Marshal.Copy(new byte[size], 0, p, size);
        return p;
    }

    static Outcome OnUsbip(Subject s, Step[] steps)
    {
        using var host = new Case6ValveInputPath.Host(Path.Combine(Path.GetTempPath(), $"hm-pid-state-{Environment.ProcessId}.sock"));
        using var section = new Section(s.Profile);
        IntPtr input = Zeroed(SharedMemoryIO.SHARED_INPUT_SIZE), ring = Zeroed(SharedMemoryIO.SHARED_OUTPUT_SIZE);
        IntPtr ev = Case6ValveInputPath.CreateEventW(IntPtr.Zero, false, false, null);
        if (ev == IntPtr.Zero) throw new InvalidOperationException("CreateEventW failed.");
        var dev = Case6ValveInputPath.Rig.NewDevice(s.Profile, input, ring, ev, host.Connection, out byte inEndpoint, out int inLength);
        var t = typeof(UsbipEmulatedDevice);
        FieldInfo Field(string name) => t.GetField(name, Instance) ?? throw new MissingFieldException(t.Name, name);
        MethodInfo Method(string name) => t.GetMethod(name, Instance) ?? throw new MissingMethodException(t.Name, name);
        // The PID part, as the constructor sets it.
        Field("_pidCandidate").SetValue(dev, UsbipEmulatedDevice.PidCandidatesFor(s.Profile.GetDescriptorBytes()));
        Field("_pidStateInput").SetValue(dev, s.Layout);
        Field("_pidStateSlot").SetValue(dev, ((int[])Field("_inputSlot").GetValue(dev)!)[s.Layout.ReportId]);
        Field("_stateWaiting").SetValue(dev, new uint[8]);
        Field("_statePlaying").SetValue(dev, new uint[8]);
        // An import's first state (TryClaimConnection).
        Method("MarkPidStateAtAttach").Invoke(dev, null);
        var pump = new Thread((ThreadStart)Delegate.CreateDelegate(typeof(ThreadStart), dev, Method("InputPumpLoop"))) { IsBackground = true, Name = "pid state input pump" };
        Field("_inputThread").SetValue(dev, pump);
        object hidLock = Field("_hidLock").GetValue(dev)!;
        var parked = (Queue<uint>)Field("_primaryPending").GetValue(dev)!;
        byte[] last = ((byte[][])Field("_inputReports").GetValue(dev)!)[((int[])Field("_inputSlot").GetValue(dev)!)[s.FrameId]];
        pump.Start();
        byte hidInterface = dev.Descriptors.HidInterfaceNumber;
        int Parked() { lock (hidLock) return parked.Count; }

        var reads = new List<string>();
        var loads = new List<string>();
        var waiting = new Queue<uint>();
        // The reads the last step answered, oldest first.
        void Collect()
        {
            for (int left = Parked(); waiting.Count > left;)
            {
                var (status, data) = host.Receive(waiting.Dequeue(), isIn: true);
                reads.Add(status == 0 ? Convert.ToHexString(data) : $"status {status}");
            }
        }
        void Set(int type, byte[] report)
        {
            uint seq = host.SubmitControl(dev, 0x21, 0x09, (ushort)(type << 8 | report[0]), hidInterface, report);
            // A reset's state goes to a waiting read before the reset's own
            // answer.
            Collect();
            var (status, _) = host.Receive(seq, isIn: false);
            if (status != 0) throw new InvalidOperationException($"SET_REPORT {report[0]:X2} answered {status}");
        }
        uint pidSeq = 0, inputSeq = 0;
        try
        {
            foreach (var x in steps)
                switch (x.What)
                {
                    case Do.Read:
                        waiting.Enqueue(host.SubmitIn(dev, inEndpoint, inLength));
                        Collect();
                        break;
                    case Do.State:
                        dev.SendPidState(section.View, ref pidSeq, (byte)x.A, (byte)x.B);
                        Collect();
                        break;
                    case Do.Frame:
                        byte[] body = s.Body(x.A);
                        SharedMemoryIO.WriteInputFrame(input, ev, ref inputSeq, body, body.Length, null);
                        // The pump keeps the report under the lock it queues
                        // or answers it under. Each frame has a fill of its
                        // own.
                        var clock = Stopwatch.StartNew();
                        while (true)
                        {
                            lock (hidLock) if (last.AsSpan(1, body.Length).SequenceEqual(body)) break;
                            if (clock.ElapsedMilliseconds > 5000) throw new TimeoutException("The device's input pump did not take the frame within 5 s.");
                            Thread.Yield();
                        }
                        Collect();
                        break;
                    case Do.Create:
                        Set(3, s.Create);
                        var (status, data) = host.Control(dev, 0xA1, 0x01, (ushort)(0x0300 | s.Ids.BlockLoadReportId), hidInterface, new byte[64]);
                        loads.Add(status == 0 ? Convert.ToHexString(data) : $"status {status}");
                        break;
                    case Do.Free: Set(2, s.Free(x.A)); break;
                    case Do.Reset: Set(2, s.Reset); break;
                    default: section.Pool(ref pidSeq, x.A); break;
                }
            return new(reads, waiting.Count, loads);
        }
        finally
        {
            dev.Dispose();
            if (!pump.Join(5000)) throw new TimeoutException("The device's input pump did not end within 5 s.");
            Marshal.FreeHGlobal(input);
            Marshal.FreeHGlobal(ring);
        }
    }
}
