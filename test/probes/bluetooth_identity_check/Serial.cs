// serial <backend> [libraries] [ids]: the serial number and the maker hidapi
// shows for a Bluetooth LE device. HidD_GetSerialNumberString fails on a real
// one, so hidapi takes them from two properties of the node the HID device
// sits under, the device's address and its maker (windows/hid.c,
// hid_internal_get_ble_info). Two controllers of each profile at once, read
// as each HID device arrives, by every library named (SDL3.dll or a
// hidapi.dll), and by SDL's own joystick where SDL opens the pad.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;

using HIDMaestro;
using HIDMaestro.Internal;

internal static partial class Program
{
    static void Serial(HMBackend backend, string[] rest)
    {
        static bool IsLibrary(string a) => a.EndsWith(".dll", StringComparison.OrdinalIgnoreCase);
        var libraries = rest.Where(IsLibrary).Select(path => new Hidapi(path)).ToArray();
        var ids = rest.Where(a => !IsLibrary(a)).ToArray();
        if (ids.Length == 0) ids = Bluetooth.Where(b => b.Le).Select(b => b.Id).ToArray();

        using var ctx = new HMContext(backend);
        ctx.LoadDefaultProfiles();
        ctx.InstallDriver();

        // What a program that waits for new HID devices reads as one arrives.
        var arrived = new ConcurrentDictionary<string, (string? Address, string? Maker)>(StringComparer.OrdinalIgnoreCase);
        NotifyCallback seen = (_, _, action, data, _) =>
        {
            if (action == 0 && ParentOfInterface(Marshal.PtrToStringUni(data + 24)!) is { } node)
                arrived.TryAdd(node, DeviceProperties.BluetoothLeOf(node));
            return 0;
        };
        var filter = new byte[416];
        BitConverter.TryWriteBytes(filter, filter.Length);
        new Guid("4D1E55B2-F16F-11CF-88CB-001111000030").TryWriteBytes(filter.AsSpan(16));
        uint asked = CM_Register_Notification(filter, IntPtr.Zero, seen, out IntPtr notification);
        Check("Windows reports new HID devices to this run", asked == 0, asked.ToString());
        try
        {
            foreach (string id in ids)
            {
                SerialOfTwo(ctx, ctx.GetProfile(id)!, backend, libraries, arrived);
                SerialOfMoved(ctx, ctx.GetProfile(id)!, backend);
            }
            var usb = ctx.GetProfile("dualshock-4-v2")!;
            using var c = ctx.CreateController(usb, null, backend);
            Check($"{usb.Id}, a USB pad: its node has neither", DeviceProperties.BluetoothLeOf(OwnHid.NodeOf(c)) == (null, null));
        }
        finally
        {
            CM_Unregister_Notification(notification);
            GC.KeepAlive(seen);
        }
    }

    static void SerialOfTwo(HMContext ctx, HMProfile profile, HMBackend backend, Hidapi[] libraries,
                            ConcurrentDictionary<string, (string? Address, string? Maker)> arrived)
    {
        Console.WriteLine($"\n-- {profile.Id}, two at once on {backend} --");
        arrived.Clear();
        using var first = ctx.CreateController(profile, null, backend);
        using var second = ctx.CreateController(profile, null, backend);
        var addresses = new HashSet<string>();
        foreach (var c in new[] { first, second })
        {
            string node = OwnHid.NodeOf(c), tag = $"{profile.Id} on index {c.TransportIndex}";
            var want = ((string?)$"02484d{c.TransportIndex:x6}", profile.Inner.ManufacturerString);
            addresses.Add(want.Item1!);
            var has = DeviceProperties.BluetoothLeOf(node);
            Check($"{tag}: its node has its address and its maker", has == want, $"{node}: {has}");
            for (int i = 0; i < 300 && !arrived.ContainsKey(node); i++) Thread.Sleep(10);
            Check($"{tag}: both were there as its HID device arrived", arrived.TryGetValue(node, out var early) && early == want, early.ToString());
            foreach (var library in libraries)
            {
                var rows = library.Enumerate((ushort)profile.VendorId, (ushort)profile.ProductId)
                    .Where(r => string.Equals(ParentOfInterface(r.Path), node, StringComparison.OrdinalIgnoreCase)).ToList();
                // SDL's copy leaves out a HID device with &IG_ in its path,
                // which SDL reads through XInput (src/hidapi/windows/hid.c).
                if (library.IsSdl && profile.Inner.UsesXinputhid)
                {
                    Check($"{tag}: {library.Name} leaves it to XInput", rows.Count == 0, $"{rows.Count} HID devices");
                    continue;
                }
                Check($"{tag}: {library.Name} shows the address as the serial number, and the maker",
                    rows.Count > 0 && rows.All(r => r.Serial == want.Item1 && r.Maker == want.Item2),
                    string.Join(" ; ", rows.Select(r => $"serial {r.Serial}, maker {r.Maker}, product {r.Product}")));
                if (library.JoystickSerial(path => string.Equals(ParentOfInterface(path), node, StringComparison.OrdinalIgnoreCase)) is { } joystick)
                    Check($"{tag}: SDL's joystick has the address as its serial number", joystick == want.Item1, joystick);
            }
        }
        Check($"{profile.Id}: the two have two addresses", addresses.Count == 2, string.Join(", ", addresses));
    }

