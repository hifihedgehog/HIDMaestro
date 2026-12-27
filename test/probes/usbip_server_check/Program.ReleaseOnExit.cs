// What a USB/IP keyboard or mouse leaves held when its program ends, on the
// wire. A child of this probe holds a key or buttons and ends. Its host is
// this process: the child imports its own device, as the server admits, and
// hands the host's end of the connection over (Socket.DuplicateAndClose), so
// the connection outlives the child as usbip-win2's does. No device reaches
// Windows.
//
//   1. Three keyboards of one program: ReleasesOnConsumerExit is false and
//      the program has started no process. HIDMaestro keeps none beside a
//      program.
//   2. The program is killed: nothing is sent and the connections end, as a
//      real keyboard goes whose cable is pulled. This is the control for
//      every release below.
//   3. A program that returns from Main or calls Environment.Exit without
//      disposing: each keyboard's host gets one report with every key up,
//      and then the connection ends.
//   4. A program that ends on an unhandled exception, thrown on the thread
//      that submits and on another one, and once inside a submit's lock: the
//      same, and the process ends with the exception's code. A controller
//      another thread is stuck submitting to is left out, and the others
//      still let go.
//   5. A mouse with a second report for its extra buttons: both reports let
//      go, in order.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;

using HIDMaestro;
using HIDMaestro.Internal;
using HIDMaestro.Internal.Usbip;

internal static partial class Program
{
    const int ReleaseIndex = Index + 20;

    // How .NET ends a process on an unhandled exception (the SEH code of a
    // CLR exception).
    const int UnhandledExit = unchecked((int)0xE0434352);

    /// <summary>The child: <paramref name="args"/> name the parent's
    /// process ID, the kind of device (keyboard or mouse) and how many. It
    /// prints each device, then takes orders on its input until that closes,
    /// and returns from Main.</summary>
    static int ReleaseChild(string[] args)
    {
        SetErrorMode(QuietErrorMode);
        int parent = int.Parse(args[1]), count = int.Parse(args[3]);
        string kind = args[2];
        // As the owner claim of a create registers them.
        OwnerSweep.RegisterExitCleanup();
        var ctx = new HMContext();
        var server = UsbipServer.GetOrStart();
        var ctor = typeof(HMController).GetConstructor(Private, new[]
        {
            typeof(HMContext), typeof(int), typeof(HMProfile), typeof(string), typeof(UsbipBackendHandle), typeof(string),
        }) ?? throw new MissingMethodException("HMController's private constructor changed.");
        var controllers = new List<HMController>();
        for (int i = 0; i < count; i++)
        {
            var d = kind == "mouse" ? new HidDescriptorBuilder().Mouse(reportId: 1).VendorButtons(3, 2) : new HidDescriptorBuilder().Keyboard();
            var p = new HMProfileBuilder().Id($"s43-release-{i}").Name("HIDMaestro Release Check").Vendor("HIDMaestro")
                .Vid(0xBEEF).Pid((ushort)(0xF0E0 + i)).ProductString("HIDMaestro Release Check").ManufacturerString("HIDMaestro")
                .Type(kind == "mouse" ? "mouse" : "keyboard").Connection("usb").FromDescriptorBuilder(d).Build();
            var device = new UsbipEmulatedDevice(p.Inner, ReleaseIndex + i);
            server.Register(device);
            var host = new Client(server.Port);
            host.SendImport(device.BusId);
            host.ReadExactly(8);
            host.ReadExactly(312);
            host.ControlOut(0x00, 0x09, 1, 0, Array.Empty<byte>());
            controllers.Add((HMController)ctor.Invoke(new object?[] { ctx, ReleaseIndex + i, p, null, new UsbipBackendHandle(server, device), null }));
            Console.WriteLine($"DEVICE {(byte)typeof(UsbipEmulatedDevice).GetField("_primaryInEndpoint", Private)!.GetValue(device)! & 0x0F} {(controllers[^1].ReleasesOnConsumerExit ? "on" : "off")} {host.HandOver(parent)}");
        }
        Console.WriteLine("READY");
        for (string? order; (order = Console.ReadLine()) != null; )
        {
            if (order == "press")
                foreach (var c in controllers)
                    if (kind == "mouse") c.SubmitMouse(new HMMouseState { Buttons = HMMouseButtons.Left | HMMouseButtons.Button6 });
                    else c.SubmitKeyboard(HMKeyModifiers.LeftShift, new[] { HMKey.A });
            Console.WriteLine($"DONE {order}");
            Console.Out.Flush();
            if (order == "exit") Environment.Exit(0);
            if (order == "throw") throw new InvalidOperationException("S43 ends this child on an unhandled exception");
            if (order == "throw elsewhere")
            {
                new Thread(() => throw new InvalidOperationException("S43 ends this child on an unhandled exception of another thread")).Start();
                Thread.Sleep(Timeout.Infinite);
            }
            object SubmitLock() => typeof(HMController).GetField("_submitLock", Private)!.GetValue(controllers[0])!;
            if (order == "throw in a submit")
                lock (SubmitLock())
                    throw new InvalidOperationException("S43 ends this child on an unhandled exception inside a submit");
            if (order == "throw beside a stuck submit")
            {
                using var stuck = new ManualResetEventSlim();
                new Thread(() => { lock (SubmitLock()) { stuck.Set(); Thread.Sleep(Timeout.Infinite); } }) { IsBackground = true }.Start();
                stuck.Wait();
                throw new InvalidOperationException("S43 ends this child on an unhandled exception beside a stuck submit");
            }
        }
        return 0;
    }

