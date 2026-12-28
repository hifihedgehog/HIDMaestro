using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Text.Json.Serialization;

namespace HIDMaestro.Internal;

/// <summary>
/// A controller profile loaded from the profiles database.
/// Contains everything needed to masquerade as a specific real controller.
/// </summary>
public sealed class ControllerProfile
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = "";

    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    [JsonPropertyName("vendor")]
    public string Vendor { get; set; } = "";

    [JsonPropertyName("vid")]
    public string Vid { get; set; } = "";

    [JsonPropertyName("pid")]
    public string Pid { get; set; } = "";

    /// <summary>USB iSerialNumber string, when the device declares one.
    /// Valve's pads do; Sony's do not. Steam reads and logs it.</summary>
    [JsonPropertyName("serialString")]
    public string? SerialString { get; set; }

    /// <summary>2.4.4: the serial number a real device of this kind gives
    /// through HidD_GetSerialNumberString, or that it has none. On USB/IP
    /// Windows still names the device by the serial it reads while it
    /// enumerates it, <see cref="SerialString"/> or the identity's, and the
    /// HID reads after that get this one.</summary>
    [JsonPropertyName("serialNumber")]
    public SerialNumberSpec? SerialNumber { get; set; }

    /// <summary>USB iConfiguration string, when the configuration
    /// descriptor names one (the Deck calls its "Full-Speed").</summary>
    [JsonPropertyName("configurationString")]
    public string? ConfigurationString { get; set; }

    [JsonPropertyName("productString")]
    public string ProductString { get; set; } = "";

    [JsonPropertyName("manufacturerString")]
    public string? ManufacturerString { get; set; }

    [JsonPropertyName("type")]
    public string Type { get; set; } = "";

    [JsonPropertyName("connection")]
    public string Connection { get; set; } = "";

    /// <summary>v2.0.0: for <c>connection: "bluetooth"</c>, the transport a
    /// real device of this kind uses, <c>"classic"</c> (BR/EDR, enumerated
    /// under BTHENUM) or <c>"le"</c> (HID over GATT, under BTHLEDevice). The
    /// devnode carries the hardware and compatible IDs a real device of that
    /// transport carries (<see cref="PresentationPlan"/>). Default
    /// classic.</summary>
    [JsonPropertyName("bluetoothTransport")]
    public string? BluetoothTransport { get; set; }

    /// <summary>v2.0.0: who assigned the VID a Bluetooth device reports,
    /// the Device ID's vendor ID source: <c>"usb"</c> (the USB-IF, source 2,
    /// the default) or <c>"bluetooth"</c> (the Bluetooth SIG, source 1). It
    /// is the 0002 or 02 in front of the VID in the device's hardware
    /// IDs.</summary>
    [JsonPropertyName("bluetoothVendorIdSource")]
    public string? BluetoothVendorIdSource { get; set; }

    [JsonPropertyName("descriptor")]
    public string? Descriptor { get; set; }

    [JsonPropertyName("inputReportSize")]
    public int? InputReportSize { get; set; }

    /// <summary>The input report a data-only frame fills, SubmitRawReport's
    /// and SubmitState's legacy path, and the driver sends it as, for a
    /// device where the SDK's own choice is wrong: the report
    /// HidReportBuilder lays out, and for a keyboard or mouse that gets
    /// every report delivered, the descriptor's first input report. A hex
    /// byte such as "0x01", naming an input report the descriptor
    /// declares.</summary>
    [JsonPropertyName("dataReportId")]
    public string? DataReportId { get; set; }

    /// <summary>v1.3.5: HID device version (the <c>bcdDevice</c> field returned
    /// by <c>HidD_GetAttributes</c>). Defaults to 0x0100 when omitted, which is
    /// what most generic gamepad consumers expect for USB devices. Real Sony
    /// firmware reports 0 over Bluetooth and 0x0100 over USB; Chromium's
    /// <c>Dualshock4Controller::BusTypeFromVersionNumber</c> reads this exact
    /// value to decide whether to route vibration writes through the BT
    /// (Report 0x11) or USB (Report 0x05) code path. Profiles that emulate a
    /// real Sony BT controller MUST set this to 0 or browser-driven vibration
    /// silently dispatches to the wrong report ID and the bytes get dropped at
    /// the HID class layer.</summary>
    [JsonPropertyName("versionNumber")]
    public ushort? VersionNumber { get; set; }

    /// <summary>A key v1.10.0 profiles carry (PadForge discussion 476),
    /// kept so such a profile still loads. Since v2.0.0 no code reads it: an
    /// identity default matches on it by its JSON name and gives the profile
    /// the model that entry names (profiles/models/identity-defaults.json).</summary>
    [JsonInclude]
    [JsonPropertyName("sixaxisCompatible")]
    internal bool? CompatModelKey { get; set; }

    /// <summary>v1.3.5: fixed bytes the SDK overlays into the legacy input
    /// report after the descriptor-driven encoder fills it. Each entry is
    /// <c>{ "byte": N, "value": V }</c> and writes byte V at on-wire offset N.
    /// Used by Edge profiles to satisfy real-firmware status bytes that
    /// dualsense-tester (and any other parser that knows the Edge layout)
    /// reads to decide whether the device is in normal mode vs profile-edit
    /// mode: e.g. the activeProfile byte at struct offset 48 must be
    /// non-zero with bits 0-1 clear (real Sony firmware reports 0x80) or
    /// the page treats every frame as "controller in configuration mode."
    /// Applied AFTER <c>BuildReportInto</c> on the legacy path; the codec
    /// path declares the same constants as <c>uint8</c> fields with
    /// <c>initial</c> values directly inside <c>extendedReport.fields</c>
    /// (so they participate in CRC32 computation).</summary>
    [JsonPropertyName("inputDefaults")]
    public List<InputBytePatch>? InputDefaults { get; set; }

    /// <summary>The name of the device node: on UMDF2 the root devnode, the
    /// xinputhid path's SWD parent and the XUSB companion, as Device Manager
    /// shows them. Null means <see cref="ProductString"/>. The Game
    /// Controllers entry takes this name too unless <see cref="JoystickName"/>
    /// gives another.</summary>
    [JsonPropertyName("deviceDescription")]
    public string? DeviceDescription { get; set; }

    /// <summary>The name the SDK gives the HID device node: on UMDF2 the HID
    /// child under the device node, and every node under it. One node serves
    /// Device Manager and Windows.Gaming.Input there, and Windows.Gaming.Input
    /// reports this name for the controller, so a profile whose real device's
    /// Windows.Gaming.Input name differs from its HID node's Device Manager
    /// name sets the Windows.Gaming.Input name. On USB/IP Windows names the
    /// HID node from its own INF. Null leaves it the name Windows gives it on
    /// UMDF2 too, "HID-compliant game controller" for a game controller, as a
    /// real device's HID node has. Before 2.4.4 null meant the device node's
    /// name.</summary>
    [JsonPropertyName("hidDeviceDescription")]
    public string? HidDeviceDescription { get; set; }

    /// <summary>The name Game Controllers (joy.cpl) shows for the device. On
    /// both backends the SDK writes it as the identity's HKLM
    /// Joystick\OEM\VID_xxxx&amp;PID_xxxx OEMName while the virtual lives
    /// (<see cref="RegistryLedger.ClaimJoystickOem"/>), where Windows writes
    /// the name of a real device of the identity. A keyboard, mouse or
    /// digitizer gets no OEMName. Null means the device node's name
    /// (<see cref="DisplayName"/>).</summary>
    [JsonPropertyName("joystickName")]
    public string? JoystickName { get; set; }

    /// <summary>The Game Controllers names earlier HIDMaestro releases
    /// wrote for the profile's VID and PID. Windows copies the HKLM OEMName
    /// into the user's HKCU Joystick\OEM\VID_xxxx&amp;PID_xxxx key the first
    /// time Game Controllers shows a device the user's key names nothing
    /// for, keeps the copy, and reads it ahead of HKLM. So the create of a
    /// controller of this profile deletes the user's OEMName for the VID and
    /// PID when it is exactly one of these names, the value alone, and
    /// Windows copies the current name again
    /// (<see cref="RegistryLedger.ClaimJoystickOem"/>). A value that differs
    /// from every one, or one an active HMOemNameOverride holds, stays, and
    /// nothing is put back later. Null or empty means none.</summary>
    [JsonPropertyName("replacesJoystickNames")]
    public string[]? ReplacesJoystickNames { get; set; }

    [JsonPropertyName("triggerMode")]
    public string? TriggerMode { get; set; }

    [JsonPropertyName("driverMode")]
    public string? DriverMode { get; set; }

    /// <summary>PID override for hardware ID (driver matching only). Apps still see real PID.</summary>
    [JsonPropertyName("driverPid")]
    public string? DriverPid { get; set; }

    /// <summary>The PID the device's HID device reports in its attributes,
    /// hex as <c>pid</c>, when the HID device carries another PID than the
    /// device. Windows' GIP driver makes the HID device of every wired Xbox
    /// One and Series pad as 045E:02FF, whatever the pad's own PID, and
    /// XInput, DirectInput, hidapi and SDL read that PID. On
    /// UMDF2 the driver reports it to the HID class. On both backends the
    /// Game Controllers name (<see cref="JoystickName"/>) and the GameInput
    /// table are written under it, the key those programs read. The device
    /// node's hardware ID keeps <c>pid</c> or <c>driverPid</c>, and xinputhid
    /// binds there. Windows.Gaming.Input reads the HID device's IDs on
    /// UMDF2, so it reports this PID there, where on USB/IP it reports the
    /// GIP device's, the pad's own. Null means <c>pid</c>.</summary>
    [JsonPropertyName("hidPid")]
    public string? HidPid { get; set; }

    /// <summary>The version the HID device reports in its attributes when it
    /// differs from the device's: 0 for the HID devices Windows' GIP driver
    /// and its Xbox 360 driver, xusb22, make. The UMDF2 driver reports it. On
    /// USB/IP Windows' own drivers make the HID device and give it its
    /// version, so this key does nothing there. Null means
    /// <c>versionNumber</c>.</summary>
    [JsonPropertyName("hidVersionNumber")]
    public ushort? HidVersionNumber { get; set; }

    /// <summary>The product string the HID device reports with
    /// <see cref="HidPid"/>: Windows names the HID device of every wired Xbox
    /// One and Series pad "Controller (Xbox One For Windows)". The UMDF2
    /// driver reports it. On USB/IP Windows' own drivers make the HID device
    /// and name it, so this key does nothing there. Null means
    /// <c>productString</c>.</summary>
    [JsonPropertyName("hidProductString")]
    public string? HidProductString { get; set; }

    [JsonPropertyName("notes")]
    public string? Notes { get; set; }

    /// <summary>The descriptor read from the real device, kept beside the
    /// one the profile presents when the two differ. A record for the
    /// profile's author: no code reads it.</summary>
    [JsonPropertyName("nativeDescriptor")]
    public string? NativeDescriptor { get; set; }

    /// <summary>Optional button remapping table. Maps HMButton bit positions
    /// (index) to descriptor button indices (value). When present, BuildReport
    /// uses this to place semantic buttons (A, B, X, Y, LB, RB, etc.) at the
    /// correct descriptor positions for the profile's controller family.
    /// When null, identity mapping is assumed (bit N → descriptor button N).
    /// Example: Sony DS4 maps HMButton.A (bit 0) to descriptor button 2 (Cross).
    /// </summary>
    [JsonPropertyName("buttonMap")]
    public int[]? ButtonMap { get; set; }

    /// <summary>Optional trigger-to-button derivation. When a DS4 or DualSense
    /// trigger is nonzero, the corresponding digital button should also engage
    /// (real hardware reports both the analog axis and a digital button for L2/R2).
    /// Array of two descriptor button indices: [LT_button, RT_button].
    /// When present, BuildReport sets these buttons whenever the corresponding
    /// trigger axis is nonzero. When null, no derivation occurs.</summary>
    [JsonPropertyName("triggerButtons")]
    public int[]? TriggerButtons { get; set; }

    /// <summary>Optional axis semantic override. Maps HID usage codes to
    /// semantic roles when the default heuristic gets it wrong. Keys are
    /// HID usage codes (e.g. "0x32" for Z), values are semantic names:
    /// "leftStickX", "leftStickY", "rightStickX", "rightStickY",
    /// "leftTrigger", "rightTrigger". When present, overrides
    /// ResolveSemantics for the specified usages. When null, the default
    /// heuristic applies (which assumes Z=trigger, Rz=trigger).
    /// Sony profiles need this because Z/Rz = right stick, Rx/Ry = triggers.
    /// </summary>
    [JsonPropertyName("axisMap")]
    public Dictionary<string, string>? AxisMap { get; set; }

    /// <summary>v2.0.0: the wire value a descriptor-path axis carries at
    /// 0.5, by axis name (<c>"X"</c>, <c>"Rz"</c>), for a device whose hosts
    /// read its sticks at rest somewhere other than the field's midpoint.
    /// The field then runs from its logical minimum at 0 through the center
    /// at 0.5 to its logical maximum at 1, each half on its own slope. SDL's
    /// Luna driver reads a stick byte of exactly 0x7F as zero
    /// (SDL_hidapi_luna.c), so the two Luna profiles center their sticks
    /// there. Absent, an axis has no center of its own.</summary>
    [JsonPropertyName("axisCenters")]
    public Dictionary<string, int>? AxisCenters { get; set; }

    /// <summary>v2.4.4: the descriptor-path axes whose value 0 is the high
    /// end of their field, by axis name, because the real device counts that
    /// way: a released pedal of most racing wheels and an idle throttle of
    /// most flight sticks report their field's maximum. The report carries
    /// 1 - value, and an axis a program leaves out rests at that end. Absent,
    /// every axis grows with its value.</summary>
    [JsonPropertyName("axesThatCountDown")]
    public List<string>? AxesThatCountDown { get; set; }

    /// <summary>v2.4.4: what a descriptor-path report holds in the bytes its
    /// descriptor leaves to the vendor, where the real device puts more there
    /// than zeros: a wheel's separate pedal values beside the one axis both
    /// pedals share, the 16-bit steering and pedals of a wheel that reports
    /// as a PlayStation 4 controller, a status byte. Each entry is a constant
    /// or follows one of the axes. A raw report goes out as the program wrote
    /// it.</summary>
    [JsonPropertyName("vendorBytes")]
    public List<VendorByteSpec>? VendorBytes { get; set; }

    /// <summary>Optional SDL gamepad mapping body for profiles SDL's own
    /// database does not cover.
    ///
    /// <para>SDL promotes a joystick to its gamepad layer only when a
    /// mapping exists for the device's GUID. SDL synthesizes one for
    /// devices its HIDAPI, RawInput, WGI or XInput backends claim, but a
    /// device that reaches SDL through DirectInput gets a mapping only
    /// from the database (SDL_gamepad_db.h) or from the application. A
    /// pad too new to be in that database, or one whose vendor protocol
    /// SDL drives over a transport a HID profile cannot offer, therefore
    /// enumerates as a nameless joystick with no button roles.</para>
    ///
    /// <para>This field holds everything after the GUID and name in an
    /// SDL mapping string, ending in a trailing comma, e.g.
    /// <c>"a:b0,b:b1,...,platform:Windows,"</c>. The GUID is per-device
    /// and only exists once SDL has enumerated the pad, so consumers
    /// prepend it themselves: read
    /// <c>SDL_GetJoystickGUIDForID</c>, format it, and pass
    /// <c>$"{guid},{profile.Name},{profile.SdlMapping}"</c> to
    /// <c>SDL_AddGamepadMapping</c>. See
    /// <see cref="HIDMaestro.HMProfile.SdlMapping"/>.</para></summary>
    [JsonPropertyName("sdlMapping")]
    public string? SdlMapping { get; set; }

    /// <summary>v1.3.9: structured per-profile physical-design declaration.
    /// Discriminated by <c>kind</c>; concrete shape depends on the kind
    /// (gamepad / joystick / flight_stick / hotas / wheel / pedals / etc.).
    /// When present, <see cref="HIDMaestro.HMProfile.Layout"/> exposes the
    /// typed record and the simple <c>StickCount</c> / <c>TriggerCount</c>
    /// derived views read from this rather than the descriptor heuristic.
    /// When absent, classic classifier-derived behavior applies: backward
    /// compatible with v1.3.8 and earlier.</summary>
    [JsonPropertyName("layout")]
    public HMLayout? Layout { get; set; }

    /// <summary>v2.0.0: how the device reaches XInput and what its XUSB
    /// companion answers (<see cref="XInputSpec"/>). Absent, the presentation
    /// comes from <c>driverMode: "xinputhid"</c> or the identity defaults
    /// (<see cref="XInputPresentation.Resolve"/>).</summary>
    [JsonPropertyName("xinput")]
    public XInputSpec? XInput { get; set; }

    /// <summary>v1.3.5: optional vendor-blob input report layout. When present,
    /// the SDK emits this report ID via VendorBlobCodec instead of the
    /// descriptor's first declared input. Used for protocols where the
    /// descriptor declares an opaque vendor blob (Sony BT 0x31 / 0x11, etc.).</summary>
    [JsonPropertyName("extendedReport")]
    public ExtendedReportSpec? ExtendedReport { get; set; }

    /// <summary>v1.3.5: optional vendor-blob output report layout. When
    /// present, the SDK decodes incoming output reports of the declared
    /// report ID and surfaces parsed-field events via HMController.OutputDecoded.</summary>
    [JsonPropertyName("extendedOutputReport")]
    public ExtendedReportSpec? ExtendedOutputReport { get; set; }

    /// <summary>Issue #39. The device's default backend. Absent or
    /// <c>"umdf2"</c>: both backends present the device, and the UMDF2
    /// driver is the default where Windows installs it. <c>"usbip"</c>: the
    /// device has interfaces or a report path the UMDF2 driver cannot
    /// present, such as a composite USB persona's audio interfaces, and it
    /// runs on the USB/IP backend on every machine.
    ///
    /// <para>This is a property of the DEVICE the profile describes, not
    /// a mode switch on an existing one. A profile that presented four
    /// interfaces on machines with the backend and one without would
    /// name a device plus a machine state. Composite personas therefore
    /// ship as separate profiles. A program picks the backend of any other
    /// profile per create (HMBackend).</para></summary>
    [JsonPropertyName("backend")]
    public string? Backend { get; set; }

    /// <summary>Issue #39. The USB device this profile presents on the
    /// USB/IP backend: authored descriptors, or pins over the presentation
    /// derived from the profile (<see cref="Usbip.UsbPresentation"/>). Null
    /// for a profile that takes the derived presentation whole. The UMDF2
    /// backend does not read it: Windows composes that device's
    /// configuration itself.</summary>
    [JsonPropertyName("usbConfiguration")]
    public UsbConfigurationSpec? UsbConfiguration { get; set; }

    /// <summary>The identity of the catalog's GIP model this profile
    /// presents on the USB/IP backend when it reaches XInput through
    /// xinputhid (<see cref="Usbip.GipFunction"/>). The UMDF2 backend does
    /// not read it.</summary>
    [JsonPropertyName("gip")]
    public Usbip.GipSpec? Gip { get; set; }

    /// <summary>The HID device a Bluetooth pad that reaches XInput through
    /// xinputhid is over the air (<see cref="BluetoothHidSpec"/>), which the
    /// profile presents on both backends with xinputhid on the device's
    /// transport node.</summary>
    [JsonPropertyName("bluetoothHid")]
    public BluetoothHidSpec? BluetoothHid { get; set; }

    /// <summary>True for a Bluetooth identity
    /// (<c>connection: "bluetooth"</c>).</summary>
    [JsonIgnore]
    internal bool IsBluetooth => string.Equals(Connection, "bluetooth", StringComparison.OrdinalIgnoreCase);

    /// <summary>True for a Bluetooth identity whose transport is Bluetooth
    /// LE (<c>bluetoothTransport: "le"</c>), false for classic, the
    /// default.</summary>
    [JsonIgnore]
    internal bool IsBluetoothLe => IsBluetooth && string.Equals(BluetoothTransport, "le", StringComparison.OrdinalIgnoreCase);

    /// <summary>True when the profile presents its
    /// <see cref="BluetoothHid"/> device on the USB/IP backend: a Bluetooth
    /// identity that reaches XInput through xinputhid, carries the block and
    /// authors no USB device of its own.</summary>
    [JsonIgnore]
    internal bool PresentsBluetoothHid =>
        BluetoothHid != null && IsBluetooth && UsbConfiguration == null && XInputPresentation.Resolve(this).Xinputhid;

    /// <summary><see cref="PresentsBluetoothHid"/> for the UMDF2 backend,
    /// which presents the profile's own descriptor instead when the block
    /// says it is the USB/IP backend's
    /// (<see cref="BluetoothHidSpec.Backend"/>).</summary>
    [JsonIgnore]
    internal bool PresentsBluetoothHidOnUmdf2 => PresentsBluetoothHid && BluetoothHid!.Backend == null;

    /// <summary>Set on the form <see cref="BluetoothHidForm"/> builds: the
    /// device takes xinputhid on its transport node, as Windows installs it
    /// for a Bluetooth pad (<see cref="Usbip.UsbNodeStamp"/> on USB/IP,
    /// <see cref="PresentationPlan.XinputBusHardwareId"/> on UMDF2). The form
    /// itself names no XInput presentation, so every other reader sees a
    /// plain HID device.</summary>
    [JsonIgnore]
    internal bool XinputhidOnTransport { get; private set; }

    /// <summary>Set on the form <see cref="BluetoothHidForm"/> builds when
    /// the profile's own descriptor numbers no reports and the Bluetooth
    /// one does: a program reads the profile's output report, the rumble
    /// xinputhid writes, with the first payload byte as the packet's ID, and
    /// <see cref="HIDMaestro.HMController.OutputReceived"/> hands it the same
    /// packet from this form, the report without its Bluetooth report
    /// ID.</summary>
    [JsonIgnore]
    internal bool UnnumberedOutputs { get; private set; }

    /// <summary>Whether a pad with xinputhid on its transport node sends its
    /// Guide button in a report of its own, outside the layout report, as the
    /// One S pad does over Bluetooth. A button map that places the button in
    /// the layout report says it does not.</summary>
    [JsonIgnore]
    internal bool GuideInItsOwnReport =>
        XinputhidOnTransport && !(ButtonMap is { Length: > 10 } map && map[10] >= 0) && GetOrBuildReportBuilder().GuideReport != null;

    private ControllerProfile? _bluetoothHidForm;

    /// <summary>The profile a device of this profile runs when it presents
    /// its <see cref="BluetoothHid"/> device: a
    /// copy with that block's descriptor, button and axis maps, version and
    /// product string in place of the profile's own, no XInput presentation
    /// of its own and <see cref="XinputhidOnTransport"/> set. Checked as a
    /// profile load checks one, and kept.</summary>
    internal ControllerProfile BluetoothHidForm()
    {
        if (_bluetoothHidForm is { } built) return built;
        var block = BluetoothHid ?? throw new ProfileDefectException("$.bluetoothHid", "is required for the Bluetooth HID form.");
        var p = Clone();
        var output = p.ExtendedOutputReport;
        p.DropReportFormat();
        p.Descriptor = block.Descriptor;
        p.ButtonMap = (int[]?)block.ButtonMap?.Clone();
        p.AxisMap = block.AxisMap == null ? null : new Dictionary<string, string>(block.AxisMap, StringComparer.Ordinal);
        if (block.VersionNumber is { } version) p.VersionNumber = version;
        if (block.ProductString != null) p.ProductString = block.ProductString;
        // The form is the pad's HID device and nothing else: the GIP
        // identity, driver PID and the wired HID device's attributes belong
        // to presentations it is not.
        p.DriverMode = null;
        p.DriverPid = null;
        p.HidPid = null;
        p.HidVersionNumber = null;
        p.HidProductString = null;
        p.Gip = null;
        p.BluetoothHid = null;
        p.XInput = new XInputSpec();
        p.XinputhidOnTransport = true;
        p.UnnumberedOutputs = HasDescriptor && !GetOrBuildReportMap().UsesReportIds;
        // A program then reads this form's packets in the shape of the
        // profile's own output report, and what says how to read that one
        // holds here too.
        if (p.UnnumberedOutputs) p.ExtendedOutputReport = output;
        p.Registry = Registry;
        p.OutsideCatalog = OutsideCatalog;
        p.ValidateAtLoad();
        p.ResolveForCreate();
        return _bluetoothHidForm = p;
    }

    /// <summary>Drops what describes the reports of a descriptor this copy
    /// no longer has, for both forms. These are the keys a builder drops with
    /// a replaced descriptor
    /// (<see cref="HIDMaestro.HMProfileBuilder.Descriptor(byte[])"/> lists
    /// them): where each control sits and how its field counts, fixed bytes,
    /// the report a frame fills, the reports a codec or a state block builds,
    /// the answers for its feature reports, and the USB device whose HID
    /// class descriptor declares its length. The identity, the names, the
    /// presentation, the backend and the model the profile names depend on no
    /// descriptor and stay.</summary>
    private void DropReportFormat()
    {
        InputReportSize = null;
        DataReportId = null;
        Layout = null;
        ButtonMap = null;
        TriggerButtons = null;
        AxisMap = null;
        TriggerMode = null;
        AxisCenters = null;
        AxesThatCountDown = null;
        InputDefaults = null;
        VendorBytes = null;
        SdlMapping = null;
        ExtendedReport = null;
        ExtendedOutputReport = null;
        CompatModelKey = null;
        FeatureStubs = null;
        ValueSources = null;
        NativeDescriptor = null;
        UsbConfiguration = null;
        // A stream that reads a protocol's registers goes with the protocol.
        // One with a period of its own is the device's and stays.
        if (Stream is { PeriodRegister: not null } or { While: not null }) Stream = null;
        Protocol = null;
        StateBlock = null;
        StateBlockFields = null;
        InputReports = null;
        LiveFeatureReports = null;
        _model = null;
    }

    /// <summary>The report format of the pad a copy made in code was made
    /// from, when xinputhid reads that one: its descriptor and maps. Null
    /// for every other profile. <see cref="XinputhidForm"/> takes
    /// it.</summary>
    [JsonIgnore]
    internal (string Descriptor, int[]? ButtonMap, Dictionary<string, string>? AxisMap)? CopiedFormat { get; set; }

    /// <summary>This profile's own format, or the one of the pad it was
    /// copied from, whichever xinputhid reads.</summary>
    internal (string Descriptor, int[]? ButtonMap, Dictionary<string, string>? AxisMap)? FormatForXinputhid() =>
        HasDescriptor && XinputhidLayout.Reads(GetOrBuildReportBuilder()) ? (Descriptor!, ButtonMap, AxisMap) : CopiedFormat;

    /// <summary>True when xinputhid would sit on this profile's HID device
    /// on the UMDF2 backend and cannot read the profile's own descriptor
    /// (<see cref="XinputhidLayout"/>). The device then takes a format it
    /// reads, and a program's states and raw frames are carried over to
    /// it.</summary>
    [JsonIgnore]
    internal bool PresentsXinputhidForm =>
        HasDescriptor && !RequiresUsbipBackend && ExtendedReport == null && StateBlock == null && !PresentsBluetoothHidOnUmdf2
        && XInputPresentation.Resolve(this).Xinputhid && !XinputhidLayout.Reads(GetOrBuildReportBuilder());

    private ControllerProfile? _xinputhidForm;

    /// <summary>The profile a device of this profile runs on the UMDF2
    /// backend when <see cref="PresentsXinputhidForm"/> says so: a copy with
    /// the format of the pad it was copied from, or the one Windows gives an
    /// Xbox One pad. Checked as a profile load checks one, and
    /// kept.</summary>
    internal ControllerProfile XinputhidForm()
    {
        if (_xinputhidForm is { } built) return built;
        var (descriptor, buttons, axes) = CopiedFormat ?? (XinputhidLayout.Descriptor, null, null);
        var p = Clone();
        p.DropReportFormat();
        p.Descriptor = descriptor;
        p.ButtonMap = (int[]?)buttons?.Clone();
        p.AxisMap = axes == null ? null : new Dictionary<string, string>(axes, StringComparer.Ordinal);
        p.Registry = Registry;
        p.OutsideCatalog = OutsideCatalog;
        p.ValidateAtLoad();
        p.ResolveForCreate();
        return _xinputhidForm = p;
    }

    /// <summary>The profile a device of this profile runs on the UMDF2
    /// backend: this one, the Bluetooth device of an Xbox pad
    /// (<see cref="BluetoothHidForm"/>), or one xinputhid can read
    /// (<see cref="XinputhidForm"/>).</summary>
    internal ControllerProfile Umdf2Form() =>
        PresentsBluetoothHidOnUmdf2 ? BluetoothHidForm() : PresentsXinputhidForm ? XinputhidForm() : this;

    /// <summary>v2.0.0: how the device behaves beyond its descriptors: its
    /// registers, the commands it takes and the replies they draw, when it
    /// reports and how often, its output decoders, and when it stops
    /// answering (design note, mechanism 3). Null for a device that reports
    /// whatever is submitted as it is submitted. The model groups are read by
    /// the shared parse (<see cref="ProfilePrograms"/>), the one the build
    /// tool runs, not by this object's own JSON context.</summary>
    [JsonIgnore]
    [JsonPropertyName("protocol")]
    public ProtocolSpec? Protocol { get; set; }

    /// <summary>v2.0.0: the bytes SubmitState fills for a device that builds
    /// its own reports (mechanism 2).</summary>
    [JsonIgnore]
    [JsonPropertyName("stateBlock")]
    public StateBlockSpec? StateBlock { get; set; }

    /// <summary>v2.0.0: <see cref="StateBlock"/>'s field list in the codec
    /// vocabulary, read from its <c>fields</c>.</summary>
    [JsonIgnore]
    public List<FieldSpec>? StateBlockFields { get; set; }

    /// <summary>v2.0.0: the reports a device builds from its state block.</summary>
    [JsonIgnore]
    [JsonPropertyName("inputReports")]
    public List<InputReportSpec>? InputReports { get; set; }

    /// <summary>v2.0.0: feature reports whose answer is the current state.</summary>
    [JsonIgnore]
    [JsonPropertyName("liveFeatureReports")]
    public List<LiveFeatureReportSpec>? LiveFeatureReports { get; set; }

    /// <summary>v2.0.0: the device keeps reporting while the consumer is
    /// quiet, as the real device streams. See <see cref="StreamSpec"/>.</summary>
    [JsonPropertyName("stream")]
    public StreamSpec? Stream { get; set; }

    private CompiledModel? _model;

    /// <summary>The model groups compiled into the validated form, once per
    /// profile instance. Throws <see cref="Programs.FormException"/> with the
    /// JSON path of a value it refuses.</summary>
    internal CompiledModel GetOrCompileModel() =>
        _model ??= ModelCompiler.Compile(new DeviceModelGroups
        {
            Protocol = Protocol, StateBlock = StateBlock, InputReports = InputReports, LiveFeatureReports = LiveFeatureReports,
        });

    /// <summary>True when the device builds its reports from a state block
    /// it takes at SubmitState, so a raw submit is a state block too.</summary>
    [JsonIgnore]
    public bool BuildsItsOwnReports => InputReports is { Count: > 0 };

    /// <summary>Reads a profile file: the profile through the SDK's context,
    /// and its model groups through the shared parse the build tool runs.</summary>
    internal static ControllerProfile? Parse(ReadOnlyMemory<byte> utf8)
    {
        utf8 = ProfilePrograms.WithoutBom(utf8);
        var profile = JsonSerializer.Deserialize(utf8.Span, HMJsonContext.Default.ControllerProfile);
        if (profile == null) return null;
        profile.ReadModelGroups(utf8);
        return profile;
    }

    /// <summary>Reads the model groups (protocol, stateBlock, inputReports,
    /// liveFeatureReports) of the profile's file through the shared parse
    /// the build tool runs, which this object's own JSON context leaves
    /// out. A value the parse refuses throws
    /// <see cref="InvalidOperationException"/> worded for
    /// <see cref="ProfileDefects.Locate"/>, so a profile load lists it at
    /// its path.</summary>
    internal void ReadModelGroups(ReadOnlyMemory<byte> utf8)
    {
        DeviceModelGroups groups;
        try { groups = ProfilePrograms.Read(ProfilePrograms.WithoutBom(utf8)); }
        catch (Programs.FormException e) { throw new InvalidOperationException(e.ForProfile(Id), e); }
        TakeModelGroups(groups);
    }

    /// <summary><see cref="ReadModelGroups(ReadOnlyMemory{byte})"/> from a
    /// document already parsed.</summary>
    internal void ReadModelGroups(JsonElement root)
    {
        DeviceModelGroups groups;
        try { groups = ProfilePrograms.Read(root); }
        catch (Programs.FormException e) { throw new InvalidOperationException(e.ForProfile(Id), e); }
        TakeModelGroups(groups);
    }

    private void TakeModelGroups(DeviceModelGroups groups)
    {
        Protocol = groups.Protocol;
        StateBlock = groups.StateBlock;
        InputReports = groups.InputReports;
        LiveFeatureReports = groups.LiveFeatureReports;
        try
        {
            StateBlockFields = groups.StateBlock?.Fields is { } fields
                ? fields.Deserialize(HMJsonContext.Default.ListFieldSpec) : null;
        }
        catch (JsonException j)
        {
            // The fields are read from their own node, so the reader's path
            // starts inside them.
            string inner = string.IsNullOrEmpty(j.Path) || j.Path == "$" ? "" : j.Path[1..];
            throw new JsonException(j.Message, "$.stateBlock.fields" + inner, j.LineNumber, j.BytePositionInLine, j);
        }
        _model = null;
    }

    /// <summary>Issue #56. Feature-report answers this persona serves, for
    /// a device whose claiming software interrogates it over
    /// GET_REPORT(Feature). Only meaningful on the <c>usbip</c> backend;
    /// see <see cref="Usbip.FeatureStubTable"/> for the keying rules.</summary>
    [JsonPropertyName("featureStubs")]
    public FeatureStubSpec? FeatureStubs { get; set; }

    /// <summary>v2.0.0: the named per-controller values a feature answer's
    /// patches read beyond the built-in <c>index</c> and <c>serial</c>, such
    /// as a <c>keyedHexFile</c> (<see cref="ValueSourceSpec"/>).</summary>
    [JsonPropertyName("valueSources")]
    public Dictionary<string, ValueSourceSpec>? ValueSources { get; set; }

    /// <summary>True when the profile's backend is <c>"usbip"</c>: only
    /// the USB/IP backend presents its device.</summary>
    [JsonIgnore]
    public bool RequiresUsbipBackend =>
        Backend?.Equals("usbip", StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>True for a USB/IP persona with no HID interface: one of its
    /// interfaces is named <c>"xusb"</c> (<see cref="UsbInterfaceSpec.Function"/>),
    /// and the profile's reports travel on that interface's interrupt
    /// endpoints. Such a profile carries no <c>descriptor</c> and is
    /// deployable without one. Every other profile needs its
    /// descriptor.</summary>
    [JsonIgnore]
    internal bool ReportsOnXusbInterface =>
        RequiresUsbipBackend && UsbConfiguration?.Interfaces is { } interfaces
        && interfaces.Exists(x => x?.Function == "xusb");

    /// <summary>True for a USB/IP persona with no HID interface whose
    /// reports travel on a GIP data interface: one of its interfaces is
    /// named <c>"gip"</c> (<see cref="UsbInterfaceSpec.Function"/>). Such a
    /// profile carries no <c>descriptor</c> and builds every message it
    /// sends from its state block and protocol.</summary>
    [JsonIgnore]
    internal bool ReportsOnGipInterface =>
        RequiresUsbipBackend && UsbConfiguration?.Interfaces is { } interfaces
        && interfaces.Exists(x => x?.Function == "gip");

    /// <summary>v2.0.0: check the profile's port blocks. They fit their
    /// reports, an output report's ports pair with the input report's, every
    /// port field compiles, and a report's own fields leave the blocks to
    /// them. Throws <see cref="InvalidOperationException"/> naming the JSON
    /// path.</summary>
    internal void ValidatePorts()
    {
        var input = PortLayout.Of(ExtendedReport, $"Profile '{Id}': extendedReport", output: false);
        var output = PortLayout.Of(ExtendedOutputReport, $"Profile '{Id}': extendedOutputReport", output: true);
        // The SDK composes a report with ports from the port blocks and the
        // status flags, and encodes none of the report's own fields: those
        // take their values from one gamepad state, where each port has its
        // own. Device-wide status bits are ports.status.flags.
        if (input != null && ExtendedReport!.Fields is { Count: > 0 } beside)
            throw new InvalidOperationException(
                $"Profile '{Id}': extendedReport.fields[0] ('{beside[0].Type}') is beside ports. A report with ports is " +
                "written from its port blocks alone, so the field would never be written. Move it into ports.fields.");
        if (output == null) return;
        if (input == null)
            throw new InvalidOperationException(
                $"Profile '{Id}': extendedOutputReport.ports needs extendedReport.ports, which number the ports.");
        if (output.Count != input.Count)
            throw new InvalidOperationException(
                $"Profile '{Id}': extendedOutputReport.ports.count {output.Count} differs from extendedReport.ports.count {input.Count}.");
        // A report whose ports end past the output ring's data bytes never
        // reaches the ports whole.
        int extent = output.BlockAt(output.Count);
        if (extent - 1 > OutputRingData)
            throw new InvalidOperationException(
                $"Profile '{Id}': extendedOutputReport.ports end at byte {extent}. An output report reaches the SDK " +
                $"with at most {OutputRingData} bytes after its report ID.");
        // An output report's own fields are decoded beside its ports, each
        // under its own name, so none may read a block's bytes.
        var prog = VendorBlobProgram.Get(ExtendedOutputReport!);
        int blocksLo = output.Offset, blocksHi = extent - 1;
        for (int i = 0; i < prog.Fields.Length; i++)
        {
            if (prog.Fields[i].Op == VendorBlobProgram.FieldOp.Crc32 && prog.Fields[i].CrcDst < 0) continue;
            var (lo, hi) = VendorBlobProgram.Extent(in prog.Fields[i], ExtendedOutputReport!.Size);
            if (lo <= blocksHi && hi >= blocksLo)
                throw new InvalidOperationException(
                    $"Profile '{Id}': extendedOutputReport.fields[{i}] ('{prog.Fields[i].Src.Type}') at bytes {lo}-{hi} " +
                    $"overlaps the port blocks at bytes {blocksLo}-{blocksHi}.");
        }
        output.PrepareOutput($"Profile '{Id}': extendedOutputReport");
    }

    /// <summary>The output ring keeps a report's first byte apart and holds
    /// at most this many bytes after it, on both transports (driver.h
    /// HIDMAESTRO_OUTPUT_SLOT_DATA_CAP).</summary>
    private const int OutputRingData = SharedMemoryIO.OUTPUT_SLOT_SIZE - SharedMemoryIO.OUTPUT_SLOT_OFFSET_DATA;

    /// <summary>A dataReportId must be a hex byte that names an input report
    /// of the profile's descriptor, and is refused beside an always-armed
    /// extendedReport, whose report the data frames fill instead.</summary>
    private void ValidateDataReport()
    {
        if (DataReportId == null) return;
        if (ExtendedReport is { AlwaysArmed: true })
            throw new InvalidOperationException(
                $"Profile '{Id}': dataReportId \"{DataReportId}\" is ignored beside extendedReport.alwaysArmed, " +
                $"whose report {ExtendedReport.ReportId} data frames fill. Remove dataReportId.");
        byte id;
        try { id = ReportIds.Parse(DataReportId); }
        catch (Exception e) when (e is FormatException or OverflowException)
        {
            throw new InvalidOperationException($"Profile '{Id}': dataReportId \"{DataReportId}\" is not a hex byte.");
        }
        if (GetOrBuildReportMap().Find(HidReportKind.Input, id) == null)
            throw new InvalidOperationException(
                $"Profile '{Id}': dataReportId 0x{id:X2} is not an input report of the profile's descriptor.");
    }

    /// <summary>v2.0.0: check the profile's vendor-blob reports, the top
    /// level of <see cref="ExtendedReport"/> and <see cref="ExtendedOutputReport"/>,
    /// with the field rules <see cref="VendorBlobProgram.Check"/> applies to
    /// port blocks. An input report the SDK sends must fit the input report
    /// lane, which carries it whole or not at all: the extended lane up to
    /// 80 bytes, the wide frames section up to 1024.</summary>
    private void ValidateExtendedReports()
    {
        CheckExtendedReport(ExtendedReport, "extendedReport", output: false);
        CheckExtendedReport(ExtendedOutputReport, "extendedOutputReport", output: true);
        // 2.4.0: past the extended lane's 80 bytes, the wide frames section
        // carries the report whole, where the device's reader takes it.
        if (SendsExtendedReport && ExtendedReport!.Size > SharedMemoryIO.WIDE_FRAME_CAP)
            throw new InvalidOperationException(
                $"Profile '{Id}': extendedReport.size {ExtendedReport.Size} is larger than the {SharedMemoryIO.WIDE_FRAME_CAP} " +
                "bytes the input report lane carries.");
        CheckSendRule();
    }

    /// <summary>Whether the profile's <see cref="ExtendedReport"/> goes out:
    /// from the first frame, or once the host has asked for it. Without
    /// either key the layout is never used, and SubmitState fills the
    /// descriptor's own fields.</summary>
    [JsonIgnore]
    internal bool SendsExtendedReport =>
        ExtendedReport is { } e && (e.AlwaysArmed || e.Ports != null || e.ArmOn is { Count: > 0 });

    /// <summary>Why no program can read the report <see cref="ExtendedReport"/>
    /// sends, or null. A program gets the input reports the descriptor
    /// declares, each at its declared length. On 2.4.3 a copy of the
    /// dualsense profile that sent report 0x77, or its 64-byte report at 63
    /// or 65 bytes, was created on either backend and delivered nothing.
    /// <para>The load lists it and keeps the profile. Such a file loaded
    /// before, and frames from <c>SubmitRawReport</c> can still reach the
    /// device.</para>
    /// <para>Nothing is compared where the HID class does not carry this
    /// report: a profile with no descriptor, a device that builds its
    /// reports from <c>inputReports</c>, and a device WinUSB is bound to,
    /// as the GameCube adapter, which declares 38 bytes and sends
    /// 37.</para></summary>
    internal (string JsonPath, string Reason)? SentReportProblem()
    {
        if (!SendsExtendedReport || !HasDescriptor || BuildsItsOwnReports || UsbConfiguration?.WinUsb != null) return null;
        byte id = ExtendedReport!.ReportIdByte;
        var declared = GetOrBuildReportMap().Find(HidReportKind.Input, id);
        if (declared == null)
            return ("$.extendedReport.reportId",
                    $"0x{id:X2} is not an input report of the profile's descriptor, so no program receives it.");
        if (declared.FrameBytes != ExtendedReport.Size)
            return ("$.extendedReport.size",
                    $"{ExtendedReport.Size} is not the length the descriptor declares for input report 0x{id:X2}, which is {declared.FrameBytes} bytes" +
                    $"{(id != 0 ? " with its ID" : "")}, so no program receives it.");
        return null;
    }

    /// <summary>Issue #72: <c>extendedReport.send</c>. <c>"clock"</c> is
    /// refused wherever the device clock cannot carry every report the
    /// consumer's frames make: without a fixed period of its own, on a
    /// device whose reports something else sends, and on a keyboard or
    /// mouse, which delivers every report in order where a clock sends the
    /// latest.</summary>
    private void CheckSendRule()
    {
        if (ExtendedOutputReport?.Send != null)
            throw new ProfileDefectException("$.extendedOutputReport.send",
                "an output report goes out when the host writes it. The send rule belongs to extendedReport.");
        var spec = ExtendedReport;
        if (spec?.Send is not { } send || send == ExtendedReportSpec.SendSubmit) return;
        const string at = "$.extendedReport.send";
        if (send != ExtendedReportSpec.SendClock)
            throw new ProfileDefectException(at, $"\"{send}\" is not one of submit, clock.");
        if (spec.IdleFrameIntervalMs < 1)
            throw new ProfileDefectException(at, "\"clock\" needs extendedReport.idleFrameIntervalMs, the period the device reports on.");
        if (Stream != null)
            throw new ProfileDefectException(at, "\"clock\" takes its period from extendedReport.idleFrameIntervalMs. A stream's condition or period register would stop or move the clock.");
        if (spec.Ports != null)
            throw new ProfileDefectException(at, "\"clock\" does not go with extendedReport.ports: each port's frame goes out as the consumer sends it.");
        if (StateBlock != null || BuildsItsOwnReports)
            throw new ProfileDefectException(at, "\"clock\" does not go with a state block: the device builds its reports on its protocol's clock already.");
        if (Protocol?.Input != null)
            throw new ProfileDefectException(at, "\"clock\" does not go with protocol.input, which sends the device's reports.");
        if (IsNoJoystick || (HasDescriptor && DeliversEveryReport(GetOrBuildKeyboardMousePacker())))
            throw new ProfileDefectException(at, "\"clock\" does not go with a keyboard, mouse, touchscreen, touchpad or pen, which delivers every report in order. A clock sends the latest.");
    }

    /// <summary>Issue #80: an output report's framings. Each rule reads a
    /// byte inside the report that no framing moves, each moves at least one
    /// field and no field onto the report ID, names only fields the report
    /// has, and lays out a report that passes the same field checks as the
    /// main framing. A report with ports or packed fields takes no framing:
    /// their positions are not bytes a framing moves.</summary>
    private void CheckFramings(ExtendedReportSpec spec, string name, bool output)
    {
        if (spec.Framings is not { } framings) return;
        string at = $"$.{name}.framings";
        if (!output)
            throw new ProfileDefectException(at, "a framing is how a host writes an output report. It belongs to extendedOutputReport.");
        if (spec.Ports != null)
            throw new ProfileDefectException(at, "a report with ports takes no framing: its port blocks keep their places.");
        for (int i = 0; i < spec.Fields.Count; i++)
            if (spec.Fields[i]?.Parts != null)
                throw new ProfileDefectException(at, $"fields[{i}] is a packed field, whose parts a framing does not move.");
        for (int i = 0; i < framings.Count; i++)
        {
            string f = $"{at}[{i}]";
            var framing = framings[i] ?? throw new ProfileDefectException(f, "is null.");
            var rule = framing.When ?? throw new ProfileDefectException($"{f}.when", "is missing.");
            if (rule.Byte < 1 || rule.Byte >= spec.Size)
                throw new ProfileDefectException($"{f}.when.byte", $"{rule.Byte} is not a byte after the report ID inside size {spec.Size}.");
            if (rule.Mask < 1 || rule.Mask > 0xFF)
                throw new ProfileDefectException($"{f}.when.mask", $"{rule.Mask} is not 1 to 255.");
            if (rule.Value < 0 || (rule.Value & ~rule.Mask) != 0)
                throw new ProfileDefectException($"{f}.when.value", $"{rule.Value} has bits outside mask {rule.Mask}, so no report matches.");
            if (framing.Shift == 0)
                throw new ProfileDefectException($"{f}.shift", "0 lays the report out as its fields do.");
            if (framing.From < 1 || framing.From >= spec.Size)
                throw new ProfileDefectException($"{f}.from", $"{framing.From} is not a byte after the report ID inside size {spec.Size}.");
            if (rule.Byte >= framing.From)
                throw new ProfileDefectException($"{f}.when.byte",
                    $"{rule.Byte} is at or after from {framing.From}, so the framing would move the byte its own rule reads.");
            if (framing.Omit != null)
                foreach (var omitted in framing.Omit)
                    if (!spec.Fields.Exists(x => x?.Semantic == omitted))
                        throw new ProfileDefectException($"{f}.omit", $"\"{omitted}\" names no field of the report.");
            int moved = 0;
            foreach (var x in spec.Fields)
            {
                if (x == null || x.Type == "crc32-le" || ExtendedReportSpec.FirstByte(x) is not int first || first < framing.From) continue;
                if (x.Semantic != null && framing.Omit?.Contains(x.Semantic) == true) continue;
                if (first + framing.Shift < 1)
                    throw new ProfileDefectException($"{f}.shift",
                        $"{framing.Shift} moves the field at byte {first} onto or before the report ID.");
                moved++;
            }
            if (moved == 0)
                throw new ProfileDefectException($"{f}.from", $"{framing.From} moves no field.");
            var framed = spec.Framed(framing);
            VendorBlobProgram.Check(framed, framed.Size, $"Profile '{Id}': {name}.framings[{i}]", output: true, portBlock: false);
            var prog = VendorBlobProgram.Get(framed);
            for (int k = 0; k < prog.Fields.Length; k++)
            {
                if (prog.Fields[k].Op == VendorBlobProgram.FieldOp.Crc32 && prog.Fields[k].CrcDst < 0) continue;
                var (lo, hi) = VendorBlobProgram.Extent(in prog.Fields[k], framed.Size);
                if (lo != -1 && (lo < 1 || hi >= framed.Size))
                    throw new ProfileDefectException(f, $"lays fields[{k}] ('{prog.Fields[k].Src.Type}') at bytes {lo}-{hi}, outside the report's size {framed.Size}.");
            }
        }
    }

    /// <summary>Issue #80: an output report's carriers. Each is a hex byte
    /// other than the report's own ID, named once, and an output report of
    /// the profile's descriptor when it has one. The tag has 0x80 set, the
    /// chain starts after the report ID, the state lands inside the report,
    /// the omitted fields exist, and a report with ports takes none.</summary>
    private void CheckPackets(ExtendedReportSpec spec, string name, bool output)
    {
        if (spec.Packets is not { } packets) return;
        string at = $"$.{name}.packets";
        if (!output)
            throw new ProfileDefectException(at, "carriers are output reports a host writes. They belong to extendedOutputReport.");
        if (spec.Ports != null)
            throw new ProfileDefectException(at, "a report with ports takes no carriers: its port blocks keep their places.");
        if (packets.Carriers is not { Count: > 0 } carriers)
            throw new ProfileDefectException($"{at}.reportIds", "names no report.");
        var seen = new HashSet<byte>();
        foreach (var c in carriers)
        {
            byte id;
            try { id = ReportIds.Parse(c); }
            catch (Exception e) when (e is FormatException or OverflowException or ArgumentNullException)
            {
                throw new ProfileDefectException($"{at}.reportIds", $"\"{c}\" is not a hex byte.");
            }
            if (id == spec.ReportIdByte)
                throw new ProfileDefectException($"{at}.reportIds", $"\"{c}\" is the report's own ID.");
            if (!seen.Add(id))
                throw new ProfileDefectException($"{at}.reportIds", $"\"{c}\" is named twice.");
            if (HasDescriptor && GetOrBuildReportMap().Find(HidReportKind.Output, id) == null)
                throw new ProfileDefectException($"{at}.reportIds", $"0x{id:X2} is not an output report of the profile's descriptor.");
        }
        byte tag;
        try { tag = ReportIds.Parse(packets.Tag); }
        catch (Exception e) when (e is FormatException or OverflowException or ArgumentNullException)
        {
            throw new ProfileDefectException($"{at}.tag", $"\"{packets.Tag}\" is not a hex byte.");
        }
        if ((tag & 0x80) == 0)
            throw new ProfileDefectException($"{at}.tag", $"0x{tag:X2} lacks 0x80, which every packet's tag carries.");
        if (packets.From < 1)
            throw new ProfileDefectException($"{at}.from", $"{packets.From} is not a byte after the report ID.");
        if (packets.At < 1 || packets.At >= spec.Size)
            throw new ProfileDefectException($"{at}.at", $"{packets.At} is not a byte after the report ID inside size {spec.Size}.");
        if (packets.Omit != null)
            foreach (var omitted in packets.Omit)
                if (!spec.Fields.Exists(x => x?.Semantic == omitted))
                    throw new ProfileDefectException($"{at}.omit", $"\"{omitted}\" names no field of the report.");
        VendorBlobProgram.Check(spec.CarriedLayout(), spec.Size, $"Profile '{Id}': {name}.packets", output: true, portBlock: false);
    }

    /// <summary>An output report's trigger effects. Each block names a field
    /// of the report that holds its mode and zone mask and one that holds its
    /// enable bits. The zones begin at rising counts from 0, one for each of
    /// at most 16 bits of the mask, and no mode is listed twice.</summary>
    private static void CheckTriggerEffects(ExtendedReportSpec spec, string name, bool output)
    {
        if (spec.TriggerEffects is not { } effects) return;
        string at = $"$.{name}.triggerEffects";
        if (!output)
            throw new ProfileDefectException(at, "a host sets an effect in an output report. The key belongs to extendedOutputReport.");
        if (effects.Right == null && effects.Left == null)
            throw new ProfileDefectException(at, "has neither right nor left, so no trigger takes an effect.");
        if (effects.ZonesAt < 1)
            throw new ProfileDefectException($"{at}.zonesAt", $"{effects.ZonesAt} is not a byte after the block's mode.");
        CheckBlock(effects.Right, "right");
        CheckBlock(effects.Left, "left");
        if (effects.ZoneStarts is not { Count: >= 1 and <= 16 } starts)
            throw new ProfileDefectException($"{at}.zoneStarts", "needs 1 to 16 counts, one for each zone.");
        for (int i = 0; i < starts.Count; i++)
            if (starts[i] > 255 || (i == 0 ? starts[i] != 0 : starts[i] <= starts[i - 1]))
                throw new ProfileDefectException($"{at}.zoneStarts[{i}]", $"{starts[i]}: the counts begin at 0 and rise, up to 255.");
        if (effects.Modes is not { Count: > 0 } modes)
            throw new ProfileDefectException($"{at}.modes", "names no mode.");
        var seen = new HashSet<byte>();
        for (int i = 0; i < modes.Count; i++)
        {
            string m = $"{at}.modes[{i}]";
            var mode = modes[i] ?? throw new ProfileDefectException(m, "is null.");
            byte wire;
            try { wire = ReportIds.Parse(mode.Mode); }
            catch (Exception e) when (e is FormatException or OverflowException)
            {
                throw new ProfileDefectException($"{m}.mode", $"\"{mode.Mode}\" is not a hex byte.");
            }
            if (string.IsNullOrEmpty(mode.Mode)) throw new ProfileDefectException($"{m}.mode", "is missing.");
            if (!seen.Add(wire)) throw new ProfileDefectException($"{m}.mode", $"\"{mode.Mode}\" is named twice.");
            if (mode.Reports is < 1 or > 15)
                throw new ProfileDefectException($"{m}.reports", $"{mode.Reports} is not 1 to 15. 0 is no effect.");
            if (mode.Status is not (TriggerEffectModeSpec.Zone or TriggerEffectModeSpec.Stroke))
                throw new ProfileDefectException($"{m}.status", $"\"{mode.Status}\" is not one of zone, stroke.");
        }

        void CheckBlock(TriggerEffectBlockSpec? block, string side)
        {
            if (block == null) return;
            var held = spec.Fields.Find(x => x?.Semantic == block.Field && x.Type == "bytes-passthrough")
                ?? throw new ProfileDefectException($"{at}.{side}.field", $"\"{block.Field}\" names no bytes-passthrough field of the report.");
            if (VendorBlobProgram.TryParseByteRange(held.Bytes, out int lo, out int hi) && effects.ZonesAt + 1L > hi - lo)
                throw new ProfileDefectException($"{at}.zonesAt", $"{effects.ZonesAt} puts the zone mask past the {hi - lo + 1} bytes of {block.Field}.");
            if (!spec.Fields.Exists(x => x?.Semantic == block.EnableField && x.Type == "uint8"))
                throw new ProfileDefectException($"{at}.{side}.enableField", $"\"{block.EnableField}\" names no uint8 field of the report.");
            if (block.EnableMask is < 1 or > 255)
                throw new ProfileDefectException($"{at}.{side}.enableMask", $"{block.EnableMask} is not 1 to 255.");
        }
    }

    private void CheckExtendedReport(ExtendedReportSpec? spec, string name, bool output)
    {
        if (spec == null) return;
        string where = $"Profile '{Id}': {name}";
        try { _ = spec.ReportIdByte; }
        catch (Exception e) when (e is FormatException or OverflowException)
        {
            throw new InvalidOperationException($"{where}.reportId \"{spec.ReportId}\" is not a hex byte.");
        }
        if (spec.Size < 1)
            throw new InvalidOperationException($"{where}.size {spec.Size} must be 1 or more, the report ID's byte included.");
        if (spec.ArmOn != null)
        {
            for (int i = 0; i < spec.ArmOn.Count; i++)
            {
                var t = spec.ArmOn[i] ?? throw new InvalidOperationException($"{where}.armOn[{i}] is null.");
                // The types the output thread arms on (HMController's reader).
                if (t.Type is not ("featureWrite" or "outputWrite" or "featureRead"))
                    throw new InvalidOperationException(
                        $"{where}.armOn[{i}].type '{t.Type}' is not one of featureWrite, outputWrite, featureRead.");
                try { _ = t.ReportIdByte; }
                catch (Exception e) when (e is FormatException or OverflowException)
                {
                    throw new InvalidOperationException($"{where}.armOn[{i}].reportId \"{t.ReportId}\" is not a hex byte.");
                }
            }
        }
        VendorBlobProgram.Check(spec, spec.Size, where, output, portBlock: false);
        CheckFramings(spec, name, output);
        CheckPackets(spec, name, output);
        CheckTriggerEffects(spec, name, output);
        if (!output) return;
        // A field that ends past the ring's data bytes is never in the
        // report the SDK decodes. A CRC with no declared place is read at
        // the end of the report as received, wherever that is.
        var prog = VendorBlobProgram.Get(spec);
        for (int i = 0; i < prog.Fields.Length; i++)
        {
            if (prog.Fields[i].Op == VendorBlobProgram.FieldOp.Crc32 && prog.Fields[i].CrcDst < 0) continue;
            var (lo, hi) = VendorBlobProgram.Extent(in prog.Fields[i], spec.Size);
            // A packed-uint field writes no bytes and reads its parts' bits.
            if (prog.Fields[i].Parts is { } parts)
                foreach (var part in parts) { lo = 0; hi = (int)Math.Max(hi, Math.Min(int.MaxValue, part.LastBit / 8)); }
            if (hi > OutputRingData)
                throw new InvalidOperationException(
                    $"{where}.fields[{i}] ('{prog.Fields[i].Src.Type}') at bytes {lo}-{hi} ends past byte {OutputRingData}. " +
                    $"An output report reaches the SDK with at most {OutputRingData} bytes after its report ID.");
        }
    }

    /// <summary>v2.0.0: the device model a profile takes, by name, for the
    /// groups its own keys leave empty: a named model a loaded models folder
    /// holds, or a catalog profile (design note, "Profiles made outside the
    /// catalog"). A name nothing holds, or whose model does not fit the
    /// profile, leaves the identity default and is listed as the profile's
    /// <see cref="HIDMaestro.HMProfile.DeviceModelProblem"/>.</summary>
    [JsonPropertyName("deviceModelFrom")]
    public string? DeviceModelFrom { get; set; }

    /// <summary>v2.0.0: <c>"none"</c> takes no model by name or by identity,
    /// by the author's choice. The profile's own keys still apply.</summary>
    [JsonPropertyName("deviceModel")]
    public string? DeviceModel { get; set; }

    /// <summary>What the profile resolved to, set by the loader with the
    /// registry it loaded under. A profile no loader resolved, one built
    /// in code or constructed by a program, resolves against the catalog's
    /// on first use.</summary>
    [JsonIgnore]
    internal ResolvedModel? ResolvedCache
    {
        get => _resolved;
        set { _resolved = value; ApplyPrograms(value); }
    }

    private ResolvedModel? _resolved;

    /// <summary>True when the protocol group's keys came from a model the
    /// profile named or its identity gave it, not from its own file.</summary>
    [JsonIgnore]
    internal bool ProgramsTaken { get; private set; }

    /// <summary>The protocol group's keys of a model, in place of the
    /// profile's: the profile then builds and answers as that model does.</summary>
    internal void TakePrograms(ModelPrograms g)
    {
        Protocol = g.Protocol;
        StateBlock = g.StateBlock;
        StateBlockFields = g.StateBlockFields;
        InputReports = g.InputReports;
        LiveFeatureReports = g.LiveFeatureReports;
        ProgramsTaken = true;
        _model = null;
    }

    /// <summary>The protocol group a resolution gave: a model's keys when
    /// the group came from a name or an identity default, and none in place
    /// of keys a previous resolution took when it no longer gives them.</summary>
    private void ApplyPrograms(ResolvedModel? r)
    {
        if (r == null || !r.Sources.TryGetValue(global::HIDMaestro.Internal.DeviceModel.GroupName(ModelGroup.Protocol), out var source) || source == "own") return;
        if (source != "none" && r.Model.Programs is { } g) TakePrograms(g);
        else if (ProgramsTaken)
        {
            Protocol = null;
            StateBlock = null;
            StateBlockFields = null;
            InputReports = null;
            LiveFeatureReports = null;
            ProgramsTaken = false;
            _model = null;
        }
    }

    /// <summary>The named models and identity defaults the profile resolved
    /// under: its load's, which holds the models folder of the directory it
    /// came from. A copy the builder makes, and ResolveDeviceModel's
    /// profile, resolve under it too. Null for a profile no loader
    /// resolved, which takes the catalog's.</summary>
    [JsonIgnore]
    internal ModelRegistry? Registry { get; set; }

    /// <summary>Whether <see cref="Registry"/>'s identity defaults for
    /// profiles outside the catalog apply: false for a catalog profile.</summary>
    [JsonIgnore]
    internal bool OutsideCatalog { get; set; } = true;

    /// <summary>Resolves the device model again from what the profile holds
    /// now, under the registry it loaded with, for a create: a program can
    /// edit a loaded profile before it creates, and the create serves what
    /// the profile then holds. Throws for a defect of the profile's own
    /// keys, as the load does.</summary>
    internal void ResolveForCreate()
    {
        ResolvedCache = ModelRegistry.Resolve(this, Registry ?? ModelRegistry.Catalog, OutsideCatalog);
        // The Bluetooth HID form is built again from what this profile holds
        // now, for the same reason.
        _bluetoothHidForm = null;
    }

    /// <summary>Drops everything compiled from the profile's keys: the
    /// parsed descriptor, its report map, the report builder, the keyboard
    /// and mouse packer, and the programs and port layouts of the extended
    /// reports. The load's checks compile them to refuse a bad file, and
    /// keep none of it, so the first create compiles from what the profile
    /// holds then, edits since the load included, as it did through
    /// v2.0.0.</summary>
    internal void ForgetCompiled()
    {
        _cachedKbmPacker = null;
        UsbPresentationCache = null;
        GipFormCache = null;
        _bluetoothHidForm = null;
        _xinputhidForm = null;
        _cachedReportMap = null;
        _cachedDescriptor = null;
        _descriptorCached = false;
        _cachedReportBuilder = null;
        _model = null;
        foreach (var spec in new[] { ExtendedReport, ExtendedOutputReport })
        {
            if (spec == null) continue;
            spec.CompiledProgramCache = null;
            spec.PortLayoutCache = null;
        }
    }

    /// <summary>The device model the profile runs with: its own keys, the
    /// model it names, or its identity default's, group by group.</summary>
    [JsonIgnore]
    internal ResolvedModel Resolved => ResolvedCache ??= ModelRegistry.Resolve(this, ModelRegistry.Catalog,
        outsideCatalog: SourceFile?.StartsWith(ProfileDatabase.CatalogLabel, StringComparison.Ordinal) != true);

    /// <summary>The driver PID the resolved model gives: the profile's
    /// own, or its model's.</summary>
    [JsonIgnore]
    internal string? ResolvedDriverPid => Resolved.Model.DriverPid;

    /// <summary>True when the profile carries keys of its own in a model
    /// group, names a model, or says it takes none: a profile
    /// <see cref="HIDMaestro.HMDeviceExtractor.ResolveDeviceModel"/> leaves
    /// as it is.</summary>
    [JsonIgnore]
    internal bool StatesItsModel =>
        DeviceModelFrom != null || DeviceModel != null || !global::HIDMaestro.Internal.DeviceModel.OwnOf(this).IsEmpty;

    /// <summary>The file the profile was loaded from, for its load issues
    /// and <see cref="HIDMaestro.HMProfileException"/>: a path, or
    /// <c>catalog:&lt;path&gt;</c> for the embedded catalog. Null for a
    /// profile built in code.</summary>
    [JsonIgnore]
    internal string? SourceFile { get; set; }

    /// <summary>v2.0.0: every check a profile meets when it loads, when
    /// <see cref="HIDMaestro.HMProfileBuilder"/> builds it and again before a
    /// create: the descriptor's hex, the device model
    /// (<see cref="ValidateDeviceModel"/>) and the layout against the
    /// descriptor, which until v2.0.0 a create checked only once it built
    /// its first report. Throws what the failing check throws, with the
    /// JSON path in its message (<see cref="ProfileDefects.Locate"/>).
    /// <paramref name="checkModelGroups"/> false leaves out the checks of
    /// the model groups (<see cref="ValidateDeviceModel"/>), for the
    /// built-in catalog's load alone.</summary>
    internal void ValidateAtLoad(bool checkModelGroups = true)
    {
        // The identity first: the identity defaults match on it below.
        CheckHexId(Vid, "$.vid");
        CheckHexId(Pid, "$.pid");
        if (HidPid != null) CheckHexId(HidPid, "$.hidPid");
        if (HidProductString is { Length: 0 })
            throw new ProfileDefectException("$.hidProductString", "is empty. Leave the key out to report productString.");
        SerialNumber?.Validate("$.serialNumber");
        AnswerModels.Validate(this, global::HIDMaestro.Internal.DeviceModel.OwnOf(this), taken: false, new List<string>());
        if (DeviceModel != null && DeviceModel != "none")
            throw new ProfileDefectException("$.deviceModel", $"\"{DeviceModel}\" is not a value it takes. The one value is \"none\".");
        // An identity the XUSB function never takes, on either backend, for
        // a profile whose own xinput block names the companion. The
        // presentation a model gives is checked at create
        // (BackendSelection.NotSupportedReason): resolving the model here
        // would read a registry the load is still building.
        if (XInputPresentation.OwnBlock(this)?.Via == XInputSpec.ViaXusbCompanion
            && Usbip.XusbFunction.RefusedIdentity(this, companion: true) is { } refused)
            throw new ProfileDefectException(refused.Path, refused.Reason);
        if (!HasDescriptor && !ReportsOnXusbInterface && !ReportsOnGipInterface)
        {
            // A USB/IP persona's HID interface presents the descriptor, so
            // the create's descriptor set would refuse it after the lease.
            if (RequiresUsbipBackend)
                throw new ProfileDefectException("$.descriptor", "is required for the usbip backend: the HID interface presents it.");
            // The extended reports need no descriptor, and HMOutputEncoder
            // encodes a profile's extendedOutputReport whether it has one.
            ValidateExtendedReports();
            return;
        }
        // A persona that reports on an XUSB or a GIP interface has no
        // descriptor and meets every other check a USB/IP persona meets.
        ValidateDeviceModel(checkModelGroups);
        _ = GetOrBuildReportBuilder();
    }

    /// <summary>A VID or PID as <see cref="VendorId"/> and <see cref="ProductId"/>
    /// read it: hex, at most 16 bits, "0x" optional.</summary>
    private static void CheckHexId(string? value, string path)
    {
        if (string.IsNullOrEmpty(value))
            throw new ProfileDefectException(path, "is required, a 16-bit hex ID such as \"0x045E\".");
        try { _ = Convert.ToUInt16(value, 16); }
        catch (Exception e) when (e is FormatException or OverflowException or ArgumentException)
        {
            throw new ProfileDefectException(path, $"\"{value}\" is not a 16-bit hex ID such as \"0x045E\".");
        }
    }

    /// <summary>v2.0.0: compile everything the profile declares about its
    /// device beyond the descriptors: the port blocks, the USB/IP protocol
    /// against the profile's own descriptors, and the WinUSB package. Runs
    /// before a create takes anything machine-wide, so a mis-authored
    /// profile is refused with nothing to undo.
    /// <para><paramref name="checkModelGroups"/> false leaves out the checks
    /// of the protocol, the state block and the input and live feature
    /// reports: the programs' compile with their stream, and the protocol's
    /// compile against the USB/IP descriptors. The built-in catalog's load
    /// passes false. Its files are embedded at build, where the build step
    /// refuses a program or model that does not compile (KG0001), and the
    /// battery's S92 loads the same files from the profiles folder with
    /// every check. A create checks the groups of every profile, the
    /// catalog's included.</para></summary>
    internal void ValidateDeviceModel(bool checkModelGroups = true)
    {
        // The HID descriptor first: a string that is not whole hex bytes
        // throws FormatException here rather than after the lease.
        _ = GetDescriptorBytes();
        ValidateDataReport();
        ValidateExtendedReports();
        ValidatePorts();
        if (checkModelGroups) ValidateProgramModel();
        XInputPresentation.ValidateOwn(this);
        var cfg = UsbConfiguration;
        bool engine = Protocol != null || cfg?.WinUsb != null;
        if (RequiresUsbipBackend)
        {
            // The descriptor set a create builds, built here, so a
            // usbConfiguration it cannot hold, or no descriptor, is refused
            // at load for what it lacks, with or without a protocol or a
            // WinUSB package. A derived device runs the UMDF2 form of a
            // protocol behind the input section, which names no endpoint.
            var descriptors = new Usbip.UsbDescriptorSet(this);
            if (!engine) return;
            bool derived = Usbip.UsbPresentation.Resolve(this).Derived;
            if (derived && Protocol is { } protocol && NamesUsbTransfers(protocol))
                throw new ProfileDefectException("$.usbConfiguration",
                    "is required for this protocol: it names endpoints or USB transfers, and only a usbConfiguration that authors its descriptors has them.");
            if (checkModelGroups) Usbip.CompiledProtocol.Compile(this, derived ? null : descriptors);
            WinUsbBinding.PackageFor(this, descriptors, HMBackend.Usbip);
            return;
        }
        // The GIP function's form of an xinputhid profile, built here for the
        // same reason when the profile names an identity: a model value that
        // does not fit the profile is refused at load.
        // A check at load reads the profile's own keys: a presentation it
        // takes from a model is checked when a create resolves it.
        if (Gip != null && XInputPresentation.OwnBlock(this) is { } own)
        {
            if (own.Via != XInputSpec.ViaXinputhid)
                throw new ProfileDefectException("$.gip", "names a GIP identity, and this profile does not reach XInput through xinputhid, the presentation the GIP function serves.");
            if (Usbip.GipFunction.IdentityDefect(Gip) is { } defect)
                throw new ProfileDefectException("$.gip.identity", defect);
            if (cfg != null)
                throw new ProfileDefectException("$.gip", "names a GIP identity, and this profile's usbConfiguration describes its USB device itself, which the GIP function then does not present.");
            if (IsBluetooth)
                throw new ProfileDefectException("$.gip", "names a GIP identity, and this profile is a Bluetooth pad: a pad speaks HID over Bluetooth and GIP only on a cable, so the USB/IP backend presents its bluetoothHid device.");
            if (checkModelGroups && cfg == null) _ = Usbip.GipFunction.FormOf(this);
        }
        // The Bluetooth HID form of an xinputhid profile, built here for the
        // same reason: a descriptor or a map that does not fit is refused at
        // load.
        if (BluetoothHid is { } bluetoothHid)
        {
            if (!IsBluetooth)
                throw new ProfileDefectException("$.bluetoothHid", "describes the HID device a pad is over Bluetooth, and this profile's connection is not \"bluetooth\".");
            if (XInputPresentation.OwnBlock(this) is not { Via: XInputSpec.ViaXinputhid })
                throw new ProfileDefectException("$.bluetoothHid", "describes the HID device xinputhid reads on a Bluetooth pad's transport node, and this profile does not reach XInput through xinputhid.");
            if (cfg != null)
                throw new ProfileDefectException("$.bluetoothHid", "describes the HID device the profile presents, and this profile's usbConfiguration describes its USB device itself.");
            if (string.IsNullOrWhiteSpace(bluetoothHid.Descriptor))
                throw new ProfileDefectException("$.bluetoothHid.descriptor", "is required: the pad's own report descriptor over Bluetooth.");
            if (bluetoothHid.Backend is not (null or BluetoothHidSpec.UsbipAlone))
                throw new ProfileDefectException("$.bluetoothHid.backend", $"is \"{bluetoothHid.Backend}\". Leave it out for both backends, or write \"{BluetoothHidSpec.UsbipAlone}\" for the USB/IP backend alone.");
            if (checkModelGroups) _ = BluetoothHidForm();
        }
        // A usbConfiguration on a profile whose default is UMDF2 is the USB
        // device it presents on the USB/IP backend: authored, or pins over
        // the derived one. Built here for the same reason.
        if (cfg != null)
        {
            if (Usbip.UsbPresentation.NotPresentableReason(this) is { } reason)
                throw new ProfileDefectException("$.usbConfiguration", $"describes a USB/IP presentation, and {reason}");
            _ = new Usbip.UsbDescriptorSet(this);
        }
        if (!engine) return;
        if (cfg?.WinUsb != null)
            throw new InvalidOperationException(
                $"Profile '{Id}': usbConfiguration.winUsb applies to the usbip backend, where the SDK serves the device's endpoints.");
        // A UMDF2 device's protocol runs in the SDK behind the HID driver
        // (design note, decision (b)). Its compile is one of the group
        // checks the built-in catalog's load leaves to the build step.
        if (checkModelGroups) Usbip.CompiledProtocol.Compile(this, null);
    }

    /// <summary>True when a protocol is in its USB/IP form: it names an
    /// endpoint, a command source or reply channel of the USB transfers, or
    /// an answer the HID class gives on UMDF2. A derived device has none of
    /// those, and runs the UMDF2 form behind the input section.</summary>
    private static bool NamesUsbTransfers(ProtocolSpec p) =>
        p.Input?.Endpoint != null || p.Commands?.Endpoint != null || p.Replies?.Endpoint != null
        || p.Commands?.Source is "interruptOut" or "bulkOut" or "setReport"
        || p.Commands?.SetReport == true || p.Replies?.Channel == "bulkIn"
        || p.Halt != null || p.SetProtocol != null || p.GetStatus != null || p.GetReport != null;

    /// <summary>v2.0.0: the model groups compile, the state block's fields fit
    /// it, and the stream's keys name what the profile declares.</summary>
    private void ValidateProgramModel()
    {
        CompiledModel model;
        try { model = GetOrCompileModel(); }
        catch (Programs.FormException e) { throw new InvalidOperationException(e.ForProfile(Id), e); }
        // A report has one decode: OutputDecoded fires once for it.
        if (ExtendedOutputReport != null)
            foreach (var d in model.Decoders)
                if (Array.IndexOf(d.Reports, ExtendedOutputReport.ReportIdByte) is int at and >= 0)
                    throw new InvalidOperationException(
                        $"Profile '{Id}': protocol.decoders.{d.Name}.reports[{at}] 0x{d.Reports[at]:X2} is extendedOutputReport's report, which the codec decodes. A report has one decode.");
        if (StateBlock != null)
        {
            if (StateBlockFields == null)
                throw new InvalidOperationException($"Profile '{Id}': stateBlock.fields is missing: the state block's fields say what SubmitState writes.");
            VendorBlobProgram.Check(StateBlockSpecForCodec(), StateBlock.Size, $"Profile '{Id}': stateBlock", output: false, portBlock: false);
        }
        if (BuildsItsOwnReports && Protocol == null)
            throw new InvalidOperationException($"Profile '{Id}': inputReports: a device that builds its reports needs a protocol that says when it sends them.");
        if (Stream != null) StreamClock.Compile(this, model.Registers);
    }

    /// <summary>The state block of a device at rest, before any SubmitState:
    /// a default state with the sticks centered and the triggers released,
    /// encoded as SubmitState encodes one.</summary>
    internal byte[] StateBlockAtRest()
    {
        var spec = StateBlockSpecForCodec();
        var block = new byte[spec.Size];
        var rest = new HMGamepadState();
        VendorBlobCodec.EncodeInput(spec, in rest, 0.5f, 0.5f, 0.5f, 0.5f, 0f, 0f, block, new VendorBlobCodec.EncoderState());
        return block;
    }

    private ExtendedReportSpec? _stateBlockSpec;

    /// <summary>The state block as a codec spec: its size and fields, no
    /// report ID, so the codec encodes it as it encodes any report.</summary>
    internal ExtendedReportSpec StateBlockSpecForCodec() =>
        _stateBlockSpec ??= new ExtendedReportSpec { Size = StateBlock!.Size, Fields = StateBlockFields ?? new List<FieldSpec>() };

    /// <summary>
    /// Whether both triggers move one axis, Z on the Xbox 360 profiles. It
    /// rests at the center. The trigger whose axis it is, the left one
    /// unless the profile's axisMap says otherwise, moves it up and the
    /// other moves it down, as Windows' own driver does. Separate triggers
    /// move an axis each, from 0 to 100%.
    /// </summary>
    [JsonIgnore]
    public bool HasCombinedTriggers => TriggerMode?.Equals("combined", StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>Whether xinputhid binds above the HID child, by the
    /// resolved <c>xinput</c> block (<see cref="XInputPresentation.Resolve"/>).</summary>
    [JsonIgnore]
    public bool UsesXinputhid => XInputPresentation.Resolve(this).Xinputhid;

    /// <summary>Whether the device gets an XUSB companion devnode, by the
    /// resolved <c>xinput</c> block (<see cref="XInputPresentation.Resolve"/>).</summary>
    [JsonIgnore]
    public bool RequiresXusbCompanion => XInputPresentation.Resolve(this).XusbCompanion;

    /// <summary>Parsed VID as ushort.</summary>
    [JsonIgnore]
    public ushort VendorId => Convert.ToUInt16(Vid, 16);

    /// <summary>Parsed PID as ushort.</summary>
    [JsonIgnore]
    public ushort ProductId => Convert.ToUInt16(Pid, 16);

    /// <summary>The PID the HID device reports in its attributes:
    /// <see cref="HidPid"/>, else <see cref="ProductId"/>. The key of the
    /// Game Controllers name and the GameInput table.</summary>
    [JsonIgnore]
    internal ushort HidProductId => HidPid != null ? Convert.ToUInt16(HidPid, 16) : ProductId;

    /// <summary>Device Manager display name of the device node. Uses deviceDescription if set, otherwise productString.</summary>
    [JsonIgnore]
    public string DisplayName => DeviceDescription ?? ProductString;

    /// <summary>True if this profile has a HID descriptor ready to use.</summary>
    [JsonIgnore]
    public bool HasDescriptor => !string.IsNullOrEmpty(Descriptor);

    /// <summary>Built by <see cref="HIDMaestro.HMProfileBuilder"/> rather
    /// than loaded from JSON. A JSON profile describes a real device and
    /// reads through Windows exactly as that device does. Only a profile
    /// built in code can get the GameInput table
    /// (<see cref="GameInputMapping.Applies"/>).</summary>
    [JsonIgnore]
    public bool BuiltInCode { get => _builtInCode; init => _builtInCode = value; }
    private bool _builtInCode;

    /// <summary>Sets <see cref="BuiltInCode"/> on a profile already made,
    /// as a copy and the builder do. The public accessor stays init, as it
    /// was before v2.0.0.</summary>
    internal void MarkBuiltInCode(bool value) => _builtInCode = value;

    /// <summary>A copy of the profile's JSON keys, read again, with where it
    /// came from and whether it was built in code. Nothing a create or a
    /// resolution cached comes with it.</summary>
    internal ControllerProfile Clone()
    {
        var copy = JsonSerializer.Deserialize(JsonSerializer.Serialize(this, HMJsonContext.Default.ControllerProfile),
            HMJsonContext.Default.ControllerProfile)!;
        copy.SourceFile = SourceFile;
        copy.MarkBuiltInCode(BuiltInCode);
        // The model groups are outside the JSON context, so the round trip
        // drops them. The copy takes the same specs, which nothing changes
        // once they are read, and compiles its own model from them.
        copy.Protocol = Protocol;
        copy.StateBlock = StateBlock;
        copy.StateBlockFields = StateBlockFields;
        copy.InputReports = InputReports;
        copy.LiveFeatureReports = LiveFeatureReports;
        copy.ProgramsTaken = ProgramsTaken;
        copy.CopiedFormat = CopiedFormat;
        return copy;
    }

    /// <summary>A keyboard or mouse profile (issue #67): <c>type</c> is
    /// <c>keyboard</c> or <c>mouse</c>. These deliver every report in order,
    /// and have no joy.cpl entry.</summary>
    [JsonIgnore]
    public bool IsKeyboardOrMouse =>
        string.Equals(Type, "keyboard", StringComparison.OrdinalIgnoreCase)
        || string.Equals(Type, "mouse", StringComparison.OrdinalIgnoreCase);

    /// <summary>A touchscreen, touchpad or pen profile. Like a keyboard or a
    /// mouse it is no joystick, and every report it sends is delivered.</summary>
    [JsonIgnore]
    public bool IsDigitizer =>
        string.Equals(Type, "touchscreen", StringComparison.OrdinalIgnoreCase)
        || string.Equals(Type, "touchpad", StringComparison.OrdinalIgnoreCase)
        || string.Equals(Type, "pen", StringComparison.OrdinalIgnoreCase);

    /// <summary>A keyboard, mouse or digitizer: no joy.cpl entry.</summary>
    [JsonIgnore]
    public bool IsNoJoystick => IsKeyboardOrMouse || IsDigitizer;

    [JsonIgnore]
    private KeyboardMousePacker? _cachedKbmPacker;

    /// <summary>The USB/IP presentation, resolved once
    /// (<see cref="Usbip.UsbPresentation.Resolve"/>).</summary>
    [JsonIgnore]
    internal Usbip.UsbPresentation? UsbPresentationCache;

    /// <summary>The USB/IP form of an xinputhid profile, built once
    /// (<see cref="Usbip.GipFunction.FormOf"/>).</summary>
    [JsonIgnore]
    internal ControllerProfile? GipFormCache;

    /// <summary>The keyboard, mouse and consumer-control packer for this
    /// profile's descriptor, built once.</summary>
    internal KeyboardMousePacker GetOrBuildKeyboardMousePacker() =>
        _cachedKbmPacker ??= new KeyboardMousePacker(GetOrBuildReportMap());

    [JsonIgnore]
    private HidReportMap? _cachedReportMap;

    /// <summary>The descriptor's reports, parsed once and read by both
    /// the report builder and the keyboard and mouse packer.</summary>
    internal HidReportMap GetOrBuildReportMap() =>
        _cachedReportMap ??= HidReportMap.Parse(GetDescriptorBytes() ?? Array.Empty<byte>());

    /// <summary>Issue #67. A keyboard or mouse profile gets every frame
    /// delivered, and so does an "other" profile whose descriptor is a
    /// mouse or a keyboard, the shape a consumer built before the types
    /// existed.</summary>
    internal bool DeliversEveryReport(KeyboardMousePacker kbm) =>
        IsKeyboardOrMouse || IsDigitizer
        || (string.Equals(Type, "other", StringComparison.OrdinalIgnoreCase)
            && (kbm.HasMouse || kbm.HasKeyboard || kbm.HasTouch || kbm.HasPen));

    /// <summary>Whether this profile's UMDF2 device is made in a container
    /// of its own, under a name that carries its IDs, as a USB or Bluetooth
    /// device is. Windows puts a device enumerated under ROOT in the
    /// computer's own container. GameInput keeps one entry per container, so
    /// a program that runs already never sees a pad that arrives there, and
    /// it reads the IDs from the name of the HID device, which has none under
    /// ROOT\HIDClass. Windows also takes a mouse there for a built-in
    /// pointing device and drops its left clicks after a typed letter
    /// (issue #81). A digitizer stays under ROOT, and so does an "other"
    /// profile whose descriptor is a touch device or a pen.</summary>
    [JsonIgnore]
    internal bool TakesOwnContainer => HasDescriptor && !IsDigitizer
        && !(string.Equals(Type, "other", StringComparison.OrdinalIgnoreCase)
             && GetOrBuildKeyboardMousePacker() is { } packer && (packer.HasTouch || packer.HasPen));

    /// <summary>The report a keyboard or mouse that gets every report
    /// delivered sends a data-only frame as: its dataReportId, else the
    /// descriptor's first input report.</summary>
    internal byte KeyboardMouseDataReportId(KeyboardMousePacker kbm) =>
        DataReportId != null ? ReportIds.Parse(DataReportId) : kbm.FirstInputReportId;

    // Lazy-cached parsed descriptor. v1.3.0: GetDescriptorBytes is called
    // multiple times per CreateController (HMController ctor +
    // WriteInstanceConfig + DriverBuilder validation), each time re-running
    // the Replace + Substring + Convert.ToByte parse loop over the hex
    // string. Caching the result on the instance saves N–1 parses where
    // N is the number of times the bytes are needed (typically 2–3).
    [JsonIgnore]
    private byte[]? _cachedDescriptor;
    [JsonIgnore]
    private bool _descriptorCached;

    /// <summary>Parses the hex descriptor string into raw bytes. Result is
    /// cached on the instance after the first call, so it is safe to call
    /// repeatedly. Spaces and dashes between digits are ignored. A force
    /// feedback block of 2.4.4 or older is completed
    /// (<see cref="EarlierPidBlock"/>), and <see cref="Descriptor"/> then
    /// holds the bytes this returns.</summary>
    /// <exception cref="FormatException">The string holds a character that
    /// is not a hex digit, or an odd number of digits, whose last byte would
    /// be incomplete. The message names the profile and its descriptor
    /// field.</exception>
    public byte[]? GetDescriptorBytes()
    {
        // The flag is read and written with acquire and release order: a
        // load resolves profiles in parallel, and one profile's resolution
        // can read a profile it names while that one resolves.
        if (System.Threading.Volatile.Read(ref _descriptorCached)) return _cachedDescriptor;
        if (string.IsNullOrEmpty(Descriptor))
        {
            _cachedDescriptor = null;
            System.Threading.Volatile.Write(ref _descriptorCached, true);
            return null;
        }
        var hex = Descriptor.Replace(" ", "").Replace("-", "");
        // Refused whole, never cut to whole bytes: until v2.0.0 an odd
        // count dropped the last digit and the device served a descriptor a
        // byte short.
        if (hex.Length % 2 != 0)
            throw new FormatException(
                $"Profile '{Id}': descriptor has an odd number of hex digits ({hex.Length}), so its last byte is incomplete.");
        byte[] bytes;
        try { bytes = Convert.FromHexString(hex); }
        catch (FormatException)
        {
            throw new FormatException($"Profile '{Id}': descriptor holds a character that is not a hex digit.");
        }
        byte[] whole = EarlierPidBlock.Complete(bytes);
        if (!ReferenceEquals(whole, bytes)) Descriptor = Convert.ToHexString(whole);
        _cachedDescriptor = bytes = whole;
        System.Threading.Volatile.Write(ref _descriptorCached, true);
        return bytes;
    }

    // v1.3.0 T10: lazy-cached parsed HidReportBuilder. The HMController constructor
    // calls HidReportBuilder.Parse(descriptor, axisMap) on every
    // CreateController, which walks the descriptor byte-by-byte building
    // InputFields + ResolveSemantics + ApplyAxisMap. Same descriptor +
    // same axisMap = identical output, so a per-profile cache eliminates
    // the per-controller parse cost. The builder is configured once
    // (ButtonMap + TriggerButtons set immediately after Parse) and then
    // only read by SubmitState: safe to share across HMController
    // instances using the same profile.
    [JsonIgnore]
    private HidReportBuilder? _cachedReportBuilder;

    /// <summary>Returns a parsed + configured HidReportBuilder for this
    /// profile. Cached on the instance after the first call. Subsequent
    /// CreateController calls for the same profile reuse the cached
    /// instance (read-only after configuration).</summary>
    internal HidReportBuilder GetOrBuildReportBuilder()
    {
        if (_cachedReportBuilder != null) return _cachedReportBuilder;
        // Issue #58. An alwaysArmed profile never emits through the
        // legacy path, so the report it declares in extendedReport IS its
        // input report and every prepend site should agree. A profile that
        // arms on demand keeps position-based selection, because its
        // pre-arm report is a different, real report that joy.cpl and
        // RawInput read (every Sony BT profile depends on that).
        // A dataReportId names the report a data-only frame fills.
        byte preferredRid = ExtendedReport is { AlwaysArmed: true }
            ? ExtendedReport.ReportIdByte
            : DataReportId != null ? ReportIds.Parse(DataReportId) : (byte)0;
        var b = HidReportBuilder.Parse(GetOrBuildReportMap(), AxisMap, preferredRid);
        b.ButtonMap = ButtonMap;
        b.TriggerButtons = TriggerButtons;
        // v1.3.9: when the profile authors a layout block, its role-tagged
        // axes deterministically override the classifier's semantic-slot
        // resolution. Validates against the descriptor first; throws
        // HMLayoutValidationException with a structured path on mismatch.
        if (Layout is not null and not HMUnspecifiedLayout)
        {
            HMLayoutValidator.Validate(Layout, b);
            b.ApplyLayoutSemantics(Layout);
        }
        if (HasCombinedTriggers) b.ShareTriggerField();
        var (centered, atEnd) = RestingAxesOf(Layout, b);
        b.SetRestingAxes(centered, atEnd);
        b.SetUpwardAxis(TiltAxisOf(Layout, AxisMap));
        try
        {
            if (AxesThatCountDown != null) b.SetAxesThatCountDown(CountDownAxes());
            b.SetAxisCenters(ParseAxisCenters());
            // Last: an entry takes the value its axis rests at.
            if (VendorBytes != null) b.SetVendorBytes(ParseVendorBytes());
        }
        catch (InvalidOperationException e) { throw new InvalidOperationException($"Profile '{Id}': {e.Message}", e); }
        _cachedReportBuilder = b;
        return b;
    }

    private Dictionary<HMAxis, int>? ParseAxisCenters()
    {
        if (AxisCenters == null) return null;
        var centers = new Dictionary<HMAxis, int>(AxisCenters.Count);
        foreach (var (name, center) in AxisCenters)
        {
            var axis = AxisNamed(name);
            if (axis == HMAxis.None)
                throw new InvalidOperationException($"{HMLayoutValidator.Member("axisCenters", name)}: not an axis name such as X, Y, Z or Rz.");
            if (!centers.TryAdd(axis, center))
                throw new InvalidOperationException($"{HMLayoutValidator.Member("axisCenters", name)}: the axis {axis} is named twice.");
        }
        return centers;
    }

    /// <summary>The axis a profile names, such as "X" or "Rz" in any case, or
    /// None for anything else. TryParse also reads a number and a comma list,
    /// which no axis name is.</summary>
    private static HMAxis AxisNamed(string? name) =>
        !string.IsNullOrEmpty(name) && char.IsLetter(name[0]) && !name.Contains(',')
        && Enum.TryParse<HMAxis>(name, ignoreCase: true, out var axis) && Enum.IsDefined(axis) ? axis : HMAxis.None;

    /// <summary><see cref="AxesThatCountDown"/> as axes, empty for a profile
    /// with none. Throws <see cref="InvalidOperationException"/> naming the
    /// entry that is no axis name or repeats one.</summary>
    internal HMAxis[] CountDownAxes()
    {
        if (AxesThatCountDown is not { Count: > 0 } names) return Array.Empty<HMAxis>();
        var axes = new HMAxis[names.Count];
        for (int i = 0; i < axes.Length; i++)
        {
            axes[i] = AxisNamed(names[i]);
            if (axes[i] == HMAxis.None)
                throw new InvalidOperationException($"axesThatCountDown[{i}]: not an axis name such as X, Y, Z or Rz.");
            if (Array.IndexOf(axes, axes[i]) < i)
                throw new InvalidOperationException($"axesThatCountDown[{i}]: the axis {axes[i]} is named twice.");
        }
        return axes;
    }

    private HidReportBuilder.VendorByte[] ParseVendorBytes()
    {
        var entries = new HidReportBuilder.VendorByte[VendorBytes!.Count];
        for (int i = 0; i < entries.Length; i++)
        {
            var e = VendorBytes[i];
            string at = $"vendorBytes[{i}]";
            if (e?.Byte is not int place) throw new InvalidOperationException($"{at}.byte: is required, the byte of the report, its ID counted as byte 0.");
            int bits = e.Bits ?? 8;
            if (bits is not (8 or 16)) throw new InvalidOperationException($"{at}.bits {bits}: is 8 or 16.");
            HMAxis axis = HMAxis.None;
            int[] values;
            if (e.Axis == null)
            {
                if (e.Values != null) throw new InvalidOperationException($"{at}.values: goes with an axis. A constant is a value.");
                if (e.Value is not int constant) throw new InvalidOperationException($"{at}.value: is required for an entry that names no axis.");
                values = new[] { constant };
            }
            else
            {
                axis = AxisNamed(e.Axis);
                if (axis == HMAxis.None) throw new InvalidOperationException($"{at}.axis: not an axis name such as X, Y, Z or Rz.");
                if (e.Value != null) throw new InvalidOperationException($"{at}.value: goes with no axis. An axis has values.");
                if (e.Values is not { Count: 2 or 3 } wire)
                    throw new InvalidOperationException($"{at}.values: is the values at 0 and 1, or at 0, 0.5 and 1.");
                values = wire.ToArray();
            }
            foreach (int v in values)
                if (v < 0 || v >= 1 << bits)
                    throw new InvalidOperationException($"{at}.{(e.Axis == null ? "value" : "values")}: {v} does not fit {bits} bits.");
            entries[i] = new HidReportBuilder.VendorByte(place, bits / 8, axis, values);
        }
        return entries;
    }

    /// <summary>The report a program fills, as it stands until a program
    /// writes one: every axis where it rests, no button, the hat centered,
    /// and the profile's fixed bytes.</summary>
    internal byte[] ReportAtRest()
    {
        var report = GetOrBuildReportBuilder().BuildReport();
        if (InputDefaults != null)
            foreach (var p in InputDefaults)
                if ((uint)p.Byte < (uint)report.Length) report[p.Byte] = (byte)p.Value;
        return report;
    }

    /// <summary>Where the descriptor's axes rest, for the fields a consumer
    /// leaves unwritten. At their center, 0.5: a stick, a steering wheel, a
    /// rudder and a throttle base's mini stick. At the end of their travel,
    /// 0: a trigger, a pedal, a throttle, a knob and a guitar's whammy bar.
    /// An axis is what <see cref="HMProfile.Sticks"/> or
    /// <see cref="HMProfile.Triggers"/> lists it as, unless the layout says
    /// otherwise, as it does for a wheel's clutch, listed as the stick's Y,
    /// and for a rudder, listed as a trigger. A name in the profile's
    /// axisMap outranks both: the rudder of the Xbox 360 flight stick is
    /// XInput's left trigger. An axis nothing names is in neither
    /// set.</summary>
    internal static (HashSet<HMAxis> Centered, HashSet<HMAxis> AtEnd) RestingAxesOf(HMLayout? layout, HidReportBuilder b)
    {
        HashSet<HMAxis> centered = new(), atEnd = new();
        void Put(HMAxis axis, bool center)
        {
            if (axis == HMAxis.None) return;
            (center ? centered : atEnd).Add(axis);
            (center ? atEnd : centered).Remove(axis);
        }
        void Slot(HidReportBuilder.InputField? f, bool center) { if (f != null) Put((HMAxis)((f.UsagePage << 8) | f.Usage), center); }
        void Stick(HMStick s) { Put(s.XAxis, true); Put(s.YAxis, true); }
        void Role(HMAxis axis, HMAxisRole role) => Put(axis, IsCentered(role));

        // Half a stick is in no list. With no layout to say what the axis is,
        // it still rests at its center: the pads whose fifth axis is unused
        // hold it there.
        bool named = layout is not (null or HMUnspecifiedLayout);
        void Pair(HidReportBuilder.InputField? x, HidReportBuilder.InputField? y)
        {
            if (named && (x == null || y == null)) return;
            Slot(x, true); Slot(y, true);
        }

        Slot(b.LeftStickX, true); Slot(b.LeftStickY, true);
        Pair(b.RightStickX, b.RightStickY); Pair(b.ThirdStickX, b.ThirdStickY); Pair(b.FourthStickX, b.FourthStickY);
        Slot(b.LeftTrigger, false); Slot(b.RightTrigger, false);
        switch (layout)
        {
            case HMGamepadLayout g:
                foreach (var t in g.Triggers) Put(t.Axis, false);
                foreach (var s in g.Sticks) Stick(s);
                break;
            case HMJoystickLayout j:
                Stick(j.Stick);
                if (j.Throttle is { } jt) Put(jt.Axis, false);
                if (j.Rudder is { } jr) Put(jr.Axis, true);
                break;
            case HMFlightStickLayout f:
                Stick(f.Stick);
                if (f.Throttle is { } ft) Put(ft.Axis, false);
                if (f.Rudder is { } fr) Put(fr.Axis, true);
                break;
            case HMHotasLayout h:
                Stick(h.Stick);
                if (h.ThrottlePrimary is { } tp) Put(tp.Axis, false);
                foreach (var t in h.ThrottleSecondary) Role(t.Axis, t.Role);
                if (h.StickRudder is { } hr) Put(hr.Axis, true);
                if (h.RudderModule is { } hm) Put(hm.Axis, true);
                break;
            case HMWheelLayout w:
                Put(w.Wheel.Axis, true);
                foreach (var pedal in w.Pedals) Role(pedal.Axis, pedal.Role);
                foreach (var e in w.RotaryEncoders) Role(e.Axis, e.Role);
                break;
            case HMPedalsLayout p: foreach (var pedal in p.Pedals) Role(pedal.Axis, pedal.Role); break;
            case HMSingleAxisAccessoryLayout a: Role(a.Axis, a.Role); break;
        }
        foreach (var role in new[] { "leftstickx", "leftsticky", "rightstickx", "rightsticky" })
            Put(HMController.ResolveCanonicalAxis(b.AxisMap, role, HMAxis.None), true);
        Put(HMController.ResolveCanonicalAxis(b.AxisMap, "lefttrigger", HMAxis.None), false);
        Put(HMController.ResolveCanonicalAxis(b.AxisMap, "righttrigger", HMAxis.None), false);
        Put(WhammyAxisOf(layout), false);
        return (centered, atEnd);
    }

    /// <summary>The axis of a guitar's whammy bar, which XInput gives the
    /// right stick's X and which rests at the end of its travel. None on
    /// everything else.</summary>
    internal static HMAxis WhammyAxisOf(HMLayout? layout) =>
        layout is HMGuitarLayout { WhammyAxis: { } axis } ? axis : HMAxis.None;

    /// <summary>The axis of a guitar's tilt, which the axisMap names as the
    /// right stick's Y. XInput's grows upward, and Windows' Xbox 360 driver
    /// sends a guitar's the same way in the HID report, where it turns every
    /// other Y around. None on everything else.</summary>
    internal static HMAxis TiltAxisOf(HMLayout? layout, Dictionary<string, string>? axisMap) =>
        layout is HMGuitarLayout ? HMController.ResolveCanonicalAxis(axisMap, "rightsticky", HMAxis.None) : HMAxis.None;

    /// <summary>A control of this role rests in the middle of its
    /// travel.</summary>
    private static bool IsCentered(HMAxisRole role) => role is HMAxisRole.LeftStickX or HMAxisRole.LeftStickY
        or HMAxisRole.RightStickX or HMAxisRole.RightStickY or HMAxisRole.Wheel or HMAxisRole.Rudder or HMAxisRole.TwistRudder
        or HMAxisRole.Aileron or HMAxisRole.Elevator or HMAxisRole.MiniStickX or HMAxisRole.MiniStickY;
}

/// <summary>v1.3.5: vendor-blob report layout (input or output direction).
/// Profile JSON describes the byte layout of a vendor blob; the codec walks
/// the field list to encode/decode reports in either direction.
///
/// <para>IMMUTABLE AFTER FIRST USE (issue #34): the codec compiles this
/// spec to numeric opcodes on its first encode/decode and reuses the
/// compiled program for the spec's lifetime, matching
/// <see cref="HMProfile"/>'s documented immutable-identity contract.
/// Mutating fields after a controller has used the spec has no effect on
/// the wire, and <see cref="HMProfile.ExtendedReport"/> and
/// <see cref="HMProfile.ExtendedOutputReport"/> hand out copies
/// (<see cref="Clone"/>), so a change a program makes to one reaches no
/// profile. Build a new profile (HMProfileBuilder or a fresh JSON load)
/// to change layouts.</para></summary>
public sealed class ExtendedReportSpec
{
    /// <summary>Compiled-opcode cache (issue #34). Fields are not
    /// serialized by System.Text.Json, so this never round-trips. Written
    /// once by <see cref="VendorBlobProgram.Get"/> (benign idempotent
    /// race); typed as object to keep the DTO layer free of codec types.</summary>
    internal object? CompiledProgramCache;

    /// <summary>The compiled <see cref="PortLayout"/> of <see cref="Ports"/>,
    /// built on first use. Not serialized.</summary>
    internal object? PortLayoutCache;

    /// <summary>A copy of every JSON key of the spec, its triggers, fields
    /// and ports copied in turn, as XInputSpec.Clone copies its own. The
    /// compiled caches stay with this spec. A key added here or to a type
    /// under the spec belongs in that type's Clone too: profile_model_check's
    /// copies mode fills every key of each and fails on one a copy leaves
    /// out or shares.</summary>
    internal ExtendedReportSpec Clone() => new()
    {
        ReportId = ReportId,
        Size = Size,
        ArmOn = SpecLists.Copy(ArmOn, t => t.Clone()),
        AlwaysArmed = AlwaysArmed,
        IdleFrameIntervalMs = IdleFrameIntervalMs,
        Send = Send,
        Fields = SpecLists.Copy(Fields, f => f.Clone())!,
        Ports = Ports?.Clone(),
        Framings = SpecLists.Copy(Framings, f => f.Clone()),
        Packets = Packets?.Clone(),
        TriggerEffects = TriggerEffects?.Clone(),
        Comment = Comment,
    };

    /// <summary>Hex string for the report ID, e.g. "0x31".</summary>
    [JsonPropertyName("reportId")]
    public string ReportId { get; set; } = "";

    /// <summary>Total bytes including report ID byte at offset 0.</summary>
    [JsonPropertyName("size")]
    public int Size { get; set; }

    /// <summary>Host-side write triggers that switch this controller into
    /// emitting the extended report. Until any trigger fires, the descriptor's
    /// first declared input report ID is emitted instead. Output direction
    /// ignores this field. Empty/missing means "never armed" (input direction
    /// stays on the legacy report).</summary>
    [JsonPropertyName("armOn")]
    public List<ArmTrigger>? ArmOn { get; set; }

    /// <summary>Emit this report from the first frame, with no host
    /// handshake. For controllers whose real firmware powers up already
    /// streaming the vendor report rather than switching into it: the
    /// Switch 2 Pro emits report 0x09 from construction and only leaves
    /// it when a host sends subUSBSelectReport (VIIPER device.go sets
    /// activeReportID = ReportIDPro at construction).
    ///
    /// <para>Mutually exclusive with <see cref="ArmOn"/> in practice. A
    /// Sony BT profile arms on a Get_Feature because its real firmware
    /// does; a profile that sets this one has no handshake to wait for,
    /// and waiting would leave every consumer reading the descriptor's
    /// first declared report, which for these controllers is an opaque
    /// vendor blob with no buttons or axes in it.</para></summary>
    [JsonPropertyName("alwaysArmed")]
    public bool AlwaysArmed { get; set; }

    /// <summary>Frame interval, in milliseconds, at which this device keeps
    /// streaming while the consumer is quiet. 0 leaves the device
    /// event-driven, which is the default and what every profile before
    /// issue #56 wanted.
    ///
    /// Valve's own drivers require a stream. SDL_hidapi_steamdeck.c's
    /// InitDevice reads with a 16 ms timeout to work out which of the three
    /// same-VID/PID HID interfaces is the controller, and returns false when
    /// that read comes back empty, so an idle persona is rejected before it
    /// ever reaches the joystick layer. Real hardware streams at about
    /// 4 ms whether or not anything is moving.</summary>
    [JsonPropertyName("idleFrameIntervalMs")]
    public int IdleFrameIntervalMs { get; set; }

    /// <summary>Issue #72: when the input report goes out. <c>"submit"</c>,
    /// the default, sends each frame as the consumer submits it and repeats
    /// the last one at <see cref="IdleFrameIntervalMs"/> while the consumer
    /// is quiet. <c>"clock"</c> sends one report each
    /// <see cref="IdleFrameIntervalMs"/> on the device's own clock, carrying
    /// the consumer's latest frame, as a device whose firmware reports on a
    /// frame clock does: a submit only replaces what the next report
    /// carries. Valve's Deck and 2026 controller firmware report on a frame
    /// clock whose setting defaults to 4 ms, whatever the host polls, and
    /// SDL's Deck and 2015 drivers credit each report one interval of
    /// sensor time.</summary>
    [JsonPropertyName("send")]
    public string? Send { get; set; }

    /// <summary>True for <c>"send": "clock"</c>.</summary>
    [JsonIgnore]
    internal bool SendsOnClock => Send == SendClock;

    internal const string SendClock = "clock";
    internal const string SendSubmit = "submit";

    /// <summary>Ordered field descriptors. See VendorBlobCodec for the type
    /// vocabulary.</summary>
    [JsonPropertyName("fields")]
    public List<FieldSpec> Fields { get; set; } = new();

    /// <summary>v2.0.0: the report's repeated per-port blocks, for a device
    /// that carries several controllers in one report (a multi-port adapter,
    /// a multitap, a receiver). An input report with ports has no fields
    /// of its own: <see cref="Fields"/> stays empty. An output report's
    /// own fields sit outside its port blocks. See <see cref="PortsSpec"/>.</summary>
    [JsonPropertyName("ports")]
    public PortsSpec? Ports { get; set; }

    /// <summary>Issue #80: the other ways hosts frame this output report,
    /// each picked by a rule on the bytes received. <see cref="Fields"/>
    /// lays the report out in its main framing. A framing whose rule
    /// matches reads every field that starts at or after its
    /// <see cref="FramingSpec.From"/> byte <see cref="FramingSpec.Shift"/>
    /// bytes away, keeps each crc32-le field in place, and leaves out the
    /// fields it names in <see cref="FramingSpec.Omit"/>, so the same state
    /// decodes to the same fields in either framing. The first framing whose
    /// rule matches is used, and a report no rule matches is read as
    /// <see cref="Fields"/> lays it out. Decoding only: the SDK encodes the
    /// main framing. A DualSense on Bluetooth takes report 0x31 as
    /// <c>31 &lt;tag&gt; 10</c> with the state from byte 3 (SDL 3) or as
    /// <c>31 02</c> with the state from byte 2 (SDL 2, DS4Windows,
    /// DualSense-Windows, duaLib).</summary>
    [JsonPropertyName("framings")]
    public List<FramingSpec>? Framings { get; set; }

    /// <summary>Issue #80: other output reports that carry this report's
    /// state as one packet of a chain (<see cref="PacketsSpec"/>).</summary>
    [JsonPropertyName("packets")]
    public PacketsSpec? Packets { get; set; }

    /// <summary>The effects this output report puts on the pad's triggers,
    /// which the input report's <c>trigger-effect</c> fields report back
    /// (<see cref="TriggerEffectsSpec"/>). A pad with adaptive triggers
    /// tells the host how far a pull has come in the effect the host set,
    /// and a game can wait for that and not for the pull. Without this key
    /// those fields write 0.</summary>
    [JsonInclude]
    [JsonPropertyName("triggerEffects")]
    internal TriggerEffectsSpec? TriggerEffects { get; set; }

    /// <summary>Why the report is laid out as it is. Documentation only,
    /// as on a feature answer.</summary>
    [JsonPropertyName("comment")]
    public string? Comment { get; set; }

    [JsonIgnore]
    public byte ReportIdByte => ReportIds.Parse(ReportId);

    /// <summary>The layout a received report takes: the spec of the first
    /// framing whose rule matches <paramref name="report"/>, built once per
    /// framing, or this spec when none matches.</summary>
    internal ExtendedReportSpec LayoutFor(ReadOnlySpan<byte> report)
    {
        if (Framings is not { Count: > 0 } framings) return this;
        foreach (var framing in framings)
        {
            if (framing?.When?.Matches(report) != true) continue;
            if (framing.LayoutCache is ExtendedReportSpec built) return built;
            var layout = Framed(framing);
            framing.LayoutCache = layout;
            return layout;
        }
        return this;
    }

    /// <summary>The report as <paramref name="framing"/> lays it out: this
    /// spec's fields, each that starts at or after the framing's first moved
    /// byte read that many bytes away, crc32-le fields in place, the omitted
    /// fields left out, and no framings of its own.</summary>
    internal ExtendedReportSpec Framed(FramingSpec framing)
    {
        var fields = new List<FieldSpec>(Fields.Count);
        foreach (var src in Fields)
        {
            if (src.Semantic != null && framing.Omit?.Contains(src.Semantic) == true) continue;
            var f = src.Clone();
            if (f.Type != "crc32-le" && FirstByte(f) is int first && first >= framing.From)
            {
                if (f.Byte is int b) f.Byte = b + framing.Shift;
                if (VendorBlobProgram.TryParseByteRange(f.Bytes, out int lo, out int hi))
                    f.Bytes = $"{lo + framing.Shift}-{hi + framing.Shift}";
            }
            fields.Add(f);
        }
        return new ExtendedReportSpec { ReportId = ReportId, Size = Size, Fields = fields, Comment = framing.Comment };
    }

    /// <summary>The layout a carrier's state decodes in: this spec's
    /// fields without the ones <see cref="Packets"/> omits and without its
    /// CRC fields, whose check the carrier makes over its own length.
    /// Built once.</summary>
    internal ExtendedReportSpec CarriedLayout()
    {
        var packets = Packets!;
        if (packets.LayoutCache is ExtendedReportSpec built) return built;
        var fields = new List<FieldSpec>(Fields.Count);
        foreach (var f in Fields)
        {
            if (f.Type == "crc32-le") continue;
            if (f.Semantic != null && packets.Omit?.Contains(f.Semantic) == true) continue;
            fields.Add(f.Clone());
        }
        var layout = new ExtendedReportSpec { ReportId = ReportId, Size = Size, Fields = fields, Comment = packets.Comment };
        packets.LayoutCache = layout;
        return layout;
    }

    /// <summary>The first byte a field reads, from <c>byte</c> or the start
    /// of <c>bytes</c>, or null for a field with neither.</summary>
    internal static int? FirstByte(FieldSpec f) =>
        f.Byte ?? (VendorBlobProgram.TryParseByteRange(f.Bytes, out int lo, out _) ? lo : null);
}

/// <summary>Issue #80: one other framing of an output report (see
/// <see cref="ExtendedReportSpec.Framings"/>).</summary>
public sealed class FramingSpec
{
    /// <summary>The layout this framing gives, built on first use by
    /// <see cref="ExtendedReportSpec.LayoutFor"/>. Not serialized.</summary>
    internal object? LayoutCache;

    /// <summary>The rule that picks this framing from a received report.</summary>
    [JsonPropertyName("when")]
    public FramingRule When { get; set; } = new();

    /// <summary>How far the moved fields sit from where the main framing
    /// has them, in bytes: -1 reads a field one byte earlier.</summary>
    [JsonPropertyName("shift")]
    public int Shift { get; set; }

    /// <summary>The first byte, in the main framing's numbering, whose
    /// fields move. Fields that start before it stay where they are.</summary>
    [JsonPropertyName("from")]
    public int From { get; set; }

    /// <summary>The semantics of fields this framing does not carry.</summary>
    [JsonPropertyName("omit")]
    public List<string>? Omit { get; set; }

    /// <summary>Who writes the report this way. Documentation only.</summary>
    [JsonPropertyName("comment")]
    public string? Comment { get; set; }

    /// <summary>A copy of every JSON key, for ExtendedReportSpec.Clone.</summary>
    internal FramingSpec Clone() => new() { When = When.Clone(), Shift = Shift, From = From, Omit = SpecLists.Copy(Omit), Comment = Comment };
}

/// <summary>Issue #80: output reports that carry an extendedOutputReport's
/// state inside a chain of packets. From byte <see cref="From"/> of such a
/// report, each packet is a tag byte with 0x80 set, a length byte and that
/// many data bytes, and a tag without 0x80 ends the chain. The packet whose
/// tag is <see cref="Tag"/> holds the state, read as if its data began at
/// byte <see cref="At"/> of the main report, with the main report's byte 1
/// taken from the carrier's byte 1 and the fields <see cref="Omit"/> names
/// left out. The carrier's CRC covers its own declared length:
/// <see cref="CrcPrefix"/> and bytes 0 to length - 5, little-endian in its
/// last four bytes. A carrier that arrives shorter than its declared length
/// has no CRC to check and decodes with crcValid false, and one without the
/// state packet decodes nothing. A DualSense on Bluetooth takes reports 0x32
/// to 0x39 this way, its state as packet 0x10 (tag 0x90).</summary>
public sealed class PacketsSpec
{
    /// <summary>The main layout with the omitted and CRC fields left out,
    /// built on first use by <see cref="ExtendedReportSpec.CarriedLayout"/>.
    /// Not serialized.</summary>
    internal object? LayoutCache;

    /// <summary>The carriers' report IDs, parsed on first use. Not serialized.</summary>
    internal byte[]? CarrierCache;

    /// <summary>The output reports that carry the state, as hex bytes.</summary>
    [JsonPropertyName("reportIds")]
    public List<string> Carriers { get; set; } = new();

    /// <summary>The byte where a carrier's first packet starts.</summary>
    [JsonPropertyName("from")]
    public int From { get; set; }

    /// <summary>The tag of the packet that holds the state, as a hex byte.</summary>
    [JsonPropertyName("tag")]
    public string Tag { get; set; } = "";

    /// <summary>The main report's byte where the packet's data begins.</summary>
    [JsonPropertyName("at")]
    public int At { get; set; }

    /// <summary>The semantics of main fields a carrier does not hold.</summary>
    [JsonPropertyName("omit")]
    public List<string>? Omit { get; set; }

    /// <summary>The bytes the carrier's CRC takes before the report's own.</summary>
    [JsonPropertyName("crcPrefix")]
    public List<byte>? CrcPrefix { get; set; }

    /// <summary>Who writes the state this way. Documentation only.</summary>
    [JsonPropertyName("comment")]
    public string? Comment { get; set; }

    /// <summary>A copy of every JSON key, for ExtendedReportSpec.Clone.</summary>
    internal PacketsSpec Clone() => new()
    {
        Carriers = SpecLists.Copy(Carriers)!, From = From, Tag = Tag, At = At,
        Omit = SpecLists.Copy(Omit), CrcPrefix = SpecLists.Copy(CrcPrefix), Comment = Comment,
    };

    [JsonIgnore]
    internal byte TagByte => ReportIds.Parse(Tag);

    /// <summary>Whether output report <paramref name="reportId"/> is a carrier.</summary>
    internal bool Carries(byte reportId)
    {
        var ids = CarrierCache as byte[];
        if (ids == null)
        {
            ids = new byte[Carriers.Count];
            for (int i = 0; i < ids.Length; i++) ids[i] = ReportIds.Parse(Carriers[i]);
            CarrierCache = ids;
        }
        return Array.IndexOf(ids, reportId) >= 0;
    }
}

/// <summary>Issue #80: a framing's rule, <c>(report[byte] &amp; mask) == value</c>.</summary>
public sealed class FramingRule
{
    /// <summary>The byte the rule reads, counting the report ID as byte 0.</summary>
    [JsonPropertyName("byte")]
    public int Byte { get; set; }

    /// <summary>The bits of that byte the rule compares. 0xFF when absent.</summary>
    [JsonPropertyName("mask")]
    public int Mask { get; set; } = 0xFF;

    /// <summary>The value those bits must hold.</summary>
    [JsonPropertyName("value")]
    public int Value { get; set; }

    /// <summary>A copy of every JSON key, for ExtendedReportSpec.Clone.</summary>
    internal FramingRule Clone() => new() { Byte = Byte, Mask = Mask, Value = Value };

    /// <summary>Whether <paramref name="report"/> holds the value. A report
    /// too short to have the byte does not match.</summary>
    internal bool Matches(ReadOnlySpan<byte> report) =>
        (uint)Byte < (uint)report.Length && (report[Byte] & Mask) == Value;
}

/// <summary>Issue #56, v2.0.0: the answers a device gives on request, one
/// table on both transports (design note, mechanism 4). Each entry says
/// which GET it answers: a plain entry answers the report it names, and a
/// message entry answers it only while the last SET_FEATURE on its
/// <c>onReport</c> carried its message. Sony's report-ID answers and
/// Valve's command channel are both entries of this table.</summary>
public sealed class FeatureStubSpec
{
    /// <summary>The table-level matching of v1.7.0 to v1.12.0, read so a
    /// copy of a profile from those releases keeps loading.
    /// <c>"lastMessage"</c> makes every entry without a <c>message</c> a
    /// message entry whose message is its <c>id</c>, at
    /// <see cref="MessageByte"/> of the SET's data on the channel report
    /// (report 0 for a descriptor without report IDs, else the first
    /// feature report the descriptor declares), answered on that report
    /// with the report ID in byte 0. <c>"reportId"</c> is the plain form.
    /// An entry of either form publishes a feature-read notification, as
    /// every answer did on USB/IP then. New profiles write the entries'
    /// own keys.</summary>
    [JsonPropertyName("match")]
    public string? Match { get; set; }

    /// <summary>Under <see cref="Match"/> <c>"lastMessage"</c>, the byte of
    /// the SET's data that carries the message, its parameter two bytes
    /// on: 0 for a descriptor without report IDs, 1 when the report ID
    /// precedes it.</summary>
    [JsonPropertyName("messageByte")]
    public int MessageByte { get; set; }

    [JsonPropertyName("reports")]
    public List<FeatureStubReport> Reports { get; set; } = new();
}

/// <summary>One answer of a <see cref="FeatureStubSpec"/> table.</summary>
public sealed class FeatureStubReport
{
    /// <summary>The report ID the GET arrives on, hex, 0 for a descriptor
    /// that declares none. Under the table-level <c>lastMessage</c> form of
    /// earlier releases, the message ID.</summary>
    [JsonPropertyName("id")]
    public string Id { get; set; } = "";

    [JsonIgnore]
    public byte IdByte => ReportIds.Parse(Id);

    /// <summary>The report's wire length, report ID included. The device
    /// pads to it.</summary>
    [JsonPropertyName("size")]
    public int Size { get; set; }

    /// <summary>The answer's leading bytes, hex, verbatim from a real
    /// device's reply. Shorter than <see cref="Size"/> is normal: the tail
    /// is zeros.</summary>
    [JsonPropertyName("data")]
    public string? Data { get; set; }

    /// <summary>The SET this answer follows: the entry answers only while
    /// the last SET_FEATURE on <see cref="AnswerMessageSpec.OnReport"/>
    /// carried <see cref="AnswerMessageSpec.Value"/> at
    /// <see cref="AnswerMessageSpec.At"/>. Absent for a plain entry, which
    /// answers its report whatever was set.</summary>
    [JsonPropertyName("message")]
    public AnswerMessageSpec? Message { get; set; }

    /// <summary>A further byte of the same SET, the message's parameter,
    /// when one message has several answers: Valve's
    /// ID_GET_STRING_ATTRIBUTE (0xAE) answers a different string for each
    /// index. An entry with a parameter that matches comes before one
    /// without. Earlier releases wrote a bare number, the byte two after
    /// the message.</summary>
    [JsonPropertyName("param")]
    [JsonConverter(typeof(AnswerParamConverter))]
    public AnswerParamSpec? Param { get; set; }

    /// <summary>Answers served in turn by successive GETs, hex each. On a
    /// message entry they follow the matching SET, the last one repeating
    /// until a SET on the message's report starts them again. On a plain
    /// entry the first follows the last for as long as the controller
    /// lives, whichever program reads. When given, <see cref="Data"/> is
    /// left out.</summary>
    [JsonPropertyName("pages")]
    public List<string>? Pages { get; set; }

    /// <summary>Answer by echoing the message that was written, padded to
    /// <see cref="Size"/>, rather than with a fixed <see cref="Data"/>.
    /// Valve's ID_SET_SETTINGS_VALUES (0x87) reads back as the settings
    /// block the host just wrote, so no constant can serve it. Observed on
    /// a real Steam Deck answering a real Steam client.</summary>
    [JsonPropertyName("echo")]
    public bool Echo { get; set; }

    /// <summary><c>"requestReportId"</c>: byte 0 of the answer is the report
    /// ID the GET was asked on.</summary>
    [JsonPropertyName("replyHead")]
    public string? ReplyHead { get; set; }

    /// <summary>A request shorter than this fails: STATUS_BUFFER_TOO_SMALL
    /// on UMDF2, a stall on USB/IP. Absent, a shorter request gets the
    /// answer cut to its length.</summary>
    [JsonPropertyName("minLength")]
    public int? MinLength { get; set; }

    /// <summary>The sizes the answer comes in, the largest the caller's
    /// buffer holds served: report 0x02 of a DualShock 4 is 41 bytes to a
    /// caller with room for them and 37 to one with 37 to 40. A request
    /// smaller than the smallest fails.</summary>
    [JsonPropertyName("sizes")]
    public List<int>? Sizes { get; set; }

    /// <summary>A CRC-32 the SDK computes over the answer from its report ID,
    /// after a seed, and writes little-endian in its last four bytes, as a
    /// Sony pad ends a feature report over Bluetooth.</summary>
    [JsonPropertyName("crc32")]
    public AnswerCrcSpec? Crc32 { get; set; }

    /// <summary>Serving the answer publishes a feature-read notification,
    /// which arms an extended report whose <c>armOn</c> names the read.
    /// Absent, it is true on the usbip backend, which before v2.0.0
    /// published one on every answered GET, and false on UMDF2, whose
    /// driver notified only the Sony reads the Sony models name.</summary>
    [JsonPropertyName("notify")]
    public bool? Notify { get; set; }

    /// <summary>v2.0.0: bytes of the answer that differ per controller,
    /// each from a value source (<see cref="AnswerPatchSpec"/>). Absent for
    /// every answer whose bytes are fixed.</summary>
    [JsonPropertyName("patch")]
    public List<AnswerPatchSpec>? Patch { get; set; }

    /// <summary>The key v1.9.1 to v1.12.0 used for Steam's firmware stamp,
    /// read only so a profile that carries it is refused naming its
    /// replacement, a <see cref="Patch"/> from a keyedHexFile value
    /// source.</summary>
    [JsonInclude]
    [JsonPropertyName("steamFirmwareStamp")]
    internal JsonElement? RemovedSteamFirmwareStamp { get; set; }

    /// <summary>Why this answer is what it is. Documentation only.</summary>
    [JsonPropertyName("comment")]
    public string? Comment { get; set; }
}

/// <summary>v2.0.0: the SET a message entry follows.</summary>
public sealed class AnswerMessageSpec
{
    /// <summary>The feature report the SET arrives on, hex, 0 for a
    /// descriptor that declares none.</summary>
    [JsonPropertyName("onReport")]
    public string OnReport { get; set; } = "";

    [JsonIgnore]
    public byte OnReportByte => ReportIds.Parse(OnReport);

    /// <summary>The offset of the message in the SET's data, counted from
    /// the report ID for a descriptor that declares report IDs and from the
    /// first data byte for one that declares none.</summary>
    [JsonPropertyName("at")]
    public int At { get; set; }

    /// <summary>The message's bytes, hex.</summary>
    [JsonPropertyName("value")]
    public string Value { get; set; } = "";
}

/// <summary>v2.0.0: a message's parameter, one byte of the SET.</summary>
public sealed class AnswerParamSpec
{
    /// <summary>Its offset, counted as <see cref="AnswerMessageSpec.At"/>
    /// is. Null in the bare-number form of earlier releases, which put it
    /// two bytes after the message.</summary>
    [JsonPropertyName("at")]
    public int? At { get; set; }

    /// <summary>The byte, a number or hex.</summary>
    [JsonPropertyName("value")]
    public int Value { get; set; }
}

/// <summary>Reads <see cref="AnswerParamSpec"/> from an object, or from the
/// bare number earlier releases wrote.</summary>
internal sealed class AnswerParamConverter : JsonConverter<AnswerParamSpec>
{
    public override AnswerParamSpec? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null) return null;
        if (reader.TokenType == JsonTokenType.Number) return new AnswerParamSpec { Value = reader.GetInt32() };
        if (reader.TokenType != JsonTokenType.StartObject) throw new JsonException("param is a number or { at, value }.");
        var p = new AnswerParamSpec();
        bool sawValue = false;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            string name = reader.GetString()!;
            if (!seen.Add(name)) throw new JsonException($"param.{name} is written twice.");
            reader.Read();
            switch (name.ToLowerInvariant())
            {
                case "at": p.At = reader.GetInt32(); break;
                case "value":
                    if (reader.TokenType == JsonTokenType.String)
                    {
                        string s = reader.GetString()!;
                        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) s = s[2..];
                        if (!byte.TryParse(s, System.Globalization.NumberStyles.AllowHexSpecifier, System.Globalization.CultureInfo.InvariantCulture, out byte b))
                            throw new JsonException($"param.value \"{reader.GetString()}\" is not a hex byte.");
                        p.Value = b;
                    }
                    else p.Value = reader.GetInt32();
                    sawValue = true;
                    break;
                default: throw new JsonException($"The JSON property 'param.{name}' could not be mapped. param takes at and value.");
            }
        }
        if (!sawValue) throw new JsonException("param needs its value.");
        return p;
    }

    public override void Write(Utf8JsonWriter writer, AnswerParamSpec value, JsonSerializerOptions options)
    {
        if (value.At == null) { writer.WriteNumberValue(value.Value); return; }
        writer.WriteStartObject();
        writer.WriteNumber("at", value.At.Value);
        writer.WriteString("value", $"{value.Value:X2}");
        writer.WriteEndObject();
    }
}

