using System;
using System.Collections.Generic;
using System.Text;

namespace HIDMaestro.Internal;

/// <summary>How a controller's devnodes present themselves to Windows,
/// decided once per create from its profile: which devnode carries the
/// HID descriptor and under which enumerator, its hardware and compatible
/// IDs, whether an XUSB companion is made, and what the create does around
/// it. <see cref="DeviceNodeCreator"/>, <see cref="DeviceOrchestrator"/> and
/// <see cref="HIDMaestro.HMController"/> read the plan and decide nothing of
/// this themselves.</summary>
internal sealed class PresentationPlan
{
    /// <summary>Which create path makes the controller's devnodes.</summary>
    internal enum CreatePath
    {
        /// <summary>A ROOT devnode bound to the HID driver
        /// (<see cref="DeviceNodeCreator.CreateDeviceNode"/>).</summary>
        Root,
        /// <summary>An SWD devnode that xinputhid's INF binds above the HID
        /// child (<c>DeviceOrchestrator.CreateGamepadCompanion</c>).</summary>
        XinputhidGamepad,
        /// <summary>An SWD devnode bound to the HID driver in the
        /// controller's own container (<c>DeviceOrchestrator.CreateSoftwareParent</c>):
        /// every plain HID device but a digitizer
        /// (<see cref="ControllerProfile.TakesOwnContainer"/>), and the HID
        /// device of a pad with an XUSB companion.</summary>
        OwnContainer,
        /// <summary>A composite USB persona on the USB/IP backend, whose
        /// identity its USB descriptors give.</summary>
        Usbip,
    }

    /// <summary>The bus type GUID a create gives the parent it made, the
    /// value a real device of the profile's connection carries, read on the
    /// devbox: GUID_BUS_TYPE_USB on the present USB HID devices, none on
    /// the present BTHENUM and BTHLEDevice devnodes (wdmguid.h defines no
    /// Bluetooth bus type). The HID child is left to HidClass, whose
    /// children carry GUID_BUS_TYPE_HID, and the XUSB companion is not
    /// stamped.</summary>
    internal enum BusTypeStamp
    {
        /// <summary>No bus type: a stamp an earlier create left on the
        /// parent is deleted.</summary>
        None,
        /// <summary>GUID_BUS_TYPE_USB on the created parent.</summary>
        ParentUsb,
    }

    public CreatePath Path { get; private init; }

    /// <summary>The enumerator the HID-bearing parent is created under:
    /// a ROOT enumerator for <see cref="CreatePath.Root"/>, an SWD one for
    /// <see cref="CreatePath.XinputhidGamepad"/> and
    /// <see cref="CreatePath.OwnContainer"/>, null otherwise.</summary>
    public string? Enumerator { get; private init; }

    /// <summary>The PID in the parent's hardware IDs, which differs from the
    /// profile's PID when xinputhid's INF needs one it lists.</summary>
    public ushort HardwarePid { get; private init; }

    public IReadOnlyList<string> HardwareIds { get; private init; } = Array.Empty<string>();
    public IReadOnlyList<string> CompatibleIds { get; private init; } = Array.Empty<string>();

    /// <summary>An XUSB companion (<c>SWD\HIDMAESTRO</c>) is made.</summary>
    public bool XusbCompanion { get; private init; }
    public IReadOnlyList<string> CompanionHardwareIds { get; private init; } = Array.Empty<string>();
    public IReadOnlyList<string> CompanionCompatibleIds { get; private init; } = Array.Empty<string>();

    /// <summary>The XUSB companion stands above the pad's HID parent and is
    /// made before it, as a real Xbox 360 pad's XUSB device stands above its
    /// HID device. Windows.Gaming.Input counts a HID device to the XUSB
    /// device above it and lists one gamepad (PnpDevice::TrySetParent in
    /// Windows.Gaming.Input.dll 10.0.26100.9818). GameInput makes one device
    /// of each container and passes over an interface that comes more than
    /// 250 ms after the first (Pnp::DeviceWatcher::UpdateDeviceState in
    /// GameInputRedist.dll 4.0.306.0), so a companion made after the HID
    /// device was no part of the pad there.</summary>
    public bool CompanionAbove => XusbCompanion && !WgiOnCompanion;

    /// <summary>The hardware ID hidmaestro_xusb.inf gives its section
    /// without UpperFilters xinputhid (<c>XUSB_Pad_Install</c>), for a
    /// <see cref="CompanionAbove"/> pad. GameInput takes that string on a
    /// pad's XUSB device for an Xbox One pad, with a motor in each
    /// trigger.</summary>
    internal const string XusbPadHardwareId = "root\\HIDMaestroXusbPad";

    /// <summary>The HID driver's <c>FunctionMode</c> value.</summary>
    public int FunctionMode { get; private init; }

    /// <summary>xinputhid sits on the parent itself, as Windows installs it
    /// for a Bluetooth pad, by the section of hidmaestro.inf that
    /// <see cref="XinputBusHardwareId"/> matches.</summary>
    public bool XinputhidOnParent { get; private init; }

    /// <summary>The hardware ID hidmaestro.inf gives the section with
    /// xinputhid on the device's own node
    /// (<c>HIDMaestro_XinputBus_Install</c>).</summary>
    internal const string XinputBusHardwareId = "root\\HIDMaestroXinputBus";

    /// <summary>The create waits for an XInput slot to be claimed.</summary>
    public bool WaitsForXInputSlot { get; private init; }

    /// <summary>The controller packs the GIP slice the companion reads.</summary>
    public bool PacksGip { get; private init; }

