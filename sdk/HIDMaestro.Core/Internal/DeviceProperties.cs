using System;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

namespace HIDMaestro.Internal;

/// <summary>
/// Per-device property setters: friendly name, device description, bus-reported
/// device description. These are the names games and the OS show in joy.cpl,
/// Device Manager, Settings, browser pickers, etc.
///
/// <para>Each setter takes two names: one for the node it is given, the
/// device node a create made, and one for the nodes under it, which are the
/// device's HID device (a profile's deviceDescription and
/// hidDeviceDescription). A profile without a hidDeviceDescription passes
/// null for the second, and the HID device keeps the name Windows gives it,
/// as a real device's does (<see cref="NameHidDevice"/>).</para>
///
/// <para>The HID class driver tends to override <c>FriendlyName</c> and
/// <c>DeviceDesc</c> after device install (it pulls them from the INF), so
/// these helpers always set the property via <c>CM_Set_DevNode_PropertyW</c>
/// (which goes through the kernel and beats the INF defaults) rather than
/// writing the registry directly. The Enum subkeys are also owned by
/// TrustedInstaller, so direct registry writes from elevated admin shells
/// fail with PermissionDenied: the kernel-mode property API is the only
/// reliable path.</para>
///
/// <para><b>Multi-controller filtering:</b> the per-controller variants
/// (<see cref="FixHidChildNames"/>, <see cref="ApplyFriendlyNameForController"/>)
/// take an explicit <c>controllerIndex</c> and only touch devices whose
/// <c>Device Parameters\ControllerIndex</c> registry value matches. Without
/// this filter, naming controller N can clobber controller N-1's name.</para>
/// </summary>
internal static partial class DeviceProperties
{
    // ── DEVPKEY constants ────────────────────────────────────────────────

    // DEVPKEY_Device_DeviceDesc = {a45c254e-df1c-4efd-8020-67d146a850e0}, 2
    private static DEVPROPKEY DEVPKEY_DeviceDesc = new()
    {
        fmtid = new Guid(0xa45c254e, 0xdf1c, 0x4efd, 0x80, 0x20, 0x67, 0xd1, 0x46, 0xa8, 0x50, 0xe0),
        pid = 2
    };

    // DEVPKEY_Device_FriendlyName = {a45c254e-df1c-4efd-8020-67d146a850e0}, 14
    private static DEVPROPKEY DEVPKEY_FriendlyName = new()
    {
        fmtid = new Guid(0xa45c254e, 0xdf1c, 0x4efd, 0x80, 0x20, 0x67, 0xd1, 0x46, 0xa8, 0x50, 0xe0),
        pid = 14
    };

    // DEVPKEY_Device_BusReportedDeviceDesc = {540b947e-8b40-45bc-a8a2-6a0b894cbda2}, 4
    private static DEVPROPKEY DEVPKEY_BusReportedDeviceDesc = new()
    {
        fmtid = new Guid(0x540b947e, 0x8b40, 0x45bc, 0xa8, 0xa2, 0x6a, 0x0b, 0x89, 0x4c, 0xbd, 0xa2),
        pid = 4
    };

    // DEVPKEY_Device_DriverDesc = {a8b865dd-2e3d-4094-ad97-e593a70c75d6}, 4
    private static DEVPROPKEY DEVPKEY_DriverDesc = new()
    {
        fmtid = new Guid(0xa8b865dd, 0x2e3d, 0x4094, 0xad, 0x97, 0xe5, 0x93, 0xa7, 0x0c, 0x75, 0xd6),
        pid = 4
    };

    // DEVPKEY_Device_DriverProvider = {a8b865dd-2e3d-4094-ad97-e593a70c75d6}, 9
    private static DEVPROPKEY DEVPKEY_DriverProvider = new()
    {
        fmtid = new Guid(0xa8b865dd, 0x2e3d, 0x4094, 0xad, 0x97, 0xe5, 0x93, 0xa7, 0x0c, 0x75, 0xd6),
        pid = 9
    };

    // DEVPKEY_Device_InstanceId = {78c34fc8-104a-4aca-9ea4-524d52996e57}, 256
    private static DEVPROPKEY DEVPKEY_InstanceId = new()
    {
        fmtid = new Guid(0x78c34fc8, 0x104a, 0x4aca, 0x9e, 0xa4, 0x52, 0x4d, 0x52, 0x99, 0x6e, 0x57),
        pid = 256
    };