/// <summary>v2.0.0: the CRC-32 of a feature answer.</summary>
public sealed class AnswerCrcSpec
{
    /// <summary>Bytes the CRC runs over before the answer, hex: <c>A3</c> for
    /// a Sony feature report over Bluetooth.</summary>
    [JsonPropertyName("seed")]
    public string Seed { get; set; } = "";
}

/// <summary>v2.0.0: bytes of a feature answer that differ per controller
/// (design note, mechanism 5). <see cref="Source"/> names <c>index</c>, the
/// controller's transport index, <c>serial</c>, the serial the device
/// serves, or a value source the profile's <c>valueSources</c> declares.
/// The value is written at <see cref="At"/> in <see cref="Encoding"/>, over
/// <see cref="Length"/> bytes of the answer's data.</summary>
public sealed class AnswerPatchSpec
{
    /// <summary>The first byte written, counted from byte 0 of the answer,
    /// which is the report ID for a descriptor that declares report IDs.</summary>
    [JsonPropertyName("at")]
    public int At { get; set; }

    /// <summary>The bytes written: 1, 2 and 4 for <c>uint8</c>,
    /// <c>uint16-le</c> and <c>uint32-le</c>, any count for the two text
    /// encodings.</summary>
    [JsonPropertyName("length")]
    public int Length { get; set; }

