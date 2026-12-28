using System;
using System.Threading;

namespace HIDMaestro.Internal;

/// <summary>WinUSB on a machine that refuses HIDMaestro's package (2.3.0).
///
/// <para>Windows on ARM64 installs no package signed
/// as HIDMaestro's driver is, the WinUSB binding's package among them. The
/// device itself can ask for WinUSB instead, as a device built for WinUSB
/// does: it serves the Microsoft OS 1.0 string, the extended compatible ID
/// <c>WINUSB</c> and the <c>DeviceInterfaceGUID</c> property, and Windows
/// binds its own winusb.inf by the compatible ID <c>USB\MS_COMP_WINUSB</c>
/// it builds from them, with no INF of HIDMaestro's (Microsoft Learn,
/// "WinUSB Device"). The Switch 2 Pro persona's vendor interface binds the
/// same way. The real adapter serves none of these, so on such a machine the
/// device differs from it from the bind on. Where the package
/// installs, the package path is taken, and nothing the device reports
/// changes.</para>
///
/// <para>Windows asks a device for the string once per VID, PID and
/// revision and keeps the answer under <c>usbflags</c>. The controller holds
/// that key's claim from its create (<see cref="RegistryLedger.ClaimUsbFlags"/>),
/// so the bind clears the key, which makes Windows ask again, and the claim
/// puts it back as it was when the last controller of the identity goes.
/// The device is then plugged in again: the hub reads its descriptors anew,
/// and a devnode with a driver from the first arrival is flagged to install
/// again by rank, which picks WinUSB by the new compatible ID. The ledger's
/// WinUSB entry of the devnode puts it back: once the device has left, its
/// restore flags the devnode on winusb.inf again, so the next arrival, which
/// serves no descriptors until its own bind, gets the driver Windows gives
/// the real adapter (<see cref="RestoreLocked"/>).</para></summary>
internal static partial class WinUsbBinding
{
    /// <summary>Set through reflection by a probe to take the Microsoft OS
    /// descriptor path on a machine that installs the package, so x64 can
    /// run the path a refusing machine takes. False outside the
    /// probe.</summary>
    internal static bool OsDescriptorsForProbe;

    /// <summary>True when the binding goes by the device's Microsoft OS
    /// descriptors: Windows here installs no package signed as HIDMaestro's
    /// driver is, and the driver store holds none of HIDMaestro's WinUSB
    /// packages from before (the condition under which
    /// <see cref="AddPackage"/> refuses).</summary>
    internal static bool BindsByOsDescriptors() =>
        OsDescriptorsForProbe || (DriverDeploy.SigningStopsDeploy() && OurPackages().Count == 0);

    /// <summary>The name, in <see cref="AdminNamespace"/>, of the machine-wide
    /// lock one bind by Microsoft OS descriptors holds from its first look at
    /// the devnode until WinUSB runs on it. Devices of one identity share a
    /// serial, and Windows gives the serial's instance ID to the one that
    /// arrives while no other of the identity is present and an ID by port
    /// to the rest. Two re-plugs that overlap can come back in the other
    /// order, each on the devnode the other flagged, and one device then
    /// returns to a devnode that keeps its old driver.</summary>
    internal const string OsBindMutexObject = "WinUsbOsBind";

    /// <summary>The bind on a machine that refuses the package, and the
    /// re-bind after a re-import. A device that asks for WinUSB goes on asking
    /// on every import, so Windows puts winusb.inf on the devnode it comes
    /// back on, and the re-bind moves the ledger's hold there
    /// (<see cref="HoldOn"/>). It re-plugs the device only when that devnode
    /// runs another driver, as a first bind does, one program's at a time
    /// (<see cref="OsBindMutexObject"/>).</summary>
    private static HMWinUsbBinding BindByOsDescriptors(HMController controller, Usbip.UsbipBackendHandle handle, Keeper keeper, bool rebind)
    {
        int waitMs = TimeoutScale.Apply(10_000);
        if (handle.Device.Descriptors.ServesWinUsb)
        {
            string instanceId = DevnodeNow(handle, waitMs, keeper, "did not appear within 10 s");
            HoldOn(controller, keeper, instanceId, rebind);
            WaitInstalled(instanceId, waitMs, keeper);
            if (IsLibusbService(DriverOf(instanceId, phantom: false).Service)) return HMWinUsbBinding.AlreadyBound;
        }
        using var bind = AcquireUnlessStopped(OsBindMutexObject, 120_000, keeper,
            "Another program's WinUSB bind held HIDMaestro's machine-wide bind lock for two minutes.");
        try { return BindByOsDescriptorsLocked(controller, handle, keeper, rebind); }
        finally { bind.ReleaseMutex(); }
    }

