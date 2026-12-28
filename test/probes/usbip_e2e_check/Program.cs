// USB/IP backend end-to-end check (issue #39).
//
// The only probe in the suite that drives the real kernel path:
// it creates a live dualsense-composite through the real kernel path
// (vhci -> UDE -> usbccgp -> usbaudio + hidusb) and proves the whole
// promise of the backend on real Windows plumbing:
//
//   1. The composite enumerates: the USB devnode exists and Windows
//      surfaces BOTH an audio render endpoint and a capture endpoint
//      named after the pad, which no UMDF2 profile can produce.
//   2. HID input flows: SubmitState -> interrupt IN -> ReadFile sees the
//      report; GET_REPORT(Input) on the control pipe agrees. The driver's
//      list of imports says it receives in the network stack's callbacks,
//      as the attach request asks (Program.Receive.cs).
//   3. HID output flows: HidD_SetOutputReport -> OutputReceived.
//   4. The Sony feature stub serves HidD_GetFeature(0x05) through the
//      real stack.
//   5. Audio out: WASAPI renders a tone to the endpoint and the SDK's
//      UsbAudio.Output delivers the PCM windows (speaker/haptic lanes), each
//      transfer at its arrival (FramesSubmitted) and again at its end
//      (FramesReceived).
//   6. Microphone: the SDK's feed is captured by WASAPI as live audio. A
//      silent capture is a skip only when, in one window with a tone on the
//      composite's speaker, a loopback of that speaker is silent while the
//      device receives the tone, or, with --sandbox (S73 in Windows
//      Sandbox, whose audio engine silences every stream), while the device
//      receives silence too.
//   7. Teardown detaches cleanly: the devnode and endpoints disappear.
//   8. A FramesReceived handler can dispose its controller with another,
//      through DisposeControllersInParallel and then HMContext.Dispose,
//      without waiting for the audio pump it runs on.
//   9. A sweep with a live controller evicts its persona and leaves the
//      process running, and so does a submit on that controller after it.
//
// Requires elevation. The transport is bundled, so no preinstall is
// needed: a machine without it exercises the self-deploy path.
// --offline needs neither (Program.Offline.cs).
// Exit 0 PASS / 1 FAIL.


using System;
using System.IO;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

using HIDMaestro;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

internal static partial class Program
{
    static int s_total, s_failures;

    static void Check(string name, bool cond, string detail = "")
    {
        s_total++;
        if (!cond) s_failures++;
        Console.WriteLine($"  [{(cond ? "PASS" : "FAIL")}] {name}{(detail.Length > 0 ? "  " + detail : "")}");
    }

