// Valve persona wire check (issue #56).
//
// For each of the three Valve personas: create it, submit a known state
// through SubmitState - the same call any consumer makes - then read the
// frame back off the real HID stack and assert the bytes land where that
// device's wire format says they do.
//
// Then the idle stream: with no consumer submitting, the persona must keep
// reporting at the interval its profile declares, and a consumer that feeds
// raw frames, as PadForge does, must be the only source on the wire.
//
// This touches nothing outside the device: no window, no cursor, no keys.
//
// Exit 0 when every persona's frame is correct.

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using HIDMaestro;

static class Program
{
    const uint GENERIC_READ = 0x80000000, GENERIC_WRITE = 0x40000000;
    const uint FILE_SHARE_RW = 3, OPEN_EXISTING = 3;
    static readonly IntPtr INVALID = new IntPtr(-1);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr CreateFileW(string p, uint a, uint s, IntPtr sa, uint d, uint f, IntPtr t);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool ReadFile(IntPtr h, byte[] buf, int n, out int read, IntPtr ov);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    static extern int CM_Get_Device_Interface_List_SizeW(out uint len, ref Guid c, string? d, uint f);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    static extern int CM_Get_Device_Interface_ListW(ref Guid c, string? d, char[] b, uint bl, uint f);
    [DllImport("cfgmgr32.dll")] static extern uint CMP_WaitNoPendingInstallEvents(uint timeoutMs);
    [DllImport("hid.dll")] [return: MarshalAs(UnmanagedType.U1)] static extern bool HidD_GetAttributes(IntPtr h, byte[] a);
    [DllImport("hid.dll")] [return: MarshalAs(UnmanagedType.U1)] static extern bool HidD_GetPreparsedData(IntPtr h, out IntPtr pp);
    [DllImport("hid.dll")] [return: MarshalAs(UnmanagedType.U1)] static extern bool HidD_FreePreparsedData(IntPtr pp);
    [DllImport("hid.dll")] [return: MarshalAs(UnmanagedType.U1)] static extern bool HidD_FlushQueue(IntPtr h);
    [DllImport("hid.dll")] static extern int HidP_GetCaps(IntPtr pp, byte[] caps);
    [DllImport("hid.dll")] [return: MarshalAs(UnmanagedType.U1)] static extern bool HidD_SetNumInputBuffers(IntPtr h, uint n);

    static Guid HidGuid = new Guid("4D1E55B2-F16F-11CF-88CB-001111000030");
    static int s_fail;

    static void Check(string what, bool ok, string detail = "")
    {
        if (!ok) s_fail++;
        Console.WriteLine($"  [{(ok ? "PASS" : "FAIL")}] {what}{(detail.Length > 0 ? "  " + detail : "")}");
    }

    static IEnumerable<string> HidPaths()
    {
        if (CM_Get_Device_Interface_List_SizeW(out uint len, ref HidGuid, null, 0) != 0 || len == 0)
            yield break;
        var buf = new char[len];
        if (CM_Get_Device_Interface_ListW(ref HidGuid, null, buf, len, 0) != 0) yield break;
        int i = 0;
        while (i < buf.Length)
        {
            int e = Array.IndexOf(buf, '\0', i);
            if (e < 0 || e == i) yield break;
            yield return new string(buf, i, e - i);
            i = e + 1;
        }
    }

