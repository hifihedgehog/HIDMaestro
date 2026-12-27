// What GameInput lists for a device of HIDMaestro's: one entry, under the
// device's own IDs, both in a program that listened before the device came
// and in one that starts after it.
//
// GameInput keeps one entry for each device container. A pad in the
// computer's own container, where the UMDF2 driver's plain devices were up to
// 2.4.3, is behind the computer's entry, so a running program never hears of
// it. The IDs come from the HID device's instance ID, at the first "VID" in
// it, as VID_xxxx&PID_yyyy or VID&xxxx_PID&yyyy, and a device whose name has
// neither form is 0000:0000. The revision comes from the first hardware ID,
// VID_xxxx&PID_yyyy&REV_rrrr, whose four digits GameInput reads as a decimal
// number: 0210 is 210. A real classic Bluetooth device's IDs carry none, and
// neither do those of HIDMaestro's on the UMDF2 driver.
//
// Two devices are two entries when their interface paths differ in the first
// half. GameInput's identity for a device is the SHA-256 of the path, and it
// hashes as many bytes as the path has characters, at two bytes each. The
// path of a USB pad has 82 characters, and the half reaches into the
// instance, which tells two pads apart. The path of a classic Bluetooth pad,
// \\?\HID#{00001124-0000-1000-8000-00805f9b34fb}_VID&0002054c_PID&0ce6#...,
// has 125, and the vendor ends at the 59th. So every classic Bluetooth pad of
// one vendor is one device to GameInput, a pair of real ones too, and it
// lists the one it finds first.
//
// An Xbox pad on a cable is another case. Windows gives the HID device of
// every such pad 045E:02FF, and its driver answers with those IDs as an XUSB
// device. GameInput does not take them for the pad's. It reads the name of
// the node above that Windows' USB driver for these pads is on, or, with
// none, of the node xinputhid is on, in the same two forms. 2.4.3 and before
// gave no such name on the UMDF2 driver. (Read in GameInputRedist.dll and on
// the development laptop on 2026-12-27.)
//
// An Xbox 360 pad's HID device stands below its XUSB device, and GameInput
// makes one gamepad of the two, 045E:028E of the family Xbox 360 with two
// motors, with the revision of the XUSB device. It takes an XUSB device with
// the upper filter xinputhid for an Xbox One pad, which has a motor in each
// trigger as well. The UMDF2 driver's XUSB companion had that filter up to
// 2.4.3 and stood beside the HID device, in another container, so GameInput
// listed the pad twice: the companion as an Xbox One pad, and the HID device.
//
// A wireless Xbox 360 pad's XUSB device is the receiver. With Windows' own
// driver, on USB/IP, GameInput lists two: the receiver as 045E:028E, and the
// pad's HID device under its own IDs, 045E:02A1. The UMDF2 driver's is one.
//
// GameInput needs no window for this. A Windows without it is left out with
// a note.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;
using HIDMaestro;
using HIDMaestro.Internal;
using HIDMaestro.Internal.Usbip;

internal static class GameInputIds
{
    // GameInput.h of the Windows SDK: GameInputKindController and
    // GameInputKindGamepad, GameInputDeviceConnected,
    // GameInputBlockingEnumeration.
    const uint Kinds = 0x0000000E | 0x00040000, Connected = 1, Blocking = 2;

    [DllImport("GameInput.dll")] static extern int GameInputCreate(out IntPtr gameInput);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    delegate void DeviceCallback(ulong token, IntPtr context, IntPtr device, ulong timestamp, uint current, uint previous);
    // IGameInput's tenth method and its fourteenth, and IGameInputDevice's fourth.
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    delegate int RegisterDeviceCallback(IntPtr self, IntPtr device, uint kinds, uint status, uint enumeration, IntPtr context, IntPtr callback, out ulong token);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    [return: MarshalAs(UnmanagedType.U1)]
    delegate bool UnregisterCallback(IntPtr self, ulong token, ulong timeoutMicroseconds);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    delegate IntPtr GetDeviceInfo(IntPtr self);

