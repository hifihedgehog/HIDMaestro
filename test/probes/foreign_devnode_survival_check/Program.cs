// Issue #28 regression probe (v1.3.16).
//
// Verifies that an HM create and dispose cycle does NOT mutate two devices
// of other programs that share an enumerator with HIDMaestro's own.
//
// The probe:
//   1. Creates two foreign devnodes. Neither has an INF or a driver, so each
//      lands in the "no driver, but registered" state that's safe for a
//      unit-test fixture.
//      - ROOT\HIDClass\NNNN with HardwareID
//        "root\VID_1234&PID_BEAD&REV_0222": the enumerator and HardwareID
//        shape vJoy uses on the reporter's machine. A digitizer of
//        HIDMaestro's is under that enumerator, and so was every plain
//        device before 2.4.4.
//      - SWD\VID_054C&PID_0CE6\HM28OTHERPROGRAM, a software device under the
//        name the DualSense's parent has since 2.4.4, as another program
//        that makes virtual devices could have one.
//   2. Snapshots each foreign node's pre-state: HardwareID, FriendlyName,
//      DeviceDesc, BusReportedDeviceDesc, Device Parameters\ControllerIndex
//      (expected absent), ParentIdPrefix, and the device's
//      enumerated-interfaces list under
//      HKLM\SYSTEM\CurrentControlSet\Control\DeviceClasses.
//   3. Runs a full HM CreateController(dualsense) + Dispose cycle.
//      This fires every once-per-session sweep in DeviceOrchestrator
//      (CleanupGhostDevices, DisableGhostXusbInterfaces, StampBusType,
//      the SYSTEM-companion HM cleanup) plus the pre-UpdateDriver claim-walk
//      in DeviceNodeCreator, the ParentIdPrefix rival scan in DeviceManager
//      and the FinalizeNames pass in DeviceProperties. On UMDF2 the
//      DualSense's parent has to be under the second foreign device's
//      enumerator, or that device proves nothing.
//   4. Re-snapshots and asserts every field matches the pre-state:
//      - device still present (CM_Locate succeeds)
//      - HardwareID unchanged
//      - FriendlyName / DeviceDesc / BusReportedDeviceDesc unchanged
//      - no ControllerIndex value injected
//      - ParentIdPrefix unchanged
//      - interface keys still intact
//   5. Removes both devnodes and their records.
//
// Exit 0 on PASS, 1 on FAIL. Idempotent: leaves no devnode behind.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;
using HIDMaestro;
using HIDMaestro.Internal;

internal sealed class Program
{
    static int s_total = 0;
    static int s_failures = 0;

    static void Check(string name, bool cond, string detail = "")
    {
        s_total++;
        if (!cond) s_failures++;
        Console.WriteLine($"  [{(cond ? "PASS" : "FAIL")}] {name}{(detail.Length > 0 ? "  " + detail : "")}");
    }

    static readonly Guid HIDClassGuid =
        new Guid("745a17a0-74d3-11d0-b6fe-00a0c90f57da");

    const int DICD_GENERATE_ID = 0x00000001;
    const int SPDRP_HARDWAREID = 1;
    const int DIF_REGISTERDEVICE = 0x00000019;
    const int DIF_REMOVE = 0x00000005;

    [DllImport("SetupAPI.dll", SetLastError = true)]
    static extern IntPtr SetupDiCreateDeviceInfoList(ref Guid ClassGuid, IntPtr hwndParent);