    /// <summary><c>uint8</c>, <c>uint16-le</c>, <c>uint32-le</c>, <c>ascii</c>
    /// (a text value, zero padded or cut to the length) or
    /// <c>ascii-decimal</c> (a number's decimal digits, zero padded or cut
    /// to the length).</summary>
    [JsonPropertyName("encoding")]
    public string Encoding { get; set; } = "";

    /// <summary><c>index</c>, <c>serial</c> or a <c>valueSources</c>
    /// name.</summary>
    [JsonPropertyName("source")]
    public string Source { get; set; } = "";

    /// <summary>The value's key in a <c>keyedHexFile</c> source, such as
    /// <c>TRITON_FW_TS</c>.</summary>
    [JsonPropertyName("key")]
    public string? Key { get; set; }

    /// <summary>A number added to a numeric value before it is written,
    /// such as 0x30 for a MAC whose last byte is 0x30 plus the index.</summary>
    [JsonPropertyName("add")]
    public long Add { get; set; }
}

/// <summary>v2.0.0: a value a profile's patches read by name (design note,
/// mechanism 5). <c>keyedHexFile</c> is a value read from a
/// <c>KEY:HEX</c> line of a file found under the first of
/// <see cref="Roots"/> that exists, as Steam's own updater reads its
/// config. It is read when an answer is asked for, through a cache keyed on
/// the file's last write time, so a value that changes on disk is followed
/// without recreating the device.</summary>
public sealed class ValueSourceSpec
{
    /// <summary>The one kind: <c>keyedHexFile</c>.</summary>
    [JsonPropertyName("kind")]
    public string Kind { get; set; } = "";

