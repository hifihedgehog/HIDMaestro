// What the readers of the XUSB companion get of a raw frame. The companion
// answers XInput, Windows.Gaming.Input and GameInput from a slice the SDK
// packs beside the HID report. Through 2.4.3 SubmitRawReport packed none, so
// a raw frame moved the HID device alone and those readers kept the last
// SubmitState. Now the slice is read back out of the frame.
//
// The controller is the SDK's own, built offline on an input section this
// check owns, as device_oracle_check's case 1 builds one: no device, no
// driver, no kernel object.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using HIDMaestro;
using HIDMaestro.Internal;
using HIDMaestro.Internal.Usbip;

internal static unsafe partial class Program
{
    /// <summary>For every catalog profile with a companion on the UMDF2
    /// driver: the frame SubmitState builds, sent again through
    /// SubmitRawReport after a state at rest, leaves the slice SubmitState
    /// packed. The states hold values a 16-bit stick and an 8-bit trigger
    /// can hold, and only what the report has a place for: no Guide on the
    /// Xbox 360 profiles, and no trigger on the four whose report has none.
    /// Two triggers that share one field, with no field of their own, are
    /// pulled one at a time, since that field tells no more.</summary>
    static void RawFrames(IReadOnlyList<ControllerProfile> catalog)
    {
        Console.WriteLine("\n-- raw frames: the slice the companion's readers get --");
        const BindingFlags Inst = BindingFlags.Instance | BindingFlags.NonPublic;
        FieldInfo F(string name) => typeof(HMController).GetField(name, Inst) ?? throw new MissingFieldException(nameof(HMController), name);
        var gip = F("_gipBuf");
        var buffer = F("_reportBuffer");
        var ctor = typeof(HMController).GetConstructor(Inst, new[]
        {
            typeof(HMContext), typeof(int), typeof(HMProfile), typeof(string), typeof(UsbipBackendHandle), typeof(string),
        }) ?? throw new MissingMethodException("HMController's private constructor changed");
        IDictionary Cache(string name) => (IDictionary)(typeof(SharedMemoryIO).GetField(name, BindingFlags.Static | BindingFlags.NonPublic)
            ?? throw new MissingFieldException(nameof(SharedMemoryIO), name)).GetValue(null)!;

        var profiles = catalog.Where(p => p.HasDescriptor && !p.RequiresUsbipBackend && PresentationPlan.Of(p).PacksGip)
                              .OrderBy(p => p.Id, StringComparer.Ordinal).ToList();
        Check("17 profiles have the slice on the UMDF2 driver, the ten Xbox 360 ones among them",
              profiles.Count == 17 && Family.All(f => profiles.Any(p => p.Id == f)), string.Join(" ", profiles.Select(p => p.Id)));

        var hats = Enum.GetValues<HMHat>();
        int index = 7400;
        foreach (var p in profiles)
        {
            IntPtr view = Marshal.AllocHGlobal(SharedMemoryIO.SHARED_INPUT_SIZE);
            Marshal.Copy(new byte[SharedMemoryIO.SHARED_INPUT_SIZE], 0, view, SharedMemoryIO.SHARED_INPUT_SIZE);
            index++;
            IDictionary inputs = Cache("s_inputViews"), outputs = Cache("s_outputViews");
            lock (inputs) inputs[index] = view;
            lock (outputs) outputs[index] = IntPtr.Zero;
            var profile = new HMProfile(p);
            var c = (HMController)ctor.Invoke(new object?[]
                { (HMContext)RuntimeHelpers.GetUninitializedObject(typeof(HMContext)), index, profile, null, null, null });

            var builder = p.GetOrBuildReportBuilder();
            var sticks = profile.Sticks;
            HMAxis left = builder.LeftTriggerAxis == HMAxis.None ? HMAxis.None : (HMAxis)F("_canonicalLt").GetValue(c)!;
            HMAxis right = builder.RightTriggerAxis == HMAxis.None ? HMAxis.None : (HMAxis)F("_canonicalRt").GetValue(c)!;
            // A trigger pair without a field each: the shared one says how
            // far the one pulled further is ahead.
            bool together = builder.CombinedTrigger == null || builder.LeftTrigger != null && builder.RightTrigger != null;
            bool share = profile.AsGamepad()?.ExtraButtons.Any(b => b.Role == HMButtonRole.Share) == true;
            int home = System.Numerics.BitOperations.TrailingZeroCount((uint)HMButton.Guide);
            int homeAt = builder.ButtonMap is { } map && home < map.Length ? map[home] : home;
            bool guide = builder.SystemMainMenu != null || (uint)homeAt < (uint)builder.Buttons.Count;
            uint known = 0x3FF | (guide ? (uint)HMButton.Guide : 0) | (share ? (uint)HMButton.Share : 0);
            var rng = new Random(20261227);
            int wrong = 0, moved = 0, shares = 0;
            string first = "";
            var rest = new HMGamepadState();
            int skip = builder.InputReportId != 0 ? 1 : 0;
            c.SubmitState(in rest);
            byte[] still = ((byte[])gip.GetValue(c)!).ToArray(), stillFrame = ((byte[])buffer.GetValue(c)!).ToArray();
            c.SubmitRawReport(stillFrame.AsSpan(skip));
            bool stillSame = ((byte[])gip.GetValue(c)!).AsSpan().SequenceEqual(still);
            for (int i = 0; i < 4000; i++)
            {
                // The middle step of a stick is what 0.5 is written as, so
                // no frame tells 32768 of 65535 from it.
                float Stick() => rng.Next(4) == 0 ? new[] { 0f, 1f, 0.5f }[rng.Next(3)] : rng.Next(65536) is var step && step == 32768 ? 0.5f : step / 65535f;
                float Pull() => rng.Next(4) == 0 ? rng.Next(2) : rng.Next(256) / 255f;
                var axes = new Dictionary<HMAxis, float>();
                foreach (var s in sticks) { axes[s.XAxis] = Stick(); if (s.YAxis != HMAxis.None) axes[s.YAxis] = Stick(); }
                float lt = Pull(), rt = Pull();
                if (!together) { if (rng.Next(2) == 0) lt = 0; else rt = 0; }
                if (left != HMAxis.None) axes[left] = lt;
                if (right != HMAxis.None) axes[right] = rt;
                var state = new HMGamepadState { Axes = axes, Buttons = (HMButton)((uint)rng.Next() & known), Hat = hats[rng.Next(hats.Length)] };
                c.SubmitState(in state);
                byte[] want = ((byte[])gip.GetValue(c)!).ToArray(), frame = ((byte[])buffer.GetValue(c)!).ToArray();
                c.SubmitState(in rest);
                if (!((byte[])gip.GetValue(c)!).AsSpan().SequenceEqual(want)) moved++;
                c.SubmitRawReport(frame.AsSpan(skip));
                byte[] got = ((byte[])gip.GetValue(c)!).ToArray();
                if ((want[13] & 0x80) != 0) shares++;
                if (want.AsSpan().SequenceEqual(got)) continue;
                if (wrong++ == 0) first = $"{Hex(frame)}, {state.Buttons}, hat {state.Hat}, triggers {lt} {rt}: state {Hex(want)}, raw frame {Hex(got)}";
            }
            string with = $"{(left == HMAxis.None ? "no trigger" : together ? "both triggers" : "one trigger at a time")}{(guide ? ", Guide" : "")}{(share ? $", Share in {shares} of them" : "")}";
            Check($"{p.Id}: 4000 raw frames leave the slice their states left ({with}), and one of the state at rest leaves its slice",
                  wrong == 0 && stillSame && moved > 3900 && (shares > 0) == share,
                  wrong == 0 ? $"{moved} apart from the state at rest{(stillSame ? "" : ", the one at rest differs")}" : $"{wrong} differ, first {first}");
            byte[] again = stillFrame.AsSpan(skip).ToArray();
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 1000; i++) c.SubmitRawReport(again);
            long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
            Check($"{p.Id}: 1000 more allocate nothing", bytes == 0, $"{bytes} bytes");
            lock (inputs) inputs.Remove(index);
            lock (outputs) outputs.Remove(index);
            Marshal.FreeHGlobal(view);
        }
    }
}
