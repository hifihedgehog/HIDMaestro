using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using HIDMaestro.Internal;
using HIDMaestro.Internal.Usbip;

namespace HIDMaestro;

/// <summary>
/// Extract HIDMaestro profiles from physically-connected HID devices.
///
/// <para>Every field of a HIDMaestro profile JSON (id, name, vendor, vid,
/// pid, productString, manufacturerString, type, connection, descriptor,
/// inputReportSize) is recovered from the real device using Windows'
/// user-mode HID APIs. The descriptor is rebuilt from the table Windows'
/// parser made of the device's own, which <c>HidD_GetPreparsedData</c>
/// returns. Report IDs, reports, fields, ranges, usages, units and
/// collections are the device's own, and Windows makes the same table of
/// the rebuilt descriptor, so every program that asks Windows reads the
/// same controller. The bytes can differ, because one layout can be written
/// in more than one way. Windows keeps the length of the longest input,
/// output and feature report alone, so a shorter report that ends in unused
/// bytes gets them from the catalog, and comes without them when the catalog
/// does not know the device.</para>
///
/// <para>The same API is used by three surfaces: the standalone
/// <c>HIDMaestroProfileExtractor</c> GUI, the <c>HIDMaestroTest
/// extract-profile</c> CLI subcommand, and directly by consumers like
/// PadForge that want a "scan for connected devices" flow inside their
/// own UI.</para>
///
/// <para>Does not require admin. Read-only inspection of connected HID
/// devices; no virtual controllers are created and no registry is
/// mutated.</para>
/// </summary>
public static class HMDeviceExtractor
{
    /// <summary>Enumerate every HID-class device currently connected.
    /// Returns one <see cref="HMHidDeviceInfo"/> per HID interface (a
    /// single physical device with multiple top-level collections will
    /// appear multiple times, one per collection: pick the one whose
    /// <see cref="HMHidDeviceInfo.TopLevelUsage"/> matches what you
    /// want to emulate).</summary>
    public static IReadOnlyList<HMHidDeviceInfo> ListDevices()
    {
        var raw = HidDeviceEnumerator.Enumerate();
        var result = new List<HMHidDeviceInfo>(raw.Count);
        foreach (var r in raw)
        {
            result.Add(new HMHidDeviceInfo(
                r.VendorId, r.ProductId, r.VersionNumber,
                r.ProductString, r.ManufacturerString, r.SerialNumberString,
                r.TopLevelUsagePage, r.TopLevelUsage, r.InputReportByteLength,
                r.DevicePath));
        }
        return result;
    }

