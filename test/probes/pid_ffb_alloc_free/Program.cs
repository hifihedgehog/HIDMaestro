#nullable enable
// HIDMaestro PID FFB EBI alloc/free + pool exhaustion probe (S25).
//
// Companion to S24 (pid_ffb_roundtrip), which checks one field after the
// other on one controller. This probe checks:
//
//   1. PublishPidBlockLoad, with which a program replaces the Block Load
//      report until the next Create New Effect. It hands out no number.
//
//   2. Two controllers have a section each, with a pool, a Block Load and
//      effect numbers of their own. A RAM size above 32767, in the pool or
//      in the Block Load, is published as 32767.
//
//   3. The folder the driver's file trace goes to (HMAESTRO_TRACE=1)
//      exists or can be made.
//
//   4. The whole range of numbers, on a pool of 40: 1 to 40 in order, each
//      with its bit in the two bitmap words, then 41 with Full and no RAM.
//      A Block Free gives its number back on every way a program can send
//      it: HidD_SetFeature, HidD_SetOutputReport and WriteFile, which is
//      DirectInput's. A Set Effect, the output report with Create New
//      Effect's ID, takes no number.
//
//   5. Device Control's Device Reset by WriteFile: every number free, the
//      Block Load cleared with the pool's RAM back, and a State that names
//      no effect, is neither paused nor playing, has the actuators enabled
//      and keeps power and switches. The next effect is number 1 again.
//
// ffb_game_check does the same with a DirectInput game.
//
// The live run uses the controller's backend, UMDF2 or USB/IP, and expects
// the same allocation on both. The PID block's offline check over the
// USB/IP wire is sidewinder_ffb_check's "offline" run.

using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using HIDMaestro;
using Microsoft.Win32.SafeHandles;

internal static class Program
{
    const ushort ProbeVid  = 0xBEEF;
    const ushort ProbePidA = 0xF002;
    const ushort ProbePidB = 0xF003;

    const int SECTION_SIZE   = 40;
    const int OFF_SEQNO      = 0;
    const int OFF_ENABLED    = 4;
    const int OFF_BL_EBI     = 8;
    const int OFF_BL_STAT    = 9;
    const int OFF_BL_RAM     = 10;
    const int OFF_POOL_RAM   = 12;
    const int OFF_POOL_MAX   = 14;
    const int OFF_POOL_MM    = 15;
    const int OFF_STATE_EBI  = 16;
    const int OFF_STATE_FL   = 17;
    const int OFF_EBI_BITMAP = 20;
    const int OFF_EBI_COUNT  = 24;
    const int OFF_EBI_BITMAP_HIGH = 36;

    static readonly byte[] s_descriptor = new byte[] {
        0x05, 0x01, 0x09, 0x05, 0xA1, 0x01,
        0x85, 0x01,
        0x05, 0x09, 0x19, 0x01, 0x29, 0x08,
        0x15, 0x00, 0x25, 0x01, 0x75, 0x01, 0x95, 0x08,
        0x81, 0x02,
        // The PID usage page, without which the reports below are the
        // device's own and not force feedback's. Its reserved usages.
        0x05, 0x0F,
        0x15, 0x00, 0x26, 0xFF, 0x00,
        0x75, 0x08,
        0x85, 0x11, 0x09, 0x11, 0x95, 0x03, 0xB1, 0x02,
        0x85, 0x12, 0x09, 0x12, 0x95, 0x04, 0xB1, 0x02,
        0x85, 0x13, 0x09, 0x13, 0x95, 0x04, 0xB1, 0x02,
        0x85, 0x14, 0x09, 0x14, 0x95, 0x02, 0xB1, 0x02,
        0x85, 0x1B, 0x09, 0x1B, 0x95, 0x01, 0xB1, 0x02,
        // Set Effect, Block Free and Device Control as output reports, for
        // HidD_SetOutputReport and WriteFile
        0x85, 0x11, 0x09, 0x11, 0x95, 0x03, 0x91, 0x02,
        0x85, 0x1B, 0x09, 0x1B, 0x95, 0x01, 0x91, 0x02,
        0x85, 0x1C, 0x09, 0x1C, 0x95, 0x01, 0x91, 0x02,
        0xC0,
    };