    static int Main()
    {
        s_sandbox = Environment.GetCommandLineArgs().Contains("--sandbox");
        // --dump-wire: what a Valve persona actually puts on the interrupt
        // endpoint. Submits sticks only, never a button, so a Steam desktop
        // layout claiming the device cannot type or click while it runs.
        if (Environment.GetCommandLineArgs().Contains("--dump-wire"))
            return DumpWire();
        if (Environment.GetCommandLineArgs().Contains("--hid-caps"))
            return HidCaps();
        // --offline [case]: the sweep's release and a teardown against
        // controllers on this probe's own sections. No device, no elevation.
        var argv = Environment.GetCommandLineArgs();
        int offline = Array.IndexOf(argv, "--offline");
        if (offline >= 0)
            return Offline(offline + 1 < argv.Length ? argv[offline + 1] : null);
        // --plugout [cycles]: plug-outs under load and a dropped connection.
        int plugout = Array.IndexOf(argv, "--plugout");
        if (plugout >= 0)
            return PlugoutLive(plugout + 1 < argv.Length && int.TryParse(argv[plugout + 1], out int cycles) ? cycles : 20);
        // --restart: a composite restarted by Windows.
        if (Array.IndexOf(argv, "--restart") >= 0) return RestartLive();
        // --record [seconds]: a recording's length and times.
        int record = Array.IndexOf(argv, "--record");
        if (record >= 0)
            return RecordLive(record + 1 < argv.Length && int.TryParse(argv[record + 1], out int seconds) ? seconds : 10);

        Console.WriteLine("=== USB/IP backend end-to-end (issue #39) ===");

        // Another live SDK consumer shares the same named sections, so its
        // controllers write neutral frames over the ones this probe submits.
        // The symptom is not obviously environmental: GET_REPORT and the
        // interrupt endpoint return a centered stick (lsx=128) while every
        // other check passes, which reads exactly like an input regression.
        // Skip instead, and name the process, rather than reporting a
        // failure the code cannot cause.
        string? conflict = FindLiveSdkConsumer();
        if (conflict != null)
        {
            Console.WriteLine($"SKIP: {conflict} is running and shares the SDK's memory sections. " +
                              "Close it and re-run: its controllers overwrite the frames this probe submits.");
            return 2;
        }

        // The transport is bundled and self-deploying, so an absent
        // driver is not a skip: it is the first-run path this probe most
        // wants to exercise. CreateController below installs it.
        bool preInstalled = HMContext.IsUsbipBackendAvailable;
        Console.WriteLine(preInstalled
            ? "  [note] transport already installed: this run tests the steady-state path."
            : "  [note] transport not installed: this run tests the first-run self-deploy path.");

        using var ctx = new HMContext();
        ctx.LoadDefaultProfiles();
        var profile = ctx.GetProfile("dualsense-composite")!;

        var sw = Stopwatch.StartNew();
        HMController controller;
        try
        {
            controller = ctx.CreateController(profile);
        }
        catch (Exception ex) when (IsEnvironmental(ex))
        {
            // A machine whose PnP stack cannot currently accept a device
            // install (a pending operation from something else on the box)
            // says nothing about this code. Report it as a skip so the
            // battery does not turn an environment problem into a failure,
            // and say plainly why.
            Console.WriteLine($"SKIP: {ex.Message}");
            return 2;
        }
        sw.Stop();
        Check("CreateController(dualsense-composite) succeeded with no manual install step",
              true, $"{sw.ElapsedMilliseconds} ms{(preInstalled ? "" : " (including one-time transport deploy)")}");
        Check("transport is present after the create", HMContext.IsUsbipBackendAvailable);
        Check("controller exposes the UsbAudio surface", controller.UsbAudio != null);

        long outBytes = 0;
        bool outStreamed = false, micStreamed = false;
        controller.UsbAudio!.Output.FramesReceived += (_, pcm) => Interlocked.Add(ref outBytes, pcm.Length);
        controller.UsbAudio.Output.StreamingChanged += (_, s) => { if (s) outStreamed = true; };
        controller.UsbAudio.Microphone.StreamingChanged += (_, s) => { if (s) micStreamed = true; };

        int outputPackets = 0;
        byte lastOutputRid = 0;
        controller.OutputReceived += (_, pkt) =>
        {
            if (pkt.Source == HMOutputSource.HidOutput) { lastOutputRid = pkt.ReportId; Interlocked.Increment(ref outputPackets); }
        };

        try
        {
            RunChecks(controller);
        }
        finally
        {
            var tsw = Stopwatch.StartNew();
            controller.Dispose();
            tsw.Stop();
            Console.WriteLine($"\n-- Teardown --");
            Check("controller disposed (vhci detach)", true, $"{tsw.ElapsedMilliseconds} ms");
            // Each must be gone within 10 s of the dispose. The audio
            // service removes the endpoints on its own time, which other work
            // on the machine can stretch past the 2.5 s this once allowed.
            WaitCompositeGone();
            Check("HID devnode gone after dispose", FindHidDevicePath(0x054C, 0x0CE6) == null);
            Check("audio endpoints gone after dispose",
                  FindEndpoint(DataFlow.Render, "Wireless Controller") == null
                  && FindEndpoint(DataFlow.Capture, "Wireless Controller") == null);
        }

        ImportPastFullHandshakes(ctx);

        AttachDuringStaleSweep(ctx);
        BusIdReusedDuringStaleSweep(ctx);
        ImportAheadOfAttach(ctx);
        RestartedAlone(ctx);

        // ── An audio handler that disposes its controller ──────────────
        // A FramesReceived handler runs on the device's audio pump. Called
        // there, a set dispose keeps the handler's controller on that
        // thread, where the audio engine's Dispose skips the join of the
        // pump the handler holds. On a pool thread it would wait 500 ms.
        Console.WriteLine("\n-- A FramesReceived handler that disposes its controller and another --");
        // The context check below compares its time with this run's. The
        // same steps run once first, untimed, so neither timed run pays
        // their first use.
        AudioHandlerDispose(ctx, HandlerDispose.WarmUp, setMs: 0);
        double setMs = AudioHandlerDispose(ctx, HandlerDispose.Set, setMs: 0);

        // ── Sweep while still holding a live controller (issues #44, #45) ──
        // This could not be tested until #45 was fixed. Sweeping used to
        // unmap every shared view the process owns while a live controller's
        // threads still used them: its output poll thread (#45), then the
        // idle repeat dualsense-composite gained in 2.0.0, so this exact
        // sequence ended the process with an access violation on a
        // background thread (exit -1073741819). The sweep now leaves the
        // sections a live controller holds, and its Dispose releases them,
        // so the sweep is survivable and its persona eviction is reachable
        // from a test. --offline checks the release itself, thread by
        // thread.
        //
        // Both halves matter and both are asserted: the process must still be
        // alive afterwards (#45), and the composite persona must actually be
        // gone (#44), since a persona carries no HIDMAESTRO token and the
        // enumerator walk alone can never see one.
        Console.WriteLine("\n-- Sweep with a live controller (#44, #45) --");
        {
            var persona = ctx.GetProfile("dualsense-composite")!;
            var live = ctx.CreateController(persona);
            int outputEvents = 0;
            live.OutputReceived += (_, __) => Interlocked.Increment(ref outputEvents);

            string? path = null;
            for (int i = 0; i < 100 && path == null; i++) { Thread.Sleep(100); path = FindHidDevicePath(0x054C, 0x0CE6); }
            Check("persona enumerated before the sweep", path != null, path ?? "not found");

            // Deliberately NOT disposed: holding it is the whole point. The
            // default overload leaves a running program's controllers alone,
            // this program's own included (S71 section D). The Everything
            // scope removes every device and import on the machine, so it is
            // the sweep that evicts a live persona under a live controller.
            HMContext.RemoveAllVirtualControllers(HMCleanupScope.Everything, preserveInstall: true);

            Check("process survived a sweep with a live controller", true,
                  "reaching this line at all is the assertion");
            // At least 750 ms on the swept controller's sections: 1.5 times
            // the longest period of a thread that reads them, the output
            // reader's 500 ms event wait (HMController.OutputPoll), and
            // nearly 190 of the idle repeat's 4 ms frames. Then up to 10 s
            // in all for the persona to go, a bound only a removal that
            // never comes reaches.
            var swept = Stopwatch.StartNew();
            while (swept.ElapsedMilliseconds < 10_000
                   && (swept.ElapsedMilliseconds < 750 || FindHidDevicePath(0x054C, 0x0CE6) != null))
                Thread.Sleep(50);
            Check("composite persona evicted by the sweep",
                  FindHidDevicePath(0x054C, 0x0CE6) == null);
            try { var s = new HMGamepadState(); live.SubmitState(in s); Check("SubmitState after the sweep is harmless", true); }
            catch (Exception ex) { Check("SubmitState after the sweep is harmless", false, ex.GetType().Name); }

            // Disposing after the sweep must also not fault: the sweep
            // already detached the device, so this exercises the idempotent
            // path, and Dispose stops the controller's threads before it
            // releases its sections.
            try { live.Dispose(); Check("dispose after sweep is clean", true); }
            catch (Exception ex) { Check("dispose after sweep is clean", false, ex.GetType().Name); }
        }

        // Last, since it disposes the context: the same handler calls
        // HMContext.Dispose.
        Console.WriteLine("\n-- A FramesReceived handler that disposes the context --");
        AudioHandlerDispose(ctx, HandlerDispose.Context, setMs);

        Console.WriteLine($"\n=== {s_total - s_failures}/{s_total} checks passed ===");
        return s_failures == 0 ? 0 : 1;

        void RunChecks(HMController c)
        {
            // ── Enumeration ─────────────────────────────────────────────
            Console.WriteLine("\n-- Enumeration --");
            string? hidPath = null;
            for (int i = 0; i < 100 && hidPath == null; i++) { Thread.Sleep(100); hidPath = FindHidDevicePath(0x054C, 0x0CE6); }
            Check("HID interface enumerated (VID_054C&PID_0CE6)", hidPath != null, hidPath ?? "not found");

            ImportConnectionOwner();
            ReceiveWay("the create's attach");

            MMDevice? render = null, capture = null;
            for (int i = 0; i < 150 && (render == null || capture == null); i++)
            {
                Thread.Sleep(100);
                render ??= FindEndpoint(DataFlow.Render, "Wireless Controller");
                capture ??= FindEndpoint(DataFlow.Capture, "Wireless Controller");
            }
            // Windows persists per-endpoint enable/disable by device
            // identity. Because the composite presents the real pad's
            // exact identity, it inherits whatever state the user's real
            // DualSense speaker endpoint was left in on this machine. A
            // Disabled render endpoint here is that persistence at work
            // (and proof the identity matched); enable it and continue.
            if (render == null)
            {
                string? disabledId = FindEndpointIdAnyState(DataFlow.Render, "Wireless Controller",
                    out DeviceState st);
                if (disabledId != null && st == DeviceState.Disabled)
                {
                    Console.WriteLine("  [note] render endpoint exists but is Disabled " +
                                      "(persisted state from the real pad); enabling it.");
                    PolicyConfig.SetEndpointVisibility(disabledId, true);
                    for (int i = 0; i < 50 && render == null; i++)
                    {
                        Thread.Sleep(100);
                        render = FindEndpoint(DataFlow.Render, "Wireless Controller");
                    }
                }
            }
            Check("audio RENDER endpoint appeared (usbaudio bound)", render != null, render?.FriendlyName ?? "none");
            Check("audio CAPTURE endpoint appeared (microphone)", capture != null, capture?.FriendlyName ?? "none");

            // Diagnostic dump: every endpoint state for this pad, so a
            // missing Active endpoint distinguishes "never created" from
            // "created but disabled/unplugged".
            try
            {
                using var en = new MMDeviceEnumerator();
                foreach (var flow in new[] { DataFlow.Render, DataFlow.Capture })
                    foreach (var d in en.EnumerateAudioEndPoints(flow, DeviceState.All))
                    {
                        string name = "?";
                        try { name = d.FriendlyName; } catch { try { name = d.DeviceFriendlyName; } catch { } }
                        if (name.Contains("Wireless Controller", StringComparison.OrdinalIgnoreCase)
                            || name.Contains("Speaker", StringComparison.OrdinalIgnoreCase) == false)
                        {
                            if (name.Contains("Wireless Controller", StringComparison.OrdinalIgnoreCase))
                                Console.WriteLine($"  [diag] {flow} endpoint '{name}' state={d.State}");
                        }
                        d.Dispose();
                    }
            }
            catch (Exception ex) { Console.WriteLine($"  [diag] endpoint dump failed: {ex.Message}"); }

            if (Environment.GetCommandLineArgs().Contains("--hold"))
            {
                Console.WriteLine("  [diag] holding 30 s for external inspection...");
                Thread.Sleep(30000);
            }

            // ── HID input ───────────────────────────────────────────────
            Console.WriteLine("\n-- HID input --");
            var state = new HMGamepadState
            {
                Buttons = HMButton.A | HMButton.LeftBumper,
                Axes = new System.Collections.Generic.Dictionary<HMAxis, float>
                {
                    [HMAxis.X] = 1.0f, [HMAxis.Y] = 0.0f, [HMAxis.Z] = 0.5f, [HMAxis.Rz] = 0.5f,
                },
            };
            c.SubmitState(state);
            Thread.Sleep(120);
            c.SubmitState(state);
            byte[]? viaControl = hidPath != null ? GetCurrentInputReport(hidPath, 64, 0x01) : null;
            Check("GET_REPORT(Input) over the real stack returns the state",
                  viaControl != null && viaControl[0] == 0x01 && viaControl[1] == 255,
                  viaControl != null ? $"rid={viaControl[0]:X2} lsx={viaControl[1]}" : "read failed");

            byte[]? viaInterrupt = hidPath != null ? ReadOneInterruptReport(hidPath, 64, c, state) : null;
            Check("interrupt IN report received via ReadFile",
                  viaInterrupt != null && viaInterrupt[0] == 0x01 && viaInterrupt[1] == 255,
                  viaInterrupt != null ? $"rid={viaInterrupt[0]:X2} lsx={viaInterrupt[1]}" : "read failed");

            // ── Owner identifier in the ancestry (issue #42) ────────────
            // The persona itself stays byte-for-byte Sony, so a consumer
            // recognizes its own virtual pad by walking up to the node
            // HIDMaestro owns. This is the walk PadForge's SDL fork does
            // (hid_internal_is_hidmaestro_device); without the token it
            // finds nothing, enumerates the persona as a second gamepad,
            // and SDL lights a lone pad red as player 2.
            Console.WriteLine("\n-- Owner identifier in ancestry (issue #42) --");
            int depth = hidPath != null ? HidMaestroAncestorDepth(hidPath) : -1;
            Check("HIDMAESTRO token reachable from the persona's HID interface",
                  depth >= 0, depth >= 0 ? $"found at depth {depth}" : "not found in ancestry");
            Check("token sits within a practical walk limit (<= 6)",
                  depth >= 0 && depth <= 6, $"depth {depth}");

            // ── HID output + feature ────────────────────────────────────
            Console.WriteLine("\n-- HID output + feature --");
            if (hidPath != null)
            {
                IntPtr h = OpenPath(hidPath);
                try
                {
                    var outRep = new byte[48];
                    outRep[0] = 0x02; outRep[3] = 0xC8; outRep[4] = 0x40;
                    bool wrote = HidD_SetOutputReport(h, outRep, outRep.Length);
                    // A hang bound: the event usually fires within a few ms.
                    for (int i = 0; i < 500 && Volatile.Read(ref outputPackets) == 0; i++) Thread.Sleep(10);
                    Check("HidD_SetOutputReport delivered", wrote);
                    Check("OutputReceived fired with RID 0x02", Volatile.Read(ref outputPackets) > 0 && lastOutputRid == 0x02,
                          $"{outputPackets} packet(s)");

                    var feat = new byte[41];
                    feat[0] = 0x05;
                    bool gotFeat = HidD_GetFeature(h, feat, feat.Length);
                    Check("HidD_GetFeature(0x05) served through the stack", gotFeat && feat[0] == 0x05);
                }
                finally { CloseHandle(h); }
            }

            // ── Audio render ────────────────────────────────────────────
            Console.WriteLine("\n-- Audio render (speaker/haptic lanes) --");
            if (render != null)
            {
                long before = Interlocked.Read(ref outBytes);
                using var wo = new WasapiOut(render, AudioClientShareMode.Shared, false, 50);
                var tone = new SignalGenerator(48000, 2) { Type = SignalGeneratorType.Sin, Frequency = 440, Gain = 0.5 };
                wo.Init(tone.Take(TimeSpan.FromMilliseconds(600)));
                wo.Play();
                // Until the stream has opened and PCM has arrived, at most
                // 10 s. The tone stays queued until the stream starts, and a
                // passing run ends the wait as soon as PCM arrives.
                var played = Stopwatch.StartNew();
                while (played.ElapsedMilliseconds < 10_000 && !(Volatile.Read(ref outStreamed) && Interlocked.Read(ref outBytes) > before))
                    Thread.Sleep(10);
                wo.Stop();
                long delivered = Interlocked.Read(ref outBytes) - before;
                Check("host PCM reached UsbAudio.Output.FramesReceived", delivered > 0, $"{delivered} bytes");
                Check("stream open observed (alt setting 1)", outStreamed);
                Check("channel roles present on the surface",
                      c.UsbAudio!.Output.ChannelRoles.SequenceEqual(
                          new[] { "speakerLeft", "speakerRight", "hapticLeft", "hapticRight" }));
            }

            Console.WriteLine("\n-- The host's transfers at their arrival and at their end --");
            if (render != null) ArrivalsAndEnds(render, c);

            // ── The speaker's drain cadence (issue #76) ─────────────────
            Console.WriteLine("\n-- Speaker drain cadence --");
            if (render != null)
            {
                // The reporter's measurement. A paired drain reads a full
                // buffer at every other event and almost never one period
                // taken. A steady one takes one period at almost every event,
                // and a busy machine that delays a period now and then still
                // takes one at most, so the two counts are compared, not
                // either one against a fixed share.
                var drain = DrainCadence(render, TimeSpan.FromSeconds(8));
                Console.WriteLine($"  [diag] drain: buffer {drain.Buffer} frames, period {drain.Period} frames, {drain.Events} events, padding {drain.Histogram}");
                Check("Windows takes the speaker stream one period at a time, not in 20 ms pairs",
                      drain.Steady >= 200 && drain.One > drain.Full,
                      $"one period taken at {drain.One}, full buffer at {drain.Full}, of {drain.Steady} events");
            }

            // ── The USB/IP root hub filter (issue #76) ──────────────────
            Console.WriteLine("\n-- USB/IP root hub filter --");
            {
                var hubs = RootHubs();
                foreach (var h in hubs)
                    Console.WriteLine($"  [diag] {h.Id} under {h.Parent}: {string.Join(" <- ", h.Stack)}{(h.Upper.Length > 0 ? ", UpperFilters " + string.Join(",", h.Upper) : "")}");
                var usbip = hubs.Where(h => h.UnderUsbip).ToList();
                Check("the USB/IP root hub runs usbip-win2's filter",
                      usbip.Count > 0 && usbip.All(h => h.Stack.Any(d => d.Equals(@"\Driver\HIDMaestroUsbipFilter", StringComparison.OrdinalIgnoreCase)
                                                                   || d.Equals(@"\Driver\usbip2_filter", StringComparison.OrdinalIgnoreCase))),
                      $"{usbip.Count} USB/IP root hub(s)");
                if (EarlierFilterInstalled())
                    Check("a USB/IP root hub with an earlier release's filter lists HIDMaestro's as well",
                          usbip.All(h => h.Upper.Contains("HIDMaestroUsbipFilter", StringComparer.OrdinalIgnoreCase)
                                      || !h.Stack.Any(d => d.Equals(@"\Driver\usbip2_filter", StringComparison.OrdinalIgnoreCase))),
                          string.Join(", ", usbip.Select(h => string.Join(" <- ", h.Stack))));
                var others = hubs.Where(h => !h.UnderUsbip).ToList();
                Check("no other USB 3 root hub lists or runs HIDMaestro's filter",
                      others.All(h => !h.Upper.Contains("HIDMaestroUsbipFilter", StringComparer.OrdinalIgnoreCase)
                                   && !h.Stack.Contains(@"\Driver\HIDMaestroUsbipFilter", StringComparer.OrdinalIgnoreCase)),
                      $"{others.Count} other root hub(s)");
            }

            // ── Microphone capture ──────────────────────────────────────
            Console.WriteLine("\n-- Microphone capture --");
            if (capture != null)
            {
                // Feed a loud 1 kHz square continuously while WASAPI records.
                var feeding = true;
                long accepted = 0;
                var feeder = new Thread(() =>
                {
                    var block = new byte[192 * 4]; // 4 ms per push
                    while (feeding)
                    {
                        for (int i = 0; i < block.Length; i += 4)
                        {
                            short v = (i / 4 / 24 % 2 == 0) ? (short)20000 : (short)-20000;
                            block[i] = (byte)(v & 0xFF); block[i + 1] = (byte)(v >> 8);
                            block[i + 2] = block[i]; block[i + 3] = block[i + 1];
                        }
                        Interlocked.Add(ref accepted, c.UsbAudio!.Microphone.Submit(block));
                        Thread.Sleep(3);
                    }
                }) { IsBackground = true };
                feeder.Start();

                long captured = 0, energy = 0;
                try
                {
                    var volume = capture.AudioEndpointVolume;
                    Console.WriteLine($"  [diag] capture endpoint muted={volume.Mute} level={volume.MasterVolumeLevelScalar:F2} hardware support=0x{volume.HardwareSupport:X}");
                }
                catch (Exception ex) { Console.WriteLine($"  [diag] capture endpoint volume unreadable: {ex.GetType().Name}"); }
                using var wi = new WasapiCapture(capture);
                wi.DataAvailable += (_, e) =>
                {
                    Interlocked.Add(ref captured, e.BytesRecorded);
                    long sum = 0;
                    for (int i = 0; i + 1 < e.BytesRecorded; i += 2)
                        sum += Math.Abs((short)(e.Buffer[i] | (e.Buffer[i + 1] << 8)));
                    Interlocked.Add(ref energy, sum / Math.Max(1, e.BytesRecorded / 2));
                };
                wi.StartRecording();
                // Until the stream has opened and the fed signal has been
                // recorded, at most 10 s. A passing run ends the wait as soon
                // as both show.
                var recorded = Stopwatch.StartNew();
                while (recorded.ElapsedMilliseconds < 10_000
                       && !(Volatile.Read(ref micStreamed) && Interlocked.Read(ref captured) > 0 && Interlocked.Read(ref energy) > 0))
                    Thread.Sleep(10);
                wi.StopRecording();
                feeding = false;
                feeder.Join(200);
                // What the device side handed the host: the fed bytes the
                // engine accepted, less what still waits in its ring. A
                // silent capture with bytes handed over was silenced after
                // the transport.
                Console.WriteLine($"  [diag] microphone: {Interlocked.Read(ref accepted)} bytes fed, {c.UsbAudio!.Microphone.BufferedBytes} still buffered, " +
                                  $"streaming {c.UsbAudio.Microphone.IsStreaming}, capture format {wi.WaveFormat}");
                Check("capture endpoint recorded data", Interlocked.Read(ref captured) > 0,
                      $"{Interlocked.Read(ref captured)} bytes");
                RecordingLength(c, capture, 4);
                // A silent capture is judged against two controls taken in
                // one window while a tone plays to the composite's speaker: a
                // loopback of that speaker, a capture that never touches the
                // device, and the tone's PCM as the device receives it. A
                // silent loopback while the device receives the tone means
                // this machine's capture path, not the device, is silent, and
                // the check is a skip. Windows Sandbox's audio engine
                // silences every stream, the tone the device receives
                // included (measured 2026-10-21), so with --sandbox a silent
                // loopback beside a silent tone is a skip too. Anything else
                // fails.
                var control = Interlocked.Read(ref energy) > 0 || render == null ? (Loopback: double.NaN, Tone: -1L, Samples: -1L) : LoopbackControl(render, c);
                // The sandbox case needs samples to have arrived: silence the device
                // received, not a tone that never reached it.
                bool skip = control.Loopback == 0 && (control.Tone > 0 || (s_sandbox && control.Tone == 0 && control.Samples > 0));
                string controls = double.IsNaN(control.Loopback) ? ""
                    : FormattableString.Invariant($", loopback control energy {control.Loopback:F1}, nonzero tone samples at the device {control.Tone} of {control.Samples}");
                if (skip)
                    Console.WriteLine("  [SKIP] captured audio is the fed signal, not silence: this machine's capture path is silent, " +
                                      $"a loopback of the composite's speaker during a tone is silent too{controls}");
                else
                    Check("captured audio is the fed signal, not silence", Interlocked.Read(ref energy) > 0,
                          $"mean-abs accum {Interlocked.Read(ref energy)}{controls}");
                Check("mic stream open observed", micStreamed);
            }
        }
    }

