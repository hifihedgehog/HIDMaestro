// The plug-in after an import ended: after a plug-out of HIDMaestro's, after
// a dropped connection, and beside a removal by another program. The probe
// plays the host controller over loopback, so no driver takes part.
// "plugout" runs these after the end of an import.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;

using HIDMaestro;
using HIDMaestro.Internal;
using HIDMaestro.Internal.Usbip;

internal static partial class Program
{
    /// <summary>The host controller's side of HIDMaestro's requests: an
    /// attach imports the device over loopback, a detach closes that
    /// connection, and the import is listed in between.</summary>
    sealed class LoopbackController
    {
        private readonly object _lock = new();
        private Socket? _import;
        private int _port;
        private int _attaches;

        public VhciClient.StandIn StandIn => new(Attach, (_, _) => Take(), (_, _) => Port);

        /// <summary>How many attaches were asked for, the refused ones
        /// included.</summary>
        public int Attaches => Volatile.Read(ref _attaches);
        public volatile string? AttachThread;
        public volatile bool Refuses;
        /// <summary>Refuses the device once the server has answered its
        /// import.</summary>
        public volatile bool RefusesAnswered;
        /// <summary>How many it refused that way.</summary>
        public int Answered => Volatile.Read(ref _answered);
        private int _answered;
        /// <summary>Runs in an attach before it connects. False is a request
        /// that was canceled.</summary>
        public volatile Func<bool>? Before;
        /// <summary>The port the device is on, or 0.</summary>
        public int Port { get { lock (_lock) return _import != null ? _port : 0; } }
        public Socket Import { get { lock (_lock) return _import!; } }

        private int Attach(int port, string busid)
        {
            Interlocked.Increment(ref _attaches);
            AttachThread = Thread.CurrentThread.Name;
            if (Refuses) throw new InvalidOperationException("The attach gate is held.");
            if (Before is { } before && !before()) return 0;
            var s = Connect(port);
            SendImport(s, busid);
            var reply = ReadOrNull(s, 8, Hang);
            if (reply == null || reply[7] != 0)
            {
                s.Dispose();
                throw new Win32Exception(170, "The server refused the import.");
            }
            ReadOrNull(s, UsbipProtocol.UsbipUsbDeviceSize, Hang);
            if (RefusesAnswered)
            {
                s.Dispose();
                Interlocked.Increment(ref _answered);
                throw new Win32Exception(170, "The host controller has no port free.");
            }
            lock (_lock)
            {
                _import = s;
                return ++_port;
            }
        }

        /// <summary>End the import: a detach, or a connection that drops with
        /// nobody in HIDMaestro asking.</summary>
        public int Take()
        {
            lock (_lock)
            {
                if (_import == null) return 0;
                _import.Dispose();
                _import = null;
                return 1;
            }
        }
    }

    /// <summary>The event of a removal by another program.</summary>
    static EventWaitHandle Theirs() => new(false, EventResetMode.ManualReset, AdminNamespace.Name(UsbipBackend.EvictionObject));

