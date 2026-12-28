// --plugout [cycles]: a DualSense with sound and an Xbox 360 pad on USB/IP,
// created, streamed and disposed again and again while a program writes to
// them. Then a dropped connection, after which the device comes back, and
// attaches that end early (Program.Held.cs). The host controller's ports are
// listed before and after.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;

using HIDMaestro;
using HIDMaestro.Internal.Usbip;

using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

internal static partial class Program
{
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool WriteFile(IntPtr file, byte[] buffer, int length, out int written, IntPtr overlapped);

    [StructLayout(LayoutKind.Sequential)] struct Rumble { public ushort Left, Right; }
    [DllImport("xinput1_4.dll")] static extern uint XInputSetState(uint user, ref Rumble rumble);

    static string PortList() => string.Join(", ", VhciClient.GetImportedDevices().Select(r => $"{r.Port}: {r.BusId} at {r.Host}:{r.Service}")) is { Length: > 0 } s ? s : "none";

    static int PlugoutLive(int cycles)
    {
        Console.WriteLine($"=== USB/IP plug-outs under load, {cycles} cycles ===");
        using var ctx = new HMContext();
        ctx.LoadDefaultProfiles();
        var before = VhciClient.GetImportedDevices();
        Console.WriteLine($"  ports before: {PortList()}");
        var disposes = new List<long>();
        int dsWritten = 0, padWritten = 0, dsSeen = 0, played = 0, failures = 0;
        for (int i = 0; i < cycles; i++)
        {
            foreach (string id in new[] { "dualsense-composite", "xbox-360-wired" })
            {
                bool ds = id == "dualsense-composite";
                var c = ctx.CreateController(ctx.GetProfile(id)!, null, HMBackend.Usbip);
                bool stop = false;
                int written = 0;
                var writer = new Thread(() =>
                {
                    string? path = null;
                    for (int t = 0; ds && t < 100 && path == null && !Volatile.Read(ref stop); t++) { path = FindHidDevicePath(0x054C, 0x0CE6); if (path == null) Thread.Sleep(20); }
                    IntPtr h = path == null ? new IntPtr(-1) : CreateFileW(path, 0xC0000000, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
                    var report = new byte[48];
                    report[0] = 2;
                    var end = Stopwatch.StartNew();
                    while (end.ElapsedMilliseconds < 20_000)
                    {
                        bool ok;
                        if (ds) { report[1] = 3; report[3]++; ok = h != new IntPtr(-1) && WriteFile(h, report, report.Length, out _, IntPtr.Zero); }
                        else
                        {
                            var r = new Rumble { Left = (ushort)(written * 257), Right = 1000 };
                            ok = false;
                            for (uint u = 0; u < 4; u++) ok |= XInputSetState(u, ref r) == 0;
                        }
                        if (ok) Interlocked.Increment(ref written);
                        else if (Volatile.Read(ref stop)) break;
                        else Thread.Sleep(1);
                    }
                    if (h != new IntPtr(-1)) CloseHandle(h);
                }) { IsBackground = true };
                writer.Start();
                WasapiOut? sound = null;
                try
                {
                    var axes = new Dictionary<HMAxis, float> { [HMAxis.X] = 0f };
                    var state = new HMGamepadState { Axes = axes };
                    var run = Stopwatch.StartNew();
                    int n = 0;
                    while (run.ElapsedMilliseconds < (ds ? 2500 : 700))
                    {
                        axes[HMAxis.X] = (n++ % 200) / 200f;
                        c.SubmitState(in state);
                        if (ds && sound == null && n % 50 == 0 && FindEndpoint(DataFlow.Render, "Wireless Controller") is { } render)
                        {
                            try
                            {
                                sound = new WasapiOut(render, AudioClientShareMode.Shared, true, 50);
                                sound.Init(new SignalGenerator(48000, 2) { Type = SignalGeneratorType.Sin, Frequency = 440, Gain = 0.1 });
                                sound.Play();
                                played++;
                            }
                            catch (Exception e) { Console.WriteLine($"  [note] cycle {i + 1}: the sound did not start: {e.Message}"); sound = null; }
                        }
                        Thread.Sleep(2);
                    }
                }
                finally
                {
                    var sw = Stopwatch.StartNew();
                    c.Dispose();
                    disposes.Add(sw.ElapsedMilliseconds);
                    Volatile.Write(ref stop, true);
                    try { sound?.Dispose(); } catch { /* its device is gone */ }
                }
                if (!writer.Join(10_000)) { failures++; Console.WriteLine($"  [FAIL] cycle {i + 1}, {id}: the writer still waits 10 s after the dispose"); }
                if (ds) { dsWritten += written; if (written > 0) dsSeen++; } else padWritten += written;
            }
            Console.WriteLine($"  cycle {i + 1}: disposes {disposes[^2]} and {disposes[^1]} ms, ports {PortList()}");
        }
        disposes.Sort();
        Check($"{cycles} cycles, every writer returned", failures == 0);
        Check("the program wrote to both devices", dsWritten > 0 && padWritten > 0, $"DualSense {dsWritten} reports in {dsSeen} cycles, Xbox 360 {padWritten}, sound in {played} cycles");
        Console.WriteLine($"  dispose: median {disposes[disposes.Count / 2]} ms, longest {disposes[^1]} ms");
        var after = VhciClient.GetImportedDevices();
        Check("the ports are as before", after.Count == before.Count, $"after: {PortList()}");

        // The connection drops with nobody here asking for it.
        using (var c = ctx.CreateController(ctx.GetProfile("dualsense-composite")!, null, HMBackend.Usbip))
        {
            string? Path() => FindHidDevicePath(0x054C, 0x0CE6);
            bool Wait(Func<bool> done, int ms) { var w = Stopwatch.StartNew(); while (w.ElapsedMilliseconds < ms) { if (done()) return true; Thread.Sleep(20); } return done(); }
            Check("the device is there before its connection drops", Wait(() => Path() != null, 10_000));
            var device = c.UsbipHandle!.Device;
            var server = UsbipServer.Current!;
            var connection = typeof(UsbipEmulatedDevice).GetField("_connection", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(device) as UsbipServer.Connection;
            // A device that is back at once can be gone for less time than a
            // look takes. A connection that ended stays ended, and Windows
            // notes when a device arrived, so both show it afterward.
            long Arrival() => CM_Locate_DevNodeW(out uint dn, device.Descriptors.UsbInstanceId!, 0) == 0 ? PropertyTime(dn, LastArrivalKey) : 0;
            long arrived = Arrival();
            Check("Windows has the time it arrived", arrived > 0, $"{arrived}");
            var sw = Stopwatch.StartNew();
            connection!.Close();
            Check("it leaves", Wait(() => connection.Served == null, 30_000), $"{sw.ElapsedMilliseconds} ms");
            Check("and is plugged in again", Wait(() => connection.Served == null && server.Serves(device) && VhciClient.FindLocation("127.0.0.1", server.Port, device.BusId) > 0, 30_000), $"{sw.ElapsedMilliseconds} ms, ports {PortList()}");
            long since = 0;
            Check("Windows has it again, as a new arrival", Wait(() => (since = Arrival()) > arrived && Path() != null, 30_000), $"{sw.ElapsedMilliseconds} ms, arrived {(since - arrived) / 10_000} ms after the arrival before");
        }
        HeldAttaches(ctx);
        after = VhciClient.GetImportedDevices();
        Check("the ports are as before", after.Count == before.Count, $"after: {PortList()}");
        Console.WriteLine($"\n=== {s_total - s_failures}/{s_total} checks passed ===");
        return s_failures == 0 ? 0 : 1;
    }
}
