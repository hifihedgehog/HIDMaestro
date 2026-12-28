#nullable enable
// HIDMaestro PID FFB shared-section + driver-side allocation probe.
//
// The driver numbers a game's effects inside its handler for Create New
// Effect (HidD_SetFeature on report 0x11), so the number is there when the
// game's next call reads it.
//
// The descriptor's feature reports have the PID report IDs and no PID
// usages, so the library finds no Block Load and no Pool in it. Such a
// controller has no pool until its program publishes one, which steps 1 and
// 8 need. A controller whose descriptor declares them has a pool from its
// creation, which report_length_check and ffb_game_check cover.
//
// Verifies, top to bottom:
//
//   1. The section does not exist before the program's first PID call.
//
//   2. PublishPidPool sets PidEnabled=1 and the Pool fields, publishes a RAM
//      size above 32767 as 32767, the most a game reads, and leaves both
//      bitmaps and the count at 0.
//
//   3. GetCurrentPidBlockLoad() returns default (LoadStatus=0) before any
//      Create New Effect: the driver hasn't allocated yet.
//
//   4. HidD_SetFeature(0x11 Create New Effect): driver synchronously
//      allocates EBI=1 and writes BL_* fields. Read-back via
//      GetCurrentPidBlockLoad() returns EffectBlockIndex=1, Status=Success.
//      EbiAllocBitmap=0x00000001, EbiAllocatedCount=1.
//
//   5. Second SetFeature(0x11): EBI=2, Bitmap=0x03, Count=2.
//
//   6. HidD_SetFeature(0x1B Block Free) for EBI=1: driver clears bit 0.
//      Bitmap=0x02, Count=1. Subsequent SetFeature(0x11) reuses EBI=1
//      (lowest free slot policy).
//
//   7. PublishPidState: State fields match.
//
//   6b. A pool of 4 that is full: the fifth Create New Effect answers with
//      number 5, status Full and no RAM, and the bitmap keeps its 4 bits.
//
//   8. What a program reads back through HidD_GetFeature: before any Pool
//      is published the Pool and Block Load reads fail and a Create New
//      Effect read succeeds, and after it Pool, Block Load and State carry
//      the section's values.
//
// The checks run on the controller's backend, UMDF2 or USB/IP, and expect
// the same answers on both: on USB/IP the device plays the driver's PID
// block (UsbipEmulatedDevice.Pid.cs). A HID handle that does not open, or
// a HidD_SetFeature the stack refuses, fails the run.

using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using HIDMaestro;
using Microsoft.Win32.SafeHandles;

internal static class Program
{
    const ushort ProbeVid = 0xBEEF;
    const ushort ProbePid = 0xF001;

    // Layout matches HIDMAESTRO_SHARED_PID_STATE in driver/driver.h and
    // SharedMemoryIO.cs offsets.
    const int SECTION_SIZE   = 40;
    const int OFF_SEQNO      = 0;   // ULONG
    const int OFF_ENABLED    = 4;   // UCHAR (+ 3 pad)
    const int OFF_BL_EBI     = 8;
    const int OFF_BL_STAT    = 9;
    const int OFF_BL_RAM     = 10;  // USHORT
    const int OFF_POOL_RAM   = 12;  // USHORT
    const int OFF_POOL_MAX   = 14;
    const int OFF_POOL_MM    = 15;
    const int OFF_STATE_EBI  = 16;
    const int OFF_STATE_FL   = 17;
    const int OFF_EBI_BITMAP = 20;  // ULONG, numbers 1 to 32
    const int OFF_EBI_COUNT  = 24;  // ULONG
    const int OFF_EBI_BITMAP_HIGH = 36;  // ULONG, numbers 33 to 40

