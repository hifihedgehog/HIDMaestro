// M: a program's first CreateController on a machine whose usbip-win2 host
// controller is an older release that carried no device since Windows
// started. The create moves it to the pinned release and then attaches its
// device. While another program holds the host controller or its root hub
// open, Windows takes no driver off them, and the create works through the
// older driver. After a move Windows refused, a create finishes the move
// first, once nothing holds the host controller open. Each case runs in a
// sandbox of its own, since a host controller that carried a device is not
// moved until Windows restarts, and each program is a process of its own, so
// its create is its first use of HIDMaestro. The programs that create run as
// a user's do, under an administrator's account with its elevated token
// (Accounts.cs), and the program that holds the host controller open runs as
// SYSTEM or under another account. Every verdict reads the machine
// directly: the request layout the driver answers, the image the kernel
// holds, the package on the devnode and the reports a HID read returns.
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
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

internal static partial class Program
{
    // The first and the second create of every program of M start at "Go1"
    // and "Go2".
    const string MoveGoEvent = @"Global\HIDMaestroS73MoveGo";
    const string MoveDoneEvent = @"Global\HIDMaestroS73MoveDone";
    const string MoveReadyEvent = @"Global\HIDMaestroS73MoveReady-";
    const string MoveLetGoEvent = @"Global\HIDMaestroS73MoveLetGo";

    // include/usbip/vhci.h: the host controller's device interface, the same
    // value in every release.
    static readonly Guid VhciInterface = new("B4030C06-DC5F-4FCC-87EB-E5515A0935C0");
    // usbiodef.h: GUID_DEVINTERFACE_USB_HUB.
    static readonly Guid HubInterface = new("F18A0E88-C30C-11D0-8815-00A0C906BED8");

    // Where M's programs leave their answers and logs. They run under other
    // accounts than this program, so every account may write there.
    const string MoveDir = @"C:\HIDMaestroMove";

    // hmswd's driver install is ended after 90 s, and the wait for the moved
    // host controller is 60 s. A create that has not returned by then hangs.
    const int CreateLimitMs = 420_000;

    const uint DN_NEED_RESTART = 0x100; // cfg.h

    /// <summary>What a program of M reports about one create.</summary>
    /// <param name="Ms">How long the create took, or null when no report
    /// came.</param>
    /// <param name="Error">What it threw, empty when it succeeded.</param>
    /// <param name="Fault">Why no HID read returned the state submitted, empty
    /// when one did.</param>
    /// <param name="Moves">How often it moved the host controller.</param>
    /// <param name="Speaks">The release whose layout the host controller
    /// answers once the create has returned.</param>
    /// <param name="Runs">How it ran right before the create: its account,
    /// whether with an elevated token, SeDebugPrivilege in that token, and
    /// what Windows said when it opened the program that holds the host
    /// controller open. Then SeDebugPrivilege after the create.</param>
    /// <param name="Later">What the SDK would say about the move if the
    /// program's next create failed, empty when nothing.</param>
    readonly record struct MoveAnswer(string? Ms, string Error, string Fault, int Moves, string Speaks, string Runs, string Later)
    {
        internal bool Created => Ms != null && Error.Length == 0;
        internal bool Works => Created && Fault.Length == 0;
        internal string Said => Ms == null ? "no answer"
            : $"{(Created ? $"in {Ms} ms" : $"failed after {Ms} ms: {Error}")}, {Moves} move(s), then the host controller answers as {Speaks}";
    }

