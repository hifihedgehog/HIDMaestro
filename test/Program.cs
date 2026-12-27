using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;
using HIDMaestro;
using HIDMaestro.Internal;

namespace HIDMaestroTest;

/// <summary>
/// Thin SDK consumer / test client for the HIDMaestro SDK.
///
/// This test app is intentionally minimal: it only exercises the public
/// HIDMaestro SDK surface (HMContext, HMController, HMGamepadState). Anything
/// that needs raw HID handles, shared memory, or device-node bookkeeping
/// belongs INSIDE the SDK, not here.
///
/// Commands:
///   HIDMaestroTest emulate &lt;id&gt; [id ...]   Create N virtual controllers + send test pattern
///   HIDMaestroTest list                    List all controller profiles
///   HIDMaestroTest search &lt;query&gt;          Search profiles by name/vendor
///   HIDMaestroTest info &lt;id&gt;               Show profile details
///   HIDMaestroTest cleanup                 Remove all HIDMaestro virtual devices
///   HIDMaestroTest sdk-demo [id]           Minimal SDK consumer demo (5s)
/// </summary>
partial class Program
{
    // ── Elevation plumbing ──

    static bool IsElevated()
    {
        using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
        var principal = new System.Security.Principal.WindowsPrincipal(identity);
        return principal.IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
    }

    static int RelaunchElevated(string[] args)
    {
        string exe = Environment.ProcessPath ?? Process.GetCurrentProcess().MainModule!.FileName;
        var psi = new ProcessStartInfo
        {
            FileName = exe,
            Arguments = string.Join(" ", args),
            UseShellExecute = true,
            Verb = "runas"
        };
        try
        {
            using var proc = Process.Start(psi);
            proc?.WaitForExit();
            return proc?.ExitCode ?? 1;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            Console.Error.WriteLine("ERROR: Elevation denied. This command requires administrator privileges.");
            return 1;
        }
    }

    static int Error(string msg) { Console.Error.WriteLine($"ERROR: {msg}"); return 1; }

    // ── Main ──

    // The backend every context of this run is built with (--backend). Auto,
    // the default, is what a program that names none gets. Umdf2 and Usbip
    // are the context's own request, so a create, InstallDriver and
    // IsDriverInstalled answer for that backend.
    static HMBackend s_backend = HMBackend.Auto;

    // --backend auto|umdf2|usbip, taken out of the arguments wherever it
    // stands. Returns false with a message for a value outside the three.
    static bool TakeBackendOption(ref string[] args)
    {
        for (int i = 0; i < args.Length; i++)
        {
            if (!args[i].Equals("--backend", StringComparison.OrdinalIgnoreCase)) continue;
            if (i + 1 >= args.Length) { Error("--backend needs auto, umdf2 or usbip"); return false; }
            switch (args[i + 1].ToLowerInvariant())
            {
                case "auto": s_backend = HMBackend.Auto; break;
                case "umdf2": s_backend = HMBackend.Umdf2; break;
                case "usbip": s_backend = HMBackend.Usbip; break;
                default: Error($"--backend {args[i + 1]}: the backend is auto, umdf2 or usbip"); return false;
            }
            int at = i;
            args = args.Where((_, idx) => idx != at && idx != at + 1).ToArray();
            i = -1;
        }
        return true;
    }

    static int Main(string[] args)
    {
        Console.WriteLine("=== HIDMaestro Test Client ===\n");
        if (!TakeBackendOption(ref args)) return 1;

        // Read-only introspection commands run fine without admin. Everything
        // else needs SeLoadDriverPrivilege for device create / driver install /
        // registry cleanup.
        bool readOnlyCmd = args.Length > 0 && args[0].ToLowerInvariant() is
            "list" or "search" or "info" or
            "build-descriptor" or "extract-profile" or
            "probe-xusb" or "xusb-vibrate" or "verify-payload" or
            "make-custom-profile" or  // pure file-IO + descriptor synthesis, no PnP
            "backend";  // the backend each profile resolves to, no device

        // sdl-list creates its own controllers and refuses on its own without
        // elevation, so a batch run never meets an elevation prompt. It stops
        // no other process and purges nothing it did not create.
        if (args.Length > 0 && args[0].ToLowerInvariant() == "sdl-list") readOnlyCmd = true;

        // Single-instance: kill any other HIDMaestroTest processes: but NEVER for
        // read-only probes, which must coexist with a running emulate.
        if (!readOnlyCmd)
        {
            int myPid = Environment.ProcessId;
            foreach (var proc in Process.GetProcessesByName("HIDMaestroTest"))
            {
                if (proc.Id != myPid)
                {
                    try { proc.Kill(); proc.WaitForExit(3000); } catch { }
                }
            }
        }

        if (!readOnlyCmd && !IsElevated())
        {
            Console.WriteLine("  Requesting elevation (admin required)...\n");
            return RelaunchElevated(args);
        }

        // Safety net: always purge devices on exit so testing leaves no trace.
        // Skip for read-only commands since that path needs admin for the
        // registry cleanup it performs. Also skip the ProcessExit handler
        // under HIDMAESTRO_QUIET=1 (regression battery): the per-scenario
        // cleanup already disposed every controller via HMContext.Dispose,
        // and re-running RemoveAllVirtualControllers from ProcessExit adds
        // 5–20 s of redundant DifRemoveDevice work that delays the test
        // process exit and trips the harness's Wait-CascadeSettle window.
        bool quietMode = Environment.GetEnvironmentVariable("HIDMAESTRO_QUIET") == "1";
        if (!readOnlyCmd)
        {
            // preserveInstall: evict devices/orphans but keep the installed
            // driver package + manifest hash. The 2026-07-21 perf audit found
            // the full nuke here forced InstallDriver's ~1.6 s full deploy on
            // EVERY test-app launch; the same-version fast path (~60 ms)
            // never got to run. The explicit `cleanup` command remains the
            // uninstall-grade full nuke.
            if (!quietMode)
            {
                AppDomain.CurrentDomain.ProcessExit += (_, _) =>
                {
                    try { HMContext.RemoveAllVirtualControllers(preserveInstall: true); } catch { }
                };
            }
            try { HMContext.RemoveAllVirtualControllers(preserveInstall: true); } catch { }
        }

        if (args.Length == 0)
        {
            Console.WriteLine("Usage:");
            Console.WriteLine("  HIDMaestroTest emulate <id> [id ...]   Create virtual controller(s) + test pattern");
            Console.WriteLine("  HIDMaestroTest emulate --no-navigation <id> [id ...]");
            Console.WriteLine("                                        The same with a pattern no window acts on");
            Console.WriteLine("  HIDMaestroTest custom                  Demo custom controllers (16-btn DualSense + flight stick)");
        Console.WriteLine("  HIDMaestroTest list                    List all controller profiles");
            Console.WriteLine("  HIDMaestroTest search <query>          Search profiles by name/vendor");
            Console.WriteLine("  HIDMaestroTest info <id>               Show profile details");
            Console.WriteLine("  HIDMaestroTest cleanup                 Remove all HIDMaestro virtual devices");
            Console.WriteLine("  HIDMaestroTest cleanup --keep-install  The same, with the installed driver packages kept");
            Console.WriteLine("  HIDMaestroTest sdk-demo [id]           Minimal SDK consumer demo (5s)");
            Console.WriteLine("  HIDMaestroTest latency [id] [iters]    Measure input latency (SubmitState -> XInput)");
            Console.WriteLine("  HIDMaestroTest oem set <vid> <pid> <label>");
            Console.WriteLine("  HIDMaestroTest oem clear <vid> <pid>");
            Console.WriteLine("  HIDMaestroTest oem recover             Restore overrides left by a crashed consumer");
            Console.WriteLine("  HIDMaestroTest oem list                Show currently-tracked overrides");
            Console.WriteLine("  HIDMaestroTest build-descriptor        Inspect HidDescriptorBuilder output (read-only)");
            Console.WriteLine("  HIDMaestroTest extract-profile         List connected HID devices (read-only)");
            Console.WriteLine("  HIDMaestroTest extract-profile <vid> <pid>");
            Console.WriteLine("                                        Emit HIDMaestro profile JSON for the device");
            Console.WriteLine("  HIDMaestroTest emulate-file <path>    Create a virtual from a profile JSON on disk");
            Console.WriteLine("  HIDMaestroTest make-custom-profile <out-dir> [id] [vid-hex] [pid-hex]");
            Console.WriteLine("                                        Write a sample custom profile JSON (read-only)");
            Console.WriteLine("  HIDMaestroTest probe-xusb             Probe live xinputhid XUSB IOCTL codes (read-only)");
            Console.WriteLine("  HIDMaestroTest probe-xusb --record <out-dir> <profile-id>");
            Console.WriteLine("                                        Record the HIDMaestro companion's answers (read-only)");
            Console.WriteLine("  HIDMaestroTest verify-payload <HIDMaestro.Core.dll> <build-dir>");
            Console.WriteLine("                                        Compare an SDK build's driver with the build directory (read-only)");
            Console.WriteLine("  HIDMaestroTest sdl-list <out-dir> <SDL3.dll> <id>...");
            Console.WriteLine("                                        Record SDL 3.4.18's joystick list per profile");
            Console.WriteLine("  HIDMaestroTest xusb-vibrate <index> [hex9]");
            Console.WriteLine("                                        Send an XUSB rumble to an XInput slot (read-only)");
            Console.WriteLine("  HIDMaestroTest issue6-repro           Reproduce the issue #6 PID-FFB coalescing case");
            Console.WriteLine("  HIDMaestroTest backend [--profile-dir <path>] [id ...]");
            Console.WriteLine("                                        The backend Auto picks here, the override, and each id's backend");
            Console.WriteLine("\n  --backend auto|umdf2|usbip, anywhere on the line, builds every context with that");
            Console.WriteLine("  backend. Auto, the default, is what a program that names none gets.");
            Console.WriteLine("\nMust run elevated.");
            return 1;
        }

        return args[0].ToLower() switch
        {
            "emulate"  => Emulate(args.Skip(1).ToArray()),
            "custom"   => EmulateCustom(),
            "list"     => ListProfiles(),
            "search"   => SearchProfiles(args.Length > 1 ? args[1] : ""),
            "info"     => ShowProfile(args.Length > 1 ? args[1] : ""),
            "cleanup"  => RunCleanup(args.Skip(1).ToArray()),
            "sdk-demo" => SdkDemo(args.Skip(1).ToArray()),
            "oem"      => OemCommand(args.Skip(1).ToArray()),
            "build-descriptor" => BuildDescriptorCommand(args.Skip(1).ToArray()),
            "issue6-repro" => Issue6ReproCommand(),
            "extract-profile" => ExtractProfileCommand(args.Skip(1).ToArray()),
            "emulate-file" => EmulateFileCommand(args.Skip(1).ToArray()),
            "make-custom-profile" => MakeCustomProfile(args.Skip(1).ToArray()),
            "probe-xusb" => ProbeXusb(args.Skip(1).ToArray()),
            "xusb-vibrate" => XusbVibrate(args.Skip(1).ToArray()),
            "verify-payload" => VerifyPayload(args.Skip(1).ToArray()),
            "sdl-list" => SdlList(args.Skip(1).ToArray()),
            "latency"  => LatencyBench(args.Skip(1).ToArray()),
            "backend"  => BackendCommand(args.Skip(1).ToArray()),
            _          => Error($"Unknown command: {args[0]}")
        };
    }

    // ── emulate ──
    //
    // Per-controller pattern threads + per-controller cancellation tokens so
    // individual controllers can be disposed/replaced live without disturbing
    // the others. Output passthrough is wired via HMController.OutputReceived
    //: every rumble/haptic/FFB packet from any host app is decoded and
    // printed to the console with profile context, so the host→virtual
    // direction can be verified end-to-end without launching a real game.

    sealed class RunningController
    {
        public HMController Ctrl = default!;
        public CancellationTokenSource Cts = new();
        public Thread? Thread;
        // True = pattern thread is suspended (idle test). The thread spins
        // on a long Sleep instead of submitting frames so we can measure
        // the driver's true idle CPU cost (should be ~0% with event-driven
        // IPC; was a busy-polled core per controller before the fix).
        public volatile bool Paused;
        // -1 = not in mark mode. >=0 = pattern thread submits a STATIC frame
        // holding only HMButton bit (1 << MarkButton), so the browser-order
        // diagnostic can read pad.buttons[MarkButton].pressed to find which
        // creation-order controller maps to which Chromium gamepad index.
        // Buttons are integer-indexed in the Chromium Standard Gamepad mapping
        // (buttons[0]=A, [1]=B, [2]=X, [3]=Y, [4]=LB, [5]=RB) so we get an
        // unambiguous fingerprint with no float-comparison ambiguity.
        public volatile int MarkButton = -1;
        // 'park' mode: hold the LEFT stick at literal (ParkX, ParkY) values
        // in the [-1..+1] range and submit a static frame. Used by the
        // Cemu-style SDL2 readback diagnostic: we can park at known
        // positions and verify SDL_GameControllerGetAxis returns the
        // expected value at each. Sentinel float.NaN = not in park mode.
        public float ParkX = float.NaN;
        public float ParkY = float.NaN;
    }