    // DEVPKEY_Bluetooth_DeviceAddress = {2bd67d8b-8beb-48d5-87e0-6cda3428040a}, 1
    // (bthguid.h), PKEY_DeviceInterface_Bluetooth_DeviceAddress in hidapi
    private static DEVPROPKEY DEVPKEY_BluetoothAddress = new()
    {
        fmtid = new Guid(0x2bd67d8b, 0x8beb, 0x48d5, 0x87, 0xe0, 0x6c, 0xda, 0x34, 0x28, 0x04, 0x0a),
        pid = 1
    };

    // DEVPKEY_Bluetooth_DeviceManufacturer = {2bd67d8b-8beb-48d5-87e0-6cda3428040a}, 4
    // (bthguid.h), PKEY_DeviceInterface_Bluetooth_Manufacturer in hidapi
    private static DEVPROPKEY DEVPKEY_BluetoothManufacturer = new()
    {
        fmtid = new Guid(0x2bd67d8b, 0x8beb, 0x48d5, 0x87, 0xe0, 0x6c, 0xda, 0x34, 0x28, 0x04, 0x0a),
        pid = 4
    };

    private const uint DEVPROP_TYPE_EMPTY = 0x00;
    private const uint DEVPROP_TYPE_STRING = 0x12;

    /// <summary>Who made the driver package on a present devnode, as its
    /// INF names the provider, or null.</summary>
    internal static string? DriverProviderOf(string instanceId) =>
        CM_Locate_DevNodeW(out uint node, instanceId, 0) == 0 ? ReadString(node, ref DEVPKEY_DriverProvider) : null;

    // ── a Bluetooth LE device's address and maker ────────────────────────

    /// <summary>The address of the Bluetooth LE device on
    /// <paramref name="index"/>, in the form Windows gives a real one's node:
    /// 12 lowercase hex digits with no separator, as read from the nodes of
    /// an Xbox Series pad, an Elite Series 2 and two Steam Controllers
    /// (2026-12-27). The first byte, 02, marks a locally administered
    /// address, which no maker of radios gives out. 48 4D is HM, and the rest
    /// is the index, so two devices of one kind have two addresses.</summary>
    internal static string BluetoothAddress(int index) => $"02484d{index & 0xFFFFFF:x6}";

    /// <summary>Gives <paramref name="instanceId"/>, the node a Bluetooth LE
    /// device's HID device sits under, the two properties Windows' Bluetooth
    /// enumerator gives a real one's: the address and the maker. hidapi and
    /// SDL's copy of it show them as the device's serial number and maker
    /// (windows/hid.c, hid_internal_get_ble_info). A program reads them as it
    /// sees the HID device, so they are written before that arrives. False
    /// when one could not be written.</summary>
    internal static bool SetBluetoothLe(string instanceId, int index, string? maker)
    {
        if (CM_Locate_DevNodeW(out uint node, instanceId, 0) != 0) return false;
        bool address = SetString(node, ref DEVPKEY_BluetoothAddress, BluetoothAddress(index));
        return SetString(node, ref DEVPKEY_BluetoothManufacturer, maker) && address;
    }

    /// <summary>Takes the two off a node whose record an earlier device of a
    /// Bluetooth LE identity left them on, for a device of a profile that is
    /// none.</summary>
    internal static void ClearBluetoothLe(string instanceId)
    {
        if (CM_Locate_DevNodeW(out uint node, instanceId, 0) != 0 || ReadString(node, ref DEVPKEY_BluetoothAddress) == null) return;
        SetString(node, ref DEVPKEY_BluetoothAddress, null);
        SetString(node, ref DEVPKEY_BluetoothManufacturer, null);
    }

    /// <summary>The address and the maker a node carries, null for one it
    /// does not.</summary>
    internal static (string? Address, string? Maker) BluetoothLeOf(string instanceId) =>
        CM_Locate_DevNodeW(out uint node, instanceId, 0) == 0
            ? (ReadString(node, ref DEVPKEY_BluetoothAddress), ReadString(node, ref DEVPKEY_BluetoothManufacturer))
            : (null, null);

