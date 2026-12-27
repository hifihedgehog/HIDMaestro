// bluetooth_hid_check, the live part on the default driver: each Bluetooth
// Xbox profile as a software device with xinputhid on its own node, the
// arrangement Windows' xinputhid.inf gives a real pad's transport node. Read
// through the device tree, HID, XInput and Windows.Gaming.Input, asked to
// power off, taken away, and created again.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Threading;
using Microsoft.Win32;

using HIDMaestro;
using HIDMaestro.Internal;
using HIDMaestro.Internal.Usbip;

internal static partial class Program
{
    static int LiveUmdf2(string[] ids)
    {
        Console.WriteLine("=== umdf2: each Bluetooth pad's HID form on the default driver ===");
        using (var who = WindowsIdentity.GetCurrent())
            if (!new WindowsPrincipal(who).IsInRole(WindowsBuiltInRole.Administrator))
            {
                Console.WriteLine("  refused: umdf2 needs elevation");
                return 3;
            }
        if (SdkConsumers.Find() is { } other)
        {
            Console.WriteLine($"  SKIP: {other} holds HIDMaestro state on this machine, and two programs that embed HIDMaestro never test at once.");
            return 2;
        }
        Console.WriteLine($"  Windows {Environment.OSVersion.Version}, {RuntimeInformation.OSArchitecture}, session {Process.GetCurrentProcess().SessionId}");
        var pads = ids.Length == 0 ? Pads : Pads.Where(p => ids.Contains(p.Id, StringComparer.OrdinalIgnoreCase)).ToArray();
        if (pads.Length == 0) { Console.WriteLine("  no such profile"); return 2; }
        using var ctx = new HMContext(HMBackend.Umdf2);
        ctx.LoadDefaultProfiles();
        ctx.InstallDriver();
        WgiPins.Listen();
        foreach (var pad in pads) OneUmdf2(ctx, pad);
        TwoUmdf2(ctx);
        OwnUmdf2(ctx);
        return 0;
    }

    static void OneUmdf2(HMContext ctx, Pad pad)
    {
        Console.WriteLine($"\n--- {pad.Id} on UMDF2 ---");
        var profile = ctx.GetProfile(pad.Id)!;
        Check($"{pad.Id}: FormOn(Umdf2) is the Bluetooth HID device", profile.FormOn(HMBackend.Umdf2).DescriptorHex == profile.Inner.BluetoothHid!.Descriptor);
        uint before = ConnectedSlots();
        if (before == 0xF) { Check($"{pad.Id}: an XInput slot is free", false, "all four are taken"); return; }
        try
        {
            string first = "", child = "";
            for (int life = 1; life <= 2; life++)
            {
                string tag = life == 1 ? pad.Id : $"{pad.Id}, created again";
                var clock = Stopwatch.StartNew();
                string parent;
                using (var c = ctx.CreateController(profile, null, HMBackend.Umdf2))
                {
                    long ms = clock.ElapsedMilliseconds;
                    parent = c.InstanceId!;
                    Console.WriteLine($"  created in {ms} ms as {parent}");
                    string at = NodeUmdf2(pad, tag, parent);
                    uint slot = Slot(pad, before);
                    if (life == 1)
                    {
                        first = parent; child = at;
                        if (slot < 4)
                        {
                            Controls(pad, c, slot);
                            GuideHeld(pad, c, slot);
                            Identity(pad, slot);
                            Rumble(pad, c, slot);
                            if (pad.Buttons.ContainsKey(HMButton.Share)) Share(pad, c, at);
                            RawFrames(pad, c, slot);
                            PowerOff(pad, c, slot, before);
                        }
                    }
                    else
                    {
                        Check($"{tag}: under the same device path", parent == first && at == child, $"{parent}, {at}");
                        if (slot < 4) Reads(pad, c, slot, tag);
                    }
                }
                WaitUntil(() => ConnectedSlots() == before, 5_000);
                Check($"{tag}: the slot is free after the dispose", ConnectedSlots() == before, $"slots {Slots(ConnectedSlots())}");
                Gone(tag, parent, child);
            }
        }
        catch (Exception e)
        {
            Check($"{pad.Id}: created and read", false, $"{e.GetType().Name}: {e.Message}");
        }
    }

