// The descriptor HMDeviceExtractor rebuilds, held against Windows' own
// parser.
//
// Every program that asks Windows about a HID device reads the table the
// parser made of its descriptor. So the machine's own parser
// (WindowsParser.cs) parses a descriptor, HidDescriptorReconstructor rebuilds
// one from that table, the parser parses the rebuilt one, and the two tables
// have to be the same, every field and every length. That runs over
//   - every descriptor in the catalog, collection by collection,
//   - pads HidDescriptorBuilder makes, and
//   - descriptors made from fixed seeds, with the forms the catalog has few
//     of: collections in collections, lists beside lists, usages of other
//     pages, strings, designators and odd widths.
// Then the SDK reads both, since Windows' table does not tell it everything:
// a maximum of FF FF and one of FF are the same to Windows, and 65535 and 255
// to a reader of the descriptor. The profile HMDeviceExtractor gives for each
// catalog device has the reports, sticks, triggers, hat and buttons of the
// device's own.
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using HIDMaestro;
using HIDMaestro.Internal;

internal static partial class Program
{
    const int TableCap = 104, TableHeader = 44, TableCollection = 16;

    static byte[] Rebuild(byte[] table)
    {
        // The parser's own allocation is larger than the length it states,
        // and the table is read by pointer, so nothing may lie behind it
        // that looks like more of it.
        IntPtr p = Marshal.AllocHGlobal(table.Length + 256);
        try
        {
            Marshal.Copy(new byte[table.Length + 256], 0, p, table.Length + 256);
            Marshal.Copy(table, 0, p, table.Length);
            return HidDescriptorReconstructor.Reconstruct(p);
        }
        finally { Marshal.FreeHGlobal(p); }
    }

