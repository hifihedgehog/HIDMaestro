using System;
using System.Collections.Generic;
using System.Threading;

namespace HIDMaestro.Internal.Usbip;

/// <summary>Orchestrates one usbip-backend controller's lifecycle
/// (issue #39): deploy the bundled transport if this machine does not
/// have it yet, start the in-process server, register the emulated
/// device, sweep any stale state a crashed prior process left in the
/// vhci driver, then attach and hand back a handle whose disposal
/// detaches and tears everything down in order.
///
/// <para>Composite personas just work. The usbip-win2 transport ships
/// inside HIDMaestro.Core.dll and installs itself on the first composite
/// create, exactly the way the UMDF2 driver does: no separate package,
/// no second download, nothing for a user to go find. See
/// <see cref="UsbipDriverInstaller"/>.</para></summary>
internal static class UsbipBackend
{
    /// <summary>True when the transport is already installed and a
    /// composite create needs no install step. Creating a composite
    /// controller does NOT require this to be true: it installs on
    /// demand. Consumers use this only to decide whether to warn about
    /// the one-time install.</summary>
    public static bool IsAvailable => VhciClient.IsAvailable();

    private static int s_staleSweepDone;

    public static UsbipBackendHandle CreateDevice(ControllerProfile profile, int index,
                                                  DeviceIdentity? identity = null,
                                                  Action<string>? progress = null)
    {
        // Deploy on demand. Idempotent, and a no-op on every machine that
        // already has it.
        UsbipDriverInstaller.EnsureReady(progress);

        var server = UsbipServer.GetOrStart();
        SweepStaleOnce(server);

        // The device's input pump reads the index's input section from its
        // construction on. Every step after it runs inside the try, so a
        // step that throws, a refused write of the owner record among them,
        // disposes the device and stops the pump before the caller unmaps
        // the sections (HMContext.CreateUsbipController).
        var device = new UsbipEmulatedDevice(profile, index, identity);
        bool registered = false;
        try
        {
            if (identity != null)
                device.VhciPortChanged = port => MachineClaims.SetControllerValue(identity.Token, "VhciPort", port);
            // Before the attach, the USB instance the device takes goes into
            // the owner record, marked when Windows has no record of it yet,
            // so the records the attach causes are named even if the program
            // dies right after it (UsbRecords). Windows can name the device
            // by its port instead: always for a device with no serial, and
            // for one whose identity a usbflags IgnoreHWSerNum value names.
            // The instance names already there are kept, and the one the
            // device takes is told apart from them once it is found
            // (UsbipBackendHandle.ResolveRecord).
            var known = UsbRecords.Known(device.Descriptors.VendorId, device.Descriptors.ProductId);
            if (device.Descriptors.UsbInstanceId is { } usbId)
                UsbRecords.Note(identity?.Token, usbId, created: !UsbRecords.Exists(usbId));
            // The usbflags claim of the device's identity before Windows asks
            // it for string 0xEE (RegistryLedger.ClaimUsbFlags).
            RegistryLedger.ClaimUsbFlags(device.Descriptors.VendorId, device.Descriptors.ProductId,
                                         device.Descriptors.BcdDevice, index);
            server.Register(device);
            registered = true;
            BeforeAttach?.Invoke(device);
            device.NotePriorLife();
            device.RefreshRecords();
            try { device.SetVhciPortIfAttached(VhciClient.Attach("127.0.0.1", server.Port, device.BusId)); }
            catch (System.ComponentModel.Win32Exception) when (PortsFull(out _, out _))
            {
                // Another program took the last port between the count and
                // the attach.
                ThrowIfPortsFull();
                throw;
            }
            return new UsbipBackendHandle(server, device, identity?.Token, known);
        }
        catch
        {
            // The device was exported from Register on, so a re-attach
            // attempt the host controller still runs for this location can
            // have imported it ahead of this attach, which then failed
            // ST_DEV_BUSY. Remove that import with the device, the way the
            // handle's Dispose does, or it stays plugged in on a device
            // that no longer answers. An import that got as far as a refused
            // start has a re-plug under way, which ends first.
            if (registered)
            {
                device.Retire();
                TryPlugOut(server, device);
                server.Unregister(device);
            }
            device.Dispose();
            throw;
        }
    }

    /// <summary>Unplugs <paramref name="device"/>, writes or clears the
    /// xinputhid values on its record <paramref name="instanceId"/> while it
    /// is away (<see cref="UsbNodeStamp"/>), and plugs it in again, so
    /// Windows builds the node's stack from them. The device's own start
    /// asks for this, off its control thread, when the values it finds
    /// differ from its profile's (<see cref="UsbipEmulatedDevice"/>). True
    /// when the device is plugged in again with the values written, false
    /// when it is plugged in again without them.
    ///
    /// <para>Null when the device was taken off meanwhile, or stays off while
    /// a program takes every HIDMaestro device off. Each step asks
    /// first (<see cref="UsbipEmulatedDevice.UnlessRetired"/>), since the
    /// bus id and the record are the next controller's on the index from
    /// then on. Until 2.4.4 the re-plug of a create that had failed went on
    /// after its controller was gone and plugged in the next one's device
    /// beside that one's own create (S113 on the Surface,
    /// 2026-12-27).</para>
    ///
    /// <para>A re-plug that fails throws, and the plug-in goes on being tried
    /// on a thread of its own (<see cref="PlugInAgain"/>).</para></summary>
    internal static bool? ReplugForStamp(UsbipEmulatedDevice device, string instanceId, bool xinputhid)
    {
        var server = UsbipServer.GetOrStart();
        if (!device.TakeReplugTurn()) return null;
        try { return ReplugForStampInTurn(server, device, instanceId, xinputhid); }
        catch
        {
            server.StartPlugIn(device, "its re-plug for xinputhid's values failed");
            throw;
        }
        finally { device.EndReplugTurn(); }
    }

    private static bool? ReplugForStampInTurn(UsbipServer server, UsbipEmulatedDevice device, string instanceId, bool xinputhid)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        string? off = null;
        DuringStampReplug?.Invoke(device, "refused");
        if (!device.UnlessRetired(() => PlugOut(server, device))) return TakenOff("the unplug");
        int leave = TimeoutScale.Apply(10000);
        while (UsbRecords.Present(instanceId) && !device.Retired && sw.ElapsedMilliseconds < leave) Thread.Sleep(20);
        long awayMs = sw.ElapsedMilliseconds;
        DuringStampReplug?.Invoke(device, "away");
        bool wrote = false;
        if (!device.UnlessRetired(() =>
            {
                wrote = !UsbRecords.Present(instanceId)
                        && (xinputhid ? UsbNodeStamp.WriteXinputhid(instanceId) : UsbNodeStamp.ClearXinputhid(instanceId));
            })) return TakenOff("the values were written");
        // Plugged in again whether or not the write landed: never a
        // controller with no device. The device holds its old connection for
        // a moment after the unplug and refuses an import while it does.
        DuringStampReplug?.Invoke(device, "attach");
        int port = 0;
        while (true)
        {
            try
            {
                if (!device.UnlessRetired(() => off = AttachAgain(server, device, out port)) || off != null) return TakenOff("it was plugged in again");
                break;
            }
            catch (System.ComponentModel.Win32Exception) when (sw.ElapsedMilliseconds < 2 * leave) { Thread.Sleep(50); }
        }
        if (DeviceOrchestrator.DiagEnabled)
            DeviceOrchestrator.LogDiag($"usbip node stamp {instanceId}: away after {awayMs}ms, xinputhid values {(wrote ? (xinputhid ? "written" : "cleared") : "NOT written")}, plugged in on port {port} after {sw.ElapsedMilliseconds}ms");
        return wrote;