    /// <summary>Two pads of two transports at once: two slots, each its own
    /// buttons, and both gone together.</summary>
    static void TwoUmdf2(HMContext ctx)
    {
        Console.WriteLine("\n--- two pads at once on UMDF2 ---");
        uint before = ConnectedSlots();
        string one = "", two = "";
        try
        {
            using (var a = ctx.CreateController(ctx.GetProfile("xbox-series-xs-bt")!, null, HMBackend.Umdf2))
            {
                uint slotA = Slot(Pads[0], before, quiet: true);
                uint withA = ConnectedSlots();
                using var b = ctx.CreateController(ctx.GetProfile("xbox-one-s-bt")!, null, HMBackend.Umdf2);
                uint slotB = Slot(Pads[1], withA, quiet: true);
                one = a.InstanceId!; two = b.InstanceId!;
                Check("two pads take two XInput slots", slotA < 4 && slotB < 4 && slotA != slotB, $"slots {slotA} and {slotB}");
                var x = new HMGamepadState { Buttons = HMButton.X }; var y = new HMGamepadState { Buttons = HMButton.Y };
                bool ok = slotA < 4 && slotB < 4 && WaitUntil(() =>
                {
                    a.SubmitState(in x); b.SubmitState(in y);
                    return XInputGetState(slotA, out var sa) == 0 && XInputGetState(slotB, out var sb) == 0
                        && sa.Gamepad.wButtons == 0x4000 && sb.Gamepad.wButtons == 0x8000;
                }, 3_000);
                Check("each pad's button reaches its own slot", ok);
            }
        }
        catch (Exception e) { Check("two pads created and read", false, $"{e.GetType().Name}: {e.Message}"); }
        WaitUntil(() => ConnectedSlots() == before, 5_000);
        Check("both slots are free after the dispose", ConnectedSlots() == before, $"slots {Slots(ConnectedSlots())}");
        Check("neither device is in the tree", !DeviceManager.InTree(one) && !DeviceManager.InTree(two), $"{one}: {DeviceManager.InTree(one)}, {two}: {DeviceManager.InTree(two)}");
    }

    /// <summary>Copies of a Bluetooth and a wired pad with a descriptor
    /// xinputhid cannot read: XInput reads every control as from the pad
    /// itself, whichever way the program gives the D-pad and in raw frames of
    /// the copy's own format. The Bluetooth copy is as wireless as its
    /// source. A copy with a button map of its own presents that map: XInput
    /// reads the pad through it, as wired.</summary>
    static void OwnUmdf2(HMContext ctx)
    {
        Console.WriteLine("\n--- copies with a layout of their own on UMDF2 ---");
        foreach (var id in new[] { "xbox-series-xs-bt", "xbox-series-xs" })
            OneOwn(ctx, id, $"{id} with a descriptor xinputhid cannot read", b => b.Descriptor(OwnDescriptor()), swapped: false);
        OneOwn(ctx, "xbox-series-xs-bt", "xbox-series-xs-bt with A and B swapped in its button map", b => b.ButtonMap(SwappedMap()), swapped: true);
    }

