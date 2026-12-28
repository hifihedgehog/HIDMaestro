using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using System.Threading;

namespace HIDMaestro.Internal.Usbip;

// The waits around the host controller's requests. It takes plug-ins and
// plug-outs one after another, so a request of HIDMaestro's waits behind
// whatever request is ahead of it.
internal static partial class VhciClient
{
    /// <summary>One row of the machine's IPv4 TCP table.</summary>
    internal readonly record struct TcpRow(int State, int LocalPort, IPAddress Remote, int RemotePort, int Pid);

    internal const int TcpListen = 2, TcpSynSent = 3, TcpEstablished = 5;

    /// <summary>Set by usbip_server_check to give the waits a table of its
    /// own. Null outside the probe.</summary>
    internal static Func<List<TcpRow>>? TcpTableForProbe;

    /// <summary>The host controller's answers to an attach, a detach and a
    /// lookup of one location of a loopback port: a vhci port, how many
    /// imports it detached, and a vhci port or 0.</summary>
    internal sealed record StandIn(Func<int, string, int> Attach, Func<int, string, int> Detach, Func<int, string, int> Find);

    /// <summary>Set by usbip_server_check, which plays the host controller
    /// over loopback, so a re-plug runs with no driver. Null outside the
    /// probe.</summary>
    internal static StandIn? HostControllerForProbe;

    /// <summary>The same for the listing of imports.</summary>
    internal static Func<List<(int Port, string BusId, string Service, string Host)>>? ImportsForProbe;

    private static List<(int Port, string BusId, string Service, string Host)> ListedImports() =>
        ImportsForProbe?.Invoke() ?? GetImportedDevices();

    /// <summary>The IPv4 TCP table with each row's process, the listeners
    /// included. Null when Windows does not give it.</summary>
    internal static List<TcpRow>? TcpTable()
    {
        if (TcpTableForProbe is { } probe) return probe();
        int size = 0;
        const int af = 2 /* AF_INET */, all = 5 /* TCP_TABLE_OWNER_PID_ALL */;
        _ = GetExtendedTcpTable(null, ref size, false, af, all, 0);
        for (int i = 0; i < 4; i++)
        {
            var buf = new byte[size + 24 * 32];
            size = buf.Length;
            uint rc = GetExtendedTcpTable(buf, ref size, false, af, all, 0);
            if (rc == 122 /* ERROR_INSUFFICIENT_BUFFER */) continue;
            if (rc != 0) return null;
            int n = BitConverter.ToInt32(buf, 0);
            var rows = new List<TcpRow>(n);
            for (int r = 0; r < n; r++)
            {
                // MIB_TCPROW_OWNER_PID: state, local address, local port,
                // remote address, remote port, process. Ports are in network
                // order in the low 16 bits.
                int at = 4 + r * 24;
                int Port(int off) => (buf[at + off] << 8) | buf[at + off + 1];
                rows.Add(new TcpRow(BitConverter.ToInt32(buf, at), Port(8),
                    new IPAddress(new ReadOnlySpan<byte>(buf, at + 12, 4)), Port(16), BitConverter.ToInt32(buf, at + 20)));
            }
            return rows;
        }
        return null;
    }

    /// <summary>How long an attach waits for the imports of servers that are
    /// gone to leave the host controller's list.</summary>
    internal const int DeadImportWaitMs = 2000;

    /// <summary>Wait while an import of a HIDMaestro server that no longer
    /// listens is in the host controller's list, up to
    /// <see cref="DeadImportWaitMs"/>. The controller takes such an import
    /// off by itself once its connection has ended, and the attach comes
    /// after that. <paramref name="own"/> is the port of the attach, and
    /// <paramref name="giveUp"/> ends the wait early. Returns whether the
    /// list was clear. The attach asks <paramref name="giveUp"/> again before
    /// its request (<see cref="AttachRequest"/>).
    ///
    /// <para>The TCP table can leave out a live listener, as it does on the
    /// ARM64 test PC, so a server it does not list is asked by a connect
    /// (<see cref="UsbipBackend.SweepView.IsListening"/>) before its import
    /// counts as dead.</para></summary>
    internal static bool WaitForDeadImports(int own, Func<bool>? giveUp = null)
    {
        var sw = Stopwatch.StartNew();
        UsbipBackend.SweepView? asked = null;
        while (true)
        {
            bool dead = false;
            List<TcpRow>? table = null;
            foreach (var row in ListedImports())
            {
                if (row.Host != "127.0.0.1" || !int.TryParse(row.Service, out int port)) continue;
                if (port == own || !UsbipBackend.IsOurPort(port)) continue;
                table ??= TcpTable();
                if (table == null) return true;
                if (table.Exists(t => t.State == TcpListen && t.LocalPort == port)) continue;
                if (!(asked ??= new()).IsListening(port)) { dead = true; break; }
            }
            if (!dead) return true;
            if (sw.ElapsedMilliseconds >= TimeoutScale.Apply(DeadImportWaitMs) || giveUp?.Invoke() == true) return false;
            Thread.Sleep(5);
        }
    }

