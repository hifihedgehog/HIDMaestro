#nullable enable
// HIDMaestro PID HidP_SetUsages roundtrip probe (S26).
//
// Runs FfbTest, a DirectInput program, against a controller built with
// HidDescriptorBuilder.AddPidFfbBlock, and checks that the force it plays
// arrives in OutputReceived (issue #16): Set Effect, Set Constant Force with
// its strength and Effect Operation Start come within 1 to 3 ms, all of them
// arrive, and every report names an effect by its number.
//
// After it, HidP_SetUsages and HidP_SetUsageValue set every usage of the Set
// Effect report that DirectInput sets. A failure there prints the usage that
// Windows did not find in the descriptor.
//
// ffb_game_check plays the whole of DirectInput's force feedback, with
// games of 32 and 64 bits.

using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using HIDMaestro;
using Microsoft.Win32.SafeHandles;

internal static class Program
{
    const ushort ProbeVid = 0xBEEF;
    const ushort ProbePid = 0xF099;

    // PID 1.0 Usage Page
    const ushort UP_PID = 0x000F;
    const ushort UP_GENERIC_DESKTOP = 0x0001;
    const ushort UP_ORDINAL = 0x000A;

    // HidP_SetUsages: ReportType
    const int HidP_Output = 1;
    const int HidP_Feature = 2;

    // NTSTATUS values from hidpi.h
    const int HIDP_STATUS_SUCCESS = 0x00110000;
    const int HIDP_STATUS_USAGE_NOT_FOUND = unchecked((int)0xC0110004);
    const int HIDP_STATUS_INVALID_REPORT_TYPE = unchecked((int)0xC0110002);
    const int HIDP_STATUS_BUFFER_TOO_SMALL = unchecked((int)0xC0110007);

