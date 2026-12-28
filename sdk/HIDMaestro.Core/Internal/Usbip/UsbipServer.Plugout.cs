using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net.Sockets;
using System.Threading;

namespace HIDMaestro.Internal.Usbip;

// What the server does around the end of an import: the quiet it brings
// before HIDMaestro plugs a device out, and the plug-in that follows a
// connection that ended without one.
internal sealed partial class UsbipServer
{
    /// <summary>How long no transfer has come from the host before a
    /// connection counts as quiet.</summary>
    internal const int QuietMs = 3;

    /// <summary>The longest <see cref="QuietForPlugout"/> takes, for all its
    /// devices together. The plug-out follows either way.</summary>
    internal const int QuietBudgetMs = 60;

    /// <summary>Bring the imports of <paramref name="devices"/> to rest
    /// before their plug-out. From here on their connections answer control
    /// requests alone: an IN and an isochronous transfer stay pending, and an
    /// OUT report is taken with no reply, so a program that writes in a loop
    /// falls silent as well. Returns once each connection has seen a control
    /// request, which says the host has the device's control endpoint, and
    /// no transfer for <see cref="QuietMs"/>, none unread in its socket
    /// either, or after <see cref="QuietBudgetMs"/>. A device with no
    /// connection costs nothing.</summary>
    internal void QuietForPlugout(params UsbipEmulatedDevice[] devices)
    {
        List<Connection>? serving = null;
        lock (_connections)
            foreach (var c in _connections)
                if (c.Served is { } d && Array.IndexOf(devices, d) >= 0) (serving ??= new()).Add(c);
        if (serving == null) return;
        long start = Stopwatch.GetTimestamp();
        foreach (var c in serving) c.HoldAnswers();
        foreach (var c in serving)
            while (!c.AtRest && Stopwatch.GetElapsedTime(start).TotalMilliseconds < QuietBudgetMs)
                Thread.Sleep(1);
    }

    /// <summary>End the connections <see cref="QuietForPlugout"/> brought to
    /// rest for a plug-out that did not happen. They answer nothing any
    /// more, so the import ends with them and the device is plugged in
    /// again (<see cref="PlugInAgain"/>).</summary>
    internal void PlugoutFailed(UsbipEmulatedDevice device)
    {
        List<Connection> held = new();
        lock (_connections)
            foreach (var c in _connections)
                if (c.Served == device) held.Add(c);
        foreach (var c in held) c.PlugoutFailed();
    }

    /// <summary>Whether a connection serves <paramref name="device"/> now.
    /// One that a plug-out of HIDMaestro's ends does not any more
    /// (<see cref="IsEnding"/>).</summary>
    internal bool Serves(UsbipEmulatedDevice device) => Holds(device, ending: false);

    /// <summary>Whether a connection that a plug-out of HIDMaestro's ends
    /// still holds <paramref name="device"/>. The plug-out returns once the
    /// host controller has closed the socket. The connection's reader then
    /// lets the device go, with a write of the port's record in between, and
    /// an import is refused until it has.</summary>
    internal bool IsEnding(UsbipEmulatedDevice device) => Holds(device, ending: true);

    private bool Holds(UsbipEmulatedDevice device, bool ending)
    {
        lock (_connections)
            foreach (var c in _connections)
                if (c.Served == device && c.EndsWithPlugout == ending) return true;
        return false;
    }

    /// <summary>Whether an import of <paramref name="device"/> can reach
    /// it here: the server runs and exports it.</summary>
    internal bool Exports(UsbipEmulatedDevice device) => !_stop && Find(device.BusId) == device;

    /// <summary>Called in place of every plug-in that follows the end of an
    /// import (<see cref="StartPlugIn"/>). usbip_server_check sets it: its
    /// imports come from its own process, and no host controller has them.
    /// Null outside the probes.</summary>
    internal static Action<UsbipEmulatedDevice>? PlugInAgainForProbe;