    /// <summary>Folders to look in, first that exists wins.</summary>
    [JsonPropertyName("roots")]
    public List<ValueRootSpec>? Roots { get; set; }

    /// <summary>The file, relative to the root found. One longer than
    /// 1 MB counts as absent.</summary>
    [JsonPropertyName("path")]
    public string? Path { get; set; }
}

/// <summary>A folder a value source looks in: a registry value that holds a
/// folder, or a known folder with a path under it.</summary>
public sealed class ValueRootSpec
{
    /// <summary>A registry key, <c>HKCU\...</c> or <c>HKLM\...</c>, whose
    /// <see cref="Value"/> names a folder.</summary>
    [JsonPropertyName("registry")]
    public string? Registry { get; set; }

    [JsonPropertyName("value")]
    public string? Value { get; set; }

    /// <summary>A <see cref="Environment.SpecialFolder"/> name, such as
    /// <c>ProgramFilesX86</c>, with <see cref="Path"/> under it.</summary>
    [JsonPropertyName("knownFolder")]
    public string? KnownFolder { get; set; }

    /// <summary>The folder under <see cref="KnownFolder"/>. A rooted path
    /// is refused at load.</summary>
    [JsonPropertyName("path")]
    public string? Path { get; set; }
}

/// <summary>v1.3.5: fixed-byte overlay applied to the legacy input report
/// after BuildReportInto. See <see cref="ControllerProfile.InputDefaults"/>.</summary>
public sealed class InputBytePatch
{
    [JsonPropertyName("byte")]
    public int Byte { get; set; }

