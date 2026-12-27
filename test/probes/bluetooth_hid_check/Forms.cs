// What a presented form takes over from its profile, and what a raw frame
// changes in what the next state sends. Offline: the forms are profiles, and
// each controller runs on memory of this probe's own, with no section, event
// or driver.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json.Serialization;

using HIDMaestro;
using HIDMaestro.Internal;
using HIDMaestro.Internal.Usbip;

internal static partial class Program
{
    const BindingFlags Instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    const BindingFlags Static = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    // Every key of a profile is in one of these four lists. The first
    // describes the descriptor's reports, so no form has one of them. The
    // second is what a form has in their place.
    static readonly string[] DescribesReports =
    {
        "inputReportSize", "dataReportId", "layout", "triggerButtons", "triggerMode", "axisCenters", "axesThatCountDown",
        "inputDefaults", "vendorBytes", "sdlMapping", "extendedReport", "extendedOutputReport", "sixaxisCompatible",
        "featureStubs", "valueSources", "nativeDescriptor", "usbConfiguration", "protocol", "stateBlock", "inputReports",
        "liveFeatureReports",
    };
    static readonly string[] FormHasItsOwn = { "descriptor", "buttonMap", "axisMap" };
    static readonly string[] Presentation =
    {
        "versionNumber", "productString", "driverMode", "driverPid", "hidPid", "hidVersionNumber", "hidProductString",
        "xinput", "gip", "bluetoothHid",
    };
    static readonly string[] StaysWithTheProfile =
    {
        "id", "name", "vendor", "vid", "pid", "serialString", "serialNumber", "configurationString", "manufacturerString", "type",
        "connection", "bluetoothTransport", "bluetoothVendorIdSource", "deviceDescription", "hidDeviceDescription", "joystickName",
        "replacesJoystickNames", "notes", "backend", "stream", "deviceModelFrom", "deviceModel",
    };

    static Dictionary<string, PropertyInfo> ProfileKeys() => typeof(ControllerProfile).GetProperties(Instance)
        .Select(p => (Key: p.GetCustomAttribute<JsonPropertyNameAttribute>()?.Name, Property: p))
        .Where(k => k.Key != null).ToDictionary(k => k.Key!, k => k.Property);

    /// <summary>A profile a program wrote itself, with a descriptor xinputhid
    /// cannot read: 8-bit sticks and triggers and a hat from 0. With
    /// <paramref name="pad"/> it has that pad's bluetoothHid block, without
    /// one it is a wired pad that names xinputhid.</summary>
    static (ControllerProfile? Profile, string Issues) OwnProfile(HMContext ctx, string? pad, string extra)
    {
        string block = pad == null ? "" : ",\"bluetoothHid\":" + System.Text.Json.Nodes.JsonNode.Parse(Embedded(pad))!["bluetoothHid"]!.ToJsonString();
        string text = "{\"id\":\"form-own\",\"name\":\"My pad\",\"vendor\":\"Me\",\"vid\":\"0x045E\",\"pid\":\"0x0B12\",\"productString\":\"My pad\","
            + "\"manufacturerString\":\"Me\",\"type\":\"gamepad\",\"connection\":\"" + (pad == null ? "usb" : "bluetooth") + "\",\"driverMode\":\"xinputhid\","
            + "\"xinput\":{\"via\":\"xinputhid\"},\"descriptor\":\"" + ctx.GetProfile("p5general-activtor")!.DescriptorHex + "\"" + block + extra + "}";
        var db = ProfileDatabase.LoadTexts(new[] { ("form-own.json", text) }, ModelRegistry.Catalog);
        return (db.All.Count == 1 ? db.All[0] : null, string.Join(" | ", db.Issues.Select(i => $"{i.JsonPath}: {i.Reason}")));
    }

    /// <summary>The form's report at rest, at each control's end and with
    /// each button, in one string.</summary>
    static string Reports(ControllerProfile form)
    {
        var b = form.GetOrBuildReportBuilder();
        var all = new List<byte[]> { b.BuildReport() };
        foreach (var axis in b.AxisFields.Keys)
            foreach (float v in new[] { 0f, 0.5f, 1f }) all.Add(b.BuildReport(new Dictionary<HMAxis, float> { [axis] = v }));
        for (int bit = 0; bit < 16; bit++) all.Add(b.BuildReport(buttonMask: 1u << bit));
        return string.Join(" ", all.Select(Convert.ToHexString));
    }

