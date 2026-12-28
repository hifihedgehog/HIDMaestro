// A removal while another program holds a HID child open, run through
// DeviceManager.RemoveDevice's own order with no device: the full cleanup's
// fast removal (CM_Disable_DevNode, then CM_Uninstall_DevNode) and the
// removal by SetupDiRemoveDevice that the sweeps and a create make. On the
// Celeron on 2026-10-25 the full cleanup's disable of a held DualShock 4's
// HID child was refused (Kernel-PnP 225), and its CM_Uninstall_DevNode
// deleted the child's record 18 ms later (Kernel-PnP 420) while the holder
// still held it: the same holder refused the parent's disable 5.5 s after.
// Learn's order for CM_Uninstall_DevNode removes a present device with
// CM_Query_And_Remove_SubTree first. A refused SetupDiRemoveDevice deleted a
// held child's Driver and Service on 2026-10-19, and every later child of
// that identity stopped with problem 19.
//
// The rule the checks hold every removal to: no call that deletes a record
// (SetupDiRemoveDevice, CM_Uninstall_DevNode, pnputil /remove-device, devcon
// remove) reaches a devnode that is in the tree and started. The removal
// query comes first. When a program refuses it, the device and its records
// stay, unless the driver has failed its device and Windows has taken it
// down by surprise removal, which no handle can refuse.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using HIDMaestro;
using HIDMaestro.Internal;
using Microsoft.Win32.SafeHandles;

internal static class HeldRemoval
{
    internal const string Parent = @"ROOT\HIDCLASS\PNP_NOTIFY_CHECK_HELD";
    const string Child = @"HID\HIDCLASS\1&5e1d&0&0000";
    const uint CR_SUCCESS = 0x00, CR_NO_SUCH_DEVINST = 0x0D;
    const uint CM_LOCATE_DEVNODE_NORMAL = 0x0, CM_LOCATE_DEVNODE_CANCELREMOVE = 0x2;

    /// <summary>A devnode as the checks see it. Failed: in the tree while
    /// Windows removes it after its driver failed it, as a parent whose
    /// children a holder keeps stays (DN_WILL_BE_REMOVED).</summary>
    internal sealed class Node
    {
        public bool InTree = true, Started = true, Record = true, Failed;
        public override string ToString() =>
            (InTree ? Failed ? "failed by its driver" : Started ? "started" : "in the tree, not started" : "out of the tree")
            + (Record ? ", record kept" : ", record gone");
    }

    /// <summary>A ROOT parent and its HID child, and a holder that may keep
    /// the child open with no device notification, as Steam keeps a Sony
    /// pad's. Each hooked call is logged in order, and so is every record
    /// deletion made on a devnode in the tree that is not down.</summary>
    internal sealed class Machine
    {
        public readonly Dictionary<string, Node> Nodes = new(StringComparer.OrdinalIgnoreCase)
        {
            [Parent] = new Node(),
            [Child] = new Node(),
        };
        public readonly List<string> Calls = new();
        public readonly List<string> Violations = new();
        public readonly List<string> Lines = new();
        public int CancelLocates;
        public bool Holder;
        /// <summary>The query fails although the subtree leaves the tree, as
        /// one whose devnode left between the locate and the call.</summary>
        public bool QueryFailsAnyway;
        /// <summary>What the removal added to DeviceManager.RemovalsLeftHere,
        /// the count a dispose keeps its lease on.</summary>
        public long Left;
        /// <summary>What it added to DeviceManager.RemovalsNotGone, the count
        /// of removal tests that ended not gone, which S77 reads.</summary>
        public long NotGone;
        /// <summary>The parent's life: a new devnode under the same id, or a
        /// change of its state, which a remembered refusal reads.</summary>
        public int Life;
        /// <summary>Another program's removal query of the parent's subtree is
        /// under way, as Device Manager's disable makes one: DN_STARTED is
        /// clear on every devnode it covers while it runs (ReactOS
        /// PiIsDevNodeStarted counts DeviceNodeQueryRemoved as not started).
        /// The holder refuses it, so the devnodes come back started, and a
        /// query of the removal's own made meanwhile is refused too.</summary>
        public bool OutsideQuery;
        /// <summary>The holder lets go once it has refused this many removal
        /// queries, 0 for never.</summary>
        public int LetGoAfter;
        /// <summary>Windows gives a parent whose driver failed it neither
        /// DN_WILL_BE_REMOVED nor a problem while a holder keeps its child, as
        /// build 26200.9974 does (2026-12-26). In October 2026 it flagged
        /// it.</summary>
        public bool Unflagged;
        /// <summary>The removal queries the holder has refused.</summary>
        public int Refusals;
        /// <summary>The clock each removal query is timed on, and each
        /// query's time, its thread and whether that thread held the PnP
        /// lock's in-process gate, which every take of the lock enters.</summary>
        public Func<long>? Clock;
        public readonly List<(long At, int Thread, bool Locked)> Queries = new();
        /// <summary>Each call that deleted a record: its thread and whether
        /// that thread held the gate.</summary>
        public readonly List<(int Thread, bool Locked)> Deletes = new();
        /// <summary>Runs inside each removal query, before its answer, and
        /// inside each call that deletes a record, before it does.</summary>
        public Action? DuringQuery, DuringDelete;
        readonly Dictionary<string, List<Action>> _removed = new(StringComparer.OrdinalIgnoreCase);
        // A driver's failure can come from another thread (Fail).
        readonly object _gate = new();

        public Machine(bool holder) => Holder = holder;

        public IReadOnlyList<string> ChildrenOf(string id) =>
            string.Equals(id, Parent, StringComparison.OrdinalIgnoreCase) ? new[] { Child } : Array.Empty<string>();

        public bool IsStarted(string id)
        {
            lock (_gate) return Nodes.TryGetValue(id, out var n) && n.InTree && n.Started;
        }

        /// <summary>Out of the tree, or in it while Windows removes it after
        /// its driver failed it.</summary>
        public bool IsDown(string id)
        {
            lock (_gate) return !Nodes.TryGetValue(id, out var n) || !n.InTree || n.Failed;
        }

        /// <summary>What Windows' own status says of it: down as
        /// <see cref="IsDown"/>, unless this Windows sets no flag
        /// (<see cref="Unflagged"/>).</summary>
        public bool SaysDown(string id)
        {
            lock (_gate) return !Nodes.TryGetValue(id, out var n) || !n.InTree || (n.Failed && !Unflagged);
        }

        static long s_arrivals;
        readonly long _arrived = Interlocked.Add(ref s_arrivals, 1000);
        /// <summary>Whether the devnode is started and when this life of it
        /// arrived, null out of the tree. No two machines and no two lives
        /// share a time.</summary>
        public (bool Started, long Arrived)? LifeOf(string id)
        {
            lock (_gate)
                return Nodes.TryGetValue(id, out var n) && n.InTree ? (n.Started, _arrived + Life) : null;
        }

        /// <summary>The devnode's state as DevnodeState reads it, null out of
        /// the tree.</summary>
        public string? StateOf(string id)
        {
            lock (_gate)
                return Nodes.TryGetValue(id, out var n) && n.InTree ? $"{n.Started}/{n.Failed}/{Life}" : null;
        }

        public uint Locate(string id, uint flags)
        {
            lock (_gate)
            {
                if ((flags & CM_LOCATE_DEVNODE_CANCELREMOVE) != 0) CancelLocates++;
                if (!Nodes.TryGetValue(id, out var n)) return CR_NO_SUCH_DEVINST;
                bool found = flags == CM_LOCATE_DEVNODE_NORMAL ? n.InTree : n.InTree || n.Record;
                return found ? CR_SUCCESS : CR_NO_SUCH_DEVINST;
            }
        }

        /// <summary>A REMOVED registration, delivered when the devnode leaves
        /// the tree, as CM_Register_Notification delivers it.</summary>
        public IDisposable? Register(string id, Action onRemoved)
        {
            if (!_removed.TryGetValue(id, out var list)) _removed[id] = list = new List<Action>();
            list.Add(onRemoved);
            return new Registration(() => list.Remove(onRemoved));
        }

        sealed class Registration : IDisposable
        {
            readonly Action _end;
            public Registration(Action end) => _end = end;
            public void Dispose() => _end();
        }

        void Leave(string id)
        {
            var n = Nodes[id];
            if (!n.InTree) return;
            n.InTree = false;
            n.Started = false;
            if (_removed.TryGetValue(id, out var list))
                foreach (var a in list.ToArray()) a();
        }

        IEnumerable<string> Below(string id) => ChildrenOf(id).SelectMany(c => Below(c).Append(c));

        /// <summary>CM_Query_And_Remove_SubTreeW: the holder refuses while it
        /// holds a started child in the subtree, and a refusal changes
        /// nothing. Otherwise the subtree leaves the tree, children first,
        /// and the records stay.</summary>
        public bool Query(string id)
        {
            Calls.Add($"query {id}");
            Queries.Add((Clock?.Invoke() ?? 0, Environment.CurrentManagedThreadId, DeviceManager.PnpGateHeldHere));
            DuringQuery?.Invoke();
            var subtree = Below(id).Append(id).ToList();
            if (OutsideQuery)
            {
                OutsideQuery = false;
                foreach (string x in subtree) Nodes[x].Started = Nodes[x].InTree;
                return false;
            }
            if (Holder && subtree.Exists(x => string.Equals(x, Child, StringComparison.OrdinalIgnoreCase)) && IsStarted(Child))
            {
                if (++Refusals == LetGoAfter) Holder = false;
                return false;
            }
            foreach (string x in subtree) Leave(x);
            return !QueryFailsAnyway;
        }

        /// <summary>SetupDiRemoveDevice or CM_Uninstall_DevNode. A devnode in
        /// the tree that is not down is a breach of the rule, and it leaves the
        /// tree with its record gone, as the Celeron's CM_Uninstall_DevNode
        /// left the child.</summary>
        public bool Delete(string kind, string id)
        {
            Calls.Add($"{kind} {id}");
            Deletes.Add((Environment.CurrentManagedThreadId, DeviceManager.PnpGateHeldHere));
            DuringDelete?.Invoke();
            if (!Nodes.TryGetValue(id, out var n)) return true;
            if (!IsDown(id)) Violations.Add($"{kind} {id} while it was in the tree and not down ({n})");
            Leave(id);
            n.Record = false;
            return true;
        }

        /// <summary>How many closes fail before one works, as when hmswd.exe
        /// is stopped at its bound before its close. The device stays
        /// then.</summary>
        public int CloseFails;
        internal const int CloseHr = unchecked((int)0x80070102);
        /// <summary>Each close's time on <see cref="Clock"/>, its thread and
        /// whether that thread held the gate.</summary>
        public readonly List<(long At, int Thread, bool Locked)> Closes = new();

        /// <summary>SwDeviceClose on a software device: Windows removes it by
        /// surprise removal, held or not, and keeps its record.</summary>
        public int Close(string id)
        {
            Calls.Add($"close {id}");
            Closes.Add((Clock?.Invoke() ?? 0, Environment.CurrentManagedThreadId, DeviceManager.PnpGateHeldHere));
            if (CloseFails > 0)
            {
                CloseFails--;
                return CloseHr;
            }
            if (Nodes.ContainsKey(id)) Leave(id);
            return 0;
        }

        public void Fallbacks(string id)
        {
            Calls.Add($"fallbacks {id}");
            if (!IsDown(id)) Violations.Add($"pnputil and devcon on {id} while it was in the tree and not down");
        }

        /// <summary>The driver fails its device on request: Windows takes
        /// the children out of the tree by surprise removal, held or not, and
        /// the parent stays in it, failed and no longer started
        /// (DN_WILL_BE_REMOVED), until the last handle closes.</summary>
        public bool Fail(string id)
        {
            lock (_gate)
            {
                Calls.Add($"fail {id}");
                foreach (string x in Below(id)) Leave(x);
                Nodes[id].Started = false;
                Nodes[id].Failed = true;
                return true;
            }
        }
    }

    sealed class StandInLock : IDisposable
    {
        public void Dispose() { }
    }

    /// <summary>Runs <paramref name="act"/> with every PnP call the SDK
    /// makes answered by <paramref name="m"/>.</summary>
    internal static T Hooked<T>(Machine m, Func<T> act)
    {
        DeviceManager.LocateHook = m.Locate;
        DeviceManager.RemovedHook = m.Register;
        DeviceManager.PnpLockHook = () => new StandInLock();
        DeviceOrchestrator.DiagTap = line => { lock (m.Lines) m.Lines.Add(line); };
        DeviceManager.RemovalCallsHook = new DeviceManager.RemovalCalls
        {
            Children = m.ChildrenOf,
            Remove = x => m.Delete("remove", x),
            Uninstall = x => m.Delete("uninstall", x),
            Close = m.Close,
            Fallbacks = m.Fallbacks,
            Query = m.Query,
            Down = m.SaysDown,
            Life = m.LifeOf,
            State = m.StateOf,
        };
        try { return act(); }
        finally
        {
            DeviceManager.RemovalCallsHook = null;
            DeviceManager.LocateHook = null;
            DeviceManager.RemovedHook = null;
            DeviceManager.PnpLockHook = null;
            DeviceOrchestrator.DiagTap = null;
        }
    }

    /// <summary>DeviceManager.RemoveDevice on <paramref name="id"/> with
    /// the fallbacks forced, as the full cleanup and the sweeps call it, and
    /// <paramref name="fail"/> standing for the request that the driver fail
    /// its device.</summary>
    static (bool Removed, long Ms) Remove(Machine m, string id, bool fast, Func<bool>? fail = null) =>
        Hooked(m, () =>
        {
            long left = DeviceManager.RemovalsLeftHere, notGone = DeviceManager.RemovalsNotGone;
            var sw = Stopwatch.StartNew();
            bool removed = DeviceManager.RemoveDevice(id, timeoutMs: 2000, fast: fast, forceFallbacks: true, failDevice: fail);
            long ms = sw.ElapsedMilliseconds;
            m.Left = DeviceManager.RemovalsLeftHere - left;
            m.NotGone = DeviceManager.RemovalsNotGone - notGone;
            return (removed, ms);
        });

