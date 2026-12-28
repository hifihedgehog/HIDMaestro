// V. USB/IP re-attach attempts a killed program leaves behind. usbip-win2's
//    host controller starts them when an import's connection drops without
//    a plugout, keys them by host, port and bus id, and keeps them for about
//    two hours (persistent.cpp start_attach_attempts, vhci.cpp
//    init_constants). The probe counts them with STOP_ATTACH_ATTEMPTS,
//    whose reply carries the number it canceled, and a probe-made attempt
//    against a port outside the SDK's range is the positive control.
//      1. A program on this SDK is killed with a composite on transport
//         index 8 (bus id 1-9). A running program that had already swept
//         then creates its first composite and its server takes the same
//         port. The killed program's attempt is gone.
//      2. A program on this SDK is killed with composites on indices 0
//         and 8, and a v1.12.0 program takes its port with bus ids 1-1 and
//         1-10. Its connections are reset, and another program's sweep
//         cancels the killed program's attempt for 1-9 and leaves the
//         v1.12.0 program's re-attach of 1-1, a bus id the killed
//         program's record names too: both its composites come back.
//      3. That v1.12.0 program, with composites on slots 0 and 9, is
//         killed, and a program on this SDK takes its port. Its create
//         leaves no attempt on bus id 1-1. The attempt on 1-10, which no
//         record names, reaches the new server once and never again: the
//         probe listens on the port after that program and hears its own
//         attempt come back, and none for 1-10.
//      4. A running program's composite loses its connection: the probe
//         deletes the server end's TCP entry. Another program's composite
//         takes the vhci port it had, and the host controller's own attempt
//         imports the first one again on a new port. The first program's
//         record names the new port, and its dispose removes its own
//         composite and leaves the other program's.
//      5. A running program's composite, on bus id 1-1, loses its
//         connection: its record's vhci port goes to 0, and the program's
//         own sweep runs before the host controller's re-attach and the
//         composite comes back. It loses it again and the program disposes
//         it, and then again and the program exits without disposing it:
//         each time no attempt for it is left.
//         The programs of parts 4 and 5 leave a dropped composite to the
//         host controller's own attempt, as the SDK does after five
//         plug-ins of its own in a minute.
//         Parts 4 and 5 drop their composites seconds apart, so the 30 s
//         each waits for the host controller's re-attach runs once for
//         both, and they run inside part 3's listening window, whose 40 s
//         the probe otherwise spends waiting. Their servers bind ports after
//         the one part 3 listens on, and a sweep that asks that listener
//         what it exports gets no answer and leaves every attempt there. A
//         run that ends parts 2 and 3 before that window runs them after.
//      6. Another program's listener that never answers a device-list
//         request, answers it slowly, or claims more devices than a server
//         exports, holds a query no longer than its one-second deadline and
//         gets no list.
//         A program on this SDK is killed with composites on indices 10 to
//         13, and a listener that never answers takes its port. A sweep
//         asks that listener once, not once per composite, leaves the
//         attempts, and keeps the killed program's record, the one thing
//         naming them.
//         Once the listener is gone the next sweep cancels them and
//         removes the record.
//      7. Two programs each run a GameCube adapter. The first one's
//         controller is given the other's vhci port, the stale value a
//         drop that races the port tracker leaves, and binds WinUSB. The
//         binding lands on its own adapter, and the other's keeps its
//         driver.
//         Parts 6 and 7 run while part 2 waits for its re-attach.
//      8. The probe holds both port ranges, 18509 to 18524 and 28509 to
//         28524, so servers bind OS-assigned ports outside them. A program on this SDK keeps a composite
//         running there, and another is killed with one there. The
//         uninstall-grade cleanup cancels the killed program's attempt and
//         detaches the running program's composite, both named only by
//         their owner records.
//      9. A program exits without disposing its composite, 0 to 250 ms
//         after the composite's connection drops, while the SDK plugs it in
//         again. Nothing of the program is left. DroppedImport.cs has the
//         detail.
//    "--v-parts=<digits>" after the section letters runs only those parts.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.Win32;

internal static partial class Program
{
    const int UsbipBasePort = 18509;
    // The second range a server takes when the first is full (UsbipServer).
    const int UsbipSecondBasePort = 28509;

    static void SectionV()
    {
        var touched = new HashSet<(int Port, string BusId)>();
        try
        {
            if (!Vhci.Available()) { Check("V: the usbip-win2 host controller answers", false); return; }

            // Positive control: an attach that fails starts attempts
            // (vhci_ioctl.cpp complete), and the count reports them.
            const int controlPort = UsbipBasePort - 1;
            touched.Add((controlPort, "1-1"));
            bool attached = Vhci.Attach("127.0.0.1", controlPort, "1-1");
            int control = 0;
            WaitFor(() => (control += Math.Max(0, Vhci.Stop("127.0.0.1", controlPort, "1-1"))) > 0, 5000);
            Check("V: an attempt the probe starts is counted", !attached && control == 1, $"attach {attached}, counted {control}");

            if (VPart('1')) PartTimed("V1", () => { VTakenOverPort(touched); Clean(); });
            // Parts 6 and 7 run in part 2's wait for the re-attach, parts 4
            // and 5 in part 3's listening window, each after it when the
            // part ends before its wait.
            bool six = VPart('6'), seven = VPart('7'), quiet = six || seven, quietRan = false;
            bool drops = VPart('4') || VPart('5'), dropsRan = false;
            void Quiet()
            {
                quietRan = true;
                if (six) PartTimed("V6", () => VListenerThatHolds(touched));
                if (seven) PartTimed("V7", () => VBindByLocation(touched));
            }
            void Drops()
            {
                dropsRan = true;
                VDropsTogether(touched, VPart('4'), VPart('5'));
            }
            if (VPart('2') || VPart('3'))
                PartTimed("V2 and V3", () =>
                {
                    VLegacyTakesPort(touched, quiet ? Quiet : null, drops ? Drops : null);
                    Clean();
                });
            if (drops && !dropsRan) PartTimed("V4 and V5", () => { Drops(); Clean(); });
            if (quiet && !quietRan) { Quiet(); Clean(); }
            // V8 holds these ports with listeners that never answer, so no
            // earlier part's attempt may still be running when it starts.
            foreach (var (port, busId) in touched) Vhci.Stop("127.0.0.1", port, busId);
            if (VPart('8')) PartTimed("V8", () => { VOutsideRange(touched); Clean(); });
            if (VPart('9')) PartTimed("V9", () => { VExitAfterDrop(touched); Clean(); });
        }
        finally
        {
            foreach (var (port, busId) in touched) Vhci.Stop("127.0.0.1", port, busId);
        }
    }