    static int Main()
    {
        Console.WriteLine("=== HIDMaestro PID FFB alloc/free + pool exhaustion (S25) ===");

        // Make sure file trace is on for this probe; clean any prior log so
        // section 3's check doesn't get confused by leftover content.
        Environment.SetEnvironmentVariable("HMAESTRO_TRACE", "1");
        string traceLog = @"C:\ProgramData\HIDMaestro\driver-trace.log";
        try { if (File.Exists(traceLog)) File.Delete(traceLog); } catch { /* PermissionDenied is OK */ }

        var profileA = BuildProfile("pid-ffb-alloc-free-a", ProbeVid, ProbePidA, "PID FFB AllocFree A");
        var profileB = BuildProfile("pid-ffb-alloc-free-b", ProbeVid, ProbePidB, "PID FFB AllocFree B");

        using var ctx = new HMContext();
        ctx.LoadDefaultProfiles();
        ctx.InstallDriver();

        Console.Write("  Creating two controllers (A, B)... ");
        var beforeA = Present(ProbeVid, ProbePidA);
        using var ctrlA = ctx.CreateController(profileA);
        using var ctrlB = ctx.CreateController(profileB);
        Console.WriteLine($"OK ({ctrlA.Backend}, {ctrlB.Backend})");

        int failures = 0;

        // ── Section 1: legacy PublishPidBlockLoad override path ──
        // A program can still replace the Block Load report. The numbers stay
        // the driver's.
        Console.WriteLine("  --- Section 1: legacy PublishPidBlockLoad path ---");
        ctrlA.PublishPidPool(ramPoolSize: 0x4000, simultaneousEffectsMax: 4,
                             deviceManagedPool: true, sharedParameterBlocks: false);
        // Each controller's section carries its own transport index, which
        // is its slot only while no other program holds that index
        // (HMController.TransportIndex).
        string sectionA = $@"Global\HIDMaestroPidState{ctrlA.TransportIndex}";

        // Allocate EBI 1 via override.
        ctrlA.PublishPidBlockLoad(1, PidLoadStatus.Success, 0x3000);
        var bl = ctrlA.GetCurrentPidBlockLoad();
        if (bl.EffectBlockIndex != 1 || bl.LoadStatus != PidLoadStatus.Success || bl.RAMPoolAvailable != 0x3000)
        {
            Console.WriteLine($"  [legacy alloc EBI=1] FAIL: ebi={bl.EffectBlockIndex} status={bl.LoadStatus} ram=0x{bl.RAMPoolAvailable:X4}");
            failures++;
        }
        else Console.WriteLine($"  [legacy alloc EBI=1] OK (ebi=1, status=Success, ram=0x3000)");

        // Allocate EBI 2.
        ctrlA.PublishPidBlockLoad(2, PidLoadStatus.Success, 0x2000);
        bl = ctrlA.GetCurrentPidBlockLoad();
        if (bl.EffectBlockIndex != 2 || bl.LoadStatus != PidLoadStatus.Success)
        {
            Console.WriteLine($"  [legacy alloc EBI=2] FAIL: ebi={bl.EffectBlockIndex} status={bl.LoadStatus}");
            failures++;
        }
        else Console.WriteLine($"  [legacy alloc EBI=2] OK");

        // Neither call has taken a number.
        if (!ReadSectionBytes(sectionA, out byte[] sec)) sec = Unreadable(sectionA, ref failures);
        uint legacyBitmap = BitConverter.ToUInt32(sec, OFF_EBI_BITMAP);
        if (legacyBitmap != 0)
        {
            Console.WriteLine($"  [legacy path bitmap untouched] FAIL: bitmap=0x{legacyBitmap:X8} (expected 0)");
            failures++;
        }
        else Console.WriteLine($"  [legacy path bitmap untouched] OK (the driver has handed out no number)");

        // Pool exhaustion: legacy override mark Status=Full.
        ctrlA.PublishPidBlockLoad(0, PidLoadStatus.Full, 0);
        bl = ctrlA.GetCurrentPidBlockLoad();
        if (bl.LoadStatus != PidLoadStatus.Full)
        {
            Console.WriteLine($"  [legacy pool exhaustion] FAIL: status={bl.LoadStatus}");
            failures++;
        }
        else Console.WriteLine($"  [legacy pool exhaustion] OK (status=Full)");

        // ── Section 2: multi-controller PID independence ──
        Console.WriteLine("  --- Section 2: multi-controller PID independence ---");
        const ushort kPoolSizeA = 0x1234;
        const byte   kSimMaxA   = 4;
        // More than a game reads from the reports, so 0x7FFF is published.
        const ushort kPoolSizeB = 0xABCD;
        const ushort kPublished = 0x7FFF;
        const byte   kSimMaxB   = 8;
        ctrlA.PublishPidPool(kPoolSizeA, kSimMaxA, true, false);
        ctrlB.PublishPidPool(kPoolSizeB, kSimMaxB, false, true);
        ctrlA.PublishPidBlockLoad(7, PidLoadStatus.Success, 0x1000);
        ctrlB.PublishPidBlockLoad(3, PidLoadStatus.Success, 0xBBBB);

        string secAName = $@"Global\HIDMaestroPidState{ctrlA.TransportIndex}";
        string secBName = $@"Global\HIDMaestroPidState{ctrlB.TransportIndex}";
        if (!ReadSectionBytes(secAName, out byte[] secA) || !ReadSectionBytes(secBName, out byte[] secB))
        {
            Console.WriteLine("  [multi-controller sections] FAIL: could not open one or both sections");
            failures++;
        }
        else
        {
            ushort ramA = BitConverter.ToUInt16(secA, OFF_POOL_RAM);
            byte simA = secA[OFF_POOL_MAX];
            byte ebiA = secA[OFF_BL_EBI];
            ushort ramB = BitConverter.ToUInt16(secB, OFF_POOL_RAM);
            byte simB = secB[OFF_POOL_MAX];
            byte ebiB = secB[OFF_BL_EBI];
            ushort leftA = BitConverter.ToUInt16(secA, OFF_BL_RAM), leftB = BitConverter.ToUInt16(secB, OFF_BL_RAM);
            bool ok = ramA == kPoolSizeA && simA == kSimMaxA && ebiA == 7 && leftA == 0x1000
                   && ramB == kPublished && simB == kSimMaxB && ebiB == 3 && leftB == kPublished;
            if (!ok)
            {
                Console.WriteLine($"  [multi-controller independence] FAIL: A=ram:0x{ramA:X4}/sim:{simA}/ebi:{ebiA}/left:0x{leftA:X4} B=ram:0x{ramB:X4}/sim:{simB}/ebi:{ebiB}/left:0x{leftB:X4}");
                failures++;
            }
            else
                Console.WriteLine($"  [multi-controller independence] OK (A: ram=0x{ramA:X4} sim={simA} ebi={ebiA} left=0x{leftA:X4}, B: ram=0x{ramB:X4} sim={simB} ebi={ebiB} left=0x{leftB:X4})");
        }

        // ── Section 3: file-based trace ──
        // Drive enough through the SDK that *if* HMAESTRO_TRACE is honored,
        // the driver's GetFeature gate firing will leave a marker. We don't
        // assert presence absolutely (driver is in WUDFHost which inherits
        // env from when its first instance launched, not from this probe);
        // we only verify that the directory exists with appropriate ACLs.
        Console.WriteLine("  --- Section 3: trace file directory ---");
        string traceDir = @"C:\ProgramData\HIDMaestro";
        bool dirOk = Directory.Exists(traceDir);
        if (!dirOk) {
            try { Directory.CreateDirectory(traceDir); dirOk = Directory.Exists(traceDir); } catch { }
        }
        if (!dirOk)
        {
            Console.WriteLine("  [trace dir] FAIL: %PROGRAMDATA%\\HIDMaestro not creatable");
            failures++;
        }
        else
        {
            Console.WriteLine($"  [trace dir] OK (HMAESTRO_TRACE=1 will land logs in {traceLog})");
        }

        // ── Section 4: every number of a pool of 40 ──
        Console.WriteLine("  --- Section 4: numbers 1 to 40, a full pool, Block Free ---");
        if (OpenNew(ProbeVid, ProbePidA, beforeA) is not { } hidA)
        {
            Console.WriteLine("  [HID handle] FAIL: the controller's HID interface did not open");
            failures++;
        }
        else
        {
            void Check(string name, bool ok, string detail)
            {
                Console.WriteLine($"  [{name}] {(ok ? "OK" : "FAIL")} ({detail})");
                if (!ok) failures++;
            }
            byte[] Section() => ReadSectionBytes(secAName, out byte[] b) ? b : Unreadable(secAName, ref failures);
            // The numbers in use as one word, number 1 the lowest bit.
            ulong Numbers(byte[] b) => BitConverter.ToUInt32(b, OFF_EBI_BITMAP) | (ulong)BitConverter.ToUInt32(b, OFF_EBI_BITMAP_HIGH) << 32;
            // A write that has returned has been acted on. The wait gives a
            // stack that completes it early the time it needs.
            bool Settles(Func<byte[], bool> want)
            {
                var clock = System.Diagnostics.Stopwatch.StartNew();
                do { if (want(Section())) return true; Thread.Sleep(10); } while (clock.Elapsed.TotalSeconds < 30);
                return false;
            }
            string Show(byte[] b) => $"numbers 0x{Numbers(b):X10}, count {BitConverter.ToUInt32(b, OFF_EBI_COUNT)}";
            byte Create()
            {
                if (HidD_SetFeature(hidA, new byte[] { 0x11, 0x01, 0x00, 0x00 }, 4)) return ctrlA.GetCurrentPidBlockLoad().EffectBlockIndex;
                Console.WriteLine($"  [SetFeature 0x11] FAIL: Win32={Marshal.GetLastWin32Error()}");
                failures++;
                return 0;
            }
            // WriteFile takes a buffer of the longest output report, 0x11's.
            bool Write(byte id, byte value) => WriteFile(hidA, new byte[] { id, value, 0, 0 }, 4, out _, IntPtr.Zero);

            ctrlA.PublishPidPool(0x7FFF, 40, true, true);
            var given = new System.Collections.Generic.List<byte>();
            for (int i = 0; i < 40; i++) given.Add(Create());
            ushort lastRam = ctrlA.GetCurrentPidBlockLoad().RAMPoolAvailable;
            sec = Section();
            Check("40 effects", given.SequenceEqual(Enumerable.Range(1, 40).Select(n => (byte)n)) && lastRam == 0
                                && Numbers(sec) == 0xFF_FFFF_FFFF && BitConverter.ToUInt32(sec, OFF_EBI_COUNT) == 40,
                  $"numbered {string.Join(",", given)}, {lastRam} RAM left, {Show(sec)}");

            byte past = Create();
            bl = ctrlA.GetCurrentPidBlockLoad();
            sec = Section();
            Check("the 41st effect", past == 41 && bl.LoadStatus == PidLoadStatus.Full && bl.RAMPoolAvailable == 0
                                     && Numbers(sec) == 0xFF_FFFF_FFFF && BitConverter.ToUInt32(sec, OFF_EBI_COUNT) == 40,
                  $"number {past}, {bl.LoadStatus}, {bl.RAMPoolAvailable} RAM left, {Show(sec)}");

            bool sent = HidD_SetFeature(hidA, new byte[] { 0x1B, 7 }, 2);
            Check("HidD_SetFeature frees 7", sent && Settles(b => Numbers(b) == 0xFF_FFFF_FFBF), Show(Section()));
            sent = HidD_SetOutputReport(hidA, new byte[] { 0x1B, 33 }, 2);
            Check("HidD_SetOutputReport frees 33", sent && Settles(b => Numbers(b) == 0xFE_FFFF_FFBF), Show(Section()));
            sent = Write(0x1B, 40);
            Check("WriteFile frees 40", sent && Settles(b => Numbers(b) == 0x7E_FFFF_FFBF && BitConverter.ToUInt32(b, OFF_EBI_COUNT) == 37), Show(Section()));
            sent = Write(0x1B, 40) && Write(0x1B, 0) && Write(0x1B, 41) && Write(0x11, 1);
            // A number taken after them proves that they have been dealt with.
            byte seven = Create();
            sec = Section();
            Check("a second Block Free of 40, one of 0, one of 41 and a Set Effect change nothing",
                  sent && seven == 7 && Numbers(sec) == 0x7E_FFFF_FFFF && BitConverter.ToUInt32(sec, OFF_EBI_COUNT) == 38, $"the next number is {seven}, {Show(sec)}");
            byte next = Create(), last = Create(), full = Create();
            sec = Section();
            Check("the freed numbers come back, the lowest first", next == 33 && last == 40 && full == 41 && Numbers(sec) == 0xFF_FFFF_FFFF, $"{next}, {last}, then {full}");

            // ── Section 5: Device Reset ──
            Console.WriteLine("  --- Section 5: Device Reset ---");
            ctrlA.PublishPidState(5, PidStateFlags.DeviceIsPaused | PidStateFlags.SafetySwitch | PidStateFlags.ActuatorOverrideSwitch
                                     | PidStateFlags.ActuatorPower | PidStateFlags.EffectPlaying);
            sent = Write(0x1C, 0x04);
            const byte kStateAfter = (byte)(PidStateFlags.ActuatorsEnabled | PidStateFlags.SafetySwitch | PidStateFlags.ActuatorOverrideSwitch | PidStateFlags.ActuatorPower);
            bool reset = Settles(b => Numbers(b) == 0 && BitConverter.ToUInt32(b, OFF_EBI_COUNT) == 0
                                      && b[OFF_BL_EBI] == 0 && b[OFF_BL_STAT] == 0 && BitConverter.ToUInt16(b, OFF_BL_RAM) == 0x7FFF
                                      && b[OFF_STATE_EBI] == 0 && b[OFF_STATE_FL] == kStateAfter);
            sec = Section();
            Check("the block after a reset", sent && reset,
                  $"{Show(sec)}, block load {sec[OFF_BL_EBI]}/{sec[OFF_BL_STAT]} with {BitConverter.ToUInt16(sec, OFF_BL_RAM)} RAM, state {sec[OFF_STATE_EBI]}/0x{sec[OFF_STATE_FL]:X2}");
            Check("the pool stays", sec[OFF_ENABLED] == 1 && sec[OFF_POOL_MAX] == 40 && BitConverter.ToUInt16(sec, OFF_POOL_RAM) == 0x7FFF, $"{sec[OFF_POOL_MAX]} effects");
            byte first = Create();
            Check("the next effect", first == 1, $"number {first}");
            if (!ReadSectionBytes(secBName, out byte[] other)) other = Unreadable(secBName, ref failures);
            Check("the other controller's numbers", Numbers(other) == 0 && other[OFF_BL_EBI] == 3 && other[OFF_POOL_MAX] == kSimMaxB, Show(other));
            hidA.Dispose();
        }

        if (failures == 0) { Console.WriteLine("=== PASS ==="); return 0; }
        Console.WriteLine($"=== FAIL: {failures} check(s) failed ==="); return 1;
    }