    /// <summary>A tone played to <paramref name="render"/> and heard on both
    /// events of <paramref name="c"/>'s speaker stream. FramesSubmitted
    /// carries each transfer as it comes and FramesReceived the same bytes at
    /// the end of its window, so the two also tell how many transfers Windows'
    /// audio driver keeps waiting, and how long each is.</summary>
    static void ArrivalsAndEnds(MMDevice render, HMController c)
    {
        const int Enough = 60;
        var output = c.UsbAudio!.Output;
        var log = new List<(bool Arrival, long At, byte[] Pcm)>();
        void Log(bool arrival, ReadOnlyMemory<byte> pcm)
        {
            long at = Stopwatch.GetTimestamp();
            lock (log) log.Add((arrival, at, pcm.ToArray()));
        }
        void Arrival(HMAudioOutput _, ReadOnlyMemory<byte> pcm) => Log(true, pcm);
        void End(HMAudioOutput _, ReadOnlyMemory<byte> pcm) => Log(false, pcm);
        int Ends() { lock (log) return log.Count(e => !e.Arrival); }
        output.FramesSubmitted += Arrival;
        output.FramesReceived += End;
        try
        {
            using var wo = new WasapiOut(render, AudioClientShareMode.Shared, true, 50);
            wo.Init(new SignalGenerator(48000, 2) { Type = SignalGeneratorType.Sin, Frequency = 440, Gain = 0.5 });
            wo.Play();
            var played = Stopwatch.StartNew();
            while (played.ElapsedMilliseconds < 10_000 && Ends() < Enough) Thread.Sleep(10);
            wo.Stop();
        }
        finally
        {
            output.FramesSubmitted -= Arrival;
            output.FramesReceived -= End;
        }

        // The transfers wait in the order they came, so each end is that of
        // the oldest one waiting.
        var waiting = new Queue<(long At, byte[] Pcm)>();
        var leads = new List<double>();
        var depths = new List<int>();
        var lengths = new List<int>();
        int unannounced = 0, different = 0;
        lock (log)
            foreach (var e in log.SkipWhile(e => !e.Arrival))
            {
                if (e.Arrival)
                {
                    waiting.Enqueue((e.At, e.Pcm));
                    depths.Add(waiting.Count);
                    lengths.Add(e.Pcm.Length);
                }
                else if (waiting.TryDequeue(out var came))
                {
                    if (!came.Pcm.AsSpan().SequenceEqual(e.Pcm)) different++;
                    leads.Add((e.At - came.At) * 1000.0 / Stopwatch.Frequency);
                }
                else unannounced++;
            }
        leads.Sort();
        static string Counts(IEnumerable<int> values) =>
            string.Join(", ", values.GroupBy(v => v).OrderByDescending(g => g.Count()).Select(g => $"{g.Key} x{g.Count()}"));
        int perMs = output.Channels * (output.BitsPerSample / 8) * output.SampleRateHz / 1000;
        Check("FramesSubmitted carries each of the host's transfers before FramesReceived carries the same bytes",
              leads.Count >= Enough / 2 && unannounced == 0 && different == 0,
              $"{leads.Count} transfers, {unannounced} not raised at their arrival, {different} with other bytes");
        if (leads.Count > 0)
            Console.WriteLine($"  [note] milliseconds per transfer: {Counts(lengths.Select(l => l / perMs))}. Waiting as one arrives, itself included: " +
                              $"{Counts(depths)}. From arrival to end: {leads[leads.Count / 2]:F1} ms at the median, {leads[0]:F1} to {leads[^1]:F1}");
    }

