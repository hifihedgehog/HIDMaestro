// The four ways a state gives its D-pad, beside case 1. HMGamepadState has
// Hat, HatDegrees, HatHundredths and HatRaw, and a program picks one. The
// descriptor's hat field read all four. The encoders beside it, the XUSB
// companion's slice, the pads with a state block and the codec's D-pad flags
// and pressures, read Hat alone, so a program that filled one of the other
// three had a D-pad in HID and none in XInput.
//
// Every catalog profile, in the form it presents on each backend, gets the
// eight directions and rest in each of the four ways, one controller a way.
// So do copies of the pads with XInput with a descriptor from
// HidDescriptorBuilder, whose hat counts from 0 where the device's counts
// from 1.
// What a driver reads from the section must be the same in all four, and so
// must the state block of a device whose reports are built in the SDK, which
// stays in the controller. HatRaw counts in the range of the profile's own
// hat field, which HMProfile's HatLogicalMin and HatLogicalMax give a
// program, or from 0 to 7 when the profile has none, whatever range the
// form's field has.
//
// An angle between two directions is the nearest one, and the same one in
// degrees and in hundredths, in the hat field, the slice and the codec's
// fields alike.
//
// An angle that is no number, or an infinite one, is rest. A HatRaw past the
// end of its range is the last direction or rest, as the form reads it, and
// never one of them in the report and the other in the slice beside it.
//
// A comparison of frames that never move shows nothing, so a form that
// writes a hat field must give nine different frames, and the forms that
// move at all are counted. A right Joy-Con has the field in its descriptor
// and no D-pad in the block its reports are built from.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using HIDMaestro;
using HIDMaestro.Internal;

internal static class HatContract
{
    /// <summary>Transport indexes of the contract's controllers, above the
    /// cases'. Only SharedMemoryIO's in-process dictionaries see
    /// them.</summary>
    const int FirstIndex = 9100;

    static readonly string[] Ways = { "Hat", "HatDegrees", "HatHundredths", "HatRaw" };

    /// <summary>Angles in hundredths of a degree beside the eight directions:
    /// on both sides of the point between two, on it, and past a turn.</summary>
    static readonly int[] s_between =
    {
        1, 100, 2225, 2250, 2275, 4400, 4600, 6725, 6750, 6775, 8900, 11250, 11275, 13400, 15725, 15750, 17900,
        20250, 20275, 22400, 24725, 24750, 26900, 29250, 29275, 31400, 33725, 33750, 33775, 35000, 35999, -100, -4400,
    };

