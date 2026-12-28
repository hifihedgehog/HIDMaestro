// The end of an import: the quiet before a plug-out of HIDMaestro's, the
// plug-in after an end nobody here asked for, and the waits around the host
// controller's requests. "plugout" runs these alone.

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading;

using HIDMaestro;
using HIDMaestro.Internal;
using HIDMaestro.Internal.Usbip;

internal static partial class Program
{
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool ReadFile(IntPtr file, byte[] buffer, int length, out int read, IntPtr overlapped);

    static byte[] SubmitHeader(uint seq, uint ep, bool isIn, int length, ulong setup = 0)
    {
        var h = new byte[UsbipProtocol.HeaderSize];
        BinaryPrimitives.WriteUInt32BigEndian(h, UsbipProtocol.CmdSubmit);
        BinaryPrimitives.WriteUInt32BigEndian(h.AsSpan(4), seq);
        BinaryPrimitives.WriteUInt32BigEndian(h.AsSpan(12), isIn ? 1u : 0u);
        BinaryPrimitives.WriteUInt32BigEndian(h.AsSpan(16), ep);
        BinaryPrimitives.WriteInt32BigEndian(h.AsSpan(24), length);
        BinaryPrimitives.WriteInt32BigEndian(h.AsSpan(32), UsbipProtocol.NumberOfPacketsNonIsoch);
        BinaryPrimitives.WriteUInt64LittleEndian(h.AsSpan(40), setup);
        return h;
    }

    // GET_DESCRIPTOR(device), 18 bytes.
    const ulong GetDeviceDescriptor = 0x0012_0000_0100_0680;

    static Socket Imported(UsbipServer server, UsbipEmulatedDevice device)
    {
        var s = Connect(server.Port);
        SendImport(s, device.BusId);
        var reply = ReadOrNull(s, 8 + UsbipProtocol.UsbipUsbDeviceSize, Hang);
        if (reply == null || BinaryPrimitives.ReadUInt32BigEndian(reply.AsSpan(4)) != 0) throw new InvalidOperationException("the import was refused");
        return s;
    }

