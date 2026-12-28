using System;
using System.Threading;
using System.Collections.Generic;
using System.Text.Json;
using HIDMaestro.Internal;

namespace HIDMaestro;

/// <summary>
/// A controller profile: the description of a real-world controller that a
/// virtual device can masquerade as. Profiles are immutable, identified by a
/// stable string ID slug like "xbox-360-wired" or "dualsense".
///
/// <para>Get built-in instances via <see cref="HMContext.GetProfile(string)"/>
/// or <see cref="HMContext.AllProfiles"/>. Create custom profiles from scratch
/// via <see cref="HMProfileBuilder"/>.</para>
///
/// <para>All profile characteristics: VID/PID, descriptor bytes, axis layout,
/// button count, connection type: are publicly accessible for inspection and
/// for building modified variants.</para>
/// </summary>
public sealed class HMProfile
{
    internal ControllerProfile Inner { get; }

    internal HMProfile(ControllerProfile inner) { Inner = inner; }

    // ── Identity ─────────────────────────────────────────────────────────

    /// <summary>Stable identifier slug, e.g. "xbox-series-xs-bt".</summary>
    public string Id => Inner.Id;

    /// <summary>Human-readable name shown in UIs, e.g. "Xbox Series X|S Controller (Bluetooth)".</summary>
    public string Name => Inner.Name;

    /// <summary>Vendor name, e.g. "Microsoft", "Sony", "Logitech".</summary>
    public string Vendor => Inner.Vendor;

    /// <summary>USB Vendor ID as a 16-bit integer.</summary>
    public ushort VendorId => Inner.VendorId;

    /// <summary>USB Product ID as a 16-bit integer.</summary>
    public ushort ProductId => Inner.ProductId;

    /// <summary>The product ID the controller's HID device reports, which
    /// DirectInput, Game Controllers, XInput, hidapi and SDL read: the
    /// profile's <c>hidPid</c>, else <see cref="ProductId"/>. 0x02FF for the
    /// wired Xbox One and Series pads, whose HID device Windows makes as
    /// 045E:02FF. A per-identity setting such as
    /// <see cref="HMOemNameOverride"/> takes this PID.</summary>
    public ushort HidProductId => Inner.HidProductId;

    /// <summary>The product string the device reports to the OS, e.g. "Wireless Controller".</summary>
    public string ProductString => Inner.ProductString;

    /// <summary>The manufacturer string the device reports, e.g. "Microsoft".</summary>
    public string ManufacturerString => Inner.ManufacturerString ?? Inner.Vendor ?? "";

    /// <summary>Device Manager display name. Falls back to <see cref="ProductString"/>.</summary>
    public string DisplayName => Inner.DisplayName;

    /// <summary>Controller category: "gamepad", "wheel", "joystick", "arcade", etc.</summary>
    public string Type => Inner.Type;

    // ── Connection + driver characteristics ───────────────────────────────

    /// <summary>Connection type: "usb", "bluetooth", or "wireless-adapter".</summary>
    public string Connection => Inner.Connection ?? "usb";

    /// <summary>Driver mode: "xinputhid" for Xbox BT controllers that bind
    /// Microsoft's xinputhid.sys, or null for standard HID profiles.</summary>
    public string? DriverMode => Inner.DriverMode;

    /// <summary>A copy of the profile's own <c>xinput</c> block: how the
    /// device reaches XInput and what its XUSB companion answers, or null
    /// when the profile has none and takes its presentation from
    /// <see cref="DriverMode"/> or the identity defaults. The type is the
    /// profile JSON's object model (<see cref="HIDMaestro.Internal"/>), which
    /// follows the schema. Each read returns a new copy, so changing it
    /// changes no profile. <see cref="HMProfileBuilder.XInput"/> takes a
    /// changed block into a new one.</summary>
    public XInputSpec? XInput => Inner.XInput?.Clone();

    /// <summary>Trigger axis layout: "combined" (Xbox 360 shared Z axis),
    /// "separate" (independent LT/RT), or null (non-gamepad).</summary>
    public string? TriggerMode => Inner.TriggerMode;

    // ── Touch and pen ────────────────────────────────────────────────────