    /// <summary>A 440 Hz tone played to <paramref name="render"/> for about
    /// 2 s: the summed magnitude of a 1.5 s loopback capture of it, 32-bit
    /// float as the shared-mode engine delivers it, and the nonzero 16-bit
    /// samples <paramref name="c"/>'s speaker stream received meanwhile,
    /// and all the samples it received.
    /// Loopback 0 when every sample is silent, NaN when the capture could not
    /// run.</summary>
    static (double Loopback, long Tone, long Samples) LoopbackControl(MMDevice render, HMController c)
    {
        long tone = 0, samples = 0;
        void Count(HMAudioOutput _, ReadOnlyMemory<byte> pcm)
        {
            var span = pcm.Span;
            long n = 0;
            for (int i = 0; i + 1 < span.Length; i += 2) if ((short)(span[i] | (span[i + 1] << 8)) != 0) n++;
            Interlocked.Add(ref tone, n);
            Interlocked.Add(ref samples, span.Length / 2);
        }
        c.UsbAudio!.Output.FramesReceived += Count;
        try
        {
            using var output = new WasapiOut(render, AudioClientShareMode.Shared, true, 50);
            output.Init(new SignalGenerator(48000, 2) { Type = SignalGeneratorType.Sin, Frequency = 440, Gain = 0.5 });
            output.Play();
            Thread.Sleep(300);
            double energy = 0;
            using var loop = new WasapiLoopbackCapture(render);
            loop.DataAvailable += (_, e) =>
            {
                double sum = 0;
                for (int i = 0; i + 3 < e.BytesRecorded; i += 4) sum += Math.Abs(BitConverter.ToSingle(e.Buffer, i));
                lock (loop) energy += sum;
            };
            loop.StartRecording();
            Thread.Sleep(1500);
            loop.StopRecording();
            output.Stop();
            Thread.Sleep(100);
            lock (loop) return (energy, Interlocked.Read(ref tone), Interlocked.Read(ref samples));
        }
        catch { return (double.NaN, Interlocked.Read(ref tone), Interlocked.Read(ref samples)); }
        finally { c.UsbAudio!.Output.FramesReceived -= Count; }
    }

    /// <summary>--sandbox: the probe runs in Windows Sandbox (S73's E).</summary>
    static bool s_sandbox;

    enum HandlerDispose { WarmUp, Set, Context }