    /// <summary>Windows.Gaming.Input reads the pad on an XUSB companion, and
    /// every other reader on its HID child: a wired xinputhid pad whose HID
    /// device has a PID of its own (<see cref="ControllerProfile.HidPid"/>).
    ///
    /// <para>Windows gives a wired Xbox One or Series pad two devices.
    /// Windows.Gaming.Input reads the GIP device, under the pad's own PID.
    /// XInput and HID readers use the HID child that xinputhid filters,
    /// under 02FF, and Windows.Gaming.Input drops that child because a
    /// device above it has the setup class XboxComposite
    /// (PnpDevice::MakeAndInitialize and
    /// ProviderManagerWorker::CheckForGipDeviceArrival in
    /// Windows.Gaming.Input.dll 10.0.26100.9818). The create puts a software
    /// device of that class above the pad's parent
    /// (<see cref="GipParentEnumerator"/>) and makes the companion, which
    /// answers with the pad's PID and refuses XInput's handles
    /// (XusbAsyncHandlesOnly, companion.c).</para></summary>
    public bool WgiOnCompanion { get; private init; }

    /// <summary>XboxComposite, the setup class xboxgip.inf gives a wired Xbox
    /// One or Series pad.</summary>
    internal static readonly Guid GipParentClass = new("05F5CFE2-4733-4950-A6BB-07AAD01A3A84");

    /// <summary>The enumerator of the software device above the parent of a
    /// <see cref="WgiOnCompanion"/> pad.</summary>
    internal const string GipParentEnumerator = "HIDMAESTRO_GIP";

    public BusTypeStamp BusType { get; private init; }

    /// <summary>The XInput presentation the plan was made from
    /// (<see cref="XInputPresentation.Resolve"/>), and where it came
    /// from.</summary>
    public string PresentationSource { get; private init; } = "none";

    /// <summary>Makes a plain device's parent under ROOT, in the computer's
    /// own container, as 2.4.2 did a mouse's. kbm_live_check sets it for the
    /// control of its click check (issue #81). False outside the
    /// probes.</summary>
    internal static bool MiceUnderRootForTest;

    /// <summary>The instance ID a create of this plan gives the HID-bearing
    /// parent of the controller named <paramref name="token"/>, or null on
    /// the USB/IP backend, whose IDs Windows gives. An XUSB companion's ID is
    /// <c>SWD\HIDMAESTRO\&lt;token&gt;</c> for every profile, so it does not
    /// say which profile's hardware IDs and answers a present one
    /// has.</summary>
    public string? ParentId(string token) =>
        Enumerator == null ? null : $@"{(Path == CreatePath.Root ? "ROOT" : "SWD")}\{Enumerator}\{token}";

    /// <summary>The compatible ID that names a USB profile's bus. hidapi and
    /// SDL's copy of it take the bus from the first of the parent's
    /// compatible IDs with USB, BTHENUM or BTHLEDEVICE in it
    /// (hid_internal_detect_bus_type, hid.c:741-816 at 3.4.18), and the
    /// parent of a real USB pad's HID device has
    /// <c>USB\Class_03&amp;SubClass_00&amp;Prot_00</c>, the same without the
    /// protocol, and <c>USB\Class_03</c>. input.inf lists the last, so the ID
    /// here is <c>USB\Class_03</c> with a suffix of this library's: no INF
    /// matches it, and it moves no driver ranking. The USB/IP devices'
    /// Bluetooth markers are made the same way
    /// (<c>UsbNodeStamp</c>).</summary>
    internal const string UsbBusMarker = @"USB\Class_03_HIDMAESTRO";

