using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using HIDMaestro.Internal;

/// <summary>Two waits of a create, on a device the check gives: a USB/IP
/// device that a driver package binds as a composite, and the last step of a
/// UMDF2 create, which waits out an install that can still restart a HID
/// collection. No device is made.</summary>
internal static class CreateWaits
{
    const uint NonePending = 0x0, Pending = 0x102;
    const uint HasProblem = 0x400, Started = 0x8;

    /// <summary>One devnode at one moment.</summary>
    sealed record Dev(uint Status = Started, uint Problem = 0, string? Inf = "input.inf", bool Interface = true, bool Loaded = true, bool Filter = false)
    {
        public static Dev Failed(uint code, string? inf = "input.inf") => new(HasProblem, code, inf, false);
    }

    /// <summary>A machine whose tree and install queue the check gives, read
    /// at each look. It counts the looks at the queue and at the
    /// devices.</summary>
    sealed class Machine
    {
        public Func<string, string[]> Children = _ => Array.Empty<string>();
        public Func<string, Dev?> Node = _ => null;
        public Func<uint, uint> Queue = _ => NonePending;
        public string[] HidNodes = Array.Empty<string>();
        public string? Provider = "Contoso";
        public int QueueLooks, QueueWaits, Statuses;

        public T On<T>(Func<T> body)
        {
            var was = (DeviceOrchestrator.DevnodeStatus, DeviceOrchestrator.HidChildOf, DeviceOrchestrator.DriverHalf, DeviceOrchestrator.RemovalPending,
                       DeviceOrchestrator.ChildIdsOf, DeviceOrchestrator.HidInterfacePresent, DeviceOrchestrator.InfOf, DeviceOrchestrator.DriverProviderOf,
                       DeviceOrchestrator.LoadedFilters, DeviceOrchestrator.IsHidInterfaceNode, DeviceManager.InstallQueueHook);
            DeviceOrchestrator.DevnodeStatus = id => { Statuses++; return Node(id) is { } d ? (true, d.Status, d.Problem) : (false, 0u, 0u); };
            DeviceOrchestrator.HidChildOf = id => Children(id).FirstOrDefault();
            DeviceOrchestrator.DriverHalf = _ => (0, 0, null, 0);
            DeviceOrchestrator.RemovalPending = _ => false;
            DeviceOrchestrator.ChildIdsOf = id => Children(id).ToList();
            DeviceOrchestrator.HidInterfacePresent = id => Node(id)?.Interface == true;
            DeviceOrchestrator.InfOf = id => Node(id)?.Inf;
            DeviceOrchestrator.DriverProviderOf = _ => Provider;
            DeviceOrchestrator.LoadedFilters = id => Node(id) is { } d ? (d.Loaded, d.Filter) : (false, false);
            DeviceOrchestrator.IsHidInterfaceNode = id => HidNodes.Contains(id);
            DeviceManager.InstallQueueHook = ms =>
            {
                QueueLooks++;
                uint r = Queue(ms);
                if (ms > 0) { QueueWaits++; if (r == Pending) System.Threading.Thread.Sleep((int)Math.Min(ms, 20)); }
                return r;
            };
            try { return body(); }
            finally
            {
                (DeviceOrchestrator.DevnodeStatus, DeviceOrchestrator.HidChildOf, DeviceOrchestrator.DriverHalf, DeviceOrchestrator.RemovalPending,
                 DeviceOrchestrator.ChildIdsOf, DeviceOrchestrator.HidInterfacePresent, DeviceOrchestrator.InfOf, DeviceOrchestrator.DriverProviderOf,
                 DeviceOrchestrator.LoadedFilters, DeviceOrchestrator.IsHidInterfaceNode, DeviceManager.InstallQueueHook) = was;
            }
        }
    }

    // ── a USB/IP device bound as a composite ─────────────────────────────

    const string Usb = @"USB\VID_1234&PID_5678\HM0001";
    const string Lamp = @"USB\VID_1234&PID_5678&LAMPS\7&1&0&00", Hid0 = @"USB\VID_1234&PID_5678&MI_00\7&1&0&0000";
    const string Col1 = @"HID\VID_1234&PID_5678&MI_00\8&1&0&0000";

    /// <summary>The composite a package makes of a device with one HID
    /// interface: a node of the package's own first, then the interface's,
    /// with the collection below it.</summary>
    static Machine Composite(Func<Dev?> hidNode, Func<Dev?> collection, bool packageNodeFirst = true) => new()
    {
        HidNodes = new[] { Hid0 },
        Children = id => id == Usb ? (hidNode() == null ? new[] { Lamp } : packageNodeFirst ? new[] { Lamp, Hid0 } : new[] { Hid0, Lamp })
                       : id == Hid0 && collection() != null ? new[] { Col1 } : Array.Empty<string>(),
        Node = id => id switch { Usb => new Dev(Inf: "oem78.inf"), Lamp => new Dev(Inf: "oem78.inf"), Hid0 => hidNode(), Col1 => collection(), _ => null },
    };

