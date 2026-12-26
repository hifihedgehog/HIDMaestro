// Where each control of an Xbox 360 profile lands, in the HID report and in
// XInput, against Windows' own driver for those devices.
//
// Reference: xusb22 (Windows 11 26H1, ARM64), which drives these profiles on
// the USB/IP backend and builds their HID report itself. Each XInput control
// was moved alone and the HID report read back, on 2026-12-26:
//
//   gamepad (the three pads): the triggers share Z. It rests at 32768, the
//     left trigger moves it up to 65408 and the right down to 128, a step of
//     128 for each of the trigger's 255 steps. The right stick is Rx and Ry.
//   wheel, descriptor 2 (xbox-360-wheel-v2): the pedals share Z, and the
//     right trigger, the accelerator, moves it up. The brake moves it down.
//   wheel, descriptor 1 (xbox-360-wheel-v1): the accelerator is Z, and the
//     brake, the left trigger, is the Simulation page's Throttle.
//   flight stick: the throttle, the right trigger, is Z, the rudder, the
//     left trigger, is Rz, and the hat switch on the stick, XInput's right
//     stick, is Rx and Ry.
//   guitar: the whammy bar, the right stick's X, is Slider, the tilt, its
//     Y, is Rz, and the pickup switch, the left trigger, is Dial on
//     xbox-360-guitar-v1. xbox-360-guitar-v2 has no field for it. The tilt
//     is the one Y the driver does not turn around: 32767, a raised neck and
//     a stick pushed up, is 65535, where a pad's Y is 0.
//
// The names are XInput's: Microsoft Learn, "XINPUT and Controller Subtypes".
// A guitar's whammy bar rests at the end of its travel, -32768, and its
// tilt at 0 (PlasticBand, Docs/Instruments/5-Fret Guitar/Guitar Hero/Xbox
// 360.md and Rock Band/Xbox 360.md).

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using HIDMaestro;
using HIDMaestro.Internal;
using HIDMaestro.Internal.Usbip;

internal static class XboxControls
{
    enum Control { LeftTrigger, RightTrigger, RightX, RightY, LeftX, LeftY }

    /// <summary>A profile's rest, field by field, and the field each control
    /// moves with its value at the control's end. A control with no field
    /// moves nothing.</summary>
    sealed record Expected(string Id, Dictionary<HMAxis, int> Rest, Dictionary<Control, (HMAxis Axis, int Value)[]> Moves);

    static (HMAxis, int)[] To(params (HMAxis, int)[] fields) => fields;

    static Expected Pad(string id) => new(id,
        new() { [HMAxis.X] = 32768, [HMAxis.Y] = 32768, [HMAxis.Rx] = 32768, [HMAxis.Ry] = 32768, [HMAxis.Z] = 32768, [HMAxis.Vx] = 0, [HMAxis.Vy] = 0 },
        new()
        {
            [Control.LeftTrigger] = To((HMAxis.Z, 65408), (HMAxis.Vx, 65535)),
            [Control.RightTrigger] = To((HMAxis.Z, 128), (HMAxis.Vy, 65535)),
            [Control.RightX] = To((HMAxis.Rx, 65535)), [Control.RightY] = To((HMAxis.Ry, 65535)),
            [Control.LeftX] = To((HMAxis.X, 65535)), [Control.LeftY] = To((HMAxis.Y, 65535)),
        });

