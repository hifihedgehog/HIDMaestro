// The force feedback state of a USB/IP device without a device: the reports
// as the host controller sends them, each answered on a socket of this
// process, and the PID state section behind them, which the UMDF2 driver
// reads and writes too. The sections have no name here, so the checks need no
// elevation. S25 and the games check the driver's own code.

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using HIDMaestro;
using HIDMaestro.Internal;
using HIDMaestro.Internal.Usbip;

internal static class Wire
{
    // Far from the indexes a running program takes and from the other
    // offline probes'.
    const int Index = 6400;

    static Action<string, bool, string> s_check = (_, _, _) => { };
    static void Check(string name, bool ok, string detail = "") => s_check(name, ok, detail);

    internal static void Run(Action<string, bool, string> check)
    {
        s_check = check;
        NewController();
        Numbers();
        Reset();
        States();
        Turns();
        OwnReports();
        Pools();
        Limits();
        NoBlock();
    }

    static HidDescriptorBuilder Pad() => new HidDescriptorBuilder().Joystick().AddStick("Left", 16).AddButtons(8);

    static void NewController()
    {
        Console.WriteLine("\n-- The pool and the state a controller has from its creation --");
        using var d = new Device(Pad().AddPidFfbBlock().Build(), Index);
        Check("Pool answers 32767 RAM and 40 effects, managed by the device and shared", d.Get(0x13) == "13FF7F2803", d.Get(0x13));
        Check("State answers no effect, power on and actuators enabled", d.State() == "140012", d.State());
        string first = d.Next();
        Check("and the first report the host reads says so", first == "140012", first);
        Check("Block Load answers no number and Error until a game makes an effect", d.Get(0x12) == "1200030000", d.Get(0x12));
        Check("the section holds Block Load's highest number, 41", d.Byte(SharedMemoryIO.PID_OFFSET_BL_INDEX_MAX) == 41, $"{d.Byte(SharedMemoryIO.PID_OFFSET_BL_INDEX_MAX)}");
        Check("no Pool read was refused", d.Refusals == 0, $"{d.Refusals}");
    }

    static void Numbers()
    {
        Console.WriteLine("\n-- The numbers 1 to 40 --");
        using var d = new Device(Pad().AddPidFfbBlock().Build(), Index + 1);
        var given = new List<string>();
        for (int i = 1; i <= 40; i++) given.Add(d.Create());
        Check("40 effects get the numbers 1 to 40, with Success and 819 RAM less each time",
            given.SequenceEqual(Enumerable.Range(1, 40).Select(i => $"12{i:X2}01{(819 * (40 - i)) & 0xFF:X2}{(819 * (40 - i)) >> 8:X2}")), $"{given[0]} to {given[^1]}");
        Check("each has its bit, 33 to 40 in the second word", d.Taken == 0xFF_FFFF_FFFF && d.Count == 40, d.Show);
        string full = d.Create();
        Check("the 41st is answered with 41, Full and no RAM", full == "1229020000" && d.Taken == 0xFF_FFFF_FFFF && d.Count == 40, $"{full}, {d.Show}");

        d.Write(0x1B, 33);
        Check("Block Free on the interrupt OUT endpoint, DirectInput's way, frees 33", d.Taken == 0xFE_FFFF_FFFF && d.Count == 39, d.Show);
        d.SetReport(0x02, 0x1B, 40);
        Check("Block Free in a SET_REPORT(Output) frees 40", d.Taken == 0x7E_FFFF_FFFF && d.Count == 38, d.Show);
        d.SetReport(0x03, 0x1B, 7);
        Check("Block Free in a SET_REPORT(Feature) frees 7", d.Taken == 0x7E_FFFF_FFBF && d.Count == 37, d.Show);
        foreach (byte n in new byte[] { 33, 0, 41, 64, 255 }) d.Write(0x1B, n);
        Check("a number that is free, zero, or past 40 changes nothing", d.Taken == 0x7E_FFFF_FFBF && d.Count == 37, d.Show);
        d.Write(0x11, 7);
        Check("Set Effect, an output report with Create New Effect's ID, takes no number", d.Taken == 0x7E_FFFF_FFBF && d.Count == 37, d.Show);
        string[] again = { d.Create()[..4], d.Create()[..4], d.Create()[..4], d.Create()[..4] };
        Check("the free numbers come back, the lowest first, then 41", again.SequenceEqual(new[] { "1207", "1221", "1228", "1229" }), string.Join(" ", again));
    }

