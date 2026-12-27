// The release on exit of a USB/IP keyboard or mouse, on the wire
// (UsbipReleaseHelper.cs, and hmswd.c "Release on exit"). A child of this
// probe holds a key or buttons and is killed. Its host is this process: the
// child imports its own device, as the server admits, and hands the host's
// end of the connection over (Socket.DuplicateAndClose), so the connection
// outlives the child as usbip-win2's does. No device reaches Windows.
//
//   1. Three keyboards of one program, two reads out on each, the child
//      killed with everything it started: one all-zero report each, then
//      the end of the connection.
//   2. A mouse with a second report for its extra buttons and no read out
//      at the kill: both reports let go in order, each on a read that comes
//      later.
//   3. A child killed after it has read part of a command: nothing is sent
//      and the connection ends.
//   4. Commands the child never read: a keyboard's lights, a control read,
//      an unlink of the oldest read and another read are answered in order,
//      and the release goes to the oldest read that is left.
//   5. A disposed device ends its helper while the program goes on, as a
//      full removal's UsbipReleaseHelper.End does with a device undisposed,
//      a new device gets a new one, and a program that returns from Main
//      without disposing it is let go for like a killed one.
//   6. A program that ends right as it answers a read: the release goes out
//      on that read and again on the next, since the host may have dropped
//      the first.
//   7. Its hmswd.exe ended by someone else: ReleasesOnConsumerExit turns
//      false, and the kill then ends the connection with nothing sent, which
//      is the control for every release above.
//   8. A gamepad has no slot and starts no helper.
//   9. A program that wants no helper (HMContext.AllowReleaseHelper false):
//      none is started, ReleasesOnConsumerExit is false, a kill sends
//      nothing, and the release the exit handler sends first in a program
//      that ends on its own goes out as before.
//
// hmswd.exe is gone at the end of each.

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;

using HIDMaestro;
using HIDMaestro.Internal;
using HIDMaestro.Internal.Usbip;

internal static partial class Program
{
    const int ReleaseIndex = Index + 20;

    [DllImport("ntdll.dll")]
    static extern int NtSuspendProcess(IntPtr process);

