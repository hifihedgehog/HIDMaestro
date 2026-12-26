// What HMProfile.Sticks and HMProfile.Triggers call each control, and where
// each axis rests when a program leaves it unwritten, over the catalog.
//
// Through 2.4.3 the report of a program that wrote no axes held controls:
// the SNES, SEGA, PC Engine, Neo Geo, Joy-Con and N64 pads held up and
// left, wheels were turned hard left and rudders lay hard over.
// HMGamepadStateHelpers.StandardAxes with its default values, a pad at
// rest, gave another report than no axes at all for 56 profiles, a clutch
// half pressed among them. Some lists named controls for what they are not:
// a wheel's accelerator as the brake, two triggers as a stick.
//
// The names below are those of the drivers that read these devices:
//   Logitech wheels: Oversteer, oversteer/device.py normalize_event, and
//     Linux hid-lg4ff.c lg4ff_raw_event, which holds a combined pedal axis
//     at 0x7F with both pedals up
//   Thrustmaster wheels: hid-tmff2, hid-tmt300rs.c, brake, gas and clutch
//   SRW-S1: Linux hid-steelseries.c and https://lwn.net/Articles/535763/
//   T-Rudder, X52: FlightGear fgdata, Input/Joysticks
//   PhoenixRC: Linux drivers/input/joystick/pxrc.c
//   Xbox 360 devices: Windows' own driver, xbox_combined_trigger_check
//   Luna, SInput: SDL_hidapi_luna.c, SDL_hidapi_sinput.c
//   Joypad, P5General: the firmware the descriptor comes from, joypad-os
//     and GP2040-CE
using System;
using System.Collections.Generic;
using System.Linq;
using HIDMaestro;
using HIDMaestro.Internal;

internal static class Controls
{
    /// <summary>Profile, left stick or steering wheel with its clutch, right
    /// stick, left and right trigger, and the axes that rest in the middle.
    /// A dash is none. Every other axis rests at its low end.</summary>
    const string Pinned = @"
        xbox-360-flight-stick        X/Y       Rx/Ry  Rz        Z   X,Y,Rx,Ry
        xbox-360-wheel-v1            X/None    -      Throttle  Z   X
        xbox-360-wheel-v2            X/None    -      Rz        Z   X,Z
        xbox-360-guitar-v1           -         -      -         -   Rz
        xbox-360-guitar-v2           -         -      -         -   Rz
        logitech-driving-force       X/None    -      -         -   X,Y
        logitech-driving-force-pro   X/None    -      -         -   X,Y
        logitech-gt-force            X/None    -      -         -   X,Y
        logitech-momo-force          X/None    -      -         -   X,Y
        logitech-momo-racing         X/None    -      -         -   X,Y
        logitech-wingman-formula-gp  X/None    -      -         -   X,Y
        logitech-driving-force-gt    X/None    -      Y         Z   X
        logitech-formula-vibration   X/None    -      Y         Z   X
        logitech-speed-force-wireless X/None   -      Y         Z   X
        logitech-g25                 X/Y       -      Z         Rz  X
        logitech-g27                 X/Y       -      Z         Rz  X
        logitech-g29                 X/Y       -      Z         Rz  X
        logitech-g923-ps             X/Y       -      Z         Rz  X
        logitech-g-pro-ps            X/Y       -      Z         Rz  X
        logitech-g920                X/Rz      -      Y         Z   X
        logitech-g923-xbox           X/Rz      -      Y         Z   X
        logitech-g-pro-xbox          X/Rz      -      Rx        Ry  X
        thrustmaster-t150            X/Slider  -      Rz        Y   X
        thrustmaster-t248            X/Slider  -      Rz        Y   X
        thrustmaster-t300rs-ps3-adv  X/Slider  -      Rz        Y   X
        steelseries-srws1            X/None    -      Y         Z   X
        thrustmaster-t-rudder-pedals -         -      Z         -   Z
        saitek-x52                   X/Y       -      Z         Rz  X,Y,Rz
        thrustmaster-t16000m         X/Y       -      Slider    Rz  X,Y,Rz
        sidewinder-force-feedback-2  X/Y       -      Slider    Rz  X,Y,Rz
        phoenixrc-pxrc               X/Y       Z/Rx   Rz        Ry  X,Y,Z,Rx,Ry
        razer-panthera-ps4           -         -      -         -   X,Y,Z,Rz
        hori-pokken-controller       -         -      -         -   X,Y,Z,Rz
        amazon-luna-usb              X/Y       Z/Rz   Rx        Ry  X,Y,Z,Rz
        sinput                       X/Y       Z/Rz   Rx        Ry  X,Y,Z,Rz
        joypad-steam-input           X/Y       Z/Rz   Rx        Ry  X,Y,Z,Rz,Vx,Vy,Vz
        joypad-generic-hid           X/Y       Z/Rz   Rx        Ry  X,Y,Z,Rz
        p5general-activtor           X/Y       Z/Rz   Rx        Ry  X,Y,Z,Rz
        ibuffalo-snes                X/Y       -      -         -   X,Y
        snk-neogeo-mini              X/Y       Z/Rz   Brake     Accelerator  X,Y,Z,Rz
        joycon-l                     X/Y       Rx/Ry  -         -   X,Y,Rx,Ry";

