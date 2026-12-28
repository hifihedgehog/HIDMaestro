using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;

namespace HIDMaestro.Internal;

/// <summary>
/// Rebuilds a HID report descriptor from the table Windows' parser made of
/// it, the data <c>HidD_GetPreparsedData</c> returns, laid out as
/// <see cref="HidPreparsedLayout"/> says.
///
/// <para>The table keeps the order of the descriptor. Collections stand in
/// the order they open. The entries of one kind of report, input, output or
/// feature, stand in the order of their items, and only the usages of one item
/// are turned around, the last one first. So two fields side by side were one
/// item when the table has the second one first, and two items when it has
/// them in order. Two triggers with an item each stay two items that way, and
/// a stick stays one.</para>
///
/// <para>Windows makes the same table of the rebuilt descriptor as of the
/// device's own, with three exceptions. Items the parser does not know are left
/// out, and only <c>HidP_GetExtendedAttributes</c> returns those. A kind of
/// report that holds constant bits alone has no entry, so on a device with
/// report IDs its ID is not known and it is left out as well. And a field
/// whose entry another kind of report has overwritten (<c>Items</c>) is
/// constant bits here.</para>
///
/// <para>The bytes can differ from the device's. Constant bits show only as a
/// gap between two fields, and constant bytes at the end of a report only in
/// the length of the longest report of its kind, so they go to the longest
/// one here. <see cref="WithUnusedBits"/> gives the others theirs when the
/// device is known. How the items of one kind stood among those of another is
/// not kept.</para>
/// </summary>
internal static class HidDescriptorReconstructor
{
    // HID short item prefixes (HID 1.11, 6.2.2.2), without the size of the
    // data in the low two bits.
    private const byte Collection = 0xA0, CollectionEnd = 0xC0;
    private const byte UsagePage = 0x04, LogicalMinimum = 0x14, LogicalMaximum = 0x24, PhysicalMinimum = 0x34, PhysicalMaximum = 0x44,
                       UnitExponent = 0x54, Unit = 0x64, ReportSize = 0x74, ReportId = 0x84, ReportCount = 0x94;
    private const byte Usage = 0x08, UsageMinimum = 0x18, UsageMaximum = 0x28, DesignatorIndex = 0x38, DesignatorMinimum = 0x48,
                       DesignatorMaximum = 0x58, StringIndex = 0x78, StringMinimum = 0x88, StringMaximum = 0x98, Delimiter = 0xA8;
    /// <summary>Input, output and feature, in the order of the table.</summary>
    private static readonly byte[] MainItem = { 0x80, 0x90, 0xB0 };
    private const int ConstantVariable = 0x03;

    /// <summary>One main item: its entries in the table, from
    /// <c>From</c> up to <c>To</c>, the first bit of its report it takes, and
    /// how many fields it has.</summary>
    private readonly record struct Item(int Kind, int From, int To, int FirstBit, int Fields);

    /// <summary>The report descriptor behind <paramref name="preparsedData"/>.
    /// Throws <see cref="InvalidOperationException"/> when this is no table
    /// Windows' parser makes.</summary>
    public static byte[] Reconstruct(IntPtr preparsedData)
    {
        if (preparsedData == IntPtr.Zero) throw new ArgumentNullException(nameof(preparsedData));
        for (int i = 0; i < 8; i++)
            if (Marshal.ReadByte(preparsedData, i) != "HidP KDR"[i])
                throw new InvalidOperationException("The data is no HIDP_PREPARSED_DATA: it does not start with \"HidP KDR\".");

        var kinds = ReadArray<HidPpCapsInfo>(preparsedData, HidPreparsedLayout.OffsetCapsInfoStart, HidPreparsedLayout.NumReportTypes);
        int entries = 0;
        foreach (var kind in kinds) entries = Math.Max(entries, kind.LastCap);
        var table = ReadArray<HidPpCap>(preparsedData, HidPreparsedLayout.OffsetCapsArrayStart, entries);
        var collections = ReadArray<HidPpLinkCollectionNode>(preparsedData,
            HidPreparsedLayout.OffsetCapsArrayStart + (ushort)Marshal.ReadInt16(preparsedData, HidPreparsedLayout.OffsetFirstByteOfLinkCollectionArray),
            (ushort)Marshal.ReadInt16(preparsedData, HidPreparsedLayout.OffsetNumberLinkCollectionNodes));
        try
        {
            return new Writer(kinds, table, collections).Write();
        }
        catch (Exception e) when (e is IndexOutOfRangeException or ArgumentException or KeyNotFoundException or OverflowException)
        {
            throw new InvalidOperationException("The preparsed data names a collection or an entry it does not have.", e);
        }
    }