    /// <summary>The interface whose input report is the size this persona
    /// declares. The lizard keyboard and mouse share the VID/PID, so match
    /// on report length rather than on the path text.</summary>
    static (string? path, int inLen) FindController(ushort vid, ushort pid, int wantLen)
    {
        foreach (var p in HidPaths())
        {
            if (p.IndexOf($"vid_{vid:x4}", StringComparison.OrdinalIgnoreCase) < 0) continue;
            if (p.IndexOf($"pid_{pid:x4}", StringComparison.OrdinalIgnoreCase) < 0) continue;
            IntPtr h = CreateFileW(p, GENERIC_READ | GENERIC_WRITE, FILE_SHARE_RW,
                                   IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
            if (h == INVALID) continue;
            try
            {
                if (!HidD_GetPreparsedData(h, out IntPtr pp)) continue;
                var caps = new byte[64];
                int st = HidP_GetCaps(pp, caps);
                HidD_FreePreparsedData(pp);
                if (st != 0x00110000) continue;
                int inLen = BitConverter.ToUInt16(caps, 4);
                if (inLen == wantLen) return (p, inLen);
            }
            finally { CloseHandle(h); }
        }
        return (null, 0);
    }

    /// <summary>The first frame that carries <paramref name="state"/>, read
    /// while a pump submits it. Frames of the previous state can come first:
    /// idle streaming re-published it while the probe was quiet, and the
    /// device holds its newest frame for a host that polls slower than the
    /// pump. So the reader skips frames until <paramref name="arrived"/>
    /// accepts one. When none does within StateDeadlineMs, the last frame
    /// read comes back, and it carries the new state by then, so the checks
    /// that follow fail on its bytes.</summary>
    static byte[]? ReadFrame(string path, int inLen, HMController c, HMGamepadState state,
                             Func<byte[], bool> arrived)
    {
        IntPtr h = CreateFileW(path, GENERIC_READ | GENERIC_WRITE, FILE_SHARE_RW,
                               IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
        if (h == INVALID) return null;
        // Windows' default queue holds 32 reports, 128 ms of a 4 ms stream.
        HidD_SetNumInputBuffers(h, 512);
        using var stop = new ManualResetEventSlim(false);
        var pump = new Thread(() =>
        {
            try { while (!stop.IsSet) { c.SubmitState(state); stop.Wait(4); } }
            catch (ObjectDisposedException) { }
        }) { IsBackground = true };
        pump.Start();
        try
        {
            var buf = new byte[inLen];
            byte[]? last = null;
            int failed = 0;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < StateDeadlineMs && failed < 6)
            {
                if (!ReadFile(h, buf, buf.Length, out int n, IntPtr.Zero) || n <= 0) { failed++; continue; }
                last = (byte[])buf.Clone();
                if (arrived(last)) return last;
            }
            return last;
        }
        // The pump ends before the next state goes in, so no frame of this
        // one is submitted after it.
        finally { stop.Set(); pump.Join(1000); CloseHandle(h); }
    }

    /// <summary>How long a new state may take to reach the wire. The bench
    /// measured at most 7.0 ms over 40 changes on each persona, so only a
    /// state that never arrives runs this out.</summary>
    const int StateDeadlineMs = 60000;

    /// <summary>The frames each window holds. A stream held to the 15.6 ms
    /// system tick, the defect 8d896b72 fixed, puts every gap past one and
    /// a half declared periods on every persona, so the median of 40 shows
    /// it. Before that fix SDK frames went out between a raw consumer's in
    /// 75 of 237 frames, so 40 frames after the consumer's first show none
    /// of them with a chance below one in a million (0.68 to the 40th
    /// power).</summary>
    const int WindowFrames = 40;

    /// <summary>A median gap under this still separates a running clock from
    /// one held to the 15.6 ms system tick, which puts every gap at or past
    /// the tick. A loaded machine moves a 4 ms clock's median a few
    /// milliseconds, so the ceiling is not tighter than this for any
    /// persona.</summary>
    const double TickBoundMs = 12.0;

    /// <summary>How long a window may take to fill. 40 frames take 320 ms at
    /// the slowest declared period, so only a stream that stops runs this
    /// out.</summary>
    const int WindowDeadlineMs = 60000;

    /// <summary>The reports the interface delivers, with their arrival
    /// times, read by a blocking reader the way SDL's HIDAPI thread reads,
    /// until <paramref name="enough"/> accepts the list or WindowDeadlineMs
    /// passes. Closing the handle ends the reader.</summary>
    static List<(double T, byte[] F)> Collect(string path, int inLen,
                                              Func<List<(double T, byte[] F)>, bool> enough)
    {
        var got = new List<(double T, byte[] F)>();
        IntPtr h = CreateFileW(path, GENERIC_READ | GENERIC_WRITE, FILE_SHARE_RW,
                               IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
        if (h == INVALID) return got;
        HidD_SetNumInputBuffers(h, 512);
        HidD_FlushQueue(h);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var reader = new Thread(() =>
        {
            var buf = new byte[inLen];
            while (ReadFile(h, buf, buf.Length, out int n, IntPtr.Zero) && n > 0)
                lock (got) got.Add((sw.Elapsed.TotalMilliseconds, (byte[])buf.Clone()));
        }) { IsBackground = true };
        reader.Start();
        while (sw.ElapsedMilliseconds < WindowDeadlineMs)
        {
            lock (got) if (enough(got)) break;
            Thread.Sleep(5);
        }
        CloseHandle(h);
        reader.Join(500);
        lock (got) return new List<(double T, byte[] F)>(got);
    }

    /// <summary>The median gap between consecutive reports in milliseconds.
    /// A stall of the reader or of the device's clock under load moves a
    /// few gaps, and a clock held to the system tick moves every one.</summary>
    static double MedianGap(List<(double T, byte[] F)> r)
    {
        var gaps = new List<double>();
        for (int i = 1; i < r.Count; i++) gaps.Add(r[i].T - r[i - 1].T);
        if (gaps.Count == 0) return double.MaxValue;
        gaps.Sort();
        return gaps[gaps.Count / 2];
    }

    /// <summary>Frames a fast-submit window skips first: the device's queue
    /// of eight and the reports a reader's open finds waiting, which arrive
    /// together and say nothing about the clock.</summary>
    const int FastSkipFrames = 16;

    /// <summary>Frames a fast-submit window measures the rate over: 2 s at a
    /// 4 ms period, 4.5 s at 9 ms.</summary>
    const int FastRateFrames = 500;

    /// <summary>SubmitState at <paramref name="hz"/> on a spin-waited grid
    /// while a reader collects the reports. The wire rate over the window,
    /// the least-squares slope of the reports' arrival times against their
    /// order, must stay within 5 percent of the declared rate. A stall of
    /// the reader moves a few arrivals and the slope little, and load
    /// delays reports without adding any. Before issue #72 every submit
    /// went out, so at 1 kHz the rate was the submit rate, four times the
    /// Deck's and nine times the 2015 controller's, and at 250 Hz the 2015
    /// controller's was 2.25 times. A stall of some 300 ms at the start of
    /// the window does move the slope past 5 percent, so a window that is
    /// too fast is read again, three times in all.</summary>
    static void FastSubmitRate(HMController c, HMProfile prof, string path, int inLen, int idleMs, int hz, int attempt = 1)
    {
        var st = new HMGamepadState
        {
            Buttons = 0,
            Axes = HMGamepadStateHelpers.StandardAxes(prof, 0.5f, 0.5f, 0.5f, 0.5f, 0.0f, 0.0f),
        };
        using var stop = new ManualResetEventSlim(false);
        int submits = 0;
        var submitter = new Thread(() =>
        {
            try
            {
                long period = System.Diagnostics.Stopwatch.Frequency / hz;
                long next = System.Diagnostics.Stopwatch.GetTimestamp();
                while (!stop.IsSet)
                {
                    c.SubmitState(st);
                    submits++;
                    next += period;
                    while (System.Diagnostics.Stopwatch.GetTimestamp() < next) Thread.SpinWait(20);
                }
            }
            catch (ObjectDisposedException) { }
        }) { IsBackground = true, Priority = ThreadPriority.Highest };
        submitter.Start();
        List<(double T, byte[] F)> got;
        try { got = Collect(path, inLen, l => l.Count >= FastSkipFrames + FastRateFrames); }
        finally { stop.Set(); submitter.Join(1000); }
        double declared = 1000.0 / idleMs;
        string what = $"under {hz} Hz SubmitState the wire keeps the declared {declared:F1}/s";
        if (got.Count < FastSkipFrames + 2)
        {
            Check(what, false, $"{got.Count} frames read");
            return;
        }
        var window = got.GetRange(FastSkipFrames, got.Count - FastSkipFrames);
        int n = window.Count;
        double mx = (n - 1) / 2.0, my = 0;
        foreach (var r in window) my += r.T;
        my /= n;
        double sxy = 0, sxx = 0;
        for (int i = 0; i < n; i++) { sxy += (i - mx) * (window[i].T - my); sxx += (i - mx) * (i - mx); }
        double slopeMs = sxx > 0 ? sxy / sxx : 0;
        double rate = slopeMs > 0 ? 1000.0 / slopeMs : double.MaxValue;
        double spanMs = window[^1].T - window[0].T;
        string read = $"{rate:F1}/s ({rate / declared:F3}x) over {n} frames, first to last {(n - 1) * 1000.0 / spanMs:F1}/s, {submits} submits";
        bool keeps = n >= FastRateFrames && rate <= 1.05 * declared;
        if (!keeps && attempt < 3)
        {
            Console.WriteLine($"     {read}, read again");
            FastSubmitRate(c, prof, path, inLen, idleMs, hz, attempt + 1);
            return;
        }
        Check(what, keeps, read);
    }

    static short S16(byte[] f, int o) => (short)(f[o] | (f[o + 1] << 8));
    static ushort U16(byte[] f, int o) => (ushort)(f[o] | (f[o + 1] << 8));

    static float RemapClamped(float v, float lo, float hi, float olo, float ohi)
    {
        if (v < lo) v = lo;
        if (v > hi) v = hi;
        return olo + (ohi - olo) * (v - lo) / (hi - lo);
    }

    /// <summary>Decode a frame the way SDL does, so the check is against the
    /// reference consumer's arithmetic rather than against our own encoder.
    ///   Deck   SDL_hidapi_steamdeck.c:  LEFTX = sLeftStickX,
    ///          trigger = raw * 2 - 32768.
    ///   2015   SDL_hidapi_steam.c FormatStatePacketUntilGyro: with
    ///          STEAM_LEFTPAD_FINGERDOWN clear, sLeftStickX = sLeftPadX;
    ///          trigger = Remap((n &lt;&lt; 7) | n, 0, 26000, 0, 32767).
    ///   Triton SDL_hidapi_steam_triton.c: LEFTX = sLeftStickX,
    ///          trigger = raw * 2 - 32768.</summary>
    static (int leftX, int rightTrigger) SdlDecode(string id, byte[] f)
    {
        switch (id)
        {
            case "steam-deck-composite":
                return (S16(f, 48), (int)U16(f, 46) * 2 - 32768);
            case "steam-controller-2":
                return (S16(f, 10), (int)U16(f, 8) * 2 - 32768);
            default:
            {
                ulong buttons = 0;
                for (int i = 0; i < 8; i++) buttons |= (ulong)f[8 + i] << (8 * i);
                const ulong LEFTPAD_FINGERDOWN = 1UL << 19;
                // Finger-down clear means sLeftPad IS the joystick.
                int lx = (buttons & LEFTPAD_FINGERDOWN) != 0 ? 0 : S16(f, 16);
                int n = f[12];                      // nRight, the 8-bit trigger
                int rt = (int)RemapClamped((n << 7) | n, 0, 26000, 0, 32767);
                return (lx, rt);
            }
        }
    }

    /// <summary>Live monitor: create one persona, sweep it, and print what
    /// SDL's own driver would decode. Steam is never consulted, and the
    /// personas never emit keyboard or mouse reports, so this is the pads
    /// working with no Steam and no lizard mode.</summary>
    static int Monitor(string id)
    {
        var map = new System.Collections.Generic.Dictionary<string,(ushort v,ushort p,int len)>
        {
            ["steam-deck-composite"]       = (0x28DE, 0x1205, 65),
            ["steam-controller-composite"] = (0x28DE, 0x1102, 65),
            ["steam-controller-2"]         = (0x28DE, 0x1302, 54),
        };
        if (!map.TryGetValue(id, out var t)) { Console.WriteLine("unknown persona"); return 1; }

        using var ctx = new HMContext();
        ctx.LoadDefaultProfiles();
        var prof = ctx.GetProfile(id);
        if (prof == null) { Console.WriteLine("no profile"); return 1; }
        bool steam = System.Diagnostics.Process.GetProcessesByName("steam").Length > 0;
        Console.WriteLine($"=== {id} live monitor (SDL decode; Steam running: {steam}) ===");

        using var c = ctx.CreateController(prof);
        string? path = null; int inLen = 0;
        for (int i = 0; i < 120 && path == null; i++) { Thread.Sleep(100); (path, inLen) = FindController(t.v, t.p, t.len); }
        if (path == null) { Console.WriteLine("device never enumerated"); return 1; }
        Console.WriteLine($"  {path}");
        Console.WriteLine("  sweeping the left stick; values are what an SDL app reads");
        Console.WriteLine();

        IntPtr h = CreateFileW(path, GENERIC_READ | GENERIC_WRITE, FILE_SHARE_RW,
                               IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
        if (h == INVALID) { Console.WriteLine("cannot open"); return 1; }
        using var stop = new ManualResetEventSlim(false);
        var pump = new Thread(() =>
        {
            float x = 0f; int dir = 1;
            try
            {
                while (!stop.IsSet)
                {
                    x += dir * 0.02f;
                    if (x >= 1f) { x = 1f; dir = -1; }
                    if (x <= 0f) { x = 0f; dir = 1; }
                    c.SubmitState(new HMGamepadState {
                        Buttons = 0,
                        Axes = HMGamepadStateHelpers.StandardAxes(prof, x, 0.5f, 0.5f, 0.5f, 0f, 1f) });
                    stop.Wait(8);
                }
            }
            catch (ObjectDisposedException) { }
        }) { IsBackground = true };
        pump.Start();
        try
        {
            var buf = new byte[inLen];
            var sw = System.Diagnostics.Stopwatch.StartNew();
            int frames = 0; int lo = int.MaxValue, hi = int.MinValue;
            while (sw.Elapsed.TotalSeconds < 12)
            {
                if (!ReadFile(h, buf, buf.Length, out int n, IntPtr.Zero) || n <= 0) continue;
                var f = buf[0] == 0x00 && id != "steam-controller-2" ? buf[1..] : buf;
                var (lx, rt) = SdlDecode(id, f);
                frames++;
                if (lx < lo) lo = lx;
                if (lx > hi) hi = lx;
                if (frames % 40 == 0) Console.WriteLine($"    LEFTX {lx,7}   RIGHT_TRIGGER {rt,7}");
            }
            Console.WriteLine();
            Console.WriteLine($"  {frames} frames read; LEFTX swept {lo} .. {hi}");
            bool ok = frames > 100 && lo <= -30000 && hi >= 30000;
            Console.WriteLine(ok
                ? "  WORKS WITHOUT STEAM: an SDL app reads a full-scale stick sweep"
                : "  FAILED: the sweep did not come through");
            return ok ? 0 : 1;
        }
        finally { stop.Set(); Thread.Sleep(50); CloseHandle(h); }
    }

    static int Main()
    {
        var argv = Environment.GetCommandLineArgs();
        int mi = Array.IndexOf(argv, "--monitor");
        if (mi >= 0 && mi + 1 < argv.Length) return Monitor(argv[mi + 1]);

        Console.WriteLine("=== Valve persona wire check (SubmitState -> real HID stack) ===");
        using var ctx = new HMContext();
        ctx.LoadDefaultProfiles();

        // Left stick hard left, right stick centered, right trigger fully
        // pulled. No buttons: nothing can reach the desktop.
        HMGamepadState State(HMProfile pr) => new()
        {
            Buttons = 0,
            Axes = HMGamepadStateHelpers.StandardAxes(pr, 0.0f, 0.5f, 0.5f, 0.5f, 0.0f, 1.0f),
        };

        // id, vid, pid, wire length, header check, stick offset, trigger offset
        // Pad, pressure, touch-bit and IMU offsets come from the same
        // structs SDL parses: SteamDeckStatePacket_t at report byte 4,
        // ValveControllerStatePacket_t likewise, TritonMTUFull_t at byte 1.
        // PressL of -1 means the device carries no pressure field (the 2015
        // controller derives it from the finger-down and click bits).
        // IdleMs is each profile's extendedReport.idleFrameIntervalMs. OwnId
        // marks the frame that carries its own report id, which a raw
        // consumer sends through SubmitRawExtendedReport.
        //
        // GyroZPlus marks the 2015 controller, whose SDL driver reads gyro Z
        // as +sGyroY where the Deck and Triton drivers read -sGyroY
        // (SDL_hidapi_steam.c:1536-1543, SDL_hidapi_steamdeck.c:250-257,
        // SDL_hidapi_steam_triton.c:279-286). Accel Z is -sAccelY on all
        // three.
        //
        // The trigger bits: LtBit and RtBit in the button word, TrigL the
        // left trigger's wire value, and the value on the scale of TrigMax
        // counts at which each bit sets, TrigAt (profile triggerThreshold).
        // The Deck and Triton set it at Valve's firmware default, 90% of
        // 32767 (jupiter-hw-support D21_APP_REL_69C6B03E.bin and Steam's
        // IBEX_FW_6AC686B3.fw, settings entry 68, default 90, range 40 to
        // 99), and the 2015 controller at the top of its 8-bit trigger,
        // where its switch closes (OpenSteamController buttons.c,
        // GPIO_L_TRIGGER and GPIO_R_TRIGGER).
        var cases = new (string Id, ushort Vid, ushort Pid, int Len, byte[] Head, int Lsx, int TrigR,
                         int Btn, int BtnBytes, int TouchL, int TouchR,
                         int LPad, int RPad, int PressL, int PressR, int Accel, int Gyro,
                         int IdleMs, bool OwnId, bool GyroZPlus,
                         int LtBit, int RtBit, int TrigL, int TrigWidth, int TrigMax, int TrigAt)[]
        {
            ("steam-deck-composite",       0x28DE, 0x1205, 65, new byte[]{0x01,0x00,0x09,0x40}, 48, 46,
             8, 8, 19, 20, 16, 20, 56, 58, 24, 30, 4, false, false,
             1, 0, 44, 2, 32767, 29490),
            ("steam-controller-composite", 0x28DE, 0x1102, 65, new byte[]{0x01,0x00,0x01,0x3C}, 16, 26,
             8, 8, 19, 20, 16, 20, -1, -1, 28, 34, 9, false, true,
             1, 0, 11, 1, 255, 255),
            ("steam-controller-2",         0x28DE, 0x1302, 54, new byte[]{0x42},                10,  8,
             2, 4, 25, 21, 18, 24, 22, 28, 34, 40, 4, true, false,
             27, 23, 6, 2, 32767, 29490),
        };

        foreach (var t in cases)
        {
            Console.WriteLine();
            Console.WriteLine($"-- {t.Id} --");
            var prof = ctx.GetProfile(t.Id);
            Check("profile is in the catalog", prof != null);
            if (prof == null) continue;

            HMController? c = null;
            try
            {
                c = ctx.CreateController(prof);
                // The create returns once the HID collections run, and Windows
                // goes on installing the composite's other functions. On the
                // Surface on 2026-11-25 the readers' handles failed mid-check
                // in the minute Windows finished installing usbser on the
                // Steam Deck's serial function, and later runs passed. The
                // checks start once no installation is pending.
                uint settle = CMP_WaitNoPendingInstallEvents(300_000);
                if (settle != 0) Console.WriteLine($"  [NOTE] device installation still pending after 300 s (0x{settle:X})");
                string? path = null; int inLen = 0;
                for (int i = 0; i < 120 && path == null; i++)
                {
                    (path, inLen) = FindController(t.Vid, t.Pid, t.Len);
                    if (path == null) Thread.Sleep(100);
                }
                Check($"controller interface enumerated ({t.Len}-byte input report)", path != null);
                if (path == null) continue;

                // The payload after any report-id byte, and the button word.
                byte[] P(byte[] r) => r[0] == 0x00 && t.Head[0] != 0x00 ? r[1..] : r;
                ulong Bits(byte[] f)
                {
                    ulong b = 0;
                    for (int i = 0; i < t.BtnBytes; i++) b |= (ulong)f[t.Btn + i] << (8 * i);
                    return b;
                }
                ulong touched = (1UL << t.TouchL) | (1UL << t.TouchR);

                var raw = ReadFrame(path, inLen, c, State(prof), r => S16(P(r), t.Lsx) <= -32000);
                Check("an input report arrives on the interrupt endpoint", raw != null);
                if (raw == null) continue;

                // Windows prepends a report-id byte; for a descriptor with no
                // report ids it is 0 and the payload follows.
                var f = raw[0] == 0x00 && t.Head[0] != 0x00 ? raw[1..] : raw;

                bool head = true;
                for (int i = 0; i < t.Head.Length; i++) if (f[i] != t.Head[i]) head = false;
                Check("header matches this device's wire format", head,
                      string.Join(" ", Array.ConvertAll(f[..t.Head.Length], b => b.ToString("X2"))));

                Check("frame is not all zeros", Array.Exists(f, b => b != 0));

                short lsx = S16(f, t.Lsx);
                Check("left stick full left reaches the wire at full scale",
                      lsx <= -32000, $"lsx@{t.Lsx}={lsx}");

                ushort tr = (ushort)(f[t.TrigR] | (f[t.TrigR + 1] << 8));
                Check("right trigger full pull reaches the wire",
                      tr >= 32000, $"trigR@{t.TrigR}={tr}");

                // Non-disruptive end-to-end: does Steam claim it? Reads
                // Steam's own log; touches nothing on the desktop.
                // Decode through SDL's own arithmetic: this is what any
                // consumer built on the reference implementation recovers.
                var (sdlX, sdlRt) = SdlDecode(t.Id, f);
                Check("SDL's parser recovers full-left on the left stick",
                      sdlX <= -32000, $"LEFTX={sdlX}");
                Check("SDL's parser recovers a fully pulled right trigger",
                      sdlRt >= 32000, $"RIGHT_TRIGGER={sdlRt}");

                // Both extremes, so an axis frozen at one value cannot pass.
                var opposite = new HMGamepadState
                {
                    Buttons = 0,
                    Axes = HMGamepadStateHelpers.StandardAxes(prof, 1.0f, 0.5f, 0.5f, 0.5f, 0.0f, 0.0f),
                };
                var raw2 = ReadFrame(path, inLen, c, opposite, r => SdlDecode(t.Id, P(r)).leftX >= 32000);
                Check("a second frame arrives after the state changes", raw2 != null);
                if (raw2 != null)
                {
                    var f2 = raw2[0] == 0x00 && t.Head[0] != 0x00 ? raw2[1..] : raw2;
                    var (sdlX2, sdlRt2) = SdlDecode(t.Id, f2);
                    Check("SDL's parser recovers full-RIGHT on the same axis",
                          sdlX2 >= 32000, $"LEFTX={sdlX2}");
                    Check("the stick actually swept rather than sticking",
                          sdlX2 - sdlX >= 60000, $"span={sdlX2 - sdlX}");
                    Check("SDL's parser recovers a released right trigger",
                          sdlRt2 <= -32000 || sdlRt2 <= 100, $"RIGHT_TRIGGER={sdlRt2}");
                }

                // ── trackpads and IMU ────────────────────────────────
                // One contact on each pad, at opposite corners so an
                // encoder that wrote a constant cannot pass, plus a
                // distinct calibrated motion value on every axis. Read back
                // through SDL's own arithmetic: pads are
                // x = padX / 65536 + 0.5 and y = -padY / 65536 + 0.5 in
                // every one of the three drivers, and the whole pad lane is
                // gated on the finger-down bit, so the bit is asserted too.
                // The left contact presses at 0.25 and the right at 0, which
                // an active finger sends as full pressure.
                float[] dps = { 30f, 90f, -60f };
                float[] gs = { 0.25f, 1.0f, -0.5f };
                var touch = new HMGamepadState
                {
                    Buttons = 0,
                    Axes = HMGamepadStateHelpers.StandardAxes(prof, 0.5f, 0.5f, 0.5f, 0.5f, 0.0f, 0.0f),
                    TouchpadFinger0Active = true,
                    TouchpadFinger0X = 1919, TouchpadFinger0Y = 0,      // right edge, top
                    TouchpadFinger0Pressure = 0.25f,
                    TouchpadFinger1Active = true,
                    TouchpadFinger1X = 0, TouchpadFinger1Y = 1079,      // left edge, bottom
                    AccelGX = gs[0], AccelGY = gs[1], AccelGZ = gs[2],
                    GyroDpsX = dps[0], GyroDpsY = dps[1], GyroDpsZ = dps[2],
                };
                // The words SDL's decode needs for those values: accel
                // (X, -Z, Y) at 16384 counts per g and gyro (X, -Z, Y), or
                // (X, +Z, Y) on the 2015 controller, at 32768 counts per
                // 2000 deg/s, each rounded to nearest with ties to even.
                static short Count(double v) => (short)Math.Round(v, MidpointRounding.ToEven);
                const double PerG = 16384, PerDps = 32768.0 / 2000.0;
                short[] wantAccel = { Count(gs[0] * PerG), Count(-gs[2] * PerG), Count(gs[1] * PerG) };
                short[] wantGyro = { Count(dps[0] * PerDps), Count((t.GyroZPlus ? dps[2] : -dps[2]) * PerDps), Count(dps[1] * PerDps) };
                var raw3 = ReadFrame(path, inLen, c, touch, r => S16(P(r), t.Accel) == wantAccel[0]);
                Check("a frame arrives with both pads touched", raw3 != null);
                if (raw3 != null)
                {
                    var f3 = raw3[0] == 0x00 && t.Head[0] != 0x00 ? raw3[1..] : raw3;

                    ulong bits = 0;
                    for (int i = 0; i < t.BtnBytes; i++) bits |= (ulong)f3[t.Btn + i] << (8 * i);
                    Check("left pad reports finger down where SDL gates the lane",
                          (bits & (1UL << t.TouchL)) != 0, $"bit {t.TouchL}");
                    Check("right pad reports finger down",
                          (bits & (1UL << t.TouchR)) != 0, $"bit {t.TouchR}");

                    float lx = S16(f3, t.LPad)     / 65536.0f + 0.5f;
                    float ly = -S16(f3, t.LPad + 2) / 65536.0f + 0.5f;
                    float rx = S16(f3, t.RPad)     / 65536.0f + 0.5f;
                    float ry = -S16(f3, t.RPad + 2) / 65536.0f + 0.5f;
                    Check("SDL reads the left contact at the pad's right edge, top",
                          lx > 0.95f && ly < 0.05f, $"({lx:F3}, {ly:F3})");
                    Check("SDL reads the right contact at the opposite corner",
                          rx < 0.05f && ry > 0.95f, $"({rx:F3}, {ry:F3})");

                    if (t.PressL >= 0)
                    {
                        // 0.25 x 32767 = 8191.75, so 8192, which SDL reads
                        // as 8192 / 32768 = 0.25. The right contact's 0 is
                        // full pressure, 32767.
                        Check("the left pad's pressure 0.25 reaches the wire as 8192",
                              U16(f3, t.PressL) == 8192, $"L={U16(f3, t.PressL)}");
                        Check("the right pad's pressure 0 on a contact reaches the wire as full, 32767",
                              U16(f3, t.PressR) == 32767, $"R={U16(f3, t.PressR)}");
                    }

                    Check("the calibrated accelerometer reaches the wire in SDL's axes",
                          S16(f3, t.Accel) == wantAccel[0] && S16(f3, t.Accel + 2) == wantAccel[1]
                                                          && S16(f3, t.Accel + 4) == wantAccel[2],
                          $"{S16(f3, t.Accel)},{S16(f3, t.Accel + 2)},{S16(f3, t.Accel + 4)}, want {string.Join(",", wantAccel)}");
                    Check("the calibrated gyroscope reaches the wire in SDL's axes",
                          S16(f3, t.Gyro) == wantGyro[0] && S16(f3, t.Gyro + 2) == wantGyro[1]
                                                        && S16(f3, t.Gyro + 4) == wantGyro[2],
                          $"{S16(f3, t.Gyro)},{S16(f3, t.Gyro + 2)},{S16(f3, t.Gyro + 4)}, want {string.Join(",", wantGyro)}");
                    // SDL's decode of those words, as each driver writes it.
                    double sgx = S16(f3, t.Gyro) / 32768.0 * 2000, sgy = S16(f3, t.Gyro + 4) / 32768.0 * 2000;
                    double sgz = (t.GyroZPlus ? 1 : -1) * S16(f3, t.Gyro + 2) / 32768.0 * 2000;
                    double sax = S16(f3, t.Accel) / 32768.0 * 2, say = S16(f3, t.Accel + 4) / 32768.0 * 2;
                    double saz = -S16(f3, t.Accel + 2) / 32768.0 * 2;
                    Check("SDL's decode returns the submitted motion",
                          Math.Abs(sgx - dps[0]) < 0.05 && Math.Abs(sgy - dps[1]) < 0.05 && Math.Abs(sgz - dps[2]) < 0.05
                          && Math.Abs(sax - gs[0]) < 0.001 && Math.Abs(say - gs[1]) < 0.001 && Math.Abs(saz - gs[2]) < 0.001,
                          $"gyro ({sgx:F3},{sgy:F3},{sgz:F3}) deg/s, accel ({sax:F4},{say:F4},{saz:F4}) g");

                    // Lifting has to clear the gate, or a consumer sees a
                    // contact stuck on the pad forever.
                    var lift = new HMGamepadState
                    {
                        Buttons = 0,
                        Axes = HMGamepadStateHelpers.StandardAxes(prof, 0.5f, 0.5f, 0.5f, 0.5f, 0.0f, 0.0f),
                    };
                    var raw4 = ReadFrame(path, inLen, c, lift, r => (Bits(P(r)) & touched) == 0);
                    if (raw4 != null)
                    {
                        var f4 = raw4[0] == 0x00 && t.Head[0] != 0x00 ? raw4[1..] : raw4;
                        ulong b4 = 0;
                        for (int i = 0; i < t.BtnBytes; i++) b4 |= (ulong)f4[t.Btn + i] << (8 * i);
                        Check("both finger-down bits clear when the contacts lift",
                              (b4 & (1UL << t.TouchL)) == 0 && (b4 & (1UL << t.TouchR)) == 0);
                        if (t.PressL >= 0)
                            Check("both pads report no pressure once lifted",
                                  U16(f4, t.PressL) == 0 && U16(f4, t.PressR) == 0,
                                  $"L={U16(f4, t.PressL)} R={U16(f4, t.PressR)}");
                    }
                }

                // ── trigger bits ─────────────────────────────────────
                // Each trigger one count below its digital threshold, then
                // at it, on the profile's scale. The analog value on the
                // wire is that count too (the trigger field's own max is the
                // same scale), so the frame shows both.
                foreach (bool right in new[] { false, true })
                {
                    int at = right ? t.TrigL + t.TrigWidth : t.TrigL;
                    int bit = right ? t.RtBit : t.LtBit;
                    string side = right ? "right" : "left";
                    foreach (int k in new[] { t.TrigAt - 1, t.TrigAt })
                    {
                        float v = (float)((double)k / t.TrigMax);
                        var pull = new HMGamepadState
                        {
                            Buttons = 0,
                            Axes = HMGamepadStateHelpers.StandardAxes(prof, 0.5f, 0.5f, 0.5f, 0.5f, right ? 0f : v, right ? v : 0f),
                        };
                        int Wire(byte[] g) => t.TrigWidth == 2 ? U16(g, at) : g[at];
                        var rawT = ReadFrame(path, inLen, c, pull, r => Wire(P(r)) == k);
                        if (rawT == null) { Check($"a frame arrives with the {side} trigger at {k}", false); continue; }
                        var fT = P(rawT);
                        bool set = (Bits(fT) & (1UL << bit)) != 0;
                        bool want = k >= t.TrigAt;
                        Check($"{side} trigger at {k} of {t.TrigMax}: digital bit {(want ? "set" : "clear")}",
                              Wire(fT) == k && set == want, $"wire={Wire(fT)} bit {bit}={(set ? 1 : 0)}");
                    }
                }

                // Idle streaming (issue #56). With no consumer submitting, the
                // persona keeps reporting at the interval its profile
                // declares, the real device's own rate. SDL's Deck driver
                // reads once with a 16 ms timeout before it accepts a Deck
                // (SDL_hidapi_steamdeck.c, HIDAPI_DriverSteamDeck_InitDevice),
                // so a persona held to the 15.6 ms system tick can be passed
                // over. The median gap carries the clock: load delays a few
                // frames, while a clock held to the tick delays every one.
                // Load that lasts can delay most of a window, so a slow one
                // is read again, up to three times.
                double slowest = Math.Max(1.5 * t.IdleMs, TickBoundMs);
                var idle = Collect(path, inLen, l => l.Count >= WindowFrames);
                double idleGap = MedianGap(idle);
                for (int again = 0; again < 3 && (idle.Count < WindowFrames || idleGap > slowest); again++)
                {
                    Console.WriteLine($"     {idle.Count} idle frames, median gap {idleGap:F1} ms, read again");
                    idle = Collect(path, inLen, l => l.Count >= WindowFrames);
                    idleGap = MedianGap(idle);
                }
                Check($"idle frames keep the declared {t.IdleMs} ms cadence",
                      idle.Count >= WindowFrames && idleGap <= slowest,
                      $"{idle.Count} frames, median gap {idleGap:F1} ms, declared {t.IdleMs} ms");

                // Issue #72 item 2. A consumer that submits every
                // millisecond, or every 4 ms, does not speed the device up:
                // the persona reports on its own clock, one report a period,
                // carrying the latest state. Load only delays reports, so
                // the upper bound holds on a loaded machine.
                FastSubmitRate(c, prof, path, inLen, t.IdleMs, 1000);
                FastSubmitRate(c, prof, path, inLen, t.IdleMs, 250);

                // A raw consumer is the only source on the wire. PadForge
                // feeds Valve personas only through SubmitRawReport, so an
                // idle repeat of any state of the SDK's own would put a
                // released pad between the consumer's frames.
                int frameLen = t.OwnId ? t.Len : t.Len - 1;
                var rawFrame = new byte[frameLen];
                Array.Copy(t.Head, rawFrame, t.Head.Length);
                int mark = frameLen - 4;
                rawFrame[mark] = 0xA5; rawFrame[mark + 1] = 0x5A;
                rawFrame[mark + 2] = 0xC3; rawFrame[mark + 3] = 0x3C;
                bool Ours(byte[] r)
                {
                    int o = t.OwnId ? mark : mark + 1;
                    return r[o] == 0xA5 && r[o + 1] == 0x5A && r[o + 2] == 0xC3 && r[o + 3] == 0x3C;
                }
                using (var feedStop = new ManualResetEventSlim(false))
                {
                    var feeder = new Thread(() =>
                    {
                        try
                        {
                            while (!feedStop.IsSet)
                            {
                                if (t.OwnId) c.SubmitRawExtendedReport(rawFrame);
                                else c.SubmitRawReport(rawFrame);
                                feedStop.Wait(4);
                            }
                        }
                        catch (ObjectDisposedException) { }
                    }) { IsBackground = true };
                    feeder.Start();
                    // The window starts eight frames after the consumer's
                    // first frame reaches the wire, so it holds the
                    // consumer's stream and not the switch from the SDK's
                    // own state, however late load makes that first frame.
                    int Steady(List<(double T, byte[] F)> l)
                    {
                        int first = l.FindIndex(r => Ours(r.F));
                        return first < 0 ? l.Count : Math.Min(l.Count, first + 8);
                    }
                    var fed = Collect(path, inLen, l => l.Count - Steady(l) >= WindowFrames);
                    int from = Steady(fed);
                    var steady = fed.GetRange(from, fed.Count - from);
                    int foreign = steady.FindAll(r => !Ours(r.F)).Count;
                    Check("a raw consumer's frames are the only frames on the wire",
                          steady.Count >= WindowFrames && foreign == 0,
                          $"{steady.Count - foreign} ours, {foreign} not");
                    feedStop.Set();
                    feeder.Join(500);
                }

                // Once the raw consumer goes quiet, its own last frame keeps
                // the stream up at the declared cadence.
                var quiet = Collect(path, inLen, l => l.Count >= WindowFrames);
                double quietGap = MedianGap(quiet);
                int quietForeign = quiet.FindAll(r => !Ours(r.F)).Count;
                for (int again = 0; again < 3 && (quiet.Count < WindowFrames || quietGap > slowest); again++)
                {
                    Console.WriteLine($"     {quiet.Count} quiet frames, median gap {quietGap:F1} ms, read again");
                    quiet = Collect(path, inLen, l => l.Count >= WindowFrames);
                    quietGap = MedianGap(quiet);
                    quietForeign += quiet.FindAll(r => !Ours(r.F)).Count;
                }
                Check("a quiet raw consumer's own frame repeats at the declared cadence",
                      quiet.Count >= WindowFrames && quietGap <= slowest && quietForeign == 0,
                      $"{quiet.Count} frames, median gap {quietGap:F1} ms, {quietForeign} foreign");
            }
            catch (Exception ex) { Check("persona created without throwing", false, ex.Message); }
            finally { c?.Dispose(); }
        }

        Console.WriteLine();
        Console.WriteLine(s_fail == 0
            ? "=== ALL THREE VALVE PERSONAS EMIT CORRECT FRAMES ==="
            : $"=== {s_fail} check(s) FAILED ===");
        return s_fail == 0 ? 0 : 1;
    }
}