    [DllImport("SetupAPI.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "SetupDiCreateDeviceInfoW")]
    static extern bool SetupDiCreateDeviceInfoW(IntPtr DeviceInfoSet, string DeviceName,
        ref Guid ClassGuid, string DeviceDescription, IntPtr hwndParent, int CreationFlags, IntPtr DeviceInfoData);

    [DllImport("SetupAPI.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "SetupDiSetDeviceRegistryPropertyW")]
    static extern bool SetupDiSetDeviceRegistryPropertyW(IntPtr DeviceInfoSet, IntPtr DeviceInfoData,
        int Property, byte[] PropertyBuffer, uint PropertyBufferSize);

    [DllImport("SetupAPI.dll", SetLastError = true)]
    static extern bool SetupDiCallClassInstaller(int InstallFunction, IntPtr DeviceInfoSet, IntPtr DeviceInfoData);

    [DllImport("SetupAPI.dll", SetLastError = true)]
    static extern bool SetupDiDestroyDeviceInfoList(IntPtr DeviceInfoSet);

    [DllImport("SetupAPI.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "SetupDiGetDeviceInstanceIdW")]
    static extern bool SetupDiGetDeviceInstanceIdW(IntPtr DeviceInfoSet, IntPtr DeviceInfoData,
        StringBuilder DeviceInstanceId, uint DeviceInstanceIdSize, out uint RequiredSize);

    [DllImport("SetupAPI.dll", SetLastError = true)]
    static extern IntPtr SetupDiCreateDeviceInfoList(IntPtr ClassGuid, IntPtr hwndParent);

    [DllImport("SetupAPI.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "SetupDiOpenDeviceInfoW")]
    static extern bool SetupDiOpenDeviceInfoW(IntPtr DeviceInfoSet, string DeviceInstanceId,
        IntPtr hwndParent, int OpenFlags, IntPtr DeviceInfoData);

    [DllImport("CfgMgr32.dll", CharSet = CharSet.Unicode)]
    static extern uint CM_Locate_DevNodeW(out uint pdnDevInst, string pDeviceID, uint ulFlags);

    /// <summary>A device of another program's, and how it goes again.</summary>
    record Foreign(string What, string InstanceId, string HardwareIdPart, Action Remove);

    record Snapshot(
        bool Present,
        string[]? HardwareID,
        string? FriendlyName,
        string? DeviceDesc,
        string? BusReportedDeviceDesc,
        int? ControllerIndex,
        string? ParentIdPrefix,
        string[] InterfaceSubkeys);

    static Snapshot Capture(string instId)
    {
        bool present = CM_Locate_DevNodeW(out _, instId, 0) == 0;
        string regPath = $@"SYSTEM\CurrentControlSet\Enum\{instId}";
        using var k = Registry.LocalMachine.OpenSubKey(regPath);
        string[]? hwIds = k?.GetValue("HardwareID") as string[];
        string? fn = k?.GetValue("FriendlyName") as string;
        string? dd = k?.GetValue("DeviceDesc") as string;
        string? brdd = k?.GetValue("BusReportedDeviceDesc") as string;
        string? prefix = k?.GetValue("ParentIdPrefix") as string;
        int? ci = null;
        using (var dp = Registry.LocalMachine.OpenSubKey(regPath + @"\Device Parameters"))
        {
            if (dp?.GetValue("ControllerIndex") is int v) ci = v;
        }

        // Capture the interface-class subkeys that reference this instance.
        // Encoding: instance ID with `\` replaced by `#` then prefixed with
        // `##?#`. We just look for any DeviceClasses key whose entries
        // mention the instance ID's last component.
        string instTail = instId.Replace('\\', '#');
        var classRoot = Registry.LocalMachine.OpenSubKey(
            @"SYSTEM\CurrentControlSet\Control\DeviceClasses");
        var matchingInterfaces = new System.Collections.Generic.List<string>();
        if (classRoot != null)
        {
            foreach (var guid in classRoot.GetSubKeyNames())
            {
                using var gk = classRoot.OpenSubKey(guid);
                if (gk == null) continue;
                foreach (var sub in gk.GetSubKeyNames())
                {
                    if (sub.IndexOf(instTail, StringComparison.OrdinalIgnoreCase) >= 0)
                        matchingInterfaces.Add($"{guid}/{sub}");
                }
            }
            classRoot.Dispose();
        }
        return new Snapshot(present, hwIds, fn, dd, brdd, ci, prefix, matchingInterfaces.ToArray());
    }

    /// <summary>A root device of vJoy's shape, under the enumerator a
    /// digitizer of HIDMaestro's has.</summary>
    static Foreign CreateForeignRoot()
    {
        var (dis, _, devInfoHandle, instId) = CreateForeignDummy();
        return new Foreign("root device", instId, "VID_1234&PID_BEAD", () => RemoveForeignDummy(dis, devInfoHandle));
    }

    /// <summary>A software device under <c>SWD\&lt;enumerator&gt;</c> with no
    /// HIDMaestro ID on it. hmswd.exe, a program of its own that the SDK
    /// carries, makes it and takes it out of the tree again, since a .NET
    /// program's own SwDeviceCreate fails with 0x8007007E
    /// (driver\hmswd\hmswd.c). Windows keeps the record of such a device,
    /// which goes last.</summary>
    static Foreign CreateForeignSoftware(string enumerator, string name, string hardwareId)
    {
        string helper = Path.Combine(Path.GetTempPath(), $"hm28-{Environment.ProcessId}-hmswd.exe");
        string resource = $"HIDMaestro.Native.{RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant()}.hmswd.exe";
        using (var from = typeof(HMContext).Assembly.GetManifestResourceStream(resource) ?? throw new InvalidOperationException($"the SDK carries no {resource}"))
        using (var to = File.Create(helper))
            from.CopyTo(to);
        string container = Guid.NewGuid().ToString("B");
        const string description = "Another program's software device (HM #28 regression probe)";
        string id = $@"SWD\{enumerator}\{name}";

        (int Exit, string Said) Run(params string[] arguments)
        {
            var psi = new ProcessStartInfo(helper) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (string argument in arguments) psi.ArgumentList.Add(argument);
            using var p = Process.Start(psi)!;
            var error = p.StandardError.ReadToEndAsync();
            string said = p.StandardOutput.ReadToEnd();
            p.WaitForExit();
            return (p.ExitCode, (said + error.GetAwaiter().GetResult()).ReplaceLineEndings(" "));
        }

        // The last argument is the class Windows gives a software device,
        // with which the device needs no driver.
        var made = Run("create", enumerator, name, container, hardwareId, "", description, "", "{62f9c741-b25a-46ce-b54c-9bccce08b6f2}");
        if (made.Exit != 0)
        {
            File.Delete(helper);
            throw new InvalidOperationException($"the software device {id} was not made: hmswd.exe exit {made.Exit}, {made.Said}");
        }
        return new Foreign("software device", id, hardwareId, () =>
        {
            var gone = Run("remove", enumerator, name, container, hardwareId, "", description);
            if (gone.Exit != 0) Console.WriteLine($"  [WARN] hmswd.exe remove: exit {gone.Exit}, {gone.Said}");
            File.Delete(helper);
            DeleteRecord(id);
        });
    }

    /// <summary>The present devices under an enumerator that carry
    /// HIDMaestro's hardware ID.</summary>
    static List<string> PresentOfOurs(string enumerator)
    {
        var ours = new List<string>();
        using var key = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Enum\{enumerator}");
        foreach (string name in key?.GetSubKeyNames() ?? Array.Empty<string>())
        {
            string id = $@"{enumerator}\{name}";
            using var device = key!.OpenSubKey(name);
            if (device?.GetValue("HardwareID") is string[] ids
                && ids.Contains(@"root\HIDMaestro", StringComparer.OrdinalIgnoreCase)
                && CM_Locate_DevNodeW(out _, id, 0) == 0)
                ours.Add(id);
        }
        return ours;
    }

    /// <summary>Takes the record of a device that has left the tree out of
    /// the registry, as Device Manager's uninstall does.</summary>
    static void DeleteRecord(string instanceId)
    {
        IntPtr dis = SetupDiCreateDeviceInfoList(IntPtr.Zero, IntPtr.Zero);
        if (dis == new IntPtr(-1)) return;
        byte[] devInfoBuf = new byte[32];
        BitConverter.GetBytes(IntPtr.Size == 8 ? 32 : 28).CopyTo(devInfoBuf, 0);
        var pin = GCHandle.Alloc(devInfoBuf, GCHandleType.Pinned);
        try
        {
            if (SetupDiOpenDeviceInfoW(dis, instanceId, IntPtr.Zero, 0, pin.AddrOfPinnedObject()))
                SetupDiCallClassInstaller(DIF_REMOVE, dis, pin.AddrOfPinnedObject());
        }
        finally
        {
            pin.Free();
            SetupDiDestroyDeviceInfoList(dis);
        }
    }

    static (IntPtr dis, byte[] devInfoBuf, GCHandle devInfoHandle, string instId) CreateForeignDummy()
    {
        Guid classGuid = HIDClassGuid;
        IntPtr dis = SetupDiCreateDeviceInfoList(ref classGuid, IntPtr.Zero);
        if (dis == new IntPtr(-1))
            throw new InvalidOperationException(
                $"SetupDiCreateDeviceInfoList failed: 0x{Marshal.GetLastWin32Error():X8}");

        byte[] devInfoBuf = new byte[32];
        int devInfoSize = IntPtr.Size == 8 ? 32 : 28;
        BitConverter.GetBytes(devInfoSize).CopyTo(devInfoBuf, 0);
        var devInfoHandle = GCHandle.Alloc(devInfoBuf, GCHandleType.Pinned);

        try
        {
            // Create the foreign devnode at ROOT\HIDClass\NNNN with a hwid that
            // looks like vJoy's. The "ForeignVJoyShim" device-description is a
            // marker so a human can spot it in joy.cpl / Device Manager if the
            // probe somehow exits early without cleanup.
            if (!SetupDiCreateDeviceInfoW(dis, "HIDClass", ref classGuid,
                    "ForeignVJoyShim (HM #28 regression probe)",
                    IntPtr.Zero, DICD_GENERATE_ID, devInfoHandle.AddrOfPinnedObject()))
                throw new InvalidOperationException(
                    $"SetupDiCreateDeviceInfoW failed: 0x{Marshal.GetLastWin32Error():X8}");

            // HardwareID multi-sz: vJoy-shape.
            string hwMulti = "root\\VID_1234&PID_BEAD&REV_0222\0\0";
            byte[] hwBytes = Encoding.Unicode.GetBytes(hwMulti);
            if (!SetupDiSetDeviceRegistryPropertyW(dis, devInfoHandle.AddrOfPinnedObject(),
                    SPDRP_HARDWAREID, hwBytes, (uint)hwBytes.Length))
                throw new InvalidOperationException(
                    $"SetupDiSetDeviceRegistryPropertyW failed: 0x{Marshal.GetLastWin32Error():X8}");

            // DIF_REGISTERDEVICE actually creates the PnP node.
            if (!SetupDiCallClassInstaller(DIF_REGISTERDEVICE, dis,
                    devInfoHandle.AddrOfPinnedObject()))
                throw new InvalidOperationException(
                    $"DIF_REGISTERDEVICE failed: 0x{Marshal.GetLastWin32Error():X8}");

            // Read back the generated instance ID.
            var sb = new StringBuilder(256);
            if (!SetupDiGetDeviceInstanceIdW(dis, devInfoHandle.AddrOfPinnedObject(),
                    sb, (uint)sb.Capacity, out _))
                throw new InvalidOperationException(
                    $"SetupDiGetDeviceInstanceIdW failed: 0x{Marshal.GetLastWin32Error():X8}");
            return (dis, devInfoBuf, devInfoHandle, sb.ToString());
        }
        catch
        {
            devInfoHandle.Free();
            SetupDiDestroyDeviceInfoList(dis);
            throw;
        }
    }

    static void RemoveForeignDummy(IntPtr dis, GCHandle devInfoHandle)
    {
        try { SetupDiCallClassInstaller(DIF_REMOVE, dis, devInfoHandle.AddrOfPinnedObject()); }
        catch { }
        try { devInfoHandle.Free(); } catch { }
        try { SetupDiDestroyDeviceInfoList(dis); } catch { }
    }

    public static int Main()
    {
        Console.WriteLine("=== Issue #28 foreign-devnode-survival probe ===\n");

        var foreign = new List<Foreign>();
        try
        {
            foreign.Add(CreateForeignRoot());
            foreign.Add(CreateForeignSoftware("VID_054C&PID_0CE6", "HM28OTHERPROGRAM", @"root\OTHERPROGRAM"));
            var before = new List<Snapshot>();
            foreach (var f in foreign)
            {
                Console.WriteLine($"Foreign {f.What} created at: {f.InstanceId}");
                var pre = Capture(f.InstanceId);
                before.Add(pre);
                Check($"Foreign {f.What} present pre-test", pre.Present);
                Check($"Foreign {f.What} HardwareID names {f.HardwareIdPart}",
                    pre.HardwareID != null && pre.HardwareID.Any(
                        s => s.Contains(f.HardwareIdPart, StringComparison.OrdinalIgnoreCase)));
                Check($"Foreign {f.What} has no ControllerIndex pre-test",
                    pre.ControllerIndex == null);
            }

            // Run a full HM controller setup + teardown cycle. Use a generic
            // profile so we hit every once-per-session sweep without the
            // Xbox-specific XUSB companion path.
            using (var ctx = new HMContext())
            {
                ctx.LoadDefaultProfiles();
                // Find a plain-HID profile (DualSense USB or similar). We don't
                // need anything specific: only the create/teardown sweeps
                // matter for issue #28.
                var profile = ctx.GetProfile("dualsense")
                           ?? ctx.GetProfile("xbox-360-wired")
                           ?? ctx.AllProfiles.FirstOrDefault(p => p.IsDeployable);
                if (profile == null)
                {
                    Console.WriteLine("[FAIL] no profile available for SetupController");
                    s_total++; s_failures++;
                }
                else
                {
                    using var ctrl = ctx.CreateController(profile);
                    // The create's sweeps run on either backend. On USB/IP
                    // the device is a USB device on HIDMaestro's host
                    // controller, and the ROOT sweeps the foreign node sits
                    // in front of run all the same.
                    var resolved = ctx.ResolveBackend(profile);
                    Check($"{profile.Id} runs on {ctrl.Backend}, the backend its create resolves to here", ctrl.Backend == resolved, $"resolves to {resolved}");
                    // A foreign device proves something only beside a device
                    // of ours under the same enumerator.
                    if (ctrl.Backend == HMBackend.Umdf2)
                    {
                        string enumerator = foreign[^1].InstanceId[..foreign[^1].InstanceId.LastIndexOf('\\')];
                        var ours = PresentOfOurs(enumerator);
                        Check($"{profile.Id}'s parent is beside the foreign software device, under {enumerator}", ours.Count == 1, string.Join(", ", ours));
                    }
                    System.Threading.Thread.Sleep(500);
                }
            }

            for (int i = 0; i < foreign.Count; i++)
            {
                string what = foreign[i].What;
                var pre = before[i];
                var post = Capture(foreign[i].InstanceId);
                Check($"Foreign {what} still present post-test", post.Present);
                Check($"Foreign {what} HardwareID unchanged",
                    pre.HardwareID != null && post.HardwareID != null
                    && pre.HardwareID.SequenceEqual(post.HardwareID),
                    $"pre={string.Join(',', pre.HardwareID ?? Array.Empty<string>())} post={string.Join(',', post.HardwareID ?? Array.Empty<string>())}");
                Check($"Foreign {what} FriendlyName unchanged",
                    pre.FriendlyName == post.FriendlyName,
                    $"pre='{pre.FriendlyName ?? "(null)"}' post='{post.FriendlyName ?? "(null)"}'");
                Check($"Foreign {what} DeviceDesc unchanged",
                    pre.DeviceDesc == post.DeviceDesc,
                    $"pre='{pre.DeviceDesc ?? "(null)"}' post='{post.DeviceDesc ?? "(null)"}'");
                Check($"Foreign {what} BusReportedDeviceDesc unchanged",
                    pre.BusReportedDeviceDesc == post.BusReportedDeviceDesc,
                    $"pre='{pre.BusReportedDeviceDesc ?? "(null)"}' post='{post.BusReportedDeviceDesc ?? "(null)"}'");
                Check($"Foreign {what} has no ControllerIndex post-test",
                    post.ControllerIndex == null,
                    post.ControllerIndex == null ? "" : $"injected ControllerIndex={post.ControllerIndex}");
                Check($"Foreign {what} ParentIdPrefix unchanged",
                    pre.ParentIdPrefix == post.ParentIdPrefix,
                    $"pre='{pre.ParentIdPrefix ?? "(null)"}' post='{post.ParentIdPrefix ?? "(null)"}'");
                Check($"Foreign {what} interface subkeys preserved",
                    pre.InterfaceSubkeys.SequenceEqual(post.InterfaceSubkeys),
                    $"pre={pre.InterfaceSubkeys.Length} post={post.InterfaceSubkeys.Length}");
            }
        }
        finally
        {
            foreach (var f in foreign)
            {
                f.Remove();
                if (CM_Locate_DevNodeW(out _, f.InstanceId, 1 /* CM_LOCATE_DEVNODE_PHANTOM */) == 0)
                    Console.WriteLine($"  [WARN] the probe's own {f.InstanceId} still has a record");
            }
        }

        Console.WriteLine($"\n=== {s_total - s_failures}/{s_total} {(s_failures == 0 ? "PASS" : "FAIL")} ===");
        return s_failures == 0 ? 0 : 1;
    }
}