    /// <summary>Run one part of a section and print its time.</summary>
    static void PartTimed(string part, Action body)
    {
        var sw = Stopwatch.StartNew();
        try { body(); }
        finally { Console.WriteLine($"    ({part}: {sw.Elapsed.TotalSeconds:F1} s)"); }
    }

    /// <summary>Whether "--v-parts=" names this part, or is absent.</summary>
    static bool VPart(char part)
    {
        string? arg = Environment.GetCommandLineArgs().FirstOrDefault(a => a.StartsWith("--v-parts=", StringComparison.Ordinal));
        return arg == null || arg.AsSpan("--v-parts=".Length).Contains(part);
    }

    // ── V1 ─────────────────────────────────────────────────────────────

    static void VTakenOverPort(HashSet<(int Port, string BusId)> touched)
    {
        using var b = PeerProcess.Start("V1-running");
        // The running program has swept and runs no USB/IP server yet. A
        // gamepad's create does both on UMDF2. Where the gamepad itself runs
        // on USB/IP it would start the server and take the port first, so
        // there the program sweeps without a create.
        if (s_machineBackend == "Usbip")
        {
            string sw = b.Send("sweep");
            if (!Ok(sw)) { Check("V1: the running program sweeps", false, sw); return; }
        }
        else
        {
            string pad = b.Send("create pad F1C0 -");
            if (!Ok(pad)) { Check("V1: the running program creates a gamepad", false, pad); return; }
        }

        int port;
        string busId;
        using (var a = PeerProcess.Start("V1-killed"))
        {
            string ca = a.Send("createat 8 composite -");
            if (!Ok(ca)) { Check("V1: the program to be killed creates a composite at index 8", false, ca); return; }
            busId = "1-" + (int.Parse(PeerProcess.Field(ca, "transport")!) + 1);
            port = RecordUsbipPort(a.Pid);
            touched.Add((port, busId));
            Check($"V1: its import {port}/{busId} is attached", Vhci.Imported().Any(r => r.Port == port && r.BusId == busId));
            a.Kill();
        }
        Check($"V1: the host controller drops {busId} once the program is killed",
              WaitFor(() => !Vhci.Imported().Any(r => r.Port == port && r.BusId == busId), 10_000));

        string cb = b.Send("create composite -");
        if (!Ok(cb)) { Check("V1: the running program creates its first composite", false, cb); return; }
        int bPort = RecordUsbipPort(b.Pid);
        touched.Add((bPort, "1-" + (int.Parse(PeerProcess.Field(cb, "transport")!) + 1)));
        // A server takes the lowest port of the range no live program holds,
        // so another program's server on a lower port leaves the killed
        // program's port the lowest free one all the same.
        Check($"V1: its server takes the killed program's port {port}", bPort == port, $"port {bPort}");
        int left = Vhci.Stop("127.0.0.1", port, busId);
        Check($"V1: no re-attach attempt for {busId} at {port} outlives the takeover", left == 0, $"{left} canceled by the probe");
    }

    // ── V2 and V3 ──────────────────────────────────────────────────────

    /// <summary>Parts 2 and 3. <paramref name="inWait"/> runs while part 2
    /// waits for the v1.12.0 program's re-attach, and
    /// <paramref name="inWindow"/> while the probe listens on the port in
    /// part 3.</summary>
    static void VLegacyTakesPort(HashSet<(int Port, string BusId)> touched, Action? inWait, Action? inWindow)
    {
        if (!File.Exists(Path.Combine(AppContext.BaseDirectory, "legacy", "v1.12.0", "CoexistPeer.exe")))
        {
            Check("V2: the v1.12.0 peer is built", false, "build CoexistCheck.csproj");
            return;
        }

        int port;
        string busId;
        using (var a = PeerProcess.Start("V2-killed"))
        {
            string c0 = a.Send("createat 0 composite -");
            string ca = a.Send("createat 8 composite -");
            if (!Ok(c0) || !Ok(ca)) { Check("V2: the program to be killed creates composites at indices 0 and 8", false, $"{c0} / {ca}"); return; }
            busId = "1-" + (int.Parse(PeerProcess.Field(ca, "transport")!) + 1);
            port = RecordUsbipPort(a.Pid);
            touched.Add((port, busId));
            a.Kill();
        }
        WaitFor(() => !Vhci.Imported().Any(r => r.Port == port), 10_000);

        Stopwatch dropped;
        using (var old = PeerProcess.Start("V2-v1.12.0", "v1.12.0"))
        {
            string c0 = old.Send("createat 0 composite -");
            string c9 = old.Send("createat 9 composite -");
            if (!Ok(c0) || !Ok(c9)) { Check("V2: the v1.12.0 program creates composites on slots 0 and 9", false, $"{c0} / {c9}"); return; }
            touched.Add((port, "1-1"));
            touched.Add((port, "1-10"));
            var mine = Vhci.Imported().Where(r => r.Port == port && (r.BusId == "1-1" || r.BusId == "1-10")).ToList();
            Check($"V2: the v1.12.0 program's server takes the killed program's port {port}", mine.Count == 2,
                  string.Join(", ", Vhci.Imported().Select(r => $"{r.Port}/{r.BusId}")));

            int reset = Tcp.ResetServerEnd(port, old.Pid);
            Check("V2: the probe resets the v1.12.0 program's connections", reset == 2, $"{reset} reset");
            WaitFor(() => !Vhci.Imported().Any(r => r.Port == port), 10_000);
            var resetAt = Stopwatch.StartNew();
            using (var sweeper = PeerProcess.Start("V2-sweeper"))
            {
                string s = sweeper.Send("sweep");
                Check("V2: another program sweeps", Ok(s), s);
            }
            int left = Vhci.Stop("127.0.0.1", port, busId);
            Check($"V2: the sweep cancels the killed program's attempt for {busId} at {port}", left == 0, $"{left} canceled by the probe");
            // Parts 6 and 7 meanwhile. Their servers bind ports after this
            // one, and their sweeps leave the attempts of a port whose
            // server exports their locations.
            inWait?.Invoke();
            // The host controller's attempts go out 30 s after the reset.
            Check("V2: and leaves the v1.12.0 program's re-attach: both its composites come back",
                  WaitFor(() => Vhci.Imported().Count(r => r.Port == port && (r.BusId == "1-1" || r.BusId == "1-10")) == 2,
                          (int)Math.Max(0, 45_000 - resetAt.ElapsedMilliseconds)),
                  string.Join(", ", Vhci.Imported().Select(r => $"{r.VhciPort}:{r.Port}/{r.BusId}")));

            old.Kill();
            dropped = Stopwatch.StartNew();
        }
        Check("V3: the host controller drops the v1.12.0 imports once the program is killed",
              WaitFor(() => !Vhci.Imported().Any(r => r.Port == port), 10_000));

        // Another program on this SDK that holds transport index 0 (its
        // claim pipe) keeps it from the new program, whose composite then
        // takes the lowest index free. The checks follow the bus id it got.
        bool zeroElsewhere = Native.ClaimExists("HIDMaestro.Index.0");
        using (var nu = PeerProcess.Start("V3-new"))
        {
            string cn = nu.Send("create composite -");
            if (!Ok(cn)) { Check("V3: a program on this SDK creates a composite", false, cn); return; }
            string nuBus = "1-" + (int.Parse(PeerProcess.Field(cn, "transport")!) + 1);
            int nuPort = RecordUsbipPort(nu.Pid);
            if (zeroElsewhere)
                Check($"V3: its server takes the v1.12.0 program's port {port}, its composite on the lowest bus id another program leaves free",
                      nuPort == port && nuBus != "1-1", $"{nuPort}/{nuBus}");
            else
                Check($"V3: its server takes the v1.12.0 program's port {port} and its composite bus id 1-1",
                      nuPort == port && nuBus == "1-1", $"{nuPort}/{nuBus}");
            int left1 = Vhci.Stop("127.0.0.1", port, "1-1");
            Check($"V3: no re-attach attempt for 1-1 at {port} outlives the create", left1 == 0, $"{left1} canceled by the probe");

            // The first attempt goes out 30 s after the drop
            // (persistent.cpp start_attach_attempts, DELAY), so by 38 s the
            // one for 1-10 has reached the new server and been answered.
            while (dropped.Elapsed < TimeSpan.FromSeconds(38)) Thread.Sleep(250);
            Check("V3: the new program's composite is still attached",
                  Vhci.Imported().Any(r => r.Port == port && r.BusId == nuBus));
        }

        // The answered attempt goes out again a first delay later, 30 s
        // (on_plugin_hardware, ReattachFirstDelay), at 60 s. The probe
        // listens on the port in its place and answers ST_NODEV. The
        // positive control is an attempt the probe starts there, whose
        // first try comes 30 s after it. Parts 4 and 5 run meanwhile, and
        // the window ends no sooner for them.
        var seen = new List<string>();
        using (var squat = new AttemptListener(port, seen, dropped))
        {
            touched.Add((port, "1-99"));
            Vhci.Attach("127.0.0.1", port, "1-99");
            inWindow?.Invoke();
            while (dropped.Elapsed < TimeSpan.FromSeconds(78)) Thread.Sleep(250);
        }
        // The probe's own attempt ends with its window. Left to run, it
        // comes back every 30 s, and when V8 holds this port with a
        // listener that never answers, the host controller waits on that
        // import and holds every attach behind it: measured on the Atom,
        // V8's peer waited 22 minutes and attached the moment the listener
        // closed.
        Vhci.Stop("127.0.0.1", port, "1-99");
        List<string> heard;
        lock (seen) heard = seen.ToList();
        Check("V3: the probe's own attempt reaches the probe's listener again", heard.Count(b => b == "1-99") >= 2,
              string.Join(", ", heard));
        Check("V3: the attempt for 1-10, which no record names, never comes back after it reached the new server",
              !heard.Contains("1-10"), string.Join(", ", heard));
        int left10 = Vhci.Stop("127.0.0.1", port, "1-10");
        Check("V3: and the host controller holds no attempt for 1-10", left10 == 0, $"{left10} canceled by the probe");
    }

