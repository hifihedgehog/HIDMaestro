// HIDMaestro beside vJoy and ViGEmBus, in Windows Sandbox: neither may
// restart, change or remove the other's devices, driver, configuration or
// registry keys, and both keep carrying input.
//
//   beside   vJoy 2.2.2.0 with two configured devices and ViGEmBus 1.22.0
//            with two pads first, then HIDMaestro: the driver install, a
//            create of each kind, Dispose, a second program, a killed one,
//            both cleanup scopes and the full removal.
//   reverse  HIDMaestro's controllers first, then vJoy installed,
//            configured, switched off and on, and removed.
//   heal     Xbox pads of HIDMaestro's first, then vJoy's setup, during which
//            Windows installs input.inf on every HID game controller plugged
//            in. What the pads carry then, and after the next create.
//   forced   The same with that install made by this check: pads on both
//            backends, and pads whose program was killed. No setup needed.
//   vigem    ViGEmBus alone, in both orders, and HIDMaestro's full removal
//            beside its pads.
//
//   VJoyCoexistCheck.exe --host <part> <files> <results>    on the machine
//   VJoyCoexistCheck.exe --in <part> <results>              in the sandbox
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using HIDMaestro;
using Microsoft.Win32;
using Nefarius.ViGEm.Client;
using Nefarius.ViGEm.Client.Targets;
using Nefarius.ViGEm.Client.Targets.DualShock4;
using Nefarius.ViGEm.Client.Targets.Xbox360;

internal static partial class Program
{
    static string s_results = "";
    static StreamWriter s_log = null!;
    static readonly Stopwatch s_clock = Stopwatch.StartNew();
    static int s_bad;

    static void Log(string s)
    {
        lock (s_log) { s_log.WriteLine($"[{s_clock.Elapsed.TotalSeconds,7:F2} {DateTime.UtcNow:HH:mm:ss.fff}] {s}"); s_log.Flush(); }
    }

    static void Check(bool ok, string s) { if (!ok) s_bad++; Log((ok ? "PASS " : "FAIL ") + s); }

    static int Main(string[] a)
    {
        if (a.Length == 4 && a[0] == "--host") return Host.Run(a[1], a[2], a[3]);
        if (a.Length >= 3 && a[0] == "--in")
        {
            s_results = a[2];
            s_log = new StreamWriter(Path.Combine(a[2], a[1] + ".log"));
            Environment.SetEnvironmentVariable("HIDMAESTRO_DIAG", "1");
            try
            {
                Log($"Windows {Environment.OSVersion.Version}, HIDMaestro {FileVersionInfo.GetVersionInfo(typeof(HMContext).Assembly.Location).ProductVersion}");
                switch (a[1])
                {
                    case "beside": Beside(); break;
                    case "reverse": Reverse(); break;
                    case "heal": Heal(); break;
                    case "forced": Forced(); break;
                    case "vigem": ViGEm(); break;
                    default: throw new ArgumentException(a[1]);
                }
            }
            catch (Exception e) { s_bad++; Log("STOPPED " + e); }
            finally
            {
                foreach (string f in new[] { @"C:\Windows\SystemTemp\HIDMaestro\teardown_diag.log", @"C:\Windows\INF\setupapi.dev.log", @"C:\Program Files\vJoy\vJoyInstall.log" })
                    try { if (File.Exists(f)) File.Copy(f, Path.Combine(a[2], a[1] + "-" + Path.GetFileName(f)), true); } catch { }
            }
            Log($"DONE, {s_bad} failed");
            return s_bad == 0 ? 0 : 1;
        }
        if (a.Length == 3 && a[0] == "--second") return Second(a[1], a[2]);
        Console.WriteLine("--host <beside|reverse|heal|forced|vigem> <files> <results>");
        return 2;
    }

    static (int Exit, string Output) Do(string what, string exe, int ms, string? dir, params string[] args)
    {
        var psi = new ProcessStartInfo(exe) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        if (dir != null) psi.WorkingDirectory = dir;
        foreach (string x in args) psi.ArgumentList.Add(x);
        long t = s_clock.ElapsedMilliseconds;
        using var p = Process.Start(psi)!;
        var o = p.StandardOutput.ReadToEndAsync(); var e = p.StandardError.ReadToEndAsync();
        bool ended = p.WaitForExit(ms);
        if (!ended) try { p.Kill(true); } catch { }
        string text = ended ? (o.Result + e.Result).Trim() : "timed out";
        Log($"{what}: exit {(ended ? p.ExitCode : -1)} in {s_clock.ElapsedMilliseconds - t} ms");
        return (ended ? p.ExitCode : -1, text);
    }

    // ── vJoy and ViGEmBus ──────────────────────────────────────────────

    const string VJoyDir = @"C:\Program Files\vJoy";
    static string VConf => Directory.GetFiles(VJoyDir, "vJoyConfig.exe", SearchOption.AllDirectories).OrderByDescending(p => p.Contains("x64")).First();
    static string? s_vjoyRoot, s_vigemRoot;

    /// <summary>The C++ runtime vJoyConfig loads, which a clean Windows does
    /// not have.</summary>
    static void Runtime()
    {
        foreach (string f in Directory.GetFiles(@"C:\files\vc"))
            try { string to = Path.Combine(@"C:\Windows\System32", Path.GetFileName(f)); if (!File.Exists(to)) File.Copy(f, to); } catch (Exception e) { Log($"runtime {f}: {e.Message}"); }
    }