    /// <summary>The plan for <paramref name="profile"/>, from its resolved
    /// <c>xinput</c> block. Throws <see cref="InvalidOperationException"/>
    /// naming the JSON path of a block that does not validate.</summary>
    public static PresentationPlan Of(ControllerProfile profile)
    {
        if (profile == null) throw new ArgumentNullException(nameof(profile));
        // A Bluetooth Xbox pad's device is its Bluetooth HID form on this
        // driver too (HMProfile.FormOn), so the profile's plan is that
        // form's.
        if (profile.PresentsBluetoothHidOnUmdf2) profile = profile.BluetoothHidForm();
        var xi = XInputPresentation.Resolve(profile);
        if (profile.RequiresUsbipBackend)
            return new PresentationPlan { Path = CreatePath.Usbip, HardwarePid = profile.ProductId, PresentationSource = xi.Source };

        string vid = $"{profile.VendorId:X4}";
        string pid = $"{profile.ProductId:X4}";
        ushort hwPid = profile.ResolvedDriverPid != null ? Convert.ToUInt16(profile.ResolvedDriverPid, 16) : profile.ProductId;
        bool companion = xi.XusbCompanion;
        bool bluetooth = string.Equals(profile.Connection, "bluetooth", StringComparison.OrdinalIgnoreCase);

        // The companion's hardware ID carries the IDs its GET_INFORMATION
        // reports, which are the HID child's unless the block's information
        // gives others, so each companion keeps the hidmaestro_xusb.inf
        // model line it matches (root\VID_045E&PID_0719&XI_00 for the
        // wireless pad behind its 02A1 HID child).
        string[] companionHw = Array.Empty<string>(), companionCompat = Array.Empty<string>();
        // The pad's version number, which XInput reads from the companion's
        // answers.
        string companionRev = "";
        if (companion)
        {
            string infoVid = vid, infoPid = pid;
            companionRev = $"&REV_{XusbAnswers.RevisionOf(xi.Spec) ?? 0x0100:X4}";
            // The version number of the USB device, which GameInput reads
            // from the first hardware ID. A wireless pad's USB device is the
            // receiver.
            string deviceRev = companionRev;
            if (xi.Spec!.Information is { } info)
            {
                infoVid = $"{XInputPresentation.ParseId(info.Vid!, "$.xinput.information.vid"):X4}";
                infoPid = $"{XInputPresentation.ParseId(info.Pid!, "$.xinput.information.pid"):X4}";
                if (Usbip.XusbFunction.ReceiverVersion(profile) is { } receiver) deviceRev = $"&REV_{receiver:X4}";
            }
            // The last two are for a package before 2.4.4, which has no
            // section for a pad's own companion.
            companionHw = new[]
            {
                $"root\\VID_{infoVid}&PID_{infoPid}{deviceRev}&XI_00", XusbPadHardwareId,
                $"root\\VID_{infoVid}&PID_{infoPid}&XI_00", "root\\HIDMaestroXUSB",
            };
            companionCompat = new[] { "USB\\MS_COMP_XUSB10", "USB\\Class_FF&SubClass_5D&Prot_01", "USB\\Class_FF&SubClass_5D", "USB\\Class_FF" };
        }

        // xinputhid's INF binds above the HID child on the &IG_00 hardware
        // ID of the parent, with driverPid where its INF lists another PID,
        // and SDL3 and HIDAPI skip an &IG_00 path and read it through
        // XInput.
        // A Bluetooth xinputhid device keeps its three hardware IDs: the
        // inbox xinputhid.inf lists the real pads' Bluetooth hardware IDs
        // (Bth_Bus, Btle_Bus), and one of them ahead of root\HIDMaestro would
        // outrank this driver's INF and bind xinputhid's Bluetooth sections
        // to the devnode. It takes the Bluetooth compatible IDs alone.
        var bt = bluetooth ? BluetoothIds(profile, vid, pid) : default;
        // xinputhid on the device's own node, where Windows puts it for a
        // Bluetooth pad: from there it reads the pad's own reports, names the
        // HID device with &IG_00 and reports the pad wireless to XInput and
        // Windows.Gaming.Input. root\HIDMaestroXinputBus takes the section of
        // hidmaestro.inf that writes Windows' own three values for it
        // (UpperFilters, DevicePropertyFlags, ConfigFlags). The segment is
        // the one a real pad's Bluetooth node has, from which xinputhid makes
        // the HID device's (TransportSegment). It and the hardware IDs carry
        // no IG_: xinputhid adds it to the child, and xinputhid.inf lists
        // HID\VID_vvvv&PID_pppp&IG_00 names, the HID devices of pads on a
        // cable, whose section would put xinputhid on the child a second
        // time.
        if (profile.XinputhidOnTransport)
        {
            // The first of a real LE pad's IDs carries its revision, and no
            // classic one's does. GameInput reads it on the node xinputhid
            // is on.
            var onTransport = new List<string> { $"root\\VID_{vid}&PID_{pid}", XinputBusHardwareId, "root\\HIDMaestroGamepad", "root\\HIDMaestro" };
            if (profile.BluetoothTransport == "le") onTransport.Insert(0, $"{onTransport[0]}&REV_{profile.VersionNumber ?? 0x0100:X4}");
            return new PresentationPlan
            {
                Path = CreatePath.XinputhidGamepad,
                Enumerator = TransportSegment(profile, vid, pid),
                HardwarePid = profile.ProductId,
                HardwareIds = onTransport,
                CompatibleIds = bt.Compatible,
                FunctionMode = 0,
                WaitsForXInputSlot = true,
                XinputhidOnParent = true,
                BusType = BusTypeStamp.None,
                PresentationSource = xi.Source,
            };
        }
        if (xi.Xinputhid)
        {
            var compat = new List<string>();
            if (bluetooth) compat.AddRange(bt.Compatible);
            else compat.Add(UsbBusMarker);
            compat.Add("root\\HIDMaestroGamepad");
            compat.Add("root\\HIDMaestro");
            bool wgi = !bluetooth && profile.HidPid != null && WindowsGamingInput.DropsGipDuplicates;
            // The version number of the pad's USB device. GameInput reads it
            // in the hardware IDs of the node xinputhid is on, the HID
            // child, which takes them from its parent.
            string rev = bluetooth ? "" : $"&REV_{Usbip.GipFunction.VersionOf(profile) ?? profile.VersionNumber ?? 0x0100:X4}";
            var ids = new List<string> { $"root\\VID_{vid}&PID_{hwPid:X4}&IG_00", "root\\HIDMaestroGamepad", "root\\HIDMaestro" };
            if (!bluetooth) ids.Insert(0, $"root\\VID_{vid}&PID_{hwPid:X4}{rev}&IG_00");
            return new PresentationPlan
            {
                WgiOnCompanion = wgi,
                XusbCompanion = wgi,
                PacksGip = wgi,
                CompanionHardwareIds = wgi
                    ? new[] { $"root\\VID_{vid}&PID_{pid}{rev}&XI_00", $"root\\VID_{vid}&PID_{pid}&XI_00", "root\\HIDMaestroXUSB" }
                    : Array.Empty<string>(),
                CompanionCompatibleIds = wgi ? new[] { "USB\\MS_COMP_XUSB10" } : Array.Empty<string>(),
                Path = CreatePath.XinputhidGamepad,
                // Issue #80: a Bluetooth pad's child path carries its
                // transport's marker and &IG_00, as a real one's does.
                Enumerator = bluetooth ? BluetoothSegment(profile, vid, pid, xinput: true)
                    : profile.HidPid != null ? CableSegment(vid, pid, $"{profile.HidProductId:X4}")
                    : $"HIDMAESTRO_VID_{vid}_PID_{hwPid:X4}&IG_00",
                HardwarePid = hwPid,
                HardwareIds = ids,
                CompatibleIds = compat,
                FunctionMode = 0,
                WaitsForXInputSlot = true,
                BusType = bluetooth ? BusTypeStamp.None : BusTypeStamp.ParentUsb,
                PresentationSource = xi.Source,
            };
        }

        // Only an XInput device carries IG_ in its enumerator. Microsoft's
        // own test for one is the substring ("check each device ID to see
        // if it contains "IG_"", Learn, Comparison of XInput and
        // DirectInput features), and SDL skips an IG_ path in its HIDAPI
        // and DirectInput backends (hid.c:1016-1018,
        // SDL_dinputjoystick.c:251-255 at 3.4.18). WGI and GameInputSvc
        // identify an Xbox controller by USB\MS_COMP_XUSB10. SDL3 and
        // hidapi take the bus type from the substrings USB, BTHENUM and
        // BTHLEDEVICE in the parent's compatible IDs
        // (hid_internal_detect_bus_type, hid.c:741-808).
        string enumerator, hwId;
        string[] compatIds = Array.Empty<string>(), btHardware = Array.Empty<string>();
        bool ownContainer = companion || (!MiceUnderRootForTest && profile.TakesOwnContainer);
        if (companion)
        {
            // The revision keeps this child's path apart from the one a
            // parent of 2.4.3 and before gives its own, under
            // ROOT\VID_vvvv&PID_pppp&IG_00: a program built on a release
            // before 2.0.0 would not see this parent.
            enumerator = $"VID_{vid}&PID_{pid}{companionRev}&IG_00";
            hwId = $"root\\VID_{vid}&PID_{pid}&IG_00";
            compatIds = new[] { "USB\\MS_COMP_XUSB10", "USB\\Class_FF&SubClass_5D&Prot_01", "USB\\Class_FF&SubClass_5D" };
        }
        else
        {
            // Issue #80: a Bluetooth profile's parent takes the segment a
            // real device's HID child carries, which HidClass copies into
            // its own child's path. A USB profile's is a software device, and
            // its segment is the one the HID child of a real USB device with
            // one interface carries, HID\VID_vvvv&PID_pppp\..., where
            // GameInput reads the IDs. A digitizer's stays under ROOT.
            // No software parent is under HIDClass: a program built on a
            // release before 2.0.0 looks for a parent with its child's path
            // under ROOT alone, and two parents on one child path stop
            // Windows from booting (DeviceManager.ClearParentIdPrefixRivals).
            enumerator = bluetooth ? BluetoothSegment(profile, vid, pid, xinput: false)
                       : ownContainer ? $"VID_{vid}&PID_{pid}"
                       : "HIDClass";
            hwId = $"root\\VID_{vid}&PID_{pid}";
            btHardware = bluetooth ? bt.Hardware : Array.Empty<string>();
            compatIds = bluetooth ? bt.Compatible : new[] { UsbBusMarker };
        }
        // root\HIDMaestro, which this driver's INF matches, comes before the
        // Bluetooth hardware IDs, so no INF that lists one of those can
        // outrank it (identifier score, Learn, How Windows ranks driver
        // packages). The HID child takes its hardware IDs from these, as a
        // real Bluetooth device's child does.
        var hardwareIds = new List<string>();
        // A USB device's first hardware ID carries its revision, and
        // GameInput reads the revision there. A real classic Bluetooth
        // device's IDs have none, and an LE one's come with it.
        if (companion) hardwareIds.Add($"root\\VID_{vid}&PID_{pid}{companionRev}&IG_00");
        else if (ownContainer && !bluetooth) hardwareIds.Add($"{hwId}&REV_{profile.VersionNumber ?? 0x0100:X4}");
        hardwareIds.Add(hwId);
        hardwareIds.Add("root\\HIDMaestro");
        hardwareIds.AddRange(btHardware);
        return new PresentationPlan
        {
            Path = ownContainer ? CreatePath.OwnContainer : CreatePath.Root,
            Enumerator = enumerator,
            HardwarePid = profile.ProductId,
            HardwareIds = hardwareIds,
            CompatibleIds = compatIds,
            XusbCompanion = companion,
            CompanionHardwareIds = companionHw,
            CompanionCompatibleIds = companionCompat,
            FunctionMode = companion ? 1 : 0,
            WaitsForXInputSlot = companion,
            PacksGip = companion,
            BusType = bluetooth ? BusTypeStamp.None : BusTypeStamp.ParentUsb,
            PresentationSource = xi.Source,
        };
    }