    /// <summary>The descriptor's touchscreen or touchpad collection, which
    /// <see cref="HMController.SubmitTouch"/> fills, or null when it has
    /// none.</summary>
    public HMTouchLayout? Touch => Inner.HasDescriptor ? Inner.GetOrBuildKeyboardMousePacker().Digitizer.TouchLayout : null;

    /// <summary>The descriptor's pen collection, which
    /// <see cref="HMController.SubmitPen"/> fills, or null when it has
    /// none.</summary>
    public HMPenLayout? Pen => Inner.HasDescriptor ? Inner.GetOrBuildKeyboardMousePacker().Digitizer.PenLayout : null;

    // ── Device model ─────────────────────────────────────────────────────

    /// <summary>True when the profile runs with a device model: feature
    /// answers, a protocol or an XInput presentation of its own, from a
    /// model it names, or from the model its identity gives it (design
    /// note, "Profiles made outside the catalog").</summary>
    public bool HasDeviceModel => !Inner.Resolved.Model.IsEmpty;

    /// <summary>The device builds each input report itself, from the state
    /// a program submits. <see cref="HMController.SubmitRawReport"/> and
    /// <see cref="HMController.SubmitRawExtendedReport"/> take its state
    /// block, byte for byte and of the state block's size, and throw
    /// <see cref="ArgumentException"/> for any other length. A consumer that
    /// mirrors the SDK's rule reads this rather than an identity.</summary>
    public bool BuildsItsOwnReports => Inner.BuildsItsOwnReports;

    /// <summary>Where each group of the profile's device model came from,
    /// by group: <c>answers</c>, <c>protocol</c> and <c>presentation</c>.
    /// Each reads <c>own</c> (the profile's own keys),
    /// <c>named:&lt;id&gt;</c> (its <c>deviceModelFrom</c>),
    /// <c>identity:&lt;entry&gt;</c> or, for a loaded directory's table,
    /// <c>identity:&lt;file&gt;#&lt;entry&gt;</c> (an identity default), or
    /// <c>none</c>.</summary>
    public IReadOnlyDictionary<string, string> DeviceModelSource => Inner.Resolved.Sources;

    /// <summary>Why a model the profile names, or its identity gives it,
    /// was not taken: a name nothing loaded holds, a model that is empty or
    /// does not fit the profile's descriptor. The profile then runs with
    /// the model its identity gives it. Null when nothing went wrong.</summary>
    public string? DeviceModelProblem => Inner.Resolved.Problem;

    /// <summary>The profile's default backend: "umdf2", the UMDF2 driver
    /// where Windows installs it, or "usbip" for a device with interfaces
    /// or reports only the USB/IP backend presents, such as a composite USB
    /// persona's audio interfaces (issue #39). <see cref="HMBackend.Auto"/>
    /// follows it: a "usbip" profile runs on the USB/IP backend on every
    /// machine, and any other on <see cref="HMContext.MachineBackend"/>.
    /// An explicit backend overrides it for any profile it can present
    /// (<see cref="SupportsBackend"/>).</summary>
    public string Backend => Inner.Backend ?? "umdf2";

    /// <summary>True when this profile's <see cref="Backend"/> is "usbip":
    /// only the USB/IP backend, which ships inside HIDMaestro.Core.dll,
    /// presents its device.
    ///
    /// <para>This is NOT a "can I create it" gate: the transport deploys
    /// itself on first use, so <see cref="HMContext.CreateController"/>
    /// works regardless. Read it when a picker wants to mark which
    /// entries bring controller audio, or to warn that the first such
    /// controller triggers a one-time driver install (issue #39).</para></summary>
    public bool RequiresUsbipBackend => Inner.RequiresUsbipBackend;

    /// <summary>Whether this profile's data can be presented on
    /// <paramref name="backend"/>. For <see cref="HMBackend.Auto"/> the
    /// answer is for the backend an Auto create of this profile resolves to
    /// on this machine: <see cref="HMBackend.Usbip"/> for a profile whose
    /// backend is "usbip", else <see cref="HMContext.MachineBackend"/>. For
    /// the other two the machine plays no part.
    /// <see cref="HMBackend.Umdf2"/> needs a HID descriptor and a backend
    /// other than "usbip". <see cref="HMBackend.Usbip"/> takes every profile
    /// with a HID descriptor or a <c>usbConfiguration</c> that authors its
    /// descriptors, except an Xbox profile whose own USB or Bluetooth device
    /// the SDK does not know: one on the XUSB companion with IDs Windows'
    /// XUSB driver does not take, a wired one on xinputhid that names no GIP
    /// identity, and a Bluetooth one on xinputhid without a
    /// <c>bluetoothHid</c> block. A create on a backend this answers false
    /// for throws <see cref="HMBackendNotSupportedException"/>.</summary>
    public bool SupportsBackend(HMBackend backend) =>
        IsDeployable && Internal.BackendSelection.NotSupportedReason(Inner, backend) == null;