    /// <summary>The child: <paramref name="args"/> name the parent's
    /// process ID, the kind of device (keyboard, mouse, device for one with
    /// no controller, or alone for a keyboard of a program that wants no
    /// helper) and how many. It prints each device, then takes orders on its
    /// input until that closes.</summary>
    static int ReleaseChild(string[] args)
    {
        SetErrorMode(QuietErrorMode);
        int parent = int.Parse(args[1]), count = int.Parse(args[3]);
        string kind = args[2];
        HMContext.AllowReleaseHelper = kind != "alone";
        var ctx = new HMContext();
        var server = UsbipServer.GetOrStart();
        var ctor = typeof(HMController).GetConstructor(Private, new[]
        {
            typeof(HMContext), typeof(int), typeof(HMProfile), typeof(string), typeof(UsbipBackendHandle), typeof(string),
        }) ?? throw new MissingMethodException("HMController's private constructor changed.");
        var devices = new List<UsbipEmulatedDevice>();
        var controllers = new List<HMController>();
        void Make()
        {
            for (int i = 0; i < count; i++)
            {
                var d = kind == "mouse" ? new HidDescriptorBuilder().Mouse(reportId: 1).VendorButtons(3, 2) : new HidDescriptorBuilder().Keyboard();
                var p = new HMProfileBuilder().Id($"s43-release-{i}").Name("HIDMaestro Release Check").Vendor("HIDMaestro")
                    .Vid(0xBEEF).Pid((ushort)(0xF0E0 + i)).ProductString("HIDMaestro Release Check").ManufacturerString("HIDMaestro")
                    .Type(kind == "mouse" ? "mouse" : "keyboard").Connection("usb").FromDescriptorBuilder(d).Build();
                var device = new UsbipEmulatedDevice(p.Inner, ReleaseIndex + i);
                devices.Add(device);
                server.Register(device);
                var host = new Client(server.Port);
                host.SendImport(device.BusId);
                host.ReadExactly(8);
                host.ReadExactly(312);
                host.ControlOut(0x00, 0x09, 1, 0, Array.Empty<byte>());
                device.AwaitRelease();
                if (kind == "device") device.Release?.Keep(new[] { new byte[8] }, false);
                else controllers.Add((HMController)ctor.Invoke(new object?[] { ctx, ReleaseIndex + i, p, null, new UsbipBackendHandle(server, device), null }));
                bool on = kind == "device" ? SharedMemoryIO.ReleaseOnExitSupported(ReleaseIndex + i) : controllers[^1].ReleasesOnConsumerExit;
                Console.WriteLine($"DEVICE {(byte)typeof(UsbipEmulatedDevice).GetField("_primaryInEndpoint", Private)!.GetValue(device)! & 0x0F} {(on ? "on" : "off")} {host.HandOver(parent)}");
            }
            Console.WriteLine($"HELPER {UsbipReleaseHelper.HelperPid}");
        }
        Make();
        for (string? order; (order = Console.ReadLine()) != null; )
        {
            if (order == "press")
                foreach (var c in controllers)
                    if (kind == "mouse") c.SubmitMouse(new HMMouseState { Buttons = HMMouseButtons.Left | HMMouseButtons.Button6 });
                    else c.SubmitKeyboard(HMKeyModifiers.LeftShift, new[] { HMKey.A });
            if (order == "end") UsbipReleaseHelper.End();
            if (order == "let go") HMController.ReleaseAll(removing: false);
            if (order.StartsWith("answering ", StringComparison.Ordinal)) devices[0].Release!.Answering(uint.Parse(order[10..]));
            if (order == "dispose")
            {
                foreach (var d in devices) { server.Unregister(d); d.Dispose(); }
                for (int i = 0; i < devices.Count; i++) SharedMemoryIO.DestroyController(ReleaseIndex + i);
                devices.Clear();
            }
            if (order == "watched") Console.WriteLine($"WATCHED {controllers[0].ReleasesOnConsumerExit}");
            Console.WriteLine($"DONE {order}");
            if (order == "again") Make();
        }
        return 0;
    }

    /// <summary>A child and what this process holds of it: the host's end of
    /// each of its devices' connections, and its helper.</summary>
    sealed class Victim : IDisposable
    {
        public readonly Process Child;
        public readonly List<(Client Host, uint Endpoint, bool On)> Devices = new();
        public Process? Helper;