    /// <summary>The derived device's start wait on the machine: what it
    /// threw, and how long it took.</summary>
    static (Exception? Error, long Ms) StartOn(Machine m, Func<bool>? settling = null) => m.On(() =>
    {
        var sw = Stopwatch.StartNew();
        try { DeviceOrchestrator.AwaitUsbipStart(Usb, 0, 3, 1, () => true, settling ?? (() => false)); return ((Exception?)null, sw.ElapsedMilliseconds); }
        catch (Exception e) { return (e, sw.ElapsedMilliseconds); }
    });

    static bool Names(Exception? e, string failed, uint code) => e is InvalidOperationException
        && e.Message.Contains($"{failed} failed its start, problem code {code}.", StringComparison.Ordinal)
        && e.Message.Contains("oem78.inf from Contoso", StringComparison.Ordinal)
        && e.Message.Contains("Update or uninstall the program that installed that package, then create the controller again.", StringComparison.Ordinal);

    public static void Composites(Checks c)
    {
        foreach (bool first in new[] { true, false })
            c.Run($"a composite whose HID interface failed its start, listed {(first ? "after" : "before")} the package's own node, fails the create and names the package", () =>
            {
                var (e, ms) = StartOn(Composite(() => Dev.Failed(10), () => null, first));
                return (Names(e, Hid0, 10), $"{ms} ms: {e?.Message ?? "no error"}");
            });
        c.Run("so does one whose HID interface arrives after the package's own node and then fails", () =>
        {
            var sw = Stopwatch.StartNew();
            var (e, ms) = StartOn(Composite(() => sw.ElapsedMilliseconds < 200 ? null : Dev.Failed(10), () => null));
            return (Names(e, Hid0, 10), $"{ms} ms: {e?.Message ?? "no error"}");
        });
        // The control: the same failure on a node that is not the device's own
        // ends the create as every such failure did before, with no error.
        c.Run("a failed node that is no HID interface is the package's own, and the create goes on without an error", () =>
        {
            var m = Composite(() => Dev.Failed(10), () => null);
            m.HidNodes = Array.Empty<string>();
            var (e, ms) = StartOn(m);
            bool named = DeviceOrchestrator.IsHidInterfaceNode(Lamp);
            return (e == null && !named, $"{ms} ms: {e?.Message ?? "no error"}");
        });
        c.Run("a composite that works creates, with the package's own node failed or started", () =>
        {
            var well = Composite(() => new Dev(), () => new Dev());
            var lampDown = Composite(() => new Dev(), () => new Dev());
            var nodes = lampDown.Node;
            lampDown.Node = id => id == Lamp ? Dev.Failed(10, "oem78.inf") : nodes(id);
            var (e1, ms1) = StartOn(well);
            var (e2, ms2) = StartOn(lampDown);
            return (e1 == null && e2 == null, $"{ms1} and {ms2} ms: {(e1 ?? e2)?.Message ?? "no error"}");
        });
        c.Run("a HID interface that takes 3 s to start is slow, not failed", () =>
        {
            var sw = Stopwatch.StartNew();
            bool up() => sw.ElapsedMilliseconds >= 3000;
            var (e, ms) = StartOn(Composite(() => up() ? new Dev() : new Dev(Status: 0), () => up() ? new Dev() : null));
            return (e == null && ms >= 3000, $"{ms} ms: {e?.Message ?? "no error"}");
        });
        c.Run("a HID interface that shows a failed start while an install is pending, then starts, creates", () =>
        {
            var sw = Stopwatch.StartNew();
            bool up() => sw.ElapsedMilliseconds >= 700;
            var m = Composite(() => up() ? new Dev() : Dev.Failed(10), () => up() ? new Dev() : null);
            m.Queue = _ => up() ? NonePending : Pending;
            var (e, ms) = StartOn(m);
            return (e == null && ms >= 700, $"{ms} ms: {e?.Message ?? "no error"}");
        });
        c.Run("nor is a start the device refused itself a failure while it settles", () =>
        {
            var sw = Stopwatch.StartNew();
            bool up() => sw.ElapsedMilliseconds >= 400;
            var (e, ms) = StartOn(Composite(() => up() ? new Dev() : Dev.Failed(10), () => up() ? new Dev() : null), () => !up());
            return (e == null, $"{ms} ms: {e?.Message ?? "no error"}");
        });
        c.Run("a collection that fails under a composite names the package, and one under Windows' own driver does not", () =>
        {
            var (bound, _) = StartOn(Composite(() => new Dev(), () => Dev.Failed(10)));
            var direct = new Machine
            {
                Children = id => id == Usb ? new[] { Col1 } : Array.Empty<string>(),
                Node = id => id == Usb ? new Dev() : id == Col1 ? Dev.Failed(10) : null,
            };
            var (own, _) = StartOn(direct);
            return (Names(bound, Col1, 10) && own?.Message == $"The device {Col1} failed its start, problem code 10.", $"{bound?.Message} | {own?.Message}");
        });
        c.Run("a package of HIDMaestro's own is not blamed", () =>
        {
            var m = Composite(() => Dev.Failed(10), () => null);
            m.Provider = "HIDMaestro";
            var (e, _) = StartOn(m);
            return (e?.Message == $"The device {Hid0} failed its start, problem code 10.", e?.Message ?? "no error");
        });
    }