    static void Reset()
    {
        Console.WriteLine("\n-- Device Reset --");
        foreach (bool pipe in new[] { true, false })
        {
            string way = pipe ? "on the interrupt OUT endpoint" : "in a SET_REPORT(Output)";
            using var d = new Device(Pad().AddPidFfbBlock().Build(), Index + (pipe ? 2 : 3));
            for (int i = 0; i < 35; i++) d.Create();
            d.PublishState(35, PidStateFlags.DeviceIsPaused | PidStateFlags.SafetySwitch | PidStateFlags.ActuatorOverrideSwitch | PidStateFlags.ActuatorPower | PidStateFlags.EffectPlaying);
            void Control(byte c) { if (pipe) d.Write(0x1C, c); else d.SetReport(0x02, 0x1C, c); }
            foreach (byte c in new byte[] { 1, 2, 3, 5, 6 }) Control(c);
            Check($"the other device commands {way} free nothing and leave the state", d.Count == 35 && d.State() == "14233D", $"{d.Show}, {d.State()}");
            string published = d.Next(), own = d.Next();
            Check("the host reads the published state, and the one that waited since the controller began has its flags", published == "14233D" && own == "14001D", $"{published} {own}");
            uint read = d.Ask();
            Control(4);
            Check($"a reset {way} frees every number", d.Taken == 0 && d.Count == 0, d.Show);
            Check("the state names no effect, is neither paused nor playing, has the actuators enabled, and keeps power and both switches", d.State() == "14001E", d.State());
            string sent = d.Answer(read);
            Check("and goes out as a report by itself", sent == "14001E", sent);
            Check("Block Load has no number and the whole pool's RAM, and the pool stays", d.Get(0x12) == "120003FF7F" && d.Get(0x13) == "13FF7F2803", $"{d.Get(0x12)} {d.Get(0x13)}");
            Check("the next effect is number 1", d.Create() == "120101C57C", d.Get(0x12));

            // Published while the game still had the effects, and not read.
            d.PublishState(5, PidStateFlags.ActuatorsEnabled | PidStateFlags.EffectPlaying);
            d.PublishState(6, PidStateFlags.ActuatorsEnabled);
            Control(4);
            string after = d.Next();
            d.PublishState(1, PidStateFlags.ActuatorsEnabled);
            string next = d.Next();
            Check("a state published before the reset does not come after it", after == "140002" && next == "140102", $"{after} {next}");
        }
        using var off = new Device(Pad().AddPidFfbBlock().Build(), Index + 4);
        off.PublishState(3, PidStateFlags.DeviceIsPaused);
        off.Write(0x1C, 4);
        Check("a reset does not switch the power on", off.State() == "140002", off.State());
    }

    static void States()
    {
        const PidStateFlags Ready = PidStateFlags.ActuatorsEnabled | PidStateFlags.ActuatorPower, Plays = Ready | PidStateFlags.EffectPlaying;
        Console.WriteLine("\n-- The state report --");
        using var d = new Device(Pad().AddPidFfbBlock().Build(), Index + 9);
        d.Next();
        uint read = d.Ask();
        d.PublishState(3, Plays);
        string got = d.Answer(read);
        Check("a published state answers the read that waits", got == "140332", got);
        d.PublishState(1, Plays);
        d.PublishState(2, Plays);
        d.PublishState(1, Ready);
        got = $"{d.Next()} {d.Next()}";
        Check("a state that waits for a read gives its place to the effect's next one", got == "140112 140232", got);
        d.PublishState(3, Plays | PidStateFlags.DeviceIsPaused);
        d.PublishState(4, Ready);
        got = $"{d.Next()} {d.Next()}";
        Check("and has the device's newest flags, whichever effect they came with", got == "140332 140412", got);
        for (int round = 0; round < 3; round++)
            for (int n = 1; n <= 40; n++) d.PublishState((byte)n, round == 1 ? Ready : Plays);
        var all = Enumerable.Range(1, 40).Select(_ => d.Next()).ToList();
        Check("40 effects published three times while nothing reads are 40 reports, each with the newest state, from the number behind the last one on",
            all.SequenceEqual(Enumerable.Range(4, 40).Select(i => $"14{i % 40 + 1:X2}32")), $"{all[0]} to {all[^1]}");
        d.PublishState(7, Plays);
        d.Replug();
        got = d.Next();
        Check("a new import reads the device's state first, with no effect playing", got == "140012", got);
        d.PublishState(7, Ready);
        got = d.Next();
        Check("and none of what waited before it", got == "140712", got);
    }