        public Victim(string kind, int count)
        {
            Child = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, $"--release-child {Environment.ProcessId} {kind} {count}")
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardInput = true,
            })!;
            Meet();
        }

        public void Meet()
        {
            foreach (var d in Devices) d.Host.Dispose();
            Devices.Clear();
            Helper = null;
            string line;
            while (!(line = Line()).StartsWith("HELPER ", StringComparison.Ordinal))
            {
                string[] p = line.Split(' ');
                if (p[0] == "DEVICE") Devices.Add((new Client(p[3]), uint.Parse(p[1]), p[2] == "on"));
            }
            if (int.Parse(line[7..]) is var pid && pid == 0) return;
            Helper = Process.GetProcessById(pid);
            _ = Helper.Handle;  // open while it runs, so its end is seen
        }

        string Line() => Child.StandardOutput.ReadLine() ?? throw new InvalidOperationException("the child ended early");

        /// <summary>Give an order and wait until it is done. The last line
        /// the child printed before that.</summary>
        public string Tell(string order)
        {
            Child.StandardInput.WriteLine(order);
            string last = "";
            for (string line; (line = Line()) != $"DONE {order}"; ) last = line;
            return last;
        }

        public bool HelperEnds() => Helper != null && Helper.WaitForExit(Hang);

        public void Dispose()
        {
            if (!Child.HasExited) { Child.Kill(); Child.WaitForExit(); }
            foreach (var d in Devices) d.Host.Dispose();
        }
    }

    static void ReleaseOnExit(HMContext ctx)
    {
        Console.WriteLine("\n-- a USB/IP keyboard or mouse whose program ends with keys or buttons down --");
        static string Show(IEnumerable<byte[]> reports) => string.Join(" ", reports.Select(Convert.ToHexString)) is { Length: > 0 } s ? s : "nothing";

        using (var v = new Victim("keyboard", 3))
        {
            Check("three keyboards of one program read ReleasesOnConsumerExit true, with one hmswd.exe",
                  v.Devices.Count == 3 && v.Devices.All(d => d.On) && v.Helper is { ProcessName: "hmswd" }, $"{v.Devices.Count(d => d.On)} on, {v.Helper?.ProcessName ?? "no helper"}");
            foreach (var d in v.Devices) { d.Host.Read(d.Endpoint); d.Host.Read(d.Endpoint); }
            v.Tell("press");
            var down = v.Devices.Select(d => d.Host.NextReport()).ToList();
            Check("each keyboard's host has Left Shift and A down (the control)", down.All(r => r.Length == 8 && r[0] == 0x02 && r[2] == 0x04), Show(down));
            foreach (var d in v.Devices) d.Host.Read(d.Endpoint);
            v.Child.Kill(entireProcessTree: true);
            var after = v.Devices.Select(d => d.Host.UntilClosed(d.Endpoint)).ToList();
            Check("the program killed with everything it started: each host gets one report with every key up, and then the connection ends",
                  after.All(a => a.Closed && a.Reports.Count == 1 && a.Reports[0].Length == 8 && a.Reports[0].All(b => b == 0)),
                  string.Join(", ", after.Select(a => $"{Show(a.Reports)}{(a.Closed ? "" : " (still open)")}")));
            Check("and hmswd.exe ends", v.HelperEnds());
        }

        using (var v = new Victim("mouse", 1))
        {
            var (host, ep, on) = v.Devices[0];
            host.Read(ep);
            host.Read(ep);
            v.Tell("press");
            var down = new List<byte[]> { host.NextReport(), host.NextReport() };
            Check("a mouse with a report for its extra buttons: the left button and button 6 are down, one in each report (the control)",
                  on && down[0][0] == 1 && down[0][1] == 1 && down[1].AsSpan().SequenceEqual(new byte[] { 2, 1 }), Show(down));
            v.Child.Kill();
            v.Child.WaitForExit();
            host.Read(ep);
            var after = host.UntilClosed(ep);
            Check("killed with no read out: both reports let go in order on the host's next reads, and then the connection ends",
                  after.Closed && after.Reports.Count == 2 && after.Reports[0].Length == down[0].Length && after.Reports[0][0] == 1
                  && after.Reports[0].Skip(1).All(b => b == 0) && after.Reports[1].AsSpan().SequenceEqual(new byte[] { 2, 0 }),
                  $"{Show(after.Reports)}{(after.Closed ? "" : " (still open)")}");
            Check("and hmswd.exe ends", v.HelperEnds());
        }

        using (var v = new Victim("keyboard", 1))
        {
            var (host, ep, _) = v.Devices[0];
            host.Read(ep);
            host.Read(ep);
            v.Tell("press");
            host.NextReport();
            host.SendPartOfCommand();
            Thread.Sleep(300);
            v.Child.Kill();
            var after = host.UntilClosed(ep);
            Check("killed with part of a command read: the connection ends with nothing sent", after.Closed && after.Reports.Count == 0, Show(after.Reports));
            Check("and hmswd.exe ends", v.HelperEnds());
        }

        using (var v = new Victim("keyboard", 1))
        {
            var (host, ep, _) = v.Devices[0];
            host.Read(ep);
            uint oldest = host.Read(ep);
            v.Tell("press");
            host.NextReport();
            uint left = host.Read(ep);
            NtSuspendProcess(v.Child.Handle);
            uint lights = host.SendControl(0x21, 0x09, 0x0200, 0, new byte[] { 2 }, 0);
            uint asked = host.SendControl(0x80, 0x06, 0x0100, 0, null, 18);
            uint unlink = host.NextSeq();
            host.SendUnlink(unlink, oldest);
            host.Read(ep);
            v.Child.Kill();
            var a = host.ReadRet(lights);
            var b = host.ReadRet(asked);
            int c = host.ReadRetUnlink(unlink);
            var r = host.ReadRet(left);
            Check("commands the program never read: its lights are taken, a control read stalls and a read is unlinked",
                  a.Status == 0 && a.ActualLength == 1 && b.Status == -32 && c == -104, $"statuses {a.Status}, {b.Status} and {c}");
            Check("and the oldest read that is left gets every key up", r.Status == 0 && r.Data.Length == 8 && r.Data.All(x => x == 0) && !host.SawSeqnum(oldest), Show(new[] { r.Data }));
            var after = host.UntilClosed(ep);
            Check("and then the connection ends", after.Closed && after.Reports.Count == 0, Show(after.Reports));
            Check("and hmswd.exe ends", v.HelperEnds());
        }

        using (var v = new Victim("device", 2))
        {
            var first = v.Helper;
            v.Tell("dispose");
            // The host ends a disposed device's connection, so it is still
            // open here.
            Check("two disposed devices: nothing is sent for them, and hmswd.exe ends while the program runs",
                  v.Devices.All(d => d.On && d.Host.Within(0) == "nothing") && v.HelperEnds() && !v.Child.HasExited);
            v.Tell("again");
            v.Meet();
            bool ran = v.Helper is { HasExited: false };
            v.Tell("end");
            Check("a full removal ends hmswd.exe with the devices undisposed before it deletes the file", ran && v.Helper!.HasExited);
            v.Tell("dispose");
            v.Tell("again");
            v.Meet();
            Check("two more devices of the program get a new hmswd.exe", v.Devices.Count == 2 && v.Devices.All(d => d.On) && v.Helper != null && v.Helper.Id != first?.Id,
                  $"{v.Devices.Count(d => d.On)} on");
            foreach (var d in v.Devices) { d.Host.Read(d.Endpoint); d.Host.Read(d.Endpoint); }
            v.Child.StandardInput.Close();
            var after = v.Devices.Select(d => d.Host.UntilClosed(d.Endpoint)).ToList();
            Check("a program that returns from Main without disposing them: each host gets its release report, and then the connection ends",
                  after.All(a => a.Closed && a.Reports.Count == 1 && a.Reports[0].Length == 8 && a.Reports[0].All(b => b == 0)),
                  string.Join(", ", after.Select(a => $"{Show(a.Reports)}{(a.Closed ? "" : " (still open)")}")));
            Check("and hmswd.exe ends", v.HelperEnds());
        }

        using (var v = new Victim("device", 1))
        {
            var (host, ep, _) = v.Devices[0];
            uint first = host.Read(ep);
            host.Read(ep);
            // Answered after both reads, so the device has both.
            host.ControlIn(0x80, 0x06, 0x0100, 0, 18);
            v.Tell($"answering {first}");
            v.Child.Kill();
            var after = host.UntilClosed(ep);
            Check("killed right as it answers a read: the release goes on that read and on the next, and then the connection ends",
                  after.Closed && after.Reports.Count == 2 && after.Reports.All(r => r.Length == 8 && r.All(b => b == 0)) && host.SawSeqnum(first), Show(after.Reports));
            Check("and hmswd.exe ends", v.HelperEnds());
        }

        using (var v = new Victim("keyboard", 1))
        {
            var (host, ep, _) = v.Devices[0];
            host.Read(ep);
            host.Read(ep);
            v.Tell("press");
            host.NextReport();
            string with = v.Tell("watched");
            v.Helper!.Kill();
            v.HelperEnds();
            string without = v.Tell("watched");
            v.Child.Kill();
            var after = host.UntilClosed(ep);
            Check("hmswd.exe ended by someone else: ReleasesOnConsumerExit turns false, and the kill ends the connection with nothing sent (the control)",
                  with == "WATCHED True" && without == "WATCHED False" && after.Closed && after.Reports.Count == 0, $"{with}, {without}, {Show(after.Reports)}");
        }

        using (var v = new Victim("alone", 1))
        {
            var (host, ep, on) = v.Devices[0];
            Check("HMContext.AllowReleaseHelper false: the keyboard starts no hmswd.exe and reads ReleasesOnConsumerExit false", !on && v.Helper == null, $"{(on ? "true" : "false")}, {v.Helper?.ProcessName ?? "no helper"}");
            host.Read(ep);
            host.Read(ep);
            v.Tell("press");
            var down = host.NextReport();
            host.Read(ep);
            v.Tell("let go");
            var up = host.NextReport();
            Check("what the exit handler sends first in a program that ends on its own still lets every key up",
                  down.Length == 8 && down[0] == 0x02 && down[2] == 0x04 && up.Length == 8 && up.All(x => x == 0), Show(new[] { down, up }));
        }

        using (var v = new Victim("alone", 1))
        {
            var (host, ep, _) = v.Devices[0];
            host.Read(ep);
            host.Read(ep);
            v.Tell("press");
            var down = host.NextReport();
            v.Child.Kill();
            var after = host.UntilClosed(ep);
            Check("killed, that program's connection ends with nothing sent", down[2] == 0x04 && after.Closed && after.Reports.Count == 0, Show(after.Reports));
        }

        var pad = new UsbipEmulatedDevice(ctx.GetProfile("dualsense-composite")!.Inner, ReleaseIndex);
        try
        {
            Check("a gamepad, which goes with its program and leaves nothing held, has no slot and starts no hmswd.exe",
                  pad.Release == null && UsbipReleaseHelper.HelperPid == 0);
        }
        finally
        {
            pad.Dispose();
            SharedMemoryIO.DestroyController(ReleaseIndex);
        }
    }

    sealed partial class Client
    {
        /// <summary>The host's end another process handed over
        /// (<see cref="HandOver"/>).</summary>
        public Client(string handed)
        {
            string[] p = handed.Split('|');
            _tcp = new TcpClient
            {
                Client = new Socket(new SocketInformation { Options = (SocketInformationOptions)int.Parse(p[0]), ProtocolInformation = Convert.FromBase64String(p[1]) }),
            };
            _s = _tcp.GetStream();
            _s.ReadTimeout = Hang;
            _seq = 1000;
        }

        /// <summary>Give this end to the process <paramref name="pid"/>, which
        /// opens it with the text returned. Nothing may be waiting on
        /// it.</summary>
        public string HandOver(int pid)
        {
            var info = _tcp.Client.DuplicateAndClose(pid);
            return $"{(int)info.Options}|{Convert.ToBase64String(info.ProtocolInformation)}";
        }

        /// <summary>One interrupt read, as HID class keeps them out.</summary>
        public uint Read(uint endpoint)
        {
            uint seq = NextSeq();
            SendSubmitInterruptIn(seq, endpoint, 64);
            return seq;
        }

        /// <summary>The next answer to any read.</summary>
        public byte[] NextReport()
        {
            while (true)
            {
                lock (_stash)
                    if (_stash.Count > 0)
                    {
                        uint seq = _stash.Keys.Min();
                        _stash.Remove(seq, out var r);
                        _seen.Add(seq);
                        return r.Data;
                    }
                PumpOne();
            }
        }

        public uint SendControl(byte bmRequestType, byte bRequest, ushort wValue, ushort wIndex, byte[]? data, ushort length)
        {
            uint seq = NextSeq();
            if (data == null) _pendingIn.Add(seq);
            SendHeader(seq, data == null ? 1u : 0u, 0, 0, data?.Length ?? length, -1, 0,
                Setup(bmRequestType, bRequest, wValue, wIndex, (ushort)(data?.Length ?? length)));
            if (data != null) _s.Write(data);
            return seq;
        }

        public void SendPartOfCommand() => _s.Write(new byte[] { 0, 0, 0, 1, 0, 0, 0xFF, 1, 0, 1, 0, 1, 0, 0, 0, 1, 0, 0, 0, 1 });

        /// <summary>Play HID class until the connection ends, a new read
        /// after each report. The reports, and whether the connection ended
        /// rather than this wait.</summary>
        public (List<byte[]> Reports, bool Closed) UntilClosed(uint endpoint)
        {
            var reports = new List<byte[]>();
            try
            {
                while (true)
                {
                    reports.Add(NextReport());
                    Read(endpoint);
                }
            }
            catch (IOException e) { return (reports, e.InnerException is not SocketException { SocketErrorCode: SocketError.TimedOut }); }
        }
    }
}