    // The times of a device's plug-ins after an end that was not asked for,
    // and whether the log has the line that says there were too many.
    private sealed class Again { public readonly Queue<long> Times = new(); public bool Told; }
    private readonly Dictionary<UsbipEmulatedDevice, Again> _again = new();

    /// <summary>How many plug-ins in a minute a device gets this way. After
    /// that it is left to the host controller, which tries a dropped
    /// connection again 30 s after its end. A device that someone keeps
    /// detaching stays off, since a plug-out has no such try.</summary>
    internal const int PlugInsAMinute = 5;

    /// <summary>The import of <paramref name="device"/> ended, and nobody
    /// here asked for it. The device is plugged in again at once, off the
    /// ending connection's thread. <paramref name="evicted"/> says that it
    /// ended while a program took every HIDMaestro device off the machine:
    /// the device then stays off.</summary>
    private void PlugInAgain(UsbipEmulatedDevice device, bool evicted)
    {
        if (device.Retired || device.IsDisposed || !Exports(device)) return;
        if (PlugInAgainForProbe == null && AdmitImportsFromThisProcess && VhciClient.HostControllerForProbe == null) return;
        if (evicted)
        {
            DeviceOrchestrator.LogDiag($"usbip {device.BusId}: its import ended while a program took every HIDMaestro device off, and it stays off.");
            return;
        }
        lock (_again)
        {
            if (!_again.TryGetValue(device, out var again)) _again[device] = again = new Again();
            while (again.Times.Count > 0 && Stopwatch.GetElapsedTime(again.Times.Peek()).TotalSeconds >= 60) again.Times.Dequeue();
            if (again.Times.Count >= PlugInsAMinute)
            {
                if (!again.Told) DeviceOrchestrator.LogDiag($"usbip {device.BusId}: its import ended {again.Times.Count + 1} times in a minute and is not plugged in again from here.");
                again.Told = true;
                return;
            }
            again.Told = false;
            again.Times.Enqueue(Stopwatch.GetTimestamp());
        }
        StartPlugIn(device, "its import ended unasked");
    }

    /// <summary>Plug <paramref name="device"/> in again on a thread of its
    /// own (<see cref="UsbipBackend.PlugInAgain"/>), which a program that
    /// keeps every pool thread busy cannot hold up. One thread runs for a
    /// device at a time. One under way looks again before it
    /// ends.</summary>
    internal void StartPlugIn(UsbipEmulatedDevice device, string why)
    {
        if (PlugInAgainForProbe is { } probe) { probe(device); return; }
        if (!device.AskPlugIn(why)) return;
        void Run()
        {
            while (device.NextPlugIn() is { } next)
            {
                try { UsbipBackend.PlugInAgain(this, device, next); }
                catch (Exception e) { DeviceOrchestrator.LogDiag($"usbip {device.BusId}: {next}, and the plug-in ended: {e.GetType().Name}: {e.Message}"); }
            }
        }
        try
        {
            try { new Thread(Run) { IsBackground = true, Name = "HMUsbipPlugIn" }.Start(); }
            catch (Exception e) when (e is OutOfMemoryException or ThreadStartException)
            {
                ThreadPool.UnsafeQueueUserWorkItem(_ => Run(), null);
            }
        }
        catch (Exception e)
        {
            // No thread to be had. The ask goes, so a later one starts anew.
            while (device.NextPlugIn() != null) { }
            DeviceOrchestrator.LogDiag($"usbip {device.BusId}: {why}, and no thread started to plug it in again: {e.GetType().Name}: {e.Message}");
        }
    }

    /// <summary>Forget the plug-ins counted for a device that is taken
    /// off.</summary>
    private void ForgetPlugIns(UsbipEmulatedDevice device)
    {
        lock (_again) _again.Remove(device);
    }

