// One control moves one control. The XUSB companion's slice, a port's report
// and the pads with a state block are built from six values, the two sticks
// and the two triggers, which HMController reads from a state's axes. A
// program names those axes by the profile's own lists, HMProfile.Sticks and
// HMProfile.Triggers, or by the roles in its axisMap.
//
// The triggers' usual axes are Z and Rz, and a profile can have its right
// stick there. HidDescriptorBuilder puts it there. A pad with an XUSB
// companion then read the right stick as both triggers too, half pulled at
// rest. The right stick's usual axes are Rx and Ry, and the second Xbox 360
// guitar has its right trigger on Ry, which moved the tilt too.
//
// Every catalog profile that lists or names a stick or a trigger, and a copy
// of each pad with an XUSB companion or xinputhid with a descriptor from
// HidDescriptorBuilder, moves each stick and each trigger alone, by the axes
// the profile gives it. The others have to stay at rest.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using HIDMaestro;
using HIDMaestro.Internal;

internal static class SlotContract
{
    /// <summary>The transport index of the contract's controllers, above the
    /// cases' and HatContract's.</summary>
    const int Index = 9200;

    static readonly string[] Slots = { "left stick X", "left stick Y", "right stick X", "right stick Y", "left trigger", "right trigger" };
    static readonly string[] Roles = { "leftStickX", "leftStickY", "rightStickX", "rightStickY", "leftTrigger", "rightTrigger" };

    internal static int Run()
    {
        int profiles = 0, moves = 0, copies = 0, bad = 0;
        foreach (var (p, copy) in HatContract.Subjects())
        {
            var profile = new HMProfile(p);
            if (profile.Sticks.Count == 0 && profile.Triggers.Count == 0 && p.AxisMap is not { Count: > 0 }) continue;
            profiles++;
            if (copy) copies++;
            foreach (string fault in Faults(p, profile, ref moves))
            {
                Console.WriteLine($"  [FAIL] slot-contract: {p.Id}: {fault}");
                bad++;
            }
        }
        bool ok = bad == 0 && profiles > 200 && copies >= 20;
        Console.WriteLine($"  [{(ok ? "PASS" : "FAIL")}] slot-contract: a stick or a trigger moved alone leaves the others at rest, " +
                          $"{moves} moves on {profiles} profiles, {copies} of them copies with a descriptor of their own{(bad == 0 ? "" : $", {bad} fault(s)")}");
        return ok ? 0 : 1;
    }

    static List<string> Faults(ControllerProfile p, HMProfile profile, ref int moves)
    {
        var faults = new List<string>();
        IntPtr view = Marshal.AllocHGlobal(SharedMemoryIO.SHARED_INPUT_SIZE);
        try
        {
            Marshal.Copy(new byte[SharedMemoryIO.SHARED_INPUT_SIZE], 0, view, SharedMemoryIO.SHARED_INPUT_SIZE);
            var c = Case1Submit.Create(p, Index, view);
            float[] rest = Read(c, null);
            // One stick with its two axes, or one trigger, and the slots it
            // may move.
            var controls = new List<(string Name, (HMAxis Axis, float Value)[] At, int[] May)>();
            var (sticks, triggers) = (profile.Sticks, profile.Triggers);
            for (int i = 0; i < Math.Min(2, sticks.Count); i++)
                foreach (float v in new[] { 0f, 0.25f, 0.5f, 0.75f, 1f })
                    controls.Add(($"{(i == 0 ? "left" : "right")} stick at {v}",
                        new[] { (sticks[i].XAxis, v), (sticks[i].YAxis, v) }.Where(a => a.Item1 != HMAxis.None).ToArray(), new[] { 2 * i, 2 * i + 1 }));
            for (int i = 0; i < Math.Min(2, triggers.Count); i++)
                foreach (float v in new[] { 0.5f, 1f })
                    controls.Add(($"{(i == 0 ? "left" : "right")} trigger at {v}", new[] { (triggers[i].Axis, v) }, new[] { 4 + i }));
            for (int role = 0; role < Roles.Length; role++)
            {
                HMAxis axis = HMController.ResolveCanonicalAxis(p.AxisMap, Roles[role], HMAxis.None);
                if (axis == HMAxis.None) continue;
                foreach (float v in new[] { 0f, 0.5f, 1f }) controls.Add(($"axisMap's {Roles[role]} at {v}", new[] { (axis, v) }, new[] { role }));
            }
            foreach (var (name, at, may) in controls)
            {
                var axes = new Dictionary<HMAxis, float>();
                foreach (var (axis, value) in at) axes[axis] = value;
                float[] got = Read(c, axes);
                moves++;
                for (int slot = 0; slot < Slots.Length; slot++)
                    if (!may.Contains(slot) && got[slot] != rest[slot])
                        faults.Add($"the {name} ({string.Join(", ", at.Select(a => a.Axis))}) moves the {Slots[slot]} from {rest[slot]} to {got[slot]}");
            }
            Case1Submit.Forget(Index);
        }
        finally { Marshal.FreeHGlobal(view); }
        return faults;
    }

    static float[] Read(HMController c, Dictionary<HMAxis, float>? axes)
    {
        var state = new HMGamepadState { Axes = axes };
        c.ResolveSlots(in state, out float lx, out float ly, out float rx, out float ry, out float lt, out float rt);
        return new[] { lx, ly, rx, ry, lt, rt };
    }
}