    static string Describe(Machine m, (bool Removed, long Ms) r) =>
        $"calls [{string.Join(", ", m.Calls)}], " +
        (m.Violations.Count == 0 ? "no record deleted while in the tree and not down" : string.Join("; ", m.Violations)) +
        $", removed {r.Removed} in {r.Ms} ms, child {m.Nodes[Child]}, parent {m.Nodes[Parent]}, {m.Left} left";

    static bool Kept(Node n) => n.InTree && n.Started && n.Record;

    internal static void Run(Action<string, bool, string> check)
    {
        int cancels = 0;
        // Each removal, and what it must add to RemovalsLeftHere.
        var tally = new List<(string Name, Machine M, long Want)>();
        foreach (bool fast in new[] { true, false })
        {
            string kind = fast ? "fast removal (the full cleanup's)" : "SetupDiRemoveDevice removal (the sweeps' and a create's)";
            string delete = fast ? "uninstall" : "remove";

            // The Celeron's shape: the holder keeps the child open and
            // refuses the removal query.
            var held = new Machine(holder: true);
            var r1 = Remove(held, Parent, fast);
            check($"{kind}: a program holds the HID child and refuses the removal query -> no record deleted while started, no pnputil or devcon, the device and both records left, RemoveDevice false",
                  held.Violations.Count == 0 && held.Calls.All(c => c.StartsWith("query ", StringComparison.Ordinal)) && !r1.Removed
                  && Kept(held.Nodes[Parent]) && Kept(held.Nodes[Child]),
                  Describe(held, r1));
            tally.Add(($"{(fast ? "fast" : "SetupDiRemoveDevice")}, refused", held, 1));

            // No holder: the query takes the subtree out, and the records go
            // after it, child first.
            var free = new Machine(holder: false);
            var r2 = Remove(free, Parent, fast);
            check($"{kind}, no holder: the removal query takes the parent and its child out of the tree, then the child's record goes and the parent's, none while started",
                  free.Violations.Count == 0 && r2.Removed
                  && free.Calls.SequenceEqual(new[] { $"query {Parent}", $"{delete} {Child}", $"{delete} {Parent}" })
                  && !free.Nodes[Parent].Record && !free.Nodes[Child].Record,
                  Describe(free, r2));
            tally.Add(($"{(fast ? "fast" : "SetupDiRemoveDevice")}, no holder", free, 0));

            // What a dispose leaves once its driver failed the device: the
            // child taken down by surprise removal and still held, the parent
            // in the tree and no longer started (DN_WILL_BE_REMOVED). Its
            // records go as they did before, with no query.
            var failed = new Machine(holder: true);
            failed.Nodes[Child].InTree = false;
            failed.Nodes[Child].Started = false;
            failed.Nodes[Parent].Started = false;
            failed.Nodes[Parent].Failed = true;
            var r3 = Remove(failed, Parent, fast);
            check($"{kind}: a parent whose driver failed it, its child taken down by surprise removal and still held -> no query, the child's record and the parent's go, removed",
                  failed.Violations.Count == 0 && r3.Removed
                  && failed.Calls.SequenceEqual(new[] { $"{delete} {Child}", $"{delete} {Parent}" }),
                  Describe(failed, r3));
            tally.Add(($"{(fast ? "fast" : "SetupDiRemoveDevice")}, failed parent", failed, 0));

            // Another program's removal query of the subtree is in flight, and
            // the holder will refuse it. Neither devnode is started while it
            // runs, and neither is down: the removal asks its own query, which
            // is refused as well, and every record stays.
            var outside = new Machine(holder: true) { OutsideQuery = true };
            outside.Nodes[Parent].Started = false;
            outside.Nodes[Child].Started = false;
            var rq = Remove(outside, Parent, fast);
            check($"{kind}: another program's removal query in flight, which the holder refuses, has cleared DN_STARTED -> the removal makes its own query, no record deleted, the device and both records left, RemoveDevice false",
                  outside.Violations.Count == 0 && outside.Calls.SequenceEqual(new[] { $"query {Parent}" }) && !rq.Removed
                  && Kept(outside.Nodes[Parent]) && Kept(outside.Nodes[Child]),
                  Describe(outside, rq));
            tally.Add(($"{(fast ? "fast" : "SetupDiRemoveDevice")}, a query in flight", outside, 1));
            cancels += outside.CancelLocates;

            cancels += held.CancelLocates + free.CancelLocates + failed.CancelLocates;
        }

        // A HID child removed on its own, as a dispose removes each child it
        // captured and the full cleanup a HID child whose parent is gone.
        var child = new Machine(holder: true);
        var r4 = Remove(child, Child, fast: true);
        check("a HID child removed on its own while a program holds it: the removal query refused -> its record left, RemoveDevice false",
              child.Violations.Count == 0 && child.Calls.SequenceEqual(new[] { $"query {Child}" }) && !r4.Removed && Kept(child.Nodes[Child]),
              Describe(child, r4));
        cancels += child.CancelLocates;
        tally.Add(("HID child, refused", child, 1));

        // A query that fails although the device left anyway refused
        // nothing: the records go.
        var gone = new Machine(holder: false) { QueryFailsAnyway = true };
        var r7 = Remove(gone, Parent, fast: true);
        check("a removal query that fails while the device leaves anyway, as one whose devnode left between the locate and the call -> the records go, removed",
              gone.Violations.Count == 0 && r7.Removed
              && gone.Calls.SequenceEqual(new[] { $"query {Parent}", $"uninstall {Child}", $"uninstall {Parent}" }),
              Describe(gone, r7));
        cancels += gone.CancelLocates;
        tally.Add(("query failed, device gone", gone, 0));

        // The holder refuses, and the caller can ask the driver to fail its
        // device, as the full cleanup and the sweeps can: the child goes by
        // surprise removal, the parent stays in the tree no longer started,
        // and the records go after that.
        foreach (bool fast in new[] { true, false })
        {
            string kind = fast ? "fast removal (the full cleanup's)" : "SetupDiRemoveDevice removal (the sweeps')";
            string delete = fast ? "uninstall" : "remove";
            var m = new Machine(holder: true);
            var r = Remove(m, Parent, fast, () => m.Fail(Parent));
            check($"{kind}: the holder refuses the query and the driver fails its device on request -> the child goes by surprise removal, then its record and the parent's, none while started, removed",
                  m.Violations.Count == 0 && r.Removed
                  && m.Calls.SequenceEqual(new[] { $"query {Parent}", $"fail {Parent}", $"{delete} {Child}", $"{delete} {Parent}" })
                  && !m.Nodes[Parent].Record && !m.Nodes[Child].Record,
                  Describe(m, r));
            cancels += m.CancelLocates;
            tally.Add(($"{(fast ? "fast" : "SetupDiRemoveDevice")}, failed on request", m, 0));
        }

        // The same where Windows flags nothing on the parent its driver
        // failed: out of the tree goes only the held child, and the parent
        // stays, not started, with neither DN_WILL_BE_REMOVED nor a problem.
        // Until 2.4.4 the removal waited its 5 s for the flag and left the
        // device and its record, and a dispose of a held controller took 10 s.
        foreach (bool fast in new[] { true, false })
        {
            string kind = fast ? "fast removal (the full cleanup's)" : "SetupDiRemoveDevice removal (the sweeps')";
            string delete = fast ? "uninstall" : "remove";
            var m = new Machine(holder: true) { Unflagged = true };
            var r = Remove(m, Parent, fast, () => m.Fail(Parent));
            check($"{kind}: the driver fails its device on request and Windows flags nothing on it -> down once the child has left the tree and the device is not started, both records go, removed",
                  m.Violations.Count == 0 && r.Removed
                  && m.Calls.SequenceEqual(new[] { $"query {Parent}", $"fail {Parent}", $"{delete} {Child}", $"{delete} {Parent}" })
                  && !m.Nodes[Parent].Record && !m.Nodes[Child].Record,
                  Describe(m, r));
            cancels += m.CancelLocates;
            tally.Add(($"{(fast ? "fast" : "SetupDiRemoveDevice")}, failed on request with no flag", m, 0));

            // A dispose asks the driver and waits itself, and its removal is a
            // call of its own after that. A later life under the same id is
            // not down: its removal asks first.
            var own = new Machine(holder: true) { Unflagged = true };
            bool waited = Hooked(own, () => { own.Fail(Parent); return DeviceManager.WaitSurpriseRemoval(Parent, new[] { Child }, 2000); });
            var rd = Remove(own, Parent, fast);
            bool disposed = waited && own.Violations.Count == 0 && rd.Removed
                            && own.Calls.SequenceEqual(new[] { $"fail {Parent}", $"{delete} {Child}", $"{delete} {Parent}" });
            string first = Describe(own, rd);
            own.Life++;
            own.Calls.Clear();
            own.OutsideQuery = true;
            foreach (string id in new[] { Parent, Child }) (own.Nodes[id].InTree, own.Nodes[id].Started, own.Nodes[id].Record, own.Nodes[id].Failed) = (true, false, true, false);
            var rl = Remove(own, Parent, fast);
            check($"{kind} after a dispose's own request and wait, with no flag -> no query, both records go. The next life of the id, not started while another program's query runs -> asked first, and its refusal leaves both records",
                  disposed && own.Violations.Count == 0 && !rl.Removed && own.Calls.SequenceEqual(new[] { $"query {Parent}" })
                  && Kept(own.Nodes[Parent]) && Kept(own.Nodes[Child]),
                  $"{first}; the next life: {Describe(own, rl)}");
            cancels += own.CancelLocates;
        }

        // The driver answers, the parent stops, and the child is still in the
        // tree when the wait ends, as while a query is under way.
        var halfway = new Machine(holder: true) { Unflagged = true };
        bool halfDown = Hooked(halfway, () =>
        {
            halfway.Nodes[Parent].Started = false;
            return DeviceManager.WaitSurpriseRemoval(Parent, new[] { Child }, 300);
        });
        check("WaitSurpriseRemoval: a parent not started while its child is still in the tree -> not down when the 300 ms bound ends", !halfDown, $"down {halfDown}");

        // The driver answers, and Windows leaves the device started.
        var stuck = new Machine(holder: true);
        var r5 = Remove(stuck, Parent, fast: true, () => { stuck.Calls.Add($"fail {Parent}"); return true; });
        int bound = DeviceManager.SurpriseRemovalWaitMs;
        check($"the driver answers but the device stays started -> no record deleted, the device and its records left when the {bound} ms wait ends, RemoveDevice false",
              stuck.Violations.Count == 0 && !r5.Removed && stuck.Calls.SequenceEqual(new[] { $"query {Parent}", $"fail {Parent}" })
              && r5.Ms >= bound - TimerSlack && Kept(stuck.Nodes[Parent]) && Kept(stuck.Nodes[Child]),
              Describe(stuck, r5));

        // No answer: a driver before protocol 5, or no worker listening.
        var silent = new Machine(holder: true);
        var r6 = Remove(silent, Parent, fast: true, () => { silent.Calls.Add($"fail {Parent}"); return false; });
        check("the driver does not answer -> no record deleted, the device and its records left with no wait for it to go down, RemoveDevice false",
              silent.Violations.Count == 0 && !r6.Removed && silent.Calls.SequenceEqual(new[] { $"query {Parent}", $"fail {Parent}" })
              && Kept(silent.Nodes[Parent]) && Kept(silent.Nodes[Child]),
              Describe(silent, r6));
        cancels += stuck.CancelLocates + silent.CancelLocates;
        tally.Add(("stays started after the answer", stuck, 1));
        tally.Add(("no answer", silent, 1));
        check("a removal that leaves a device counts once on RemovalsLeftHere, which a dispose keeps its lease on, and one that removes it counts nothing",
              tally.TrueForAll(t => t.M.Left == t.Want), string.Join(", ", tally.Select(t => $"{t.Name} {t.M.Left}")));
        check("a removal that leaves a device ends its parent's removal test not gone, once, which S77 counts (RemovalsNotGone), and one that removes it ends none so",
              tally.TrueForAll(t => t.M.NotGone == t.Want), string.Join(", ", tally.Select(t => $"{t.Name} {t.M.NotGone}")));

        // The wait itself: done once every child is out of the tree and the
        // parent no longer started, and not before.
        var late = new Machine(holder: true);
        var lateWait = Hooked(late, () =>
        {
            var failer = Offline.Critical(() => { Thread.Sleep(150); late.Fail(Parent); });
            failer.Start();
            var sw = Stopwatch.StartNew();
            bool down = DeviceManager.WaitSurpriseRemoval(Parent, new[] { Child }, 2000);
            return (down, sw.ElapsedMilliseconds);
        });
        var never = new Machine(holder: true);
        var neverWait = Hooked(never, () =>
        {
            var sw = Stopwatch.StartNew();
            bool down = DeviceManager.WaitSurpriseRemoval(Parent, new[] { Child }, 300);
            return (down, sw.ElapsedMilliseconds);
        });
        check("WaitSurpriseRemoval: the device taken down at 150 ms -> done, not before; a device that stays -> not done when its 300 ms bound ends",
              lateWait.down && lateWait.Item2 >= 150 - TimerSlack
              && !neverWait.down && neverWait.Item2 >= 300 - TimerSlack,
              $"down {lateWait.down} at {lateWait.Item2} ms; {neverWait.down} at {neverWait.Item2} ms");

        check("no CM_LOCATE_DEVNODE_CANCELREMOVE locate in the held removals", cancels == 0, $"{cancels}");

        LeaseChecks(check);
        OnIndexChecks(check);
        LeftoverChecks(check);
        SoftwareDeviceChecks(check);
        KeptLeaseChecks(check);
        LeftInPlaceChecks(check);
        FullRemovalEndChecks(check);
        HostWaitChecks(check);
        RequestChecks(check);
    }

    // ── What the full removal keeps of devices its walk left ──