    /// <summary>A form has another descriptor than its profile, so no key
    /// that describes the profile's own reports may reach it. Each key that a
    /// file or the builder can give a pad alone, then every key of the class,
    /// one at a time.</summary>
    static void FormKeys(HMContext ctx)
    {
        Console.WriteLine("\n=== offline: a form takes over no key that describes its profile's own reports ===");
        // The builder: the trigger buttons a program gives its own descriptor.
        foreach (var pad in Pads)
        {
            var copy = new HMProfileBuilder().FromProfile(ctx.GetProfile(pad.Id)!).Id($"{pad.Id}-form").Descriptor(OwnDescriptor()).TriggerButtons(new[] { 6, 7 }).Build();
            var builder = copy.FormOn(HMBackend.Umdf2).Inner.GetOrBuildReportBuilder();
            byte[] rest = builder.BuildReport();
            foreach (var (name, axis) in new[] { ("left", builder.AxisFields.First(a => ReferenceEquals(a.Value, builder.LeftTrigger)).Key), ("right", builder.AxisFields.First(a => ReferenceEquals(a.Value, builder.RightTrigger)).Key) })
            {
                byte[] full = builder.BuildReport(new Dictionary<HMAxis, float> { [axis] = 1f });
                var changed = Enumerable.Range(0, rest.Length).Where(i => rest[i] != full[i]).ToList();
                Check($"{pad.Id}, a copy with a descriptor and trigger buttons of its own: the {name} trigger presses no button of the form",
                      changed.All(i => i is >= 9 and <= 12), $"bytes {string.Join(", ", changed)}: {Convert.ToHexString(full)}");
            }
        }
        // A file: each key alone beside the same profile without it.
        var keys = new (string Key, string Json)[]
        {
            ("triggerButtons", "[6,7]"), ("axisCenters", "{\"X\":127,\"Y\":127}"), ("axesThatCountDown", "[\"Rz\"]"),
            ("vendorBytes", "[{\"byte\":40,\"value\":1}]"), ("inputDefaults", "[{\"byte\":40,\"value\":1}]"), ("dataReportId", "\"0x01\""),
            ("featureStubs", "{\"reports\":[{\"id\":\"0x03\",\"size\":48,\"data\":\"03\"}]}"),
        };
        foreach (string? pad in new[] { null, "xbox-one-s-bt", "xbox-series-xs-bt" })
        {
            string what = pad == null ? "a wired pad of a program's own" : $"a Bluetooth pad of a program's own with the block of {pad}";
            var plain = OwnProfile(ctx, pad, "").Profile!.Umdf2Form();
            foreach (var (key, json) in keys)
            {
                try
                {
                    var (own, issues) = OwnProfile(ctx, pad, $",\"{key}\":{json}");
                    if (own == null) { Check($"{what}: loads with {key}", false, issues); continue; }
                    var form = own.Umdf2Form();
                    string a = Reports(plain), b = Reports(form);
                    Check($"{what}: with {key} its device sends the reports it sends without", !ReferenceEquals(form, own) && a == b,
                          a == b ? "" : $"at rest {b.Split(' ')[0]}, without it {a.Split(' ')[0]}");
                }
                catch (Exception e) { Check($"{what}: its device can be made with {key}", false, $"{e.GetType().Name}: {e.Message}"); }
            }
        }

        // Every key of the class: in one list, and gone from both forms.
        var all = ProfileKeys();
        var lists = DescribesReports.Concat(FormHasItsOwn).Concat(Presentation).Concat(StaysWithTheProfile).ToList();
        Check($"each of the profile's {all.Count} keys is in one list of this check", all.Keys.ToHashSet().SetEquals(lists) && lists.Distinct().Count() == lists.Count,
              string.Join(", ", all.Keys.Except(lists).Select(k => k + " in none").Concat(lists.Except(all.Keys).Select(k => k + " is no key"))));
        foreach (string? pad in new[] { null, "xbox-one-s-bt" })
        {
            string which = pad == null ? "xinputhid" : "Bluetooth";
            var plain = OwnProfile(ctx, pad, "").Profile!;
            ControllerProfile Form(ControllerProfile p) => pad == null ? p.XinputhidForm() : p.BluetoothHidForm();
            string reports = Reports(Form(plain));
            foreach (string key in DescribesReports)
            {
                object? value = key == "sixaxisCompatible" ? true
                    : ctx.AllProfiles.Select(p => all[key].GetValue(p.Inner)).FirstOrDefault(v => v != null);
                var own = plain.Clone();
                all[key].SetValue(own, value);
                try
                {
                    var form = Form(own);
                    Check($"the {which} form has no {key}", value != null && all[key].GetValue(form) == null && Reports(form) == reports,
                          value == null ? "no catalog profile has one to give it" : "");
                }
                catch (Exception e) { Check($"the {which} form has no {key}", false, $"{e.GetType().Name}: {e.Message}"); }
            }
            foreach (string key in StaysWithTheProfile)
            {
                // A stream with a period alone, which reads no register.
                object? value = key == "stream" ? new StreamSpec { PeriodMs = 8 } : key is "backend" or "deviceModel" or "deviceModelFrom" ? null
                    : all[key].GetValue(plain) ?? ctx.AllProfiles.Select(p => all[key].GetValue(p.Inner)).FirstOrDefault(v => v != null);
                if (value == null) continue;
                var own = plain.Clone();
                all[key].SetValue(own, value);
                string Json(object? v) => System.Text.Json.JsonSerializer.Serialize(v, all[key].PropertyType);
                try { var form = Form(own); Check($"the {which} form keeps {key}", Json(all[key].GetValue(form)) == Json(value), Json(all[key].GetValue(form))); }
                catch (Exception e) { Check($"the {which} form keeps {key}", false, $"{e.GetType().Name}: {e.Message}"); }
            }
        }
    }

