// Part E of the Switch 2 Pro composite persona check: the Steam client.
//
// Steam added Switch 2 controllers over USB on Windows in November 2025.
// Its start sequence is in no source, so this part hands the persona to a
// running Steam client and reads back what Steam did: Steam's own logs, and
// every command it sent down the bulk pipe.
//
// Clients before the one built on December 21, 2026 put the pad on report
// 0x05, counted 100 reports to choose their sensor constants and then sent
// one more enable. That client puts it on report 0x09, whose motion needs no
// such choice, and stops after the player LED. Steam updates itself when it
// starts, so this part takes either.
//
// Nothing but gravity is submitted. No button, no stick: a Steam desktop
// layout bound to the pad cannot reach the desktop.
//
// `--steam-explore` runs the same session and prints all of it, asserting
// nothing. It is the tool for the day Steam sends a command the persona
// lacks.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;

using HIDMaestro;

internal static partial class Program
{
    static string? SteamRoot()
    {
        foreach (var p in new[] { @"C:\Program Files (x86)\Steam", @"C:\Program Files\Steam" })
            if (File.Exists(Path.Combine(p, "steam.exe"))) return p;
        return null;
    }

    static bool SteamRunning() => Process.GetProcessesByName("steam").Length > 0;

    static bool AnySteamRunning()
        => new[] { "steam", "steamwebhelper", "steamservice" }.Any(n => Process.GetProcessesByName(n).Length > 0);

