using System;

namespace HIDMaestro.Internal.Usbip;

internal static partial class UsbipDriverInstaller
{
    /// <summary>Whether the root hub answers usbaudio's question for the bus
    /// time (USB_BUS_INTERFACE_USBDI, QueryBusTime) with Windows' interrupt
    /// time in milliseconds, as the pinned release's filter does
    /// (drivers/ude_filter/query_interface.cpp at v.0.9.8.1). True for
    /// HIDMaestro's own filter, alone or underneath another, and for
    /// usbip-win2's own install of the pinned release. False where another
    /// release's filter answers, which counts the calls. A hub with no filter
    /// answers no bus time, so the frame number of a transfer is read by
    /// nobody there.</summary>
    internal static bool BusTimeIsInterruptTime()
    {
        try
        {
            foreach (uint controller in DrivenHostControllerNodes())
            {
                if (CM_Get_Child(out uint hub, controller, 0) != CR_SUCCESS) continue;
                // From the top of the stack to its bottom. The lowest filter
                // answers, and the ones above it keep an answer that
                // succeeds.
                string[] stack = GetStackProperty(hub);
                int vendor = Array.FindIndex(stack, IsVendorFilterDriver);
                if (vendor < 0) continue;
                bool own = Array.FindIndex(stack, IsOwnFilterDriver) > vendor;
                bool follows = own || VendorHubFilterIsPinned();
                DeviceOrchestrator.LogDiag($"UsbipDriverInstaller: the root hub's bus time comes from {(own ? HubFilterService : VendorHubFilterService)} " +
                    $"({string.Join(", ", stack)}): a sound transfer's start frame is {(follows ? "on that clock" : "0")}.");
                return follows;
            }
        }
        catch (Exception e)
        {
            DeviceOrchestrator.LogDiag($"UsbipDriverInstaller: the root hub's filter could not be read: {e.GetType().Name}: {e.Message}");
        }
        return true;
    }
}