    // Descriptor: gamepad + 1 input button + Feature reports for the PID
    // handshake. They are on the PID usage page, since a descriptor that does
    // not name it has no force feedback reports. Their usages are ones that
    // page reserves: this probe tests the report handlers, and
    // ffb_game_check plays DirectInput.
    //
    // 0x11 = Create New Effect: Feature, Var, Output direction (host writes
    //        type+byteCount, optionally reads back EBI). 3 bytes of payload.
    // 0x1B = Block Free: Feature, Var. 1 byte EBI.
    // 0x12 = Block Load: Feature for read-back (4 bytes payload).
    // 0x13 = Pool: Feature for read-back (4 bytes payload).
    // 0x14 = State: Feature for read-back (2 bytes payload).
    static readonly byte[] s_descriptor = new byte[] {
        0x05, 0x01, 0x09, 0x05, 0xA1, 0x01,
        0x85, 0x01,
        0x05, 0x09, 0x19, 0x01, 0x29, 0x08,
        0x15, 0x00, 0x25, 0x01, 0x75, 0x01, 0x95, 0x08,
        0x81, 0x02,

        // Feature reports: PID page, reserved usages, byte-aligned counts.
        0x05, 0x0F,         // Usage Page (Physical Interface Device)
        0x15, 0x00, 0x26, 0xFF, 0x00, // Logical Min/Max 0..255
        0x75, 0x08,         // Report Size 8

        // 0x11 Create New Effect: 3 bytes payload (effectType + byteCount LE)
        0x85, 0x11, 0x09, 0x11, 0x95, 0x03, 0xB1, 0x02,
        // 0x12 Block Load: 4 bytes payload (EBI + status + RAMpool LE)
        0x85, 0x12, 0x09, 0x12, 0x95, 0x04, 0xB1, 0x02,
        // 0x13 Pool: 4 bytes payload
        0x85, 0x13, 0x09, 0x13, 0x95, 0x04, 0xB1, 0x02,
        // 0x14 State: 2 bytes payload
        0x85, 0x14, 0x09, 0x14, 0x95, 0x02, 0xB1, 0x02,
        // 0x1B Block Free: 1 byte payload (EBI to free)
        0x85, 0x1B, 0x09, 0x1B, 0x95, 0x01, 0xB1, 0x02,

        0xC0,
    };