    /// <summary>States and input frames without a pause: neither waits for
    /// the other to end.</summary>
    static void Turns()
    {
        const PidStateFlags Ready = PidStateFlags.ActuatorsEnabled | PidStateFlags.ActuatorPower;
        Console.WriteLine("\n-- States and input frames --");
        using var d = new Device(Pad().AddPidFfbBlock().Build(), Index + 12);
        var got = new List<string> { d.Next() };
        var want = new List<string> { "140012" };
        for (byte n = 1; n <= 3; n++) d.PublishState(n, Ready);
        d.Frame(0x11);
        for (int i = 0; i < 4; i++) got.Add(d.Next());
        want.AddRange(new[] { "011111111111", "140112", "140212", "140312" });
        Check("a frame and three states that wait: the frame goes out behind the state sent last, then the states", got.SequenceEqual(want), string.Join(" ", got));

        got.Clear();
        want.Clear();
        for (byte round = 1; round <= 6; round++)
        {
            // One of each waits at every read.
            for (byte n = 1; n <= 40; n++) d.PublishState(n, Ready);
            d.Frame(round);
            got.Add(d.Next());
            got.Add(d.Next());
            want.Add($"01{string.Concat(Enumerable.Repeat($"{round:X2}", 5))}");
            want.Add($"14{3 + round:X2}12");
        }
        Check("while a program publishes 40 states a frame, every frame goes out, and behind it the next effect's state", got.SequenceEqual(want), string.Join(" ", got));
        for (int i = 0; i < 39; i++) d.Next();
        d.Frame(0x77);
        string alone = d.Next();
        d.Frame(0x78);
        string again = d.Next();
        Check("frames with no state between them follow each other", alone == "017777777777" && again == "017878787878", $"{alone} {again}");
    }

    /// <summary>Descriptors a program wrote itself, or in part.</summary>
    static void OwnReports()
    {
        const PidStateFlags Ready = PidStateFlags.ActuatorsEnabled | PidStateFlags.ActuatorPower;
        Console.WriteLine("\n-- The state report of a program's own descriptor --");
        byte[] zero = Pad().AddPidFfbBlock().Build();
        // The last one: Set Periodic, an output report, begins the same way.
        int at = zero.AsSpan().LastIndexOf(new byte[] { 0x85, 0x14, 0x09, 0x22, 0x15, 0x01, 0x25, 0x28, 0x35, 0x01 });
        Check("the block's PID State report is where this looks for it", at > 0);
        if (at > 0)
        {
            zero[at + 5] = 0;
            using var d = new Device(zero, Index + 10);
            d.PublishState(0, Ready);
            d.PublishState(7, Ready);
            string got = d.Next();
            Check("where 0 counts as an effect's number, no report has it", got == "140712", got);
        }

        // The pad's input report has the ID the block's State report has.
        HidDescriptorBuilder Own(bool block)
        {
            var b = new HidDescriptorBuilder().Joystick().AddRaw(new byte[] { 0x85, 0x14 }).AddStick("Left", 16);
            if (block) b.AddPidFfbBlock();
            return b.AddButtons(8);
        }
        var without = HidReportMap.Parse(Own(false).Build()).Find(HidReportKind.Input, 0x14)!;
        byte[] with = Own(true).Build();
        var map = HidReportMap.Parse(with);
        var own = map.Find(HidReportKind.Input, 0x14)!;
        Check("a pad whose own input report is 0x14 keeps it as it was, and the state gets 0x1F",
            own.Bits == without.Bits && PidStateInput.Find(map) is { ReportId: 0x1F, FrameBytes: 3 },
            $"{own.Bits} bits, {without.Bits} without the block, state 0x{PidStateInput.Find(map)?.ReportId:X2}");
        using (var d = new Device(with, Index + 11))
        {
            string got = $"{d.Next()} {d.State(0x1F)}";
            Check("and goes out under it", got == "1F0012 1F0012", got);
        }

        // One report for the controls and the state.
        byte[] shared = Pad().AddPidFfbBlock().Build();
        shared[at + 1] = 0x01;
        Check("a state in one report with the controls does not go out by itself",
            at > 0 && PidStateInput.Find(HidReportMap.Parse(shared)) is { ReportId: 1 } one && !one.CanSend(0) && !one.CanSend(1));
    }