    /// <summary>Sets a string property, or takes it off with null or an empty
    /// string. One that is right already is not written again.</summary>
    private static bool SetString(uint node, ref DEVPROPKEY key, string? value)
    {
        string? now = ReadString(node, ref key);
        if (string.IsNullOrEmpty(value))
            return now == null || CM_Set_DevNode_PropertyW(node, ref key, DEVPROP_TYPE_EMPTY, null, 0, 0) == 0;
        if (now == value) return true;
        byte[] bytes = Encoding.Unicode.GetBytes(value + "\0");
        return CM_Set_DevNode_PropertyW(node, ref key, DEVPROP_TYPE_STRING, bytes, (uint)bytes.Length, 0) == 0;
    }

    // ── public helpers ───────────────────────────────────────────────────

    /// <summary>Set the bus-reported device description on the given device
    /// instance to <paramref name="description"/> and on its first HID child
    /// (if present) to <paramref name="hidDescription"/>, or leaves the child
    /// Windows' own with null.</summary>
    public static void SetBusReportedDeviceDesc(string instanceId, string description, string? hidDescription)
    {
        if (CM_Locate_DevNodeW(out uint devInst, instanceId, 0) != 0) return;

        byte[] strBytes = Encoding.Unicode.GetBytes(description + "\0");
        CM_Set_DevNode_PropertyW(devInst, ref DEVPKEY_BusReportedDeviceDesc,
            DEVPROP_TYPE_STRING, strBytes, (uint)strBytes.Length, 0);

        if (HidChild(devInst, out uint childInst))
        {
            if (hidDescription == null) { NameHidDevice(childInst, null, description); return; }
            byte[] hidBytes = Encoding.Unicode.GetBytes(hidDescription + "\0");
            CM_Set_DevNode_PropertyW(childInst, ref DEVPKEY_BusReportedDeviceDesc,
                DEVPROP_TYPE_STRING, hidBytes, (uint)hidBytes.Length, 0);
        }
    }

    /// <summary>Set FriendlyName + DeviceDesc on the given root device instance
    /// to <paramref name="name"/> and on its first HID child to
    /// <paramref name="hidName"/>, or leaves the child Windows' own with
    /// null. Returns false if the device couldn't be located.</summary>
    public static bool SetDeviceFriendlyName(string rootInstanceId, string name, string? hidName)
    {
        if (CM_Locate_DevNodeW(out uint devInst, rootInstanceId, 0) != 0)
            return false;

        byte[] strBytes = Encoding.Unicode.GetBytes(name + "\0");

        CM_Set_DevNode_PropertyW(devInst, ref DEVPKEY_FriendlyName,
            DEVPROP_TYPE_STRING, strBytes, (uint)strBytes.Length, 0);
        CM_Set_DevNode_PropertyW(devInst, ref DEVPKEY_DeviceDesc,
            DEVPROP_TYPE_STRING, strBytes, (uint)strBytes.Length, 0);

        if (HidChild(devInst, out uint childInst))
        {
            if (hidName == null) { NameHidDevice(childInst, null, name); return true; }
            byte[] hidBytes = Encoding.Unicode.GetBytes(hidName + "\0");
            CM_Set_DevNode_PropertyW(childInst, ref DEVPKEY_FriendlyName,
                DEVPROP_TYPE_STRING, hidBytes, (uint)hidBytes.Length, 0);
            CM_Set_DevNode_PropertyW(childInst, ref DEVPKEY_DeviceDesc,
                DEVPROP_TYPE_STRING, hidBytes, (uint)hidBytes.Length, 0);
        }
        return true;
    }

    /// <summary>v1.3.0: coalesced setter that does what
    /// <see cref="SetBusReportedDeviceDesc"/> + <see cref="SetDeviceFriendlyName"/>
    /// do back-to-back, but resolves the devnode + HID child once instead of
    /// twice. Saves 2 CM_Locate_DevNodeW + 2 CM_Get_Child kernel transitions
    /// per controller: small but called per-CreateController on the
    /// critical path. The root gets <paramref name="name"/> and its first HID
    /// child <paramref name="hidName"/>, or Windows' own name with null.
    /// Returns false if the root devnode wasn't located.</summary>
    public static bool SetAllNamingProperties(string rootInstanceId, string name, string? hidName)
    {
        if (CM_Locate_DevNodeW(out uint devInst, rootInstanceId, 0) != 0)
            return false;

        byte[] strBytes = Encoding.Unicode.GetBytes(name + "\0");
        uint len = (uint)strBytes.Length;

        // Root: BusReportedDeviceDesc + FriendlyName + DeviceDesc
        CM_Set_DevNode_PropertyW(devInst, ref DEVPKEY_BusReportedDeviceDesc,
            DEVPROP_TYPE_STRING, strBytes, len, 0);
        CM_Set_DevNode_PropertyW(devInst, ref DEVPKEY_FriendlyName,
            DEVPROP_TYPE_STRING, strBytes, len, 0);
        CM_Set_DevNode_PropertyW(devInst, ref DEVPKEY_DeviceDesc,
            DEVPROP_TYPE_STRING, strBytes, len, 0);

        // HID child (if any): the same triple, with the HID device's name
        if (HidChild(devInst, out uint childInst))
            NameHidDevice(childInst, hidName, name);
        return true;
    }

