using System;

namespace HIDMaestro.Internal;

/// <summary>Windows.Gaming.Input's rumble for a pad it reads on the XUSB
/// companion (<see cref="PresentationPlan.WgiOnCompanion"/>), turned into the
/// HID output report xinputhid writes for the same request. XInput's rumble
/// reaches the pad through xinputhid, so the pad gets one form of rumble from
/// every program.
///
/// <para>The rule is xinputhid.sys 10.0.26100.9974's
/// (DispatchSetGamepadState, _SendVibrationMessage, ByteToPercent). The
/// report is the output report of the Physical Interface page with the
/// usages below, found in the profile's descriptor. xinputhid runs all four
/// motors in every report.</para></summary>
internal sealed class XinputhidRumble
{
    const uint PhysicalInterface = 0x000F0000;
    const ushort Duration = 0x50, Magnitude = 0x70, LoopCount = 0x7C, EnableActuators = 0x97, StartDelay = 0xA7;

    readonly HidField _enable, _magnitude, _duration, _delay, _loops;
    readonly byte[] _frame;

    XinputhidRumble(HidReportLayout report, HidField enable, HidField magnitude, HidField duration, HidField delay, HidField loops)
    {
        (_enable, _magnitude, _duration, _delay, _loops) = (enable, magnitude, duration, delay, loops);
        _frame = new byte[report.FrameBytes];
        _frame[0] = report.ReportId;
    }

    /// <summary>The conversion for the first output report that has the five
    /// usages, or null when the descriptor has none.</summary>
    public static XinputhidRumble? For(HidReportMap map)
    {
        foreach (var report in map.Reports)
        {
            if (report.Kind != HidReportKind.Output) continue;
            HidField? Of(ushort usage, int count) =>
                report.Fields.Find(f => !f.Constant && f.Count == count && f.IndexOf(PhysicalInterface | usage) == 0);
            if (Of(EnableActuators, 1) is { } enable && Of(Magnitude, 4) is { } magnitude && Of(Duration, 1) is { } duration
                && Of(StartDelay, 1) is { } delay && Of(LoopCount, 1) is { } loops)
                return new XinputhidRumble(report, enable, magnitude, duration, delay, loops);
        }
        return null;
    }

    /// <summary>Gives the packet the driver makes of the report for a
    /// SET_STATE request, its first byte as the ID and the rest as
    /// <paramref name="data"/>, and returns the rest's length, or 0 for a
    /// request that sets no motor. A report without an ID gives the first of
    /// its data bytes there, as the driver does (driver.c,
    /// IOCTL_HID_WRITE_REPORT). Byte 4 of a
    /// request says what it sets, with bit 1 for the motors: bytes 2 and 3
    /// are the left and right one. In a request of nine bytes with 1 in
    /// bytes 5 and 6, bytes 7 and 8 are the left and right trigger's.</summary>
    public int Convert(ReadOnlySpan<byte> request, Span<byte> data, out byte reportId)
    {
        reportId = 0;
        if (request.Length < 5 || (request[4] & 2) == 0) return 0;
        bool triggers = request.Length >= 9 && request[5] == 1 && request[6] == 1;
        HidReportMap.Write(_frame, _enable, 0, 0x0F);
        HidReportMap.Write(_frame, _magnitude, 0, triggers ? Percent(request[7]) : 0);
        HidReportMap.Write(_frame, _magnitude, 1, triggers ? Percent(request[8]) : 0);
        HidReportMap.Write(_frame, _magnitude, 2, Percent(request[2]));
        HidReportMap.Write(_frame, _magnitude, 3, Percent(request[3]));
        HidReportMap.Write(_frame, _duration, 0, 0xFF);
        HidReportMap.Write(_frame, _delay, 0, 0);
        HidReportMap.Write(_frame, _loops, 0, 0xEB);
        reportId = _frame[0];
        _frame.AsSpan(1).CopyTo(data);
        return _frame.Length - 1;
    }

    static int Percent(byte strength) => strength * 100 / 255;
}
