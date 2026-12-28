// SideWinder Force Feedback 2: DirectInput force feedback end to end.
//
// The real stick numbers its force feedback reports 0x01 to 0x0E: Set Effect
// and Create New Effect are 0x01, PID Block Load is feature report 0x02 and
// PID Pool feature report 0x03. The profile's nativeDescriptor keeps those
// IDs. Its descriptor adds 0x10 to each, so a program decodes the IDs of
// HidDescriptorBuilder.AddPidFfbBlock on this stick too, and declares
// everything else as the stick does. Both are 1361 bytes.
//
// Windows sets Create New Effect and reads the effect's number from Block
// Load, and then writes that number into every report of the effect. This
// probe loads the embedded profile, creates a real virtual controller, reads
// its Pool, publishes another, sets Create New Effect and reads Block Load
// through hid.dll as DirectInput does, and frees the effect.
//
// The checks run on the controller's backend, UMDF2 or USB/IP, and expect
// the same allocation and free on both: on USB/IP the device plays the
// driver's PID block (UsbipEmulatedDevice.Pid.cs).
//
// "offline" runs Offline.cs instead: the profile's descriptor against the
// real stick's, and a USB/IP device's PID block over the USB/IP wire, with
// no kernel and no device.
//
// Requires admin (driver install + virtual creation). Exit 0 on PASS, 1 on FAIL.

using System;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using HIDMaestro;
using HIDMaestro.Internal;
using Microsoft.Win32.SafeHandles;

internal static class Program
{
    static int s_failures = 0;

    static void Check(string name, bool cond, string detail = "")
    {
        if (cond) Console.WriteLine($"  [PASS] {name}{(detail.Length > 0 ? "  " + detail : "")}");
        else { Console.WriteLine($"  [FAIL] {name}{(detail.Length > 0 ? "  " + detail : "")}"); s_failures++; }
    }

