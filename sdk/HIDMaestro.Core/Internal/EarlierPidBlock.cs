using System;
using System.Collections.Generic;

namespace HIDMaestro.Internal;

/// <summary>
/// Completes the force feedback block that
/// <see cref="HidDescriptorBuilder.AddPidFfbBlock"/> wrote in 2.4.4 and
/// older, in a descriptor a program saved then or HMDeviceExtractor read from
/// such a controller. The block declares Create New Effect and no Block Load,
/// so a game has no way to read an effect's number from the device: Windows
/// numbers the effects itself and writes 0 into the reports that change one.
///
/// <para>Two things are added, as AddPidFfbBlock writes them now. The two
/// feature reports the driver answers (0x12 and 0x13) and the input report
/// that tells a game an effect's end (0x14) go in at the end of the
/// collection the block is in, and an Input item that holds X and Y becomes
/// one for each, which puts X first in DirectInput's list. Every report that
/// was there keeps its ID, its length and the place of each field.</para>
/// </summary>
internal static class EarlierPidBlock
{
    private const uint X = 0x00010030, Y = 0x00010031, CreateNewEffect = 0x000F00AB;

    /// <summary>The completed descriptor, or the same array when it has no
    /// such block.</summary>
    internal static byte[] Complete(byte[] d)
    {
        // Create New Effect's usage, a byte few other descriptors hold.
        if (d.AsSpan().IndexOf((byte)0xAB) < 0 || !HasBlock(d)) return d;

        int end = -1;                       // where the block's collection ends
        (int X, int Y, int Main, int Length)? stick = null;
        int depth = 0;
        bool inBlock = false, others = false;
        var g = (Page: 0u, Count: 0, Unit: 0u, Exponent: 0u);
        var pushed = new Stack<(uint, int, uint, uint)>();
        var usages = new List<(int At, uint Usage)>();
        for (int i = 0; i < d.Length && end < 0;)
        {
            byte head = d[i];
            if (head == 0xFE) { i += 3 + (i + 1 < d.Length ? d[i + 1] : 0); continue; }
            int size = (head & 3) == 3 ? 4 : head & 3;
            uint value = 0;
            for (int b = 0; b < size && i + 1 + b < d.Length; b++) value |= (uint)d[i + 1 + b] << (8 * b);
            switch (head & 0xFC)
            {
                case 0x04: g.Page = value; break;
                case 0x54: g.Exponent = value; break;
                case 0x64: g.Unit = value; break;
                case 0x94: g.Count = (int)value; break;
                case 0xA4: pushed.Push(g); break;
                case 0xB4: if (pushed.Count > 0) g = pushed.Pop(); break;
                case 0x08: usages.Add((i, size == 4 ? value : g.Page << 16 | value)); break;
                case 0xA0: depth++; inBlock |= usages.Count > 0 && usages[0].Usage == CreateNewEffect; break;
                case 0xC0:
                    if (--depth != 0) break;
                    // Each top-level collection has its own X and Y.
                    if (inBlock) end = i;
                    else stick = null;
                    break;
                case 0x80:
                    // Data, Variable, with the two usages and nothing else.
                    if (stick == null && !others && (value & 3) == 2 && g.Count == 2 && usages.Count == 2
                        && usages[0].Usage == X && usages[1].Usage == Y)
                        stick = (usages[0].At, usages[1].At, i, 1 + size);
                    break;
                default: others |= (head & 0x0C) == 0x08; break;
            }
            // A main item uses up the local items.
            if ((head & 0x0C) == 0) { usages.Clear(); others = false; }
            i += 1 + size;
        }
        if (end < 0) return d;

        var r = new List<byte>(d.Length + 170);
        int from = 0;
        if (stick is { } s)
        {
            // The usages move behind the items between them and the Input
            // item, each to an Input item of its own.
            int x = Length(d, s.X), y = Length(d, s.Y);
            r.AddRange(d.AsSpan(0, s.X));
            r.AddRange(d.AsSpan(s.X + x, s.Y - s.X - x));
            r.AddRange(d.AsSpan(s.Y + y, s.Main - s.Y - y));
            r.AddRange(new byte[] { 0x95, 0x01 });              // Report Count (1)
            r.AddRange(d.AsSpan(s.X, x));
            r.AddRange(d.AsSpan(s.Main, s.Length));
            r.AddRange(d.AsSpan(s.Y, y));
            r.AddRange(d.AsSpan(s.Main, s.Length));
            r.AddRange(new byte[] { 0x95, 0x02 });              // Report Count (2)
            from = s.Main + s.Length;
        }
        r.AddRange(d.AsSpan(from, end - from));
        byte[] answers = HidDescriptorBuilder.PidAnswerReports(HidDescriptorBuilder.PidStateIdBeside(d));
        r.Add(answers[0]);                                       // Push
        if (g.Unit != 0) r.AddRange(new byte[] { 0x65, 0x00 });
        if (g.Exponent != 0) r.AddRange(new byte[] { 0x55, 0x00 });
        r.AddRange(answers.AsSpan(1));
        r.AddRange(d.AsSpan(end));
        return r.ToArray();
    }

    /// <summary>Whether a descriptor has each report of the block, under its
    /// ID and as long, and neither Block Load nor PID Pool. Windows' rebuilt
    /// copy of such a descriptor has them too. A device's own force feedback
    /// reports have other IDs or lengths, and stay as they are.</summary>
    private static bool HasBlock(byte[] d)
    {
        if (HidDescriptorBuilder.HasPidAnswers(d)) return false;
        var map = HidReportMap.Parse(d);
        foreach (var r in HidReportMap.Parse(HidDescriptorBuilder.MinimumViablePidFfbBlock).Reports)
        {
            // An input report under PID State's ID is the pad's own.
            if (r.Kind == HidReportKind.Input) continue;
            // Block Load and PID Pool, which it lacks.
            if (r.Kind == HidReportKind.Feature && r.ReportId is 0x12 or 0x13) continue;
            if (map.Find(r.Kind, r.ReportId)?.Bits != r.Bits) return false;
        }
        return true;
    }

    private static int Length(byte[] d, int item) => 1 + ((d[item] & 3) == 3 ? 4 : d[item] & 3);
}