    /// <summary>A USB/IP server that exports nothing: it answers every
    /// import with ST_NODEV and notes the bus id asked for.</summary>
    sealed class AttemptListener : IDisposable
    {
        readonly System.Net.Sockets.TcpListener _listener;
        readonly Thread _thread;
        readonly List<string> _seen;
        readonly Stopwatch _clock;
        volatile bool _stop;

        public AttemptListener(int port, List<string> seen, Stopwatch clock)
        {
            _seen = seen;
            _clock = clock;
            _listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, port);
            _listener.Start();
            _thread = new Thread(Run) { IsBackground = true, Name = "V squatter" };
            _thread.Start();
        }

        void Run()
        {
            while (!_stop)
            {
                if (!_listener.Pending()) { Thread.Sleep(20); continue; }
                using var s = _listener.AcceptSocket();
                try
                {
                    s.ReceiveTimeout = 5000;
                    var head = new byte[8 + 32];
                    int got = 0;
                    while (got < head.Length)
                    {
                        int n = s.Receive(head, got, head.Length - got, System.Net.Sockets.SocketFlags.None);
                        if (n <= 0) break;
                        got += n;
                    }
                    if (got < head.Length || head[2] != 0x80 || head[3] != 0x03) continue;
                    int end = Array.IndexOf(head, (byte)0, 8, 32);
                    string bus = Encoding.ASCII.GetString(head, 8, (end < 0 ? 40 : end) - 8);
                    lock (_seen) _seen.Add(bus);
                    Console.WriteLine($"    V3: the probe's listener heard {bus} {_clock.Elapsed.TotalSeconds:F1} s after the drop");
                    // op_common: version 0x0111, OP_REP_IMPORT, ST_NODEV.
                    s.Send(new byte[] { 0x01, 0x11, 0x00, 0x03, 0, 0, 0, 4 });
                    s.Receive(new byte[1]);
                }
                catch { }
            }
        }