    /// <summary>A controller on memory of its own, built through the private
    /// constructor every create ends in, as device_oracle_check's case 1
    /// builds one.</summary>
    sealed class OfflinePad : IDisposable
    {
        static int s_next = 7950;
        readonly int _index = s_next++;
        readonly IntPtr _view = Marshal.AllocHGlobal(SharedMemoryIO.SHARED_INPUT_SIZE);
        readonly int _layoutBytes;
        public HMController Controller { get; }

        public OfflinePad(HMProfile profile)
        {
            Marshal.Copy(new byte[SharedMemoryIO.SHARED_INPUT_SIZE], 0, _view, SharedMemoryIO.SHARED_INPUT_SIZE);
            Views("s_inputViews")[_index] = _view;
            Views("s_outputViews")[_index] = IntPtr.Zero;
            var ctor = typeof(HMController).GetConstructor(Instance, new[]
            {
                typeof(HMContext), typeof(int), typeof(HMProfile), typeof(string), typeof(UsbipBackendHandle), typeof(string), typeof(HMProfile),
            }) ?? throw new MissingMethodException("HMController's private constructor changed.");
            var presented = profile.FormOn(HMBackend.Umdf2);
            _layoutBytes = presented.Inner.GetOrBuildReportBuilder().InputReportByteSize - 1;
            Controller = (HMController)ctor.Invoke(new object?[] { RuntimeHelpers.GetUninitializedObject(typeof(HMContext)), _index, profile, null, null, null, presented });
        }

        static Dictionary<int, IntPtr> Views(string field) => (Dictionary<int, IntPtr>)typeof(SharedMemoryIO).GetField(field, Static)!.GetValue(null)!;

        uint Sequence => (uint)Marshal.ReadInt32(_view);

        string Bytes(int at, int count)
        {
            var bytes = new byte[count];
            Marshal.Copy(_view + at, bytes, 0, count);
            return Convert.ToHexString(bytes);
        }

        /// <summary>The layout report the driver was last given, without its
        /// ID. A frame on the other lane leaves these bytes alone.</summary>
        public string Layout => Bytes(SharedMemoryIO.DATA_OFFSET, _layoutBytes);

        /// <summary>The report with its own ID the newest frame carries, or
        /// nothing when that frame is a layout report.</summary>
        public string Report => Bytes(SharedMemoryIO.EXTENDED_DATA_OFFSET, Marshal.ReadInt32(_view, SharedMemoryIO.EXTENDED_SIZE_OFFSET));

        /// <summary>How many frames <paramref name="act"/> writes. Each moves
        /// the sequence number by two.</summary>
        public uint Frames(Action<HMController> act)
        {
            uint before = Sequence;
            act(Controller);
            return (Sequence - before) / 2;
        }