    static int Main(string[] args)
    {
        if (args.Contains("offline")) return Offline.Run();
        Console.WriteLine("=== SideWinder Force Feedback 2: descriptor-aware PID dispatch ===");

        using var ctx = new HMContext();
        ctx.LoadDefaultProfiles();

        var profile = ctx.GetProfile("sidewinder-force-feedback-2");
        Check("SideWinder profile loaded from embedded catalog", profile != null);
        if (profile == null) return 1;

        var desc = profile.GetDescriptorBytes();
        Check("Descriptor is 1361 bytes", desc != null && desc.Length == 1361,
              desc == null ? "(null)" : $"{desc.Length} bytes");

        // Every report ID a PID report has is the one AddPidFfbBlock gives
        // it, and the descriptor declares Pool and Block Load itself.
        var rids = PidReportIdExtractor.Extract(desc);
        Console.WriteLine($"  Descriptor PID RIDs: {rids}");
        Check("Create New Effect RID = canonical 0x11", rids.CreateNewEffectReportId == 0x11,
              $"got 0x{rids.CreateNewEffectReportId:X2}");
        Check("Pool declared, on canonical 0x13", rids.DeclaresPool && rids.PoolReportId == 0x13,
              $"got 0x{rids.PoolReportId:X2}");
        Check("Block Load declared, on canonical 0x12", rids.DeclaresBlockLoad && rids.BlockLoadReportId == 0x12,
              $"got 0x{rids.BlockLoadReportId:X2}");
        Check("Block Free RID = canonical 0x1B", rids.BlockFreeReportId == 0x1B,
              $"got 0x{rids.BlockFreeReportId:X2}");
        Check("Device Control RID = canonical 0x1C", rids.DeviceControlReportId == 0x1C,
              $"got 0x{rids.DeviceControlReportId:X2}");
        // No AnyOverride expected: every RID is canonical. AnyOverride being
        // false means the descriptor is structurally indistinguishable from
        // an AddPidFfbBlock-built profile for PID dispatch purposes.
        Check("AnyOverride flag clear (all RIDs canonical)", !rids.AnyOverride);

        if (s_failures > 0) return 1;

        ctx.InstallDriver();

        Console.Write("  Creating SideWinder virtual... ");
        using var ctrl = ctx.CreateController(profile);
        Console.WriteLine($"OK ({ctrl.Backend})");

        // Settle for HID interface to come fully online.
        Thread.Sleep(800);

        // The create made the PID state section, because the descriptor
        // declares Pool and Block Load (SharedMemoryIO.PreparePidState).
        // Diagnostic: read the shared section directly and verify the RID
        // bytes landed at the offsets the driver reads.
        // The controller's section and serial carry its transport index,
        // which is 0 only while no other program holds index 0
        // (HMController.TransportIndex).
        int kIndex = ctrl.TransportIndex;
        string sectionName = $@"Global\HIDMaestroPidState{kIndex}";
        if (TryReadSection(sectionName, out byte[] section))
        {
            Console.WriteLine($"  Shared section RIDs: " +
                $"Pool=0x{section[28]:X2} State=0x{section[29]:X2} BL=0x{section[30]:X2} " +
                $"NewEffect=0x{section[31]:X2} BlockFree=0x{section[32]:X2} DC=0x{section[33]:X2}");
            Check("Shared Pool RID = canonical 0x13", section[28] == 0x13);
            Check("Shared NewEffect RID = canonical 0x11", section[31] == 0x11);
            Check("Shared BlockFree RID = canonical 0x1B", section[32] == 0x1B);
            Check("Shared DeviceControl RID = canonical 0x1C", section[33] == 0x1C);
        }
        else
        {
            Check("Shared section opened", false);
        }

        // Open the virtual SideWinder's HID handle.
        string serial = SerialOf(ctrl);
        SafeFileHandle? hid = OpenHmHidByVidPid(0x045E, 0x001B, serial);
        bool hidOpen = hid != null && !hid.IsInvalid;
        Check("HID handle opened", hidOpen, $"serial {serial}");
        if (!hidOpen) return s_failures > 0 ? 1 : 0;

        // The real stick's pool, the profile's answer to that report: 1350
        // bytes and 15 effects, with no call of the program.
        byte[]? pool = GetFeature(hid!, rids.PoolReportId);
        Check($"HidD_GetFeature(0x{rids.PoolReportId:X2} Pool) before a PublishPidPool: 13 46 05 0F 03",
              pool != null && pool.AsSpan(0, 5).SequenceEqual(new byte[] { 0x13, 0x46, 0x05, 0x0F, 0x03 }),
              pool == null ? $"Win32={Marshal.GetLastWin32Error()}" : Convert.ToHexString(pool));

        // The Pool as the game's CreateEffect meets it once the program has
        // published one of its own: the RAM size, which stops at 32767, the
        // four effects and both flags.
        const ushort kRamPoolSize = 0xFFFF;
        const byte kSimMax = 4;
        ctrl.PublishPidPool(kRamPoolSize, kSimMax, deviceManagedPool: true,
                            sharedParameterBlocks: true);
        pool = GetFeature(hid!, rids.PoolReportId);
        Check($"HidD_GetFeature(0x{rids.PoolReportId:X2} Pool): 13 FF 7F 04 03",
              pool != null && pool.AsSpan(0, 5).SequenceEqual(new byte[] { 0x13, 0xFF, 0x7F, kSimMax, 0x03 }),
              pool == null ? $"Win32={Marshal.GetLastWin32Error()}" : Convert.ToHexString(pool));

        // SetFeature(Create New Effect): the driver numbers the effect
        // before the call returns. Payload: effect type (Constant Force =
        // 0x01) + byte count (LE) = 0.
        bool sf = SendSetFeature(hid!, rids.CreateNewEffectReportId,
            new byte[] { 0x01, 0x00, 0x00 });
        Check($"HidD_SetFeature(0x{rids.CreateNewEffectReportId:X2} Create New Effect) accepted",
              sf, sf ? "" : $"Win32={Marshal.GetLastWin32Error()}");

        if (sf)
        {
            var bl = ctrl.GetCurrentPidBlockLoad();
            Check($"Driver allocated EBI=1 for canonical Create New Effect RID (got ebi={bl.EffectBlockIndex} status={bl.LoadStatus})",
                  bl.EffectBlockIndex == 1 && bl.LoadStatus == PidLoadStatus.Success);
        }

        // The number as Windows reads it for the game, with the RAM of the
        // three effects still free: (32767 / 4) * 3 = 0x5FFD.
        byte[]? load = GetFeature(hid!, rids.BlockLoadReportId);
        Check($"HidD_GetFeature(0x{rids.BlockLoadReportId:X2} Block Load): 12 01 01 FD 5F",
              load != null && load.AsSpan(0, 5).SequenceEqual(new byte[] { 0x12, 0x01, 0x01, 0xFD, 0x5F }),
              load == null ? $"Win32={Marshal.GetLastWin32Error()}" : Convert.ToHexString(load));

        // Free EBI=1 via Block Free RID so we leave the device in a clean
        // state. Block Free is an output report in this descriptor, which
        // HidD_SetOutputReport sends, and the free clears the block's bit.
        bool freed = SendSetOutputReport(hid!, rids.BlockFreeReportId, new byte[] { 0x01 });
        uint bitmap = TryReadSection(sectionName, out byte[] after) ? BitConverter.ToUInt32(after, 20) : 0xFFFFFFFF;
        Check($"HidD_SetOutputReport(0x{rids.BlockFreeReportId:X2} Block Free, EBI 1) frees the block",
              freed && bitmap == 0, freed ? $"bitmap 0x{bitmap:X8}" : $"Win32={Marshal.GetLastWin32Error()}");

        hid?.Dispose();

        Console.WriteLine($"\n=== {(s_failures == 0 ? "PASS" : "FAIL")}: {s_failures} failure(s) ===");
        return s_failures == 0 ? 0 : 1;
    }

