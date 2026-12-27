using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using HIDMaestro;
using HIDMaestro.Internal;
using HIDMaestro.Internal.Usbip;

/// <summary>What a DualSense reports about its adaptive triggers. The host's
/// reports are laid out here by hand, as Nielk1's effect generator fills the
/// 11-byte blocks and as SDL places them, so the library's own encoder has no
/// part in them. The bytes read back are the ones DagorEngine, duaLib and
/// Special K read: 42 and 43 (status over stop location, right then left) and
/// 48 (the running effect, right in the low four bits) of USB report 0x01,
/// one later in Bluetooth report 0x31.</summary>
internal static class TriggerEffectChecks
{
    const BindingFlags Instance = BindingFlags.Instance | BindingFlags.NonPublic;
    const BindingFlags Static = BindingFlags.Static | BindingFlags.NonPublic;
    static int s_total, s_failures;

    static void Check(string what, bool ok, string detail = "")
    {
        s_total++;
        if (!ok) s_failures++;
        Console.WriteLine($"  [{(ok ? "PASS" : "FAIL")}] {what}{(ok || detail.Length == 0 ? "" : ": " + detail)}");
    }

    static readonly (string Id, bool Bt)[] s_pads =
    {
        ("dualsense", false), ("dualsense-edge", false), ("dualsense-composite", false), ("dualsense-edge-composite", false),
        ("dualsense-bt", true), ("dualsense-edge-bt", true), ("dualsense-bt-full", true),
    };

    // ── The host's side ────────────────────────────────────────────────
    static byte[] Off() => new byte[] { 0x05, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 };

