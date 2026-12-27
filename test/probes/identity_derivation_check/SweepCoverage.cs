// Every enumerator a presentation plan creates a parent under is one the
// SDK's cleanup and rival scan cover: the 0xCA rival scan
// (PresentationPlan.IsRootParentEnumerator for ROOT), the census that finds
// a closed program's devices (OwnerCensus.IsSharedEnumerator), the Device
// Parameters phase of RemoveEverything
// (DeviceOrchestrator.SweepsDeviceParameters) and its HID orphan phase
// (DeviceOrchestrator.SweepsOrphanChildren), which
// reads a child's enumerator segment, the parent's own
// (SWD\VID_057E&PID_2009\... has the child HID\VID_057E&PID_2009\...).
// Checked over the plan of every catalog profile, so a profile whose parent
// moves (every plain device's and every Xbox 360 pad's, from ROOT to SWD)
// stays inside every sweep.
// Checked again over each one's parent up to 2.4.3, which an older program
// can have left. No device.

using System;
using System.Linq;
using System.Reflection;
using HIDMaestro;
using HIDMaestro.Internal;

internal static class SweepCoverage
{
    /// <summary>The plan with a plain device's parent under ROOT, where
    /// 2.4.2 made every one and 2.4.3 every one but a mouse's.</summary>
    static PresentationPlan Before(ControllerProfile p)
    {
        PresentationPlan.MiceUnderRootForTest = true;
        try { return PresentationPlan.Of(p); }
        finally { PresentationPlan.MiceUnderRootForTest = false; }
    }

    internal static void Run(Action<string, bool, string> check)
    {
        var shared = typeof(OwnerCensus).GetMethod("IsSharedEnumerator", BindingFlags.NonPublic | BindingFlags.Static)
                     ?? throw new MissingMethodException("OwnerCensus.IsSharedEnumerator is gone.");
        using var ctx = new HMContext();
        ctx.LoadDefaultProfiles();
        var enumerators = ctx.AllProfiles
            .SelectMany(p => new[] { PresentationPlan.Of(p.Inner), Before(p.Inner) })
            .Where(plan => plan.Enumerator != null)
            .Select(plan => (plan.Path, Enumerator: plan.Enumerator!))
            // An Xbox 360 pad's parent up to 2.4.3.
            .Concat(ctx.AllProfiles.Select(p => PresentationPlan.Of(p.Inner)).Where(plan => plan.CompanionAbove)
                .Select(plan => (Path: PresentationPlan.CreatePath.Root, Enumerator: ChildPaths.WithoutRevision(plan.Enumerator!))))
            .Distinct()
            .OrderBy(e => e.Enumerator, StringComparer.Ordinal)
            .ToList();
        check($"sweeps: the catalog's plans of this release and of 2.4.2 name {enumerators.Count} parent enumerators, HIDClass and an Xbox 360 pad's old and new one among them",
              enumerators.Any(e => e.Path == PresentationPlan.CreatePath.Root && e.Enumerator == "HIDClass")
              && enumerators.Any(e => e.Path == PresentationPlan.CreatePath.OwnContainer && !e.Enumerator.Contains("&IG_00", StringComparison.Ordinal))
              && enumerators.Any(e => e == (PresentationPlan.CreatePath.Root, "VID_045E&PID_028E&IG_00"))
              && enumerators.Any(e => e == (PresentationPlan.CreatePath.OwnContainer, "VID_045E&PID_028E&REV_0114&IG_00")), "");
        foreach (var (path, e) in enumerators)
        {
            bool root = path == PresentationPlan.CreatePath.Root;
            check($"sweeps: {e} is a parent enumerator of its kind",
                  root ? PresentationPlan.IsRootParentEnumerator(e) : PresentationPlan.IsSwdParentEnumerator(e), path.ToString());
            check($"sweeps: the census counts a device under {e}",
                  OwnerCensus.IsExclusiveEnumerator(e) || shared.Invoke(null, new object[] { e }) is true, path.ToString());
            check($"sweeps: the Device Parameters phase walks {e}",
                  DeviceOrchestrator.SweepsDeviceParameters(e, out _), "");
            check($"sweeps: the HID orphan phase walks HID\\{e.ToUpperInvariant()}, and each collection of a device with more than one",
                  PresentationPlan.ChildSegments(e).All(s => DeviceOrchestrator.SweepsOrphanChildren(s.ToUpperInvariant())
                      && DeviceOrchestrator.SweepsOrphanChildren(s.EndsWith("&IG_00", StringComparison.OrdinalIgnoreCase)
                          ? s.ToUpperInvariant()[..^6] + "&COL02&IG_00" : s.ToUpperInvariant() + "&COL02")), string.Join(" ; ", PresentationPlan.ChildSegments(e)));
            // A real device's HID child carries the same segment.
            if (path == PresentationPlan.CreatePath.OwnContainer)
                check($"sweeps: {e}'s Device Parameters need the HardwareID proof",
                      DeviceOrchestrator.SweepsDeviceParameters(e, out bool alone) && !alone, "");
        }
        check("sweeps: HIDClass's Device Parameters need the HardwareID proof",
              DeviceOrchestrator.SweepsDeviceParameters("HIDCLASS", out bool exclusive) && !exclusive, "");
        check("sweeps: an enumerator no plan makes and no build made is not walked",
              shared.Invoke(null, new object[] { "USB" }) is false && !DeviceOrchestrator.SweepsDeviceParameters("USB", out _) && !DeviceOrchestrator.SweepsOrphanChildren("VID_046D&PID_C52B&MI_00")
              && !DeviceOrchestrator.SweepsOrphanChildren("VID_046D&PID_C52B&MI_01&COL02") && !DeviceOrchestrator.SweepsOrphanChildren("HIDCLASS&COLX1"), "");
    }
}