    /// <summary>The full removal's end (DeviceOrchestrator.LeftInPlace) on a
    /// census taken after its walk, here built from devnodes and records of
    /// the check's own (OwnerCensus.Build, as coexist_check's OF13 builds
    /// one). A device left in place must stay findable by a later sweep once
    /// its holder lets go: its Device Parameters name its index, its dead
    /// owner's record names the device, and its driver host keeps serving
    /// it.</summary>
    static void LeftInPlaceChecks(Action<string, bool, string> check)
    {
        const string Left1 = @"ROOT\HIDCLASS\HM_FE0000000000A001";
        const string Left2 = @"ROOT\HIDCLASS\HM_FE0000000000A002";
        const string Removed = @"ROOT\HIDCLASS\HM_FE0000000000A003";
        var deadNaming = OwnerRecord("pnc-dead-a", live: false, "HM_FE0000000000A001");
        var deadOther = OwnerRecord("pnc-dead-b", live: false, "HM_FE0000000000A003");
        var live = OwnerRecord("pnc-live-c", live: true, "HM_FE0000000000A004");
        var records = new[] { deadNaming, deadOther, live };
        var left = new DeviceOrchestrator.LeftInPlace(Census(new[] { Left1, Left2 }, records));
        check("full removal, two devnodes its walk left in the tree (a dead program's, and one no record names) -> their Device Parameters stay, a removed devnode's go",
              left.KeepsDeviceParameters(Left1) && left.KeepsDeviceParameters(Left2) && !left.KeepsDeviceParameters(Removed),
              $"left {string.Join(", ", left.Devnodes)}; keeps {left.KeepsDeviceParameters(Left1)}, {left.KeepsDeviceParameters(Left2)}, removed one {left.KeepsDeviceParameters(Removed)}");
        check("full removal, devnodes left -> the dead record that names one stays, a dead record that names nothing present goes, a live record stays",
              left.KeepsRecord(deadNaming) && !left.KeepsRecord(deadOther) && left.KeepsRecord(live),
              $"{left.KeepsRecord(deadNaming)}, {left.KeepsRecord(deadOther)}, {left.KeepsRecord(live)}");
        check("full removal, devnodes left -> no driver host is waited for or stopped, and the interface entries of present devnodes stay",
              left.LeavesDriverHosts && left.KeepsPresentInterfaceEntries,
              $"hosts left {left.LeavesDriverHosts}, interface entries kept {left.KeepsPresentInterfaceEntries}");
        var none = new DeviceOrchestrator.LeftInPlace(Census(Array.Empty<string>(), records));
        check("full removal, nothing left -> every dead record goes, a live one stays, and the driver hosts are waited for and drained",
              !none.KeepsRecord(deadNaming) && !none.KeepsRecord(deadOther) && none.KeepsRecord(live) && !none.LeavesDriverHosts,
              $"{none.KeepsRecord(deadNaming)}, {none.KeepsRecord(deadOther)}, {none.KeepsRecord(live)}, hosts left {none.LeavesDriverHosts}");
    }

    /// <summary>DeviceOrchestrator.EndEverything, the full removal's end
    /// after its walk, on a census of <paramref name="present"/> devnodes
    /// and three records of the check's own: a dead program's that names a
    /// devnode the walk may leave, a dead program's that names one it
    /// removed, and a running program's. Returns each act in order: the
    /// Device Parameters of two instances, the interface entries, the shared
    /// keys, the wait for the driver hosts, the packages, the sections, the
    /// records and the drain.</summary>
    static List<string> EndOfFullRemoval(string[] present, bool preserveInstall, bool forUninstall, bool fastPath)
    {
        var records = new List<MachineClaims.OwnerRecord>
        {
            OwnerRecord("pnc-end-dead-a", live: false, "HM_FE0000000000A001"),
            OwnerRecord("pnc-end-dead-b", live: false, "HM_FE0000000000A003"),
            OwnerRecord("pnc-end-live-c", live: true, "HM_FE0000000000A004"),
        };
        var did = new List<string>();
        var calls = new DeviceOrchestrator.EverythingEndCalls
        {
            Census = () => Census(present, records.ToArray()),
            DeviceParameterOwners = () => new List<string> { @"ROOT\HIDCLASS\HM_FE0000000000A001", @"ROOT\HIDCLASS\HM_FE0000000000A003" },
            DeleteDeviceParameters = id => did.Add("Device Parameters " + id.Substring(id.LastIndexOf('\\') + 1)),
            RemoveInterfaceEntries = phantomOnly => did.Add(phantomOnly ? "phantoms' interface entries" : "every interface entry"),
            ReleaseSharedKeys = () => did.Add("shared keys"),
            FastPath = () => fastPath,
            WaitForHosts = () => did.Add("wait for hosts"),
            RemovePackages = () => did.Add("packages"),
            ReleaseSections = () => did.Add("sections"),
            Records = () => new List<MachineClaims.OwnerRecord>(records),
            DeleteRecord = id => did.Add("record " + id),
            DrainHosts = () => did.Add("drain hosts"),
        };
        DeviceOrchestrator.EndEverything(preserveInstall, forUninstall, calls, _ => { });
        return did;
    }

    /// <summary>How the full removal's end uses what its walk left
    /// (DeviceOrchestrator.LeftInPlace), and the uninstaller's: a device a
    /// program kept keeps its Device Parameters, the dead record that names
    /// it, its driver host and its driver package, since the package
    /// removal is pnputil's /delete-driver /uninstall /force, which takes the
    /// driver from a present device and leaves it in Code 14 until a
    /// restart. With nothing left, the hosts are waited for before the
    /// packages go and drained after.</summary>
    static void FullRemovalEndChecks(Action<string, bool, string> check)
    {
        string[] none = Array.Empty<string>();
        string[] heldOne = { @"ROOT\HIDCLASS\HM_FE0000000000A001" };
        string Acts(List<string> did) => string.Join(", ", did);

        var leftFull = EndOfFullRemoval(heldOne, preserveInstall: false, forUninstall: false, fastPath: false);
        check("full removal with the packages, a device its walk left in the tree -> its Device Parameters and the dead record naming it stay, no driver host is waited for or drained, and the packages stay, since their removal would force the driver off that device",
              leftFull.SequenceEqual(new[]
              {
                  "Device Parameters HM_FE0000000000A003", "phantoms' interface entries", "shared keys", "sections", "record pnc-end-dead-b",
              }),
              Acts(leftFull));

        var noneFull = EndOfFullRemoval(none, preserveInstall: false, forUninstall: false, fastPath: false);
        check("full removal with the packages, nothing left -> both Device Parameters and both dead records go, and the driver hosts are waited for before the packages go and drained after",
              noneFull.SequenceEqual(new[]
              {
                  "Device Parameters HM_FE0000000000A001", "Device Parameters HM_FE0000000000A003", "phantoms' interface entries", "shared keys",
                  "wait for hosts", "packages", "sections", "record pnc-end-dead-a", "record pnc-end-dead-b", "drain hosts",
              }),
              Acts(noneFull));

        // The uninstaller's device step keeps the packages for its own later
        // step, which removes them with no force, and drains the hosts
        // first, whatever the fast path says.
        var noneUninstall = EndOfFullRemoval(none, preserveInstall: true, forUninstall: true, fastPath: true);
        check("the uninstaller's device step, nothing left -> the driver hosts are waited for and drained before it returns, ahead of the uninstaller's package step, and no package goes here",
              noneUninstall.SequenceEqual(new[]
              {
                  "Device Parameters HM_FE0000000000A001", "Device Parameters HM_FE0000000000A003", "phantoms' interface entries", "shared keys",
                  "wait for hosts", "sections", "record pnc-end-dead-a", "record pnc-end-dead-b", "drain hosts",
              }),
              Acts(noneUninstall));

        var leftUninstall = EndOfFullRemoval(heldOne, preserveInstall: true, forUninstall: true, fastPath: false);
        check("the uninstaller's device step, a device its walk left in the tree -> no driver host is waited for or drained, and its Device Parameters and the dead record naming it stay",
              leftUninstall.SequenceEqual(new[]
              {
                  "Device Parameters HM_FE0000000000A003", "phantoms' interface entries", "shared keys", "sections", "record pnc-end-dead-b",
              }),
              Acts(leftUninstall));

        var launch = EndOfFullRemoval(none, preserveInstall: true, forUninstall: false, fastPath: true);
        check("a launch sweep that keeps the install, the deploy's fast path ahead -> no wait for the driver hosts and no drain, which only protect a package replacement",
              !launch.Contains("wait for hosts") && !launch.Contains("drain hosts") && !launch.Contains("packages"),
              Acts(launch));

        // The uninstaller's walk removes every devnode the census counts as
        // HIDMaestro's alone, so none is left for the census after it to keep
        // the hosts from the drain.
        var missed = new List<string>();
        foreach (string root in new[] { "ROOT", "SWD" })
            foreach (string device in new[] { "HIDMAESTRO", "HIDMAESTRO_VID_045E_PID_028E&IG_00", "HMCOMPANION", "HMCOMPANION0001" })
                if (OwnerCensus.IsExclusiveEnumerator(device) && !DeviceOrchestrator.WalkOwnsAlone(root, device, forUninstall: true))
                    missed.Add($@"{root}\{device}");
        check("the uninstaller's walk removes every device id the census counts as HIDMaestro's alone, under ROOT and SWD",
              missed.Count == 0, missed.Count == 0 ? "every one" : "not removed: " + string.Join(", ", missed));
    }

    /// <summary>The wait for the driver hosts before a package goes
    /// (DeviceOrchestrator.WaitWithinOneLimit), on a clock of the check's
    /// own. Each host is the time it exits at, or never.</summary>
    static void HostWaitChecks(Action<string, bool, string> check)
    {
        const long Never = long.MaxValue;
        (long Took, List<int> Asked, int Gone) Wait(params long[] exits)
        {
            long now = 5000;
            int gone = 0;
            var asked = new List<int>();
            DeviceOrchestrator.WaitWithinOneLimit(exits.Select(exit => (Func<int, bool>)(ms =>
            {
                asked.Add(ms);
                bool goes = exit != Never && 5000 + exit <= now + ms;
                now = goes ? Math.Max(now, 5000 + exit) : now + ms;
                if (goes) gone++;
                return goes;
            })), 10000, () => now);
            return (now - 5000, asked, gone);
        }
        string Told((long Took, List<int> Asked, int Gone) w) => $"{w.Took} ms, waits of {string.Join(", ", w.Asked)}, {w.Gone} gone";

        var stay = Wait(Never, Never, Never);
        check("three driver hosts that stay -> one limit of 10 s for all of them, where 2.4.3 waited 30 s",
              stay.Took == 10000 && stay.Asked.SequenceEqual(new[] { 10000, 0, 0 }) && stay.Gone == 0, Told(stay));
        var mixed = Wait(4000, Never, 9000);
        check("driver hosts that exit after 4 s and 9 s beside one that stays -> 10 s in all, and both are seen gone",
              mixed.Took == 10000 && mixed.Gone == 2, Told(mixed));
        var all = Wait(300, 200, 100);
        check("driver hosts that all exit -> the wait ends with the last of them",
              all.Took == 300 && all.Gone == 3, Told(all));
        int after = 0;
        DeviceOrchestrator.WaitWithinOneLimit(new Func<int, bool>[] { _ => throw new InvalidOperationException(), _ => { after++; return true; } }, 10000, () => 0);
        check("a driver host that cannot be waited for -> the next one still is", after == 1, $"{after}");
    }

    /// <summary>A census of <paramref name="present"/> devnodes, none with
    /// Device Parameters, and <paramref name="records"/>, with no v1.12.0
    /// program and no ledger holder.</summary>
    static OwnerCensus Census(string[] present, MachineClaims.OwnerRecord[] records) =>
        OwnerCensus.Build(present, _ => null, records, _ => false, () => Array.Empty<(int Pid, int Index)>(), () => records);

    static MachineClaims.OwnerRecord OwnerRecord(string owner, bool live, string token) =>
        new(owner, Pid: 0, Image: null, StartTime: 0, SdkVersion: null, UsbipPort: 0, Live: live, Self: false,
            Controllers: new[] { new MachineClaims.ControllerEntry(token, -1, "umdf", "dualshock-4-v2", null) });

    // ── The retry of a sweep's refused removal ──

    /// <summary>The identity token of the dead owner's group the retry
    /// checks make of the machine's parent.</summary>
    const string Token = "HM_FE0000000000B001";

    /// <summary>The machine's parent as a dead owner's group with no index,
    /// so no driver can be asked to fail it.</summary>
    static OwnerCensus.DeviceGroup Group(MachineClaims.OwnerRecord? record = null) =>
        new(Token, -1, new List<string> { Parent }, OwnerCensus.Owner.Dead, record);

    /// <summary>OwnerSweep.RemoveGroup, the sweeps' removal of one controller
    /// of a program that has exited, on the machine's parent or
    /// <paramref name="group"/>, handing a refusal to
    /// <paramref name="retry"/>. Adds what it left to
    /// <see cref="Machine.Left"/>.</summary>
    static bool SweepGroup(Machine m, OwnerSweep.RefusalRetry retry, OwnerCensus.DeviceGroup? group = null)
    {
        var remove = typeof(OwnerSweep).GetMethod("RemoveGroup", AnyStatic)
            ?? throw new MissingMethodException("OwnerSweep.RemoveGroup");
        return Hooked(m, () =>
        {
            long left = DeviceManager.RemovalsLeftHere;
            // A sweep holds the claim of every index the group is on.
            bool gone = (bool)remove.Invoke(null, new object?[] { group ?? Group(), retry, (Func<int, bool>)(_ => true) })!;
            m.Left += DeviceManager.RemovalsLeftHere - left;
            return gone;
        });
    }

    /// <summary>OwnerSweep.ChooseTargets, a sweep's choice of the dead
    /// owners' groups it removes now, on <paramref name="candidates"/>, with
    /// <paramref name="pipes"/> standing for the claims' one-instance pipes:
    /// the groups it took, the records it keeps and the claims it took. Its
    /// claims go back before this returns.</summary>
    static (List<OwnerCensus.DeviceGroup> Targets, HashSet<string> Keep, List<string> Claimed) Choose(
        List<OwnerCensus.DeviceGroup> candidates, OwnerSweep.RefusalRetry retry, Dictionary<string, SafeFileHandle> pipes)
    {
        var sweep = typeof(OwnerSweep);
        var choose = sweep.GetMethod("ChooseTargets", AnyStatic) ?? throw new MissingMethodException("OwnerSweep.ChooseTargets");
        var claimsType = sweep.GetNestedType("GroupClaims", BindingFlags.NonPublic)
            ?? throw new MissingMemberException("OwnerSweep.GroupClaims");
        object claims = Activator.CreateInstance(claimsType, nonPublic: true)!;
        var keep = new HashSet<string>(StringComparer.Ordinal);
        var claimed = new List<string>();
        MachineClaims.CreateClaimHook = name =>
        {
            lock (pipes)
            {
                if (pipes.TryGetValue(name, out var open) && !open.IsClosed) return null;
                var made = new SafeFileHandle(new IntPtr(1), ownsHandle: false);
                pipes[name] = made;
                claimed.Add(name);
                return made;
            }
        };
        try
        {
            var targets = (List<OwnerCensus.DeviceGroup>)choose.Invoke(null, new object[] { candidates, retry, claims, keep })!;
            return (targets, keep, claimed);
        }
        finally
        {
            claimsType.GetMethod("ReleaseAll")!.Invoke(claims, null);
            MachineClaims.CreateClaimHook = null;
        }
    }