    /// <summary>A controller that comes back on another index, on the device
    /// record it had: the address is that of the new index.</summary>
    static void SerialOfMoved(HMContext ctx, HMProfile profile, HMBackend backend)
    {
        const string key = "bluetooth_identity_check serial";
        string before;
        using (var c = ctx.CreateController(profile, key, backend)) before = OwnHid.NodeOf(c);
        using var other = ctx.CreateController(profile, null, backend);
        using var moved = ctx.CreateController(profile, key, backend);
        string node = OwnHid.NodeOf(moved);
        var has = DeviceProperties.BluetoothLeOf(node);
        Check($"{profile.Id}, back on index {moved.TransportIndex} from 0: the same node with the new index's address",
            node == before && moved.TransportIndex == 1 && has == ($"02484d{moved.TransportIndex:x6}", profile.Inner.ManufacturerString), $"{before}, {node}: {has}");
    }

    /// <summary>The node a HID interface's device sits under.</summary>
    static string? ParentOfInterface(string path)
    {
        int end = path.LastIndexOf("#{", StringComparison.Ordinal);
        if (end < 4 || !path.StartsWith(@"\\?\", StringComparison.Ordinal)) return null;
        var id = new char[400];
        return CM_Locate_DevNodeW(out uint hid, path[4..end].Replace('#', '\\'), 0) == 0 && CM_Get_Parent(out uint parent, hid, 0) == 0
            && CM_Get_Device_IDW(parent, id, (uint)id.Length, 0) == 0 ? new string(id).TrimEnd('\0') : null;
    }

    /// <summary>hid_enumerate of a hidapi library, or of SDL's copy.</summary>
    sealed class Hidapi
    {
        readonly IntPtr _library;
        readonly bool _sdl;
        public string Name { get; }
        public bool IsSdl => _sdl;

        public Hidapi(string path)
        {
            _library = NativeLibrary.Load(Path.GetFullPath(path));
            _sdl = NativeLibrary.TryGetExport(_library, "SDL_hid_enumerate", out _);
            Name = Path.GetFileName(path);
            if (_sdl && !Export<Init>("SDL_Init")(0x200)) throw new InvalidOperationException("SDL_Init failed");
        }

        T Export<T>(string name) where T : Delegate => Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(_library, name));

        public List<(string Path, string? Serial, string? Maker, string? Product)> Enumerate(ushort vid, ushort pid)
        {
            var rows = new List<(string, string?, string?, string?)>();
            IntPtr head = Export<HidEnumerate>(_sdl ? "SDL_hid_enumerate" : "hid_enumerate")(vid, pid);
            // hid_device_info: path 0, serial_number 16, manufacturer_string
            // 32, product_string 40, next 56, and in SDL's copy 72.
            for (IntPtr at = head; at != IntPtr.Zero; at = Marshal.ReadIntPtr(at, _sdl ? 72 : 56))
                rows.Add((Marshal.PtrToStringUTF8(Marshal.ReadIntPtr(at, 0))!, Marshal.PtrToStringUni(Marshal.ReadIntPtr(at, 16)),
                          Marshal.PtrToStringUni(Marshal.ReadIntPtr(at, 32)), Marshal.PtrToStringUni(Marshal.ReadIntPtr(at, 40))));
            Export<HidFree>(_sdl ? "SDL_hid_free_enumeration" : "hid_free_enumeration")(head);
            return rows;
        }

        /// <summary>The serial number of the SDL joystick on the HID device
        /// <paramref name="wanted"/> picks by its path. Null when SDL has
        /// none there, as for a pad it reads through XInput.</summary>
        public string? JoystickSerial(Func<string, bool> wanted)
        {
            if (!_sdl) return null;
            for (int round = 0; round < 40; round++, Thread.Sleep(50))
            {
                Export<Pump>("SDL_UpdateJoysticks")();
                IntPtr ids = Export<Joysticks>("SDL_GetJoysticks")(out int count);
                for (int i = 0; i < count; i++)
                {
                    uint id = (uint)Marshal.ReadInt32(ids, i * 4);
                    if (Marshal.PtrToStringUTF8(Export<ById>("SDL_GetJoystickPathForID")(id)) is not { } path || !wanted(path)) continue;
                    IntPtr joystick = Export<ById>("SDL_OpenJoystick")(id);
                    string serial = Marshal.PtrToStringUTF8(Export<Text>("SDL_GetJoystickSerial")(joystick)) ?? "(none)";
                    Export<Close>("SDL_CloseJoystick")(joystick);
                    return serial;
                }
            }
            return null;
        }

        [return: MarshalAs(UnmanagedType.U1)] delegate bool Init(uint flags);
        delegate IntPtr HidEnumerate(ushort vid, ushort pid);
        delegate void HidFree(IntPtr head);
        delegate void Pump();
        delegate IntPtr Joysticks(out int count);
        delegate IntPtr ById(uint id);
        delegate IntPtr Text(IntPtr joystick);
        delegate void Close(IntPtr joystick);
    }

    delegate uint NotifyCallback(IntPtr notification, IntPtr context, int action, IntPtr data, uint size);
    [DllImport("CfgMgr32.dll")] static extern uint CM_Register_Notification(byte[] filter, IntPtr context, NotifyCallback callback, out IntPtr notification);
    [DllImport("CfgMgr32.dll")] static extern uint CM_Unregister_Notification(IntPtr notification);
    [DllImport("CfgMgr32.dll", CharSet = CharSet.Unicode)] static extern uint CM_Get_Device_IDW(uint node, [Out] char[] id, uint length, uint flags);
}