    /// <summary>A GameCube adapter and a DualSense composite, both on the
    /// USB/IP backend. A tone plays to the composite's speaker, and its
    /// first FramesReceived handler call disposes both, through
    /// DisposeControllersInParallel or through HMContext.Dispose.
    ///
    /// <para>The warm-up runs the set dispose's steps untimed, so the timed
    /// runs after it do not pay the first use of that path: its JIT, the
    /// pool's first threads, the first orphan sweep and the first teardown
    /// of a streaming endpoint. The set dispose reports the thread that
    /// disposed each controller, which must be the handler's for its own.
    /// HMContext.Dispose reports none, so its call from the handler must
    /// take no more than 250 ms longer than the set dispose's
    /// (<paramref name="setMs"/>): a pool thread that took the composite
    /// would wait 500 ms for the pump. Dispose wakes each device's input
    /// pump, so neither run carries a wait of a random length.</para>
    ///
    /// <para>Each run ends once the composite's HID device and both its
    /// audio endpoints are gone, polled up to 10 s, so the next run cannot
    /// find this run's endpoint while Windows removes it. Returns the
    /// handler's call time in ms, or NaN when it never ran.</para></summary>
    static double AudioHandlerDispose(HMContext ctx, HandlerDispose mode, double setMs)
    {
        bool viaContext = mode == HandlerDispose.Context;
        string what = mode == HandlerDispose.WarmUp ? "the warm-up" : viaContext ? "HMContext.Dispose" : "DisposeControllersInParallel";
        // A composite an earlier section left, or one Windows is still
        // removing, would hand this run its endpoint.
        Check($"{what}: no earlier composite or endpoint is left", WaitCompositeGone());
        var gc = ctx.CreateController(ctx.GetProfile("gamecube-adapter")!);
        var ds = ctx.CreateController(ctx.GetProfile("dualsense-composite")!);
        var set = new[] { gc, ds };
        MMDevice? render = null;
        for (int i = 0; i < 150 && render == null; i++) { Thread.Sleep(100); render = FindEndpoint(DataFlow.Render, "Wireless Controller"); }
        Check($"{what}: the composite's render endpoint appears", render != null);
        if (render == null)
        {
            if (viaContext) ctx.Dispose(); else ctx.DisposeControllersInParallel(set);
            WaitCompositeGone();
            return double.NaN;
        }

        int fired = 0, handlerThread = 0, ownThread = 0;
        long started = 0, finished = 0;
        Exception? thrown = null;
        using var returned = new ManualResetEventSlim();
        ds.UsbAudio!.Output.FramesReceived += (_, _) =>
        {
            if (Interlocked.Exchange(ref fired, 1) != 0) return;
            handlerThread = Environment.CurrentManagedThreadId;
            started = Stopwatch.GetTimestamp();
            try
            {
                if (viaContext) ctx.Dispose();
                else ctx.DisposeControllersInParallel(set, (c, _) => { if (c == ds) ownThread = Environment.CurrentManagedThreadId; });
            }
            catch (Exception ex) { thrown = ex; }
            finished = Stopwatch.GetTimestamp();
            returned.Set();
        };
        try
        {
            using var wo = new WasapiOut(render, AudioClientShareMode.Shared, false, 50);
            var tone = new SignalGenerator(48000, 2) { Type = SignalGeneratorType.Sin, Frequency = 440, Gain = 0.5 };
            wo.Init(tone.Take(TimeSpan.FromMilliseconds(600)));
            wo.Play();
            returned.Wait(30_000);
            try { wo.Stop(); } catch { }
        }
        catch (Exception ex)
        {
            // The endpoint goes away under the player once the handler runs.
            Console.WriteLine($"  [note] playback ended with {ex.GetType().Name}");
        }
        bool ran = returned.Wait(30_000);
        if (Volatile.Read(ref fired) == 0)
        {
            Check($"{what}: the composite's FramesReceived handler ran", false, "no PCM reached it");
            if (viaContext) ctx.Dispose(); else ctx.DisposeControllersInParallel(set);
            WaitCompositeGone();
            return double.NaN;
        }
        double ms = (finished - started) * 1000.0 / Stopwatch.Frequency;
        bool gone = WaitCompositeGone();
        string detail = $"{ms:F0} ms, own disposed on {(ownThread == handlerThread ? "the handler's thread" : ownThread == 0 ? "no thread" : "another thread")}, " +
                        $"threw {thrown?.GetType().Name ?? "nothing"}, composite and its endpoints gone {gone}";
        switch (mode)
        {
            case HandlerDispose.WarmUp:
                Check("the warm-up's handler disposed both, and the composite and its endpoints went",
                      ran && thrown == null && gone, detail);
                break;
            case HandlerDispose.Set:
                Check("a FramesReceived handler calling DisposeControllersInParallel disposes its own controller on its own thread",
                      ran && thrown == null && gone && ownThread == handlerThread, detail);
                break;
            default:
                Check("a FramesReceived handler calling HMContext.Dispose returns, and takes no more than 250 ms beyond the set dispose",
                      ran && thrown == null && gone && !double.IsNaN(setMs) && ms < setMs + 250,
                      $"{ms:F0} ms, set dispose {setMs:F0} ms, threw {thrown?.GetType().Name ?? "nothing"}, composite and its endpoints gone {gone}");
                break;
        }
        return ms;
    }

    /// <summary>Polls until the composite's HID device and its render and
    /// capture endpoints are gone, the condition the teardown section
    /// checks, up to <paramref name="limitMs"/>.</summary>
    static bool WaitCompositeGone(int limitMs = 10_000)
    {
        var sw = Stopwatch.StartNew();
        while (true)
        {
            if (FindHidDevicePath(0x054C, 0x0CE6) == null && !EndpointPresent(DataFlow.Render) && !EndpointPresent(DataFlow.Capture))
                return true;
            if (sw.ElapsedMilliseconds >= limitMs) return false;
            Thread.Sleep(100);
        }

        // The endpoint FindEndpoint returns is a COM object. Each poll
        // releases it at once rather than at finalization.
        static bool EndpointPresent(DataFlow flow)
        {
            using var d = FindEndpoint(flow, "Wireless Controller");
            return d != null;
        }
    }

    static string? FindEndpointIdAnyState(DataFlow flow, string nameContains, out DeviceState state)
    {
        state = DeviceState.NotPresent;
        try
        {
            using var en = new MMDeviceEnumerator();
            foreach (var d in en.EnumerateAudioEndPoints(flow, DeviceState.All))
            {
                // Same exclusion as FindEndpoint: a real wired pad's
                // endpoints carry the same name as ours.
                if (s_baselineEndpoints.Contains(d.ID)) { d.Dispose(); continue; }
                string name = "";
                try { name = d.FriendlyName; } catch { try { name = d.DeviceFriendlyName; } catch { } }
                if (name.Contains(nameContains, StringComparison.OrdinalIgnoreCase))
                {
                    state = d.State;
                    string id = d.ID;
                    d.Dispose();
                    return id;
                }
                d.Dispose();
            }
        }
        catch { }
        return null;
    }

    /// <summary>The stock (undocumented, ubiquitously used) PolicyConfig
    /// COM interface, for flipping an endpoint's enabled state the way
    /// the Sound control panel does.</summary>
    static class PolicyConfig
    {
        [ComImport, Guid("870af99c-171d-4f9e-af0d-e63df40c2bc9")]
        class PolicyConfigClient { }

        [ComImport, Guid("f8679f50-850a-41cf-9c72-430f290290c8"),
         InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IPolicyConfig
        {
            // Slots 1-11: GetMixFormat, GetDeviceFormat, ResetDeviceFormat,
            // SetDeviceFormat, GetProcessingPeriod, SetProcessingPeriod,
            // GetShareMode, SetShareMode, GetPropertyValue, SetPropertyValue,
            // SetDefaultEndpoint. SetEndpointVisibility is slot 12.
            void Unused1(); void Unused2(); void Unused3(); void Unused4(); void Unused5();
            void Unused6(); void Unused7(); void Unused8(); void Unused9(); void Unused10();
            void Unused11();
            int SetEndpointVisibility([MarshalAs(UnmanagedType.LPWStr)] string deviceId, int visible);
        }

        public static void SetEndpointVisibility(string deviceId, bool visible)
        {
            var client = (IPolicyConfig)new PolicyConfigClient();
            client.SetEndpointVisibility(deviceId, visible ? 1 : 0);
        }
    }

    /// <summary>True when the failure is the machine's PnP state rather
    /// than anything this code does: the transport could not be deployed
    /// or its host controller could not be brought up.</summary>
    static bool IsEnvironmental(Exception ex)
        => ex is InvalidOperationException or NotSupportedException
           && (ex.Message.Contains("usbip-win2", StringComparison.OrdinalIgnoreCase)
               || ex.Message.Contains("host controller", StringComparison.OrdinalIgnoreCase)
               || ex.Message.Contains("installer", StringComparison.OrdinalIgnoreCase));

    /// <summary>Endpoint IDs that already existed before this probe created
    /// anything, so they belong to the machine rather than to us.
    ///
    /// <para>Endpoints can only be matched by friendly name, and a real
    /// DualSense on a USB cable publishes endpoints named exactly like the
    /// persona's. Since v1.4.5 both even report the same product string, so
    /// the collision is total. Name matching alone therefore reported the
    /// user's own hardware as a leaked endpoint on every post-teardown
    /// check, which is how the reporter's wired pad turned an otherwise
    /// clean run red.</para>
    ///
    /// <para>Only endpoints that are ACTIVE at startup count as baseline,
    /// and the distinction is load-bearing rather than incidental. Windows
    /// keeps an endpoint registered under a stable ID long after the device
    /// is gone, so every persona this probe has ever created is still listed
    /// as NotPresent. Baselining all states therefore excluded the very
    /// endpoints the run was about to create, and the audio checks reported
    /// "none" against a persona that had in fact appeared correctly. A real
    /// pad that is plugged in is Active before the probe creates anything;
    /// our persona is not Active until we create it.</para></summary>
    static readonly HashSet<string> s_baselineEndpoints = SnapshotActiveEndpoints();