        public void Dispose()
        {
            Views("s_inputViews").Remove(_index);
            Views("s_outputViews").Remove(_index);
        }
    }

    /// <summary>A raw frame between two equal states. The pad's Guide button
    /// is a report of its own, and a state equal to the last one is left
    /// unwritten while that button is held. A raw frame takes the last one's
    /// place, so the next state goes out.</summary>
    static void RawFrames(HMContext ctx)
    {
        Console.WriteLine("\n=== offline: a raw frame between two equal states ===");
        foreach (var pad in Pads.Where(p => !p.Buttons.ContainsKey(HMButton.Guide)))
        {
            var profile = ctx.GetProfile(pad.Id)!;
            var builder = profile.FormOn(HMBackend.Umdf2).Inner.GetOrBuildReportBuilder();
            var held = new HMGamepadState { Buttons = HMButton.A | HMButton.Guide };
            var released = new HMGamepadState { Buttons = HMButton.A };
            string state = Convert.ToHexString(builder.BuildReport(buttonMask: (uint)HMButton.A)[1..]);
            byte[] raw = builder.BuildReport(new Dictionary<HMAxis, float> { [HMAxis.X] = 1f });
            const string Down = "0201", Up = "0200";

            void After(string what, HMGamepadState first, Action<HMController>? between, HMGamepadState then, uint frames, string report)
            {
                using var c = new OfflinePad(profile);
                c.Frames(x => x.SubmitState(first));
                if (between != null) c.Frames(between);
                uint sent = c.Frames(x => x.SubmitState(then));
                Check($"{pad.Id}: {what}", sent == frames && c.Layout == state && c.Report == report,
                      $"{sent} frames, layout {c.Layout}, then {(c.Report.Length > 0 ? c.Report : "nothing")}");
            }
            After("the Guide button held, the same state again: nothing is written", held, null, held, 0, Down);
            After("held, a raw frame, the same state: the state and the button go out", held, x => x.SubmitRawReport(raw.AsSpan(1)), held, 2, Down);
            After("held, a raw frame with its report ID, the same state: both go out", held, x => x.SubmitRawExtendedReport(raw), held, 2, Down);
            After("held, a raw frame, the button up: the state and the release go out", held, x => x.SubmitRawReport(raw.AsSpan(1)), released, 2, Up);
            After("held, a raw Guide report that releases it, the same state: the button goes down again", held, x => x.SubmitRawExtendedReport(new byte[] { 2, 0 }), held, 2, Down);
            After("up, a raw Guide report that presses it, the same state: the release goes out", released, x => x.SubmitRawExtendedReport(new byte[] { 2, 1 }), released, 1, Up);
            After("up, a raw frame, the same state: the state goes out alone", released, x => x.SubmitRawReport(raw.AsSpan(1)), released, 1, "");
        }
        // The controller encodes a program's output fields by its profile's
        // own output report, which describes no report of the form.
        var output = ctx.AllProfiles.First(p => p.Inner.ExtendedOutputReport is { Fields.Count: > 0 });
        foreach (var pad in Pads)
        {
            var copy = ctx.GetProfile(pad.Id)!.Inner.Clone();
            copy.ExtendedOutputReport = output.Inner.ExtendedOutputReport;
            var form = copy.BluetoothHidForm();
            Check($"{pad.Id}: its form reads output packets by the profile's own output report, whose shape they have", form.UnnumberedOutputs && form.ExtendedOutputReport != null);
        }
        var own = OwnProfile(ctx, null, "").Profile!;
        own.ExtendedOutputReport = output.Inner.ExtendedOutputReport;
        var mine = new HMProfile(own);
        using var pad2 = new OfflinePad(mine);
        var none = new Dictionary<string, object>();
        Check($"a profile whose device is a form encodes output by its own output report ({output.Id}'s)",
              pad2.Controller.EncodeOutput(none).AsSpan().SequenceEqual(HMOutputEncoder.Encode(mine, none)));
    }

