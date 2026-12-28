// The attaches of a re-plug that end before the device is back: behind the
// request of another program, beside a removal of every HIDMaestro device, and
// after tries the host controller refused. A read of an empty pipe stands for
// a request that waits in the host controller's queue. "plugout" runs these
// after the plug-in checks.

using System;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.IO.Pipes;
using System.Linq;
using System.Net;
using System.Threading;

using HIDMaestro;
using HIDMaestro.Internal;
using HIDMaestro.Internal.Usbip;

internal static partial class Program
{
    /// <summary>How long a check waits for what must come without help. Long
    /// for a slow PC, and shorter than the 45 s a dispose waits for a
    /// step.</summary>
    static readonly int Unaided = TimeoutScale.Apply(20_000);

    static void GiveUps(HMContext ctx, UsbipServer server)
    {
        Console.WriteLine("\n-- Attaches that are given up --");
        var profile = ctx.GetProfile("dualsense-composite")!.Inner;
        UsbipEmulatedDevice Made(int index)
        {
            var made = new UsbipEmulatedDevice(profile, index);
            server.Register(made);
            return made;
        }
        var device = Made(Index + 22);
        UsbipEmulatedDevice? other = null;
        var host = new LoopbackController();
        var log = new ConcurrentQueue<string>();
        var tap = DeviceOrchestrator.DiagTap;
        int wait = UsbipBackend.PlugInWaitMs, retry = UsbipBackend.PlugInRetryMs;
        bool Logged(string text) => log.Any(l => l.Contains(text));
        bool Served() => server.Serves(device);
        // The server has the device before the attach returns.
        bool Up() => host.Port != 0 && Served();
        // A request that waits behind another program's, until Unqueue lets
        // it through.
        AnonymousPipeServerStream? queue = null;
        AnonymousPipeClientStream? ahead = null;
        using var waits = new ManualResetEventSlim();
        void Queue()
        {
            waits.Reset();
            queue = new AnonymousPipeServerStream(PipeDirection.In);
            ahead = new AnonymousPipeClientStream(PipeDirection.Out, queue.ClientSafePipeHandle);
            var pipe = queue.SafePipeHandle;
            host.Before = () => { waits.Set(); return ReadFile(pipe.DangerousGetHandle(), new byte[1], 1, out _, IntPtr.Zero); };
        }
        void Unqueue()
        {
            host.Before = null;
            ahead?.WriteByte(0);
            ahead?.Flush();
        }
        void PlugIn()
        {
            host.Before = null;
            if (Served()) return;
            WaitFree(device, Hang);
            device.SetVhciPortIfAttached(VhciClient.Attach("127.0.0.1", server.Port, device.BusId));
        }
        const string NoNode = @"USB\VID_0000&PID_0000\HIDMAESTRO-CHECK";
        try
        {
            DeviceOrchestrator.DiagTap = line => { if (line.Contains($"usbip {device.BusId}:")) log.Enqueue(line); };

            // The wait for the imports of a server that is gone begins, and
            // the controller is taken off during it. No server exports this
            // bus id.
            int gone = Enumerable.Range(UsbipServer.SecondBasePort, UsbipServer.PortRange).First(p => p != server.Port && !new UsbipBackend.SweepView().IsListening(p));
            bool looked = false;
            VhciClient.TcpTableForProbe = () => new();
            VhciClient.ImportsForProbe = () => { looked = true; return new() { (1, "1-1", gone.ToString(), "127.0.0.1") }; };
            Exception? ended = null;
            try { VhciClient.Attach("127.0.0.1", server.Port, "9-9", giveUp: () => looked); }
            catch (Exception e) { ended = e; }
            VhciClient.TcpTableForProbe = null;
            VhciClient.ImportsForProbe = null;
            Check("an attach given up while it waits for a gone server's import sends no request", looked && ended is OperationCanceledException, $"{ended?.GetType().Name}: {ended?.Message}");

            VhciClient.HostControllerForProbe = host.StandIn;
            UsbipBackend.PlugInWaitMs = 100;
            UsbipBackend.PlugInRetryMs = 100;

            // The host controller refuses the device after the server has
            // answered its import, as it does with no port free. Each such
            // import ends like one that drops.
            PlugIn();
            host.RefusesAnswered = true;
            UsbipBackend.PlugOutAndIn(server, device);
            bool tried = WaitUntil(() => host.Answered > UsbipServer.PlugInsAMinute + 2, Hang);
            host.RefusesAnswered = false;
            bool back = WaitUntil(() => Up() && Logged("plugged in again on port"), Hang);
            int at = host.Attaches;
            host.Take();
            bool again = WaitUntil(() => host.Attaches > at && Up(), Unaided);
            Check("a device that came back after refused tries comes back from its next drop too", tried && back && again, $"{host.Answered} refused tries, {host.Attaches - at} attach(es) after the drop");
            // The limit stands for imports that do attach and then drop.
            log.Clear();
            for (int drops = 1; drops <= UsbipServer.PlugInsAMinute; drops++)
            {
                if (!WaitUntil(() => host.Attaches >= at + drops && Up(), Unaided)) break;
                host.Take();
            }
            Check("and one that keeps dropping stays off after five times", WaitUntil(() => Logged("is not plugged in again from here"), Hang) && host.Attaches - at == UsbipServer.PlugInsAMinute, $"{host.Attaches - at} attaches after the drops");

            // Another program's removal begins while the attach waits.
            PlugIn();
            log.Clear();
            Queue();
            UsbipBackend.PlugOutAndIn(server, device);
            bool waited = waits.Wait(Hang), left;
            using (Theirs())
            {
                left = WaitUntil(() => Logged("a program takes every HIDMaestro device off"), Unaided);
                Unqueue();
                WaitUntil(() => Logged("lugged in again"), Hang);
            }
            Check("a removal of every device ends an attach that waits behind another program's", waited && left && !Served(), left ? "" : "it went on waiting");

            // It begins while the host controller serves the attach.
            PlugIn();
            log.Clear();
            EventWaitHandle? theirs = null;
            at = host.Attaches;
            host.Before = () => { theirs ??= Theirs(); return true; };
            UsbipBackend.PlugOutAndIn(server, device);
            WaitUntil(() => Logged("lugged in again"), Hang);
            Check("a device that such a removal comes too late for is plugged out again", host.Attaches == at + 1 && host.Port == 0 && WaitFree(device, Hang), $"{host.Attaches - at} attach(es), {(host.Port == 0 ? "none" : "the device")} plugged in after it");
            theirs?.Dispose();

            // The re-plugs that write something while the device is away.
            PlugIn();
            using (Theirs())
            {
                bool? stamped = UsbipBackend.ReplugForStamp(device, NoNode, xinputhid: false);
                Check("a re-plug for xinputhid's values leaves the device off during such a removal", stamped == null && host.Port == 0, $"{(stamped == null ? "given up" : "plugged in again")}");
            }
            PlugIn();
            var handle = new UsbipBackendHandle(server, device);
            using (Theirs())
            {
                ended = null;
                bool undone = false;
                try { handle.Replug(NoNode, 1000, undo: () => undone = true); }
                catch (Exception e) { ended = e; }
                Check("and so does one for a WinUSB binding, which says so", ended is InvalidOperationException and not ObjectDisposedException && undone && host.Port == 0 && ended.Message.Contains("stays off"), ended?.Message ?? "plugged in again");
            }

            // A dispose while the attach waits.
            PlugIn();
            log.Clear();
            Queue();
            UsbipBackend.PlugOutAndIn(server, device);
            waited = waits.Wait(Hang);
            var takesOff = new Thread(device.Retire);
            takesOff.Start();
            bool returned = takesOff.Join(Unaided);
            Unqueue();
            takesOff.Join(Hang);
            Check("a dispose does not wait for the attach of another program", waited && returned && !Served(), returned ? "" : "it waited until the other attach was done");
            host.Take();

            // The program's exit, with a step of each device under way that
            // ends once the other one is told.
            server.Unregister(device);
            WaitFree(device, Hang);
            device.Dispose();
            SharedMemoryIO.DestroyController(Index + 22);
            device = Made(Index + 22);
            other = Made(Index + 23);
            using var inside = new CountdownEvent(2);
            int told = 0;
            Thread Step(UsbipEmulatedDevice one, UsbipEmulatedDevice another)
            {
                var t = new Thread(() => one.UnlessRetired(() =>
                {
                    inside.Signal();
                    if (WaitUntil(() => another.Retired, Unaided)) Interlocked.Increment(ref told);
                }));
                t.Start();
                return t;
            }
            Thread first = Step(device, other), second = Step(other, device);
            inside.Wait(Hang);
            UsbipBackend.DetachOwn();
            first.Join();
            second.Join();
            Check("a program's exit tells every device before it waits for one", told == 2, $"{told} of 2 steps saw the other device told");
        }
        finally
        {
            Unqueue();
            VhciClient.HostControllerForProbe = null;
            VhciClient.TcpTableForProbe = null;
            VhciClient.ImportsForProbe = null;
            DeviceOrchestrator.DiagTap = tap;
            UsbipBackend.PlugInWaitMs = wait;
            UsbipBackend.PlugInRetryMs = retry;
            host.Take();
            foreach (var d in new[] { device, other })
            {
                if (d == null) continue;
                server.Unregister(d);
                d.Dispose();
            }
            SharedMemoryIO.DestroyController(Index + 22);
            SharedMemoryIO.DestroyController(Index + 23);
            queue?.Dispose();
            ahead?.Dispose();
        }
    }
}