    /// <summary>One case of M: <paramref name="release"/>'s host controller
    /// put on the machine, unused, then the programs of
    /// <paramref name="which"/>.
    /// <list type="bullet">
    /// <item>"one": one program, two creates.</item>
    /// <item>"two": two programs whose creates begin at the same
    /// moment.</item>
    /// <item>"held": two programs one after the other while a third, which
    /// runs as SYSTEM, holds the host controller open, and one more once it
    /// has ended. "hub" is the same with the root hub held open, "other" with
    /// the third under a plain account, and "own" with it under the account
    /// of the programs that create, not elevated.</item>
    /// <item>"unfinished": a host controller whose move Windows refused. One
    /// program's create beside the program that holds it open, and its next
    /// one once that program has ended. "unfinished-other" is the same with
    /// the holder under a plain account. In "unfinished-two" another program
    /// creates before that next one.</item>
    /// <item>"brief" and "late": a program lets go of the host controller 0.3
    /// and 2 s after the create began. "unfinished-late": the same 2 s after
    /// a move Windows refused.</item>
    /// <item>"install": HMContext.InstallUsbipBackend, called on a thread
    /// that owns a window.</item>
    /// </list></summary>
    static void Moved(string results, string release, string which)
    {
        string p = $"M {release}, " + which switch
        {
            "one" => "one program:",
            "two" => "two programs at once:",
            "held" => "held open by another program:",
            "hub" => "root hub held open by another program:",
            "other" => "held open by another account's program:",
            "own" => "held open by the same account's program:",
            "brief" => "held open 0.3 s into the create:",
            "late" => "held open 2 s into the create:",
            "unfinished" => "after a move Windows refused:",
            "unfinished-other" => "after a move Windows refused, held open by another account's program:",
            "unfinished-two" => "after a move Windows refused, two programs:",
            "unfinished-late" => "after a move Windows refused, held open 2 s into the create:",
            "install" => "InstallUsbipBackend on a window's thread:",
            _ => throw new ArgumentException($"M has no case '{which}'"),
        };
        string inf = Path.Combine(ForeignDir, "usbip2_ude.inf");
        string source = Path.Combine(ForeignDir, "source.txt");
        Record($"{p} the tree holds that release's host controller package", File.Exists(inf),
               File.Exists(source) ? File.ReadAllText(source).Trim() : "missing or fails its manifest's hashes");
        if (!File.Exists(inf)) return;

        // As that release's own installer leaves it: its package on a
        // devnode with no stamp and no record of HIDMaestro's.
        var (hc, _) = RegisterOnly();
        Registry.LocalMachine.DeleteSubKeyTree(RecordKey, throwOnMissingSubKey: false);
        bool unstamped = (bool)Installer.GetMethod("Unstamp", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, new object[] { hc })!;
        int put = Pnp.ForceDriver(inf, UdeHardwareId);
        bool answers = Answers();
        string? oldOem = Pnp.DriverInf(hc);
        string layout = release.StartsWith("0.9.7.", StringComparison.Ordinal) ? "0.9.7.x" : release;
        bool ready = put == 0 && unstamped && answers && SpokenLayout() == layout && oldOem != null;
        Record($"{p} its host controller answers and has carried no device", ready, $"force {put}, {HostController(hc)}");
        if (!ready) return;
        Pnp.InstallState(30_000);

        // A read that waits on a pipe, as in any program that reads another
        // one's output. Windows answers some questions about such a handle
        // only once the read has returned.
        var pipe = new System.IO.Pipes.AnonymousPipeServerStream(System.IO.Pipes.PipeDirection.In);
        new Thread(() => { try { pipe.ReadByte(); } catch { } }) { IsBackground = true }.Start();

        SharedFolder(MoveDir);
        int updates = UpdatesAsked();
        DateTime began = DateTime.UtcNow;
        using var first = SharedEvent(MoveGoEvent + "1", false);
        using var second = SharedEvent(MoveGoEvent + "2", !which.StartsWith("unfinished", StringComparison.Ordinal));
        using var done = SharedEvent(MoveDoneEvent, false);
        using var letGo = SharedEvent(MoveLetGoEvent, false);
        try
        {
            switch (which)
            {
                case "one":
                {
                    StartCreator("a", "dualsense-composite", "dualshock-4-v2-composite");
                    first.Set();
                    var (a1, a2) = (Answer("a", 1), Answer("a", 2));
                    Judge(p, "the first create", a1);
                    Judge(p, "the second create", a2);
                    JudgeMove(p, hc, oldOem!, a1, a2);
                    break;
                }
                case "two":
                {
                    StartCreator("a", "dualsense-composite");
                    StartCreator("b", "dualshock-4-v2-composite");
                    first.Set();
                    var (a, b) = (Answer("a", 1), Answer("b", 1));
                    Judge(p, "one program's create", a);
                    Judge(p, "the other program's create", b);
                    JudgeMove(p, hc, oldOem!, a, b);
                    break;
                }
                case "held":
                case "hub":
                case "other":
                case "own":
                {
                    var holder = StartHolder(p, which == "hub" ? HubPath() : InterfacePath(VhciInterface, null),
                                             which switch { "other" => PlainAccount, "own" => AdminAccount, _ => null });
                    first.Set();
                    StartCreator("a", "dualsense-composite", "dualshock-4-v2-composite");
                    var (a1, a2) = (Answer("a", 1), Answer("a", 2));
                    StartCreator("b", "dualsense-edge-composite");
                    var b = Answer("b", 1);
                    Judge(p, "the first create", a1);
                    Judge(p, "the second create", a2);
                    Judge(p, "another program's create", b);
                    JudgeLeft(p, hc, layout, oldOem!, updates, a1, a2, b);
                    // Windows lets a program open one of its own account.
                    JudgeRuns(p, which == "own" ? "0" : "5", a1, b);
                    Record($"{p} that program held it open all along", !holder.HasExited);
                    done.Set();
                    EndHolder(letGo, holder);
                    foreach (var (program, _) in s_movers.Values) program.WaitForExit(60_000);
                    done.Reset();
                    StartCreator("c", "dualsense-composite");
                    Judge(p, "a create once it has ended", Answer("c", 1));
                    break;
                }
                case "install":
                {
                    StartMover("a", AdminAccount, elevated: true, "--move-install", MoveDir, "a");
                    first.Set();
                    var a = Answer("a", 1);
                    Record($"{p} it succeeds", a.Created, a.Said);
                    JudgeMove(p, hc, oldOem!, a);
                    string[] seen = File.Exists(WindowFile(MoveDir)) ? File.ReadAllLines(WindowFile(MoveDir)) : new[] { "0", "0", "0", "0", "" };
                    Record($"{p} the window answers while the host controller moves", int.Parse(seen[0]) >= 10 && 2 * long.Parse(seen[1]) < long.Parse(a.Ms ?? "0"),
                           $"{seen[0]} messages answered, the slowest after {seen[1]} ms of {a.Ms ?? "0"} ms");
                    Record($"{p} its progress comes on the thread that called", int.Parse(seen[2]) > 0 && seen[3] == "0", $"{seen[2]} message(s), {seen[3]} on another thread: {seen[4]}");
                    break;
                }
                case "brief":
                case "late":
                {
                    var holder = StartHolder(p, InterfacePath(VhciInterface, null));
                    StartCreator("a", "dualsense-composite");
                    first.Set();
                    Thread.Sleep(which == "brief" ? 300 : 2000);
                    EndHolder(letGo, holder);
                    var a = Answer("a", 1);
                    Judge(p, "the first create", a);
                    // A create waits a second for the program that holds a
                    // working host controller open.
                    if (which == "brief") JudgeMove(p, hc, oldOem!, a);
                    else JudgeLeft(p, hc, layout, oldOem!, updates, a);
                    break;
                }
                case "unfinished":
                case "unfinished-other":
                case "unfinished-two":
                case "unfinished-late":
                {
                    // What a program that asks for the move while the host
                    // controller is open leaves: the pinned package on the
                    // devnode, the older driver in the kernel, and the older
                    // package deleted.
                    var holder = StartHolder(p, InterfacePath(VhciInterface, null), which == "unfinished-other" ? PlainAccount : null);
                    int asked = Pnp.ForceDriver(StagedPinnedInf(), UdeHardwareId);
                    var (deleted, _) = Run("pnputil.exe", 60_000, "/delete-driver", oldOem!);
                    Record($"{p} Windows kept the older driver and asks for a restart",
                           asked == 0 && deleted == 0 && SpokenLayout() == layout && (Pnp.Read(hc).Status & DN_NEED_RESTART) != 0
                           && !oldOem!.Equals(Pnp.DriverInf(hc), StringComparison.OrdinalIgnoreCase),
                           $"force {asked}, delete {deleted}, {HostController(hc)}");
                    if (which == "unfinished-late")
                    {
                        StartCreator("a", "dualsense-composite");
                        first.Set();
                        Thread.Sleep(2000);
                        EndHolder(letGo, holder);
                        var a = Answer("a", 1);
                        Judge(p, "the create", a);
                        JudgeMove(p, hc, oldOem!, a);
                        break;
                    }
                    first.Set();
                    StartCreator("a", "dualsense-composite", "dualsense-composite");
                    var a1 = Answer("a", 1);
                    Record($"{p} a create fails and names the program that holds the host controller open",
                           !a1.Created && a1.Error.StartsWith(nameof(HMResourceInUseException), StringComparison.Ordinal)
                           && a1.Error.Contains($"process {holder.Id}", StringComparison.Ordinal), a1.Said);
                    JudgeRuns(p, "5", a1);
                    EndHolder(letGo, holder);
                    var between = new List<MoveAnswer>();
                    if (which == "unfinished-two")
                    {
                        StartCreator("b", "dualshock-4-v2-composite");
                        between.Add(Answer("b", 1));
                        Judge(p, "another program's create, once the holder has ended,", between[0]);
                    }
                    second.Set();
                    var a2 = Answer("a", 2);
                    Judge(p, "that program's next create, once the holder has ended,", a2);
                    Record($"{p} a later failure of that program is not put down to the move", a2.Created && a2.Later.Length == 0, a2.Created ? a2.Later : "no controller");
                    JudgeMove(p, hc, oldOem!, between.Prepend(a1).Append(a2).ToArray());
                    break;
                }
            }
            Note($"{p} at the end {HostController(hc)}");
            foreach (var (program, line) in SdkLog().Where(l => l.Line.Contains("handles were not read", StringComparison.Ordinal) || l.Line.Contains("left alone", StringComparison.Ordinal)
                                                               || l.Line.Contains("still runs after an update", StringComparison.Ordinal)))
                Note($"{p} program {program}: {line}");
            foreach (string e in Pnp.Events(began, new[] { hc }, Run)) Note($"{p} event {e}");
        }
        finally
        {
            letGo.Set();
            first.Set();
            second.Set();
            done.Set();
            foreach (var (program, ready2) in s_movers.Values)
            {
                if (!program.WaitForExit(60_000)) try { program.Kill(); } catch { }
                program.Dispose();
                ready2.Dispose();
            }
            foreach (string log in Directory.GetFiles(MoveDir, "*.log")) File.Copy(log, Path.Combine(results, Path.GetFileName(log)), true);
        }
    }

