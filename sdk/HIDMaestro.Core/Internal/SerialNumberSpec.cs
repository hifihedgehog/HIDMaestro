using System.Text.Json.Serialization;
using HIDMaestro.Internal.Usbip;

namespace HIDMaestro.Internal;

/// <summary>A profile's <c>serialNumber</c>: what a real device of the kind
/// gives a program that asks for its serial number
/// (HidD_GetSerialNumberString). A profile without the key gives one of
/// HIDMaestro's own.</summary>
public sealed class SerialNumberSpec
{
    /// <summary>The longest one the UMDF2 driver reads: its buffer holds 64
    /// characters, this one, its null and a null of its own (driver.c
    /// ReadConfigFromRegistry).</summary>
    internal const int MaxLength = 62;

    /// <summary>The serial number of one unit, or empty for a device that has
    /// none: the request then fails, as on the real one.</summary>
    [JsonPropertyName("value")]
    public string? Value { get; set; }

    /// <summary>True when every unit gives this same one. Otherwise a
    /// further controller gives the next in the same format
    /// (<see cref="UsbDescriptorSet.InstanceSerial"/>).</summary>
    [JsonPropertyName("shared")]
    public bool Shared { get; set; }

    /// <summary>Where the real device's was read.</summary>
    [JsonPropertyName("source")]
    public string? Source { get; set; }

    /// <summary>What controller <paramref name="variant"/> gives, empty for
    /// none.</summary>
    internal string For(int variant) =>
        (Shared ? Value : UsbDescriptorSet.InstanceSerial(Value, variant)) ?? "";

    internal void Validate(string at)
    {
        if (Value == null)
            throw new ProfileDefectException($"{at}.value", "is missing. A device without a serial number has an empty one.");
        if (Value.Length > MaxLength)
            throw new ProfileDefectException($"{at}.value", $"has {Value.Length} characters, and the UMDF2 driver reads {MaxLength}.");
        foreach (char c in Value)
            if (c is < ' ' or > '~')
                throw new ProfileDefectException($"{at}.value", $"holds U+{(int)c:X4}, which is no printable ASCII character.");
        if (string.IsNullOrWhiteSpace(Source))
            throw new ProfileDefectException($"{at}.source", "is missing. It says where the real device's serial number was read.");
    }
}