    private HMProfile? _usbipForm, _umdf2Form;

    /// <summary>The profile whose descriptor, reports, feature answers and
    /// protocol a controller of this profile presents on
    /// <paramref name="backend"/>. That is this profile, with three
    /// exceptions, all for a profile that reaches XInput through xinputhid.
    /// A Bluetooth pad presents the HID device it is over Bluetooth
    /// (<c>bluetoothHid</c> in its file), since 2.4.4 on both backends: that
    /// descriptor, button order and device version under this profile's VID
    /// and PID, which XInput and Windows.Gaming.Input report as a wireless
    /// pad. A copy with a map of its own, or a descriptor of its own that
    /// xinputhid reads (<see cref="HMProfileBuilder.Descriptor(byte[])"/>),
    /// does so on <see cref="HMBackend.Usbip"/> alone.
    /// On <see cref="HMBackend.Umdf2"/> a profile whose descriptor xinputhid
    /// cannot read presents the report format of the pad it was copied from,
    /// or an Xbox One pad's.
    /// On <see cref="HMBackend.Usbip"/> a wired pad presents its GIP
    /// form: the GIP model's device
    /// (<c>profiles/models/gip-gamepad.json</c>) with the identity
    /// <c>gip.identity</c> names and this profile's VID and PID, whose raw
    /// frame is its state block. Raw frames
    /// (<see cref="HMController.SubmitRawReport"/>) and
    /// <see cref="HMController.OutputReceived"/> packets follow the profile
    /// this returns, and on <see cref="HMBackend.Umdf2"/> a frame in this
    /// profile's own format is taken as well.
    /// <see cref="HMController.SubmitState"/> and the
    /// <see cref="HMController.OutputDecoded"/> values the two forms share
    /// read the same on both backends. Pass a controller's
    /// <see cref="HMController.Backend"/>.</summary>
    /// <exception cref="ArgumentException"><paramref name="backend"/> is
    /// <see cref="HMBackend.Auto"/>, which names no presentation:
    /// <see cref="HMContext.ResolveBackend"/> gives what a create
    /// resolves to.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="backend"/>
    /// is not one of the three values.</exception>
    /// <exception cref="HMProfileException">The form does not resolve from
    /// this profile's keys.</exception>
    public HMProfile FormOn(HMBackend backend)
    {
        if (backend == HMBackend.Auto)
            throw new ArgumentException("Auto names no presentation. Pass HMController.Backend, or what HMContext.ResolveBackend returns.", nameof(backend));
        if (backend is not (HMBackend.Umdf2 or HMBackend.Usbip))
            throw new ArgumentOutOfRangeException(nameof(backend), backend, "Not a backend.");
        bool bluetoothHid = Inner.PresentsBluetoothHid;
        if (backend == HMBackend.Umdf2)
        {
            if (_umdf2Form is { } own) return own;
            try { return Inner.Umdf2Form() is var form && ReferenceEquals(form, Inner) ? this : _umdf2Form = new HMProfile(form); }
            catch (Exception e) when (Internal.ProfileDefects.IsDefect(e))
            {
                throw Internal.ProfileDefects.ToProfileException(Inner, e);
            }
        }
        if (!bluetoothHid && !Internal.Usbip.GipFunction.Applies(Inner)) return this;
        if (_usbipForm is { } known) return known;
        try
        {
            return _usbipForm = new HMProfile(bluetoothHid ? Inner.BluetoothHidForm() : Internal.Usbip.GipFunction.FormOf(Inner));
        }
        catch (Exception e) when (e is not HMBackendNotSupportedException && Internal.ProfileDefects.IsDefect(e))
        {
            throw Internal.ProfileDefects.ToProfileException(Inner, e);
        }
    }

