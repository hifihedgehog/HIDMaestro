// Two or more programs that embed HIDMaestro on one machine.
//
//   A. Two programs create a controller with no identity key. Each gets
//      its own transport index and identity, and in one capture window
//      each device carries only its own program's input.
//   B. A second program asks for an identity key a live program holds.
//      Its create is refused with HMResourceInUseException naming the
//      owner, and the first program's devices never change.
//   C. A second program runs InstallDriver and a create while the first
//      streams. The first program's devnodes, XInput slot, WGI entry and
//      Raw Input entry stay as they were, and its stream does not stall:
//      the 99th percentile of its frame gaps stays under ten times its
//      own one-program figure.
//   D. A program killed with TerminateProcess. The next sweep of a live
//      program, or the start of a new one, removes the killed program's
//      devices and releases its registry ledger holds, and leaves the live
//      program's controller running.
//   E. Mixed SDK versions, under the design note's decision (c): "the V2
//      controllers take precedence over and supersede the V1". Beside a
//      live v1.12.0 program the new SDK adds its driver and its
//      controllers run on it, and the v1.12.0 program's controller keeps
//      its device and driver. Then each install policy branch: upgrade
//      when nobody uses the older driver, a v1.12.0 program on a machine
//      with a newer driver, a live v1.11.0 program, beside which the new
//      SDK adds its driver too, and a driver newer than the SDK, which is
//      never replaced. A program that never calls InstallDriver gets the
//      same from its first create, beside a running v1.12.0 program's
//      controller and once every v1.12.0 controller is gone, and its
//      controllers work: input, a Sony feature answer, an XUSB interface
//      (SectionECreate.cs). A v1.12.0 program's Xbox 360 controller writes
//      a filter on the record of a running DualShock 4's parent, and the
//      next create of the DualShock 4 takes it off. Each of its creates
//      sets its own driver up, and a create over a record of an earlier
//      life installs this release's again (SectionEOldFilter.cs).
//      "oldfilter" runs those two alone. The v1.11.0 program's cleanup
//      deletes the joy.cpl keys under the Microsoft, Sony and VID 0000
//      prefixes, which go back as they were once it ends (OemSnapshot.cs),
//      as they do after M's.
//   F. Two programs call InstallDriver at the same moment on a machine
//      without the driver. One deploys, the other finds it current, and
//      both succeed.
//   G. Two composite controllers on USB/IP. One program's sweep leaves
//      the other's import attached. Killing one lets the other remove it.
//   H. A program killed while a child process it started still runs. Its
//      ownership claim goes with it, and another program can take the
//      same identity at once.
//   I. Staging. The driver payload and hmswd.exe stage under
//      %ProgramFiles%\HIDMaestro\Staging, every directory on the path is
//      Administrators/SYSTEM-write-only, and nothing is left in %TEMP%. A
//      staging root a non-administrator could write is repaired before use.
//      A staged tool overwritten with different bytes of the same length
//      is restored from the embedded copy on the next use. A deploy prunes
//      the staging of versions no running program uses, a staging
//      directory replaced by a link is moved aside rather than followed,
//      and a temporary file a process left when it ended mid-write is
//      removed. A running program's staged tool library or manifest,
//      removed or changed, is restored before its next deploy. A deploy's
//      prune never removes the staging another build's program reaches
//      while the prune runs. A %ProgramData%\HIDMaestro an upgrade finds,
//      owned by Administrators with an OpenVR file held open, is reset
//      where it is, one a program that is not elevated made is moved aside,
//      or refused when it cannot move, and the OpenVR driver's files come
//      back at their registered path. While hmswd.exe is held for its run,
//      no process can write or rename it, or rename its directory, the
//      build's above it or the root.
//      SectionIDeploy.cs has the detail. Battery S72 runs this section.
//   J. A record a killed program left names a transport index and an
//      identity that a running program holds now: a v1.12.0 program, and a
//      program on this SDK whose own record names them too. A sweep leaves
//      the running program's controller alone.
//   K. A keyless program killed and started again, creating without
//      InstallDriver: it gets the killed program's transport index and
//      identity back.
//   L. A program that only creates composites, killed: the next one's first
//      create removes its record.
//   M. A v1.11.0 program's keyed Xbox 360 controller, left when the program
//      was killed. A create of the same key on another transport index takes
//      its XUSB companion over, restarts it on the new index, and XInput
//      reads the new program's input. Then controllers of this release that
//      killed programs left, and creates of other kinds under their keys in
//      one program that has already cleaned up: the old devices go before
//      the new ones are made. A wireless Xbox 360 pad made over a wired one
//      reads as wireless in XInput, though both companions have one device
//      ID. A create of an Xbox 360 pad leaves the filter xinputhid on no
//      record. Last, a killed program's Xbox Bluetooth pad that another program
//      has open: a create of the same pad under its key makes the pad again,
//      and the new one answers HID calls and XInput. "heldpad" runs that part
//      alone. "--no-mice" after the section letters leaves out the pairs with
//      a mouse, for a run on a machine somebody works on. The battery passes
//      neither.
//   N. A running program's controller whose devices are not present yet
//      holds an older driver: InstallDriver adds its own beside it and
//      removes nothing, and once that program is gone finds it current.
//   O. Another running program, with no controller, keeps the driver
//      packages through RemoveAllVirtualControllers(). Once it is gone they
//      go. The public DriverBuilder.RemoveOldDriverPackages() follows the
//      same rule.
//   P. A program's create after another program removed the driver
//      deploys it again and succeeds.
//   Q. A create waits for a deploy that holds the deploy lock, and so does
//      the public DriverBuilder.SignDrivers(). GenerateCatalogs() catalogs
//      what SignDrivers() signed, and InstallDrivers() returns false when it
//      installed nothing.
//   R. A program that has only staged names its staging in its record, and
//      a deploy keeps the staging a running program's record names.
//   S. Two deploys in one program, with another program's uninstall
//      between them: both succeed, and the driver staging still holds the
//      embedded binaries after a deploy, since each deploy signs its own copy.
//   T. A set a deploy left incomplete, this build's XUSB package gone and
//      its main package installed: InstallDriver adds the missing package,
//      and an Xbox 360 controller, which needs it, creates. With the record
//      of the install gone, InstallDriver finds this build's packages at
//      their own stamps. An older driver missing its XUSB package is
//      upgraded by a create that never called InstallDriver. A running
//      v1.12.0 program's XUSB companion stays on its package when this
//      build's is added. The tool runner returns a tool's output to its
//      last line, and gives up on output a child of the tool keeps open.
//   U. A create that fails after it claimed an index and an identity
//      gives both back. SectionU.cs has the detail.
//   V. USB/IP re-attach attempts and dropped imports of composites: a
//      killed program's port taken over, sweeps beside live programs, a
//      running program's own composite losing its connection, and an exit
//      right after such a loss. SectionV.cs has the detail.
//   W. Sweeps, owner records and the exit handler against programs
//      running beside them: a record deleted while another program reads
//      the records, a device no record names whose claims a running
//      program holds, a sweep whose create of another program lands
//      between its census and its removal, a v1.12.0 program's later
//      creates, a lease nothing references, an exit while a create is in
//      flight, a program's own exit handler that creates or disposes, and
//      the removal of v1.11.0 GameInput tables. SectionW.cs has the detail.
//   X. Machine-wide names a program that is not elevated creates first:
//      the deploy lock, the registry ledger's lock, the claim pipes, and a
//      transport index's events and sections. Each is created by a thread
//      of this probe that impersonates such a program, and HIDMaestro's
//      deploy, sweep and create neither hang nor use it. SectionX.cs.
//      "--x-parts=<digits>" after the section letters runs only those
//      parts. Part 8, how long v1.12.0 holds its ledger mutex, runs only
//      when named there, never in S71, and only inside lane T's Windows
//      Sandbox, which sets HIDMAESTRO_X8_SANDBOX=1: it churns devices with
//      v1.12.0 code. Named anywhere else, the run stops before its first
//      step.
//   Y. The driver's StopEvent and OutputEvent admit no program that is
//      not elevated, and an owner pipe such a program makes for a killed
//      program's index keeps none of its devices. SectionY.cs has the
//      detail.
//   Z. pnputil from System32 and a runner that returns at its timeout,
//      transport work under a lock of its own with its progress raised
//      outside it, a timed-out repair that keeps the lock, the legacy check
//      without the lock, the wait for a running usbip-win2 installer, the
//      registry ledger's lock free during a WinUSB restore, the WinUSB
//      package under the deploy lock, a binding that follows a re-import, a
//      claim during a sweep, the test certificate under the deploy lock, a
//      bind whose devnode leaves, a dispose during a bind, and a bound
//      adapter that loses its connection. SectionZ.cs and DroppedImport.cs
//      have the detail.
//   S71 runs A to H and J to Z, and S72 runs I
//   (test/regression/README.md).
//
// On a machine whose backend is USB/IP (Windows refuses HIDMaestro's
// driver package there, or HIDMAESTRO_BACKEND says usbip), this SDK
// installs no driver package and its controllers run on USB/IP. The
// sections whose subject is this SDK's driver package, its staging, its
// install and upgrade policy or the driver's own events (E, F, I, M, N, O,
// P, Q, R, S, T, Y) print their own condition there and run nothing. J
// needs a v1.12.0 program, which runs only on HIDMaestro's UMDF2 driver,
// and prints its condition where Windows refuses the package, as do W5, W6
// and W11 to W13 for their v1.12.0 and v1.11.0 programs. Every other
// section runs on whichever backend each create resolves to.
//
// "child-paths" [sandbox] checks the 0xCA invariant, no two HID children
// on one device instance path, while a v1.12.0 program and this release
// create one identity key in turn, and runs only inside lane T's Windows
// Sandbox. ChildPathRivals.cs has the detail.
//
// "capture <out dir>" records what the driver answers a v1.12.0 program,
// and what it does with the values a killed v2.0.0 program leaves, in
// device_oracle_check's golden format. V1Capture.cs has the detail.
//
// Each program is a peer process (this binary with --peer, or the same
// source built against an older release under legacy\). Requires
// elevation, except "offline", which runs the checks in Offline.cs. Exit 0 PASS / 1 FAIL / 2 when another program that embeds
// HIDMaestro is running.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.Win32;
using Windows.Gaming.Input;

internal static partial class Program
{
    static int s_total, s_failures;

    // Whether section M leaves out its pairs with a mouse.
    static bool s_noMice;

    static void Check(string name, bool ok, string detail = "")
    {
        s_total++;
        if (!ok) s_failures++;
        Console.WriteLine($"  [{(ok ? "PASS" : "FAIL")}] {name}{(detail.Length > 0 ? "  " + detail : "")}");
    }

    static bool Ok(string reply) => reply.StartsWith("OK", StringComparison.Ordinal);