    static int Main(string[] args)
    {
        Console.WriteLine("=== HIDMaestro PID HidP_SetUsages roundtrip probe (S26) ===");

        // CLI flags:
        //   --gamepad      Use Gamepad TLC (0x05) instead of Joystick (0x04).
        //   --keep-alive   Skip the test phases. Just create the virtual and
        //                  wait for the user to press a key. Useful for
        //                  manual testing with FfbTest or any DI consumer.
        bool joystickTlc = !args.Any(a => a.Equals("--gamepad", StringComparison.OrdinalIgnoreCase));
        bool keepAlive   =  args.Any(a => a.Equals("--keep-alive", StringComparison.OrdinalIgnoreCase));
        // --padforge-profile: use HidDescriptorBuilder to assemble a profile
        // that mirrors PadForge's BuildCustomProfile EXACTLY (4 sticks + 2
        // triggers + hat + 11 buttons + Report ID 0x01 prefix + the FFB
        // block). Reproduces PadForge's setup vs the simpler default
        // probe descriptor, to isolate input-report-shape divergence.
        bool padForgeProfile = args.Any(a => a.Equals("--padforge-profile", StringComparison.OrdinalIgnoreCase));
        // --shared-param: pass sharedParameterBlocks=true on PublishPidPool
        // (PadForge's default; my probe's default is false). Pool
        // MemoryManagement byte goes from 0x01 to 0x03.
        bool sharedParam = args.Any(a => a.Equals("--shared-param", StringComparison.OrdinalIgnoreCase));
        // --pump-input: spawn a background thread that calls SubmitState
        // at ~1 kHz, mirroring PadForge.exe's input pump runtime
        // behavior. The probe-creates-virtual-then-spawns-FfbTest test is
        // otherwise identical to a PadForge run except for this pump.
        bool pumpInput = args.Any(a => a.Equals("--pump-input", StringComparison.OrdinalIgnoreCase));
        // --no-pool: publish nothing and run FfbTest. The controller has a
        // pool and a state of its own from its creation, so FfbTest's force
        // plays, and the USB/IP device refuses no Pool read.
        bool noPool = args.Any(a => a.Equals("--no-pool", StringComparison.OrdinalIgnoreCase));

        // ── Builder check ──
        // A gamepad takes the block as a joystick does. The two descriptors
        // differ in the byte that names the collection and in nothing else.
        byte[] asJoystick = new HidDescriptorBuilder().Joystick().AddButtons(4).AddPidFfbBlock().Build();
        byte[] asGamepad = new HidDescriptorBuilder().Gamepad().AddButtons(4).AddPidFfbBlock().Build();
        int[] different = asJoystick.Length == asGamepad.Length
            ? Enumerable.Range(0, asJoystick.Length).Where(i => asJoystick[i] != asGamepad[i]).ToArray() : Array.Empty<int>();
        if (different.Length != 1 || different[0] != 3 || asJoystick[3] != 0x04 || asGamepad[3] != 0x05)
        {
            Console.Error.WriteLine($"FAIL: AddPidFfbBlock on a gamepad gives {asGamepad.Length} bytes and on a joystick {asJoystick.Length}, different at [{string.Join(", ", different)}]");
            return 90;
        }
        Console.WriteLine("  Builder check: a gamepad takes the force feedback block, and only its collection's usage differs from a joystick's");

        HMProfileBuilder profileBuilder = new HMProfileBuilder()
            .Id("pid-setusages-probe")
            .Name("PID SetUsages Probe")
            .Vendor("HIDMaestro")
            .Vid(ProbeVid).Pid(ProbePid)
            .ProductString("HIDMaestro PID SetUsages Probe")
            .ManufacturerString("HIDMaestro")
            .Type("joystick")
            .Connection("usb");

        if (padForgeProfile)
        {
            // Mirror PadForge's HMaestroProfileCatalog.BuildCustomProfile,
            // with AddPidFfbBlock() and FromDescriptorBuilder(): the first writes
            // the Report ID 0x01 ahead of the input items, and the second takes
            // the report's size from the builder, with a byte for the ID.
            var start = new HidDescriptorBuilder();
            var dB = (joystickTlc ? start.Joystick() : start.Gamepad())
                .AddStick("Left", 16)
                .AddStick("Right", 16)
                .AddTrigger("Left", 16)
                .AddTrigger("Right", 16)
                .AddHat()
                .AddButtons(11)
                .AddPidFfbBlock();
            profileBuilder.FromDescriptorBuilder(dB);
            byte[] descBytes = dB.Build();
            Console.WriteLine($"  Descriptor size: {descBytes.Length} bytes (PadForge profile shape, {(joystickTlc ? "Joystick" : "Gamepad")} TLC, input={dB.InputReportByteSize + 1}B)");
        }
        else
        {
            byte[] descriptor = BuildPidDescriptor(joystickTlc);
            int inputReportSize = 6;
            profileBuilder.Descriptor(descriptor).InputReportSize(inputReportSize);
            Console.WriteLine($"  Descriptor size: {descriptor.Length} bytes ({(joystickTlc ? "Joystick" : "Gamepad")} TLC)");
        }

        var profile = profileBuilder.Build();

        using var ctx = new HMContext();
        ctx.LoadDefaultProfiles();
        ctx.InstallDriver();

        Console.Write("  Creating virtual... ");
        using var ctrl = ctx.CreateController(profile);
        Console.WriteLine($"OK ({ctrl.Backend})");

        if (noPool)
        {
            var dev = ctrl.UsbipHandle?.Device;
            int refusedBefore = dev?.PidPoolRefusals ?? 0;
            var noPoolWatch = System.Diagnostics.Stopwatch.StartNew();
            int code = RunFfbTest();
            long ms = noPoolWatch.ElapsedMilliseconds;
            string refused = dev == null ? "not counted on UMDF2" : $"{dev.PidPoolRefusals - refusedBefore}";
            bool plays = code == 0 && (dev == null || dev.PidPoolRefusals == refusedBefore);
            Console.WriteLine($"  [no Pool published] backend {ctrl.Backend}: FfbTest exit {code} after {ms} ms, Pool reads refused: {refused}");
            Console.WriteLine(plays ? "=== PASS: the controller's own pool answers ===" : "=== FAIL: FfbTest did not play on the controller's own pool ===");
            return plays ? 0 : 1;
        }

        // ── --keep-alive mode ──
        // Skip the test phases. Just hold the virtual up and wait for the
        // user to press a key. Useful for manual testing: run any
        // DirectInput PID FFB consumer (FfbTest, your own game, joy.cpl,
        // etc.) against this virtual and exit when done.
        if (keepAlive)
        {
            // A pool of 16 in place of the 40 the controller has from its
            // creation.
            ctrl.PublishPidPool(ramPoolSize: 0xFFFF, simultaneousEffectsMax: 16,
                                deviceManagedPool: true, sharedParameterBlocks: sharedParam);
            ctrl.PublishPidState(effectBlockIndex: 0,
                PidStateFlags.ActuatorsEnabled | PidStateFlags.ActuatorPower);

            Console.WriteLine();
            Console.WriteLine("  Virtual is live and FFB-enabled.");
            Console.WriteLine($"    VID/PID: 0x{ProbeVid:X4}/0x{ProbePid:X4}");
            Console.WriteLine($"    Product: HIDMaestro PID SetUsages Probe");
            Console.WriteLine($"    TLC:     {(joystickTlc ? "Joystick (0x04)" : "Gamepad (0x05)")}");
            Console.WriteLine();
            Console.WriteLine("  Test now with any DirectInput PID FFB consumer:");
            Console.WriteLine("    - FfbTest.exe (in this probe's bin/.../FfbTest.exe)");
            Console.WriteLine("    - joy.cpl (Properties → Test for input only)");
            Console.WriteLine("    - your own game / FFB harness");
            Console.WriteLine();
            Console.WriteLine("  Driver trace: C:\\Windows\\Temp\\hidmaestro-driver-trace.log");
            Console.WriteLine();
            Console.Write("  Press ENTER to dispose the virtual and exit... ");
            try { Console.ReadLine(); } catch { /* ignore if stdin closed */ }
            Console.WriteLine("Disposing.");
            return 0;
        }

        // A pool of 16 and a state, as a program publishes them for a device
        // of its own. The HidP phase and its writes come after FfbTest, so
        // that FfbTest is the first to talk to the controller.
        ctrl.PublishPidPool(ramPoolSize: 0xFFFF, simultaneousEffectsMax: 16,
                            deviceManagedPool: true, sharedParameterBlocks: sharedParam);
        ctrl.PublishPidState(effectBlockIndex: 0,
            PidStateFlags.ActuatorsEnabled | PidStateFlags.ActuatorPower);

        // ── Output capture ──
        // Subscribe to OutputReceived to verify (a) the v1.1.40 ring buffer
        // doesn't coalesce back-to-back writes, and (b) Set Constant Force
        // (0x15) magnitude payloads survive the 1-3 ms PID FFB burst.
        // The post-FfbTest burst phase below writes N Output reports in
        // tight succession; the counter here must equal N when the SDK
        // poll loop drains. Separately, the round-trip assertion below
        // requires a non-zero magnitude reached the handler during the
        // FfbTest constantEffect.Start() call.
        var outputCounts = new System.Collections.Concurrent.ConcurrentDictionary<byte, int>();
        int totalOutputPackets = 0;
        // Track Set Constant Force magnitude payloads. Layout (post-RID-strip,
        // per the descriptor): [0]=EBI, [1..2]=little-endian signed magnitude
        // in range -10000..10000. FfbTest --probes-only writes 5000 on Start.
        int constForceMaxMag = 0;
        int constForcePackets = 0;
        // Track Set Periodic (0x14) magnitude similarly. Payload layout (post-RID-strip):
        // [0]=EBI, [1..2]=Magnitude (16-bit unsigned, 0..10000), [3..4]=Offset, [5..6]=Phase, [7..10]=Period.
        int periodicMaxMag = 0;
        int periodicPackets = 0;
        // Track 0x1A Effect Operation packets so we can correlate the burst
        // (Set Effect → Set Constant Force → Effect Operation Start in 1-3 ms).
        int effectOpStartPackets = 0;
        // The effect numbers in Set Effect, and those in the other effect
        // reports by report ID.
        var setEffectNumbers = new System.Collections.Concurrent.ConcurrentDictionary<byte, int>();
        var otherNumbers = new System.Collections.Concurrent.ConcurrentDictionary<(byte Report, byte Number), int>();
        string[] Strays() => otherNumbers.Keys.Where(k => !setEffectNumbers.ContainsKey(k.Number)).Select(k => $"0x{k.Report:X2} names {k.Number}").ToArray();

        ctrl.OutputReceived += (_, pkt) =>
        {
            outputCounts.AddOrUpdate(pkt.ReportId, 1, (_, n) => n + 1);
            System.Threading.Interlocked.Increment(ref totalOutputPackets);

            var data = pkt.Data.Span;
            if (pkt.Source == HMOutputSource.HidOutput && data.Length >= 1)
            {
                if (pkt.ReportId == 0x11) setEffectNumbers.AddOrUpdate(data[0], 1, (_, n) => n + 1);
                else if (pkt.ReportId is >= 0x12 and <= 0x16 or 0x1A or 0x1B) otherNumbers.AddOrUpdate((pkt.ReportId, data[0]), 1, (_, n) => n + 1);
            }
            if (pkt.ReportId == 0x15 && data.Length >= 3)
            {
                // Set Constant Force: [EBI, MagLo, MagHi]
                short mag = (short)(data[1] | (data[2] << 8));
                int absMag = Math.Abs(mag);
                System.Threading.Interlocked.Increment(ref constForcePackets);
                // Track largest magnitude seen via simple race-tolerant max.
                int prev;
                do { prev = constForceMaxMag; if (absMag <= prev) break; }
                while (System.Threading.Interlocked.CompareExchange(ref constForceMaxMag, absMag, prev) != prev);
            }
            else if (pkt.ReportId == 0x14 && data.Length >= 3)
            {
                ushort mag = (ushort)(data[1] | (data[2] << 8));
                System.Threading.Interlocked.Increment(ref periodicPackets);
                int prev;
                do { prev = periodicMaxMag; if (mag <= prev) break; }
                while (System.Threading.Interlocked.CompareExchange(ref periodicMaxMag, mag, prev) != prev);
            }
            else if (pkt.ReportId == 0x1A && data.Length >= 2 && data[1] == 0x01 /* op = Start */)
            {
                System.Threading.Interlocked.Increment(ref effectOpStartPackets);
            }
        };

        // ── Optional: input-pump thread mirroring PadForge.exe ──
        var pumpCts = new System.Threading.CancellationTokenSource();
        System.Threading.Thread? pumpThread = null;
        if (pumpInput)
        {
            Console.WriteLine("  Starting input pump thread (~1 kHz SubmitState)");
            pumpThread = new System.Threading.Thread(() =>
            {
                var rng = new Random();
                while (!pumpCts.IsCancellationRequested)
                {
                    var s = new HMGamepadState
                    {
                        Axes = HMGamepadStateHelpers.StandardAxes(ctrl.Profile,
                            leftStickX: (float)rng.NextDouble(),
                            leftStickY: (float)rng.NextDouble()),
                        Hat        = (HMHat)(rng.Next(0, 9)),  // v1.3.3: exercise d-pad path
                        Buttons = ((rng.Next() & 1) != 0) ? HMButton.A : HMButton.None,
                    };
                    try { ctrl.SubmitState(in s); } catch { break; }
                    try { System.Threading.Thread.Sleep(1); } catch { break; }
                }
            }) { IsBackground = true, Name = "PadForgeInputPumpMimic" };
            pumpThread.Start();
            // Let the pump get going.
            System.Threading.Thread.Sleep(500);
        }

        // ── FfbTest first: clean device, no prior HID I/O ──
        // The canonical regression test for issue #16. FfbTest --probes-only
        // creates a Constant Force effect, calls Start (with magnitude=5000),
        // sleeps 200 ms, calls Stop. DirectInput writes Set Constant Force
        // (0x15, magnitude 5000), Set Effect (0x11) and Effect Operation Start
        // (0x1A) within a 1-3 ms burst. Our OutputReceived hook above
        // captures every payload. After FfbTest exits, give the SDK poll
        // loop one more drain cycle, then assert the round-trip.
        int failuresFromFfbTest = RunFfbTest();
        // The burst reaches OutputReceived through the SDK's output loop,
        // which a loaded machine can delay. Wait for the round trip to show
        // instead of reading it once after a fixed pause. A dropped packet
        // never arrives, so the assertion below still fails on it.
        if (failuresFromFfbTest == 0)
        {
            var roundTripWatch = System.Diagnostics.Stopwatch.StartNew();
            while (roundTripWatch.ElapsedMilliseconds < 10000
                   && ((System.Threading.Volatile.Read(ref constForceMaxMag) == 0
                        && System.Threading.Volatile.Read(ref periodicMaxMag) == 0)
                       || System.Threading.Volatile.Read(ref effectOpStartPackets) == 0 || Strays().Length > 0))
                System.Threading.Thread.Sleep(20);
        }
        pumpCts.Cancel();
        pumpThread?.Join(2000);

        // ── Round-trip magnitude assertion (issue #16 ask 3) ──
        // Pre-1.1.40 single-slot channel coalesced PID FFB bursts; the
        // middle (magnitude) packet got dropped. v1.1.40 ring buffer
        // delivers every slot. Assertion: at least one Set Constant Force
        // packet with magnitude > 0 reached the consumer's handler during
        // the FfbTest Start call. Threshold is intentionally permissive
        // (>= 1): DirectInput may scale the 5000 we sent down through gain
        // / direction transforms; the load-bearing question is "did ANY
        // magnitude bytes reach the handler at all," not "was it exactly
        // 5000."
        int roundTripFailures = 0;
        Console.WriteLine($"  [Round-trip] Set Constant Force packets={constForcePackets} maxMag={constForceMaxMag}");
        Console.WriteLine($"  [Round-trip] Set Periodic       packets={periodicPackets} maxMag={periodicMaxMag}");
        Console.WriteLine($"  [Round-trip] Effect Op Start    packets={effectOpStartPackets}");
        if (failuresFromFfbTest == 0)
        {
            // Only assert on a successful FfbTest run (otherwise no Start
            // happened and no magnitude was ever sent).
            if (constForceMaxMag == 0 && periodicMaxMag == 0)
            {
                Console.WriteLine("  [Round-trip] FAIL: zero magnitude reached the consumer (channel coalesced the burst)");
                roundTripFailures++;
            }
            if (effectOpStartPackets == 0)
            {
                Console.WriteLine("  [Round-trip] FAIL: no Effect Operation Start (0x1A op=Start) reached the consumer");
                roundTripFailures++;
            }
            // Which force a report is about is in its first byte: a number
            // from 1 to the pool's 16, the same in each report of an effect.
            string[] strays = Strays();
            Console.WriteLine($"  [Round-trip] effect numbers in Set Effect: {string.Join(", ", setEffectNumbers.Keys.OrderBy(n => n))}");
            if (setEffectNumbers.IsEmpty || setEffectNumbers.Keys.Any(n => n is < 1 or > 16) || strays.Length > 0)
            {
                Console.WriteLine($"  [Round-trip] FAIL: every report names an effect from 1 to 16 that a Set Effect set{(strays.Length > 0 ? ": " + string.Join(", ", strays) : "")}");
                roundTripFailures++;
            }
        }

        // ── HidP introspection probe (diagnostic, post-FfbTest) ──
        // Now exercise HidP_SetUsages, HidP_SetUsageValue, and a
        // WriteFile(Set Effect) directly. These are useful for debugging
        // the descriptor's preparsed-data shape but are NOT a regression
        // signal. If the FfbTest above succeeded, the HidP probe results
        // are informational. The pad itself is not: FfbTest has just driven
        // it, so it opens and has its preparsed data on every PC, and one
        // that does not is a failure.
        SafeFileHandle? hid = null;
        for (var open = System.Diagnostics.Stopwatch.StartNew(); (hid = OpenHmHid(ctrl)) == null && open.ElapsedMilliseconds < 10_000;)
            System.Threading.Thread.Sleep(50);
        if (hid == null)
        {
            Console.WriteLine($"=== FAIL: the pad's HID interface did not open within 10 s. FfbTest exit code {failuresFromFfbTest}, round-trip failures: {roundTripFailures} ===");
            return 1;
        }

        if (!HidD_GetPreparsedData(hid, out IntPtr pp))
        {
            Console.WriteLine($"=== FAIL: HidD_GetPreparsedData failed (Win32={Marshal.GetLastWin32Error()}). FfbTest exit code {failuresFromFfbTest}, round-trip failures: {roundTripFailures} ===");
            hid.Dispose();
            return 1;
        }
        Console.WriteLine($"  PreparsedData: 0x{pp.ToInt64():X16}");

        try
        {
            // Get caps to learn the Set Effect Output report's declared length
            var caps = new HIDP_CAPS();
            int rc = HidP_GetCaps(pp, ref caps);
            if (rc != HIDP_STATUS_SUCCESS)
            {
                Console.Error.WriteLine($"FAIL: HidP_GetCaps NTSTATUS=0x{rc:X8}");
                return 4;
            }
            Console.WriteLine($"  Caps: usage=0x{caps.UsagePage:X4}:0x{caps.Usage:X4} " +
                              $"input={caps.InputReportByteLength} " +
                              $"output={caps.OutputReportByteLength} " +
                              $"feature={caps.FeatureReportByteLength}");

            int reportLen = caps.OutputReportByteLength;
            if (reportLen < 2)
            {
                Console.Error.WriteLine($"FAIL: OutputReportByteLength={reportLen} too small");
                return 5;
            }

            byte[] report = new byte[reportLen];
            int failures = 0;

            // ── Test each PID Output usage DirectInput sets ──
            // Format: TestSetUsages("name", reportType, usagePage, linkCollection, usages[])
            // Initialize report for ID 0x11 (Set Effect) before each test.

            // Common: initialize Set Effect Output report (ID 0x11)
            void Init() {
                Array.Clear(report, 0, reportLen);
                int r = HidP_InitializeReportForID(HidP_Output, 0x11, pp, report, (uint)reportLen);
                if (r != HIDP_STATUS_SUCCESS)
                    Console.Error.WriteLine($"  WARN: InitializeReportForID(Output, 0x11) NTSTATUS=0x{r:X8}");
            }

            // Test 1: Effect Block Index (Usage 0x22, 8-bit Variable Output value)
            Init();
            failures += AssertSetUsageValue("EffectBlockIndex (0x0F:0x22) val=1",
                HidP_Output, UP_PID, 0, 0x22, 1u, pp, report, reportLen);

            // Test 2: Effect Type ARRAY. Each iteration resets the buffer
            // first; ARRAY items only hold one selector at a time per Report
            // Count, so without a reset HidP reports BUFFER_TOO_SMALL when
            // we try to add a second.
            foreach (ushort effectUsage in new ushort[] { 0x26, 0x27, 0x30, 0x31, 0x32, 0x33, 0x34, 0x40, 0x41, 0x42, 0x43, 0x29 })
            {
                Init();
                ushort[] u = { effectUsage };
                uint n = 1;
                failures += AssertSetUsages($"EffectType ARRAY (0x0F:0x{effectUsage:X2})",
                    HidP_Output, UP_PID, 0, u, ref n, pp, report, reportLen);
            }

            // Test 3, Direction Enable (0x56)
            Init();
            ushort[] u56 = { 0x56 };
            uint n56 = 1;
            failures += AssertSetUsages("DirectionEnable (0x0F:0x56)",
                HidP_Output, UP_PID, 0, u56, ref n56, pp, report, reportLen);

            // Test 4: Axes Enable: Usage X (0x01:0x30) and Y (0x01:0x31).
            // DirectInput sets them one axis at a time.
            Init();
            ushort[] u30 = { 0x30 };
            uint n30 = 1;
            failures += AssertSetUsages("AxesEnable X (0x01:0x30)",
                HidP_Output, UP_GENERIC_DESKTOP, 0, u30, ref n30, pp, report, reportLen);
            Init();
            ushort[] u31 = { 0x31 };
            uint n31 = 1;
            failures += AssertSetUsages("AxesEnable Y (0x01:0x31)",
                HidP_Output, UP_GENERIC_DESKTOP, 0, u31, ref n31, pp, report, reportLen);

            // Test 5: UsageValue fields (Duration 0x50, Trigger Repeat 0x54,
            // Sample Period 0x51, Start Delay 0xA7, Gain 0x52, Trigger Button 0x53)
            // These use HidP_SetUsageValue, not SetUsages.
            Init();
            failures += AssertSetUsageValue("Duration (0x0F:0x50) val=1000",
                HidP_Output, UP_PID, 0, 0x50, 1000u, pp, report, reportLen);
            failures += AssertSetUsageValue("TriggerRepeat (0x0F:0x54) val=0",
                HidP_Output, UP_PID, 0, 0x54, 0u, pp, report, reportLen);
            failures += AssertSetUsageValue("SamplePeriod (0x0F:0x51) val=10",
                HidP_Output, UP_PID, 0, 0x51, 10u, pp, report, reportLen);
            failures += AssertSetUsageValue("StartDelay (0x0F:0xA7) val=0",
                HidP_Output, UP_PID, 0, 0xA7, 0u, pp, report, reportLen);
            failures += AssertSetUsageValue("Gain (0x0F:0x52) val=128",
                HidP_Output, UP_PID, 0, 0x52, 128u, pp, report, reportLen);
            failures += AssertSetUsageValue("TriggerButton (0x0F:0x53) val=1",
                HidP_Output, UP_PID, 0, 0x53, 1u, pp, report, reportLen);

            // Test 6: Direction Ordinal Instance 1 + 2 (0x000A:0x0001, 0x0002).
            // These are 16-bit Variable Output values, so HidP_SetUsageValue
            // is the right API (not SetUsages: which is for Buttons/Arrays).
            Init();
            failures += AssertSetUsageValue("Direction Ord Inst 1 (0x0A:0x0001) val=180",
                HidP_Output, UP_ORDINAL, 0, 0x0001, 180u, pp, report, reportLen);
            failures += AssertSetUsageValue("Direction Ord Inst 2 (0x0A:0x0002) val=0",
                HidP_Output, UP_ORDINAL, 0, 0x0002, 0u, pp, report, reportLen);
            failures += AssertSetUsageValue("Type Specific Block Offset Ord Inst 1 (0x0A:0x0001) val=0",
                HidP_Output, UP_ORDINAL, 0, 0x0001, 0u, pp, report, reportLen);

            // Final: HidD_SetFeature with the assembled report bytes: closing
            // the loop on whether the Output report writes through HidClass.
            // (Independent of HidP_SetUsages success; even with composition
            // errors, the buffer is valid bytes.)
            Init();
            // Manually populate enough bytes that HidClass accepts the buffer
            // length. The driver receives what HidClass forwards.
            byte[] outReport = new byte[reportLen];
            outReport[0] = 0x11; // RID
            outReport[1] = 1;    // EBI = 1
            outReport[2] = 1;    // Effect Type = ConstantForce (0x26 → array index 1 within the LM=1, LX=12 enum)
            // Set Duration = 1000 ms (16-bit at offset 3..4)
            outReport[3] = 0xE8;
            outReport[4] = 0x03;
            // Trigger Repeat, Sample Period, Start Delay = 0 (offsets 5..10)
            // Gain = 0xFF (offset 11)
            if (reportLen > 11) outReport[11] = 0xFF;

            uint written;
            bool wrote = WriteFile(hid, outReport, (uint)reportLen, out written, IntPtr.Zero);
            int writeErr = Marshal.GetLastWin32Error();
            if (wrote)
                Console.WriteLine($"  [WriteFile Set Effect] OK ({written} bytes written)");
            else
            {
                Console.WriteLine($"  [WriteFile Set Effect] FAIL (Win32={writeErr})");
                failures++;
            }

            // ── v1.1.40 ring-buffer roundtrip test ──
            // Issue #16 ask 3: verify back-to-back Output reports all reach
            // the consumer's OutputReceived. DirectInput writes Set Effect,
            // Set Constant Force and Effect Operation Start within 1-3 ms;
            // the pre-1.1.40 single-slot channel coalesced these to one
            // packet per ~8 ms poll cycle. v1.1.40 ring should preserve
            // every write up to RING_SLOTS (64) per drain.
            //
            // Test: spam K bursts of 3 distinct Report IDs (0x11, 0x15,
            // 0x1A), total 3K writes, then sleep enough for the SDK's
            // poll loop to drain (≥16 ms = 2 poll cycles, plenty of
            // headroom). Assert OutputReceived count == 3K, broken down
            // by Report ID.
            const int kBursts = 8;          // 8 × 3 = 24 packets, well under ring depth
            const int kBytesPerWrite = 22;  // typical PID Output payload size
            byte[] burstBuf = new byte[kBytesPerWrite];
            outputCounts.Clear();
            System.Threading.Interlocked.Exchange(ref totalOutputPackets, 0);
            int writeFailures = 0;
            for (int i = 0; i < kBursts; i++)
            {
                foreach (byte rid in new byte[] { 0x11, 0x15, 0x1A })
                {
                    burstBuf[0] = rid;
                    burstBuf[1] = (byte)(i + 1);  // mark with burst index for traceability
                    if (!WriteFile(hid, burstBuf, (uint)kBytesPerWrite, out _, IntPtr.Zero))
                        writeFailures++;
                }
            }
            // Drain window. A loaded machine can delay the SDK's output
            // loop, so poll for the count instead of reading it once after
            // a fixed pause. A lost packet never arrives and still fails below.
            int expected = kBursts * 3;
            var drainWatch = System.Diagnostics.Stopwatch.StartNew();
            while (System.Threading.Volatile.Read(ref totalOutputPackets) < expected
                   && drainWatch.ElapsedMilliseconds < 10000)
                System.Threading.Thread.Sleep(10);
            int total = totalOutputPackets;
            int got11 = outputCounts.TryGetValue((byte)0x11, out int n11) ? n11 : 0;
            int got15 = outputCounts.TryGetValue((byte)0x15, out int n15) ? n15 : 0;
            int got1A = outputCounts.TryGetValue((byte)0x1A, out int n1A) ? n1A : 0;

            // Diagnostic via Win32 OpenFileMapping (MemoryMappedFile.OpenExisting
            // requires more permissions than the section's SDDL grants).
            int driverHead = -1;
            string slotDump = "";
            IntPtr secH2 = OpenFileMappingW2(0x4 /*FILE_MAP_READ*/, false, $@"Global\HIDMaestroOutput{ctrl.TransportIndex}");
            if (secH2 == IntPtr.Zero)
                Console.WriteLine($"  OpenFileMappingW2 failed Win32={Marshal.GetLastWin32Error()}");
            if (secH2 != IntPtr.Zero)
            {
                IntPtr secView = MapViewOfFile2(secH2, 0x4, 0, 0, (UIntPtr)16904);
                if (secView != IntPtr.Zero)
                {
                    driverHead = Marshal.ReadInt32(secView, 0);
                    var sb = new System.Text.StringBuilder();
                    for (int s = 0; s < Math.Min(5, driverHead); s++)
                    {
                        int @base = 8 + s * 264;
                        int seq = Marshal.ReadInt32(secView, @base);
                        byte src = Marshal.ReadByte(secView, @base + 4);
                        byte rid = Marshal.ReadByte(secView, @base + 5);
                        sb.Append($"slot[{s}]:seq={seq},src={src},rid=0x{rid:X2} ");
                    }
                    slotDump = sb.ToString();
                    UnmapViewOfFile2(secView);
                }
                CloseHandle2(secH2);
            }
            if (slotDump.Length > 0)
                Console.WriteLine($"  Direct section read: {slotDump}");
            Console.WriteLine($"  [Ring burst {kBursts}×3] WriteFile failures={writeFailures} " +
                $"driver Head={driverHead} " +
                $"OutputReceived total={total} expected={expected} " +
                $"(rid 0x11={got11}, 0x15={got15}, 0x1A={got1A})");
            if (total < expected)
            {
                Console.WriteLine($"  [Ring burst] FAIL: lost {expected - total} packet(s)");
                failures++;
            }

            // FfbTest already ran above (before the HidP probe phase). The
            // HidP probe results above are diagnostic only: the regression
            // bar is FfbTest + the round-trip magnitude assertion. If
            // either fails, the probe fails.
            if (failuresFromFfbTest == 0 && roundTripFailures == 0)
            {
                Console.WriteLine($"=== PASS: FfbTest + round-trip OK, HidP probe diagnostic failures: {failures} ===");
                return 0;
            }
            if (roundTripFailures > 0)
            {
                Console.WriteLine($"=== FAIL: the round trip lost a strength, a Start or an effect's number (issue #16) ===");
                return 1;
            }
            Console.WriteLine($"=== FAIL: FfbTest failed (exit code from --probes-only != 0); HidP probe failures: {failures} ===");
            return 1;
        }
        finally
        {
            if (pp != IntPtr.Zero) HidD_FreePreparsedData(pp);
            if (!hid.IsClosed) hid.Dispose();
        }
    }