    /// <summary>The hardware and compatible IDs a real Bluetooth device of
    /// the profile's transport carries, as the devbox reads them from a
    /// present DualSense (classic) and Xbox Series pad (LE):
    /// <c>BTHENUM\{00001124-...}_VID&amp;0002054c_PID&amp;0ce6</c> and
    /// <c>..._LOCALMFG&amp;0002</c> with compatible IDs <c>BTHENUM\{00001124-...}</c>
    /// and <c>..._GENERIC</c>, and
    /// <c>BTHLEDevice\{00001812-...}_Dev_VID&amp;02045e_PID&amp;0b13_REV&amp;0523</c>,
    /// the same without <c>_REV</c>, and <c>..._LOCALMFG&amp;0002</c> with
    /// compatible IDs <c>BTHLEDevice\{00001812-...}</c> and
    /// <c>BTHLEDevice\GenericATTService</c>. The <c>_LOCALMFG</c> ID names
    /// the host's Bluetooth radio, not the device: every Bluetooth device on
    /// the devbox, Sony, Nintendo and Valve alike, carries
    /// <c>_LOCALMFG&amp;0002</c>, and its radio is Intel's
    /// (<c>USB\VID_8087&amp;PID_0032</c>), whose SIG company identifier is
    /// 0x0002. HIDMaestro writes that form on every machine, so its
    /// Bluetooth devnodes claim the devbox's Intel radio wherever they run.
    /// No INF on the devbox matches a <c>_LOCALMFG</c> ID, so the claim moves no
    /// driver ranking. The vendor ID source is 2 (the
    /// USB-IF) or 1 (the Bluetooth SIG), as the Luna's
    /// <c>_Dev_VID&amp;010171</c> carries (ControllersInfo
    /// lunacontroller/README.md:11), and the revision is the profile's
    /// version number. SDL3 and hidapi read the bus as Bluetooth from
    /// BTHENUM and BTHLEDEVICE in the parent's compatible IDs, and LE from
    /// the second (hid.c:784-795 at 3.4.18).</summary>
    static (string[] Hardware, string[] Compatible) BluetoothIds(ControllerProfile profile, string vid, string pid)
    {
        string v = vid.ToLowerInvariant(), p = pid.ToLowerInvariant();
        bool sig = SigVendorSource(profile);
        // The vendor ID source (DIS PnP ID: 1 the Bluetooth SIG, 2 the
        // USB-IF), and the host radio's SIG company identifier the devbox's
        // Bluetooth devices carry in _LOCALMFG.
        int source = sig ? 1 : 2;
        const int LocalRadioCompany = 2;
        switch (profile.BluetoothTransport)
        {
            case null:
            case "classic":
                return (new[] { $"BTHENUM\\{Hid}_VID&{source:x4}{v}_PID&{p}", $"BTHENUM\\{Hid}_LOCALMFG&{LocalRadioCompany:x4}" },
                        new[] { $"BTHENUM\\{Hid}", $"BTHENUM\\{Hid}_GENERIC" });
            case "le":
                string rev = $"{profile.VersionNumber ?? 0x0100:x4}";
                string dev = $"BTHLEDevice\\{Hogp}_Dev_VID&{source:x2}{v}_PID&{p}";
                return (new[] { $"{dev}_REV&{rev}", dev, $"BTHLEDevice\\{Hogp}_LOCALMFG&{LocalRadioCompany:x4}" },
                        new[] { $"BTHLEDevice\\{Hogp}", "BTHLEDevice\\GenericATTService" });
            default:
                throw new InvalidOperationException(
                    $"Profile '{profile.Id}': $.bluetoothTransport is \"{profile.BluetoothTransport}\", not \"classic\" or \"le\".");
        }
    }