    static int Emulate(string[] profileIds)
    {
        // Optional --paused-at-zero flag: every pattern thread starts in
        // park mode at (0, 0). Useful when a downstream consumer (Cemu's
        // input config dialog, Citron, anything that auto-calibrates the
        // resting stick position on first poll) needs to see the controller
        // sitting still at center before the time-varying circle pattern
        // kicks in. After observing zero, send 'park off' over stdin to
        // start the circle.
        bool startPaused = profileIds.Contains("--paused-at-zero");
        bool startMarked = profileIds.Contains("--mark");
        // --no-navigation: the standing pattern moves the right stick and the
        // triggers inside their dead zones and presses nothing (see
        // NavigationFreeState). The regression battery runs with it.
        s_noNavigation = profileIds.Contains("--no-navigation");
        // --rate-hz N : override the per-virtual SubmitState rate (default 250 Hz,
        // which comes from the pattern thread's Thread.Sleep(4)). PadForge polls
        // at 1 kHz; issue #3 uses 1 kHz and 125 Hz for saturation-rate tests.
        int rateHz = 250;
        // --profile-dir <path> : load additional profile JSONs from a directory
        // alongside the embedded catalog. Used by the regression battery to
        // author PadForge-style custom profiles (BEEF:F000 etc.) and reference
        // them by ID in stdin swap commands. Must come before the profile-ID
        // arguments. Multiple --profile-dir flags allowed.
        var extraProfileDirs = new List<string>();
        // --identity-prefix <p> : give slot i the identity key "<p>:<i>"
        // (issue #60) instead of the default index key. Live swaps keep
        // the slot's key. Used by the identity battery to prove that a
        // consumer-chosen key, not the index, is what the device paths
        // follow.
        string? identityPrefix = null;
        for (int i = 0; i < profileIds.Length; i++)
        {
            if (profileIds[i] == "--identity-prefix" && i + 1 < profileIds.Length)
            {
                identityPrefix = profileIds[i + 1];
                profileIds = profileIds.Where((_, idx) => idx != i && idx != i + 1).ToArray();
                i = -1;
                continue;
            }
            if (profileIds[i] == "--rate-hz" && i + 1 < profileIds.Length
                && int.TryParse(profileIds[i + 1], out int r) && r > 0 && r <= 4000)
            {
                rateHz = r;
                profileIds = profileIds.Where((_, idx) => idx != i && idx != i + 1).ToArray();
                i = -1; // restart scan since indices shifted
                continue;
            }
            if (profileIds[i] == "--profile-dir" && i + 1 < profileIds.Length)
            {
                extraProfileDirs.Add(profileIds[i + 1]);
                profileIds = profileIds.Where((_, idx) => idx != i && idx != i + 1).ToArray();
                i = -1; // restart scan since indices shifted
                continue;
            }
        }
        profileIds = profileIds.Where(p => p != "--paused-at-zero" && p != "--mark" && p != "--no-navigation").ToArray();
        if (profileIds.Length == 0)
            return Error("Usage: HIDMaestroTest emulate [--paused-at-zero] [--mark] [--no-navigation] [--rate-hz N] [--identity-prefix <p>] [--profile-dir <path>]... <profile-id> [profile-id ...]");
        // Under HIDMAESTRO_QUIET=1 (regression battery), the stdout pipe is
        // not drained by the harness between Send-Cmd calls. Per-controller
        // setup output (Loaded N profiles / Creating controller / ->created
        // in N ms / Phase 1 total / etc.) plus the help text accumulates
        // ~2-4 KB by the time the stdin loop starts: the next
        // Console.WriteLine then blocks on the full pipe and the test
        // process hangs forever waiting on a buffer that never drains.
        // Redirect all chatter to TextWriter.Null. Keep the original stdout
        // around for the post-command [ACK] marker that the harness blocks
        // on, so command-completion signaling still works.
        var s_origConsoleOut = Console.Out;
        s_slotOut = s_origConsoleOut;
        if (Environment.GetEnvironmentVariable("HIDMAESTRO_QUIET") == "1")
        {
            Console.SetOut(System.IO.TextWriter.Null);
        }
        Console.WriteLine($"  Submission rate: {rateHz} Hz (~{1000 / rateHz} ms/frame)");

        using var ctx = new HMContext(s_backend);
        int loaded = ctx.LoadDefaultProfiles();
        Console.WriteLine($"  Loaded {loaded} profiles (embedded)");
        foreach (var dir in extraProfileDirs)
        {
            int extra = ctx.LoadProfilesFromDirectory(dir);
            Console.WriteLine($"  Loaded {extra} extra profile(s) from {dir}");
        }

        Console.Write("  Installing driver... ");
        try { ctx.InstallDriver(); }
        catch (Exception ex) { return ReportError($"InstallDriver for the {ctx.Backend} backend", ex); }
        Console.WriteLine("OK");

        // Phase 1: create all controllers sequentially
        var slots = new List<RunningController>();
        var phase1Sw = Stopwatch.StartNew();
        for (int i = 0; i < profileIds.Length; i++)
        {
            var profile = ctx.GetProfile(profileIds[i]);
            if (profile == null) return Error($"Profile not found: {profileIds[i]}");
            var perSlotSw = Stopwatch.StartNew();
            Console.WriteLine($"  Creating controller {i}: {profile.Id} ({profile.Name})");
            string? identityKey = identityPrefix != null ? $"{identityPrefix}:{i}" : null;
            RunningController slot;
            try { slot = new RunningController { Ctrl = ctx.CreateController(profile, identityKey) }; }
            catch (Exception ex) { return ReportError($"create of slot {i} ({profile.Id})", ex); }
            ReportSlot(i, slot.Ctrl);
            Console.WriteLine($"    -> created in {perSlotSw.ElapsedMilliseconds} ms");
            // Pre-park BEFORE the pattern thread starts so the very first
            // submitted frame is (0, 0), not whatever the circle was at.
            if (startPaused) { slot.ParkX = 0f; slot.ParkY = 0f; }
            HookOutputReceived(slot.Ctrl, i);
            slots.Add(slot);
        }
        Console.WriteLine($"  Phase 1 (creation) total: {phase1Sw.ElapsedMilliseconds} ms for {slots.Count} slot(s)");

        // Phase 1.5: re-apply friendly names (PnP race fix: see HMContext.FinalizeNames doc).
        var finalizeSw = Stopwatch.StartNew();
        Console.Write("  Finalizing device names... ");
        ctx.FinalizeNames();
        Console.WriteLine($"OK ({finalizeSw.ElapsedMilliseconds} ms)");

        // --mark: auto-activate mark mode before the pattern threads start, so
        // each controller's pattern thread comes up with MarkButton=i set and
        // begins submitting the marker frame on its first iteration. Used by
        // automated diagnostics that can't reliably send "mark" via stdin.
        if (startMarked)
        {
            for (int i = 0; i < slots.Count; i++) slots[i].MarkButton = i;
            Console.WriteLine($"  --mark: marked {slots.Count} controller(s): each holds button=its index");
        }

        Console.WriteLine($"\n  All {slots.Count} controller(s) ready.\n");

        // Phase 2: input threads: one test-pattern thread per controller.
        s_patternSleepMs = System.Math.Max(1000 / rateHz, 1);
        // Raise timer resolution to 1 ms so Thread.Sleep(1) doesn't coarsen to
        // 15.6 ms. Honored process-wide; released at emulate exit.
        if (rateHz >= 500) timeBeginPeriod(1);
        for (int i = 0; i < slots.Count; i++)
            StartPatternThread(slots, i);

        // Console reader: "quit" to exit, "<idx> <profile-id>" to live-swap a controller.
        Console.WriteLine("  Sending input. Commands:");
        Console.WriteLine("    quit                          exit");
        Console.WriteLine("    pause                         stop submitting input frames (idle CPU test)");
        Console.WriteLine("    resume                        resume submitting input frames");
        Console.WriteLine("    mark                          static frame: each ctrl holds button = its index (browser-order test)");
        Console.WriteLine("    unmark                        leave mark mode and resume the time-varying pattern");
        Console.WriteLine("    park <idx|all> <x> <y>        pin slot N's left stick to literal x,y in [-1..+1]");
        Console.WriteLine("    park off                      leave park mode and resume the time-varying pattern");
        Console.WriteLine("    remove <index>                dispose a single controller (others stay live)");
        Console.WriteLine("    <index> <profile-id>          replace controller at index with new profile");
        // Heartbeat thread: appends a single line to the diag log every 5s
        // so we can distinguish "process is alive but main thread blocked"
        // from "process is genuinely dead." Background thread (auto-killed
        // on process exit). Uses TestDebugLog which is file-based; never
        // touches stdout so it can't be poisoned by a full stdout pipe.
        var hbCts = new CancellationTokenSource();
        var hbThread = new Thread(() =>
        {
            int n = 0;
            while (!hbCts.IsCancellationRequested)
            {
                TestDebugLog($"heartbeat #{n++} (stdin loop alive, threads OK)");
                try { hbCts.Token.WaitHandle.WaitOne(5000); } catch { break; }
            }
        }) { IsBackground = true, Name = "TestHeartbeat" };
        hbThread.Start();

        // Stdin protocol bypasses: Win11 26200's redirected-stdin under
        // PowerShell 5.1 has known buffering / encoding quirks that delay
        // line delivery 15+ s OR drop them entirely. We drive command
        // delivery via a named EventWaitHandle (kernel object): the
        // harness signals it when it wants the test process to quit, and
        // a background thread here waits on it. Bulletproof, zero pipe
        // semantics. Stdin still works as a fallback for swap commands
        // (which are still pipe-based per the existing protocol).
        TestDebugLog("stdin loop: spawning stdin-pump + quit-event watcher");
        var quitEventName = $"Global\\HMTest_Quit_{Environment.ProcessId}";
        TestDebugLog($"quit-event name: {quitEventName}");
        var stdinInbox = new System.Collections.Concurrent.BlockingCollection<string>(
            new System.Collections.Concurrent.ConcurrentQueue<string>());
        // Quit-event watcher thread.
        var quitEvent = new System.Threading.EventWaitHandle(false,
            System.Threading.EventResetMode.ManualReset, quitEventName);
        var quitWatcher = new Thread(() =>
        {
            TestDebugLog("quit-watcher: waiting for named event");
            try { quitEvent.WaitOne(); } catch { }
            TestDebugLog("quit-watcher: SIGNALED: injecting 'quit' into inbox");
            try { stdinInbox.Add("quit"); } catch { }
        }) { IsBackground = true, Name = "quit-watcher" };
        quitWatcher.Start();
        // Stdin pump thread: reads stdin byte-by-byte for swap commands.
        var stdinPump = new Thread(() =>
        {
            TestDebugLog("stdin-pump: thread started");
            try
            {
                var stdinStream = Console.OpenStandardInput();
                var sb = new System.Text.StringBuilder();
                var oneByte = new byte[1];
                bool firstChars = true;
                int bomState = 0; // 0=expect EF, 1=got EF expect BB, 2=got EFBB expect BF, 3=BOM consumed
                while (true)
                {
                    int n = stdinStream.Read(oneByte, 0, 1);
                    if (n <= 0) break;  // EOF
                    // Skip leading UTF-8 BOM (EF BB BF) once. PowerShell's
                    // Process.StandardInput writes the BOM by default
                    // because StandardInputEncoding defaults to a writer
                    // that emits one. Without skipping, the first command
                    // arrives as "[BOM]quit" and string-equality against
                    // "quit" fails.
                    if (firstChars && bomState < 3)
                    {
                        if (bomState == 0 && oneByte[0] == 0xEF) { bomState = 1; continue; }
                        if (bomState == 1 && oneByte[0] == 0xBB) { bomState = 2; continue; }
                        if (bomState == 2 && oneByte[0] == 0xBF) { bomState = 3; firstChars = false; continue; }
                        // Not BOM after all: replay the bytes we held back.
                        firstChars = false;
                        if (bomState >= 1) sb.Append((char)0xEF);
                        if (bomState >= 2) sb.Append((char)0xBB);
                        bomState = 3;
                    }
                    if (oneByte[0] == 0x0A /* \n */)
                    {
                        var line = sb.ToString().TrimEnd('\r');
                        sb.Clear();
                        TestDebugLog($"stdin-pump: line='{line}'");
                        stdinInbox.Add(line);
                    }
                    else { sb.Append((char)oneByte[0]); }
                }
            }
            catch (Exception ex) { TestDebugLog($"stdin-pump: EXCEPTION: {ex.Message}"); }
            finally { try { stdinInbox.CompleteAdding(); } catch { } }
        }) { IsBackground = true, Name = "stdin-pump" };
        stdinPump.Start();
        // Emit a stdout marker after every command finishes processing so
        // a stdin-driven harness (e.g. regression_battery.ps1) can block on
        // command completion without resorting to time-based heuristics.
        // The marker is the LAST line printed for each iteration, and is
        // emitted via try/finally so it covers continue branches AND the
        // quit branch's break. Empty input lines are skipped before the
        // try block so they do not produce stray ACKs.
        string? line;
        while (!stdinInbox.IsCompleted)
        {
            if (!stdinInbox.TryTake(out line, 100)) continue;
            if (line == null) continue;
            line = line.Trim();
            if (line.Length == 0) continue;
            try
            {
            if (line.Equals("quit", StringComparison.OrdinalIgnoreCase))
            {
                TestDebugLog("stdin loop: 'quit' received: breaking loop");
                break;
            }
            if (line.Equals("pause", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var s in slots) s.Paused = true;
                Console.WriteLine($"  paused {slots.Count} pattern thread(s): driver should now be idle");
                continue;
            }
            if (line.Equals("resume", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var s in slots) s.Paused = false;
                Console.WriteLine($"  resumed {slots.Count} pattern thread(s)");
                continue;
            }
            if (line.Equals("mark", StringComparison.OrdinalIgnoreCase))
            {
                for (int i = 0; i < slots.Count; i++) slots[i].MarkButton = i;
                Console.WriteLine($"  marked {slots.Count} controller(s): each holds button=its index");
                continue;
            }
            if (line.Equals("unmark", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var s in slots) s.MarkButton = -1;
                Console.WriteLine($"  unmarked {slots.Count} controller(s): back to time-varying pattern");
                continue;
            }
            // park <idx> <x> <y>     pin slot N's left stick to literal x,y in [-1..+1]
            // park all <x> <y>       pin every slot to the same x,y
            // park off               leave park mode (resume time-varying pattern)
            if (line.StartsWith("park", StringComparison.OrdinalIgnoreCase)
                && (line.Length == 4 || line[4] == ' '))
            {
                var sub = line.Substring(4).Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (sub.Length == 1 && sub[0].Equals("off", StringComparison.OrdinalIgnoreCase))
                {
                    foreach (var s in slots) { s.ParkX = float.NaN; s.ParkY = float.NaN; }
                    Console.WriteLine($"  park off: {slots.Count} controller(s) back to time-varying pattern");
                    continue;
                }
                if (sub.Length == 3
                    && float.TryParse(sub[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float px)
                    && float.TryParse(sub[2], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float py))
                {
                    if (sub[0].Equals("all", StringComparison.OrdinalIgnoreCase))
                    {
                        foreach (var s in slots) { s.ParkX = px; s.ParkY = py; }
                        Console.WriteLine($"  parked all {slots.Count} controller(s) at ({px:F3}, {py:F3})");
                    }
                    else if (int.TryParse(sub[0], out int parkIdx) && parkIdx >= 0 && parkIdx < slots.Count)
                    {
                        slots[parkIdx].ParkX = px;
                        slots[parkIdx].ParkY = py;
                        Console.WriteLine($"  parked slot {parkIdx} at ({px:F3}, {py:F3})");
                    }
                    else
                    {
                        Console.WriteLine($"  ! park: bad index '{sub[0]}'");
                    }
                    continue;
                }
                Console.WriteLine($"  ! park usage: park <idx|all> <x> <y>  |  park off");
                continue;
            }

            // remove <index>: dispose a single controller without replacement
            if (line.StartsWith("remove ", StringComparison.OrdinalIgnoreCase))
            {
                var rmArg = line.Substring(7).Trim();
                if (int.TryParse(rmArg, out int rmIdx) && rmIdx >= 0 && rmIdx < slots.Count)
                {
                    var s = slots[rmIdx];
                    if (s.Ctrl == null!)
                    {
                        Console.WriteLine($"  slot {rmIdx} already removed");
                    }
                    else
                    {
                        var rmSw = Stopwatch.StartNew();
                        try { s.Cts.Cancel(); } catch { }
                        try { s.Thread?.Join(2000); } catch { }
                        try { s.Ctrl.Dispose(); } catch { }
                        s.Ctrl = null!;
                        ReportSlot(rmIdx, null);
                        Console.WriteLine($"  removed slot {rmIdx} in {rmSw.ElapsedMilliseconds} ms: {slots.Count(x => x.Ctrl != null!)} controller(s) remain");
                    }
                }
                else
                {
                    Console.WriteLine($"  ! remove: bad index '{rmArg}' (0..{slots.Count - 1})");
                }
                continue;
            }

            // Live profile switch: "<index> <profile-id>"
            var parts = line.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 2 && int.TryParse(parts[0], out int swapIdx))
            {
                if (swapIdx < 0 || swapIdx >= slots.Count)
                {
                    Console.WriteLine($"  ! index {swapIdx} out of range (0..{slots.Count - 1})");
                    continue;
                }
                var newProfile = ctx.GetProfile(parts[1]);
                if (newProfile == null)
                {
                    Console.WriteLine($"  ! profile '{parts[1]}' not found");
                    continue;
                }
                Console.WriteLine($"  === Swapping slot {swapIdx} → {newProfile.Id} ===");
                try { LiveSwap(ctx, slots, swapIdx, newProfile); }
                catch (Exception ex)
                {
                    // The old controller is gone and no new one came. The
                    // slot stays empty, and the battery fails the scenario
                    // on the error line.
                    ReportError($"swap of slot {swapIdx} to {newProfile.Id}", ex);
                    slots[swapIdx] = new RunningController { Ctrl = null! };
                    ReportSlot(swapIdx, null);
                    continue;
                }
                ReportSlot(swapIdx, slots[swapIdx].Ctrl);
                continue;
            }

            Console.WriteLine($"  ! unknown command: {line}");
            }
            finally
            {
                // [ACK] goes to the ORIGINAL stdout, not the silenced
                // TextWriter.Null we may have redirected to under
                // HIDMAESTRO_QUIET=1: the harness blocks on this marker.
                s_origConsoleOut.WriteLine("[ACK]");
                s_origConsoleOut.Flush();
            }
        }

        var cleanupSw = Stopwatch.StartNew();
        TestDebugLog("cleanup ENTER");
        try { hbCts.Cancel(); } catch { }
        // Cancel + join all pattern threads first so submission stops
        // everywhere before we begin kernel-side teardown.
        for (int i = 0; i < slots.Count; i++)
            try { slots[i].Cts.Cancel(); } catch { }
        TestDebugLog($"  CTS canceled for {slots.Count} slot(s)");
        for (int i = 0; i < slots.Count; i++)
        {
            var joinSw = Stopwatch.StartNew();
            try { slots[i].Thread?.Join(2000); } catch { }
            TestDebugLog($"  slot[{i}] thread join in {joinSw.ElapsedMilliseconds}ms");
        }
        // Use the SDK's batch-teardown entrypoint: parallelizes the per-
        // controller DIF_REMOVE work and runs the system-wide HID orphan
        // sweep ONCE at the end (instead of N times concurrently).
        var ctrls = slots.Where(s => s.Ctrl != null!).Select(s => s.Ctrl).ToArray();
        var ctrlToIdx = new Dictionary<HMController, int>();
        for (int i = 0; i < slots.Count; i++)
            if (slots[i].Ctrl != null!) ctrlToIdx[slots[i].Ctrl] = i;
        TestDebugLog($"  DisposeControllersInParallel ENTER ctrls={ctrls.Length}");
        ctx.DisposeControllersInParallel(ctrls, (c, ms) =>
        {
            int idx = ctrlToIdx.TryGetValue(c, out var v) ? v : -1;
            Console.WriteLine($"  disposed slot {idx} in {ms} ms");
            TestDebugLog($"    callback: slot={idx} ms={ms}");
        });
        TestDebugLog($"  DisposeControllersInParallel EXIT total={cleanupSw.ElapsedMilliseconds}ms");
        Console.WriteLine($"  total cleanup: {cleanupSw.ElapsedMilliseconds} ms");
        if (rateHz >= 500) timeEndPeriod(1);
        TestDebugLog("cleanup EXIT: returning from Emulate");
        // Under regression battery (HIDMAESTRO_QUIET=1), all kernel-side
        // teardown is done via DisposeControllersInParallel above. The
        // remaining `using var ctx` Dispose is a no-op (controllers list
        // is empty) but .NET runtime shutdown / DllMain DLL_PROCESS_DETACH
        // / finalizer queue takes ~15-20 s on Win11 26200, which delays
        // the harness's per-scenario verify. Self-kill via TerminateProcess
        // bypasses all of that: kernel-side is already clean, nothing of
        // value remains to be unwound.
        if (Environment.GetEnvironmentVariable("HIDMAESTRO_QUIET") == "1")
        {
            TestDebugLog("self-kill via Process.Kill()");
            Process.GetCurrentProcess().Kill();
        }
        return 0;
    }