    static void OneOwn(HMContext ctx, string id, string what, Func<HMProfileBuilder, HMProfileBuilder> change, bool swapped)
    {
        bool wireless = id.EndsWith("-bt", StringComparison.Ordinal) && !swapped;
        uint before = ConnectedSlots();
        string parent = "", child = "";
        try
        {
            var copy = change(new HMProfileBuilder().FromProfile(ctx.GetProfile(id)!).Id("bthid-own")).Build();
            using var c = ctx.CreateController(copy, null, HMBackend.Umdf2);
            parent = c.InstanceId!;
            bool there = WaitUntil(() => (child = DeviceManager.GetChildIds(parent).FirstOrDefault(d => VhciClient.HasPresentInterface(d, s_xusbInterface) && VhciClient.HasPresentInterface(d, s_hidInterface)) ?? "").Length > 0, 5_000);
            Check($"{what}: the copy's HID device has the XUSB interface, and its parent {(wireless ? "carries xinputhid" : "carries no xinputhid")}",
                  there && UsbNodeStamp.XinputhidOn(parent) == true == wireless, $"{parent}, {(child.Length == 0 ? "no such HID device" : child)}");
            uint slot = Slot(Pads[0], before, quiet: true);
            Check($"{what}: the copy takes an XInput slot", slot < 4, $"slots before {Slots(before)}, now {Slots(ConnectedSlots())}");
            if (slot < 4)
            {
                XINPUT_STATE last = default;
                bool Reads(ushort want, Action submit) =>
                    WaitUntil(() => { submit(); return XInputGetState(slot, out last) == 0 && last.Gamepad.wButtons == want; }, 3_000);
                if (swapped)
                {
                    var down = new HMGamepadState { Buttons = HMButton.A };
                    Check($"{what}: XInput reads A as B", Reads(0x2000, () => c.SubmitState(in down)), $"0x{last.Gamepad.wButtons:X4}");
                }
                else
                {
                    Controls(Pads[0] with { Id = what }, c, slot);
                    var degrees = new HMGamepadState { HatDegrees = 90 };
                    var hundredths = new HMGamepadState { HatHundredths = 18000 };
                    var raw = new HMGamepadState { HatRaw = (ushort)(copy.HatLogicalMin!.Value + 6) };
                    Check($"{what}: the D-pad right as HatDegrees 90", Reads(0x0008, () => c.SubmitState(in degrees)), $"0x{last.Gamepad.wButtons:X4}");
                    Check($"{what}: the D-pad down as HatHundredths 18000", Reads(0x0002, () => c.SubmitState(in hundredths)), $"0x{last.Gamepad.wButtons:X4}");
                    Check($"{what}: the D-pad left as HatRaw {raw.HatRaw}, the seventh direction of the copy's hat", Reads(0x0004, () => c.SubmitState(in raw)), $"0x{last.Gamepad.wButtons:X4}");
                    byte[] frame = OwnFrame(copy, HMButton.X, HMHat.South);
                    Check($"{what}: a raw frame of the copy's own format, {frame.Length} bytes, with X and the D-pad down", Reads(0x4002, () => c.SubmitRawReport(frame)),
                          $"0x{last.Gamepad.wButtons:X4} LT {last.Gamepad.bLeftTrigger} RT {last.Gamepad.bRightTrigger} R {last.Gamepad.sThumbRX},{last.Gamepad.sThumbRY}");
                    Rumble(Pads[0] with { Id = what }, c, slot);
                }
                bool ex = XInputGetCapabilitiesEx(1, slot, 0, out var caps) == 0;
                Check($"{what}: XInput reads the pad as {(wireless ? "wireless" : "wired")}", ex && (caps.Caps.Flags & 0x0002) != 0 == wireless, ex ? $"flags 0x{caps.Caps.Flags:X4}" : "no extended capabilities");
            }
        }
        catch (Exception e) { Check($"{what}: the copy is created and read", false, $"{e.GetType().Name}: {e.Message}"); }
        WaitUntil(() => ConnectedSlots() == before, 5_000);
        Check($"{what}: the copy's slot is free after the dispose", ConnectedSlots() == before, $"slots {Slots(ConnectedSlots())}");
        Gone($"the copy, {what}", parent, child);
    }