    public static void Run(HMContext ctx, Action<string, bool, string> check)
    {
        List<string> differ = new(), twice = new(), held = new(), many = new();
        int descriptors = 0;
        foreach (var p in ctx.AllProfiles)
        {
            if (p.GetDescriptorBytes() == null) continue;
            var rb = p.Inner.GetOrBuildReportBuilder();
            descriptors++;
            // A program that sends a pad at rest and one that writes no axes
            // send the same report.
            var helper = rb.BuildReport(HMGamepadStateHelpers.StandardAxes(p));
            var none = rb.BuildReport(null);
            if (!helper.AsSpan().SequenceEqual(none))
                differ.Add($"{p.Id} ({string.Join(" ", rb.AxisFields.Where(kv => Read(helper, kv.Value, rb) != Read(none, kv.Value, rb)).Select(kv => $"{kv.Key} {Read(helper, kv.Value, rb)} and {Read(none, kv.Value, rb)}"))})");
            var named = p.Sticks.SelectMany(s => new[] { s.XAxis, s.YAxis }).Concat(p.Triggers.Select(t => t.Axis)).Where(a => a != HMAxis.None).ToList();
            if (named.Distinct().Count() != named.Count) twice.Add(p.Id);
            // A stick at rest is centered, but for a wheel's clutch.
            foreach (var s in p.Sticks)
                foreach (var a in p.AsWheel() != null ? new[] { s.XAxis } : new[] { s.XAxis, s.YAxis })
                    if (a != HMAxis.None && rb.AxisFields.TryGetValue(a, out var f) && Place(none, f, rb) != 'c') held.Add($"{p.Id} {a}={Read(none, f, rb)}");
        }
        check($"{descriptors} profiles: StandardAxes with its default values gives the report of no axes at all", differ.Count == 0, string.Join("; ", differ));
        check("no axis is listed as two controls", twice.Count == 0, string.Join(" ", twice));
        check("every listed stick and steering wheel rests in the middle", held.Count == 0, string.Join("; ", held));

        foreach (var line in Pinned.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var c = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var p = ctx.GetProfile(c[0]);
            if (p == null) { check($"{c[0]}: in the catalog", false, ""); continue; }
            var rb = p.Inner.GetOrBuildReportBuilder();
            string Stick(int i) => p.Sticks.Count > i ? $"{p.Sticks[i].XAxis}/{p.Sticks[i].YAxis}" : "-";
            string Trigger(int i) => p.Triggers.Count > i ? p.Triggers[i].Axis.ToString() : "-";
            string got = $"{Stick(0)} {Stick(1)} {Trigger(0)} {Trigger(1)}", want = string.Join(' ', c[1..5]);
            check($"{c[0]}: the lists are {want}", got == want && p.Sticks.Count <= 2, $"got {got}, {p.Sticks.Count} sticks");
            var none = rb.BuildReport(null);
            var middle = c[5].Split(',').ToHashSet();
            var wrong = rb.AxisFields.Where(kv => Place(none, kv.Value, rb) != (middle.Contains(kv.Key.ToString()) ? 'c' : 'e')).Select(kv => $"{kv.Key}={Read(none, kv.Value, rb)}").ToList();
            check($"{c[0]}: at rest {c[5]} in the middle and the rest at the low end", wrong.Count == 0 && middle.All(m => rb.AxisFields.Keys.Any(k => k.ToString() == m)), string.Join(" ", wrong));
        }
    }

    /// <summary>'c' in the middle of the field's range, 'e' at its low end,
    /// '-' elsewhere.</summary>
    static char Place(byte[] report, HidReportBuilder.InputField f, HidReportBuilder rb)
    {
        long v = Read(report, f, rb);
        return Math.Abs(2 * v - f.LogicalMin - f.LogicalMax) <= 1 ? 'c' : v == f.LogicalMin ? 'e' : '-';
    }

    static long Read(byte[] report, HidReportBuilder.InputField f, HidReportBuilder rb)
    {
        int bit = f.BitOffset + (rb.InputReportId != 0 ? 8 : 0);
        long v = 0;
        for (int i = 0; i < f.BitSize; i++) if ((report[(bit + i) / 8] & (1 << ((bit + i) % 8))) != 0) v |= 1L << i;
        if (f.LogicalMin < 0 && (v & (1L << (f.BitSize - 1))) != 0) v -= 1L << f.BitSize;
        return v;
    }
}