    static int U16(byte[] b, int at) => BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(at));

    /// <summary>The first difference between two tables, or null. Left out are
    /// the room a kind of report has beyond its entries, and the items the
    /// parser does not know, which it keeps in a cap's bytes 27 to 59.</summary>
    static string? FirstDifference(byte[] a, byte[] b)
    {
        if (!a.AsSpan(8, 8).SequenceEqual(b.AsSpan(8, 8))) return "the usage";
        for (int kind = 0; kind < 3; kind++)
        {
            int at = 16 + 8 * kind, n = U16(a, at + 4) - U16(a, at);
            if (U16(b, at + 4) - U16(b, at) != n) return $"kind {kind} has {U16(b, at + 4) - U16(b, at)} entries for {n}";
            if (U16(a, at + 6) != U16(b, at + 6)) return $"kind {kind} is {U16(b, at + 6)} bytes long for {U16(a, at + 6)}";
            for (int i = 0; i < n; i++)
            {
                var x = a.AsSpan(TableHeader + TableCap * (U16(a, at) + i), TableCap);
                var y = b.AsSpan(TableHeader + TableCap * (U16(b, at) + i), TableCap);
                for (int k = 0; k < TableCap; k++)
                    if (x[k] != y[k] && (k is < 27 or > 59 || (k == 27 && (x[k] & 0x0F) != (y[k] & 0x0F))))
                        return $"kind {kind} entry {i} byte {k} is {y[k]:X2} for {x[k]:X2}";
            }
        }
        int collections = U16(a, 42);
        if (U16(b, 42) != collections) return $"{U16(b, 42)} collections for {collections}";
        return a.AsSpan(TableHeader + U16(a, 40), TableCollection * collections)
                .SequenceEqual(b.AsSpan(TableHeader + U16(b, 40), TableCollection * collections)) ? null : "a collection";
    }

    /// <summary>What is wrong with the rebuilt form of each application
    /// collection of a descriptor, none when all is well. Null for a
    /// descriptor Windows refuses.</summary>
    static List<string>? Faults(byte[] descriptor, out int collections)
    {
        collections = 0;
        var tables = WindowsParser.Tables(descriptor);
        if (tables == null) return null;
        collections = tables.Count;
        var faults = new List<string>();
        for (int i = 0; i < tables.Count; i++)
        {
            byte[] rebuilt;
            try { rebuilt = Rebuild(tables[i]); }
            catch (InvalidOperationException e) { faults.Add($"collection {i}: {e.Message}"); continue; }
            var again = WindowsParser.Tables(rebuilt);
            string? fault = again == null ? $"Windows refuses {Convert.ToHexString(rebuilt)}"
                : again.Count != 1 ? $"{again.Count} collections" : FirstDifference(tables[i], again[0]);
            if (fault != null) faults.Add($"collection {i}: {fault}");
        }
        return faults;
    }

    /// <summary>Every report descriptor the catalog holds, whatever key it
    /// stands under, with the name of its file.</summary>
    static IEnumerable<(string Name, byte[] Descriptor)> CatalogDescriptors()
    {
        var sdk = typeof(HMContext).Assembly;
        foreach (string resource in sdk.GetManifestResourceNames().Where(r => r.EndsWith(".json", StringComparison.Ordinal)))
        {
            using var stream = sdk.GetManifestResourceStream(resource)!;
            using var json = JsonDocument.Parse(stream);
            foreach (var found in In(resource, json.RootElement)) yield return found;
        }
        static IEnumerable<(string, byte[])> In(string name, JsonElement e)
        {
            if (e.ValueKind == JsonValueKind.Array)
                foreach (var x in e.EnumerateArray())
                    foreach (var found in In(name, x)) yield return found;
            if (e.ValueKind != JsonValueKind.Object) yield break;
            foreach (var p in e.EnumerateObject())
            {
                foreach (var found in In(name, p.Value)) yield return found;
                if (p.Name is not ("descriptor" or "nativeDescriptor" or "reportDescriptor") || p.Value.ValueKind != JsonValueKind.String) continue;
                // A model names a USB descriptor's type under the same key.
                string hex = p.Value.GetString()!.Replace(" ", "");
                if (hex.Length > 0 && hex.All(char.IsAsciiHexDigit)) yield return ($"{name} {p.Name}", Convert.FromHexString(hex));
            }
        }
    }

    /// <summary>What the SDK reads in each report of a descriptor, its length
    /// and its fields. Left out is what Windows does not keep: the range of a
    /// one-bit button, a usage with the ID 0, which names nothing, how many
    /// bytes a maximum of all ones had, and which usages the fields of an item
    /// get that names more than it has fields (amazon-luna-ble's report
    /// 0xF5).</summary>
    static Dictionary<(HidReportKind Kind, byte Id), (int Bytes, List<string> Fields)> Reports(byte[] descriptor)
    {
        var reports = new Dictionary<(HidReportKind, byte), (int, List<string>)>();
        foreach (var report in HidReportMap.Parse(descriptor).Reports)
        {
            var lines = new List<string>();
            foreach (var f in report.Fields.Where(f => !f.Constant))
            {
                string max = f.BitSize > 16 && f.LogicalMin >= 0 && f.LogicalMax is 255 or 65535 or int.MaxValue ? "all ones" : f.LogicalMax.ToString();
                string what = f.Variable && f.BitSize == 1 ? "" : $", {f.LogicalMin} to {max}{(f.Relative ? ", relative" : "")}";
                var usages = f.Usages.Where(r => r.Count > 1 || HidField.IdOf(r.Min) != 0)
                                     .SelectMany(r => Enumerable.Range(0, r.Count).Select(i => r.Min + (uint)i)).ToList();
                if (f.Variable)
                    for (int i = 0; i < f.Count; i++)
                        lines.Add((usages.Count == 0 ? "no usage" : usages.Count > f.Count ? Any : usages[Math.Min(i, usages.Count - 1)].ToString("X"))
                                  + $" at bit {f.BitOffset + i * f.BitSize}, {f.BitSize} wide{what}");
                else
                    lines.Add($"list at bit {f.BitOffset}, {f.Count} of {f.BitSize}{what}: {string.Join(" ", usages.Select(u => u.ToString("X")))}");
            }
            reports[(report.Kind, report.ReportId)] = (report.FrameBytes, lines);
        }
        return reports;
    }

    const string Any = "any usage";

    static bool SameField(string own, string back) =>
        own == back || (own.StartsWith(Any, StringComparison.Ordinal) && back.EndsWith(own[Any.Length..], StringComparison.Ordinal));

    /// <summary>Which fields the SDK takes for the sticks, the triggers, the
    /// hat and the buttons.</summary>
    static string Controls(byte[] descriptor)
    {
        var pad = HidReportBuilder.Parse(descriptor);
        string At(HidReportBuilder.InputField? f) => f == null ? "none" : f.BitOffset.ToString();
        return $"report {pad.InputReportId}, sticks {At(pad.LeftStickX)} {At(pad.LeftStickY)}, {At(pad.RightStickX)} {At(pad.RightStickY)}, "
            + $"{At(pad.ThirdStickX)} {At(pad.ThirdStickY)}, {At(pad.FourthStickX)} {At(pad.FourthStickY)}, "
            + $"triggers {At(pad.LeftTrigger)} {At(pad.RightTrigger)} {At(pad.CombinedTrigger)}, hat {At(pad.HatSwitch)}, "
            + $"buttons {string.Join(" ", pad.Buttons.Concat(pad.VendorButtonBits).Select(At))}, "
            + $"axes {string.Join(" ", pad.AxisFields.Select(a => $"{a.Key} {At(a.Value)}"))}";
    }

    /// <summary>The first thing the SDK reads otherwise in a descriptor that
    /// came back, or null. <paramref name="whole"/>: the device has one
    /// application collection, so every report has to be there. Of a device
    /// with several, Windows gives each on its own. <paramref name="known"/>:
    /// the catalog has the device, and with it what Windows does not keep, the
    /// length of a report that is not the longest and the place of unused bits
    /// before the first field.</summary>
    static string? ReadOtherwise(byte[] own, byte[] back, bool whole, bool known)
    {
        var a = Reports(own);
        var b = Reports(back);
        foreach (var (report, r) in b)
        {
            string name = $"{report.Kind} report {report.Id}";
            if (!a.TryGetValue(report, out var o)) return $"{name} is new";
            for (int i = 0; i < Math.Max(o.Fields.Count, r.Fields.Count); i++)
            {
                string want = i < o.Fields.Count ? o.Fields[i] : "nothing", got = i < r.Fields.Count ? r.Fields[i] : "nothing";
                if (!SameField(want, got)) return $"{name} has \"{got}\" for \"{want}\"";
            }
            if (known && o.Bytes != r.Bytes) return $"{name} has {r.Bytes} bytes for {o.Bytes}";
        }
        if (!whole) return null;
        foreach (var (report, o) in a)
            if ((known || o.Fields.Count > 0) && !b.ContainsKey(report)) return $"{report.Kind} report {report.Id} is missing";
        // The SDK takes the controls from the first input report that has any.
        if (!known && !a.Keys.Where(k => k.Kind == HidReportKind.Input).SequenceEqual(b.Keys.Where(k => k.Kind == HidReportKind.Input))) return null;
        string x = Controls(own), y = Controls(back);
        return x == y ? null : $"\"{y}\" for \"{x}\"";
    }

    /// <summary>The descriptor of the profile HMDeviceExtractor gives for a
    /// connected device: the device a catalog profile describes, and the
    /// table Windows has of one of its application collections.</summary>
    static byte[] Extracted(ControllerProfile p, byte[] table, ushort? productId = null) =>
        HMDeviceExtractor.FromDevice(new HidDeviceEnumerator.RawHidDevice
        {
            DevicePath = @"\\?\HID#HIDCLASS#check",
            VendorId = p.VendorId,
            ProductId = productId ?? p.ProductId,
            ProductString = p.ProductString,
            ManufacturerString = p.ManufacturerString,
            TopLevelUsage = (ushort)U16(table, 8),
            TopLevelUsagePage = (ushort)U16(table, 10),
            ReconstructedDescriptor = Rebuild(table),
        }, HidDeviceEnumerator.BusFromIds(Array.Empty<string>(), Array.Empty<string>())).Inner.GetDescriptorBytes()!;

    static void WindowsTables()
    {
        Console.WriteLine();
        Console.WriteLine("--- tables: Windows makes the same table of the rebuilt descriptor as of the device's own ---");
        bool loaded = WindowsParser.TryLoad(out string why);
        Check($"Windows' HID parser loads in this process from {WindowsParser.ImagePath}", loaded, why);
        if (!loaded) return;

        // Positive control: the comparison sees one bit of a range and one
        // byte of a length.
        byte[] pad = new HidDescriptorBuilder().Gamepad().AddStick("Left").AddTrigger("Left").AddTrigger("Right").AddButtons(8).Build();
        byte[] table = WindowsParser.Tables(pad)![0], range = (byte[])table.Clone(), length = (byte[])table.Clone();
        range[TableHeader + 84] ^= 1;
        length[22] ^= 1;
        Check("control: a table with another range or another length is told apart",
              FirstDifference(table, table) == null && FirstDifference(table, range) != null && FirstDifference(table, length) != null);

        int compared = 0, refused = 0;
        var bad = new List<string>();
        foreach (var (name, descriptor) in CatalogDescriptors())
        {
            var faults = Faults(descriptor, out int collections);
            if (faults == null) refused++;
            else bad.AddRange(faults.Select(f => $"{name} {f}"));
            compared += collections;
        }
        Check($"catalog: {compared} collections come back with the table of the device's own ({refused} descriptors Windows refuses left out)",
              compared > 300 && bad.Count == 0, string.Join(" | ", bad.Take(3)));

        int extracted = 0;
        bad.Clear();
        foreach (var p in ProfileDatabase.LoadEmbedded().All)
        {
            if (p.GetDescriptorBytes() is not { Length: > 0 } own || WindowsParser.Tables(own) is not { } tables) continue;
            foreach (byte[] one in tables)
            {
                extracted++;
                if (ReadOtherwise(own, Extracted(p, one), tables.Count == 1, known: true) is { } otherwise) bad.Add($"{p.Id}: {otherwise}");
            }
        }
        Check($"extracted: the SDK reads the same reports, sticks, triggers, hat and buttons in the profiles of {extracted} catalog devices",
              extracted > 300 && bad.Count == 0, string.Join(" | ", bad.Take(3)));

        // The end of the Switch Pro's report 0x30 on USB, 52 unused bytes, is
        // not in Windows' table, since other reports are as long. It comes
        // from the catalog, and only for that device.
        var pro = ProfileDatabase.LoadEmbedded().All.First(p => p.Id == "switch-pro-usb");
        byte[] proTable = WindowsParser.Tables(pro.GetDescriptorBytes()!)![0];
        int Bytes(ushort? productId) => Reports(Extracted(pro, proTable, productId))[(HidReportKind.Input, 0x30)].Bytes;
        int known = Bytes(null), unknown = Bytes(0x0001);
        Check("extracted: the unused end of a report that is not the longest comes from the catalog", known == 64 && unknown == 12, $"{known} bytes, {unknown} under another product ID");

        foreach (var (name, made) in new (string, HidDescriptorBuilder)[]
        {
            ("two sticks, two triggers, a hat and 11 buttons", new HidDescriptorBuilder().Gamepad()
                .AddStick("Left").AddStick("Right").AddTrigger("Left").AddTrigger("Right").AddHat().AddButtons(11)),
            ("a stick, two triggers and the force feedback block", new HidDescriptorBuilder().Joystick()
                .AddStick("Left").AddTrigger("Left", 16).AddTrigger("Right", 16).AddButtons(8).AddPidFfbBlock()),
            ("two sticks of one size side by side", new HidDescriptorBuilder().Gamepad()
                .AddStick("Left", 8).AddStick("Right", 8).AddButtons(16)),
            ("a stick, a report of the program's own and the force feedback block", new HidDescriptorBuilder().Gamepad()
                .AddStick("Left").AddRaw(Convert.FromHexString("0600FF85010901150026FF00750895048102")).AddPidFfbBlock()),
            ("the force feedback block and a report of the program's own with a stick", new HidDescriptorBuilder().Gamepad()
                .AddButtons(8).AddPidFfbBlock().AddRaw(Convert.FromHexString("0600FF85020901150026FF00750895048102")).AddStick("Left")),
            // Windows counts a report's bits in 16 bits: the last length it
            // keeps, the two it states as 0, and more than 32,767 fields,
            // which a signed 16-bit count does not hold.
            ("a report of 8,191 bytes", new HidDescriptorBuilder().Gamepad().AddRaw(Convert.FromHexString("0600FF0901150026FF007508" + "96FF1F8102"))),
            ("a report of 8,192 bytes", new HidDescriptorBuilder().Gamepad().AddRaw(Convert.FromHexString("0600FF0901150026FF007508" + "9600208102"))),
            ("a report of 16,384 bytes", new HidDescriptorBuilder().Gamepad().AddRaw(Convert.FromHexString("0600FF0901150026FF007508" + "9600408102"))),
            ("a report of 40,000 one-bit fields", new HidDescriptorBuilder().Gamepad().AddRaw(Convert.FromHexString("0600FF0901150025017501" + "96409C8102"))),
            ("a report of 40,000 bytes", new HidDescriptorBuilder().Gamepad().AddRaw(Convert.FromHexString("0600FF0901150026FF007508" + "96409C8102"))),
        })
        {
            byte[] descriptor = made.Build();
            var faults = Faults(descriptor, out int collections);
            string? fault = faults == null ? "Windows refuses it" : faults.Count > 0 ? faults[0]
                : ReadOtherwise(descriptor, Rebuild(WindowsParser.Tables(descriptor)![0]), whole: true, known: true);
            Check($"built: {name} comes back as it was", collections == 1 && fault == null, fault ?? "");
        }

        // Constant fields that name a usage leave it to the next item, whose
        // entry can stand in the place of another kind of report's. That
        // field is lost, and the others have to stay where they are.
        foreach (var (what, hex, want) in new[]
        {
            ("the feature's", "0600FF0901A101150026FF00750809109504810209109504910209109504B10295018101950109308101950209409102C0",
             "0600FF0901A1010910150026FF007508950481027508950281030910150026FF0075089504910209300940150026FF0075089502910275089504B103C0"),
            ("the input's buttons", "05010904A1010509150025017501950819012908910105091500250175019508190D2914810205011500256475089501193029309102C0",
             "05010904A1017508950191031930293015002564750895019102750895018103C0"),
            ("one button in the middle of a list", "05010904A10105091500250175019508090B090C090D090E090F09109101050915002501750195081902290981020501150025647504950609358102050115002564750495040935910205091500250175019508191129188102C0",
             "05010904A1010509090B090C090D15002501750195038102750195018103090F091019022903150025017501950481020501093515002564750495068102050919112918150025017501950881027508950191030501093515002564750495049102C0"),
        })
        {
            byte[] back = Rebuild(WindowsParser.Tables(Convert.FromHexString(hex))![0]);
            Check($"an entry in the place of {what}: that field is constant bits, and the others keep their places",
                  Convert.ToHexString(back) == want && WindowsParser.Tables(back)?.Count == 1, Convert.ToHexString(back));
        }
        var none = Faults(Convert.FromHexString("0904A101150025FF750095010901810209118102C0"), out _);
        Check("two items of no bits side by side stay two", none is { Count: 0 }, none == null ? "Windows refuses it" : string.Join(" | ", none));
        byte[] astray = WindowsParser.Tables(new HidDescriptorBuilder().Gamepad().AddStick("Left").Build())![0];
        int other = 0;
        for (int i = HidPreparsedLayout.OffsetCapsArrayStart; i < astray.Length; i++)
        {
            byte kept = astray[i];
            astray[i] ^= 0xFF;
            try { Rebuild(astray); }
            catch (InvalidOperationException) { }
            catch (Exception) { other++; }
            astray[i] = kept;
        }
        Check("a damaged table gives a descriptor or an InvalidOperationException", other == 0, $"{other} of {astray.Length} bytes");

        const int Seeds = 4000;
        int same = 0;
        bad.Clear();
        for (int seed = 1; seed <= Seeds; seed++)
        {
            byte[] descriptor = new MadeUpDescriptor(seed).Make();
            var faults = Faults(descriptor, out _);
            string? fault = faults == null ? "Windows refuses it" : faults.Count > 0 ? faults[0]
                : ReadOtherwise(descriptor, Rebuild(WindowsParser.Tables(descriptor)![0]), whole: true, known: false);
            if (fault == null) same++;
            else bad.Add($"seed {seed}: {fault}, {Convert.ToHexString(descriptor)}");
        }
        Check($"made up: {same} of {Seeds} descriptors come back with the same table and the same fields", same == Seeds, string.Join(" | ", bad.Take(2)));
        Check("Windows' parser called nothing this process does not answer", WindowsParser.UnexpectedCalls == 0, $"{WindowsParser.UnexpectedCalls} calls");
    }

    /// <summary>A descriptor of one application collection that Windows
    /// accepts, the same one for the same seed. Two forms are left out, a
    /// constant list that names its usages and a list with more ranges of
    /// usages than it has fields: Windows keeps neither whole.</summary>
    sealed class MadeUpDescriptor
    {
        readonly Random _r;
        readonly List<byte> _out = new();
        readonly byte[] _ids;
        readonly Dictionary<(int Kind, byte Id), int> _bits = new();
        int _page = -1, _id;

        public MadeUpDescriptor(int seed)
        {
            _r = new Random(seed);
            _ids = _r.Next(3) == 0 ? new byte[] { 0 } : _r.Next(2) == 0 ? new byte[] { 1 } : new byte[] { 1, 2, (byte)_r.Next(3, 200) };
        }

        bool OneIn(int n) => _r.Next(n) == 0;

        void Raw(int prefix, long value, int bytes)
        {
            _out.Add((byte)(prefix | (bytes == 4 ? 3 : bytes)));
            for (int i = 0; i < bytes; i++) _out.Add((byte)(value >> (8 * i)));
        }

        void Unsigned(int prefix, long v) => Raw(prefix, v, v <= 0xFF ? 1 : v <= 0xFFFF ? 2 : 4);
        void Signed(int prefix, long v) => Raw(prefix, v, v is >= -128 and <= 127 ? 1 : v is >= -32768 and <= 32767 ? 2 : 4);

        void Page(int page)
        {
            if (page == _page && !OneIn(4)) return;
            Unsigned(0x04, _page = page);
        }

        void Id(byte id)
        {
            if (id != 0 && id != _id) Unsigned(0x84, _id = id);
        }

        void Main(int kind, int flags) => Unsigned(kind == 0 ? 0x80 : kind == 1 ? 0x90 : 0xB0, flags);

        void Sized(int size, int count)
        {
            Unsigned(0x74, size);
            Unsigned(0x94, count);
        }

        public byte[] Make()
        {
            Page(OneIn(6) ? 0xFF00 : 1);
            Unsigned(0x08, OneIn(2) ? 4 : 5);
            Unsigned(0xA0, 1);
            Body(0, _r.Next(1, 8));
            // Windows takes a report only when it ends on a whole byte. A kind
            // of report with constant bits alone keeps no ID, so one button
            // more keeps every report known.
            foreach (var ((kind, id), bits) in _bits.ToArray())
            {
                Id(id);
                Page(9);
                Unsigned(0x08, 60);
                Signed(0x14, 0);
                Signed(0x24, 1);
                Sized(1, 1);
                Main(kind, 2);
                int rest = (8 - (bits + 1) % 8) % 8;
                if (rest == 0) continue;
                Sized(rest, 1);
                Main(kind, 3);
            }
            _out.Add(0xC0);
            return _out.ToArray();
        }

        void Body(int depth, int things)
        {
            for (int i = 0; i < things; i++)
            {
                if (depth == 3 || !OneIn(4)) { Field(); continue; }
                Page(OneIn(3) ? 0xFF00 : 1);
                if (!OneIn(4)) Unsigned(0x08, _r.Next(1, 0x40));
                Unsigned(0xA0, _r.Next(3));
                Body(depth + 1, _r.Next(1, 4));
                _out.Add(0xC0);
            }
        }

        /// <summary>That many usages from <paramref name="usage"/> on, as
        /// single ones and ranges, some of another page.</summary>
        void Usages(int usage, int many)
        {
            while (many > 0)
            {
                long far = OneIn(6) ? (long)_r.Next(1, 4) << 16 : 0;
                int n = many > 1 && OneIn(3) ? _r.Next(2, Math.Min(many, 9) + 1) : 1;
                void One(int prefix, int u) { if (far != 0) Raw(prefix, far | (uint)u, 4); else Unsigned(prefix, u); }
                if (n == 1) One(0x08, usage);
                else { One(0x18, usage); One(0x28, usage + n - 1); }
                many -= n;
                usage += n + _r.Next(3);
            }
        }

        void Strings(int prefix, int count)
        {
            int first = _r.Next(1, 9);
            if (OneIn(2)) { Unsigned(prefix, first); return; }
            Unsigned(prefix + 0x10, first);
            Unsigned(prefix + 0x20, first + count - 1);
        }

        void Field()
        {
            int kind = _r.Next(5) switch { 0 => 1, 1 => 2, _ => 0 };
            byte id = _ids[_r.Next(_ids.Length)];
            Id(id);
            int at = _bits.GetValueOrDefault((kind, id)), size, count;
            bool physical = OneIn(4), unit = OneIn(5);
            if (physical) { Signed(0x34, _r.Next(-50, 50)); Signed(0x44, _r.Next(51, 40000)); }
            if (unit) { Unsigned(0x54, _r.Next(16)); Unsigned(0x64, 0x11 * _r.Next(1, 5)); }
            switch (_r.Next(7))
            {
                case 0: // unused bits
                    (size, count) = (_r.Next(1, 40), _r.Next(1, 4));
                    Sized(size, count);
                    Main(kind, 3);
                    break;
                case 1: // a list
                {
                    if (at % 8 != 0) { (size, count) = (8 - at % 8, 1); Sized(size, 1); Main(kind, 3); break; }
                    int[] sizes = { 8, 8, 8, 16, 32 };
                    (size, count) = (sizes[_r.Next(sizes.Length)], _r.Next(1, 7));
                    Page(new[] { 0x07, 0x0C, 0x0F, 0xFF00 }[_r.Next(4)]);
                    int names = _r.Next(1, 12), first = _r.Next(3) - 1;
                    Usages(_r.Next(1, 40), names);
                    Signed(0x14, first);
                    Signed(0x24, first + names - 1);
                    Sized(size, count);
                    Main(kind, OneIn(4) ? 0x40 : 0);
                    break;
                }
                case 2: // buttons, some without a usage of their own
                case 3:
                    (size, count) = (OneIn(8) ? 2 : 1, _r.Next(1, 20));
                    Page(new[] { 9, 9, 0x0C, 1 }[_r.Next(4)]);
                    if (OneIn(4)) Strings(0x78, count);
                    if (OneIn(5)) Strings(0x38, count);
                    Usages(_r.Next(0x80, 0x90), OneIn(4) ? Math.Max(1, count - _r.Next(1, 4)) : count);
                    Signed(0x14, 0);
                    Signed(0x24, 1);
                    Sized(size, count);
                    Main(kind, OneIn(5) ? 6 : 2);
                    break;
                default: // axes, in one item or one item each
                {
                    int[] sizes = { 8, 16, 10, 12, 4, 32, 3, 24 }, flags = { 2, 2, 2, 6, 0x42, 0x102, 0x82, 0x22, 0x12, 0x0A };
                    (size, count) = (sizes[_r.Next(sizes.Length)], _r.Next(1, 5));
                    int flag = flags[_r.Next(flags.Length)], usage = _r.Next(0x30, 0x36);
                    bool one = OneIn(2);
                    Page(OneIn(4) ? 2 : 1);
                    if (OneIn(5)) { Signed(0x14, _r.Next(5)); Signed(0x24, _r.Next(5, 8)); }
                    // 0 to 255 and 0 to 65535 in one and in two bytes, as
                    // many devices write them.
                    else if (OneIn(3) && size is 8 or 16) { Signed(0x14, 0); Raw(0x24, (1 << size) - 1, size / 8); }
                    else if (OneIn(2)) { Signed(0x14, 0); Signed(0x24, (1L << Math.Min(size, 31)) - 1); }
                    else { Signed(0x14, -(1L << (size - 1))); Signed(0x24, (1L << (size - 1)) - 1); }
                    Sized(size, one ? count : 1);
                    if (one) Usages(usage, OneIn(4) ? Math.Max(1, count - 1) : count);
                    for (int i = 0; i < (one ? 1 : count); i++)
                    {
                        if (!one) Unsigned(0x08, usage + i);
                        Main(kind, flag);
                    }
                    break;
                }
            }
            if (physical) { Signed(0x34, 0); Signed(0x44, 0); }
            if (unit) { Unsigned(0x54, 0); Unsigned(0x64, 0); }
            _bits[(kind, id)] = at + size * count;
        }
    }
}
