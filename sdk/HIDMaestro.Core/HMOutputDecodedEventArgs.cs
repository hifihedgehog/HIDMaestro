using System;
using System.Collections.Generic;

namespace HIDMaestro;

/// <summary>v1.3.5: payload for the <see cref="HMController.OutputDecoded"/>
/// event. Surfaces an inbound vendor-blob output report's parsed-field values
/// (named per the profile's <c>extendedOutputReport</c> spec) plus the raw
/// bytes and the CRC verification result.</summary>
public sealed class HMOutputDecodedEventArgs : EventArgs
{
    /// <summary>The HID report ID (byte 0 of the on-wire packet). Matches
    /// the profile's <c>extendedOutputReport.reportId</c>.</summary>
    public byte ReportId { get; init; }

    /// <summary>Parsed field values keyed by the <c>semantic</c> name from
    /// the profile JSON's <c>extendedOutputReport.fields</c>. Field types
    /// map to runtime types like this:
    /// <list type="bullet">
    /// <item><description><c>uint8</c> / <c>uint8-rolling</c> → <c>byte</c></description></item>
    /// <item><description><c>uint8-axis</c> / <c>uint8-trigger</c> → <c>float</c></description></item>
    /// <item><description><c>rgb24</c> → <c>byte[3]</c> (R, G, B)</description></item>
    /// <item><description><c>bytes-passthrough</c> → <c>byte[]</c> (length per declared range)</description></item>
    /// <item><description><c>button-mask</c> → <c>List&lt;string&gt;</c> of pressed-button names</description></item>
    /// </list>
    ///
    /// <para>Every declared field is here, also one the report does not set.
    /// The report's own flag bytes say which ones it sets, and the others
    /// hold 0. DualShock 4: <c>validFlag0</c> 0x01 sets the motors, 0x02 the
    /// light bar. DualSense: <c>validFlag0</c> 0x01 or 0x02, or
    /// <c>validFlag2</c> 0x04, sets the motors, and <c>validFlag1</c> 0x04 the
    /// light bar. A DualSense report with none of its motor flags stops a
    /// rumble.</para></summary>
    public IReadOnlyDictionary<string, object> Fields { get; init; } = null!;

    /// <summary>Raw bytes of the report including the report ID at byte 0.
    /// Provided for consumers that want both the parsed view and the raw
    /// bytes (e.g. forwarding to a real device unchanged).</summary>
    public ReadOnlyMemory<byte> RawBytes { get; init; }

    /// <summary>False when the SDK compared the report's CRC32 footer with
    /// the CRC over its declared scope and they differ. True otherwise:
    /// when they match, when the spec declares no <c>crc32-le</c> field, and
    /// when the footer lies past the bytes that arrived (see
    /// <see cref="CrcChecked"/>). Consumers can choose whether to act on a
    /// CRC failure (safety) or continue regardless (diagnostic / lossy
    /// environment).</summary>
    public bool CrcValid { get; init; } = true;

    /// <summary>2.4.2: true when the report carried its CRC32 footer and the
    /// SDK compared it, so <see cref="CrcValid"/> is the comparison's result.
    /// False when the spec declares no <c>crc32-le</c> field and when the
    /// footer lies past the bytes that arrived: the driver keeps 256 data
    /// bytes of an output report, so a DualSense's Bluetooth reports 0x34 to
    /// 0x39 arrive without theirs. A report decodes only when the bytes its
    /// fields read arrived whole.</summary>
    public bool CrcChecked { get; init; }
}