    /// <summary>One create of a program: it succeeds, and a HID read of its
    /// controller returns the state the program submits.</summary>
    static void Judge(string p, string what, MoveAnswer a)
    {
        Record($"{p} {what} succeeds", a.Created, a.Said);
        Record($"{p} a HID read of that controller returns the state it submits", a.Works, a.Created ? a.Fault : "no controller");
    }

    /// <summary>The programs that create beside one that holds the host
    /// controller open: each has an administrator's elevated token with
    /// SeDebugPrivilege switched off right before its create and still off
    /// after it, and <paramref name="opens"/> is what Windows says when it
    /// opens the other one. Error 5 is a refusal.</summary>
    static void JudgeRuns(string p, string opens, params MoveAnswer[] creates) =>
        Record($"{p} the programs that create are elevated, {(opens == "0" ? "may" : "may not")} open that program, and keep the privileges they had",
               creates.All(a => a.Runs == $"{AdminAccount}, elevated, SeDebugPrivilege off, opens the other with {opens}, then SeDebugPrivilege off"),
               string.Join(" / ", creates.Select(a => a.Runs)));

    /// <summary>The move: one create made it, the driver that answers and
    /// the image the kernel holds are the pinned release's, Windows asks for
    /// no restart, the root hub has HIDMaestro's filter, which went on before
    /// the move ended, and the older package is out of the driver store. An
    /// attach of another program waits for the move's end, so it finds the
    /// filter there.</summary>
    static void JudgeMove(string p, string hc, string oldOem, params MoveAnswer[] creates)
    {
        int moves = creates.Sum(a => a.Moves);
        var loaded = LoadedUde();
        Record($"{p} the host controller moves once, and the pinned release's driver runs",
               moves == 1 && SpokenLayout() == "0.9.8.1" && loaded.Count == 1 && loaded[0].StartsWith("0.9.8.1 ", StringComparison.Ordinal)
               && (Pnp.Read(hc).Status & DN_NEED_RESTART) == 0,
               $"{moves} move(s), {HostController(hc)}");
        HubFilterChecks(p, hc);
        // The SDK's own log, in which each program's lines are in order.
        var said = SdkLog();
        string? mover = said.Where(l => l.Line.Contains("host controller is 0.9.8.1 after ", StringComparison.Ordinal)).Select(l => l.Program).FirstOrDefault();
        var steps = said.Where(l => l.Program == mover).Select(l => l.Line).ToList();
        int end = steps.FindIndex(l => l.Contains("host controller is 0.9.8.1 after ", StringComparison.Ordinal));
        int start = end < 0 ? -1 : steps.FindLastIndex(end, l => l.Contains("replacing the usbip-win2 ", StringComparison.Ordinal));
        int filter = start < 0 ? -1 : steps.FindIndex(start, l => l.Contains("root hub filter pass: 1 hub(s), 1 filtered", StringComparison.Ordinal));
        Record($"{p} the filter is on the root hub before the move ends", filter > start && filter < end && start >= 0,
               mover == null ? "no program's log has a finished move" : $"program {mover}, lines {start}, {filter} and {end} of its log");
        Record($"{p} the older package is out of the driver store", !UdePackages().Contains(oldOem, StringComparer.OrdinalIgnoreCase),
               $"{oldOem}, store {string.Join(",", UdePackages())}");
    }