    static int Main()
    {
        Console.WriteLine("=== HIDMaestro PID FFB driver-side allocation probe ===");

        var profile = new HMProfileBuilder()
            .Id("pid-ffb-probe")
            .Name("PID FFB Probe")
            .Vendor("HIDMaestro")
            .Vid(ProbeVid).Pid(ProbePid)
            .ProductString("HIDMaestro PID FFB Probe")
            .ManufacturerString("HIDMaestro")
            .Type("gamepad")
            .Connection("usb")
            .Descriptor(s_descriptor)
            .InputReportSize(2)
            .Build();

        using var ctx = new HMContext();
        ctx.LoadDefaultProfiles();
        ctx.InstallDriver();

        Console.Write("  Creating PID FFB Probe controller... ");
        using var ctrl = ctx.CreateController(profile);
        Console.WriteLine($"OK ({ctrl.Backend})");

        // The controller's sections and serial carry its transport index,
        // which is 0 only while no other program holds index 0
        // (HMController.TransportIndex).
        int kIndex = ctrl.TransportIndex;
        string sectionName = $@"Global\HIDMaestroPidState{kIndex}";

        int failures = 0;

        // The HID handle every step below writes and reads through.
        SafeFileHandle? hid = OpenHmHid(ctrl);
        bool hidOpen = hid != null && !hid.IsInvalid;
        Console.Write("  [HID handle] the controller's own interface opens ... ");
        if (!hidOpen) { Console.WriteLine($"FAIL: serial {SerialOf(ctrl)} not found or not openable"); failures++; }
        else Console.WriteLine($"OK (serial {SerialOf(ctrl)})");

        // Step 1: pre-publish: section MUST NOT exist yet.
        Console.Write("  [pre-publish] section not yet created ... ");
        IntPtr h0 = OpenFileMappingW(FILE_MAP_READ, false, sectionName);
        if (h0 != IntPtr.Zero) { CloseHandle(h0); Console.WriteLine("FAIL: section exists"); failures++; }
        else Console.WriteLine($"OK (Win32={Marshal.GetLastWin32Error()})");

        // Step 1b: GetCurrentPidBlockLoad makes the section. Its Pool fields
        // start at vJoy's values (RAM 200, 10 effects) and not at zero, and
        // the pool stays unpublished.
        _ = ctrl.GetCurrentPidBlockLoad();
        Console.Write("  [section defaults] Pool=200/MaxSim=10/MemMgmt=0 ... ");
        if (!ReadSectionBytes(sectionName, out byte[] sec0)) { Console.WriteLine("FAIL: section not created"); failures++; }
        else
        {
            ushort defRam = BitConverter.ToUInt16(sec0, OFF_POOL_RAM);
            byte defSim = sec0[OFF_POOL_MAX];
            byte defMgmt = sec0[OFF_POOL_MM];
            byte defEnabled = sec0[OFF_ENABLED];
            if (defRam != 200 || defSim != 10 || defMgmt != 0 || defEnabled != 0)
            {
                Console.WriteLine($"FAIL: ram={defRam} sim={defSim} mgmt=0x{defMgmt:X2} enabled={defEnabled} (expected 200/10/0/0)");
                failures++;
            }
            else Console.WriteLine("OK (vJoy-compatible defaults applied at section creation)");
        }

        // Step 8a: no Pool published yet. The driver fails the Pool read
        // (STATUS_NO_SUCH_DEVICE) and the Block Load read
        // (STATUS_NOT_SUPPORTED), and a USB/IP device stalls both. A Create
        // New Effect read succeeds with nothing written.
        if (hidOpen)
        {
            Console.Write("  [GetFeature before Pool] Pool and Block Load fail, Create New Effect succeeds ... ");
            bool pool = GetFeature(hid!, 0x13, 5, out _, out int poolErr);
            bool load = GetFeature(hid!, 0x12, 5, out _, out int loadErr);
            bool create = GetFeature(hid!, 0x11, 5, out _, out int createErr);
            if (pool || load || !create)
            {
                Console.WriteLine($"FAIL: pool {(pool ? "read" : $"failed {poolErr}")}, block load {(load ? "read" : $"failed {loadErr}")}, " +
                                  $"create new effect {(create ? "read" : $"failed {createErr}")}");
                failures++;
            }
            else Console.WriteLine($"OK (pool Win32={poolErr}, block load Win32={loadErr})");
        }

        // Step 2: PublishPidPool, verify Pool + EBI bitmaps. A game reads
        // the RAM size as a signed 16-bit number, so the library publishes
        // no more than 0x7FFF.
        const ushort kRamPoolSize = 0xFFFF;
        const ushort kRamPublished = 0x7FFF;
        const byte   kSimMax       = 4;   // small so step 5 can hit Full
        const bool   kDevManaged   = true;
        const bool   kSharedParam  = true;
        ctrl.PublishPidPool(kRamPoolSize, kSimMax, kDevManaged, kSharedParam);

        Console.Write("  [post-publish] Pool fields + EBI bitmap zero ... ");
        if (!ReadSectionBytes(sectionName, out byte[] section)) { Console.WriteLine("FAIL"); failures++; }
        else
        {
            byte expectedFlags = (byte)((kDevManaged ? 1 : 0) | (kSharedParam ? 2 : 0));
            byte enabled = section[OFF_ENABLED];
            ushort ramSize = BitConverter.ToUInt16(section, OFF_POOL_RAM);
            byte simMax = section[OFF_POOL_MAX];
            byte memMgmt = section[OFF_POOL_MM];
            uint bitmap = BitConverter.ToUInt32(section, OFF_EBI_BITMAP);
            uint bitmapHigh = BitConverter.ToUInt32(section, OFF_EBI_BITMAP_HIGH);
            uint count = BitConverter.ToUInt32(section, OFF_EBI_COUNT);
            bool ok = enabled == 1 && ramSize == kRamPublished && simMax == kSimMax
                   && memMgmt == expectedFlags && bitmap == 0 && bitmapHigh == 0 && count == 0;
            if (!ok)
            {
                Console.WriteLine($"FAIL: enabled={enabled} ram=0x{ramSize:X4} simMax={simMax} " +
                    $"memMgmt=0x{memMgmt:X2} bitmap=0x{bitmapHigh:X2}{bitmap:X8} count={count} (expected ram=0x{kRamPublished:X4})");
                failures++;
            }
            else
            {
                Console.WriteLine($"OK (enabled=1, ram=0x{ramSize:X4}, simMax={simMax}, " +
                    $"bitmap=0x{bitmap:X8}, count={count})");
            }
        }

        // Step 3: GetCurrentPidBlockLoad before any SetFeature.
        Console.Write("  [pre-allocation] GetCurrentPidBlockLoad returns default ... ");
        var bl0 = ctrl.GetCurrentPidBlockLoad();
        if (bl0.EffectBlockIndex != 0 || bl0.LoadStatus != 0)
        {
            Console.WriteLine($"FAIL: ebi={bl0.EffectBlockIndex} status={bl0.LoadStatus}");
            failures++;
        }
        else Console.WriteLine("OK (ebi=0, status=0)");

        // Step 8b: the Pool a program reads back once it is published.
        if (hidOpen)
        {
            Console.Write("  [GetFeature 0x13] Pool reads 13 FF 7F 04 03 ... ");
            bool ok = GetFeature(hid!, 0x13, 5, out byte[] pool, out int err);
            string got = ok ? Convert.ToHexString(pool, 0, 5) : $"failed Win32={err}";
            if (got != "13FF7F0403") { Console.WriteLine($"FAIL: {got}"); failures++; }
            else Console.WriteLine("OK");
        }

        // Steps 4-6: driver-side allocation via HidD_SetFeature.
        if (hidOpen)
        {
            // Step 4: first SetFeature(0x11): driver should alloc EBI=1.
            Console.Write("  [SetFeature 0x11] driver allocates EBI=1 ... ");
            if (!SendSetFeature(hid!, 0x11, new byte[] { 0x01, 0x00, 0x00 }))
            {
                Console.WriteLine($"FAIL: HidD_SetFeature failed (Win32={Marshal.GetLastWin32Error()})");
                failures++;
            }
            else
            {
                if (!ReadSectionBytes(sectionName, out section)) section = Unreadable(sectionName, ref failures);
                uint bitmap = BitConverter.ToUInt32(section, OFF_EBI_BITMAP);
                uint count = BitConverter.ToUInt32(section, OFF_EBI_COUNT);
                var bl = ctrl.GetCurrentPidBlockLoad();
                bool ok = bl.EffectBlockIndex == 1 && bl.LoadStatus == PidLoadStatus.Success
                       && bitmap == 0x01 && count == 1;
                if (!ok)
                {
                    Console.WriteLine($"FAIL: ebi={bl.EffectBlockIndex} status={bl.LoadStatus} " +
                        $"bitmap=0x{bitmap:X8} count={count}");
                    failures++;
                }
                else Console.WriteLine($"OK (ebi=1, status=Success, bitmap=0x{bitmap:X8}, count={count})");

                // Step 8c: the Block Load a program reads back: EBI 1,
                // Success, and the RAM left, (0x7FFF / 4) * 3 = 0x5FFD.
                Console.Write("  [GetFeature 0x12] Block Load reads 12 01 01 FD 5F ... ");
                bool read = GetFeature(hid!, 0x12, 5, out byte[] load, out int loadErr);
                string loaded = read ? Convert.ToHexString(load, 0, 5) : $"failed Win32={loadErr}";
                if (loaded != "120101FD5F") { Console.WriteLine($"FAIL: {loaded}"); failures++; }
                else Console.WriteLine("OK");

                // Step 5: second SetFeature(0x11): EBI=2.
                Console.Write("  [SetFeature 0x11 #2] driver allocates EBI=2 ... ");
                SendSetFeature(hid!, 0x11, new byte[] { 0x01, 0x00, 0x00 });
                if (!ReadSectionBytes(sectionName, out section)) section = Unreadable(sectionName, ref failures);
                bitmap = BitConverter.ToUInt32(section, OFF_EBI_BITMAP);
                count = BitConverter.ToUInt32(section, OFF_EBI_COUNT);
                bl = ctrl.GetCurrentPidBlockLoad();
                ok = bl.EffectBlockIndex == 2 && bitmap == 0x03 && count == 2;
                if (!ok)
                {
                    Console.WriteLine($"FAIL: ebi={bl.EffectBlockIndex} bitmap=0x{bitmap:X8} count={count}");
                    failures++;
                }
                else Console.WriteLine($"OK (ebi=2, bitmap=0x{bitmap:X8}, count={count})");

                // Step 6: Block Free EBI=1, then realloc reuses EBI=1.
                Console.Write("  [SetFeature 0x1B EBI=1] driver frees ... ");
                SendSetFeature(hid!, 0x1B, new byte[] { 0x01 });
                if (!ReadSectionBytes(sectionName, out section)) section = Unreadable(sectionName, ref failures);
                bitmap = BitConverter.ToUInt32(section, OFF_EBI_BITMAP);
                count = BitConverter.ToUInt32(section, OFF_EBI_COUNT);
                if (bitmap != 0x02 || count != 1)
                {
                    Console.WriteLine($"FAIL: bitmap=0x{bitmap:X8} count={count} (expected 0x02 / 1)");
                    failures++;
                }
                else Console.WriteLine($"OK (bitmap=0x{bitmap:X8}, count={count})");

                Console.Write("  [SetFeature 0x11 #3] reuses freed EBI=1 ... ");
                SendSetFeature(hid!, 0x11, new byte[] { 0x01, 0x00, 0x00 });
                if (!ReadSectionBytes(sectionName, out section)) section = Unreadable(sectionName, ref failures);
                bitmap = BitConverter.ToUInt32(section, OFF_EBI_BITMAP);
                bl = ctrl.GetCurrentPidBlockLoad();
                if (bl.EffectBlockIndex != 1 || bitmap != 0x03)
                {
                    Console.WriteLine($"FAIL: ebi={bl.EffectBlockIndex} bitmap=0x{bitmap:X8}");
                    failures++;
                }
                else Console.WriteLine($"OK (ebi=1, bitmap=0x{bitmap:X8})");

                // Step 6b: with simMax=4, two more fill the pool and the 5th
                // gets the number past the last one.
                Console.Write("  [pool exhaustion] 5th SetFeature(0x11) answers 5, Full, no RAM ... ");
                SendSetFeature(hid!, 0x11, new byte[] { 0x01, 0x00, 0x00 }); // EBI=3
                SendSetFeature(hid!, 0x11, new byte[] { 0x01, 0x00, 0x00 }); // EBI=4
                SendSetFeature(hid!, 0x11, new byte[] { 0x01, 0x00, 0x00 }); // Full
                bl = ctrl.GetCurrentPidBlockLoad();
                if (!ReadSectionBytes(sectionName, out section)) section = Unreadable(sectionName, ref failures);
                bitmap = BitConverter.ToUInt32(section, OFF_EBI_BITMAP);
                count = BitConverter.ToUInt32(section, OFF_EBI_COUNT);
                if (bl.LoadStatus != PidLoadStatus.Full || bl.EffectBlockIndex != 5 || bl.RAMPoolAvailable != 0
                    || bitmap != 0x0F || count != 4)
                {
                    Console.WriteLine($"FAIL: ebi={bl.EffectBlockIndex} status={bl.LoadStatus} ram={bl.RAMPoolAvailable} bitmap=0x{bitmap:X8} count={count}");
                    failures++;
                }
                else Console.WriteLine("OK (ebi=5, status=Full, ram=0, bitmap=0x0000000F, count=4)");

                Console.Write("  [GetFeature 0x12] a full pool reads 12 05 02 00 00 ... ");
                read = GetFeature(hid!, 0x12, 5, out load, out loadErr);
                loaded = read ? Convert.ToHexString(load, 0, 5) : $"failed Win32={loadErr}";
                if (loaded != "1205020000") { Console.WriteLine($"FAIL: {loaded}"); failures++; }
                else Console.WriteLine("OK");
            }
        }

        // Step 7: PublishPidState verification.
        const byte kStateEbi = 0;
        const PidStateFlags kStateFlags = PidStateFlags.ActuatorsEnabled | PidStateFlags.ActuatorPower;
        ctrl.PublishPidState(kStateEbi, kStateFlags);

        Console.Write("  [post-publish] State fields readable ... ");
        if (!ReadSectionBytes(sectionName, out section)) { Console.WriteLine("FAIL"); failures++; }
        else
        {
            byte ebi = section[OFF_STATE_EBI];
            byte flags = section[OFF_STATE_FL];
            if (ebi != kStateEbi || flags != (byte)kStateFlags)
            {
                Console.WriteLine($"FAIL: ebi={ebi} flags=0x{flags:X2}"); failures++;
            }
            else Console.WriteLine($"OK (ebi={ebi}, flags=0x{flags:X2})");
        }

        // Step 8d: the State a program reads back.
        if (hidOpen)
        {
            Console.Write($"  [GetFeature 0x14] State reads 14 00 {(byte)kStateFlags:X2} ... ");
            bool ok = GetFeature(hid!, 0x14, 5, out byte[] st, out int err);
            string got = ok ? Convert.ToHexString(st, 0, 3) : $"failed Win32={err}";
            if (got != $"1400{(byte)kStateFlags:X2}") { Console.WriteLine($"FAIL: {got}"); failures++; }
            else Console.WriteLine("OK");
        }
        hid?.Dispose();

        if (failures == 0) { Console.WriteLine("=== PASS ==="); return 0; }
        Console.WriteLine($"=== FAIL: {failures} check(s) failed ==="); return 1;
    }