    /// <summary>The devnode of the device's import, named in the owner record
    /// once found.</summary>
    private static string DevnodeNow(Usbip.UsbipBackendHandle handle, int waitMs, Keeper keeper, string otherwise)
    {
        var d = handle.Device.Descriptors;
        string instanceId = WaitForDevnode(handle, d.VendorId, d.ProductId, waitMs, keeper)
            ?? throw new InvalidOperationException($"The device at 127.0.0.1:{handle.ServerPort} bus id {handle.Device.BusId} {otherwise}.");
        handle.ResolveRecord(instanceId);
        return instanceId;
    }

    /// <summary>Hold the devnode the device is on in the ledger, and let go of
    /// the one it was on before, which is put back once nothing holds it. A
    /// devnode Windows has put winusb.inf on by then, or no driver yet, is
    /// recorded with the driver the device had before it asked for WinUSB
    /// (<see cref="Keeper.Before"/>): the devnode took winusb.inf for the
    /// descriptors, and the next device there may serve none.</summary>
    private static void HoldOn(HMController controller, Keeper keeper, string instanceId, bool rebind)
    {
        bool Held() => string.Equals(keeper.InstanceId, instanceId, StringComparison.OrdinalIgnoreCase);
        lock (keeper.Gate) if (Held()) return;
        string? left;
        // Under the devnode lock, which every claim and restore takes.
        using (var devnodes = AcquireUnlessStopped(DevnodeMutexObject, 120_000, keeper,
                   "Another program held HIDMaestro's machine-wide WinUSB lock for two minutes."))
        {
            try
            {
                lock (keeper.Gate)
                {
                    ThrowIfStopped(keeper);
                    if (rebind && keeper.Phase != BindPhase.Kept)
                        throw new OperationCanceledException("The program's BindWinUsb call is running again or threw.");
                    if (Held()) return;
                    var (service, inf) = DriverOf(instanceId, phantom: false);
                    if (string.IsNullOrEmpty(inf) || string.Equals(System.IO.Path.GetFileName(inf), "winusb.inf", StringComparison.OrdinalIgnoreCase))
                        (service, inf) = keeper.Before;
                    RegistryLedger.ClaimWinUsb(instanceId, service, inf, controller.Index, ClaimTimeoutMs);
                    left = keeper.InstanceId;
                    keeper.InstanceId = instanceId;
                }
            }
            finally { devnodes.ReleaseMutex(); }
        }
        if (left != null) RegistryLedger.ReleaseWinUsb(left, controller.Index);
    }

    /// <summary>How often one bind plugs the device out and in. The first
    /// makes Windows read the descriptors. Another follows when the devnode
    /// the device came back on runs another driver, as when an adapter that
    /// serves none arrived meanwhile and its answer is the one under
    /// <c>usbflags</c>.</summary>
    private const int OsBindReplugs = 3;

