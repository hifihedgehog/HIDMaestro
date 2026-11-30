// v1.3.5: Sony BT extended-output round-trip regression probe.
//
// Validates the bidirectional vendor-blob output codec on a Sony BT
// profile. Pure unit-test: no driver install, no virtual device.
//
// Coverage:
//   - HMOutputEncoder.Encode produces 78-byte Report 0x31 with declared
//     fields landing at the correct offsets per the JSON layout
//   - CRC32 footer with prefix [0xA2, 0x31] matches independent CRC computation
//   - VendorBlobCodec.Decode round-trips: decode(encode(x)) preserves
//     every declared field's value byte-for-byte
//   - Unset fields encode to zero; partial-field dictionaries don't crash
//   - Issue #80: report 0x31 in both framings (31 <tag> 10, state from
//     byte 3, and 31 02, state from byte 2) decodes to the same fields on
//     dualsense-bt, dualsense-bt-full and dualsense-edge-bt
//   - Issue #80: reports 0x32 to 0x39 that carry the state as packet 0x10
//     decode to the same fields, with their own CRC checked when whole
//
// Exit code 0 on all PASS, 1 on any FAIL.

using System;
using System.Collections.Generic;
using System.Linq;
using HIDMaestro;
using HIDMaestro.Internal;

internal sealed class Program
{
    public static int Main(string[] args)
    {
        Console.WriteLine("=== v1.3.5 Sony BT extended-output round-trip probe ===\n");

        using var ctx = new HMContext();
        ctx.LoadDefaultProfiles();

        var profile = ctx.GetProfile("dualsense-bt-full")
            ?? throw new Exception("missing dualsense-bt-full profile");

        if (!profile.HasExtendedOutput)
        {
            Console.WriteLine("  FAIL: profile.HasExtendedOutput is false: extendedOutputReport not loaded from JSON");
            return 1;
        }

        var spec = profile.ExtendedOutputReport!;
        Console.WriteLine($"  Profile: {profile.Id}");
        Console.WriteLine($"  ExtendedOutputReport.reportId = 0x{spec.ReportIdByte:X2} (expected 0x31)");
        Console.WriteLine($"  ExtendedOutputReport.size     = {spec.Size} (expected 78)\n");

        int failures = 0;
        int total = 0;

        // ── Test 1: encode known values, verify byte placement ─────────
        var fields = new Dictionary<string, object>
        {
            { "btTag",           (byte)0x20 },
            { "validFlag0",      (byte)0xFF },
            { "validFlag1",      (byte)0xF7 },
            { "rightMotor",      (byte)200  },
            { "leftMotor",       (byte)64   },
            { "muteLed",         (byte)0x01 },
            { "validFlag2",      (byte)0x10 },
            { "lightbarSetup",   (byte)0x02 },
            { "ledBrightness",   (byte)0x80 },
            { "playerIndicator", (byte)0x05 },
            { "lightbar",        new byte[] { 0xFF, 0x00, 0x80 } },
        };

        var encoded = HMOutputEncoder.Encode(profile, fields);

        total++;
        bool sizePass = encoded.Length == 78;
        Console.WriteLine($"  [{(sizePass ? "PASS" : "FAIL")}] Encoded length = {encoded.Length} (expected 78)");
        if (!sizePass) failures++;

        var byteAssertions = new (int idx, byte expected, string name)[]
        {
            (0,  0x31, "Report ID"),
            (1,  0x20, "btTag"),
            (2,  0x10, "btFlag (constant 0x10: Sony BT framing)"),
            (3,  0xFF, "validFlag0"),
            (4,  0xF7, "validFlag1"),
            (5,  200,  "rightMotor"),
            (6,  64,   "leftMotor"),
            (11, 0x01, "muteLed"),
            (41, 0x10, "validFlag2"),
            (44, 0x02, "lightbarSetup"),
            (45, 0x80, "ledBrightness"),
            (46, 0x05, "playerIndicator"),
            (47, 0xFF, "lightbar.R"),
            (48, 0x00, "lightbar.G"),
            (49, 0x80, "lightbar.B"),
        };
        foreach (var (idx, expected, name) in byteAssertions)
        {
            total++;
            bool pass = encoded[idx] == expected;
            Console.WriteLine($"  [{(pass ? "PASS" : "FAIL")}] {name,-18} encoded[{idx,2}] = 0x{encoded[idx]:X2} (expected 0x{expected:X2})");
            if (!pass) failures++;
        }

        // ── Test 2: CRC32 footer matches independent computation ──────
        total++;
        uint observedCrc = (uint)encoded[74]
                         | ((uint)encoded[75] << 8)
                         | ((uint)encoded[76] << 16)
                         | ((uint)encoded[77] << 24);
        uint expectedCrc = ComputeCrc32(new byte[] { 0xA2, 0x31 }, encoded, 1, 73);
        bool crcPass = observedCrc == expectedCrc;
        Console.WriteLine($"  [{(crcPass ? "PASS" : "FAIL")}] CRC32 footer: observed=0x{observedCrc:X8} expected=0x{expectedCrc:X8}");
        if (!crcPass) failures++;

        // ── Test 3: decode round-trips byte-for-byte ──────────────────
        var (decoded, crcValid) = VendorBlobCodec.Decode(spec, encoded);
        total++;
        Console.WriteLine($"  [{(crcValid ? "PASS" : "FAIL")}] Decode CRC verification: crcValid={crcValid}");
        if (!crcValid) failures++;

        // Round-trip every declared field
        var roundTripFields = new (string semantic, object expected)[]
        {
            ("btTag",           (byte)0x20),
            ("validFlag0",      (byte)0xFF),
            ("validFlag1",      (byte)0xF7),
            ("rightMotor",      (byte)200),
            ("leftMotor",       (byte)64),
            ("muteLed",         (byte)0x01),
            ("validFlag2",      (byte)0x10),
            ("lightbarSetup",   (byte)0x02),
            ("ledBrightness",   (byte)0x80),
            ("playerIndicator", (byte)0x05),
        };
        foreach (var (semantic, expected) in roundTripFields)
        {
            total++;
            bool present = decoded.TryGetValue(semantic, out var observed);
            bool match = present && observed!.Equals(expected);
            Console.WriteLine($"  [{(match ? "PASS" : "FAIL")}] decode[{semantic}] = {observed ?? "(missing)"} (expected {expected})");
            if (!match) failures++;
        }

        // RGB array equality
        total++;
        bool rgbPresent = decoded.TryGetValue("lightbar", out var rgbObj);
        bool rgbMatch = rgbPresent && rgbObj is byte[] rgb
                     && rgb.Length == 3
                     && rgb[0] == 0xFF && rgb[1] == 0x00 && rgb[2] == 0x80;
        Console.WriteLine($"  [{(rgbMatch ? "PASS" : "FAIL")}] decode[lightbar] = " +
            (rgbObj is byte[] r ? $"[{r[0]:X2},{r[1]:X2},{r[2]:X2}]" : "(missing)") +
            " (expected [FF,00,80])");
        if (!rgbMatch) failures++;

        // ── Test 4: unset fields encode to zero ────────────────────────
        var minimal = new Dictionary<string, object>
        {
            { "rightMotor", (byte)128 },
        };
        var encMin = HMOutputEncoder.Encode(profile, minimal);
        total++;
        bool zeroPass = encMin[3] == 0 && encMin[4] == 0 && encMin[6] == 0 && encMin[44] == 0 && encMin[47] == 0;
        Console.WriteLine($"  [{(zeroPass ? "PASS" : "FAIL")}] Unset fields encode to zero (validFlag0/1=0, leftMotor=0, lightbar=0)");
        if (!zeroPass) failures++;

        total++;
        bool setPass = encMin[5] == 128;
        Console.WriteLine($"  [{(setPass ? "PASS" : "FAIL")}] Set field encodes correctly: rightMotor[5] = {encMin[5]} (expected 128)");
        if (!setPass) failures++;

        // Critical: byte 2 (btFlag) must be 0x10 even when consumer doesn't
        // pass it. Real Sony BT firmware silently drops the effect packet
        // if byte 2 is anything other than 0x10. Per dualsense-tester.
        total++;
        bool btFlagPass = encMin[2] == 0x10;
        Console.WriteLine($"  [{(btFlagPass ? "PASS" : "FAIL")}] btFlag default: encMin[2] = 0x{encMin[2]:X2} (expected 0x10 from JSON 'initial': 16)");
        if (!btFlagPass) failures++;

        // ── Test 5: bytes-passthrough for trigger effects ──────────────
        var withTriggers = new Dictionary<string, object>
        {
            { "rightTriggerEffect", new byte[] { 0x01, 0x10, 0x20, 0x30, 0x40, 0x50, 0x60, 0x70, 0x80, 0x90, 0xA0 } },
            { "leftTriggerEffect",  new byte[] { 0x21, 0x05, 0x0A, 0x0F, 0x14, 0x19, 0x1E, 0x23, 0x28, 0x2D, 0x32 } },
        };
        var encT = HMOutputEncoder.Encode(profile, withTriggers);

        total++;
        bool rtePass = encT[13] == 0x01 && encT[14] == 0x10 && encT[23] == 0xA0;
        Console.WriteLine($"  [{(rtePass ? "PASS" : "FAIL")}] rightTriggerEffect at bytes 13-23: encT[13..23] starts {encT[13]:X2} {encT[14]:X2} ... ends {encT[23]:X2}");
        if (!rtePass) failures++;

        total++;
        bool ltePass = encT[24] == 0x21 && encT[25] == 0x05 && encT[34] == 0x32;
        Console.WriteLine($"  [{(ltePass ? "PASS" : "FAIL")}] leftTriggerEffect at bytes 24-34: encT[24..34] starts {encT[24]:X2} {encT[25]:X2} ... ends {encT[34]:X2}");
        if (!ltePass) failures++;

        // Decode: bytes-passthrough should round-trip the byte arrays
        var (decT, _) = VendorBlobCodec.Decode(spec, encT);
        total++;
        bool decRtePass = decT.TryGetValue("rightTriggerEffect", out var rteObj)
            && rteObj is byte[] rte && rte.Length == 11 && rte[0] == 0x01 && rte[10] == 0xA0;
        Console.WriteLine($"  [{(decRtePass ? "PASS" : "FAIL")}] decode round-trip: rightTriggerEffect bytes preserved");
        if (!decRtePass) failures++;

        // ── Test 6 (issue #80): report 0x31 in both framings ─────────
        // The same state framed as SDL 3 writes it (31 <tag> 10, the state
        // from byte 3) and as SDL 2, DS4Windows, DualSense-Windows and duaLib
        // write it (31 02, the state from byte 2), each with its CRC over A2
        // and bytes 0 to 73, decodes to the same fields on every DualSense
        // Bluetooth profile. Enable bits 0x03 and motors 0x80 and 0x40 are
        // the ticket's case, the other state bytes all differ.
        var state = new byte[47];
        for (int k = 0; k < state.Length; k++) state[k] = (byte)(0x41 + k);
        state[0] = 0x03; state[1] = 0x15; state[2] = 0x80; state[3] = 0x40;
        string[] same = { "validFlag0", "validFlag1", "rightMotor", "leftMotor", "headphoneVolume", "speakerVolume",
                          "micVolume", "audioControlFlags", "muteLed", "rightTriggerEffect", "leftTriggerEffect",
                          "validFlag2", "lightbarSetup", "ledBrightness", "playerIndicator", "lightbar", "effectPayload" };
        foreach (var id in new[] { "dualsense-bt", "dualsense-bt-full", "dualsense-edge-bt" })
        {
            var p = ctx.GetProfile(id) ?? throw new Exception($"missing {id} profile");
            var s = p.ExtendedOutputReport!;
            var (dt, ct) = VendorBlobCodec.Decode(s, Framed(new byte[] { 0x31, 0x30, 0x10 }, state));
            var (df, cf) = VendorBlobCodec.Decode(s, Framed(new byte[] { 0x31, 0x02 }, state));
            var differ = same.Where(k => !(dt.TryGetValue(k, out var a) && df.TryGetValue(k, out var b) && Same(a, b))).ToList();
            bool tagFlag = dt.TryGetValue("btFlag", out var tf) && tf is byte tfb && tfb == 0x10;
            bool noFlag = !df.ContainsKey("btFlag");
            total++;
            bool pass = ct && cf && differ.Count == 0 && tagFlag && noFlag
                && Byte(dt, "validFlag0") == 0x03 && Byte(dt, "rightMotor") == 0x80 && Byte(dt, "leftMotor") == 0x40;
            Console.WriteLine($"  [{(pass ? "PASS" : "FAIL")}] {id}: crcValid {ct} and {cf}, validFlag0 0x{Byte(dt, "validFlag0"):X2} and 0x{Byte(df, "validFlag0"):X2}, " +
                $"motors 0x{Byte(dt, "rightMotor"):X2}/0x{Byte(dt, "leftMotor"):X2} and 0x{Byte(df, "rightMotor"):X2}/0x{Byte(df, "leftMotor"):X2}, " +
                $"{same.Length - differ.Count} of {same.Length} fields equal{(differ.Count == 0 ? "" : " (differ: " + string.Join(", ", differ) + ")")}, " +
                $"btFlag 0x10 in the tag framing {tagFlag}, absent in the flag framing {noFlag}");
            if (!pass) failures++;
        }

        // ── Test 7 (issue #80): the state in reports 0x32 to 0x39 ────
        // From byte 2 a carrier holds packets, each a tag (its ID with 0x80
        // set), a length and the data. Packet 0x10, tag 90, 63 bytes, holds
        // the state 0x31 has at bytes 3 to 49. 0x32 with the packet at byte
        // 2 (DS5Dongle, dualsense-bt-haptics), 0x33 with it behind an audio
        // packet, and 0x36 behind DS5Dongle's audio packet and cut at the
        // driver's 256 data bytes decode to the same fields as 0x31. A whole
        // carrier's CRC over A2 and its own bytes is compared (CrcChecked),
        // the cut one has none to compare and reads CrcChecked false with
        // CrcValid true, and a carrier without the state packet, or whose
        // state packet the cut reached, decodes nothing. The lengths come
        // from each profile's descriptor.
        var data63 = new byte[63];
        state.CopyTo(data63, 0);
        for (int k = state.Length; k < data63.Length; k++) data63[k] = (byte)(0xA0 + k);
        var statePacket = Packet(0x90, data63);
        var audioPacket = Packet(0x91, new byte[] { 0x11, 0x22, 0x33, 0x44, 0x55, 0x66, 0x77 });
        foreach (var id in new[] { "dualsense-bt", "dualsense-bt-full", "dualsense-edge-bt" })
        {
            var p = ctx.GetProfile(id) ?? throw new Exception($"missing {id} profile");
            var s = p.ExtendedOutputReport!;
            int Len(byte rid) => p.Inner.GetOrBuildReportMap().Find(HidReportKind.Output, rid)?.FrameBytes ?? 0;
            int l32 = Len(0x32), l33 = Len(0x33), l36 = Len(0x36);
            var (d31, _) = VendorBlobCodec.Decode(s, Framed(new byte[] { 0x31, 0x30, 0x10 }, state));
            var r32 = Carrier(0x32, l32, statePacket);
            var r33 = Carrier(0x33, l33, audioPacket, statePacket);
            var r36 = Carrier(0x36, l36, audioPacket, statePacket).AsSpan(0, 257).ToArray();
            var bad = (byte[])r32.Clone();
            bad[l32 - 1] ^= 0x01;
            bool k32 = VendorBlobCodec.TryDecodeCarried(s, r32, l32, out var d32, out bool c32, out bool h32);
            bool k33 = VendorBlobCodec.TryDecodeCarried(s, r33, l33, out var d33, out bool c33, out bool h33);
            bool k36 = VendorBlobCodec.TryDecodeCarried(s, r36, l36, out var d36, out bool c36, out bool h36);
            bool kBad = VendorBlobCodec.TryDecodeCarried(s, bad, l32, out _, out bool cBad, out bool hBad);
            bool kNone = VendorBlobCodec.TryDecodeCarried(s, Carrier(0x32, l32, audioPacket), l32, out _, out _, out _);
            bool k31 = VendorBlobCodec.TryDecodeCarried(s, Framed(new byte[] { 0x31, 0x30, 0x10 }, state), 78, out _, out _, out _);
            // A 230-byte packet ahead of the state puts its data at bytes 236
            // to 298, past the 257 bytes that arrive.
            var lateCut = Carrier(0x36, l36, Packet(0x92, new byte[230]), statePacket).AsSpan(0, 257).ToArray();
            bool kLate = VendorBlobCodec.TryDecodeCarried(s, lateCut, l36, out _, out _, out _);
            VendorBlobCodec.Decode(s, Framed(new byte[] { 0x31, 0x30, 0x10 }, state), out bool h31);
            int Equal(Dictionary<string, object>? d) => d == null ? 0 : same.Count(k => d31.TryGetValue(k, out var a) && d.TryGetValue(k, out var b) && Same(a, b));
            total++;
            bool pass = l32 == 142 && l33 == 206 && l36 == 398
                && k32 && k33 && k36 && kBad && !kNone && !k31 && !kLate
                && c32 && c33 && c36 && !cBad && h32 && h33 && !h36 && hBad && h31
                && Equal(d32) == same.Length && Equal(d33) == same.Length && Equal(d36) == same.Length
                && !d32.ContainsKey("btFlag") && Byte(d32, "btTag") == 0x40;
            Console.WriteLine($"  [{(pass ? "PASS" : "FAIL")}] {id}: lengths {l32}/{l33}/{l36}, fields equal to 0x31's " +
                $"{Equal(d32)}/{Equal(d33)}/{Equal(d36)} of {same.Length} for 0x32/0x33/0x36 cut at 257, crcValid {c32}/{c33}/{c36}, " +
                $"crcChecked {h32}/{h33}/{h36} (0x31 {h31}), broken CRC valid {cBad} checked {hBad}, " +
                $"without the state packet decoded {kNone}, state packet cut decoded {kLate}, 0x31 taken for a carrier {k31}");
            if (!pass) failures++;
        }

        // SDL 3's Bluetooth tickle, 31 02 and zeros with no CRC, reads in the
        // flag framing and fails its CRC check, so no consumer acts on it.
        {
            var tickle = new byte[78];
            tickle[0] = 0x31; tickle[1] = 0x02;
            var (dk, ck) = VendorBlobCodec.Decode(ctx.GetProfile("dualsense-bt")!.ExtendedOutputReport!, tickle);
            total++;
            bool pass = !ck && !dk.ContainsKey("btFlag") && Byte(dk, "validFlag0") == 0;
            Console.WriteLine($"  [{(pass ? "PASS" : "FAIL")}] SDL 3 tickle 31 02 with no CRC: crcValid {ck}, flag framing {!dk.ContainsKey("btFlag")}");
            if (!pass) failures++;
        }

        Console.WriteLine();
        if (failures == 0)
        {
            Console.WriteLine($"=== ALL PASS ({total} cases) ===");
            return 0;
        }
        Console.WriteLine($"=== FAIL: {failures}/{total} cases did not match ===");
        return 1;
    }