    /// <summary>A rebuilt descriptor with the unused bits Windows' table does
    /// not show, taken from <paramref name="known"/>, a descriptor on file for
    /// a device of the same vendor and product ID: the end of a report that is
    /// not the longest of its kind, and a report of unused bits alone. Null
    /// when the two are not one device's. Every report of the rebuilt one has
    /// to be in the other, with its fields in the same places under the same
    /// usages, and none may be longer than Windows says.</summary>
    public static byte[]? WithUnusedBits(byte[] rebuilt, byte[] known)
    {
        var own = HidReportMap.Parse(rebuilt);
        var other = HidReportMap.Parse(known);
        foreach (var r in own.Reports)
            if (other.Find(r.Kind, r.ReportId) == null) return null;
        var unused = new List<byte>();
        foreach (var o in other.Reports)
        {
            var r = own.Find(o.Kind, o.ReportId);
            // Windows makes a device of each application collection. A report
            // of another collection is not this one's.
            if (r == null && other.Collections.Count > 1) continue;
            int missing = o.DataBytes * 8 - (r?.Bits ?? 0), longest = 0;
            foreach (var x in own.Reports)
                if (x.Kind == o.Kind) longest = Math.Max(longest, x.FrameBytes);
            if (missing < 0 || (longest > 0 && o.FrameBytes > longest) || !Elements(o).SequenceEqual(Elements(r))) return null;
            if (missing == 0) continue;
            if (o.ReportId != 0) Short(unused, ReportId, o.ReportId, 1);
            Constant(unused, (int)o.Kind, missing);
        }
        // They stand at the end of the application collection, before the item
        // that closes it.
        return unused.Count == 0 ? rebuilt : [.. rebuilt[..^1], .. unused, CollectionEnd];
    }

    /// <summary>What a report holds: the place and the usage of every
    /// variable field, and the place and the usages of every list.</summary>
    private static IEnumerable<(int FirstBit, int Bits, uint Usage)> Elements(HidReportLayout? report)
    {
        if (report == null) yield break;
        foreach (var f in report.Fields)
        {
            if (f.Constant) continue;
            if (f.Variable)
                for (int i = 0; i < f.Count; i++) yield return (f.BitOffset + i * f.BitSize, f.BitSize, f.UsageAt(i));
            else
                foreach (var usages in f.Usages)
                    for (int i = 0; i < usages.Count; i++) yield return (f.BitOffset, f.BitSize * f.Count, usages.Min + (uint)i);
        }
    }

    private static void Constant(List<byte> to, int kind, int bits)
    {
        bool bytes = bits % 8 == 0, one = !bytes && bits < 32;
        Unsigned(to, ReportSize, bytes ? 8u : one ? (uint)bits : 1u);
        Unsigned(to, ReportCount, bytes ? (uint)bits / 8 : one ? 1u : (uint)bits);
        Unsigned(to, MainItem[kind], ConstantVariable);
    }

    private static void Unsigned(List<byte> to, byte prefix, uint value) => Short(to, prefix, value, value <= 0xFF ? 1 : value <= 0xFFFF ? 2 : 4);

    private static void Short(List<byte> to, byte prefix, uint value, int bytes)
    {
        to.Add((byte)(prefix | (bytes == 4 ? 3 : bytes)));
        for (int i = 0; i < bytes; i++) to.Add((byte)(value >> (8 * i)));
    }

    private static unsafe T[] ReadArray<T>(IntPtr data, int offset, int count) where T : unmanaged =>
        new ReadOnlySpan<T>((void*)(data + offset), count).ToArray();