    /// <summary>Start Steam to the tray when it is not running. Returns
    /// false when it would not come up.</summary>
    static bool EnsureSteam(string root, string log, out bool startedHere)
    {
        startedHere = false;
        if (SteamRunning()) return true;
        Console.WriteLine("  starting Steam (-silent)...");
        long before = SteamDeviceLog.Length(log);
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = Path.Combine(root, "steam.exe"),
                Arguments = "-silent",
                UseShellExecute = false,
                CreateNoWindow = true,
            });
            startedHere = true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"  [SKIP] could not start Steam: {ex.Message}");
            return false;
        }
        // Far enough up to be writing its controller log.
        for (int i = 0; i < 120 && SteamDeviceLog.Length(log) == 0; i++) Thread.Sleep(500);
        for (int i = 0; i < 60 && !(SteamRunning() && SteamDeviceLog.Length(log) > 0); i++) Thread.Sleep(500);
        // Until the controller log opens this session with the client's
        // version line, for up to the 8 s this waited before.
        var up = Stopwatch.StartNew();
        while (up.ElapsedMilliseconds < 8000
               && !SteamDeviceLog.Read(log, before).Contains("Client version:", StringComparison.Ordinal))
            Thread.Sleep(100);
        return SteamRunning();
    }

    /// <summary>Shut down the Steam this run started and wait for the whole
    /// tree, so nothing after it finds a pad Steam still holds.</summary>
    static void StopSteam(string root)
    {
        Console.WriteLine("  shutting Steam back down (this run started it)");
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = Path.Combine(root, "steam.exe"),
                Arguments = "-shutdown",
                UseShellExecute = false,
                CreateNoWindow = true,
            });
            // A claim is an open handle, which Windows closes before a
            // process it held in ends.
            var down = Stopwatch.StartNew();
            while (down.ElapsedMilliseconds < 60_000 && AnySteamRunning()) Thread.Sleep(100);
            Console.WriteLine(AnySteamRunning() ? "  WARNING: Steam processes still present after shutdown" : "  Steam is fully down");
        }
        catch { }
    }

    static void PartE(HMContext ctx)
    {
        Console.WriteLine("\n== Part E: the Steam client ==");
        if (s_liveSkipped) { Console.WriteLine("  [SKIP] see part B"); return; }
        string? root = SteamRoot();
        if (root == null) { Console.WriteLine("  [SKIP] no Steam client installed on this machine."); return; }
        string controllerLog = Path.Combine(root, "logs", "controller.txt");
        string consoleLog = Path.Combine(root, "logs", "console_log.txt");

        if (!EnsureSteam(root, controllerLog, out bool startedHere))
        {
            Console.WriteLine("  [SKIP] Steam did not come up.");
            return;
        }
        Attached? a = null;
        try
        {
            long controllerBase = SteamDeviceLog.Length(controllerLog), consoleBase = SteamDeviceLog.Length(consoleLog);
            var profile = ctx.GetProfile(ProfileId)!;
            a = Attached.Create(ctx, profile, null, out string? skip);
            if (a == null) { Console.WriteLine($"  [SKIP] {skip}"); return; }
            a.Stage(new HMGamepadState { AccelGY = 1.0f });
            var device = a.Pad.UsbipHandle!.Device;
            var s2 = Switch2View.Of(device);

            // Steam opens the pad and starts it. Its last command is the
            // enable that follows its 100 reports on report 0x05, and the
            // player LED on report 0x09.
            string controller = "", console = "";
            bool opened = false;
            byte picked = 0;
            for (int i = 0; i < 900 && !opened; i++)
            {
                Thread.Sleep(100);
                controller = SteamDeviceLog.Read(controllerLog, controllerBase);
                var log = s2.SnapshotBulkLog();
                picked = log.LastOrDefault(p => p.Length >= 9 && p[0] == 0x03 && p[3] == 0x0A)?[8] ?? 0;
                opened = controller.Contains("Steam controller device opened", StringComparison.Ordinal)
                      && log.Skip(17).Any(p => p.Length >= 9 && (picked == 0x09 ? p[0] == 0x09 && p[3] == 0x07 : p[0] == 0x0C && p[3] == 0x04));
            }
            // Steam flushes its console log apart from its controller log. On
            // 2026-12-24 the line for a pad it had already opened was not in
            // the file yet, and stood in it seconds later with the time of
            // the open. So the line is waited for, up to 15 s.
            string added = "";
            for (int i = 0; i < 150 && added.Length == 0; i++)
            {
                if (i > 0) Thread.Sleep(100);
                console = SteamDeviceLog.Read(consoleLog, consoleBase);
                // Whole lines alone: the last one may still be half written.
                added = console[..(console.LastIndexOf('\n') + 1)].Split('\n')
                    .FirstOrDefault(l => l.Contains("Added HIDAPI device", StringComparison.Ordinal)
                                      && l.Contains("PID 0x2069", StringComparison.OrdinalIgnoreCase)) ?? "";
            }
            Check("Steam's SDL adds the persona as 'Nintendo Switch Pro Controller' on its Switch 2 driver",
                  added.Contains("'Nintendo Switch Pro Controller'", StringComparison.Ordinal)
                  && added.Contains("VID 0x057e", StringComparison.OrdinalIgnoreCase)
                  && added.Contains("SDL_JOYSTICK_HIDAPI_SWITCH2 (ENABLED)", StringComparison.Ordinal),
                  added.Trim());
            Check("with the persona's own serial", added.Contains("serial " + a.Serial, StringComparison.Ordinal), a.Serial);
            Check("Steam finds the device and reads its identity",
                  controller.Contains("type: 057e 2069", StringComparison.OrdinalIgnoreCase)
                  && controller.Contains("Product:      Nintendo Switch Pro Controller", StringComparison.Ordinal));
            Check("Steam opens it as a controller of its own, on the HIDAPI driver",
                  controller.Contains("Steam controller device opened", StringComparison.Ordinal)
                  && controller.Contains("Controller using HIDAPI driver, vid=0x057e, pid=0x2069", StringComparison.OrdinalIgnoreCase));

            var timed = s2.SnapshotBulkLogTimed();
            string sequence = string.Join(" ", timed.Select(e => LogLine(e.Payload)));
            Console.WriteLine($"  bulk commands received: {sequence}");
            const string start = "02/01 02/01 02/01 02/01 02/01 02/01 02/01 07/01 0C/02 11/01 0A/08 0C/04 01/0C 01/01 08/02 03/0A 03/0D";
            Check("Steam starts the pad with the sequence SDL uses, whole and in order", sequence.StartsWith(start, StringComparison.Ordinal), sequence);
            Check("every command Steam sent is one the persona's table names or SDL sends",
                  timed.All(e => e.Payload.Length >= 8 && KnownCommand(e.Payload)),
                  string.Join(" ", timed.Where(e => e.Payload.Length < 8 || !KnownCommand(e.Payload)).Select(e => X(e.Payload))));
            bool led = timed.Skip(17).Any(e => e.Payload[0] == 0x09 && e.Payload[3] == 0x07);
            if (picked == 0x09)
                Check("Steam set its player LED", led);
            else
                Check("Steam set its player LED and, after counting 100 reports, sent one more enable",
                      led && timed.Skip(17).Any(e => e.Payload[0] == 0x0C && e.Payload[3] == 0x04));
            Check("the pad is on the report Steam selected, 0x05 or 0x09, with the IMU feature enabled",
                  s2.ReportsOn && picked is 0x05 or 0x09 && s2.SelectedReport == picked && (s2.FeatureEnabled & 0x04) != 0,
                  $"report 0x{s2.SelectedReport:X2}, mask 0x{s2.FeatureMask:X2}, enabled 0x{s2.FeatureEnabled:X2}");
            // Gravity on Y is 4096 counts in report 0x05 and 0x10000000 in
            // the 30 bytes of motion of 0x09.
            var streamed = s2.NextReport(picked);
            Check("that report carries the pad's motion",
                  streamed.Length == 64 && streamed[0] == picked
                  && (picked == 0x09 ? streamed[15] == 30 && BitConverter.ToInt32(streamed, 16 + 0x18) == 0x10000000 : BitConverter.ToInt16(streamed, 0x35) == 4096),
                  X(streamed));

            // Hold it and watch for Steam dropping it.
            // Each second of the hold is counted. Steam dropping the pad leaves
            // a second with almost no reads, while Steam slowed by other work
            // still reads most of them. More than 250 a second is a report the
            // clock did not send, which no load makes.
            uint before = s2.ReportsSent;
            var hold = Stopwatch.StartNew();
            var perSecond = new List<uint>();
            for (int s = 0; s < 8; s++)
            {
                uint at = s2.ReportsSent;
                Thread.Sleep(1000);
                perSecond.Add(s2.ReportsSent - at);
            }
            uint sent = s2.ReportsSent - before;
            double rate = sent * 1000.0 / hold.ElapsedMilliseconds;
            Check("Steam keeps reading: it takes the persona's reports in each of eight more seconds, none past 250 a second",
                  perSecond.All(n => n >= 50) && rate < 252, $"{sent} reports, {rate:F1} a second, by second {string.Join(" ", perSecond)}");
            string after = SteamDeviceLog.Read(controllerLog, controllerBase);
            // Config sets can land after the open, so this reads the log as
            // it stands after the hold.
            Check("Steam gives it the Switch Pro configuration set",
                  after.Contains("configset_controller_switch_pro.vdf", StringComparison.OrdinalIgnoreCase));
            // Steam's close line names no device, and another program's
            // device closing meanwhile writes it too (probe_common/
            // SteamDeviceLog.cs). So the close is read off Windows: while
            // Steam's SDL holds the persona's HID interface, an open that
            // shares nothing fails.
            bool held = SteamDeviceLog.HeldOpen(a.HidPath!, out int error);
            Check("Steam does not close it", held,
                  held ? "Steam holds its HID interface" : $"an open that shares nothing got error {error}");
            Check("Steam never left a bulk read to time out", device.BulkReadsCanceled == 0, $"{device.BulkReadsCanceled} canceled");
            Console.WriteLine("  [NOTE] the gyro moving in Steam's own controller settings is a screen check and was not run here.");
        }
        finally
        {
            if (a != null)
            {
                a.Dispose();
                Check("teardown removes the USB device", a.WaitGone(15000));
            }
            if (startedHere) StopSteam(root);
        }
    }

    /// <summary>Commands the persona's table names, plus the two of SDL's
    /// start it answers with no data.</summary>
    static bool KnownCommand(byte[] p) => ((p[0] << 8) | p[3]) switch
    {
        0x0201 or 0x0204 or 0x0303 or 0x030A or 0x030D or 0x0701 or 0x0907 or 0x0A08
            or 0x0C01 or 0x0C02 or 0x0C03 or 0x0C04 or 0x0C05 or 0x1001 or 0x1101 or 0x1103
            or 0x010C or 0x0101 or 0x0802 => true,
        _ => false,
    };

    /// <summary>--steam-explore: attach the persona under a running Steam
    /// and print everything observable, asserting nothing.</summary>
    static int SteamExplore(HMContext ctx, int seconds)
    {
        string? root = SteamRoot();
        if (root == null) { Console.WriteLine("no Steam install"); return 2; }
        string log = Path.Combine(root, "logs", "controller.txt");
        var others = new[] { "controller_ui.txt", "console_log.txt", "steamui_system.txt" }
            .Select(n => Path.Combine(root, "logs", n)).ToArray();

        if (!EnsureSteam(root, log, out bool startedHere)) return 2;
        long baseline = SteamDeviceLog.Length(log);
        var otherBase = others.Select(SteamDeviceLog.Length).ToArray();

        var profile = ctx.GetProfile(ProfileId)!;
        var a = Attached.Create(ctx, profile, null, out string? skip);
        if (a == null) { Console.WriteLine($"skip: {skip}"); return 2; }
        try
        {
            a.Stage(new HMGamepadState { AccelGY = 1.0f });
            var device = a.Pad.UsbipHandle!.Device;
            var s2 = Switch2View.Of(device);
            long t0 = Stopwatch.GetTimestamp();
            for (int i = 0; i < seconds; i++)
            {
                Thread.Sleep(1000);
                if (i % 5 == 4)
                    Console.WriteLine($"  t+{i + 1}s: reports {(s2.ReportsOn ? "on" : "off")}, report 0x{s2.SelectedReport:X2}, mask 0x{s2.FeatureMask:X2}, " +
                                      $"enabled 0x{s2.FeatureEnabled:X2}, LEDs 0x{s2.PlayerLeds:X2}, {s2.SnapshotBulkLog().Count} bulk commands, " +
                                      $"{s2.ReportsSent} reports sent, {device.BulkReadsCanceled} bulk reads canceled");
            }
            Console.WriteLine("\n-- bulk commands, ms after attach --");
            foreach (var e in s2.SnapshotBulkLogTimed())
                Console.WriteLine($"  {(e.Ticks - t0) * 1000.0 / Stopwatch.Frequency,9:F1}  {X(e.Payload)}");
            Console.WriteLine("\n-- Steam controller.txt since attach --");
            Console.WriteLine(SteamDeviceLog.Read(log, baseline));
            for (int i = 0; i < others.Length; i++)
            {
                string fresh = SteamDeviceLog.Read(others[i], otherBase[i]);
                var lines = fresh.Split('\n').Where(l => l.Contains("057e", StringComparison.OrdinalIgnoreCase) || l.Contains("2069")
                    || l.Contains("Switch", StringComparison.OrdinalIgnoreCase) || l.Contains("Nintendo", StringComparison.OrdinalIgnoreCase)).ToArray();
                Console.WriteLine($"\n-- {Path.GetFileName(others[i])}: {lines.Length} matching line(s) --");
                foreach (var l in lines.Take(40)) Console.WriteLine("  " + l.TrimEnd());
            }
        }
        finally
        {
            a.Dispose();
            a.WaitGone(15000);
            if (startedHere) StopSteam(root);
        }
        return 0;
    }
}