    /// <summary>No move: the older driver answers, its image is the one the
    /// kernel holds and its service names, its package is on the devnode and
    /// alone in the driver store, Windows asks for no restart, and it was
    /// asked for no driver update since the <paramref name="updates"/> that
    /// came before.</summary>
    static void JudgeLeft(string p, string hc, string layout, string oldOem, int updates, params MoveAnswer[] creates)
    {
        int asked = UpdatesAsked() - updates;
        int moves = creates.Sum(a => a.Moves);
        var loaded = LoadedUde();
        string? service = ServiceImage();
        Record($"{p} Windows is not asked for the pinned release's driver, and the older one stays whole",
               moves == 0 && asked == 0 && updates > 0 && UdePackages().Count == 1 && SpokenLayout() == layout && loaded.Count == 1 && service != null && loaded[0] == ReleaseOf(service)
               && loaded[0].StartsWith("the older release ", StringComparison.Ordinal)
               && oldOem.Equals(Pnp.DriverInf(hc), StringComparison.OrdinalIgnoreCase) && (Pnp.Read(hc).Status & DN_NEED_RESTART) == 0,
               $"{moves} move(s), {asked} driver update(s) asked for, {HostController(hc)}");
    }

    // Each program M started, with the event it sets once it is ready.
    static readonly Dictionary<string, (Process Program, EventWaitHandle Ready)> s_movers = new(StringComparer.Ordinal);