    static readonly Expected[] Table =
    {
        Pad("xbox-360-wired"), Pad("xbox-360-wireless"), Pad("xbox-360-type2"),
        new("xbox-360-wheel-v1", new() { [HMAxis.X] = 32768, [HMAxis.Z] = 0, [HMAxis.Throttle] = 0 },
            new() { [Control.LeftTrigger] = To((HMAxis.Throttle, 255)), [Control.RightTrigger] = To((HMAxis.Z, 255)), [Control.LeftX] = To((HMAxis.X, 65535)) }),
        new("xbox-360-wheel-v2", new() { [HMAxis.X] = 32768, [HMAxis.Z] = 32768 },
            new() { [Control.LeftTrigger] = To((HMAxis.Z, 128)), [Control.RightTrigger] = To((HMAxis.Z, 65408)), [Control.LeftX] = To((HMAxis.X, 65535)) }),
        new("xbox-360-flight-stick",
            new() { [HMAxis.Z] = 0, [HMAxis.Rz] = 0, [HMAxis.X] = 32768, [HMAxis.Y] = 32768, [HMAxis.Rx] = 32768, [HMAxis.Ry] = 32768 },
            new()
            {
                [Control.LeftTrigger] = To((HMAxis.Rz, 255)), [Control.RightTrigger] = To((HMAxis.Z, 255)),
                [Control.RightX] = To((HMAxis.Rx, 65535)), [Control.RightY] = To((HMAxis.Ry, 65535)),
                [Control.LeftX] = To((HMAxis.X, 65535)), [Control.LeftY] = To((HMAxis.Y, 65535)),
            }),
        new("xbox-360-guitar-v1", new() { [HMAxis.Slider] = 0, [HMAxis.Rz] = 32768, [HMAxis.Dial] = 0 },
            new() { [Control.LeftTrigger] = To((HMAxis.Dial, 255)), [Control.RightX] = To((HMAxis.Slider, 65535)), [Control.RightY] = To((HMAxis.Rz, 0)) }),
        new("xbox-360-guitar-v2", new() { [HMAxis.Slider] = 0, [HMAxis.Rz] = 32768 },
            new() { [Control.RightX] = To((HMAxis.Slider, 65535)), [Control.RightY] = To((HMAxis.Rz, 0)) }),
    };

    static readonly string[] Role = { "lefttrigger", "righttrigger", "rightstickx", "rightsticky", "leftstickx", "leftsticky" };
    static readonly HMAxis[] Canonical = { HMAxis.Z, HMAxis.Rz, HMAxis.Rx, HMAxis.Ry, HMAxis.X, HMAxis.Y };

    /// <summary>The six values at rest: the triggers released, the sticks
    /// centered and a guitar's whammy bar let go.</summary>
    static float[] Rest(HMProfile p) => new[] { 0f, 0f, p.AsGuitar() != null ? 0f : 0.5f, 0.5f, 0.5f, 0.5f };