    // ── the last step of a UMDF2 create ──────────────────────────────────

    const string Parent = @"SWD\HM\HM_0001", A = @"HID\HM&COL01\1", B = @"HID\HM&COL02\1";

    static Machine Two(Func<Dev?> second, Func<uint, uint> queue) => new()
    {
        Children = id => id == Parent ? new[] { A, B } : Array.Empty<string>(),
        Node = id => id == A ? new Dev() : id == B ? second() : null,
        Queue = queue,
    };

    static long Last(Machine m) => m.On(() =>
    {
        var sw = Stopwatch.StartNew();
        DeviceOrchestrator.AwaitPendingRestarts(Parent);
        return sw.ElapsedMilliseconds;
    });

    public static void Restarts(Checks c)
    {
        c.Run("with no install pending and each collection configured, the last step asks the queue once and waits for nothing", () =>
        {
            var up = Two(() => new Dev(), _ => NonePending);
            var starting = Two(() => new Dev(Status: 0, Interface: false), _ => NonePending);
            var failed = Two(() => Dev.Failed(28, null), _ => NonePending);
            long ms = Last(up) + Last(starting) + Last(failed);
            return (new[] { up, starting, failed }.All(m => m.QueueLooks == 1 && m.QueueWaits == 0), $"{up.QueueLooks}, {starting.QueueLooks} and {failed.QueueLooks} look(s), {ms} ms");
        });
        // The order and the proportions of the install measured on
        // 2026-12-27: raw, its INF recorded, down for longer than the hold,
        // started, the install over.
        c.Run("a second collection that an install takes down for longer than the hold and starts again is waited out", () =>
        {
            var sw = Stopwatch.StartNew();
            long t() => sw.ElapsedMilliseconds;
            var m = Two(() => t() < 150 ? new Dev(Inf: null) : t() < 170 ? new Dev(Inf: "oem49.inf") : t() < 3600 ? new Dev(Status: 0, Inf: "oem49.inf", Interface: false)
                            : new Dev(Inf: "oem49.inf"), _ => t() < 3700 ? Pending : NonePending);
            long ms = Last(m);
            return (t() >= 3600, $"returned at {t()} ms, after {ms} ms");
        });
        c.Run("so is one whose install is not yet in the queue at the first look", () =>
        {
            var sw = Stopwatch.StartNew();
            long t() => sw.ElapsedMilliseconds;
            var m = Two(() => t() < 40 ? new Dev(Status: 0, Inf: null, Interface: false) : t() < 200 ? new Dev(Inf: null) : t() < 600 ? new Dev(Status: 0, Inf: "oem49.inf", Interface: false)
                            : new Dev(Inf: "oem49.inf"), _ => t() is >= 60 and < 650 ? Pending : NonePending);
            long ms = Last(m);
            return (t() >= 600, $"returned at {t()} ms, after {ms} ms");
        });
        c.Run("with another device's install pending the whole time, a collection seen raw is taken once it was down and is back", () =>
        {
            var sw = Stopwatch.StartNew();
            long t() => sw.ElapsedMilliseconds;
            var m = Two(() => t() < 150 ? new Dev(Inf: null) : t() < 350 ? new Dev(Inf: "oem49.inf") : t() < 700 ? new Dev(Status: 0, Inf: "oem49.inf", Interface: false)
                            : new Dev(Inf: "oem49.inf"), _ => Pending);
            long ms = Last(m);
            return (t() is >= 700 and < 3300, $"returned at {t()} ms, after {ms} ms");
        });
        c.Run("another device's install costs a device with every collection settled two looks", () =>
        {
            var m = Two(() => new Dev(), _ => Pending);
            long ms = Last(m);
            // The first question, then two looks of one wait and one question each, and the log's.
            return (m.QueueWaits == 2, $"{m.QueueWaits} waits on the queue, {ms} ms");
        });
        c.Run("a second collection whose start failed holds nothing up and throws nothing", () =>
        {
            var m = Two(() => Dev.Failed(10), _ => Pending);
            long ms = Last(m);
            return (m.QueueWaits == 2, $"{m.QueueWaits} waits on the queue, {ms} ms");
        });
    }
}