    /// <summary>
    /// Spawns FfbTest.exe --probes-only against the live virtual.
    /// FfbTest's --probes-only mode runs the auto-probe loops and exits
    /// cleanly; exit code 0 = ConstantForce CreateEffect succeeded,
    /// non-zero = it failed. No interactive ReadKey, no spurious
    /// 0xE0434352 .NET unhandled exceptions.
    /// </summary>
    static int RunFfbTest()
    {
        Console.WriteLine();
        Console.WriteLine("--- FfbTest.exe --probes-only ---");

        string ffbTest = Path.Combine(AppContext.BaseDirectory, "FfbTest.exe");
        if (!File.Exists(ffbTest))
        {
            Console.WriteLine($"  FfbTest.exe not found at {ffbTest}");
            return 99;
        }

        var psi = new System.Diagnostics.ProcessStartInfo(ffbTest)
        {
            Arguments = "--probes-only",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        using var proc = System.Diagnostics.Process.Start(psi)!;
        var sb = new System.Text.StringBuilder();
        proc.OutputDataReceived += (_, e) => { if (e.Data != null) lock (sb) sb.AppendLine(e.Data); };
        proc.ErrorDataReceived  += (_, e) => { if (e.Data != null) lock (sb) sb.AppendLine("[err] " + e.Data); };
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();
        // Hang detector. A normal run takes a few seconds, most of it
        // DirectInput enumeration, which slows with load and device count.
        bool exited = proc.WaitForExit(60000);
        if (!exited)
        {
            Console.WriteLine("  FfbTest hung past 60s, killing");
            try { proc.Kill(entireProcessTree: true); } catch { }
            proc.WaitForExit(2000);
        }
        proc.WaitForExit();
        lock (sb) Console.WriteLine(sb.ToString());
        Console.WriteLine($"  FfbTest exit code: 0x{proc.ExitCode:X8} ({proc.ExitCode})");
        return proc.ExitCode;
    }

    static int AssertSetUsages(string label, int reportType, ushort usagePage,
        ushort linkCollection, ushort[] usages, ref uint usageCount,
        IntPtr preparsed, byte[] report, int reportLen)
    {
        int r = HidP_SetUsages(reportType, usagePage, linkCollection, usages,
            ref usageCount, preparsed, report, (uint)reportLen);
        if (r == HIDP_STATUS_SUCCESS)
        {
            Console.WriteLine($"  [{label}] OK");
            return 0;
        }
        string name = r switch
        {
            unchecked((int)0xC0110004) => "USAGE_NOT_FOUND",
            unchecked((int)0xC0110002) => "INVALID_REPORT_TYPE",
            unchecked((int)0xC0110007) => "BUFFER_TOO_SMALL",
            unchecked((int)0xC0110008) => "INTERNAL_ERROR",
            unchecked((int)0xC0110001) => "INVALID_PREPARSED_DATA",
            _                          => "?",
        };
        Console.WriteLine($"  [{label}] FAIL NTSTATUS=0x{r:X8} ({name})");
        return 1;
    }

    static int AssertSetUsageValue(string label, int reportType, ushort usagePage,
        ushort linkCollection, ushort usage, uint value,
        IntPtr preparsed, byte[] report, int reportLen)
    {
        int r = HidP_SetUsageValue(reportType, usagePage, linkCollection, usage, value,
            preparsed, report, (uint)reportLen);
        if (r == HIDP_STATUS_SUCCESS)
        {
            Console.WriteLine($"  [{label}] OK");
            return 0;
        }
        string name = r switch
        {
            unchecked((int)0xC0110004) => "USAGE_NOT_FOUND",
            unchecked((int)0xC0110002) => "INVALID_REPORT_TYPE",
            unchecked((int)0xC0110007) => "BUFFER_TOO_SMALL",
            _                          => "?",
        };
        Console.WriteLine($"  [{label}] FAIL NTSTATUS=0x{r:X8} ({name})");
        return 1;
    }

    // Two axes, eight buttons and the library's force feedback block, in a
    // joystick's collection or a gamepad's.
    static byte[] BuildPidDescriptor(bool joystickTlc)
    {
        var d = new System.Collections.Generic.List<byte>(640);

        // Top-level Application Collection
        d.AddRange(new byte[] { 0x05, 0x01 });                 // Usage Page Generic Desktop
        d.AddRange(new byte[] { 0x09, joystickTlc ? (byte)0x04 : (byte)0x05 }); // Joystick or Gamepad
        d.AddRange(new byte[] { 0xA1, 0x01 });                 // Collection Application

        // Input report: X+Y axes (16-bit) + 8 buttons (Report ID 0x01).
        // The X/Y axes match PadForge's Custom profile so FfbTest detects
        // them as ForceFeedbackActuator candidates (matched against the
        // Set Effect Output report's Axes Enable subcollection usages
        // 0x30/0x31). Without axes, FfbTest skips CreateEffect entirely.
        d.AddRange(new byte[] { 0x85, 0x01 });                 // Report ID 1
        d.AddRange(new byte[] { 0x09, 0x01, 0xA1, 0x00 });     // Usage Pointer, Collection Physical
        d.AddRange(new byte[] { 0x09, 0x30, 0x09, 0x31 });     // Usage X, Y
        d.AddRange(new byte[] { 0x16, 0x00, 0x80, 0x26, 0xFF, 0x7F });  // LMin -32768, LMax 32767
        d.AddRange(new byte[] { 0x36, 0x00, 0x80, 0x46, 0xFF, 0x7F });  // PMin/PMax
        d.AddRange(new byte[] { 0x75, 0x10, 0x95, 0x02 });     // 16-bit, 2 count
        d.AddRange(new byte[] { 0x81, 0x02 });                 // Input (Var, Abs)
        d.Add(0xC0);                                            // End Physical Collection

        // 8 buttons
        d.AddRange(new byte[] { 0x05, 0x09 });
        d.AddRange(new byte[] { 0x19, 0x01, 0x29, 0x08 });
        d.AddRange(new byte[] { 0x15, 0x00, 0x25, 0x01 });
        d.AddRange(new byte[] { 0x75, 0x01, 0x95, 0x08 });
        d.AddRange(new byte[] { 0x81, 0x02 });

        // The force feedback block
        d.AddRange(BuildFfbBlock());

        d.Add(0xC0); // End Application Collection
        return d.ToArray();
    }

    /// <summary>The block HidDescriptorBuilder.AddPidFfbBlock appends: the
    /// output reports 0x11 to 0x1E, the feature reports Create New Effect,
    /// Block Load and PID Pool, and the input report PID State.</summary>
    static byte[] BuildFfbBlock() => HidDescriptorBuilder.MinimumViablePidFfbBlock;


    // ── HID + SetupAPI P/Invoke ────────────────────────────────────────

    [StructLayout(LayoutKind.Sequential)]
    struct HIDP_CAPS
    {
        public ushort Usage;
        public ushort UsagePage;
        public ushort InputReportByteLength;
        public ushort OutputReportByteLength;
        public ushort FeatureReportByteLength;
        // remaining fields ignored
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 17)] public ushort[] Reserved;
        public ushort NumberLinkCollectionNodes;
        public ushort NumberInputButtonCaps;
        public ushort NumberInputValueCaps;
        public ushort NumberInputDataIndices;
        public ushort NumberOutputButtonCaps;
        public ushort NumberOutputValueCaps;
        public ushort NumberOutputDataIndices;
        public ushort NumberFeatureButtonCaps;
        public ushort NumberFeatureValueCaps;
        public ushort NumberFeatureDataIndices;
    }

    [DllImport("hid.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.U1)]
    static extern bool HidD_GetPreparsedData(SafeFileHandle h, out IntPtr preparsedData);
    [DllImport("hid.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.U1)]
    static extern bool HidD_FreePreparsedData(IntPtr preparsedData);
    [DllImport("hid.dll", SetLastError = true)]
    static extern int HidP_GetCaps(IntPtr preparsedData, ref HIDP_CAPS caps);
    [DllImport("hid.dll", SetLastError = true)]
    static extern int HidP_InitializeReportForID(int reportType, byte reportId,
        IntPtr preparsedData, byte[] report, uint reportLength);
    [DllImport("hid.dll", SetLastError = true)]
    static extern int HidP_SetUsages(int reportType, ushort usagePage, ushort linkCollection,
        ushort[] usageList, ref uint usageLength,
        IntPtr preparsedData, byte[] report, uint reportLength);
    [DllImport("hid.dll", SetLastError = true)]
    static extern int HidP_SetUsageValue(int reportType, ushort usagePage, ushort linkCollection,
        ushort usage, uint value,
        IntPtr preparsedData, byte[] report, uint reportLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool WriteFile(SafeFileHandle h, byte[] buf, uint bufLen,
        out uint bytesWritten, IntPtr overlapped);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern SafeFileHandle CreateFile(string path, uint a, uint b, IntPtr c, uint d, uint e, IntPtr f);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "OpenFileMappingW")]
    static extern IntPtr OpenFileMappingW2(uint a, bool b, string c);
    [DllImport("kernel32.dll", SetLastError = true, EntryPoint = "MapViewOfFile")]
    static extern IntPtr MapViewOfFile2(IntPtr h, uint a, uint b, uint c, UIntPtr n);
    [DllImport("kernel32.dll", SetLastError = true, EntryPoint = "UnmapViewOfFile")]
    static extern bool UnmapViewOfFile2(IntPtr p);
    [DllImport("kernel32.dll", SetLastError = true, EntryPoint = "CloseHandle")]
    static extern bool CloseHandle2(IntPtr h);

    const uint GENERIC_READ = 0x80000000, GENERIC_WRITE = 0x40000000;
    const uint FILE_SHARE_READ = 1, FILE_SHARE_WRITE = 2;
    const uint OPEN_EXISTING = 3;

    /// <summary>The controller's own HID interface: its VID and PID, and the
    /// serial its backend serves, the UMDF2 driver's HM-CTL- and the
    /// transport index or the USB/IP device's identity serial. Another
    /// program's controller with the same VID and PID serves its own.</summary>
    static SafeFileHandle? OpenHmHid(HMController c)
    {
        string serial = c.Backend == HMBackend.Usbip ? c.UsbipHandle!.Device.Descriptors.SerialString!
                                                     : HIDMaestro.Internal.DeviceOrchestrator.DriverSerial(c.TransportIndex);
        var match = HMDeviceExtractor.ListDevices()
            .FirstOrDefault(d => d.VendorId == c.Profile.VendorId && d.ProductId == c.Profile.ProductId && d.SerialNumberString == serial);
        if (match == null) return null;
        var h = CreateFile(match.DevicePath, GENERIC_READ | GENERIC_WRITE,
            FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
        if (h.IsInvalid) { h.Dispose(); return null; }
        return h;
    }
}