    internal static int Run()
    {
        int forms = 0, moving = 0, bad = 0;
        var profiles = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (p, _) in Subjects())
            foreach (var (backend, form) in FormsOf(p))
            {
                string name = $"{p.Id} on {backend}";
                var (first, last) = p.HasDescriptor && p.GetOrBuildReportBuilder().HatSwitch is { } own ? (own.LogicalMin, own.LogicalMax) : (0, 7);
                var frames = new List<string>[Ways.Length];
                for (int way = 0; way < Ways.Length; way++) frames[way] = Frames(p, form, way, first, last);
                forms++;
                profiles.Add(p.Id);
                int different = frames[0].Distinct(StringComparer.Ordinal).Count();
                if (different > 1) moving++;
                if (form.StateBlock == null && form.HasDescriptor && form.GetOrBuildReportBuilder().HatSwitch != null && different != 9)
                {
                    Console.WriteLine($"  [FAIL] hat-contract: {name}: the eight directions and rest give {different} different frames, not nine");
                    bad++;
                }
                for (int way = 1; way < Ways.Length; way++)
                {
                    int at = Enumerable.Range(0, 9).FirstOrDefault(i => frames[way][i] != frames[0][i], -1);
                    if (at < 0) continue;
                    Console.WriteLine($"  [FAIL] hat-contract: {name}: {(HMHat)at} given as {Ways[way]} is not the frame Hat gives: {Difference(frames[0][at], frames[way][at])}");
                    bad++;
                }
                var degrees = Sent(p, form, FirstIndex + 1, s_between.Select(h => new HMGamepadState { HatDegrees = h / 100f }).ToList());
                var hundredths = Sent(p, form, FirstIndex + 2, s_between.Select(h => new HMGamepadState { HatHundredths = h }).ToList());
                var nearest = Sent(p, form, FirstIndex, s_between.Select(h => new HMGamepadState { Hat = (HMHat)((int)Math.Round((h + 36000) % 36000 / 4500.0) % 8 + 1) }).ToList());
                for (int i = 0; i < s_between.Length; i++)
                    foreach (var (way, got) in new[] { ("HatDegrees", degrees[i]), ("HatHundredths", hundredths[i]) })
                        if (got != nearest[i])
                        {
                            Console.WriteLine($"  [FAIL] hat-contract: {name}: {way} at {(s_between[i] / 100.0).ToString(CultureInfo.InvariantCulture)} degrees is not the nearest direction: {Difference(nearest[i], got)}");
                            bad++;
                        }
                string rest = Frame(p, form, new HMGamepadState()), end = Frame(p, form, new HMGamepadState { HatRaw = (ushort)last });
                foreach (float angle in new[] { float.NaN, float.PositiveInfinity, float.NegativeInfinity })
                    if (Frame(p, form, new HMGamepadState { HatDegrees = angle, HatRaw = (ushort)last, Hat = HMHat.South }) is var got && got != rest)
                    {
                        Console.WriteLine($"  [FAIL] hat-contract: {name}: HatDegrees {angle.ToString(CultureInfo.InvariantCulture)} is not rest: {Difference(rest, got)}");
                        bad++;
                    }
                foreach (int past in new[] { last + 1, last + 2, 15, 255, 65535 })
                    if (Frame(p, form, new HMGamepadState { HatRaw = (ushort)past }) is var got && got != rest && got != end)
                    {
                        Console.WriteLine($"  [FAIL] hat-contract: {name}: HatRaw {past}, past the range's end {last}, is neither rest nor the last direction: {Difference(end, got)}");
                        bad++;
                    }
            }
        bool ok = bad == 0 && moving > 150;
        Console.WriteLine($"  [{(ok ? "PASS" : "FAIL")}] hat-contract: Hat, HatDegrees, HatHundredths and HatRaw give the same frames for all eight directions and rest, also between two directions and past their ranges, " +
                          $"{profiles.Count} profiles in {forms} forms, {moving} of them with a D-pad{(bad == 0 ? "" : $", {bad} difference(s)")}");
        return ok ? 0 : 1;
    }

    /// <summary>Every catalog profile with a report, and a copy of each pad
    /// with XInput on UMDF2 with a descriptor from
    /// HidDescriptorBuilder.</summary>
    internal static IEnumerable<(ControllerProfile Profile, bool Copy)> Subjects()
    {
        var all = ProfileDatabase.LoadEmbedded().All.Where(p => p.HasDescriptor || p.ExtendedReport != null).ToList();
        byte[] own = new HidDescriptorBuilder().Gamepad().AddStick("Left").AddStick("Right").AddTrigger("Left").AddTrigger("Right").AddHat(8).AddButtons(10).Build();
        foreach (var p in all) yield return (p, false);
        foreach (var p in all.Where(p => p.HasDescriptor && (XInputPresentation.Resolve(p).Xinputhid || PresentationPlan.Of(p).PacksGip)))
            yield return (new HMProfileBuilder().FromProfile(new HMProfile(p)).Id(p.Id + "-own-descriptor").Descriptor(own).Build().Inner, true);
    }

    /// <summary>What a device of the profile presents on each backend that
    /// takes it, once when both present the same.</summary>
    static IEnumerable<(string Backend, ControllerProfile Form)> FormsOf(ControllerProfile p)
    {
        var profile = new HMProfile(p);
        ControllerProfile? umdf2 = p.RequiresUsbipBackend ? null : profile.FormOn(HMBackend.Umdf2).Inner;
        ControllerProfile usbip = profile.FormOn(HMBackend.Usbip).Inner;
        if (umdf2 != null) yield return (ReferenceEquals(umdf2, usbip) ? "both backends" : "UMDF2", umdf2);
        if (!ReferenceEquals(umdf2, usbip)) yield return ("USB/IP", usbip);
    }

    static readonly FieldInfo s_block = typeof(HMController).GetField("_stateBlockBuffer", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new MissingFieldException(nameof(HMController), "_stateBlockBuffer");

    /// <summary>The section and the state block after rest and after each
    /// direction, given in one way. A form that arms its long report on a
    /// host's request is armed.</summary>
    static List<string> Frames(ControllerProfile p, ControllerProfile form, int way, int first, int last)
    {
        var states = new List<HMGamepadState>();
        for (int octant = 0; octant <= 8; octant++)
        {
            var s = new HMGamepadState();
            if (octant > 0)
                switch (way)
                {
                    case 0: s.Hat = (HMHat)octant; break;
                    case 1: s.HatDegrees = (octant - 1) * 45f; break;
                    case 2: s.HatHundredths = (octant - 1) * 4500; break;
                    default: s.HatRaw = (ushort)(first + (octant - 1) * (last - first + 1) / 8); break;
                }
            states.Add(s);
        }
        return Sent(p, form, FirstIndex + way, states);
    }

    /// <summary>The section and the state block after one state, the first
    /// of a new controller.</summary>
    static string Frame(ControllerProfile p, ControllerProfile form, HMGamepadState state) =>
        Sent(p, form, FirstIndex + Ways.Length, new[] { state })[0];

    static List<string> Sent(ControllerProfile p, ControllerProfile form, int index, IReadOnlyList<HMGamepadState> states)
    {
        IntPtr view = Marshal.AllocHGlobal(SharedMemoryIO.SHARED_INPUT_SIZE);
        try
        {
            Marshal.Copy(new byte[SharedMemoryIO.SHARED_INPUT_SIZE], 0, view, SharedMemoryIO.SHARED_INPUT_SIZE);
            var c = Case1Submit.Create(p, index, view, presented: ReferenceEquals(form, p) ? null : form);
            if (form.ExtendedReport?.ArmOn is { Count: > 0 }) Case1Submit.Arm(c);
            var section = new byte[SharedMemoryIO.SHARED_INPUT_SIZE];
            var frames = new List<string>();
            for (int i = 0; i < states.Count; i++)
            {
                // A state with a sensor stamp reads no clock.
                var s = states[i];
                s.SensorTimestamp = 12000u * (uint)(i + 1);
                c.SubmitState(in s);
                Marshal.Copy(view, section, 0, section.Length);
                frames.Add(Convert.ToHexString(section) + Convert.ToHexString((byte[]?)s_block.GetValue(c) ?? Array.Empty<byte>()));
            }
            Case1Submit.Forget(index);
            return frames;
        }
        finally { Marshal.FreeHGlobal(view); }
    }

    /// <summary>The first bytes that differ, counted from the section's
    /// start.</summary>
    static string Difference(string want, string got)
    {
        int at = 0;
        while (at < want.Length - 2 && want.AsSpan(at, 2).SequenceEqual(got.AsSpan(at, 2))) at += 2;
        int length = Math.Min(16, want.Length - at);
        return $"at byte {at / 2} {got.Substring(at, length)}, not {want.Substring(at, length)}";
    }
}