    /// <summary>Starts this program with <paramref name="args"/> as SYSTEM,
    /// or under an account.</summary>
    static Process StartMover(string name, string? account, bool elevated, params string[] args)
    {
        var ready = SharedEvent(MoveReadyEvent + name, false);
        string exe = Environment.ProcessPath!;
        if (account == PlainAccount)
        {
            // The folder this program runs from may be closed to it.
            string own = Path.Combine(MoveDir, "probe");
            Directory.CreateDirectory(own);
            foreach (string f in Directory.GetFiles(AppContext.BaseDirectory)) File.Copy(f, Path.Combine(own, Path.GetFileName(f)), true);
            exe = Path.Combine(own, Path.GetFileName(exe));
        }
        var program = account == null
            ? Process.Start(new ProcessStartInfo(exe, args) { UseShellExecute = false, CreateNoWindow = true })!
            : StartAs(account, elevated, exe, args);
        s_movers[name] = (program, ready);
        var sw = Stopwatch.StartNew();
        while (!ready.WaitOne(100))
            if (program.HasExited || sw.ElapsedMilliseconds >= 60_000) { Note($"M: program {name} was not ready after {sw.ElapsedMilliseconds} ms"); break; }
        return program;
    }

    /// <summary>A program that creates one controller of each profile, the
    /// first at "Go1" and the second at "Go2". It has loaded the catalog when
    /// this returns.</summary>
    static void StartCreator(string name, params string[] profiles) =>
        StartMover(name, AdminAccount, elevated: true, "--move-create", MoveDir, name, string.Join(',', profiles));

    /// <summary>The program that holds the device at <paramref name="path"/>
    /// open (<see cref="HoldOpen"/>).</summary>
    static Process StartHolder(string p, string? path, string? account = null)
    {
        var holder = StartMover("holder", account, elevated: false, "--hold-open", MoveDir, "holder", path ?? "none");
        File.WriteAllText(HolderFile(MoveDir), $"{holder.Id}");
        Record($"{p} another program holds it open", !holder.HasExited, $"process {holder.Id}, {account ?? "SYSTEM"}, {path ?? "no interface"}");
        return holder;
    }

    static void EndHolder(EventWaitHandle letGo, Process holder)
    {
        letGo.Set();
        holder.WaitForExit(60_000);
    }

    static string AnswerFile(string dir, string name, int create) => Path.Combine(dir, $"move-{name}-{create}.txt");
    static string HolderFile(string dir) => Path.Combine(dir, "holder.txt");
    static string WindowFile(string dir) => Path.Combine(dir, "window.txt");
    static string LogFile(string dir, string name) => Path.Combine(dir, $"move-{name}-diag.log");