    [JsonPropertyName("value")]
    public int Value { get; set; }
}

/// <summary>One entry of <see cref="ControllerProfile.VendorBytes"/>: a
/// constant, <see cref="Value"/>, or what an <see cref="Axis"/> gives the
/// byte, <see cref="Values"/>.</summary>
public sealed class VendorByteSpec
{
    /// <summary>The byte of the report, its ID counted as byte 0 when it has
    /// one, as <see cref="InputBytePatch.Byte"/> counts. The low byte of a
    /// 16-bit value.</summary>
    [JsonPropertyName("byte")]
    public int? Byte { get; set; }

    /// <summary>8, the default, or 16, the low byte first.</summary>
    [JsonPropertyName("bits")]
    public int? Bits { get; set; }

    /// <summary>What a constant holds. The report's declared fields are
    /// written over it, so one that shares the byte keeps its own
    /// bits.</summary>
    [JsonPropertyName("value")]
    public int? Value { get; set; }

    /// <summary>The axis the entry follows, by name. The descriptor declares
    /// it, and the entry takes the value a program writes to it, or the one it
    /// rests at.</summary>
    [JsonPropertyName("axis")]
    public string? Axis { get; set; }

    /// <summary>The wire values at the axis's 0 and 1, or at 0, 0.5 and 1,
    /// with a straight line between two of them: 255 and 0 for a pedal that
    /// counts down.</summary>
    [JsonPropertyName("values")]
    public List<int>? Values { get; set; }
}

