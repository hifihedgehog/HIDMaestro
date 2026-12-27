// The child path a ROOT or SWD parent takes when a record on its identity's
// own path was left without its driver (DeviceManager.ChildPrefixFor). Before
// v2.0.0 a removal another program's open handle vetoed deleted the HID
// child's driver and left its record, and every later child on that path
// stopped with problem 19. Such a parent gives its child the next prefix of
// its identity, 1&hash&1 to 1&hash&3, whose path holds no such record.
//
// Checked here, with the registry read stood in for: the choice for each
// set of broken paths, the enumerator the read is asked about, that no
// alternate of one identity is another identity's prefix or alternate over
// the key set (the 0xCA invariant, one prefix to one token), that the
// sweep counts a child on an alternate path as HIDMaestro's once its parent
// record is gone, and that a software parent's create uses the choice for
// everything it does with a prefix. RivalScan.cs has its rival step.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using HIDMaestro.Internal;

internal static class AlternatePrefixes
{
    sealed class NoRecords : DeviceOrchestrator.IOrphanSource
    {
        public bool RecordExists(string instanceId) => false;
        public bool Owned(string instanceId) => false;
        public IEnumerable<string> ParentRecords() => Array.Empty<string>();
        public string? ParentIdPrefix(string instanceId) => null;
        public IEnumerable<string> RecordedTokens() => new[] { DeviceIdentity.ForKey("alternate-check:claimed", 0).Token };
    }

