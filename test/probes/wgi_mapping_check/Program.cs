// What Windows.Gaming.Input reads from a virtual pad at rest and under each
// stimulus, and how GameInput numbers the pad's axes and buttons
// (foundation-sunshine #1056).
//
// With no arguments it is the battery's check: the XUSB Xbox 360 pad as the
// same-window positive control (on USB/IP, where Windows' own xusb22 drives
// it and WGI gives a process over SSH no reading of it, its listing and an
// XInput read of the feed, with the pads after it as WGI's control), a
// DualSense that must stay a
// RawGameController with no GameInput key, a DualShock 4 v1 that must read
// correctly through the mapping Windows ships for it, a game pad built in
// code, without and with the force feedback block, that holds the table
// while it lives and reads correctly through it, and a joystick built in
// code that gets neither. Exit 0 PASS / 1 FAIL / 2 when another SDK
// consumer is running.
//
// GameInput 4.0 sets HapticFeedback = DS5 in its own key for 054C:0CE6.
// The inbox Windows.Gaming.Input.dll does not know that value and drops
// the pad before it opens the device (microsoftconnect/GameInput #61).
// Measured on the bench on 2026-11-16, with HidHide's cloak off: with the
// value in place WGI listed neither the virtual DualSense nor the real one
// on Bluetooth, and with only that value removed it listed both, the
// virtual one as 'PS5 Controller', a RawGameController and no Gamepad. A
// DualShock 4 v1 was listed in every run. On such a machine the two listing
// checks are skipped and say why. The GameInput key check still runs.
//
// `--explore [--absent] <profile> [<profile>...]` creates each profile in
// turn, leaves it at rest, and prints the RawGameController reading (the
// index space a GameInput registry mapping addresses) beside the Gamepad
// reading. It then moves one control at a time and prints which raw index
// and which Gamepad field moved. `--absent` deletes the profile's GameInput
// key first, so the same pad can be read both ways. `--sweep` judges every
// deployable non-Xbox profile. `--legacy` writes the table HIDMaestro wrote
// through v1.11.0 first, which is how the scope of #1056 was measured. From
// v1.12.0 a create replaces or removes that table
// (DeviceOrchestrator.ApplyGameInputMapping), so on this SDK no pad reads
// through it.
// `--record <out dir> [<profile>...]` records the same readings for
// device_oracle_check (Record.cs).
//
// Requires elevation.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using HIDMaestro;
using Microsoft.Win32;
using Windows.Gaming.Input;

internal static partial class Program
{
    const string OverrideRoot = @"SYSTEM\CurrentControlSet\Control\GameInput\Devices";