/// <summary>A report ID as profiles write it, "0x31" or "31", hex.</summary>
internal static class ReportIds
{
    /// <summary>Parse without allocating: the codec reads the ID on every
    /// frame it encodes and the output reader on every packet. Until
    /// v2.0.0 each read cut the "0x" off with Substring, 32 bytes a time.</summary>
    public static byte Parse(string? id)
    {
        if (string.IsNullOrEmpty(id)) return 0;
        ReadOnlySpan<char> hex = id.AsSpan();
        if (hex.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) hex = hex[2..];
        return byte.Parse(hex, System.Globalization.NumberStyles.AllowHexSpecifier, System.Globalization.CultureInfo.InvariantCulture);
    }
}

/// <summary>v1.3.5: host-side write trigger that arms extended-report emission.
/// Type "featureWrite" matches an outgoing HID feature SetFeature; "outputWrite"
/// matches an outgoing HID output report. ReportId is hex.</summary>
public sealed class ArmTrigger
{
    [JsonPropertyName("type")]
    public string Type { get; set; } = "";

    [JsonPropertyName("reportId")]
    public string ReportId { get; set; } = "";

    [JsonIgnore]
    public byte ReportIdByte => ReportIds.Parse(ReportId);

    /// <summary>A copy of every JSON key, for ExtendedReportSpec.Clone.</summary>
    internal ArmTrigger Clone() => new() { Type = Type, ReportId = ReportId };
}