    /// <summary>Extract a full HIDMaestro profile from a connected device.
    /// The returned <see cref="HMProfile"/> is ready to pass to
    /// <see cref="HMContext.CreateController(HMProfile)"/> (creates a
    /// virtual with identical HID descriptor and identity) or serialize
    /// to JSON via <see cref="ToJson(HMProfile)"/>. A force feedback
    /// device's profile also has the number of effects the device holds and
    /// its memory for them, which its PID Pool report gives.</summary>
    /// <param name="device">Device info from <see cref="ListDevices"/>.</param>
    /// <exception cref="InvalidOperationException">Device disappeared
    /// between enumeration and extraction, or its preparsed data can't
    /// be reconstructed.</exception>
    public static HMProfile Extract(HMHidDeviceInfo device)
    {
        if (device is null) throw new ArgumentNullException(nameof(device));

        // Find the device fresh: the path may still be valid, but this
        // also re-reads the descriptor in case the device reconnected.
        var matches = HidDeviceEnumerator.Enumerate()
            .Where(r => r.DevicePath.Equals(device.DevicePath, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (matches.Count == 0)
            throw new InvalidOperationException($"Device at path '{device.DevicePath}' is no longer connected.");
        var raw = matches[0];
        HidDeviceEnumerator.ReadPidPool(raw);
        return FromDevice(raw, HidDeviceEnumerator.BusOf(raw.DevicePath));
    }

    /// <summary>The profile of a device read from Windows, on the bus its
    /// devnode's parent names. A check gives it a device of its
    /// own.</summary>
    internal static HMProfile FromDevice(HidDeviceEnumerator.RawHidDevice raw, HidDeviceEnumerator.Bus bus)
    {
        if (raw.ReconstructedDescriptor.Length == 0)
            throw new InvalidOperationException(
                "The report descriptor of this device cannot be rebuilt from what Windows " +
                "keeps of it. A capture of the descriptor is needed (Wireshark and USBPcap " +
                "on Windows, or hidraw on Linux).");

        byte[] descriptor = raw.ReconstructedDescriptor;
        foreach (byte[] known in KnownDescriptors(raw.VendorId, raw.ProductId))
        {
            if (HidDescriptorReconstructor.WithUnusedBits(descriptor, known) is not { } whole) continue;
            descriptor = whole;
            break;
        }

        // Infer profile metadata from what the device reports.
        string type = raw.TopLevelUsagePage switch
        {
            0x01 => raw.TopLevelUsage switch
            {
                0x02 => "other",       // Mouse
                0x04 => "joystick",    // Joystick
                0x05 => "gamepad",     // Game Pad
                0x06 => "other",       // Keyboard
                0x08 => "other",       // Multi-axis controller
                _    => "other",
            },
            _ => "other",
        };

        // v2.0.0: the bus comes from the parent devnode's IDs, as hidapi and
        // SDL read it (HidDeviceEnumerator.BusOf). Before, it came from the
        // device path, where a Bluetooth device's HID child shows its
        // parent's {00001124-...} or _Dev_ form. A HIDMaestro Bluetooth
        // controller's child was HID\HIDCLASS\... before 2.4.2, so its
        // extracted profile said usb, took the identity default without the
        // CRC, and gave other answers than the device. From 2.4.2 its path
        // carries the marker on the UMDF2 driver (issue #80), and on USB/IP
        // it is the USB device's, so the parent's IDs stay the source.

        // Slug the ID from the product string or fall back to VID:PID.
        string idSeed = raw.ProductString ?? $"vid{raw.VendorId:x4}pid{raw.ProductId:x4}";
        string id = Slugify(idSeed);
        string name = raw.ProductString ?? $"Device {raw.VendorId:X4}:{raw.ProductId:X4}";
        string vendor = raw.ManufacturerString ?? "Unknown";

        string notes =
            $"Extracted by HMDeviceExtractor on {DateTime.UtcNow:yyyy-MM-dd HH:mm:ss} UTC. " +
            "The descriptor is rebuilt from the table Windows keeps of the device's own. " +
            "It has the same reports, fields and ranges, and its bytes can differ.";

        // Deliberately skip InputReportSize: HidP_GetCaps's ReportByteLength
        // includes a Report ID byte for some no-Report-ID devices on certain
        // Windows builds, producing an off-by-one vs. what the descriptor
        // actually writes. Leaving it null makes the SDK derive the correct
        // value from the rebuilt descriptor at CreateController time,
        // which matches what the device would encode over USB.
        //
        // deviceDescription defaults to the resolved productString. Catalog
        // profiles commonly carry a curated deviceDescription distinct from
        // productString (e.g. F310's "Logitech Gamepad F310" alongside the
        // "Logitech Dual Action" iProduct). On extract there is no curator,
        // so productString is the best available floor: it's what the
        // physical device reports as its own name. Emitting null would
        // leave the Device Manager / joy.cpl identity blank for imported
        // profiles and silently diverge from catalog-authored ones. See
        // issue #7.
        string resolvedProductString = raw.ProductString ?? name;

        var builder = new HMProfileBuilder()
            .Id(id)
            .Name(name)
            .Vendor(vendor)
            .Vid(raw.VendorId)
            .Pid(raw.ProductId)
            .ProductString(resolvedProductString)
            .ManufacturerString(raw.ManufacturerString ?? "")
            .DeviceDescription(resolvedProductString)
            .Type(type)
            .Connection(bus.Connection)
            .BluetoothTransport(bus.BluetoothTransport)
            .BluetoothVendorIdSource(bus.BluetoothVendorIdSource)
            .Descriptor(descriptor)
            .Notes(notes);
        var profile = builder.Build();
        // A force feedback device keeps its own limits. A model that the
        // identity gives brings the device's answers already.
        if (PidPool(raw.PidPoolAnswer, profile.Inner) is { } pool && ResolveDeviceModel(profile).Inner.DeviceModelFrom == null)
            profile = builder.FeatureAnswers(pool).Build();
        // The version tells programs a device apart as well: Chromium reads
        // a DualShock 4 as a Bluetooth one by its 0.
        profile.Inner.VersionNumber = raw.VersionNumber;
        // v2.0.0: the profile names the model its identity gives it, so the
        // JSON it saves to states the device's behavior.
        return ResolveDeviceModel(profile);
    }

    /// <summary>The answer a force feedback device gave for its PID Pool
    /// report, as the profile's <c>featureStubs</c>. Null where the profile
    /// needs none: the device gave no answer or holds no effect, its report
    /// has another length than the five bytes the answer is kept in, or it
    /// said what a controller starts with anyway. The memory and the effects
    /// go no higher than a controller can say.</summary>
    private static string? PidPool(byte[]? answer, ControllerProfile profile)
    {
        var ids = PidReportIdExtractor.Extract(profile.GetDescriptorBytes());
        if (answer is not { Length: >= 5 } || !ids.DeclaresPool || answer[0] != ids.PoolReportId
            || profile.GetOrBuildReportMap().Find(HidReportKind.Feature, ids.PoolReportId) is not { FrameBytes: 5 }) return null;
        int ram = Math.Min(answer[1] | answer[2] << 8, SharedMemoryIO.PID_MAX_RAM);
        int effects = Math.Min((int)answer[3], ids.EffectNumbers);
        bool managed = (answer[4] & 1) != 0, shared = (answer[4] & 2) != 0;
        if (ram == 0 || effects == 0) return null;
        if (ram == SharedMemoryIO.PID_MAX_RAM && effects == ids.EffectNumbers && managed && shared) return null;
        return FeatureStubTable.PidPoolAnswer(ids.PoolReportId, (ushort)ram, (byte)effects, managed, shared);
    }

    /// <summary>The descriptors the catalog holds for these IDs, those of a
    /// composite device's other HID interfaces included.</summary>
    private static IEnumerable<byte[]> KnownDescriptors(ushort vendorId, ushort productId)
    {
        foreach (var p in ProfileDatabase.LoadEmbedded().All)
        {
            if (p.VendorId != vendorId || p.ProductId != productId) continue;
            if (p.GetDescriptorBytes() is { } own) yield return own;
            if (p.UsbConfiguration is not { } usb) continue;
            foreach (var alternate in usb.Interfaces.SelectMany(i => i.AltSettings))
                if (alternate.ReportDescriptor is { Length: > 0 } hex) yield return Convert.FromHexString(hex);
        }
    }

    /// <summary>v2.0.0: a profile that states the device model its identity
    /// gives it. For a profile with no device-model keys of its own, no
    /// <c>deviceModelFrom</c> and no <c>deviceModel: "none"</c>, whose
    /// identity default gives it a model, this returns a new profile that
    /// names that model in <c>deviceModelFrom</c>, with its notes naming
    /// the entry. Any other profile comes back as the same instance: this
    /// never overwrites a model a profile carries or names. A stored profile
    /// needs neither call to keep its behavior, since its identity default
    /// applies at every load.</summary>
    public static HMProfile ResolveDeviceModel(HMProfile profile)
    {
        if (profile is null) throw new ArgumentNullException(nameof(profile));
        var inner = profile.Inner;
        if (inner.StatesItsModel) return profile;
        var r = inner.Resolved;
        if (r.IdentityModel == null || !r.Sources.Values.Any(s => s.StartsWith("identity:", StringComparison.Ordinal)))
            return profile;
        var copy = inner.Clone();
        copy.DeviceModelFrom = r.IdentityModel;
        string note = $"Device model: {r.IdentityModel}, from the identity default {r.IdentityEntry!.Substring("identity:".Length)}.";
        copy.Notes = string.IsNullOrEmpty(copy.Notes) ? note : copy.Notes + " " + note;
        // The registry the profile took its identity default under, which
        // holds the model the default names.
        copy.Registry = inner.Registry ?? ModelRegistry.Catalog;
        copy.ResolvedCache = ModelRegistry.Resolve(copy, copy.Registry, outsideCatalog: true);
        return new HMProfile(copy);
    }

    /// <summary>Convenience wrapper: find a connected device by VID:PID
    /// and extract its profile. If multiple devices share the VID:PID
    /// (e.g. two of the same controller plugged in), returns the first
    /// HID interface found. Throws if no match.</summary>
    public static HMProfile ExtractByVidPid(ushort vid, ushort pid)
    {
        var devices = ListDevices();
        var match = devices.FirstOrDefault(d => d.VendorId == vid && d.ProductId == pid);
        if (match is null)
            throw new InvalidOperationException($"No connected HID device with VID_{vid:X4}&PID_{pid:X4}.");
        return Extract(match);
    }

    /// <summary>Serialize an <see cref="HMProfile"/> to the JSON format
    /// used by the shipped profile catalog. The output can be saved to
    /// <c>profiles/&lt;vendor&gt;/&lt;slug&gt;.json</c> and picked up by
    /// <see cref="HMContext.LoadProfilesFromDirectory"/> on next load.</summary>
    public static string ToJson(HMProfile profile)
    {
        if (profile is null) throw new ArgumentNullException(nameof(profile));

        var sb = new StringBuilder(2048);
        sb.Append('{').Append('\n');
        AppendField(sb, "id", profile.Id);
        AppendField(sb, "name", profile.Name);
        AppendField(sb, "vendor", profile.Vendor);
        AppendField(sb, "vid", $"0x{profile.VendorId:X4}");
        AppendField(sb, "pid", $"0x{profile.ProductId:X4}");
        if (profile.Inner.VersionNumber is { } version)
            AppendRawField(sb, "versionNumber", version.ToString(System.Globalization.CultureInfo.InvariantCulture));
        AppendField(sb, "productString", profile.ProductString);
        AppendField(sb, "manufacturerString", profile.Inner.ManufacturerString ?? "");
        AppendField(sb, "deviceDescription", profile.Inner.DeviceDescription);
        if (profile.Inner.HidDeviceDescription != null)
            AppendField(sb, "hidDeviceDescription", profile.Inner.HidDeviceDescription);
        if (profile.Inner.JoystickName != null)
            AppendField(sb, "joystickName", profile.Inner.JoystickName);
        if (profile.Inner.HidPid != null)
            AppendField(sb, "hidPid", $"0x{profile.Inner.HidProductId:X4}");
        if (profile.Inner.HidVersionNumber is { } hidVersion)
            AppendRawField(sb, "hidVersionNumber", hidVersion.ToString(System.Globalization.CultureInfo.InvariantCulture));
        if (profile.Inner.HidProductString != null)
            AppendField(sb, "hidProductString", profile.Inner.HidProductString);
        AppendField(sb, "type", profile.Type);
        AppendField(sb, "connection", profile.Connection);
        if (profile.Inner.BluetoothTransport != null)
            AppendField(sb, "bluetoothTransport", profile.Inner.BluetoothTransport);
        if (profile.Inner.BluetoothVendorIdSource != null)
            AppendField(sb, "bluetoothVendorIdSource", profile.Inner.BluetoothVendorIdSource);
        AppendField(sb, "descriptor", profile.Inner.Descriptor);
        AppendRawField(sb, "inputReportSize", profile.InputReportSize > 0 ? profile.InputReportSize.ToString() : "null");
        if (profile.Inner.DeviceModelFrom != null)
            AppendField(sb, "deviceModelFrom", profile.Inner.DeviceModelFrom);
        if (profile.Inner.DeviceModel != null)
            AppendField(sb, "deviceModel", profile.Inner.DeviceModel);
        // The pool a force feedback device answered with.
        if (FeatureStubTable.PidPoolAnswer(profile.Inner) is { } pool)
            AppendRawField(sb, "featureStubs", pool);
        AppendField(sb, "notes", profile.Inner.Notes, trailingComma: false);
        sb.Append('}').Append('\n');
        return sb.ToString();
    }

    // ── Helpers ─────────────────────────────────────────────────

    private static void AppendField(StringBuilder sb, string key, string? value, bool trailingComma = true)
    {
        sb.Append("  \"").Append(key).Append("\": ");
        if (value is null) sb.Append("null");
        else
        {
            sb.Append('"');
            foreach (char ch in value)
            {
                switch (ch)
                {
                    case '\\': sb.Append("\\\\"); break;
                    case '"':  sb.Append("\\\""); break;
                    case '\b': sb.Append("\\b");  break;
                    case '\f': sb.Append("\\f");  break;
                    case '\n': sb.Append("\\n");  break;
                    case '\r': sb.Append("\\r");  break;
                    case '\t': sb.Append("\\t");  break;
                    default:
                        if (ch < 0x20) sb.Append($"\\u{(int)ch:X4}");
                        else sb.Append(ch);
                        break;
                }
            }
            sb.Append('"');
        }
        if (trailingComma) sb.Append(',');
        sb.Append('\n');
    }

    private static void AppendRawField(StringBuilder sb, string key, string rawValue, bool trailingComma = true)
    {
        sb.Append("  \"").Append(key).Append("\": ").Append(rawValue);
        if (trailingComma) sb.Append(',');
        sb.Append('\n');
    }

    private static string Slugify(string input)
    {
        var sb = new StringBuilder(input.Length);
        bool lastWasDash = false;
        foreach (char ch in input.ToLowerInvariant())
        {
            if ((ch >= 'a' && ch <= 'z') || (ch >= '0' && ch <= '9'))
            {
                sb.Append(ch);
                lastWasDash = false;
            }
            else if (!lastWasDash && sb.Length > 0)
            {
                sb.Append('-');
                lastWasDash = true;
            }
        }
        string s = sb.ToString().TrimEnd('-');
        return string.IsNullOrEmpty(s) ? "device" : s;
    }
}