    /// <summary>A raw frame in the format a program reads from the profile:
    /// its descriptor's input report without the report ID.</summary>
    static byte[] OwnFrame(HMProfile profile, HMButton buttons, HMHat hat = HMHat.None)
    {
        byte[] whole = profile.Inner.GetOrBuildReportBuilder().BuildReport(hatValue: (int)hat, buttonMask: (uint)buttons);
        return DeviceOrchestrator.DriverInputReport(profile.Inner).Id == 0 ? whole : whole[1..];
    }

    static void Reads(Pad pad, HMController c, uint slot, string tag)
    {
        var a = new HMGamepadState { Buttons = HMButton.A };
        XINPUT_STATE last = default;
        bool ok = WaitUntil(() => { c.SubmitState(in a); return XInputGetState(slot, out last) == 0 && last.Gamepad.wButtons == 0x1000; }, 3_000);
        Check($"{tag}: A reads 0x1000", ok, $"0x{last.Gamepad.wButtons:X4}");
    }

    /// <summary>The name of a real pad's Bluetooth node, its device address
    /// twelve zeros on LE.</summary>
    static string NodeSegment(Pad pad, ushort? version) => pad.Le
        ? $"{{00001812-0000-1000-8000-00805f9b34fb}}_Dev_VID&02045e_PID&{pad.Pid:x4}_REV&{version ?? 0:x4}_000000000000"
        : $"{{00001124-0000-1000-8000-00805f9b34fb}}_VID&0002045e_PID&{pad.Pid:x4}";

    /// <summary>The name of a real pad's HID device under it. Windows
    /// numbers the collections of a device that has more than one.</summary>
    static string ChildSegment(Pad pad, ushort? version, int collection = 0) => (pad.Le
        ? $"{{00001812-0000-1000-8000-00805f9b34fb}}&Dev&VID_045e&PID_{pad.Pid:x4}&REV_{version ?? 0:x4}&000000000000"
        : $"{{00001124-0000-1000-8000-00805f9b34fb}}&VID_045e&PID_{pad.Pid:x4}") + (collection == 0 ? "" : $"&Col{collection:D2}") + "&IG_00";

    /// <summary>An Elite's descriptor has a keyboard collection beside the
    /// game controller's, for its paddles.</summary>
    static bool HasKeyboard(Pad pad) => pad.Id.StartsWith("xbox-elite", StringComparison.Ordinal);