    /// <summary>Append a debug line to the test-app cleanup log. File-based
    /// (vs Console) so we can see where the test process is during quit
    /// even if stdout has filled or the harness isn't draining. Path:
    /// %TEMP%\HIDMaestro\teardown_diag.log (same as SDK's LogDiag) so the
    /// test-app and SDK timelines interleave. The SDK's UserLog appends each
    /// line whole at the file's end, beside the lines this process's SDK and
    /// every other program write there.</summary>
    static UserLog? s_debugLog;
    static void TestDebugLog(string msg)
    {
        try
        {
            var log = LazyInitializer.EnsureInitialized(ref s_debugLog, () => new UserLog(
                System.IO.Path.Combine(System.IO.Path.GetTempPath(), "HIDMaestro", "teardown_diag.log")));
            log.Write($"[{DateTime.Now:HH:mm:ss.fff}] tid={Thread.CurrentThread.ManagedThreadId} TEST: {msg}\n");
        }
        catch { }
    }

    // ── custom ──
    //
    // Demonstrates custom controller creation: a 16-button DualSense variant
    // and a fully custom flight stick built from scratch. Both use the public
    // HMProfileBuilder + HidDescriptorBuilder APIs.

    static int EmulateCustom()
    {
        using var ctx = new HMContext(s_backend);
        int loaded = ctx.LoadDefaultProfiles();
        Console.WriteLine($"  Loaded {loaded} profiles");

        Console.Write("  Installing driver... ");
        ctx.InstallDriver();
        Console.WriteLine("OK");

        // ── Custom DualSense with 16 buttons ────────────────────────────
        var dsProfile = ctx.GetProfile("dualsense")!;
        Console.WriteLine($"\n  Base DualSense: {dsProfile.ButtonCount} buttons, {dsProfile.AxisCount} axes");

        byte[] customDsDesc = new HidDescriptorBuilder()
            .Gamepad()
            .AddStick("Left", bits: 8)
            .AddStick("Right", bits: 8)
            .AddTrigger("Left", bits: 8)
            .AddTrigger("Right", bits: 8)
            .AddButtons(16)
            .AddHat()
            .Build();

        var customDs = new HMProfileBuilder()
            .FromProfile(dsProfile)
            .Id("dualsense-16btn")
            .Name("DualSense (16 buttons)")
            .Descriptor(customDsDesc)
            .InputReportSize(new HidDescriptorBuilder()
                .Gamepad().AddStick("Left",8).AddStick("Right",8)
                .AddTrigger("Left",8).AddTrigger("Right",8)
                .AddButtons(16).AddHat().InputReportByteSize)
            .Notes("Custom: 16 buttons instead of 15")
            .Build();

        Console.Write($"  Creating {customDs.Name} ({customDs.ButtonCount} buttons)... ");
        using var ctrl0 = ctx.CreateController(customDs);
        Console.WriteLine("OK");

        // ── Fully custom flight stick ────────────────────────────────────
        byte[] stickDesc = new HidDescriptorBuilder()
            .Joystick()
            .AddStick("Left", bits: 16)
            .AddTrigger("Left", bits: 8)
            .AddTrigger("Right", bits: 8)
            .AddButtons(6)
            .AddHat()
            .Build();

        var flightStick = new HMProfileBuilder()
            .Id("custom-flight-stick")
            .Name("Custom Flight Stick")
            .Vendor("Custom")
            .Vid(0x0483).Pid(0x0001)
            .ProductString("My Flight Stick")
            .ManufacturerString("Homebrew")
            .Type("flightstick")
            .Connection("usb")
            .Descriptor(stickDesc)
            .InputReportSize(new HidDescriptorBuilder()
                .Joystick().AddStick("Left",16).AddTrigger("Left",8)
                .AddTrigger("Right",8).AddButtons(6).AddHat().InputReportByteSize)
            .Build();

        Console.Write($"  Creating {flightStick.Name} (VID={flightStick.VendorId:X4} " +
                      $"PID={flightStick.ProductId:X4})... ");
        using var ctrl1 = ctx.CreateController(flightStick);
        Console.WriteLine("OK");

        ctx.FinalizeNames();
        Console.WriteLine($"\n  Both custom controllers ready. Open joy.cpl to inspect.");
        Console.WriteLine("  Sending input... (quit to exit)\n");

        var sw = Stopwatch.StartNew();
        var cts = new CancellationTokenSource();
        var inputThread = new Thread(() =>
        {
            while (!cts.Token.IsCancellationRequested)
            {
                double t = sw.Elapsed.TotalSeconds;
                double angle = t * 2 * Math.PI;

                ctrl0.SubmitState(new HMGamepadState
                {
                    Axes = HMGamepadStateHelpers.StandardAxes(ctrl0.Profile,
                        leftStickX:   (float)((Math.Cos(angle) + 1) / 2),
                        leftStickY:   (float)((Math.Sin(angle) + 1) / 2),
                        rightStickX:  (float)((Math.Sin(angle * 0.5) + 1) / 2),
                        rightStickY:  (float)((Math.Cos(angle * 0.5) + 1) / 2),
                        leftTrigger:  (float)(0.5 + 0.5 * Math.Sin(t * 3)),
                        rightTrigger: (float)(0.5 + 0.5 * Math.Cos(t * 3))),
                    Buttons      = (HMButton)(1u << ((int)t % 16)),
                    Hat          = (HMHat)(1 + ((int)(t * 2) % 8)),
                });

                ctrl1.SubmitState(new HMGamepadState
                {
                    Axes = HMGamepadStateHelpers.StandardAxes(ctrl1.Profile,
                        leftStickX:   (float)((Math.Sin(t * 1.5) + 1) / 2),
                        leftStickY:   (float)((Math.Cos(t * 1.5) + 1) / 2),
                        leftTrigger:  (float)(0.5 + 0.5 * Math.Sin(t)),
                        rightTrigger: (float)(0.5 + 0.5 * Math.Cos(t * 2))),
                    Buttons      = ((int)t % 3 == 0) ? HMButton.A : HMButton.None,
                    Hat          = (HMHat)(1 + ((int)(t * 3) % 8)),
                });

                Thread.Sleep(4);
            }
        }) { IsBackground = true };
        inputThread.Start();

        while (Console.ReadLine() is string line)
        {
            if (line.Trim().Equals("quit", StringComparison.OrdinalIgnoreCase)) break;
        }
        cts.Cancel();
        return 0;
    }