    public static void Run(HMContext ctx, Action<string, bool, string> check)
    {
        foreach (var want in Table)
        {
            Console.WriteLine($"--- {want.Id}, control by control ---");
            var p = ctx.GetProfile(want.Id);
            if (p == null) { check($"{want.Id}: in the catalog", false, ""); continue; }
            var b = p.Inner.GetOrBuildReportBuilder();
            check($"{want.Id}: the report has the fields Windows' driver gives this device",
                  b.AxisFields.Keys.ToHashSet().SetEquals(want.Rest.Keys), string.Join(" ", b.AxisFields.Keys));

            using var pad = new OfflinePad(p);
            // The three ways a program fills Axes: the helper, the names the
            // profile's axisMap gives (a role it leaves out takes the
            // default axis), and the axes HMProfile.Sticks and Triggers list.
            var writers = new List<(string Name, Func<float[], Dictionary<HMAxis, float>> Axes)>
            {
                ("StandardAxes", v => HMGamepadStateHelpers.StandardAxes(p, v[4], v[5], v[2], v[3], v[0], v[1])),
                ("the axisMap's names", v => ByRole(p, v)),
            };
            if (p.Triggers.Count > 0) writers.Add(("the listed sticks and triggers", v => ByList(p, v)));

            foreach (var (name, fill) in writers)
            {
                bool lists = name.StartsWith("the listed", StringComparison.Ordinal);
                // The helper writes the sticks a profile lists, and the
                // values of one it does not list go nowhere: a wheel has no
                // right stick.
                bool drops = name == "StandardAxes" && p.Sticks.Count > 0;
                Compare($"{want.Id}, {name}: at rest", fill(Rest(p)), null);
                foreach (var c in Enum.GetValues<Control>())
                {
                    if (lists && !Lists(p, c)) continue;
                    var v = Rest(p);
                    v[(int)c] = 1f;
                    Compare($"{want.Id}, {name}: {c} at its end", fill(v), drops && !Lists(p, c) ? null : c);
                }
            }
            Compare($"{want.Id}: no axis written", new Dictionary<HMAxis, float>(), null);
            Compare($"{want.Id}: Axes left null", null, null);

            void Compare(string what, Dictionary<HMAxis, float>? axes, Control? moved)
            {
                var hid = new Dictionary<HMAxis, int>(want.Rest);
                if (moved is { } m && want.Moves.TryGetValue(m, out var fields)) foreach (var (axis, value) in fields) hid[axis] = value;
                var report = b.BuildReport(axes);
                var got = b.AxisFields.ToDictionary(kv => kv.Key, kv => Read(report, kv.Value, b.InputReportId));
                // XInput has every control, with a field for it in the HID
                // report or without.
                var slots = Rest(p);
                if (moved is { } s) slots[(int)s] = 1f;
                var x = pad.Slots(axes);
                bool hidOk = hid.All(kv => got.TryGetValue(kv.Key, out int g) && g == kv.Value);
                bool xOk = Enumerable.Range(0, 6).All(i => x[i] == slots[i]);
                check(what, hidOk && xOk,
                      (hidOk ? "" : $"HID {string.Join(" ", got.Select(kv => $"{kv.Key}={kv.Value}"))}, Windows' driver {string.Join(" ", hid.Select(kv => $"{kv.Key}={kv.Value}"))}")
                    + (xOk ? "" : $" XInput {string.Join(" ", x)}, expected {string.Join(" ", slots)}"));
            }
        }

        Console.WriteLine("--- the shared axis, step by step ---");
        foreach (var (id, up, down) in new[]
        {
            ("xbox-360-wired", Control.LeftTrigger, Control.RightTrigger), ("xbox-360-wireless", Control.LeftTrigger, Control.RightTrigger),
            ("xbox-360-type2", Control.LeftTrigger, Control.RightTrigger), ("xbox-360-wheel-v2", Control.RightTrigger, Control.LeftTrigger),
        })
        {
            var p = ctx.GetProfile(id)!;
            var b = p.Inner.GetOrBuildReportBuilder();
            var z = b.AxisFields[HMAxis.Z];
            string? first = null;
            int wrong = 0, cases = 0;
            // Every step of one trigger against five of the other, as the
            // bytes a pad sends them.
            for (int a = 0; a <= 255; a++)
                foreach (int c in new[] { 0, 1, 127, 200, 255 })
                {
                    var v = Rest(p);
                    v[(int)up] = a / 255f;
                    v[(int)down] = c / 255f;
                    int got = Read(b.BuildReport(ByRole(p, v)), z, b.InputReportId), want = 32768 + (a - c) * 128;
                    cases++;
                    if (got != want) { wrong++; first ??= $"{up} {a} {down} {c}: {got}, Windows' driver {want}"; }
                }
            check($"{id}: Z is 32768 plus 128 for each step of {up}, less 128 for each of {down}, {cases} pairs", wrong == 0, $"{wrong} differ, the first {first}");
        }

        Console.WriteLine("--- a guitar's tilt, position by position ---");
        foreach (var id in new[] { "xbox-360-guitar-v1", "xbox-360-guitar-v2" })
        {
            var p = ctx.GetProfile(id)!;
            var b = p.Inner.GetOrBuildReportBuilder();
            var rz = b.AxisFields[HMAxis.Rz];
            string? first = null;
            int wrong = 0, cases = 0;
            for (int i = 0; i <= 1000; i++)
            {
                var v = Rest(p);
                v[(int)Control.RightY] = i / 1000f;
                // XInput's thumb Y for the same value, as the XUSB slice
                // carries it, and Rz as Windows' driver makes it from that.
                int thumb = -32768 + WireArith.Linear(v[(int)Control.RightY], 0, 65535, invert: true, rest: 0.5);
                int got = Read(b.BuildReport(ByRole(p, v)), rz, b.InputReportId), want = 32768 + thumb;
                cases++;
                if (got != want) { wrong++; first ??= $"{v[(int)Control.RightY]}: {got}, Windows' driver {want}"; }
            }
            check($"{id}: Rz is 32768 plus XInput's right stick Y, {cases} positions", wrong == 0, $"{wrong} differ, the first {first}");
        }
    }