    /// <summary>A section that cannot be read fails the step that needed
    /// it, and that step's own checks then run on zeros instead of
    /// throwing.</summary>
    static byte[] Unreadable(string name, ref int failures)
    {
        Console.Write($"FAIL: {name} unreadable; ");
        failures++;
        return new byte[SECTION_SIZE];
    }

    static bool ReadSectionBytes(string name, out byte[] bytes)
    {
        bytes = Array.Empty<byte>();
        IntPtr h = OpenFileMappingW(FILE_MAP_READ, false, name);
        if (h == IntPtr.Zero) return false;
        try
        {
            IntPtr view = MapViewOfFile(h, FILE_MAP_READ, 0, 0, (UIntPtr)SECTION_SIZE);
            if (view == IntPtr.Zero) return false;
            try
            {
                bytes = new byte[SECTION_SIZE];
                Marshal.Copy(view, bytes, 0, SECTION_SIZE);
                return true;
            }
            finally { UnmapViewOfFile(view); }
        }
        finally { CloseHandle(h); }
    }

    /// <summary>The serial the controller's HID device serves: the UMDF2
    /// driver's HM-CTL- and the transport index, or on the USB/IP backend the
    /// identity's serial its device descriptor names. Another program's
    /// controller with the same VID and PID serves its own.</summary>
    static string SerialOf(HMController c) =>
        c.Backend == HMBackend.Usbip ? c.UsbipHandle!.Device.Descriptors.SerialString!
                                     : HIDMaestro.Internal.DeviceOrchestrator.DriverSerial(c.TransportIndex);