    /// <summary>The first child of <paramref name="parent"/> when it is a HID
    /// device. An Xbox 360 pad's XUSB companion has the pad's HID parent for
    /// a child, which has a name of its own.</summary>
    private static bool HidChild(uint parent, out uint child) =>
        CM_Get_Child(out child, parent, 0) == 0 && IsHid(child);

    private static bool IsHid(uint inst) =>
        ReadString(inst, ref DEVPKEY_InstanceId)?.StartsWith(@"HID\", StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>Names one HID device: <paramref name="hidName"/>, or, with
    /// null, the name Windows gives it.
    ///
    /// <para>Windows gives a HID device a description alone, the one of the
    /// INF that binds it ("HID-compliant game controller" from input.inf),
    /// and no friendly name. Read on the HID devices of the development
    /// laptop, 2026-12-27. Windows.Gaming.Input shows that description as
    /// the controller's name, for a real pad and for a USB/IP one.</para>
    ///
    /// <para>Releases before 2.4.4 wrote the device node's name
    /// (<paramref name="nodeName"/>) as its friendly name and as its
    /// description, and an install of its driver after that put the INF's
    /// description back. So a friendly name goes, and the driver's
    /// description comes back, where either is the node's name or both are
    /// one text. Anything else stays, a friendly name that another program's
    /// INF gave among it. The bus-reported description is no mark of those
    /// releases: Windows refuses that write with CR_ACCESS_DENIED (read on
    /// build 26200).</para></summary>
    private static void NameHidDevice(uint inst, string? hidName, string nodeName)
    {
        if (hidName != null)
        {
            byte[] bytes = Encoding.Unicode.GetBytes(hidName + "\0");
            Set(ref DEVPKEY_BusReportedDeviceDesc, bytes);
            Set(ref DEVPKEY_FriendlyName, bytes);
            Set(ref DEVPKEY_DeviceDesc, bytes);
            return;
        }
        string? friendly = ReadString(inst, ref DEVPKEY_FriendlyName), description = ReadString(inst, ref DEVPKEY_DeviceDesc);
        if (friendly is { Length: > 0 } && (friendly == description || friendly == nodeName))
        {
            CM_Set_DevNode_PropertyW(inst, ref DEVPKEY_FriendlyName, DEVPROP_TYPE_EMPTY, null, 0, 0);
            CM_Set_DevNode_PropertyW(inst, ref DEVPKEY_BusReportedDeviceDesc, DEVPROP_TYPE_EMPTY, null, 0, 0);
        }
        if (description is { Length: > 0 } && (description == friendly || description == nodeName) &&
            ReadString(inst, ref DEVPKEY_DriverDesc) is { Length: > 0 } driver && driver != description)
            Set(ref DEVPKEY_DeviceDesc, Encoding.Unicode.GetBytes(driver + "\0"));

        void Set(ref DEVPROPKEY key, byte[] value) =>
            CM_Set_DevNode_PropertyW(inst, ref key, DEVPROP_TYPE_STRING, value, (uint)value.Length, 0);
    }

    /// <summary>A string property of a devnode, or null when it has
    /// none.</summary>
    private static string? ReadString(uint inst, ref DEVPROPKEY key)
    {
        uint size = 0;
        CM_Get_DevNode_PropertyW(inst, ref key, out _, null, ref size, 0);
        if (size == 0) return null;
        var buf = new byte[size];
        return CM_Get_DevNode_PropertyW(inst, ref key, out uint type, buf, ref size, 0) == 0 && type == DEVPROP_TYPE_STRING
            ? Encoding.Unicode.GetString(buf, 0, (int)size).TrimEnd('\0') : null;
    }

    /// <summary>Sets FriendlyName + DeviceDesc on every <c>ROOT\VID_*</c>
    /// HIDMaestro root device whose <c>Device Parameters\ControllerIndex</c>
    /// matches <paramref name="controllerIndex"/> to <paramref name="name"/>,
    /// and on the device's first HID child to <paramref name="hidName"/>, or
    /// leaves the child Windows' own with null.
    /// With <paramref name="controllerIndex"/> = -1 (legacy single-
    /// controller behavior) updates ALL HIDMaestro VID_ devices regardless
    /// of index: used only by paths that don't need filtering.
    ///
    /// <para>Multi-controller setups MUST pass an explicit index, otherwise
    /// naming controller N will clobber controller N-1's name.</para>
    /// </summary>
    public static void FixHidChildNames(string name, string? hidName, int controllerIndex = -1)
    {
        byte[] strBytes = Encoding.Unicode.GetBytes(name + "\0");

        // Sweep BOTH SWD\ (post-slot-1-skip-fix) and ROOT\ (legacy) enumerator
        // roots: multi-controller setups after the migration have HIDMAESTRO
        // and gamepad companions under SWD\ while older paths may still sit
        // under ROOT\.
        foreach (var enumRoot in new[] { "SWD", "ROOT" })
        try
        {
            using var enumKey = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Enum\{enumRoot}");
            if (enumKey == null) continue;

            foreach (var sub in enumKey.GetSubKeyNames())
            {
                // Accept the pre-SWD `VID_xxx&PID_yyy&IG_00` enumerator (ROOT
                // path) and any HIDMAESTRO-prefixed SWD enumerator (current
                // gamepad companion form: HIDMAESTRO_VID_<vid>_PID_<pid>&IG_00).
                bool isVidForm = sub.StartsWith("VID_", StringComparison.OrdinalIgnoreCase);
                bool isSwdForm = sub.StartsWith("HIDMAESTRO", StringComparison.OrdinalIgnoreCase);
                if (!isVidForm && !isSwdForm) continue;

                using var subKey = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Enum\{enumRoot}\{sub}");
                if (subKey == null) continue;

                foreach (var inst in subKey.GetSubKeyNames())
                {
                    if (controllerIndex >= 0)
                    {
                        using var dpKey = Registry.LocalMachine.OpenSubKey(
                            $@"SYSTEM\CurrentControlSet\Enum\{enumRoot}\{sub}\{inst}\Device Parameters");
                        if (dpKey == null) continue;
                        var ci = dpKey.GetValue("ControllerIndex");
                        // Treat missing as index 0 so single-controller setup still works
                        int actual = ci is int v ? v : 0;
                        if (actual != controllerIndex) continue;
                    }

                    string devId = $@"{enumRoot}\{sub}\{inst}";
                    if (CM_Locate_DevNodeW(out uint devInst, devId, 0) == 0)
                    {
                        CM_Set_DevNode_PropertyW(devInst, ref DEVPKEY_FriendlyName,
                            DEVPROP_TYPE_STRING, strBytes, (uint)strBytes.Length, 0);
                        CM_Set_DevNode_PropertyW(devInst, ref DEVPKEY_DeviceDesc,
                            DEVPROP_TYPE_STRING, strBytes, (uint)strBytes.Length, 0);
                        if (HidChild(devInst, out uint childInst))
                            NameHidDevice(childInst, hidName, name);
                    }
                }
            }
        }
        catch { /* registry races during PnP transitions are non-fatal */ }
    }

    /// <summary>Final-pass friendly-name application for a specific
    /// controllerIndex. Used by the orchestration after Phase 1 to overcome
    /// a race where per-controller renames during setup get clobbered by
    /// PnP driver-bind on the first controller. Iterates the enumerators of
    /// a plan under SWD and ROOT (<c>VID_*</c>, <c>HIDMAESTRO*</c>,
    /// <c>HIDClass</c>, a Bluetooth segment) and matches by <c>Device Parameters\ControllerIndex</c>, applying
    /// FriendlyName + DeviceDesc + BusReportedDeviceDesc to the root device
    /// as <paramref name="name"/> and to every HID child/grandchild as
    /// <paramref name="hidName"/>, or leaves those Windows' own with
    /// null.</summary>
    public static void ApplyFriendlyNameForController(int controllerIndex, string name, string? hidName)
    {
        byte[] strBytes = Encoding.Unicode.GetBytes(name + "\0");

        void Apply(uint inst, byte[] bytes)
        {
            CM_Set_DevNode_PropertyW(inst, ref DEVPKEY_FriendlyName,
                DEVPROP_TYPE_STRING, bytes, (uint)bytes.Length, 0);
            CM_Set_DevNode_PropertyW(inst, ref DEVPKEY_DeviceDesc,
                DEVPROP_TYPE_STRING, bytes, (uint)bytes.Length, 0);
            CM_Set_DevNode_PropertyW(inst, ref DEVPKEY_BusReportedDeviceDesc,
                DEVPROP_TYPE_STRING, bytes, (uint)bytes.Length, 0);
        }

        // Sweep both SWD\ (new) and ROOT\ (legacy) enumerator roots.
        foreach (var enumRoot in new[] { "SWD", "ROOT" })
        try
        {
            using var rootEnum = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Enum\{enumRoot}");
            if (rootEnum == null) continue;

            foreach (var sub in rootEnum.GetSubKeyNames())
            {
                bool isOurClass = sub.StartsWith("VID_", StringComparison.OrdinalIgnoreCase)
                               || sub.Equals("HIDMAESTRO", StringComparison.OrdinalIgnoreCase)
                               || sub.Equals("HIDCLASS", StringComparison.OrdinalIgnoreCase)
                               || sub.StartsWith("HIDMAESTRO", StringComparison.OrdinalIgnoreCase)
                               || PresentationPlan.IsBluetoothParent(sub);
                if (!isOurClass) continue;

                using var subKey = rootEnum.OpenSubKey(sub);
                if (subKey == null) continue;

                foreach (var inst in subKey.GetSubKeyNames())
                {
                    using var dpKey = Registry.LocalMachine.OpenSubKey(
                        $@"SYSTEM\CurrentControlSet\Enum\{enumRoot}\{sub}\{inst}\Device Parameters");
                    if (dpKey == null) continue;
                    var ci = dpKey.GetValue("ControllerIndex");
                    int actual = ci is int v ? v : -1;
                    if (actual != controllerIndex) continue;

                    string instId = $@"{enumRoot}\{sub}\{inst}";
                    if (CM_Locate_DevNodeW(out uint devInst, instId, 0) != 0) continue;
                    // Issue #28 (v1.3.16): a foreign device whose Device
                    // Parameters were mutated by a prior buggy claim-walk
                    // would still carry the injected ControllerIndex and
                    // re-match this filter on every FinalizeNames pass.
                    // Require HardwareID proof before renaming.
                    if (!DeviceManager.IsHidMaestroOwned(instId)) continue;

                    Apply(devInst, strBytes);

                    // Walk children (HID grandchildren etc.) and apply the
                    // HID device's name to all
                    if (CM_Get_Child(out uint child, devInst, 0) == 0)
                    {
                        uint cur = child;
                        do { if (IsHid(cur)) NameHidDevice(cur, hidName, name); }
                        while (CM_Get_Sibling(out cur, cur, 0) == 0);
                    }
                }
            }
        }
        catch { /* registry races during PnP transitions are non-fatal */ }
    }

    // ── private P/Invokes ────────────────────────────────────────────────

    [StructLayout(LayoutKind.Sequential)]
    private struct DEVPROPKEY
    {
        public Guid fmtid;
        public uint pid;
    }

    [LibraryImport("CfgMgr32.dll", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial uint CM_Locate_DevNodeW(out uint pdnDevInst, string pDeviceID, uint ulFlags);

    [LibraryImport("CfgMgr32.dll", SetLastError = true)]
    private static partial uint CM_Get_Child(out uint pdnDevInst, uint dnDevInst, uint ulFlags);

    [LibraryImport("CfgMgr32.dll", SetLastError = true)]
    private static partial uint CM_Get_Sibling(out uint pdnDevInst, uint dnDevInst, uint ulFlags);

    [LibraryImport("CfgMgr32.dll", SetLastError = true)]
    private static partial uint CM_Set_DevNode_PropertyW(uint dnDevInst, ref DEVPROPKEY propertyKey, uint propertyType, byte[]? propertyBuffer, uint propertyBufferSize, uint ulFlags);

    [LibraryImport("CfgMgr32.dll", SetLastError = true)]
    private static partial uint CM_Get_DevNode_PropertyW(uint dnDevInst, ref DEVPROPKEY propertyKey, out uint propertyType, [Out] byte[]? propertyBuffer, ref uint propertyBufferSize, uint ulFlags);
}