    static bool WaitFor(Func<bool> cond, int ms)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < ms) { if (cond()) return true; Thread.Sleep(50); }
        return cond();
    }

    /// <summary>Whether a process runs elevated. An unelevated process
    /// cannot create, remove or sweep a device, so another lane's offline
    /// probe with the SDK loaded is no consumer while a live run holds the
    /// bench. A token that cannot be read counts as elevated.</summary>
    static class ConsumerElevation
    {
        [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
        static extern System.IntPtr OpenProcess(uint access, bool inherit, int pid);
        [System.Runtime.InteropServices.DllImport("kernel32.dll")]
        static extern bool CloseHandle(System.IntPtr h);
        [System.Runtime.InteropServices.DllImport("advapi32.dll", SetLastError = true)]
        static extern bool OpenProcessToken(System.IntPtr process, uint access, out System.IntPtr token);
        [System.Runtime.InteropServices.DllImport("advapi32.dll", SetLastError = true)]
        static extern bool GetTokenInformation(System.IntPtr token, int cls, out int value, int length, out int returned);

        // PROCESS_QUERY_LIMITED_INFORMATION, TOKEN_QUERY, TokenElevation (20).
        public static bool IsElevated(int pid)
        {
            System.IntPtr p = OpenProcess(0x1000, false, pid);
            if (p == System.IntPtr.Zero) return true;
            try
            {
                if (!OpenProcessToken(p, 0x0008, out System.IntPtr t)) return true;
                try { return !GetTokenInformation(t, 20, out int v, 4, out _) || v != 0; }
                finally { CloseHandle(t); }
            }
            finally { CloseHandle(p); }
        }
    }

    /// <summary>Another process that holds machine-wide HIDMaestro state:
    /// one a live owner record names, or one with a 1.x HIDMaestro.Core.dll
    /// loaded (probe_common\SdkConsumers.cs).</summary>
    static string? FindLiveSdkConsumer() => SdkConsumers.Find(ConsumerElevation.IsElevated);

    static int Main(string[] args)
    {
        if (IsPlanted()) return Planted(args);
        // Every process the probe starts has no window, and a loader failure
        // in one returns an exit code, never a dialog. Set before any mode
        // that starts one: offline starts peers and cmd.exe, phantomgate
        // starts children.
        Native.SetErrorMode(Native.SEM_FAILCRITICALERRORS | Native.SEM_NOGPFAULTERRORBOX | Native.SEM_NOOPENFILEERRORBOX);
        if (args.Length > 0 && args[0] == "offline") return Offline(args.Length > 1 ? args[1] : null);
        if (args.Length > 0 && args[0] == "--peer")
        {
            Peer.Extra = PeerZ.Run;
            return Peer.Run();
        }
        if (args.Length > 0 && args[0] == "phantomclaims") return PhantomClaims();
        if (args.Length > 0 && args[0] == "phantomgate") return PhantomGate();
        if (args.Length > 2 && args[0] == "phantomgate-child") return PhantomGateChild(args[1], args[2]);
        if (args.Length > 1 && args[0] == "firstcall" && !args.Contains("phantoms"))
            return FirstCallTimes(RunCount(args), makePhantoms: false, args.Contains("inexit"));
        if (args.Length > 1 && args[0] == "firstcall-child") return FirstCallChild(args[1], args.Contains("inexit"));
        // Its SDK loads only where the child asks for it.
        if (args.Length > 1 && args[0] == "exitcut-child") return ExitCutChild(args[1] == "early");
        if (args.Length > 0 && args[0] == "capture") return Capture(args);
        if (args.Length > 0 && args[0] == "child-paths") return ChildPathRivals();
        if (args.Length > 0 && args[0] == "lists") return Lists(args[1..]);

        Console.WriteLine("=== Programs that embed HIDMaestro, side by side ===");
        string only = args.Length > 0 ? args[0].ToUpperInvariant() : "ABCDEFGHIJKLMNOPQRSTUVWXYZ";
        s_noMice = args.Contains("--no-mice");
        // X8 churns devices with v1.12.0 code and runs only inside lane T's
        // sandbox. Named anywhere else, the whole run stops here, before
        // any cleanup, deploy or section touches the machine.
        if (X8Named(only) && !X8InSandbox(out string markers))
        {
            Check("X8: runs only inside lane T's Windows Sandbox", false, $"{markers}. Nothing was run.");
            Console.WriteLine($"=== {s_total - s_failures}/{s_total} checks passed ===");
            return 1;
        }
        string? consumer = FindLiveSdkConsumer();
        if (consumer != null)
        {
            Console.WriteLine($"  [SKIP] {consumer} is running and shares the SDK's devices.");
            return 2;
        }

        if (args.Length > 1 && args[0] == "removaltimes")
        {
            Clean(startNext: false);
            int rc = RemovalTimes(int.Parse(args[1], System.Globalization.CultureInfo.InvariantCulture),
                args.Length > 2 ? args[2] : "xbox",
                args.Length > 3 ? int.Parse(args[3], System.Globalization.CultureInfo.InvariantCulture) : 4);
            Clean(startNext: false);
            return rc;
        }
        if (args.Length > 2 && args[0] == "firstcall" && args.Contains("phantoms"))
        {
            Clean(startNext: false);
            int rc = FirstCallTimes(RunCount(args), makePhantoms: true, args.Contains("inexit"));
            Clean(startNext: false);
            return rc;
        }
        if (args.Length > 0 && args[0] == "exitcut")
        {
            Clean(startNext: false);
            int rc = ExitCut();
            Clean(startNext: false);
            return rc;
        }
        if (args.Length > 0 && args[0] is "heldpad" or "oldfilter")
        {
            var (section, part, body) = args[0] == "heldpad" ? ('M', "M4", (Action)SectionMHeldPad) : ('E', "E8 and E9", SectionEOldFilter);
            OemSnapshot.RestoreLeft();
            Clean(startNext: false);
            ReadMachineBackend();
            Console.WriteLine();
            if (NotOnThisBackend(section) is { } condition) Console.WriteLine($"  [SKIP] {part}: {condition}");
            else
            {
                try { body(); }
                catch (Exception ex) { Check($"{part} ran to the end", false, $"{ex.GetType().Name}: {ex.Message}"); }
                Clean(startNext: false);
            }
            Console.WriteLine($"=== {s_total - s_failures}/{s_total} checks passed ===");
            return s_failures == 0 ? 0 : 1;
        }
        if (args.Length > 1 && args[0] == "phantomtimes")
        {
            Clean(startNext: false);
            int rc = PhantomTimes(int.Parse(args[1], System.Globalization.CultureInfo.InvariantCulture));
            Clean(startNext: false);
            return rc;
        }
        OemSnapshot.RestoreLeft();
        Clean();
        ReadMachineBackend();
        var sections = new (char Id, string Title, Action Body)[]
        {
            ('A', "two programs with no identity key", SectionA),
            ('B', "one identity key in two programs", SectionB),
            ('C', "a second program starts while the first streams", SectionC),
            ('D', "a killed program's devices", SectionD),
            ('E', "mixed SDK versions", SectionE),
            ('F', "InstallDriver at the same moment in two programs", SectionF),
            ('G', "two composite controllers", SectionG),
            ('H', "a program killed while its child runs", SectionH),
            ('I', "staging under a protected directory", SectionI),
            ('J', "a killed program's record and a running program's controller", SectionJ),
            ('K', "a keyless program started again after a crash", SectionK),
            ('L', "a killed program that only created composites", SectionL),
            ('M', "a closed program's devices under a key another create takes", () => { SectionM(); SectionMOtherKinds(); SectionMHeldPad(); }),
            ('N', "an older driver and a create in flight", SectionN),
            ('O', "removing the packages while another program runs", SectionO),
            ('P', "a create after another program removed the driver", SectionP),
            ('Q', "a create during another program's deploy", SectionQ),
            ('R', "staging a running program uses", SectionR),
            ('S', "two deploys in one program", SectionS),
            ('T', "a driver set a deploy left incomplete", SectionT),
            ('U', "a create that fails after its claims", SectionU),
            ('V', "re-attach attempts a killed composite program leaves", SectionV),
            ('W', "sweeps, owner records and the exit handler", SectionW),
            ('X', "machine-wide names a program that is not elevated creates first", SectionX),
            ('Y', "the driver's events and a faked v1.12.0 owner pipe", SectionY),
            ('Z', "the transport's install and repair, the machine-wide locks and the WinUSB binding", SectionZ),
        };
        foreach (var (id, title, body) in sections)
        {
            if (!only.Contains(id)) continue;
            Console.WriteLine();
            Console.WriteLine($"{id}. {title}");
            if (NotOnThisBackend(id) is { } condition)
            {
                Console.WriteLine($"  [SKIP] {id}: {condition}");
                continue;
            }
            var section = Stopwatch.StartNew();
            double cleaning = s_cleanSeconds;
            try { body(); }
            catch (Exception ex) { Check($"{id} ran to the end", false, $"{ex.GetType().Name}: {ex.Message}"); }
            Clean();
            Console.WriteLine($"  ({id}: {section.Elapsed.TotalSeconds:F1} s, {s_cleanSeconds - cleaning:F1} s of it in cleanups)");
        }

        EndNextCleanup();
        Console.WriteLine();
        Console.WriteLine($"=== {s_total - s_failures}/{s_total} checks passed, {s_cleans} cleanups took {s_cleanSeconds:F1} s ===");
        return s_failures == 0 ? 0 : 1;
    }

    // What Auto resolves to on this machine, as a peer of this SDK reads it,
    // and whether HIDMAESTRO_BACKEND chose it. The probe itself never loads
    // the SDK.
    static string s_machineBackend = "Umdf2";
    static bool s_backendOverridden;
    // Whether Windows here refuses HIDMaestro's driver package, as the SDK
    // decides it, whatever HIDMAESTRO_BACKEND says.
    static bool s_refusesPackage;

    static void ReadMachineBackend()
    {
        using (var p = PeerProcess.Begin("backend").AwaitReady())
        {
            string reply = p.Send("backend");
            s_machineBackend = PeerProcess.Field(reply, "machine") ?? s_machineBackend;
            s_refusesPackage = PeerProcess.Field(reply, "refuses") == "true";
        }
        s_backendOverridden = string.Equals(Environment.GetEnvironmentVariable("HIDMAESTRO_BACKEND")?.Trim(), "usbip", StringComparison.OrdinalIgnoreCase);
        Console.WriteLine($"  backend: Auto resolves to {s_machineBackend} on this machine{(s_backendOverridden ? ", by HIDMAESTRO_BACKEND" : "")}, and Windows {(s_refusesPackage ? "refuses" : "installs")} HIDMaestro's driver package");
    }

    /// <summary>Why the v1.12.0 and v1.11.0 peers cannot run here, or null
    /// when they can: they run only on HIDMaestro's UMDF2 driver, which
    /// Windows on a machine whose backend is USB/IP without the override
    /// does not install.</summary>
    static string? LegacyPeersHaveNoDriver() =>
        s_refusesPackage
            ? "the v1.12.0 and v1.11.0 programs run only on HIDMaestro's UMDF2 driver, which Windows on this machine does not install"
            : null;

    /// <summary>The condition under which a section has no subject on this
    /// machine, or null when it runs.</summary>
    static string? NotOnThisBackend(char id)
    {
        if (s_machineBackend != "Usbip") return null;
        const string Driver = "this machine's backend is USB/IP, where this SDK installs no HIDMaestro driver package";
        switch (id)
        {
            case 'E': return $"the install policy between SDK versions decides which HIDMaestro driver package each program runs on, and {Driver}";
            case 'F': return $"two programs deploy HIDMaestro's driver package at once, and {Driver}";
            case 'I': return $"a deploy stages HIDMaestro's driver payload and hmswd.exe, and {Driver}";
            case 'M': return $"a create replaces a v1.11.0 program's XUSB companion on HIDMaestro's driver, and {Driver}";
            case 'N': case 'O': case 'P': case 'Q': case 'S': case 'T':
                return $"the section installs, removes or upgrades HIDMaestro's driver packages, and {Driver}";
            case 'R': return $"a deploy keeps the driver staging a running program's record names, and {Driver}";
            case 'Y': return $"the section tests the events HIDMaestro's UMDF2 driver opens, and {Driver}";
            case 'J':
                return LegacyPeersHaveNoDriver();
            default: return null;
        }
    }

    /// <summary>Remove every controller the sections left, through a peer
    /// so the probe itself never loads the SDK, and put the driver back.
    /// Each cleanup's peer is a new process. The next one is started as
    /// this one ends, so its start overlaps the next section. Until its
    /// first command it has only loaded the SDK, which takes no claim and
    /// writes no record (MachineClaims.EnsureOwner runs at the first call
    /// that needs it), so no section sees it as a running program. The
    /// timing modes pass <paramref name="startNext"/> false, so no start
    /// overlaps what they time.</summary>
    static void Clean(bool startNext = true)
    {
        var sw = Stopwatch.StartNew();
        var peer = s_nextCleanup ?? PeerProcess.Begin("cleanup");
        s_nextCleanup = null;
        using (var p = peer.AwaitReady())
        {
            p.Send("everything");
            p.Send("install bare");
        }
        if (startNext) s_nextCleanup = PeerProcess.Begin("cleanup");
        ReleaseXInputHandles();
        s_cleans++;
        s_cleanSeconds += sw.Elapsed.TotalSeconds;
    }

    /// <summary>XInput, loaded in this probe by sections C and M, keeps a
    /// handle to a slot's device after the device is removed, until the
    /// next XInputGetState on that slot. The handle keeps the removed XUSB
    /// companion's driver host running, and the SDK's uninstall waits up to
    /// 10 s for that host to exit (DeviceOrchestrator.WaitForDriverHostsToExit):
    /// measured, a host 19 s old before E's first uninstall, gone within
    /// 300 ms of a read of every slot, and that uninstall down from 10.5 s
    /// to 0.7 s. A read of every slot after each cleanup closes the
    /// handles, as a program that polls XInput does.</summary>
    static void ReleaseXInputHandles()
    {
        for (uint s = 0; s < 4; s++) Native.XInputGetState(s, out _);
    }

    /// <summary>The next cleanup's peer, started and not yet used.</summary>
    static PeerProcess? s_nextCleanup;

    /// <summary>End the started cleanup peer, which has run nothing, before
    /// the probe exits.</summary>
    static void EndNextCleanup()
    {
        s_nextCleanup?.Dispose();
        s_nextCleanup = null;
    }

    // How many cleanups ran and how long they took, for the timing lines.
    static int s_cleans;
    static double s_cleanSeconds;

    static List<string> WaitPaths(ushort vid, ushort pid, int count, int ms, ICollection<string>? exclude = null)
    {
        List<string> found = new();
        WaitFor(() =>
        {
            found = Native.HidPaths(vid, pid).Where(p => exclude == null || !exclude.Contains(p, StringComparer.OrdinalIgnoreCase)).ToList();
            return found.Count >= count;
        }, ms);
        return found;
    }

    /// <summary>The dualsense-composite HID interfaces present: 054C:0CE6
    /// behind the USB/IP host controller whose hardware ids carry
    /// ROOT\HIDMAESTRO_UDE, the match usbip_e2e_check makes. A real
    /// DualSense, on a cable or on Bluetooth, hangs off a physical
    /// controller with no such ancestor, so one that connects during a
    /// section is never taken for a composite.</summary>
    static List<string> CompositePaths() =>
        Native.HidPaths(0x054C, 0x0CE6).Where(BehindHidMaestroHost).ToList();

    static bool BehindHidMaestroHost(string interfacePath)
    {
        string? id = Native.InstanceOfInterface(interfacePath);
        for (int depth = 0; id != null && depth <= 8; depth++, id = Native.ParentOf(id))
        {
            try
            {
                using var k = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Enum\{id}");
                if (k?.GetValue("HardwareID") is string[] ids
                    && ids.Any(h => h.Contains("HIDMAESTRO", StringComparison.OrdinalIgnoreCase)))
                    return true;
            }
            catch (Exception) { }
        }
        return false;
    }

    /// <summary><see cref="WaitPaths"/> for composites only.</summary>
    static List<string> WaitComposites(int count, int ms, ICollection<string> exclude)
    {
        List<string> found = new();
        WaitFor(() =>
        {
            found = CompositePaths().Where(p => !exclude.Contains(p, StringComparer.OrdinalIgnoreCase)).ToList();
            return found.Count >= count;
        }, ms);
        return found;
    }

    /// <summary>The input a device carried in one window, as distinct
    /// (buttons, X) pairs.</summary>
    static List<(string Buttons, uint X)> Patterns(HidCapture cap, long from, long to) =>
        cap.Since(from, to).Select(r => cap.Decode(r.Report)).Distinct().ToList();

    static bool Flows(HidCapture cap, int ms = 600)
    {
        long mark = cap.Mark();
        Thread.Sleep(ms);
        return cap.Since(mark).Count > 0;
    }

    /// <summary><see cref="Flows"/>'s answer without its fixed wait: whether
    /// a report arrives within <paramref name="ms"/> of now, polled every
    /// 10 ms and returned at the first one. Flows waits the whole window
    /// and then asks the same question of it, so the two agree on every
    /// capture, a report in the window's last poll interval aside.</summary>
    static bool Arrives(HidCapture cap, int ms = 600)
    {
        long mark = cap.Mark();
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < ms)
        {
            if (cap.AnySince(mark)) return true;
            Thread.Sleep(10);
        }
        return cap.AnySince(mark);
    }

    static string Show(List<(string Buttons, uint X)> p) =>
        p.Count == 0 ? "(no reports)" : string.Join(", ", p.Take(4).Select(t => $"buttons {t.Buttons} X {t.X}")) + (p.Count > 4 ? $" (+{p.Count - 4})" : "");

    // ── A ──────────────────────────────────────────────────────────────

    static void SectionA()
    {
        using var p1 = PeerProcess.Start("A1");
        using var p2 = PeerProcess.Start("A2");
        string i1 = p1.Send("install");
        string c1 = p1.Send("create pad F0D0 -");
        p1.Send("stream 0 0.25 125 0");
        string i2 = p2.Send("install");
        string c2 = p2.Send("create pad F0D1 -");
        p2.Send("stream 1 0.75 125 0");
        Check("A: both programs install and create", Ok(i1) && Ok(c1) && Ok(i2) && Ok(c2));
        Check("A: the two controllers have different transport indices",
              Ok(c1) && Ok(c2) && PeerProcess.Field(c1, "transport") != PeerProcess.Field(c2, "transport"),
              $"{PeerProcess.Field(c1, "transport")} and {PeerProcess.Field(c2, "transport")}");
        Check("A: the two controllers have different identities and devnodes",
              Ok(c1) && Ok(c2) && PeerProcess.Field(c1, "key") != PeerProcess.Field(c2, "key")
              && PeerProcess.Field(c1, "instance") != PeerProcess.Field(c2, "instance"),
              $"{PeerProcess.Field(c1, "key")} {PeerProcess.Field(c1, "instance")} and {PeerProcess.Field(c2, "key")} {PeerProcess.Field(c2, "instance")}");

        var path1 = WaitPaths(0xBEEF, 0xF0D0, 1, 10_000);
        var path2 = WaitPaths(0xBEEF, 0xF0D1, 1, 10_000);
        Check("A: both devices are present", path1.Count == 1 && path2.Count == 1, $"{path1.Count} and {path2.Count} interfaces");
        if (path1.Count != 1 || path2.Count != 1) return;
        using var cap1 = HidCapture.Open(path1[0]);
        using var cap2 = HidCapture.Open(path2[0]);
        if (cap1 == null || cap2 == null) { Check("A: both devices open", false); return; }
        Thread.Sleep(300);
        // Each program submits every 8 ms (stream at 125 Hz), so a device
        // that carried the other program's input would show its pattern
        // within 8 ms. The window spans about 30 of those periods.
        long from = cap1.Mark();
        Thread.Sleep(250);
        long to = cap1.Mark();
        var pat1 = Patterns(cap1, from, to);
        var pat2 = Patterns(cap2, from, to);
        Check("A: device 1 carries one pattern in the window", pat1.Count == 1, Show(pat1));
        Check("A: device 2 carries one pattern in the window", pat2.Count == 1, Show(pat2));
        if (pat1.Count == 1 && pat2.Count == 1)
            Check("A: each device carries its own program's input",
                  pat1[0].Buttons != pat2[0].Buttons && pat1[0].Buttons != "none" && pat2[0].Buttons != "none" && pat1[0].X < pat2[0].X,
                  $"device 1 {Show(pat1)}, device 2 {Show(pat2)}");
    }

    // ── B ──────────────────────────────────────────────────────────────

    static void SectionB()
    {
        using var p1 = PeerProcess.Start("B1");
        string c1 = p1.Send("install") is var i1 && Ok(i1) ? p1.Send("create pad F0D2 coexist-same") : i1;
        if (!Ok(c1)) { Check("B: the first program creates", false, c1); return; }
        p1.Send("stream 2 0.5 125 0");
        string inst1 = PeerProcess.Field(c1, "instance")!;
        var path = WaitPaths(0xBEEF, 0xF0D2, 1, 10_000);
        if (path.Count != 1) { Check("B: the first program's device is present", false, $"{path.Count} interfaces"); return; }
        var tree = Native.Subtree(inst1);
        using var cap = HidCapture.Open(path[0]);
        if (cap == null) { Check("B: the first program's device opens", false); return; }

        using var p2 = PeerProcess.Start("B2");
        string i2 = p2.Send("install");
        string c2 = p2.Send("create pad F0D2 coexist-same");
        Check("B: the second program installs", Ok(i2), i2);
        Check("B: the second program's create is refused with HMResourceInUseException, an InvalidOperationException",
              c2.StartsWith("ERR create", StringComparison.Ordinal) && c2.Contains("HMResourceInUseException") && c2.Contains("InvalidOperationException"), c2);
        Check("B: the refusal names the owning process", c2.Contains($"{p1.Pid}"), c2);
        Thread.Sleep(500);
        var tree2 = Native.Subtree(inst1);
        Check("B: the first program's devnodes are unchanged and started",
              tree2.SequenceEqual(tree, StringComparer.OrdinalIgnoreCase) && tree.All(Native.IsStarted),
              $"before {tree.Count} nodes, after {tree2.Count}");
        Check("B: the first program's open handle never failed", !cap.Broken, cap.Broken ? $"read error {cap.ReadError}" : "");
        Check("B: the first program's input still arrives", Arrives(cap));
    }

    // ── C ──────────────────────────────────────────────────────────────

    static void SectionC()
    {
        var wgiBefore = WgiPins.Raws().Select(r => r.NonRoamableId).ToHashSet();
        using var p1 = PeerProcess.Start("C1");
        p1.Send("install");
        string cx = p1.Send("create xbox - coexist-c-xbox");
        string cp = p1.Send("create pad F0D3 coexist-c-pad");
        if (!Ok(cx) || !Ok(cp)) { Check("C: the first program creates an Xbox 360 pad and a HID pad", false, $"{cx} / {cp}"); return; }
        p1.Send("stream 3 0.95 250 1");
        string instX = PeerProcess.Field(cx, "instance")!, instP = PeerProcess.Field(cp, "instance")!;
        var padPath = WaitPaths(0xBEEF, 0xF0D3, 1, 10_000);
        int slot = -1;
        WaitFor(() =>
        {
            for (uint s = 0; s < 4; s++)
                if (Native.XInputGetState(s, out var st) == 0 && st.Gamepad.sThumbLX > 25000) { slot = (int)s; return true; }
            return false;
        }, 10_000);
        string? wgiId = null;
        WaitFor(() =>
        {
            wgiId = WgiPins.Raws()
                .Where(r => r.HardwareVendorId == 0x045E && r.HardwareProductId == 0x028E && !wgiBefore.Contains(r.NonRoamableId))
                .Select(r => r.NonRoamableId).FirstOrDefault();
            return wgiId != null;
        }, 10_000);
        if (padPath.Count != 1 || slot < 0 || wgiId == null)
        {
            Check("C: the first program's pads appear on HID, XInput and WGI", false, $"hid {padPath.Count}, xinput slot {slot}, wgi {wgiId ?? "none"}");
            return;
        }
        var raw = Native.RawInputDevices().Where(d => string.Equals(d.Name, padPath[0], StringComparison.OrdinalIgnoreCase)).ToList();
        var treeX = Native.Subtree(instX);
        var treeP = Native.Subtree(instP);
        using var cap = HidCapture.Open(padPath[0]);
        if (cap == null) { Check("C: the HID pad opens", false); return; }

        // Watch the XInput slot and WGI for the whole run.
        int xinputMisses = 0;
        var wgiRemoved = new List<string>();
        void OnRemoved(object? s, RawGameController r) { WgiPins.Pin(r); lock (wgiRemoved) wgiRemoved.Add(r.NonRoamableId); }
        RawGameController.RawGameControllerRemoved += OnRemoved;
        bool watching = true;
        var watch = new Thread(() =>
        {
            while (watching)
            {
                if (Native.XInputGetState((uint)slot, out var st) != 0 || st.Gamepad.sThumbLX < 25000) Interlocked.Increment(ref xinputMisses);
                Thread.Sleep(5);
            }
        }) { IsBackground = true };
        watch.Start();
        try
        {
            // Each window is 1 s, 250 frames at 250 Hz, the length of the
            // window around the second program's start. Over 90 such
            // windows of one program alone on this machine the p99 was
            // 4.06 to 4.55 ms. How near the window around the second
            // program's start comes to that is a performance figure that
            // other work on the machine moves, so it is printed. The check
            // is for a stall: a stream the second program's install or
            // create holds up, over 1% of its frames, at ten times the
            // larger one-program p99.
            Thread.Sleep(500);
            long a1 = cap.Mark();
            Thread.Sleep(1000);
            long a1End = cap.Mark();

            using var p2 = PeerProcess.Start("C2");
            long during = cap.Mark();
            string i2 = p2.Send("install");
            string c2 = p2.Send("create pad F0D4 coexist-c-second");
            Thread.Sleep(500);
            long duringEnd = cap.Mark();
            Check("C: the second program installs and creates", Ok(i2) && Ok(c2), $"{i2} / {c2}");

            long a2 = cap.Mark();
            Thread.Sleep(1000);
            long a2End = cap.Mark();

            double p99a1 = HidCapture.Percentile(HidCapture.Gaps(cap.Since(a1, a1End)), 0.99);
            double p99d = HidCapture.Percentile(HidCapture.Gaps(cap.Since(during, duringEnd)), 0.99);
            double p99a2 = HidCapture.Percentile(HidCapture.Gaps(cap.Since(a2, a2End)), 0.99);
            Console.WriteLine(FormattableString.Invariant($"    C: frame gap p99 alone {p99a1:F2} ms, while the second program starts {p99d:F2} ms, alone after {p99a2:F2} ms"));
            double stall = 10 * Math.Max(p99a1, p99a2);
            Check("C: the first program's stream does not stall while the second starts: its frame gap p99 stays under ten times its one-program p99",
                  p99d < stall,
                  FormattableString.Invariant($"p99 alone {p99a1:F2} ms, during {p99d:F2} ms, alone after {p99a2:F2} ms, bound {stall:F2} ms"));

            var treeX2 = Native.Subtree(instX);
            var treeP2 = Native.Subtree(instP);
            Check("C: the first program's devnodes are unchanged and started",
                  treeX2.SequenceEqual(treeX, StringComparer.OrdinalIgnoreCase) && treeP2.SequenceEqual(treeP, StringComparer.OrdinalIgnoreCase)
                  && treeX.Concat(treeP).All(Native.IsStarted));
            Check("C: the first program's HID handle never failed", !cap.Broken, cap.Broken ? $"read error {cap.ReadError}" : "");
            Check("C: the first program's XInput slot never dropped", Volatile.Read(ref xinputMisses) == 0, $"{xinputMisses} misses at slot {slot}");
            bool wgiStill = WgiPins.Raws().Any(r => r.NonRoamableId == wgiId);
            lock (wgiRemoved)
                Check("C: the first program's WGI entry stayed", wgiStill && !wgiRemoved.Contains(wgiId!), wgiRemoved.Count > 0 ? $"removed: {string.Join(", ", wgiRemoved)}" : "");
            var raw2 = Native.RawInputDevices().Where(d => string.Equals(d.Name, padPath[0], StringComparison.OrdinalIgnoreCase)).ToList();
            if (Native.NoRawInputHere(out string noRawInput))
                Console.WriteLine($"  [SKIP] C: the first program's Raw Input entry kept its handle, {noRawInput}.");
            else
                Check("C: the first program's Raw Input entry kept its handle",
                      raw.Count == 1 && raw2.Count == 1 && raw[0].Handle == raw2[0].Handle,
                      $"before {raw.Count}, after {raw2.Count}");
        }
        finally
        {
            watching = false;
            watch.Join(500);
            RawGameController.RawGameControllerRemoved -= OnRemoved;
        }
    }

    // ── D ──────────────────────────────────────────────────────────────

    static void SectionD()
    {
        using var p1 = PeerProcess.Start("D1");
        using var p2 = PeerProcess.Start("D2");
        p1.Send("install");
        string c1 = p1.Send("create pad F0D5 coexist-d-killed");
        p2.Send("install");
        string c2 = p2.Send("create pad F0D6 coexist-d-live");
        if (!Ok(c1) || !Ok(c2)) { Check("D: both programs create", false, $"{c1} / {c2}"); return; }
        p2.Send("stream 4 0.3 125 0");
        string inst1 = PeerProcess.Field(c1, "instance")!, inst2 = PeerProcess.Field(c2, "instance")!;
        var tree1 = Native.Subtree(inst1);
        bool held1 = Native.LedgerHolds("JoystickOem", "VID_BEEF&PID_F0D5");
        bool held2 = Native.LedgerHolds("JoystickOem", "VID_BEEF&PID_F0D6");
        var path2 = WaitPaths(0xBEEF, 0xF0D6, 1, 10_000);
        if (path2.Count != 1) { Check("D: the live program's device is present", false); return; }
        using var cap2 = HidCapture.Open(path2[0]);
        if (cap2 == null) { Check("D: the live program's device opens", false); return; }

        bool usbip = PeerProcess.Field(c1, "backend") == "Usbip";
        string? record1 = Native.OwnerRecords().Where(r => r.Value == p1.Pid).Select(r => r.Key).FirstOrDefault();
        p1.Kill();
        // A USB/IP import lives on its program's connection: the host
        // controller unplugs the device when the killed program's socket
        // closes, before anything sweeps. A UMDF2 device stays until a sweep.
        // What a sweep removes on USB/IP is the killed program's owner record,
        // the one thing of it left, so that is what D checks there. Removal
        // gets the bound the battery gives a removal, 120 s scaled.
        if (usbip)
        {
            Check("D: on USB/IP the killed program's devices leave with its connection, before anything sweeps",
                  tree1.Count > 0 && WaitFor(() => tree1.All(Native.IsGone), ScaledMs(120_000)),
                  string.Join(", ", tree1.Where(t => !Native.IsGone(t))));
            Check("D: on USB/IP the killed program's owner record is still there before anything sweeps",
                  record1 != null && Native.OwnerRecords().ContainsKey(record1), record1 ?? "(no record)");
        }
        else
            Check("D: the killed program's devices are still there before anything sweeps", tree1.Count > 0 && tree1.All(Native.IsPresent));
        string s = p2.Send("sweep");
        Check("D: the live program's sweep runs", Ok(s), s);
        if (usbip)
            Check("D: on USB/IP the live program's sweep removes the killed program's owner record",
                  record1 != null && WaitFor(() => !Native.OwnerRecords().ContainsKey(record1), ScaledMs(120_000)), record1 ?? "(no record)");
        else
        {
            WaitFor(() => tree1.All(Native.IsGone), ScaledMs(120_000));
            Check("D: the live program's sweep removes the killed program's devices", tree1.All(Native.IsGone),
                  string.Join(", ", tree1.Where(t => !Native.IsGone(t))));
        }
        if (held1)
            Check("D: the killed program's registry ledger hold is released", !Native.LedgerHolds("JoystickOem", "VID_BEEF&PID_F0D5"));
        Check("D: the sweep leaves the live program's controller", Native.IsStarted(inst2) && !cap2.Broken && Flows(cap2),
              cap2.Broken ? $"read error {cap2.ReadError}" : "");
        if (held2)
            Check("D: the live program's ledger hold stays", Native.LedgerHolds("JoystickOem", "VID_BEEF&PID_F0D6"));

        // The next program's start does the same.
        using var p3 = PeerProcess.Start("D3");
        p3.Send("install");
        string c3 = p3.Send("create pad F0D7 coexist-d-killed-2");
        if (!Ok(c3)) { Check("D: a third program creates", false, c3); return; }
        var tree3 = Native.Subtree(PeerProcess.Field(c3, "instance")!);
        string? record3 = Native.OwnerRecords().Where(r => r.Value == p3.Pid).Select(r => r.Key).FirstOrDefault();
        p3.Kill();
        if (usbip)
        {
            Check("D: on USB/IP the third program's devices leave with its connection",
                  tree3.Count > 0 && WaitFor(() => tree3.All(Native.IsGone), ScaledMs(120_000)),
                  string.Join(", ", tree3.Where(t => !Native.IsGone(t))));
            Check("D: on USB/IP its owner record is still there before the next program starts",
                  record3 != null && Native.OwnerRecords().ContainsKey(record3), record3 ?? "(no record)");
        }
        using var p4 = PeerProcess.Start("D4");
        string i4 = p4.Send("install");
        if (usbip)
            Check("D: on USB/IP a new program's start removes the killed program's owner record",
                  Ok(i4) && record3 != null && WaitFor(() => !Native.OwnerRecords().ContainsKey(record3), ScaledMs(120_000)), $"{i4}, {record3 ?? "(no record)"}");
        else
        {
            WaitFor(() => tree3.All(Native.IsGone), ScaledMs(120_000));
            Check("D: a new program's start removes a killed program's devices", Ok(i4) && tree3.All(Native.IsGone),
                  string.Join(", ", tree3.Where(t => !Native.IsGone(t))));
        }
        Check("D: a new program's start leaves the live program's controller", Native.IsStarted(inst2) && !cap2.Broken && Arrives(cap2));
    }

    // ── E ──────────────────────────────────────────────────────────────

    static void SectionE()
    {
        foreach (var v in new[] { "v1.12.0", "v1.11.0" })
            if (!File.Exists(Path.Combine(AppContext.BaseDirectory, "legacy", v, "CoexistPeer.exe")))
            {
                Check($"E: the {v} peer is built", false, "build CoexistCheck.csproj, which fetches the release and builds legacy\\" + v);
                return;
            }

        // E1. v1.12.0 first, then the new SDK beside it.
        Uninstall();
        string verOld, instOld;
        using (var old = PeerProcess.Start("E1-v1.12.0", "v1.12.0"))
        {
            old.Send("install");
            string co = old.Send("create pad F0E0 coexist-e-old");
            if (!Ok(co)) { Check("E1: the v1.12.0 program creates", false, co); return; }
            old.Send("stream 5 0.2 125 0");
            instOld = PeerProcess.Field(co, "instance")!;
            verOld = Native.DriverVersionOf(instOld) ?? "?";
            var pathOld = WaitPaths(0xBEEF, 0xF0E0, 1, 10_000);
            using var capOld = pathOld.Count == 1 ? HidCapture.Open(pathOld[0]) : null;
            if (capOld == null) { Check("E1: the v1.12.0 program's device opens", false); return; }
            var treeOld = Native.Subtree(instOld);

            using var nu = PeerProcess.Start("E1-new");
            // Decision (c): "the V2 controllers take precedence over and
            // supersede the V1". The new SDK adds its packages beside the
            // held v1.12.0 ones, with no device updated and nothing removed,
            // and its controllers bind its driver, the newest in the store.
            string ri = nu.Send("install");
            Check("E1: beside a live v1.12.0 program the new SDK's InstallDriver adds its own driver, outcome Upgraded",
                  PeerProcess.Field(ri, "outcome") == "Upgraded", ri);
            string cn = nu.Send("create pad F0E1 coexist-e-new");
            Check("E1: the new program creates a generic pad", Ok(cn), cn);
            string cs = nu.Send("create profile dualsense-bt coexist-e-sony");
            Check("E1: and a dualsense-bt", Ok(cs), cs);
            if (Ok(cn))
            {
                string instNew = PeerProcess.Field(cn, "instance")!;
                string? verNew = Native.DriverVersionOf(instNew);
                Check("E1: the new program's controller runs on the new driver, not the v1.12.0 one",
                      verNew != null && verNew != verOld, $"{verNew} vs {verOld}");
                nu.Send("stream 6 0.8 125 0");
                var pathNew = WaitPaths(0xBEEF, 0xF0E1, 1, 10_000);
                using var capNew = pathNew.Count == 1 ? HidCapture.Open(pathNew[0]) : null;
                Check("E1: the new program's input arrives", capNew != null && Arrives(capNew));
            }
            nu.Send("sweep");
            Check("E1: the v1.12.0 program's controller is untouched, driver and all",
                  !capOld.Broken && Native.Subtree(instOld).SequenceEqual(treeOld, StringComparer.OrdinalIgnoreCase)
                  && Native.DriverVersionOf(instOld) == verOld && Arrives(capOld),
                  capOld.Broken ? $"read error {capOld.ReadError}" : $"driver {Native.DriverVersionOf(instOld)}");
        }

        // E2. The older driver alone, nobody on it: the new SDK upgrades.
        Uninstall();
        using (var old = PeerProcess.Start("E2-v1.12.0", "v1.12.0"))
            old.Send("install");
        using (var nu = PeerProcess.Start("E2-new"))
        {
            string ri = nu.Send("install");
            Check("E2: with nobody on the v1.12.0 driver the new SDK upgrades it", PeerProcess.Field(ri, "outcome") == "Upgraded", ri);
            string cn = nu.Send("create pad F0E2 coexist-e-upgraded");
            string? ver = Ok(cn) ? Native.DriverVersionOf(PeerProcess.Field(cn, "instance")!) : null;
            Check("E2: the new controller runs on the new driver", ver != null && ver != verOld, $"{ver} (was {verOld})");
            if (Ok(cn) && ver != null)
            {
                // The driver's binary and its INF come from one build, so
                // the handshake's version is the INF's without the build
                // number.
                string release = string.Join('.', ver.Split('.').Take(3));
                string dv = nu.Send("driverversion");
                Check("E2: the new driver reports its version through the handshake",
                      dv == $"OK driverversion {release}", $"{dv}, the devnode says {ver}");
                var vs = Native.VersionSection(int.Parse(PeerProcess.Field(cn, "transport")!));
                Check("E2: the handshake section carries layout 1, the SDK's protocols 4 to 4, its version and the driver's protocols 4 to 5",
                      vs != null && vs.Value.Layout == 1 && vs.Value.SdkMin == 4 && vs.Value.SdkMax == 4
                      && vs.Value.DriverProtocol == 5 && vs.Value.DriverProtocolMin == 4 && vs.Value.Driver == release
                      && nu.SdkVersion.StartsWith(vs.Value.Sdk + ".", StringComparison.Ordinal),
                      vs == null ? "no section" : $"{vs}, the peer's SDK is {nu.SdkVersion}");
            }
        }

        // E3. A v1.12.0 program on a machine with the newer driver.
        using (var old = PeerProcess.Start("E3-v1.12.0", "v1.12.0"))
        {
            string ri = old.Send("install");
            string co = old.Send("create pad F0E3 coexist-e-old-2");
            old.Send("stream 5 0.2 125 0");
            var path = WaitPaths(0xBEEF, 0xF0E3, 1, 10_000);
            using var cap = path.Count == 1 ? HidCapture.Open(path[0]) : null;
            Check("E3: a v1.12.0 program runs on a machine where a newer driver was installed",
                  Ok(ri) && Ok(co) && cap != null && Arrives(cap), $"{ri} / {co}");
        }

        // E4. A live v1.11.0 program on its own driver, which predates the
        // driver protocol this SDK needs. Its cleanup deletes the joy.cpl
        // keys under the Microsoft, Sony and VID 0000 prefixes, which go back
        // as they were after it (OemSnapshot).
        Uninstall();
        using (OemSnapshot.Kept("E4"))
        using (var v11 = PeerProcess.Start("E4-v1.11.0", "v1.11.0"))
        {
            v11.Send("install");
            string cv = v11.Send("create pad F0E4 coexist-e-v11");
            if (!Ok(cv)) { Check("E4: the v1.11.0 program creates", false, cv); return; }
            v11.Send("stream 5 0.2 125 0");
            string instV = PeerProcess.Field(cv, "instance")!;
            var path = WaitPaths(0xBEEF, 0xF0E4, 1, 10_000);
            using var cap = path.Count == 1 ? HidCapture.Open(path[0]) : null;
            if (cap == null) { Check("E4: the v1.11.0 program's device opens", false); return; }

            using var nu = PeerProcess.Start("E4-new");
            string ri = nu.Send("install");
            Check("E4: the new SDK adds its own driver beside the held v1.11.0 one and refuses nothing",
                  PeerProcess.Field(ri, "outcome") == "Upgraded", ri);
            string cn = nu.Send("create pad F0E6 coexist-e-over-v11");
            Check("E4: the new program creates beside the v1.11.0 program", Ok(cn), cn);
            Check("E4: the v1.11.0 program's controller is untouched", !cap.Broken && Native.IsStarted(instV) && Arrives(cap));
        }
        using (var nu = PeerProcess.Start("E4-new-after"))
        {
            string ri = nu.Send("install");
            Check("E4: once the v1.11.0 program is gone the new SDK's driver is current", PeerProcess.Field(ri, "outcome") == "AlreadyCurrent", ri);
        }

        // E6 and E7: the same through a create, with no InstallDriver.
        SectionECreate();

        // E8 and E9: what an older program's create leaves in the way of the
        // next create over a kept record.
        SectionEOldFilter();

        // E5. A driver newer than the SDK is never replaced.
        Uninstall();
        string newer = InstallNewerDriver();
        using (var nu = PeerProcess.Start("E5-new"))
        {
            string ri = nu.Send("install");
            Check("E5: a newer installed driver is kept", PeerProcess.Field(ri, "outcome") == "KeptNewer", ri);
            string cn = nu.Send("create pad F0E5 coexist-e-newer");
            string? ver = Ok(cn) ? Native.DriverVersionOf(PeerProcess.Field(cn, "instance")!) : null;
            Check("E5: the controller runs on the newer driver", ver == newer, $"{ver} vs {newer}");
            nu.Send("stream 6 0.8 125 0");
            var path = WaitPaths(0xBEEF, 0xF0E5, 1, 10_000);
            using var cap = path.Count == 1 ? HidCapture.Open(path[0]) : null;
            Check("E5: its input arrives", cap != null && Arrives(cap));
        }
        Uninstall();
    }

    static void Uninstall()
    {
        using var u = PeerProcess.Start("uninstall");
        u.Send("uninstall");
    }

    /// <summary>The SDK's own driver package with a DriverVer above this
    /// SDK's version, cataloged and signed the way the SDK does it, then
    /// installed. Returns the version Windows reports for it.</summary>
    static string InstallNewerDriver()
    {
        // A peer stages the payload, so this probe never becomes a program
        // that embeds HIDMaestro: later sections count the programs running.
        string staging;
        using (var stager = PeerProcess.Start("stage"))
            staging = StagingPath(stager.Send("stagingdir")) ?? throw new InvalidOperationException("the peer staged nothing");
        string dir = Path.Combine(Path.GetTempPath(), "HIDMaestro_coexist_newer");
        if (Directory.Exists(dir)) Directory.Delete(dir, true);
        Directory.CreateDirectory(dir);
        foreach (var f in Directory.GetFiles(staging)) File.Copy(f, Path.Combine(dir, Path.GetFileName(f)));
        foreach (var f in Directory.GetFiles(dir, "*.cat")) File.Delete(f);
        // One major version above the staged driver's own, so the package is
        // newer whatever this release's version is.
        var own = Regex.Match(File.ReadAllText(Path.Combine(dir, "hidmaestro.inf")),
            @"(?m)^DriverVer\s*=\s*\d{2}/\d{2}/\d{4}\s*,\s*(\d+)\.");
        if (!own.Success) throw new InvalidOperationException("the staged hidmaestro.inf has no DriverVer");
        string version = $"{int.Parse(own.Groups[1].Value) + 1}.0.0.0";
        foreach (var inf in new[] { "hidmaestro.inf", "hidmaestro_xusb.inf" })
        {
            string p = Path.Combine(dir, inf);
            string text = File.ReadAllText(p);
            text = Regex.Replace(text, @"(?m)^(DriverVer\s*=\s*)\d{2}/\d{2}/\d{4}\s*,\s*[\d.]+", "${1}" + DateTime.Now.ToString("MM/dd/yyyy") + "," + version);
            File.WriteAllText(p, text);
        }
        SignAndCatalog(dir);
        foreach (var inf in new[] { "hidmaestro.inf", "hidmaestro_xusb.inf" })
            Run("pnputil.exe", $"/add-driver \"{Path.Combine(dir, inf)}\" /install", dir);
        return version;
    }

    /// <summary>Sign the package's binaries, write its catalogs and sign
    /// them, through the SDK's own signer and catalog writer
    /// (AuthenticodeSigner, DriverCatalog), as a deploy does.</summary>
    static void SignAndCatalog(string dir)
    {
        var asm = typeof(HIDMaestro.HMContext).Assembly;
        var signer = asm.GetType("HIDMaestro.Internal.AuthenticodeSigner")!;
        var select = signer.GetMethod("SelectCertificate", BindingFlags.NonPublic | BindingFlags.Static)!;
        var sign = signer.GetMethod("Sign", BindingFlags.NonPublic | BindingFlags.Static)!;
        var write = asm.GetType("HIDMaestro.Internal.DriverCatalog")!.GetMethod("Write", BindingFlags.NonPublic | BindingFlags.Static)!;
        using var cert = (System.Security.Cryptography.X509Certificates.X509Certificate2)select.Invoke(null, new object[] { "HIDMaestroTestCert" })!;
        foreach (var dll in new[] { "HIDMaestro.dll", "HMXInput.dll" })
            sign.Invoke(null, new object[] { Path.Combine(dir, dll), cert });
        var cats = (IReadOnlyList<string>)write.Invoke(null, new object[] { dir, System.Runtime.InteropServices.RuntimeInformation.OSArchitecture })!;
        foreach (var cat in cats)
            sign.Invoke(null, new object[] { cat, cert });
    }

    static void Run(string exe, string args, string dir)
    {
        var psi = new ProcessStartInfo(exe, args)
        { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true, WorkingDirectory = dir };
        using var p = Process.Start(psi)!;
        string o = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
        p.WaitForExit();
        if (p.ExitCode != 0 && !exe.Equals("pnputil.exe", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"{Path.GetFileName(exe)} exited {p.ExitCode}: {o.Trim()}");
    }

    // ── F ──────────────────────────────────────────────────────────────

    static void SectionF()
    {
        Uninstall();
        using var p1 = PeerProcess.Start("F1");
        using var p2 = PeerProcess.Start("F2");
        p1.Post("install");
        p2.Post("install");
        string r1 = p1.Receive("install");
        string r2 = p2.Receive("install");
        Check("F: both programs' InstallDriver succeed", Ok(r1) && Ok(r2), $"{r1} / {r2}");
        var outcomes = new[] { PeerProcess.Field(r1, "outcome"), PeerProcess.Field(r2, "outcome") }.OrderBy(o => o).ToArray();
        Check("F: one deploys and the other finds it current",
              outcomes.SequenceEqual(new[] { "AlreadyCurrent", "Installed" }), string.Join(" and ", outcomes));
        string repo = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "DriverStore", "FileRepository");
        int main = Directory.GetDirectories(repo, "hidmaestro.inf_*").Length;
        int xusb = Directory.GetDirectories(repo, "hidmaestro_xusb.inf_*").Length;
        Check("F: the driver store holds one package of each INF", main == 1 && xusb == 1, $"{main} and {xusb}");
        string c1 = p1.Send("create pad F0D9 coexist-f");
        Check("F: a controller creates on the deployed driver", Ok(c1), c1);
    }

    // ── G ──────────────────────────────────────────────────────────────

    static void SectionG()
    {
        var before = CompositePaths();
        using var p1 = PeerProcess.Start("G1");
        p1.Send("install");
        string c1 = p1.Send("create composite - coexist-g-a");
        var pathA = WaitComposites(1, 20_000, before);
        if (!Ok(c1) || pathA.Count != 1) { Check("G: the first composite appears", false, $"{c1}, {pathA.Count} interfaces"); return; }

        using var p2 = PeerProcess.Start("G2");
        p2.Send("install");
        string c2 = p2.Send("create composite - coexist-g-b");
        var pathB = WaitComposites(1, 20_000, before.Concat(pathA).ToList());
        Check("G: the second program's start leaves the first composite", Native.HidPaths(0x054C, 0x0CE6).Contains(pathA[0], StringComparer.OrdinalIgnoreCase));
        if (!Ok(c2) || pathB.Count != 1) { Check("G: the second composite appears", false, $"{c2}, {pathB.Count} interfaces"); return; }
        using (var capB = HidCapture.Open(pathB[0]))
        {
            if (capB == null) { Check("G: the second composite opens", false); return; }
            p2.Send("stream 7 0.6 125 0");
            string s = p1.Send("sweep");
            Thread.Sleep(1000);
            Check("G: one program's sweep leaves the other's import attached",
                  Ok(s) && !capB.Broken && Flows(capB) && Native.HidPaths(0x054C, 0x0CE6).Contains(pathB[0], StringComparer.OrdinalIgnoreCase),
                  capB.Broken ? $"read error {capB.ReadError}" : "");
        }
        p2.Kill();
        string s2 = p1.Send("sweep");
        bool gone = WaitFor(() => !Native.HidPaths(0x054C, 0x0CE6).Contains(pathB[0], StringComparer.OrdinalIgnoreCase), 15_000);
        Check("G: after the second program is killed, the first's sweep detaches its import", Ok(s2) && gone);
        Check("G: the first composite is still there", Native.HidPaths(0x054C, 0x0CE6).Contains(pathA[0], StringComparer.OrdinalIgnoreCase));
    }

    // ── H ──────────────────────────────────────────────────────────────

    static void SectionH()
    {
        Process? child = null;
        try
        {
            string transport;
            using (var p1 = PeerProcess.Start("H1"))
            {
                p1.Send("install");
                string c1 = p1.Send("create pad F0D8 coexist-h");
                if (!Ok(c1)) { Check("H: the parent program creates", false, c1); return; }
                transport = PeerProcess.Field(c1, "transport")!;
                string sc = p1.Send("spawnchild");
                if (int.TryParse(PeerProcess.Field(sc, "pid"), out int childPid)) child = Process.GetProcessById(childPid);
                string? ownerId = Native.OwnerRecords().Where(r => r.Value == p1.Pid).Select(r => r.Key).FirstOrDefault();
                Check("H: the program has an owner record", ownerId != null);
                if (ownerId != null)
                    Check("H: its ownership claim is held while it runs", Native.ClaimExists($"HIDMaestro.Owner.{ownerId}"));
                p1.Kill();
                Check("H: the child still runs", child != null && !child.HasExited);
                if (ownerId != null)
                    Check("H: the claim is gone with the parent though the child runs", !Native.ClaimExists($"HIDMaestro.Owner.{ownerId}"));
                Check("H: the v1.12.0 owner pipe is gone too", !Native.PipeExists($"HIDMaestroOwner{transport}"));
            }
            using var p2 = PeerProcess.Start("H2");
            p2.Send("install");
            string c2 = p2.Send("create pad F0D8 coexist-h");
            Check("H: another program takes the same identity at once", Ok(c2), c2);
            if (Ok(c2))
                Check("H: and the transport index the killed program had",
                      PeerProcess.Field(c2, "transport") == transport,
                      $"{PeerProcess.Field(c2, "transport")}, was {transport}");
            if (Ok(c2))
            {
                p2.Send("stream 0 0.5 125 0");
                var path = WaitPaths(0xBEEF, 0xF0D8, 1, 10_000);
                using var cap = path.Count == 1 ? HidCapture.Open(path[0]) : null;
                Check("H: its input arrives", cap != null && Arrives(cap));
            }
        }
        finally
        {
            try { child?.Kill(entireProcessTree: true); } catch { }
        }
    }

    // ── J ──────────────────────────────────────────────────────────────

    /// <summary>A record whose program has exited names an index and an
    /// identity. A running program holds both now, so the device is the
    /// running program's.</summary>
    static void SectionJ()
    {
        const string deadId = "ffffffffffffffffffffffffffffffff";
        if (!File.Exists(Path.Combine(AppContext.BaseDirectory, "legacy", "v1.12.0", "CoexistPeer.exe")))
        {
            Check("J: the v1.12.0 peer is built", false, "build CoexistCheck.csproj");
            return;
        }
        try
        {
            // J1. A v1.12.0 program on index 0 with the default identity.
            using (var old = PeerProcess.Start("J1-v1.12.0", "v1.12.0"))
            {
                string co = old.Send("create pad F0F1 -");
                if (!Ok(co) || PeerProcess.Field(co, "index") != "0") { Check("J1: the v1.12.0 program creates on index 0", false, co); return; }
                old.Send("stream 5 0.2 125 0");
                var path = WaitPaths(0xBEEF, 0xF0F1, 1, 10_000);
                using var cap = path.Count == 1 ? HidCapture.Open(path[0]) : null;
                if (cap == null) { Check("J1: its device opens", false); return; }
                Native.WriteDeadRecord(deadId, "HM_0000", 0);
                using (var nu = PeerProcess.Start("J1-new"))
                {
                    string s = nu.Send("sweep");
                    Thread.Sleep(1000);
                    Check("J1: a sweep leaves the v1.12.0 program's controller, though a killed program's record names its index and identity",
                          Ok(s) && !cap.Broken && Flows(cap) && WaitPaths(0xBEEF, 0xF0F1, 1, 1000).Count == 1,
                          cap.Broken ? $"read error {cap.ReadError}" : s);
                    Check("J1: and drops the killed program's record", !Native.OwnerRecords().ContainsKey(deadId));
                }
            }
            Native.DeleteRecord(deadId);

            // J2. A program on this SDK, whose record names the identity too.
            using (var a = PeerProcess.Start("J2-a"))
            {
                string ca = a.Send("create pad F0F2 -");
                if (!Ok(ca) || PeerProcess.Field(ca, "transport") != "0") { Check("J2: the program creates on index 0", false, ca); return; }
                a.Send("stream 6 0.8 125 0");
                var path = WaitPaths(0xBEEF, 0xF0F2, 1, 10_000);
                using var cap = path.Count == 1 ? HidCapture.Open(path[0]) : null;
                if (cap == null) { Check("J2: its device opens", false); return; }
                // Listed after every other record, where a record read last
                // decided the owner.
                Native.WriteDeadRecord(deadId, "HM_0000", 0);
                using (var b = PeerProcess.Start("J2-b"))
                {
                    string s = b.Send("sweep");
                    Thread.Sleep(1000);
                    Check("J2: a sweep leaves the running program's controller, though a killed program's record names it too",
                          Ok(s) && !cap.Broken && Flows(cap) && WaitPaths(0xBEEF, 0xF0F2, 1, 1000).Count == 1,
                          cap.Broken ? $"read error {cap.ReadError}" : s);
                }
            }
        }
        finally { Native.DeleteRecord(deadId); }
    }

    // ── K ──────────────────────────────────────────────────────────────

    /// <summary>A keyless program that is killed and started again, and
    /// creates without calling InstallDriver, as a program that installs
    /// once at setup does.</summary>
    static void SectionK()
    {
        string transport;
        bool usbip;
        using (var k1 = PeerProcess.Start("K1"))
        {
            string c1 = k1.Send("create pad F0F3 -");
            if (!Ok(c1)) { Check("K: the program creates", false, c1); return; }
            transport = PeerProcess.Field(c1, "transport")!;
            usbip = PeerProcess.Field(c1, "backend") == "Usbip";
            k1.Kill();
        }
        // On USB/IP the device leaves with the killed program's connection,
        // as in D. A UMDF2 device stays for the next program to take over.
        if (usbip)
            Check("K: on USB/IP the killed program's device leaves with its connection",
                  WaitFor(() => Native.HidPaths(0xBEEF, 0xF0F3).Count == 0, ScaledMs(120_000)));
        else
            Check("K: the killed program's device is still there", WaitPaths(0xBEEF, 0xF0F3, 1, 10_000).Count == 1);
        using var k2 = PeerProcess.Start("K2");
        string c2 = k2.Send("create pad F0F3 -");
        Check("K: started again, it creates", Ok(c2), c2);
        Check("K: on the killed program's transport index and identity",
              PeerProcess.Field(c2, "transport") == transport && PeerProcess.Field(c2, "key") == "index:" + transport,
              $"transport {PeerProcess.Field(c2, "transport")}, key {PeerProcess.Field(c2, "key")}, was {transport}");
        Check("K: and one device of that identity is present", WaitPaths(0xBEEF, 0xF0F3, 1, 10_000).Count == 1);
    }

    // ── L ──────────────────────────────────────────────────────────────

    static void SectionL()
    {
        var before = CompositePaths();
        string? ownerId;
        using (var l1 = PeerProcess.Start("L1"))
        {
            string c1 = l1.Send("create composite - coexist-l");
            var path = WaitComposites(1, 20_000, before);
            if (!Ok(c1) || path.Count != 1) { Check("L: the first program's composite appears", false, c1); return; }
            ownerId = Native.OwnerRecords().Where(r => r.Value == l1.Pid).Select(r => r.Key).FirstOrDefault();
            Check("L: it has an owner record", ownerId != null);
            l1.Kill();
        }
        using var l2 = PeerProcess.Start("L2");
        string c2 = l2.Send("create composite - coexist-l");
        Check("L: a second program that only creates composites creates the same identity", Ok(c2), c2);
        if (ownerId != null)
            Check("L: its first create removes the killed program's record", !Native.OwnerRecords().ContainsKey(ownerId));
        Check("L: one composite of that identity is present",
              WaitFor(() => CompositePaths().Except(before, StringComparer.OrdinalIgnoreCase).Count() == 1, 15_000),
              $"{CompositePaths().Except(before, StringComparer.OrdinalIgnoreCase).Count()} present");
    }

    // ── M ──────────────────────────────────────────────────────────────

    /// <summary>A program before v1.12.0 leaves no sign of whether it still
    /// runs, so no sweep removes what a killed one left. A create that asks
    /// for the same identity key removes it and makes its own. With index 0
    /// held, as a running program's claim holds it, the create lands on
    /// index 1, and the companion it removed was started on index 0.</summary>
    static void SectionM()
    {
        if (!File.Exists(Path.Combine(AppContext.BaseDirectory, "legacy", "v1.11.0", "CoexistPeer.exe")))
        {
            Check("M: the v1.11.0 peer is built", false, "build CoexistCheck.csproj");
            return;
        }
        // The v1.11.0 program's cleanup deletes the joy.cpl keys under the
        // Microsoft, Sony and VID 0000 prefixes, which go back as they were
        // after it (OemSnapshot).
        using (OemSnapshot.Kept("M1"))
        using (var old = PeerProcess.Start("M1-v1.11.0", "v1.11.0"))
        {
            string co = old.Send("create xbox - coexist-m");
            if (!Ok(co)) { Check("M: the v1.11.0 program creates its Xbox 360 controller", false, co); return; }
            old.Kill();
        }
        // The companion by its identity's name. Under this release's driver
        // a v1 program's companion registers no XUSB interface (driver
        // companion.c, decision (c)), so its interface cannot name it. The
        // v1.11.0 create returns when its wait for that interface gives up,
        // and Plug and Play starts the companion when its install ends,
        // which on a loaded machine comes after that return (2026-10-25: the
        // install ended at the create's return and the check read the
        // companion installed and not yet started). Nothing removes it, so
        // it starts: the wait is a hang detector, 5 minutes scaled.
        string companion = $@"SWD\HIDMAESTRO\{IdentityToken("coexist-m")}";
        Check("M: the killed program's companion is still started",
              WaitFor(() => Native.IsStarted(companion), ScaledMs(300_000)),
              $"{companion} {Native.StatusOf(companion)}");

        using (var claim = Native.HoldPipe("HIDMaestro.Index.0"))
        {
            Check("M: the probe holds index 0's claim", claim != null);
            using var nu = PeerProcess.Start("M2-new");
            string cn = nu.Send("create xbox - coexist-m");
            Check("M: a create of the same key lands on index 1", Ok(cn) && PeerProcess.Field(cn, "transport") == "1", cn);
            if (!Ok(cn)) return;
            nu.Send("stream 0 0.95 125 0");
            int slot = -1;
            bool reads = WaitFor(() =>
            {
                for (uint s = 0; s < 4; s++)
                    if (Native.XInputGetState(s, out var st) == 0 && st.Gamepad.sThumbLX > 25000 && (st.Gamepad.wButtons & 0x1000) != 0)
                    { slot = (int)s; return true; }
                return false;
            }, 10_000);
            Check("M: XInput reads the new program's input through its own companion", reads,
                  reads ? $"slot {slot}" : "no XInput slot carries it");
        }
    }

    /// <summary>M3. A killed program's controller under a key, and a create
    /// of another kind of controller under that key in a program whose
    /// cleanup, the one before its first create, has already run. The create
    /// removes the killed program's devices before it makes its own, so the
    /// key has the new controller's devices alone while it lives, on the
    /// index the old ones had, and none after its disposal. At 2.4.2 a create
    /// over an Xbox 360 pad or a Bluetooth mouse was refused with "it belongs
    /// to a running program", and a DualShock 4 over an Xbox Series pad came
    /// up beside it (2026-12-24).
    ///
    /// <para>Beside the mouse and the DualShock 4 made over an Xbox 360 pad
    /// an Xbox 360 pad of another key is then created. Through 2.4.3 that
    /// create wrote the filter xinputhid on the parents of the indices that
    /// have a companion record, and the killed pad's companion left one on
    /// this index. Since 2.4.4 a create writes it nowhere: with it on the
    /// pad's own records GameInput takes the pad for an Xbox One pad. The
    /// Bluetooth pad's parent has the filter from the driver's INF, which
    /// shows that the probe reads it where it is.</para>
    ///
    /// <para>The last pair is two Xbox 360 pads, a wireless one over a wired
    /// one. Their XUSB companions have the same device ID, and XInput names a
    /// pad from its companion's answers, so the create has to replace the
    /// companion too. The probe reads the wired pad through XInput before the
    /// kill. That keeps its companion open, as every program that polls
    /// XInput does, and Windows restarts no device that is
    /// open.</para></summary>
    static void SectionMOtherKinds()
    {
        using var nu = PeerProcess.Start("M3-new");
        string first = nu.Send("create ds4 - coexist-m3-first");
        if (!Ok(first)) { Check("M3: the program's first create, whose cleanup runs once", false, first); return; }
        nu.Send("dispose");
        int n = 0;
        foreach (var (old, kind, mouse) in new[]
        {
            ("logitech-g502-hero", "razer-basilisk-v2", true),
            ("logitech-g502-hero", "dualshock-4-v2", true),
            ("dualshock-4-v2", "logitech-g502-hero", true),
            ("microsoft-sculpt-touch-mouse", "logitech-g502-hero", true),
            ("xbox-360-wired", "logitech-g502-hero", true),
            ("xbox-360-wired", "dualshock-4-v2", false),
            ("xbox-series-xs-bt", "dualshock-4-v2", false),
            ("logitech-g502-hero", "xbox-360-wired", true),
            ("dualshock-4-v2", "dualsense-composite", false),
            ("xbox-360-wired", "xbox-360-wireless", false),
        })
        {
            string key = $"coexist-m3-{++n}", token = IdentityToken(key);
            if (mouse && s_noMice) { Console.WriteLine($"  [SKIP] M3: {kind} under the key of a killed program's {old}: --no-mice"); continue; }
            bool twoXusbPads = kind == "xbox-360-wireless";
            string? index;
            using (var dead = PeerProcess.Start($"M3-{n}-killed"))
            {
                string r = dead.Send($"create profile {old} {key}");
                index = PeerProcess.Field(r, "transport");
                if (!Ok(r)) { Check($"M3: {old} in the program to be killed", false, r); continue; }
                if (old == "xbox-series-xs-bt")
                {
                    string btParent = PeerProcess.Field(r, "instance") ?? "none";
                    Check("M3: control: the Bluetooth pad's parent has xinputhid's filter", Filters(btParent)?.Contains("xinputhid", StringComparer.OrdinalIgnoreCase) == true,
                          $"{btParent}: {(Filters(btParent) is { } f ? $"[{string.Join(", ", f)}]" : "no record")}");
                }
                if (twoXusbPads)
                {
                    string before = XInputReads(dead, "wired 045E:028E");
                    Check("M3: control: XInput reads the program's xbox-360-wired as wired 045E:028E before the kill", before == "wired 045E:028E", before);
                }
                dead.Kill();
            }
            var left = Native.PresentNamed(token);
            string cn = nu.Send($"create profile {kind} {key}");
            var now = Native.PresentNamed(token);
            string instance = PeerProcess.Field(cn, "instance") ?? "none";
            // A composite runs on USB/IP, whose device Windows names itself.
            var want = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (kind != "dualsense-composite") want.Add(instance);
            if (kind is "xbox-360-wired" or "xbox-360-wireless") want.Add($@"SWD\HIDMAESTRO\{token}");
            Check($"M3: {kind} under the key of a killed program's {old}: the old devices are gone, and the new controller has its index",
                  Ok(cn) && left.Count > 0 && want.SetEquals(now) && PeerProcess.Field(cn, "transport") == index,
                  $"left by the kill {string.Join(" + ", left)} on index {index}, then {(now.Count == 0 ? "none" : string.Join(" + ", now))}; {cn}");
            if (old == "xbox-360-wired" && !twoXusbPads && Ok(cn))
            {
                string pad = nu.Send("create xbox - coexist-m3-pad");
                string padParent = PeerProcess.Field(pad, "instance") ?? "none";
                string[] records = { instance, padParent, $@"SWD\HIDMAESTRO\{IdentityToken("coexist-m3-pad")}" };
                Check($"M3: an Xbox 360 pad created beside the {kind} puts xinputhid's filter on no record, the {kind}'s or its own two",
                      Ok(pad) && records.All(r => Filters(r) is { Length: 0 }),
                      string.Join(", ", records.Select(r => $"{r}: {(Filters(r) is { } f ? $"[{string.Join(", ", f)}]" : "no record")}")));
            }
            if (twoXusbPads && Ok(cn))
            {
                string reads = XInputReads(nu, "wireless 045E:0000");
                Check("M3: XInput reads the xbox-360-wireless as wireless 045E:0000, not as the killed program's wired pad", reads == "wireless 045E:0000", reads);
            }
            nu.Send("dispose");
            var after = Native.PresentNamed(token);
            Check($"M3: {kind} after its disposal: no device of the key is present", after.Count == 0, string.Join(" + ", after));
        }

        // What XInput names the pad that carries the peer's input, once it
        // names it wanted, or the last answer when 30 s pass without that.
        static string XInputReads(PeerProcess peer, string wanted)
        {
            peer.Send("stream 0 0.95 125 0");
            string last = "no XInput slot carries its input";
            WaitFor(() =>
            {
                for (uint s = 0; s < 4; s++)
                    if (Native.XInputGetState(s, out var st) == 0 && st.Gamepad.sThumbLX > 25000 && (st.Gamepad.wButtons & 0x1000) != 0)
                        last = Native.XInputIdentity(s) ?? $"slot {s} gives no capabilities";
                return last == wanted;
            }, ScaledMs(30_000));
            return last;
        }

        // The upper filters on a device's record, null when it has no record.
        static string[]? Filters(string instanceId)
        {
            using var k = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Enum\{instanceId}");
            return k == null ? null : k.GetValue("UpperFilters") as string[] ?? Array.Empty<string>();
        }
    }

    /// <summary>M4. A killed program's Xbox Series pad over Bluetooth, which
    /// another program still has open, and a create of the same pad under the
    /// same key in a program whose first cleanup has already run. The pad is
    /// a software device with one device ID for both programs. Through 2.4.2
    /// the create kept the pad it found and restarted it. Windows refuses
    /// that while a program has the pad open and does not watch for its
    /// removal, and the pad's HID calls then fail with
    /// ERROR_DEVICE_NOT_CONNECTED (measured on a companion restart,
    /// 2026-11-25). The create now closes the old pad, which no open handle
    /// refuses, and makes its own.
    ///
    /// <para>The probe is the program that has the pad open: a HID handle
    /// with a read pending and no removal watch, and XInput, polled. Its read
    /// ends when the old pad goes. The new pad has to answer
    /// HidD_GetAttributes, HidD_GetPreparsedData and XInput with the new
    /// program's input. The control at the end asks Windows to restart the
    /// new pad while the probe has it open in the same way, and Windows has
    /// to refuse. What the pad answers after that is printed and not judged,
    /// since it is Windows' own behavior. The dispose removes the pad while
    /// the probe still has it open.</para></summary>
    static void SectionMHeldPad()
    {
        const string profile = "xbox-series-xs-bt", key = "coexist-m4";
        string token = IdentityToken(key);
        using var nu = PeerProcess.Start("M4-new");
        string first = nu.Send("create ds4 - coexist-m4-first");
        if (!Ok(first)) { Check("M4: the program's first create, whose cleanup runs once", false, first); return; }
        nu.Send("dispose");

        string instance;
        string? index;
        HidCapture? held = null, own = null;
        try
        {
            using (var dead = PeerProcess.Start("M4-killed"))
            {
                string r = dead.Send($"create profile {profile} {key}");
                index = PeerProcess.Field(r, "transport");
                instance = PeerProcess.Field(r, "instance") ?? "none";
                if (!Ok(r) || instance == "none") { Check($"M4: {profile} in the program to be killed", false, r); return; }
                string? path = PadHid(instance);
                held = path == null ? null : HidCapture.Open(path);
                dead.Send("stream 0 0.95 125 0");
                string xinput = Slot();
                Check("M4: control: the probe has the first program's pad open, and XInput reads its input", held != null && xinput.StartsWith("slot", StringComparison.Ordinal),
                      $"{instance}, {path ?? "no HID interface"}, {xinput}");
                if (held == null) return;
                dead.Kill();
            }
            // Its input section keeps the last frame, so XInput can go on
            // reading that until the pad goes.
            Check("M4: the killed program's pad is still there, and the probe still has it open", Native.IsStarted(instance) && !held.Broken,
                  $"{Native.StatusOf(instance)}, read error {held.ReadError}");

            string cn = nu.Send($"create profile {profile} {key}");
            var now = Native.PresentNamed(token);
            Check("M4: a create of the same pad under its key succeeds on its index, with one device of the key",
                  Ok(cn) && PeerProcess.Field(cn, "transport") == index && now.Count == 1 && string.Equals(now[0], instance, StringComparison.OrdinalIgnoreCase),
                  $"index {index} before; {(now.Count == 0 ? "none" : string.Join(" + ", now))}; {cn}");
            if (!Ok(cn)) return;
            Check("M4: the old pad went, so the probe's read on it ended", WaitFor(() => held.Broken, ScaledMs(10_000)), $"read error {held.ReadError}");

            string? newPath = PadHid(instance);
            var ids = newPath == null ? null : Native.HidAttributes(newPath);
            own = newPath == null ? null : HidCapture.Open(newPath);
            Check("M4: the new pad's HID child is started and answers HidD_GetAttributes and HidD_GetPreparsedData",
                  ids == ((ushort)0x045E, (ushort)0x0B13) && own != null && Native.Subtree(instance).All(Native.IsStarted),
                  $"{newPath ?? "no HID interface"}, {(ids is { } i ? $"{i.Vid:X4}:{i.Pid:X4}" : "no attributes")}, {(own == null ? "no preparsed data" : "preparsed data")}, " +
                  string.Join(" + ", Native.Subtree(instance).Select(id => $"{id} {Native.StatusOf(id)}")));
            nu.Send("stream 0 0.95 125 0");
            string reads = Slot();
            Check("M4: XInput reads the new program's input through the new pad", reads.StartsWith("slot", StringComparison.Ordinal), reads);
            if (own == null || newPath == null) return;

            var clock = Stopwatch.StartNew();
            bool restarted = Y.RestartDevice(instance);
            Check("M4: control: with the probe having it open that way, Windows refuses to restart the new pad", !restarted, $"{(restarted ? "restarted" : "refused")} after {clock.ElapsedMilliseconds} ms");
            Console.WriteLine($"    after that the pad {(Native.HidAttributes(newPath) == null ? "fails" : "answers")} HidD_GetAttributes, {Native.StatusOf(instance)}");

            nu.Send("dispose");
            var after = Native.PresentNamed(token);
            Check("M4: the dispose removes the pad while the probe has it open", after.Count == 0, string.Join(" + ", after));
        }
        finally
        {
            held?.Dispose();
            own?.Dispose();
            ReleaseXInputHandles();
        }

        // The HID interface under the pad, waited for as long as an install
        // of its child can take.
        static string? PadHid(string parent)
        {
            string? path = null;
            WaitFor(() => (path = Native.Subtree(parent).Skip(1).SelectMany(c => Native.InterfaceList(Native.HidGuid, c)).FirstOrDefault()) != null, ScaledMs(30_000));
            return path;
        }

        // The XInput slot that carries a peer's stream, or why there is none.
        static string Slot()
        {
            int slot = -1;
            WaitFor(() =>
            {
                for (uint s = 0; s < 4; s++)
                    if (Native.XInputGetState(s, out var st) == 0 && st.Gamepad.sThumbLX > 25000 && (st.Gamepad.wButtons & 0x1000) != 0)
                    { slot = (int)s; return true; }
                return false;
            }, ScaledMs(30_000));
            return slot >= 0 ? $"slot {slot}" : "no XInput slot carries it";
        }
    }

    static readonly Guid XusbGuid = new("EC87F1E3-C13B-4100-B5F7-8B84D54260CB");

    // ── N to R ─────────────────────────────────────────────────────────

    static string FileRepository =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "DriverStore", "FileRepository");

    static int MainPackages() => Directory.GetDirectories(FileRepository, "hidmaestro.inf_*").Length;

    /// <summary>A running program's ownership claim and record, held by this
    /// probe: the claim pipe while the returned handle lives, and a record
    /// naming <paramref name="controllers"/>, each a token on an index.</summary>
    static Microsoft.Win32.SafeHandles.SafeFileHandle? LiveRecord(string ownerId, string? stagingTag,
        params (string Token, int Index)[] controllers)
    {
        var claim = Native.HoldPipe($"HIDMaestro.Owner.{ownerId}");
        Native.WriteRecord(ownerId, stagingTag, controllers);
        return claim;
    }

    static void SectionN()
    {
        const string ownerId = "0000000000000000000000000000000a";
        if (!File.Exists(Path.Combine(AppContext.BaseDirectory, "legacy", "v1.12.0", "CoexistPeer.exe")))
        {
            Check("N: the v1.12.0 peer is built", false, "build CoexistCheck.csproj");
            return;
        }
        Uninstall();
        using (var old = PeerProcess.Start("N-v1.12.0", "v1.12.0"))
            Check("N: a v1.12.0 program installs its driver", Ok(old.Send("install")));
        try
        {
            using (LiveRecord(ownerId, null, ("HM_0042", 42)))
            {
                using var nu = PeerProcess.Start("N1-new");
                string ri = nu.Send("install");
                // Decision (c): a holder refuses nothing. The install adds
                // this SDK's packages beside v1.12.0's, since a full deploy
                // would remove the package the holder's devices will use.
                Check("N1: a running program's controller with no device yet holds the older driver, and the install adds its own beside it",
                      PeerProcess.Field(ri, "outcome") == "Upgraded", ri);
            }
            using (var nu = PeerProcess.Start("N2-new"))
            {
                string ri = nu.Send("install");
                Check("N2: once that program is gone the driver is current", PeerProcess.Field(ri, "outcome") == "AlreadyCurrent", ri);
            }
        }
        finally { Native.DeleteRecord(ownerId); }
    }

    static void SectionO()
    {
        const string ownerId = "0000000000000000000000000000000b";
        try
        {
            using (LiveRecord(ownerId, null))
            {
                using var p = PeerProcess.Start("O1");
                string r = p.Send("removeall");
                Check("O1: with another program running, RemoveAllVirtualControllers() keeps the driver packages",
                      Ok(r) && MainPackages() > 0 && Registry.LocalMachine.OpenSubKey(@"SOFTWARE\HIDMaestro") != null,
                      $"{r}, {MainPackages()} package(s)");
            }
            using (var p = PeerProcess.Start("O2"))
            {
                string r = p.Send("removeall");
                Check("O2: with no other program, they go", Ok(r) && MainPackages() == 0, $"{r}, {MainPackages()} package(s)");
            }
            Clean();
            using (LiveRecord(ownerId, null))
            {
                using var p = PeerProcess.Start("O3");
                string r = p.Send("builderstep RemoveOldDriverPackages");
                Check("O3: with another program running, the public DriverBuilder.RemoveOldDriverPackages() keeps them and says why",
                      !Ok(r) && r.Contains("other running program", StringComparison.Ordinal) && MainPackages() > 0,
                      $"{r}, {MainPackages()} package(s)");
            }
        }
        finally { Native.DeleteRecord(ownerId); }
    }

    static void SectionP()
    {
        using var p1 = PeerProcess.Start("P1");
        Check("P: the first program installs", Ok(p1.Send("install")));
        using (var p2 = PeerProcess.Start("P2"))
            p2.Send("uninstall");
        Check("P: a second program's uninstall removed the packages", MainPackages() == 0, $"{MainPackages()} package(s)");
        string c = p1.Send("create pad F0F4 -");
        Check("P: the first program's next create deploys the driver again and succeeds", Ok(c) && MainPackages() > 0, c);
        if (Ok(c))
        {
            p1.Send("stream 3 0.7 125 0");
            var path = WaitPaths(0xBEEF, 0xF0F4, 1, 10_000);
            using var cap = path.Count == 1 ? HidCapture.Open(path[0]) : null;
            Check("P: its input arrives", cap != null && Arrives(cap));
        }
    }

    static void SectionQ()
    {
        using var p = PeerProcess.Start("Q");
        p.Send("install");
        using var held = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var holder = new Thread(() =>
        {
            using var m = Native.AdminMutex("Deploy");
            m.WaitOne();
            held.Set();
            release.Wait(15_000);
            m.ReleaseMutex();
        }) { IsBackground = true };
        holder.Start();
        held.Wait(10_000);
        p.Post("create pad F0F5 -");
        // A create that did not wait for the lock answers after its own
        // run, 1163 ms at the 95th percentile over 751 pad creates logged
        // on this machine. 2 s is that and half again.
        Thread.Sleep(2000);
        // The lock is held for 2 s from just before the create was sent.
        // Stamped before the holder lets go, so a create that waited for
        // the lock always answers after the stamp, and one that did not
        // answered before it.
        long released = Stopwatch.GetTimestamp();
        release.Set();
        string c = p.Receive("create");
        long arrived = p.LastArrival;
        holder.Join(5000);
        Check("Q: a create waits for the deploy lock another program holds, then succeeds",
              Ok(c) && arrived > released, $"{ReplyOrder(arrived, released)}: {c}");

        // Q2. The public DriverBuilder.SignDrivers() signs in the package
        // directory a deploy uses, so it waits for the lock too.
        using var held2 = new ManualResetEventSlim();
        using var release2 = new ManualResetEventSlim();
        var holder2 = new Thread(() =>
        {
            using var m = Native.AdminMutex("Deploy");
            m.WaitOne();
            held2.Set();
            release2.Wait(15_000);
            m.ReleaseMutex();
        }) { IsBackground = true };
        holder2.Start();
        held2.Wait(10_000);
        p.Post("builderstep SignDrivers");
        Thread.Sleep(3000);
        long released2 = Stopwatch.GetTimestamp();
        release2.Set();
        string s = p.Receive("SignDrivers");
        long arrived2 = p.LastArrival;
        holder2.Join(5000);
        Check("Q2: the public DriverBuilder.SignDrivers() waits for the deploy lock, then signs",
              Ok(s) && arrived2 > released2, $"{ReplyOrder(arrived2, released2)}: {s}");

        // Q3. GenerateCatalogs() catalogs the binaries SignDrivers() signed,
        // rather than staging and signing them again, and InstallDrivers()
        // reports that it installed nothing on a machine already running
        // this build's driver.
        string? driverDir = StagingPath(p.Send("stagingdir"));
        string signedDll = driverDir == null ? "" : Path.Combine(Path.GetDirectoryName(driverDir)!, "package", "HIDMaestro.dll");
        (DateTime When, byte[] Bytes)? before = File.Exists(signedDll) ? (File.GetLastWriteTimeUtc(signedDll), File.ReadAllBytes(signedDll)) : null;
        string g = p.Send("builderstep GenerateCatalogs");
        bool same = before != null && File.GetLastWriteTimeUtc(signedDll) == before.Value.When
                    && File.ReadAllBytes(signedDll).AsSpan().SequenceEqual(before.Value.Bytes);
        int cats = driverDir == null ? 0 : Directory.GetFiles(Path.Combine(Path.GetDirectoryName(driverDir)!, "package"), "*.cat").Length;
        Check("Q3: GenerateCatalogs() catalogs the binaries SignDrivers() signed, unchanged",
              Ok(g) && same && cats == 2, $"{g}; {(same ? "same file" : "rewritten")}; {cats} catalog(s)");
        string i = p.Send("builderstep InstallDrivers");
        Check("Q3: InstallDrivers() returns false when this build's driver is already installed",
              Ok(i) && PeerProcess.Field(i, "result") == "False", i);
    }

    static void SectionR()
    {
        const string ownerId = "0000000000000000000000000000000c";
        const string tag = "9.9.9-0123456789abcdef";
        string fake = Path.Combine(StagingRoot, tag);
        try
        {
            using (var p = PeerProcess.Start("R1"))
            {
                string sd = p.Send("stagingdir");
                string? dir = StagingPath(sd);
                string? own = dir == null ? null : Path.GetFileName(Path.GetDirectoryName(dir));
                string? recTag = Native.RecordValue(p.Pid, "StagingTag");
                Check("R1: a program that has only staged has a record naming its staging",
                      own != null && string.Equals(recTag, own, StringComparison.OrdinalIgnoreCase), $"record {recTag ?? "none"}, staging {own}");
            }

            Directory.CreateDirectory(Path.Combine(fake, "driver"));
            using (LiveRecord(ownerId, tag))
            {
                using var p = PeerProcess.Start("R2");
                Native.DropInstalledManifest();
                string ri = p.Send("install");
                Check("R2: a deploy keeps the staging a running program's record names", Ok(ri) && Directory.Exists(fake), ri);
            }
            using (var p = PeerProcess.Start("R3"))
            {
                Native.DropInstalledManifest();
                string ri = p.Send("install");
                Check("R3: once that program is gone the next deploy removes it", Ok(ri) && !Directory.Exists(fake), ri);
            }
        }
        finally
        {
            Native.DeleteRecord(ownerId);
            try { if (Directory.Exists(fake)) Directory.Delete(fake, true); } catch { }
        }
    }

    // ── I ──────────────────────────────────────────────────────────────

    static string ProgramDataRoot =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "HIDMaestro");
    static string StagingParent =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "HIDMaestro");
    static string StagingRoot => Path.Combine(StagingParent, "Staging");

    /// <summary>Reply to a peer "stagingdir" command, whose path runs to the
    /// end of the line so a directory with spaces survives.</summary>
    static string? StagingPath(string reply)
    {
        const string tag = "path=";
        int i = reply.IndexOf(tag, StringComparison.Ordinal);
        return i < 0 ? null : reply[(i + tag.Length)..].Trim();
    }

    /// <summary>Whether a v1.12.0 program's staging directory holds the two
    /// signed catalogs its deploy writes there.</summary>
    static bool StagingCataloged(string? dir) =>
        dir != null && File.Exists(Path.Combine(dir, "hidmaestro.cat")) && File.Exists(Path.Combine(dir, "hidmaestro_xusb.cat"));

    /// <summary>Puts a v1.12.0 program's staging in the state section E's
    /// install leaves it in, which sections U and Y need, so they test the
    /// same thing on any machine. A v1.12.0 create that finds a package of
    /// each INF in the driver store skips its own deploy
    /// (DeviceOrchestrator step 2, PnputilHelper.IsHidMaestroDriverInstalled)
    /// and hands UpdateDriverForPlugAndPlayDevicesW the hidmaestro.inf of
    /// its staging, %TEMP%\HIDMaestro_&lt;hash&gt; (DriverBuilder.EnsureExtracted,
    /// HMContext's infPath). That INF names hidmaestro.cat, which only its
    /// deploy's GenerateCatalogs writes. Without it the call fails with
    /// ERROR_NO_CATALOG_FOR_OEM_INF and the device gets no driver. The
    /// staging is put right through the two public DriverBuilder steps that
    /// write it, signing and cataloging, and never through v1.12.0's
    /// InstallDriver, whose deploy removes every HIDMaestro package from the
    /// store (RemoveOldDriverPackages). Later v1.12.0 peers share this
    /// process's %TEMP% and so the staging.</summary>
    static bool LegacyStagingCataloged(string section)
    {
        using var p = PeerProcess.Start($"{section}-v1.12.0-catalogs", "v1.12.0");
        string? dir = StagingPath(p.Send("stagingdir"));
        bool before = StagingCataloged(dir);
        if (dir != null && !before)
        {
            p.Send("builderstep SignDrivers");
            p.Send("builderstep GenerateCatalogs");
        }
        bool done = StagingCataloged(dir);
        Check($"{section}: the v1.12.0 program's staging carries its signed catalogs, as section E's install leaves it", done,
              dir == null ? "no staging" : $"{dir}, {(before ? "already there" : done ? "written now" : "not written")}");
        return done;
    }

    static void SectionI()
    {
        try
        {
            SectionIChecks();
            Clean();
            SectionIDeploy();
        }
        finally
        {
            // I3 makes the staging root writable by others. An SDK that does
            // not repair it would leave it that way, so the probe puts the
            // protection back itself and never leaves the machine weaker
            // than the SDK under test found it.
            try { if (Directory.Exists(StagingRoot) && Native.WhyWritableByOthers(StagingRoot) != null) Native.Protect(StagingRoot); }
            catch (Exception ex) { Check("I: the staging root is protected again", false, ex.Message); }
        }
    }

    static void SectionIChecks()
    {
        // I1. The driver payload stages under the protected directory, and
        // every directory on the path denies a non-administrator write.
        string? driverDir;
        using (var p = PeerProcess.Start("I1"))
        {
            p.Send("install");
            string r = p.Send("stagingdir");
            driverDir = Ok(r) ? StagingPath(r) : null;
            if (driverDir == null) { Check("I1: the driver payload stages somewhere", false, r); return; }
            Check("I1: the driver payload stages under %ProgramFiles%\\HIDMaestro\\Staging",
                  driverDir.StartsWith(StagingRoot, StringComparison.OrdinalIgnoreCase), driverDir);
            string? why = Native.WhyWritableByOthers(driverDir);
            Check("I1: its directory is Administrators/SYSTEM-write-only", why == null, why ?? "");
            // Every ancestor down from %ProgramFiles%\HIDMaestro.
            for (string d = driverDir; d.Length >= StagingParent.Length && d.StartsWith(StagingParent, StringComparison.OrdinalIgnoreCase);
                 d = Path.GetDirectoryName(d)!)
            {
                string? w = Native.WhyWritableByOthers(d);
                Check($"I1: {Path.GetFileName(d)} on the path denies others write", w == null, $"{d}: {w}");
                if (string.Equals(d, StagingParent, StringComparison.OrdinalIgnoreCase)) break;
            }
        }

        // I2. hmswd.exe stages under the protected directory too, and the
        // SDK no longer writes it to the user-writable %TEMP%\HIDMaestro it
        // used before. The stale copy a pre-2.0.0 run leaves there is
        // removed first, so the check reflects only what this SDK does.
        string legacyTemp = Path.Combine(Path.GetTempPath(), "HIDMaestro", "hmswd.exe");
        try { if (File.Exists(legacyTemp)) File.Delete(legacyTemp); } catch { }
        using (var p = PeerProcess.Start("I2"))
        {
            string r = p.Send("swdhelper");
            string? swd = Ok(r) ? StagingPath(r) : null;
            if (swd == null) { Check("I2: the SWD helper stages", false, r); return; }
            string swdDir = Path.GetDirectoryName(swd)!;
            Check("I2: hmswd.exe stages under the version's swd directory",
                  swd.StartsWith(StagingRoot, StringComparison.OrdinalIgnoreCase) &&
                  string.Equals(Path.GetFileName(swdDir), "swd", StringComparison.OrdinalIgnoreCase) &&
                  File.Exists(swd), swd);
            Check("I2: that directory is Administrators/SYSTEM-write-only",
                  Native.WhyWritableByOthers(swdDir) == null, Native.WhyWritableByOthers(swdDir) ?? "");
            Check("I2: the SDK did not write hmswd.exe to the user-writable %TEMP% location",
                  !File.Exists(legacyTemp), legacyTemp);
        }

        // I3. A staging tree a non-administrator could write before the SDK
        // ran is repaired, not used as found.
        Native.MakeUserWritable(StagingRoot);
        Check("I3: the planted staging root starts out writable by others",
              Native.WhyWritableByOthers(StagingRoot) != null);
        using (var p = PeerProcess.Start("I3"))
        {
            p.Send("install");
            string r = p.Send("stagingdir");
            string? dir = Ok(r) ? StagingPath(r) : null;
            Check("I3: the planted staging root is repaired to deny others write",
                  Native.WhyWritableByOthers(StagingRoot) == null, Native.WhyWritableByOthers(StagingRoot) ?? "");
            Check("I3: and the driver still stages into a protected directory",
                  dir != null && Native.WhyWritableByOthers(dir) == null, dir ?? r);
        }

        // I4. A staged file changed to different bytes of the same length is
        // caught by its hash on the next use, not trusted on its size.
        byte[]? good = ReadEmbedded(NativePrefix + "hidmaestro.inf");
        if (good == null) { Check("I4: the embedded hidmaestro.inf is readable", false); return; }
        string? dirA;
        using (var p = PeerProcess.Start("I4-a"))
        {
            p.Send("install");
            dirA = StagingPath(p.Send("stagingdir"));
        }
        string tool = dirA == null ? "" : Path.Combine(dirA, "hidmaestro.inf");
        if (dirA == null || !File.Exists(tool)) { Check("I4: hidmaestro.inf is staged", false, tool); return; }
        byte[] tampered = (byte[])good.Clone();
        for (int i = 0; i < tampered.Length; i++) tampered[i] ^= 0xFF;
        try
        {
            File.WriteAllBytes(tool, tampered);
            Check("I4: the staged INF starts out tampered, same length",
                  new FileInfo(tool).Length == good.Length && !File.ReadAllBytes(tool).SequenceEqual(good));
            // Staging only: a fresh process re-stages, and nothing in this
            // step reads the INF.
            using (var p = PeerProcess.Start("I4-b"))
                p.Send("stagingdir");
            Check("I4: the next use restores the staged INF from the embedded bytes",
                  File.ReadAllBytes(tool).SequenceEqual(good));
        }
        finally
        {
            // An SDK that trusts the size leaves the scrambled bytes in
            // place. Put the original back before anything later reads
            // it.
            try { if (!File.ReadAllBytes(tool).SequenceEqual(good)) File.WriteAllBytes(tool, good); } catch { }
        }

        // I5 to I7 plant files in the version's staging directory. An SDK
        // that stages somewhere else, such as a user's %TEMP%, gets no files
        // planted there, and these checks fail on that alone.
        string versionDir = Path.GetDirectoryName(dirA)!;
        if (!versionDir.StartsWith(StagingRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            foreach (string name in new[]
                     {
                         "I5: a deploy prunes the staging of versions no running program uses",
                         "I6: a staging directory replaced by a link is moved aside, not followed",
                         "I7: a temporary file a process left when it ended mid-write is removed",
                     })
                Check(name, false, $"the SDK stages in {versionDir}");
            return;
        }

        // I5. A deploy, which holds the deploy lock, removes the staging
        // directory of a version no running program uses, keeps its own, and
        // leaves a moved-aside directory in place rather than delete it by
        // path. The moved-aside one is planted directly under StagingRoot,
        // where the prune enumerates it, with a tag no live record names, so
        // only the prune's skip of a ".untrusted-" name keeps it.
        string stale = Path.Combine(StagingRoot, "0.0.1-0000000000000000");
        string movedAside = Path.Combine(StagingRoot, "0.0.2-0000000000000000.untrusted-00000000000000000000000000000000");
        Directory.CreateDirectory(Path.Combine(stale, "driver"));
        File.WriteAllText(Path.Combine(stale, "driver", "stale.txt"), "stale");
        Directory.CreateDirectory(movedAside);
        try
        {
            File.WriteAllText(Path.Combine(movedAside, "someone-elses.txt"), "x");
            Uninstall();
            using (var p = PeerProcess.Start("I5"))
            {
                string ri = p.Send("install");
                Check("I5: a deploy runs", PeerProcess.Field(ri, "outcome") == "Installed", ri);
            }
            Check("I5: the stale version's staging directory is removed", !Directory.Exists(stale), stale);
            Check("I5: a moved-aside directory is left in place, never deleted by path", Directory.Exists(movedAside), movedAside);
            Check("I5: this version's staging directory stays", Directory.Exists(versionDir), versionDir);
        }
        finally
        {
            // The probe planted that folder, so the probe removes it, whatever
            // happened above: the prune never will, and an S72 run must not
            // leave it under Program Files.
            try { if (Directory.Exists(movedAside)) Directory.Delete(movedAside, true); }
            catch (Exception e) { Console.WriteLine($"    could not remove I5's planted folder {movedAside}: {e.Message}"); }
        }

        // I6. A staging directory replaced by a link is moved aside, not
        // followed: the helper lands in a real, protected directory and the
        // link's target receives nothing.
        string swdOp = Path.Combine(versionDir, "swd");
        string linkTarget = Path.Combine(Path.GetTempPath(), "HIDMaestro_coexist_link_target");
        if (Directory.Exists(linkTarget)) Directory.Delete(linkTarget, true);
        Directory.CreateDirectory(linkTarget);
        if (Directory.Exists(swdOp)) Directory.Delete(swdOp, true);
        Directory.CreateSymbolicLink(swdOp, linkTarget);
        Check("I6: the swd directory starts out as a link",
              (File.GetAttributes(swdOp) & FileAttributes.ReparsePoint) != 0);
        using (var p = PeerProcess.Start("I6"))
        {
            string r = p.Send("swdhelper");
            string? swd = Ok(r) ? StagingPath(r) : null;
            Check("I6: the helper stages", swd != null && File.Exists(swd), r);
        }
        Check("I6: the swd directory is now a real directory",
              Directory.Exists(swdOp) && (File.GetAttributes(swdOp) & FileAttributes.ReparsePoint) == 0);
        Check("I6: and Administrators/SYSTEM-write-only",
              Native.WhyWritableByOthers(swdOp) == null, Native.WhyWritableByOthers(swdOp) ?? "");
        Check("I6: the link's target received nothing",
              Directory.GetFileSystemEntries(linkTarget).Length == 0,
              string.Join(", ", Directory.GetFileSystemEntries(linkTarget).Select(Path.GetFileName)));
        try { Directory.Delete(linkTarget, true); } catch { }

        // I7. A temporary file a process left when it ended between writing
        // a staged file and renaming it into place is removed on the next
        // use. One whose writer still runs is left alone.
        int deadPid;
        using (var gone = Process.Start(new ProcessStartInfo("cmd.exe", "/c exit 0") { UseShellExecute = false, CreateNoWindow = true })!)
        {
            gone.WaitForExit();
            deadPid = gone.Id;
        }
        string orphan = Path.Combine(swdOp, $"hmswd.exe.new-{deadPid}-00000000000000000000000000000000");
        string inFlight = Path.Combine(swdOp, $"hmswd.exe.new-{Environment.ProcessId}-00000000000000000000000000000000");
        File.WriteAllText(orphan, "orphan");
        File.WriteAllText(inFlight, "in flight");
        using (var p = PeerProcess.Start("I7"))
        {
            string r = p.Send("swdhelper");
            Check("I7: the helper stages", Ok(r), r);
        }
        Check("I7: the temporary file of a process that ended is removed", !File.Exists(orphan), orphan);
        Check("I7: the temporary file of a running process stays", File.Exists(inFlight), inFlight);
        try { File.Delete(inFlight); } catch { }
    }

    static void SectionS()
    {
        Uninstall();
        using var p = PeerProcess.Start("S");
        string r1 = p.Send("install");
        Check("S: the first deploy installs", PeerProcess.Field(r1, "outcome") == "Installed", r1);
        string dir = StagingPath(p.Send("stagingdir")) ?? "";
        string prefix = System.Runtime.InteropServices.RuntimeInformation.OSArchitecture == System.Runtime.InteropServices.Architecture.Arm64
            ? "HIDMaestro.Native.arm64." : "HIDMaestro.Native.x64.";
        foreach (string dll in new[] { "HIDMaestro.dll", "HMXInput.dll" })
        {
            byte[]? embedded = ReadEmbedded(prefix + dll);
            string staged = Path.Combine(dir, dll);
            Check($"S: after a deploy the driver staging's {dll} is still the embedded, unsigned binary",
                  embedded != null && File.Exists(staged) && File.ReadAllBytes(staged).AsSpan().SequenceEqual(embedded),
                  staged);
        }
        using (var other = PeerProcess.Start("S-other"))
            other.Send("uninstall");
        Check("S: another program's uninstall removed the packages", MainPackages() == 0, $"{MainPackages()} package(s)");
        string r2 = p.Send("install");
        Check("S: the same program's second deploy installs again", PeerProcess.Field(r2, "outcome") == "Installed", r2);
        string c = p.Send("create pad F0F6 -");
        Check("S: and a controller creates on it", Ok(c), c);
    }

    static int XusbPackages() => Directory.GetDirectories(FileRepository, "hidmaestro_xusb.inf_*").Length;

    /// <summary>The published name (oemNN.inf) of each package of an INF, as
    /// pnputil lists them.</summary>
    static List<string> PublishedNames(string originalName)
    {
        var psi = new ProcessStartInfo("pnputil.exe", "/enum-drivers")
        { UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true };
        using var proc = Process.Start(psi)!;
        string text = proc.StandardOutput.ReadToEnd();
        proc.WaitForExit();
        var names = new List<string>();
        string? published = null;
        foreach (string raw in text.Split('\n'))
        {
            string line = raw.Trim();
            if (line.StartsWith("Published Name:", StringComparison.OrdinalIgnoreCase))
                published = line["Published Name:".Length..].Trim();
            else if (line.StartsWith("Original Name:", StringComparison.OrdinalIgnoreCase)
                     && string.Equals(line["Original Name:".Length..].Trim(), originalName, StringComparison.OrdinalIgnoreCase)
                     && published != null)
                names.Add(published);
        }
        return names;
    }

    static void SectionT()
    {
        SectionT1();
        Clean();
        SectionT2();
        Clean();
        SectionT3();
        Clean();
        SectionT4();
        SectionT5();
    }

    /// <summary>The runner the deploy starts pnputil with, on a tool
    /// whose last line arrives after its own process has
    /// exited, from a child that shares its output: the line is in what the
    /// runner returns, as a tool's closing error has to be. A child that
    /// keeps the output open longer holds the runner for a bounded time.</summary>
    static void SectionT5()
    {
        // T6. A child holding the output for 60 s against the runner's 10 s
        // drain bound, both as the peer scales them
        // (HIDMAESTRO_TIMEOUT_SCALE): the runner gives up on the output at
        // the bound, says so, and keeps the tool's exit code, so the deploy
        // lock is not held until the child ends. The peer runs at half this
        // probe's scale, never below 0.5: the hold and the bound keep their
        // ratio at any scale, and a runner that waits for the child returns
        // at the hold, past the check's limit of the hold less 1 s. The hold
        // was 15 s, and on 2026-10-25 a loaded laptop's runner returned
        // 2.1 s past its 5 s bound, past that limit: 60 s leaves the limit
        // 24 s past the bound at half scale. The offline mode runs the same
        // check at scales 1, 1.5 and 2 (OF3).
        // T6 runs in its own peer while T5 runs in another, since neither
        // runner's timers depend on the other's.
        using var t6 = PeerProcess.Start("T6", timeoutScale: HalfTimeoutScale());
        t6.Post("runtool beyond");
        using (var p = PeerProcess.Start("T5"))
        {
            string r = p.Send("runtool");
            Check("T5: the tool runner returns a tool's output to its last line", PeerProcess.Field(r, "last") == "yes", r);
        }
        string h = t6.Receive("runtool beyond", 180_000);
        Check("T6: a child that keeps the tool's output open holds the runner for the drain bound, not until it ends",
              HeldForDrainBound(h), h);
    }

    /// <summary>Half the timeout scale this probe runs at, as the SDK reads
    /// it (TimeoutScale.ResolveFactor: 1 when unset, not a number or outside
    /// 0.1 to 100), and at least 0.5.</summary>
    static string HalfTimeoutScale() =>
        Math.Max(0.5, TimeoutScaleFactor() / 2).ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>The timeout scale this probe runs at, as the SDK reads it
    /// (TimeoutScale.ResolveFactor: 1 when unset, not a number or outside
    /// 0.1 to 100).</summary>
    static double TimeoutScaleFactor()
    {
        string? raw = Environment.GetEnvironmentVariable("HIDMAESTRO_TIMEOUT_SCALE");
        return double.TryParse(raw, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double v)
               && v >= 0.1 && v <= 100.0 ? v : 1.0;
    }

    /// <summary><paramref name="ms"/> at this probe's timeout scale, never
    /// below <paramref name="ms"/>.</summary>
    static int ScaledMs(int ms) => (int)Math.Min(int.MaxValue, ms * Math.Max(1.0, TimeoutScaleFactor()));

    /// <summary>A "runtool beyond" reply in which the runner returned at its
    /// drain bound with the output still open and the tool's exit code,
    /// short of the child's hold by more than a second.</summary>
    static bool HeldForDrainBound(string reply)
    {
        int ms = int.TryParse(PeerProcess.Field(reply, "ms"), out int v) ? v : -1;
        int drain = int.TryParse(PeerProcess.Field(reply, "drain"), out int d) ? d : -1;
        int hold = int.TryParse(PeerProcess.Field(reply, "hold"), out int x) ? x : -1;
        return drain > 0 && hold > drain && PeerProcess.Field(reply, "open") == "yes" && PeerProcess.Field(reply, "exit") == "0"
               && ms >= drain - 1_000 && ms < hold - 1_000;
    }

    static void SectionT1()
    {
        var xusb = PublishedNames("hidmaestro_xusb.inf");
        Check("T: this build's XUSB package is installed", xusb.Count == 1, string.Join(", ", xusb));
        if (xusb.Count != 1) return;
        Run("pnputil.exe", $"/delete-driver {xusb[0]}", FileRepository);
        Check("T: deleting it leaves the main package", XusbPackages() == 0 && MainPackages() == 1,
              $"{MainPackages()} main, {XusbPackages()} XUSB");
        using var p = PeerProcess.Start("T");
        string r = p.Send("install");
        Check("T: InstallDriver adds the missing package", Ok(r) && PeerProcess.Field(r, "outcome") == "Installed"
              && XusbPackages() == 1 && MainPackages() == 1, $"{r}, {MainPackages()} main, {XusbPackages()} XUSB");
        string c = p.Send("create xbox - coexist-t");
        Check("T: an Xbox 360 controller, which needs it, creates", Ok(c), c);
    }

    /// <summary>This build's packages installed and the record of them
    /// gone: the deploy finds both INFs at their own stamps and reinstalls
    /// nothing. A build whose two INFs carry different stamps, as one before
    /// v2.0.0 could, failed here and in T: each INF was compared with the
    /// driver INF's stamp.</summary>
    static void SectionT2()
    {
        Native.DropInstalledManifest();
        using var p = PeerProcess.Start("T2");
        string r = p.Send("install");
        Check("T2: with the record of the install gone, InstallDriver finds this build's packages current",
              PeerProcess.Field(r, "outcome") == "AlreadyCurrent" && MainPackages() == 1 && XusbPackages() == 1,
              $"{r}, {MainPackages()} main, {XusbPackages()} XUSB");
    }

    /// <summary>An older driver whose XUSB package is gone, and a program
    /// that creates without calling InstallDriver: the create's deploy gate
    /// upgrades the driver. Its own record entry, written before the gate,
    /// holds nothing.</summary>
    static void SectionT3()
    {
        if (!File.Exists(Path.Combine(AppContext.BaseDirectory, "legacy", "v1.12.0", "CoexistPeer.exe")))
        {
            Check("T3: the v1.12.0 peer is built", false, "build CoexistCheck.csproj");
            return;
        }
        Uninstall();
        using (var old = PeerProcess.Start("T3-v1.12.0", "v1.12.0"))
            Check("T3: a v1.12.0 program installs its driver", Ok(old.Send("install")));
        var xusb = PublishedNames("hidmaestro_xusb.inf");
        if (xusb.Count == 1) Run("pnputil.exe", $"/delete-driver {xusb[0]}", FileRepository);
        Check("T3: its XUSB package is deleted and its main package stays",
              xusb.Count == 1 && XusbPackages() == 0 && MainPackages() == 1, $"{MainPackages()} main, {XusbPackages()} XUSB");
        using var p = PeerProcess.Start("T3");
        string c = p.Send("create pad F0F7 -");
        string v = Ok(c) ? p.Send("driverversion") : "";
        // The controller reports this build's driver, the release its
        // embedded INF names. A release that changes no driver code embeds
        // the driver of the release before it, below the SDK's own version:
        // 2.2.0 embeds 2.1.0's.
        string? own = EmbeddedDriverVer("hidmaestro.inf");
        string release = own == null ? "none" : string.Join('.', own.Split('.').Take(3));
        Check("T3: a create without InstallDriver upgrades the driver to this build's and succeeds",
              Ok(c) && v == $"OK driverversion {release}",
              $"{c}; {v}; this build's driver {own ?? "none"}; SDK {p.SdkVersion}");
    }

    /// <summary>A running v1.12.0 program's Xbox 360 controller, whose XUSB
    /// companion runs on the v1.12.0 XUSB package, and the deploy policy's
    /// add of this build's XUSB package: the companion stays on its own
    /// package.</summary>
    static void SectionT4()
    {
        if (!File.Exists(Path.Combine(AppContext.BaseDirectory, "legacy", "v1.12.0", "CoexistPeer.exe")))
        {
            Check("T4: the v1.12.0 peer is built", false, "build CoexistCheck.csproj");
            return;
        }
        Uninstall();
        using var old = PeerProcess.Start("T4-v1.12.0", "v1.12.0");
        old.Send("install");
        string c = old.Send("create xbox - coexist-t4");
        Check("T4: the v1.12.0 program creates an Xbox 360 controller", Ok(c), c);
        if (!Ok(c)) return;
        List<(string Id, string? Version)> Companions() =>
            Native.InterfaceList(XusbGuid, null).Select(Native.InstanceOfInterface).Where(id => id != null)
                .Select(id => (id!, Native.DriverVersionOf(id!))).ToList();
        List<(string Id, string? Version)> before = new();
        WaitFor(() => (before = Companions()).Count == 1, 10_000);
        Check("T4: its XUSB companion runs on the v1.12.0 package",
              before.Count == 1 && before[0].Version?.StartsWith("1.12.0.", StringComparison.Ordinal) == true,
              string.Join(", ", before.Select(b => $"{b.Id} {b.Version}")));
        if (before.Count != 1) return;
        using (var p = PeerProcess.Start("T4"))
        {
            string a = p.Send("addpackages hidmaestro_xusb.inf");
            Check("T4: this build's XUSB package is added beside it", Ok(a) && XusbPackages() == 2, $"{a}, {XusbPackages()} XUSB");
        }
        // An add with /install moves matching devices onto the package
        // (PnPUtil Command Syntax: "install/update drivers on any matching
        // devices"). Any device install still queued after the add is
        // waited for here, up to the 2 s this check used to wait in full.
        uint settled = Native.CMP_WaitNoPendingInstallEvents(2000);
        string? after = Native.DriverVersionOf(before[0].Id);
        Check("T4: the running program's companion stays on its own package", after == before[0].Version,
              $"{before[0].Id}: {before[0].Version} before, {after ?? "absent"} after{(settled == 0 ? "" : ", installs still pending after 2 s")}");
    }

    static byte[]? ReadEmbedded(string logicalName)
    {
        try
        {
            using var s = typeof(HIDMaestro.HMContext).Assembly.GetManifestResourceStream(logicalName);
            if (s == null) return null;
            using var ms = new MemoryStream();
            s.CopyTo(ms);
            return ms.ToArray();
        }
        catch { return null; }
    }
}