    /// <summary>How long a cancel waits for a running attempt to end.</summary>
    internal const int AttemptWaitMs = 3000;

    /// <summary>Wait until the host controller runs no attach attempt
    /// against the loopback ports of <paramref name="locations"/>, up to
    /// <see cref="AttemptWaitMs"/>. A connection of the System process to
    /// such a port that is still connecting, or one more than the ports'
    /// listed imports, is an attempt under way. Its end is waited for, and a
    /// moment more, so the cancel that follows comes in the pause before the
    /// next attempt. Returns whether none was running at the end.</summary>
    internal static bool WaitForAttemptsToRest(IReadOnlyCollection<(int Port, string BusId)> locations)
    {
        var ports = new HashSet<int>();
        foreach (var (port, _) in locations) ports.Add(port);
        var sw = Stopwatch.StartNew();
        bool waited = false;
        while (true)
        {
            var table = TcpTable();
            if (table == null) return true;
            bool running = false;
            int open = 0;
            foreach (var t in table)
            {
                if (t.Pid != TcpConnectionOwner.SystemProcessId || !IPAddress.IsLoopback(t.Remote) || !ports.Contains(t.RemotePort)) continue;
                if (t.State == TcpSynSent) running = true;
                else if (t.State == TcpEstablished) open++;
            }
            if (!running && open > 0)
            {
                int listed = 0;
                foreach (var row in ListedImports())
                    if (row.Host == "127.0.0.1" && int.TryParse(row.Service, out int port) && ports.Contains(port)) listed++;
                running = open > listed;
            }
            if (!running)
            {
                if (waited) Thread.Sleep(20);
                return true;
            }
            if (sw.ElapsedMilliseconds >= TimeoutScale.Apply(AttemptWaitMs)) return false;
            waited = true;
            Thread.Sleep(5);
        }
    }

    /// <summary>Run one request that waits behind the ones ahead of it, and
    /// ask <paramref name="cancels"/> every 250 ms, on a timer's thread. Once
    /// it says so the request is canceled. One that still waits, or connects
    /// to its server, then fails with ERROR_OPERATION_ABORTED. One that is
    /// further along ends as it would have (vhci_ioctl.cpp
    /// <c>plugin_hardware</c>).</summary>
    private static bool Watched(Func<bool> request, Func<bool> cancels, out int error)
    {
        IntPtr thread = OpenThread(1 /* THREAD_TERMINATE, which CancelSynchronousIo asks for */, false, GetCurrentThreadId());
        var gate = new object();
        bool done = false;
        using var watch = new Timer(_ =>
        {
            if (!Monitor.TryEnter(gate)) return;
            try { if (!done && cancels() && thread != IntPtr.Zero) CancelSynchronousIo(thread); }
            catch { /* the request goes on */ }
            finally { Monitor.Exit(gate); }
        }, null, 250, 250);
        try
        {
            bool ok = request();
            error = ok ? 0 : Marshal.GetLastWin32Error();
            return ok;
        }
        finally
        {
            lock (gate) done = true;
            if (thread != IntPtr.Zero) CloseHandle(thread);
        }
    }

    /// <summary>Run one attach request. <paramref name="giveUp"/> is asked
    /// before it and while it waits, and ends it with an
    /// <see cref="OperationCanceledException"/>. The connections of programs
    /// that have exited are ended meanwhile, as for a plug-out. Without
    /// <paramref name="giveUp"/>, as in a create, the request runs
    /// unwatched.</summary>
    private static bool AttachRequest(string busid, Func<bool>? giveUp, Func<bool> request, out int error)
    {
        if (giveUp == null)
        {
            bool plugged = request();
            error = plugged ? 0 : Marshal.GetLastWin32Error();
            return plugged;
        }
        error = 0;
        bool gaveUp = giveUp();
        bool ok = !gaveUp && Watched(request, () =>
        {
            if (gaveUp |= giveUp()) return true;
            EndAttachesOfExitedPrograms();
            return false;
        }, out error);
        if (!ok && (gaveUp || giveUp())) throw new OperationCanceledException($"The attach of {busid} was given up before the host controller plugged it in.");
        return ok;
    }