    private static readonly uint[] s_crc32Table = BuildCrc32Table();

    /// <summary>A 78-byte report 0x31: the framing's head, the 47 state
    /// bytes after it, zeros, and the CRC over A2 and bytes 0 to 73 at 74.</summary>
    private static byte[] Framed(byte[] head, byte[] state)
    {
        var r = new byte[78];
        head.CopyTo(r, 0);
        state.CopyTo(r, head.Length);
        uint crc = ComputeCrc32(new byte[] { 0xA2, 0x31 }, r, 1, 73);
        r[74] = (byte)crc; r[75] = (byte)(crc >> 8); r[76] = (byte)(crc >> 16); r[77] = (byte)(crc >> 24);
        return r;
    }

    /// <summary>One packet of a carrier's chain: its tag, its length, its data.</summary>
    private static byte[] Packet(byte tag, byte[] data)
    {
        var r = new byte[data.Length + 2];
        r[0] = tag;
        r[1] = (byte)data.Length;
        data.CopyTo(r, 2);
        return r;
    }

    /// <summary>A carrier of <paramref name="length"/> bytes: its ID, the
    /// sequence 0x40 in byte 1, the packets from byte 2, zeros, and its CRC
    /// over A2 and bytes 0 to length - 5 in its last four bytes.</summary>
    private static byte[] Carrier(byte id, int length, params byte[][] packets)
    {
        var r = new byte[length];
        r[0] = id;
        r[1] = 0x40;
        int at = 2;
        foreach (var p in packets) { p.CopyTo(r, at); at += p.Length; }
        uint crc = ComputeCrc32(new byte[] { 0xA2 }, r, 0, length - 4);
        r[length - 4] = (byte)crc; r[length - 3] = (byte)(crc >> 8); r[length - 2] = (byte)(crc >> 16); r[length - 1] = (byte)(crc >> 24);
        return r;
    }

    private static int Byte(Dictionary<string, object> d, string key) => d.TryGetValue(key, out var v) && v is byte b ? b : -1;

    private static bool Same(object a, object b) => a is byte[] x && b is byte[] y ? x.AsSpan().SequenceEqual(y) : Equals(a, b);

    private static uint[] BuildCrc32Table()
    {
        var t = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            uint c = i;
            for (int k = 0; k < 8; k++)
                c = ((c & 1) != 0) ? (0xEDB88320u ^ (c >> 1)) : (c >> 1);
            t[i] = c;
        }
        return t;
    }

    private static uint ComputeCrc32(byte[] prefix, byte[] data, int offset, int count)
    {
        uint crc = 0xFFFFFFFFu;
        foreach (var b in prefix)
            crc = s_crc32Table[(crc ^ b) & 0xFF] ^ (crc >> 8);
        for (int i = 0; i < count; i++)
            crc = s_crc32Table[(crc ^ data[offset + i]) & 0xFF] ^ (crc >> 8);
        return crc ^ 0xFFFFFFFFu;
    }
}
