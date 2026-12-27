// How the host controller receives what the server sends. usbip-win2
// 0.9.8.1 takes the way from the attach request (vhci.h plugin_hardware,
// wsk_events): in the network stack's callbacks, or on a system thread that
// reads into the locked buffer of the transfer. The SDK asks for the
// callbacks. "--offline request" checks the bytes of the request in every
// layout, and the live run reads the driver's own list of imports, on this
// probe's own request and offsets, apart from the SDK's.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

using HIDMaestro.Internal.Usbip;

internal static partial class Program
{
    // vhci.h at v.0.9.8.1: plugin_hardware is ULONG size, the location (int
    // port, ULONG location_hash, busid[32], service[32], host[1025], padded
    // to 1100), serial[16] and wsk_events. imported_device is the location,
    // UINT32 devid, the speed, UINT16 vendor and product, serial[16],
    // iserial and wsk_events.
    const int RequestEvents = 1120, RowSize = 1132, RowBusId = 8, RowService = 40, RowEvents = 1129;

    static void OfflineAttachRequest(int index)
    {
        Console.WriteLine("\n-- The bytes of an attach request --");
        const string host = "127.0.0.1", busid = "1-3";
        const int port = 18511;
        foreach (var layout in VhciClient.Layouts)
        {
            byte[] request = VhciClient.PluginRequest(layout, host, port, busid);
            // Every byte the request sets, named. The rest stays zero.
            var want = new byte[layout.PluginSize];
            BitConverter.GetBytes(layout.PluginSize).CopyTo(want, 0);
            int at = 4 + layout.BusIdOffset;
            Encoding.ASCII.GetBytes(busid).CopyTo(want, at);
            Encoding.ASCII.GetBytes(port.ToString()).CopyTo(want, at + 32);
            Encoding.ASCII.GetBytes(host).CopyTo(want, at + 64);
            bool callbacks = layout.Name == "0.9.8.1";
            if (callbacks) want[RequestEvents] = 1;
            var off = Enumerable.Range(0, Math.Max(want.Length, request.Length))
                .Where(i => i >= want.Length || i >= request.Length || want[i] != request[i]).Take(8).ToList();
            Check($"{layout.Name}: size, bus id, port and host in place, {(callbacks ? "the callbacks asked for" : "nothing asked of its receive way")}, zero elsewhere",
                  off.Count == 0, off.Count == 0 ? $"{request.Length} bytes" : $"differs at {string.Join(", ", off)}");
        }
    }

    /// <summary>The driver's list names this process's import, with the
    /// receive way it runs.</summary>
    static void ReceiveWay(string what)
    {
        var server = UsbipServer.Current;
        if (server == null) { Check("the process runs a USB/IP server", false); return; }
        string? layout = VhciClient.InstalledLayout();
        if (layout != "0.9.8.1")
        {
            Check($"{what}: the host controller is the release the SDK carries", false, layout ?? "none");
            return;
        }
        var rows = ImportRows(out int error).Where(r => r.Service == server.Port.ToString()).ToList();
        Check($"{what}: the driver lists the import of this process", rows.Count == 1, error == 0 ? $"{rows.Count}" : $"error {error}");
        Check($"{what}: the driver receives it in the network stack's callbacks", rows.Count == 1 && rows[0].Events == 1,
              string.Join(", ", rows.Select(r => $"{r.BusId} on port {r.Port}, wsk_events {r.Events}")));
    }

    static List<(int Port, string BusId, string Service, byte Events)> ImportRows(out int error)
    {
        var rows = new List<(int, string, string, byte)>();
        error = 0;
        string? path = VhciClient.TryGetInterfacePath();
        if (path == null) { error = -1; return rows; }
        IntPtr h = CreateFileW(path, 0xC0000000 /* GENERIC_READ | GENERIC_WRITE */, 0, IntPtr.Zero, 3 /* OPEN_EXISTING */, 0, IntPtr.Zero);
        if (h == new IntPtr(-1)) { error = Marshal.GetLastWin32Error(); return rows; }
        try
        {
            var buf = new byte[4 + RowSize * 255];
            BitConverter.GetBytes(4 + RowSize).CopyTo(buf, 0);
            if (!DeviceIoControl(h, 0x0022E008 /* GET_IMPORTED_DEVICES */, buf, buf.Length, buf, buf.Length, out int got, IntPtr.Zero))
            {
                error = Marshal.GetLastWin32Error();
                return rows;
            }
            string Text(int at) => Encoding.ASCII.GetString(buf, at, 32).Split('\0')[0];
            for (int o = 4; o + RowSize <= got; o += RowSize)
                rows.Add((BitConverter.ToInt32(buf, o), Text(o + RowBusId), Text(o + RowService), buf[o + RowEvents]));
        }
        finally { CloseHandle(h); }
        return rows;
    }
}
