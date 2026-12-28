// The report descriptor HMDeviceExtractor rebuilds from the parsed form
// Windows keeps of it (HidDescriptorReconstructor).
//
// The parsed form is made here, field by field, after hid_pp_cap and its
// neighbors in HIDAPI's windows/hidapi_descriptor_reconstruct.h (0.14.0,
// lines 107 to 232). The end of a cap is a union: a button cap has its
// logical range at bytes 0 and 4, a value cap has a null-state flag there and
// its logical range at bytes 4 and 8. A reader that takes the second layout
// for both gives an array its maximum for a minimum, and 0 for a maximum.
// Each expected descriptor is worked out by hand from the caps.
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using HIDMaestro.Internal;

internal static partial class Program
{
    /// <summary>One cap of the parsed form. <c>At</c> is the first bit of the
    /// field in its report, behind the byte the report ID has.</summary>
    sealed record Cap(int Kind, ushort Page, byte Id, int At, ushort Size, ushort Count, uint Flags,
                      ushort UsageMin, ushort UsageMax, bool Button, int Min, int Max,
                      int PhysicalMin = 0, int PhysicalMax = 0, bool OneOfAList = false);

    /// <summary>The parsed form of one application collection, a joystick,
    /// with these caps in the order of their report kinds, and
    /// <paramref name="spare"/> unused bytes at the end of its reports.</summary>
    static byte[] Preparsed(int spare, Cap[] caps)
    {
        const int Header = 44, CapBytes = 104;
        var b = new byte[Header + caps.Length * CapBytes + 16];
        void U16(int at, int v) => BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(at), (ushort)v);
        void I32(int at, int v) => BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(at), v);
        "HidP KDR"u8.CopyTo(b);
        U16(8, 0x04);
        U16(10, 0x01);
        int next = 0, data = 0;
        for (int kind = 0; kind < 3; kind++)
        {
            int first = next, bits = 0;
            for (; next < caps.Length && caps[next].Kind == kind; next++)
            {
                var c = caps[next];
                int at = Header + next * CapBytes, last = data + c.UsageMax - c.UsageMin;
                bits = Math.Max(bits, c.At + c.Size * c.Count);
                U16(at, c.Page);
                b[at + 2] = c.Id;
                b[at + 3] = (byte)(c.At % 8);
                U16(at + 4, c.Size);
                U16(at + 6, c.Count);
                U16(at + 8, 1 + c.At / 8);
                U16(at + 10, c.Size * c.Count);
                I32(at + 12, (int)c.Flags);
                U16(at + 16, 1 + (c.At + c.Size * c.Count + 7) / 8);
                U16(at + 20, 0x01);
                U16(at + 22, 0x04);
                b[at + 24] = (byte)((c.OneOfAList ? 0x01 : 0) | (c.Button ? 0x04 : 0) | 0x08 | (c.UsageMax != c.UsageMin ? 0x10 : 0));
                U16(at + 60, c.UsageMin);
                U16(at + 62, c.UsageMax);
                U16(at + 72, data);
                U16(at + 74, last);
                if (c.Button)
                {
                    I32(at + 76, c.Min);
                    I32(at + 80, c.Max);
                }
                else
                {
                    I32(at + 80, c.Min);
                    I32(at + 84, c.Max);
                    I32(at + 88, c.PhysicalMin);
                    I32(at + 92, c.PhysicalMax);
                }
                data = last + 1;
            }
            int info = 16 + kind * 8;
            U16(info, first);
            U16(info + 2, next - first);
            U16(info + 4, next);
            U16(info + 6, bits == 0 ? 0 : 1 + (bits + 7) / 8 + spare);
        }
        U16(40, caps.Length * CapBytes);
        U16(42, 1);
        int link = Header + caps.Length * CapBytes;
        U16(link, 0x04);
        U16(link + 2, 0x01);
        I32(link + 12, 0x01);
        return b;
    }

    static string Rebuilt(int spare, Cap[] caps)
    {
        byte[] b = Preparsed(spare, caps);
        IntPtr p = Marshal.AllocHGlobal(b.Length);
        try
        {
            Marshal.Copy(b, 0, p, b.Length);
            return Convert.ToHexString(HidDescriptorReconstructor.Reconstruct(p));
        }
        finally { Marshal.FreeHGlobal(p); }
    }

    static void RebuiltDescriptors()
    {
        Console.WriteLine();
        Console.WriteLine("--- rebuilt: a descriptor from the parsed form Windows keeps of it ---");
        const int In = 0, Feature = 2;
        void Case(string name, string expected, int spare, params Cap[] caps)
        {
            string got = Rebuilt(spare, caps), want = "05010904A101" + expected + "C0";
            Check(name, got == want, got == want ? "" : $"rebuilt {got}, expected {want}");
        }

        // Windows keeps one cap for each usage of a list, the last one first.
        Cap State(ushort usage) => new(Feature, 0x0F, 2, 0, 8, 1, 0x00, usage, usage, true, 1, 3, OneOfAList: true);
        Cap[] states = { State(0x8E), State(0x8D), State(0x8C) };
        var ram = new Cap(Feature, 0x0F, 2, 0, 16, 1, 0x00, 0xAC, 0xAC, true, 0, 65535);

        // Positive control: neither a value nor a one-bit button lies where
        // the union's two layouts differ.
        Case("a 10-bit axis from -512 to 511, physically 0 to 1023, and 8 buttons",
             "8501" + "0930" + "1600FE" + "26FF01" + "3500" + "46FF03" + "750A" + "9501" + "8102" + "7506" + "9501" + "8103"
             + "0509" + "1901" + "2908" + "1500" + "2501" + "3500" + "4500" + "7501" + "9508" + "8102",
             0, new Cap(In, 0x01, 1, 0, 10, 1, 0x02, 0x30, 0x30, false, -512, 511, 0, 1023),
             new Cap(In, 0x09, 1, 16, 1, 8, 0x02, 0x01, 0x08, true, 0, 0));
        Case("an array of six keys, 0 to 101",
             "0507" + "1900" + "2965" + "1500" + "2565" + "7508" + "9506" + "8100",
             0, new Cap(In, 0x07, 0, 0, 8, 6, 0x00, 0x00, 0x65, true, 0, 101));
        Case("an array of three effect states, 1 to 3",
             "8502" + "050F" + "098C" + "098D" + "098E" + "1501" + "2503" + "7508" + "9501" + "B100",
             0, states);
        Case("an array of one usage, 0 to 65535",
             "8502" + "050F" + "09AC" + "1500" + "27FFFF0000" + "7510" + "9501" + "B100",
             0, ram);
        Case("the two arrays one behind the other, each with its own usages and range",
             "8502" + "050F" + "098C" + "098D" + "098E" + "1501" + "2503" + "7508" + "9501" + "B100"
             + "09AC" + "1500" + "27FFFF0000" + "7510" + "9501" + "B100",
             0, [.. states, ram with { At = 8 }]);
        Case("a button behind three unused bits at the start of its report",
             "8502" + "7503" + "9501" + "8103" + "050C" + "09B8" + "1500" + "2501" + "7501" + "9501" + "8102" + "7504" + "9501" + "8103",
             0, new Cap(In, 0x0C, 2, 3, 1, 1, 0x02, 0xB8, 0xB8, true, 0, 0));
        Case("a report without an ID, 5 bits and then two whole bytes unused",
             "0509" + "1901" + "2903" + "1500" + "2501" + "7501" + "9503" + "8102" + "7515" + "9501" + "8103",
             2, new Cap(In, 0x09, 0, 0, 1, 3, 0x02, 0x01, 0x03, true, 0, 0));
        // The usages of one item stand last one first, those of an item each
        // in order. A reader that puts neighbors of one kind together makes
        // the two triggers a stick.
        Cap Axis(ushort usage, int at) => new(In, 0x01, 1, at, 8, 1, 0x02, usage, usage, false, 0, 255);
        const string Byte = "1500" + "26FF00" + "7508";
        Case("a stick in one item, and two triggers with an item each",
             "8501" + "0930" + "0931" + Byte + "9502" + "8102" + "0932" + Byte + "9501" + "8102" + "0935" + Byte + "9501" + "8102",
             0, Axis(0x31, 8), Axis(0x30, 0), Axis(0x32, 16), Axis(0x35, 24));
        Case("an array from -1 to 1",
             "8502" + "050F" + "1901" + "2903" + "15FF" + "2501" + "7508" + "9501" + "B100",
             0, new Cap(Feature, 0x0F, 2, 0, 8, 1, 0x00, 0x01, 0x03, true, -1, 1));
    }
}