    // ── HID descriptor ───────────────────────────────────────────────────

    /// <summary>True if this profile can be deployed as a virtual
    /// controller: it has a HID descriptor, or it is a USB/IP persona with
    /// no HID interface, whose reports travel on an XUSB interface that
    /// Windows gives its inbox XUSB driver or on a GIP data interface that
    /// Windows gives its inbox GIP driver. Some catalog entries are
    /// placeholders.</summary>
    public bool IsDeployable => Inner.HasDescriptor || Inner.ReportsOnXusbInterface || Inner.ReportsOnGipInterface;

    /// <summary>Input report size in bytes (including Report ID byte if any).
    /// Returns 0 if not specified in the profile.</summary>
    public int InputReportSize => Inner.InputReportSize ?? 0;

    /// <summary>The raw HID report descriptor bytes. Returns a copy: modifying
    /// the returned array does not affect the profile. Returns null if the
    /// profile has no descriptor (not deployable).</summary>
    /// <exception cref="FormatException">The profile's descriptor string
    /// holds a character that is not a hex digit, or an odd number of
    /// digits.</exception>
    public byte[]? GetDescriptorBytes()
    {
        var src = Inner.GetDescriptorBytes();
        if (src == null) return null;
        var copy = new byte[src.Length];
        Array.Copy(src, copy, src.Length);
        return copy;
    }

    /// <summary>The HID report descriptor as a hex string (same format as the
    /// profile JSON's "descriptor" field). Null if no descriptor.</summary>
    public string? DescriptorHex => Inner.Descriptor;

    // ── Parsed descriptor layout ─────────────────────────────────────────

    /// <summary>Number of buttons declared in the HID descriptor.</summary>
    public int ButtonCount => GetLayout()?.Buttons.Count ?? 0;

    /// <summary>Number of analog axes declared in the descriptor: counts
    /// every Generic Desktop / Simulation Controls input axis the parser
    /// recognizes (sticks, triggers, sliders, throttles, rudders, pedals,
    /// etc.). Use <see cref="AvailableAxes"/> to enumerate them by HID
    /// usage.</summary>
    public int AxisCount => GetLayout()?.AxisFields.Count ?? 0;


    /// <summary>Every analog axis the descriptor declares, addressable by
    /// HID usage via <see cref="HMGamepadState.Axes"/>. Empty list
    /// when the profile has no descriptor or no recognized axes. Stable
    /// across repeated calls: the underlying layout is parsed once and
    /// cached.</summary>
    public IReadOnlyList<HMAxis> AvailableAxes
    {
        get
        {
            var l = GetLayout();
            if (l == null) return Array.Empty<HMAxis>();
            var arr = new HMAxis[l.AxisFields.Count];
            int i = 0;
            foreach (var k in l.AxisFields.Keys) arr[i++] = k;
            return arr;
        }
    }

    /// <summary>True if the descriptor includes a hat switch (D-pad).</summary>
    public bool HasHat => GetLayout()?.HatSwitch != null;

    /// <summary>The descriptor's Hat Switch LogicalMin, or null if the profile
    /// has no hat usage. Use with <see cref="HMGamepadState.HatRaw"/> when
    /// you need bit-exact descriptor values.</summary>
    public int? HatLogicalMin => GetLayout()?.HatSwitch?.LogicalMin;

    /// <summary>The descriptor's Hat Switch LogicalMax, or null if the profile
    /// has no hat usage. Together with <see cref="HatLogicalMin"/>, the count
    /// of distinct hat positions is <c>HatLogicalMax - HatLogicalMin + 1</c>
    /// (typically 8 for octant hats, 16 for 22.5° hats, more for HOTAS).</summary>
    public int? HatLogicalMax => GetLayout()?.HatSwitch?.LogicalMax;

    /// <summary>Bit size of each stick axis (typically 8 or 16).</summary>
    public int StickBits => GetLayout()?.LeftStickX?.BitSize ?? 0;

    /// <summary>Bit size of each trigger axis (typically 8 or 10).</summary>
    public int TriggerBits => GetLayout()?.LeftTrigger?.BitSize ?? 0;

    /// <summary>Notes from the profile JSON (descriptor provenance, quirks, etc.).</summary>
    public string? Notes => Inner.Notes;

