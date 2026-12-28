// A composite restarted by Windows, the way Device Manager restarts one. The
// root hub's filter puts itself on a device once, as the hub first reports
// it, so the restarted device runs without it until HIDMaestro has plugged it
// in again. --restart runs this alone.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;

using HIDMaestro;
using HIDMaestro.Internal.Usbip;

using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

internal static partial class Program
{
    static int RestartLive()
    {
        Console.WriteLine("=== dualsense-composite restarted by Windows ===");
        using (var ctx = new HMContext())
        {
            ctx.LoadDefaultProfiles();
            RestartedAlone(ctx);
        }
        Console.WriteLine($"\n=== {s_total - s_failures}/{s_total} checks passed ===");
        return s_failures == 0 ? 0 : 1;
    }

    /// <summary>With a controller of its own: Windows restarts no device
    /// that a program holds open.</summary>
    static void RestartedAlone(HMContext ctx)
    {
        int age = UsbipEmulatedDevice.RestartImportAgeMs;
        UsbipEmulatedDevice.RestartImportAgeMs = 0;
        try
        {
            using (var c = ctx.CreateController(ctx.GetProfile("dualsense-composite")!, null, HMBackend.Usbip))
            {
                Check("the sound endpoint appeared", WaitFor(() => FindEndpoint(DataFlow.Render, "Wireless Controller") != null, 15_000));
                Restarted(c);
                // Once more with a record of the port that takes long to
                // write, as on a busy PC: the plug-out then returns while its
                // connection still ends.
                var device = c.UsbipHandle!.Device;
                var record = device.VhciPortChanged;
                device.VhciPortChanged = port =>
                {
                    if (port == 0) Thread.Sleep(200);
                    record?.Invoke(port);
                };
                Restarted(c);
            }
            WaitCompositeGone();
        }
        finally { UsbipEmulatedDevice.RestartImportAgeMs = age; }
    }

    static bool WaitFor(Func<bool> done, int ms)
    {
        var sw = Stopwatch.StartNew();
        while (!done())
        {
            if (sw.ElapsedMilliseconds > ms) return false;
            Thread.Sleep(50);
        }
        return true;
    }

    static void Restarted(HMController c)
    {
        Console.WriteLine("\n-- The composite restarted by Windows --");
        string id = c.UsbipHandle!.Device.Descriptors.UsbInstanceId!;
        string[] Stack() => CM_Locate_DevNodeW(out uint dn, id, 0) == 0 ? PropertyStrings(dn, StackKey) : Array.Empty<string>();
        bool Filtered() => Stack().Any(d => d.Equals(@"\Driver\HIDMaestroUsbipFilter", StringComparison.OrdinalIgnoreCase)
                                         || d.Equals(@"\Driver\usbip2_filter", StringComparison.OrdinalIgnoreCase));
        Check("its stack holds the root hub's filter", Filtered(), string.Join(" <- ", Stack()));
        // Windows answers 3010 when it cannot restart the device at that
        // moment, as while a program has it open. It is asked again after a
        // pause, five times in all.
        const int RebootRequired = 3010;
        var answers = new List<int>();
        while (answers.Count < 5)
        {
            if (answers.Count > 0) Thread.Sleep(2_000);
            using var p = Process.Start(new ProcessStartInfo("pnputil.exe", $"/restart-device \"{id}\"") { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true })!;
            p.StandardOutput.ReadToEnd();
            p.WaitForExit();
            answers.Add(p.ExitCode);
            if (p.ExitCode != RebootRequired) break;
        }
        Check("pnputil restarted it", answers[^1] == 0, $"exit code {string.Join(", then ", answers)}");
        var sw = Stopwatch.StartNew();
        Console.WriteLine($"  [diag] its stack after the restart: {string.Join(" <- ", Stack())}");
        bool back = WaitFor(Filtered, 30_000);
        Check("the filter is back on it", back, $"{sw.ElapsedMilliseconds} ms after the restart, {string.Join(" <- ", Stack())}");
        MMDevice? render = null;
        WaitFor(() => (render = FindEndpoint(DataFlow.Render, "Wireless Controller")) != null, 15_000);
        long bytes = 0;
        bool streamed = false;
        void Heard(HMAudioOutput o, ReadOnlyMemory<byte> pcm)
        {
            Interlocked.Add(ref bytes, pcm.Length);
            if (o.IsStreaming) Volatile.Write(ref streamed, true);
        }
        c.UsbAudio!.Output.FramesReceived += Heard;
        try
        {
            // The endpoint can go once more while Windows installs it.
            for (int attempt = 0; attempt < 10 && Interlocked.Read(ref bytes) == 0; attempt++)
            {
                try
                {
                    using var o = new WasapiOut(FindEndpoint(DataFlow.Render, "Wireless Controller")!, AudioClientShareMode.Shared, true, 50);
                    o.Init(new SignalGenerator(48000, 2) { Type = SignalGeneratorType.Sin, Frequency = 440, Gain = 0.1 });
                    o.Play();
                    WaitFor(() => Interlocked.Read(ref bytes) > 48000 && Volatile.Read(ref streamed), 2_000);
                }
                catch (Exception) { Thread.Sleep(500); }
            }
        }
        finally { c.UsbAudio!.Output.FramesReceived -= Heard; }
        Check("sound reaches the controller again, and its stream reads as open", Interlocked.Read(ref bytes) > 0 && Volatile.Read(ref streamed),
              $"{Interlocked.Read(ref bytes)} bytes, endpoint {(render != null ? "found" : "not found")}");
    }
}