    /// <summary>The Bluetooth HID service (classic) and HID over GATT
    /// service (LE) IDs a real Bluetooth device's IDs and paths carry.</summary>
    const string Hid = "{00001124-0000-1000-8000-00805f9b34fb}";
    const string Hogp = "{00001812-0000-1000-8000-00805f9b34fb}";

    /// <summary>The address field of an LE segment. A plan is made per
    /// profile, not per device, so it names no address: twelve zeros.</summary>
    const string NoAddress = "000000000000";

    /// <summary>Whether the profile's vendor ID source is the Bluetooth SIG
    /// (true) or the USB-IF (false, the default).</summary>
    static bool SigVendorSource(ControllerProfile profile) => profile.BluetoothVendorIdSource switch
    {
        null or "usb" => false,
        "bluetooth" => true,
        var s => throw new InvalidOperationException(
            $"Profile '{profile.Id}': $.bluetoothVendorIdSource is \"{s}\", not \"usb\" or \"bluetooth\"."),
    };

    /// <summary>Issue #80: the enumerator a Bluetooth profile's parent is
    /// created under, which HidClass copies into its HID child's path, so
    /// the path carries the marker a real device of the transport carries.
    /// A real classic pad's child is
    /// <c>HID\{00001124-...}_VID&amp;0002054c_PID&amp;0ce6\...</c>, the
    /// segment of its BTHENUM parent, and a real LE pad's is
    /// <c>HID\{00001812-...}&amp;Dev&amp;VID_045e&amp;PID_0b13&amp;REV_0523&amp;&lt;address&gt;&amp;IG_00\...</c>
    /// (the devbox's records), <c>&amp;IG_00</c> on an XInput pad alone.
    /// Hex digits are lowercase, as there. The LE form takes the profile's
    /// version number as its revision and <see cref="NoAddress"/>. Programs
    /// that read the bus from the path (DS4Windows' Switch Pro and Joy-Con
    /// drivers test it for {00001124-...}) read Bluetooth. The XInput form
    /// keeps <c>&amp;IG_00</c> at its end, which SDL and HIDAPI test.</summary>
    static string BluetoothSegment(ControllerProfile profile, string vid, string pid, bool xinput)
    {
        string v = vid.ToLowerInvariant(), p = pid.ToLowerInvariant();
        string ig = xinput ? "&IG_00" : "";
        switch (profile.BluetoothTransport)
        {
            case null:
            case "classic":
                return $"{Hid}_VID&{(SigVendorSource(profile) ? 1 : 2):x4}{v}_PID&{p}{ig}";
            case "le":
                return $"{Hogp}&Dev&VID_{v}&PID_{p}&REV_{profile.VersionNumber ?? 0x0100:x4}&{NoAddress}{ig}";
            default:
                throw new InvalidOperationException(
                    $"Profile '{profile.Id}': $.bluetoothTransport is \"{profile.BluetoothTransport}\", not \"classic\" or \"le\".");
        }
    }

