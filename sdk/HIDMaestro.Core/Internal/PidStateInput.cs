using System;

namespace HIDMaestro.Internal;

/// <summary>The PID State report of a descriptor that declares it as an input
/// report: its ID, its length, and where each item that
/// <see cref="HMController.PublishPidState"/> publishes lies in it. DirectInput
/// finds each item by its usage (Wine, dlls/dinput/joystick_hid.c,
/// read_device_state), and devices order them as they like: the SideWinder
/// Force Feedback 2 sends five flags, then Effect Playing below a seven-bit
/// index. The driver's BuildPidStateLayout and ComposePidState do the same
/// for the UMDF2 device.</summary>
internal sealed class PidStateInput
{
    // On the PID page (0x0F): the effect block index, then the flags of
    // PidStateFlags from bit 0 up (driver.c, k_pidStateUsages).
    private static ReadOnlySpan<byte> Usages => new byte[]
    {
        0x22,   // Effect Block Index
        0x9F,   // Device Paused
        0xA0,   // Actuators Enabled
        0xA4,   // Safety Switch
        0xA5,   // Actuator Override Switch
        0xA6,   // Actuator Power
        0x94,   // Effect Playing
    };

    private readonly (HidField Field, int Element)?[] _items = new (HidField, int)?[Usages.Length];

    // The report holds the state and nothing else of the device's.
    private bool _alone = true;

    public byte ReportId { get; private init; }

    /// <summary>The report's length, the ID byte included.</summary>
    public int FrameBytes { get; private init; }

    /// <summary>The first input report that holds one of the items, since
    /// PID 1.0 has one input report. Null when no numbered input report
    /// holds any.</summary>
    public static PidStateInput? Find(HidReportMap map)
    {
        foreach (var report in map.Reports)
        {
            if (report.Kind != HidReportKind.Input || report.ReportId == 0) continue;
            var found = new PidStateInput { ReportId = report.ReportId, FrameBytes = report.FrameBytes };
            bool any = false;
            foreach (var f in report.Fields)
            {
                if (f.Constant) continue;
                if (!f.Variable || f.Usages.Length == 0 || f.BitSize is < 1 or > 32) { found._alone = false; continue; }
                for (int e = 0; e < f.Count && e < 256; e++)
                {
                    uint usage = f.UsageAt(e);
                    if (usage >> 16 != 0x0F) found._alone = false;
                    int item = usage >> 16 == 0x0F ? Usages.IndexOf((byte)usage) : -1;
                    if (item < 0 || (usage & 0xFF00) != 0 || found._items[item] != null) continue;
                    found._items[item] = (f, e);
                    any = true;
                }
            }
            if (any) return found;
        }
        return null;
    }

    /// <summary>Whether the device can send the report by itself with this
    /// effect number. Not where the state shares its report with the
    /// controls, whose place in it would read as a stick in a corner. Nor
    /// with number 0, no effect, where the descriptor counts 0 as an effect's
    /// number: Windows would take it for an effect the game never made. PID
    /// 1.0 and the devices that send the report count from 1.</summary>
    public bool CanSend(byte effectBlockIndex) =>
        _alone && (effectBlockIndex != 0 || _items[0] is not { } number || number.Field.LogicalMin > 0);

    /// <summary>Whether two input reports are both this one and name the same
    /// effect.</summary>
    public bool SameEffect(byte[] a, byte[] b) =>
        a.Length == FrameBytes && b.Length == FrameBytes && a[0] == ReportId && b[0] == ReportId
        && (_items[0] is not { } n
            || HidReportMap.ReadData(a.AsSpan(1), n.Field, n.Element) == HidReportMap.ReadData(b.AsSpan(1), n.Field, n.Element));

    /// <summary>The report with this state in it. A flag the descriptor has
    /// no item for is left out.</summary>
    public byte[] Compose(byte effectBlockIndex, byte flags)
    {
        var frame = new byte[FrameBytes];
        frame[0] = ReportId;
        for (int i = 0; i < _items.Length; i++)
            if (_items[i] is { } at)
                HidReportMap.Write(frame, at.Field, at.Element, i == 0 ? effectBlockIndex : (flags >> (i - 1)) & 1);
        return frame;
    }
}