    static void Pools()
    {
        Console.WriteLine("\n-- A pool the program publishes --");
        using var d = new Device(Pad().AddPidFfbBlock().Build(), Index + 5);
        d.PublishPool(0xFFFF, 16);
        Check("a RAM size above 32767 is published as 32767", d.Get(0x13) == "13FF7F1003", d.Get(0x13));
        string last = "";
        for (int i = 0; i < 16; i++) last = d.Create();
        Check("a pool of 16 gives the numbers 1 to 16", last == "1210010000" && d.Taken == 0xFFFF, $"{last}, {d.Show}");
        string full = d.Create();
        Check("and answers the 17th with 17, Full and no RAM", full == "1211020000" && d.Taken == 0xFFFF && d.Count == 16, $"{full}, {d.Show}");
        d.PublishPool(0x7FFF, 10);
        full = d.Create();
        Check("a smaller pool, published while a game holds 16 effects, answers with a number the game does not hold", full == "1211020000" && d.Taken == 0xFFFF, $"{full}, {d.Show}");
        d.Write(0x1B, 12);
        full = d.Create();
        Check("the first one past the pool that is free", full == "120C020000" && d.Taken == 0xF7FF, $"{full}, {d.Show}");
        d.PublishLoad(3, 0xFFFF);
        Check("RAM a program publishes in Block Load stops at 32767 too", d.Get(0x12) == "120301FF7F", d.Get(0x12));
        foreach (byte effects in new byte[] { 0, 200 })
        {
            d.Write(0x1C, 4);
            d.PublishPool(0x4000, effects);
            for (int i = 0; i < 41; i++) full = d.Create();
            Check($"a pool published with {effects} effects holds 40", full == "1229020000" && d.Count == 40, $"{full}, {d.Show}");
        }
    }

    static void Limits()
    {
        Console.WriteLine("\n-- What the descriptor's Block Load can carry --");
        // Block Load's Effect Block Index up to 17: 16 effects and the number
        // for a full pool.
        byte[] descriptor = Pad().AddPidFfbBlock().Build();
        int at = descriptor.AsSpan().IndexOf(new byte[] { 0x85, 0x12, 0x09, 0x22, 0x15, 0x01, 0x25, 0x29 });
        Check("the block's Block Load report is where this looks for it", at > 0);
        if (at <= 0) return;
        descriptor[at + 7] = 17;
        using (var d = new Device(descriptor, Index + 6))
        {
            Check("a controller whose Block Load goes to 17 has a pool of 16", d.Get(0x13) == "13FF7F1003", d.Get(0x13));
            d.PublishPool(0x7FFF, 40);
            string full = "";
            for (int i = 0; i < 17; i++) full = d.Create();
            Check("and holds 16 with a pool of 40 published, so the answer fits the report", full == "1211020000" && d.Count == 16, $"{full}, {d.Show}");
        }
    }

    static void NoBlock()
    {
        Console.WriteLine("\n-- A controller without the block --");
        using (var d = new Device(Pad().Build(), Index + 7))
            Check("it serves no force feedback and has no state", !d.Serves && !d.HasSection);
        // The feature reports' IDs on the PID page, and no Pool or Block Load.
        byte[] bare = Pad().AddRaw(new byte[] { 0x05, 0x0F, 0x15, 0x00, 0x26, 0xFF, 0x00, 0x75, 0x08, 0x85, 0x13, 0x09, 0x13, 0x95, 0x04, 0xB1, 0x02 }).Build();
        using (var d = new Device(bare, Index + 8))
            Check("a descriptor that names the PID page and declares neither has no pool until one is published", d.Serves && !d.HasSection && d.Get(0x13) == "stalled", d.Get(0x13));
    }

