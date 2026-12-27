using System;
using System.Collections.Generic;
using System.Diagnostics;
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
    /// no transfer for <see cref="QuietMs"/>, or after
    /// <see cref="QuietBudgetMs"/>. A device with no connection costs
    /// nothing.</summary>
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

    /// <summary>Whether a connection serves <paramref name="device"/>
    /// now.</summary>
    internal bool Serves(UsbipEmulatedDevice device)
    {
        lock (_connections)
            foreach (var c in _connections)
                if (c.Served == device) return true;
        return false;
    }

    /// <summary>Called in place of <see cref="UsbipBackend.PlugInAgain"/>
    /// when an import ended without a plug-out of HIDMaestro's.
    /// usbip_server_check sets it: its imports come from its own process,
    /// and no host controller has them. Null outside the probe.</summary>
    internal static Action<UsbipEmulatedDevice>? PlugInAgainForProbe;

    // The times of a device's plug-ins after an end that was not asked for.
    private readonly Dictionary<UsbipEmulatedDevice, Queue<long>> _again = new();

    /// <summary>How many plug-ins in a minute a device gets this way. An
    /// import that keeps ending is left to the host controller's own
    /// attempts after that.</summary>
    internal const int PlugInsAMinute = 5;

    /// <summary>The import of <paramref name="device"/> ended, and nobody
    /// here asked for it. The device is plugged in again at once, off the
    /// ending connection's thread.</summary>
    private void PlugInAgain(UsbipEmulatedDevice device)
    {
        if (_stop || device.Retired || device.IsDisposed || Find(device.BusId) != device) return;
        var probe = PlugInAgainForProbe;
        if (probe == null && AdmitImportsFromThisProcess) return;
        lock (_again)
        {
            if (!_again.TryGetValue(device, out var times)) _again[device] = times = new Queue<long>();
            while (times.Count > 0 && Stopwatch.GetElapsedTime(times.Peek()).TotalSeconds >= 60) times.Dequeue();
            if (times.Count >= PlugInsAMinute)
            {
                DeviceOrchestrator.LogDiag($"usbip {device.BusId}: its import ended {times.Count + 1} times in a minute and is not plugged in again from here.");
                return;
            }
            times.Enqueue(Stopwatch.GetTimestamp());
        }
        if (probe != null) { probe(device); return; }
        ThreadPool.UnsafeQueueUserWorkItem(_ => UsbipBackend.PlugInAgain(this, device), null);
    }

    /// <summary>Forget the plug-ins counted for a device that is taken
    /// off.</summary>
    private void ForgetPlugIns(UsbipEmulatedDevice device)
    {
        lock (_again) _again.Remove(device);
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
        // When the last transfer came, a Stopwatch timestamp.
        private long _lastSubmit;
        // The request being answered on the reader thread, which a quiet
        // connection still answers.
        private uint _answering;

        /// <summary>The device this connection has claimed, until it
        /// ends.</summary>
        internal UsbipEmulatedDevice? Served => _ended ? null : Volatile.Read(ref _device);

        internal void HoldAnswers()
        {
            _plugoutAsked = true;
            _quiet = true;
            // A reply on its way out goes first. A send the host does not
            // take holds the lock for longer than the wait is worth.
            if (Monitor.TryEnter(_sendLock, QuietMs * 5)) Monitor.Exit(_sendLock);
        }

        internal bool AtRest => _ended
            || (_sawControl && Stopwatch.GetElapsedTime(Volatile.Read(ref _lastSubmit)).TotalMilliseconds >= QuietMs);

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

        /// <summary>The last step of <see cref="End"/>: a served import that
        /// ended without a plug-out of HIDMaestro's is plugged in
        /// again.</summary>
        private void AfterEnd()
        {
            var device = _device;
            bool served = device != null && Volatile.Read(ref _phase) == Answered;
            _ended = true;
            if (served && !_plugoutAsked) _server.PlugInAgain(device!);
        }
    }
}