/// <summary>v1.3.5: single-field descriptor inside an ExtendedReportSpec.
/// Either <see cref="Byte"/> (single byte position) or <see cref="Bytes"/>
/// (range like "15-22") locates the field; <see cref="Bits"/> further narrows
/// to a sub-byte bit range. <see cref="Type"/> selects the codec from the
/// VendorBlobCodec vocabulary.</summary>
public sealed class FieldSpec
{
    [JsonPropertyName("byte")]
    public int? Byte { get; set; }

    [JsonPropertyName("bytes")]
    public string? Bytes { get; set; }

    [JsonPropertyName("bits")]
    public string? Bits { get; set; }

    [JsonPropertyName("type")]
    public string Type { get; set; } = "";

    [JsonPropertyName("semantic")]
    public string? Semantic { get; set; }

    [JsonPropertyName("buttons")]
    public List<string>? Buttons { get; set; }

    [JsonPropertyName("center")]
    public int? Center { get; set; }

    [JsonPropertyName("neutralValue")]
    public int? NeutralValue { get; set; }

    [JsonPropertyName("scope")]
    public CrcScope? Scope { get; set; }

    [JsonPropertyName("initial")]
    public int? Initial { get; set; }

    /// <summary>v1.3.5: increment step for <c>uint8-rolling</c>. Default 1.
    /// Sony BT effect output's <c>btTag</c> uses stride 16 so the byte cycles
    /// 0x10, 0x20, … 0xF0, 0x00: real firmware drops packets whose tag
    /// doesn't match that pattern, hence the explicit setting.</summary>
    [JsonPropertyName("stride")]
    public int? Stride { get; set; }

    /// <summary>Issue #64: for a <c>uint16-le</c> sensor timestamp, how many
    /// <see cref="HMGamepadState.SensorTimestamp"/> ticks (1/3 µs) make one
    /// wire tick. A DualShock 4 counts in 16/3 µs, so its profiles set 16.
    /// Default 1.</summary>
    [JsonPropertyName("divisor")]
    public int? Divisor { get; set; }

    /// <summary>Issue #64: for a <c>uint8-battery</c> field, the value the
    /// level bits carry while <see cref="HMGamepadState.BatteryFull"/> is
    /// set, in place of the 0..10 level. A DualShock 4 on a cable reports
    /// 11 when charged (Linux hid-playstation DS4_BATTERY_STATUS_FULL, SDL's
    /// SDL_POWERSTATE_CHARGED branch). Unset leaves the level as is.</summary>
    [JsonPropertyName("fullValue")]
    public int? FullValue { get; set; }

    /// <summary>v1.10.0: for a <c>uint10-be</c> sensor field, the wire
    /// counts per unit. A DualShock 3 reads 113 per g (hid-sony.c
    /// SIXAXIS_ACC_RES_PER_G) and 123 per 90 degrees/second (RPCS3
    /// ds4_pad_handler.cpp, "The ds3 resolution is 123/90°/sec").</summary>
    [JsonPropertyName("resolution")]
    public int? Resolution { get; set; }

    /// <summary>v1.10.0: for a <c>uint10-be</c> sensor field, the source's
    /// counts per the same unit: 8192 per g for the SDK's accelerometer
    /// fields and 1440 per 90 degrees/second for its gyro fields, which
    /// carry 16 per degree/second.</summary>
    [JsonPropertyName("sourceResolution")]
    public int? SourceResolution { get; set; }

    /// <summary>v1.10.0: for a <c>uint10-be</c> sensor field, true when the
    /// wire axis points opposite to the SDK's. v2.0.0: the same for every
    /// axis and trigger type (<c>uint8-axis</c>, <c>uint8-trigger</c>,
    /// <c>int16-axis</c>, <c>int16-pad</c>, <c>int16-pad-or-stick</c>,
    /// <c>uint16-trigger</c>, and the Y half of <c>stick12-pair</c>), which
    /// the SDK runs 0 at the left and at the top, such as a stick Y that
    /// grows upward.</summary>
    [JsonPropertyName("invert")]
    public bool? Invert { get; set; }

    /// <summary>v2.0.0: for a type that carries a normalized value
    /// (<c>uint8-axis</c>, <c>uint8-trigger</c>, <c>stick12-pair</c>,
    /// <c>int16-axis</c>, <c>int16-pad-or-stick</c>'s stick,
    /// <c>uint16-trigger</c>), the wire value at the SDK's 0, and for
    /// <c>uint16-pressure</c> the value at pressure 0. Defaults to the
    /// type's full range: 0, or -32767 for the signed axes.</summary>
    [JsonPropertyName("min")]
    public int? Min { get; set; }

    /// <summary>v2.0.0: the wire value at the SDK's 1, and for
    /// <c>uint16-pressure</c> the value at pressure 1, which a contact at
    /// pressure 0 also sends. Defaults to 255,
    /// 4095, 32767 or 65535 by the type's width.</summary>
    [JsonPropertyName("max")]
    public int? Max { get; set; }

    /// <summary>v2.0.0: for an <c>int16-le</c> field of a calibrated
    /// source (<c>accelGX</c> to <c>accelGZ</c> in g, <c>gyroDpsX</c> to
    /// <c>gyroDpsZ</c> in degrees per second), the counts per unit: a
    /// number, or an exact ratio <c>[13371, 936]</c>.</summary>
    [JsonPropertyName("scale")]
    public ScaleSpec? Scale { get; set; }

    /// <summary>v2.0.0: with <see cref="Scale"/>, the calibrated value
    /// negated before it is scaled, for a wire axis that points the other
    /// way from the SDK's sensor frame.</summary>
    [JsonPropertyName("negate")]
    public bool? Negate { get; set; }

    /// <summary>v2.0.0: with <see cref="Scale"/>, <c>[count, stride]</c>:
    /// the field written <c>count</c> times, <c>stride</c> bytes apart, for
    /// a report that carries several motion frames of one sample.</summary>
    [JsonPropertyName("repeat")]
    public List<int>? Repeat { get; set; }

    /// <summary>v2.0.0: <c>"resolved"</c> on a <c>button-mask</c> with
    /// DPAD_* names or a <c>hat-octant</c>: the d-pad from
    /// <see cref="HMGamepadState.HatDegrees"/>, then HatHundredths, then
    /// HatRaw, then Hat, the first one set, where it is otherwise read from
    /// Hat alone.</summary>
    [JsonPropertyName("dpad")]
    public string? Dpad { get; set; }

    /// <summary>v2.0.0: for <c>uint8-level-map</c>, the byte for each
    /// <see cref="HMGamepadState.BatteryLevel"/> from 0 to 10, eleven
    /// entries.</summary>
    [JsonPropertyName("levels")]
    public List<int>? Levels { get; set; }

    /// <summary>v2.0.0: for <c>uint8-level-map</c>, the byte while
    /// <see cref="HMGamepadState.BatteryCharging"/> is set.
    /// <see cref="FullValue"/>, while BatteryFull is set, goes before
    /// it.</summary>
    [JsonPropertyName("chargingValue")]
    public int? ChargingValue { get; set; }

    /// <summary>v2.0.0: for <c>packed-uint</c>, an output field decoded
    /// from bit groups: each part's value, mapped, and the largest mapped
    /// value of every part and frame is the field's.</summary>
    [JsonPropertyName("parts")]
    public List<PackedPartSpec>? Parts { get; set; }

    /// <summary>v2.0.0: <c>"accumulate"</c> on a <c>uint16-le</c> or
    /// <c>uint32-le</c> sensorTimestamp: the field carries the encoder's
    /// accumulator over <see cref="Divisor"/>, modulo its width. The
    /// accumulator counts the controller's clock until the first nonzero
    /// consumer stamp and the consumer's stamps from then on, and adds the
    /// report's idleFrameIntervalMs for a stamp that restarted or ran
    /// backward. Without it a uint32-le carries the consumer's stamp as
    /// is.</summary>
    [JsonPropertyName("clock")]
    public string? Clock { get; set; }

    /// <summary>v2.0.0: for an accumulating sensorTimestamp, a condition on
    /// the profile's protocol registers while which the accumulator adds
    /// nothing and the field repeats its last value, as a Triton's stamp
    /// stays frozen while its IMU is off. The registers' initial values hold
    /// until a host's command sets them.</summary>
    [JsonPropertyName("holdWhile")]
    public string? HoldWhile { get; set; }

    /// <summary>v2.0.2: on a <c>button-mask</c> with <c>LT_DIGITAL</c> or
    /// <c>RT_DIGITAL</c>, the travel at which each trigger's digital bit
    /// sets: the trigger's value on a scale of <see cref="TriggerThresholdSpec.Max"/>
    /// counts, by the one arithmetic, at least <see cref="TriggerThresholdSpec.At"/>.
    /// Without it a bit sets at the first count of an 8-bit trigger, max 255
    /// and at 1.</summary>
    [JsonPropertyName("triggerThreshold")]
    public TriggerThresholdSpec? TriggerThreshold { get; set; }