    /// <summary>The parent and its game controller collection. Returns the
    /// collection's instance ID.</summary>
    static string NodeUmdf2(Pad pad, string tag, string parent)
    {
        Check($"{tag}: the device is a software device whose path carries no IG_",
              parent.StartsWith(@"SWD\{", StringComparison.OrdinalIgnoreCase) && !parent.Contains("&IG_", StringComparison.OrdinalIgnoreCase), parent);
        bool? on = UsbNodeStamp.XinputhidOn(parent);
        Check($"{tag}: its node carries xinputhid's filter name and flag value", on == true, on is { } v ? v.ToString() : "one without the other");
        using (var node = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\" + parent))
        {
            var hardware = node?.GetValue("HardwareID") as string[] ?? Array.Empty<string>();
            var compatible = node?.GetValue("CompatibleIDs") as string[] ?? Array.Empty<string>();
            Check($"{tag}: root\\HIDMaestro is among its hardware IDs", hardware.Contains(@"root\HIDMaestro", StringComparer.OrdinalIgnoreCase), string.Join(" ; ", hardware));
            Check($"{tag}: its compatible IDs name the Bluetooth transport",
                  compatible.Any(id => id.StartsWith(pad.Le ? @"BTHLEDevice\" : @"BTHENUM\", StringComparison.OrdinalIgnoreCase)), string.Join(" ; ", compatible));
        }
        string? child = null;
        WaitUntil(() =>
        {
            child = DeviceManager.GetChildIds(parent).FirstOrDefault(c => c.StartsWith(@"HID\", StringComparison.OrdinalIgnoreCase) && VhciClient.HasPresentInterface(c, s_xusbInterface));
            return child != null && VhciClient.HasPresentInterface(child, s_hidInterface);
        }, 5_000);
        var all = DeviceManager.GetChildIds(parent).ToList();
        Check($"{tag}: xinputhid names the game controller collection with &IG_ and gives it the XUSB interface",
              child != null && child.Contains("&IG_", StringComparison.OrdinalIgnoreCase), child ?? $"children: {string.Join(" ; ", all)}");
        Check($"{tag}: the device and its HID device have a real pad's names",
              parent.Split('\\')[1].Equals(NodeSegment(pad, pad.Version), StringComparison.OrdinalIgnoreCase)
              && child != null && child.Split('\\')[1].Equals(ChildSegment(pad, pad.Version, HasKeyboard(pad) ? 1 : 0), StringComparison.OrdinalIgnoreCase),
              $"{parent.Split('\\')[1]}, {child?.Split('\\')[1]}");
        var others = all.Where(o => o != child).ToList();
        if (!HasKeyboard(pad)) Check($"{tag}: it is the only HID device under the node", others.Count == 0, string.Join(" ; ", others));
        else
        {
            string keyboard = others.Count == 1 ? others[0] : "";
            using var second = keyboard.Length == 0 ? null : Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\" + keyboard);
            var ids = second?.GetValue("HardwareID") as string[] ?? Array.Empty<string>();
            var (present, status, problem) = keyboard.Length == 0 ? default : DeviceOrchestrator.DevnodeStatus(keyboard);
            Check($"{tag}: beside it is the Elite's keyboard collection, started",
                  keyboard.Length > 0 && keyboard.Split('\\')[1].Equals(ChildSegment(pad, pad.Version, 2), StringComparison.OrdinalIgnoreCase)
                  && ids.Contains("HID_DEVICE_SYSTEM_KEYBOARD", StringComparer.OrdinalIgnoreCase) && present && (status & 8) != 0,
                  $"{string.Join(" ; ", others)}, problem {problem}, {string.Join(" ; ", ids)}");
        }
        if (child == null) return "";
        using var hid = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\" + child);
        string? driverKey = hid?.GetValue("Driver") as string;
        using var driver = driverKey == null ? null : Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\" + driverKey);
        Check($"{tag}: the collection is input.inf's raw game controller, with no filter of its own",
              string.IsNullOrEmpty(hid?.GetValue("Service") as string) && hid?.GetValue("UpperFilters") == null
              && string.Equals(driver?.GetValue("InfPath") as string, "input.inf", StringComparison.OrdinalIgnoreCase),
              $"service '{hid?.GetValue("Service")}', inf {driver?.GetValue("InfPath")}, matched {driver?.GetValue("MatchingDeviceId")}");
        string path = @"\\?\" + child.Replace('\\', '#') + "#{" + s_hidInterface + "}";
        using var handle = CreateFileW(path, 0, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
        var attributes = new HIDD_ATTRIBUTES { Size = Marshal.SizeOf<HIDD_ATTRIBUTES>() };
        bool read = !handle.IsInvalid && HidD_GetAttributes(handle, ref attributes);
        ushort version = pad.Version ?? 0x0100;
        Check($"{tag}: HID attributes 045E:{pad.Pid:X4} version {version:X4}",
              read && attributes.VendorID == 0x045E && attributes.ProductID == pad.Pid && attributes.VersionNumber == version,
              read ? $"{attributes.VendorID:X4}:{attributes.ProductID:X4} version {attributes.VersionNumber:X4}" : $"open or read failed, error {Marshal.GetLastWin32Error()}");
        return child;
    }

    /// <summary>The Xbox button held, as a program that reads XInput sees
    /// it: down through repeated submits of one state and through a moved
    /// stick, and up after the release.</summary>
    static void GuideHeld(Pad pad, HMController c, uint slot)
    {
        int Down(int reads, HMGamepadState? submit = null)
        {
            int n = 0;
            for (int i = 0; i < reads; i++)
            {
                if (submit is { } s) c.SubmitState(in s);
                if (XInputGetStateEx(slot, out var st) == 0 && (st.Gamepad.wButtons & 0x0400) != 0) n++;
                Thread.Sleep(5);
            }
            return n;
        }
        var up = new HMGamepadState(); var down = new HMGamepadState { Buttons = HMButton.Guide };
        c.SubmitState(in up); Thread.Sleep(50);
        c.SubmitState(in down); Thread.Sleep(50);
        int once = Down(40);
        int again = Down(100, down);
        var moved = new HMGamepadState { Buttons = HMButton.Guide, Axes = new Dictionary<HMAxis, float> { [c.Profile.Sticks[0].XAxis] = 0.9f } };
        c.SubmitState(in moved); Thread.Sleep(50);
        int stick = Down(40);
        c.SubmitState(in up); Thread.Sleep(50);
        int released = Down(20);
        Check($"{pad.Id}: the Xbox button held reads down after one submit, through 100 more and with the stick moved, and up once released",
              once == 40 && again >= 97 && stick == 40 && released == 0, $"{once} of 40, {again} of 100, {stick} of 40, released {released} of 20");
    }

    /// <summary>The Share button's bit in the report Windows hands out on
    /// the pad's HID device: it differs from the report at rest and comes
    /// back.</summary>
    static void Share(Pad pad, HMController c, string child)
    {
        string path = @"\\?\" + child.Replace('\\', '#') + "#{" + s_hidInterface + "}";
        using var handle = CreateFileW(path, 0x80000000, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
        if (handle.IsInvalid) { Check($"{pad.Id}: the HID device opens for reading", false, $"error {Marshal.GetLastWin32Error()}"); return; }
        byte[]? latest = null;
        var reader = new Thread(() =>
        {
            try
            {
                using var stream = new FileStream(new Microsoft.Win32.SafeHandles.SafeFileHandle(handle.DangerousGetHandle(), false), FileAccess.Read, 0);
                var b = new byte[256];
                while (true) { int n = stream.Read(b, 0, b.Length); if (n <= 0) return; Volatile.Write(ref latest, b[..n]); }
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException or OperationCanceledException) { }
        }) { IsBackground = true };
        reader.Start();
        // xinputhid gives a program that is not in front no report to read, and
        // answers it when it asks for one.
        using var asking = CreateFileW(path, 0x80000000, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
        byte[]? Asked()
        {
            var b = new byte[17];
            b[0] = 0x01;
            return !asking.IsInvalid && HidD_GetInputReport(asking, b, b.Length) ? b : null;
        }
        byte[]? After(HMGamepadState s)
        {
            for (int i = 0; i < 40; i++) { c.SubmitState(in s); Thread.Sleep(5); }
            return Volatile.Read(ref latest) ?? Asked();
        }
        // A read completes when the report changes, so the report at rest is
        // read after a press of A.
        After(new HMGamepadState { Buttons = HMButton.A });
        var rest = After(default); var pressed = After(new HMGamepadState { Buttons = HMButton.Share }); var back = After(default);
        // Windows closes a synchronous handle once its pending read has
        // ended.
        CancelIoEx(handle, IntPtr.Zero);
        reader.Join(5_000);
        string Hex(byte[]? b) => b == null ? "(none)" : Convert.ToHexString(b);
        int bits = rest == null || pressed == null || rest.Length != pressed.Length ? -1 : rest.Zip(pressed, (x, y) => System.Numerics.BitOperations.PopCount((uint)(x ^ y))).Sum();
        Check($"{pad.Id}: the Share button changes one bit of the HID report and changes it back", bits == 1 && Hex(rest) == Hex(back), $"rest {Hex(rest)}, pressed {Hex(pressed)}, back {Hex(back)}");
    }

    /// <summary>A raw frame built for the form the pad has on this backend
    /// (<see cref="HMProfile.FormOn"/>) reaches XInput, and so does one in
    /// the profile's own format, which a program that goes by
    /// <see cref="HMProfile.InputReportSize"/> builds.</summary>
    static void RawFrames(Pad pad, HMController c, uint slot)
    {
        var form = c.Profile.FormOn(c.Backend);
        var now = DeviceOrchestrator.DriverInputReport(form.Inner);
        byte[] whole = form.Inner.GetOrBuildReportBuilder().BuildReport(buttonMask: (uint)HMButton.X);
        byte[] frame = now.Id != 0 && whole.Length == now.Length && whole[0] == now.Id ? whole[1..] : whole;
        XINPUT_STATE last = default;
        bool ok = WaitUntil(() => { c.SubmitRawReport(frame); return XInputGetState(slot, out last) == 0 && last.Gamepad.wButtons == 0x4000; }, 3_000);
        Check($"{pad.Id}: a raw frame of the Bluetooth form with X pressed reads X in XInput", ok, $"{frame.Length} bytes, 0x{last.Gamepad.wButtons:X4}");
        byte[] mine = OwnFrame(c.Profile, HMButton.Y, HMHat.East);
        ok = WaitUntil(() => { c.SubmitRawReport(mine); return XInputGetState(slot, out last) == 0 && last.Gamepad.wButtons == 0x8008; }, 3_000);
        Check($"{pad.Id}: a raw frame in the profile's own format with Y and the D-pad right pressed reads both in XInput", ok && mine.Length != frame.Length,
              $"{mine.Length} bytes, 0x{last.Gamepad.wButtons:X4}");
    }

    /// <summary>XInput's power-off request, which a program sends a wireless
    /// pad: the virtual pad stays connected and goes on reporting. The
    /// request fails, XInput then drops the pad from its list in this program
    /// and finds it again on the next read, under the player number of the
    /// pad's light. Every program with XInput loaded, Explorer among them,
    /// sets that light, so the slot need not be the one from before.</summary>
    static void PowerOff(Pad pad, HMController c, uint slot, uint before)
    {
        uint code = XInputPowerOffController(slot);
        Thread.Sleep(1_500);
        var b = new HMGamepadState { Buttons = HMButton.B };
        XINPUT_STATE last = default;
        uint now = 4;
        bool ok = WaitUntil(() =>
        {
            c.SubmitState(in b);
            for (now = 0; now < 4; now++)
                if ((before & (1u << (int)now)) == 0 && XInputGetState(now, out last) == 0) return last.Gamepad.wButtons == 0x2000;
            return false;
        }, 3_000);
        Check($"{pad.Id}: asked to power off, the pad stays connected and goes on reporting", ok,
              $"XInputPowerOffController {code}, slot {slot} before, {(now < 4 ? now.ToString() : "none")} after, buttons 0x{last.Gamepad.wButtons:X4}");
    }

    /// <summary>After the dispose nothing of the device is left in the tree,
    /// and no HIDMaestro device sits there with a problem.</summary>
    static void Gone(string tag, string parent, string child)
    {
        bool gone = WaitUntil(() => !DeviceManager.InTree(parent) && (child.Length == 0 || !DeviceManager.InTree(child)), 5_000);
        var (present, status, problem) = DeviceOrchestrator.DevnodeStatus(parent);
        Check($"{tag}: after the dispose neither the device nor its HID device is in the tree", gone,
              $"device in tree {DeviceManager.InTree(parent)} (present {present}, status 0x{status:X8}, problem {problem}), HID device {(child.Length == 0 ? "none" : DeviceManager.InTree(child).ToString())}");
    }

    [DllImport("kernel32.dll", SetLastError = true)] static extern bool CancelIoEx(Microsoft.Win32.SafeHandles.SafeFileHandle handle, IntPtr overlapped);

    // Ordinal 103.
    [DllImport("xinput1_4.dll", EntryPoint = "#103")] static extern uint XInputPowerOffController(uint index);
    [DllImport("hid.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.U1)]
    static extern bool HidD_GetInputReport(Microsoft.Win32.SafeHandles.SafeFileHandle handle, byte[] report, int length);
}