        public void Dispose()
        {
            _stop = true;
            _thread.Join(10_000);
            _listener.Stop();
        }
    }

    // ── V4 and V5 ──────────────────────────────────────────────────────

    /// <summary>Parts 4 and 5, each to its drop, then each to its end. Part
    /// 5 creates first, so its composite takes bus id 1-1, and drops it
    /// before part 4 creates, so part 4's composite takes the vhci port part
    /// 5's left and the other program's composite takes it after. Both
    /// re-attaches come 30 s after their drops (persistent.cpp
    /// start_attach_attempts, DELAY), a few seconds apart.</summary>
    static void VDropsTogether(HashSet<(int Port, string BusId)> touched, bool four, bool five)
    {
        var peers = new List<PeerProcess>();
        PeerProcess Start(string name)
        {
            var started = PeerProcess.Start(name);
            peers.Add(started);
            return started;
        }
        try
        {
            PeerProcess p = null!;
            string bus = "";
            int port = 0;
            var dropped5 = new Stopwatch();
            bool Attached() => Vhci.Imported().Any(r => r.Port == port && r.BusId == bus);

            bool Drop(string when)
            {
                int n = Tcp.ResetServerEnd(port, p.Pid);
                bool gone = WaitFor(() => !Attached(), 10_000);
                Check($"V5: the probe drops the composite's connection {when}", n == 1 && gone, $"{n} reset");
                return n == 1 && gone;
            }

            bool FiveToSweep()
            {
                p = Start("V5");
                if (!LeaveToHost(p, "V5")) return false;
                string c = p.Send("create composite -");
                if (!Ok(c)) { Check("V5: the program creates a composite", false, c); return false; }
                bus = "1-" + (int.Parse(PeerProcess.Field(c, "transport")!) + 1);
                port = RecordUsbipPort(p.Pid);
                touched.Add((port, bus));
                // The program's own sweep cancels 1-1 to 1-8 on its port, a server
                // before v2.0.0 having left no record. Only on one of those does
                // the comeback check tell a sweep that leaves the program's exports
                // from one that does not.
                // 1-1 unless another program runs a composite on index 0.
                Check("V5: the composite has a bus id from 1-1 to 1-8, which the own-port sweep would cancel",
                      int.TryParse(bus[2..], out int busN) && busN >= 1 && busN <= 8, bus);
                if (!Drop("a first time")) return false;
                dropped5.Start();
                int recorded = -1;
                Check("V5: its record's vhci port goes to 0 with the drop",
                      WaitFor(() => (recorded = RecordVhciPort(p.Pid)) == 0, 10_000), $"record {recorded}");
                string s = p.Send("sweep");
                Check("V5: the program's own sweep runs", Ok(s), s);
                return true;
            }

            void FiveRest()
            {
                Check($"V5: its composite {port}/{bus} comes back",
                      WaitFor(Attached, (int)Math.Max(0, 45_000 - dropped5.ElapsedMilliseconds)));
                if (!Attached()) return;

                if (!Drop("a second time")) return;
                string d = p.Send("dispose");
                int afterDispose = Vhci.Stop("127.0.0.1", port, bus);
                Check("V5: its dispose leaves no re-attach attempt for it", Ok(d) && afterDispose == 0, $"{d}, {afterDispose} canceled by the probe");

                string c2 = p.Send("create composite -");
                if (!Ok(c2)) { Check("V5: the program creates its composite again", false, c2); return; }
                if (!Drop("a third time")) return;
                string q = p.Send("quit");
                bool exited = WaitFor(() => p.Exited, 20_000);
                int afterExit = Vhci.Stop("127.0.0.1", port, bus);
                Check("V5: its exit without a dispose leaves no re-attach attempt for it", exited && afterExit == 0,
                      $"{q}, exited {exited}, {afterExit} canceled by the probe");
            }

            PeerProcess a = null!;
            string busA = "", busB = "";
            int portA = 0, portB = 0, x = 0;
            var dropped4 = new Stopwatch();
            bool OnX() => Vhci.Imported().Any(r => r.Port == portB && r.BusId == busB && r.VhciPort == x);

            bool FourToTakeover()
            {
                a = Start("V4-dropped");
                if (!LeaveToHost(a, "V4")) return false;
                string ca = a.Send("create composite -");
                if (!Ok(ca)) { Check("V4: the first program creates a composite", false, ca); return false; }
                busA = "1-" + (int.Parse(PeerProcess.Field(ca, "transport")!) + 1);
                portA = RecordUsbipPort(a.Pid);
                touched.Add((portA, busA));
                x = Vhci.Imported().FirstOrDefault(r => r.Port == portA && r.BusId == busA).VhciPort;
                Check($"V4: its composite {portA}/{busA} is attached", x > 0);
                if (x <= 0) return false;

                // The other program starts, and runs a gamepad, before the
                // drop: its first create on USB/IP, where the gamepad runs
                // there, sets up its server, so the composite it creates
                // after the drop plugs in at once, ahead of the host
                // controller's re-attach 30 s after the drop. The gamepad
                // takes a vhci port while the first program's composite
                // still holds x.
                var bWarm = Start("V4-other");
                string pb = bWarm.Send("create pad F1C4 -");
                if (!Ok(pb)) { Check("V4: another program creates a gamepad", false, pb); return false; }

                int reset = Tcp.ResetServerEnd(portA, a.Pid);
                Check("V4: the probe resets the composite's connection", reset == 1, $"{reset} connection(s) reset");
                Check($"V4: the host controller drops it from vhci port {x}",
                      WaitFor(() => !Vhci.Imported().Any(r => r.Port == portA && r.BusId == busA), 10_000));
                dropped4.Start();

                var b = bWarm;
                string cb = b.Send("create composite -");
                if (!Ok(cb)) { Check("V4: another program creates a composite", false, cb); return false; }
                busB = "1-" + (int.Parse(PeerProcess.Field(cb, "transport")!) + 1);
                portB = RecordUsbipPort(b.Pid);
                touched.Add((portB, busB));
                Check($"V4: the other program's composite takes vhci port {x}", OnX(),
                      string.Join(", ", Vhci.Imported().Select(r => $"{r.VhciPort}:{r.Port}/{r.BusId}")));
                return true;
            }

            void FourRest()
            {
                // The host controller's attempt goes out 30 s after the drop
                // (persistent.cpp start_attach_attempts, DELAY).
                int y = 0;
                WaitFor(() => (y = Vhci.Imported().FirstOrDefault(r => r.Port == portA && r.BusId == busA).VhciPort) > 0,
                        (int)Math.Max(0, 45_000 - dropped4.ElapsedMilliseconds));
                Check($"V4: the host controller imports {busA} again, on another vhci port", y > 0 && y != x, $"vhci port {y}");
                int recorded = 0;
                Check("V4: the first program's record names the new vhci port",
                      y > 0 && WaitFor(() => (recorded = RecordVhciPort(a.Pid)) == y, 15_000), $"record {recorded}, vhci {y}");

                string d = a.Send("dispose");
                Check("V4: the first program disposes its controller", Ok(d), d);
                // A plugout is done when its request returns: the vhci port is
                // free and off the import list (vhci_ioctl.cpp plugout_hardware,
                // device.cpp detach, vhci.cpp reclaim_roothub_port). Once the
                // disposed composite is off the list, a plugout of the old
                // port number, the other program's, would show too.
                bool gone = WaitFor(() => !Vhci.Imported().Any(r => r.Port == portA && r.BusId == busA), 5000);
                Check($"V4: the other program's composite is still on vhci port {x}", OnX(),
                      string.Join(", ", Vhci.Imported().Select(r => $"{r.VhciPort}:{r.Port}/{r.BusId}")));
                Check("V4: the disposed composite is gone", gone);
            }

            bool fiveOn = five && FiveToSweep();
            bool fourOn = four && FourToTakeover();
            if (fiveOn) FiveRest();
            if (fourOn) FourRest();
        }
        finally
        {
            for (int i = peers.Count - 1; i >= 0; i--) peers[i].Dispose();
        }
    }

    // ── V6 ─────────────────────────────────────────────────────────────

    static void VListenerThatHolds(HashSet<(int Port, string BusId)> touched)
    {
        // A free port outside the SDK's range keeps these listeners away
        // from every server's port.
        const int probePort = UsbipBasePort - 2;
        // The query's deadline is one second all told. The trickle keeps a
        // query that times each read alone alive for its whole 8 s (20 bytes
        // 400 ms apart), and a query with no deadline waits on the silent
        // listener until it closes. Four seconds is four deadlines, room
        // for a loaded machine, and half the trickle.
        const int deadlineBoundMs = 4000;
        using (var q = PeerProcess.Start("V6-query"))
        {
            using (new FakeServer(probePort, FakeServer.Kind.Silent))
            {
                string r = q.Send($"exports {probePort}");
                Check("V6: a listener that never answers gets no list, within the deadline",
                      PeerProcess.Field(r, "n") == "null" && int.TryParse(PeerProcess.Field(r, "ms"), out int ms) && ms < deadlineBoundMs, r);
            }
            using (new FakeServer(probePort, FakeServer.Kind.Trickle))
            {
                string r = q.Send($"exports {probePort}");
                Check("V6: a listener that answers one byte at a time gets no list, within the deadline",
                      PeerProcess.Field(r, "n") == "null" && int.TryParse(PeerProcess.Field(r, "ms"), out int ms) && ms < deadlineBoundMs, r);
            }
            using (new FakeServer(probePort, FakeServer.Kind.Oversized))
            {
                string r = q.Send($"exports {probePort}");
                Check("V6: a listener that claims more devices than a server exports gets no list",
                      PeerProcess.Field(r, "n") == "null", r);
            }
        }

        int port;
        var buses = new List<string>();
        string? ownerId;
        using (var k = PeerProcess.Start("V6-killed"))
        {
            // Bus ids 1-11 to 1-14: past the 1-1 to 1-8 a sweep tries with no
            // record, and clear of part 2's v1.12.0 program, which holds
            // indices 0 and 9 while this part runs in its wait.
            // A running v1.12.0 program with a controller present moves a
            // create to 64 plus its slot, or the lowest free index from 64
            // (HMContext.CreateControllerAt), and part 2's v1.12.0 program
            // runs beside this part. Either index is past 1-8.
            for (int i = 10; i <= 13; i++)
            {
                string c = k.Send($"createat {i} composite -");
                bool placed = int.TryParse(PeerProcess.Field(c, "transport"), out int t) && (t == i || t >= 64);
                if (!Ok(c) || !placed)
                {
                    Check($"V6: the program to be killed creates a composite at index {i}, or from 64 beside a v1.12.0 program", false, c);
                    return;
                }
                buses.Add("1-" + (int.Parse(PeerProcess.Field(c, "transport")!) + 1));
            }
            port = RecordUsbipPort(k.Pid);
            ownerId = Native.OwnerRecords().Where(r => r.Value == k.Pid).Select(r => r.Key).FirstOrDefault();
            foreach (string b in buses) touched.Add((port, b));
            k.Kill();
        }
        // The attempts' first try comes 30 s after the drop, and a try that
        // reaches the silent listener would hang in its handshake, where a
        // cancel is lost. Everything below runs well inside those 30 s.
        var dropped = Stopwatch.StartNew();
        WaitFor(() => !Vhci.Imported().Any(r => r.Port == port), 10_000);

        using var s = PeerProcess.Start("V6-sweeper");
        using (var silent = new FakeServer(port, FakeServer.Kind.Silent))
        {
            var sw = Stopwatch.StartNew();
            string r = s.Send("sweep");
            long ms = sw.ElapsedMilliseconds;
            // Counted at the listener, not timed: a sweep that asked once per
            // composite connects once per composite. Another program's sweep
            // that reads the same record may connect too, so the bound is
            // fewer connections than composites. The time is printed.
            WaitFor(() => !silent.Waiting, 5_000);
            int asked = silent.Accepted;
            Console.WriteLine($"    info: V6: the sweep took {ms} ms for {buses.Count} composites");
            Check("V6: a sweep asks the silent listener on the killed program's port once, not once per composite",
                  Ok(r) && asked < buses.Count, $"{r}, {asked} connections for {buses.Count} composites, {ms} ms");
            int kept = Vhci.Stop("127.0.0.1", port, buses[0]);
            Check($"V6: the sweep leaves the attempt for {buses[0]}, since the listener did not say what it exports",
                  kept == 1, $"{kept} canceled by the probe");
            Check("V6: and keeps the killed program's record, which names the attempts it left",
                  ownerId != null && Native.OwnerRecords().ContainsKey(ownerId));
        }
        string r2 = s.Send("sweep");
        var left = buses.Select(b => Vhci.Stop("127.0.0.1", port, b)).ToList();
        Check("V6: once the listener is gone, the next sweep cancels every attempt the record names",
              Ok(r2) && left.All(n => n == 0), $"{string.Join(", ", left)} canceled by the probe, {dropped.ElapsedMilliseconds} ms after the drop");
        Check("V6: and removes the record", ownerId != null && !Native.OwnerRecords().ContainsKey(ownerId));
    }

    // ── V7 ─────────────────────────────────────────────────────────────

    static void VBindByLocation(HashSet<(int Port, string BusId)> touched)
    {
        using var a = PeerProcess.Start("V7-binds");
        using var b = PeerProcess.Start("V7-other");
        // V7 binds a real adapter and disposes it (SectionZ.cs, ZGuarded).
        if (!ZGuarded(a, "V7")) return;
        string ca = a.Send("create gc -");
        string cb = b.Send("create gc -");
        if (!Ok(ca) || !Ok(cb)) { Check("V7: both programs create a GameCube adapter", false, $"{ca} / {cb}"); return; }
        string busA = "1-" + (int.Parse(PeerProcess.Field(ca, "transport")!) + 1);
        string busB = "1-" + (int.Parse(PeerProcess.Field(cb, "transport")!) + 1);
        int portA = RecordUsbipPort(a.Pid), portB = RecordUsbipPort(b.Pid);
        touched.Add((portA, busA));
        touched.Add((portB, busB));
        int vhciA = 0, vhciB = 0;
        WaitFor(() =>
        {
            var rows = Vhci.Imported();
            vhciA = rows.FirstOrDefault(r => r.Port == portA && r.BusId == busA).VhciPort;
            vhciB = rows.FirstOrDefault(r => r.Port == portB && r.BusId == busB).VhciPort;
            return vhciA > 0 && vhciB > 0;
        }, 10_000);
        string? devA = null, devB = null;
        WaitFor(() => (devA = Usb.OnVhciPort(0x057E, 0x0337, vhciA)) != null && (devB = Usb.OnVhciPort(0x057E, 0x0337, vhciB)) != null, 15_000);
        if (devA == null || devB == null) { Check("V7: both adapters enumerate", false, $"vhci {vhciA} {devA}, vhci {vhciB} {devB}"); return; }
        string idA = devA, idB = devB;
        Console.WriteLine($"    V7: on arrival {idA} has ConfigFlags 0x{ConfigFlags(idA) ?? 0:X} and {Usb.Service(idA) ?? "no driver"}, " +
                          $"{idB} has ConfigFlags 0x{ConfigFlags(idB) ?? 0:X} and {Usb.Service(idB) ?? "no driver"}");
        WaitSettled(idA, idB);
        string? serviceB = Usb.Service(devB);

        string st = a.Send($"staleport {vhciB}");
        Check($"V7: the first program's controller now names vhci port {vhciB}", st == $"OK staleport {vhciB}", st);
        string bound = a.Send("bindwinusb");
        Check("V7: its BindWinUsb binds", bound == "OK bindwinusb Bound", bound);
        Check("V7: WinUSB is on its own adapter",
              WaitFor(() => string.Equals(Usb.Service(devA), "WinUSB", StringComparison.OrdinalIgnoreCase), 15_000),
              Usb.Service(devA) ?? "none");
        Check($"V7: the other program's adapter keeps its driver {serviceB ?? "none"}", Usb.Service(devB) == serviceB,
              Usb.Service(devB) ?? "none");
    }

    /// <summary>Wait, up to 15 s, until no device installation is pending
    /// and none of the instances carries the reinstall flag. An adapter can
    /// arrive on an instance a restore flagged after an earlier binding: it
    /// names its old driver, WinUSB, until Windows reinstalls it by rank
    /// just after it arrives, so a driver read as a baseline before that
    /// reads a driver the instance is about to lose.</summary>
    static void WaitSettled(params string[] instanceIds) =>
        WaitFor(() => Y.CMP_WaitNoPendingInstallEvents(0) == 0
                      && instanceIds.All(id => ((ConfigFlags(id) ?? 0) & 0x20) == 0), Scaled(600_000));

    // ── V8 ─────────────────────────────────────────────────────────────

    static void VOutsideRange(HashSet<(int Port, string BusId)> touched)
    {
        var held = new List<System.Net.Sockets.TcpListener>();
        try
        {
            // A port another program uses (its server, or a connection's
            // local end) is out of a server's reach as much as one the probe
            // holds: what the part needs is that no port of either range is
            // free. A port the probe cannot bind for any other reason fails.
            int inUse = 0;
            var otherError = new List<string>();
            foreach (int first in new[] { UsbipBasePort, UsbipSecondBasePort })
                for (int i = 0; i < 16; i++)
                {
                    try
                    {
                        var l = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, first + i);
                        l.Start();
                        held.Add(l);
                    }
                    catch (System.Net.Sockets.SocketException e) when (e.SocketErrorCode is System.Net.Sockets.SocketError.AddressAlreadyInUse or System.Net.Sockets.SocketError.AccessDenied)
                    {
                        inUse++;
                    }
                    catch (System.Net.Sockets.SocketException e) { otherError.Add($"{first + i}: {e.SocketErrorCode}"); }
                }
            Check("V8: no port of either range is free: the probe holds every one another program does not use",
                  held.Count + inUse == 32 && otherError.Count == 0,
                  $"{held.Count} held by the probe, {inUse} in use by other programs, of 32{(otherError.Count > 0 ? ", " + string.Join(", ", otherError) : "")}");
            bool Outside(int port) => port > 0 && (port < UsbipBasePort || port >= UsbipBasePort + 16)
                && (port < UsbipSecondBasePort || port >= UsbipSecondBasePort + 16);

            // The running program creates first, so its own first-create
            // sweep is done before the other program is killed.
            using var b = PeerProcess.Start("V8-running");
            string cb = b.Send("create composite -");
            if (!Ok(cb)) { Check("V8: the running program creates a composite", false, cb); return; }
            string busB = "1-" + (int.Parse(PeerProcess.Field(cb, "transport")!) + 1);
            int portB = RecordUsbipPort(b.Pid);
            touched.Add((portB, busB));
            Check($"V8: the running program's server is on port {portB}, outside both ranges",
                  Outside(portB) && Vhci.Imported().Any(r => r.Port == portB && r.BusId == busB));

            int portA;
            string busA;
            using (var a = PeerProcess.Start("V8-killed"))
            {
                string c = a.Send("create composite -");
                if (!Ok(c)) { Check("V8: the program to be killed creates a composite", false, c); return; }
                busA = "1-" + (int.Parse(PeerProcess.Field(c, "transport")!) + 1);
                portA = RecordUsbipPort(a.Pid);
                touched.Add((portA, busA));
                Check($"V8: its server is on port {portA}, outside both ranges", Outside(portA));
                a.Kill();
            }
            WaitFor(() => !Vhci.Imported().Any(r => r.Port == portA), 10_000);

            using (var e = PeerProcess.Start("V8-cleanup"))
            {
                string r = e.Send("everything");
                Check("V8: another program removes everything", Ok(r), r);
            }
            int left = Vhci.Stop("127.0.0.1", portA, busA);
            Check($"V8: the killed program's attempt for {portA}/{busA} is canceled", left == 0, $"{left} canceled by the probe");
            Check($"V8: the running program's composite {portB}/{busB} is detached",
                  WaitFor(() => !Vhci.Imported().Any(r => r.Port == portB && r.BusId == busB), 10_000));
        }
        finally
        {
            foreach (var l in held) l.Stop();
        }
    }

    /// <summary>USB devnodes behind the usbip-win2 host controller.</summary>
    static class Usb
    {
        const uint CM_GETIDLIST_FILTER_ENUMERATOR = 0x1, CM_GETIDLIST_FILTER_PRESENT = 0x100;
        const uint CM_DRP_SERVICE = 0x05, CM_DRP_ADDRESS = 0x1D;

        /// <summary>The present device of a VID and PID on one vhci port.</summary>
        public static string? OnVhciPort(ushort vid, ushort pid, int vhciPort)
        {
            string prefix = $@"USB\VID_{vid:X4}&PID_{pid:X4}\";
            const uint flags = CM_GETIDLIST_FILTER_ENUMERATOR | CM_GETIDLIST_FILTER_PRESENT;
            if (CM_Get_Device_ID_List_SizeW(out uint len, "USB", flags) != 0 || len <= 1) return null;
            var buf = new char[len];
            if (CM_Get_Device_ID_ListW("USB", buf, len, flags) != 0) return null;
            foreach (string id in new string(buf).Split('\0', StringSplitOptions.RemoveEmptyEntries))
            {
                if (!id.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                if (Native.CM_Locate_DevNodeW(out uint dev, id, 0) != 0) continue;
                var b = new byte[4];
                uint size = 4;
                if (CM_Get_DevNode_Registry_PropertyW(dev, CM_DRP_ADDRESS, out _, b, ref size, 0) == 0
                    && BitConverter.ToUInt32(b, 0) == (uint)vhciPort)
                    return id;
            }
            return null;
        }

        /// <summary>The devnode's driver service, or null.</summary>
        public static string? Service(string id)
        {
            if (Native.CM_Locate_DevNodeW(out uint dev, id, 0) != 0) return null;
            var b = new byte[512];
            uint size = (uint)b.Length;
            if (CM_Get_DevNode_Registry_PropertyW(dev, CM_DRP_SERVICE, out _, b, ref size, 0) != 0) return null;
            return Encoding.Unicode.GetString(b, 0, (int)size).TrimEnd('\0');
        }

        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
        static extern uint CM_Get_Device_ID_List_SizeW(out uint len, string filter, uint flags);
        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
        static extern uint CM_Get_Device_ID_ListW(string filter, [Out] char[] buffer, uint len, uint flags);
        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
        static extern uint CM_Get_DevNode_Registry_PropertyW(uint dev, uint property, out uint type, byte[] buffer, ref uint size, uint flags);
    }

    /// <summary>A loopback listener that takes device-list requests and
    /// answers them badly: never, one byte at a time, or with more devices
    /// than a server exports. Every connection it accepts closes when it is
    /// disposed.</summary>
    sealed class FakeServer : IDisposable
    {
        public enum Kind { Silent, Trickle, Oversized }

        readonly System.Net.Sockets.TcpListener _listener;
        readonly Kind _kind;
        readonly Thread _thread;
        readonly List<System.Net.Sockets.Socket> _held = new();
        volatile bool _stop;
        int _accepted;

        /// <summary>Connections accepted so far.</summary>
        public int Accepted => Volatile.Read(ref _accepted);

        /// <summary>Whether a connection waits to be accepted.</summary>
        public bool Waiting => _listener.Pending();

        public FakeServer(int port, Kind kind)
        {
            _kind = kind;
            _listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, port);
            _listener.Start();
            _thread = new Thread(Run) { IsBackground = true, Name = "V fake server" };
            _thread.Start();
        }

        void Run()
        {
            while (!_stop)
            {
                if (!_listener.Pending()) { Thread.Sleep(10); continue; }
                var s = _listener.AcceptSocket();
                Interlocked.Increment(ref _accepted);
                lock (_held) _held.Add(s);
                if (_kind == Kind.Silent) continue;
                try
                {
                    var request = new byte[8];
                    for (int got = 0; got < 8;) { int n = s.Receive(request, got, 8 - got, System.Net.Sockets.SocketFlags.None); if (n <= 0) break; got += n; }
                    // op_common: version 0x0111, OP_REP_DEVLIST, ST_OK, then the count.
                    if (_kind == Kind.Trickle)
                    {
                        byte[] reply = { 0x01, 0x11, 0x00, 0x05, 0, 0, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0, 0 };
                        foreach (byte b in reply)
                        {
                            if (_stop) break;
                            s.Send(new[] { b });
                            Thread.Sleep(400);
                        }
                    }
                    else
                    {
                        const int count = 5000;
                        var reply = new byte[12 + count * 312];
                        new byte[] { 0x01, 0x11, 0x00, 0x05, 0, 0, 0, 0 }.CopyTo(reply, 0);
                        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(reply.AsSpan(8), count);
                        for (int i = 0; i < count; i++)
                            Encoding.ASCII.GetBytes($"1-{i + 1}").CopyTo(reply, 12 + i * 312 + 256);
                        s.Send(reply);
                    }
                }
                catch { }
            }
        }

        public void Dispose()
        {
            _stop = true;
            _thread.Join(10_000);
            lock (_held) foreach (var s in _held) { try { s.Close(); } catch { } }
            _listener.Stop();
        }
    }

    /// <summary>The vhci port a program's owner record names for its one
    /// controller, or 0.</summary>
    static int RecordVhciPort(int pid)
    {
        using var root = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\HIDMaestroOwners");
        if (root == null) return 0;
        foreach (string id in root.GetSubKeyNames())
        {
            using var r = root.OpenSubKey(id);
            if (r?.GetValue("Pid") is not int p || p != pid) continue;
            using var cs = r.OpenSubKey("Controllers");
            if (cs == null) return 0;
            foreach (string token in cs.GetSubKeyNames())
            {
                using var c = cs.OpenSubKey(token);
                if (c?.GetValue("VhciPort") is int vp) return vp;
            }
        }
        return 0;
    }

    /// <summary>Deletes TCP connections the way an administrator can from
    /// outside the program that holds them: SetTcpEntry with
    /// MIB_TCP_STATE_DELETE_TCB, which resets the connection.</summary>
    static class Tcp
    {
        const int AF_INET = 2, TCP_TABLE_OWNER_PID_CONNECTIONS = 4, MIB_TCP_STATE_ESTAB = 5, MIB_TCP_STATE_DELETE_TCB = 12;

        [StructLayout(LayoutKind.Sequential)]
        struct MIB_TCPROW_OWNER_PID { public uint State, LocalAddr, LocalPort, RemoteAddr, RemotePort, OwningPid; }

        [StructLayout(LayoutKind.Sequential)]
        struct MIB_TCPROW { public uint State, LocalAddr, LocalPort, RemoteAddr, RemotePort; }

        /// <summary>Reset every established connection whose local end is
        /// <paramref name="port"/> in process <paramref name="pid"/>. The
        /// number reset.</summary>
        public static int ResetServerEnd(int port, int pid)
        {
            int size = 0;
            GetExtendedTcpTable(IntPtr.Zero, ref size, false, AF_INET, TCP_TABLE_OWNER_PID_CONNECTIONS, 0);
            IntPtr buf = Marshal.AllocHGlobal(size);
            try
            {
                if (GetExtendedTcpTable(buf, ref size, false, AF_INET, TCP_TABLE_OWNER_PID_CONNECTIONS, 0) != 0) return -1;
                int n = Marshal.ReadInt32(buf), done = 0, rowSize = Marshal.SizeOf<MIB_TCPROW_OWNER_PID>();
                for (int i = 0; i < n; i++)
                {
                    var row = Marshal.PtrToStructure<MIB_TCPROW_OWNER_PID>(buf + 4 + i * rowSize);
                    int local = (int)(((row.LocalPort & 0xFF) << 8) | ((row.LocalPort >> 8) & 0xFF));
                    if (row.State != MIB_TCP_STATE_ESTAB || row.OwningPid != (uint)pid || local != port) continue;
                    var del = new MIB_TCPROW
                    {
                        State = MIB_TCP_STATE_DELETE_TCB,
                        LocalAddr = row.LocalAddr, LocalPort = row.LocalPort,
                        RemoteAddr = row.RemoteAddr, RemotePort = row.RemotePort,
                    };
                    if (SetTcpEntry(ref del) == 0) done++;
                }
                return done;
            }
            finally { Marshal.FreeHGlobal(buf); }
        }

        [DllImport("iphlpapi.dll")]
        static extern uint GetExtendedTcpTable(IntPtr table, ref int size, bool order, int af, int tableClass, uint reserved);

        [DllImport("iphlpapi.dll")]
        static extern uint SetTcpEntry(ref MIB_TCPROW row);
    }

    /// <summary>The USB/IP server port a program's owner record names.</summary>
    static int RecordUsbipPort(int pid)
    {
        using var root = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\HIDMaestroOwners");
        if (root == null) return 0;
        foreach (string id in root.GetSubKeyNames())
        {
            using var r = root.OpenSubKey(id);
            if (r?.GetValue("Pid") is int p && p == pid) return r.GetValue("UsbipPort") is int port ? port : 0;
        }
        return 0;
    }

    /// <summary>usbip-win2's host controller through its ioctl API, read
    /// from include/usbip/vhci.h of 0.9.7.x, 0.9.8.0 and 0.9.8.1. The layout
    /// is found the way the SDK's VhciClient finds it.</summary>
    static class Vhci
    {
        static readonly Guid Interface = new(0xB4030C06, 0xDC5F, 0x4FCC, 0x87, 0xEB, 0xE5, 0x51, 0x5A, 0x09, 0x35, 0xC0);
        const uint PLUGIN_HARDWARE = 0x0022E000, GET_IMPORTED_DEVICES = 0x0022E008, STOP_ATTACH_ATTEMPTS = 0x0022E014;

        // plugin_hardware, stop_attach_attempts and imported_device sizes,
        // and where busid starts in the location. stop_attach_attempts ends
        // with int count, the attempts it canceled.
        static readonly (int Plugin, int Stop, int Row, int BusId)[] Layouts =
        {
            (1124, 1108, 1132, 8),
            (1120, 1104, 1128, 4),
            (1100, 1104, 1108, 4),
        };

        public static bool Available() => Path() != null;

        static string? Path()
        {
            var g = Interface;
            if (CM_Get_Device_Interface_List_SizeW(out uint len, ref g, null, 0) != 0 || len <= 1) return null;
            var buf = new char[len];
            if (CM_Get_Device_Interface_ListW(ref g, null, buf, len, 0) != 0) return null;
            int end = Array.IndexOf(buf, '\0');
            return end > 0 ? new string(buf, 0, end) : null;
        }

        static IntPtr Open() =>
            Path() is string p ? Native.CreateFileW(p, Native.GENERIC_READ | Native.GENERIC_WRITE, 0, IntPtr.Zero, Native.OPEN_EXISTING, 0, IntPtr.Zero) : Native.INVALID;

        static (int Plugin, int Stop, int Row, int BusId)? Layout(IntPtr h, out byte[] rows, out uint written)
        {
            foreach (var l in Layouts)
            {
                var buf = new byte[4 + l.Row * 64];
                BitConverter.GetBytes((uint)(4 + l.Row)).CopyTo(buf, 0);
                if (DeviceIoControl(h, GET_IMPORTED_DEVICES, buf, buf.Length, buf, buf.Length, out written, IntPtr.Zero))
                {
                    rows = buf;
                    return l;
                }
            }
            rows = Array.Empty<byte>();
            written = 0;
            return null;
        }

        static void Location(byte[] buf, int at, string host, int port, string busId)
        {
            Encoding.ASCII.GetBytes(busId).CopyTo(buf, at);
            Encoding.ASCII.GetBytes(port.ToString()).CopyTo(buf, at + 32);
            Encoding.ASCII.GetBytes(host).CopyTo(buf, at + 64);
        }

        /// <summary>The imports: vhci port, server port and bus id.</summary>
        public static List<(int VhciPort, int Port, string BusId)> Imported()
        {
            var list = new List<(int, int, string)>();
            IntPtr h = Open();
            if (h == Native.INVALID) return list;
            try
            {
                if (Layout(h, out byte[] buf, out uint written) is not { } l) return list;
                for (int off = 4; off + l.Row <= written; off += l.Row)
                {
                    int vp = BitConverter.ToInt32(buf, off);
                    int at = off + l.BusId;
                    string bus = Z(buf, at, 32), service = Z(buf, at + 32, 32);
                    if (vp >= 1 && int.TryParse(service, out int port)) list.Add((vp, port, bus));
                }
            }
            finally { Native.CloseHandle(h); }
            return list;
        }

        /// <summary>STOP_ATTACH_ATTEMPTS for one location: the number of
        /// attempts it canceled, or -1 when the call failed.</summary>
        public static int Stop(string host, int port, string busId)
        {
            IntPtr h = Open();
            if (h == Native.INVALID) return -1;
            try
            {
                if (Layout(h, out _, out _) is not { } l) return -1;
                var buf = new byte[l.Stop];
                BitConverter.GetBytes((uint)l.Stop).CopyTo(buf, 0);
                Location(buf, 4 + l.BusId, host, port, busId);
                if (!DeviceIoControl(h, STOP_ATTACH_ATTEMPTS, buf, buf.Length, buf, buf.Length, out _, IntPtr.Zero)) return -1;
                return BitConverter.ToInt32(buf, l.Stop - 4);
            }
            finally { Native.CloseHandle(h); }
        }

        /// <summary>PLUGIN_HARDWARE, the attach that starts re-attach
        /// attempts when it fails. True when it attached.</summary>
        public static bool Attach(string host, int port, string busId)
        {
            IntPtr h = Open();
            if (h == Native.INVALID) return false;
            try
            {
                if (Layout(h, out _, out _) is not { } l) return false;
                var buf = new byte[l.Plugin];
                BitConverter.GetBytes((uint)l.Plugin).CopyTo(buf, 0);
                Location(buf, 4 + l.BusId, host, port, busId);
                return DeviceIoControl(h, PLUGIN_HARDWARE, buf, buf.Length, buf, buf.Length, out _, IntPtr.Zero);
            }
            finally { Native.CloseHandle(h); }
        }

        static string Z(byte[] b, int at, int max)
        {
            int end = Array.IndexOf(b, (byte)0, at, max);
            return Encoding.ASCII.GetString(b, at, (end < 0 ? at + max : end) - at);
        }

        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
        static extern uint CM_Get_Device_Interface_List_SizeW(out uint len, ref Guid g, string? id, uint flags);
        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
        static extern uint CM_Get_Device_Interface_ListW(ref Guid g, string? id, [Out] char[] buf, uint len, uint flags);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool DeviceIoControl(IntPtr h, uint code, byte[] inBuf, int inLen, byte[] outBuf, int outLen, out uint returned, IntPtr overlapped);
    }
}