    /// <summary>How long a plug-out waits for the requests ahead of
    /// it.</summary>
    internal const int PlugoutWaitMs = 30_000;

    /// <summary>Run one plug-out request with a bound. While it waits, the
    /// connections of programs that have exited are ended every 250 ms, as
    /// an attach does for the gate, so a request held by one returns. A
    /// request still waiting after <paramref name="budgetMs"/> is canceled,
    /// and the exception names what is ahead of it.</summary>
    internal static void BoundedPlugout(string what, int budgetMs, Func<bool> request, Action endExited)
    {
        var sw = Stopwatch.StartNew();
        string? holder = null;
        bool ok = Watched(request, () =>
        {
            if (sw.ElapsedMilliseconds < budgetMs) { endExited(); return false; }
            holder ??= QueueHolder();
            return true;
        }, out int error);
        if (!ok && holder != null && error == 995 /* ERROR_OPERATION_ABORTED */)
            throw new HMResourceInUseException(
                $"The USB/IP host controller did not take the {what} within {budgetMs / 1000} s: {holder}.", "USB/IP host controller", null);
    }

    /// <summary>What the host controller is working on, from its
    /// connections: the ones still connecting, and the ones past the listed
    /// imports of their port, each with the program that serves it.</summary>
    internal static string QueueHolder()
    {
        var table = TcpTable();
        var parts = new List<string>();
        if (table != null)
        {
            var listed = ListedImports();
            var seen = new HashSet<(IPAddress, int)>();
            foreach (var t in table)
            {
                if (t.Pid != TcpConnectionOwner.SystemProcessId || (t.State != TcpSynSent && t.State != TcpEstablished)) continue;
                bool loopback = IPAddress.IsLoopback(t.Remote);
                if (t.State == TcpEstablished)
                {
                    if (!loopback || !UsbipBackend.IsOurPort(t.RemotePort)) continue;
                    int open = table.FindAll(o => o.Pid == t.Pid && o.State == TcpEstablished && o.RemotePort == t.RemotePort && IPAddress.IsLoopback(o.Remote)).Count;
                    int imports = listed.FindAll(r => r.Host == "127.0.0.1" && r.Service == t.RemotePort.ToString()).Count;
                    if (open <= imports) continue;
                }
                if (!seen.Add((t.Remote, t.RemotePort))) continue;
                int server = loopback ? table.Find(o => o.State == TcpListen && o.LocalPort == t.RemotePort).Pid : 0;
                parts.Add($"an attach to {t.Remote}:{t.RemotePort}{(server > 0 ? $", served by {ProgramName(server)} (process {server})" : loopback ? ", where no program listens" : "")}");
            }
        }
        return parts.Count == 0 ? "another request is ahead of it, and no connection names its program" : string.Join(" and ", parts) + " is ahead of it";
    }

    private static string ProgramName(int pid)
    {
        try { using var p = Process.GetProcessById(pid); return p.ProcessName; }
        catch { return "a program that has exited"; }
    }

    /// <summary>ERROR_NOINTERFACE (winerror.h).</summary>
    internal const int ErrorNoInterface = 632;

    /// <summary>The exception for an attach the host controller refused,
    /// also written to the diagnostic log unless <paramref name="log"/> is
    /// false. Error 632 is named: Windows answers with it when a component
    /// does not offer the interface it was asked for, and its number alone
    /// says nothing.</summary>
    internal static Win32Exception AttachFailed(int error, string layout, string busid, string host, int port, bool log = true)
    {
        string text = $"usbip-win2 {layout} attach of {busid} at {host}:{port} failed" +
            (error == ErrorNoInterface
                ? " with Windows error 632 (ERROR_NOINTERFACE): a Windows component did not offer an interface the attach asked for."
                : $" with Windows error {error}.");
        if (log) DeviceOrchestrator.LogDiag(text);
        return new Win32Exception(error, text);
    }

    [LibraryImport("iphlpapi.dll")]
    private static partial uint GetExtendedTcpTable([Out] byte[]? table, ref int size, [MarshalAs(UnmanagedType.Bool)] bool order, int af, int tableClass, uint reserved);

    [LibraryImport("kernel32.dll")]
    private static partial IntPtr OpenThread(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint threadId);

    [LibraryImport("kernel32.dll")]
    private static partial uint GetCurrentThreadId();

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CancelSynchronousIo(IntPtr thread);
}