    static void Plugout(HMContext ctx, UsbipServer server)
    {
        Console.WriteLine("\n-- The end of an import --");
        var device = new UsbipEmulatedDevice(ctx.GetProfile("dualsense-composite")!.Inner, Index + 20);
        server.Register(device);
        var again = new System.Collections.Concurrent.ConcurrentQueue<UsbipEmulatedDevice>();
        UsbipServer.PlugInAgainForProbe = again.Enqueue;
        try
        {
            var sw = Stopwatch.StartNew();
            for (int i = 0; i < 100; i++) server.QuietForPlugout(device);
            Check("a device with no import is quiet at once", sw.ElapsedMilliseconds < 100 * UsbipServer.QuietBudgetMs,
                  $"100 times in {sw.ElapsedMilliseconds} ms, {100 * UsbipServer.QuietBudgetMs} ms with the wait");

            // A program that writes an output report as soon as the one
            // before it is answered.
            using (var s = Imported(server, device))
            {
                s.Send(SubmitHeader(1, 0, true, 18, GetDeviceDescriptor));
                var got = ReadOrNull(s, UsbipProtocol.HeaderSize + 18, Hang);
                Check("a control request is answered", got != null && got[UsbipProtocol.HeaderSize] == 18);
                s.Send(SubmitHeader(2, 4, true, 64));
                uint seq = 100;
                bool controlAnswered = false;
                using var stop = new CancellationTokenSource();
                var report = new byte[48];
                report[0] = 2;
                void Write()
                {
                    var frame = new byte[UsbipProtocol.HeaderSize + report.Length];
                    SubmitHeader(++seq, 3, false, report.Length).CopyTo(frame, 0);
                    report.CopyTo(frame, UsbipProtocol.HeaderSize);
                    s.Send(frame);
                }
                Write();
                int answered = 0;
                var host = new Thread(() =>
                {
                    try
                    {
                        while (!stop.IsCancellationRequested)
                        {
                            var h = ReadOrNull(s, UsbipProtocol.HeaderSize, Hang);
                            if (h == null) return;
                            uint of = BinaryPrimitives.ReadUInt32BigEndian(h.AsSpan(4));
                            int length = BinaryPrimitives.ReadInt32BigEndian(h.AsSpan(24));
                            if (of == 3) { ReadOrNull(s, length, Hang); controlAnswered = true; continue; }
                            Interlocked.Increment(ref answered);
                            if (of == 2) { ReadOrNull(s, length, Hang); continue; }
                            Write();
                        }
                    }
                    catch (SocketException) { }
                    catch (ObjectDisposedException) { }
                }) { IsBackground = true };
                host.Start();
                bool writes = WaitUntil(() => Volatile.Read(ref answered) >= 100, Hang);
                sw.Restart();
                server.QuietForPlugout(device);
                long took = sw.ElapsedMilliseconds;
                int before = Volatile.Read(ref answered);
                Check("a program writing in a loop falls silent before the plug-out", writes && took < Hang, $"{before} answers before, quiet after {took} ms");
                Thread.Sleep(60);
                // The last answer can still be on its way to the host above.
                int late = Volatile.Read(ref answered) - before;
                Check("nothing but control requests is answered from then on", late <= 1, $"{late} on its way");
                s.Send(SubmitHeader(3, 0, true, 18, GetDeviceDescriptor));
                Check("a control request still is", WaitUntil(() => controlAnswered, Hang));
                stop.Cancel();
            }
            Check("the device is free after the plug-out", WaitFree(device, Hang));
            Thread.Sleep(50);
            Check("a plug-out of HIDMaestro's is not followed by a plug-in", again.IsEmpty);

            using (var s = Imported(server, device))
            {
                sw.Restart();
                server.QuietForPlugout(device);
                long bounded = sw.ElapsedMilliseconds;
                Check("with no control request yet the wait ends at its bound", bounded >= UsbipServer.QuietBudgetMs - 5 && bounded < Hang, $"{bounded} ms");
                server.PlugoutFailed(device);
                Check("a plug-out that failed ends the quiet connection", WaitClosed(s, Hang) >= 0);
            }
            Check("and the device is plugged in again", WaitUntil(() => again.Count == 1, Hang), $"{again.Count}");
            Check("the device is free after it", WaitFree(device, Hang));

            for (int i = 0; i < UsbipServer.PlugInsAMinute + 2; i++)
            {
                using (Imported(server, device)) { }
                WaitFree(device, Hang);
            }
            Thread.Sleep(50);
            Check($"an import that keeps ending is plugged in {UsbipServer.PlugInsAMinute} times a minute", again.Count == UsbipServer.PlugInsAMinute, $"{again.Count}");

            using (Imported(server, device)) device.Retire();
            WaitFree(device, Hang);
            Thread.Sleep(50);
            Check("a device being taken off is not plugged in again", again.Count == UsbipServer.PlugInsAMinute, $"{again.Count}");
        }
        finally
        {
            UsbipServer.PlugInAgainForProbe = null;
            server.Unregister(device);
            device.Dispose();
            SharedMemoryIO.DestroyController(Index + 20);
        }
    }