    static T Method<T>(IntPtr o, int n) where T : Delegate =>
        Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(o), n * IntPtr.Size));

    /// <summary>The argument that makes this program the one that starts
    /// after the devices came: it prints what GameInput lists and
    /// ends.</summary>
    public const string ListArgument = "gameinput-list";

    // GameInputFamilyXboxOne, GameInputFamilyXbox360 and GameInputFamilyHid.
    const int XboxOne = 1, Xbox360 = 2, Hid = 3;
    // GameInputRumbleLowFrequency and HighFrequency, and those of the
    // triggers with them.
    const uint TwoMotors = 3, FourMotors = 0xF;

    /// <summary>One device GameInput lists: its vendor and product IDs, its
    /// revision, its family and an Xbox pad's motors. What a HID device's
    /// driver says of motors is left out, 0.</summary>
    readonly record struct Entry(ushort Vendor, ushort Product, ushort Revision, int Family, uint Motors)
    {
        public override string ToString() => $"{Vendor:X4}:{Product:X4} rev {Revision}" + Family switch
        {
            XboxOne => $" (Xbox One, {BitOperations.PopCount(Motors)} motors)",
            Xbox360 => $" (Xbox 360, {BitOperations.PopCount(Motors)} motors)",
            Hid => "",
            _ => $" (family {Family})",
        };
    }

    /// <summary>The entry of a GameInputDeviceInfo.</summary>
    static Entry Read(IntPtr info)
    {
        int family = Marshal.ReadInt32(info, 96);
        return new Entry((ushort)Marshal.ReadInt16(info, 4), (ushort)Marshal.ReadInt16(info, 6), (ushort)Marshal.ReadInt16(info, 8),
                         family, family is XboxOne or Xbox360 ? (uint)Marshal.ReadInt32(info, 108) : 0);
    }

    static readonly Dictionary<IntPtr, Entry> s_listed = new();
    static readonly DeviceCallback s_callback = OnDevice;

    static void OnDevice(ulong token, IntPtr context, IntPtr device, ulong timestamp, uint current, uint previous)
    {
        lock (s_listed)
        {
            if ((current & Connected) == 0) { s_listed.Remove(device); return; }
            if (s_listed.ContainsKey(device)) return;
            // Held to the end of the process, so no later device gets its address.
            Marshal.AddRef(device);
            s_listed[device] = Read(Method<GetDeviceInfo>(device, 3)(device));
        }
    }

    static List<Entry> Since(HashSet<IntPtr> before)
    {
        lock (s_listed) return Sorted(s_listed.Where(d => !before.Contains(d.Key)).Select(d => d.Value));
    }

    static List<Entry> Sorted(IEnumerable<Entry> entries) => entries.OrderBy(e => e.ToString(), StringComparer.Ordinal).ToList();

    /// <summary>Has GameInput tell of every controller and gamepad, those
    /// here now before the call returns. Null where Windows has no
    /// GameInput.</summary>
    static (IntPtr GameInput, ulong Token)? Listen(out int hr)
    {
        IntPtr gameInput = IntPtr.Zero;
        try { hr = GameInputCreate(out gameInput); }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { hr = e.HResult; }
        if (hr < 0 || gameInput == IntPtr.Zero) return null;
        hr = Method<RegisterDeviceCallback>(gameInput, 9)(gameInput, IntPtr.Zero, Kinds, Connected, Blocking, IntPtr.Zero,
                                                          Marshal.GetFunctionPointerForDelegate(s_callback), out ulong token);
        return (gameInput, token);
    }

    /// <summary><see cref="ListArgument"/>: what GameInput lists in a
    /// program that starts now, once the list has stood still for a
    /// second.</summary>
    public static int List(double scale)
    {
        if (Listen(out int hr) == null || hr < 0) { Console.WriteLine($"NONE|0x{hr:X8}"); return 1; }
        var sw = Stopwatch.StartNew();
        long still = 0;
        int count = -1;
        while (sw.ElapsedMilliseconds < 8000 * scale)
        {
            int now;
            lock (s_listed) now = s_listed.Count;
            if (now != count) { count = now; still = sw.ElapsedMilliseconds; }
            else if (sw.ElapsedMilliseconds - still >= 1000 * scale) break;
            Thread.Sleep(20);
        }
        foreach (var e in Since(new())) Console.WriteLine($"ENTRY|{e.Vendor}|{e.Product}|{e.Revision}|{e.Family}|{e.Motors}");
        return 0;
    }

    /// <summary>What GameInput lists in a program that starts now, less
    /// <paramref name="machine"/>, the entries of the machine's own
    /// devices.</summary>
    static List<Entry> InANewProgram(IEnumerable<Entry> machine, double scale)
    {
        using var child = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, ListArgument) { RedirectStandardOutput = true, UseShellExecute = false })!;
        var text = child.StandardOutput.ReadToEndAsync();
        if (!child.WaitForExit((int)(60_000 * scale)))
        {
            child.Kill();
            throw new TimeoutException($"{ListArgument} did not end");
        }
        var entries = text.GetAwaiter().GetResult().Split('\n').Select(l => l.TrimEnd('\r').Split('|')).Where(f => f is ["ENTRY", _, _, _, _, _])
                          .Select(f => new Entry(ushort.Parse(f[1]), ushort.Parse(f[2]), ushort.Parse(f[3]), int.Parse(f[4]), uint.Parse(f[5]))).ToList();
        foreach (var e in machine) entries.Remove(e);
        return Sorted(entries);
    }

    /// <summary>Plain devices of different kinds. A DualShock 4 has one VID
    /// and PID on a cable and on Bluetooth, so the two are not created
    /// together. The Bluetooth pads of one group are of two
    /// vendors.</summary>
    static readonly string[][] s_plain =
    {
        new[] { "dualshock-4-v2", "dualsense", "switch-pro-usb", "logitech-g29" },
        new[] { "dualshock-4-v2-bt", "genesis-nso" },
    };

    /// <summary>Two classic Bluetooth pads of one vendor, which GameInput
    /// takes for one device on the UMDF2 driver, as it does two real ones. On
    /// USB/IP they are USB devices to Windows, and it lists both.</summary>
    static readonly string[] s_oneVendor = { "dualshock-4-v2-bt", "dualsense-bt" };

    /// <summary>Two Bluetooth LE Xbox pads, whose IDs carry a revision as a
    /// real one's do, and a classic one, whose IDs carry none on the UMDF2
    /// driver.</summary>
    static readonly string[] s_xboxBluetooth = { "xbox-series-xs-bt", "xbox-elite-v2-bt-v2", "xbox-one-s-bt" };

    /// <summary>What GameInput has to list for a profile: its VID and PID,
    /// the device's revision, which is bcdDevice of its USB device
    /// descriptor, and an Xbox pad's family and motors. The IDs of a classic
    /// Bluetooth device on the UMDF2 driver have no revision, as a real one's
    /// have none.</summary>
    static IEnumerable<Entry> Own(HMProfile p, HMBackend backend)
    {
        static ushort Digits(int version) => ushort.Parse($"{version:X4}");
        static ushort? VersionIn(byte[] descriptor) => descriptor.Length == 18 ? Digits(descriptor[12] | descriptor[13] << 8) : null;
        if (p.Inner.RequiresXusbCompanion)
        {
            yield return new Entry(0x045E, 0x028E, VersionIn(XusbFunction.For(p.Inner).DeviceDescriptor)!.Value, Xbox360, TwoMotors);
            // The pad's own version is the one it gives XInput.
            if (backend == HMBackend.Usbip && p.Inner.Connection == "wireless-adapter")
                yield return new Entry(p.VendorId, p.ProductId, Digits(XusbAnswers.RevisionOf(XInputPresentation.Resolve(p.Inner).Spec)!.Value), Hid, 0);
            yield break;
        }
        bool xbox = p.Inner.HidPid != null || s_xboxBluetooth.Contains(p.Id);
        ushort revision = 0;
        if (backend == HMBackend.Usbip || p.Inner.Connection != "bluetooth" || xbox && p.Inner.BluetoothTransport == "le")
        {
            // An Xbox pad's device descriptor is the GIP function's.
            var form = GipFunction.Applies(p.Inner) ? GipFunction.FormOf(p.Inner) : p.Inner;
            revision = VersionIn(Convert.FromHexString(form.UsbConfiguration?.DeviceDescriptorHex ?? "")) ?? Digits(p.Inner.VersionNumber ?? 0x0100);
        }
        yield return new Entry(p.VendorId, p.ProductId, revision, xbox ? XboxOne : Hid, xbox ? FourMotors : 0);
    }

    /// <summary>Checks the devices of <see cref="s_plain"/>, the Xbox 360
    /// pads, the Xbox One and Series pads on a cable and those of
    /// <see cref="s_xboxBluetooth"/>, the ones among
    /// <paramref name="profiles"/>, on one backend.</summary>
    /// <param name="underRoot">Puts the plain devices of the UMDF2 driver
    /// where 2.4.3 had them, under ROOT in the computer's own container. A
    /// program that listens then hears of none of them, and one that starts
    /// after them reads 0000:0000 for those on a cable, so those checks have
    /// to fail.</param>
    public static void Run(HMContext ctx, HMBackend backend, IReadOnlyCollection<HMProfile> profiles, double scale, Action<string, bool, string> check, bool underRoot = false)
    {
        var groups = s_plain.Select(ids => profiles.Where(p => ids.Contains(p.Id)).ToArray()).Where(g => g.Length > 0).ToList();
        var oneVendor = profiles.Where(p => s_oneVendor.Contains(p.Id)).ToArray();
        if (oneVendor.Length == s_oneVendor.Length) groups.Add(oneVendor);
        // XInput has four slots, and a pad past them has none.
        groups.AddRange(profiles.Where(p => p.Inner.RequiresXusbCompanion).Chunk(4));
        groups.AddRange(profiles.Where(p => p.Inner.HidPid != null).Chunk(4));
        groups.AddRange(profiles.Where(p => s_xboxBluetooth.Contains(p.Id)).Chunk(4));
        if (groups.Count == 0) return;
        var listening = Listen(out int hr);
        if (listening is not { } gi)
        {
            Console.WriteLine($"  [note] this machine has no GameInput (0x{hr:X8}), so what it lists for {groups.Sum(g => g.Length)} device(s) is not read");
            return;
        }
        check("GameInput: it lists its devices", hr >= 0, $"0x{hr:X8}");
        if (hr < 0) return;
        PresentationPlan.MiceUnderRootForTest = underRoot;
        try
        {
            var machine = InANewProgram(Array.Empty<Entry>(), scale);
            foreach (var group in groups) One(ctx, backend, group, oneDevice: group == oneVendor && backend == HMBackend.Umdf2, machine, scale, check);
        }
        finally
        {
            PresentationPlan.MiceUnderRootForTest = false;
            Method<UnregisterCallback>(gi.GameInput, 13)(gi.GameInput, gi.Token, 1_000_000);
        }
    }

    /// <summary>Creates the profiles of one group together and reads both
    /// lists.</summary>
    /// <param name="oneDevice">Whether GameInput takes the group for one
    /// device (<see cref="s_oneVendor"/>). Then one of them is right,
    /// whichever it found first, and so is each once, which a GameInput that
    /// hashed the whole path would list.</param>
    static void One(HMContext ctx, HMBackend backend, HMProfile[] group, bool oneDevice, List<Entry> machine, double scale, Action<string, bool, string> check)
    {
        HashSet<IntPtr> before;
        lock (s_listed) before = s_listed.Keys.ToHashSet();
        var own = Sorted(group.SelectMany(p => Own(p, backend)));
        bool Right(List<Entry> got) => got.SequenceEqual(own) || oneDevice && got.Count == 1 && own.Contains(got[0]);
        var made = new List<HMController>();
        List<Entry> arrived = new(), present = new();
        var sw = Stopwatch.StartNew();
        long readMs = 0;
        try
        {
            foreach (var p in group) made.Add(ctx.CreateController(p, "fidelity:gameinput:" + p.Id, backend));
            // The list has to stay right for a second, since a second entry
            // for a device can come after the first.
            sw.Restart();
            long right = -1;
            while (sw.ElapsedMilliseconds < 8000 * scale)
            {
                arrived = Since(before);
                readMs = sw.ElapsedMilliseconds;
                if (!Right(arrived)) right = -1;
                else if (right < 0) right = readMs;
                else if (readMs - right >= 1000 * scale) break;
                Thread.Sleep(20);
            }
            present = InANewProgram(machine, scale);
        }
        finally { foreach (var c in made) c.Dispose(); }
        string names = string.Join(oneDevice ? " or " : ", ", group.Select(p => p.Id));
        string lists = oneDevice ? $"lists {names}, one device to it, under its own IDs"
                     : own.Count > group.Length ? $"lists {names} once each and the receiver of the wireless pad"
                     : $"lists {names} once each, under their own IDs";
        string Read(List<Entry> got, string when) => $"read {(got.Count > 0 ? string.Join(", ", got) : "nothing")}" + (Right(got) ? when : $", not {string.Join(oneDevice ? " or " : ", ", own)}");
        check($"GameInput: a program that listened before they came {lists}", Right(arrived), Read(arrived, $" in {readMs} ms"));
        check($"GameInput: a program that starts after they came {lists}", Right(present), Read(present, ""));
        sw.Restart();
        while (Since(before).Count > 0 && sw.ElapsedMilliseconds < 8000 * scale) Thread.Sleep(20);
        if (Since(before) is { Count: > 0 } left) check("GameInput: it drops the devices after their dispose", false, string.Join(", ", left));
    }
}