    static void InstallVJoy()
    {
        Runtime();
        // With one of our pads open in a program, Windows can ask for a restart
        // here, and nobody answers in this session. So it gets 20 s.
        Do("vJoySetup", @"C:\files\vJoySetup.exe", 20_000, null, "/VERYSILENT", "/SUPPRESSMSGBOXES", "/NORESTART", $"/LOG={s_results}\\vjoy-setup.log");
        Win.CMP_WaitNoPendingInstallEvents(20_000);
        s_vjoyRoot = Win.Ids("ROOT").FirstOrDefault(i => Win.Service(i).Equals("vjoy", StringComparison.OrdinalIgnoreCase));
        Log($"vJoy's device: {s_vjoyRoot ?? "none"} {(s_vjoyRoot == null ? "" : Win.HardwareIds(s_vjoyRoot))}");
    }

    static void ConfigureVJoy(params string[] args)
    {
        var r = Do("vJoyConfig " + string.Join(' ', args), VConf, 10_000, Path.GetDirectoryName(VConf), args);
        if (r.Output.Length > 0) Log("  " + r.Output.ReplaceLineEndings(" / "));
        Win.CMP_WaitNoPendingInstallEvents(20_000);
    }

    static void InstallViGEm()
    {
        Runtime();
        // The driver files the setup carries, installed with the tool it
        // carries for that, in the setup's own steps.
        const string nefcon = @"C:\files\vigem\nefconw.exe";
        Do("ViGEmBus device", nefcon, 60_000, @"C:\files\vigem", "--create-device-node", "--hardware-id", @"Nefarius\ViGEmBus\Gen1", "--class-name", "System", "--class-guid", "4D36E97D-E325-11CE-BFC1-08002BE10318");
        Do("ViGEmBus driver", nefcon, 60_000, @"C:\files\vigem", "--install-driver", "--inf-path", @"C:\files\vigem\ViGEmBus.inf");
        Win.CMP_WaitNoPendingInstallEvents(20_000);
        s_vigemRoot = Win.Ids("ROOT").FirstOrDefault(i => Win.Service(i).Equals("ViGEmBus", StringComparison.OrdinalIgnoreCase));
        Log($"ViGEmBus's device: {s_vigemRoot ?? "none"}");
    }

    static void RemoveViGEm()
    {
        Do("ViGEmBus device removal", @"C:\files\vigem\nefconw.exe", 60_000, @"C:\files\vigem", "--remove-device-node", "--hardware-id", @"Nefarius\ViGEmBus\Gen1", "--class-guid", "4D36E97D-E325-11CE-BFC1-08002BE10318");
        Do("ViGEmBus driver removal", @"C:\files\vigem\nefconw.exe", 60_000, @"C:\files\vigem", "--uninstall-driver", "--inf-path", @"C:\files\vigem\ViGEmBus.inf");
    }

    static ViGEmClient? s_vigem; static IXbox360Controller? s_x360; static IDualShock4Controller? s_ds4;

    static void PlugViGEm()
    {
        for (int i = 0; i < 20 && s_vigem == null; i++) try { s_vigem = new ViGEmClient(); } catch (Exception e) { if (i == 19) Log("ViGEm client: " + e.Message); Thread.Sleep(250); }
        if (s_vigem == null) return;
        s_x360 = s_vigem.CreateXbox360Controller(); s_x360.Connect();
        s_ds4 = s_vigem.CreateDualShock4Controller(); s_ds4.Connect();
        Thread.Sleep(1500);
        Win.CMP_WaitNoPendingInstallEvents(20_000);
        int slot = -1; try { slot = s_x360.UserIndex; } catch (Exception e) { Log("UserIndex: " + e.GetType().Name); }
        Log($"ViGEm pads plugged in, the Xbox 360 pad's user index {slot}");
    }