    /// <summary>The pad's Guide report sent raw on USB/IP: the device sends
    /// it, holds the button from it and answers GET_REPORT with it, and the
    /// next state starts from the button it carried.</summary>
    static void RawGuideOnUsbip(HMContext ctx)
    {
        Console.WriteLine("\n=== offline: a raw Guide report on USB/IP ===");
        foreach (var pad in Pads.Where(p => !p.Buttons.ContainsKey(HMButton.Guide)))
        {
            var profile = ctx.GetProfile(pad.Id)!;
            var held = new HMGamepadState { Buttons = HMButton.A | HMButton.Guide };
            var released = new HMGamepadState { Buttons = HMButton.A };
            void After(string what, string sent, bool down, params Action<HMController>[] acts)
            {
                using var p = new UsbipPad(profile);
                foreach (var act in acts) act(p.Controller);
                Check($"{pad.Id}: {what}", p.GuideReports == sent && p.Held == down && p.Stored == (down ? "0201" : "0200"),
                      $"sent {p.GuideReports}, held {p.Held}, GET_REPORT {p.Stored}");
            }
            Action<HMController> press = x => x.SubmitRawExtendedReport(new byte[] { 2, 1 }), release = x => x.SubmitRawExtendedReport(new byte[] { 2, 0 });
            After("a raw release lets go of the button a state held", "0201 0200", false, x => x.SubmitState(held), release);
            After("a raw press holds the button until the next state without it", "0201 0200", false, x => x.SubmitState(released), press, x => x.SubmitState(released));
            After("a raw press, a state that holds it too, a raw release", "0201 0200", false, press, x => x.SubmitState(held), release);
            After("a raw press alone stays down", "0201", true, press);
        }
    }

    /// <summary>A controller over a USB/IP device on memory of its own, which
    /// no host imports: what the device sends of its Guide report waits in
    /// its queue.</summary>
    sealed class UsbipPad : IDisposable
    {
        static int s_next = 7990;
        readonly int _index = s_next++;
        readonly IntPtr _view = Marshal.AllocHGlobal(SharedMemoryIO.SHARED_INPUT_SIZE), _ring = Marshal.AllocHGlobal(SharedMemoryIO.SHARED_OUTPUT_SIZE);
        readonly UsbipEmulatedDevice _device;
        public HMController Controller { get; }

        public UsbipPad(HMProfile profile)
        {
            Marshal.Copy(new byte[SharedMemoryIO.SHARED_INPUT_SIZE], 0, _view, SharedMemoryIO.SHARED_INPUT_SIZE);
            Marshal.Copy(new byte[SharedMemoryIO.SHARED_OUTPUT_SIZE], 0, _ring, SharedMemoryIO.SHARED_OUTPUT_SIZE);
            Views("s_inputViews")[_index] = _view;
            Views("s_outputViews")[_index] = _ring;
            var presented = profile.FormOn(HMBackend.Usbip);
            _device = new UsbipEmulatedDevice(presented.Inner, _index);
            var handle = new UsbipBackendHandle((UsbipServer)RuntimeHelpers.GetUninitializedObject(typeof(UsbipServer)), _device);
            var ctor = typeof(HMController).GetConstructor(Instance, new[]
            {
                typeof(HMContext), typeof(int), typeof(HMProfile), typeof(string), typeof(UsbipBackendHandle), typeof(string), typeof(HMProfile),
            }) ?? throw new MissingMethodException("HMController's private constructor changed.");
            Controller = (HMController)ctor.Invoke(new object?[] { RuntimeHelpers.GetUninitializedObject(typeof(HMContext)), _index, profile, null, handle, null, presented });
        }

        static Dictionary<int, IntPtr> Views(string field) => (Dictionary<int, IntPtr>)typeof(SharedMemoryIO).GetField(field, Static)!.GetValue(null)!;

        object? Field(string name) => typeof(UsbipEmulatedDevice).GetField(name, Instance)!.GetValue(_device);

        public string GuideReports
        {
            get
            {
                lock (Field("_hidLock")!)
                    return string.Join(" ", ((Queue<byte[]>?[])Field("_messages")!).Where(q => q != null).SelectMany(q => q!).Select(Convert.ToHexString));
            }
        }

        public bool Held { get { lock (Field("_hidLock")!) return Field("_guideHeld") != null; } }

        public string Stored
        {
            get
            {
                lock (Field("_hidLock")!)
                {
                    int slot = ((int[])Field("_inputSlot")!)[2];
                    return Convert.ToHexString(((byte[][])Field("_inputReports")!)[slot], 0, ((int[])Field("_inputReportLength")!)[slot]);
                }
            }
        }

        public void Dispose()
        {
            _device.Dispose();
            Views("s_inputViews").Remove(_index);
            Views("s_outputViews").Remove(_index);
        }
    }
}