    static string Chose((List<OwnerCensus.DeviceGroup> Targets, HashSet<string> Keep, List<string> Claimed) c) =>
        $"took [{string.Join(", ", c.Targets.Select(t => t.Key))}], kept records [{string.Join(", ", c.Keep)}], claims taken [{string.Join(", ", c.Claimed)}]";

    /// <summary>A retry of the checks' own (OwnerSweep.RefusalRetry) on a
    /// clock its loop moves: each wait moves the clock to the time the loop
    /// waits for, then calls <see cref="At"/> with the time since the first
    /// refusal. Its census has the machine's parent, while it is in the
    /// tree, as a group of the dead owner <see cref="Record"/> names, and
    /// <see cref="Others"/>. The records it deletes are listed, and its loop
    /// is kept for <see cref="RunLoop"/>.</summary>
    sealed class RetryRun
    {
        public long Now = 1_000_000;
        public readonly long T0;
        public ThreadStart? Loop;
        public int Starts;
        public Action<long>? At;
        public readonly List<string> Deleted = new();
        public readonly List<OwnerCensus.DeviceGroup> Others = new();
        /// <summary>The dead owner's software device, a group of its own on
        /// no index, while the machine has it in the tree.</summary>
        public string? Software;
        public OwnerCensus.DeviceGroup SoftwareGroup => new(Token, -1, new List<string> { Software! }, OwnerCensus.Owner.Dead, Record);
        public readonly MachineClaims.OwnerRecord Record = OwnerRecord("pnc-retry-dead", live: false, Token);
        /// <summary>Stand-ins for the claims' one-instance pipes, which only
        /// an elevated process can create.</summary>
        public readonly Dictionary<string, SafeFileHandle> Pipes = new(StringComparer.OrdinalIgnoreCase);
        public readonly OwnerSweep.RefusalRetry Retry;
        readonly Machine _m;

        public RetryRun(Machine m)
        {
            _m = m;
            T0 = Now;
            m.Clock = () => Now;
            Retry = new OwnerSweep.RefusalRetry(new OwnerSweep.RetryCalls
            {
                Now = () => Now,
                Wait = ms =>
                {
                    Now += ms;
                    At?.Invoke(Now - T0);
                },
                Start = loop =>
                {
                    Starts++;
                    Loop = loop;
                },
                Census = Census,
                DeleteRecord = Deleted.Add,
            });
        }

        OwnerCensus Census()
        {
            var census = new OwnerCensus();
            census.Records.Add(Record);
            if (Software != null)
            {
                if (_m.Nodes[Software].InTree) census.Devices.Add(SoftwareGroup);
            }
            else if (_m.Nodes[Parent].InTree) census.Devices.Add(Group(Record));
            census.Devices.AddRange(Others);
            return census;
        }

        /// <summary>Each removal query's time since the first refusal.</summary>
        public long[] Times => _m.Queries.Select(q => q.At - T0).ToArray();
    }

    /// <summary>How long a retry loop on the checks' clock may run before
    /// the check calls it hung. Its waits take no time, and the machine
    /// answers every removal call at once, so a loop ends in milliseconds of
    /// work.</summary>
    static int LoopHangMs => TimeoutScale.Apply(600_000);

    /// <summary>How long a create of another identity, on a thread of its
    /// own, may take to get its claim and the PnP lock while a retry's query
    /// waits: free, it takes microseconds.</summary>
    static int CreateHangMs => TimeoutScale.Apply(30_000);

    /// <summary>Another identity than the retry checks' group's.</summary>
    const string OtherToken = "HM_FE0000000000C001";

    /// <summary>Runs the retry's loop on a check thread of its own, with every
    /// PnP call answered by <paramref name="m"/> and the claims by stand-ins,
    /// until it ends. False when no loop was started or it did not end within
    /// <see cref="LoopHangMs"/>.</summary>
    static bool RunLoop(Machine m, RetryRun run)
    {
        if (run.Loop is not { } loop) return false;
        MachineClaims.CreateClaimHook = name =>
        {
            lock (run.Pipes)
            {
                if (run.Pipes.TryGetValue(name, out var open) && !open.IsClosed) return null;
                var made = new SafeFileHandle(new IntPtr(1), ownsHandle: false);
                run.Pipes[name] = made;
                return made;
            }
        };
        try
        {
            return Hooked(m, () =>
            {
                var t = Offline.Critical(loop);
                t.Start();
                return t.Join(LoopHangMs);
            });
        }
        finally { MachineClaims.CreateClaimHook = null; }
    }

    /// <summary>Against a holder that never reads, each removal query took
    /// about 5.4 s before Windows refused it, and a request to a driver that
    /// does not answer 2 s more. A sweep's refusal goes to the retry, which
    /// asks again from a thread of its own 5 s after the refusal, then 30 s,
    /// 2 min and 10 min after each retry, the last repeating, and starts the
    /// schedule over when the devnode's state changes. A sweep on a caller's
    /// thread leaves the device to it without asking.</summary>
    internal static void RunRetries(Action<string, bool, string> check)
    {
        int caller = Environment.CurrentManagedThreadId;
        int cancels = 0;
        string Show(Machine m, RetryRun run) =>
            $"queries at [{string.Join(", ", run.Times)}] ms, {m.Queries.Count(q => q.Thread == caller)} on the caller's thread, " +
            (m.Violations.Count == 0 ? "no record deleted while in the tree and not down" : string.Join("; ", m.Violations)) +
            $", child {m.Nodes[Child]}, parent {m.Nodes[Parent]}, dead records deleted [{string.Join(", ", run.Deleted)}], " +
            $"{run.Retry.Held} refusal(s) held, {run.Starts} loop start(s), {m.Left} left by sweeps";
        static bool Gone(Machine m) =>
            !m.Nodes[Parent].InTree && !m.Nodes[Parent].Record && !m.Nodes[Child].Record && m.Violations.Count == 0;

        // The holder refuses the sweep's query and the first retry's, then
        // lets go.
        var a = new Machine(holder: true) { LetGoAfter = 2 };
        var runA = new RetryRun(a);
        bool first = SweepGroup(a, runA.Retry);
        bool looked = runA.Retry.LooksAfter(Group());
        runA.Now += 1_000;
        bool second = SweepGroup(a, runA.Retry);
        bool endedA = RunLoop(a, runA);
        check("a sweep's removal refused by a holder that refuses twice, then lets go -> a later sweep on the caller's thread leaves the device without asking, the retry asks again on a thread of its own 5 s after the refusal and is refused, asks 30 s after that, and the device, both records and the dead owner's record go",
              !first && !second && looked && endedA && runA.Starts == 1 && a.Left == 2
              && runA.Times.SequenceEqual(new long[] { 0, 5_000, 35_000 })
              && a.Queries[0].Thread == caller && a.Queries.Skip(1).All(q => q.Thread != caller)
              && Gone(a) && runA.Deleted.SequenceEqual(new[] { runA.Record.OwnerId })
              && runA.Retry.Held == 0 && !runA.Retry.LooksAfter(Group()),
              Show(a, runA));
        cancels += a.CancelLocates;

        // A holder that keeps the device for 1,400 s.
        var b = new Machine(holder: true);
        var runB = new RetryRun(b);
        runB.At = t => { if (t >= 1_400_000) b.Holder = false; };
        bool sweptB = SweepGroup(b, runB.Retry);
        bool endedB = RunLoop(b, runB);
        check("a holder that keeps the device for 1,400 s -> one query per retry, each on the retry's thread, 5 s, 30 s and 2 min apart, then 10 min apart twice, and the device goes at the first retry after the holder lets go",
              !sweptB && endedB
              && runB.Times.SequenceEqual(new long[] { 0, 5_000, 35_000, 155_000, 755_000, 1_355_000, 1_955_000 })
              && b.Queries.Skip(1).All(q => q.Thread != caller) && Gone(b) && runB.Retry.Held == 0,
              Show(b, runB));
        cancels += b.CancelLocates;

        // The devnode's state changes between two retries.
        var c = new Machine(holder: true);
        var runC = new RetryRun(c);
        bool changed = false;
        runC.At = t =>
        {
            if (t >= 20_000 && !changed)
            {
                changed = true;
                c.Life++;
            }
            if (t >= 30_000) c.Holder = false;
        };
        SweepGroup(c, runC.Retry);
        bool endedC = RunLoop(c, runC);
        check("the devnode's state changes 20 s after the refusal -> the retry reads the change within 5 s and starts its schedule over: it asks 5 s after the change, is refused, and asks 30 s after that instead of 35 s after the refusal",
              endedC && runC.Times.SequenceEqual(new long[] { 0, 5_000, 25_000, 55_000 }) && Gone(c) && runC.Retry.Held == 0,
              Show(c, runC));
        cancels += c.CancelLocates;

        // A sweep on the caller's thread meets the device in a new state.
        var d = new Machine(holder: true);
        var runD = new RetryRun(d);
        SweepGroup(d, runD.Retry);
        runD.Now += 2_000;
        d.Life++;
        bool sweptD = SweepGroup(d, runD.Retry);
        d.Holder = false;
        bool endedD = RunLoop(d, runD);
        check("a sweep on the caller's thread 2 s after the refusal, the devnode's state changed since -> it leaves the device without asking, and the retry's schedule starts over from it: asked 5 s after that sweep",
              !sweptD && endedD && d.Left == 2 && runD.Times.SequenceEqual(new long[] { 0, 7_000 }) && Gone(d),
              Show(d, runD));
        cancels += d.CancelLocates;

        // A running program holds the identity's claim at the first retry.
        var e = new Machine(holder: true) { LetGoAfter = 1 };
        var runE = new RetryRun(e);
        var foreign = new SafeFileHandle(new IntPtr(1), ownsHandle: false);
        runE.Pipes[MachineClaims.IdentityPipeName(Token)] = foreign;
        runE.At = t => { if (t >= 10_000) foreign.Dispose(); };
        SweepGroup(e, runE.Retry);
        bool endedE = RunLoop(e, runE);
        bool letGo = runE.Pipes.Values.All(h => h.IsClosed);
        check("a running program holds the identity's claim at the first retry -> that retry leaves the device without a query, the next, 30 s later, takes the claim, removes the device and lets the claim go",
              endedE && runE.Times.SequenceEqual(new long[] { 0, 35_000 }) && Gone(e) && letGo,
              $"{Show(e, runE)}, every claim let go {letGo}");
        cancels += e.CancelLocates;

        // A dispose asks whatever the retry holds, and another program
        // removes the device before the first retry.
        var f = new Machine(holder: true);
        var runF = new RetryRun(f);
        SweepGroup(f, runF.Retry);
        runF.Now += 1_000;
        var disposed = Remove(f, Parent, fast: false);
        foreach (var n in f.Nodes.Values)
        {
            n.InTree = false;
            n.Started = false;
            n.Record = false;
        }
        bool endedF = RunLoop(f, runF);
        check("a dispose's removal of the device after the sweep's refusal asks again, and another program then removes the device -> the retry asks nothing more, drops the device, deletes no record and ends",
              !disposed.Removed && endedF && runF.Times.SequenceEqual(new long[] { 0, 1_000 }) && runF.Retry.Held == 0 && runF.Deleted.Count == 0,
              Show(f, runF));
        cancels += f.CancelLocates;

        // The exit stops the retry between two retries.
        var g = new Machine(holder: true);
        var runG = new RetryRun(g);
        runG.At = t => { if (t >= 20_000) runG.Retry.Stop(); };
        SweepGroup(g, runG.Retry);
        bool endedG = RunLoop(g, runG);
        bool lookedG = runG.Retry.LooksAfter(Group());
        bool sweptG = SweepGroup(g, runG.Retry);
        bool joined = runG.Retry.Join(0);
        check("the exit stops the retry 20 s after the refusal -> the retry at 5 s ran, the one due at 35 s does not, no loop starts again, and a sweep after the stop asks itself",
              endedG && !lookedG && !sweptG && joined && runG.Starts == 1
              && runG.Times.SequenceEqual(new long[] { 0, 5_000, 20_000 }) && runG.Deleted.Count == 0,
              Show(g, runG));
        cancels += g.CancelLocates;

        // The dead owner's record names another present device too.
        var h = new Machine(holder: true) { LetGoAfter = 1 };
        var runH = new RetryRun(h);
        runH.Others.Add(new OwnerCensus.DeviceGroup("HM_FE0000000000B002", -1,
            new List<string> { @"ROOT\HIDCLASS\HM_FE0000000000B002" }, OwnerCensus.Owner.Dead, runH.Record));
        SweepGroup(h, runH.Retry);
        bool endedH = RunLoop(h, runH);
        check("the dead owner's record also names a present device whose refusal the retry does not hold -> the retry removes its own device at 5 s and keeps the record",
              endedH && runH.Times.SequenceEqual(new long[] { 0, 5_000 }) && Gone(h) && runH.Deleted.Count == 0,
              Show(h, runH));
        cancels += h.CancelLocates;

        // The retry asks outside the PnP lock, under its group's claims. While
        // its query waits on the holder, as Windows waits about 5.4 s for one
        // that never reads, a create of another identity takes its claim and
        // the lock, and no create of this identity can take its claim until
        // the records are gone.
        var l = new Machine(holder: true) { LetGoAfter = 2 };
        var runL = new RetryRun(l);
        bool otherWaited = false, ownClaimFree = false;
        void ProbeOwnClaim()
        {
            using var own = MachineClaims.TryClaim(MachineClaims.IdentityPipeName(Token));
            if (own != null) ownClaimFree = true;
        }
        l.DuringQuery = () =>
        {
            if (Environment.CurrentManagedThreadId == caller) return;
            bool claimed = false, locked = false;
            var create = Offline.Critical(() =>
            {
                using var claim = MachineClaims.TryClaim(MachineClaims.IdentityPipeName(OtherToken));
                claimed = claim != null;
                if (!claimed) return;
                using var hold = DeviceManager.HoldPnpLock();
                locked = true;
            });
            create.Start();
            if (!create.Join(CreateHangMs) || !claimed || !locked) otherWaited = true;
            ProbeOwnClaim();
        };
        l.DuringDelete = () =>
        {
            if (Environment.CurrentManagedThreadId != caller) ProbeOwnClaim();
        };
        SweepGroup(l, runL.Retry);
        bool endedL = RunLoop(l, runL);
        var retryQueries = l.Queries.Where(q => q.Thread != caller).ToList();
        var retryDeletes = l.Deletes.Where(x => x.Thread != caller).ToList();
        check("the retry asks outside the PnP lock, under its group's claims -> its queries hold neither the in-process gate nor the lock, a create of another identity takes its claim and the lock while a query waits on the holder, no create of this identity can take its claim before the records are gone, and the records go under the lock",
              endedL && retryQueries.Count == 2 && retryQueries.All(q => !q.Locked) && !otherWaited && !ownClaimFree
              && retryDeletes.Count > 0 && retryDeletes.All(x => x.Locked) && Gone(l),
              $"{Show(l, runL)}, retry queries under the lock [{string.Join(", ", retryQueries.Select(q => q.Locked))}], " +
              $"a create of another identity waited {otherWaited}, this identity's claim free {ownClaimFree}, " +
              $"record deletions under the lock [{string.Join(", ", retryDeletes.Select(x => x.Locked))}]");
        cancels += l.CancelLocates;

        // A dead owner's mouse whose close fails twice, as when hmswd.exe is
        // stopped before it. No program refuses a close, so no query is made,
        // and the retry closes the device under the lock.
        string mouse = $@"SWD\VID_046D&PID_C08B\{Token}";
        var w = new Machine(holder: false) { CloseFails = 2 };
        w.Nodes[mouse] = new Node();
        var runW = new RetryRun(w) { Software = mouse };
        bool sweptW = SweepGroup(w, runW.Retry, runW.SoftwareGroup);
        bool looksW = runW.Retry.LooksAfter(runW.SoftwareGroup);
        runW.Now += 1_000;
        bool againW = SweepGroup(w, runW.Retry, runW.SoftwareGroup);
        bool endedW = RunLoop(w, runW);
        check("a sweep's close of a dead owner's mouse fails, and so does the first retry's -> a later sweep on the caller's thread leaves the device to the retry, which closes it 5 s after the failure and 30 s after that, and the device and the dead owner's record go",
              !sweptW && looksW && !againW && endedW && runW.Starts == 1 && w.Queries.Count == 0
              && w.Closes.Select(x => x.At - runW.T0).SequenceEqual(new long[] { 0, 5_000, 35_000 })
              && w.Closes[0].Thread == caller && w.Closes.Skip(1).All(x => x.Thread != caller) && w.Closes.All(x => x.Locked)
              && !w.Nodes[mouse].InTree && runW.Deleted.SequenceEqual(new[] { runW.Record.OwnerId }) && runW.Retry.Held == 0,
              $"closes at [{string.Join(", ", w.Closes.Select(x => x.At - runW.T0))}] ms, under the lock [{string.Join(", ", w.Closes.Select(x => x.Locked))}], " +
              $"the mouse {w.Nodes[mouse]}, dead records deleted [{string.Join(", ", runW.Deleted)}], {runW.Retry.Held} held, {runW.Starts} loop start(s)");
        cancels += w.CancelLocates;

        // A sweep on a caller's thread meets a group whose refused removal
        // the retry holds, and another dead owner's group.
        var swept = new Machine(holder: true);
        var runS = new RetryRun(swept);
        SweepGroup(swept, runS.Retry);
        var otherGroup = new OwnerCensus.DeviceGroup("HM_FE0000000000B003", -1, new List<string> { @"ROOT\HIDCLASS\HM_FE0000000000B003" },
            OwnerCensus.Owner.Dead, OwnerRecord("pnc-sweep-other", live: false, "HM_FE0000000000B003"));
        var c1 = Choose(new List<OwnerCensus.DeviceGroup> { Group(runS.Record), otherGroup }, runS.Retry, new(StringComparer.OrdinalIgnoreCase));
        check("a sweep on a caller's thread meets a group whose refused removal the retry holds, and another dead owner's group -> it leaves the held group to the retry, takes none of its claims and keeps its record, and takes the other",
              c1.Targets.Count == 1 && c1.Targets[0].Key == otherGroup.Key && c1.Keep.SetEquals(new[] { runS.Record.OwnerId })
              && !c1.Claimed.Contains(MachineClaims.IdentityPipeName(Token), StringComparer.OrdinalIgnoreCase)
              && c1.Claimed.Contains(MachineClaims.IdentityPipeName(otherGroup.Key), StringComparer.OrdinalIgnoreCase),
              Chose(c1));

        // A running program holds the claim of a dead owner's group: a
        // create of its own on that identity is in flight, and Windows may
        // refuse it the device.
        var claimPipes = new Dictionary<string, SafeFileHandle>(StringComparer.OrdinalIgnoreCase);
        var heldClaim = new SafeFileHandle(new IntPtr(1), ownsHandle: false);
        claimPipes[MachineClaims.IdentityPipeName(Token)] = heldClaim;
        var claimedRecord = OwnerRecord("pnc-sweep-claimed", live: false, Token);
        var c2 = Choose(new List<OwnerCensus.DeviceGroup> { Group(claimedRecord) }, new OwnerSweep.RefusalRetry(new OwnerSweep.RetryCalls()), claimPipes);
        heldClaim.Dispose();
        check("a sweep meets a dead owner's group whose claim a running program holds -> it skips the group and keeps the dead record, so the device stays a dead owner's to the next sweep when that program's create is refused it",
              c2.Targets.Count == 0 && c2.Keep.SetEquals(new[] { claimedRecord.OwnerId }),
              Chose(c2));

        check("no CM_LOCATE_DEVNODE_CANCELREMOVE locate in the retries", cancels == 0, $"{cancels}");
    }