    /// <summary>The entries of one kind of report, put back into items.</summary>
    private static List<Item> Items(HidPpCap[] table, HidPpCapsInfo[] kinds, int kind)
    {
        var items = new List<Item>();
        int bits = (kinds[kind].ReportByteLength - 1) * 8;
        for (int from = kinds[kind].FirstCap, last = kinds[kind].LastCap, to; from < last; from = to)
        {
            int fields = Fields(table[from], bits);
            for (to = from + 1; to < last && SameItem(table[to - 1], table[to], bits); to++)
                if (!SharesItsBits(table[to - 1])) fields += Fields(table[to], bits);
            int firstBit = table[to - 1].FirstBit;
            // Windows gives alternative usages one field more than they have,
            // the one before them (hidparse.sys 10.0.26200).
            if (table[from].IsAlias)
            {
                fields--;
                firstBit += table[from].ReportSize;
            }
            // An entry without a field is a usage range its item had no field
            // left for. Alone it is nothing.
            if (fields > 0) items.Add(new Item(kind, from, to, firstBit, fields));
        }

        // The parser leaves out constant fields that name a usage and keeps
        // the usage for the item after them, whose entries can then run into
        // those of the next kind of report. The item that came last wrote the
        // entry both have, and the other kind's is lost. Windows shows the one
        // there to a program as a field of both. It is one here too where it
        // has room beside the kind's own.
        bool Shared(int entry)
        {
            for (int k = 0; k < kinds.Length; k++)
                if (k != kind && entry >= kinds[k].FirstCap && entry < kinds[k].LastCap) return true;
            return false;
        }
        if (!Enumerable.Range(kinds[kind].FirstCap, Math.Max(0, kinds[kind].LastCap - kinds[kind].FirstCap)).Any(Shared)) return items;
        var own = items.FindAll(i => !Enumerable.Range(i.From, i.To - i.From).All(Shared));
        int End(Item i) => i.FirstBit + i.Fields * table[i.From].ReportSize;
        foreach (var item in items)
            if (!own.Contains(item) && End(item) <= bits
                && own.All(o => table[o.From].ReportID != table[item.From].ReportID || End(o) <= item.FirstBit || End(item) <= o.FirstBit))
                own.Add(item);
        own.Sort((a, b) => a.From.CompareTo(b.From));
        // The lost entry can part an item in two, of which the table has the
        // end first.
        foreach (var report in own.GroupBy(i => table[i.From].ReportID).ToList())
        {
            var inOrder = report.OrderBy(i => i.FirstBit).ToList();
            for (int i = 0, n = 0; n < inOrder.Count; i++)
                if (table[own[i].From].ReportID == report.Key) own[i] = inOrder[n++];
        }
        return own;
    }

    /// <summary>Whether two entries that follow each other in the table are
    /// usages of one item, whose usages the table has from the last to the
    /// first.</summary>
    private static bool SameItem(in HidPpCap later, in HidPpCap earlier, int bits) =>
        // Fields of 0 bits all stand in one place, each an item's.
        (later.ReportSize != 0 || SharesItsBits(later))
        && later.ReportID == earlier.ReportID && later.LinkCollection == earlier.LinkCollection
        && later.BitField == earlier.BitField && later.ReportSize == earlier.ReportSize
        && later.FirstBit == earlier.FirstBit + (SharesItsBits(later) ? 0 : earlier.ReportSize * Fields(earlier, bits));

    /// <summary>An entry's number of fields. A usage range its item had no
    /// field left for has a number of 0 or below, and the table keeps the
    /// lower 16 bits of it. A range's number from 32,768 up is one only in a
    /// report of <paramref name="bits"/> bits that has room for it.</summary>
    private static int Fields(in HidPpCap c, int bits) =>
        c.ReportCount < 0x8000 || !c.IsRange || c.FirstBit + c.ReportCount * c.ReportSize <= bits ? c.ReportCount : (short)c.ReportCount;

    /// <summary>The usages of an array, and alternative usages, stand for the
    /// same fields.</summary>
    private static bool SharesItsBits(in HidPpCap c) => (c.BitField & 0x02) == 0 || c.IsAlias;

    private sealed class Writer(HidPpCapsInfo[] kinds, HidPpCap[] table, HidPpLinkCollectionNode[] collections)
    {
        private readonly List<byte> _out = new(512);
        private readonly List<Item>[] _items = new List<Item>[kinds.Length];
        private readonly int[] _next = new int[kinds.Length];
        private int _opened = 1;