    static HashSet<string> SnapshotActiveEndpoints()
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var en = new MMDeviceEnumerator();
            foreach (var flow in new[] { DataFlow.Render, DataFlow.Capture })
                foreach (var d in en.EnumerateAudioEndPoints(flow, DeviceState.Active))
                {
                    try { set.Add(d.ID); } catch { }
                    d.Dispose();
                }
        }
        catch { }
        return set;
    }

    static MMDevice? FindEndpoint(DataFlow flow, string nameContains)
    {
        try
        {
            using var en = new MMDeviceEnumerator();
            foreach (var d in en.EnumerateAudioEndPoints(flow, DeviceState.Active))
            {
                if (s_baselineEndpoints.Contains(d.ID)) { d.Dispose(); continue; }
                if (d.FriendlyName.Contains(nameContains, StringComparison.OrdinalIgnoreCase))
                    return d;
                d.Dispose();
            }
        }
        catch { }
        return null;
    }

    /// <summary>Depth at which a HIDMAESTRO token appears walking up from
    /// the given device interface, or -1 if it never does. Depth 0 is the
    /// interface's own devnode. Mirrors what a consumer's filter does:
    /// read DEVPKEY_Device_HardwareIds at each level and substring-match.</summary>
    static int HidMaestroAncestorDepth(string interfacePath, int maxDepth = 8)
    {
        uint type = 0, len = 0;
        CM_Get_Device_Interface_PropertyW(interfacePath, ref DEVPKEY_Device_InstanceId, ref type, null, ref len, 0);
        if (len == 0) return -1;
        var buf = new byte[len];
        if (CM_Get_Device_Interface_PropertyW(interfacePath, ref DEVPKEY_Device_InstanceId, ref type, buf, ref len, 0) != 0)
            return -1;
        string instanceId = Encoding.Unicode.GetString(buf, 0, (int)len).TrimEnd('\0');

        if (CM_Locate_DevNodeW(out uint devInst, instanceId, 0) != 0) return -1;

        for (int d = 0; d <= maxDepth; d++)
        {
            uint t = 0, l = 0;
            CM_Get_DevNode_Registry_PropertyW(devInst, CM_DRP_HARDWAREID, ref t, null, ref l, 0);
            if (l > 0)
            {
                var hb = new byte[l];
                if (CM_Get_DevNode_Registry_PropertyW(devInst, CM_DRP_HARDWAREID, ref t, hb, ref l, 0) == 0)
                {
                    string ids = Encoding.Unicode.GetString(hb, 0, (int)l);
                    if (ids.IndexOf("HIDMAESTRO", StringComparison.OrdinalIgnoreCase) >= 0) return d;
                }
            }
            if (CM_Get_Parent(out uint parent, devInst, 0) != 0) return -1;
            devInst = parent;
        }
        return -1;
    }

    private const uint CM_DRP_HARDWAREID = 0x00000002; // cfgmgr32.h numbering, not setupapi's
    private const uint FILE_MAP_READ = 0x0004;

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern IntPtr OpenFileMappingW(uint dwDesiredAccess, bool bInheritHandle, string lpName);

    // DEVPKEY_Device_InstanceId {78c34fc8-104a-4aca-9ea4-524d52996e57} pid 256
    static DEVPROPKEY DEVPKEY_Device_InstanceId = new()
    {
        fmtid = new Guid("78c34fc8-104a-4aca-9ea4-524d52996e57"),
        pid = 256,
    };

    [StructLayout(LayoutKind.Sequential)]
    struct DEVPROPKEY { public Guid fmtid; public uint pid; }

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    static extern int CM_Get_Device_Interface_PropertyW(string pszDeviceInterface,
        ref DEVPROPKEY PropertyKey, ref uint PropertyType, byte[]? PropertyBuffer,
        ref uint PropertyBufferSize, uint ulFlags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    static extern int CM_Locate_DevNodeW(out uint pdnDevInst, string pDeviceID, uint ulFlags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    static extern int CM_Get_DevNode_Registry_PropertyW(uint dnDevInst, uint ulProperty,
        ref uint pulRegDataType, byte[]? Buffer, ref uint pulLength, uint ulFlags);

    [DllImport("cfgmgr32.dll")]
    static extern int CM_Get_Parent(out uint pdnDevInst, uint dnDevInst, uint ulFlags);

    /// <summary>Name of another program that holds machine-wide HIDMaestro
    /// state, or null when this probe has the sections to itself.</summary>
    static string? FindLiveSdkConsumer()
    {
        // Signal 1: a program a live owner record names, or one with a 1.x
        // HIDMaestro.Core.dll loaded (probe_common\SdkConsumers.cs). A
        // process that only loaded a 2.x SDK writes nothing machine-wide.
        if (SdkConsumers.Find() is { } loaded) return loaded;

        // Signal 2: the contended resource itself. The named input sections
        // are what a second consumer's controllers write through, so their
        // existence is the condition that actually breaks this probe. Both
        // proxies for it are unreliable: module enumeration is
        // timing-dependent and can be refused outright, and looking for
        // HIDMAESTRO devnodes cannot see a consumer running a COMPOSITE
        // persona, which by design carries no such token anywhere (#42).
        // Opening the section is exact, needs no permissions beyond what
        // this probe already has, and creates nothing.
        for (int i = 0; i < 16; i++)
        {
            IntPtr h = OpenFileMappingW(FILE_MAP_READ, false, $@"Global\HIDMaestroInput{i}");
            if (h != IntPtr.Zero)
            {
                CloseHandle(h);
                return $"another SDK consumer (Global\\HIDMaestroInput{i} is already mapped)";
            }
        }
        return null;
    }


    /// <summary>Ground truth for the input path: create the Deck persona,
    /// submit a known stick deflection with no buttons, and read the frame
    /// back off the real HID stack.</summary>
    static int DumpWire()
    {
        Console.WriteLine("=== Valve persona wire dump (sticks only, no buttons) ===");
        using var ctx = new HMContext();
        ctx.LoadDefaultProfiles();
        var prof = ctx.GetProfile("steam-deck-composite");
        if (prof == null) { Console.WriteLine("FAIL: profile missing"); return 1; }

        using var c = ctx.CreateController(prof);
        string? hidPath = null;
        for (int i = 0; i < 100 && hidPath == null; i++)
        {
            Thread.Sleep(100);
            hidPath = FindHidDevicePath(0x28DE, 0x1205);
        }
        Console.WriteLine($"  hid path: {(hidPath ?? "NOT FOUND")}");
        if (hidPath == null) return 1;

        // Left stick hard left, right stick hard up. No buttons at all.
        var state = new HMGamepadState
        {
            Buttons = 0,
            Axes = new System.Collections.Generic.Dictionary<HMAxis, float>
            {
                [HMAxis.X] = 0.0f, [HMAxis.Y] = 0.5f,
                [HMAxis.Z] = 0.5f, [HMAxis.Rz] = 0.0f,
            },
        };
        for (int i = 0; i < 5; i++) { c.SubmitState(state); Thread.Sleep(40); }

        // No report id in this descriptor, so Windows reports
        // InputReportByteLength = 64 data + 1 leading zero byte. Reading 64
        // makes ReadFile fail with a short-buffer error and look like silence.
        // Exactly what HIDMaestroTest's park path builds. If this centers,
        // the harness never sends sticks no matter what the SDK does.
        var parkAxes = HMGamepadStateHelpers.StandardAxes(
            c.Profile, leftStickX: 0.0f, leftStickY: 0.5f);
        Console.WriteLine($"  StandardAxes entries: {parkAxes.Count} -> "
            + string.Join(", ", parkAxes.Select(kv => $"{kv.Key}={kv.Value:0.##}")));
        var parkState = new HMGamepadState { Axes = parkAxes };
        for (int i = 0; i < 6; i++) { c.SubmitState(parkState); Thread.Sleep(30); }
        var pf = ReadOneInterruptReport(hidPath, 65, c, parkState);
        if (pf != null)
        {
            var f2 = pf[0] == 0 ? pf[1..] : pf;
            short plx = (short)(f2[48] | (f2[49] << 8));
            Console.WriteLine($"  park-path lsx = {plx}  (want -32767)");
            Console.WriteLine(plx <= -32000 ? "  PARK PATH OK" : "  PARK PATH CENTERED");
        }

        // Steam reads in a loop. One frame followed by silence looks
        // identical to a live device that never moves, so count how many
        // distinct frames actually arrive over a window.
        StreamCheck(hidPath, c);

        var raw = ReadOneInterruptReport(hidPath, 65, c, state);
        if (raw == null) { Console.WriteLine("FAIL: no interrupt report"); return 1; }
        Console.WriteLine("  raw(65): " + BitConverter.ToString(raw).Replace("-", " ").ToLowerInvariant());
        // Strip the leading report-id byte the HID stack prepends.
        var frame = raw[0] == 0x00 ? raw[1..] : raw;

        Console.WriteLine("  frame: " + BitConverter.ToString(frame).Replace("-", " ").ToLowerInvariant());
        short lsx = (short)(frame[48] | (frame[49] << 8));
        short lsy = (short)(frame[50] | (frame[51] << 8));
        short rsx = (short)(frame[52] | (frame[53] << 8));
        short rsy = (short)(frame[54] | (frame[55] << 8));
        Console.WriteLine($"  header      : {frame[0]:X2} {frame[1]:X2} {frame[2]:X2} {frame[3]:X2}  (want 01 00 09 40)");
        Console.WriteLine($"  packetNum   : {BitConverter.ToUInt32(frame, 4)}");
        Console.WriteLine($"  buttons@8   : 0x{BitConverter.ToUInt64(frame, 8):X16}  (want 0)");
        Console.WriteLine($"  sticks      : lsx={lsx} lsy={lsy} rsx={rsx} rsy={rsy}  (want lsx=-32767, rsy=+32767)");
        bool ok = frame[0] == 0x01 && frame[2] == 0x09 && lsx <= -32000 && rsy >= 32000;
        Console.WriteLine(ok ? "\n  WIRE OK: sticks are on the wire"
                             : "\n  WIRE BAD: sticks are not reaching the wire");
        return ok ? 0 : 1;
    }


    /// <summary>How many interrupt reports arrive over a second, and do
    /// their packet numbers advance? A single frame then silence is the
    /// failure that reads as "recognized but never moves".</summary>
    static void StreamCheck(string hidPath, HMController c)
    {
        using var reader = new BoundedHidReader(hidPath, 65);
        if (!reader.IsOpen) { Console.WriteLine("  stream: cannot open"); return; }
        using var stop = new ManualResetEventSlim(false);
        int n = 0;
        var pump = new Thread(() =>
        {
            float t = 0f;
            try
            {
                while (!stop.IsSet)
                {
                    t += 0.02f; if (t > 1f) t = 0f;
                    c.SubmitState(new HMGamepadState
                    {
                        Buttons = 0,
                        Axes = new System.Collections.Generic.Dictionary<HMAxis, float>
                        { [HMAxis.X] = t, [HMAxis.Y] = 0.5f, [HMAxis.Z] = 0.5f, [HMAxis.Rz] = 0.5f },
                    });
                    stop.Wait(4);
                }
            }
            catch (ObjectDisposedException) { }
        }) { IsBackground = true };
        pump.Start();
        try
        {
            uint first = 0, last = 0;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < 1000)
            {
                // Each read waits only for what is left of the second.
                var buf = reader.Read((int)Math.Max(1, 1000 - sw.ElapsedMilliseconds));
                if (buf == null || buf.Length < 9) break;
                uint pn = BitConverter.ToUInt32(buf, 5);   // +1 for the stripped report id
                if (n == 0) first = pn;
                last = pn; n++;
            }
            Console.WriteLine($"  stream: {n} reports in 1 s, packetNum {first} -> {last}");
            Console.WriteLine(n > 50 ? "  STREAM OK: continuous" : "  STREAM STALLED: not a live stream");
        }
        finally { stop.Set(); Thread.Sleep(50); }
    }


    [DllImport("hid.dll")] [return: MarshalAs(UnmanagedType.U1)] static extern bool HidD_GetPreparsedData(IntPtr h, out IntPtr pp);
    [DllImport("hid.dll")] [return: MarshalAs(UnmanagedType.U1)] static extern bool HidD_FreePreparsedData(IntPtr pp);
    [DllImport("hid.dll")] static extern int  HidP_GetCaps(IntPtr pp, byte[] caps);
    [DllImport("hid.dll")] [return: MarshalAs(UnmanagedType.U1)] static extern bool HidD_GetManufacturerString(IntPtr h, byte[] b, int len);
    [DllImport("hid.dll")] [return: MarshalAs(UnmanagedType.U1)] static extern bool HidD_GetProductString(IntPtr h, byte[] b, int len);
    [DllImport("hid.dll")] [return: MarshalAs(UnmanagedType.U1)] static extern bool HidD_GetSerialNumberString(IntPtr h, byte[] b, int len);

    /// <summary>Exactly the calls hidapi makes while enumerating, in order.
    /// hidapi skips a device the moment one of them fails, and a skipped
    /// device is invisible to every consumer built on it.</summary>
    static int HidCaps()
    {
        Console.WriteLine("=== HID capability probe (the hidapi enumeration path) ===");
        using var ctx = new HMContext();
        ctx.LoadDefaultProfiles();
        var prof = ctx.GetProfile("steam-deck-composite");
        if (prof == null) { Console.WriteLine("FAIL: no profile"); return 1; }
        using var c = ctx.CreateController(prof);

        string? path = null;
        for (int i = 0; i < 150 && path == null; i++) { Thread.Sleep(100); path = FindHidDevicePath(0x28DE, 0x1205); }
        Console.WriteLine("  path: " + (path ?? "NOT FOUND"));
        if (path == null) return 1;

        IntPtr h = OpenPath(path);
        Console.WriteLine($"  CreateFile(rw)          : {(h != INVALID_HANDLE_VALUE ? "OK" : "FAIL " + Marshal.GetLastWin32Error())}");
        if (h == INVALID_HANDLE_VALUE) return 1;
        try
        {
            var buf = new byte[512];
            Console.WriteLine($"  HidD_GetManufacturerString: {HidD_GetManufacturerString(h, buf, buf.Length)}");
            Console.WriteLine($"  HidD_GetProductString     : {HidD_GetProductString(h, buf, buf.Length)}");
            Console.WriteLine($"  HidD_GetSerialNumberString: {HidD_GetSerialNumberString(h, buf, buf.Length)}");

            bool gotPp = HidD_GetPreparsedData(h, out IntPtr pp);
            Console.WriteLine($"  HidD_GetPreparsedData     : {gotPp}" + (gotPp ? "" : $" (err {Marshal.GetLastWin32Error()})"));
            if (!gotPp) { Console.WriteLine("  ROOT CAUSE: hidapi skips this device here."); return 1; }
            var caps = new byte[64];
            int st = HidP_GetCaps(pp, caps);
            ushort usage = BitConverter.ToUInt16(caps, 0);
            ushort usagePage = BitConverter.ToUInt16(caps, 2);
            ushort inLen = BitConverter.ToUInt16(caps, 4);
            ushort outLen = BitConverter.ToUInt16(caps, 6);
            ushort featLen = BitConverter.ToUInt16(caps, 8);
            Console.WriteLine($"  HidP_GetCaps              : 0x{st:X8} {(st == 0x00110000 ? "(HIDP_STATUS_SUCCESS)" : "")}");
            Console.WriteLine($"    usage 0x{usage:X4} usagePage 0x{usagePage:X4}");
            Console.WriteLine($"    InputReportByteLength   {inLen}   (want 65)");
            Console.WriteLine($"    OutputReportByteLength  {outLen}");
            Console.WriteLine($"    FeatureReportByteLength {featLen}  (want 65)");
            HidD_FreePreparsedData(pp);
            return st == 0x00110000 ? 0 : 1;
        }
        finally { CloseHandle(h); }
    }

    static byte[]? ReadOneInterruptReport(string path, int reportLen, HMController c, in HMGamepadState state)
    {
        using var reader = new BoundedHidReader(path, reportLen);
        if (!reader.IsOpen) return null;
        // The battery's HIDMAESTRO_TIMEOUT_SCALE stretches the bound on a
        // slower or loaded machine.
        double scale = double.TryParse(Environment.GetEnvironmentVariable("HIDMAESTRO_TIMEOUT_SCALE"),
                           System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double sc) && sc >= 1 ? sc : 1;
        {
            // Prime fresh frames so a parked read completes promptly. The
            // pump must stop before this method returns: letting it outlive
            // the read means it can still be calling SubmitState while the
            // controller is being disposed, which throws
            // ObjectDisposedException on a background thread and takes the
            // process down after every check has already passed.
            using var stop = new ManualResetEventSlim(false);
            // Pump the state the CALLER asked for. This used to build its
            // own and silently ignore the parameter, so any caller checking
            // a different state was reading someone else's frame.
            var pumped = state;
            var pump = new Thread(() =>
            {
                var s = pumped;
                try
                {
                    while (!stop.IsSet) { c.SubmitState(s); stop.Wait(20); }
                }
                catch (ObjectDisposedException) { /* controller went away first */ }
            }) { IsBackground = true };
            pump.Start();
            try
            {
                // Read until the submitted state shows up rather than
                // asserting on the first report. The interrupt endpoint is a
                // stream: a report captured before SubmitState can already be
                // queued in the HID stack, so the first ReadFile legitimately
                // returns the previous neutral frame (lsx=128) and the check
                // fails intermittently on timing alone. A real consumer reads
                // until it sees the state it expects, which is what this does,
                // bounded so a genuinely dead endpoint still fails fast: each
                // read waits only for the time left (BoundedHidReader).
                byte[]? last = null;
                var deadline = DateTime.UtcNow.AddSeconds(3 * scale);
                while (true)
                {
                    int left = (int)(deadline - DateTime.UtcNow).TotalMilliseconds;
                    if (left <= 0) break;
                    var report = reader.Read(left);
                    if (report == null) break;
                    last = report;
                    if (last[0] == 0x01 && last[1] == 255) return last;
                }
                return last; // never matched: hand back the last frame seen so the failure names it
            }
            finally
            {
                stop.Set();
                pump.Join(2000);
            }
        }
    }

    static byte[]? GetCurrentInputReport(string path, int reportLen, byte reportId)
    {
        IntPtr fh = OpenPath(path);
        if (fh == INVALID_HANDLE_VALUE) return null;
        try
        {
            var buf = new byte[reportLen];
            buf[0] = reportId;
            return HidD_GetInputReport(fh, buf, buf.Length) ? buf : null;
        }
        finally { CloseHandle(fh); }
    }

    static IntPtr OpenPath(string path)
        => CreateFileW(path, GENERIC_READ | GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE,
                       IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);

    static string? FindHidDevicePath(ushort vid, ushort pid)
    {
        // HIDD_ATTRIBUTES alone is not enough to identify our interface. A
        // real Sony pad paired over Bluetooth reports the identical VID and
        // PID, and enumerates as
        //   hid#{00001124-0000-1000-8000-00805f9b34fb}_vid&0002054c_pid&0ce6#...
        // under the Bluetooth HID service UUID. Whichever device Windows
        // returns first wins, so with a real pad connected this happily
        // returned the user's controller: GET_REPORT read its idle state,
        // ReadFile and SetOutputReport failed against a transport that never
        // carried our reports, and the post-dispose check found it still
        // present and called that a leak. The composite's interface uses USB
        // device-interface naming (hid#vid_054c&pid_0ce6&mi_03#...), which
        // the Bluetooth form never matches.
        //
        // Excluding the Bluetooth form is NOT enough. A real DualSense on a
        // USB cable enumerates under exactly the same usbForm as the
        // persona, so on a machine with one plugged in this returned the
        // user's hardware again and every check downstream read as a
        // failure: the post-dispose and post-sweep checks found "our" device
        // still present, because it was never ours. The reporter had a pad
        // wired for the #43 capture, which is precisely when the gate has to
        // stay honest.
        //
        // The discriminator that holds on both transports is ancestry. A
        // persona sits behind the emulated host controller carrying
        // ROOT\HIDMAESTRO_UDE (v1.4.3); a real pad, wired or Bluetooth,
        // hangs off a physical root hub on the PCI xHCI controller and has
        // no such ancestor at any depth. Match on that rather than on the
        // name, so no amount of real Sony hardware can be mistaken for ours.
        string usbForm = $"vid_{vid:x4}&pid_{pid:x4}";
        HidD_GetHidGuid(out Guid hidGuid);
        IntPtr h = SetupDiGetClassDevsW(ref hidGuid, IntPtr.Zero, IntPtr.Zero, DIGCF_PRESENT | DIGCF_DEVICEINTERFACE);
        if (h == INVALID_HANDLE_VALUE) return null;
        try
        {
            for (uint i = 0; ; i++)
            {
                var data = new SP_DEVICE_INTERFACE_DATA { cbSize = Marshal.SizeOf<SP_DEVICE_INTERFACE_DATA>() };
                if (!SetupDiEnumDeviceInterfaces(h, IntPtr.Zero, ref hidGuid, i, ref data)) break;
                SetupDiGetDeviceInterfaceDetailW(h, ref data, IntPtr.Zero, 0, out uint required, IntPtr.Zero);
                IntPtr buf = Marshal.AllocHGlobal((int)required);
                try
                {
                    Marshal.WriteInt32(buf, IntPtr.Size == 8 ? 8 : 6);
                    if (!SetupDiGetDeviceInterfaceDetailW(h, ref data, buf, required, IntPtr.Zero, IntPtr.Zero)) continue;
                    string path = Marshal.PtrToStringUni(IntPtr.Add(buf, 4))!;
                    if (path.IndexOf(usbForm, StringComparison.OrdinalIgnoreCase) < 0) continue;
                    IntPtr fh = OpenPath(path);
                    if (fh == INVALID_HANDLE_VALUE) continue;
                    try
                    {
                        var attr = new HIDD_ATTRIBUTES { Size = Marshal.SizeOf<HIDD_ATTRIBUTES>() };
                        if (HidD_GetAttributes(fh, ref attr) && attr.VendorID == vid && attr.ProductID == pid
                            && HidMaestroAncestorDepth(path) >= 0)
                            return path;
                    }
                    finally { CloseHandle(fh); }
                }
                finally { Marshal.FreeHGlobal(buf); }
            }
        }
        finally { SetupDiDestroyDeviceInfoList(h); }
        return null;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct HIDD_ATTRIBUTES { public int Size; public ushort VendorID; public ushort ProductID; public ushort VersionNumber; }

    [StructLayout(LayoutKind.Sequential)]
    struct SP_DEVICE_INTERFACE_DATA { public int cbSize; public Guid InterfaceClassGuid; public uint Flags; public IntPtr Reserved; }

    const uint DIGCF_PRESENT = 0x02;
    const uint DIGCF_DEVICEINTERFACE = 0x10;
    const uint GENERIC_READ = 0x80000000;
    const uint GENERIC_WRITE = 0x40000000;
    const uint FILE_SHARE_READ = 0x01;
    const uint FILE_SHARE_WRITE = 0x02;
    const uint OPEN_EXISTING = 3;
    static readonly IntPtr INVALID_HANDLE_VALUE = new(-1);

    [DllImport("hid.dll")] static extern void HidD_GetHidGuid(out Guid guid);
    [DllImport("hid.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.U1)] static extern bool HidD_GetAttributes(IntPtr h, ref HIDD_ATTRIBUTES attr);
    [DllImport("hid.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.U1)] static extern bool HidD_GetInputReport(IntPtr h, byte[] buf, int len);
    [DllImport("hid.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.U1)] static extern bool HidD_SetOutputReport(IntPtr h, byte[] buf, int len);
    [DllImport("hid.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.U1)] static extern bool HidD_GetFeature(IntPtr h, byte[] buf, int len);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr SetupDiGetClassDevsW(ref Guid classGuid, IntPtr enumerator, IntPtr hwnd, uint flags);
    [DllImport("setupapi.dll", SetLastError = true)]
    static extern bool SetupDiEnumDeviceInterfaces(IntPtr h, IntPtr devInfoData, ref Guid classGuid, uint memberIndex, ref SP_DEVICE_INTERFACE_DATA data);
    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool SetupDiGetDeviceInterfaceDetailW(IntPtr h, ref SP_DEVICE_INTERFACE_DATA data, IntPtr detail, uint detailSize, out uint required, IntPtr devInfoData);
    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool SetupDiGetDeviceInterfaceDetailW(IntPtr h, ref SP_DEVICE_INTERFACE_DATA data, IntPtr detail, uint detailSize, IntPtr required, IntPtr devInfoData);
    [DllImport("setupapi.dll", SetLastError = true)] static extern bool SetupDiDestroyDeviceInfoList(IntPtr h);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern IntPtr CreateFileW(string fn, uint access, uint share, IntPtr sec, uint creation, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool ReadFile(IntPtr h, byte[] buf, int len, out int read, IntPtr overlapped);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool DeviceIoControl(IntPtr h, uint code, byte[] input, int inputLen, byte[] output, int outputLen, out int written, IntPtr overlapped);
}