    // ── The lease of a create that meets a refused removal ──

    const BindingFlags AnyStatic = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    const BindingFlags AnyInstance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    /// <summary>A teardown's walk over the devices whose records have its
    /// index (DeviceOrchestrator.RemoveOnIndex). A record keeps the index of
    /// its identity's last life, so it can name a device that a create is
    /// making for that identity on another index.</summary>
    static void OnIndexChecks(Action<string, bool, string> check)
    {
        const string Own = "HM_FE0000000000C0A1", Other = "HM_FE0000000000C0B2";
        string[] places = { @"SWD\HIDMAESTRO_VID&045E_PID&028E_VID_045E_PID_028E&IG_00", @"SWD\HIDMAESTRO", @"SWD\HIDMAESTRO_GIP", @"ROOT\VID_045E&PID_028E&IG_00" };

        (bool Gone, int Calls, bool Listed, List<string> Asked, bool HeldDuring, bool Released) Walk(
            string id, string? own, bool held = false, bool inTree = true, string? pipe = null)
        {
            var m = new Machine(holder: false);
            m.Nodes[id] = new Node { InTree = inTree, Started = inTree };
            var software = new List<string>();
            var asked = new List<string>();
            SafeFileHandle? claim = null;
            bool during = false;
            m.DuringDelete = () => during = claim is { IsClosed: false };
            MachineClaims.CreateClaimHook = name =>
            {
                asked.Add(name);
                return held ? null : claim = new SafeFileHandle(new IntPtr(1), ownsHandle: false);
            };
            MachineClaims.IsHeldHook = name => name == pipe;
            try { Hooked(m, () => { DeviceOrchestrator.RemoveOnIndex(id, own, software, "check"); return 0; }); }
            finally
            {
                MachineClaims.CreateClaimHook = null;
                MachineClaims.IsHeldHook = null;
            }
            return (!m.Nodes[id].InTree, m.Calls.Count, software.Contains(id), asked, during, claim is null or { IsClosed: true });
        }
        static bool Soft(string id) => id.StartsWith(@"SWD\", StringComparison.Ordinal);
        static string Say(IEnumerable<(string Id, (bool Gone, int Calls, bool Listed, List<string> Asked, bool HeldDuring, bool Released) R)> all) =>
            string.Join("; ", all.Select(x => $"{x.Id}: {(x.R.Gone ? "gone" : "there")}, {x.R.Calls} calls, {(x.R.Listed ? "in" : "not in")} the last look, claims asked [{string.Join(", ", x.R.Asked)}]"));
        List<(string Id, (bool Gone, int Calls, bool Listed, List<string> Asked, bool HeldDuring, bool Released) R)> Each(
            string name, string? own, bool held = false, bool inTree = true) =>
            places.Select(p => $@"{p}\{name}").Select(id => (id, Walk(id, own, held, inTree))).ToList();

        // The own claim is this controller's lease's, so held is what it is.
        var mine = Each(Own, Own, held: true);
        check("a teardown's own devices, while its lease holds their identity's claim -> each goes, a software device is looked at once more, and no claim is asked for",
              mine.All(x => x.R.Gone && x.R.Listed == Soft(x.Id) && x.R.Asked.Count == 0), Say(mine));
        var taken = Each(Other, Own, held: true);
        check("devices of another identity with the teardown's index on their records, while a create or a controller holds that identity -> not one call reaches them, and the last look leaves them out",
              taken.All(x => !x.R.Gone && x.R.Calls == 0 && !x.R.Listed && x.R.Asked.SequenceEqual(new[] { MachineClaims.IdentityPipeName(Other) })), Say(taken));
        var free = Each(Other, Own);
        check("the same devices when nobody holds the identity -> each goes under its claim, which is let go after, and the last look leaves them out",
              free.All(x => x.R.Gone && !x.R.Listed && x.R.Asked.Count == 1 && x.R.Released && (Soft(x.Id) || x.R.HeldDuring)), Say(free));
        var kept = Each(Other, Own, inTree: false).Where(x => Soft(x.Id)).ToList();
        check("the kept record of another identity's software device that is not there -> left with no call and no claim, so that identity's next create finds it free",
              kept.All(x => x.R.Calls == 0 && !x.R.Listed && x.R.Asked.Count == 0), Say(kept));
        var untold = Each(Other, null, held: true);
        var older = Each("0000", Own, held: true);
        check("a teardown that was given no identity, and a device older than identity tokens -> the device goes as before, with no claim asked for",
              untold.Concat(older).All(x => x.R.Gone && x.R.Listed == Soft(x.Id) && x.R.Asked.Count == 0), Say(untold.Concat(older)));

        // A keyless controller's token names its index, whose v1.12.0 owner
        // pipe a running program of that version holds.
        string keyless = DeviceIdentity.ForIndex(3).Token, id3 = $@"SWD\HIDMAESTRO\{keyless}", pipe3 = MachineClaims.LegacyOwnerPipeName(3);
        var self = Walk(id3, keyless, held: true, pipe: pipe3);
        var v112 = Walk(id3, Own, pipe: pipe3);
        var dead = Walk(id3, Own);
        check("a keyless controller's device -> its own teardown removes it though its index's v1.12.0 owner pipe is held, another's leaves it while the pipe is held and removes it once it is not",
              self is { Gone: true, Listed: true, Asked.Count: 0 } && v112 is { Gone: false, Calls: 0, Listed: false } && dead is { Gone: true, Listed: false, Released: true },
              Say(new[] { ("its own", self), ("another's, pipe held", v112), ("another's, pipe free", dead) }));
    }

    /// <summary>A create keeps its lease only for a device it registered and
    /// could not remove, so the record names that device for the next sweep.
    /// A prior life or a rival another program keeps is not its device: the
    /// create registered nothing, and a kept lease would refuse every later
    /// create of the key in this process until it exits ("in use by a
    /// controller of this process").</summary>
    static void LeaseChecks(Action<string, bool, string> check)
    {
        // A prior life of the identity, held by another program, refuses its
        // removal and stays, so the create refuses to register over it.
        var prior = new Machine(holder: true);
        string? tornDown = "";
        var a = CreateLease(
            created =>
            {
                Remove(prior, Parent, fast: false);
                throw new InvalidOperationException($"{Parent} is still there after its removal; refusing to register it");
            },
            id => tornDown = id);
        check("a failed create's teardown -> it is given the identity of the create's lease, so it knows its own devices",
              s_teardownToken == DeviceIdentity.ForIndex(15).Token, s_teardownToken ?? "none");
        check("a create refused because another program keeps the identity's prior life (its removal refused) -> the create registered nothing, and its lease goes back",
              a.Released && prior.Left == 1 && tornDown == null && a.Thrown is InvalidOperationException,
              $"lease {(a.Released ? "given back" : "kept")}, the prior life's removal left {prior.Left}, teardown of {tornDown ?? "nothing"}, {a.Thrown?.GetType().Name}");

        // The create registered its devnode, its start failed, and the
        // teardown's removal is refused: the device is the create's.
        var own = new Machine(holder: true);
        var b = CreateLease(
            created =>
            {
                created?.Invoke(Parent);
                throw new InvalidOperationException($"The device {Parent} failed its start, problem code 10.");
            },
            id => { if (id != null) Remove(own, id, fast: false); });
        check("a create whose own devnode another program keeps by refusing its teardown's removal -> the lease stays, so the record names the device",
              !b.Released && own.Left == 1 && Kept(own.Nodes[Parent]),
              $"lease {(b.Released ? "given back" : "kept")}, the teardown left {own.Left}, {Describe(own, (false, 0))}");

        // The same create with no holder: the teardown removes the devnode.
        var free = new Machine(holder: false);
        var c = CreateLease(
            created =>
            {
                created?.Invoke(Parent);
                throw new InvalidOperationException($"The device {Parent} failed its start, problem code 10.");
            },
            id => { if (id != null) Remove(free, id, fast: false); });
        check("a create whose own devnode its teardown removed -> its lease goes back",
              c.Released && free.Left == 0 && !free.Nodes[Parent].Record,
              $"lease {(c.Released ? "given back" : "kept")}, the teardown left {free.Left}");
    }

    /// <summary>The devices a closed program left under a create's identity
    /// (ControllerLease.Leftover). The census finds them by their token, and
    /// CreateUnderLease removes them before it makes a device, all but a
    /// prior life of its own parent, which the registration gate removes. An
    /// XUSB companion has one ID for every profile, so the one left goes too:
    /// it has the closed program's hardware IDs and answers. At 2.4.2 a
    /// create of another kind came up beside the old devices, or refused and
    /// named a running program (2026-12-24).</summary>
    static void LeftoverChecks(Action<string, bool, string> check)
    {
        // The offline lease is index 15's, and the create's profile is
        // dualshock-4-v2, whose one device is
        // SWD\VID_054C&PID_09CC\<token>. Through 2.4.3 it was
        // ROOT\HIDCLASS\<token>, where a touch screen's still is.
        string token = DeviceIdentity.ForIndex(15).Token;
        string pad = $@"SWD\VID_045E&PID_028E&REV_0114&IG_00\{token}", companion = $@"SWD\HIDMAESTRO\{token}";
        string wireless = $@"SWD\VID_045E&PID_02A1&REV_0005&IG_00\{token}";
        string mouse = $@"SWD\VID_046D&PID_C08B\{token}", own = $@"SWD\VID_054C&PID_09CC\{token}";
        string root = $@"ROOT\HIDCLASS\{token}";

        // Which owners' devices the lease takes for a closed program's.
        var census = new OwnerCensus();
        foreach (OwnerCensus.Owner o in Enum.GetValues<OwnerCensus.Owner>())
            census.Devices.Add(new($"HM_{o}", 3, new List<string> { $@"ROOT\HIDCLASS\HM_{o}" }, o, null));
        var taken = Enum.GetValues<OwnerCensus.Owner>().Where(o => ControllerLease.LeftoverOf(census, $"hm_{o}") != null).ToHashSet();
        check("the lease's census: a device of its identity whose owner has exited or cannot be known is a leftover, and a running program's is not",
              taken.SetEquals(new[] { OwnerCensus.Owner.Dead, OwnerCensus.Owner.DeadLegacy, OwnerCensus.Owner.Unknown })
              && ControllerLease.LeftoverOf(census, token) == null,
              $"leftovers of {string.Join(", ", taken)}, and of another identity {(ControllerLease.LeftoverOf(census, token) == null ? "none" : "one")}");

        // The parent ID each kind of plan gives. Under ROOT it is the one
        // device a create leaves to its registration gate. An Xbox 360 pad's
        // is the HID parent's, which stands below the companion.
        string ParentOf(string id) => PresentationPlan.Of(Profile(id).Inner).ParentId(token) ?? "";
        var plans = new[]
        {
            ("dualshock-4-v2", own),
            ("switch-pro", $@"SWD\{{00001124-0000-1000-8000-00805f9b34fb}}_VID&0002057e_PID&2009\{token}"),
            ("logitech-g502-hero", mouse),
            ("microsoft-sculpt-touch-mouse", $@"SWD\{{00001124-0000-1000-8000-00805f9b34fb}}_VID&0002045e_PID&077c\{token}"),
            ("xbox-360-wired", pad),
            ("xbox-360-wireless", wireless),
            (Touchscreen, root),
            ("dualsense-composite", ""),
        };
        var wrong = plans.Where(p => !string.Equals(ParentOf(p.Item1), p.Item2, StringComparison.OrdinalIgnoreCase)).ToList();
        check("the parent ID a plan gives, by kind: a USB and a Bluetooth pad's and mouse's and an Xbox 360 pad's under SWD, a wired and a wireless Xbox 360 pad's each its own and neither the companion's, a touch screen's under ROOT, none for a composite",
              wrong.Count == 0, wrong.Count == 0 ? $"{plans.Length} plans" : string.Join("; ", wrong.Select(p => $"{p.Item1}: {ParentOf(p.Item1)}")));

        (Machine M, string AtSetup, bool Released, Exception? Thrown) Create(string kind, OwnerCensus.DeviceGroup? left, bool holder, params string[] present)
        {
            var m = new Machine(holder);
            foreach (string id in present) m.Nodes[id] = new Node();
            string atSetup = "never reached";
            // No program holds a pipe, whatever runs on this machine.
            MachineClaims.IsHeldHook = _ => false;
            try
            {
                var r = Hooked(m, () => CreateLease(
                    _ =>
                    {
                        atSetup = string.Join(", ", present.Where(id => m.Nodes[id].InTree).Select(id => id.Replace(token, "<token>")));
                        if (atSetup.Length == 0) atSetup = "none";
                        // The create ends here: what matters is before it.
                        throw new InvalidOperationException("the check's setup makes no device");
                    },
                    _ => { }, left, kind));
                return (m, atSetup, r.Released, r.Thrown);
            }
            finally { MachineClaims.IsHeldHook = null; }
        }
        OwnerCensus.DeviceGroup Left(params string[] ids) => new(token, 15, ids.ToList(), OwnerCensus.Owner.Dead, null);
        string Calls(Machine m) => $"calls [{string.Join(", ", m.Calls.Select(c => c.Replace(token, "<token>")))}]";

        // An Xbox 360 pad's parent stands below its companion and is closed
        // before it, as a dispose closes them. The census lists the
        // companion first, by its name.
        var a = Create("dualshock-4-v2", Left(companion, pad), holder: false, companion, pad);
        check("a closed program's Xbox 360 pad under the identity of a DualShock 4's create -> its parent and then its companion are closed before the create makes a device",
              a.AtSetup == "none" && a.M.Violations.Count == 0
              && a.M.Calls.SequenceEqual(new[] { $"close {pad}", $"close {companion}" }),
              $"in the tree when the create began its device: {a.AtSetup}; {Calls(a.M)}");

        // The companion's ID is the create's own in the next two, and in the
        // second the parent's is too.
        foreach (string kind in new[] { "xbox-360-wireless", "xbox-360-wired" })
        {
            var other = Create(kind, Left(companion, pad), holder: false, companion, pad);
            check($"a closed program's wired Xbox 360 pad under the identity of the create of {kind} -> its parent and then its companion are closed before the create makes a device",
                  other.AtSetup == "none" && other.M.Violations.Count == 0
                  && other.M.Calls.SequenceEqual(new[] { $"close {pad}", $"close {companion}" }),
                  $"in the tree when the create began its device: {other.AtSetup}; {Calls(other.M)}");
        }

        // 2.4.3 had the pad's parent under ROOT, beside the companion.
        string older = $@"ROOT\VID_045E&PID_028E&IG_00\{token}";
        var before = Create("xbox-360-wired", Left(companion, older), holder: false, companion, older);
        check("an Xbox 360 pad a closed program on 2.4.3 left under ROOT, under the identity of the same profile's create -> its parent and then its companion go before the create makes a device",
              before.AtSetup == "none" && before.M.Violations.Count == 0
              && before.M.Calls.SequenceEqual(new[] { $"query {older}", $"remove {older}", $"close {companion}" }),
              $"in the tree when the create began its device: {before.AtSetup}; {Calls(before.M)}");

        var b = Create(Touchscreen, Left(root, mouse), holder: false, root, mouse);
        check("a closed program's mouse beside a prior life of the create's own ROOT device -> the mouse goes, and the prior life is left to the registration gate",
              b.AtSetup == root.Replace(token, "<token>") && b.M.Calls.SequenceEqual(new[] { $"close {mouse}" }),
              $"in the tree when the create began its device: {b.AtSetup}; {Calls(b.M)}");

        // 2.4.3 made the same DualShock 4 under ROOT. Left there it would run
        // beside the new one, two devices of one controller on one index.
        var moved = Create("dualshock-4-v2", Left(root), holder: false, root);
        check("a DualShock 4 a closed program on 2.4.3 left under ROOT, under the identity of the same profile's create -> it goes before the create makes a device",
              moved.AtSetup == "none" && moved.M.Violations.Count == 0
              && moved.M.Calls.SequenceEqual(new[] { $"query {root}", $"remove {root}" }),
              $"in the tree when the create began its device: {moved.AtSetup}; {Calls(moved.M)}");

        // A software device under the create's own parent ID: a pad's, a
        // mouse's, and an xinputhid pad's, which through 2.4.2 was restarted
        // and kept.
        string btPad = ParentOf("xbox-series-xs-bt");
        foreach (var (kind, id) in new[] { ("dualshock-4-v2", own), ("logitech-g502-hero", mouse), ("xbox-series-xs-bt", btPad) })
        {
            var again2 = Create(kind, Left(id), holder: false, id);
            check($"a closed program's {kind} under the identity of the same profile's create -> it is closed before the create makes a device, and none is restarted",
                  id.StartsWith(@"SWD\", StringComparison.Ordinal) && again2.AtSetup == "none" && again2.M.Violations.Count == 0
                  && again2.M.Calls.SequenceEqual(new[] { $"close {id}" }),
                  $"in the tree when the create began its device: {again2.AtSetup}; {Calls(again2.M)}");
        }

        var none = Create("dualshock-4-v2", null, holder: false, mouse);
        check("control: with no leftover in the lease, the create removes nothing before its device",
              none.AtSetup == mouse.Replace(token, "<token>") && none.M.Calls.Count == 0,
              $"in the tree when the create began its device: {none.AtSetup}; {Calls(none.M)}");

        // The machine's held parent, on no index this lease holds, so no
        // driver is asked to fail it.
        var held = Create("dualshock-4-v2", new(token, -1, new List<string> { Parent }, OwnerCensus.Owner.Dead, null), holder: true, Parent);
        check("a leftover another program keeps open -> the create is refused before it makes a device, names it, deletes no record of it and gives its lease back",
              held.AtSetup == "never reached" && held.Thrown is HMResourceInUseException e && e.Message.Contains(Parent, StringComparison.OrdinalIgnoreCase)
              && held.Released && Kept(held.M.Nodes[Parent]) && held.M.Violations.Count == 0,
              $"setup {held.AtSetup}, {held.Thrown?.GetType().Name}, lease {(held.Released ? "given back" : "kept")}, the device {held.M.Nodes[Parent]}");

        // A v1.12.0 program that started on the devices' index after the
        // lease's census, whose own controller can have these IDs.
        var was = OwnerCensus.LegacyOwnerRuns;
        var asked = new List<string>();
        (Machine M, string AtSetup, bool Released, Exception? Thrown) legacy;
        OwnerCensus.LegacyOwnerRuns = (index, ids) => { asked.Add($"index {index} for {ids.Count} devices"); return true; };
        try { legacy = Create("dualshock-4-v2", Left(companion, pad), holder: false, companion, pad); }
        finally { OwnerCensus.LegacyOwnerRuns = was; }
        check("a v1.12.0 program on the leftover's index when the create comes to remove it -> no removal is asked for, and the create is refused, names that release and gives its lease back",
              legacy.AtSetup == "never reached" && legacy.M.Calls.Count == 0 && legacy.Released && asked.Count == 1
              && legacy.Thrown is HMResourceInUseException l && l.Message.Contains("1.12.0", StringComparison.Ordinal),
              $"asked about {string.Join(", ", asked)}; setup {legacy.AtSetup}, {legacy.Thrown?.GetType().Name}, lease {(legacy.Released ? "given back" : "kept")}; {Calls(legacy.M)}");

        // The same with the pad's parent and the mouse on two indices, as a
        // release through 2.4.2 left them when it made one beside the other.
        // The v1.12.0 program runs on the second index alone.
        OwnerCensus.DeviceGroup OnTwo(OwnerCensus.Owner owner) => new(token, 15, new List<string> { mouse, pad }, owner, null)
        {
            ByIndex = new (int, IReadOnlyList<string>)[] { (15, new[] { mouse }), (16, new[] { pad }) },
        };
        asked.Clear();
        OwnerCensus.LegacyOwnerRuns = (index, ids) => { asked.Add($"index {index} for {string.Join("+", ids).Replace(token, "<token>")}"); return index == 16; };
        try { legacy = Create("dualshock-4-v2", OnTwo(OwnerCensus.Owner.Dead), holder: false, mouse, pad); }
        finally { OwnerCensus.LegacyOwnerRuns = was; }
        check("leftovers on two indices and a v1.12.0 program on the second -> each index is asked about with the devices on it, nothing is removed, and the create is refused and names the second",
              legacy.AtSetup == "never reached" && legacy.M.Calls.Count == 0 && legacy.Released
              && asked.SequenceEqual(new[] { $"index 15 for {mouse}", $"index 16 for {pad}" }.Select(x => x.Replace(token, "<token>")))
              && legacy.Thrown is HMResourceInUseException t && t.Message.Contains("index 16", StringComparison.Ordinal) && t.Message.Contains(pad, StringComparison.OrdinalIgnoreCase),
              $"asked about {string.Join(", ", asked)}; {legacy.Thrown?.GetType().Name}: {legacy.Thrown?.Message}; {Calls(legacy.M)}");

        // A create that waited for another program's sweep takes the census
        // again, and holds the identity's claim by then, a keyless one the
        // index's too (OwnerCensus.TakeHolding). The sweep could not remove
        // the closed program's device.
        string identityClaim = MachineClaims.IdentityPipeName(token), indexClaim = MachineClaims.IndexPipeName(15);
        string Read(params string[] ownClaims)
        {
            var dead = new[]
            {
                new MachineClaims.OwnerRecord("pnp-notify-check-closed", 0, null, 0, null, 0, Live: false, Self: false,
                    new[] { new MachineClaims.ControllerEntry(token, 15, "umdf", "dualshock-4-v2", null) }),
            };
            MachineClaims.IsHeldHook = name => name == identityClaim || name == indexClaim;
            try
            {
                var c = OwnerCensus.Build(new[] { own }, _ => null, dead, _ => false, () => Array.Empty<(int, int)>(), () => dead, ownClaims);
                return $"{c.Devices.Single().Owner}, {(ControllerLease.LeftoverOf(c, token) == null ? "no leftover" : "a leftover")}";
            }
            finally { MachineClaims.IsHeldHook = null; }
        }
        string waited = Read(identityClaim, indexClaim);
        check("the census a create takes again after its wait, with both claims its own -> the closed program's device the sweep could not remove is a leftover",
              waited == "Dead, a leftover", waited);
        string anothers = Read(), anothersIndex = Read(identityClaim);
        check("control: the same claims held by another program, both or the index's alone -> the device is a running program's and no leftover",
              anothers == "Live, no leftover" && anothersIndex == "Live, no leftover", $"both: {anothers}; the index's alone: {anothersIndex}");

        // A closed program's device on an index where a running program of
        // this release has another identity's controller. That program holds
        // the index's claim and its v1.12.0 owner pipe for its own.
        string Shared(bool deadRecord, bool identityHeld)
        {
            var running = new MachineClaims.OwnerRecord("pnp-notify-check-running", 1, null, 0, null, 0, Live: true, Self: false,
                new[] { new MachineClaims.ControllerEntry("HM_FE0000000000B001", 15, "umdf", "dualshock-4-v2", null) });
            var closed = new MachineClaims.OwnerRecord("pnp-notify-check-closed", 0, null, 0, null, 0, Live: false, Self: false,
                new[] { new MachineClaims.ControllerEntry(token, 15, "umdf", "dualshock-4-v2", null) });
            var records = deadRecord ? new[] { closed, running } : new[] { running };
            string pipe = MachineClaims.LegacyOwnerPipeName(15);
            MachineClaims.IsHeldHook = name => name == indexClaim || name == pipe || (identityHeld && name == identityClaim);
            OwnerCensus.LegacyOwnerRuns = (_, _) => true;
            try
            {
                var c = OwnerCensus.Build(new[] { own }, _ => null, records, _ => false, () => Array.Empty<(int, int)>(), () => records);
                var g = c.Devices.Single();
                return $"{g.Owner}, {(ControllerLease.LeftoverOf(c, token) == null ? "no leftover" : "a leftover")}, v1.12.0 on {g.LegacyHeldIndex()?.ToString() ?? "none"}";
            }
            finally
            {
                MachineClaims.IsHeldHook = null;
                OwnerCensus.LegacyOwnerRuns = was;
            }
        }
        string beside = Shared(deadRecord: true, identityHeld: false);
        check("a closed program's device on an index where a running program has another controller -> its dead record decides: a leftover, and that program's pipe names no v1.12.0 program",
              beside == "Dead, a leftover, v1.12.0 on none", beside);
        string noRecord = Shared(deadRecord: false, identityHeld: false), inUse = Shared(deadRecord: true, identityHeld: true);
        check("control: with no record of the device, which a running v1.12.0 program can have made, or with its identity's claim held -> a running program's and no leftover",
              noRecord == "Live, no leftover, v1.12.0 on 15" && inUse.StartsWith("Live, no leftover", StringComparison.Ordinal), $"no record: {noRecord}; identity held: {inUse}");

        // What the lease asks a census it took before it held the claims.
        OwnerCensus Of(OwnerCensus.DeviceGroup group, bool unplaced = false)
        {
            var c = new OwnerCensus();
            c.Devices.Add(group);
            if (unplaced) typeof(OwnerCensus).GetProperty(nameof(OwnerCensus.UnplacedLegacyProgram))!.SetValue(c, true);
            return c;
        }
        var owners = Enum.GetValues<OwnerCensus.Owner>();
        string Names(IEnumerable<OwnerCensus.Owner> o) => string.Join(", ", o);
        var again = owners.Where(o => ControllerLease.ReadsAsRunning(Of(new(token.ToLowerInvariant(), 15, new List<string> { own }, o, null)), token)).ToList();
        check("the identity's claim is free and the census read its device as a running program's or this process's -> the census is taken again, and for no other owner",
              again.SequenceEqual(new[] { OwnerCensus.Owner.Self, OwnerCensus.Owner.Live })
              && !ControllerLease.ReadsAsRunning(Of(new("HM_0099", 15, new List<string> { @"ROOT\HIDCLASS\HM_0099" }, OwnerCensus.Owner.Live, null)), token),
              $"taken again for {Names(again)}");

        var free = owners.Where(o => !ControllerLease.TakenByAnother(Of(OnTwo(o)), 16, "HM_0010")).ToList();
        var freeToken = owners.Where(o => !ControllerLease.TakenByAnother(Of(new(token, 3, new List<string> { own }, o, null)), 15, token)).ToList();
        check("a device on a keyless create's index, the second of its two, or of the create's identity on another index -> the create takes the index only when a closed program left the device",
              free.SequenceEqual(new[] { OwnerCensus.Owner.Dead, OwnerCensus.Owner.DeadLegacy }) && freeToken.SequenceEqual(free)
              && !ControllerLease.TakenByAnother(Of(OnTwo(OwnerCensus.Owner.Live)), 17, "HM_0011"),
              $"on the index: {Names(free)}; of the identity: {Names(freeToken)}");

        var unread = new OwnerCensus.DeviceGroup(token, -1, new List<string> { own }, OwnerCensus.Owner.Unknown, null) { IndexRead = OwnerCensus.IndexRead.Unreadable };
        var read = new OwnerCensus.DeviceGroup(token, 15, new List<string> { own }, OwnerCensus.Owner.Unknown, null);
        var deadUnread = unread with { Owner = OwnerCensus.Owner.Dead };
        check("a device whose maker and index cannot be read, while a v1.12.0 program runs that no present device accounts for -> it can be that program's, and with no such program, a read index or a dead record it cannot",
              ControllerLease.MayBeRunningLegacy(Of(unread, unplaced: true), unread) && !ControllerLease.MayBeRunningLegacy(Of(unread), unread)
              && !ControllerLease.MayBeRunningLegacy(Of(read, unplaced: true), read) && !ControllerLease.MayBeRunningLegacy(Of(deadUnread, unplaced: true), deadUnread),
              "four cases");
    }

    /// <summary>A sweep's memory of refusals that answers as told and lists
    /// what it was handed.</summary>
    sealed class Memory : DeviceManager.IRefusalMemory
    {
        public bool Held;
        public readonly List<string> Told = new();
        public bool Leaves(string instanceId, string state) => Held;
        public void Refused(string instanceId, string? state) => Told.Add($"refused {instanceId} {(state == null ? "with no state" : "with its state")}");
        public void Removed(string instanceId) => Told.Add($"removed {instanceId}");
        public bool AsksOutsideLock => false;
    }

    /// <summary>A software device whose close fails, as when hmswd.exe is
    /// stopped before its close or cannot run. The device stays with no
    /// program refusing it. Its removal does not wait for one that never
    /// started, a create names the reason, a sweep hands it to the retry, and
    /// a dispose closes it once more and then keeps its lease, which the next
    /// create of the key takes back once the device has gone.</summary>
    static void SoftwareDeviceChecks(Action<string, bool, string> check)
    {
        string token = DeviceIdentity.ForIndex(15).Token;
        string mouse = $@"SWD\VID_046D&PID_C08B\{token}";
        const int Always = int.MaxValue;
        Machine With(int closeFails)
        {
            var m = new Machine(holder: false) { CloseFails = closeFails };
            m.Nodes[mouse] = new Node();
            return m;
        }
        string Calls(Machine m) => $"calls [{string.Join(", ", m.Calls)}], the device {m.Nodes[mouse]}";

        // The caller's budget is 120 s, the dispose's and the create's. The
        // test is that it is not spent, at half of it, which no load reaches.
        var fails = With(Always);
        var (failMs, failWhy) = Hooked(fails, () =>
        {
            var sw = Stopwatch.StartNew();
            DeviceManager.RemoveDevice(mouse, timeoutMs: 120_000, forceFallbacks: true);
            return (sw.ElapsedMilliseconds, DeviceManager.CloseFailureOf(mouse));
        });
        check("a software device whose close fails -> it stays with its record, its 120 s are not waited out, and the reason is kept for the caller",
              fails.Nodes[mouse].InTree && fails.Nodes[mouse].Record && fails.Calls.SequenceEqual(new[] { $"close {mouse}" })
              && failMs < 60_000 && failWhy?.Contains($"0x{Machine.CloseHr:X8}", StringComparison.Ordinal) == true,
              $"{Calls(fails)}, {failMs} ms, \"{failWhy}\"");
        var works = With(0);
        string? workWhy = Hooked(works, () =>
        {
            DeviceManager.RemoveDevice(mouse, timeoutMs: 2000, forceFallbacks: true);
            return DeviceManager.CloseFailureOf(mouse);
        });
        check("control: a close that works -> the device leaves the tree and no reason is kept", !works.Nodes[mouse].InTree && workWhy == null, $"{Calls(works)}, \"{workWhy}\"");

        // A sweep's memory of refusals.
        var memory = new Memory();
        var swept = With(1);
        Hooked(swept, () =>
        {
            void Remove() => DeviceManager.RemoveDevice(mouse, 120_000, fast: false, forceFallbacks: true, failDevice: null, refusals: memory);
            Remove();
            memory.Held = true;
            Remove();
            memory.Held = false;
            Remove();
            return 0;
        });
        check("a sweep's software device whose close fails -> handed to the retry, left alone while the retry holds it, and dropped from it once a close has worked",
              memory.Told.SequenceEqual(new[] { $"refused {mouse} with its state", $"removed {mouse}" })
              && swept.Calls.SequenceEqual(new[] { $"close {mouse}", $"close {mouse}" }) && !swept.Nodes[mouse].InTree,
              $"told [{string.Join(", ", memory.Told)}], {Calls(swept)}");

        // The teardown's last look.
        (Machine M, long Left) Settle(int closeFails, bool present = true)
        {
            var m = With(closeFails);
            if (!present) m.Nodes[mouse].InTree = false;
            long left = Hooked(m, () =>
            {
                long before = DeviceManager.RemovalsLeftHere;
                DeviceOrchestrator.SettleSoftwareDevices(new[] { mouse, mouse.ToLowerInvariant() });
                return DeviceManager.RemovalsLeftHere - before;
            });
            return (m, left);
        }
        var second = Settle(0);
        var stays = Settle(Always);
        var gone = Settle(0, present: false);
        check("a teardown that finds its software device still there closes it once more, and counts it as left behind only when it stays",
              !second.M.Nodes[mouse].InTree && second.Left == 0 && second.M.Calls.Count == 1
              && stays.M.Nodes[mouse].InTree && stays.Left == 1 && stays.M.Calls.Count == 1 && gone.M.Calls.Count == 0 && gone.Left == 0,
              $"the second close works: {second.Left} left; it fails: {stays.Left} left; already gone: {gone.Left} left, {gone.M.Calls.Count} calls");

        // A failed create's teardown keeps its lease on that count, as a
        // dispose does.
        var made = With(Always);
        var kept = Hooked(made, () => CreateLease(
            created => { created?.Invoke(mouse); throw new InvalidOperationException("the check's create fails after its device"); },
            _ => DeviceOrchestrator.SettleSoftwareDevices(new[] { mouse }), kind: "logitech-g502-hero"));
        check("a create that fails after it made a mouse whose close then fails -> the lease is kept, so the record names the device", !kept.Released, kept.Released ? "given back" : "kept");

        // The next create of the key in this process.
        (bool Back, bool Released, Machine M) Next(int closeFails, bool stayed = true, bool present = true)
        {
            var m = With(closeFails);
            var lease = OfflineLease(15);
            lease.DevicesStayed = stayed;
            var census = new OwnerCensus();
            if (present) census.Devices.Add(new(token, 15, new List<string> { mouse }, OwnerCensus.Owner.Self, null));
            try
            {
                bool back = Hooked(m, () => ControllerLease.ReleaseStayed(token, census));
                return (back, (int)typeof(ControllerLease).GetField("_released", AnyInstance)!.GetValue(lease)! != 0, m);
            }
            finally { lease.Dispose(); }
        }
        var goes = Next(0);
        var still = Next(Always);
        var left2 = Next(0, present: false);
        var running = Next(0, stayed: false);
        check("the next create of a key whose disposed controller's device stayed -> the device is closed again, and the key comes back once it is gone and not before",
              goes is { Back: true, Released: true } && !goes.M.Nodes[mouse].InTree && still is { Back: false, Released: false } && still.M.Calls.Count == 1
              && left2 is { Back: true, Released: true } && left2.M.Calls.Count == 0,
              $"it goes: {goes.Back}; it stays: {still.Back}; already gone: {left2.Back}");
        check("control: the key of a controller that was not disposed is not taken back and its device is not touched",
              running is { Back: false, Released: false } && running.M.Calls.Count == 0, $"{running.Back}, {Calls(running.M)}");

        // A create over a closed program's software device that stays.
        var over = With(Always);
        MachineClaims.IsHeldHook = _ => false;
        string setup = "never reached";
        long overMs;
        (bool Released, Exception? Thrown) refused;
        var clock = Stopwatch.StartNew();
        try
        {
            refused = Hooked(over, () => CreateLease(_ => { setup = "reached"; throw new InvalidOperationException("the check's setup makes no device"); }, _ => { },
                new(token, 15, new List<string> { mouse }, OwnerCensus.Owner.Dead, null)));
        }
        finally { MachineClaims.IsHeldHook = null; }
        overMs = clock.ElapsedMilliseconds;
        check("a create over a closed program's mouse whose close fails -> refused at once with the close's reason, naming the device and blaming no program that has it open",
              setup == "never reached" && refused.Released && overMs < 60_000 && refused.Thrown is HMResourceInUseException e
              && e.Message.Contains(mouse, StringComparison.OrdinalIgnoreCase) && e.Message.Contains($"0x{Machine.CloseHr:X8}", StringComparison.Ordinal)
              && !e.Message.Contains("has it open", StringComparison.Ordinal),
              $"setup {setup}, {overMs} ms, {refused.Thrown?.GetType().Name}: {refused.Thrown?.Message}");
    }

    /// <summary>A lease a dispose kept because its device stayed, once more
    /// devices or none stand under its identity. A device on an index a
    /// running v1.12.0 program holds is that program's, to the next create of
    /// the key and to the exit handler. And a lease whose device has gone
    /// goes back at the next create of any key, or of none, so a keyless
    /// controller gets its index and identity again.</summary>
    static void KeptLeaseChecks(Action<string, bool, string> check)
    {
        string token = DeviceIdentity.ForIndex(15).Token;
        string mouse = $@"SWD\VID_046D&PID_C08B\{token}", pad = $@"SWD\VID_045E&PID_028E&REV_0114&IG_00\{token}";
        bool Released(ControllerLease lease) => (int)typeof(ControllerLease).GetField("_released", AnyInstance)!.GetValue(lease)! != 0;
        OwnerCensus.DeviceGroup OnBoth() => new(token, 15, new List<string> { mouse, pad }, OwnerCensus.Owner.Self, null)
        {
            ByIndex = new (int, IReadOnlyList<string>)[] { (15, new[] { mouse }), (3, new[] { pad }) },
        };

        (bool Back, bool Released, Machine M) Beside(bool legacyRuns)
        {
            var m = new Machine(holder: false);
            m.Nodes[mouse] = new Node();
            m.Nodes[pad] = new Node();
            var lease = OfflineLease(15);
            lease.DevicesStayed = true;
            var census = new OwnerCensus();
            census.Devices.Add(OnBoth());
            var was = OwnerCensus.LegacyOwnerRuns;
            OwnerCensus.LegacyOwnerRuns = (n, ids) => legacyRuns && n == 3 && ids.SequenceEqual(new[] { pad });
            try
            {
                bool back = Hooked(m, () => ControllerLease.ReleaseStayed(token, census));
                return (back, Released(lease), m);
            }
            finally
            {
                OwnerCensus.LegacyOwnerRuns = was;
                lease.Dispose();
            }
        }
        var held = Beside(legacyRuns: true);
        var free = Beside(legacyRuns: false);
        check("the next create of a kept key, and a v1.12.0 program runs on another index a device of the key records -> no device is touched, and the key stays",
              held is { Back: false, Released: false } && held.M.Calls.Count == 0 && held.M.Nodes[mouse].InTree && held.M.Nodes[pad].InTree,
              $"given back {held.Back}, calls [{string.Join(", ", held.M.Calls)}]");
        check("control: no such program -> both devices go, and the key comes back",
              free is { Back: true, Released: true } && !free.M.Nodes[mouse].InTree && !free.M.Nodes[pad].InTree,
              $"given back {free.Back}, calls [{string.Join(", ", free.M.Calls)}]");

        // What the exit handler removes.
        string unread = @"ROOT\HIDCLASS\HM_FE0000000000C001", elsewhere = @"ROOT\HIDCLASS\HM_FE0000000000C002";
        var self = new MachineClaims.OwnerRecord("pnp-notify-check-self", 0, null, 0, null, 0, Live: true, Self: true, new[]
        {
            new MachineClaims.ControllerEntry(token, 15, "umdf", "logitech-g502-hero", null),
            new MachineClaims.ControllerEntry("HM_FE0000000000C001", 16, "umdf", "dualshock-4-v2", null),
        });
        var exiting = new OwnerCensus();
        exiting.Devices.Add(OnBoth());
        exiting.Devices.Add(new("HM_FE0000000000C001", -1, new List<string> { unread }, OwnerCensus.Owner.Self, self));
        exiting.Devices.Add(new("HM_FE0000000000C002", 7, new List<string> { elsewhere }, OwnerCensus.Owner.Self, self));
        exiting.Devices.Add(new("HM_FE0000000000C003", 15, new List<string> { @"ROOT\HIDCLASS\HM_FE0000000000C003" }, OwnerCensus.Owner.Dead, null));
        var going = OwnerSweep.OwnGroups(exiting, self);
        check("the exit with a device of its key on another index -> it removes the devices on its own controllers' indices and one whose index cannot be read, and names only those indices for the configuration it deletes",
              going.SelectMany(g => g.InstanceIds).SequenceEqual(new[] { mouse, unread }) && going.SelectMany(g => g.Indices).SequenceEqual(new[] { 15 })
              && going[0].IndexOf(mouse) == 15,
              string.Join("; ", going.Select(g => $"{string.Join(" + ", g.InstanceIds)} on [{string.Join(", ", g.Indices)}]")));

        // The next create of another key or of none.
        (bool Back, bool Released) Later(bool stayed, bool present)
        {
            var lease = OfflineLease(15);
            lease.DevicesStayed = stayed;
            var census = new OwnerCensus();
            if (present) census.Devices.Add(new(token, 15, new List<string> { mouse }, OwnerCensus.Owner.Self, null));
            census.Devices.Add(new("HM_FE0000000000C003", 3, new List<string> { @"ROOT\HIDCLASS\HM_FE0000000000C003" }, OwnerCensus.Owner.Live, null));
            try { return (ControllerLease.ReleaseGone(census), Released(lease)); }
            finally { lease.Dispose(); }
        }
        var gone = Later(stayed: true, present: false);
        var there = Later(stayed: true, present: true);
        var alive = Later(stayed: false, present: false);
        check("a keyless controller's device stayed at its dispose and has gone since -> the next create gives its lease back, so the index and its identity are free again",
              gone is { Back: true, Released: true }, $"{gone}");
        check("control: a device that is still there, or a controller that was not disposed -> its lease stays",
              there is { Back: false, Released: false } && alive is { Back: false, Released: false }, $"still there: {there}; not disposed: {alive}");
    }

    /// <summary>The identity token the last create of
    /// <see cref="CreateLease"/> gave its teardown.</summary>
    static string? s_teardownToken;

    /// <summary>HMContext.CreateUnderLease with its machine steps replaced,
    /// as usbip_e2e_check's offline create case replaces them: a lease on a
    /// probe index that holds no machine claim and wrote no record,
    /// <paramref name="setup"/> for SetupController (given the callback that
    /// reports the registered parent) and <paramref name="teardown"/> for
    /// TeardownController. Its profile is the catalog's
    /// <paramref name="kind"/>. Says whether the create gave its lease back.
    /// A lease the create kept is disposed after.</summary>
    internal static (bool Released, Exception? Thrown) CreateLease(Func<Action<string>?, string?> setup, Action<string?> teardown,
                                                                   OwnerCensus.DeviceGroup? leftover = null, string kind = "dualshock-4-v2")
    {
        var t = typeof(HMContext);
        var acquire = t.GetField("AcquireLease", AnyStatic)!;
        var setupField = t.GetField("SetupDevices", AnyStatic)!;
        var teardownField = t.GetField("TeardownDevices", AnyStatic)!;
        var create = t.GetMethod("CreateUnderLease", AnyInstance)!;
        object?[] saved = { acquire.GetValue(null), setupField.GetValue(null), teardownField.GetValue(null) };
        ControllerLease? lease = null;
        Exception? thrown = null;
        try
        {
            acquire.SetValue(null, (Func<int, string?, string, string, ControllerLease>)((slot, key, backend, id) => lease = OfflineLease(15, leftover)));
            setupField.SetValue(null, (Func<int, ControllerProfile, DeviceIdentity?, Action<string>?, string?>)((i, p, identity, created) => setup(created)));
            teardownField.SetValue(null, (Action<int, string?, string?>)((i, instanceId, ownToken) =>
            {
                s_teardownToken = ownToken;
                teardown(instanceId);
            }));
            var context = (HMContext)RuntimeHelpers.GetUninitializedObject(typeof(HMContext));
            try { var profile = Profile(kind); create.Invoke(context, new object?[] { 0, profile, profile, null, HMBackend.Umdf2 }); }
            catch (TargetInvocationException e) { thrown = e.InnerException; }
        }
        finally
        {
            acquire.SetValue(null, saved[0]);
            setupField.SetValue(null, saved[1]);
            teardownField.SetValue(null, saved[2]);
        }
        bool released = lease != null && (int)typeof(ControllerLease).GetField("_released", AnyInstance)!.GetValue(lease)! != 0;
        lease?.Dispose();
        return (released, thrown);
    }

    /// <summary>A lease on <paramref name="index"/> that holds no machine
    /// claim and wrote no record, so its Dispose gives nothing back.
    /// <paramref name="leftover"/> stands for what its census found.</summary>
    internal static ControllerLease OfflineLease(int index, OwnerCensus.DeviceGroup? leftover = null)
    {
        var ctor = typeof(ControllerLease).GetConstructor(AnyInstance, new[]
        {
            typeof(int), typeof(DeviceIdentity), typeof(SafeFileHandle), typeof(SafeFileHandle),
        }) ?? throw new MissingMethodException("ControllerLease's private constructor changed.");
        var lease = (ControllerLease)ctor.Invoke(new object[]
        {
            index, DeviceIdentity.ForIndex(index), new SafeFileHandle(IntPtr.Zero, false), new SafeFileHandle(IntPtr.Zero, false),
        });
        if (leftover != null) typeof(ControllerLease).GetProperty("Leftover", AnyInstance)!.SetValue(lease, leftover);
        return lease;
    }

    /// <summary>A touch screen a program builds, whose parent stays under
    /// ROOT\HIDClass. The catalog has none.</summary>
    const string Touchscreen = "check-touchscreen";

    /// <summary>The catalog's profile of <paramref name="id"/>, or the touch
    /// screen.</summary>
    static HMProfile Profile(string id)
    {
        if (id == Touchscreen)
            return new HMProfileBuilder().Id(id).Name("Check Touch Screen").Vendor("HIDMaestro").Vid(0x1209).Pid(0x0010)
                .ProductString("Check Touch Screen").Type("touchscreen").Connection("usb")
                .FromDescriptorBuilder(new HidDescriptorBuilder().Touchscreen()).Build();
        var asm = typeof(HMContext).Assembly;
        foreach (string res in asm.GetManifestResourceNames().Where(n => n.StartsWith("HIDMaestro.Profiles.", StringComparison.Ordinal)))
        {
            using var st = asm.GetManifestResourceStream(res)!;
            using var sr = new StreamReader(st, Encoding.UTF8);
            string text = sr.ReadToEnd();
            if (JsonNode.Parse(text) is not JsonObject o || (string?)o["id"] != id) continue;
            var p = ControllerProfile.Parse(Encoding.UTF8.GetBytes(text)) ?? throw new InvalidOperationException($"{id} did not parse");
            p.ValidateDeviceModel();
            return new HMProfile(p);
        }
        throw new InvalidOperationException($"no catalog profile {id}");
    }

    // A timed wait can end a timer tick before its time on the Stopwatch.
    const long TimerSlack = 20;

    /// <summary>SharedMemoryIO.RequestFailure, the request a removal makes
    /// of a device another program made, on events of this run's own under
    /// a Local\ prefix, with a thread playing the driver's input worker. The
    /// events exist before each request, as a running program's do, so no
    /// check needs the elevation that making them with this release's
    /// security takes.</summary>
    static void RequestChecks(Action<string, bool, string> check)
    {
        string prefix = $@"Local\pnp-notify-check-{Environment.ProcessId}-";
        int index = 0;
        (EventWaitHandle Request, EventWaitHandle Answer, EventWaitHandle Input, EventWaitHandle Stop) Index(int i) =>
            (new EventWaitHandle(false, EventResetMode.AutoReset, $"{prefix}RemoveEvent{i}"),
             new EventWaitHandle(false, EventResetMode.AutoReset, $"{prefix}RemovedEvent{i}"),
             new EventWaitHandle(false, EventResetMode.AutoReset, $"{prefix}InputEvent{i}"),
             new EventWaitHandle(false, EventResetMode.ManualReset, $"{prefix}StopEvent{i}"));
        static void Close((EventWaitHandle, EventWaitHandle, EventWaitHandle, EventWaitHandle) e)
        {
            e.Item1.Dispose();
            e.Item2.Dispose();
            e.Item3.Dispose();
            e.Item4.Dispose();
        }

        // A worker waiting on the remove event fails its device and answers.
        var e1 = Index(++index);
        var w1 = Offline.Critical(() => { if (e1.Request.WaitOne(5000)) e1.Answer.Set(); });
        w1.Start();
        var sw = Stopwatch.StartNew();
        bool a1 = SharedMemoryIO.RequestFailure(prefix, index, 2000);
        long t1 = sw.ElapsedMilliseconds;
        w1.Join(5000);
        Close(e1);
        check("the request: a worker waiting on the remove event answers -> true", a1, $"{a1} in {t1} ms");

        // No worker: false at the bound, the stop event set at half of it,
        // and the request withdrawn.
        var e2 = Index(++index);
        sw.Restart();
        bool a2 = SharedMemoryIO.RequestFailure(prefix, index, 400);
        long t2 = sw.ElapsedMilliseconds;
        bool left = e2.Request.WaitOne(0), stopped = e2.Stop.WaitOne(0);
        Close(e2);
        check("the request: no worker -> false when its 400 ms bound ends, the stop event set, and the request withdrawn, not left set for a worker that opens it later",
              !a2 && t2 >= 400 - TimerSlack && stopped && !left, $"{a2} in {t2} ms, stop set {stopped}, request left set {left}");

        // An answer left from an earlier request is not this one's.
        var e3 = Index(++index);
        e3.Answer.Set();
        bool a3 = SharedMemoryIO.RequestFailure(prefix, index, 300);
        Close(e3);
        check("the request: an answer left from before it, and no worker -> false", !a3, $"{a3}");

        // A worker that holds an input event made before the remove events
        // takes the request only after the stop event makes it open its
        // events again.
        var e4 = Index(++index);
        var w4 = Offline.Critical(() =>
        {
            if (!e4.Stop.WaitOne(5000)) return;
            e4.Stop.Reset();
            if (e4.Request.WaitOne(1000)) e4.Answer.Set();
        });
        w4.Start();
        sw.Restart();
        bool a4 = SharedMemoryIO.RequestFailure(prefix, index, 2000);
        long t4 = sw.ElapsedMilliseconds;
        w4.Join(5000);
        Close(e4);
        check("the request: a worker that opens the remove event only once the stop event is set -> true after half the 2 s bound, before its end",
              a4 && t4 >= 1000 - TimerSlack, $"{a4} in {t4} ms");

        // A worker that looks only 200 ms after the request, as one with no
        // program on its index looks for the input event every 200 ms.
        var e5 = Index(++index);
        var w5 = Offline.Critical(() =>
        {
            Thread.Sleep(200);
            if (e5.Request.WaitOne(0)) e5.Answer.Set();
        });
        w5.Start();
        sw.Restart();
        bool a5 = SharedMemoryIO.RequestFailure(prefix, index, 2000);
        long t5 = sw.ElapsedMilliseconds;
        w5.Join(5000);
        Close(e5);
        check("the request: a worker that looks 200 ms after it was made finds it still set -> true", a5, $"{a5} in {t5} ms");
    }
}