        // How many bits each report has so far, and how many it gets.
        private readonly Dictionary<(int Kind, byte Id), int> _bits = new(), _length = new();

        // The global items in force.
        private byte _id;
        private ushort _page;
        private (int Min, int Max, int Bytes) _physical = (0, 0, 1);
        private uint _unit, _exponent;

        public byte[] Write()
        {
            bool ids = false;
            for (int k = 0; k < kinds.Length; k++)
            {
                _items[k] = Items(table, kinds, k);
                // Windows counts the ID's byte in every length, for a report
                // without an ID as well. It counts the bits in 16 bits, so the
                // length of one of 8,191 bytes or more begins at 0 again, and 0
                // stands for 8,191 bytes and for 8,192.
                int longest = (kinds[k].ReportByteLength - 1) * 8;
                foreach (var item in _items[k])
                {
                    byte id = table[item.From].ReportID;
                    ids |= id != 0;
                    int length = _length[(k, id)] = (item.FirstBit + item.Fields * table[item.From].ReportSize + 7) / 8 * 8;
                    while (length > longest && length >= 0xFFF8)
                        longest += kinds[k].ReportByteLength != 0 ? 0x10000 : (longest & 8) != 0 ? 8 : 0xFFF8;
                    if (length > Math.Max(0, longest))
                        throw new InvalidOperationException("The preparsed data has a field behind the end of its report.");
                }
                (int Kind, byte Id)? at = null;
                foreach (var (report, length) in _length)
                    if (report.Kind == k && (at == null || length > _length[at.Value])) at = report;
                if (at is { } r && _length[r] < longest) _length[r] = longest;
            }

            Open(0);
            Body(0);
            // A kind of report with constant bytes alone, known only on a
            // device without report IDs.
            for (int k = 0; k < kinds.Length && !ids; k++)
                if (_items[k].Count == 0 && kinds[k].ReportByteLength > 1) Constant(k, (kinds[k].ReportByteLength - 1) * 8);
            _out.Add(CollectionEnd);
            for (int k = 0; k < kinds.Length; k++)
                if (_next[k] < _items[k].Count)
                    throw new InvalidOperationException("The preparsed data has a field outside its collection.");
            return _out.ToArray();
        }

        /// <summary>What a collection holds: of each kind the items the table
        /// has next, as long as they are this collection's own, then the
        /// collection that opens next, when it is a child of this
        /// one.</summary>
        private void Body(int collection)
        {
            while (true)
            {
                for (int k = 0; k < kinds.Length; k++)
                    while (_next[k] < _items[k].Count && table[_items[k][_next[k]].From].LinkCollection == collection)
                        Write(_items[k][_next[k]++]);
                if (_opened >= collections.Length || collections[_opened].Parent != collection) return;
                int child = _opened++;
                Open(child);
                Body(child);
                _out.Add(CollectionEnd);
            }
        }

        private void Open(int collection)
        {
            ref readonly var c = ref collections[collection];
            Page(c.LinkUsagePage);
            Unsigned(Usage, c.LinkUsage);
            Unsigned(Collection, c.CollectionType);
        }