    /// <summary>The serial the controller's HID device serves: the UMDF2
    /// driver's HM-CTL- and the transport index, or on the USB/IP backend the
    /// identity's serial its device descriptor names.</summary>
    static string SerialOf(HMController c) =>
        c.Backend == HMBackend.Usbip ? c.UsbipHandle!.Device.Descriptors.SerialString!
                                     : DeviceOrchestrator.DriverSerial(c.TransportIndex);

    static SafeFileHandle? OpenHmHidByVidPid(ushort vid, ushort pid, string serial)
    {
        // The controller's own serial (SerialOf), so a physical SideWinder
        // plugged in beside the virtual one is never opened. The path cannot
        // tell them apart: the virtual SideWinder is not an XInput device,
        // so its path has no &IG_, the same as the real joystick's.
        // The interface can arrive late on a loaded machine. The deadline
        // only catches a device that never comes up.
        HMHidDeviceInfo? match = null;
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (match == null && watch.ElapsedMilliseconds < 30000)
        {
            match = HMDeviceExtractor.ListDevices()
                .FirstOrDefault(d => d.VendorId == vid && d.ProductId == pid && d.SerialNumberString == serial);
            if (match == null) Thread.Sleep(100);
        }
        if (match == null) return null;
        var h = CreateFile(match.DevicePath, GENERIC_READ | GENERIC_WRITE,
            FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
        if (h.IsInvalid) { h.Dispose(); return null; }
        return h;
    }

    /// <summary>One of the collection's report lengths, at its place in
    /// HIDP_CAPS: 6 for output reports, 8 for feature reports.</summary>
    static int ReportLength(SafeFileHandle h, int at)
    {
        int length = 0;
        if (HidD_GetPreparsedData(h, out IntPtr pp))
        {
            var caps = new byte[64];
            if (HidP_GetCaps(pp, caps) == 0x00110000) length = BitConverter.ToUInt16(caps, at);
            HidD_FreePreparsedData(pp);
        }
        return length;
    }

    /// <summary>A feature report read into a buffer of the collection's
    /// feature report length, or null when the read fails.</summary>
    static byte[]? GetFeature(SafeFileHandle h, byte reportId)
    {
        byte[] buf = new byte[Math.Max(5, ReportLength(h, 8))];
        buf[0] = reportId;
        return HidD_GetFeature(h, buf, (uint)buf.Length) ? buf : null;
    }

    static bool SendSetFeature(SafeFileHandle h, byte reportId, byte[] payload)
    {
        byte[] buf = new byte[Math.Max(1 + payload.Length, ReportLength(h, 8))];
        buf[0] = reportId;
        Buffer.BlockCopy(payload, 0, buf, 1, payload.Length);
        return HidD_SetFeature(h, buf, (uint)buf.Length);
    }

    /// <summary>An output report in a buffer of the collection's output
    /// report length, which HID class takes for HidD_SetOutputReport.</summary>
    static bool SendSetOutputReport(SafeFileHandle h, byte reportId, byte[] payload)
    {
        byte[] buf = new byte[Math.Max(1 + payload.Length, ReportLength(h, 6))];
        buf[0] = reportId;
        Buffer.BlockCopy(payload, 0, buf, 1, payload.Length);
        return HidD_SetOutputReport(h, buf, (uint)buf.Length);
    }

    [DllImport("hid.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.U1)]
    static extern bool HidD_SetOutputReport(SafeFileHandle h, byte[] buf, uint len);
    [DllImport("hid.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.U1)]
    static extern bool HidD_GetPreparsedData(SafeFileHandle h, out IntPtr preparsed);
    [DllImport("hid.dll")]
    [return: MarshalAs(UnmanagedType.U1)]
    static extern bool HidD_FreePreparsedData(IntPtr preparsed);
    [DllImport("hid.dll")]
    static extern uint HidP_GetCaps(IntPtr preparsed, byte[] caps);

    const uint GENERIC_READ = 0x80000000, GENERIC_WRITE = 0x40000000;
    const uint FILE_SHARE_READ = 1, FILE_SHARE_WRITE = 2;
    const uint OPEN_EXISTING = 3;

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern SafeFileHandle CreateFile(string path, uint access, uint share,
        IntPtr sec, uint disp, uint flags, IntPtr template);

    [DllImport("hid.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.U1)]
    static extern bool HidD_SetFeature(SafeFileHandle h, byte[] buf, uint len);

    [DllImport("hid.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.U1)]
    static extern bool HidD_GetFeature(SafeFileHandle h, byte[] buf, uint len);

    const int SECTION_SIZE = 40;
    const uint FILE_MAP_READ = 0x04;

    static bool TryReadSection(string name, out byte[] bytes)
    {
        bytes = Array.Empty<byte>();
        IntPtr h = OpenFileMappingW(FILE_MAP_READ, false, name);
        if (h == IntPtr.Zero) return false;
        try
        {
            IntPtr v = MapViewOfFile(h, FILE_MAP_READ, 0, 0, (UIntPtr)SECTION_SIZE);
            if (v == IntPtr.Zero) return false;
            try
            {
                bytes = new byte[SECTION_SIZE];
                Marshal.Copy(v, bytes, 0, SECTION_SIZE);
                return true;
            }
            finally { UnmapViewOfFile(v); }
        }
        finally { CloseHandle(h); }
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern IntPtr OpenFileMappingW(uint access, bool inherit, string name);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern IntPtr MapViewOfFile(IntPtr h, uint access, uint offHi, uint offLo, UIntPtr nBytes);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool UnmapViewOfFile(IntPtr v);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool CloseHandle(IntPtr h);
}