    /// <summary>Button remapping table. Maps HMButton bit positions (index) to
    /// descriptor button indices (value). Null means identity mapping (Xbox layout).
    /// Sony profiles remap so HMButton.A → Cross, HMButton.X → Square, etc.
    /// Returns a snapshot detached from the encoder, built on the first read
    /// and shared by every reader of this profile instance: changing it
    /// changes no encoding and no other profile, but later reads of this
    /// instance see the change.
    /// <see cref="HMProfileBuilder.ButtonMap"/> takes a changed table into a
    /// new one.</summary>
    public int[]? ButtonMap => Volatile.Read(ref _buttonMap) ?? SnapshotButtonMap();
    private int[]? _buttonMap;
    private int[]? SnapshotButtonMap() =>
        Inner.ButtonMap is { } src ? Publish(ref _buttonMap, (int[])src.Clone()) : null;

    /// <summary>Axis semantic override map. Keys are hex HID usage codes (e.g.
    /// "0x32" for Z), values are semantic names (leftStickX, rightStickY,
    /// leftTrigger, etc.). Sony profiles override Z/Rz→rightStick and
    /// Rx/Ry→triggers. Null means default heuristic mapping. Returns a
    /// snapshot with the profile's key comparer, detached from the encoder,
    /// built on the first read and shared by every reader of this profile
    /// instance: changing it changes no encoding, but later reads of this
    /// instance see the change. <see cref="HMProfileBuilder.AxisMap"/> takes a
    /// changed map into a new one.</summary>
    public Dictionary<string, string>? AxisMap => Volatile.Read(ref _axisMap) ?? SnapshotAxisMap();
    private Dictionary<string, string>? _axisMap;
    private Dictionary<string, string>? SnapshotAxisMap() =>
        Inner.AxisMap is { } src ? Publish(ref _axisMap, new Dictionary<string, string>(src, src.Comparer)) : null;

    /// <summary>SDL gamepad mapping body for this profile, or null when SDL
    /// already knows the device.
    ///
    /// <para>SDL only exposes a joystick through its gamepad API when a
    /// mapping exists for that device's GUID. Devices SDL's HIDAPI,
    /// RawInput, WGI or XInput backends claim get one synthesized; a
    /// device that reaches SDL through DirectInput gets one only from
    /// SDL's built-in database or from the application. So a pad newer
    /// than the SDL build in use, or one whose vendor protocol SDL drives
    /// over a transport a HID profile cannot present, arrives as a
    /// joystick with axes and buttons but no roles: no A/B/X/Y, no
    /// triggers, no dpad.</para>
    ///
    /// <para>The string is everything after the GUID and name, with a
    /// trailing comma, so a consumer prepends the two device-specific
    /// fields:</para>
    ///
    /// <code>
    /// var guid = FormatSdlGuid(SDL_GetJoystickGUIDForID(id));
    /// if (profile.SdlMapping != null)
    ///     SDL_AddGamepadMapping($"{guid},{profile.Name},{profile.SdlMapping}");
    /// </code>
    ///
    /// <para>Registering it is idempotent and safe even when SDL already
    /// has a mapping for the GUID: SDL replaces the entry. Consumers that
    /// never touch SDL can ignore this property.</para></summary>
    public string? SdlMapping => Inner.SdlMapping;

    /// <summary>v1.3.5: vendor-blob input-report spec, or null. When set,
    /// HMController.SubmitState emits this report ID via the data-driven
    /// codec instead of the descriptor-based encoder. Profile-level metadata
    /// exposed for inspection by consumers and regression probes, with
    /// field-level access through <c>Fields</c> on the spec. Returns a snapshot,
    /// fields included, detached from the encoder, built on the first read and
    /// shared by every reader of this profile instance: changing it changes
    /// no encoding, but later reads of this instance see the change. Reads
    /// after the first allocate nothing.</summary>
    public ExtendedReportSpec? ExtendedReport => Volatile.Read(ref _extendedReport) ?? SnapshotExtendedReport();
    private ExtendedReportSpec? _extendedReport;
    private ExtendedReportSpec? SnapshotExtendedReport() =>
        Inner.ExtendedReport is { } src ? Publish(ref _extendedReport, src.Clone()) : null;