        private void Write(Item item)
        {
            ref readonly var c = ref table[item.From];
            var report = (item.Kind, c.ReportID);
            int at = _bits.GetValueOrDefault(report);
            if (item.FirstBit < at) throw new InvalidOperationException("The preparsed data has two fields in one place.");
            if (c.ReportID != _id) Unsigned(ReportId, _id = c.ReportID);
            if (item.FirstBit > at) Constant(item.Kind, item.FirstBit - at);

            // The page in force at the main item is that of every usage of
            // one or two bytes.
            Page(table[item.To - 1].UsagePage);
            for (int i = item.To - 1; i >= item.From; i--)
            {
                // Alternative usages stand between two delimiters.
                bool alias = table[i].IsAlias || (i > item.From && table[i - 1].IsAlias);
                if (alias && i == item.To - 1) Unsigned(Delimiter, 1);
                Usages(table[i]);
                if (alias && i == item.From) Unsigned(Delimiter, 0);
            }

            if (!c.IsButtonCap)
            {
                var range = c.Limits.NotButton;
                Range(range.LogicalMin, range.LogicalMax, range.PhysicalMin, range.PhysicalMax, c.ReportSize);
            }
            // A one-bit button's range is stored as 0 and 0, and its
            // descriptor says 0 to 1. An array's range is stored as its
            // descriptor gives it. Neither keeps a physical one.
            else if ((c.BitField & 0x02) != 0) Range(0, 1, 0, 0, c.ReportSize);
            else Range(c.Limits.Button.LogicalMin, c.Limits.Button.LogicalMax, 0, 0, c.ReportSize);
            if (_exponent != c.UnitsExp) Unsigned(UnitExponent, _exponent = c.UnitsExp);
            if (_unit != c.Units) Unsigned(Unit, _unit = c.Units);
            Unsigned(ReportSize, c.ReportSize);
            Unsigned(ReportCount, (uint)item.Fields);
            Unsigned(MainItem[item.Kind], c.BitField);

            int end = _bits[report] = item.FirstBit + item.Fields * c.ReportSize;
            bool last = true;
            for (int i = _next[item.Kind]; i < _items[item.Kind].Count && last; i++)
                last = table[_items[item.Kind][i].From].ReportID != c.ReportID;
            if (last && _length[report] > end) Constant(item.Kind, _length[report] - end);
        }

        private void Usages(in HidPpCap c)
        {
            if (c.IsRange)
            {
                UsageOf(UsageMinimum, c.UsagePage, c.UsageMin);
                // Windows cuts a range at the fields its item has left. One
                // without a field is stored to end before it begins.
                UsageOf(UsageMaximum, c.UsagePage, c.ReportCount == 0 ? (ushort)(c.UsageMin + 1) : c.UsageMax);
            }
            else UsageOf(Usage, c.UsagePage, c.UsageMin);

            if (c.IsDesignatorRange)
            {
                Unsigned(DesignatorMinimum, c.DesignatorMin);
                Unsigned(DesignatorMaximum, c.DesignatorMax);
            }
            else if (c.DesignatorMin != 0) Unsigned(DesignatorIndex, c.DesignatorMin);
            if (c.IsStringRange)
            {
                Unsigned(StringMinimum, c.StringMin);
                Unsigned(StringMaximum, c.StringMax);
            }
            else if (c.StringMin != 0) Unsigned(StringIndex, c.StringMin);
        }

        /// <summary>A usage with four bytes names its page itself.</summary>
        private void UsageOf(byte prefix, ushort page, ushort usage)
        {
            if (page == _page) Unsigned(prefix, usage);
            else Short(_out, prefix, (uint)page << 16 | usage, 4);
        }

        private void Constant(int kind, int bits) => HidDescriptorReconstructor.Constant(_out, kind, bits);

        private void Page(ushort page)
        {
            if (page != _page) Unsigned(UsagePage, _page = page);
        }

        private void Range(int min, int max, int physicalMin, int physicalMax, int size)
        {
            Short(_out, LogicalMinimum, (uint)min, Bytes(min));
            Short(_out, LogicalMaximum, (uint)max, MaximumBytes(min, max, size));
            var physical = (physicalMin, physicalMax, MaximumBytes(physicalMin, physicalMax, size));
            if (physical == _physical) return;
            Short(_out, PhysicalMinimum, (uint)physicalMin, Bytes(physicalMin));
            Short(_out, PhysicalMaximum, (uint)physicalMax, physical.Item3);
            _physical = physical;
        }

        private static int Bytes(int value) => value is >= sbyte.MinValue and <= sbyte.MaxValue ? 1 : value is >= short.MinValue and <= short.MaxValue ? 2 : 4;

        /// <summary>A range from 0 to 65535 is often written with a maximum of
        /// two bytes, FF FF. Windows stores that as -1, and every reader takes
        /// a maximum below its minimum without a sign, in the bytes it was
        /// written with. So it is written with the bytes of the field: one FF
        /// would be 255.</summary>
        private static int MaximumBytes(int min, int max, int size) =>
            max >= min ? Bytes(max) : Math.Max(Bytes(max), size <= 8 ? 1 : size <= 16 ? 2 : 4);

        private void Unsigned(byte prefix, uint value) => HidDescriptorReconstructor.Unsigned(_out, prefix, value);
    }
}
