using System;
using System.Globalization;
using System.Linq;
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

    /// <summary>Set for a Bluetooth address, twelve lower-case hex digits as
    /// Windows gives them for a pad on Bluetooth Classic (hidbth.sys formats
    /// one with %04x%08x): the byte that counts the controllers, 0 for the
    /// first of the six and 5 for the last. It counts up in hex by the
    /// transport index, as the address in the pad's own answers does, so a
    /// program that reads both gets one address. A pad without such an answer
    /// holds 02484d000000 and counts as a Bluetooth LE device's address does
    /// (<see cref="DeviceProperties.BluetoothAddress"/>).</summary>
    [JsonPropertyName("addressByte")]
    public int? AddressByte { get; set; }

    /// <summary>Where the real device's was read.</summary>
    [JsonPropertyName("source")]
    public string? Source { get; set; }

    /// <summary>What a controller gives, empty for none. An address counts by
    /// the transport index <paramref name="index"/>, and any other serial
    /// number by the identity's <paramref name="variant"/>.</summary>
    internal string For(int index, int variant)
    {
        if (AddressByte is not { } at)
            return (Shared ? Value : UsbDescriptorSet.InstanceSerial(Value, variant)) ?? "";
        byte first = byte.Parse(Value.AsSpan(at * 2, 2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture);
        return $"{Value![..(at * 2)]}{(byte)(first + index):x2}{Value[(at * 2 + 2)..]}";
    }

    internal void Validate(string at)
    {
        if (Value == null)
            throw new ProfileDefectException($"{at}.value", "is missing. A device without a serial number has an empty one.");
        if (Value.Length > MaxLength)
            throw new ProfileDefectException($"{at}.value", $"has {Value.Length} characters, and the UMDF2 driver reads {MaxLength}.");
        foreach (char c in Value)
            if (c is < ' ' or > '~')
                throw new ProfileDefectException($"{at}.value", $"holds U+{(int)c:X4}, which is no printable ASCII character.");
        if (AddressByte is { } counted)
        {
            if (counted is < 0 or > 5)
                throw new ProfileDefectException($"{at}.addressByte", $"is {counted}. An address has the bytes 0 to 5.");
            if (Value.Length != 12 || !Value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f'))
                throw new ProfileDefectException($"{at}.value", $"\"{Value}\" is no address. One is twelve lower-case hex digits.");
            if (Shared)
                throw new ProfileDefectException($"{at}.shared", "is true beside addressByte. Every unit has an address of its own.");
        }
        if (string.IsNullOrWhiteSpace(Source))
            throw new ProfileDefectException($"{at}.source", "is missing. It says where the real device's serial number was read.");
    }
}