    /// <summary>The bind on a machine that refuses the package. The devnode
    /// the device is on now is recorded in the ledger with its driver, as a
    /// package bind records it. Then the device serves the descriptors, the
    /// identity's usbflags key is cleared under the controller's claim, the
    /// devnode is flagged to install again once it has left, and the device
    /// is plugged in again. Bound once the devnode it comes back on runs
    /// WinUSB and is started.</summary>
    private static HMWinUsbBinding BindByOsDescriptorsLocked(HMController controller, Usbip.UsbipBackendHandle handle, Keeper keeper, bool rebind)
    {
        var d = handle.Device.Descriptors;
        var package = PackageFor(controller.Profile.Inner, d, controller.Backend)
            ?? throw new InvalidOperationException(
                $"Profile '{controller.Profile.Id}' declares no usbConfiguration.winUsb, so its device takes no WinUSB binding.");
        int waitMs = TimeoutScale.Apply(10_000);
        string instanceId = DevnodeNow(handle, waitMs, keeper, "did not appear within 10 s");
        WaitInstalled(instanceId, waitMs, keeper);
        var (service, inf) = DriverOf(instanceId, phantom: false);
        bool asked = d.ServesWinUsb;
        if (IsLibusbService(service))
        {
            if (asked) HoldOn(controller, keeper, instanceId, rebind);
            return HMWinUsbBinding.AlreadyBound;
        }
        if (!asked)
        {
            if (!IsInboxOrNone(inf)) return HMWinUsbBinding.OtherDriver;
            lock (keeper.Gate) keeper.Before = (service, inf);
        }
        // The devnode and the driver it has go into the ledger before
        // anything changes, as the package path records them.
        HoldOn(controller, keeper, instanceId, rebind);
        if (!asked) d.ServeWinUsb(package.InterfaceGuid);
        ThrowIfStopped(keeper);

        // While the device is unplugged: the identity's usbflags key is
        // cleared, so no device of the same identity that arrives while this
        // one is still plugged in can leave its answer there first, and the
        // devnode is flagged, since Windows installs a returning devnode again
        // only when asked to, so the arrival installs by rank. A re-plug of a
        // first bind that fails puts the device back as it was.
        // The device can come back on another devnode of its identity: one
        // that arrives while a device of the same serial is present gets an
        // ID by port (OsBindMutexObject), and another program's adapter that
        // arrives while this device is plugged out gets the serial's. A
        // devnode another device has taken stays as that device has it.
        for (int replug = 1; ; replug++)
        {
            string away = instanceId;
            keeper.Replugs = true;
            try
            {
                handle.Replug(away, waitMs, taken =>
                {
                    StepForProbe?.Invoke("unplugged");
                    if (!RegistryLedger.ClearHeldUsbFlags(d.VendorId, d.ProductId, d.BcdDevice, controller.Index))
                        throw new InvalidOperationException(
                            $"The usbflags key {RegistryLedger.UsbFlagsName(d.VendorId, d.ProductId, d.BcdDevice)} is not this controller's to change: " +
                            "its claim, taken at the create, is not in the registry ledger.");
                    StepForProbe?.Invoke("usbflags cleared");
                    var until = Environment.TickCount64 + waitMs;
                    while (!taken && !HasLeft(away) && Environment.TickCount64 < until)
                    {
                        Thread.Sleep(20);
                        taken = Usbip.UsbRecords.Present(away);
                    }
                    if (taken || !FlagForNextArrival(away))
                        DeviceOrchestrator.LogDiag($"    winusb: {away} was not flagged before its re-plug{(taken ? ", another device is on it" : "")}");
                }, undo: asked ? null : () =>
                {
                    d.StopServingWinUsb();
                    using var devnodes = AcquireDevnodeLock();
                    try { RegistryLedger.UnclaimWinUsb(away, controller.Index, ClaimTimeoutMs); }
                    finally { devnodes.ReleaseMutex(); }
                    lock (keeper.Gate) if (string.Equals(keeper.InstanceId, away, StringComparison.OrdinalIgnoreCase)) keeper.InstanceId = null;
                });
            }
            finally { keeper.Replugs = false; }
            instanceId = DevnodeNow(handle, waitMs, keeper, "did not come back within 10 s of its re-plug");
            DeviceOrchestrator.LogDiag($"    winusb: re-plug {replug} of {away} came back on {instanceId}");
            HoldOn(controller, keeper, instanceId, rebind);
            WaitInstalled(instanceId, waitMs, keeper);
            if (replug == OsBindReplugs || IsLibusbService(DriverOf(instanceId, phantom: false).Service)) break;
        }

        var started = Environment.TickCount64 + waitMs;
        while (Environment.TickCount64 < started)
        {
            ThrowIfStopped(keeper);
            var (s, _) = DriverOf(instanceId, phantom: false);
            // A devnode Zadig put on libusbK or libusb0 keeps it.
            if (IsLibusbService(s) && IsStarted(instanceId))
                return string.Equals(s, "WINUSB", StringComparison.OrdinalIgnoreCase) ? HMWinUsbBinding.Bound : HMWinUsbBinding.AlreadyBound;
            Thread.Sleep(20);
        }
        var (last, lastInf) = DriverOf(instanceId, phantom: false);
        throw new InvalidOperationException(
            $"WinUSB did not start on {instanceId} within 10 s of its re-plug with Microsoft OS descriptors: it runs {last ?? "no driver"} ({lastInf ?? "no INF"}).");
    }
}