        bool? TakenOff(string before)
        {
            if (DeviceOrchestrator.DiagEnabled)
                DeviceOrchestrator.LogDiag($"usbip node stamp {instanceId}: the device was taken off before {before}, {sw.ElapsedMilliseconds}ms into its re-plug, which ends here{(off == null ? "" : $": {off}")}");
            return null;
        }
    }

    /// <summary>Called on the re-plug's thread before its steps: at
    /// "refused" before the unplug, at "away" before the node's values are
    /// written, and at "attach" before the device is plugged in again.
    /// bluetooth_hid_check (S113) sets it to hold a re-plug there while a
    /// create waits or a controller is disposed: each is over within a
    /// millisecond or two otherwise. Null outside the probe.</summary>
    internal static Action<UsbipEmulatedDevice, string>? DuringStampReplug;

    /// <summary>The USB 2.0 ports the host controller runs with: the count
    /// its root hub reports (<see cref="VhciClient.Usb20PortsFromRootHub"/>),
    /// which is the one the driver loaded. When the hub does not answer,
    /// the driver's own rule over its parameters
    /// (<see cref="Usb20PortsFromParameters"/>). Every device the SDK
    /// attaches is full or high speed and takes one of them.</summary>
    internal static int Usb20Ports() => VhciClient.Usb20PortsFromRootHub() ?? Usb20PortsFromParameters();

    /// <summary>usbip-win2 0.9.8.1's count of USB 2.0 ports from its
    /// <c>NumberOfUsb20Ports</c> and <c>NumberOfUsb30Ports</c> parameters
    /// (drivers/ude/vhci.cpp, query_usb_ports_cnt and set_usb_ports_cnt):
    /// each 30 when not set and held to 1 to 254, USB 3 first, and the
    /// USB 2.0 count then cut to the 255 ports the two may take together.
    /// The values read now, which a change since the driver loaded makes
    /// differ from the driver's own.</summary>
    internal static int Usb20PortsFromParameters()
    {
        int usb2 = 30, usb3 = 30;
        try
        {
            using var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\usbip2_ude\Parameters");
            if (k?.GetValue("NumberOfUsb20Ports") is int n2) usb2 = n2;
            if (k?.GetValue("NumberOfUsb30Ports") is int n3) usb3 = n3;
        }
        catch { }
        return Usb20PortsRule(usb2, usb3);
    }

    /// <summary>set_usb_ports_cnt over the two parameter values.</summary>
    internal static int Usb20PortsRule(int usb2, int usb3)
    {
        usb3 = Math.Clamp(usb3, 1, 254);
        return Math.Min(Math.Clamp(usb2, 1, 254), 255 - usb3);
    }

    /// <summary>The imports on USB 2.0 ports among <paramref name="speeds"/>,
    /// the speed of every import the host controller lists, every
    /// program's. A SuperSpeed import sits on a USB 3 port (vhci.cpp
    /// get_port_range).</summary>
    internal static int Usb20PortsUsed(IEnumerable<int> speeds)
    {
        int used = 0;
        foreach (int speed in speeds)
            if (speed < VhciClient.UsbSpeedSuper) used++;
        return used;
    }

    /// <summary>True when every USB 2.0 port of the host controller holds
    /// an import, every program's counted.</summary>
    private static bool PortsFull(out int ports, out int used)
    {
        ports = Usb20Ports();
        used = 0;
        try { used = Usb20PortsUsed(VhciClient.GetImportedSpeeds()); } catch { return false; }
        return used >= ports;
    }

    /// <summary>The named refusal of a create past the host controller's
    /// USB 2.0 ports. A create calls it before its lease and before
    /// anything else machine-wide (HMContext.CreateAtSlot), and nothing is
    /// asked of a machine whose host controller is not installed: it has
    /// no import. The attach asks again when it fails, since another
    /// program can take the last port in between.</summary>
    internal static void ThrowIfPortsFull()
    {
        if (!VhciClient.IsAvailable()) return;
        if (!PortsFull(out int ports, out int used)) return;
        throw new HMResourceInUseException(
            $"Every one of the USB/IP host controller's {ports} USB 2.0 ports holds a device ({used} attached, "
          + "this program's and others'). Dispose a controller that runs on the USB/IP backend first.",
            "a port of the USB/IP host controller", null);
    }

    /// <summary>Called on the creating thread after the device is
    /// registered and before its attach. usbip_e2e_check (S45) sets it to
    /// import the device ahead of the attach, as a stray re-attach attempt
    /// can: the window is too short to hit any other way. Null outside the
    /// probe.</summary>
    internal static Action<UsbipEmulatedDevice>? BeforeAttach;

    /// <summary>Once per process: plug out imports whose server is gone and
    /// cancel their re-attach attempts. The vhci driver starts re-attach
    /// attempts whenever a connection drops without a plugout (usbip-win2
    /// device.cpp detach path), and those would spin against dead ports
    /// forever. A server is gone when nothing listens on its loopback port.
    /// An import on this process's own port that none of its controllers
    /// made was left by the program that had the port before. Another
    /// running program's imports, on a port its server still listens on,
    /// are never touched.</summary>
    private static void SweepStaleOnce(UsbipServer server)
    {
        if (Interlocked.Exchange(ref s_staleSweepDone, 1) != 0) return;
        SweepStale(server);
    }

    /// <summary>The sweep <see cref="SweepStaleOnce"/> runs. Creates on
    /// other threads pass the once-flag at once, so one can register and
    /// attach while this runs. The imports are listed before the exports
    /// are read. A device is registered before anything can import it, so
    /// an import a create of this process made is of a device the export
    /// read still sees, unless that device has gone since, and its own
    /// teardown detaches it. Registrations wait for the whole sweep
    /// (<see cref="UsbipServer.HoldingRegistrations"/>), so a new device
    /// that takes a gone device's bus id is never attached at a location
    /// the sweep then detaches.</summary>
    internal static void SweepStale(UsbipServer server)
    {
        try
        {
            server.HoldingRegistrations(() =>
            {
                DuringStaleSweep?.Invoke("start");
                var rows = VhciClient.GetImportedDevices();
                DuringStaleSweep?.Invoke("listed");
                var own = new HashSet<string>();
                foreach (var device in server.SnapshotDevices()) own.Add(device.BusId);
                DuringStaleSweep?.Invoke("exports read");
                // By location, as every sweep here detaches: the listing
                // ages while the loop plugs devices out, and a vhci port it
                // names can hold another program's device by the time its
                // row comes up (VhciClient.DetachLocation). The port may be
                // outside the SDK's range when the range was full
                // (UsbipServer), so the match is on the port alone.
                foreach (var row in rows)
                    if (row.Host == "127.0.0.1" && VhciClient.SamePort(row.Service, server.Port) && !own.Contains(row.BusId))
                        VhciClient.DetachLocation(row.Host, server.Port, row.BusId);
            });
        }
        catch { /* best-effort recovery */ }
        DetachImportsOfDeadServers();
    }

    /// <summary>Called inside <see cref="SweepStale"/> with registrations
    /// held, at "start" before the import listing, at "listed" after it and
    /// at "exports read" before the detach loop. usbip_e2e_check (S45) sets
    /// it to attach and dispose devices from other threads at those points.
    /// Null outside the probe.</summary>
    internal static Action<string>? DuringStaleSweep;

    /// <summary>Plug out every import in the SDK's port range, or on a
    /// port an owner record names, whose server no longer listens, and
    /// cancel the re-attach attempts of servers that are gone. Covers
    /// programs of every version: a v1.12.0 server listens the same way.
    /// This process's own port counts as gone for the
    /// attempts, except for the bus ids its server exports: an attempt for
    /// one of those is its own controller coming back after a dropped
    /// connection, and any other was left by the program that held the
    /// port before.</summary>
    internal static void DetachImportsOfDeadServers(SweepView? view = null)
    {
        try
        {
            if (!VhciClient.IsAvailable()) return;
            view ??= new SweepView();
            int own = UsbipServer.Current?.Port ?? 0;
            var recorded = RecordedPorts();
            var rows = VhciClient.GetImportedDevices();
            // Every port whose answer decides a detach or a cancel below,
            // asked together: an import's, a dead record's, and each range
            // port for the bus ids a server before v2.0.0 canceled itself.
            var ask = new HashSet<int>();
            foreach (var row in rows)
                if (IsOurLocation(row.Host, row.Service, recorded, out int port)) ask.Add(port);
            foreach (var rec in MachineClaims.ReadAll())
                if (!rec.Live && rec.UsbipPort > 0) ask.Add(rec.UsbipPort);
            for (int port = UsbipServer.BasePort; port < UsbipServer.BasePort + UsbipServer.PortRange; port++) ask.Add(port);
            ask.Remove(own);
            view.Probe(ask);
            foreach (var row in rows)
            {
                if (!IsOurLocation(row.Host, row.Service, recorded, out int port)) continue;
                if (port == own || view.IsListening(port)) continue;
                VhciClient.DetachLocation(row.Host, port, row.BusId);
            }
            var locations = AttemptLocations(port => port == own || !view.IsListening(port), deadOnly: true);
            VhciClient.StopAttachAttempts("127.0.0.1", WithoutLiveExports(locations, view));
        }
        catch { /* best-effort recovery */ }
    }

    // The bus ids a server before v2.0.0 canceled in its own sweep.
    private static readonly string[] s_legacyBusIds = { "1-1", "1-2", "1-3", "1-4", "1-5", "1-6", "1-7", "1-8" };

    /// <summary>The locations whose re-attach attempts a sweep cancels. A
    /// record names its server's port and each composite's transport index,
    /// whose bus id is 1-&lt;index+1&gt;, any of 1-1 to 1-4096
    /// (<see cref="ControllerLease"/>). The driver lists no attempts, so
    /// once an import has dropped nothing else names its bus id. A server
    /// before v2.0.0 leaves no record, and for the ports
    /// <paramref name="portGone"/> picks, the bus ids that release canceled
    /// itself are added. An attempt none of these name is canceled by a
    /// server this SDK runs when the attempt reaches it with a bus id the
    /// server does not export, and by nothing before that, and only while
    /// the driver still lists it: one an earlier cancel caught in its
    /// import handshake is listed nowhere and runs until the driver gives
    /// up (<see cref="UsbipServer"/>). <paramref name="deadOnly"/> false
    /// takes live programs' records too, for the sweep that removes
    /// everything.</summary>
    private static List<(int Port, string BusId)> AttemptLocations(Func<int, bool> portGone, bool deadOnly)
    {
        var list = new List<(int, string)>();
        foreach (var rec in MachineClaims.ReadAll())
        {
            if ((deadOnly && rec.Live) || rec.UsbipPort <= 0) continue;
            foreach (var c in rec.Controllers)
                if (c.TransportIndex >= 0 && string.Equals(c.Backend, "usbip", StringComparison.OrdinalIgnoreCase))
                    list.Add((rec.UsbipPort, UsbipEmulatedDevice.BusIdFor(c.TransportIndex)));
        }
        for (int port = UsbipServer.BasePort; port < UsbipServer.BasePort + UsbipServer.PortRange; port++)
        {
            if (!portGone(port)) continue;
            foreach (string busId in s_legacyBusIds) list.Add((port, busId));
        }
        return list;
    }

    /// <summary>Drop the locations a live server exports from a list of
    /// re-attach attempts to cancel. A dead program's port and transport
    /// index both go free when it ends, so a program started since can
    /// export the same location, and the driver keys an attempt by location
    /// alone: canceling it would cancel that program's own controller
    /// coming back. A port whose server does not say what it exports keeps
    /// all its attempts.</summary>
    private static List<(int Port, string BusId)> WithoutLiveExports(
        List<(int Port, string BusId)> locations, SweepView view)
    {
        var kept = new List<(int, string)>(locations.Count);
        int own = UsbipServer.Current?.Port ?? 0;
        foreach (var (port, busId) in locations)
        {
            if (port != own && !view.IsListening(port)) { kept.Add((port, busId)); continue; }
            var set = view.ExportsOf(port);
            if (set != null && !set.Contains(busId)) kept.Add((port, busId));
        }
        return kept;
    }

    /// <summary>One sweep's view of the SDK's ports: which have a listener,
    /// and what each listener exports, asked once per port however many
    /// locations the sweep checks there.</summary>
    internal sealed class SweepView
    {
        private readonly Dictionary<int, HashSet<string>?> _exports = new();
        private readonly Dictionary<int, bool> _answered = new();

        /// <summary>Whether a server listens on the loopback port: a connect
        /// to it succeeds. The TCP listener table is not read. On the ARM64
        /// test PC on 2026-11-18 it listed no live loopback listener of
        /// another process in the Listen state, in 2,500 reads of 2,500,
        /// while netstat showed the port listening, and a sweep that trusted
        /// it plugged out a live program's devices as a dead server's. Asked
        /// once per port per view.</summary>
        public bool IsListening(int port)
        {
            if (!_answered.TryGetValue(port, out bool live))
            {
                Probe(new[] { port });
                live = _answered[port];
            }
            return live;
        }

        /// <summary>Ask every port in <paramref name="ports"/> this view has
        /// not asked yet, all at once. A connect to a closed port fails as
        /// soon as its reset comes back (<see cref="NewProbeSocket"/>), so a
        /// probe of a range of closed ports takes a few milliseconds. The
        /// whole probe is held to the device-list exchange's deadline.</summary>
        public void Probe(IEnumerable<int> ports)
        {
            var pending = new List<(int Port, System.Net.Sockets.Socket Socket, System.Threading.Tasks.Task Connect)>();
            try
            {
                foreach (int port in ports)
                {
                    if (port <= 0 || _answered.ContainsKey(port) || pending.Exists(p => p.Port == port)) continue;
                    var socket = NewProbeSocket();
                    System.Threading.Tasks.Task connect;
                    try { connect = socket.ConnectAsync(System.Net.IPAddress.Loopback, port); }
                    catch (Exception e) { connect = System.Threading.Tasks.Task.FromException(e); }
                    pending.Add((port, socket, connect));
                }
                if (pending.Count == 0) return;
                try { System.Threading.Tasks.Task.WaitAll(pending.ConvertAll(p => p.Connect).ToArray(), ExportsDeadlineMs); }
                catch (AggregateException) { /* a refused port: its task says so below */ }
                foreach (var (port, socket, connect) in pending)
                    _answered[port] = connect.IsCompletedSuccessfully && socket.Connected;
            }
            finally
            {
                foreach (var (port, socket, _) in pending)
                {
                    _answered.TryAdd(port, false);
                    socket.Dispose();
                }
            }
        }

        public HashSet<string>? ExportsOf(int port)
        {
            if (!_exports.TryGetValue(port, out var set)) _exports[port] = set = ExportedBusIds(port);
            return set;
        }
    }

    // A server this SDK runs exports one device per transport index, and
    // those stop at 4096 (ControllerLease). A list that claims more is not
    // one of its lists.
    private const int MaxExports = 4096;

    // The whole device-list exchange, from connect to the last byte.
    private const int ExportsDeadlineMs = 1000;

    /// <summary>The bus ids the server on a loopback port exports now: this
    /// process's own from its server, another program's from its device
    /// list (OP_REQ_DEVLIST, which the server of every release answers,
    /// proto_op.h op_devlist_reply). Null when the exchange does not finish
    /// within one second all told, or the list claims more devices than a
    /// server exports. Any program can listen on these ports, so neither
    /// its pace nor its count may hold a sweep.</summary>
    private static HashSet<string>? ExportedBusIds(int port)
    {
        var server = UsbipServer.Current;
        if (server != null && server.Port == port)
        {
            var own = new HashSet<string>();
            foreach (var device in server.SnapshotDevices()) own.Add(device.BusId);
            return own;
        }
        var clock = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            using var socket = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.InterNetwork,
                System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Tcp);
            socket.SendTimeout = ExportsDeadlineMs;
            var connect = socket.ConnectAsync(System.Net.IPAddress.Loopback, port);
            if (!connect.Wait(ExportsDeadlineMs)) return null;
            Span<byte> head = stackalloc byte[8];
            UsbipProtocol.WriteOpCommon(head, UsbipProtocol.OpReqDevlist, 0);
            socket.Send(head);
            Span<byte> reply = stackalloc byte[12];
            if (!ReceiveExactly(socket, reply, clock)) return null;
            if (System.Buffers.Binary.BinaryPrimitives.ReadUInt16BigEndian(reply[2..]) != UsbipProtocol.OpRepDevlist
                || System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(reply[4..]) != UsbipProtocol.StOk)
                return null;
            uint count = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(reply[8..]);
            if (count > MaxExports) return null;
            var set = new HashSet<string>();
            var device = new byte[UsbipProtocol.UsbipUsbDeviceSize];
            var interfaces = new byte[4];
            for (uint i = 0; i < count; i++)
            {
                if (!ReceiveExactly(socket, device, clock)) return null;
                set.Add(UsbipProtocol.ReadFixedUtf8(device.AsSpan(UsbipProtocol.DevPathMax, UsbipProtocol.BusIdSize)));
                // bNumInterfaces is the block's last byte, and one
                // usbip_usb_interface of 4 bytes follows per interface.
                for (int n = device[UsbipProtocol.UsbipUsbDeviceSize - 1]; n > 0; n--)
                    if (!ReceiveExactly(socket, interfaces, clock)) return null;
            }
            return set;
        }
        catch { return null; }
    }

    /// <summary>Fill <paramref name="buffer"/> before the exchange's
    /// deadline. Each wait is the time left, through Poll, which takes
    /// microseconds: a receive timeout under 500 ms is raised to 500 ms.</summary>
    private static bool ReceiveExactly(System.Net.Sockets.Socket socket, Span<byte> buffer, System.Diagnostics.Stopwatch clock)
    {
        for (int got = 0; got < buffer.Length;)
        {
            long left = ExportsDeadlineMs - clock.ElapsedMilliseconds;
            if (left <= 0 || !socket.Poll((int)left * 1000, System.Net.Sockets.SelectMode.SelectRead)) return false;
            int n = socket.Receive(buffer[got..]);
            if (n <= 0) return false;
            got += n;
        }
        return true;
    }

    /// <summary>One dead program's composite: its import, found by the
    /// server port and bus id it was attached with, and the re-attach
    /// attempts against it. The location alone names it: the vhci port the
    /// record kept may have changed since. False when the attempt was left
    /// because the port's listener did not say what it exports: the record
    /// is then the one thing that names it, and stays for the next
    /// sweep.</summary>
    internal static bool DetachDeadImport(int serverPort, int transportIndex, SweepView view)
    {
        if (serverPort <= 0 || transportIndex < 0) return true;
        try
        {
            if (!VhciClient.IsAvailable()) return true;
            string busId = UsbipEmulatedDevice.BusIdFor(transportIndex);
            // A port with a listener has a new, live server, whose imports
            // stay. The attempt goes all the same unless that server exports
            // the location: canceling one never touches an import, and this
            // record is the last thing that names the location.
            int own = UsbipServer.Current?.Port ?? 0;
            if (serverPort != own && !view.IsListening(serverPort))
                VhciClient.DetachLocation("127.0.0.1", serverPort, busId);
            else if (view.ExportsOf(serverPort) is not { } exports)
                return false;
            else if (exports.Contains(busId))
                return true;
            VhciClient.StopAttachAttempts("127.0.0.1", serverPort, busId);
            return true;
        }
        catch { return false; }
    }

    // SIO_TCP_INITIAL_RTO (mstcpip.h, _WSAIOW(IOC_VENDOR, 17)) with its
    // TCP_INITIAL_RTO_PARAMETERS: Rtt TCP_INITIAL_RTO_UNSPECIFIED_RTT
    // (0xFFFF, the stack's own), MaxSynRetransmissions
    // TCP_INITIAL_RTO_NO_SYN_RETRANSMISSIONS (0xFE).
    private const int SioTcpInitialRto = unchecked((int)0x98000011);
    private static readonly byte[] s_noSynRetransmissions = { 0xFF, 0xFF, 0xFE, 0x00 };

    /// <summary>A TCP socket for a liveness connect. Windows sends the SYN
    /// to a closed port again after the reset, for about 2 s, before it
    /// fails the connect: 2,006 to 2,034 ms on the x64 and the ARM64 test
    /// PCs on 2026-11-18. With SYN retransmissions turned off the same
    /// connect fails in under a millisecond, and a connect to a server that
    /// accepts still succeeds, 2,000 of 2,000 on each PC. A server whose
    /// accept backlog is full resets the SYN as well, and reads as gone.
    /// The SDK's server accepts each connection as it comes
    /// (UsbipServer's accept loop).</summary>
    private static System.Net.Sockets.Socket NewProbeSocket()
    {
        var socket = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.InterNetwork,
            System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Tcp);
        try { socket.IOControl(SioTcpInitialRto, s_noSynRetransmissions, null); }
        catch (System.Net.Sockets.SocketException) { /* the plain connect, held to the deadline */ }
        return socket;
    }

    /// <summary>Plug <paramref name="device"/> out and cancel the attempts
    /// for its location, on one open of the host controller, as a create's
    /// steps share one (<see cref="VhciClient.HoldOpen"/>). Its transfers
    /// come to rest first (<see cref="UsbipServer.QuietForPlugout"/>).
    ///
    /// <para>By location: after a dropped connection the device is plugged
    /// in again on a new port, and the port it had may hold another
    /// program's device. The cancel follows for an import that dropped while
    /// the controller lived: no record names its location once the
    /// controller's entry goes.</para>
    ///
    /// <para>A plug-out that failed, or found no import while the server
    /// still serves one, ends the quiet connection, since nothing on it is
    /// answered any more.</para></summary>
    internal static void PlugOut(UsbipServer server, UsbipEmulatedDevice device)
    {
        using var vhci = VhciClient.HoldOpen();
        server.QuietForPlugout(device);
        int detached = 0;
        try { detached = VhciClient.DetachLocation("127.0.0.1", server.Port, device.BusId); }
        finally
        {
            if (detached == 0) server.PlugoutFailed(device);
            VhciClient.StopAttachAttempts("127.0.0.1", server.Port, device.BusId);
        }
    }

    /// <summary><see cref="PlugOut"/> for a teardown, which goes on when the
    /// plug-out fails. The failure is in the diagnostic log.</summary>
    internal static void TryPlugOut(UsbipServer server, UsbipEmulatedDevice device)
    {
        try { PlugOut(server, device); }
        catch (Exception ex) { DeviceOrchestrator.LogDiag($"usbip {device.BusId}: the plug-out failed: {ex.GetType().Name}: {ex.Message}"); }
    }

    /// <summary>How long a plug-in waits for the last import to go,
    /// unscaled. For twice as long its tries follow each other every 50 ms.
    /// usbip_server_check shortens this and
    /// <see cref="PlugInRetryMs"/>.</summary>
    internal static int PlugInWaitMs = 10_000;

    /// <summary>How long after a try the next one comes, once the first
    /// twenty seconds of them have failed.</summary>
    internal static int PlugInRetryMs = 5_000;

    /// <summary>One attach of a device that was plugged in before, inside
    /// <see cref="UsbipEmulatedDevice.UnlessRetired"/>. Null when the device
    /// is plugged in, on <paramref name="port"/>. Otherwise why it stays off:
    /// its controller is taken off, or a program takes every HIDMaestro
    /// device off. Both end an attach that waits
    /// (<see cref="VhciClient.Attach"/>), and a device that was plugged in all
    /// the same is plugged out again. Throws when the attach
    /// fails.</summary>
    internal static string? AttachAgain(UsbipServer server, UsbipEmulatedDevice device, out int port)
    {
        port = 0;
        string? off = null;
        // The first answer stands: the other program's removal can be over by
        // the time a canceled request returns.
        bool GiveUp() => (off ??= device.Retired ? "its controller is taken off"
            : Evicted() ? "a program takes every HIDMaestro device off" : null) != null;
        long began = System.Diagnostics.Stopwatch.GetTimestamp();
        device.RefreshRecords();
        int at;
        try { at = VhciClient.Attach("127.0.0.1", server.Port, device.BusId, GiveUp); }
        catch (OperationCanceledException) when (off != null) { return off; }
        catch
        {
            if (device.FailsSince == 0) device.FailsSince = began;
            throw;
        }
        // The imports of the failed tries are not the device's own drops.
        if (device.FailsSince != 0) server.ForgetPlugIns(device, device.FailsSince, began);
        device.FailsSince = 0;
        if (GiveUp())
        {
            TryPlugOut(server, device);
            return off;
        }
        port = at;
        device.SetVhciPortIfAttached(at);
        return null;
    }

    /// <summary>Plug <paramref name="device"/> in again after its import
    /// ended: its connection dropped, another program detached it, or
    /// HIDMaestro plugged it out. Waits until the server, the host
    /// controller and Windows have let go of the import, up to ten seconds,
    /// and attaches under the device's gate, so a Dispose or a re-plug under
    /// way comes before it or after it. The host controller starts its own
    /// attempt for a dropped connection 30 s after the end, and that attempt
    /// is canceled in between. It starts none after a plug-out, so an attach
    /// that fails is tried again, for as long as the controller has its
    /// device off: every 50 ms for twenty seconds, and every
    /// <see cref="PlugInRetryMs"/> from then on. Between two tries no lock is
    /// held, the machine-wide gate of the attaches among them.
    ///
    /// <para>Returns once the device is plugged in or there is no more reason
    /// to (<see cref="StaysOff"/>), with a line in the diagnostic log either
    /// way, where <paramref name="why"/> says what the plug-in followed. The
    /// failures are logged at the first, second, fourth and so on, so a
    /// device that stays off for a day adds some twenty lines. Runs on the
    /// thread of <see cref="UsbipServer.StartPlugIn"/>.</para></summary>
    internal static void PlugInAgain(UsbipServer server, UsbipEmulatedDevice device, string why)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        int budget = TimeoutScale.Apply(PlugInWaitMs);
        string? id = device.Descriptors.UsbInstanceId;
        while (StaysOff(server, device) == null && sw.ElapsedMilliseconds < budget
               && (server.IsEnding(device) || VhciClient.FindLocation("127.0.0.1", server.Port, device.BusId) > 0
                   || (id != null && UsbRecords.Present(id))))
            Thread.Sleep(20);
        long awayMs = sw.ElapsedMilliseconds, failures = 0;
        string? off = null;
        while (true)
        {
            int port = 0;
            Exception? failed = null;
            // A re-plug under way plugs the device in itself, or leaves it
            // to the next pass here.
            if (device.TryTakeReplugTurn())
            {
                try
                {
                    if (!device.UnlessRetired(() =>
                        {
                            // Asked under the gate, right before each attach.
                            off = StaysOff(server, device) ?? AttachAgain(server, device, out port);
                        })) off = StaysOff(server, device);
                }
                catch (Exception ex) { failed = ex; }
                finally { device.EndReplugTurn(); }
            }
            if (port > 0)
            {
                VhciClient.StopAttachAttempts("127.0.0.1", server.Port, device.BusId);
                DeviceOrchestrator.LogDiag($"usbip {device.BusId}: {why}. Away after {awayMs} ms, plugged in again on port {port} after {sw.ElapsedMilliseconds} ms{(failures > 0 ? $" and {failures} failed tries" : "")}.");
                return;
            }
            int pause = failed != null && sw.ElapsedMilliseconds >= 2 * budget ? PlugInRetryMs : 50;
            if (failed != null && System.Numerics.BitOperations.IsPow2(++failures))
                DeviceOrchestrator.LogDiag($"usbip {device.BusId}: {why}. Plugging it in again failed {failures} times in {sw.ElapsedMilliseconds} ms, last with {failed.GetType().Name}: {failed.Message} The next try comes in {pause} ms.");
            for (long next = sw.ElapsedMilliseconds + pause; off == null && sw.ElapsedMilliseconds < next; off = StaysOff(server, device))
                Thread.Sleep(Math.Min(pause, 100));
            if (off != null)
            {
                DeviceOrchestrator.LogDiag($"usbip {device.BusId}: {why}. Not plugged in again from here, {sw.ElapsedMilliseconds} ms after it: {off}.");
                return;
            }
        }
    }

    /// <summary>Why a device whose import ended is not to be plugged in
    /// again, or null when it is.</summary>
    private static string? StaysOff(UsbipServer server, UsbipEmulatedDevice device) =>
        device.Retired || device.IsDisposed ? "its controller is taken off"
        : !server.Exports(device) ? "the server does not export it any more"
        : server.Serves(device) ? "an import serves it already"
        : Evicted() ? "a program takes every HIDMaestro device off"
        : null;

    /// <summary>Plug <paramref name="device"/> out and in again, the plug-in
    /// on a thread of its own (<see cref="PlugInAgain"/>), whatever became of
    /// the plug-out. A controller taken off meanwhile stays off.</summary>
    internal static void PlugOutAndIn(UsbipServer server, UsbipEmulatedDevice device)
    {
        bool plugsOut = device.TakeReplugTurn();
        if (plugsOut)
        {
            try { plugsOut = device.UnlessRetired(() => PlugOut(server, device)); }
            catch (Exception ex) { DeviceOrchestrator.LogDiag($"usbip {device.BusId}: the plug-out failed: {ex.GetType().Name}: {ex.Message}"); }
            finally { device.EndReplugTurn(); }
        }
        if (plugsOut) server.StartPlugIn(device, "Windows restarted it without the root hub's filter");
        else DeviceOrchestrator.LogDiag($"usbip {device.BusId}: its controller was taken off before the device was plugged out and in again.");
    }

    /// <summary>The name, in <see cref="AdminNamespace"/>, of the event that
    /// exists while a program takes every HIDMaestro device off the machine
    /// (<see cref="HoldEviction"/>). The programs whose devices those are
    /// leave them off. A program on 2.4.0 to 2.4.3 neither makes the event
    /// nor asks for it: it plugs no device in again by itself, and a device
    /// of this release that it takes off comes back, as one does that
    /// someone detaches with usbip-win2's own command.</summary>
    internal const string EvictionObject = "UsbipEviction";

    /// <summary>How long the event stays after the last plug-out of another
    /// program's device. That program asks for it as the first thing once
    /// its connection has ended. The removal waits this out before it ends,
    /// since the event goes when its process does. The steps that follow the
    /// plug-outs count.</summary>
    internal const int EvictionStaysMs = 1000;

    // Guards the three below. Only a removal takes it, and no wait is under
    // it.
    private static readonly object s_evictionLock = new();
    private static EventWaitHandle? s_eviction;
    private static int s_evictionHolds;
    // When another program's device was last plugged out, a
    // TickCount64. 0 when none was.
    private static long s_othersPluggedOut;
    // The events of this process that exist.
    private static int s_ownEvictions;

    /// <summary>Hold the event for as long as the returned scope lives, from
    /// before the first plug-out to the end of the removal. Holds of one
    /// process nest, on any thread. The outermost one ends
    /// <see cref="EvictionStaysMs"/> after the last plug-out of another
    /// program's device at the earliest.</summary>
    internal static IDisposable HoldEviction()
    {
        lock (s_evictionLock)
        {
            if (s_evictionHolds++ == 0 && (s_eviction = AnnounceEviction()) != null) Interlocked.Increment(ref s_ownEvictions);
        }
        return new EvictionHold();
    }

    private sealed class EvictionHold : IDisposable
    {
        private int _done;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) != 0) return;
            EventWaitHandle? ended;
            long left;
            lock (s_evictionLock)
            {
                if (--s_evictionHolds > 0) return;
                ended = s_eviction;
                s_eviction = null;
                left = s_othersPluggedOut == 0 ? 0 : s_othersPluggedOut + EvictionStaysMs - Environment.TickCount64;
                s_othersPluggedOut = 0;
            }
            if (ended == null) return;
            try { if (left > 0) Thread.Sleep((int)left); }
            finally
            {
                ended.Dispose();
                Interlocked.Decrement(ref s_ownEvictions);
            }
        }
    }

    /// <summary>The event, or null in a process that may not create it: one
    /// without administrator rights, whose own devices go all the
    /// same.</summary>
    private static EventWaitHandle? AnnounceEviction()
    {
        try { return new EventWaitHandle(false, EventResetMode.ManualReset, AdminNamespace.Name(EvictionObject)); }
        catch (Exception ex)
        {
            DeviceOrchestrator.LogDiag($"usbip: the sweep's event was not created: {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    /// <summary>Whether another program takes every HIDMaestro device off the
    /// machine now. A removal of this process's own has taken its devices off
    /// for good (<see cref="TakeOffOwn"/>), and the ones made after it are
    /// not its business.</summary>
    internal static bool Evicted()
    {
        if (Volatile.Read(ref s_ownEvictions) > 0) return false;
        try
        {
            if (!EventWaitHandle.TryOpenExisting(AdminNamespace.Name(EvictionObject), out var e)) return false;
            e.Dispose();
            return true;
        }
        catch (UnauthorizedAccessException) { return true; }
        catch { return false; }
    }

    /// <summary>This process's devices: plugged out together, then
    /// stopped. The plug-out comes first, so no import ends by a closed
    /// connection. A device no longer exported answers no import, and the
    /// last listing takes off one that an attempt plugged in between.</summary>
    private static void TakeOffOwn(UsbipServer server)
    {
        var devices = server.SnapshotDevices();
        if (devices.Count == 0) return;
        // The plug-outs and the cancel share one open of the host controller
        // (VhciClient.HoldOpen).
        using var vhci = VhciClient.HoldOpen();
        UsbipEmulatedDevice.RetireAll(devices);
        server.QuietForPlugout(devices.ToArray());
        var locations = new List<(int, string)>();
        foreach (var device in devices)
        {
            try { VhciClient.DetachLocation("127.0.0.1", server.Port, device.BusId); }
            catch (Exception ex) { DeviceOrchestrator.LogDiag($"usbip {device.BusId}: the plug-out failed: {ex.GetType().Name}: {ex.Message}"); }
            locations.Add((server.Port, device.BusId));
        }
        VhciClient.StopAttachAttempts("127.0.0.1", locations);
        foreach (var device in devices) server.Unregister(device);
        foreach (var row in VhciClient.GetImportedDevices())
        {
            if (row.Host != "127.0.0.1" || row.Service != server.Port.ToString() || !devices.Exists(d => d.BusId == row.BusId)) continue;
            try { VhciClient.Detach(row.Port); } catch { }
        }
        foreach (var device in devices) { try { device.Dispose(); } catch { } }
    }

    /// <summary>This process's composites: plug their imports out, cancel
    /// any re-attach attempt against them, then stop the emulated
    /// devices.</summary>
    internal static void DetachOwn()
    {
        try
        {
            if (UsbipServer.Current is { } server) TakeOffOwn(server);
        }
        catch { }
    }

    /// <summary>Detach every usbip device in the SDK's port range, whoever
    /// made it, the calling session's own included (issue #44). The
    /// uninstall-grade sweep's half for USB/IP.
    ///
    /// <para>A composite persona is a USB device behind the emulated host
    /// controller, and by design it carries no HIDMAESTRO token anywhere
    /// on its own devnode (#42). The device sweep in
    /// <c>DeviceOrchestrator.RemoveEverything</c> walks the ROOT
    /// and SWD enumerators looking for exactly that token, so it can never
    /// see a composite: an SDK consumer that created one and exited left
    /// the device enumerated behind it.</para>
    ///
    /// <para>Distinct from <see cref="SweepStaleOnce"/>, which runs once per
    /// process at create time and deliberately SKIPS the current session's
    /// port so it cannot unplug the device it is about to use. Eviction
    /// wants the opposite, so this takes no such exclusion and is not
    /// gated to a single call. Best-effort: a machine without the transport
    /// installed has nothing to detach and must not throw.</para></summary>
    public static void DetachAllOwned()
    {
        try
        {
            // The programs whose devices go leave them off while this is
            // there (PlugInAgain). The removals that call this hold it to
            // their own end.
            using var eviction = HoldEviction();
            // This process's own devices go first, plugged out and then
            // stopped. They take no part in the stop-event drain the UMDF2
            // controllers use, and a device left registered would answer an
            // import of its bus id. Disposing ends its pumps and audio. The
            // sections they read stay mapped until their controller's own
            // Dispose: the sweep's SharedMemoryIO.Cleanup leaves a live
            // controller's sections alone.
            if (UsbipServer.Current is { } server) TakeOffOwn(server);

            if (!VhciClient.IsAvailable()) return;
            // The listing, each plugout and the cancel share one open of the
            // host controller (VhciClient.HoldOpen).
            using var vhci = VhciClient.HoldOpen();
            var recorded = RecordedPorts();
            int others = 0;
            foreach (var row in VhciClient.GetImportedDevices())
            {
                if (!IsOurLocation(row.Host, row.Service, recorded, out int port)) continue;
                try { others += VhciClient.DetachLocation(row.Host, port, row.BusId); }
                catch (Exception ex) { DeviceOrchestrator.LogDiag($"usbip {row.BusId} on port {port}: the plug-out failed: {ex.GetType().Name}: {ex.Message}"); }
            }
            VhciClient.StopAttachAttempts("127.0.0.1", AttemptLocations(_ => true, deadOnly: false));
            // The other programs see their connections end now.
            if (others > 0) lock (s_evictionLock) s_othersPluggedOut = Environment.TickCount64;
        }
        catch { /* best-effort: eviction must never throw out of a sweep */ }
    }

    /// <summary>The vhci's imports, each with whether it is HIDMaestro's
    /// (<see cref="IsOurLocation"/>). Empty when the transport does not
    /// answer.</summary>
    internal static List<(int Port, string BusId, string Service, string Host, bool Ours)> ClassifiedImports()
    {
        var result = new List<(int, string, string, string, bool)>();
        if (!VhciClient.IsAvailable()) return result;
        var recorded = RecordedPorts();
        foreach (var row in VhciClient.GetImportedDevices())
            result.Add((row.Port, row.BusId, row.Service, row.Host, IsOurLocation(row.Host, row.Service, recorded, out _)));
        return result;
    }

    /// <summary>A loopback import on one of the SDK's port ranges, or on a
    /// port an owner record names: a server binds an OS-assigned port when
    /// every port in both ranges is taken, and its record carries the port
    /// (UsbipServer).</summary>
    private static bool IsOurLocation(string host, string service, HashSet<int> recorded, out int port) =>
        int.TryParse(service, out port) && host == "127.0.0.1" && (IsOurPort(port) || recorded.Contains(port));

    /// <summary>The server ports every owner record names, this process's
    /// own included.</summary>
    private static HashSet<int> RecordedPorts()
    {
        var set = new HashSet<int>();
        foreach (var rec in MachineClaims.ReadAll())
            if (rec.UsbipPort > 0) set.Add(rec.UsbipPort);
        if (UsbipServer.Current is { } server) set.Add(server.Port);
        return set;
    }

    /// <summary>A port of one of the SDK's two ranges (<see cref="UsbipServer"/>).</summary>
    internal static bool IsOurPort(int port) =>
        (port >= UsbipServer.BasePort && port < UsbipServer.BasePort + UsbipServer.PortRange)
        || (port >= UsbipServer.SecondBasePort && port < UsbipServer.SecondBasePort + UsbipServer.PortRange);
}

/// <summary>The live backing of one usbip-backend controller. Disposal
/// order: PLUGOUT first, which makes the driver close the socket before
/// unplugging the UDE device (usbip-win2 device.cpp detach runs
/// close_socket ahead of plugout_and_delete), so the reader thread sees
/// EOF and runs the detach path; then unregister; then tear the device
/// down, which joins its pump threads before the shared sections go
/// away.</summary>
internal sealed class UsbipBackendHandle : IDisposable
{
    private readonly UsbipServer _server;
    public UsbipEmulatedDevice Device { get; }

    /// <summary>The vhci port the device is on now, 0 while it is not
    /// attached.</summary>
    public int VhciPort => Device.VhciPort;

    /// <summary>The loopback port of the server that exports the device.
    /// With the device's bus id it is the import's location.</summary>
    public int ServerPort => _server.Port;
    private int _disposed;

    internal UsbipBackendHandle(UsbipServer server, UsbipEmulatedDevice device, string? token = null,
                                HashSet<string>? known = null)
    {
        _server = server;
        Device = device;
        _token = token;
        _known = known;
        _instance = device.Descriptors.UsbInstanceId;
    }

    private readonly string? _token;
    // The instance names Windows kept for the device's VID and PID before
    // its attach. Null for a handle made without them.
    private readonly HashSet<string>? _known;
    // The device's USB instance now, once known. Guarded by the handle.
    private string? _instance;

    /// <summary>Name the instance of a device Windows names by its port once
    /// it is found (<paramref name="instanceId"/>): written to the owner
    /// record, and to the ledger of records HIDMaestro caused when its name
    /// was not among those listed before the first attach. For a device
    /// Windows named by its serial, as the create noted before the attach,
    /// this does nothing.</summary>
    public void ResolveRecord(string instanceId)
    {
        lock (this)
        {
            if (_known == null || string.Equals(_instance, instanceId, StringComparison.OrdinalIgnoreCase)) return;
            _instance = instanceId;
            UsbRecords.Note(_token, instanceId, UsbRecords.CreatedBy(instanceId, _known));
        }
    }

    /// <summary>Unplug the device and plug it in again on this server's
    /// location, so Windows enumerates it anew: the hub reads its
    /// descriptors again, the Microsoft OS string among them. Waits up to
    /// <paramref name="leaveWaitMs"/> (already scaled) for the device to
    /// leave the devnode <paramref name="instanceId"/> before the attach, and
    /// runs <paramref name="whileAway"/> between the two. Its argument says
    /// that another device is on the devnode by then: Windows names one
    /// device of a serial by it, and one that arrives while this device is
    /// plugged out gets the name.
    /// Returns the vhci port of the new import. Throws
    /// <see cref="ObjectDisposedException"/> when the controller is disposed,
    /// before or during the re-plug, and plugs nothing in from then
    /// on: the location is the next controller's on the index
    /// (<see cref="UsbipEmulatedDevice.UnlessRetired"/>). While a program
    /// takes every HIDMaestro device off, the device stays off and this
    /// throws <see cref="InvalidOperationException"/>. A re-plug of the
    /// device that is under way ends first
    /// (<see cref="UsbipEmulatedDevice.TakeReplugTurn"/>).</summary>
    public int Replug(string instanceId, int leaveWaitMs, Action<bool>? whileAway = null, Action? undo = null)
    {
        if (Volatile.Read(ref _disposed) != 0 || !Device.TakeReplugTurn()) throw new ObjectDisposedException(nameof(UsbipBackendHandle));
        try { return ReplugInTurn(instanceId, leaveWaitMs, whileAway, undo); }
        finally { Device.EndReplugTurn(); }
    }

    private int ReplugInTurn(string instanceId, int leaveWaitMs, Action<bool>? whileAway, Action? undo)
    {
        // The devnode is this device's until it leaves. One present after the
        // unplug with a later arrival is another device's, and so is one the
        // import is not on any more, after a drop since the caller looked.
        // Windows counts an arrival in 100 ns, and between the two lie this
        // device's whole enumeration and its unplug. A restart of the devnode
        // moves the time too, and one between this reading and the unplug
        // lets the attach come while the devnode is still leaving, which
        // costs a second re-plug at most.
        long? arrival = WinUsbBinding.ArrivalOf(instanceId);
        bool own = WinUsbBinding.ImportIsOn(this, instanceId);
        bool Stays() => own && UsbRecords.Present(instanceId) && (arrival == null || WinUsbBinding.ArrivalOf(instanceId) == arrival);
        if (!Device.UnlessRetired(() => UsbipBackend.PlugOut(_server, Device)))
            throw new ObjectDisposedException(nameof(UsbipBackendHandle));
        try
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (Stays() && !Device.Retired && sw.ElapsedMilliseconds < leaveWaitMs) Thread.Sleep(20);
            if (Device.Retired) throw new ObjectDisposedException(nameof(UsbipBackendHandle));
            if (Stays())
                throw new InvalidOperationException($"{instanceId} did not leave within {leaveWaitMs / 1000} s of its unplug.");
            whileAway?.Invoke(UsbRecords.Present(instanceId));
            // The device's reader sees the old connection end, and the device
            // takes the next import of its bus id (UsbipEmulatedDevice.TryClaim).
            return AttachWithin(leaveWaitMs, AttachForProbe);
        }
        catch (Exception failed)
        {
            // Never a controller with no device: what the re-plug changed is
            // put back (undo), and the device is plugged in again as it was.
            try { undo?.Invoke(); }
            catch (Exception ex) { DeviceOrchestrator.LogDiag($"    replug: the undo failed: {ex.GetType().Name}: {ex.Message}"); }
            // A disposed controller has no device to come back.
            if (Device.Retired) throw new ObjectDisposedException(nameof(UsbipBackendHandle), failed);
            if (failed is OperationCanceledException) throw LeftOff(failed);
            try
            {
                if (VhciClient.FindLocation("127.0.0.1", _server.Port, Device.BusId) <= 0)
                    AttachWithin(2 * leaveWaitMs, attach: null);
            }
            catch (Exception again)
            {
                if (Device.Retired) throw new ObjectDisposedException(nameof(UsbipBackendHandle), again);
                if (again is OperationCanceledException) throw LeftOff(again);
                _server.StartPlugIn(Device, "its re-plug failed");
                throw new InvalidOperationException(
                    $"The re-plug of {instanceId} failed ({failed.Message}), and plugging the device in again failed too ({again.Message}). " +
                    "HIDMaestro goes on trying until the controller is disposed.", failed);
            }
            throw new InvalidOperationException(
                $"The re-plug of {instanceId} failed, and the device is plugged in again as it was: {failed.Message}", failed);
        }

        InvalidOperationException LeftOff(Exception why) =>
            new($"The re-plug of {instanceId} ended early, and the device stays off: {why.Message}", why);
    }

    /// <summary>Attach the device's location, retrying while the device
    /// still holds its old connection, for up to <paramref name="waitMs"/>.
    /// <paramref name="attach"/> stands in for the attach when a probe sets
    /// it. Each try asks whether the controller still has the device, and
    /// throws <see cref="ObjectDisposedException"/> once it has not. Throws
    /// <see cref="OperationCanceledException"/> while a program takes every
    /// HIDMaestro device off (<see cref="UsbipBackend.AttachAgain"/>).</summary>
    private int AttachWithin(int waitMs, Func<int>? attach)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            try
            {
                int port = 0;
                string? off = null;
                if (!Device.UnlessRetired(() =>
                    {
                        if (attach == null) off = UsbipBackend.AttachAgain(_server, Device, out port);
                        else Device.SetVhciPortIfAttached(port = attach());
                    }) || (off != null && Device.Retired)) throw new ObjectDisposedException(nameof(UsbipBackendHandle));
                return off == null ? port : throw new OperationCanceledException($"{off}.");
            }
            catch (System.ComponentModel.Win32Exception) when (sw.ElapsedMilliseconds < waitMs)
            {
                // The device still holds the old connection for a moment
                // after the unplug, and refuses an import while it does.
                Thread.Sleep(50);
            }
        }
    }

    /// <summary>Set by gc_winusb_check to stand in for the re-plug's attach
    /// and fail it, so its run reaches the path that plugs the device in
    /// again. Null outside the probe.</summary>
    internal static Func<int>? AttachForProbe;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        // A re-plug under way ends first, so the detach below takes off what
        // it plugged in, and nothing it does comes after the bus id is the
        // next controller's.
        Device.Retire();
        UsbipBackend.TryPlugOut(_server, Device);
        _server.Unregister(Device);
        Device.Dispose();
    }
}