    static bool Lists(HMProfile p, Control c) => c switch
    {
        Control.LeftTrigger => p.Triggers.Count > 0,
        Control.RightTrigger => p.Triggers.Count > 1,
        Control.LeftX => p.Sticks.Count > 0,
        Control.LeftY => p.Sticks.Count > 0 && p.Sticks[0].YAxis != HMAxis.None,
        _ => p.Sticks.Count > 1,
    };

    static Dictionary<HMAxis, float> ByRole(HMProfile p, float[] v)
    {
        var axes = new Dictionary<HMAxis, float>();
        for (int i = 0; i < v.Length; i++) axes[HMController.ResolveCanonicalAxis(p.Inner.AxisMap, Role[i], Canonical[i])] = v[i];
        return axes;
    }

    static Dictionary<HMAxis, float> ByList(HMProfile p, float[] v)
    {
        var axes = new Dictionary<HMAxis, float>();
        void Stick(int i, float x, float y)
        {
            if (p.Sticks.Count <= i) return;
            axes[p.Sticks[i].XAxis] = x;
            if (p.Sticks[i].YAxis != HMAxis.None) axes[p.Sticks[i].YAxis] = y;
        }
        Stick(0, v[4], v[5]);
        Stick(1, v[2], v[3]);
        if (p.Triggers.Count > 0) axes[p.Triggers[0].Axis] = v[0];
        if (p.Triggers.Count > 1) axes[p.Triggers[1].Axis] = v[1];
        return axes;
    }

    static int Read(byte[] report, HidReportBuilder.InputField f, byte reportId)
    {
        int bit = f.BitOffset + (reportId != 0 ? 8 : 0);
        long v = 0;
        for (int i = 0; i < f.BitSize; i++) if ((report[(bit + i) / 8] & (1 << ((bit + i) % 8))) != 0) v |= 1L << i;
        return (int)v;
    }

    /// <summary>A controller of the profile with no device: its input
    /// section is a block of this process's memory.</summary>
    sealed class OfflinePad : IDisposable
    {
        const BindingFlags Instance = BindingFlags.NonPublic | BindingFlags.Instance;
        static int s_index = 40;
        readonly int _index = s_index++;
        readonly IntPtr _view = Marshal.AllocHGlobal(SharedMemoryIO.SHARED_INPUT_SIZE);
        readonly HMController _pad;

        public OfflinePad(HMProfile p)
        {
            Marshal.Copy(new byte[SharedMemoryIO.SHARED_INPUT_SIZE], 0, _view, SharedMemoryIO.SHARED_INPUT_SIZE);
            Cache("s_inputViews")[_index] = _view;
            Cache("s_outputViews")[_index] = IntPtr.Zero;
            var ctor = typeof(HMController).GetConstructor(Instance, new[]
            {
                typeof(HMContext), typeof(int), typeof(HMProfile), typeof(string), typeof(UsbipBackendHandle), typeof(string),
            }) ?? throw new MissingMethodException("HMController's private constructor changed.");
            _pad = (HMController)ctor.Invoke(new object?[] { RuntimeHelpers.GetUninitializedObject(typeof(HMContext)), _index, p, null, null, null });
        }

        /// <summary>The values XInput's six analog controls take, in
        /// <see cref="Control"/>'s order.</summary>
        public float[] Slots(Dictionary<HMAxis, float>? axes)
        {
            var s = new HMGamepadState { Axes = axes };
            _pad.ResolveSlots(in s, out float lx, out float ly, out float rx, out float ry, out float lt, out float rt);
            return new[] { lt, rt, rx, ry, lx, ly };
        }

        public void Dispose()
        {
            Cache("s_inputViews").Remove(_index);
            Cache("s_outputViews").Remove(_index);
            Marshal.FreeHGlobal(_view);
        }

        static Dictionary<int, IntPtr> Cache(string field) =>
            (Dictionary<int, IntPtr>)typeof(SharedMemoryIO).GetField(field, BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
    }
}