    // The regression battery reads these lines from the test app's own
    // stdout, which HIDMAESTRO_QUIET leaves open for them and [ACK].
    static TextWriter s_slotOut = Console.Out;

    /// <summary>One line per change of a slot: its profile, the backend
    /// the create resolved to and the device it made, the devnode instance
    /// id on UMDF2 and the USB instance id and vhci port on USB/IP. A
    /// removed slot prints "removed".</summary>
    static void ReportSlot(int idx, HMController? ctrl)
    {
        if (ctrl == null) s_slotOut.WriteLine($"[SLOT] {idx} removed");
        else
        {
            string device = ctrl.Backend == HMBackend.Usbip
                ? $"usb={ctrl.UsbipHandle?.Device.Descriptors.UsbInstanceId ?? "-"} port={ctrl.UsbipHandle?.VhciPort ?? 0}"
                : $"instance={ctrl.InstanceId ?? "-"}";
            s_slotOut.WriteLine($"[SLOT] {idx} {ctrl.Profile.Id} {ctrl.Backend} {device}");
        }
        s_slotOut.Flush();
    }

    /// <summary>A failed step, on the battery's stdout as one [ERROR] line
    /// and on stderr. Returns the exit code of a failed command.</summary>
    static int ReportError(string what, Exception ex)
    {
        string line = $"[ERROR] {what}: {ex.GetType().Name}: {ex.Message.ReplaceLineEndings(" ")}";
        s_slotOut.WriteLine(line);
        s_slotOut.Flush();
        return Error(line);
    }

