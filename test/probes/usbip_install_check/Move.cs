// M: a program's first CreateController on a machine whose usbip-win2 host
// controller is an older release that carried no device since Windows
// started. The create moves it to the pinned release and then attaches its
// device. While another program holds the host controller or its root hub
// open, Windows takes no driver off them, and the create works through the
// older driver. After a move Windows refused, a create finishes the move
// first, once nothing holds the host controller open. Each case runs in a
// sandbox of its own, since a host controller that carried a device is not
// moved until Windows restarts, and each program is a process of its own, so
// its create is its first use of HIDMaestro. Every verdict reads the machine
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
    readonly record struct MoveAnswer(string? Ms, string Error, string Fault, int Moves, string Speaks)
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
    /// <item>"held": two programs one after the other while a third holds the
    /// host controller open, and one more once it has ended. "hub" is the
    /// same with the root hub held open.</item>
    /// <item>"unfinished": a host controller whose move Windows refused. One
    /// program's create beside the program that holds it open, and its next
    /// one once that program has ended.</item>
    /// <item>"brief" and "late": a program lets go of the host controller 0.3
    /// and 2 s after the create began. "unfinished-late": the same 2 s after
    /// a move Windows refused.</item>
    /// </list></summary>
    static void Moved(string results, string release, string which)
    {
        string p = $"M {release}, " + which switch
        {
            "one" => "one program:",
            "two" => "two programs at once:",
            "held" => "held open by another program:",
            "hub" => "root hub held open by another program:",
            "brief" => "held open 0.3 s into the create:",
            "late" => "held open 2 s into the create:",
            "unfinished" => "after a move Windows refused:",
            "unfinished-late" => "after a move Windows refused, held open 2 s into the create:",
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

        DateTime began = DateTime.UtcNow;
        using var first = new EventWaitHandle(false, EventResetMode.ManualReset, MoveGoEvent + "1");
        using var second = new EventWaitHandle(which != "unfinished", EventResetMode.ManualReset, MoveGoEvent + "2");
        using var done = new EventWaitHandle(false, EventResetMode.ManualReset, MoveDoneEvent);
        using var letGo = new EventWaitHandle(false, EventResetMode.ManualReset, MoveLetGoEvent);
        try
        {
            switch (which)
            {
                case "one":
                {
                    StartCreator(results, "a", "dualsense-composite", "dualshock-4-v2-composite");
                    first.Set();
                    var (a1, a2) = (Answer(results, "a", 1), Answer(results, "a", 2));
                    Judge(p, "the first create", a1);
                    Judge(p, "the second create", a2);
                    JudgeMove(p, hc, oldOem!, a1, a2);
                    break;
                }
                case "two":
                {
                    StartCreator(results, "a", "dualsense-composite");
                    StartCreator(results, "b", "dualshock-4-v2-composite");
                    first.Set();
                    var (a, b) = (Answer(results, "a", 1), Answer(results, "b", 1));
                    Judge(p, "one program's create", a);
                    Judge(p, "the other program's create", b);
                    JudgeMove(p, hc, oldOem!, a, b);
                    break;
                }
                case "held":
                case "hub":
                {
                    var holder = StartHolder(p, results, which == "hub" ? HubPath() : InterfacePath(VhciInterface, null));
                    first.Set();
                    StartCreator(results, "a", "dualsense-composite", "dualshock-4-v2-composite");
                    var (a1, a2) = (Answer(results, "a", 1), Answer(results, "a", 2));
                    StartCreator(results, "b", "dualsense-edge-composite");
                    var b = Answer(results, "b", 1);
                    Judge(p, "the first create", a1);
                    Judge(p, "the second create", a2);
                    Judge(p, "another program's create", b);
                    JudgeLeft(p, hc, layout, oldOem!, a1, a2, b);
                    Record($"{p} that program held it open all along", !holder.HasExited);
                    done.Set();
                    EndHolder(letGo, holder);
                    foreach (var (program, _) in s_movers.Values) program.WaitForExit(60_000);
                    done.Reset();
                    StartCreator(results, "c", "dualsense-composite");
                    Judge(p, "a create once it has ended", Answer(results, "c", 1));
                    break;
                }
                case "brief":
                case "late":
                {
                    var holder = StartHolder(p, results, InterfacePath(VhciInterface, null));
                    StartCreator(results, "a", "dualsense-composite");
                    first.Set();
                    Thread.Sleep(which == "brief" ? 300 : 2000);
                    EndHolder(letGo, holder);
                    var a = Answer(results, "a", 1);
                    Judge(p, "the first create", a);
                    // A create waits a second for the program that holds a
                    // working host controller open.
                    if (which == "brief") JudgeMove(p, hc, oldOem!, a);
                    else JudgeLeft(p, hc, layout, oldOem!, a);
                    break;
                }
                case "unfinished":
                case "unfinished-late":
                {
                    // What a program that asks for the move while the host
                    // controller is open leaves: the pinned package on the
                    // devnode, the older driver in the kernel, and the older
                    // package deleted.
                    var holder = StartHolder(p, results, InterfacePath(VhciInterface, null));
                    int asked = Pnp.ForceDriver(StagedPinnedInf(), UdeHardwareId);
                    var (deleted, _) = Run("pnputil.exe", 60_000, "/delete-driver", oldOem!);
                    Record($"{p} Windows kept the older driver and asks for a restart",
                           asked == 0 && deleted == 0 && SpokenLayout() == layout && (Pnp.Read(hc).Status & DN_NEED_RESTART) != 0
                           && !oldOem!.Equals(Pnp.DriverInf(hc), StringComparison.OrdinalIgnoreCase),
                           $"force {asked}, delete {deleted}, {HostController(hc)}");
                    if (which == "unfinished-late")
                    {
                        StartCreator(results, "a", "dualsense-composite");
                        first.Set();
                        Thread.Sleep(2000);
                        EndHolder(letGo, holder);
                        var a = Answer(results, "a", 1);
                        Judge(p, "the create", a);
                        JudgeMove(p, hc, oldOem!, a);
                        break;
                    }
                    first.Set();
                    StartCreator(results, "a", "dualsense-composite", "dualsense-composite");
                    var a1 = Answer(results, "a", 1);
                    Record($"{p} a create fails and names the program that holds the host controller open",
                           !a1.Created && a1.Error.StartsWith(nameof(HMResourceInUseException), StringComparison.Ordinal)
                           && a1.Error.Contains($"process {holder.Id}", StringComparison.Ordinal), a1.Said);
                    EndHolder(letGo, holder);
                    second.Set();
                    var a2 = Answer(results, "a", 2);
                    Judge(p, "that program's next create, once the other has ended,", a2);
                    JudgeMove(p, hc, oldOem!, a1, a2);
                    break;
                }
            }
            Note($"{p} at the end {HostController(hc)}");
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
        }
    }

    /// <summary>One create of a program: it succeeds, and a HID read of its
    /// controller returns the state the program submits.</summary>
    static void Judge(string p, string what, MoveAnswer a)
    {
        Record($"{p} {what} succeeds", a.Created, a.Said);
        Record($"{p} a HID read of that controller returns the state it submits", a.Works, a.Created ? a.Fault : "no controller");
    }

    /// <summary>The move: one create made it, the driver that answers and
    /// the image the kernel holds are the pinned release's, Windows asks for
    /// no restart, and the older package is out of the driver store.</summary>
    static void JudgeMove(string p, string hc, string oldOem, params MoveAnswer[] creates)
    {
        int moves = creates.Sum(a => a.Moves);
        var loaded = LoadedUde();
        Record($"{p} the host controller moves once, and the pinned release's driver runs",
               moves == 1 && SpokenLayout() == "0.9.8.1" && loaded.Count == 1 && loaded[0].StartsWith("0.9.8.1 ", StringComparison.Ordinal)
               && (Pnp.Read(hc).Status & DN_NEED_RESTART) == 0,
               $"{moves} move(s), {HostController(hc)}");
        Record($"{p} the older package is out of the driver store", !UdePackages().Contains(oldOem, StringComparer.OrdinalIgnoreCase),
               $"{oldOem}, store {string.Join(",", UdePackages())}");
    }

    /// <summary>No move: the older driver answers, its image is the one the
    /// kernel holds and its service names, its package is on the devnode, and
    /// Windows asks for no restart.</summary>
    static void JudgeLeft(string p, string hc, string layout, string oldOem, params MoveAnswer[] creates)
    {
        int moves = creates.Sum(a => a.Moves);
        var loaded = LoadedUde();
        string? service = ServiceImage();
        Record($"{p} the older driver stays whole, with its own image, service and package",
               moves == 0 && SpokenLayout() == layout && loaded.Count == 1 && service != null && loaded[0] == ReleaseOf(service)
               && loaded[0].StartsWith("the older release ", StringComparison.Ordinal)
               && oldOem.Equals(Pnp.DriverInf(hc), StringComparison.OrdinalIgnoreCase) && (Pnp.Read(hc).Status & DN_NEED_RESTART) == 0,
               $"{moves} move(s), {HostController(hc)}");
    }

    // Each program M started, with the event it sets once it is ready.
    static readonly Dictionary<string, (Process Program, EventWaitHandle Ready)> s_movers = new(StringComparer.Ordinal);

    static Process StartMover(string results, string name, params string[] args)
    {
        var ready = new EventWaitHandle(false, EventResetMode.ManualReset, MoveReadyEvent + name);
        var psi = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true };
        foreach (string a in args) psi.ArgumentList.Add(a);
        if (DiagLog.On)
        {
            psi.ArgumentList.Add("diag");
            psi.Environment["HIDMAESTRO_DIAG"] = "1";
        }
        var program = Process.Start(psi)!;
        s_movers[name] = (program, ready);
        var sw = Stopwatch.StartNew();
        while (!ready.WaitOne(100))
            if (program.HasExited || sw.ElapsedMilliseconds >= 60_000) { Note($"M: program {name} was not ready after {sw.ElapsedMilliseconds} ms"); break; }
        return program;
    }

    /// <summary>A program that creates one controller of each profile, the
    /// first at "Go1" and the second at "Go2". It has loaded the catalog when
    /// this returns.</summary>
    static void StartCreator(string results, string name, params string[] profiles) =>
        StartMover(results, name, "--move-create", results, name, string.Join(',', profiles));

    /// <summary>The program that holds the device at <paramref name="path"/>
    /// open (<see cref="HoldOpen"/>).</summary>
    static Process StartHolder(string p, string results, string? path)
    {
        var holder = StartMover(results, "holder", "--hold-open", results, "holder", path ?? "none");
        Record($"{p} another program holds it open", !holder.HasExited, $"process {holder.Id}, {path ?? "no interface"}");
        return holder;
    }

    static void EndHolder(EventWaitHandle letGo, Process holder)
    {
        letGo.Set();
        holder.WaitForExit(60_000);
    }

    static string AnswerFile(string results, string name, int create) => Path.Combine(results, $"move-{name}-{create}.txt");

    /// <summary>What program <paramref name="name"/> reports about its create
    /// <paramref name="create"/>, once it has. No answer when the program
    /// ended before it, or when the create took longer than any wait in
    /// it.</summary>
    static MoveAnswer Answer(string results, string name, int create)
    {
        string file = AnswerFile(results, name, create);
        var sw = Stopwatch.StartNew();
        while (!File.Exists(file))
        {
            if (s_movers[name].Program.HasExited && !File.Exists(file) || sw.ElapsedMilliseconds >= CreateLimitMs)
                return new MoveAnswer(null, "", "", 0, "");
            Thread.Sleep(50);
        }
        string[] said = File.ReadAllLines(file);
        return new MoveAnswer(said[0], said[1], said[2], int.Parse(said[3]), said[4]);
    }

    /// <summary>One program of M (<see cref="StartCreator"/>). It keeps its
    /// controllers until the done event.</summary>
    static int MoveCreate(string results, string name, string[] profiles)
    {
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
            string error = "", fault = "";
            DiagLog.Note($"probe: {name} creates {profile.Id}");
            var took = Stopwatch.StartNew();
            try { controllers.Add(ctx.CreateController(profile, $"{name}-{n}")); }
            catch (Exception ex) { error = $"{ex.GetType().Name}: {ex.Message}".Replace('\r', ' ').Replace('\n', ' '); }
            took.Stop();
            DiagLog.Note($"probe: {name}'s create of {profile.Id} returned after {took.ElapsedMilliseconds} ms {error}");
            moves = LegacyMoves() - moves;
            string speaks = SpokenLayout() ?? "none";
            if (error.Length == 0)
                try { fault = Fault(controllers[^1], profile) ?? ""; }
                catch (Exception ex) { fault = $"{ex.GetType().Name}: {ex.Message}".Replace('\r', ' ').Replace('\n', ' '); }
            // Written beside its name and renamed, so a reader finds it whole.
            string file = AnswerFile(results, name, n);
            File.WriteAllLines(file + ".part", new[] { $"{took.ElapsedMilliseconds}", error, fault, $"{moves}", speaks });
            File.Move(file + ".part", file);
        }
        done.WaitOne(900_000);
        foreach (var c in controllers) c.Dispose();
        return 0;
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

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    static extern uint CM_Get_Device_Interface_List_SizeW(out uint len, ref Guid g, string? deviceId, uint flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    static extern uint CM_Get_Device_Interface_ListW(ref Guid g, string? deviceId, char[] buffer, uint len, uint flags);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool ReadFile(SafeFileHandle file, byte[] buffer, int length, out int read, IntPtr overlapped);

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
