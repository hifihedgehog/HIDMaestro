using System.Collections.Generic;
using System.Threading;

namespace HIDMaestro.Internal.Usbip;

// The re-plugs of one device, kept apart from each other. _plugGate is held
// for one step, an unplug or an attach, so a Dispose waits for no more than
// one. What is here spans steps.
internal sealed partial class UsbipEmulatedDevice
{
    // A re-plug that does something while the device is away holds it from its
    // unplug to its plug-in, so no other plugs the device in meanwhile. One
    // that only plugs out or in holds it for that step.
    private readonly object _replugTurn = new();

    /// <summary>Take the turn to re-plug the device, after the re-plug under
    /// way. False once the device is being taken off. The thread that took
    /// it ends it (<see cref="EndReplugTurn"/>).</summary>
    internal bool TakeReplugTurn()
    {
        while (!Monitor.TryEnter(_replugTurn, 50))
            if (Retired || IsDisposed) return false;
        return true;
    }

    /// <summary>Take the turn if no re-plug has it.</summary>
    internal bool TryTakeReplugTurn() => Monitor.TryEnter(_replugTurn);

    internal void EndReplugTurn() => Monitor.Exit(_replugTurn);

    /// <summary><see cref="Retire"/> for all of them. Each is told before the
    /// first is waited for, so their steps end side by side.</summary>
    internal static void RetireAll(IReadOnlyCollection<UsbipEmulatedDevice> devices)
    {
        foreach (var device in devices) Volatile.Write(ref device._retired, true);
        foreach (var device in devices) device.Retire();
    }

    /// <summary>When the first of the attaches that have failed since one
    /// worked began, a Stopwatch timestamp, or 0. Used inside
    /// <see cref="UnlessRetired"/>.</summary>
    internal long FailsSince;

    // One thread at a time plugs the device in again. What asks for a plug-in
    // while one runs leaves its reason, and that thread looks once more
    // before it ends.
    private readonly object _plugInLock = new();
    private string? _plugInAsked;
    private bool _plugInRuns;

    /// <summary>Ask for a plug-in. True when no thread runs one, and the
    /// caller starts it.</summary>
    internal bool AskPlugIn(string why)
    {
        lock (_plugInLock)
        {
            _plugInAsked = why;
            if (_plugInRuns) return false;
            return _plugInRuns = true;
        }
    }

    /// <summary>The reason of the plug-in to run next, or null when nothing
    /// asked since the last one, which ends the run.</summary>
    internal string? NextPlugIn()
    {
        lock (_plugInLock)
        {
            string? why = _plugInAsked;
            _plugInAsked = null;
            if (why == null) _plugInRuns = false;
            return why;
        }
    }
}
