using System;
using System.Diagnostics;
using System.Threading;

namespace HIDMaestro.Internal.Usbip;

// A composite whose device Windows restarted: turned off and on in Device
// Manager, or given another driver. The root hub's filter puts itself on a
// device once, as the hub first reports it (drivers/ude_filter/pnp.cpp at
// v.0.9.8.1, query_bus_relations), so the restarted device runs without it:
// its speaker plays in 20 ms pairs, and no SET_CONFIGURATION or SET_INTERFACE
// arrives any more. Plugged out and in again, it has the filter.
internal sealed partial class UsbipEmulatedDevice
{
    /// <summary>How old an import is before it is plugged out for this. A
    /// device whose drivers Windows still installs is left alone until then.
    /// No create is cut short: the creates that wait for their device's parts
    /// are those of devices with no sound, which this never looks at.
    /// usbip_e2e_check sets it to 0, so its restart need not
    /// wait.</summary>
    internal static int RestartImportAgeMs = 10_000;

    /// <summary>How long after the restarted device's start the look at its
    /// stack comes.</summary>
    internal const int RestartSettleMs = 500;

    // What this import's host has done, on the connection's reader thread:
    // it selected a configuration, and it read the configuration descriptor
    // with no selection since.
    private bool _hostSelected, _configurationRead;
    private long _importedAt;
    // When Windows last restarted the device, and whether a thread waits to
    // look at it.
    private long _restartedAt;
    private int _restartWatch;

    /// <summary>Called when a device was restarted with no selection of its
    /// configuration, in place of the look at its stack.
    /// usbip_server_check sets it. Null outside the probe.</summary>
    internal static Action<UsbipEmulatedDevice>? RestartedForProbe;

    private void NewImportHasNoRestart()
    {
        _hostSelected = _configurationRead = false;
        Volatile.Write(ref _importedAt, Stopwatch.GetTimestamp());
    }

    /// <summary>The filter said that the host selected the configuration,
    /// in this release's form (SET_CONFIGURATION) or an earlier one's.</summary>
    private void HostSelected()
    {
        _hostSelected = true;
        _configurationRead = false;
    }

    /// <summary>The host read the configuration descriptor. A read of its
    /// first nine bytes alone is a length query.</summary>
    private void HostReadConfiguration(ushort length)
    {
        if (length > 9) _configurationRead = true;
    }

    /// <summary>HidUsb starts the device. Windows selects the configuration
    /// between its descriptor and this, so with a filter on the device the
    /// selection has been here.</summary>
    private void HostStartsHid()
    {
        if (Audio == null || !_hostSelected || !_configurationRead) return;
        _configurationRead = false;
        if (RestartedForProbe is { } probe) { probe(this); return; }
        // A watch under way looks once this restart has settled.
        Volatile.Write(ref _restartedAt, Stopwatch.GetTimestamp());
        if (Interlocked.CompareExchange(ref _restartWatch, 1, 0) != 0) return;
        try
        {
            new Thread(() =>
            {
                long looked;
                do
                {
                    try { looked = BringFilterBack(); }
                    catch (Exception e)
                    {
                        looked = Volatile.Read(ref _restartedAt);
                        DeviceOrchestrator.LogDiag($"usbip {BusId}: the look at a restarted device failed: {e.GetType().Name}: {e.Message}");
                    }
                    Interlocked.Exchange(ref _restartWatch, 0);
                }
                while (Volatile.Read(ref _restartedAt) != looked && Interlocked.CompareExchange(ref _restartWatch, 1, 0) == 0);
            }) { IsBackground = true, Name = "HMUsbipRestart" }.Start();
        }
        catch (Exception e) when (e is OutOfMemoryException or ThreadStartException)
        {
            Volatile.Write(ref _restartWatch, 0);
        }
    }

    /// <summary>Look at the device once its last restart has settled, and
    /// plug it out and in again if the filter is missing. Returns the time of
    /// the restart it looked at.</summary>
    private long BringFilterBack()
    {
        long restarted;
        while (true)
        {
            restarted = Volatile.Read(ref _restartedAt);
            double wait = Math.Max(RestartSettleMs - Stopwatch.GetElapsedTime(restarted).TotalMilliseconds,
                                   RestartImportAgeMs - Stopwatch.GetElapsedTime(Volatile.Read(ref _importedAt)).TotalMilliseconds);
            if (wait <= 0 || Retired || IsDisposed) break;
            Thread.Sleep((int)Math.Clamp(Math.Ceiling(wait), 1, 250));
        }
        // A re-plug under way ends first, and the device it plugged in has
        // the filter.
        if (Descriptors.UsbInstanceId is not { } id || UsbipServer.Current is not { } server || !TakeReplugTurn()) return restarted;
        try
        {
            if (Retired || IsDisposed || !server.Serves(this)) return restarted;
            bool lost = UsbipDriverInstaller.FilterMissesDevice(id);
            DeviceOrchestrator.LogDiag($"usbip {BusId}: Windows restarted {id}, and its stack {(lost ? "lost the root hub's filter: plugged out and in again" : "is as it should be")}.");
            if (lost) UsbipBackend.PlugOutAndIn(server, this);
        }
        finally { EndReplugTurn(); }
        return restarted;
    }
}
