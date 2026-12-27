namespace HIDMaestro.Internal;

/// <summary>What xinputhid, Windows' Xbox driver, reads from the HID device
/// it sits on: the layout Windows' GIP driver gives a wired Xbox One or
/// Series pad's.
///
/// <para>xinputhid finds each field by its usage and takes the number in it
/// as it stands, whatever range the descriptor declares. The sticks are the
/// 16 bits of X, Y, Rx and Ry, the triggers the low 10 bits of Z and Rz, and
/// the D-pad a hat that counts from 1 at north with 0 at rest. A descriptor
/// with another layout is read wrongly: a trigger on Rx holds the right
/// stick in a corner, and a hat that counts from 0 is one direction off and
/// pressed at rest. HID programs see none of it, since xinputhid shows them
/// a report format of its own.</para></summary>
internal static class XinputhidLayout
{
    /// <summary>The descriptor for a profile that names no pad with one that
    /// reads: Windows' own for an Xbox One pad, 17 bytes a report with no
    /// report ID, and an 8-byte output report, xinputhid's rumble.</summary>
    internal const string Descriptor = 
        "05010905a101a10009300931150027ffff0000950275108102c0a10009330934150027ffff0000950275108102c005010932" +
        "150026ff039501750a81021500250075069501810305010935150026ff039501750a81021500250075069501810305091901" +
        "290a950a750181021500250075069501810305010939150125083500463b0166140075049501814275049501150025003500" +
        "450065008103a102050f0997150025017504950191021500250091030970150025647508950491020950660110550e26ff00" +
        "9501910209a7910265005500097c9102c005010980a10009851500250195017501810215002500750795018103c005060920" +
        "150026ff00750895018102c0";

    /// <summary>Whether xinputhid reads both sticks, both triggers, the
    /// D-pad and ten buttons from <paramref name="layout"/>.</summary>
    internal static bool Reads(HidReportBuilder layout)
    {
        bool Field(HMAxis axis, int max) =>
            layout.AxisFields.TryGetValue(axis, out var f) && f is { LogicalMin: 0 } && f.LogicalMax == max;
        return Field(HMAxis.X, 65535) && Field(HMAxis.Y, 65535) && Field(HMAxis.Rx, 65535) && Field(HMAxis.Ry, 65535)
            && Field(HMAxis.Z, 1023) && Field(HMAxis.Rz, 1023)
            && layout.HatSwitch is { LogicalMin: 1, LogicalMax: 8 } && layout.Buttons.Count >= 10;
    }
}