    static void HostControllerWaits()
    {
        Console.WriteLine("\n-- The waits around the host controller's requests --");
        int dead = UsbipServer.BasePort + 3, own = UsbipServer.BasePort + 4;
        var none = new List<VhciClient.TcpRow>();
        // A wait looks more than once, so one look says there was none.
        int looks = 0;
        var clock = Stopwatch.StartNew();
        List<(int, string, string, string)> Rows(params int[] ports)
        {
            var rows = new List<(int, string, string, string)>();
            foreach (int p in ports) rows.Add((1, "1-1", p.ToString(), "127.0.0.1"));
            return rows;
        }
        VhciClient.TcpRow Row(int state, int port) => new(state, 50000, IPAddress.Loopback, port, TcpConnectionOwner.SystemProcessId);
        try
        {
            VhciClient.TcpTableForProbe = () => none;
            VhciClient.ImportsForProbe = () => { looks++; return Rows(own); };
            Check("an attach does not wait for its own server's imports", VhciClient.WaitForDeadImports(own) && looks == 1, $"{looks} look(s), {clock.ElapsedMilliseconds} ms");

            clock.Restart();
            VhciClient.ImportsForProbe = () => clock.ElapsedMilliseconds < 200 ? Rows(own, dead) : Rows(own);
            Check("an attach waits until a gone server's import has left the list", VhciClient.WaitForDeadImports(own) && clock.ElapsedMilliseconds >= 200, $"{clock.ElapsedMilliseconds} ms");

            clock.Restart();
            VhciClient.ImportsForProbe = () => Rows(dead);
            Check("and no longer than its bound", !VhciClient.WaitForDeadImports(own) && clock.ElapsedMilliseconds >= VhciClient.DeadImportWaitMs, $"{clock.ElapsedMilliseconds} ms");

            clock.Restart();
            looks = 0;
            VhciClient.ImportsForProbe = () => { looks++; return Rows(dead); };
            VhciClient.TcpTableForProbe = () => new() { new(VhciClient.TcpListen, dead, IPAddress.Any, 0, 1234) };
            Check("an import whose server listens is no reason to wait", VhciClient.WaitForDeadImports(own) && looks == 1, $"{looks} look(s), {clock.ElapsedMilliseconds} ms");

            var at = new[] { (own, "1-1") };
            clock.Restart();
            VhciClient.ImportsForProbe = () => Rows(own);
            looks = 0;
            VhciClient.TcpTableForProbe = () => { looks++; return new() { Row(VhciClient.TcpEstablished, own) }; };
            Check("a cancel beside a listed import goes out at once", VhciClient.WaitForAttemptsToRest(at) && looks == 1, $"{looks} look(s), {clock.ElapsedMilliseconds} ms");

            clock.Restart();
            VhciClient.TcpTableForProbe = () => clock.ElapsedMilliseconds < 200 ? new() { Row(VhciClient.TcpSynSent, own) } : new();
            Check("a cancel waits for an attempt that is connecting", VhciClient.WaitForAttemptsToRest(at) && clock.ElapsedMilliseconds >= 200, $"{clock.ElapsedMilliseconds} ms");

            clock.Restart();
            VhciClient.ImportsForProbe = () => Rows();
            VhciClient.TcpTableForProbe = () => clock.ElapsedMilliseconds < 200 ? new() { Row(VhciClient.TcpEstablished, own) } : new();
            Check("and for one in its handshake", VhciClient.WaitForAttemptsToRest(at) && clock.ElapsedMilliseconds >= 200, $"{clock.ElapsedMilliseconds} ms");

            // A read of an empty pipe stands for a request behind another.
            int me = Environment.ProcessId;
            VhciClient.TcpTableForProbe = () => new() { Row(VhciClient.TcpSynSent, own), new(VhciClient.TcpListen, own, IPAddress.Any, 0, me) };
            using var pipe = new AnonymousPipeServerStream(PipeDirection.In);
            using var writer = new AnonymousPipeClientStream(PipeDirection.Out, pipe.ClientSafePipeHandle);
            int ended = 0;
            HMResourceInUseException? held = null;
            clock.Restart();
            try
            {
                VhciClient.BoundedPlugout("plug-out of port 1", 2000,
                    () => ReadFile(pipe.SafePipeHandle.DangerousGetHandle(), new byte[1], 1, out _, IntPtr.Zero), () => Interlocked.Increment(ref ended));
            }
            catch (HMResourceInUseException e) { held = e; }
            long gaveUp = clock.ElapsedMilliseconds;
            Check("a plug-out that waits too long is given up", held != null && gaveUp >= 2000 && gaveUp < Hang, $"{gaveUp} ms");
            Check("its exception names the program ahead of it", held != null && held.Message.Contains($"process {me}"), held?.Message ?? "");
            Check("attaches of programs that exited are ended while it waits", ended >= 2, $"{ended} times");
        }
        finally { VhciClient.TcpTableForProbe = null; VhciClient.ImportsForProbe = null; }

        var named = VhciClient.AttachFailed(632, "0.9.8.1", "1-1", "127.0.0.1", own);
        Check("error 632 from an attach is named", named is Win32Exception { NativeErrorCode: 632 } && named.Message.Contains("ERROR_NOINTERFACE"), named.Message);
        var table = VhciClient.TcpTable();
        Check("the machine's TCP table lists this server's listener", table != null && table.Exists(t => t.State == VhciClient.TcpListen && t.LocalPort == UsbipServer.GetOrStart().Port && t.Pid == Environment.ProcessId));
    }
}