    /// <summary>The segment of a real Bluetooth pad's own node, which a
    /// parent with xinputhid on it is created under:
    /// <c>{00001124-...}_VID&amp;0002045e_PID&amp;02fd</c> on a classic one and
    /// <c>{00001812-...}_Dev_VID&amp;02045e_PID&amp;0b13_REV&amp;0523_&lt;address&gt;</c>
    /// on an LE one. xinputhid makes the HID child's segment from it: it
    /// exchanges <c>&amp;</c> and <c>_</c>, leaves the vendor ID source out and
    /// adds <c>&amp;IG_00</c> (<see cref="ChildSegments"/>).</summary>
    static string TransportSegment(ControllerProfile profile, string vid, string pid) =>
        profile.BluetoothTransport == "le"
            ? $"{Hogp}_Dev_VID&{(SigVendorSource(profile) ? 1 : 2):x2}{vid.ToLowerInvariant()}_PID&{pid.ToLowerInvariant()}_REV&{profile.VersionNumber ?? 0x0100:x4}_{NoAddress}"
            : BluetoothSegment(profile, vid, pid, xinput: false);

    /// <summary>Whether <paramref name="segment"/> has the LE form
    /// <see cref="TransportSegment"/> gives. The classic form is
    /// <see cref="BluetoothSegment"/>'s.</summary>
    static bool IsLeTransportSegment(string segment)
    {
        // {00001812-...}_Dev_VID&ssvvvv_PID&pppp_REV&rrrr_aaaaaaaaaaaa:
        // 38 + 9 + 6 + 5 + 4 + 5 + 4 + 1 + 12 characters.
        var s = segment.AsSpan();
        return s.Length == 84 && s.StartsWith(Hogp, StringComparison.OrdinalIgnoreCase)
            && s.Slice(38, 9).Equals("_Dev_VID&", StringComparison.OrdinalIgnoreCase)
            && IsHex(s.Slice(47, 6))
            && s.Slice(53, 5).Equals("_PID&", StringComparison.OrdinalIgnoreCase)
            && IsHex(s.Slice(58, 4))
            && s.Slice(62, 5).Equals("_REV&", StringComparison.OrdinalIgnoreCase)
            && IsHex(s.Slice(67, 4))
            && s[71] == '_'
            && IsHex(s.Slice(72, 12));
    }