    /// <summary>v1.3.5: vendor-blob output-report spec, or null. When set,
    /// <see cref="HMController.OutputDecoded"/> surfaces parsed-field events
    /// for matching inbound report IDs and <see cref="HMOutputEncoder.Encode"/>
    /// can produce wire-format bytes from parsed-field dictionaries. Returns a
    /// snapshot detached from the encoder, shared by readers of this profile
    /// instance, as <see cref="ExtendedReport"/> does. Reads after the first
    /// allocate nothing.</summary>
    public ExtendedReportSpec? ExtendedOutputReport =>
        Volatile.Read(ref _extendedOutputReport) ?? SnapshotExtendedOutputReport();
    private ExtendedReportSpec? _extendedOutputReport;
    private ExtendedReportSpec? SnapshotExtendedOutputReport() =>
        Inner.ExtendedOutputReport is { } src ? Publish(ref _extendedOutputReport, src.Clone()) : null;

    /// <summary>True if the profile declares a vendor-blob input report
    /// (e.g. Sony BT Report 0x31).</summary>
    public bool HasExtendedInput => Inner.ExtendedReport != null;

    /// <summary>True if the profile declares a vendor-blob output report
    /// for parsed-field decoding.</summary>
    public bool HasExtendedOutput => Inner.ExtendedOutputReport != null;

    // ── Structured physical-design layout (v1.3.9) ──────────────────────

    /// <summary>v1.3.9: structured physical-design declaration. When the
    /// profile JSON authors a <c>layout</c> block, this returns the typed
    /// record (<see cref="HMGamepadLayout"/>, <see cref="HMWheelLayout"/>,
    /// <see cref="HMHotasLayout"/>, etc., one per
    /// <see cref="HMLayoutKind"/>). When the JSON has no <c>layout</c>
    /// block, returns null and consumers fall back to classifier-derived
    /// views (<see cref="StickCount"/>, <see cref="TriggerCount"/>,
    /// <see cref="AvailableAxes"/>): backward compatible with v1.3.8 and
    /// earlier.
    ///
    /// <para>Use the <c>As*</c> accessors below for typed access:
    /// <c>profile.AsWheel()</c>, <c>profile.AsHotas()</c>,
    /// <c>profile.AsJoystick()</c>, etc.</para>
    ///
    /// <para>Returns a snapshot, its lists included, detached from the
    /// encoder, built on the first read and shared by every reader of this
    /// profile instance, <c>As*</c> calls too: changing it changes no
    /// encoding, but later reads of this instance see the change.</para></summary>
    public HMLayout? Layout => Volatile.Read(ref _layoutSnapshot) ?? SnapshotLayout();
    private HMLayout? _layoutSnapshot;
    private HMLayout? SnapshotLayout() =>
        Inner.Layout is { } src ? Publish(ref _layoutSnapshot, CopyOf(src)) : null;

    /// <summary>Stores <paramref name="copy"/> in <paramref name="slot"/> unless
    /// another thread stored one first, and returns the one in the slot, so
    /// every reader of the instance sees the same snapshot.</summary>
    private static T Publish<T>(ref T? slot, T copy) where T : class =>
        Interlocked.CompareExchange(ref slot, copy, null) ?? copy;

    /// <summary>A layout read again from its own JSON, as the profile's
    /// copy (ControllerProfile.Clone) reads it.</summary>
    private static HMLayout CopyOf(HMLayout layout) =>
        JsonSerializer.Deserialize(JsonSerializer.SerializeToUtf8Bytes(layout, HMJsonContext.Default.HMLayout),
            HMJsonContext.Default.HMLayout)!;

