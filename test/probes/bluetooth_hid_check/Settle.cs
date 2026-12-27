// bluetooth_hid_check, the re-plug part. A device whose record holds another
// profile's xinputhid values refuses its start, is unplugged, has the values
// written or cleared while it is away, and is plugged in again, all on a
// thread of its own (UsbipEmulatedDevice.TransportReady). Each step is over
// in a millisecond or two, so a create's wait or a dispose falls on one by
// chance only. The checks here hold the re-plug at a step
// (UsbipBackend.DuringStampReplug) and let the create or the dispose come to
// it.
using System;
using System.Threading;

using HIDMaestro;
using HIDMaestro.Internal;
using HIDMaestro.Internal.Usbip;

internal static partial class Program
{
    /// <summary>One pad, after <see cref="One"/>, which leaves the pad's
    /// values on the record and its plain copy loaded.</summary>
    static void Settling(HMContext ctx, Pad pad)
    {
        Console.WriteLine($"\n--- {pad.Id}: the re-plug held at its steps ---");
        var profile = ctx.GetProfile(pad.Id)!;
        var plain = ctx.GetProfile($"bthid-plain-{pad.Id}");
        if (plain == null) { Check($"{pad.Id}: the plain copy is loaded", false); return; }
        DeviceIdentity? identity = null;
        int index = -1;
        using (var c = ctx.CreateController(profile, null, HMBackend.Usbip))
        {
            index = c.TransportIndex;
            identity = DeviceIdentity.Resolve(c.IdentityKey, index);
        }
        string usb = $@"USB\VID_045E&PID_{pad.Pid:X4}\{identity.SyntheticSerial}";
        HeldRefusal(ctx, pad, profile, plain, usb);
        TakenOffDuringReplug(ctx, pad, profile, plain, identity, index, usb);
        StepAndTeardown(pad, plain, identity, index);
    }

    /// <summary>A create's wait on the refused start, held until Windows
    /// shows the failure and 150 ms longer, so several looks of the wait
    /// fall on it: first the plain profile's wait (AwaitUsbipStart), then
    /// the pad's (AwaitUsbipBluetoothHidStart). At f31d52a8 the plain
    /// profile's wait took the refusal for a failed start and the create
    /// threw, whenever its look fell between the refusal and the
    /// unplug.</summary>
    static void HeldRefusal(HMContext ctx, Pad pad, HMProfile profile, HMProfile plain, string usb)
    {
        foreach (var (name, next) in new[] { ("the plain profile on the pad's record", plain), ("the pad on the plain profile's record", profile) })
        {
            int held = 0;
            uint code = 0;
            UsbipBackend.DuringStampReplug = (_, step) =>
            {
                if (step != "refused") return;
                Interlocked.Increment(ref held);
                WaitUntil(() => (code = DeviceOrchestrator.DevnodeStatus(usb).Problem) != 0, 3_000);
                Thread.Sleep(150);
            };
            string result;
            try
            {
                using var c = ctx.CreateController(next, null, HMBackend.Usbip);
                result = "created";
                UsbipBackend.DuringStampReplug = null;
                Tree(pad, usb, wantXinputhid: ReferenceEquals(next, profile), brief: true);
            }
            catch (Exception e) { result = $"{e.GetType().Name}: {e.Message}"; }
            finally { UsbipBackend.DuringStampReplug = null; }
            Check($"{pad.Id}: {name} is created, its refused start held while Windows shows it as failed",
                  result == "created" && held == 1 && code == 10, $"{result}; {held} refused start(s), problem code {code}");
        }
    }

    /// <summary>A device taken off while its re-plug stands before a step,
    /// then the next controller on the index. The re-plug goes on once that
    /// controller's device is registered and not yet plugged in, where the
    /// bus id and the record are that controller's. At f31d52a8 it went on
    /// to its end and plugged that device in ahead of the controller's own
    /// create, which then failed.</summary>
    static void TakenOffDuringReplug(HMContext ctx, Pad pad, HMProfile profile, HMProfile plain, DeviceIdentity identity, int index, string usb)
    {
        var server = UsbipServer.GetOrStart();
        string busId = UsbipEmulatedDevice.BusIdFor(index);
        int At() => VhciClient.FindLocation("127.0.0.1", server.Port, busId);
        foreach (var (step, before) in new[] { ("refused", "the unplug"), ("away", "the write of its values"), ("attach", "its plug-in") })
        {
            string tag = $"{pad.Id}: a device taken off as its re-plug stands before {before}";
            using var reached = new ManualResetEventSlim();
            using var go = new ManualResetEventSlim();
            UsbipEmulatedDevice? old = null;
            UsbipBackend.DuringStampReplug = (d, s) =>
            {
                if (s != step || Interlocked.CompareExchange(ref old, d, null) != null) return;
                reached.Set();
                go.Wait(30_000);
            };
            bool there = false, ended = false;
            int ahead = -1;
            string result = "";
            try
            {
                // The plain profile on the pad's record, which its device
                // refuses to start on. The pad's record is what the pad's
                // own create below, or the one before, left.
                try
                {
                    using var first = UsbipBackend.CreateDevice(plain.Inner, index, identity);
                    there = reached.Wait(15_000);
                }
                finally
                {
                    SharedMemoryIO.DestroyController(index);
                    RegistryLedger.Release(index);
                }
                UsbipBackend.BeforeAttach = _ =>
                {
                    go.Set();
                    ended = WaitUntil(() => old is { StampSettling: false }, 3_000);
                    ahead = At();
                };
                using var c = ctx.CreateController(profile, null, HMBackend.Usbip);
                result = "created";
                UsbipBackend.BeforeAttach = null;
                UsbipBackend.DuringStampReplug = null;
                Tree(pad, usb, wantXinputhid: true, brief: true);
            }
            catch (Exception e) { result = $"{e.GetType().Name}: {e.Message}"; }
            finally
            {
                go.Set();
                UsbipBackend.BeforeAttach = null;
                UsbipBackend.DuringStampReplug = null;
            }
            Check($"{tag}: the re-plug ends there", there && ended, there ? (ended ? "" : "it went on") : "no re-plug came to that step");
            Check($"{tag}: the next controller's device is not plugged in by it", ahead == 0, $"port {ahead}");
            Check($"{tag}: the next controller is created", result == "created", result);
            Check($"{tag}: nothing is plugged in at the location once that one is disposed", WaitUntil(() => At() == 0, 5_000), $"port {At()}");
        }
    }

    /// <summary>The teardown's half: it waits for the step that runs and
    /// starts no other. The device is never plugged in.</summary>
    static void StepAndTeardown(Pad pad, HMProfile plain, DeviceIdentity identity, int index)
    {
        try
        {
            using var device = new UsbipEmulatedDevice(plain.Inner, index, identity);
            using var inside = new ManualResetEventSlim();
            bool ended = false, ran = false;
            var step = new Thread(() => device.UnlessRetired(() => { inside.Set(); Thread.Sleep(300); Volatile.Write(ref ended, true); })) { IsBackground = true };
            step.Start();
            bool started = inside.Wait(10_000);
            device.Retire();
            Check($"{pad.Id}: a teardown returns once the step that runs has ended", started && Volatile.Read(ref ended));
            Check($"{pad.Id}: and no step starts after it", !device.UnlessRetired(() => ran = true) && !ran && device.Retired);
            step.Join(5_000);
        }
        finally { SharedMemoryIO.DestroyController(index); }
    }
}
