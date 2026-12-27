// rest: what a descriptor-path field carries when the consumer writes no
// value for it, on catalog profiles, through the profile's own report
// builder. A stick rests at its center, as a real stick at rest reads near
// its center (design note, defects table). Every other axis rests as
// before: a signed one at its center, an unsigned one at its minimum.
using System;
using System.Collections.Generic;
using System.Linq;
using HIDMaestro;
using HIDMaestro.Internal;

internal static class Rest
{
    /// <summary>A fresh copy of a catalog profile, through its own JSON, so
    /// a field set here reaches no other check.</summary>
    static ControllerProfile Copy(ControllerProfile p) =>
        System.Text.Json.JsonSerializer.Deserialize(System.Text.Json.JsonSerializer.Serialize(p, HMJsonContext.Default.ControllerProfile),
            HMJsonContext.Default.ControllerProfile)!;

    public static int Run()
    {
        var db = ProfileDatabase.LoadEmbedded().All.ToDictionary(p => p.Id, StringComparer.Ordinal);
        int fail = 0;
        void Expect(string id, HMAxis axis, int want, string why)
        {
            var b = db[id].GetOrBuildReportBuilder();
            var f = b.AxisFields[axis];
            var report = new byte[b.InputReportByteSize];
            b.BuildReportInto(report, new Dictionary<HMAxis, float>());
            int off = f.BitOffset + (b.InputReportId != 0 ? 8 : 0);
            long raw = 0;
            for (int i = 0; i < f.BitSize; i++)
                if (((report[(off + i) >> 3] >> ((off + i) & 7)) & 1) != 0) raw |= 1L << i;
            if (f.LogicalMin < 0 && (raw & (1L << (f.BitSize - 1))) != 0) raw -= 1L << f.BitSize;
            bool ok = raw == want;
            if (!ok) fail++;
            Console.WriteLine($"  [{(ok ? "PASS" : "FAIL")}] {id} {axis} ({f.LogicalMin}..{f.LogicalMax}) unwritten rests at {raw}, expected {want}: {why}");
        }
        Console.WriteLine("rest: descriptor-path fields with no value written");
        foreach (var a in new[] { HMAxis.X, HMAxis.Y, HMAxis.Z, HMAxis.Rz })
            Expect("amazon-luna-usb", a, 0x7F, "a stick rests at 0.5, which axisCenters puts at 0x7F, where SDL's Luna driver reads zero");
        foreach (var a in new[] { HMAxis.X, HMAxis.Y, HMAxis.Z, HMAxis.Rz })
            Expect("amazon-luna-ble", a, 0x7FFF, "a 16-bit stick rests at its axisCenters value, high byte 0x7F");
        foreach (var a in new[] { HMAxis.X, HMAxis.Y, HMAxis.Z, HMAxis.Rz })
            Expect("dualshock-4-v2", a, 128, "a 0..255 stick its layout names rests at 0.5");
        Expect("dualshock-4-v2", HMAxis.Rx, 0, "an unsigned trigger rests at its minimum");
        Expect("xbox-one-s", HMAxis.X, 32768, "a 0..65535 stick rests at 0.5");
        Expect("sidewinder-force-feedback-2", HMAxis.Rz, 0, "a signed twist rests at its center, as before");
        Expect("steelseries-srws1", HMAxis.Steering, 0, "a signed wheel rests at its center, as before");
        Expect("logitech-g29", HMAxis.Rz, 255, "a brake that counts down rests at its field's high end");
        Expect("thrustmaster-t150", HMAxis.Slider, 1023, "a 10-bit clutch that counts down rests at its field's high end");
        Expect("logitech-g-pro-ps", HMAxis.Ry, 0, "a brake that counts up rests at its field's low end");
        // A center the profile cannot have is refused when its report
        // builder is made, which a create does first.
        foreach (var (centers, why) in new (Dictionary<string, int>, string)[]
        {
            (new() { ["Q"] = 127 }, "an axis name the SDK does not know"),
            (new() { ["48"] = 127 }, "a number in place of a name"),
            (new() { ["X"] = 256 }, "a center outside 0..255"),
            (new() { ["Slider"] = 127 }, "an axis the descriptor lacks"),
        })
        {
            var p = Copy(db["amazon-luna-usb"]);
            p.AxisCenters = centers;
            string? refused = null;
            try { p.GetOrBuildReportBuilder(); }
            catch (InvalidOperationException e) { refused = e.Message; }
            bool ok = refused != null && refused.Contains("amazon-luna-usb", StringComparison.Ordinal) && (refused.Contains("axisCenters.", StringComparison.Ordinal) || refused.Contains("axisCenters['", StringComparison.Ordinal));
            if (!ok) fail++;
            Console.WriteLine($"  [{(ok ? "PASS" : "FAIL")}] {why} is refused: {refused ?? "accepted"}");
        }
        // Each entry of axesThatCountDown and vendorBytes that does not fit
        // the descriptor is refused the same way, by its place in the list.
        VendorByteSpec At(int place, int? bits = null, int? value = null, string? axis = null, params int[] values) =>
            new() { Byte = place, Bits = bits, Value = value, Axis = axis, Values = values.Length == 0 ? null : values.ToList() };
        foreach (var (down, bytes, where, why) in new (List<string>?, List<VendorByteSpec>?, string, string)[]
        {
            (new() { "Z", "Q" }, null, "axesThatCountDown[1]", "a turned axis by a name the SDK does not know"),
            (new() { "50" }, null, "axesThatCountDown[0]", "a number in place of a turned axis"),
            (new() { "Z", "z" }, null, "axesThatCountDown[1]", "an axis turned twice"),
            (new() { "Slider" }, null, "axesThatCountDown[0]", "a turned axis the descriptor lacks"),
            (null, new() { new() { Value = 1 } }, "vendorBytes[0].byte", "an entry with no byte"),
            (null, new() { At(12, value: 1) }, "vendorBytes[0].byte 12", "a byte past the report"),
            (null, new() { At(-1, value: 1) }, "vendorBytes[0].byte -1", "a byte before the report"),
            (null, new() { At(11, 16, 1) }, "vendorBytes[0].byte 11", "a 16-bit value half past the report"),
            (null, new() { At(9, 12, 1) }, "vendorBytes[0].bits 12", "a width that is neither 8 nor 16"),
            (null, new() { At(9) }, "vendorBytes[0].value", "a constant with no value"),
            (null, new() { At(9, value: 256) }, "vendorBytes[0].value", "a constant that does not fit its byte"),
            (null, new() { At(9, value: 1), At(9, axis: "Q", values: new[] { 0, 255 }) }, "vendorBytes[1].axis", "an entry that follows an axis by a name the SDK does not know"),
            (null, new() { At(9, axis: "Slider", values: new[] { 0, 255 }) }, "vendorBytes[0].axis", "an entry that follows an axis the descriptor lacks"),
            (null, new() { At(9, axis: "Z", values: new[] { 255 }) }, "vendorBytes[0].values", "one value for an axis"),
            (null, new() { At(9, axis: "Z", values: new[] { 0, 256 }) }, "vendorBytes[0].values", "an axis value that does not fit its byte"),
            (null, new() { At(9, value: 1, axis: "Z", values: new[] { 0, 255 }) }, "vendorBytes[0].value", "a constant beside an axis"),
            (null, new() { At(9, values: new[] { 0, 255 }) }, "vendorBytes[0].values", "values with no axis"),
            (null, new() { At(7, axis: "Z", values: new[] { 0, 255 }) }, "vendorBytes[0].byte 7", "an axis entry on the byte of a declared field"),
        })
        {
            var p = Copy(db["logitech-g29"]);
            if (down != null) p.AxesThatCountDown = down;
            if (bytes != null) p.VendorBytes = bytes;
            string? refused = null;
            try { p.GetOrBuildReportBuilder(); }
            catch (InvalidOperationException e) { refused = e.Message; }
            bool ok = refused != null && refused.Contains("logitech-g29", StringComparison.Ordinal) && refused.Contains(where, StringComparison.Ordinal);
            if (!ok) fail++;
            Console.WriteLine($"  [{(ok ? "PASS" : "FAIL")}] {why} is refused at {where}: {refused ?? "accepted"}");
        }
        // A constant leaves the bits of a declared field that shares its
        // byte alone: button 21 of the Driving Force GT in byte 3.
        {
            var b = db["logitech-driving-force-gt"].GetOrBuildReportBuilder();
            var up = b.BuildReport(null);
            var held = b.BuildReport(null, 0, 1u << 20);
            bool ok = up[3] == 0x5E && held[3] == 0x5F;
            if (!ok) fail++;
            Console.WriteLine($"  [{(ok ? "PASS" : "FAIL")}] logitech-driving-force-gt byte 3 is {up[3]:X2} and {held[3]:X2} with button 21, expected 5E and 5F");
        }
        // Every raw value of every turned axis comes back when a program
        // writes 1 - raw / range, what a program that reads the real device
        // has for it.
        int turned = 0, lost = 0;
        foreach (var p in db.Values.Where(p => p.AxesThatCountDown is { Count: > 0 }))
        {
            var b = p.GetOrBuildReportBuilder();
            var report = new byte[b.InputReportByteSize];
            foreach (var axis in p.CountDownAxes())
            {
                var f = b.AxisFields[axis];
                int off = f.BitOffset + (b.InputReportId != 0 ? 8 : 0), span = f.LogicalMax - f.LogicalMin;
                turned++;
                for (int raw = 0; raw <= span; raw++)
                {
                    b.BuildReportInto(report, new Dictionary<HMAxis, float> { [axis] = (float)(1.0 - (double)raw / span) });
                    long got = 0;
                    for (int i = 0; i < f.BitSize; i++)
                        if (((report[(off + i) >> 3] >> ((off + i) & 7)) & 1) != 0) got |= 1L << i;
                    if (got != raw) lost++;
                }
            }
        }
        if (lost > 0 || turned == 0) fail++;
        Console.WriteLine($"  [{(lost == 0 && turned > 0 ? "PASS" : "FAIL")}] every raw value of the {turned} axes that count down comes back, {lost} lost");
        Console.WriteLine(fail == 0 ? "rest: PASS" : $"rest: FAIL, {fail} field(s)");
        return fail;
    }
}