    /// <summary>One USB/IP device on sections of this process, claimed by a
    /// connection whose other end this class reads.</summary>
    sealed class Device : IDisposable
    {
        const BindingFlags Hidden = BindingFlags.Instance | BindingFlags.Static | BindingFlags.NonPublic;

        readonly int _index;
        readonly UsbipEmulatedDevice _device;
        readonly string _path = Path.Combine(Path.GetTempPath(), $"hm-ffb-{Environment.ProcessId}.sock");
        readonly Socket _host, _server;
        readonly byte _out, _in;
        UsbipServer.Connection _connection;
        // The frames that wait for a read.
        readonly System.Collections.ICollection _frames;
        readonly int _frameBytes;
        uint _seq = 100, _publish, _frame;

        public Device(byte[] descriptor, int index)
        {
            _index = index;
            var profile = new HMProfileBuilder().Id("ffb-wire").Name("FFB Wire").Vendor("HIDMaestro").Vid(0xBEEF).Pid(0xF1D2)
                .ProductString("HIDMaestro FFB Wire").ManufacturerString("HIDMaestro").Type("joystick").Connection("usb")
                .Descriptor(descriptor).InputReportSize(HidReportBuilder.Parse(descriptor).InputReportByteSize).Build().Inner;
            Plant("s_inputViews", "s_inputHandles", SharedMemoryIO.SHARED_INPUT_SIZE);
            Plant("s_inputAckViews", "s_inputAckHandles", SharedMemoryIO.INPUT_ACK_SIZE);
            Cache<long>("s_inputAckGenerations")[index] = 1;
            Plant("s_outputViews", "s_outputHandles", SharedMemoryIO.SHARED_OUTPUT_SIZE);
            Cache<IntPtr>("s_outputEvents")[index] = Made(CreateEventW(IntPtr.Zero, false, false, null));
            // Only for a descriptor that has a state from the start, so a
            // device that asks for one without a reason does not find it.
            var ids = PidReportIdExtractor.Extract(descriptor);
            if (ids.DeclaresBlockLoad || ids.DeclaresPool) Plant("s_pidStateViews", "s_pidStateHandles", SharedMemoryIO.PID_STATE_SIZE);
            _device = new UsbipEmulatedDevice(profile, index);
            _frames = (System.Collections.ICollection)(typeof(UsbipEmulatedDevice).GetField("_frameQueue", Hidden) ?? throw new MissingFieldException("UsbipEmulatedDevice", "_frameQueue")).GetValue(_device)!;
            _frameBytes = HidReportBuilder.Parse(descriptor) is var report ? report.InputReportByteSize - (report.InputReportId != 0 ? 1 : 0) : 0;
            _out = _device.Descriptors.Endpoints.Values.Where(e => e.TransferType == 3 && !e.IsIn).Select(e => e.Address).FirstOrDefault();
            _in = _device.Descriptors.Endpoints.Values.Where(e => e.TransferType == 3 && e.IsIn).Select(e => e.Address).FirstOrDefault();

            File.Delete(_path);
            using (var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified))
            {
                listener.Bind(new UnixDomainSocketEndPoint(_path));
                listener.Listen(1);
                _host = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified) { ReceiveTimeout = 60_000 };
                _host.Connect(new UnixDomainSocketEndPoint(_path));
                _server = listener.Accept();
            }
            _connection = Import();
        }

        /// <summary>The server's connection with no server: what its sends
        /// use.</summary>
        UsbipServer.Connection Import()
        {
            var connection = (UsbipServer.Connection)RuntimeHelpers.GetUninitializedObject(typeof(UsbipServer.Connection));
            void Set(string field, object value) =>
                (typeof(UsbipServer.Connection).GetField(field, Hidden) ?? throw new MissingFieldException("Connection", field)).SetValue(connection, value);
            Set("_socket", _server);
            Set("_sendLock", new object());
            Set("_tx", new byte[UsbipProtocol.HeaderSize + 4096]);
            if (!_device.TryClaimConnection(connection)) throw new IOException("the device refused the connection");
            return connection;
        }

        /// <summary>The import ends and a new one takes the device.</summary>
        public void Replug()
        {
            _device.DetachConnection(_connection);
            _connection = Import();
        }

        static Dictionary<int, T> Cache<T>(string name) =>
            (Dictionary<int, T>)(typeof(SharedMemoryIO).GetField(name, Hidden) ?? throw new MissingFieldException("SharedMemoryIO", name)).GetValue(null)!;

        static IntPtr Made(IntPtr handle) => handle != IntPtr.Zero ? handle : throw new IOException($"Windows error {Marshal.GetLastPInvokeError()}");

        /// <summary>A section without a name where SharedMemoryIO keeps the
        /// named one, so DestroyController releases it.</summary>
        void Plant(string views, string handles, int size)
        {
            IntPtr h = Made(CreateFileMappingW(new IntPtr(-1), IntPtr.Zero, 0x04 /* PAGE_READWRITE */, 0, (uint)size, null));
            Cache<IntPtr>(views)[_index] = Made(MapViewOfFile(h, 0xF001F /* FILE_MAP_ALL_ACCESS */, 0, 0, 0));
            Cache<IntPtr>(handles)[_index] = h;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern IntPtr CreateFileMappingW(IntPtr file, IntPtr attributes, uint protect, uint sizeHigh, uint sizeLow, string? name);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern IntPtr MapViewOfFile(IntPtr mapping, uint access, uint offsetHigh, uint offsetLow, nuint bytes);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern IntPtr CreateEventW(IntPtr attributes, bool manualReset, bool initialState, string? name);

        public bool Serves => _device.ServesPid;
        public int Refusals => _device.PidPoolRefusals;

        IntPtr View { get { lock (SharedMemoryIO.PidStateLock) return SharedMemoryIO.PidStateViewLocked(_index, SharedMemoryIO.AnnounceDeviceDelivery(_index)); } }
        public bool HasSection => Section != IntPtr.Zero;
        IntPtr _view;
        IntPtr Section => _view != IntPtr.Zero ? _view : _view = View;
        public byte Byte(int offset) => Marshal.ReadByte(Section, offset);
        public ulong Taken => (uint)Marshal.ReadInt32(Section, SharedMemoryIO.PID_OFFSET_EBI_BITMAP) | (ulong)(uint)Marshal.ReadInt32(Section, SharedMemoryIO.PID_OFFSET_EBI_BITMAP_HIGH) << 32;
        public int Count => Marshal.ReadInt32(Section, SharedMemoryIO.PID_OFFSET_EBI_COUNT);
        public string Show => $"numbers 0x{Taken:X10}, count {Count}";

        public void PublishPool(ushort ram, byte effects) { lock (SharedMemoryIO.PidStateLock) SharedMemoryIO.WritePidPool(Section, ref _publish, ram, effects, deviceManagedPool: true, sharedParameterBlocks: true); }
        /// <summary>HMController.PublishPidState on a USB/IP device.</summary>
        public void PublishState(byte number, PidStateFlags flags) => _device.SendPidState(Section, ref _publish, number, (byte)flags);

        /// <summary>HMController.SubmitRawReport with every byte the same,
        /// and the frame waits for a read once this returns.</summary>
        public void Frame(byte fill)
        {
            var data = new byte[_frameBytes];
            Array.Fill(data, fill);
            SharedMemoryIO.WriteInputFrame(Cache<IntPtr>("s_inputViews")[_index], IntPtr.Zero, ref _frame, data, data.Length, null);
            for (long end = Environment.TickCount64 + 60_000; _frames.Count != 1;)
            {
                if (Environment.TickCount64 >= end) throw new IOException("the frame does not wait for a read");
                System.Threading.Thread.Sleep(1);
            }
        }
        public void PublishLoad(byte number, ushort ram) { lock (SharedMemoryIO.PidStateLock) SharedMemoryIO.WritePidBlockLoad(Section, ref _publish, number, 1, ram); }

        /// <summary>GET_REPORT(Feature).</summary>
        public string Get(byte id)
        {
            var (status, data) = Submit(input: true, 0, 5, Setup(0xA1, 0x01, 0x0300 | id, 5), Array.Empty<byte>());
            return status == 0 ? Convert.ToHexString(data) : "stalled";
        }

        /// <summary>GET_REPORT(Input) of the PID State report.</summary>
        public string State(byte id = 0x14)
        {
            var (status, data) = Submit(input: true, 0, 3, Setup(0xA1, 0x01, 0x0100 | id, 3), Array.Empty<byte>());
            return status == 0 ? Convert.ToHexString(data) : "stalled";
        }

        /// <summary>A read of the interrupt IN endpoint, which a report
        /// answers at once or later.</summary>
        public uint Ask()
        {
            uint seq = _seq++;
            _open.Add(seq);
            _device.HandleSubmit(Command(seq, input: true, (uint)(_in & 0x0F), 64, 0), Array.Empty<byte>(), ReadOnlySpan<(uint, uint)>.Empty);
            return seq;
        }

        public string Answer(uint seq)
        {
            var (status, data) = Reply(seq, input: true);
            return status == 0 ? Convert.ToHexString(data) : $"status {status}";
        }

        public string Next() => Answer(Ask());

        /// <summary>SET_REPORT, type 2 an output report, type 3 a feature.</summary>
        public void SetReport(int type, byte id, params byte[] data)
        {
            var report = data.Prepend(id).ToArray();
            Submit(input: false, 0, report.Length, Setup(0x21, 0x09, type << 8 | id, report.Length), report);
        }

        /// <summary>WriteFile: the interrupt OUT endpoint.</summary>
        public void Write(byte id, params byte[] data)
        {
            var report = data.Prepend(id).ToArray();
            if (_out == 0) throw new IOException("the device has no interrupt OUT endpoint");
            Submit(input: false, (uint)(_out & 0x0F), report.Length, 0, report);
        }

        /// <summary>Create New Effect, then the Block Load it filled.</summary>
        public string Create()
        {
            SetReport(3, 0x11, 1, 0, 0);
            return Get(0x12);
        }

        static ulong Setup(int type, int request, int value, int length) => (uint)type | (ulong)(uint)request << 8 | (ulong)(uint)value << 16 | (ulong)(uint)length << 48;

        static UsbipProtocol.CommandHeader Command(uint seq, bool input, uint endpoint, int length, ulong setup) => new()
        {
            Command = UsbipProtocol.CmdSubmit, Seqnum = seq, Direction = input ? 1u : 0u, Ep = endpoint,
            TransferBufferLength = length, NumberOfPackets = UsbipProtocol.NumberOfPacketsNonIsoch, Setup = setup,
        };

        (int Status, byte[] Data) Submit(bool input, uint endpoint, int length, ulong setup, byte[] data)
        {
            uint seq = _seq++;
            _device.HandleSubmit(Command(seq, input, endpoint, length, setup), data, ReadOnlySpan<(uint, uint)>.Empty);
            return Reply(seq, input);
        }

        // Reads of the IN endpoint that have no answer yet, and answers that
        // came before they were looked for.
        readonly HashSet<uint> _open = new();
        readonly Dictionary<uint, (int, byte[])> _came = new();

        (int Status, byte[] Data) Reply(uint seq, bool input)
        {
            (int, byte[]) reply;
            while (!_came.Remove(seq, out reply))
            {
                byte[] r = Read(48);
                uint came = BinaryPrimitives.ReadUInt32BigEndian(r.AsSpan(4));
                bool read = _open.Remove(came);
                if (BinaryPrimitives.ReadUInt32BigEndian(r) != 3 || came != seq && !read) throw new IOException($"no RET_SUBMIT for {seq}");
                int n = BinaryPrimitives.ReadInt32BigEndian(r.AsSpan(24));
                _came[came] = (BinaryPrimitives.ReadInt32BigEndian(r.AsSpan(20)), (read || input) && n > 0 ? Read(n) : Array.Empty<byte>());
            }
            return reply;
        }

        byte[] Read(int n)
        {
            var b = new byte[n];
            for (int got = 0; got < n;)
            {
                int more = _host.Receive(b, got, n - got, SocketFlags.None);
                if (more <= 0) throw new IOException("the device closed the connection");
                got += more;
            }
            return b;
        }

        public void Dispose()
        {
            _device.Dispose();
            _host.Dispose();
            _server.Dispose();
            File.Delete(_path);
            SharedMemoryIO.DestroyController(_index);
        }
    }
}