    /// <summary>A child and the host's end of each of its devices'
    /// connections.</summary>
    sealed class Victim : IDisposable
    {
        public readonly Process Child;
        public readonly List<(Client Host, uint Endpoint, bool On)> Devices = new();

        public Victim(string kind, int count)
        {
            Child = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, $"--release-child {Environment.ProcessId} {kind} {count}")
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardInput = true, RedirectStandardError = true,
            })!;
            // The runtime writes the unhandled exception there.
            Child.ErrorDataReceived += (_, _) => { };
            Child.BeginErrorReadLine();
            for (string line; (line = Line()) != "READY"; )
            {
                string[] p = line.Split(' ');
                if (p[0] == "DEVICE") Devices.Add((new Client(p[3]), uint.Parse(p[1]), p[2] == "on"));
            }
        }

        string Line() => Child.StandardOutput.ReadLine() ?? throw new InvalidOperationException("the child ended early");

        /// <summary>Give an order and wait until the child has read
        /// it.</summary>
        public void Tell(string order)
        {
            Child.StandardInput.WriteLine(order);
            while (Line() != $"DONE {order}") { }
        }

        /// <summary>Two reads out on every device, as HID class keeps them,
        /// then the keys or buttons go down. What each host got.</summary>
        public List<byte[]> Press()
        {
            foreach (var d in Devices) { d.Host.Read(d.Endpoint); d.Host.Read(d.Endpoint); }
            Tell("press");
            var down = Devices.Select(d => d.Host.NextReport()).ToList();
            foreach (var d in Devices) d.Host.Read(d.Endpoint);
            return down;
        }

        /// <summary>The reports each host still gets, and whether its
        /// connection ended. All hosts read at once, as usbip-win2 does: a
        /// report left unread is lost when Windows resets the
        /// connection.</summary>
        public List<(List<byte[]> Reports, bool Closed)> Rest() =>
            Devices.Select(d => Task.Factory.StartNew(() => d.Host.UntilClosed(d.Endpoint), TaskCreationOptions.LongRunning))
                   .ToList().Select(t => t.Result).ToList();

        public int ExitCode() => Child.WaitForExit(Hang) ? Child.ExitCode : -1;

        public void Dispose()
        {
            if (!Child.HasExited) { Child.Kill(); Child.WaitForExit(); }
            foreach (var d in Devices) d.Host.Dispose();
        }
    }

    static void ReleaseOnExit()
    {
        Console.WriteLine("\n-- a USB/IP keyboard or mouse whose program ends with keys or buttons down --");
        static string Show(IEnumerable<byte[]> reports) => string.Join(" ", reports.Select(Convert.ToHexString)) is { Length: > 0 } s ? s : "nothing";
        static string Shown(IEnumerable<(List<byte[]> Reports, bool Closed)> rest) =>
            string.Join(", ", rest.Select(a => $"{Show(a.Reports)}{(a.Closed ? "" : " (still open)")}"));
        static bool Down(List<byte[]> down) => down.All(r => r.Length == 8 && r[0] == 0x02 && r[2] == 0x04);
        static bool OneUp((List<byte[]> Reports, bool Closed) a) =>
            a.Closed && a.Reports.Count == 1 && a.Reports[0].Length == 8 && a.Reports[0].All(b => b == 0);

        using (var v = new Victim("keyboard", 3))
        {
            var started = ChildProcesses.Of(v.Child);
            // The control: this process has started that one.
            using var self = Process.GetCurrentProcess();
            bool control = ChildProcesses.Of(self).Contains(Path.GetFileName(Environment.ProcessPath!), StringComparer.OrdinalIgnoreCase);
            Check("a program with three USB/IP keyboards has no second process, and each reads ReleasesOnConsumerExit false",
                  control && v.Devices.Count == 3 && v.Devices.All(d => !d.On) && started.Count == 0,
                  $"{v.Devices.Count(d => !d.On)} read false, started: {(started.Count == 0 ? "none" : string.Join(", ", started))}, control {(control ? "seen" : "NOT seen")}");
            Check("each keyboard's host has Left Shift and A down", Down(v.Press()));
            v.Child.Kill();
            var rest = v.Rest();
            Check("killed: every connection ends with nothing sent (the control)", rest.All(a => a.Closed && a.Reports.Count == 0), Shown(rest));
        }

        foreach (var (what, order, code) in new[]
        {
            ("returns from Main", "", 0),
            ("calls Environment.Exit", "exit", 0),
            ("ends on an unhandled exception", "throw", UnhandledExit),
            ("ends on an unhandled exception of another thread", "throw elsewhere", UnhandledExit),
            ("ends on an unhandled exception thrown inside a submit", "throw in a submit", UnhandledExit),
        })
        {
            using var v = new Victim("keyboard", 2);
            var down = v.Press();
            if (order == "") v.Child.StandardInput.Close();
            else v.Tell(order);
            var rest = v.Rest();
            int exit = v.ExitCode();
            Check($"a program that {what} with keys down: each host gets one report with every key up, and then the connection ends",
                  Down(down) && rest.All(OneUp) && exit == code, $"{Shown(rest)}, exit code 0x{exit:X8}");
        }

        using (var v = new Victim("keyboard", 2))
        {
            var down = v.Press();
            v.Tell("throw beside a stuck submit");
            var rest = v.Rest();
            int exit = v.ExitCode();
            Check("an unhandled exception while another thread is stuck in a submit to the first keyboard: the second lets go, and the program still ends",
                  Down(down) && rest[0].Closed && rest[0].Reports.Count == 0 && OneUp(rest[1]) && exit == UnhandledExit, $"{Shown(rest)}, exit code 0x{exit:X8}");
        }

        using (var v = new Victim("mouse", 1))
        {
            var (host, ep, _) = v.Devices[0];
            host.Read(ep);
            host.Read(ep);
            v.Tell("press");
            var down = new List<byte[]> { host.NextReport(), host.NextReport() };
            Check("a mouse with a report for its extra buttons: the left button and button 6 are down, one in each report",
                  down[0][0] == 1 && down[0][1] == 1 && down[1].AsSpan().SequenceEqual(new byte[] { 2, 1 }), Show(down));
            host.Read(ep);
            host.Read(ep);
            v.Tell("throw");
            var after = host.UntilClosed(ep);
            Check("ended on an unhandled exception: both reports let go in order, and then the connection ends",
                  after.Closed && after.Reports.Count == 2 && after.Reports[0].Length == down[0].Length && after.Reports[0][0] == 1
                  && after.Reports[0].Skip(1).All(b => b == 0) && after.Reports[1].AsSpan().SequenceEqual(new byte[] { 2, 0 }),
                  $"{Show(after.Reports)}{(after.Closed ? "" : " (still open)")}");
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