    /// <summary>backend: what Auto resolves to on this machine, the
    /// HIDMAESTRO_BACKEND override the SDK read, the backend this run asks
    /// for, and the backend each profile id resolves to under that request,
    /// or the exception its create would throw. Changes nothing.</summary>
    static int BackendCommand(string[] args)
    {
        var dirs = new List<string>();
        var ids = new List<string>();
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--profile-dir" && i + 1 < args.Length) { dirs.Add(args[++i]); continue; }
            ids.Add(args[i]);
        }
        Console.WriteLine($"[BACKEND] machine {HMContext.MachineBackend}");
        Console.WriteLine($"[BACKEND] override {(BackendSelection.Override is { } o ? o.ToString() : "none")}");
        Console.WriteLine($"[BACKEND] requested {s_backend}");
        using var ctx = new HMContext(s_backend);
        ctx.LoadDefaultProfiles();
        foreach (var d in dirs) ctx.LoadProfilesFromDirectory(d);
        foreach (var id in ids)
        {
            var p = ctx.GetProfile(id);
            if (p == null) { Console.WriteLine($"[BACKEND] profile {id} missing"); continue; }
            try { Console.WriteLine($"[BACKEND] profile {id} {ctx.ResolveBackend(p)}"); }
            catch (Exception ex) { Console.WriteLine($"[BACKEND] profile {id} refused {ex.GetType().Name}: {ex.Message.ReplaceLineEndings(" ")}"); }
        }
        return 0;
    }

    /// <summary>Cancel the pattern thread for a slot, dispose its controller,
    /// create a fresh controller pinned to the same index with the new profile,
    /// re-hook the output event, and restart the pattern thread.</summary>
    static void LiveSwap(HMContext ctx, List<RunningController> slots, int idx, HMProfile profile)
    {
        var old = slots[idx];
        try { old.Cts.Cancel(); } catch { }
        try { old.Thread?.Join(2000); } catch { }
        try { old.Ctrl.Dispose(); } catch { }

        // Pin to the same index so live switching preserves slot identity
        // (XInput slot, joy.cpl ordering, etc.). HMContext.CreateControllerAt
        // throws if the index is still in use; old.Ctrl.Dispose above frees it.
        // The slot keeps its identity across the swap (issue #60): a
        // different profile at the same key refreshes the descriptor at
        // the same device paths.
        var fresh = new RunningController { Ctrl = ctx.CreateControllerAt(idx, profile, old.Ctrl.IdentityKey) };
        HookOutputReceived(fresh.Ctrl, idx);
        slots[idx] = fresh;
        StartPatternThread(slots, idx);
    }

    static void StartPatternThread(List<RunningController> slots, int idx)
    {
        var slot = slots[idx];
        slot.Thread = new Thread(() => SendTestPattern(slot, idx, slot.Cts.Token))
        {
            IsBackground = true,
            Name = $"Pattern_{idx}",
        };
        slot.Thread.Start();
    }

    /// <summary>True when HIDMAESTRO_QUIET=1; suppresses per-packet
    /// OutputReceived prints. The regression battery sets this so the
    /// test app's stdout pipe buffer doesn't fill during the long
    /// Sleep-Scaled windows (Windows fires Guide-haptic / XInput rumble
    /// updates regularly, each producing ~150 bytes; the harness only
    /// drains stdout inside Send-Cmd so accumulated bytes between
    /// commands fill the 4 KB pipe in seconds, blocking the test app's
    /// next Console.WriteLine indefinitely: which manifests as a
    /// multi-minute hang between quit and cleanup, leading to KILL
    /// before kernel teardown can complete).</summary>
    static readonly bool s_quietMode =
        Environment.GetEnvironmentVariable("HIDMAESTRO_QUIET") == "1";

    /// <summary>Subscribe to the given controller's output: OutputReceived,
    /// printed as it arrives (XInput rumble by its source, every other
    /// report raw), and OutputDecoded, printed field by field
    /// (<see cref="DecodedLine"/>). The handlers run on the SDK's polling
    /// thread, not the test app's UI thread, so keep them cheap and
    /// Console-only. device_oracle_check's case 7 runs this hook on its
    /// controllers and records the decoded lines.</summary>
    static void HookOutputReceived(HMController ctrl, int idx)
    {
        if (s_quietMode) return;  // suppress per-packet prints under regression
        ctrl.OutputReceived += (c, pkt) =>
        {
            string label = c.Profile.Inner.DeviceDescription
                           ?? c.Profile.Inner.ProductString
                           ?? c.Profile.Id;
            string decoded = DecodeOutputPacket(c.Profile, pkt);
            // Raw-byte dump in addition to decoded line, so the on-wire layout
            // is inspectable directly instead of trusting the decode. From the
            // 2026-04-18 review: "the driver-side log is load-bearing for every
            // hypothesis; if it's not trusted and double-checked with raw-byte
            // dumps early, every hypothesis built on top of it inherits the
            // uncertainty."
            var dbg = pkt.Data.Span;
            int n = System.Math.Min(dbg.Length, 16);
            var raw = new System.Text.StringBuilder();
            for (int i = 0; i < n; i++) { if (i > 0) raw.Append(' '); raw.Append(dbg[i].ToString("X2")); }
            Console.WriteLine($"  [out{idx} {label}] {pkt.Source} id=0x{pkt.ReportId:X2} raw[{dbg.Length}B]={raw} | {decoded}");
        };
        // The named values, from the controller's own decode: the profile's
        // extendedOutputReport, the Switch decoders and the ports' fields
        // all arrive here, so the test app prints what a program receives.
        ctrl.OutputDecoded += (_, e) =>
        {
            string label = ctrl.Profile.Inner.DeviceDescription
                           ?? ctrl.Profile.Inner.ProductString
                           ?? ctrl.Profile.Id;
            Console.WriteLine($"  [out{idx} {label}] decoded id=0x{e.ReportId:X2} {DecodedLine(e)}");
        };
    }

    /// <summary>One-line view of an output packet as it arrives: an XInput
    /// rumble packet by its source, anything else as a hex dump. The values
    /// a profile's decode gives come through OutputDecoded
    /// (<see cref="DecodedLine"/>). The profile is unused: it stays because
    /// device_oracle_check's case 7 calls this method by name with a
    /// profile and a packet, the shape 9bd6279's test client has, whose
    /// decode read the profile's vendor ID.</summary>
    static string DecodeOutputPacket(HMProfile profile, in HMOutputPacket pkt)
    {
        var data = pkt.Data.Span;

        // XInput rumble: 5 bytes [0x00, 0x00, lo, hi, 0x00] (xusb22 GET_STATE response format)
        if (pkt.Source == HMOutputSource.XInput && data.Length >= 5)
            return $"XInput rumble lo={data[2]} hi={data[3]}";

        // Fallback: hex dump first 16 bytes
        int n = Math.Min(data.Length, 16);
        var sb = new System.Text.StringBuilder($"{data.Length}B [");
        for (int i = 0; i < n; i++) { if (i > 0) sb.Append(' '); sb.Append(data[i].ToString("X2")); }
        if (data.Length > n) sb.Append(" …");
        sb.Append(']');
        return sb.ToString();
    }

    /// <summary>The fields OutputDecoded carries for one report: the two
    /// motors as "rumble left= right=" when the decode names them, then
    /// every other field by name.</summary>
    static string DecodedLine(HMOutputDecodedEventArgs e)
    {
        var fields = e.Fields;
        int length = e.RawBytes.Length;
        var sb = new System.Text.StringBuilder();
        if (fields.TryGetValue("leftMotor", out var l) && fields.TryGetValue("rightMotor", out var r))
            sb.Append($"rumble left={l} right={r} ");
        sb.Append('(').Append(length).Append("B)");
        foreach (var (k, v) in fields.OrderBy(f => f.Key, StringComparer.Ordinal))
        {
            if (k is "leftMotor" or "rightMotor") continue;
            sb.Append(' ').Append(k).Append('=').Append(v switch
            {
                byte[] b => Convert.ToHexString(b),
                IEnumerable<string> names => string.Join("+", names),
                IFormattable f => f.ToString(null, System.Globalization.CultureInfo.InvariantCulture),
                _ => v?.ToString() ?? "null",
            });
        }
        return sb.ToString();
    }

    /// <summary>Per-controller exercise pattern, ported verbatim from the
    /// pre-SDK test app. Each controller gets a unique speed/direction/phase
    /// so that all controllers are visually distinguishable across every API
    /// surface (XInput slots, joy.cpl, browser Gamepad Tester, Dolphin, etc).
    /// Left stick traces a circle at 92% deflection (inset from edges so it
    /// doesn't peg the limits). Right stick stays centered. A button toggles
    /// every second. Triggers do a clean 15-second sweep through 5 phases
    /// rather than continuous oscillation.
    /// </summary>
    // Per-virtual submission period in milliseconds. Default 4 ms = 250 Hz;
    // overridden via emulate --rate-hz flag. Set from Emulate() before pattern
    // threads start; all threads read the same value.
    static volatile int s_patternSleepMs = 4;

    // emulate --no-navigation, for a run nobody watches.
    static bool s_noNavigation;

    /// <summary>The standing pattern of --no-navigation: the frames keep
    /// changing, and no window acts on any of them. Windows takes a
    /// controller as navigation wherever the taskbar, Start, Quick Settings
    /// or a store app has the focus: the left stick and the D-pad move it, A
    /// presses, B goes back, View and Menu open menus, the right stick
    /// scrolls and the triggers turn pages. So no button is pressed, the
    /// left stick and the D-pad rest, and the right stick and the triggers
    /// stay inside the dead zones xinput.h gives them (8689 of 32767 and 30
    /// of 255).</summary>
    static HMGamepadState NavigationFreeState(HMProfile profile, double t, double angle)
    {
        float trigger = (float)(0.04 + 0.04 * Math.Sin(t * Math.PI / 3));
        return new HMGamepadState
        {
            Axes = HMGamepadStateHelpers.StandardAxes(profile,
                leftStickX:   0.5f,
                leftStickY:   0.5f,
                rightStickX:  (float)(0.5 + 0.05 * Math.Sin(angle)),
                rightStickY:  (float)(0.5 + 0.05 * Math.Cos(angle)),
                leftTrigger:  trigger,
                rightTrigger: 0.08f - trigger),
        };
    }

    // timeBeginPeriod support so Sleep(1) actually yields ~1 ms (default Windows
    // timer resolution coarsens Sleep(1) to 15.6 ms on non-multimedia threads).
    // Needed to reproduce PadForge's 1 kHz SubmitState rate in the issue #3 test
    // battery: without this, --rate-hz 1000 silently runs at ~200 Hz.
    [System.Runtime.InteropServices.DllImport("winmm.dll")]
    static extern uint timeBeginPeriod(uint uPeriod);
    [System.Runtime.InteropServices.DllImport("winmm.dll")]
    static extern uint timeEndPeriod(uint uPeriod);

    static void SendTestPattern(RunningController slot, int ctrlIndex, CancellationToken ct)
    {
        HMController ctrl = slot.Ctrl;
        var sw = Stopwatch.StartNew();
        while (!ct.IsCancellationRequested)
        {
            int sleepMs = s_patternSleepMs;
            int gateSleepMs = System.Math.Max(sleepMs * 2, 1);  // mark/park gates: 2x the normal rate
            // Pause gate: when paused, sleep in 100ms chunks (so we still
            // notice cancellation promptly) and submit no frames. This
            // exercises the driver's idle path so we can measure that the
            // event-driven worker thread truly costs ~0% CPU when nothing
            // is being submitted.
            if (slot.Paused)
            {
                try { Thread.Sleep(100); } catch { break; }
                continue;
            }
            // Mark gate: submit a static frame holding only the marker button.
            // The pattern thread keeps re-submitting at the normal rate so the
            // browser snapshot reliably catches it. Sticks centered, no triggers.
            int markBtn = slot.MarkButton;
            if (markBtn >= 0)
            {
                var markState = new HMGamepadState
                {
                    Buttons = (HMButton)(1u << markBtn),
                };
                try { ctrl.SubmitState(in markState); } catch { break; }
                try { Thread.Sleep(gateSleepMs); } catch { break; }
                continue;
            }
            // Park gate: hold left stick at a literal (ParkX, ParkY) for SDL2
            // readback testing. Right stick centered, triggers released, no
            // buttons. Read these as locals to get a consistent snapshot
            // (volatile float read isn't atomic in C# but it's stable enough
            // for parked-position testing where the values change rarely).
            float px = slot.ParkX, py = slot.ParkY;
            if (!float.IsNaN(px) && !float.IsNaN(py))
            {
                var parkState = new HMGamepadState
                {
                    Axes = HMGamepadStateHelpers.StandardAxes(ctrl.Profile,
                        leftStickX: (Math.Clamp(px, -1f, 1f) + 1f) / 2f,
                        leftStickY: (Math.Clamp(py, -1f, 1f) + 1f) / 2f),
                };
                try { ctrl.SubmitState(in parkState); } catch { break; }
                try { Thread.Sleep(gateSleepMs); } catch { break; }
                continue;
            }
            double t = sw.Elapsed.TotalSeconds;

            // Per-controller circle: differentiated speed, direction, and phase.
            double speed = 0.5 + ctrlIndex * 0.3;            // 0.5..N Hz
            double direction = (ctrlIndex % 2 == 0) ? 1.0 : -1.0;
            double phase = ctrlIndex * Math.PI / 2;
            double angle = t * Math.PI * 2 * speed * direction + phase;

            if (s_noNavigation)
            {
                var quiet = NavigationFreeState(ctrl.Profile, t, angle);
                try { ctrl.SubmitState(in quiet); } catch { break; }
                try { Thread.Sleep(sleepMs); } catch { break; }
                continue;
            }

            // Inset stick range [0.04..0.96] in HidReportBuilder's [0..1] space.
            // The HMGamepadState API uses [-1..+1], so map back: +1 → 0.96,
            // -1 → 0.04. The factor 0.92 = 2 * 0.46 keeps the circle off the
            // physical max so it doesn't trigger edge dead-zones.
            float stickX = (float)(0.92 * Math.Sin(angle));
            float stickY = (float)(0.92 * Math.Cos(angle));

            // Trigger sweep: 15-second cycle through 5 phases.
            //  0-3:   LT ramps 0 → 1
            //  3-6:   LT ramps 1 → 0
            //  6-9:   RT ramps 0 → 1
            //  9-12:  LT ramps 0 → 1 while RT holds 1
            // 12-15:  both ramp 1 → 0
            double tp = t % 15.0;
            float lt, rt;
            if      (tp < 3.0)  { lt = (float)(tp / 3.0);            rt = 0f; }
            else if (tp < 6.0)  { lt = (float)(1.0 - (tp - 3.0)/3.0); rt = 0f; }
            else if (tp < 9.0)  { lt = 0f;                            rt = (float)((tp - 6.0)/3.0); }
            else if (tp < 12.0) { lt = (float)((tp - 9.0)/3.0);       rt = 1f; }
            else                { float k = (float)(1.0 - (tp - 12.0)/3.0); lt = k; rt = k; }

            var state = new HMGamepadState
            {
                // sticks: stickX/stickY are [-1..+1] from the (0.92 * sin/cos)
                // inset; map to [0..1] via (v+1)/2. Triggers (lt/rt) are
                // already in [0..1].
                Axes = HMGamepadStateHelpers.StandardAxes(ctrl.Profile,
                    leftStickX:   (stickX + 1f) / 2f,
                    leftStickY:   (stickY + 1f) / 2f,
                    rightStickX:  0.5f,
                    rightStickY:  0.5f,
                    leftTrigger:  lt,
                    rightTrigger: rt),
                // Cycle hat through N..NW at 2 Hz. v1.3.3 (#19): exercising
                // the d-pad path here makes the canonical test runner visibly
                // catch any future regression in HMController.SubmitState's
                // GIP-buffer hat packing.
                Hat          = (HMHat)(1 + ((int)(t * 2) % 8)),
                // A at 1Hz, Share at 0.33Hz: distinct cadences so each is
                // individually observable in any consumer (joy.cpl, browser
                // Gamepad Tester). Guide is deliberately OMITTED because the
                // Windows shell fires a Guide-long-press haptic ack to slot 0
                // whenever Guide is seen pressed on our virtual, which masks
                // real Chromium playEffect dispatch in haptic-trace tooling.
                Buttons      = (((int)t % 2 == 0) ? HMButton.A : HMButton.None)
                             | ((((int)(t / 3)) % 2 == 0) ? HMButton.Share : HMButton.None),
            };
            try { ctrl.SubmitState(in state); } catch { break; }
            try { Thread.Sleep(sleepMs); } catch { break; }
        }
    }

    // ── Profile browse commands ──

    static int ListProfiles()
    {
        using var ctx = new HMContext(s_backend);
        ctx.LoadDefaultProfiles();
        Console.WriteLine($"-- Controller Profile Database ({ctx.AllProfiles.Count}) --\n");
        foreach (var p in ctx.AllProfiles)
            Console.WriteLine($"  {p.Id,-35} {p.Name,-45} {p.VendorId:X4}:{p.ProductId:X4}");
        return 0;
    }

    static int SearchProfiles(string query)
    {
        if (string.IsNullOrEmpty(query))
            return Error("Usage: HIDMaestroTest search <query>");

        using var ctx = new HMContext(s_backend);
        ctx.LoadDefaultProfiles();
        var results = ctx.AllProfiles.Where(p =>
            p.Id.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            p.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            p.Vendor.Contains(query, StringComparison.OrdinalIgnoreCase)).ToList();

        Console.WriteLine($"-- Search results for \"{query}\" ({results.Count} found) --\n");
        foreach (var p in results)
            Console.WriteLine($"  {p.Id,-35} {p.Name,-45} {p.VendorId:X4}:{p.ProductId:X4}");

        if (results.Count == 0)
            Console.WriteLine("  No profiles found.");
        return 0;
    }

    static int ShowProfile(string id)
    {
        if (string.IsNullOrEmpty(id))
            return Error("Usage: HIDMaestroTest info <profile-id>");

        using var ctx = new HMContext(s_backend);
        ctx.LoadDefaultProfiles();
        var p = ctx.GetProfile(id);
        if (p == null)
        {
            Console.Error.WriteLine($"Profile '{id}' not found. Use 'list' to see all profiles.");
            return 1;
        }

        Console.WriteLine($"-- Profile: {p.Name} --\n");
        Console.WriteLine($"  ID:             {p.Id}");
        Console.WriteLine($"  Vendor:         {p.Vendor}");
        Console.WriteLine($"  VID:            0x{p.VendorId:X4}");
        Console.WriteLine($"  PID:            0x{p.ProductId:X4}");
        Console.WriteLine($"  Product String: {p.ProductString}");
        Console.WriteLine($"  Connection:     {p.Inner.Connection ?? "usb"}");
        Console.WriteLine($"  Driver Mode:    {p.Inner.DriverMode ?? "(default)"}");
        Console.WriteLine($"  Report Size:    {p.Inner.InputReportSize} bytes");
        Console.WriteLine();

        // Parse and display the HID descriptor layout
        var descBytes = p.Inner.GetDescriptorBytes();
        if (descBytes != null)
        {
            var builder = HIDMaestro.Internal.HidReportBuilder.Parse(descBytes);
            builder.PrintLayout();

            if (builder.AxisFields.Count > 0)
            {
                Console.WriteLine("\n  Available axes (ExtraAxes-addressable):");
                foreach (var (axis, field) in builder.AxisFields)
                {
                    Console.WriteLine($"    {axis,-18} bit {field.BitOffset,3}, {field.BitSize,2}b, range [{field.LogicalMin}..{field.LogicalMax}]");
                }
            }

            // List all parsed input fields for full visibility
            Console.WriteLine($"\n  All input fields ({builder.InputFields.Count}):");
            foreach (var f in builder.InputFields)
            {
                string kind = f.IsConstant ? "Const" : "Data ";
                string page = f.UsagePage switch
                {
                    0x01 => "GenericDesktop",
                    0x02 => "Simulation",
                    0x09 => "Button",
                    0x0C => "Consumer",
                    0x0F => "PID",
                    _ => $"0x{f.UsagePage:X2}"
                };
                string usage = (f.UsagePage, f.Usage) switch
                {
                    (0x01, 0x30) => "X",
                    (0x01, 0x31) => "Y",
                    (0x01, 0x32) => "Z",
                    (0x01, 0x33) => "Rx",
                    (0x01, 0x34) => "Ry",
                    (0x01, 0x35) => "Rz",
                    (0x01, 0x39) => "Hat",
                    (0x01, 0x40) => "Vx",
                    (0x01, 0x41) => "Vy",
                    (0x01, 0x80) => "SysControl",
                    (0x01, 0x85) => "SysMainMenu",
                    (0x02, 0xC4) => "Accelerator",
                    (0x02, 0xC5) => "Brake",
                    (0x09, _) => $"Btn{f.Usage}",
                    _ => $"0x{f.Usage:X2}"
                };
                Console.WriteLine($"    [{kind}] {page}/{usage,-12} bit {f.BitOffset,4}, {f.BitSize,2}b, range [{f.LogicalMin}..{f.LogicalMax}]");
            }

            Console.WriteLine($"\n  Descriptor hex ({descBytes.Length} bytes):");
            Console.Write("    ");
            for (int i = 0; i < descBytes.Length; i++)
            {
                Console.Write($"{descBytes[i]:X2}");
                if ((i + 1) % 32 == 0) Console.Write("\n    ");
            }
            Console.WriteLine();
        }
        else
        {
            Console.WriteLine("  (no descriptor)");
        }
        return 0;
    }

    // ── cleanup ──

    static int RunCleanup(string[] args)
    {
        // Uninstall-grade: every HIDMaestro controller on the machine,
        // whoever made it, then the driver packages. The overload without a
        // scope leaves running programs' controllers alone since v2.0.0.
        // --keep-install removes the same controllers and keeps the driver
        // packages and the install record, so a bench run that installed
        // the build under test cleans up without losing it.
        bool keepInstall = args.Length == 1 && args[0] == "--keep-install";
        if (args.Length > 0 && !keepInstall) return Error("Usage: cleanup [--keep-install]");
        Console.WriteLine(keepInstall
            ? "Removing all HIDMaestro virtual devices, keeping the installed driver packages..."
            : "Removing all HIDMaestro virtual devices...");
        HMContext.RemoveAllVirtualControllers(HMCleanupScope.Everything, preserveInstall: keepInstall);
        Console.WriteLine("  OK");
        return 0;
    }

    // ── oem ──
    //
    // Wraps HMOemNameOverride so you can set / clear / inspect the DirectInput
    // OEM-name table entry for any VID:PID from the CLI. Useful for verifying
    // joy.cpl behavior without building a full consumer.

    static int OemCommand(string[] args)
    {
        if (args.Length == 0)
            return Error("Usage: oem {set|clear|recover|list} [args...]");

        switch (args[0].ToLowerInvariant())
        {
            case "set":
                if (args.Length < 4) return Error("Usage: oem set <vid> <pid> <label>");
                if (!TryParseHex(args[1], out ushort setVid)) return Error($"Bad vid: {args[1]}");
                if (!TryParseHex(args[2], out ushort setPid)) return Error($"Bad pid: {args[2]}");
                string label = string.Join(' ', args.Skip(3));
                HMOemNameOverride.Set(setVid, setPid, label);
                Console.WriteLine($"  Set OEM Name for VID_{setVid:X4}&PID_{setPid:X4} = \"{label}\"");
                Console.WriteLine($"  (joy.cpl and DirectInput will now show this label for this VID:PID)");
                return 0;

            case "clear":
                if (args.Length < 3) return Error("Usage: oem clear <vid> <pid>");
                if (!TryParseHex(args[1], out ushort clrVid)) return Error($"Bad vid: {args[1]}");
                if (!TryParseHex(args[2], out ushort clrPid)) return Error($"Bad pid: {args[2]}");
                HMOemNameOverride.Clear(clrVid, clrPid);
                Console.WriteLine($"  Cleared override for VID_{clrVid:X4}&PID_{clrPid:X4}");
                return 0;

            case "recover":
                int restored = HMOemNameOverride.RecoverOrphans();
                Console.WriteLine($"  Recovered {restored} orphan override(s).");
                return 0;

            case "list":
                var entries = HMOemNameOverride.ListActive();
                if (entries.Count == 0)
                {
                    Console.WriteLine("  (no active overrides)");
                    return 0;
                }
                Console.WriteLine($"  {"VID:PID",-20} {"Original Existed",-18} Original OEM Name");
                foreach (var e in entries)
                {
                    string existed = e.OriginalKeyExisted ? "yes" : "no";
                    string orig = e.OriginalOemName ?? "(no value)";
                    Console.WriteLine($"  {e.VidPid,-20} {existed,-18} {orig}");
                }
                return 0;

            default:
                return Error($"Unknown oem subcommand: {args[0]}");
        }
    }

    static bool TryParseHex(string s, out ushort v)
    {
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) s = s.Substring(2);
        return ushort.TryParse(s, System.Globalization.NumberStyles.HexNumber, null, out v);
    }

    // ── issue6-repro ──
    //
    // Creates the exact custom profile from issue #6 (2 sticks 16b + 2 triggers
    // 8b + hat + 11 buttons, VID beef PID f000) and keeps it live for 30s so
    // an external probe can inspect Chrome's Gamepad API, joy.cpl, or the
    // PnP tree while it's active. Emits a ready marker and periodic
    // heartbeats. Requires admin.
    static int Issue6ReproCommand()
    {
        using var ctx = new HMContext(s_backend);
        ctx.LoadDefaultProfiles();
        Console.Write("  Installing driver... ");
        ctx.InstallDriver();
        Console.WriteLine("OK");

        byte[] desc = new HidDescriptorBuilder()
            .Gamepad()
            .AddStick("Left", 16)
            .AddStick("Right", 16)
            .AddTrigger("Left", 8)
            .AddTrigger("Right", 8)
            .AddHat()
            .AddButtons(11)
            .Build();

        var profile = new HMProfileBuilder()
            .Id("padforge-custom-issue6")
            .Name("Custom")
            .Vendor("Custom")
            .Vid(0xBEEF)
            .Pid(0xF000)
            .ProductString("PadForge Game Controller")
            .ManufacturerString("PadForge")
            .Type("gamepad")
            .Connection("usb")
            .Descriptor(desc)
            .Build();

        Console.Write($"  Creating {profile.Name} (VID_{profile.VendorId:X4}&PID_{profile.ProductId:X4})... ");
        using var ctrl = ctx.CreateController(profile);
        Console.WriteLine("OK");
        Console.WriteLine($"  Descriptor: {desc.Length} bytes");
        Console.WriteLine($"  Hex:        {Convert.ToHexString(desc).ToLowerInvariant()}");
        Console.WriteLine();
        Console.WriteLine("  ==== READY ==== open chrome://gamepad or joy.cpl to inspect");
        Console.WriteLine("  (holding virtual live for 3 min; feeding a left-stick circle so entries show activity)");
        Console.WriteLine("  (press Ctrl+C or close the window to tear down early)");

        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < 180_000)
        {
            double t = sw.Elapsed.TotalSeconds;
            var state = new HMGamepadState
            {
                Axes = HMGamepadStateHelpers.StandardAxes(ctrl.Profile,
                    leftStickX:   (float)((Math.Cos(t * 2 * Math.PI) + 1) / 2),
                    leftStickY:   (float)((Math.Sin(t * 2 * Math.PI) + 1) / 2),
                    rightStickX:  (float)((Math.Cos(t * 2 * Math.PI * 2) + 1) / 2),
                    rightStickY:  (float)((Math.Sin(t * 2 * Math.PI * 2) + 1) / 2),
                    leftTrigger:  0.25f,
                    rightTrigger: 0.75f),
                Buttons = HMButton.A,
            };
            ctrl.SubmitState(in state);
            Thread.Sleep(8);
            if ((int)sw.Elapsed.TotalSeconds % 5 == 0 && sw.ElapsedMilliseconds % 5000 < 10)
                Console.WriteLine($"  [heartbeat t={sw.Elapsed.TotalSeconds:F0}s]");
        }
        Console.WriteLine("  Done. Disposing virtual.");
        return 0;
    }

    // ── build-descriptor ──
    //
    // Reconstructs the HidDescriptorBuilder output for the padforge-custom
    // repro shape (2 sticks + 2 triggers + hat + 11 buttons) and prints the
    // raw descriptor bytes plus the parsed layout via HidReportBuilder. Used
    // to verify that the builder doesn't emit phantom Const axes (issue #6).

    static int BuildDescriptorCommand(string[]? args = null)
    {
        byte[] desc;
        if (args is { Length: >= 1 })
        {
            // Parse from hex argument: used to inspect arbitrary descriptors
            // (e.g. output from HMDeviceExtractor) via the same pipeline.
            try
            {
                string hex = args[0].Replace(" ", "").Replace("\n", "").Replace("\r", "");
                desc = Convert.FromHexString(hex);
            }
            catch (Exception ex) { return Error("Bad hex: " + ex.Message); }
        }
        else
        {
            desc = new HidDescriptorBuilder()
                .Gamepad()
                .AddStick("Left", 16)
                .AddStick("Right", 16)
                .AddTrigger("Left", 8)
                .AddTrigger("Right", 8)
                .AddHat()
                .AddButtons(11)
                .Build();
        }
        Console.WriteLine($"Descriptor: {desc.Length} bytes");
        Console.WriteLine($"Hex:        {Convert.ToHexString(desc).ToLowerInvariant()}");
        Console.WriteLine();
        var parsed = HIDMaestro.Internal.HidReportBuilder.Parse(desc);
        parsed.PrintLayout();
        Console.WriteLine($"\n  All input fields ({parsed.InputFields.Count}):");
        foreach (var f in parsed.InputFields)
        {
            string kind = f.IsConstant ? "Const" : "Data ";
            string page = f.UsagePage switch
            {
                0x01 => "GenericDesktop",
                0x09 => "Button",
                0xFF00 => "VendorDefined",
                _ => $"0x{f.UsagePage:X4}",
            };
            Console.WriteLine($"    [{kind}] {page,-16}/0x{f.Usage:X2}   bit {f.BitOffset,3}, {f.BitSize,2}b, range [{f.LogicalMin}..{f.LogicalMax}]");
        }
        return 0;
    }

    // ── extract-profile ──
    //
    // Enumerates connected HID devices and extracts their HIDMaestro
    // profile JSON from the real preparsed-data via HMDeviceExtractor.
    // Read-only; no admin. Useful for profile contribution (the 99
    // undeployable profiles from issue #4) and cross-verification of
    // shipped profiles against real hardware.

    static int ExtractProfileCommand(string[] args)
    {
        if (args.Length == 0)
        {
            // Listing mode.
            var devices = HMDeviceExtractor.ListDevices();
            Console.WriteLine($"  Found {devices.Count} HID interface(s):");
            Console.WriteLine($"  {"VID:PID",-12} {"Usage",-16} {"Product",-40} {"Manufacturer"}");
            Console.WriteLine($"  {new string('-', 12)} {new string('-', 16)} {new string('-', 40)} {new string('-', 20)}");
            foreach (var d in devices.OrderBy(x => x.VendorId).ThenBy(x => x.ProductId))
            {
                string vidpid = $"{d.VendorId:X4}:{d.ProductId:X4}";
                string usage = $"0x{d.TopLevelUsagePage:X2}:0x{d.TopLevelUsage:X2}";
                string product = d.ProductString ?? "(unknown)";
                if (product.Length > 40) product = product.Substring(0, 37) + "...";
                string mfg = d.ManufacturerString ?? "";
                Console.WriteLine($"  {vidpid,-12} {usage,-16} {product,-40} {mfg}");
            }
            Console.WriteLine();
            Console.WriteLine("  Usage: HIDMaestroTest extract-profile <vid> <pid>");
            return 0;
        }

        if (args.Length < 2)
            return Error("Usage: extract-profile <vid> <pid>");
        if (!TryParseHex(args[0], out ushort vid)) return Error($"Bad vid: {args[0]}");
        if (!TryParseHex(args[1], out ushort pid)) return Error($"Bad pid: {args[1]}");

        try
        {
            var profile = HMDeviceExtractor.ExtractByVidPid(vid, pid);
            string json = HMDeviceExtractor.ToJson(profile);
            Console.Write(json);
            return 0;
        }
        catch (Exception ex)
        {
            return Error(ex.Message);
        }
    }

    // ── emulate-file ──
    //
    // Load a single profile JSON from disk and create a virtual from it.
    // Requires admin. Useful for round-trip verification: extract a profile
    // via HIDMaestroProfileExtractor (or the CLI's extract-profile), save
    // it to a file, then deploy it here to see if the virtual behaves
    // the same as the real device.

    static int EmulateFileCommand(string[] args)
    {
        if (args.Length < 1)
            return Error("Usage: emulate-file <path-to-profile.json>");

        string path = args[0];
        if (!System.IO.File.Exists(path))
            return Error($"File not found: {path}");

        using var ctx = new HMContext(s_backend);
        string dir = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(path))!;
        // HMContext loads all *.json from a directory. Copy the single file
        // to a temp dir so we load exactly what the user specified, not
        // siblings of the same file.
        string tmp = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
            "HIDMaestroEmulate-" + Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(tmp);
        try
        {
            string dest = System.IO.Path.Combine(tmp, System.IO.Path.GetFileName(path));
            System.IO.File.Copy(path, dest);
            int loaded = ctx.LoadProfilesFromDirectory(tmp);
            if (loaded == 0)
                return Error("No profiles parsed from the file.");
            Console.WriteLine($"  Loaded {loaded} profile(s) from {path}");

            Console.Write("  Installing driver... ");
            ctx.InstallDriver();
            Console.WriteLine("OK");

            var profile = ctx.AllProfiles.First();
            if (!profile.IsDeployable)
                return Error($"Profile '{profile.Id}' has no descriptor; cannot deploy.");

            Console.Write($"  Creating {profile.Name} (VID_{profile.VendorId:X4}&PID_{profile.ProductId:X4})... ");
            using var ctrl = ctx.CreateController(profile);
            Console.WriteLine("OK");
            Console.WriteLine();
            Console.WriteLine("  ==== READY ==== virtual live; open joy.cpl / chrome://gamepad to inspect");
            Console.WriteLine("  Holding for 3 minutes (press Ctrl+C to exit early)");

            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < 180_000)
            {
                double t = sw.Elapsed.TotalSeconds;
                var state = new HMGamepadState
                {
                    Axes = HMGamepadStateHelpers.StandardAxes(ctrl.Profile,
                        leftStickX:   (float)((Math.Cos(t * 2 * Math.PI) + 1) / 2),
                        leftStickY:   (float)((Math.Sin(t * 2 * Math.PI) + 1) / 2),
                        rightStickX:  (float)((Math.Cos(t * Math.PI) + 1) / 2),
                        rightStickY:  (float)((Math.Sin(t * Math.PI) + 1) / 2),
                        leftTrigger:  (float)(0.5 + 0.5 * Math.Sin(t)),
                        rightTrigger: (float)(0.5 + 0.5 * Math.Cos(t))),
                };
                ctrl.SubmitState(in state);
                Thread.Sleep(8);
            }
            Console.WriteLine("  Done.");
            return 0;
        }
        finally
        {
            try { System.IO.Directory.Delete(tmp, recursive: true); } catch { }
        }
    }

    // ── make-custom-profile ──
    //
    // Build a PadForge-style custom profile (BEEF:F000 faux-VID convention,
    // 2x16-bit sticks + 2x8-bit triggers + 1 hat + 11 buttons, gamepad
    // collection) via HMProfileBuilder + HidDescriptorBuilder and write it
    // as JSON to <out-dir>. The regression battery uses this to author a
    // custom profile on disk, then loads it via `emulate --profile-dir
    // <dir>` so swap commands can target it by ID.
    //
    // This is the same API surface PadForge uses to construct its own
    // Custom profile (see HMaestroProfileCatalog.BuildCustomProfile in
    // the PadForge source): testing this round-trip ensures the SDK's
    // custom-profile path gets the same swap-teardown coverage as the
    // embedded catalog profiles.
    static int MakeCustomProfile(string[] args)
    {
        if (args.Length < 1)
            return Error("Usage: make-custom-profile <out-dir> [id] [vid-hex] [pid-hex]");
        string outDir = args[0];
        string id = args.Length > 1 ? args[1] : "padforge-custom";
        ushort vid = args.Length > 2 ? Convert.ToUInt16(args[2], 16) : (ushort)0xBEEF;
        ushort pid = args.Length > 3 ? Convert.ToUInt16(args[3], 16) : (ushort)0xF000;

        // Mirror PadForge's HMaestroProfileCatalog.BuildCustomProfile:
        // 2 16-bit sticks, 2 16-bit triggers, 1 hat switch, 11 buttons,
        // gamepad collection. Triggers raised from 8-bit to 16-bit
        // 2026-04-26 to match PadForge's bump for full precision
        // (65,536 levels per trigger). Still byte-aligned per
        // HidDescriptorBuilder's bits%8==0 constraint, so no Const-pad
        // phantom-axis risk in Chromium's RawInput parser.
        byte[] descriptor = new HidDescriptorBuilder()
            .Gamepad()
            .AddStick("Left", 16)
            .AddStick("Right", 16)
            .AddTrigger("Left", 16)
            .AddTrigger("Right", 16)
            .AddHat()
            .AddButtons(11)
            .Build();

        // Hex-encode for the JSON. Profiles in the embedded catalog use
        // lowercase hex without separators (see profiles/amazon/luna-usb.json).
        string descHex = Convert.ToHexString(descriptor).ToLowerInvariant();

        // Match the field names + casing used by the embedded JSONs.
        var json = new System.Text.StringBuilder();
        json.AppendLine("{");
        json.AppendLine($"  \"id\": \"{id}\",");
        json.AppendLine($"  \"name\": \"PadForge Custom (regression)\",");
        json.AppendLine($"  \"vendor\": \"Custom\",");
        json.AppendLine($"  \"vid\": \"0x{vid:X4}\",");
        json.AppendLine($"  \"pid\": \"0x{pid:X4}\",");
        json.AppendLine($"  \"productString\": \"PadForge Game Controller\",");
        json.AppendLine($"  \"manufacturerString\": \"PadForge\",");
        json.AppendLine($"  \"type\": \"gamepad\",");
        json.AppendLine($"  \"connection\": \"usb\",");
        json.AppendLine($"  \"descriptor\": \"{descHex}\",");
        json.AppendLine($"  \"inputReportSize\": null,");
        json.AppendLine($"  \"notes\": \"Synthesized via HMProfileBuilder+HidDescriptorBuilder, mirrors PadForge's HMaestroProfileCatalog.BuildCustomProfile.\"");
        json.AppendLine("}");

        System.IO.Directory.CreateDirectory(outDir);
        string outPath = System.IO.Path.Combine(outDir, $"{id}.json");
        System.IO.File.WriteAllText(outPath, json.ToString());
        Console.WriteLine($"  Wrote custom profile JSON: {outPath}");
        Console.WriteLine($"    id: {id}");
        Console.WriteLine($"    VID/PID: 0x{vid:X4}/0x{pid:X4}");
        Console.WriteLine($"    descriptor: {descriptor.Length} bytes");
        return 0;
    }

    // ── sdk-demo ──

    /// <summary>Minimal SDK consumer demo: exercises HMContext → CreateController → SubmitState.
    /// Creates one controller, feeds a left-stick circle for 5s, then cleans up.</summary>
    static int SdkDemo(string[] args)
    {
        string profileId = args.Length > 0 ? args[0] : "dualsense";
        Console.WriteLine("=== HIDMaestro SDK Demo ===\n");

        using var ctx = new HMContext(s_backend);
        int loaded = ctx.LoadDefaultProfiles();
        Console.WriteLine($"  Loaded {loaded} profiles (embedded)");

        Console.Write("  Installing driver... ");
        ctx.InstallDriver();
        Console.WriteLine("OK");

        var profile = ctx.GetProfile(profileId);
        if (profile == null) return Error($"Profile '{profileId}' not found");

        Console.Write($"  Creating controller ({profile.Name})... ");
        using var ctrl = ctx.CreateController(profile);
        Console.WriteLine("OK");

        Console.WriteLine("  Sending input (left stick circle, 5s)...");
        var sw = Stopwatch.StartNew();
        int frame = 0;
        while (sw.ElapsedMilliseconds < 5000)
        {
            double t = sw.Elapsed.TotalSeconds * 2 * Math.PI;
            var state = new HMGamepadState
            {
                Axes = HMGamepadStateHelpers.StandardAxes(ctrl.Profile,
                    leftStickX: (float)((Math.Cos(t) + 1) / 2),
                    leftStickY: (float)((Math.Sin(t) + 1) / 2)),
            };
            ctrl.SubmitState(in state);
            frame++;
            Thread.Sleep(4);
        }
        Console.WriteLine($"  Sent {frame} frames ({frame * 1000.0 / sw.ElapsedMilliseconds:F0} Hz)");

        Console.Write("  Disposing... ");
        ctrl.Dispose();
        ctx.Dispose();
        Console.WriteLine("OK\n=== Demo complete ===");
        return 0;
    }

    // ── probe-xusb / xusb-vibrate ──
    // Enumerates GUID_DEVINTERFACE_XUSB_DEVICE (0xec87f1e3-...) and lets us
    // fire the exact IOCTL Chrome fires for vibrate (0x8000A010, 9-byte input)
    // on any discovered interface.

    [StructLayout(LayoutKind.Sequential)]
    struct SP_DEVICE_INTERFACE_DATA
    {
        public int cbSize;
        public Guid InterfaceClassGuid;
        public int Flags;
        public IntPtr Reserved;
    }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct SP_DEVICE_INTERFACE_DETAIL_DATA
    {
        public int cbSize;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string DevicePath;
    }

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr SetupDiGetClassDevsW(ref Guid ClassGuid, IntPtr Enumerator,
        IntPtr hwndParent, int Flags);
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool SetupDiEnumDeviceInterfaces(IntPtr DeviceInfoSet, IntPtr DeviceInfoData,
        ref Guid InterfaceClassGuid, int MemberIndex, ref SP_DEVICE_INTERFACE_DATA DeviceInterfaceData);
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool SetupDiGetDeviceInterfaceDetailW(IntPtr DeviceInfoSet,
        ref SP_DEVICE_INTERFACE_DATA DeviceInterfaceData, ref SP_DEVICE_INTERFACE_DETAIL_DATA DeviceInterfaceDetailData,
        int DeviceInterfaceDetailDataSize, out int RequiredSize, IntPtr DeviceInfoData);
    [DllImport("setupapi.dll", SetLastError = true)]
    static extern bool SetupDiDestroyDeviceInfoList(IntPtr DeviceInfoSet);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern SafeFileHandle CreateFileW(string lpFileName, uint dwDesiredAccess,
        uint dwShareMode, IntPtr lpSecurityAttributes, uint dwCreationDisposition,
        uint dwFlagsAndAttributes, IntPtr hTemplateFile);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool DeviceIoControl(SafeFileHandle hDevice, uint dwIoControlCode,
        IntPtr lpInBuffer, uint nInBufferSize, IntPtr lpOutBuffer, uint nOutBufferSize,
        out uint lpBytesReturned, IntPtr lpOverlapped);

    static readonly Guid XusbInterfaceGuid = new Guid("EC87F1E3-C13B-4100-B5F7-8B84D54260CB");
    const uint IOCTL_XUSB_GET_INFORMATION = 0x80006000;
    const uint IOCTL_XUSB_GET_CAPABILITIES = 0x8000E004;
    const uint IOCTL_XUSB_SET_STATE = 0x8000A010;

    // Labels an XUSB interface by its bus and by whether HIDMaestro made
    // the device. Ownership is proved by hardware ID, as
    // DeviceManager.IsHidMaestroOwned proves it: the XUSB companion
    // carries root\HIDMaestroXUSB, and an xinputhid controller's HID child
    // is HIDMaestro's through its parent, which carries root\HIDMaestro. A
    // label read from the VID and PID named three Xbox identities only, and
    // gave a real pad of one of them the same label as a virtual.
    static string ClassifyXusbPath(string path)
    {
        string lower = path.ToLowerInvariant();
        bool usb = lower.StartsWith(@"\\?\usb#");
        bool hid = lower.StartsWith(@"\\?\hid#");
        bool bthle = lower.Contains(@"#{00001812-");
        var tags = new List<string>();
        if (usb) tags.Add("USB");
        else if (hid && bthle) tags.Add("HID-BTHLE");
        else if (hid) tags.Add("HID-CHILD");
        string? id = InstanceIdOfInterface(path);
        tags.Add(id != null && IsHidMaestroDevnode(id) ? "HIDMaestro" : "not HIDMaestro");
        if (id != null) tags.Add(id);
        return string.Join(" ", tags);
    }

    // An interface path is \\?\ and the device's instance ID with each
    // backslash written as #, then # and the interface class GUID.
    static string? InstanceIdOfInterface(string path)
    {
        if (!path.StartsWith(@"\\?\", StringComparison.Ordinal)) return null;
        string rest = path.Substring(4);
        int guid = rest.LastIndexOf("#{", StringComparison.Ordinal);
        return guid > 0 ? rest.Substring(0, guid).Replace('#', '\\') : null;
    }

    static bool IsHidMaestroDevnode(string instanceId)
    {
        if (DeviceManager.IsHidMaestroOwned(instanceId)) return true;
        string[] parts = instanceId.Split('\\');
        if (parts.Length != 3 || !parts[0].Equals("HID", StringComparison.OrdinalIgnoreCase)) return false;
        string? parent = DeviceManager.GetRegistryParentId(@"SYSTEM\CurrentControlSet\Enum\HID", parts[1], parts[2]);
        return parent != null && DeviceManager.IsHidMaestroOwned(parent);
    }

    static SafeFileHandle OpenXusbLikeChrome(string path)
    {
        const uint GENERIC_READ = 0x80000000;
        const uint GENERIC_WRITE = 0x40000000;
        const uint FILE_SHARE_READ = 0x01;
        const uint FILE_SHARE_WRITE = 0x02;
        const uint OPEN_EXISTING = 3;
        const uint FILE_ATTRIBUTE_NORMAL = 0x80;
        return CreateFileW(path, GENERIC_READ | GENERIC_WRITE,
            FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero,
            OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, IntPtr.Zero);
    }

    static List<string> EnumXusbInterfaces()
    {
        const int DIGCF_PRESENT = 0x02;
        const int DIGCF_DEVICEINTERFACE = 0x10;
        var guid = XusbInterfaceGuid;
        var result = new List<string>();
        IntPtr set = SetupDiGetClassDevsW(ref guid, IntPtr.Zero, IntPtr.Zero,
            DIGCF_PRESENT | DIGCF_DEVICEINTERFACE);
        if (set == new IntPtr(-1)) return result;
        try
        {
            int index = 0;
            while (true)
            {
                var ifdata = new SP_DEVICE_INTERFACE_DATA { cbSize = Marshal.SizeOf<SP_DEVICE_INTERFACE_DATA>() };
                if (!SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref guid, index, ref ifdata)) break;
                var detail = new SP_DEVICE_INTERFACE_DETAIL_DATA { cbSize = IntPtr.Size == 8 ? 8 : 6 };
                SetupDiGetDeviceInterfaceDetailW(set, ref ifdata, ref detail,
                    Marshal.SizeOf<SP_DEVICE_INTERFACE_DETAIL_DATA>(), out _, IntPtr.Zero);
                result.Add(detail.DevicePath);
                index++;
            }
        }
        finally { SetupDiDestroyDeviceInfoList(set); }
        return result;
    }

    static string HexSlice(byte[] buf, int len)
    {
        if (len <= 0) return "(none)";
        var sb = new StringBuilder();
        for (int i = 0; i < Math.Min(len, buf.Length); i++) sb.Append($"{buf[i]:X2} ");
        return sb.ToString().TrimEnd();
    }

    static string Win32ErrName(int err) => err switch
    {
        2 => "FILE_NOT_FOUND",
        3 => "PATH_NOT_FOUND",
        5 => "ACCESS_DENIED",
        6 => "INVALID_HANDLE",
        31 => "GEN_FAILURE",
        50 => "NOT_SUPPORTED",
        87 => "INVALID_PARAMETER",
        1168 => "NOT_FOUND",
        _ => "?"
    };

    static int ProbeXusb(string[] args)
    {
        if (args.Length == 3 && args[0] == "--record") return ProbeXusbRecord(args[1], args[2]);
        if (args.Length != 0) return Error("Usage: probe-xusb [--record <out-dir> <profile-id>]");
        Console.WriteLine("=== XUSB interface probe ===\n");
        var paths = EnumXusbInterfaces();
        if (paths.Count == 0)
        {
            Console.WriteLine("No XUSB-interface devices returned by SetupDi.");
            return 0;
        }
        Console.WriteLine($"Found {paths.Count} XUSB interface(s):\n");
        for (int i = 0; i < paths.Count; i++)
        {
            string path = paths[i];
            Console.WriteLine($"[{i}] {ClassifyXusbPath(path)}");
            Console.WriteLine($"    {path}");
            using var h = OpenXusbLikeChrome(path);
            if (h.IsInvalid)
            {
                int err = Marshal.GetLastWin32Error();
                Console.WriteLine($"    CreateFile: FAIL  err={err} ({Win32ErrName(err)})");
                Console.WriteLine();
                continue;
            }
            Console.WriteLine($"    CreateFile: OK");

            byte[] outBuf = new byte[64];
            var outPin = GCHandle.Alloc(outBuf, GCHandleType.Pinned);
            byte[] in3 = new byte[] { 0x01, 0x01, 0x00 };
            var in3Pin = GCHandle.Alloc(in3, GCHandleType.Pinned);
            try
            {
                Array.Clear(outBuf);
                bool ok = DeviceIoControl(h, IOCTL_XUSB_GET_INFORMATION,
                    IntPtr.Zero, 0, outPin.AddrOfPinnedObject(), 12, out uint ret, IntPtr.Zero);
                Console.WriteLine($"    GET_INFORMATION: ok={ok} err={Marshal.GetLastWin32Error()} returned={ret} bytes={HexSlice(outBuf, (int)ret)}");

                Array.Clear(outBuf);
                ok = DeviceIoControl(h, IOCTL_XUSB_GET_CAPABILITIES,
                    in3Pin.AddrOfPinnedObject(), 3, outPin.AddrOfPinnedObject(), 24, out ret, IntPtr.Zero);
                Console.WriteLine($"    GET_CAPABILITIES[24]: ok={ok} err={Marshal.GetLastWin32Error()} returned={ret} bytes={HexSlice(outBuf, (int)ret)}");

                // Also fire the EXTENDED variant: WGI uses 36-byte request. Input byte[0]=0x02 is the variant flag.
                Array.Clear(outBuf);
                byte[] inEx = new byte[] { 0x02, 0x01, 0x00 };
                var inExPin = GCHandle.Alloc(inEx, GCHandleType.Pinned);
                try
                {
                    ok = DeviceIoControl(h, IOCTL_XUSB_GET_CAPABILITIES,
                        inExPin.AddrOfPinnedObject(), 3, outPin.AddrOfPinnedObject(), 36, out ret, IntPtr.Zero);
                    Console.WriteLine($"    GET_CAPABILITIES[36]: ok={ok} err={Marshal.GetLastWin32Error()} returned={ret} bytes={HexSlice(outBuf, (int)ret)}");
                }
                finally { inExPin.Free(); }
            }
            finally { outPin.Free(); in3Pin.Free(); }
            Console.WriteLine();
        }
        Console.WriteLine("To vibrate: HIDMaestroTest xusb-vibrate <index> [hex_9_bytes]");
        return 0;
    }

    // probe-xusb --record <out-dir> <profile-id>: the answers of the one
    // HIDMaestro XUSB companion present, for device_oracle_check's
    // compare-live mode, in its golden format (case live-xusb-<profile-id>).
    // The caller holds a controller of that profile while this runs. The
    // companion's interface is SWD#HIDMAESTRO#<token>#{EC87F1E3-...}
    // (SwdDeviceFactory.Create with enumerator HIDMAESTRO,
    // DeviceOrchestrator.cs:909-916), so a real XInput pad is never
    // recorded. Fails unless exactly one is present.
    //
    // Stream xusb/<profile-id>/<ioctl> per IOCTL: request (the input bytes),
    // ok, error (u32, 0 on success), returned (u32), bytes (the returned
    // bytes). The IOCTLs are the three the text mode sends, and the battery
    // and base-bus reads xinput sends, with OpenXInput's buffers (6af3c14
    // OpenXinput.cpp): battery in {XUSBVersion 0x0102, user index 0,
    // BATTERY_DEVTYPE_GAMEPAD} out 4 (GetBatteryInformation, 2684-2710,
    // structs 327-338), base bus in {XUSBVersion 0x0104, 2} padded to 36,
    // out 949 (GetBaseBusInformation, 2643-2662, structs 284-325).
    const uint IOCTL_XUSB_GET_BATTERY_INFORMATION = 0x8000E018;
    const uint IOCTL_XUSB_GET_INFORMATION_EX = 0x8000E3FC;

    static int ProbeXusbRecord(string outDir, string profileId)
    {
        Console.WriteLine($"=== XUSB companion answers for {profileId}, recorded for device_oracle_check ===");
        // The interface can arrive after the create returns, so wait for it.
        List<string> ours;
        var wait = Stopwatch.StartNew();
        while ((ours = EnumXusbInterfaces()
                   .Where(p => p.Contains("#HIDMAESTRO#", StringComparison.OrdinalIgnoreCase)).ToList()).Count == 0
               && wait.ElapsedMilliseconds < 120000)
            Thread.Sleep(200);
        if (ours.Count != 1)
            return Error($"{ours.Count} HIDMaestro XUSB interfaces are present, the record needs exactly one");
        using var h = OpenXusbLikeChrome(ours[0]);
        if (h.IsInvalid)
            return Error($"CreateFile failed, error {Marshal.GetLastWin32Error()}");

        var baseBus = new byte[36];
        baseBus[0] = 0x04; baseBus[1] = 0x01; baseBus[2] = 0x02;
        var requests = new (string name, uint code, byte[] input, int outLen)[]
        {
            ("get-information", IOCTL_XUSB_GET_INFORMATION, Array.Empty<byte>(), 12),
            ("get-capabilities-24", IOCTL_XUSB_GET_CAPABILITIES, new byte[] { 0x01, 0x01, 0x00 }, 24),
            ("get-capabilities-36", IOCTL_XUSB_GET_CAPABILITIES, new byte[] { 0x02, 0x01, 0x00 }, 36),
            ("get-battery-information", IOCTL_XUSB_GET_BATTERY_INFORMATION, new byte[] { 0x02, 0x01, 0x00, 0x00 }, 4),
            ("get-information-ex", IOCTL_XUSB_GET_INFORMATION_EX, baseBus, 949),
        };
        using var rec = new LiveRecorder(outDir, "live-xusb-" + profileId);
        foreach (var (name, code, input, outLen) in requests)
        {
            var inBuf = new byte[Math.Max(input.Length, 1)];
            input.CopyTo(inBuf, 0);
            var outBuf = new byte[outLen];
            var inPin = GCHandle.Alloc(inBuf, GCHandleType.Pinned);
            var outPin = GCHandle.Alloc(outBuf, GCHandleType.Pinned);
            bool ok;
            int err;
            uint ret;
            try
            {
                ok = DeviceIoControl(h, code,
                    input.Length == 0 ? IntPtr.Zero : inPin.AddrOfPinnedObject(), (uint)input.Length,
                    outPin.AddrOfPinnedObject(), (uint)outLen, out ret, IntPtr.Zero);
                err = ok ? 0 : Marshal.GetLastWin32Error();
            }
            finally { inPin.Free(); outPin.Free(); }
            rec.Stream($"xusb/{profileId}/{name}");
            rec.Out("request", input);
            rec.OutByte("ok", ok ? (byte)1 : (byte)0);
            rec.OutU32("error", (uint)err);
            rec.OutU32("returned", ret);
            rec.Out("bytes", outBuf.AsSpan(0, (int)Math.Min(ret, (uint)outLen)));
            Console.WriteLine($"    {name}: ok={ok} err={err} returned={ret} bytes={HexSlice(outBuf, (int)ret)}");
        }
        rec.Save();
        Console.WriteLine($"  wrote {outDir}");
        return 0;
    }

    static int XusbVibrate(string[] args)
    {
        if (args.Length == 0)
            return Error("Usage: xusb-vibrate <index> [hex_9_bytes]");
        if (!int.TryParse(args[0], out int idx)) return Error("index must be integer");

        byte[] payload;
        if (args.Length >= 2)
        {
            string hex = args[1].Replace(" ", "").Replace("-", "");
            if (hex.Length != 18) return Error($"payload must be 9 bytes (18 hex chars), got {hex.Length}");
            payload = new byte[9];
            for (int i = 0; i < 9; i++) payload[i] = Convert.ToByte(hex.Substring(i * 2, 2), 16);
        }
        else
            payload = new byte[] { 0x00, 0x08, 0x00, 0x7F, 0x7F, 0x00, 0x00, 0x00, 0x00 };

        var paths = EnumXusbInterfaces();
        if (idx < 0 || idx >= paths.Count) return Error($"index out of range (have {paths.Count})");

        string path = paths[idx];
        Console.WriteLine($"Target: [{idx}] {ClassifyXusbPath(path)}");
        Console.WriteLine($"        {path}");
        Console.WriteLine($"Payload (9 bytes): {HexSlice(payload, 9)}");

        using var h = OpenXusbLikeChrome(path);
        if (h.IsInvalid)
        {
            int err = Marshal.GetLastWin32Error();
            Console.WriteLine($"CreateFile FAIL err={err} ({Win32ErrName(err)})");
            return 1;
        }
        var pin = GCHandle.Alloc(payload, GCHandleType.Pinned);
        try
        {
            bool ok = DeviceIoControl(h, IOCTL_XUSB_SET_STATE,
                pin.AddrOfPinnedObject(), 9, IntPtr.Zero, 0, out uint ret, IntPtr.Zero);
            Console.WriteLine($"SET_STATE start: ok={ok} err={Marshal.GetLastWin32Error()} returned={ret}");
            Thread.Sleep(1000);
            byte[] stop = new byte[9];
            var stopPin = GCHandle.Alloc(stop, GCHandleType.Pinned);
            try
            {
                ok = DeviceIoControl(h, IOCTL_XUSB_SET_STATE,
                    stopPin.AddrOfPinnedObject(), 9, IntPtr.Zero, 0, out ret, IntPtr.Zero);
                Console.WriteLine($"SET_STATE stop:  ok={ok} err={Marshal.GetLastWin32Error()} returned={ret}");
            }
            finally { stopPin.Free(); }
        }
        finally { pin.Free(); }
        return 0;
    }
}
