// Which HID device belongs to a controller this program created: the one
// below the controller's own device node. A serial number does not tell, since
// a controller gives what a real device of its kind gives, which is none for
// many of them (profile serialNumber).
using System;
using System.Runtime.InteropServices;
using System.Threading;
using HIDMaestro;

internal static class OwnHid
{
    /// <summary>The instance ID of the device node the controller's HID
    /// devices are below: its own node on the UMDF2 driver, its USB device on
    /// the USB/IP backend. Empty for a device whose units share the serial
    /// Windows names it by. The create of a USB/IP composite does not wait for
    /// Windows, so the device before it can still have the name: this waits
    /// until that one is gone.</summary>
    internal static string NodeOf(HMController c)
    {
        if (c.Backend != HMBackend.Usbip) return c.InstanceId ?? "";
        if (c.UsbipHandle?.Device is not { } device) return "";
        for (int i = 0; !device.Arrived && i < 1_000; i++) Thread.Sleep(10);
        return device.Descriptors.UsbInstanceId ?? "";
    }

    /// <summary>True when the HID interface <paramref name="devicePath"/> is
    /// below the node <paramref name="nodeId"/>.</summary>
    internal static bool Below(string devicePath, string nodeId)
    {
        // \\?\HID#<device>#<instance>#{<class>}
        var part = devicePath.Split('#');
        if (nodeId.Length == 0 || part.Length < 4) return false;
        if (CM_Locate_DevNodeW(out uint node, $@"HID\{part[1]}\{part[2]}", 0) != 0) return false;
        var id = new char[512];
        for (int up = 0; up < 6 && CM_Get_Parent(out node, node, 0) == 0; up++)
            if (CM_Get_Device_IDW(node, id, id.Length, 0) == 0
                && new string(id).Split('\0')[0].Equals(nodeId, StringComparison.OrdinalIgnoreCase))
                return true;
        return false;
    }

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    static extern uint CM_Locate_DevNodeW(out uint node, string id, uint flags);
    [DllImport("cfgmgr32.dll")]
    static extern uint CM_Get_Parent(out uint parent, uint node, uint flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    static extern uint CM_Get_Device_IDW(uint node, char[] id, int length, uint flags);
}