    static void Replugs(HMContext ctx, UsbipServer server)
    {
        Console.WriteLine("\n-- The plug-in after an import ended --");
        var device = new UsbipEmulatedDevice(ctx.GetProfile("dualsense-composite")!.Inner, Index + 21);
        server.Register(device);
        var host = new LoopbackController();
        var log = new ConcurrentQueue<string>();
        var tap = DeviceOrchestrator.DiagTap;
        int wait = UsbipBackend.PlugInWaitMs, retry = UsbipBackend.PlugInRetryMs;
        bool Logged(string text) => log.Any(l => l.Contains(text));
        bool Served() => server.Serves(device);
        void PlugIn() { if (!Served()) device.SetVhciPortIfAttached(VhciClient.Attach("127.0.0.1", server.Port, device.BusId)); }
        try
        {
            DeviceOrchestrator.DiagTap = line => { if (line.Contains($"usbip {device.BusId}:")) log.Enqueue(line); };
            VhciClient.HostControllerForProbe = host.StandIn;

            // The connection of the import that was plugged out writes the
            // port's record before it lets the device go.
            PlugIn();
            device.VhciPortChanged = port => { if (port == 0) Thread.Sleep(200); };
            UsbipBackend.PlugOutAndIn(server, device);
            Check("a device plugged out and in comes back though its old connection takes 200 ms to end",
                  WaitUntil(() => host.Attaches == 2 && Served(), Hang), $"{host.Attaches - 1} plug-in(s) after the plug-out");
            Check("a thread of its own plugs it in", host.AttachThread == "HMUsbipPlugIn", host.AttachThread ?? "a thread with no name");
            device.VhciPortChanged = null;
            // Each part below goes on by itself, whatever the one before it
            // left.
            PlugIn();

            // A request the reader has not come to is still on its way.
            var connection = typeof(UsbipEmulatedDevice).GetField("_connection", Private)!.GetValue(device)!;
            var sending = typeof(UsbipServer.Connection).GetField("_sendLock", Private)!.GetValue(connection)!;
            var s = host.Import;
            s.Send(SubmitHeader(1, 0, true, 18, GetDeviceDescriptor));
            bool answered = ReadOrNull(s, UsbipProtocol.HeaderSize + 18, Hang) != null;
            long took = 0;
            lock (sending)
            {
                s.Send(SubmitHeader(2, 0, true, 18, GetDeviceDescriptor));
                Thread.Sleep(50);
                s.Send(SubmitHeader(3, 4, true, 64));
                Thread.Sleep(50);
                var asks = new Thread(() => { var sw = Stopwatch.StartNew(); server.QuietForPlugout(device); took = sw.ElapsedMilliseconds; });
                asks.Start();
                asks.Join();
            }
            Check("a request that waits unread keeps a plug-out waiting, to its bound", answered && took >= UsbipServer.QuietBudgetMs - 5, $"{took} ms");
            ReadOrNull(s, UsbipProtocol.HeaderSize + 18, Hang);

            // A program that asks for a report again and again goes on being
            // answered, and leaves gaps.
            using (var stop = new CancellationTokenSource())
            {
                var asks = new Thread(() =>
                {
                    try
                    {
                        for (uint seq = 10; !stop.IsCancellationRequested; seq++)
                        {
                            s.Send(SubmitHeader(seq, 0, true, 18, GetDeviceDescriptor));
                            if (ReadOrNull(s, UsbipProtocol.HeaderSize + 18, Hang) == null) return;
                            Thread.Sleep(20);
                        }
                    }
                    catch (SocketException) { }
                    catch (ObjectDisposedException) { }
                }) { IsBackground = true };
                asks.Start();
                var times = new List<long>();
                for (int i = 0; i < 21; i++)
                {
                    var sw = Stopwatch.StartNew();
                    server.QuietForPlugout(device);
                    times.Add(sw.ElapsedMilliseconds);
                }
                stop.Cancel();
                asks.Join();
                times.Sort();
                Check("a device that is asked for reports all the time is quiet before the bound", times[10] < UsbipServer.QuietBudgetMs, $"median {times[10]} ms, longest {times[^1]} ms of 21");
            }
            host.Take();
            Check("it stays off after a plug-out alone", WaitFree(device, Hang) && !Served());

            // Attaches that fail for longer than the first tries last.
            UsbipBackend.PlugInWaitMs = 100;
            UsbipBackend.PlugInRetryMs = 100;
            PlugIn();
            log.Clear();
            host.Refuses = true;
            int at = host.Attaches;
            UsbipBackend.PlugOutAndIn(server, device);
            bool goesOn = WaitUntil(() => host.Attaches - at >= 32, Hang);
            Check("a plug-in that fails is tried again and again", goesOn, $"{host.Attaches - at} tries, the first ones over after 200 ms");
            Check("and its log grows with the logarithm of the tries", log.Count is > 0 and <= 7, $"{log.Count} lines after {host.Attaches - at} tries");
            host.Refuses = false;
            Check("the device is back once an attach works", WaitUntil(Served, Hang) && WaitUntil(() => Logged("plugged in again on port"), Hang));
            PlugIn();

            // One re-plug at a time.
            device.TakeReplugTurn();
            at = host.Attaches;
            host.Take();
            Thread.Sleep(400);
            bool waited = host.Attaches == at;
            device.EndReplugTurn();
            Check("a dropped device is not plugged in while a re-plug of it is under way", waited, $"{host.Attaches - at} attach(es) meanwhile");
            Check("and is once that has ended", WaitUntil(Served, Hang));
            PlugIn();

            // Another program takes every HIDMaestro device off. Its event is
            // gone before the connection here has let the device go.
            using (var ends = new ManualResetEventSlim())
            using (var letGo = new ManualResetEventSlim())
            {
                device.VhciPortChanged = port => { if (port == 0) { ends.Set(); letGo.Wait(Hang); } };
                at = host.Attaches;
                using (Theirs())
                {
                    host.Take();
                    ends.Wait(Hang);
                }
                letGo.Set();
                bool told = WaitUntil(() => Logged("it stays off"), Hang);
                Thread.Sleep(200);
                Check("a device another program took off with all others stays off", told && host.Attaches == at && !Served(), $"{host.Attaches - at} attach(es)");
                device.VhciPortChanged = null;
            }

            // The removal begins while the tries go on.
            PlugIn();
            host.Refuses = true;
            at = host.Attaches;
            UsbipBackend.PlugOutAndIn(server, device);
            bool tried = WaitUntil(() => host.Attaches - at >= 3, Hang), ended;
            using (Theirs()) ended = WaitUntil(() => Logged("a program takes every HIDMaestro device off"), Hang);
            host.Refuses = false;
            at = host.Attaches;
            Thread.Sleep(400);
            Check("such a removal ends the tries", tried && ended && host.Attaches == at && !Served(), $"{host.Attaches - at} attach(es) after it");

            Evictions();

            // Taken off for good while the tries go on.
            PlugIn();
            host.Refuses = true;
            at = host.Attaches;
            log.Clear();
            UsbipBackend.PlugOutAndIn(server, device);
            tried = WaitUntil(() => host.Attaches - at >= 3, Hang);
            device.Retire();
            ended = WaitUntil(() => Logged("its controller is taken off"), Hang);
            at = host.Attaches;
            Thread.Sleep(400);
            Check("a controller's dispose ends them", tried && ended && host.Attaches == at, $"{host.Attaches - at} attach(es) after it");

            // Its attach waits for the machine-wide gate that another holds.
            VhciClient.HostControllerForProbe = null;
            using (var held = new ManualResetEventSlim())
            using (var release = new ManualResetEventSlim())
            {
                var holds = new Thread(() => { using (UsbipDriverInstaller.HoldHubRestartGate()) { held.Set(); release.Wait(Hang); } });
                holds.Start();
                held.Wait(Hang);
                Exception? gaveUp = null;
                // No server exports this bus id.
                try { VhciClient.Attach("127.0.0.1", server.Port, "9-9", giveUp: () => true); }
                catch (Exception e) { gaveUp = e; }
                release.Set();
                holds.Join();
                Check("an attach of a controller that is taken off gives up its wait for the gate", gaveUp is OperationCanceledException, gaveUp?.Message ?? "it was plugged in");
            }
        }
        finally
        {
            VhciClient.HostControllerForProbe = null;
            DeviceOrchestrator.DiagTap = tap;
            UsbipBackend.PlugInWaitMs = wait;
            UsbipBackend.PlugInRetryMs = retry;
            host.Take();
            server.Unregister(device);
            device.Dispose();
            SharedMemoryIO.DestroyController(Index + 21);
        }
        LiveServerNotListed();
        GiveUps(ctx, server);
    }