    public HMGamepadLayout?             AsGamepad()              => Layout as HMGamepadLayout;
    public HMJoystickLayout?            AsJoystick()             => Layout as HMJoystickLayout;
    public HMFlightStickLayout?         AsFlightStick()          => Layout as HMFlightStickLayout;
    public HMHotasLayout?               AsHotas()                => Layout as HMHotasLayout;
    public HMWheelLayout?               AsWheel()                => Layout as HMWheelLayout;
    public HMPedalsLayout?              AsPedals()               => Layout as HMPedalsLayout;
    public HMShifterLayout?             AsShifter()              => Layout as HMShifterLayout;
    public HMHandbrakeLayout?           AsHandbrake()            => Layout as HMHandbrakeLayout;
    public HMSingleAxisAccessoryLayout? AsSingleAxisAccessory()  => Layout as HMSingleAxisAccessoryLayout;
    public HMArcadeStickLayout?         AsArcadeStick()          => Layout as HMArcadeStickLayout;
    public HMDancePadLayout?            AsDancePad()             => Layout as HMDancePadLayout;
    public HMGuitarLayout?              AsGuitar()               => Layout as HMGuitarLayout;
    public HMMotionWandLayout?          AsMotionWand()           => Layout as HMMotionWandLayout;
    public HMRemoteLayout?              AsRemote()               => Layout as HMRemoteLayout;
    public HMControllerAdapterLayout?   AsControllerAdapter()    => Layout as HMControllerAdapterLayout;

    // ── Simple-view derived lists (variable counts, the "I just want
    //    sticks and triggers" surface PadForge reads to render a per-axis
    //    binding UI). Layout-derived when authored, classifier-derived
    //    when not. ─────────────────────────────────────────────────────

    /// <summary>Every analog 2-axis stick the profile exposes, in order.
    /// Variable count: typical gamepad has 2; flight stick / wheel /
    /// HOTAS has 1; pedals-only device has 0. A steering wheel's
    /// <see cref="HMSimpleStick.YAxis"/> is its clutch pedal, or
    /// <see cref="HMAxis.None"/> when the profile has none.</summary>
    public IReadOnlyList<HMSimpleStick> Sticks => GetSimpleSticks();

    /// <summary>The analog trigger-shaped axes the profile exposes, the
    /// left trigger first: two on a gamepad, one on a handbrake, none on a
    /// stick-only device. A wheel lists its accelerator and its brake, a
    /// flight stick its throttle and its rudder, rudder pedals the rudder and
    /// one toe brake, and a device's further pedals are in its layout
    /// (<see cref="AsPedals"/>). A program writes
    /// each to <see cref="HMGamepadState.Axes"/> at the entry's
    /// <c>Axis</c>. Each rests at 0, released, and a rudder at its center,
    /// 0.5. The rudder of <c>xbox-360-flight-stick</c> is XInput's left
    /// trigger and rests at 0.</summary>
    public IReadOnlyList<HMSimpleTrigger> Triggers => GetSimpleTriggers();

    /// <summary>The axes whose value 0 in <see cref="HMGamepadState.Axes"/>
    /// is the high end of the report's field, because the real device counts
    /// that way: the pedals of most racing wheels and the throttle of most
    /// flight sticks. <see cref="HMController.SubmitState"/> turns them, so a
    /// program writes 0 for a released pedal and 1 for a pressed one on every
    /// device, and an axis it leaves out rests released. A program that sends
    /// raw reports turns them itself. Empty for a device whose axes all grow
    /// with their value.</summary>
    public IReadOnlyList<HMAxis> AxesThatCountDown => _axesThatCountDown ??= Array.AsReadOnly(Inner.CountDownAxes());
    private IReadOnlyList<HMAxis>? _axesThatCountDown;

    /// <summary>Number of analog 2-axis sticks the profile exposes (alias
    /// for <c>Sticks.Count</c>).</summary>
    public int StickCount => Sticks.Count;

    /// <summary>Number of analog trigger-shaped axes the profile exposes
    /// (alias for <c>Triggers.Count</c>): 0 for stick-only devices, 1 for a
    /// handbrake, 2 for a gamepad.</summary>
    public int TriggerCount => Triggers.Count;