    static HMProfile BuildProfile(string id, ushort vid, ushort pid, string name)
    {
        return new HMProfileBuilder()
            .Id(id).Name(name).Vendor("HIDMaestro")
            .Vid(vid).Pid(pid)
            .ProductString(name).ManufacturerString("HIDMaestro")
            .Type("gamepad").Connection("usb")
            .Descriptor(s_descriptor).InputReportSize(2)
            .Build();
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

    /// <summary>The HID interfaces of this VID and PID present now.</summary>
    static string[] Present(ushort vid, ushort pid) =>
        HMDeviceExtractor.ListDevices().Where(d => d.VendorId == vid && d.ProductId == pid)
            .Select(d => d.DevicePath).ToArray();

    /// <summary>The controller's own HID interface: the one of its VID and
    /// PID that was not there before its create, on either backend. Another
    /// program's controller with the same VID and PID was there before.
    /// Waited for up to ten seconds.</summary>
    static SafeFileHandle? OpenNew(ushort vid, ushort pid, string[] before)
    {
        for (int i = 0; i < 100; i++)
        {
            var match = HMDeviceExtractor.ListDevices()
                .FirstOrDefault(d => d.VendorId == vid && d.ProductId == pid
                                     && !before.Contains(d.DevicePath, StringComparer.OrdinalIgnoreCase));
            if (match != null)
            {
                var h = CreateFile(match.DevicePath, GENERIC_READ | GENERIC_WRITE,
                    FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
                if (!h.IsInvalid) return h;
                h.Dispose();
            }
            Thread.Sleep(100);
        }
        return null;
    }

    const uint FILE_MAP_READ = 0x4;
    const uint GENERIC_READ = 0x80000000, GENERIC_WRITE = 0x40000000;
    const uint FILE_SHARE_READ = 1, FILE_SHARE_WRITE = 2;
    const uint OPEN_EXISTING = 3;

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern IntPtr OpenFileMappingW(uint a, bool b, string c);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern IntPtr MapViewOfFile(IntPtr h, uint a, uint b, uint c, UIntPtr d);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool UnmapViewOfFile(IntPtr p);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern SafeFileHandle CreateFile(string path, uint a, uint b, IntPtr c, uint d, uint e, IntPtr f);
    [DllImport("hid.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.U1)]
    static extern bool HidD_SetFeature(SafeFileHandle h, byte[] buf, uint len);
    [DllImport("hid.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.U1)]
    static extern bool HidD_SetOutputReport(SafeFileHandle h, byte[] buf, uint len);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool WriteFile(SafeFileHandle h, byte[] buf, uint len, out uint written, IntPtr overlapped);
}