    /// <summary>The event of a removal by this process: other programs see
    /// it from the first hold to a second after the last plug-out of one of
    /// their devices, and this process does not go by it. The removal waits
    /// that second out, since the event goes when its process ends.</summary>
    static void Evictions()
    {
        static bool Exists()
        {
            if (!EventWaitHandle.TryOpenExisting(AdminNamespace.Name(UsbipBackend.EvictionObject), out var e)) return false;
            e.Dispose();
            return true;
        }
        bool before = Exists(), inside, nested, own;
        using (UsbipBackend.HoldEviction())
        {
            using (UsbipBackend.HoldEviction()) inside = Exists();
            nested = Exists();
            own = !UsbipBackend.Evicted();
        }
        Check("the event of a removal is there until its outermost hold ends", !before && inside && nested && !Exists());
        Check("and says nothing to the program that holds it", own);

        var hold = UsbipBackend.HoldEviction();
        var sw = Stopwatch.StartNew();
        typeof(UsbipBackend).GetField("s_othersPluggedOut", Private | System.Reflection.BindingFlags.Static)!.SetValue(null, Environment.TickCount64);
        // Seen gone, which is never sooner than it went.
        long gone = 0;
        var sees = new Thread(() => { while (Exists()) Thread.Sleep(1); gone = sw.ElapsedMilliseconds; });
        sees.Start();
        hold.Dispose();
        long took = sw.ElapsedMilliseconds;
        bool stands = Exists();
        sees.Join();
        // Two ticks of Windows' clock less, which the second is counted in.
        const int Second = UsbipBackend.EvictionStaysMs - 32;
        Check("after a plug-out of another program's device a removal ends a second later, and its event with it", took >= Second && gone >= Second && !stands,
              $"the removal took {took} ms more, and the event was gone after {gone} ms");
    }

    /// <summary>A live server that the TCP table leaves out.</summary>
    static void LiveServerNotListed()
    {
        TcpListener? live = null;
        int port = 0;
        for (int i = UsbipServer.PortRange - 1; i >= 0 && live == null; i--)
        {
            var l = new TcpListener(IPAddress.Loopback, port = UsbipServer.SecondBasePort + i);
            try { l.Start(); live = l; } catch (SocketException) { }
        }
        int looks = 0;
        try
        {
            VhciClient.TcpTableForProbe = () => new();
            VhciClient.ImportsForProbe = () => { looks++; return new() { (1, "1-1", port.ToString(), "127.0.0.1") }; };
            var clock = Stopwatch.StartNew();
            bool clear = VhciClient.WaitForDeadImports(UsbipServer.BasePort);
            Check("an attach does not wait for a live server that the TCP table leaves out", live != null && clear && looks == 1, $"{looks} look(s), {clock.Elapsed.TotalMilliseconds:F1} ms");
            live?.Stop();
            Check("and does for one that is gone", !VhciClient.WaitForDeadImports(UsbipServer.BasePort));
        }
        finally
        {
            live?.Stop();
            VhciClient.TcpTableForProbe = null;
            VhciClient.ImportsForProbe = null;
        }
    }
}