    static byte[] Zones(byte mode, int position)
    {
        var b = new byte[11];
        b[0] = mode;
        int zones = 0, strengths = 0;
        for (int i = position; i < 10; i++) { zones |= 1 << i; strengths |= 5 << 3 * i; }
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(1), (ushort)zones);
        BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(3), strengths);
        return b;
    }
    static byte[] Feedback(int position) => Zones(0x21, position);
    static byte[] Vibration(int position)
    {
        var b = Zones(0x26, position);
        b[9] = 30;
        return b;
    }
    static byte[] Weapon(int start, int end)
    {
        var b = new byte[11];
        b[0] = 0x25;
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(1), (ushort)(1 << start | 1 << end));
        b[3] = 7;
        return b;
    }

    const byte RightOn = 0x04, LeftOn = 0x08;

    /// <summary>The 47 state bytes a host sends, from the first flags
    /// byte.</summary>
    static byte[] State(byte flags, byte[]? right, byte[]? left)
    {
        var s = new byte[47];
        s[0] = flags;
        right?.CopyTo(s, 10);
        left?.CopyTo(s, 21);
        return s;
    }

    static uint Crc(byte seed, ReadOnlySpan<byte> data)
    {
        uint c = 0xFFFFFFFFu;
        void Add(byte b)
        {
            c ^= b;
            for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
        }
        Add(seed);
        foreach (byte b in data) Add(b);
        return ~c;
    }
    static byte[] Signed(byte[] r)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(r.AsSpan(r.Length - 4), Crc(0xA2, r.AsSpan(0, r.Length - 4)));
        return r;
    }

    static byte[] Usb(byte[] state) => new byte[] { 0x02 }.Concat(state).ToArray();
    /// <summary>SDL 3's framing: a sequence tag, 0x10, the state from byte 3.</summary>
    static byte[] Bt3(byte[] state)
    {
        var r = new byte[78];
        r[0] = 0x31; r[1] = 0x20; r[2] = 0x10;
        state.CopyTo(r, 3);
        return Signed(r);
    }
    /// <summary>SDL 2's framing: 0x02, the state from byte 2.</summary>
    static byte[] Bt2(byte[] state)
    {
        var r = new byte[78];
        r[0] = 0x31; r[1] = 0x02;
        state.CopyTo(r, 2);
        return Signed(r);
    }
    /// <summary>Report 0x32 with the state as packet 0x10 behind an audio
    /// packet.</summary>
    static byte[] Bt32(byte[] state, int length)
    {
        var r = new byte[length];
        r[0] = 0x32; r[1] = 0x30;
        r[2] = 0x91; r[3] = 7;
        r[11] = 0x90; r[12] = 47;
        state.CopyTo(r, 13);
        return Signed(r);
    }

    // ── The pad's side ─────────────────────────────────────────────────
    sealed class Pad
    {
        public readonly HMProfile Profile;
        public readonly bool Bt;
        public readonly TriggerEffects Effects;
        readonly VendorBlobCodec.EncoderState _state = new();
        public readonly byte[] Report;

        public Pad(HMContext ctx, string id, bool bt)
        {
            Profile = ctx.GetProfile(id)!;
            Bt = bt;
            Effects = TriggerEffects.For(Profile.ExtendedOutputReport) ?? throw new InvalidOperationException($"{id} declares no triggerEffects.");
            _state.Effects = Effects;
            Report = new byte[Profile.ExtendedReport!.Size];
        }

        public void Host(byte[] report, int carrierLength = 0) => Effects.Read(report[0], report.AsSpan(1), carrierLength);
        public void Send(byte flags, byte[]? right, byte[]? left)
        {
            var s = State(flags, right, left);
            Host(Bt ? Bt3(s) : Usb(s));
        }

        /// <summary>The next report at these pulls, in tenths of the
        /// stroke: 3.5 is the middle of the fourth zone.</summary>
        public (byte Right, byte Left, byte Effect) At(double right, double left)
        {
            var st = new HMGamepadState();
            VendorBlobCodec.EncodeInput(Profile.ExtendedReport!, in st, 0.5f, 0.5f, 0.5f, 0.5f, (float)(left / 10), (float)(right / 10), Report, _state);
            int o = Bt ? 1 : 0;
            return (Report[42 + o], Report[43 + o], Report[48 + o]);
        }
        public bool CrcOk => !Bt || BinaryPrimitives.ReadUInt32LittleEndian(Report.AsSpan(74)) == Crc(0xA1, Report.AsSpan(0, 74));
    }

    static string X((byte, byte, byte) v) => $"{v.Item1:X2} {v.Item2:X2} {v.Item3:X2}";

    static void Same(string what, (byte, byte, byte) got, byte right, byte left, byte effect) =>
        Check(what, got == (right, left, effect), $"{X(got)}, not {right:X2} {left:X2} {effect:X2}");

    public static void Run(HMContext ctx, ref int total, ref int failures)
    {
        Console.WriteLine("--- DualSense trigger effects in the input report ---");
        foreach (var (id, bt) in s_pads) OnePad(ctx, id, bt);
        Framings(ctx);
        NoCost(ctx);
        Refusals(ctx);
        Controllers(ctx);
        RawFrames(ctx);
        total += s_total;
        failures += s_failures;
        Console.WriteLine();
    }

    static void OnePad(HMContext ctx, string id, bool bt)
    {
        var p = new Pad(ctx, id, bt);
        // 09 09 00 is what a wired DualSense at rest sends in every report
        // of DJm00n/ControllersInfo's capture.
        Same($"{id}: at rest, no effect", p.At(0, 0), 0x09, 0x09, 0x00);
        Same($"{id}: pulled, no effect", p.At(10, 10), 0x09, 0x09, 0x00);

        p.Send(RightOn, Weapon(3, 6), null);
        Same($"{id}: weapon on R2, released", p.At(0, 0), 0x09, 0x09, 0x02);
        Same($"{id}: weapon, before its start", p.At(2.5, 0), 0x09, 0x09, 0x02);
        Same($"{id}: weapon, between start and end", p.At(4.5, 0), 0x19, 0x09, 0x02);
        Same($"{id}: weapon, past its end", p.At(6.5, 0), 0x29, 0x09, 0x02);
        Same($"{id}: weapon, back between, still fired", p.At(4.5, 0), 0x29, 0x09, 0x02);
        Same($"{id}: weapon, back before its start, ready", p.At(2.5, 0), 0x09, 0x09, 0x02);
        Same($"{id}: weapon, a second pull", p.At(4.5, 0), 0x19, 0x09, 0x02);

        p.Send(LeftOn, null, Feedback(4));
        Same($"{id}: feedback on L2 leaves R2's weapon", p.At(4.5, 3.5), 0x19, 0x09, 0x12);
        Same($"{id}: feedback, load applied", p.At(4.5, 4.5), 0x19, 0x19, 0x12);

        p.Send((byte)(RightOn | LeftOn), Vibration(5), Off());
        Same($"{id}: vibration on R2 before its start, L2 off", p.At(4.5, 9), 0x09, 0x09, 0x03);
        Same($"{id}: vibration, vibrating", p.At(5.5, 9), 0x19, 0x09, 0x03);

        p.Send(0x03, Off(), Weapon(2, 4));
        Same($"{id}: blocks without their enable bits change nothing", p.At(5.5, 9), 0x19, 0x09, 0x03);

        p.Send((byte)(RightOn | LeftOn), new byte[] { 0x02, 0x40, 0xA0, 0xFF, 0, 0, 0, 0, 0, 0, 0 }, Off());
        Same($"{id}: a mode the pad reports nothing for", p.At(9, 9), 0x09, 0x09, 0x00);
        Check($"{id}: the report's CRC covers the new bytes", p.CrcOk);

        // Resent without a change, as a game does on each frame.
        p.Send(RightOn, Weapon(3, 6), null);
        p.At(7, 0);
        p.Send(RightOn, Weapon(3, 6), null);
        Same($"{id}: the same weapon again keeps fired", p.At(4.5, 0), 0x29, 0x09, 0x02);
        p.Send(RightOn, Weapon(3, 8), null);
        Same($"{id}: another weapon starts anew", p.At(4.5, 0), 0x19, 0x09, 0x02);
        Check($"{id}: the CRC over a running effect", p.CrcOk);
    }

    static void Framings(HMContext ctx)
    {
        var state = State(RightOn | LeftOn, Weapon(3, 6), Feedback(4));
        foreach (string id in new[] { "dualsense-bt", "dualsense-edge-bt", "dualsense-bt-full" })
        {
            var p = new Pad(ctx, id, bt: true);
            p.Host(Bt2(state));
            Same($"{id}: SDL 2's framing", p.At(4.5, 4.5), 0x19, 0x19, 0x12);

            int length = p.Profile.Inner.GetOrBuildReportMap().Find(HidReportKind.Output, 0x32)?.FrameBytes ?? 0;
            p = new Pad(ctx, id, bt: true);
            if (length > 0)
            {
                p.Host(Bt32(state, length), length);
                Same($"{id}: the state as a packet in report 0x32 ({length} bytes)", p.At(4.5, 4.5), 0x19, 0x19, 0x12);
                p = new Pad(ctx, id, bt: true);
                var broken = Bt32(state, length);
                broken[^1] ^= 1;
                p.Host(broken, length);
                Same($"{id}: report 0x32 with a wrong CRC sets nothing", p.At(4.5, 4.5), 0x09, 0x09, 0x00);
            }
            else Check($"{id}: the descriptor declares report 0x32", false);

            foreach (var bad in new[] { Bt3(state), Bt2(state) })
            {
                bad[^2] ^= 0x10;
                p.Host(bad);
            }
            Same($"{id}: report 0x31 with a wrong CRC sets nothing", p.At(4.5, 4.5), 0x09, 0x09, 0x00);
            p.Host(new byte[] { 0x31 });
            p.Host(Bt3(state).AsSpan(0, 20).ToArray());
            Same($"{id}: a report cut short sets nothing past its end", p.At(0, 9), 0x09, 0x09, p.Report[49]);
        }
        var usb = new Pad(ctx, "dualsense", bt: false);
        for (int n = 1; n < 48; n++) usb.Host(Usb(state).AsSpan(0, n).ToArray());
        Same("dualsense: every shorter report is read without a fault, and one that holds both blocks counts", usb.At(4.5, 4.5), 0x19, 0x19, 0x12);
        usb = new Pad(ctx, "dualsense", bt: false);
        for (int n = 1; n <= 13; n++) usb.Host(Usb(state).AsSpan(0, n).ToArray());
        Same("dualsense: a report that ends inside a zone mask sets nothing", usb.At(4.5, 4.5), 0x09, 0x09, 0x00);
    }

    static void NoCost(HMContext ctx)
    {
        foreach (var (id, bt) in new[] { ("dualsense", false), ("dualsense-bt", true) })
        {
            var p = new Pad(ctx, id, bt);
            var state = State(RightOn | LeftOn, Weapon(3, 6), Vibration(2));
            var report = bt ? Bt3(state) : Usb(state);
            p.Host(report);
            p.At(1, 1);
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 20_000; i++)
            {
                p.Host(report);
                p.At(i % 11, (i + 5) % 11);
            }
            long used = GC.GetAllocatedBytesForCurrentThread() - before;
            Check($"{id}: 20,000 host reports and 20,000 input reports allocate nothing", used == 0, $"{used} bytes");
        }
        foreach (string id in new[] { "dualshock-4-v2", "dualshock-4-v1", "xbox-series-xs-bt", "switch-pro-controller" })
        {
            var profile = ctx.GetProfile(id);
            if (profile == null) continue;
            bool none = TriggerEffects.For(profile.ExtendedOutputReport) == null
                && (profile.ExtendedReport == null || !VendorBlobProgram.Get(profile.ExtendedReport).ReportsEffects);
            Check($"{id}: no trigger effects, nothing to run", none);
        }
        // A profile of a program's own that has the fields and not the key.
        var spec = ctx.GetProfile("dualsense")!.ExtendedReport!;
        var bare = new byte[spec.Size];
        var st = new HMGamepadState();
        VendorBlobCodec.EncodeInput(spec, in st, 0.5f, 0.5f, 0.5f, 0.5f, 1f, 1f, bare, new VendorBlobCodec.EncoderState());
        Same("the fields alone, with no effects declared", (bare[42], bare[43], bare[48]), 0x09, 0x09, 0x00);
    }

    static void Refusals(HMContext ctx)
    {
        string json = JsonOf("dualsense");
        string? Refuse(Action<JsonObject> edit)
        {
            var o = JsonNode.Parse(json)!.AsObject();
            edit(o);
            try
            {
                ControllerProfile.Parse(Encoding.UTF8.GetBytes(o.ToJsonString()))!.ValidateDeviceModel();
                return null;
            }
            catch (Exception e) when (e is InvalidOperationException or System.Text.Json.JsonException) { return e.Message; }
        }
        static JsonObject Effects(JsonObject o) => o["extendedOutputReport"]!["triggerEffects"]!.AsObject();
        static JsonObject InputField(JsonObject o, string semantic) =>
            o["extendedReport"]!["fields"]!.AsArray().First(f => (string?)f!["semantic"] == semantic)!.AsObject();
        Check("the catalog's profile loads", Refuse(_ => { }) == null, Refuse(_ => { }) ?? "");
        void Refused(string what, string says, Action<JsonObject> edit)
        {
            string? m = Refuse(edit);
            Check($"refused: {what}", m != null && m.Contains(says, StringComparison.Ordinal), m ?? "loads");
        }
        Refused("triggerEffects on the input report", "extendedReport.triggerEffects", o => o["extendedReport"]!["triggerEffects"] = Effects(o).DeepClone());
        Refused("neither right nor left", "neither right nor left", o => { Effects(o).Remove("right"); Effects(o).Remove("left"); });
        Refused("a block no field holds", "right.field", o => Effects(o)["right"]!["field"] = "nothing");
        Refused("enable bits no field holds", "left.enableField", o => Effects(o)["left"]!["enableField"] = "nothing");
        Refused("no enable bit", "right.enableMask", o => Effects(o)["right"]!["enableMask"] = 0);
        Refused("a zone mask past its block", "zonesAt", o => Effects(o)["zonesAt"] = 10);
        Refused("a zone mask over the mode", "zonesAt", o => Effects(o)["zonesAt"] = 0);
        Refused("zones that do not begin at 0", "zoneStarts[0]", o => Effects(o)["zoneStarts"]![0] = 1);
        Refused("zones that do not rise", "zoneStarts[4]", o => Effects(o)["zoneStarts"]![4] = 77);
        Refused("no modes", "modes", o => Effects(o)["modes"] = new JsonArray());
        Refused("a mode listed twice", "modes[1].mode", o => Effects(o)["modes"]![1]!["mode"] = "0x21");
        Refused("a mode that is no byte", "modes[0].mode", o => Effects(o)["modes"]![0]!["mode"] = "feedback");
        Refused("a reported number past four bits", "modes[2].reports", o => Effects(o)["modes"]![2]!["reports"] = 16);
        Refused("a status of no kind", "modes[2].status", o => Effects(o)["modes"]![2]!["status"] = "pull");
        Refused("a key of no meaning", "zoneStart", o => Effects(o)["zoneStart"] = 1);
        Refused("a trigger-effect field of an unknown value", "leftTriggerStatus", o => InputField(o, "rightTriggerStatus")["semantic"] = "status");
        Refused("a trigger-effect field of three bits", "four bits", o => InputField(o, "rightTriggerStatus")["bits"] = "4-6");
        Refused("a trigger-effect field in an output report", "extendedReport.fields", o =>
            o["extendedOutputReport"]!["fields"]!.AsArray().Add(InputField(o, "rightTriggerStatus").DeepClone()));
        Check("one trigger alone loads", Refuse(o => Effects(o).Remove("left")) == null, Refuse(o => Effects(o).Remove("left")) ?? "");
    }

    static string JsonOf(string id)
    {
        var asm = typeof(HMContext).Assembly;
        foreach (string n in asm.GetManifestResourceNames().Where(n => n.StartsWith("HIDMaestro.Profiles.", StringComparison.Ordinal)))
        {
            using var r = new System.IO.StreamReader(asm.GetManifestResourceStream(n)!, Encoding.UTF8);
            string text = r.ReadToEnd();
            if (JsonNode.Parse(text) is JsonObject o && (string?)o["id"] == id) return text;
        }
        throw new InvalidOperationException($"The catalog has no {id}.");
    }

    // ── A controller on process memory ─────────────────────────────────

    /// <summary>The SDK's controller with its output thread on a ring this
    /// check writes as the driver and the USB/IP device do. Its clock is
    /// stopped, so each input report is one this check asks for, unless
    /// <c>ownClock</c> leaves it running.</summary>
    sealed class Offline : IDisposable
    {
        public readonly HMController C;
        readonly int _index;
        readonly IntPtr _view, _ring;
        readonly Action _tick;
        readonly SemaphoreSlim _seen = new(0);
        uint _head;

        public Offline(HMContext ctx, string id, int index, bool ownClock = false)
        {
            _index = index;
            _view = Marshal.AllocHGlobal(SharedMemoryIO.SHARED_INPUT_SIZE);
            _ring = Marshal.AllocHGlobal(SharedMemoryIO.SHARED_OUTPUT_SIZE);
            Marshal.Copy(new byte[SharedMemoryIO.SHARED_INPUT_SIZE], 0, _view, SharedMemoryIO.SHARED_INPUT_SIZE);
            Marshal.Copy(new byte[SharedMemoryIO.SHARED_OUTPUT_SIZE], 0, _ring, SharedMemoryIO.SHARED_OUTPUT_SIZE);
            Cache("s_inputViews")[index] = _view;
            Cache("s_outputViews")[index] = _ring;
            SharedMemoryIO.MarkOutputStart(index);
            var ctor = typeof(HMController).GetConstructor(Instance, new[]
            {
                typeof(HMContext), typeof(int), typeof(HMProfile), typeof(string), typeof(UsbipBackendHandle), typeof(string),
            }) ?? throw new MissingMethodException("HMController's private constructor changed.");
            var context = (HMContext)RuntimeHelpers.GetUninitializedObject(typeof(HMContext));
            C = (HMController)ctor.Invoke(new object?[] { context, index, new HMProfile(ctx.GetProfile(id)!.Inner), null, null, null });
            if (!ownClock) StopClock();
            _tick = typeof(HMController).GetMethod("RepeatLastFrame", Instance)!.CreateDelegate<Action>(C);
            C.OutputReceived += (_, pkt) => { if (pkt.ReportId == Marker) _seen.Release(); };
            // A Bluetooth pad sends report 0x31 once a host has read its
            // calibration.
            Write(HMOutputSource.HidFeatureRead, 0x05, Array.Empty<byte>());
        }

        const byte Marker = 0xEE;

        void StopClock() => (typeof(HMController).GetField("_idleClock", Instance)!.GetValue(C) as IDeviceClock)?.Stop(1000);

        /// <summary>Writes a report into the ring and waits until the output
        /// thread has read it, which a marker behind it shows.</summary>
        public bool Host(byte[] report)
        {
            Write(HMOutputSource.HidOutput, report[0], report.AsSpan(1).ToArray());
            return Drained();
        }

        public bool Drained()
        {
            Write(HMOutputSource.HidOutput, Marker, Array.Empty<byte>());
            return _seen.Wait(10_000);
        }

        void Write(HMOutputSource source, byte id, byte[] data)
        {
            uint seq = _head + 1;
            int slot = SharedMemoryIO.OUTPUT_HEADER_SIZE + (int)((seq - 1) % SharedMemoryIO.OUTPUT_RING_SLOTS) * SharedMemoryIO.OUTPUT_SLOT_SIZE;
            Marshal.WriteByte(_ring, slot + SharedMemoryIO.OUTPUT_SLOT_OFFSET_SOURCE, (byte)source);
            Marshal.WriteByte(_ring, slot + SharedMemoryIO.OUTPUT_SLOT_OFFSET_REPORT_ID, id);
            Marshal.WriteInt16(_ring, slot + SharedMemoryIO.OUTPUT_SLOT_OFFSET_SIZE, (short)data.Length);
            if (data.Length > 0) Marshal.Copy(data, 0, _ring + slot + SharedMemoryIO.OUTPUT_SLOT_OFFSET_DATA, data.Length);
            Thread.MemoryBarrier();
            Marshal.WriteInt32(_ring, slot + SharedMemoryIO.OUTPUT_SLOT_OFFSET_SEQNO, (int)seq);
            Thread.MemoryBarrier();
            Marshal.WriteInt32(_ring, 0, (int)seq);
            _head = seq;
        }

        /// <summary>One tick of the pad's clock. A frame inside the last
        /// period is that period's report, so the tick comes after
        /// it.</summary>
        public void Repeat()
        {
            Thread.Sleep(20);
            _tick();
        }

        public byte[] Report()
        {
            int len = Marshal.ReadInt32(_view, SharedMemoryIO.EXTENDED_SIZE_OFFSET);
            var e = new byte[Math.Clamp(len, 0, SharedMemoryIO.EXTENDED_DATA_CAPACITY)];
            Marshal.Copy(_view + SharedMemoryIO.EXTENDED_DATA_OFFSET, e, 0, e.Length);
            return e;
        }

        public void Dispose()
        {
            StopClock();
            try { ((CancellationTokenSource)typeof(HMController).GetField("_outputCts", Instance)!.GetValue(C)!).Cancel(); }
            catch (ObjectDisposedException) { }
            ((Thread?)typeof(HMController).GetField("_outputThread", Instance)!.GetValue(C))?.Join(5000);
            SharedMemoryIO.UnregisterOutputPump(_index);
            Cache("s_inputViews").Remove(_index);
            Cache("s_outputViews").Remove(_index);
            Marshal.FreeHGlobal(_view);
            Marshal.FreeHGlobal(_ring);
        }

        static Dictionary<int, IntPtr> Cache(string field) =>
            (Dictionary<int, IntPtr>)typeof(SharedMemoryIO).GetField(field, Static)!.GetValue(null)!;
    }

    static void Controllers(HMContext ctx)
    {
        int index = 7960;
        foreach (var (id, bt) in s_pads)
        {
            using var d = new Offline(ctx, id, index++);
            Check($"{id}, controller: the output thread runs", d.Drained());
            int o = bt ? 1 : 0;
            (byte, byte, byte) Read()
            {
                var r = d.Report();
                return r.Length > 48 + o ? (r[42 + o], r[43 + o], r[48 + o]) : ((byte)0xFF, (byte)0xFF, (byte)0xFF);
            }
            byte[] Frame(byte[] s) => bt ? Bt3(s) : Usb(s);
            // Sony's descriptors put the right stick on Z and Rz, L2 on Rx
            // and R2 on Ry.
            var axes = new Dictionary<HMAxis, float>
            {
                [HMAxis.X] = 0.5f, [HMAxis.Y] = 0.5f, [HMAxis.Z] = 0.5f, [HMAxis.Rz] = 0.5f, [HMAxis.Rx] = 0.45f, [HMAxis.Ry] = 0.45f,
            };
            d.C.SubmitState(new HMGamepadState { Axes = axes });
            Same($"{id}, controller: pulled with no effect", Read(), 0x09, 0x09, 0x00);
            bool read = d.Host(Frame(State(RightOn | LeftOn, Weapon(3, 6), Feedback(6))));
            Check($"{id}, controller: the output thread read the report", read);
            d.Repeat();
            Same($"{id}, controller: the next repeat carries the effect, no control changed", Read(), 0x19, 0x09, 0x12);
            var sent = d.Report();
            Check($"{id}, controller: the repeat's CRC", !bt || BinaryPrimitives.ReadUInt32LittleEndian(sent.AsSpan(74)) == Crc(0xA1, sent.AsSpan(0, 74)));

            var raw = d.Report();
            raw[42 + o] = 0xA5; raw[43 + o] = 0x5A; raw[48 + o] = 0xC3;
            d.C.SubmitRawExtendedReport(raw);
            d.Host(Frame(State(RightOn | LeftOn, Off(), Feedback(2))));
            d.Repeat();
            Same($"{id}, controller: a raw report keeps its bytes", Read(), 0xA5, 0x5A, 0xC3);
            d.C.SubmitState(new HMGamepadState { Axes = axes });
            Same($"{id}, controller: the next state reports the effect that came meanwhile", Read(), 0x09, 0x19, 0x10);

            // The same with nothing but the pad's own clock to send it.
            using var own = new Offline(ctx, id, index++, ownClock: true);
            own.Drained();
            own.C.SubmitState(new HMGamepadState { Axes = axes });
            own.Host(Frame(State(RightOn | LeftOn, Weapon(3, 6), Feedback(6))));
            byte[] seen = own.Report();
            var waited = System.Diagnostics.Stopwatch.StartNew();
            while ((seen.Length <= 48 + o || seen[48 + o] != 0x12) && waited.ElapsedMilliseconds < 5000)
            {
                Thread.Sleep(1);
                seen = own.Report();
            }
            Check($"{id}, controller: its own clock sends the effect", seen.Length > 48 + o && seen[42 + o] == 0x19 && seen[48 + o] == 0x12,
                $"{waited.ElapsedMilliseconds} ms, {seen.Length} bytes");
        }
    }

    // ── Frames a program builds itself ─────────────────────────────────

    /// <summary>A program such as PadForge sends its USB DualSense presets
    /// through SubmitRawReport and leaves the trigger status at zero. The
    /// frame goes out with the status a report built from a state has. Any
    /// other value there, and a frame with a CRC, is the program's.</summary>
    static void RawFrames(HMContext ctx)
    {
        int index = 7980;
        foreach (var (id, bt) in s_pads)
        {
            using var d = new Offline(ctx, id, index++);
            d.Drained();
            if (bt) RawBluetooth(d, id);
            else
            {
                RawUsb(ctx, d, id);
                AsFromState(ctx, id);
            }
        }
        foreach (string id in new[] { "dualshock-4-v2", "xbox-360-wired", "dualsense-bt" })
        {
            using var d = new Offline(ctx, id, index++);
            Check($"{id}, raw: the submit path holds no trigger status to look at",
                typeof(HMController).GetField("_rawTriggerStatus", Instance)!.GetValue(d.C) == null);
        }
    }

    static byte[] RawFrame(int size, double right, double left)
    {
        var f = new byte[size];
        f[0] = 0x01;
        f[1] = 0x7E; f[2] = 0x81; f[3] = 0x80; f[4] = 0x7F;
        f[5] = (byte)Math.Round(left * 25.5);
        f[6] = (byte)Math.Round(right * 25.5);
        f[7] = 0x33; f[8] = 0x28; f[9] = 0x01;
        f[28] = 0xA7; f[53] = 0x0A;
        return f;
    }

    static void RawUsb(HMContext ctx, Offline d, string id)
    {
        var inner = ctx.GetProfile(id)!.Inner;
        int size = inner.ExtendedReport!.Size;
        // SubmitRawReport lays the profile's fixed bytes over a frame.
        byte[] Fixed(byte[] f)
        {
            var e = (byte[])f.Clone();
            foreach (var x in inner.InputDefaults ?? new()) e[x.Byte] = (byte)x.Value;
            return e;
        }
        var ways = new (string Name, Action<byte[]> Send, Func<byte[], byte[]> Expect)[]
        {
            ("SubmitRawReport, data only", f => d.C.SubmitRawReport(f.AsSpan(1)), Fixed),
            ("SubmitRawReport, with its ID", f => d.C.SubmitRawReport(f), Fixed),
            ("SubmitRawExtendedReport", f => d.C.SubmitRawExtendedReport(f), f => (byte[])f.Clone()),
        };
        var pull = new (double Right, double Left, byte R, byte L)[]
        {
            (0, 0, 0x09, 0x09), (2.5, 3.5, 0x09, 0x09), (4.5, 3.5, 0x19, 0x09), (6.5, 4.5, 0x29, 0x19),
            (4.5, 4.5, 0x29, 0x19), (2.5, 9, 0x09, 0x19), (4.5, 0, 0x19, 0x09),
        };
        foreach (var (name, send, expect) in ways)
        {
            string at = $"{id}, {name}";
            bool kept = true;
            // The frame as it goes out, the caller's own compared after.
            string Sent(byte[] frame)
            {
                var before = (byte[])frame.Clone();
                send(frame);
                kept &= frame.AsSpan().SequenceEqual(before);
                return Convert.ToHexString(d.Report());
            }
            string With(byte[] frame, byte right, byte left, byte effect)
            {
                var e = expect(frame);
                e[42] = right; e[43] = left; e[48] = effect;
                return Convert.ToHexString(e);
            }

            d.Host(Usb(State(RightOn | LeftOn, Off(), Off())));
            var f = RawFrame(size, 4.5, 4.5);
            string got = Sent(f), want = With(f, 0x09, 0x09, 0x00);
            Check($"{at}: no effect set gives the resting value", got == want, $"{got}, not {want}");

            d.Host(Usb(State(RightOn | LeftOn, Weapon(3, 6), Feedback(4))));
            var wrong = new List<string>();
            foreach (var (right, left, r, l) in pull)
            {
                f = RawFrame(size, right, left);
                got = Sent(f);
                want = With(f, r, l, 0x12);
                if (got != want) wrong.Add($"R2 {right} L2 {left}: {got}, not {want}");
            }
            Check($"{at}: the status follows the frame's own pulls through the zones", wrong.Count == 0, string.Join("; ", wrong));

            wrong.Clear();
            foreach (int b in new[] { 42, 43, 48 })
                foreach (byte v in new byte[] { 0x01, 0x09, 0x80 })
                {
                    f = RawFrame(size, 4.5, 4.5);
                    f[b] = v;
                    got = Sent(f);
                    want = Convert.ToHexString(expect(f));
                    if (got != want) wrong.Add($"byte {b} = {v:X2}: {got}");
                }
            Check($"{at}: a frame with any value there goes out as written", wrong.Count == 0, string.Join("; ", wrong));
            Check($"{at}: the caller's buffer is never written to", kept);

            // The pad's clock repeats the frame while the program is quiet.
            d.Host(Usb(State(RightOn | LeftOn, Off(), Off())));
            f = RawFrame(size, 4.5, 4.5);
            Sent(f);
            d.Host(Usb(State(RightOn | LeftOn, Weapon(3, 6), Vibration(2))));
            d.Repeat();
            got = Convert.ToHexString(d.Report());
            Check($"{at}: the repeat has the status of its own moment", got == With(f, 0x19, 0x19, 0x32), got);
            d.Host(Usb(State(RightOn | LeftOn, Off(), Off())));
            d.Repeat();
            got = Convert.ToHexString(d.Report());
            Check($"{at}: and rests once the effects are off", got == With(f, 0x09, 0x09, 0x00), got);
        }

        d.Host(Usb(State(RightOn | LeftOn, Weapon(3, 6), Feedback(4))));
        var other = RawFrame(size, 4.5, 4.5);
        other[0] = 0x02;
        d.C.SubmitRawExtendedReport(other);
        bool otherKept = d.Report().AsSpan().SequenceEqual(other);
        var cut = RawFrame(size, 4.5, 4.5).AsSpan(0, size - 4).ToArray();
        d.C.SubmitRawExtendedReport(cut);
        Check($"{id}, raw: a frame of another ID or length goes out as written", otherKept && d.Report().AsSpan().SequenceEqual(cut));

        var steady = RawFrame(size, 4.5, 6.5);
        d.C.SubmitRawReport(steady.AsSpan(1));
        d.C.SubmitRawExtendedReport(steady);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 10_000; i++)
        {
            d.C.SubmitRawReport(steady.AsSpan(1));
            d.C.SubmitRawExtendedReport(steady);
        }
        long used = GC.GetAllocatedBytesForCurrentThread() - before;
        Check($"{id}, raw: 20,000 filled frames allocate nothing", used == 0, $"{used} bytes");
    }

    /// <summary>Report 0x31 ends in a CRC its program computed, over zeros in
    /// the trigger status, and the SDK computes none for a raw frame.</summary>
    static void RawBluetooth(Offline d, string id)
    {
        d.Host(Bt3(State(RightOn | LeftOn, Weapon(3, 6), Feedback(4))));
        var f = new byte[78];
        RawFrame(64, 4.5, 4.5).AsSpan(1).CopyTo(f.AsSpan(2));
        f[0] = 0x31; f[1] = 0x01;
        BinaryPrimitives.WriteUInt32LittleEndian(f.AsSpan(74), Crc(0xA1, f.AsSpan(0, 74)));
        d.C.SubmitRawExtendedReport(f);
        bool sent = d.Report().AsSpan().SequenceEqual(f);
        d.Repeat();
        Check($"{id}, raw: report 0x31 goes out as written, and its repeat too", sent && d.Report().AsSpan().SequenceEqual(f),
            Convert.ToHexString(d.Report()));
    }

    /// <summary>The two ways to one report: a state's, and the same frame
    /// with the status left out, filled in. Every count of both triggers,
    /// up and back down.</summary>
    static void AsFromState(HMContext ctx, string id)
    {
        var profile = ctx.GetProfile(id)!;
        var spec = profile.ExtendedReport!;
        int frames = 0, differ = 0, zeroStatus = 0;
        foreach (var (right, left) in new[] { (Weapon(3, 6), Feedback(4)), (Vibration(5), Weapon(2, 8)), (Off(), Weapon(4, 5)), (Feedback(0), Off()) })
        {
            var pad = new Pad(ctx, id, bt: false);
            pad.Send(RightOn | LeftOn, right, left);
            var effects = TriggerEffects.For(profile.ExtendedOutputReport)!;
            effects.Read(0x02, State(RightOn | LeftOn, right, left), 0);
            var raw = RawTriggerStatus.For(spec, effects)!;
            for (int i = 0; i <= 510; i++)
            {
                int r = i <= 255 ? i : 510 - i, l = 255 - r;
                pad.At(r / 25.5, l / 25.5);
                var frame = (byte[])pad.Report.Clone();
                frame[42] = frame[43] = frame[48] = 0;
                if (!raw.LeftOut(frame)) zeroStatus++;
                raw.Fill(frame);
                frames++;
                if (!frame.AsSpan().SequenceEqual(pad.Report)) differ++;
            }
        }
        Check($"{id}, raw: at every count of both triggers, up and down, as a state's report", differ == 0 && zeroStatus == 0,
            $"{differ} of {frames} differ, {zeroStatus} not taken as left out");
    }
}