    private List<HMSimpleStick> GetSimpleSticks()
    {
        var l = GetLayout();
        if (l == null) return new List<HMSimpleStick>();
        var sticks = new List<HMSimpleStick>();
        // A steering wheel with no clutch pedal moves on X alone and has no
        // Y (HMAxis.None).
        if (l.LeftStickX != null)
        {
            sticks.Add(new HMSimpleStick {
                XAxis = (HMAxis)((l.LeftStickX.UsagePage << 8) | l.LeftStickX.Usage),
                YAxis = l.LeftStickY == null ? HMAxis.None : (HMAxis)((l.LeftStickY.UsagePage << 8) | l.LeftStickY.Usage),
                Label = "Left stick"
            });
        }
        if (l.RightStickX != null && l.RightStickY != null)
        {
            sticks.Add(new HMSimpleStick {
                XAxis = (HMAxis)((l.RightStickX.UsagePage << 8) | l.RightStickX.Usage),
                YAxis = (HMAxis)((l.RightStickY.UsagePage << 8) | l.RightStickY.Usage),
                Label = "Right stick"
            });
        }
        // v1.3.15 (#124): surface stick 3 and stick 4 when the descriptor
        // declares them. HidDescriptorBuilder's slot-pool allocator routes
        // AddStick 3 → Rx/Ry and AddStick 4 → Slider/Dial; the runtime
        // classifier in ResolveSemantics cascades them into ThirdStick /
        // FourthStick. Consumers (PadForge Extended 3/4-stick configs) read
        // Profile.Sticks.Count to drive a per-slot write loop, so surfacing
        // the extra entries is what makes wire-level 8-axis configurations
        // observable end-to-end.
        if (l.ThirdStickX != null && l.ThirdStickY != null)
        {
            sticks.Add(new HMSimpleStick {
                XAxis = (HMAxis)((l.ThirdStickX.UsagePage << 8) | l.ThirdStickX.Usage),
                YAxis = (HMAxis)((l.ThirdStickY.UsagePage << 8) | l.ThirdStickY.Usage),
                Label = "Third stick"
            });
        }
        if (l.FourthStickX != null && l.FourthStickY != null)
        {
            sticks.Add(new HMSimpleStick {
                XAxis = (HMAxis)((l.FourthStickX.UsagePage << 8) | l.FourthStickX.Usage),
                YAxis = (HMAxis)((l.FourthStickY.UsagePage << 8) | l.FourthStickY.Usage),
                Label = "Fourth stick"
            });
        }
        return sticks;
    }

    private List<HMSimpleTrigger> GetSimpleTriggers()
    {
        var l = GetLayout();
        if (l == null) return new List<HMSimpleTrigger>();
        var triggers = new List<HMSimpleTrigger>();
        if (l.LeftTriggerAxis != HMAxis.None)
            triggers.Add(new HMSimpleTrigger {
                Axis = l.LeftTriggerAxis,
                Role = HMAxisRole.LeftTrigger,
                Label = "Left trigger"
            });
        if (l.RightTriggerAxis != HMAxis.None)
            triggers.Add(new HMSimpleTrigger {
                Axis = l.RightTriggerAxis,
                Role = HMAxisRole.RightTrigger,
                Label = "Right trigger"
            });
        return triggers;
    }

    public override string ToString() => $"{Id} ({Name})";

    // Simple-slot resolver. v1.3.13 (#23): previously this did a bare
    // HidReportBuilder.Parse(bytes) with no axisMap and no layout
    // semantics, so GetSimpleSticks/GetSimpleTriggers saw only the raw
    // HID-usage-code heuristic. For Sony-convention controllers (Z/Rz =
    // right stick, Rx/Ry = triggers) the heuristic takes the XInput
    // branch and classifies the axes backwards; the profile JSON's
    // axisMap / layout that declare the truth were ignored. DualSense /
    // DualShock 4 Bluetooth profiles emitted right-stick and trigger
    // axes swapped as a result.
    //
    // Fix: resolve through Inner.GetOrBuildReportBuilder(): the exact
    // builder the encoder consumes. It runs the heuristic, then applies
    // the profile's axisMap overrides, then ApplyLayoutSemantics. The
    // discovery surface (Profile.Sticks/Triggers) and the encode path
    // now read identical role assignments by construction, so they can
    // never disagree. Profiles with no axisMap and no layout fall
    // through to the unchanged heuristic.
    private HidReportBuilder? _layout;

    /// <summary>The value an axis takes at rest: 0.5 for a stick, a steering
    /// wheel or a rudder, 0 for a trigger or a pedal, and null for an axis
    /// the descriptor does not declare.</summary>
    internal double? RestOf(HMAxis axis) => GetLayout()?.RestOf(axis);

    private HidReportBuilder? GetLayout()
    {
        if (_layout != null) return _layout;
        if (Inner.GetDescriptorBytes() == null) return null;
        _layout = Inner.GetOrBuildReportBuilder();
        return _layout;
    }
}
