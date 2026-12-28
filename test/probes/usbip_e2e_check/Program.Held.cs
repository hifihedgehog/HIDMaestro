// The attach of another program that holds the host controller, and what a
// device's own attach does behind it. The offline half is usbip_server_check's
// Program.GiveUp.cs. --plugout runs these last.

using System;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Threading;

using HIDMaestro;
using HIDMaestro.Internal;
using HIDMaestro.Internal.Usbip;

internal static partial class Program
{
    /// <summary>An attach whose server takes the connection and never
    /// answers. It goes to the host controller without HIDMaestro's gate, as
    /// usbip-win2's own command sends one.</summary>
    sealed class HeldAttach : IDisposable
    {
        private const BindingFlags Static = BindingFlags.NonPublic | BindingFlags.Static;
        private readonly TcpListener _server = new(IPAddress.Loopback, 0);
        private readonly Thread _asks;
        private readonly Socket _taken;
        private volatile bool _ended;

        public HeldAttach()
        {
            _server.Start();
            int port = ((IPEndPoint)_server.LocalEndpoint).Port;
            _asks = new Thread(() =>
            {
                using var open = (IDisposable)typeof(VhciClient).GetMethod("OpenNew", Static)!.Invoke(null, null)!;
                var handle = (IntPtr)open.GetType().GetProperty("Handle")!.GetValue(open)!;
                typeof(VhciClient).GetMethod("TryPlugin", Static)!.Invoke(null, new object?[] { handle, VhciClient.Probe(handle, out _, out _), "127.0.0.1", port, "1-1", null });
                _ended = true;
            }) { IsBackground = true };
            _asks.Start();
            _taken = _server.AcceptSocket();
        }

        /// <summary>Whether the host controller still works on it.</summary>
        public bool Holds => !_ended;

        public void Dispose()
        {
            _taken.Dispose();
            _server.Stop();
            _asks.Join();
        }
    }

    static void HeldAttaches(HMContext ctx)
    {
        static bool Wait(Func<bool> done) { var w = Stopwatch.StartNew(); while (w.ElapsedMilliseconds < 30_000) { if (done()) return true; Thread.Sleep(5); } return done(); }
        const BindingFlags Own = BindingFlags.NonPublic | BindingFlags.Instance;
        var profile = ctx.GetProfile("dualsense-composite")!;
        string? ended = null;
        var tap = DeviceOrchestrator.DiagTap;
        EventWaitHandle? theirs = null;
        try
        {
            // The device drops, and its plug-in waits behind the other attach.
            var c = ctx.CreateController(profile, null, HMBackend.Usbip);
            var server = UsbipServer.Current!;
            var device = c.UsbipHandle!.Device;
            var step = typeof(UsbipEmulatedDevice).GetField("_plugGate", Own)!.GetValue(device)!;
            bool Attaches() { if (!Monitor.TryEnter(step)) return true; Monitor.Exit(step); return false; }
            void Drop(UsbipEmulatedDevice d) => ((UsbipServer.Connection)typeof(UsbipEmulatedDevice).GetField("_connection", Own)!.GetValue(d)!).Close();
            using (var other = new HeldAttach())
            {
                Drop(device);
                bool waits = Wait(() => !server.Serves(device) && Attaches());
                Thread.Sleep(500);
                waits &= Attaches();
                var disposes = new Thread(c.Dispose);
                var sw = Stopwatch.StartNew();
                disposes.Start();
                bool gaveUp = Wait(() => device.Retired && !Attaches());
                Check("a dispose ends the device's own attach behind another program's", waits && gaveUp && other.Holds, $"{sw.ElapsedMilliseconds} ms, the other attach {(other.Holds ? "goes on" : "is over")}");
                // The host controller takes the dropped import off in the
                // same queue, so it is still listed, and the dispose's
                // plug-out has its turn after the other attach.
                other.Dispose();
                Check("and is done once the other attach is over", disposes.Join(TimeoutScale.Apply(VhciClient.PlugoutWaitMs - 5_000)), $"{sw.ElapsedMilliseconds} ms");
            }
            Thread.Sleep(500);
            Check("and the canceled attach plugs nothing in once the other one is over", VhciClient.FindLocation("127.0.0.1", server.Port, device.BusId) == 0, $"ports {PortList()}");

            // The host controller serves the attach when another program
            // begins to take every device off: the server's reply comes after
            // two cancels.
            c = ctx.CreateController(profile, null, HMBackend.Usbip);
            device = c.UsbipHandle!.Device;
            DeviceOrchestrator.DiagTap = line => { if (line.Contains($"usbip {device.BusId}:") && line.Contains("lugged in again")) ended = line.Trim(); };
            UsbipServer.BeforeImportReply = _ =>
            {
                theirs ??= new(false, EventResetMode.ManualReset, AdminNamespace.Name(UsbipBackend.EvictionObject));
                Thread.Sleep(700);
            };
            int listed = 0;
            Drop(device);
            Wait(() => { listed = Math.Max(listed, VhciClient.FindLocation("127.0.0.1", server.Port, device.BusId)); return ended != null; });
            Check("a device plugged in too late for a removal of every device is plugged out again",
                  theirs != null && ended != null && !server.Serves(device) && VhciClient.FindLocation("127.0.0.1", server.Port, device.BusId) == 0,
                  $"{(listed > 0 ? $"it was on port {listed}" : "it was not seen on a port")}. {ended}");
            c.Dispose();
        }
        finally
        {
            UsbipServer.BeforeImportReply = null;
            DeviceOrchestrator.DiagTap = tap;
            theirs?.Dispose();
        }
    }
}