    /// <summary>The controller's own HID interface, by its VID, PID and
    /// serial, waited for up to ten seconds.</summary>
    static SafeFileHandle? OpenHmHid(HMController c)
    {
        string serial = SerialOf(c);
        for (int i = 0; i < 100; i++)
        {
            var match = HMDeviceExtractor.ListDevices()
                .FirstOrDefault(d => d.VendorId == c.Profile.VendorId && d.ProductId == c.Profile.ProductId && d.SerialNumberString == serial);
            if (match != null)
            {
                var h = CreateFile(match.DevicePath, GENERIC_READ | GENERIC_WRITE,
                    FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
                if (!h.IsInvalid) return h;
                h.Dispose();
            }
            System.Threading.Thread.Sleep(100);
        }
        return null;
    }

    /// <summary>HidD_GetFeature on <paramref name="reportId"/> into a buffer
    /// of <paramref name="length"/> bytes, with the Win32 error on
    /// failure.</summary>
    static bool GetFeature(SafeFileHandle h, byte reportId, int length, out byte[] buf, out int error)
    {
        buf = new byte[length];
        buf[0] = reportId;
        bool ok = HidD_GetFeature(h, buf, (uint)length);
        error = ok ? 0 : Marshal.GetLastWin32Error();
        return ok;
    }

    static bool SendSetFeature(SafeFileHandle h, byte reportId, byte[] payload)
    {
        byte[] buf = new byte[1 + payload.Length];
        buf[0] = reportId;
        Buffer.BlockCopy(payload, 0, buf, 1, payload.Length);
        return HidD_SetFeature(h, buf, (uint)buf.Length);
    }

    const uint FILE_MAP_READ = 0x4;
    const uint GENERIC_READ = 0x80000000, GENERIC_WRITE = 0x40000000;
    const uint FILE_SHARE_READ = 1, FILE_SHARE_WRITE = 2;
    const uint OPEN_EXISTING = 3;

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern IntPtr OpenFileMappingW(uint dwDesiredAccess, bool bInheritHandle, string lpName);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern IntPtr MapViewOfFile(IntPtr h, uint access, uint offHi, uint offLo, UIntPtr nBytes);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool UnmapViewOfFile(IntPtr addr);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern SafeFileHandle CreateFile(string path, uint access, uint share,
        IntPtr sec, uint disp, uint flags, IntPtr template);
    [DllImport("hid.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.U1)]
    static extern bool HidD_SetFeature(SafeFileHandle h, byte[] buf, uint len);
    [DllImport("hid.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.U1)]
    static extern bool HidD_GetFeature(SafeFileHandle h, byte[] buf, uint len);
}
