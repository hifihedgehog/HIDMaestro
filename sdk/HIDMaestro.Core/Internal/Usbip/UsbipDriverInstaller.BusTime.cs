using System;

namespace HIDMaestro.Internal.Usbip;

internal static partial class UsbipDriverInstaller
{
    /// <summary>Whether the root hub answers usbaudio's question for the bus
    /// time (USB_BUS_INTERFACE_USBDI, QueryBusTime) with Windows' interrupt
    /// time in milliseconds, as the pinned release's filter does
    /// (drivers/ude_filter/query_interface.cpp at v.0.9.8.1). True for
    /// HIDMaestro's own filter and for usbip-win2's own install of the pinned
    /// release. False beside another release's filter, which counts the bus
    /// time in its own way. A hub with no filter answers no bus time, so the
    /// frame number of a transfer is read by nobody there.</summary>
    internal static bool BusTimeIsInterruptTime()
    {
        try
        {
            foreach (uint controller in DrivenHostControllerNodes())
            {
                if (CM_Get_Child(out uint hub, controller, 0) != CR_SUCCESS) continue;
                if (!Array.Exists(GetStackProperty(hub), d => d.Equals(VendorHubFilterDriver, StringComparison.OrdinalIgnoreCase))) continue;
                string image = System.IO.Path.Combine(Environment.SystemDirectory, "drivers", HubFilterFile);
                return string.Equals(Sha256Of(image), PinnedHubFilterHash(), StringComparison.OrdinalIgnoreCase);
            }
        }
        catch (Exception e)
        {
            DeviceOrchestrator.LogDiag($"UsbipDriverInstaller: the root hub's filter could not be read: {e.GetType().Name}: {e.Message}");
        }
        return true;
    }
}