    internal static void Run(Action<string, bool, string> check)
    {
        var id0 = DeviceIdentity.ForIndex(0);
        check("alternates: the nth alternate of 1&74102611&0 is 1&74102611&n",
              DeviceIdentity.AlternatePrefix(id0.ParentIdPrefix, 1) == "1&74102611&1"
              && DeviceIdentity.AlternatePrefix(id0.ParentIdPrefix, 3) == "1&74102611&3",
              $"{id0.ParentIdPrefix} -> {DeviceIdentity.AlternatePrefix(id0.ParentIdPrefix, 1)}");

        var asked = new List<string>();
        string enumerator = "HIDClass";
        string Choose(params int[] broken)
        {
            var set = new HashSet<string>(broken.Select(n => n == 0 ? id0.ParentIdPrefix : DeviceIdentity.AlternatePrefix(id0.ParentIdPrefix, n)));
            DeviceManager.DriverlessChildHook = (e, p) => { asked.Add(e); return set.Contains(p); };
            try { return DeviceManager.ChildPrefixFor(enumerator, id0.ParentIdPrefix); }
            finally { DeviceManager.DriverlessChildHook = null; }
        }
        check("alternates: no broken record keeps the identity's own prefix", Choose() == "1&74102611&0", Choose());
        check("alternates: a broken record on the own path gives the first alternate", Choose(0) == "1&74102611&1", Choose(0));
        check("alternates: broken records on the own path and the first alternate give the second", Choose(0, 1) == "1&74102611&2", Choose(0, 1));
        check("alternates: a broken first alternate alone keeps the own prefix", Choose(1) == "1&74102611&0", Choose(1));
        check("alternates: every path broken keeps the own prefix", Choose(0, 1, 2, 3) == "1&74102611&0", Choose(0, 1, 2, 3));
        check("alternates: the record read is asked about the parent's enumerator", asked.Count > 0 && asked.All(e => e == "HIDClass"),
              string.Join(",", asked.Distinct()));
        asked.Clear();
        enumerator = "VID_054C&PID_09CC";
        check("alternates: a plain device's parent, a software device, gets the same choice, read under its own enumerator",
              Choose(0) == "1&74102611&1" && asked.Count > 0 && asked.All(e => e == enumerator), string.Join(",", asked.Distinct()));

        // One prefix to one token, alternates included.
        var owner = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var clash = new List<string>();
        IEnumerable<DeviceIdentity> identities = Enumerable.Range(0, 16).Select(DeviceIdentity.ForIndex)
            .Concat(Enumerable.Range(0, 20_000).Select(i => DeviceIdentity.ForKey($"alternate-check:{i}", 0)));
        foreach (var id in identities)
            for (int n = 0; n <= DeviceIdentity.PrefixAlternates; n++)
            {
                string p = n == 0 ? id.ParentIdPrefix : DeviceIdentity.AlternatePrefix(id.ParentIdPrefix, n);
                if (owner.TryGetValue(p, out string? other) && other != id.Token) clash.Add($"{p}: {other} and {id.Token}");
                else owner[p] = id.Token;
            }
        check("alternates: over 16 indexes and 20,000 keys no prefix or alternate belongs to two tokens", clash.Count == 0,
              clash.Count == 0 ? $"{owner.Count} prefixes" : string.Join(" | ", clash.Take(3)));

        var owned = DeviceOrchestrator.OwnedPrefixes(new NoRecords());
        string claimed = DeviceIdentity.ForKey("alternate-check:claimed", 0).ParentIdPrefix;
        check("alternates: the sweep owns each index's and each recorded token's alternates once the parent record is gone",
              owned.Contains(DeviceIdentity.AlternatePrefix(id0.ParentIdPrefix, 1))
              && owned.Contains(DeviceIdentity.AlternatePrefix(id0.ParentIdPrefix, DeviceIdentity.PrefixAlternates))
              && owned.Contains(DeviceIdentity.AlternatePrefix(claimed, 2)),
              $"{owned.Count} prefixes");
        check("alternates: the sweep owns no alternate past the last",
              !owned.Contains(DeviceIdentity.AlternatePrefix(id0.ParentIdPrefix, DeviceIdentity.PrefixAlternates + 1)), "");

        // A software parent's create asks for the prefix once and passes the
        // answer to the rival step, to each write of ParentIdPrefix and to
        // the look at the child that arrived. One place that took the
        // identity's own prefix would put the child on the broken path, or
        // look for a rival on a path the child does not take.
        string? source = OrphanOwnership.SourceOf(Path.Combine("sdk", "HIDMaestro.Core", "Internal", "DeviceOrchestrator.cs"));
        int body = source?.IndexOf("private static string? CreateSoftwareParent(", StringComparison.Ordinal) ?? -1;
        int end = body < 0 ? -1 : source!.IndexOf("private static string CreateGipParent(", body, StringComparison.Ordinal);
        string code = end < 0 ? "" : Regex.Replace(source![body..end], @"(?m)//.*$", "");
        check("alternates: CreateSoftwareParent reads the identity's prefix once, to ask for the child's",
              Regex.Matches(code, @"\bidentity\.ParentIdPrefix\b").Count == 1
              && code.Contains("string childPrefix = DeviceManager.ChildPrefixFor(enumerator, identity.ParentIdPrefix);", StringComparison.Ordinal),
              $"{Regex.Matches(code, @"\bidentity\.ParentIdPrefix\b").Count} reads");
        var uses = Regex.Matches(code, @"\b(?:ClearGamepadParentRivals|ApplyParentIdPrefix|CarriesPrefix)\((?!string )[^()]*\)").Select(m => m.Value).ToList();
        check("alternates: and its rival step, both prefix writes and the look at the child that arrived take the answer",
              uses.Count == 4 && uses.All(u => u.Contains("childPrefix", StringComparison.Ordinal)), string.Join(" ; ", uses));

        // xinputhid on a Bluetooth pad's node gives the child a segment of
        // its own (PresentationPlan.ChildSegments), so a broken record can
        // lie there too.
        string? manager = OrphanOwnership.SourceOf(Path.Combine("sdk", "HIDMaestro.Core", "Internal", "DeviceManager.cs"));
        int look = manager?.IndexOf("static bool DriverlessChild(", StringComparison.Ordinal) ?? -1;
        int after = look < 0 ? -1 : manager!.IndexOf("\n    }", look, StringComparison.Ordinal);
        check("alternates: a record without its driver is looked for under every segment the parent gives its child",
              after > look && manager![look..after].Contains("foreach (string child in PresentationPlan.ChildSegments(enumerator))", StringComparison.Ordinal), "");
    }
}