    /// <summary>The SDK's diagnostic lines of every program M started that
    /// uses it, by program.</summary>
    static List<(string Program, string Line)> SdkLog()
    {
        var lines = new List<(string, string)>();
        foreach (string name in s_movers.Keys)
        {
            if (!File.Exists(LogFile(MoveDir, name))) continue;
            using var reader = new StreamReader(new FileStream(LogFile(MoveDir, name), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
            while (reader.ReadLine() is { } line) lines.Add((name, line));
        }
        return lines;
    }

    /// <summary>What program <paramref name="name"/> reports about its create
    /// <paramref name="create"/>, once it has. No answer when the program
    /// ended before it, or when the create took longer than any wait in
    /// it.</summary>
    static MoveAnswer Answer(string name, int create)
    {
        string file = AnswerFile(MoveDir, name, create);
        var sw = Stopwatch.StartNew();
        while (!File.Exists(file))
        {
            if (s_movers[name].Program.HasExited && !File.Exists(file) || sw.ElapsedMilliseconds >= CreateLimitMs)
                return new MoveAnswer(null, "", "", 0, "", "no answer", "");
            Thread.Sleep(50);
        }
        string[] said = File.ReadAllLines(file);
        return new MoveAnswer(said[0], said[1], said[2], int.Parse(said[3]), said[4], said[5], said[6]);
    }

    /// <summary>One program of M (<see cref="StartCreator"/>). It keeps its
    /// controllers until the done event.</summary>
    static int MoveCreate(string dir, string name, string[] profiles)
    {
        DiagLog.Start(LogFile(dir, name));
        using var ctx = new HMContext();
        ctx.LoadDefaultProfiles();
        using var done = EventWaitHandle.OpenExisting(MoveDoneEvent);
        using (var ready = EventWaitHandle.OpenExisting(MoveReadyEvent + name)) ready.Set();
        var controllers = new List<HMController>();
        for (int n = 1; n <= profiles.Length; n++)
        {
            using (var go = EventWaitHandle.OpenExisting(MoveGoEvent + n)) go.WaitOne(CreateLimitMs);
            var profile = ctx.GetProfile(profiles[n - 1])!;
            int moves = LegacyMoves();
            DebugPrivilegeOff();
            string error = "", fault = "", runs = Runs(dir);
            DiagLog.Note($"probe: {name} creates {profile.Id}, {runs}");
            var took = Stopwatch.StartNew();
            try { controllers.Add(ctx.CreateController(profile, $"{name}-{n}")); }
            catch (Exception ex) { error = $"{ex.GetType().Name}: {ex.Message}".Replace('\r', ' ').Replace('\n', ' '); }
            took.Stop();
            DiagLog.Note($"probe: {name}'s create of {profile.Id} returned after {took.ElapsedMilliseconds} ms {error}, SeDebugPrivilege {DebugPrivilege()}");
            moves = LegacyMoves() - moves;
            string speaks = SpokenLayout() ?? "none";
            if (error.Length == 0)
                try { fault = Fault(controllers[^1], profile) ?? ""; }
                catch (Exception ex) { fault = $"{ex.GetType().Name}: {ex.Message}".Replace('\r', ' ').Replace('\n', ' '); }
            WriteAnswer(dir, name, n, took.ElapsedMilliseconds, error, fault, moves, speaks, $"{runs}, then SeDebugPrivilege {DebugPrivilege()}", Later());
        }
        done.WaitOne(900_000);
        foreach (var c in controllers) c.Dispose();
        return 0;
    }

    /// <summary>How this program runs (<see cref="MoveAnswer"/>).</summary>
    static string Runs(string dir) =>
        $"{Environment.UserName}, {(Environment.IsPrivilegedProcess ? "elevated" : "not elevated")}, SeDebugPrivilege {DebugPrivilege()}" +
        (File.Exists(HolderFile(dir)) ? $", opens the other with {OpenForHandles(int.Parse(File.ReadAllText(HolderFile(dir))))}" : "");

    /// <summary>Writes an answer beside its name and renames it, so a reader
    /// finds it whole.</summary>
    static void WriteAnswer(string dir, string name, int create, long ms, string error, string fault, int moves, string speaks, string runs, string later)
    {
        string file = AnswerFile(dir, name, create);
        File.WriteAllLines(file + ".part", new[] { $"{ms}", error, fault, $"{moves}", speaks, runs, later });
        File.Move(file + ".part", file);
    }

    /// <summary>The program of "install": it calls InstallUsbipBackend on a
    /// thread that owns a message-only window, while another thread sends
    /// that window one message after the other.</summary>
    static int MoveInstall(string dir, string name)
    {
        DiagLog.Start(LogFile(dir, name));
        using (var ready = EventWaitHandle.OpenExisting(MoveReadyEvent + name)) ready.Set();
        using (var go = EventWaitHandle.OpenExisting(MoveGoEvent + "1")) go.WaitOne(CreateLimitMs);
        IntPtr window = CreateWindowExW(0, "Static", "", 0, 0, 0, 0, 0, -3 /* HWND_MESSAGE */, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        if (window == IntPtr.Zero) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), "CreateWindowEx failed.");
        int caller = Environment.CurrentManagedThreadId, answered = 0;
        long slowest = 0;
        bool over = false;
        var sender = new Thread(() =>
        {
            while (!Volatile.Read(ref over))
            {
                var wait = Stopwatch.StartNew();
                if (SendMessageTimeoutW(window, 0 /* WM_NULL */, IntPtr.Zero, IntPtr.Zero, 0 /* SMTO_NORMAL */, 60_000, out _) == IntPtr.Zero) break;
                answered++;
                slowest = Math.Max(slowest, wait.ElapsedMilliseconds);
                Thread.Sleep(5);
            }
        }) { IsBackground = true };
        var progress = new List<(int Thread, string Text)>();
        string error = "", runs = Runs(dir);
        int moves = LegacyMoves();
        sender.Start();
        var took = Stopwatch.StartNew();
        try { HMContext.InstallUsbipBackend(text => { lock (progress) progress.Add((Environment.CurrentManagedThreadId, text)); }); }
        catch (Exception ex) { error = $"{ex.GetType().Name}: {ex.Message}".Replace('\r', ' ').Replace('\n', ' '); }
        took.Stop();
        Volatile.Write(ref over, true);
        // The last message can be on its way to this thread.
        while (!sender.Join(20)) PeekMessageW(out _, IntPtr.Zero, 0, 0, 0);
        File.WriteAllLines(WindowFile(dir), new[] { $"{answered}", $"{slowest}", $"{progress.Count}", $"{progress.Count(m => m.Thread != caller)}", string.Join(" / ", progress.Select(m => m.Text)) });
        WriteAnswer(dir, name, 1, took.ElapsedMilliseconds, error, "", LegacyMoves() - moves, SpokenLayout() ?? "none", runs, Later());
        return 0;
    }

    /// <summary>What the SDK says about the move when a create fails for
    /// another reason, empty when nothing (AfterFailedMove).</summary>
    static string Later()
    {
        var method = Installer.GetMethod("AfterFailedMove", BindingFlags.NonPublic | BindingFlags.Static);
        if (method == null) return "UsbipDriverInstaller.AfterFailedMove is not in this SDK";
        return method.Invoke(null, new object[] { new TimeoutException("the create failed for another reason") }) is Exception said ? $"{said.GetType().Name}: {said.Message}" : "";
    }

    /// <summary>Null when a read of the controller's HID interface returns
    /// the state submitted, and otherwise what went wrong.</summary>
    static string? Fault(HMController c, HMProfile profile)
    {
        Sdk.Controller = c;
        var sw = Stopwatch.StartNew();
        while (Hid.Paths(profile.VendorId, profile.ProductId).Count == 0)
        {
            if (sw.ElapsedMilliseconds >= 30_000) return "no HID interface within 30 s";
            Thread.Sleep(100);
        }
        // Windows restarts the first HID game controllers it installs.
        string install = Pnp.InstallState(30_000);
        string why = "";
        for (int attempt = 0; attempt < 2; attempt++)
        {
            var paths = Hid.Paths(profile.VendorId, profile.ProductId);
            if (paths.Count == 0) { why = "its HID interface left"; Thread.Sleep(1000); continue; }
            var idle = ReadWith(paths[0], new HMGamepadState());
            var pressed = ReadWith(paths[0], Sdk.Pressed);
            if (SteadyDifferences(idle, pressed).Count > 0) return null;
            why = $"no byte differs between the neutral and the pressed window, device installation {install}, {idle} / {pressed}";
        }
        return why;
    }

    /// <summary>The program that holds a device open, the host controller the
    /// way usbip-win2's own window does as long as it runs (userspace/wusbip
    /// app.cpp and utils.cpp): one handle for requests, and one on which a
    /// read for the next device state waits. Ends at the let-go
    /// event.</summary>
    static int HoldOpen(string name, string path)
    {
        SafeFileHandle Open() => CreateFileW(path, 0xC0000000 /* GENERIC_READ | GENERIC_WRITE */, 0x1 | 0x2 /* FILE_SHARE_READ | FILE_SHARE_WRITE */,
                                             IntPtr.Zero, 3 /* OPEN_EXISTING */, 0, IntPtr.Zero);
        using var requests = Open();
        var states = Open();
        if (requests.IsInvalid || states.IsInvalid) return 2;
        new Thread(() =>
        {
            // The host controller takes a read of its device_state's size
            // alone, about 1100 bytes, and returns any other at once. The
            // root hub takes none.
            for (int length = 1100; length <= 1200; length += 4)
            {
                var state = new byte[length];
                while (ReadFile(states, state, length, out _, IntPtr.Zero)) { }
            }
        }) { IsBackground = true }.Start();
        using var letGo = EventWaitHandle.OpenExisting(MoveLetGoEvent);
        using (var ready = EventWaitHandle.OpenExisting(MoveReadyEvent + name)) ready.Set();
        letGo.WaitOne(900_000);
        // The waiting read ends with the process.
        return 0;
    }

    /// <summary>The first interface of a class, of one device or of
    /// any.</summary>
    static string? InterfacePath(Guid interfaceClass, string? deviceId)
    {
        if (CM_Get_Device_Interface_List_SizeW(out uint len, ref interfaceClass, deviceId, 0) != 0 || len <= 1) return null;
        var buf = new char[len];
        return CM_Get_Device_Interface_ListW(ref interfaceClass, deviceId, buf, len, 0) != 0 ? null
            : new string(buf).Split('\0', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
    }

    /// <summary>The interface of the host controller's root hub, its one
    /// child.</summary>
    static string? HubPath() => Installed().Hub is { } hub ? InterfacePath(HubInterface, hub) : null;

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr CreateWindowExW(uint exStyle, string className, string title, uint style, int x, int y, int width, int height,
        IntPtr parent, IntPtr menu, IntPtr instance, IntPtr parameter);
    [DllImport("user32.dll", SetLastError = true)]
    static extern IntPtr SendMessageTimeoutW(IntPtr window, uint message, IntPtr wParam, IntPtr lParam, uint flags, uint timeoutMs, out IntPtr result);
    /// <param name="message">MSG, 48 bytes on a 64-bit Windows.</param>
    [DllImport("user32.dll")]
    static extern bool PeekMessageW(out Message message, IntPtr window, uint first, uint last, uint remove);
    [StructLayout(LayoutKind.Sequential, Size = 48)]
    struct Message { public IntPtr Window; }
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    static extern uint CM_Get_Device_Interface_List_SizeW(out uint len, ref Guid g, string? deviceId, uint flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    static extern uint CM_Get_Device_Interface_ListW(ref Guid g, string? deviceId, char[] buffer, uint len, uint flags);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool ReadFile(SafeFileHandle file, byte[] buffer, int length, out int read, IntPtr overlapped);

    /// <summary>How many driver updates of the host controller Windows was
    /// asked for, from its device installation log.</summary>
    static int UpdatesAsked()
    {
        string log = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "INF", "setupapi.dev.log");
        using var reader = new StreamReader(new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
        int asked = 0;
        while (reader.ReadLine() is { } line)
            if (line.StartsWith(">>>", StringComparison.Ordinal) && line.Contains($"(UpdateDriverForPlugAndPlayDevices) - {UdeHardwareId}]", StringComparison.OrdinalIgnoreCase)) asked++;
        return asked;
    }

    /// <summary>The image the usbip2_ude service names, or null.</summary>
    static string? ServiceImage() =>
        (string?)Installer.GetMethod("InstalledUdeImagePath", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, null);

    /// <summary>The host controller as it stands: the release whose request
    /// layout it answers, the image the kernel holds, the image its service
    /// names, its package and its devnode.</summary>
    static string HostController(string hc)
    {
        string? service = ServiceImage();
        return $"{hc} answers as {SpokenLayout() ?? "none"}, the kernel holds {string.Join(" and ", LoadedUde().DefaultIfEmpty("no usbip2_ude.sys"))}, " +
               $"the service names {(service == null ? "none" : ReleaseOf(service))}, package {Pnp.DriverInf(hc) ?? "none"}, {Pnp.Read(hc)}, store {string.Join(",", UdePackages())}";
    }

    /// <summary>The release an image is of, by its bytes, and its
    /// folder.</summary>
    static string ReleaseOf(string path)
    {
        string folder = Path.GetFileName(Path.GetDirectoryName(path)) ?? "";
        if (!File.Exists(path)) return $"a file that is gone ({folder})";
        static string Hash(string file) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(file)));
        string hash = Hash(path);
        string pinned = (string)Installer.GetMethod("PinnedUdeHash", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, new object[] { "usbip2_ude.sys" })!;
        string older = Path.Combine(ForeignDir, "usbip2_ude.sys");
        string release = hash.Equals(pinned, StringComparison.OrdinalIgnoreCase) ? "0.9.8.1"
            : File.Exists(older) && hash == Hash(older) ? "the older release"
            : $"unknown {hash[..12]}";
        return $"{release} ({folder})";
    }

    [DllImport("ntdll.dll")]
    static extern int NtQuerySystemInformation(int infoClass, byte[] buffer, int length, out int needed);

    /// <summary>Each usbip2_ude.sys the kernel holds, as its release and
    /// folder (SystemModuleInformation, whose entries carry the image's full
    /// path 40 bytes in and are 296 bytes long on a 64-bit Windows).</summary>
    static List<string> LoadedUde()
    {
        var found = new List<string>();
        var buf = new byte[1 << 20];
        int status = NtQuerySystemInformation(11, buf, buf.Length, out int needed);
        if (status == unchecked((int)0xC0000004) /* STATUS_INFO_LENGTH_MISMATCH */)
        {
            buf = new byte[needed + (1 << 16)];
            status = NtQuerySystemInformation(11, buf, buf.Length, out _);
        }
        if (status != 0) { found.Add($"unreadable (0x{status:X8})"); return found; }
        string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        int count = BitConverter.ToInt32(buf, 0);
        for (int i = 0; i < count; i++)
        {
            int at = 8 + i * 296 + 40;
            if (at + 256 > buf.Length) break;
            string name = Encoding.ASCII.GetString(buf, at, 256).Split('\0')[0];
            if (!name.EndsWith(@"\usbip2_ude.sys", StringComparison.OrdinalIgnoreCase)) continue;
            found.Add(ReleaseOf(name.StartsWith(@"\SystemRoot\", StringComparison.OrdinalIgnoreCase)
                ? Path.Combine(windows, name[12..]) : name.Replace(@"\??\", "", StringComparison.Ordinal)));
        }
        return found;
    }
}