    /// <summary>Take the ends from <paramref name="from"/> to
    /// <paramref name="to"/>, Stopwatch timestamps, out of the count: those of
    /// attaches that failed. The host controller can refuse a device whose
    /// import the server has answered, for want of a free port, and that
    /// import ends like one that drops.</summary>
    internal void ForgetPlugIns(UsbipEmulatedDevice device, long from, long to)
    {
        lock (_again)
        {
            if (!_again.TryGetValue(device, out var again)) return;
            for (int i = again.Times.Count; i > 0; i--)
            {
                long time = again.Times.Dequeue();
                if (time < from || time >= to) again.Times.Enqueue(time);
            }
        }
    }

    internal sealed partial class Connection
    {
        // Set by HoldAnswers: from then on only control requests are
        // answered.
        private volatile bool _quiet;
        // A plug-out of HIDMaestro's ends this connection.
        private volatile bool _plugoutAsked;
        // The host has sent a control request on this connection.
        private volatile bool _sawControl;
        private volatile bool _ended;
        // The import ended while a program took every HIDMaestro device off.
        private bool _evicted;
        // When the last transfer came, a Stopwatch timestamp.
        private long _lastSubmit;
        // The request being answered on the reader thread, which a quiet
        // connection still answers.
        private uint _answering;

        /// <summary>The device this connection has claimed, until it
        /// ends.</summary>
        internal UsbipEmulatedDevice? Served => _ended ? null : Volatile.Read(ref _device);

        /// <summary>Whether a plug-out of HIDMaestro's ends this
        /// connection.</summary>
        internal bool EndsWithPlugout => _plugoutAsked;

        internal void HoldAnswers()
        {
            _plugoutAsked = true;
            _quiet = true;
            // A reply on its way out goes first. A send the host does not
            // take holds the lock for longer than the wait is worth.
            if (Monitor.TryEnter(_sendLock, QuietMs * 5)) Monitor.Exit(_sendLock);
        }

        internal bool AtRest => _ended
            || (_sawControl && Stopwatch.GetElapsedTime(Volatile.Read(ref _lastSubmit)).TotalMilliseconds >= QuietMs && NothingUnread);

        // A transfer that came while the reader was busy is still in the
        // socket. A closed socket has none.
        private bool NothingUnread
        {
            get
            {
                try { return _socket.Available == 0; }
                catch (Exception e) when (e is SocketException or ObjectDisposedException) { return true; }
            }
        }

        internal void PlugoutFailed()
        {
            if (!_quiet) return;
            _plugoutAsked = false;
            Close();
        }

        /// <summary>Note one transfer, and say whether the device gets it.
        /// A quiet connection leaves IN and isochronous transfers
        /// pending.</summary>
        private bool Takes(in UsbipProtocol.CommandHeader cmd, bool isIsoch)
        {
            Volatile.Write(ref _lastSubmit, Stopwatch.GetTimestamp());
            if (cmd.Ep == 0) _sawControl = true;
            bool answered = !_quiet || cmd.Ep == 0;
            Volatile.Write(ref _answering, answered ? cmd.Seqnum : 0);
            return answered || (!cmd.IsIn && !isIsoch);
        }

        /// <summary>Whether a quiet connection keeps this reply back. The
        /// caller holds the send lock.</summary>
        private bool Keeps(uint seqnum) => _quiet && seqnum != Volatile.Read(ref _answering);

        // An import was served here, and no plug-out of HIDMaestro's ends it.
        private bool EndsUnasked => _device != null && Volatile.Read(ref _phase) == Answered && !_plugoutAsked;

        /// <summary>The first step of <see cref="End"/>, before the device is
        /// let go, which can take long: a program that takes every
        /// HIDMaestro device off says so only while it does
        /// (<see cref="UsbipBackend.HoldEviction"/>).</summary>
        private void BeforeEnd() => _evicted = EndsUnasked && UsbipBackend.Evicted();

        /// <summary>The last step of <see cref="End"/>: a served import that
        /// ended without a plug-out of HIDMaestro's is plugged in
        /// again.</summary>
        private void AfterEnd()
        {
            _ended = true;
            if (EndsUnasked) _server.PlugInAgain(_device!, _evicted);
        }
    }
}