    /// <summary>A copy of every JSON key, for ExtendedReportSpec.Clone.</summary>
    internal FieldSpec Clone() => new()
    {
        Byte = Byte, Bytes = Bytes, Bits = Bits, Type = Type, Semantic = Semantic,
        Buttons = SpecLists.Copy(Buttons),
        Center = Center, NeutralValue = NeutralValue, Scope = Scope?.Clone(),
        Initial = Initial, Stride = Stride, Divisor = Divisor, FullValue = FullValue,
        Resolution = Resolution, SourceResolution = SourceResolution, Invert = Invert,
        Min = Min, Max = Max, Scale = Scale?.Clone(), Negate = Negate,
        Repeat = SpecLists.Copy(Repeat), Dpad = Dpad, Levels = SpecLists.Copy(Levels),
        ChargingValue = ChargingValue, Parts = SpecLists.Copy(Parts, p => p.Clone()),
        Clock = Clock, HoldWhile = HoldWhile, TriggerThreshold = TriggerThreshold?.Clone(),
    };
}

/// <summary>v2.0.2: where a trigger's digital bit sets
/// (<see cref="FieldSpec.TriggerThreshold"/>). The bit holds while
/// <c>RoundHalfEven(c x Max)</c> is at least <see cref="At"/>, c the
/// trigger's value clamped to 0 to 1 and a NaN read as 0. It keeps no state
/// from one report to the next.</summary>
public sealed class TriggerThresholdSpec
{
    /// <summary>The counts of a full pull, 1 to 65535.</summary>
    [JsonPropertyName("max")]
    public int? Max { get; set; }

    /// <summary>The count at which the bit sets, 1 to <see cref="Max"/>.</summary>
    [JsonPropertyName("at")]
    public int? At { get; set; }

    /// <summary>A copy of every JSON key, for ExtendedReportSpec.Clone.</summary>
    internal TriggerThresholdSpec Clone() => new() { Max = Max, At = At };
}

/// <summary>v1.3.5: CRC32 scope spec for a crc32-le field. The CRC is
/// computed over <see cref="Prefix"/> bytes followed by the report bytes
/// from offset <see cref="From"/> through <see cref="To"/> inclusive.</summary>
public sealed class CrcScope
{
    [JsonPropertyName("prefix")]
    public List<byte> Prefix { get; set; } = new();

    [JsonPropertyName("from")]
    public int From { get; set; }

    [JsonPropertyName("to")]
    public int To { get; set; }

    /// <summary>A copy of every JSON key, for ExtendedReportSpec.Clone.</summary>
    internal CrcScope Clone() => new() { Prefix = SpecLists.Copy(Prefix)!, From = From, To = To };
}

/// <summary>New lists for the specs' Clone methods: the same elements, or
/// each element's own copy, and null for null.</summary>
internal static class SpecLists
{
    internal static List<T>? Copy<T>(List<T>? list) => list == null ? null : new List<T>(list);

    internal static List<T>? Copy<T>(List<T>? list, Func<T, T> copy) where T : class
    {
        if (list == null) return null;
        var to = new List<T>(list.Count);
        foreach (var x in list) to.Add(x == null ? x! : copy(x));
        return to;
    }
}

/// <summary>
/// Loads and queries controller profiles from a directory or the catalog
/// embedded in the SDK.
///
/// <para>v2.0.0 loads strictly and in a fixed order. Files are read in
/// ordinal order of their paths. A file that does not parse, carries a key
/// the schema lacks or a key written twice, or fails a check the profile
/// meets at load (<see cref="ControllerProfile.ValidateAtLoad"/>) is
/// refused, a file with no <c>id</c> is not a profile, and a second file
/// with an id already read is refused and names the first. Each becomes an
/// entry of <see cref="Issues"/> with the file, the JSON path and the
/// reason. Before v2.0.0 such a file was skipped without a word.</para>
/// </summary>
public sealed class ProfileDatabase
{
    private readonly List<ControllerProfile> _profiles = new();
    private readonly List<HIDMaestro.HMProfileLoadIssue> _issues = new();

    public IReadOnlyList<ControllerProfile> All => _profiles;

    /// <summary>Every file this load refused, in the order it read
    /// them.</summary>
    internal IReadOnlyList<HIDMaestro.HMProfileLoadIssue> Issues => _issues;

    /// <summary>The prefix of the catalog's files in their labels.</summary>
    internal const string CatalogLabel = "catalog:";

    /// <summary>The models and identity defaults this load resolved its
    /// profiles under: for the catalog, its own.</summary>
    internal ModelRegistry? Registry { get; private set; }

    /// <summary>
    /// Loads every .json profile file under the given directory, recursively,
    /// but schema.json and the <c>models</c> folder at its top, whose files
    /// are models and not profiles. The folder's named models and identity
    /// defaults join the catalog's for this load's profiles.
    /// </summary>
    public static ProfileDatabase Load(string profilesDir) => Load(profilesDir, ModelRegistry.Catalog);

    /// <summary>The same, with the models and identity defaults of earlier
    /// loads in <paramref name="registry"/>. <see cref="Registry"/> is that
    /// registry with this directory's models folder added.</summary>
    internal static ProfileDatabase Load(string profilesDir, ModelRegistry registry)
    {
        if (!Directory.Exists(profilesDir))
            throw new DirectoryNotFoundException($"Profiles directory not found: {profilesDir}");

        string root = Path.GetFullPath(profilesDir);
        string models = Path.Combine(root, "models") + Path.DirectorySeparatorChar;
        var modelIssues = new List<HIDMaestro.HMProfileLoadIssue>();
        registry = registry.WithDirectory(models, modelIssues);
        var files = Directory.EnumerateFiles(root, "*.json", SearchOption.AllDirectories)
            .Where(f => !Path.GetFileName(f).Equals("schema.json", StringComparison.OrdinalIgnoreCase)
                        && !f.StartsWith(models, StringComparison.OrdinalIgnoreCase))
            .OrderBy(f => f, StringComparer.Ordinal)
            .ToArray();
        // JSON parse and the load checks are CPU-bound, so they run in
        // parallel. The results are taken in path order.
        var read = new Parsed[files.Length];
        System.Threading.Tasks.Parallel.For(0, files.Length, i =>
        {
            string text;
            try { text = File.ReadAllText(files[i]); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                read[i] = new Parsed(files[i], null, new HIDMaestro.HMProfileLoadIssue(
                    files[i], null, "$", $"the file cannot be read: {e.Message}", HIDMaestro.HMProfileLoadIssueKind.Refused));
                return;
            }
            read[i] = Parse(files[i], text);
        });
        var db = Assemble(read, modelIssues);
        db.ResolveAll(registry, outsideCatalog: true);
        return db;
    }

    /// <summary>Files already read, each a label and its text, loaded as
    /// <see cref="Load(string, ModelRegistry)"/> loads a directory's: read
    /// strictly, checked, and resolved under <paramref name="registry"/>.</summary>
    internal static ProfileDatabase LoadTexts(IReadOnlyList<(string File, string Text)> files, ModelRegistry registry)
    {
        var read = new Parsed[files.Count];
        for (int i = 0; i < files.Count; i++) read[i] = Parse(files[i].File, files[i].Text);
        var db = Assemble(read);
        db.ResolveAll(registry, outsideCatalog: true);
        return db;
    }

    /// <summary>Resolves every profile's device model under a registry,
    /// and lists each model a profile named or took by identity that could
    /// not be taken, and each report a profile sends that no program can
    /// read. A profile whose own keys the resolution refuses was refused
    /// already by its load checks.</summary>
    private void ResolveAll(ModelRegistry registry, bool outsideCatalog)
    {
        Registry = registry;
        var refused = new List<ControllerProfile>();
        // Each profile resolves on its own, in parallel: the registry is
        // read-only here. The issues are listed in the profiles' order.
        var failed = new Exception?[_profiles.Count];
        var unread = new (string JsonPath, string Reason)?[_profiles.Count];
        System.Threading.Tasks.Parallel.For(0, _profiles.Count, i =>
        {
            var q = _profiles[i];
            q.Registry = registry;
            q.OutsideCatalog = outsideCatalog;
            try
            {
                q.ResolvedCache = ModelRegistry.Resolve(q, registry, outsideCatalog);
                unread[i] = q.SentReportProblem();
            }
            catch (Exception e) { failed[i] = e; }
        });
        for (int i = 0; i < _profiles.Count; i++)
        {
            var p = _profiles[i];
            if (failed[i] is Exception refusal)
            {
                // Whatever a check throws refuses this profile alone.
                var (path, reason) = ProfileDefects.LocateAny(refusal);
                if (_texts.TryGetValue(p, out var text)) path = ProfileDefects.Spell(text, path);
                _issues.Add(new HIDMaestro.HMProfileLoadIssue(p.SourceFile ?? p.Id, p.Id, path, reason,
                    HIDMaestro.HMProfileLoadIssueKind.Refused));
                refused.Add(p);
                continue;
            }
            var r = p.ResolvedCache!;
            if (r.Problem != null)
            {
                // The value that went wrong where its file holds it: the
                // profile's own deviceModelFrom, or the key of a model file.
                string path = r.ProblemPath;
                if (r.ProblemFile == null && _texts.TryGetValue(p, out var own)) path = ProfileDefects.Spell(own, path);
                else if (r.ProblemFile != null && File.Exists(r.ProblemFile))
                {
                    try { path = ProfileDefects.Spell(File.ReadAllText(r.ProblemFile), path); }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                    {
                        // The model file is gone or locked since it loaded: the
                        // path keeps the schema's spelling, which names the same key.
                    }
                }
                _issues.Add(new HIDMaestro.HMProfileLoadIssue(r.ProblemFile ?? p.SourceFile ?? p.Id, p.Id, path,
                    r.Problem, HIDMaestro.HMProfileLoadIssueKind.ModelProblem));
            }
            if (unread[i] is var (at, why))
            {
                if (_texts.TryGetValue(p, out var mine)) at = ProfileDefects.Spell(mine, at);
                _issues.Add(new HIDMaestro.HMProfileLoadIssue(p.SourceFile ?? p.Id, p.Id, at, why,
                    HIDMaestro.HMProfileLoadIssueKind.ModelProblem));
            }
        }
        foreach (var p in refused) _profiles.Remove(p);
        _texts.Clear();
        // The checks compiled each profile. A program can still edit it
        // before its first create, which compiles it again.
        foreach (var p in _profiles) p.ForgetCompiled();
    }

    /// <summary>One file's result: the profile, or the issue that refused
    /// it.</summary>
    internal readonly record struct Parsed(string File, ControllerProfile? Profile, HIDMaestro.HMProfileLoadIssue? Issue, string? Text = null);

    /// <summary>Each loaded profile's file text, until this load has
    /// resolved them, so a refusal at resolve names the path as the file
    /// spells it.</summary>
    private readonly Dictionary<ControllerProfile, string> _texts = new(ReferenceEqualityComparer.Instance);

    /// <summary>Reads one profile file strictly and runs the load checks.
    /// The text is parsed once: a file that can hold a model group is read
    /// into one document, which gives the profile and the groups, and any
    /// other file is read straight into the profile.</summary>
    internal static Parsed Parse(string file, string text) => Parse(file, text, builtIn: false);

    /// <summary><see cref="Parse(string, string)"/>, for a file of the
    /// built-in catalog when <paramref name="builtIn"/> is true: the model
    /// groups are read and not checked again
    /// (<see cref="ValidateDeviceModel(bool)"/>).</summary>
    internal static Parsed Parse(string file, string text, bool builtIn)
    {
        ControllerProfile? profile;
        JsonDocument? doc = null;
        try
        {
            if (MayHoldModelGroup(text))
            {
                doc = JsonDocument.Parse(text, ProfilePrograms.DocumentOptions);
                profile = doc.RootElement.Deserialize(HMJsonContext.Default.ControllerProfile);
            }
            else profile = JsonSerializer.Deserialize(text, HMJsonContext.Default.ControllerProfile);
        }
        catch (Exception e)
        {
            doc?.Dispose();
            // A JSON file with no id is not a profile, whatever else it
            // carries: the catalog's folder keeps descriptor collections
            // beside the profiles. Anything a converter throws refuses this
            // file alone.
            var (id, isObject) = PeekId(text);
            if (isObject && id == null)
                return new Parsed(file, null, NotAProfile(file));
            var (path, reason) = ProfileDefects.LocateAny(e);
            return new Parsed(file, null, new HIDMaestro.HMProfileLoadIssue(
                file, id, ProfileDefects.Spell(text, path), reason, HIDMaestro.HMProfileLoadIssueKind.Refused));
        }
        using (doc)
        {
            if (profile == null || string.IsNullOrEmpty(profile.Id))
                return new Parsed(file, null, NotAProfile(file));
            profile.SourceFile = file;
            try
            {
                // The model groups come from the shared parse, as
                // ControllerProfile.Parse reads them, and a refusal of theirs
                // is listed at its path like any other.
                if (doc != null) profile.ReadModelGroups(doc.RootElement);
                profile.ValidateAtLoad(checkModelGroups: !builtIn);
            }
            catch (Exception e)
            {
                // A check that fails on this file's content, in whatever way,
                // refuses this file and never the load.
                var (path, reason) = ProfileDefects.LocateAny(e);
                return new Parsed(file, null, new HIDMaestro.HMProfileLoadIssue(
                    file, profile.Id, ProfileDefects.Spell(text, path), reason, HIDMaestro.HMProfileLoadIssueKind.Refused));
            }
        }
        return new Parsed(file, profile, null, text);
    }

    /// <summary>Whether the shared parse can find anything in this text: a
    /// group key in quotes, written in any case, as the parse refuses a case
    /// variant and a protocol under usbConfiguration, or an escape, which
    /// can spell a key. Text with none of them holds no group, so the parse
    /// would read nothing and refuse nothing. The quotes keep a longer key
    /// out, such as inputReportSize.</summary>
    private static bool MayHoldModelGroup(string text)
    {
        if (text.Contains("\\u", StringComparison.Ordinal)) return true;
        foreach (string key in s_quotedGroupKeys)
            if (text.Contains(key, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    private static readonly string[] s_quotedGroupKeys = ProfilePrograms.GroupKeys.Select(k => "\"" + k + "\"").ToArray();

    private static HIDMaestro.HMProfileLoadIssue NotAProfile(string file) =>
        new(file, null, "$.id", "the file has no id, so it is not a profile", HIDMaestro.HMProfileLoadIssueKind.NotAProfile);

    /// <summary>The id of a file that did not deserialize, when it is
    /// plain JSON with a string id, and whether it is a JSON object at
    /// all.</summary>
    private static (string? Id, bool IsObject) PeekId(string text)
    {
        try
        {
            using var doc = JsonDocument.Parse(text, new JsonDocumentOptions
            {
                CommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true,
            });
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return (null, false);
            // The reader matches keys without regard to case, so "ID" is the
            // id here too.
            foreach (var p in doc.RootElement.EnumerateObject())
                if (string.Equals(p.Name, "id", StringComparison.OrdinalIgnoreCase))
                    return (p.Value.ValueKind == JsonValueKind.String && p.Value.GetString() is { Length: > 0 } s ? s : null, true);
            return (null, true);
        }
        catch (JsonException) { return (null, false); }
    }

    /// <summary>The profiles and issues of files read in path order. A
    /// second file with an id the first already took is refused.</summary>
    private static ProfileDatabase Assemble(Parsed[] read, List<HIDMaestro.HMProfileLoadIssue>? priorIssues = null)
    {
        var db = new ProfileDatabase();
        if (priorIssues != null) db._issues.AddRange(priorIssues);
        var first = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in read)
        {
            if (r.Issue != null) { db._issues.Add(r.Issue); continue; }
            var p = r.Profile!;
            if (first.TryGetValue(p.Id, out var earlier))
            {
                db._issues.Add(new HIDMaestro.HMProfileLoadIssue(r.File, p.Id, r.Text != null ? ProfileDefects.Spell(r.Text, "$.id") : "$.id",
                    $"the id '{p.Id}' is already loaded from {earlier}. Give the profile an id of its own.",
                    HIDMaestro.HMProfileLoadIssueKind.Refused));
                continue;
            }
            first[p.Id] = r.File;
            db._profiles.Add(p);
            if (r.Text != null) db._texts[p] = r.Text;
        }
        db._profiles.Sort((a, b) => string.Compare(a.Id, b.Id, StringComparison.Ordinal));
        return db;
    }

    /// <summary>Loads every profile JSON embedded in the HIDMaestro.Core
    /// assembly under the logical-name prefix "HIDMaestro.Profiles.". This
    /// is the no-disk path used by HMContext.LoadDefaultProfiles(): the
    /// SDK ships with the entire profile catalog baked in so consumers
    /// don't need to ship a sibling profiles/ directory.</summary>
    // v1.3.0: process-wide cache. Embedded JSONs are static for the
    // lifetime of the process; reparsing on every HMContext.LoadDefaultProfiles
    // is wasted work. First call populates the cache (parallel parse);
    // subsequent calls return the same instance. Multiple HMContexts share.
    private static ProfileDatabase? s_cachedEmbedded;
    private static readonly object s_cachedEmbeddedLock = new();

    /// <summary>The catalog profile with this id, the catalog loaded if it
    /// is not yet. Null for an id the catalog lacks. Never called by the
    /// catalog's own load, which resolves over the profiles it read.</summary>
    internal static ControllerProfile? EmbeddedProfile(string id)
    {
        // The catalog's own load resolves over the profiles it read. A
        // lookup from inside it, on the loading thread or one of its
        // parallel workers, would load the catalog again or wait on the
        // load's own lock. The flag flows only into that load's work, so any
        // other thread waits for the load and gets its answer.
        if (s_loadingEmbedded.Value && s_cachedEmbedded == null)
            throw new InvalidOperationException(
                $"Profile '{id}' was looked up in the catalog while the catalog loads. A check that runs at load reads the profile's own keys, not the catalog's registry.");
        var db = LoadEmbedded();
        return db._byId.TryGetValue(id, out var p) ? p : null;
    }

    private readonly Dictionary<string, ControllerProfile> _byId = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>True inside the embedded catalog's load: on the thread
    /// that runs it and in the parallel work it starts, which inherits the
    /// value through the execution context. Every other thread reads
    /// false.</summary>
    private static readonly AsyncLocal<bool> s_loadingEmbedded = new();

    public static ProfileDatabase LoadEmbedded()
    {
        if (s_cachedEmbedded != null) return s_cachedEmbedded;
        lock (s_cachedEmbeddedLock)
        {
            if (s_cachedEmbedded != null) return s_cachedEmbedded;
            s_loadingEmbedded.Value = true;
            try { s_cachedEmbedded = LoadEmbeddedFresh(); }
            finally { s_loadingEmbedded.Value = false; }
            return s_cachedEmbedded;
        }
    }

    private static ProfileDatabase LoadEmbeddedFresh()
    {
        var asm = typeof(ProfileDatabase).Assembly;
        const string prefix = "HIDMaestro.Profiles.";

        // Collect resource names first so we can parse in parallel. The
        // serial JSON parse over the catalog is the dominant fresh-launch
        // cost in HMContext init: Parallel.For across 4 to 16 cores drops
        // it from 200 to 500 ms cold to 50 to 150 ms.
        var names = asm.GetManifestResourceNames()
            .Where(n => n.StartsWith(prefix, StringComparison.Ordinal)
                     && n.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
                     && !n.Equals(prefix + "schema.json", StringComparison.OrdinalIgnoreCase))
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToArray();

        var read = new Parsed[names.Length];
        var texts = new string?[names.Length];
        for (int i = 0; i < names.Length; i++)
        {
            using var s = asm.GetManifestResourceStream(names[i]);
            if (s == null) continue;
            using var reader = new StreamReader(s);
            texts[i] = reader.ReadToEnd();
        }
        // A file with model groups is parsed first: checking its groups
        // costs a cold process far more than any other file, so the other
        // files are read while it runs rather than after it.
        int[] order = Enumerable.Range(0, names.Length)
            .OrderBy(i => texts[i] != null && MayHoldModelGroup(texts[i]!) ? 0 : 1).ThenBy(i => i).ToArray();
        System.Threading.Tasks.Parallel.ForEach(System.Collections.Concurrent.Partitioner.Create(order, loadBalance: true), i =>
        {
            string label = CatalogLabel + names[i].Substring(prefix.Length).Replace('\\', '/');
            read[i] = texts[i] is { } text
                ? Parse(label, text, builtIn: true)
                : new Parsed(label, null, new HIDMaestro.HMProfileLoadIssue(
                    label, null, "$", "the embedded resource cannot be opened", HIDMaestro.HMProfileLoadIssueKind.Refused));
        });
        var db = Assemble(read);
        // The catalog's own registry, over the profiles just read: a catalog
        // profile names a model the SDK carries or another catalog profile.
        db.ResolveAll(ModelRegistry.ForCatalog(db._profiles), outsideCatalog: false);
        foreach (var p in db._profiles) db._byId[p.Id] = p;
        return db;
    }
}