    static class VJ
    {
        static IntPtr s_lib;
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int U1(uint id);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int Ax(int value, uint id, uint axis);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int Bt(int value, uint id, byte button);
        static T F<T>(string n) where T : Delegate => Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(s_lib, n));
        static void Load()
        {
            if (s_lib == IntPtr.Zero)
                s_lib = NativeLibrary.Load(Directory.GetFiles(VJoyDir, "vJoyInterface.dll", SearchOption.AllDirectories).OrderByDescending(p => p.Contains("x64")).First());
        }
        internal static int Status(uint id) { Load(); return F<U1>("GetVJDStatus")(id); }
        internal static bool Acquire(uint id) { Load(); return F<U1>("AcquireVJD")(id) != 0; }
        internal static void Release(uint id) => F<U1>("RelinquishVJD")(id);
        internal static bool Axis(uint id, uint usage, int value) => F<Ax>("SetAxis")(value, id, usage) != 0;
        internal static bool Button(uint id, byte button, bool down) => F<Bt>("SetBtn")(down ? 1 : 0, id, button) != 0;
    }

    static int s_feed = 100;

    /// <summary>A value fed to each vJoy device comes back from its HID
    /// device. Nothing of vJoy's is held open between two calls, so a
    /// restart is never vetoed by this check.</summary>
    static void VJoyCarries(string when, params uint[] ids)
    {
        if (s_vjoyRoot == null) return;
        var paths = Win.Children(s_vjoyRoot).SelectMany(c => Win.HidPaths(c)).ToList();
        foreach (uint id in ids)
        {
            int v = s_feed += 137, status = VJ.Status(id);
            if (!VJ.Acquire(id)) { Check(false, $"{when}: vJoy device {id} could not be acquired, status {status}"); continue; }
            bool hit = false; string saw = "no HID device of it";
            foreach (string p in paths)
            {
                using var d = new Win.HidDevice(p, true);
                if (!d.Ok || d.Caps[2] == 0) { saw = "open failed " + d.OpenError; continue; }
                var probe = new byte[d.InputLength];
                probe[0] = (byte)id;
                if (d.Value(probe, 1, 0x30) == null) continue;
                var r = d.Read(1500, () => VJ.Axis(id, 0x30, v), b => b[0] == id && d.Value(b, 1, 0x30) == (uint)v);
                saw = $"{r.Reports} reports, {r.Distinct} distinct, error {r.Error}";
                if (r.Hit) { hit = true; break; }
            }
            VJ.Release(id);
            Check(hit, $"{when}: X={v} fed to vJoy device {id} read from its HID device ({saw})");
        }
    }

    static int SlotOf(short lx)
    {
        for (uint i = 0; i < 4; i++) if (Win.XInputGetState(i, out var s) == 0 && s.Lx == lx) return (int)i;
        return -1;
    }

    static int s_slot = -2;
    static void ViGEmCarries(string when)
    {
        if (s_x360 == null || s_ds4 == null) return;
        short v = (short)(s_feed += 211);
        s_x360.SetAxisValue(Xbox360Axis.LeftThumbX, v);
        int slot = -1;
        for (int i = 0; i < 60 && (slot = SlotOf(v)) < 0; i++) Thread.Sleep(10);
        if (s_slot == -2) s_slot = slot;
        Check(slot >= 0 && slot == s_slot, $"{when}: ViGEm's Xbox 360 pad carries LX={v} in XInput slot {slot} (first seen in {s_slot})");
        bool hit = false; string saw = "no HID device";
        byte b8 = (byte)(s_feed % 200 + 20);
        foreach (string p in Win.Tree(s_vigemRoot!).SelectMany(c => c.StartsWith("HID\\", StringComparison.OrdinalIgnoreCase) ? Win.HidPaths(c) : new List<string>()))
        {
            using var d = new Win.HidDevice(p, true);
            if (d.Vid != 0x054C) continue;
            var r = d.Read(1500, () => s_ds4.SetAxisValue(DualShock4Axis.LeftThumbX, b8), b => b[1] == b8);
            hit = r.Hit; saw = $"{r.Reports} reports, error {r.Error}";
        }
        Check(hit, $"{when}: ViGEm's DualShock 4 carries LX={b8} ({saw})");
    }

    // ── Snapshots ──────────────────────────────────────────────────────

    static readonly List<string> s_foreign = new();
    static readonly string[] SharedKeys =
    {
        @"SYSTEM\CurrentControlSet\Control\MediaProperties\PrivateProperties\Joystick\OEM",
        @"SYSTEM\CurrentControlSet\Control\MediaProperties\PrivateProperties\DirectInput",
    };

    static SortedDictionary<string, string> Snapshot()
    {
        var m = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string? root in new[] { s_vjoyRoot, s_vigemRoot })
            if (root != null)
                foreach (string id in Win.Tree(root)) if (!s_foreign.Contains(id, StringComparer.OrdinalIgnoreCase)) s_foreign.Add(id);
        foreach (string id in s_foreign)
        {
            Win.AddDevice(m, id);
            Win.AddRegistry(m, Registry.LocalMachine, @"SYSTEM\CurrentControlSet\Enum\" + id, "Enum\\" + id);
            foreach (string p in Win.HidPaths(id)) { using var d = new Win.HidDevice(p, false); m["hid " + p] = d.ToString(); }
        }
        foreach (string s in new[] { "vjoy", "ViGEmBus", "hidkmdf" }) Win.AddRegistry(m, Registry.LocalMachine, @"SYSTEM\CurrentControlSet\Services\" + s, "Services\\" + s);
        foreach (string s in SharedKeys) Win.AddRegistry(m, Registry.LocalMachine, s, "HKLM " + s.Split('\\')[^1]);
        foreach (string u in Registry.Users.GetSubKeyNames().Where(u => !u.EndsWith("_Classes")))
            Win.AddRegistry(m, Registry.Users, u + @"\System\CurrentControlSet\Control\MediaProperties", "HKU " + u);
        foreach (string f in new[] { @"C:\Windows\System32\drivers\vjoy.sys", @"C:\Windows\System32\drivers\ViGEmBus.sys", @"C:\Windows\System32\drivers\hidkmdf.sys" })
            m["file " + f] = File.Exists(f) ? new FileInfo(f).Length.ToString() : "none";
        foreach (string d in Directory.GetDirectories(@"C:\Windows\System32\DriverStore\FileRepository", "v*jo*.inf_*").Concat(Directory.GetDirectories(@"C:\Windows\System32\DriverStore\FileRepository", "vigem*.inf_*")))
            m["driver store " + Path.GetFileName(d)] = "present";
        foreach (string f in Directory.GetFiles(@"C:\Windows\INF", "oem*.inf"))
        {
            string t = File.ReadAllText(f);
            if (t.Contains("vjoy.sys", StringComparison.OrdinalIgnoreCase)) m["oem inf " + Path.GetFileName(f)] = "vJoy";
            else if (t.Contains("ViGEmBus.sys", StringComparison.OrdinalIgnoreCase)) m["oem inf " + Path.GetFileName(f)] = "ViGEmBus";
        }
        return m;
    }

    static SortedDictionary<string, string> s_base = new();

    static void Write(string name, SortedDictionary<string, string> m) =>
        File.WriteAllLines(Path.Combine(s_results, name + ".snap.txt"), m.Select(p => p.Key + " = " + p.Value));

    /// <summary>The differences from the state before HIDMaestro came.</summary>
    static void Compare(string when, bool ourBead = false)
    {
        var now = Snapshot();
        Write(when.Replace(' ', '-').Replace(':', '-'), now);
        var diff = new List<string>();
        foreach (var p in s_base) if (!now.TryGetValue(p.Key, out string? v)) diff.Add($"gone     {p.Key} = {p.Value}"); else if (v != p.Value) diff.Add($"changed  {p.Key}: {p.Value} -> {v}");
        foreach (var p in now) if (!s_base.ContainsKey(p.Key)) diff.Add($"new      {p.Key} = {p.Value}");
        // Keys HIDMaestro's own devices' identities add are listed apart: a
        // difference counts against the check where it is vJoy's or ViGEm's.
        bool Theirs(string d) => !(d.Contains("HKLM OEM") || d.Contains("HKLM DirectInput") || d.Contains("reg HKU ")) || d.Contains("VID_1234&PID_BEAD", StringComparison.OrdinalIgnoreCase);
        // While a controller of HIDMaestro's carries vJoy's own IDs, joy.cpl's
        // one name for those IDs is that controller's.
        bool Name(string d) => ourBead && d.Contains(@"OEM\VID_1234&PID_BEAD", StringComparison.OrdinalIgnoreCase) && (d.Contains("@OEMName") || d.StartsWith("new") && d.EndsWith("= key"));
        foreach (string d in diff.Where(Name)) Log("    (name while ours has 1234:BEAD) " + d);
        diff.RemoveAll(Name);
        var theirs = diff.Where(Theirs).ToList();
        Check(theirs.Count == 0, $"{when}: vJoy's and ViGEm's devices, services, drivers, HID devices and names unchanged ({s_base.Count} values, {theirs.Count} differ)");
        foreach (string d in theirs.Take(60)) Log("    " + d);
        foreach (string d in diff.Where(d => !Theirs(d)).Take(12)) Log("    (shared) " + d);
    }

    // ── HIDMaestro ─────────────────────────────────────────────────────

    static HMProfile Own(string id, ushort vid, ushort pid, string name) => new HMProfileBuilder()
        .Id(id).Name(name).Vendor("Custom").Vid(vid).Pid(pid).ProductString(name).ManufacturerString("Homebrew")
        .Type("flightstick").Connection("usb")
        .FromDescriptorBuilder(new HidDescriptorBuilder().Joystick().AddStick("Left", 16).AddStick("Right", 16).AddTrigger("Left", 16).AddTrigger("Right", 16).AddButtons(32).AddHat())
        .Build();

    static readonly List<(string Name, HMController C, List<string> Paths)> s_ours = new();


    static void Create(HMContext ctx, string id, HMBackend backend = HMBackend.Auto, HMProfile? profile = null)
    {
        string name = (backend == HMBackend.Usbip ? "usbip " : "") + id;
        var before = new HashSet<string>(Win.HidPaths(), StringComparer.OrdinalIgnoreCase);
        long t = s_clock.ElapsedMilliseconds;
        try
        {
            var p0 = profile ?? ctx.GetProfile(id) ?? throw new InvalidOperationException("no profile " + id);
            var c = ctx.CreateController(p0, null, backend);
            long took = s_clock.ElapsedMilliseconds - t;
            var paths = new List<string>();
            for (int i = 0; i < 60 && paths.Count == 0; i++) { paths = Win.HidPaths().Where(p => !before.Contains(p)).ToList(); if (paths.Count == 0) Thread.Sleep(50); }
            s_ours.Add((name, c, paths));
            Log($"created {name} in {took} ms, {paths.Count} HID device(s): {string.Join(", ", paths.Select(Win.InstanceOf))}");
        }
        catch (Exception e) { s_bad++; Log($"FAIL create {name}: {e.GetType().Name}: {e.Message}"); }
    }

    static int s_tick;
    static void OursCarry(string when)
    {
        foreach (var (name, c, paths) in s_ours)
        {
            int best = 0, reports = 0, error = 0; string? on = null;
            foreach (string p in paths)
            {
                using var d = new Win.HidDevice(p, true);
                if (!d.Ok) { error = d.OpenError; continue; }
                if (d.InputLength == 0) continue;
                var values = new HashSet<string>();
                var r = d.Read(700, () =>
                {
                    float v = (s_tick++ % 40) / 40f;
                    var st = new HMGamepadState { Axes = HMGamepadStateHelpers.StandardAxes(c.Profile, leftStickX: v, leftStickY: 1 - v), Buttons = (HMButton)(s_tick & 1) };
                    c.SubmitState(in st);
                }, b => { lock (values) { values.Add(Convert.ToHexString(b)); return values.Count > 12; } });
                if (r.Distinct > best) { best = r.Distinct; reports = r.Reports; on = p; }
                if (r.Error != 0) error = r.Error;
                if (r.Hit) break;
            }
            Check(best > 5, $"{when}: {name} carries input ({reports} reports, {best} distinct{(error != 0 ? ", error " + error : "")})");
        }
    }

    static Process StartSecond(string mode, string flag)
    {
        var psi = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true };
        foreach (string x in new[] { "--second", mode, s_results }) psi.ArgumentList.Add(x);
        var p = Process.Start(psi)!;
        string ready = Path.Combine(s_results, flag);
        for (int i = 0; i < 400 && !File.Exists(ready) && !p.HasExited; i++) Thread.Sleep(50);
        Log($"second program ({mode}) {(File.Exists(ready) ? "has its controllers" : "did not report")}");
        return p;
    }

    /// <summary>Another program: two creates, then it disposes them once
    /// told to, or waits to be killed.</summary>
    static int Second(string mode, string results)
    {
        s_results = results;
        s_log = new StreamWriter(Path.Combine(results, "second-" + mode + ".log"));
        try
        {
            using var ctx = new HMContext();
            ctx.LoadDefaultProfiles();
            ctx.InstallDriver();
            if (mode == "heal")
            {
                foreach (string id in HealIds) Create(ctx, id);
                int bad = ReadAll("4 the second program's create");
                DisposeAll("4");
                File.WriteAllText(Path.Combine(results, "second-" + mode + ".ready"), "");
                Log("DONE");
                return bad;
            }
            if (mode == "forced")
            {
                foreach (var (id, backend) in ForcedPads) Create(ctx, id, backend);
            }
            else
            {
                Create(ctx, "xbox-360-wired");
                Create(ctx, "own-second", profile: Own("own-second", 0x0483, 0x0102, "Second program's stick"));
            }
            OursCarry("second program");
            File.WriteAllText(Path.Combine(results, "second-" + mode + ".ready"), "");
            string go = Path.Combine(results, "second-" + mode + ".go");
            for (int i = 0; i < 1200 && !File.Exists(go); i++) Thread.Sleep(50);
        }
        catch (Exception e) { Log("STOPPED " + e); return 1; }
        Log("DONE");
        return 0;
    }

    // ── beside ─────────────────────────────────────────────────────────

    static void AfterStep(string when, bool ourBead = false)
    {
        Compare(when, ourBead);
        VJoyCarries(when, 1, 2);
        ViGEmCarries(when);
    }

    static void Setup()
    {
        InstallVJoy();
        ConfigureVJoy("1", "-f", "-a", "x", "y", "z", "rx", "ry", "rz", "sl0", "sl1", "-b", "32", "-p", "1", "-e", "All");
        ConfigureVJoy("2", "-f", "-a", "x", "y", "-b", "8");
        InstallViGEm();
        PlugViGEm();
        // A first read brings what Windows writes once per device, so the
        // state compared against is the settled one.
        VJoyCarries("before HIDMaestro", 1, 2);
        ViGEmCarries("before HIDMaestro");
        ConfigureVJoy("-t");
        Thread.Sleep(500);
        s_base = Snapshot();
        Write("base", s_base);
        Log($"base: {s_base.Count} values, {s_foreign.Count} devices: {string.Join(", ", s_foreign)}");
        foreach (var p in s_base.Where(p => p.Key.StartsWith("hid ") || p.Key.Contains(@"Services\vjoy\Parameters") || p.Key.EndsWith(": service") || p.Key.EndsWith(": status") || p.Key.EndsWith("last arrival"))) Log("  " + p.Key + " = " + p.Value);
        Compare("base again");
    }

    static void Beside()
    {
        Setup();
        AfterStep("before");

        var ctx = new HMContext();
        ctx.LoadDefaultProfiles();
        long t = s_clock.ElapsedMilliseconds;
        ctx.InstallDriver();
        Log($"InstallDriver in {s_clock.ElapsedMilliseconds - t} ms");
        AfterStep("1 InstallDriver");

        foreach (string id in new[] { "xbox-360-wired", "dualshock-4-v2", "xbox-series-xs", "logitech-g29" }) { Create(ctx, id); AfterStep("2 " + id); }
        Create(ctx, "own-stick", profile: Own("own-stick", 0x0483, 0x0101, "Own stick"));
        AfterStep("3 own profile");
        Create(ctx, "own-bead", profile: Own("own-bead", 0x1234, 0xBEAD, "Own BEAD stick"));
        AfterStep("4 own 1234-BEAD", true);
        OursCarry("all six on UMDF2");

        Create(ctx, "dualsense-composite");
        AfterStep("5 usbip dualsense-composite", true);
        Create(ctx, "logitech-g29", HMBackend.Usbip);
        AfterStep("6 usbip g29", true);
        Create(ctx, "own-bead", HMBackend.Usbip, Own("own-bead-usb", 0x1234, 0xBEAD, "Own BEAD USB stick"));
        AfterStep("7 usbip 1234-BEAD", true);
        OursCarry("all nine");

        foreach (var o in s_ours.AsEnumerable().Reverse().ToList()) o.C.Dispose();
        s_ours.Clear();
        AfterStep("8 every controller disposed");
        ctx.Dispose();
        AfterStep("9 context disposed");

        var second = StartSecond("dispose", "second-dispose.ready");
        AfterStep("10 second program's creates");
        File.WriteAllText(Path.Combine(s_results, "second-dispose.go"), "");
        second.WaitForExit(30_000);
        AfterStep("11 second program ended");

        var killed = StartSecond("kill", "second-kill.ready");
        killed.Kill(); killed.WaitForExit(10_000);
        AfterStep("12 a killed program's controllers left");
        HMContext.RemoveAllVirtualControllers(HMCleanupScope.Orphaned, true);
        AfterStep("13 orphaned cleanup");
        HMContext.RemoveAllVirtualControllers(HMCleanupScope.Everything, true);
        AfterStep("14 everything cleanup");
        HMContext.RemoveAllVirtualControllers(HMCleanupScope.Everything, false);
        AfterStep("15 everything cleanup with the install");
        var report = HMUninstall.Run(new HMUninstallOptions { IncludeUsbip = true });
        Log($"full removal: {report.Status}, {report.Entries.Count} entries");
        foreach (var e in report.Entries) Log("    " + e);
        AfterStep("16 full removal");
        s_vigem?.Dispose();
    }

    // ── heal ───────────────────────────────────────────────────────────

    static readonly string[] HealIds = { "xbox-series-xs", "xbox-series-xs-bt", "xbox-360-wired" };

    /// <summary>What Windows has on each HID child of ours and on the device
    /// above it, and the whole record of both in a file.</summary>
    static void Drivers(string when)
    {
        var m = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, _, paths) in s_ours)
            foreach (string id in paths.Select(Win.InstanceOf).OfType<string>().Distinct())
            {
                Line(name, id);
                if (Win.Parent(id) is { } up) Line("  above it", up);
            }
        Write("heal-" + when.Replace(' ', '-'), m);

        void Line(string name, string id)
        {
            Win.AddDevice(m, id);
            Win.AddRegistry(m, Registry.LocalMachine, @"SYSTEM\CurrentControlSet\Enum\" + id, "Enum\\" + id);
            string V(string k) => m.TryGetValue("dev " + id + " : " + k, out string? v) ? v : "";
            Log($"{when}: {name} {id}: inf {V("inf")}, upper filters \"{V("upper filters")}\", status {V("status")}, problem {V("problem")}, installed {V("installed")}, arrived {V("last arrival")}");
        }
    }

    static readonly Dictionary<HMController, int> s_ourSlots = new();

    static int SlotNear(int lx)
    {
        for (uint i = 0; i < 4; i++) if (Win.XInputGetState(i, out var s) == 0 && Math.Abs(s.Lx - lx) < 300) return (int)i;
        return -1;
    }

    /// <summary>Three positions of each pad's left stick, all in one XInput
    /// slot. The pads' values differ, so no slot is taken for another's.</summary>
    static int XInputCarries(string when)
    {
        void Submit(HMController c, float x)
        {
            var st = new HMGamepadState { Axes = HMGamepadStateHelpers.StandardAxes(c.Profile, leftStickX: x, leftStickY: 0.5f) };
            c.SubmitState(in st);
        }
        foreach (var o in s_ours) Submit(o.C, 0.5f);
        int dead = 0;
        for (int n = 0; n < s_ours.Count; n++)
        {
            var (name, c, _) = s_ours[n];
            if (!name.Contains("xbox")) continue;
            var slots = new List<int>();
            foreach (float at in new[] { 0.10f, 0.60f, 0.80f })
            {
                float v = at + n * 0.03f;
                int slot = -1;
                for (int i = 0; i < 60 && slot < 0; i++) { Submit(c, v); Thread.Sleep(8); slot = SlotNear((int)((v * 2 - 1) * 32767)); }
                slots.Add(slot);
            }
            if (slots[0] >= 0) s_ourSlots.TryAdd(c, slots[0]);
            bool ok = slots[0] >= 0 && slots.All(x => x == s_ourSlots[c]);
            if (!ok) dead++;
            Check(ok, $"{when}: {name} read through XInput, slot {string.Join('/', slots)}");
            Submit(c, 0.5f);
        }
        return dead;
    }

    static int ReadAll(string when)
    {
        Drivers(when);
        int bad = s_bad;
        OursCarry(when);
        XInputCarries(when);
        return s_bad - bad;
    }

    static void DisposeAll(string when)
    {
        var ids = s_ours.SelectMany(o => o.Paths).Select(Win.InstanceOf).OfType<string>().Distinct().ToList();
        long t = s_clock.ElapsedMilliseconds;
        foreach (var o in s_ours.AsEnumerable().Reverse().ToList()) o.C.Dispose();
        s_ours.Clear();
        Log($"{when}: disposed in {s_clock.ElapsedMilliseconds - t} ms, left of the HID children: " + string.Join(", ", ids.Select(id =>
        {
            var m = new Dictionary<string, string>();
            Win.AddDevice(m, id);
            string k = "dev " + id + " : ";
            return $"{id}: present {m[k + "present"]}" + (m.TryGetValue(k + "inf", out string? inf) ? $", inf {inf}, upper filters \"{m[k + "upper filters"]}\"" : "");
        })));
    }

    static void Keep(string name, params string[] files)
    {
        foreach (string f in files) try { if (File.Exists(f)) File.Copy(f, Path.Combine(s_results, name + "-" + Path.GetFileName(f)), true); } catch (Exception e) { Log($"{f}: {e.Message}"); }
    }

    static void Heal()
    {
        using var ctx = new HMContext();
        ctx.LoadDefaultProfiles();
        ctx.InstallDriver();
        foreach (string id in HealIds) Create(ctx, id);
        ReadAll("1 before vJoy");
        InstallVJoy();
        Keep("after-setup", @"C:\Windows\INF\setupapi.dev.log", @"C:\Program Files\vJoy\vJoyInstall.log", @"C:\files\vJoyInstall.log", @"C:\Windows\Temp\vJoyInstall.log");
        ReadAll("3 after vJoy's setup");
        DisposeAll("3");
        foreach (string id in HealIds) Create(ctx, id);
        int bad = ReadAll("4 the same program's next create");
        DisposeAll("4");
        var second = StartSecond("heal", "second-heal.ready");
        second.WaitForExit(30_000);
        bad += second.HasExited ? second.ExitCode : 1;
        Log($"second program: exit {(second.HasExited ? second.ExitCode : -1)}, see second-heal.log");
        if (bad == 0) { Log("the next create brings every pad back"); return; }
        HMContext.RemoveAllVirtualControllers(HMCleanupScope.Everything, true);
        foreach (string id in HealIds) Create(ctx, id);
        bad = ReadAll("5 after RemoveAllVirtualControllers(Everything)");
        DisposeAll("5");
        if (bad == 0) return;
        HMContext.RemoveAllVirtualControllers(HMCleanupScope.Everything, false);
        ctx.InstallDriver();
        foreach (string id in HealIds) Create(ctx, id);
        ReadAll("6 after Everything with the install");
        DisposeAll("6");
    }

    // ── forced ─────────────────────────────────────────────────────────

    static readonly (string Id, HMBackend Backend)[] ForcedPads =
    {
        ("xbox-series-xs", HMBackend.Auto), ("xbox-series-xs", HMBackend.Usbip), ("xbox-series-xs-bt", HMBackend.Usbip), ("xbox-360-wired", HMBackend.Usbip),
    };

    /// <summary>input.inf forced on every HID game controller plugged in, as
    /// a setup may have Windows do. xinputhid leaves a pad's HID child with
    /// it, and the next create has to bring it back.</summary>
    static void ForceInputInf()
    {
        long t = s_clock.ElapsedMilliseconds;
        bool ok = Win.UpdateDriverForPlugAndPlayDevicesW(IntPtr.Zero, "hid_device_system_game", @"C:\Windows\INF\input.inf", 1 | 4, out bool restart);
        int error = ok ? 0 : Marshal.GetLastWin32Error();
        Log($"input.inf forced on every HID game controller: {(ok ? "done" : "error " + error)} in {s_clock.ElapsedMilliseconds - t} ms, restart of Windows asked for: {restart}");
        Win.CMP_WaitNoPendingInstallEvents(10_000);
    }

    static void Forced()
    {
        using var ctx = new HMContext();
        ctx.LoadDefaultProfiles();
        ctx.InstallDriver();
        void Pads() { foreach (var (id, backend) in ForcedPads) Create(ctx, id, backend); }
        Pads();
        ReadAll("1 created");
        ForceInputInf();
        int before = s_bad;
        ReadAll("2 after the forced update");
        s_bad = before;
        DisposeAll("2");
        Pads();
        ReadAll("3 the next create");
        DisposeAll("3");
        var killed = StartSecond("forced", "second-forced.ready");
        ForceInputInf();
        killed.Kill(); killed.WaitForExit(10_000);
        Pads();
        ReadAll("4 the create after a killed program");
        DisposeAll("4");
    }

    // ── vigem ──────────────────────────────────────────────────────────

    static void UnplugViGEm()
    {
        s_vigem?.Dispose();
        (s_vigem, s_x360, s_ds4, s_slot) = (null, null, null, -2);
        Thread.Sleep(500);
        Win.CMP_WaitNoPendingInstallEvents(10_000);
    }

    static void ViGEmBase(string when)
    {
        InstallViGEm();
        PlugViGEm();
        Check(s_x360 != null, when + ": ViGEm's pads are plugged in");
        ViGEmCarries(when);
        Thread.Sleep(300);
        s_foreign.Clear();
        s_base = Snapshot();
        Log($"{when}: {s_base.Count} values, {s_foreign.Count} devices: {string.Join(", ", s_foreign)}");
    }

    static void ViGEm()
    {
        void After(string when) { Compare(when); ViGEmCarries(when); }
        ViGEmBase("ViGEm first");
        After("0 nothing done");
        var ctx = new HMContext();
        ctx.LoadDefaultProfiles();
        ctx.InstallDriver();
        After("1 InstallDriver");
        foreach (string id in new[] { "xbox-360-wired", "dualshock-4-v2", "xbox-series-xs" }) { Create(ctx, id); After("2 " + id); }
        Create(ctx, "own-stick", profile: Own("own-stick", 0x0483, 0x0101, "Own stick"));
        Create(ctx, "dualsense-composite");
        Create(ctx, "logitech-g29", HMBackend.Usbip);
        After("3 own profile and two on USB-IP");
        OursCarry("3 beside ViGEm's pads");
        XInputCarries("3 beside ViGEm's pads");
        After("4 after reading all six");
        DisposeAll("5");
        After("5 disposed");
        var killed = StartSecond("kill", "second-kill.ready");
        killed.Kill(); killed.WaitForExit(10_000);
        HMContext.RemoveAllVirtualControllers(HMCleanupScope.Orphaned, true);
        After("6 orphaned cleanup after a killed program");
        HMContext.RemoveAllVirtualControllers(HMCleanupScope.Everything, true);
        After("7 everything cleanup");

        // The other order.
        UnplugViGEm();
        RemoveViGEm();
        var before = new HashSet<string>(Win.Ids(null), StringComparer.OrdinalIgnoreCase);
        foreach (string id in new[] { "xbox-360-wired", "dualshock-4-v2", "xbox-series-xs", "dualsense-composite" }) Create(ctx, id);
        OursCarry("8 before ViGEm");
        s_ourDevices.AddRange(Win.Ids(null).Where(i => !before.Contains(i) && Win.Present(i)));
        s_oursBase = OursSnapshot();
        Log($"{s_ourDevices.Count} devices of ours: {string.Join(", ", s_ourDevices)}");
        void Ours(string when) { AfterReverse(when); XInputCarries(when); }
        Ours("8 nothing done");
        InstallViGEm();
        Ours("9 ViGEmBus installed");
        PlugViGEm();
        Ours("10 ViGEm's pads in");
        ViGEmCarries("10 beside ours");
        UnplugViGEm();
        Ours("11 ViGEm's pads out");
        RemoveViGEm();
        Ours("12 ViGEmBus removed");
        DisposeAll("12");
        ctx.Dispose();

        ViGEmBase("ViGEm again");
        var report = HMUninstall.Run(new HMUninstallOptions { IncludeUsbip = true });
        Log($"full removal: {report.Status}, {report.Entries.Count} entries");
        After("13 full removal");
        UnplugViGEm();
    }

    // ── reverse ────────────────────────────────────────────────────────

    static SortedDictionary<string, string> s_oursBase = new();

    static SortedDictionary<string, string> OursSnapshot()
    {
        var m = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string id in s_ourDevices) Win.AddDevice(m, id);
        foreach (var (name, _, paths) in s_ours) foreach (string p in paths) { using var d = new Win.HidDevice(p, false); m["hid " + p] = d.ToString(); }
        Win.AddRegistry(m, Registry.LocalMachine, @"SOFTWARE\HIDMaestro", "HIDMaestro");
        foreach (string s in SharedKeys) Win.AddRegistry(m, Registry.LocalMachine, s, "HKLM " + s.Split('\\')[^1]);
        return m;
    }
    static readonly List<string> s_ourDevices = new();

    static void AfterReverse(string when)
    {
        var now = OursSnapshot();
        Write("ours-" + when.Replace(' ', '-'), now);
        var diff = new List<string>();
        foreach (var p in s_oursBase) if (!now.TryGetValue(p.Key, out string? v)) diff.Add($"gone     {p.Key} = {p.Value}"); else if (v != p.Value) diff.Add($"changed  {p.Key}: {p.Value} -> {v}");
        foreach (var p in now) if (!s_oursBase.ContainsKey(p.Key)) diff.Add($"new      {p.Key} = {p.Value}");
        // Windows installs input.inf on every HID game controller plugged in
        // during these steps, and each restarts once. That is noted, and what
        // a restart keeps is checked.
        bool Restart(string d) => d.Contains(" : installed: ") || d.Contains(" : last arrival: ") || d.Contains(" : last removal: ");
        int restarted = diff.Count(d => d.Contains(" : last arrival: "));
        if (restarted > 0) Log($"{when}: {restarted} of HIDMaestro's devices restarted since the start");
        diff.RemoveAll(Restart);
        Check(diff.All(d => d.StartsWith("new")), $"{when}: HIDMaestro's devices, drivers and keys unchanged ({s_oursBase.Count} values, {diff.Count(d => !d.StartsWith("new"))} differ)");
        foreach (string d in diff.Take(60)) Log("    " + d);
        OursCarry(when);
    }

    static void Reverse()
    {
        using var ctx = new HMContext();
        ctx.LoadDefaultProfiles();
        ctx.InstallDriver();
        var before = new HashSet<string>(Win.Ids(null), StringComparer.OrdinalIgnoreCase);
        // No pad with xinputhid on its HID child: those are heal's and forced's.
        foreach (string id in new[] { "xbox-360-wired", "dualshock-4-v2" }) Create(ctx, id);
        Create(ctx, "own-stick", profile: Own("own-stick", 0x0483, 0x0101, "Own stick"));
        Create(ctx, "dualsense-composite");
        Create(ctx, "logitech-g29", HMBackend.Usbip);
        Win.CMP_WaitNoPendingInstallEvents(30_000);
        Thread.Sleep(1000);
        OursCarry("before vJoy");
        s_ourDevices.AddRange(Win.Ids(null).Where(i => !before.Contains(i) && Win.Present(i)));
        Log($"{s_ourDevices.Count} devices of ours: {string.Join(", ", s_ourDevices)}");
        Thread.Sleep(500);
        s_oursBase = OursSnapshot();
        AfterReverse("0 nothing done");

        InstallVJoy();
        AfterReverse("1 vJoy installed");
        ConfigureVJoy("1", "-f", "-a", "x", "y", "z", "rx", "ry", "rz", "sl0", "sl1", "-b", "32", "-p", "1");
        AfterReverse("2 vJoy device 1 configured");
        ConfigureVJoy("2", "-f", "-a", "x", "y", "-b", "8");
        AfterReverse("3 vJoy device 2 configured");
        VJoyCarries("beside ours", 1, 2);
        ConfigureVJoy("enable", "off");
        AfterReverse("4 vJoy off");
        ConfigureVJoy("enable", "on");
        AfterReverse("5 vJoy on");
        VJoyCarries("after off and on", 1, 2);
        ConfigureVJoy("-d", "2");
        AfterReverse("6 vJoy device 2 deleted");
        ConfigureVJoy("-r");
        AfterReverse("7 vJoy reset");
        string un = Path.Combine(VJoyDir, "unins000.exe");
        if (File.Exists(un)) Do("vJoy removal", un, 20_000, null, "/VERYSILENT", "/SUPPRESSMSGBOXES", "/NORESTART");
        AfterReverse("8 vJoy removed");
    }
}