    static string F(double v) => v.ToString("0.000", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>The first RawGameController of this VID and PID whose id is
    /// not in <paramref name="skip"/>.</summary>
    static RawGameController? FindRaw(ushort vid, ushort pid, int timeoutMs, ISet<string>? skip = null)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            foreach (var r in WgiPins.Raws())
                if (r.HardwareVendorId == vid && r.HardwareProductId == pid && (skip == null || !skip.Contains(r.NonRoamableId)))
                    return r;
            Thread.Sleep(100);
        }
        return null;
    }

    sealed class Snapshot
    {
        public double[] Axes = Array.Empty<double>();
        public bool[] Buttons = Array.Empty<bool>();
        public GameControllerSwitchPosition[] Switches = Array.Empty<GameControllerSwitchPosition>();
        public GamepadReading? Pad;
        // 0 until WGI has given this process a reading of the pad.
        public ulong Timestamp;
    }

    static Snapshot Read(RawGameController raw, Gamepad? pad)
    {
        var s = new Snapshot
        {
            Axes = new double[raw.AxisCount],
            Buttons = new bool[raw.ButtonCount],
            Switches = new GameControllerSwitchPosition[raw.SwitchCount],
        };
        s.Timestamp = raw.GetCurrentReading(s.Buttons, s.Switches, s.Axes);
        if (pad != null) s.Pad = pad.GetCurrentReading();
        return s;
    }

    static string PadText(GamepadReading? p) => p is { } r
        ? $"LX {F(r.LeftThumbstickX)} LY {F(r.LeftThumbstickY)} RX {F(r.RightThumbstickX)} RY {F(r.RightThumbstickY)} LT {F(r.LeftTrigger)} RT {F(r.RightTrigger)} buttons [{r.Buttons}]"
        : "(not a Gamepad)";

    static string RawText(Snapshot s) =>
        "axes [" + string.Join(" ", s.Axes.Select(F)) + "] buttons [" +
        string.Join(",", s.Buttons.Select((b, i) => b ? i.ToString() : null).Where(x => x != null)) + "] switches [" +
        string.Join(",", s.Switches) + "]";

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    struct XInputState
    {
        public uint Packet;
        public ushort Buttons;
        public byte LT, RT;
        public short LX, LY, RX, RY;
    }

    [System.Runtime.InteropServices.DllImport("xinput1_4.dll", EntryPoint = "XInputGetState")]
    static extern uint XInputGetState(uint index, out XInputState state);

    static bool s_showXInput;
    // How long a new pad is left before WGI's reading of it at rest and
    // whether it is a Gamepad are taken. Measured on the bench over 30
    // creates of the three Gamepads here: Gamepad.FromGameController answered
    // at most 0.9 ms after the RawGameController appeared, and the reading
    // showed rest at most 2.6 ms after. The DualSense and the code-built
    // joystick, 10 creates each, never became a Gamepad within 2 s. 50 ms
    // covers both with room to spare.
    static int s_settleMs = 50;

    /// <summary>Every connected XInput slot, as the same-window control for
    /// what WGI reads: the feed reached the pad when XInput moved.</summary>
    static string XInputText()
    {
        var parts = new List<string>();
        for (uint i = 0; i < 4; i++)
            if (XInputGetState(i, out var s) == 0)
                parts.Add($"slot{i} LX {s.LX} LY {s.LY} RX {s.RX} RY {s.RY} LT {s.LT} RT {s.RT} btn {s.Buttons:X4}");
        return parts.Count == 0 ? "no slot connected" : string.Join(" | ", parts);
    }

    /// <summary>The custom profile PadForge builds: two sticks, two
    /// triggers, a hat and eleven buttons, under a Joystick or a Game Pad
    /// top-level usage, with the force feedback block on request.</summary>
    static HMProfile BuildCustom(bool gamepadUsage, bool forceFeedback = false)
    {
        var d = gamepadUsage ? new HidDescriptorBuilder().Gamepad() : new HidDescriptorBuilder().Joystick();
        d.AddStick("Left", 16); d.AddStick("Right", 16);
        d.AddTrigger("Left", 16); d.AddTrigger("Right", 16);
        d.AddHat(); d.AddButtons(11);
        if (forceFeedback) d.AddPidFfbBlock();
        return new HMProfileBuilder()
            .Id((gamepadUsage ? "wgi-custom-gamepad" : "wgi-custom-joystick") + (forceFeedback ? "-ffb" : ""))
            .Name("WGI mapping check custom").Vendor("Custom")
            .Vid(0xBEEF).Pid((ushort)(forceFeedback ? (gamepadUsage ? 0xF011 : 0xF010) : gamepadUsage ? 0xF0A5 : 0xF0A4))
            .ProductString(gamepadUsage ? "WgiCustomGamepad" : "WgiCustomJoystick").ManufacturerString("HIDMaestro")
            .Type("gamepad").Connection("usb").FromDescriptorBuilder(d).Build();
    }

    /// <summary>The GameInput override exactly as HIDMaestro wrote it through
    /// v1.11.0, for a profile with separate triggers.</summary>
    static void WriteLegacyOverride(ushort vid, ushort pid, bool combinedTriggers)
    {
        string path = $@"{OverrideRoot}\{vid:X4}{pid:X4}00010005";
        Registry.LocalMachine.DeleteSubKeyTree(path, false);
        using var gp = Registry.LocalMachine.CreateSubKey($@"{path}\Gamepad");
        void Axis(string n, int i, bool inv = false)
        {
            using var k = gp.CreateSubKey(n);
            k.SetValue("AxisIndex", i, RegistryValueKind.DWord);
            if (inv) k.SetValue("Invert", 1, RegistryValueKind.DWord);
        }
        void Button(string n, int i)
        {
            using var k = gp.CreateSubKey(n);
            k.SetValue("ButtonIndex", i, RegistryValueKind.DWord);
        }
        void DPad(string n, string pos)
        {
            using var k = gp.CreateSubKey(n);
            k.SetValue("SwitchIndex", 0, RegistryValueKind.DWord);
            k.SetValue("SwitchPosition", pos, RegistryValueKind.String);
            k.SetValue("IncludeAdjacent", 1, RegistryValueKind.DWord);
        }
        Axis("LeftThumbstickX", 0); Axis("LeftThumbstickY", 1, true);
        Axis("RightThumbstickX", 2); Axis("RightThumbstickY", 3, true);
        Axis("LeftTrigger", combinedTriggers ? 5 : 4); Axis("RightTrigger", combinedTriggers ? 6 : 5);
        Button("A", 0); Button("B", 1); Button("X", 2); Button("Y", 3);
        Button("LeftShoulder", 4); Button("RightShoulder", 5);
        Button("View", 6); Button("Menu", 7);
        Button("LeftThumbstickButton", 8); Button("RightThumbstickButton", 9);
        DPad("DPadUp", "Up"); DPad("DPadDown", "Down"); DPad("DPadLeft", "Left"); DPad("DPadRight", "Right");
    }

    /// <summary>Waits up to <paramref name="timeoutMs"/> for WGI to drop
    /// every RawGameController of this VID and PID, and returns the ids of
    /// every one that outlasted a wait. A pad this probe disposed leaves
    /// within it. One that stays is a real pad or another program's device,
    /// which is never waited on again and never read in place of the
    /// probe's own.</summary>
    static HashSet<string> WaitGone(ushort vid, ushort pid, int timeoutMs)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        List<string> left;
        while (true)
        {
            left = WgiPins.Raws()
                .Where(r => r.HardwareVendorId == vid && r.HardwareProductId == pid && !s_others.Contains(r.NonRoamableId))
                .Select(r => r.NonRoamableId).ToList();
            if (left.Count == 0 || sw.ElapsedMilliseconds >= timeoutMs) break;
            Thread.Sleep(100);
        }
        s_others.UnionWith(left);
        return s_others;
    }

    static readonly HashSet<string> s_others = new(StringComparer.Ordinal);

    sealed class Verdict
    {
        public bool Listed;
        public bool IsGamepad;
        public int Judged;
        public bool KeyWhileLive;
        public List<string> Problems = new();
        public string Text = "";
        public HMBackend Backend;
        // WGI gave this process at least one reading of the pad.
        public bool Delivered;
        // When it gave none: whether XInput read the left stick the probe
        // moved full right, and what it read.
        public bool XInputMoved;
        public string XInputSeen = "";
        public override string ToString() => Text;
    }

    /// <summary>One profile through WGI: is it a Gamepad, and when it is,
    /// does every control the raw reading sees land on the right Gamepad
    /// field.</summary>
    static Verdict SweepOne(HMContext ctx, HMProfile profile, string mode)
    {
        var v = new Verdict();
        ushort vid = profile.VendorId, pid = profile.ProductId;
        string keyPath = $@"{OverrideRoot}\{vid:X4}{pid:X4}00010005";
        if (mode == "absent")
        {
            Registry.LocalMachine.DeleteSubKeyTree(keyPath, false);
        }
        else if (mode == "legacy")
        {
            WriteLegacyOverride(vid, pid, string.Equals(profile.TriggerMode, "combined", StringComparison.OrdinalIgnoreCase));
        }
        // A real pad of this VID and PID, or another program's, outlasts the
        // wait and is left alone instead of failing the profile.
        var others = WaitGone(vid, pid, 6000);

        HMController pad;
        try { pad = ctx.CreateController(profile); }
        catch (Exception ex) { v.Text = $"CREATE FAILED: {ex.GetType().Name}: {ex.Message}"; return v; }
        v.Backend = pad.Backend;
        bool stop = false;
        var neutral = new HMGamepadState { Axes = HMGamepadStateHelpers.StandardAxes(profile) };
        var state = neutral;
        object gate = new();
        var feeder = new Thread(() =>
        {
            while (!Volatile.Read(ref stop))
            {
                HMGamepadState s;
                lock (gate) s = state;
                try { pad.SubmitState(in s); } catch { }
                Thread.Sleep(8);
            }
        }) { IsBackground = true };
        feeder.Start();
        try
        {
            var raw = FindRaw(vid, pid, 10000, others);
            // Read while the pad lives, whether WGI lists it or not.
            using (var k = Registry.LocalMachine.OpenSubKey(keyPath)) v.KeyWhileLive = k != null;
            if (raw == null) { v.Text = "WGI lists no RawGameController within 10 s"; return v; }
            v.Listed = true;
            Thread.Sleep(s_settleMs);
            var gp = WgiPins.PadOf(raw);
            string head = $"'{raw.DisplayName}' {raw.AxisCount}a/{raw.ButtonCount}b/{raw.SwitchCount}s";
            if (gp == null) { v.Text = $"not a Gamepad  {head}"; return v; }
            v.IsGamepad = true;

            var problems = v.Problems;
            var rest = Read(raw, gp);
            if (rest.Timestamp != 0) v.Delivered = true;
            if (rest.Pad is { } r0)
            {
                void RestCheck(string n, double v, double lim) { if (Math.Abs(v) > lim) problems.Add($"rest {n}={F(v)}"); }
                RestCheck("LX", r0.LeftThumbstickX, 0.1); RestCheck("LY", r0.LeftThumbstickY, 0.1);
                RestCheck("RX", r0.RightThumbstickX, 0.1); RestCheck("RY", r0.RightThumbstickY, 0.1);
                RestCheck("LT", r0.LeftTrigger, 0.1); RestCheck("RT", r0.RightTrigger, 0.1);
                if (r0.Buttons != GamepadButtons.None) problems.Add($"rest buttons [{r0.Buttons}]");
            }

            int judged = 0;
            bool Moved(Snapshot now)
            {
                for (int i = 0; i < now.Axes.Length; i++) if (Math.Abs(now.Axes[i] - rest.Axes[i]) > 0.2) return true;
                for (int i = 0; i < now.Buttons.Length; i++) if (now.Buttons[i] != rest.Buttons[i]) return true;
                for (int i = 0; i < now.Switches.Length; i++) if (now.Switches[i] != rest.Switches[i]) return true;
                return false;
            }
            // The reading is polled every 10 ms until the stimulus shows, raw
            // and Gamepad, and then until it falls back to rest before the
            // next one. The reading follows the feed within a few 8 ms
            // frames, so the limits, 2 s to show and 1 s to fall back, are
            // hang bounds a busy machine cannot reach, where the 220 and
            // 120 ms they replace could leave a control unjudged. A control
            // that lands on the wrong field never shows as expected, and is
            // judged on the reading at 2 s. A control the profile lacks
            // never moves the raw reading and takes the full 2 s.
            void Stim(string label, HMGamepadState s, Func<GamepadReading, GamepadReading, bool> expected, string expectText)
            {
                lock (gate) state = s;
                var sw = System.Diagnostics.Stopwatch.StartNew();
                Snapshot now;
                while (true)
                {
                    now = Read(raw, gp);
                    if (now.Timestamp != 0) v.Delivered = true;
                    if (Moved(now) && now.Pad is { } p0 && rest.Pad is { } r1 && expected(p0, r1)) break;
                    if (sw.ElapsedMilliseconds >= 2000) break;
                    Thread.Sleep(10);
                }
                lock (gate) state = neutral;
                sw.Restart();
                while (Moved(Read(raw, gp)) && sw.ElapsedMilliseconds < 1000) Thread.Sleep(10);
                bool rawMoved = Moved(now);
                if (!rawMoved || now.Pad is not { } a || rest.Pad is not { } b) return;   // the profile lacks this control
                judged++;
                if (!expected(a, b))
                {
                    var moved = new List<string>();
                    void D(string n, double x, double y) { if (Math.Abs(x - y) > 0.2) moved.Add($"{n} {F(y)}->{F(x)}"); }
                    D("LX", a.LeftThumbstickX, b.LeftThumbstickX); D("LY", a.LeftThumbstickY, b.LeftThumbstickY);
                    D("RX", a.RightThumbstickX, b.RightThumbstickX); D("RY", a.RightThumbstickY, b.RightThumbstickY);
                    D("LT", a.LeftTrigger, b.LeftTrigger); D("RT", a.RightTrigger, b.RightTrigger);
                    if (a.Buttons != b.Buttons) moved.Add($"[{a.Buttons}]");
                    problems.Add($"{label}: expected {expectText}, got {(moved.Count == 0 ? "nothing" : string.Join(" ", moved))}");
                }
            }
            HMGamepadState Ax(float lx = .5f, float ly = .5f, float rx = .5f, float ry = .5f, float lt = 0, float rt = 0)
                => new() { Axes = HMGamepadStateHelpers.StandardAxes(profile, lx, ly, rx, ry, lt, rt) };
            HMGamepadState Btn(HMButton bt) => new() { Axes = HMGamepadStateHelpers.StandardAxes(profile), Buttons = bt };
            static bool Only(GamepadReading a, GamepadReading b, Func<GamepadReading, double> f, double target, GamepadButtons buttons = GamepadButtons.None)
            {
                double[] all = { a.LeftThumbstickX - b.LeftThumbstickX, a.LeftThumbstickY - b.LeftThumbstickY,
                                 a.RightThumbstickX - b.RightThumbstickX, a.RightThumbstickY - b.RightThumbstickY,
                                 a.LeftTrigger - b.LeftTrigger, a.RightTrigger - b.RightTrigger };
                int movedCount = all.Count(d => Math.Abs(d) > 0.2);
                return Math.Abs(f(a) - target) < 0.15 && movedCount == 1 && a.Buttons == buttons;
            }

            Stim("LX right", Ax(lx: 1f), (a, b) => Only(a, b, g => g.LeftThumbstickX, 1), "LX +1");
            Stim("LY down", Ax(ly: 1f), (a, b) => Only(a, b, g => g.LeftThumbstickY, -1), "LY -1");
            Stim("RX right", Ax(rx: 1f), (a, b) => Only(a, b, g => g.RightThumbstickX, 1), "RX +1");
            Stim("RY down", Ax(ry: 1f), (a, b) => Only(a, b, g => g.RightThumbstickY, -1), "RY -1");
            Stim("LT full", Ax(lt: 1f), (a, b) => Only(a, b, g => g.LeftTrigger, 1), "LT 1");
            Stim("RT full", Ax(rt: 1f), (a, b) => Only(a, b, g => g.RightTrigger, 1), "RT 1");
            foreach (var (hb, gb) in new[] {
                (HMButton.A, GamepadButtons.A), (HMButton.B, GamepadButtons.B), (HMButton.X, GamepadButtons.X), (HMButton.Y, GamepadButtons.Y),
                (HMButton.LeftBumper, GamepadButtons.LeftShoulder), (HMButton.RightBumper, GamepadButtons.RightShoulder),
                (HMButton.Back, GamepadButtons.View), (HMButton.Start, GamepadButtons.Menu),
                (HMButton.LeftStick, GamepadButtons.LeftThumbstick), (HMButton.RightStick, GamepadButtons.RightThumbstick) })
                Stim(hb.ToString(), Btn(hb), (a, b) => a.Buttons == gb, gb.ToString());
            Stim("Hat North", new HMGamepadState { Axes = HMGamepadStateHelpers.StandardAxes(profile), Hat = HMHat.North },
                 (a, b) => a.Buttons == GamepadButtons.DPadUp, "DPadUp");
            Stim("Hat East", new HMGamepadState { Axes = HMGamepadStateHelpers.StandardAxes(profile), Hat = HMHat.East },
                 (a, b) => a.Buttons == GamepadButtons.DPadRight, "DPadRight");

            if (!v.Delivered)
            {
                // WGI gave this process no reading of the pad. Whether the
                // feed reached it is read through XInput: the left stick
                // full right on a connected slot within 2 s.
                lock (gate) state = Ax(lx: 1f);
                var xs = System.Diagnostics.Stopwatch.StartNew();
                while (!v.XInputMoved && xs.ElapsedMilliseconds < 2000)
                {
                    for (uint i = 0; i < 4 && !v.XInputMoved; i++)
                        if (XInputGetState(i, out var st) == 0 && st.LX > 30000)
                        {
                            v.XInputMoved = true;
                            v.XInputSeen = $"slot {i} LX {st.LX}, packet {st.Packet}";
                        }
                    if (!v.XInputMoved) Thread.Sleep(10);
                }
                if (!v.XInputMoved) v.XInputSeen = XInputText();
                lock (gate) state = neutral;
            }

            v.Judged = judged;
            v.Text = problems.Count == 0
                ? $"Gamepad, correct ({judged} controls judged)  {head}"
                : $"Gamepad, WRONG ({problems.Count} of {judged} controls plus rest)  {head}\n      " + string.Join("\n      ", problems);
            return v;
        }
        finally
        {
            Volatile.Write(ref stop, true);
            feeder.Join(500);
            try { pad.Dispose(); } catch { }
            if (mode == "legacy") Registry.LocalMachine.DeleteSubKeyTree(keyPath, false);
        }
    }

    static int s_total, s_failures;

    static void Check(string name, bool ok, string detail = "")
    {
        s_total++;
        if (!ok) s_failures++;
        Console.WriteLine($"  [{(ok ? "PASS" : "FAIL")}] {name}{(detail.Length > 0 ? "  " + detail : "")}");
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

    static string? FindLiveSdkConsumer() => SdkConsumers.Find(ConsumerElevation.IsElevated);

    /// <summary>The battery's check (foundation-sunshine #1056): what WGI
    /// reads from a pad at rest and under each control, with the GameInput
    /// key the SDK now writes or leaves alone. The XUSB pad is the
    /// same-window positive control: WGI reads our feed through a path the
    /// GameInput key never touched.</summary>
    static int Assert()
    {
        Console.WriteLine("=== What WGI reads from a virtual pad (foundation-sunshine #1056) ===");
        string? consumer = FindLiveSdkConsumer();
        if (consumer != null)
        {
            Console.WriteLine($"  [SKIP] {consumer} is running and shares the SDK's devices.");
            return 2;
        }
        using var ctx = new HMContext();
        ctx.LoadDefaultProfiles();
        ctx.InstallDriver();

        Console.WriteLine("\n-- xbox-360-wired, the positive control --");
        var x = SweepOne(ctx, ctx.GetProfile("xbox-360-wired")!, "sdk");
        Console.WriteLine($"  {x}");
        if (x.Backend == HMBackend.Usbip && x.IsGamepad && !x.Delivered)
        {
            // On USB/IP Windows' own xusb22 drives the pad. Over SSH on the
            // ARM64 Surface, WGI gave the probe's process no reading of it,
            // timestamp 0 throughout, while XInput read the feed
            // (2026-11-19). The pads below, read by WGI in this process, are
            // then the same-window control.
            Check("WGI lists the XUSB pad as a Gamepad", x.IsGamepad);
            Check("and XInput reads the feed the probe sends it", x.XInputMoved, x.XInputSeen);
            Console.WriteLine("  [SKIP] WGI's readings of the XUSB pad: WGI gave this process no reading of the pad xusb22 drives " +
                              "(timestamp 0) while XInput read the feed");
        }
        else
            Check("WGI reads the XUSB pad as a Gamepad, correct at rest and on every control",
                  x.IsGamepad && x.Problems.Count == 0 && x.Judged >= 16, $"{x.Judged} judged");

        Console.WriteLine("\n-- dualsense: no mapping, as on a real pad --");
        var ds = SweepOne(ctx, ctx.GetProfile("dualsense")!, "sdk");
        Console.WriteLine($"  {ds}");
        if (!ds.Listed && GameInputHapticFeedback(0x054C, 0x0CE6) == "DS5")
            Console.WriteLine("  [SKIP] the listing checks: GameInput's key for 054C:0CE6 holds HapticFeedback = DS5, " +
                              "and on that value this Windows.Gaming.Input lists no pad of that VID and PID, real or virtual " +
                              "(microsoftconnect/GameInput #61)");
        else
        {
            Check("WGI lists the DualSense", ds.Listed);
            Check("as a RawGameController, not a Gamepad read through a wrong table", ds.Listed && !ds.IsGamepad);
        }
        Check("no GameInput key under 054C:0CE6 while it lives", !ds.KeyWhileLive);

        Console.WriteLine("\n-- dualshock-4-v1: Windows' own mapping --");
        if (GameInputMappingShipped(0x054C, 0x05C4))
        {
            var ds4 = SweepOne(ctx, ctx.GetProfile("dualshock-4-v1")!, "sdk");
            Console.WriteLine($"  {ds4}");
            Check("Windows' mapping makes it a Gamepad, correct at rest and on every control",
                  ds4.IsGamepad && ds4.Problems.Count == 0 && ds4.Judged >= 16, $"{ds4.Judged} judged");
            Check("no GameInput key from HIDMaestro shadows it", !ds4.KeyWhileLive);
        }
        else
            Console.WriteLine("  [SKIP] this Windows build ships no mapping for 054C:05C4");

        Console.WriteLine("\n-- a game pad built in code with the measured shape --");
        var custom = BuildCustom(true);
        var c = SweepOne(ctx, custom, "sdk");
        Console.WriteLine($"  {c}");
        Check("it holds the table while it lives", c.KeyWhileLive);
        Check("and WGI reads it correctly at rest and on every control",
              c.IsGamepad && c.Problems.Count == 0 && c.Judged >= 16, $"{c.Judged} judged");
        using (var k = Registry.LocalMachine.OpenSubKey($@"{OverrideRoot}\BEEFF0A500010005"))
            Check("the table is gone after dispose", k == null);

        Console.WriteLine("\n-- the same pad with force feedback (HidDescriptorBuilder.AddPidFfbBlock) --");
        var f = SweepOne(ctx, BuildCustom(true, forceFeedback: true), "sdk");
        Console.WriteLine($"  {f}");
        Check("it holds the table while it lives", f.KeyWhileLive);
        Check("and WGI reads it correctly at rest and on every control",
              f.IsGamepad && f.Problems.Count == 0 && f.Judged >= 16, $"{f.Judged} judged");

        Console.WriteLine("\n-- a joystick built in code --");
        var j = SweepOne(ctx, BuildCustom(false), "sdk");
        Console.WriteLine($"  {j}");
        Check("no table and no Gamepad", j.Listed && !j.IsGamepad && !j.KeyWhileLive);

        Console.WriteLine($"\n=== {s_total - s_failures}/{s_total} checks passed ===");
        return s_failures == 0 ? 0 : 1;
    }

    static bool GameInputMappingShipped(ushort vid, ushort pid)
    {
        using var k = Registry.LocalMachine.OpenSubKey(
            $@"SOFTWARE\Microsoft\Windows\CurrentVersion\GameInput\Devices\{vid:X4}{pid:X4}00010005");
        return k != null;
    }

    /// <summary>The HapticFeedback value in GameInput's own key for this VID
    /// and PID, or null.</summary>
    static string? GameInputHapticFeedback(ushort vid, ushort pid)
    {
        using var k = Registry.LocalMachine.OpenSubKey(
            $@"SOFTWARE\Microsoft\Windows\CurrentVersion\GameInput\Devices\{vid:X4}{pid:X4}00010005");
        return k?.GetValue("HapticFeedback") as string;
    }

    static int Sweep(string mode, string? only)
    {
        using var ctx = new HMContext();
        ctx.LoadDefaultProfiles();
        ctx.InstallDriver();
        var profiles = ctx.AllProfiles
            .Where(p => p.IsDeployable && !p.RequiresUsbipBackend)
            .Where(p => !string.Equals(p.DriverMode, "xinputhid", StringComparison.OrdinalIgnoreCase)
                     && !string.Equals(p.XInput?.Via, "xusbCompanion", StringComparison.OrdinalIgnoreCase))
            .Where(p => only == null || only.Split(',').Contains(p.Id))
            .OrderBy(p => p.Id, StringComparer.Ordinal)
            .ToList();
        Console.WriteLine($"sweep mode {mode}: {profiles.Count} deployable non-Xbox UMDF2 profiles");
        int n = 0;
        foreach (var p in profiles)
        {
            n++;
            string verdict;
            try { verdict = SweepOne(ctx, p, mode).Text; }
            catch (Exception ex) { verdict = $"ERROR {ex.GetType().Name}: {ex.Message}"; }
            Console.WriteLine($"[{n,3}/{profiles.Count}] {p.Id,-36} {p.VendorId:X4}:{p.ProductId:X4} {verdict}");
        }
        return 0;
    }

    static void Explore(HMContext ctx, string id, bool absent)
    {
        var profile = id switch
        {
            "custom-joystick" => BuildCustom(false),
            "custom-gamepad" => BuildCustom(true),
            "custom-joystick-ffb" => BuildCustom(false, forceFeedback: true),
            "custom-gamepad-ffb" => BuildCustom(true, forceFeedback: true),
            _ => ctx.GetProfile(id),
        };
        if (profile == null) { Console.WriteLine($"\n== {id}: no such profile"); return; }
        ushort vid = profile.VendorId, pid = profile.ProductId;
        string keyName = $"{vid:X4}{pid:X4}00010005";
        Console.WriteLine($"\n== {id} ({vid:X4}:{pid:X4}), override key {(absent ? "ABSENT" : "as the SDK writes it")} ==");

        if (absent)
        {
            try { Registry.LocalMachine.DeleteSubKeyTree($@"{OverrideRoot}\{keyName}", false); } catch { }
        }

        using var pad = ctx.CreateController(profile);
        bool stop = false;
        var state = new HMGamepadState { Axes = HMGamepadStateHelpers.StandardAxes(profile) };
        object gate = new();
        var feeder = new Thread(() =>
        {
            while (!Volatile.Read(ref stop))
            {
                HMGamepadState s;
                lock (gate) s = state;
                try { pad.SubmitState(in s); } catch { }
                Thread.Sleep(8);
            }
        }) { IsBackground = true };
        feeder.Start();

        using (var k = Registry.LocalMachine.OpenSubKey($@"{OverrideRoot}\{keyName}"))
            Console.WriteLine($"  override key after create: {(k == null ? "absent" : "present")}");

        var raw = FindRaw(vid, pid, 10000);
        if (raw == null)
        {
            Console.WriteLine("  WGI lists no RawGameController for it within 10 s");
            Volatile.Write(ref stop, true); feeder.Join(500);
            return;
        }
        Thread.Sleep(s_settleMs);
        var gp = WgiPins.PadOf(raw);
        var sameIdentity = WgiPins.Raws()
            .Where(r => r.HardwareVendorId == vid && r.HardwareProductId == pid).ToList();
        Console.WriteLine($"  WGI lists {sameIdentity.Count} RawGameController(s) for {vid:X4}:{pid:X4} and {WgiPins.Pads().Count} Gamepad(s) in all");
        foreach (var r in sameIdentity)
            Console.WriteLine($"    '{r.DisplayName}' axes {r.AxisCount} buttons {r.ButtonCount} switches {r.SwitchCount} gamepad {(WgiPins.PadOf(r) != null ? "yes" : "no")}");
        Console.WriteLine($"  RawGameController '{raw.DisplayName}': {raw.AxisCount} axes, {raw.ButtonCount} buttons, {raw.SwitchCount} switches. Gamepad: {(gp != null ? "yes" : "no")}");
        Console.WriteLine($"  id {raw.NonRoamableId}");

        var rest = Read(raw, gp);
        Console.WriteLine($"  REST raw: {RawText(rest)}");
        Console.WriteLine($"  REST pad: {PadText(rest.Pad)}");
        Console.WriteLine($"  REST xinput: {XInputText()}");

        void Stimulus(string label, HMGamepadState s)
        {
            lock (gate) state = s;
            Thread.Sleep(220);
            var now = Read(raw, gp);
            var moved = new List<string>();
            for (int i = 0; i < now.Axes.Length; i++)
                if (Math.Abs(now.Axes[i] - rest.Axes[i]) > 0.2) moved.Add($"axis{i} {F(rest.Axes[i])}->{F(now.Axes[i])}");
            for (int i = 0; i < now.Buttons.Length; i++)
                if (now.Buttons[i] != rest.Buttons[i]) moved.Add($"button{i}");
            for (int i = 0; i < now.Switches.Length; i++)
                if (now.Switches[i] != rest.Switches[i]) moved.Add($"switch{i}={now.Switches[i]}");
            var padMoved = new List<string>();
            if (now.Pad is { } a && rest.Pad is { } b)
            {
                void D(string n, double x, double y) { if (Math.Abs(x - y) > 0.2) padMoved.Add($"{n} {F(y)}->{F(x)}"); }
                D("LX", a.LeftThumbstickX, b.LeftThumbstickX); D("LY", a.LeftThumbstickY, b.LeftThumbstickY);
                D("RX", a.RightThumbstickX, b.RightThumbstickX); D("RY", a.RightThumbstickY, b.RightThumbstickY);
                D("LT", a.LeftTrigger, b.LeftTrigger); D("RT", a.RightTrigger, b.RightTrigger);
                if (a.Buttons != b.Buttons) padMoved.Add($"buttons [{b.Buttons}]->[{a.Buttons}]");
            }
            Console.WriteLine($"  {label,-14} raw: {(moved.Count == 0 ? "-" : string.Join(", ", moved))}" +
                              (gp != null ? $"   pad: {(padMoved.Count == 0 ? "-" : string.Join(", ", padMoved))}" : "") +
                              (s_showXInput ? $"   xinput: {XInputText()}" : ""));
            lock (gate) state = new HMGamepadState { Axes = HMGamepadStateHelpers.StandardAxes(profile) };
            Thread.Sleep(120);
        }

        HMGamepadState Ax(float lx = .5f, float ly = .5f, float rx = .5f, float ry = .5f, float lt = 0, float rt = 0)
            => new() { Axes = HMGamepadStateHelpers.StandardAxes(profile, lx, ly, rx, ry, lt, rt) };
        HMGamepadState Btn(HMButton b) => new() { Axes = HMGamepadStateHelpers.StandardAxes(profile), Buttons = b };

        Stimulus("LX right", Ax(lx: 1f));
        Stimulus("LY down", Ax(ly: 1f));
        Stimulus("RX right", Ax(rx: 1f));
        Stimulus("RY down", Ax(ry: 1f));
        Stimulus("LT full", Ax(lt: 1f));
        Stimulus("RT full", Ax(rt: 1f));
        foreach (var b in new[] { HMButton.A, HMButton.B, HMButton.X, HMButton.Y, HMButton.LeftBumper, HMButton.RightBumper,
                                  HMButton.Back, HMButton.Start, HMButton.LeftStick, HMButton.RightStick, HMButton.Guide })
            Stimulus(b.ToString(), Btn(b));
        Stimulus("Hat North", new HMGamepadState { Axes = HMGamepadStateHelpers.StandardAxes(profile), Hat = HMHat.North });
        Stimulus("Hat East", new HMGamepadState { Axes = HMGamepadStateHelpers.StandardAxes(profile), Hat = HMHat.East });

        Volatile.Write(ref stop, true);
        feeder.Join(500);
    }

    static int Main(string[] args)
    {
        WgiPins.Listen();

        if (args.Length >= 2 && args[0] == "--record")
            return Record(args[1], args.Skip(2).ToList());

        if (args.Contains("--list"))
        {
            // Read-only: no SDK call, nothing created or removed.
            Thread.Sleep(1500);
            var all = WgiPins.Raws();
            Console.WriteLine($"WGI lists {all.Count} RawGameController(s), {WgiPins.Pads().Count} Gamepad(s)");
            foreach (var r in all)
            {
                var g = WgiPins.PadOf(r);
                var snap = Read(r, g);
                Console.WriteLine($"- {r.HardwareVendorId:X4}:{r.HardwareProductId:X4} '{r.DisplayName}' axes {r.AxisCount} buttons {r.ButtonCount} switches {r.SwitchCount} gamepad {(g != null ? "yes" : "no")}");
                Console.WriteLine($"    id {r.NonRoamableId}");
                Console.WriteLine($"    raw: {RawText(snap)}");
                Console.WriteLine($"    pad: {PadText(snap.Pad)}");
            }
            return 0;
        }

        bool absent = args.Contains("--absent");
        s_showXInput = args.Contains("--xinput");
        foreach (var a in args)
            if (a.StartsWith("--settle=", StringComparison.Ordinal) && int.TryParse(a.AsSpan(9), out int ms))
                s_settleMs = ms;

        if (args.Contains("--sweep"))
        {
            string mode = args.Contains("--legacy") ? "legacy" : absent ? "absent" : "sdk";
            string? only = args.FirstOrDefault(a => a.StartsWith("--only=", StringComparison.Ordinal))?.Substring(7);
            return Sweep(mode, only);
        }
        var ids = args.Where(a => !a.StartsWith("--", StringComparison.Ordinal)).ToList();
        if (args.Length == 0) return Assert();
        if (!args.Contains("--explore") || ids.Count == 0)
        {
            Console.WriteLine("usage: WgiMappingCheck                      the battery's check");
            Console.WriteLine("       WgiMappingCheck --list               read-only WGI listing");
            Console.WriteLine("       WgiMappingCheck --sweep [--legacy|--absent] [--only=a,b]");
            Console.WriteLine("       WgiMappingCheck --explore [--absent] [--xinput] [--settle=ms] <profile>...");
            Console.WriteLine("       WgiMappingCheck --record <out dir> [<profile>...]");
            return 2;
        }

        using var ctx = new HMContext();
        ctx.LoadDefaultProfiles();
        ctx.InstallDriver();
        Console.WriteLine($"physical or leftover WGI devices before any create: {WgiPins.Raws().Count}");
        foreach (var id in ids) Explore(ctx, id, absent);
        return 0;
    }
}