    /// <summary>Whether <paramref name="segment"/> is the one xinputhid gives
    /// the HID child of a classic pad's node,
    /// <c>{00001124-...}&amp;VID_045e&amp;PID_02fd&amp;IG_00</c>.</summary>
    static bool IsClassicXinputChildSegment(string segment)
    {
        // 38 + 5 + 4 + 5 + 4 + 6 characters.
        var s = segment.AsSpan();
        return s.Length == 62 && s.StartsWith(Hid, StringComparison.OrdinalIgnoreCase)
            && s.Slice(38, 5).Equals("&VID_", StringComparison.OrdinalIgnoreCase)
            && IsHex(s.Slice(43, 4))
            && s.Slice(47, 5).Equals("&PID_", StringComparison.OrdinalIgnoreCase)
            && IsHex(s.Slice(52, 4))
            && s.Slice(56, 6).Equals("&IG_00", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Whether <paramref name="segment"/> has the form
    /// <see cref="BluetoothSegment"/> gives, with <c>&amp;IG_00</c> at its
    /// end when <paramref name="xinput"/> and without it otherwise. The
    /// test is the shape, character by character, never ownership: a real
    /// classic pad's HID child has the same segment, so whoever walks these
    /// proves a devnode HIDMaestro's by its parent's hardware IDs.</summary>
    internal static bool IsBluetoothSegment(string segment, bool xinput)
    {
        var s = segment.AsSpan();
        if (xinput)
        {
            if (!s.EndsWith("&IG_00", StringComparison.OrdinalIgnoreCase)) return false;
            s = s[..^6];
        }
        // {00001124-...}_VID&ssssvvvv_PID&pppp: 38 + 5 + 8 + 5 + 4 characters.
        if (s.Length == 60 && s.StartsWith(Hid, StringComparison.OrdinalIgnoreCase))
            return s.Slice(38, 5).Equals("_VID&", StringComparison.OrdinalIgnoreCase)
                && IsHex(s.Slice(43, 8))
                && s.Slice(51, 5).Equals("_PID&", StringComparison.OrdinalIgnoreCase)
                && IsHex(s.Slice(56, 4));
        // {00001812-...}&Dev&VID_vvvv&PID_pppp&REV_rrrr&aaaaaaaaaaaa:
        // 38 + 9 + 4 + 5 + 4 + 5 + 4 + 1 + 12 characters.
        if (s.Length == 82 && s.StartsWith(Hogp, StringComparison.OrdinalIgnoreCase))
            return s.Slice(38, 9).Equals("&Dev&VID_", StringComparison.OrdinalIgnoreCase)
                && IsHex(s.Slice(47, 4))
                && s.Slice(51, 5).Equals("&PID_", StringComparison.OrdinalIgnoreCase)
                && IsHex(s.Slice(56, 4))
                && s.Slice(60, 5).Equals("&REV_", StringComparison.OrdinalIgnoreCase)
                && IsHex(s.Slice(65, 4))
                && s[69] == '&'
                && IsHex(s.Slice(70, 12));
        return false;
    }

    /// <summary>Whether <paramref name="enumerator"/> is a Bluetooth
    /// profile's parent enumerator: under SWD without <c>&amp;IG_00</c> for a
    /// plain device and for a pad with xinputhid on its own node
    /// (<see cref="TransportSegment"/>), under ROOT without it for a plain
    /// device of 2.4.2 and 2.4.3, and under SWD with it for the Bluetooth
    /// Xbox pads of those two. A shared
    /// form: a real classic pad's HID child carries the same segment, so
    /// every walk proves an instance under it HIDMaestro's by its hardware
    /// IDs, as under HIDClass.</summary>
    internal static bool IsBluetoothParent(string enumerator) =>
        IsBluetoothSegment(enumerator, xinput: false) || IsBluetoothSegment(enumerator, xinput: true)
        || IsLeTransportSegment(enumerator);

    static bool IsHex(ReadOnlySpan<char> s)
    {
        foreach (char c in s)
            if (!char.IsAsciiHexDigit(c)) return false;
        return s.Length > 0;
    }

    /// <summary>Whether <paramref name="enumerator"/> is one a plan of this
    /// release or an earlier one creates ROOT parents under: <c>HIDClass</c>
    /// (the digitizers', and every plain USB device's up to 2.4.3),
    /// <c>VID_xxxx&amp;PID_yyyy&amp;IG_00</c> with four hex digits each, or a
    /// Bluetooth profile's segment without <c>&amp;IG_00</c>
    /// (<see cref="IsBluetoothSegment"/>, up to 2.4.3). The rival scan
    /// (<see cref="DeviceManager.ClearParentIdPrefixRivals"/>) covers every
    /// one of them.</summary>
    public static bool IsRootParentEnumerator(string enumerator)
    {
        if (string.Equals(enumerator, "HIDClass", StringComparison.OrdinalIgnoreCase)) return true;
        if (IsBluetoothSegment(enumerator, xinput: false)) return true;
        // VID_xxxx&PID_yyyy&IG_00: 4 + 4 + 5 + 4 + 6 characters.
        if (enumerator.Length != 23) return false;
        return enumerator.StartsWith("VID_", StringComparison.OrdinalIgnoreCase)
            && IsHex4(enumerator, 4)
            && string.Compare(enumerator, 8, "&PID_", 0, 5, StringComparison.OrdinalIgnoreCase) == 0
            && IsHex4(enumerator, 13)
            && string.Compare(enumerator, 17, "&IG_00", 0, 6, StringComparison.OrdinalIgnoreCase) == 0;
    }

    /// <summary>The segment of an Xbox pad on a cable whose HID device has a
    /// product ID of its own (<see cref="ControllerProfile.HidPid"/>), as
    /// Windows gives the HID device of every such pad 045E:02FF. HidClass
    /// copies it into the HID device's path.
    /// <para>GameInput takes a pad's IDs from the instance ID of the node
    /// xinputhid is on, at the first <c>VID</c> in it, written
    /// <c>VID_xxxx&amp;PID_yyyy</c> or <c>VID&amp;xxxx_PID&amp;yyyy</c>. Where
    /// it finds neither it asks the XUSB device, but takes nothing from one
    /// that answers 045E:02FF, and the pad then has no IDs. So the pad's own
    /// come first, in the second form. The pair after them is the HID
    /// device's, for a program that reads <c>VID_</c> and <c>PID_</c> out of a
    /// name with <c>IG_</c> in it and compares them with what DirectInput
    /// gives, to tell an XInput pad from another.</para></summary>
    static string CableSegment(string vid, string pid, string hidPid) =>
        $"HIDMAESTRO_VID&{vid}_PID&{pid}_VID_{vid}_PID_{hidPid}&IG_00";

    /// <summary>Whether <paramref name="enumerator"/> is one a plan creates
    /// SWD parents under: <c>HIDMAESTRO_VID_xxxx_PID_yyyy&amp;IG_00</c>
    /// or <c>HIDMAESTRO_VID&amp;xxxx_PID&amp;zzzz_VID_xxxx_PID_yyyy&amp;IG_00</c>
    /// (the xinputhid path, <see cref="CableSegment"/>), <c>VID_xxxx&amp;PID_yyyy</c> with four hex digits
    /// each (a plain USB device), the same with <c>&amp;REV_rrrr&amp;IG_00</c>
    /// (<see cref="IsCompanionPadParent"/>), or a Bluetooth profile's: a plain device's
    /// segment, an Xbox pad's own node (<see cref="TransportSegment"/>), or
    /// the segment with <c>&amp;IG_00</c> of a pad that names no Bluetooth HID
    /// device (<see cref="IsBluetoothParent"/>). A plain USB device's is the segment of a real
    /// USB device's HID child too, so whoever walks it proves a devnode
    /// HIDMaestro's by its parent's hardware IDs.</summary>
    public static bool IsSwdParentEnumerator(string enumerator)
    {
        if (IsBluetoothParent(enumerator) || IsCompanionPadParent(enumerator)) return true;
        // VID_xxxx&PID_yyyy: 4 + 4 + 5 + 4 characters.
        if (enumerator.Length == 17)
            return enumerator.StartsWith("VID_", StringComparison.OrdinalIgnoreCase)
                && IsHex4(enumerator, 4)
                && string.Compare(enumerator, 8, "&PID_", 0, 5, StringComparison.OrdinalIgnoreCase) == 0
                && IsHex4(enumerator, 13);
        // HIDMAESTRO_VID&xxxx_PID&zzzz ahead of the rest (CableSegment):
        // 15 + 4 + 5 + 4 characters.
        if (enumerator.Length == 52
            && enumerator.StartsWith("HIDMAESTRO_VID&", StringComparison.OrdinalIgnoreCase)
            && IsHex4(enumerator, 15)
            && string.Compare(enumerator, 19, "_PID&", 0, 5, StringComparison.OrdinalIgnoreCase) == 0
            && IsHex4(enumerator, 24))
            enumerator = string.Concat("HIDMAESTRO", enumerator.AsSpan(28));
        // HIDMAESTRO_VID_xxxx_PID_yyyy&IG_00: 15 + 4 + 5 + 4 + 6 characters.
        if (enumerator.Length != 34) return false;
        return enumerator.StartsWith("HIDMAESTRO_VID_", StringComparison.OrdinalIgnoreCase)
            && IsHex4(enumerator, 15)
            && string.Compare(enumerator, 19, "_PID_", 0, 5, StringComparison.OrdinalIgnoreCase) == 0
            && IsHex4(enumerator, 24)
            && string.Compare(enumerator, 28, "&IG_00", 0, 6, StringComparison.OrdinalIgnoreCase) == 0;
    }

    /// <summary>Whether <paramref name="enumerator"/> is the segment of a
    /// pad with an XUSB companion:
    /// <c>VID_xxxx&amp;PID_yyyy&amp;REV_rrrr&amp;IG_00</c>.</summary>
    internal static bool IsCompanionPadParent(string enumerator) =>
        // 4 + 4 + 5 + 4 + 5 + 4 + 6 characters.
        enumerator.Length == 32
        && enumerator.StartsWith("VID_", StringComparison.OrdinalIgnoreCase)
        && IsHex4(enumerator, 4)
        && string.Compare(enumerator, 8, "&PID_", 0, 5, StringComparison.OrdinalIgnoreCase) == 0
        && IsHex4(enumerator, 13)
        && string.Compare(enumerator, 17, "&REV_", 0, 5, StringComparison.OrdinalIgnoreCase) == 0
        && IsHex4(enumerator, 22)
        && string.Compare(enumerator, 26, "&IG_00", 0, 6, StringComparison.OrdinalIgnoreCase) == 0;

    /// <summary>The segments a parent's HID child can carry. One is the
    /// parent's own, which HidClass copies. A parent under a Bluetooth
    /// node's segment (<see cref="TransportSegment"/>) can have xinputhid on
    /// it, whose child then carries the pad's, the one a Bluetooth LE Xbox
    /// pad's parent of 2.4.2 and 2.4.3 had itself:
    /// <c>{00001812-...}&amp;Dev&amp;VID_045e&amp;PID_0b13&amp;REV_0523&amp;&lt;address&gt;&amp;IG_00</c>
    /// or <c>{00001124-...}&amp;VID_045e&amp;PID_02fd&amp;IG_00</c>.</summary>
    internal static IReadOnlyList<string> ChildSegments(string enumerator)
    {
        // The vendor ID source, "0002" before a classic pad's vendor ID and
        // "02" before an LE one's, is no part of the child's.
        if (IsLeTransportSegment(enumerator))
            return new[] { enumerator, $"{Hogp}&Dev&VID_{enumerator[49..53]}&PID_{enumerator[58..62]}&REV_{enumerator[67..71]}&{enumerator[72..84]}&IG_00" };
        if (IsBluetoothSegment(enumerator, xinput: false) && enumerator.StartsWith(Hid, StringComparison.OrdinalIgnoreCase))
            return new[] { enumerator, $"{Hid}&VID_{enumerator[47..51]}&PID_{enumerator[56..60]}&IG_00" };
        return new[] { enumerator };
    }

    /// <summary>Whether a HID child's enumerator segment,
    /// <c>HID\&lt;segment&gt;\...</c>, is one a plan's parent gives its child.
    /// HidClass takes the segment from the parent's own: ROOT\HIDCLASS\...
    /// has the child HID\HIDCLASS\... (read from the devbox's registry), and
    /// so on for each enumerator a plan creates parents under. xinputhid on
    /// the parent gives its own (<see cref="ChildSegments"/>). With more than
    /// one top-level collection each child carries its number,
    /// <c>&amp;Col01</c>, at the segment's end or before
    /// <c>&amp;IG_00</c>.</summary>
    public static bool IsHidChildEnumerator(string segment)
    {
        string s = WithoutCollection(segment);
        return IsRootParentEnumerator(s) || IsSwdParentEnumerator(s) || IsClassicXinputChildSegment(s);
    }

    static string WithoutCollection(string segment)
    {
        // &ColNN: 4 + 2 characters.
        int at = segment.LastIndexOf("&Col", StringComparison.OrdinalIgnoreCase);
        if (at < 0 || at + 6 > segment.Length || !IsHex(segment.AsSpan(at + 4, 2))) return segment;
        var rest = segment.AsSpan(at + 6);
        return rest.Length == 0 || rest.Equals("&IG_00", StringComparison.OrdinalIgnoreCase) ? segment.Remove(at, 6) : segment;
    }

    static bool IsHex4(string s, int at)
    {
        for (int i = at; i < at + 4; i++)
            if (!Uri.IsHexDigit(s[i])) return false;
        return true;
    }

    /// <summary>The plan as text, one field to a line, for the golden
    /// record layout_audit_check keeps.</summary>
    public string Describe(string profileId)
    {
        var sb = new StringBuilder();
        void Line(string name, string value) => sb.Append(profileId).Append(' ').Append(name).Append('=').Append(value).Append('\n');
        Line("path", Path.ToString());
        Line("enumerator", Enumerator ?? "-");
        Line("hardwarePid", $"{HardwarePid:X4}");
        Line("hardwareIds", string.Join("|", HardwareIds));
        Line("compatibleIds", string.Join("|", CompatibleIds));
        Line("xusbCompanion", XusbCompanion ? "1" : "0");
        Line("companionHardwareIds", string.Join("|", CompanionHardwareIds));
        Line("companionCompatibleIds", string.Join("|", CompanionCompatibleIds));
        Line("functionMode", FunctionMode.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Line("waitsForXInputSlot", WaitsForXInputSlot ? "1" : "0");
        Line("packsGip", PacksGip ? "1" : "0");
        if (WgiOnCompanion) Line("wgiOnCompanion", "1");
        if (CompanionAbove) Line("companionAbove", "1");
        Line("busType", BusType.ToString());
        return sb.ToString();
    }
}
