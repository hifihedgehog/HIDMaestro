using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.Win32;

namespace HIDMaestro.Internal;

/// <summary>
/// Per-controller setup orchestrator. Owns the full sequence of steps that
/// turns a profile into a live virtual HID device. Handles all three profile
/// paths: xinputhid companion-only, non-xinputhid Xbox (XUSB companion), and
/// plain HID.
/// </summary>
internal static partial class DeviceOrchestrator
{
    private const string REG_BASE = @"SOFTWARE\HIDMaestro";
    private static string RegPathForIndex(int index) =>
        $@"{REG_BASE}\Controller{index}";

    // SwD instance suffixes are the controller's DeviceIdentity token
    // (issue #60): the same (enumerator + suffix + ContainerId) tuple on
    // every life of one identity. From v1.1.30 to v1.7.3 the suffix was
    // unique per SwDeviceCreate call, because a DIF_REMOVE on a
    // SWDeviceLifetimeParentPresent device left the software device alive
    // and a create with the same tuple reconnected to that half-removed
    // shell. Teardown has gone through SwDeviceSetLifetime(Handle) +
    // SwDeviceClose since v1.1.31, which destroys the software device, and
    // a fixed tuple recreates cleanly after it: measured on 26200 as three
    // lives each of the gamepad companion (Service bound, HID child started)
    // and the XUSB companion (interface published), with the phantom record
    // retained and with it purged, and with a fast remove that returned
    // before the cascade finished. The one thing that does leave an empty
    // shell is an instance key that exists BEFORE SwDeviceCreate, which
    // nothing here does.

    // ════════════════════════════════════════════════════════════════════
    //  Diagnostic log, gated by env var HIDMAESTRO_DIAG=1. Appends to
    //  %TEMP%\HIDMaestro\teardown_diag.log through a UserLog, opened once
    //  as the user and kept open. Each LogDiag call, from any part of the
    //  SDK, writes one line with its time and thread id, whole and after
    //  every line another program wrote before it. Off by default, so a
    //  production run writes no file. Set the env var to reproduce a device
    //  left behind after teardown.
    // ════════════════════════════════════════════════════════════════════
    private static readonly bool s_diagEnabled =
        Environment.GetEnvironmentVariable("HIDMAESTRO_DIAG") == "1";
    private static readonly object s_diagLock = new();
    /// <summary>True when HIDMAESTRO_DIAG=1, so a caller can skip building
    /// a line nobody will read.</summary>
    internal static bool DiagEnabled => s_diagEnabled;
    private static UserLog? s_diagLog;

    /// <summary>Sees every diag line, whether or not HIDMAESTRO_DIAG is set.
    /// pnp_notify_check's offline part sets it to read the lines a removal
    /// writes. Null outside it.</summary>
    internal static Action<string>? DiagTap;

    // Set by CloseLogs: the diag and timing logs of this process drop every
    // line from then on.
    private static bool s_logsClosed;

    /// <summary>Closes this process's diag and timing logs and drops every
    /// later line. A removal of HIDMaestro calls it before it deletes
    /// %TEMP%\HIDMaestro, where both logs live. An open log keeps its deleted
    /// file pending and so the folder, and a line written after the delete
    /// makes both again: on 2026-10-26 the removal's own timing line put the
    /// folder back, and it reported the folder as left behind.</summary>
    internal static void CloseLogs()
    {
        Volatile.Write(ref s_logsClosed, true);
        lock (s_diagLock) { s_diagLog?.Dispose(); s_diagLog = null; }
        lock (s_timingLock) { s_timingLog?.Dispose(); s_timingLog = null; }
    }

    internal static void LogDiag(string message)
    {
        DiagTap?.Invoke(message);
        if (!s_diagEnabled) return;
        lock (s_diagLock)
        {
            if (Volatile.Read(ref s_logsClosed)) return;
            try
            {
                s_diagLog ??= new UserLog(Path.Combine(Path.GetTempPath(), "HIDMaestro", "teardown_diag.log"));
                s_diagLog.Write($"[{DateTime.Now:HH:mm:ss.fff}] tid={Environment.CurrentManagedThreadId.ToString().PadRight(3)} {message}\n");
            }
            catch { }
        }
    }

    // ════════════════════════════════════════════════════════════════════
    //  Timing instrumentation: gated by env var HIDMAESTRO_TIMING=1.
    //  When enabled, each SetupController step's duration is appended to
    //  %TEMP%\HIDMaestro\setup_timing.log through a UserLog, opened once as
    //  the user, so we can pin regressions across runs without polluting
    //  stdout. Zero-overhead when disabled.
    // ════════════════════════════════════════════════════════════════════
    private static readonly bool s_timingEnabled =
        Environment.GetEnvironmentVariable("HIDMAESTRO_TIMING") == "1";
    private static readonly object s_timingLock = new();
    private static UserLog? s_timingLog;

    private static void LogTiming(int ctrlIdx, string profileId, string step, long elapsedMs)
    {
        if (!s_timingEnabled) return;
        lock (s_timingLock)
        {
            if (Volatile.Read(ref s_logsClosed)) return;
            try
            {
                s_timingLog ??= new UserLog(Path.Combine(Path.GetTempPath(), "HIDMaestro", "setup_timing.log"));
                s_timingLog.Write(
                    $"[{DateTime.Now:HH:mm:ss.fff}] ctrl={ctrlIdx} profile={profileId,-24} step={step,-36} {elapsedMs,6}ms{Environment.NewLine}");
            }
            catch { }
        }
    }

    private readonly struct TimingScope : IDisposable
    {
        private readonly int _idx;
        private readonly string _profile;
        private readonly string _step;
        private readonly long _start;
        public TimingScope(int idx, string profile, string step)
        {
            _idx = idx; _profile = profile; _step = step;
            _start = s_timingEnabled ? Stopwatch.GetTimestamp() : 0L;
        }
        public void Dispose()
        {
            if (!s_timingEnabled) return;
            long ticks = Stopwatch.GetTimestamp() - _start;
            long ms = ticks * 1000L / Stopwatch.Frequency;
            LogTiming(_idx, _profile, _step, ms);
        }
    }

    // ════════════════════════════════════════════════════════════════════
    //  Per-controllerIndex teardown gate: defense-in-depth coordination
    //  between TeardownController and SetupController.
    //
    //  PadForge's swap path is:
    //      vc.Dispose()           // sync, blocks polling thread
    //      _ctx.CreateController()  // immediately after Dispose returns
    //
    //  PadForge's contract assumes Dispose returns ONLY after the prior
    //  device's full kernel cascade (xinputhid unbind, interface-class
    //  cleanup, ContainerID GC, slot release) is complete. The gate
    //  enforces that contract from BOTH sides:
    //
    //  Primary path: TeardownController calls WaitForDeviceRemoval
    //    (CM_Register_Notification → CM_NOTIFY_ACTION_DEVICEINSTANCEREMOVED).
    //    The notification fires only after the OS finalizes removal.
    //
    //  Defense-in-depth: a per-index ManualResetEventSlim. TeardownController
    //    Resets at entry and Sets at exit. SetupController Waits on it at
    //    entry. If the primary wait times out or returns early for any
    //    reason (kernel slow, xinputhid stuck, future regression), the
    //    new SetupController for the same index still blocks at the gate
    //    until the prior teardown's exit completes: preventing the
    //    "duplicate controller because the new bind pre-empted the old
    //    teardown" symptom.
    //
    //  Initial state of every gate is signaled (created lazily, fresh).
    //  Different controllerIndex values get separate gates: parallel
    //  teardown of unrelated controllers isn't serialized.
    // ════════════════════════════════════════════════════════════════════

    private static readonly Dictionary<int, ManualResetEventSlim> s_teardownGates = new();
    private static readonly object s_teardownGatesLock = new();

    private static ManualResetEventSlim GetTeardownGate(int controllerIndex)
    {
        lock (s_teardownGatesLock)
        {
            if (!s_teardownGates.TryGetValue(controllerIndex, out var ev))
            {
                // Created in signaled state: no teardown is in flight yet.
                ev = new ManualResetEventSlim(initialState: true);
                s_teardownGates[controllerIndex] = ev;
            }
            return ev;
        }
    }

    private static void BeginTeardownGate(int controllerIndex)
    {
        var ev = GetTeardownGate(controllerIndex);
        ev.Reset();
    }

    private static void EndTeardownGate(int controllerIndex)
    {
        ManualResetEventSlim? ev;
        lock (s_teardownGatesLock)
        {
            s_teardownGates.TryGetValue(controllerIndex, out ev);
        }
        ev?.Set();
    }

    /// <summary>Block until any in-flight TeardownController for this
    /// controllerIndex has fully completed. Called by SetupController at
    /// entry. Returns immediately if no teardown is in flight (gate already
    /// signaled). The caller-supplied timeout protects against a
    /// Reset-without-Set regression: beyond which we proceed regardless
    /// and trust the primary cascade-complete wait inside
    /// TeardownController.</summary>
    private static void WaitForPriorTeardown(int controllerIndex, int timeoutMs = 120_000)
    {
        ManualResetEventSlim? ev;
        lock (s_teardownGatesLock)
        {
            s_teardownGates.TryGetValue(controllerIndex, out ev);
        }
        ev?.Wait(TimeoutScale.Apply(timeoutMs));
    }

    // ════════════════════════════════════════════════════════════════════
    //  P/Invoke: CfgMgr32
    // ════════════════════════════════════════════════════════════════════

    [LibraryImport("CfgMgr32.dll", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial uint CM_Locate_DevNodeW(out uint pdnDevInst, string pDeviceID, uint ulFlags);

    [LibraryImport("CfgMgr32.dll", SetLastError = true)]
    private static partial uint CM_Set_DevNode_PropertyW(uint dnDevInst, ref DEVPROPKEY propertyKey, uint propertyType, byte[]? propertyBuffer, uint propertyBufferSize, uint ulFlags);

    [LibraryImport("CfgMgr32.dll", SetLastError = true)]
    private static partial uint CM_Get_Parent(out uint pdnDevInst, uint dnDevInst, uint ulFlags);

    [LibraryImport("CfgMgr32.dll")]
    private static partial uint CM_Get_DevNode_Status(out uint pulStatus, out uint pulProblemNumber, uint dnDevInst, uint ulFlags);

    [LibraryImport("CfgMgr32.dll")]
    private static partial uint CM_Disable_DevNode(uint dnDevInst, uint ulFlags);

    [StructLayout(LayoutKind.Sequential)]
    private struct DEVPROPKEY
    {
        public Guid fmtid;
        public uint pid;
    }

    private const uint CM_LOCATE_DEVNODE_PHANTOM = 0x00000001;
    private const uint DN_HAS_PROBLEM = 0x00000400;
    private const uint DN_STARTED = 0x00000008;
    private const uint DN_WILL_BE_REMOVED = 0x00040000;

    // ════════════════════════════════════════════════════════════════════
    //  Well-known GUIDs
    // ════════════════════════════════════════════════════════════════════

    private static readonly Guid XusbInterfaceGuid = new("EC87F1E3-C13B-4100-B5F7-8B84D54260CB");

    // ════════════════════════════════════════════════════════════════════
    //  Process helper (silent: no Console output)
    // ════════════════════════════════════════════════════════════════════

    /// <summary>Run a program from System32 by its file name. The full path
    /// keeps CreateProcess from finding a program of that name in the
    /// application's or the current directory first.</summary>
    private static (int exitCode, string output) RunProcess(string systemTool, string args, int timeoutMs = 30_000)
    {
        var psi = new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), systemTool), Arguments = args,
            UseShellExecute = false, RedirectStandardOutput = true,
            RedirectStandardError = true, CreateNoWindow = true
        };
        using var proc = Process.Start(psi)!;
        // See PnputilHelper.Run: sync ReadToEnd blocks past timeoutMs when the
        // child hangs. Async read + Kill-on-timeout makes the timeout real.
        var stdoutTask = proc.StandardOutput.ReadToEndAsync();
        var stderrTask = proc.StandardError.ReadToEndAsync();
        if (!proc.WaitForExit(TimeoutScale.Apply(timeoutMs)))
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            proc.WaitForExit(TimeoutScale.Apply(5_000));
        }
        // Bounded too: a process the tool started can hold the pipes.
        var (stdout, stderr) = PnputilHelper.Drain(stdoutTask, stderrTask);
        int exitCode;
        try { exitCode = proc.ExitCode; } catch { exitCode = -1; }
        return (exitCode, stdout + stderr);
    }

    // ════════════════════════════════════════════════════════════════════
    //  Cleanup-paths topology (v2.0.0)
    //
    //  Every sweep but one acts only on proof that a device's owner is gone
    //  (OwnerCensus). Reading order: triggered earliest first.
    //
    //   1. OwnerSweep.ReclaimDeadOwners
    //        Trigger:  HMContext.InstallDriver, and once per process ahead
    //                  of the first create (OwnerSweep.SessionSweepOnce)
    //        Scope:    devices and USB/IP imports of dead owners: a record
    //                  whose owner claim is gone, or a v1.12.0 device whose
    //                  owner pipe has closed. Ledger holds of dead pids.
    //        Cost:     one census when nothing is dead, no enumerator walk
    //
    //   2. OwnerSweep.RemoveOrphaned
    //        Trigger:  RemoveAllVirtualControllers() and (bool), which
    //                  PadForge calls in its launch sweep, at engine start
    //                  and from its ProcessExit handler
    //        Scope:    (1), the v1.11.0 GameInput tables no running program
    //                  uses, then the packages only when no device of any
    //                  program is left on the driver. A running program's
    //                  controllers, the caller's own included, stay.
    //
    //   2a. OwnerSweep.RemoveOwnDevicesAtExit
    //        Trigger:  ProcessExit, registered with the owner claim, once
    //                  the phantom cleanup and this process's creates in
    //                  flight are done (OwnerSweep.CreateGate)
    //        Scope:    the devices of this process's controllers that it
    //                  did not dispose. OwnerSweep.ExitWaitMs bounds the
    //                  waits for the cleanup and a create in flight: past
    //                  it nothing is removed and the record stays for the
    //                  next sweep. The removal itself runs to its end, each
    //                  RemoveDevice within its own bound
    //
    //   3. RemoveEverything
    //        Trigger:  RemoveAllVirtualControllers(HMCleanupScope.Everything, bool)
    //        Scope:    every HIDMaestro device, import and ledger entry on
    //                  the machine, whoever made it. The pre-2.0.0 sweep.
    //                  It holds OwnerSweep.CreateGate for writing, so it
    //                  never runs beside (5) or a create of this process
    //
    //   4. RemoveOrphanHidChildren (DeviceManager)
    //        Trigger:  each teardown, once after a batch, and after (1)
    //        Scope:    HID children whose parent devnode is gone
    //
    //   5. Phantom cleanup: RemoveAccumulatedHmPhantoms (DeviceManager),
    //      RemoveGhostXusbInterfaces and RemoveOwnedInterfaceEntries
    //      (phantomOnly)
    //        Trigger:  a background thread once per process, started by
    //                  (1) or (2), behind OwnerSweep.CreateGate so it never runs
    //                  during one of this process's creates. It keeps the
    //                  gate, and each phantom's identity claim, until
    //                  Windows no longer knows the id it uninstalled,
    //                  with half the exit's budget of waiting in all per
    //                  run (OwnerSweep.UninstallWait). At exit it starts
    //                  no further uninstall, and the exit handler joins it
    //                  within the exit's budget (OwnerSweep.JoinPhantomCleanup).
    //                  A later call starts none. The call that starts it
    //                  returns without waiting for it to end, and a create
    //                  of this process and (3) wait behind it: one pass
    //                  over the phantoms, their uninstalls, at most
    //                  UninstallWaitBudgetMs of waiting in all, for the
    //                  PnP lock before each uninstall and for Windows
    //                  after it, and two interface passes that wait for
    //                  the lock within the same budget. A first call
    //                  made while the process exits (ProcessExitSignal)
    //                  runs it on the calling thread instead. Under .NET a
    //                  program in which no code that refers to the SDK ran
    //                  or was compiled before exit began misses that
    //                  signal, and the thread ends with the process
    //                  (OwnerSweep.StartPhantomCleanupOnce)
    //        Scope:    HIDMaestro records of devnodes that are not
    //                  present, except one whose identity claim another
    //                  program holds or whose default identity's index a
    //                  v1.12.0 program's owner pipe holds, and their
    //                  interface registrations
    // ════════════════════════════════════════════════════════════════════

    // Issue #28 (v1.3.16): resolve a HID child's parent instance ID so the
    // parent's HardwareID can prove ownership. HID children themselves
    // carry HidClass-level hwids (`HID_DEVICE_SYSTEM_GAME`, etc.) and don't
    // record "HIDMaestro": checking IsHidMaestroOwned on the child
    // directly would always miss. Returns null on lookup failure.
    private static string? TryResolveHidChildParent(RegistryKey childEnumKey, string instName)
    {
        // childEnumKey was opened at SYSTEM\CurrentControlSet\Enum\HID\<sub>.
        // Reconstruct the HID child path and ask CfgMgr32 for its parent.
        string deviceName;
        try { deviceName = System.IO.Path.GetFileName(childEnumKey.Name) ?? string.Empty; }
        catch { return null; }
        if (string.IsNullOrEmpty(deviceName)) return null;
        return DeviceManager.GetRegistryParentId(
            @"SYSTEM\CurrentControlSet\Enum\HID", deviceName, instName);
    }

    /// <summary>Delete the XUSB and WinExInput interface registrations of
    /// HIDMaestro devnodes. Interface-class keys encode the devnode path with
    /// <c>#</c> in place of <c>\</c>. Issue #28 (v1.3.16): the exclusively-HM
    /// forms (ROOT#HIDMAESTRO*, SWD#HIDMAESTRO*, and the April 2026
    /// ROOT#HMCOMPANION) go without further proof. The shared forms
    /// (ROOT#VID_*, ROOT#HIDCLASS, ROOT#HID_IG_*, ROOT#XNACOMPOSITE,
    /// ROOT#SYSTEM#) need the owning devnode's HardwareID proof, or no
    /// devnode record at all: an entry whose instance key is gone describes
    /// no device, ours or anyone's. The prior `ROOT#SYSTEM#(N>=2)`
    /// heuristic tagged ViGEmBus / HidHide entries as ours, and the full
    /// cleanup used to delete every ROOT# entry of both classes
    /// (foundation-sunshine #1138). Any other form is not ours.</summary>
    /// <param name="phantomOnly">Leave the entries of present devnodes alone.
    /// A present HIDMaestro devnode is a running program's controller, or
    /// the reclaim has just removed it, so only the explicit uninstall-grade
    /// sweep passes false.</param>
    internal static void RemoveOwnedInterfaceEntries(bool phantomOnly, Func<DeviceManager.PnpLockHold?>? holdLock = null)
    {
        foreach (var guid in InterfaceClassGuids)
        {
            try
            {
                using var classKey = Registry.LocalMachine.OpenSubKey(
                    $@"SYSTEM\CurrentControlSet\Control\DeviceClasses\{guid}", writable: true);
                if (classKey == null) continue;
                foreach (var subName in classKey.GetSubKeyNames())
                {
                    if (!InterfaceEntryShape(subName, out string devPath, out bool exclusivelyOurs)) continue;
                    // A present devnode and an entry not shown to be ours are
                    // left without taking the lock, which is the safe side,
                    // so a call with nothing to delete waits for no other
                    // program.
                    if (phantomOnly && CM_Locate_DevNodeW(out _, devPath, 0) == 0)
                        continue;
                    if (!exclusivelyOurs && !SharedInterfaceEntryOurs(devPath)) continue;
                    // The presence check again and the delete under the PnP
                    // lock, so a create of this release cannot make the
                    // devnode present in between: its registration holds the
                    // same lock. A devnode whose lock did not come is left
                    // for the next run.
                    using var pnp = holdLock != null ? holdLock() : DeviceManager.HoldPnpLock();
                    if (pnp == null) continue;
                    if (phantomOnly && CM_Locate_DevNodeW(out _, devPath, 0) == 0)
                        continue;
                    try { classKey.DeleteSubKeyTree(subName); } catch { }
                }
            }
            catch { }
        }
    }

    /// <summary>The XUSB and WinExInput interface classes whose entries
    /// <see cref="RemoveOwnedInterfaceEntries"/> walks.</summary>
    internal static readonly string[] InterfaceClassGuids =
    {
        "{ec87f1e3-c13b-4100-b5f7-8b84d54260cb}",
        "{6c53d5fd-6480-440f-b618-476750c5e1a6}",
    };

    /// <summary>Whether an interface-class entry has one of the shapes
    /// <see cref="RemoveOwnedInterfaceEntries"/> considers, the devnode
    /// instance path the entry encodes, and whether the shape is
    /// HIDMaestro's alone (ROOT#HIDMAESTRO*, SWD#HIDMAESTRO*,
    /// ROOT#HMCOMPANION). The shared shapes (ROOT#VID_*, ROOT#HIDCLASS,
    /// ROOT#HID_IG_*, ROOT#XNACOMPOSITE, ROOT#SYSTEM#) still need
    /// <see cref="SharedInterfaceEntryOurs"/>.</summary>
    internal static bool InterfaceEntryShape(string subName, out string devPath, out bool exclusivelyOurs)
    {
        exclusivelyOurs =
            subName.Contains("ROOT#HIDMAESTRO", StringComparison.OrdinalIgnoreCase) ||
            subName.Contains("SWD#HIDMAESTRO", StringComparison.OrdinalIgnoreCase) ||
            subName.Contains("ROOT#HMCOMPANION", StringComparison.OrdinalIgnoreCase);
        bool sharedShape =
            subName.Contains("ROOT#VID_", StringComparison.OrdinalIgnoreCase) ||
            subName.Contains("ROOT#HIDCLASS", StringComparison.OrdinalIgnoreCase) ||
            subName.Contains("ROOT#HID_IG", StringComparison.OrdinalIgnoreCase) ||
            subName.Contains("ROOT#XNACOMPOSITE", StringComparison.OrdinalIgnoreCase) ||
            subName.Contains("ROOT#SYSTEM#", StringComparison.OrdinalIgnoreCase) ||
            BluetoothParentEntry(subName);
        // Decode the symbolic-link form back to a devnode instance path. The
        // leading `##?#` (or `\??\`) and trailing `#{guid}` are interface-link
        // encoding, and the middle is `Enumerator#Device#Instance`.
        devPath = subName;
        int guidStart = devPath.LastIndexOf("#{");
        if (guidStart > 0) devPath = devPath.Substring(0, guidStart);
        devPath = devPath.Replace("##?#", string.Empty);
        devPath = devPath.Replace('#', '\\');
        return exclusivelyOurs || sharedShape;
    }

    /// <summary>Issue #80: whether an interface entry encodes a ROOT or SWD
    /// devnode under a Bluetooth profile's parent enumerator
    /// (<see cref="PresentationPlan.IsBluetoothParent"/>), a shared shape.</summary>
    static bool BluetoothParentEntry(string subName)
    {
        foreach (string root in new[] { "ROOT#", "SWD#" })
        {
            int at = subName.IndexOf(root, StringComparison.OrdinalIgnoreCase);
            if (at < 0) continue;
            int start = at + root.Length;
            int end = subName.IndexOf('#', start);
            if (end > start && PresentationPlan.IsBluetoothParent(subName[start..end])) return true;
        }
        return false;
    }

    /// <summary>A shared-shape entry is HIDMaestro's when its devnode's
    /// record carries a HIDMaestro hardware ID, or when no record is left:
    /// an entry whose instance key is gone describes no device, ours or
    /// anyone's.</summary>
    internal static bool SharedInterfaceEntryOurs(string devPath)
    {
        bool recordExists;
        try
        {
            using var rec = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Enum\{devPath}");
            recordExists = rec != null;
        }
        catch { recordExists = true; }
        return !recordExists || DeviceManager.IsHidMaestroOwned(devPath);
    }

    /// <summary>The entries <see cref="RemoveOwnedInterfaceEntries"/> with
    /// phantomOnly false would delete, and the XUSB and WinExInput entries of
    /// HIDMaestro's HID devnodes that carry the xinputhid filter and are not
    /// present (<see cref="RemoveGhostXusbInterfaces"/>), as registry paths
    /// under HKLM. Reads only.</summary>
    internal static List<string> ListOwnedInterfaceEntries()
    {
        var list = new List<string>();
        var ghostDevPaths = new List<string>();
        foreach (var guid in InterfaceClassGuids)
        {
            string classPath = $@"SYSTEM\CurrentControlSet\Control\DeviceClasses\{guid}";
            try
            {
                using var classKey = Registry.LocalMachine.OpenSubKey(classPath);
                if (classKey == null) continue;
                foreach (var subName in classKey.GetSubKeyNames())
                {
                    if (InterfaceEntryShape(subName, out string devPath, out bool exclusivelyOurs))
                    {
                        if (exclusivelyOurs || SharedInterfaceEntryOurs(devPath)) list.Add($@"{classPath}\{subName}");
                        continue;
                    }
                    // RemoveGhostXusbInterfaces' test: a HID# entry whose
                    // devnode carries a HIDMaestro hardware ID and the
                    // xinputhid filter and is not present.
                    if (subName.Contains("ROOT#", StringComparison.OrdinalIgnoreCase)
                        || !subName.Contains("HID#", StringComparison.OrdinalIgnoreCase)
                        || !DeviceManager.IsHidMaestroOwned(devPath)
                        || CM_Locate_DevNodeW(out _, devPath, 0) == 0)
                        continue;
                    using var devKey = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Enum\{devPath}");
                    if (devKey?.GetValue("UpperFilters") is string[] filters
                        && filters.Any(f => f.Equals("xinputhid", StringComparison.OrdinalIgnoreCase)))
                        list.Add($@"{classPath}\{subName}");
                }
            }
            catch { }
        }
        return list;
    }

    // ════════════════════════════════════════════════════════════════════
    //  RemoveGhostXusbInterfaces
    // ════════════════════════════════════════════════════════════════════

    /// <summary>Disable HIDMaestro HID devnodes that carry the xinputhid
    /// filter and are no longer present, and delete their XUSB and
    /// WinExInput registrations, which otherwise keep an XInput slot
    /// occupied. Before v2.0.0 this also disabled present devnodes that had
    /// a problem or had not started yet, which is what another program's
    /// controller looks like in the middle of its create. A present
    /// devnode of a dead program is removed outright by the reclaim.
    ///
    /// <para>Each devnode's presence check, disable and registry cleanup
    /// run under the PnP lock, so a create of this release cannot make it
    /// present in between: its SwDeviceCreate holds the same lock. A
    /// devnode already present is left without the lock. The lock comes
    /// from <paramref name="holdLock"/> when given (the phantom cleanup's
    /// budgeted wait), and a devnode whose lock did not come is left for the
    /// next run.</para></summary>
    internal static void RemoveGhostXusbInterfaces(Func<DeviceManager.PnpLockHold?>? holdLock = null)
    {
        try
        {
            using var xusbKey = Registry.LocalMachine.OpenSubKey(
                @"SYSTEM\CurrentControlSet\Control\DeviceClasses\{ec87f1e3-c13b-4100-b5f7-8b84d54260cb}");
            if (xusbKey == null) return;

            foreach (var subName in xusbKey.GetSubKeyNames())
            {
                if (subName.Contains("ROOT#", StringComparison.OrdinalIgnoreCase)) continue;
                if (!subName.Contains("HID#", StringComparison.OrdinalIgnoreCase)) continue;

                string devPath = subName;
                int guidStart = devPath.LastIndexOf("#{");
                if (guidStart < 0) continue;
                devPath = devPath.Substring(0, guidStart);
                devPath = devPath.Replace("##?#", "");
                devPath = devPath.Replace('#', '\\');

                // Issue #28 (v1.3.16): the "UpperFilters contains xinputhid"
                // + phantom/problem/not-started criterion still matches
                // disconnected real Xbox 360 controllers (they carry the
                // same UpperFilter for the WGI vibration tripwire). Require
                // HardwareID proof that this is OUR devnode before
                // disabling it and deleting its DeviceClasses entries.
                if (!DeviceManager.IsHidMaestroOwned(devPath)) continue;

                bool hasXinputHid = false;
                try
                {
                    using var devKey = Registry.LocalMachine.OpenSubKey(
                        $@"SYSTEM\CurrentControlSet\Enum\{devPath}");
                    if (devKey == null) continue;
                    var upperFilters = devKey.GetValue("UpperFilters") as string[];
                    hasXinputHid = upperFilters != null && upperFilters.Any(
                        f => f.Equals("xinputhid", StringComparison.OrdinalIgnoreCase));
                }
                catch { continue; }
                if (!hasXinputHid) continue;

                // Present: a running program's device, never touched here,
                // and left without taking the lock. What looks absent is
                // looked at again under it.
                if (CM_Locate_DevNodeW(out _, devPath, 0) == 0) continue;
                using var pnp = holdLock != null ? holdLock() : DeviceManager.HoldPnpLock();
                if (pnp == null) continue;
                if (CM_Locate_DevNodeW(out _, devPath, 0) == 0) continue;
                if (CM_Locate_DevNodeW(out uint devInst, devPath, CM_LOCATE_DEVNODE_PHANTOM) != 0) continue;

                CM_Disable_DevNode(devInst, 0);

                // Clean XUSB DeviceClasses entry
                try
                {
                    string regPath = @"SYSTEM\CurrentControlSet\Control\DeviceClasses\{ec87f1e3-c13b-4100-b5f7-8b84d54260cb}";
                    using var classKey = Registry.LocalMachine.OpenSubKey(regPath, writable: true);
                    if (classKey != null)
                    {
                        try { classKey.DeleteSubKeyTree(subName); }
                        catch
                        {
                            try
                            {
                                string fullRegPath = $@"HKLM\{regPath}\{subName}";
                                RunProcess("reg.exe", $"delete \"{fullRegPath}\" /f", timeoutMs: 3000);
                            }
                            catch { }
                        }
                    }
                }
                catch { }

                // Clean WinExInput entry
                try
                {
                    string winExPath = @"SYSTEM\CurrentControlSet\Control\DeviceClasses\{6c53d5fd-6480-440f-b618-476750c5e1a6}";
                    using var winExKey = Registry.LocalMachine.OpenSubKey(winExPath, writable: true);
                    if (winExKey != null)
                    {
                        string devPathHash = devPath.Replace('\\', '#');
                        foreach (var weSub in winExKey.GetSubKeyNames())
                        {
                            if (weSub.Contains(devPathHash, StringComparison.OrdinalIgnoreCase))
                            {
                                try { winExKey.DeleteSubKeyTree(weSub); }
                                catch
                                {
                                    try
                                    {
                                        string fullRegPath = $@"HKLM\{winExPath}\{weSub}";
                                        RunProcess("reg.exe", $"delete \"{fullRegPath}\" /f", timeoutMs: 3000);
                                    }
                                    catch { }
                                }
                            }
                        }
                    }
                }
                catch { }
            }
        }
        catch { }
    }

    // ════════════════════════════════════════════════════════════════════
    //  EnsureGameInputService
    // ════════════════════════════════════════════════════════════════════

    // v1.3.0: per-process cache: GameInputSvc state is global to the OS,
    // not per-controller. Checking on every CreateController spawned sc.exe
    // 1–3 times (100–300 ms even when nothing changed). Once we've confirmed
    // the service is running in this process, subsequent calls are a no-op.
    private static volatile bool s_gameInputSvcRunning;

    internal static void EnsureGameInputService()
    {
        if (s_gameInputSvcRunning) return;
        try
        {
            // The state sc.exe query prints, read from the service control
            // manager, so no process that uses the SDK starts sc.exe for it.
            // That run took 290 to 790 ms on the bench machine on
            // 2026-10-24, and the query 0.2 to 3.3 ms. A service that does
            // not exist is left alone, as sc.exe config and start leave it.
            // Any other state, and a query that fails, takes the two sc.exe
            // steps as before.
            uint state = GameInputServiceState(out bool missing);
            if (state != SERVICE_RUNNING && !missing)
            {
                // The start type it had goes on record first, so a removal
                // can put it back (Uninstaller.ActGameInputService). A
                // record that cannot be written, as in a process that is
                // not elevated, leaves the two steps as they were.
                try { RecordGameInputStart(); } catch { }
                RunProcess("sc.exe", "config GameInputSvc start= auto");
                RunProcess("sc.exe", "start GameInputSvc");
            }
            s_gameInputSvcRunning = true;
        }
        catch { }
    }

    // winsvc.h of the 10.0.26100.0 SDK: SC_MANAGER_CONNECT, SERVICE_QUERY_STATUS,
    // SERVICE_RUNNING, SERVICE_CHANGE_CONFIG and SERVICE_NO_CHANGE. winerror.h:
    // ERROR_SERVICE_DOES_NOT_EXIST.
    private const uint SC_MANAGER_CONNECT = 0x0001, SERVICE_QUERY_STATUS = 0x0004, SERVICE_RUNNING = 0x00000004,
        SERVICE_CHANGE_CONFIG = 0x0002, SERVICE_NO_CHANGE = 0xFFFFFFFF;
    private const int ERROR_SERVICE_DOES_NOT_EXIST = 1060;

    /// <summary>GameInputSvc's dwCurrentState (QueryServiceStatus), or 0
    /// when it could not be read. <paramref name="missing"/> when OpenService
    /// failed with ERROR_SERVICE_DOES_NOT_EXIST. "To use OpenService, no
    /// privileges are required aside from SC_MANAGER_CONNECT" (Learn,
    /// OpenServiceW), and the handle QueryServiceStatus reads "must have the
    /// SERVICE_QUERY_STATUS access right" (Learn, QueryServiceStatus), which
    /// returns the same state as QueryServiceStatusEx, so it answers in a
    /// process that is not elevated, as sc.exe query does.</summary>
    private static uint GameInputServiceState(out bool missing)
    {
        missing = false;
        IntPtr scm = OpenSCManagerW(null, null, SC_MANAGER_CONNECT);
        if (scm == IntPtr.Zero) return 0;
        try
        {
            IntPtr svc = OpenServiceW(scm, "GameInputSvc", SERVICE_QUERY_STATUS);
            if (svc == IntPtr.Zero)
            {
                missing = Marshal.GetLastPInvokeError() == ERROR_SERVICE_DOES_NOT_EXIST;
                return 0;
            }
            try { return QueryServiceStatus(svc, out SERVICE_STATUS status) ? status.dwCurrentState : 0; }
            finally { CloseServiceHandle(svc); }
        }
        finally { CloseServiceHandle(scm); }
    }

    // winsvc.h:723, SERVICE_STATUS: seven DWORDs.
    [StructLayout(LayoutKind.Sequential)]
    private struct SERVICE_STATUS
    {
        public uint dwServiceType, dwCurrentState, dwControlsAccepted, dwWin32ExitCode,
            dwServiceSpecificExitCode, dwCheckPoint, dwWaitHint;
    }

    [LibraryImport("advapi32.dll", EntryPoint = "OpenSCManagerW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial IntPtr OpenSCManagerW(string? machineName, string? databaseName, uint desiredAccess);

    [LibraryImport("advapi32.dll", EntryPoint = "OpenServiceW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial IntPtr OpenServiceW(IntPtr scManager, string serviceName, uint desiredAccess);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool QueryServiceStatus(IntPtr service, out SERVICE_STATUS status);

    [LibraryImport("advapi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseServiceHandle(IntPtr handle);

    // winsvc.h:1041. SERVICE_NO_CHANGE and null leave a setting as it is.
    [LibraryImport("advapi32.dll", EntryPoint = "ChangeServiceConfigW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ChangeServiceConfigW(IntPtr service, uint serviceType, uint startType, uint errorControl,
        string? binaryPathName, string? loadOrderGroup, IntPtr tagId, string? dependencies,
        string? serviceStartName, string? password, string? displayName);

    /// <summary>The key that holds, as the DWORD <c>Start</c>, the start
    /// type GameInputSvc had before <see cref="EnsureGameInputService"/>
    /// last set it to start automatically. It sits beside
    /// HKLM\SOFTWARE\HIDMaestro, as the OEM override records do
    /// (docs/oem-name-override.md): a removal deletes that key, and keeps
    /// this one while the start type it holds was not put back, since it is
    /// that start type's only record.</summary>
    internal const string GameInputStartRoot = @"SOFTWARE\HIDMaestroGameInputSvc";
    private const string GameInputServiceKey = @"SYSTEM\CurrentControlSet\Services\GameInputSvc";

    // winnt.h of the 10.0.26100.0 SDK: SERVICE_AUTO_START, and
    // SERVICE_DISABLED, the last of the five start types from
    // SERVICE_BOOT_START, 0.
    internal const int ServiceAutoStart = 2;
    private const int ServiceDisabled = 4;

    /// <summary>GameInputSvc's start type, the Start value the service
    /// control manager writes for it, or null when it has none.</summary>
    internal static int? GameInputStart()
    {
        using var k = Registry.LocalMachine.OpenSubKey(GameInputServiceKey);
        return k?.GetValue("Start") is int start ? start : null;
    }

    /// <summary>Records GameInputSvc's start type before
    /// <see cref="EnsureGameInputService"/> sets it to start automatically.
    /// A service that already starts automatically leaves the record as it
    /// is, since its start type does not change. Any other start type
    /// replaces the record, so the record holds the type from before the
    /// latest change: a user who set the service back to manual or disabled
    /// after an earlier change gets that type back.</summary>
    private static void RecordGameInputStart()
    {
        if (GameInputStart() is not int start || start == ServiceAutoStart) return;
        using var k = Registry.LocalMachine.CreateSubKey(GameInputStartRoot);
        k.SetValue("Start", start, RegistryValueKind.DWord);
    }

    /// <summary>The recorded start type, while GameInputSvc still starts
    /// automatically as HIDMaestro set it. Null without a record of a start
    /// type other than automatic, and once the service's start type has
    /// changed since, which makes it someone else's, as a shared value
    /// another program changed is (RegistryLedger).</summary>
    internal static int? GameInputStartToPutBack()
    {
        int? recorded;
        using (var k = Registry.LocalMachine.OpenSubKey(GameInputStartRoot))
            recorded = k?.GetValue("Start") is int r && r is >= 0 and <= ServiceDisabled && r != ServiceAutoStart ? r : null;
        return recorded != null && GameInputStart() == ServiceAutoStart ? recorded : null;
    }

    /// <summary>Sets GameInputSvc's start type with ChangeServiceConfigW,
    /// as sc.exe config does, so the service control manager's database
    /// changes with the registry. Every other setting stays. The call has
    /// no part for the service's start triggers, which ChangeServiceConfig2
    /// sets, and a running service keeps running. 0, or the Win32
    /// error.</summary>
    internal static int SetGameInputStart(int startType)
    {
        IntPtr scm = OpenSCManagerW(null, null, SC_MANAGER_CONNECT);
        if (scm == IntPtr.Zero) return Marshal.GetLastPInvokeError();
        try
        {
            IntPtr svc = OpenServiceW(scm, "GameInputSvc", SERVICE_CHANGE_CONFIG);
            if (svc == IntPtr.Zero) return Marshal.GetLastPInvokeError();
            try
            {
                return ChangeServiceConfigW(svc, SERVICE_NO_CHANGE, (uint)startType, SERVICE_NO_CHANGE,
                    null, null, IntPtr.Zero, null, null, null, null) ? 0 : Marshal.GetLastPInvokeError();
            }
            finally { CloseServiceHandle(svc); }
        }
        finally { CloseServiceHandle(scm); }
    }

    /// <summary>T11: pre-warm hook called from HMContext's background ctor
    /// task, so the per-process cache is usually set before the first
    /// SetupController. It may run at the same time as SetupController's own
    /// <see cref="EnsureGameInputService"/>: each call opens its own service
    /// control manager handles, so both may query, and both run sc.exe config
    /// and start only when the service exists and is not running.</summary>
    internal static void PrewarmGameInputService() => EnsureGameInputService();

    // ════════════════════════════════════════════════════════════════════
    //  GameInput mapping
    // ════════════════════════════════════════════════════════════════════

    /// <summary>foundation-sunshine #1056 and #1138. A profile built in code
    /// with the descriptor shape the table was measured on holds the
    /// GameInput table while it lives (<see cref="GameInputMapping"/>,
    /// <see cref="RegistryLedger"/>). Every other profile gets none and
    /// reads through WGI as the real device does. A table an older build
    /// left under the identity goes first, or this virtual and any real pad
    /// of the same identity would read through it. GameInput keys a table by
    /// the HID device's VID and PID, so the identity is the PID the HID
    /// device reports (hidPid, else pid).</summary>
    internal static void ApplyGameInputMapping(int controllerIndex, ControllerProfile profile)
    {
        if (GameInputMapping.Applies(profile))
            RegistryLedger.ClaimGameInput(profile.VendorId, profile.HidProductId, controllerIndex);
        else
            RegistryLedger.RemoveLegacyTable(profile.VendorId, profile.HidProductId);
    }

    // ════════════════════════════════════════════════════════════════════
    //  WriteInstanceConfig
    // ════════════════════════════════════════════════════════════════════

    /// <summary>The controller's configuration, written anew on every
    /// create: the key is deleted first, so no value another profile wrote
    /// on this index survives. Then the identity entry, which names the
    /// index for the controller's token. Both come before the deploy gate
    /// and any PnP work.</summary>
    private static void WriteInstanceConfig(int controllerIndex, ControllerProfile profile, DeviceIdentity identity)
    {
        var plan = PresentationPlan.Of(profile);
        byte[] descriptor = profile.GetDescriptorBytes()!;
        var (_, inputReportLen, _) = DriverInputReport(profile);

        string instancePath = RegPathForIndex(controllerIndex);
        Registry.LocalMachine.DeleteSubKeyTree(instancePath, throwOnMissingSubKey: false);
        using var key = Registry.LocalMachine.CreateSubKey(instancePath);
        // The identity first: another program's sweep reads VendorId and
        // ProductId from a configuration a create may still be writing
        // (OwnerCensus.GameInputKeysInUse). ProductId, VersionNumber and
        // ProductString are the HID device's: the driver reports them in its
        // attributes and strings, and the sweep keys GameInput's tables by
        // that PID. They are the profile's hidPid, hidVersionNumber and
        // hidProductString where it gives them, else pid, versionNumber and
        // productString.
        key.SetValue("VendorId", (int)profile.VendorId, RegistryValueKind.DWord);
        key.SetValue("ProductId", (int)profile.HidProductId, RegistryValueKind.DWord);
        key.SetValue("FunctionMode", plan.FunctionMode, RegistryValueKind.DWord);
        // The XUSB companion's answers and its rumble gate, from the
        // profile's xinput block (XusbAnswers), for a profile that makes a
        // companion. The key was deleted above, so an index an Xbox 360
        // controller used never hands them to the next one.
        if (XusbAnswers.Compile(profile, controllerIndex) is { } answers)
        {
            key.SetValue("XusbAnswers", answers, RegistryValueKind.Binary);
            key.SetValue("XusbCompanion", 1, RegistryValueKind.DWord);
            // XInput reads this pad on its HID child, and a companion that
            // served XInput too would take a second slot.
            if (plan.WgiOnCompanion)
                key.SetValue("XusbAsyncHandlesOnly", 1, RegistryValueKind.DWord);
        }
        key.SetValue("ReportDescriptor", descriptor, RegistryValueKind.Binary);
        // v1.3.5: VersionNumber default 0x0100 (real Sony USB convention).
        // BT profiles that emulate a real Sony controller need 0 here so
        // Chromium's Dualshock4Controller::BusTypeFromVersionNumber routes
        // browser-driven vibration through SetVibrationBluetooth (Report
        // 0x11) instead of SetVibrationUsb (Report 0x05). Profiles can
        // override via the JSON `versionNumber` field.
        key.SetValue("VersionNumber", (int)(profile.HidVersionNumber ?? profile.VersionNumber ?? 0x0100),
                     RegistryValueKind.DWord);
        // v2.0.0: the answers to GET_FEATURE, compiled for this controller
        // (mechanism 4): the index and the serial the driver serves
        // patched in, CRCs final. A profile without answers writes the
        // header alone. The driver reads it only under the version
        // contract.
        key.SetValue("FeatureAnswers", FeatureAnswersBlob(profile, controllerIndex), RegistryValueKind.Binary);
        // v2.0.0: the input report IDs a polled GET_INPUT_REPORT answers:
        // the report IDs of a protocol host's layouts, so a reply the host
        // sends is never a polled report, as the Switch Pro's 0x21 never
        // was (driver.c:1856-1859 and 3603-3613 at 9bd6279). Empty for
        // every other profile, and the driver answers each input report's
        // ID with the latest report that went out under it.
        key.SetValue("CachedInputReportIds", CachedInputReportIds(profile), RegistryValueKind.Binary);
        // v2.0.0: the feature report whose answer is the device's state,
        // one plus its ID: the protocol host writes it on the data lane and
        // the driver answers GET_FEATURE from the latest (the DualShock 3's
        // report 0, which 9bd6279's driver derived itself under Ds3Sixaxis).
        if (LiveFeatureReportValue(profile) is { } live)
            key.SetValue("LiveFeatureReport", live, RegistryValueKind.DWord);
        // 2.1.0: whether a thread of this SDK waits on the delivery
        // acknowledgement's event (SharedMemoryIO.WaitInputDelivered): the
        // keyboard and mouse writer that delivers every report, and a
        // protocol host's reply wait. 0 lets the driver skip that SetEvent
        // on every delivered frame. It stores DeliveredSeqNo either way.
        key.SetValue("AckSignal", WaitsOnDelivery(profile) ? 1 : 0, RegistryValueKind.DWord);
        if ((profile.HidProductString ?? profile.ProductString) is { } productString)
            key.SetValue("ProductString", productString, RegistryValueKind.String);
        // 2.4.4: the string the HID device gives for its manufacturer, empty
        // for a device that has none and fails the request. Windows' own
        // drivers make the HID device of an Xbox 360 pad (xusb22) and of a
        // wired Xbox One or Series pad (its GIP driver, hidPid), and theirs
        // has none, whatever the pad's USB descriptor names. The driver
        // takes a missing value for an older SDK's controller and answers
        // with the product string, as every driver before did.
        bool windowsMakesTheHidDevice = plan.XusbCompanion || profile.HidPid != null;
        key.SetValue("ManufacturerString", windowsMakesTheHidDevice ? "" : profile.ManufacturerString ?? "", RegistryValueKind.String);
        // 2.4.4: the serial number the HID device gives, empty for a device
        // that has none and fails the request. The HID device Windows' own
        // drivers make has none either. Without the value the driver answers
        // HM-CTL- and the index, as every driver before did (DriverSerial).
        if (windowsMakesTheHidDevice)
            key.SetValue("SerialString", "", RegistryValueKind.String);
        else if (profile.SerialNumber is { } serialNumber)
            key.SetValue("SerialString", serialNumber.For(controllerIndex, controllerIndex), RegistryValueKind.String);
        // Both written or cleared every time, so an index another profile
        // used never keeps its report. The driver keeps its default length
        // for 0, and without InputReportId reads the ID from the descriptor
        // as it always has.
        key.SetValue("InputReportByteLength", inputReportLen, RegistryValueKind.DWord);
        if (InputReportIdValue(profile) is { } reportIdValue)
            key.SetValue("InputReportId", reportIdValue, RegistryValueKind.Binary);
        else
            key.DeleteValue("InputReportId", throwOnMissingValue: false);

        // The device node's name.
        string displayName = profile.DeviceDescription ?? profile.ProductString ?? "HIDMaestro Controller";
        key.SetValue("DeviceDescription", displayName, RegistryValueKind.String);

        // Joystick OEM display name (HKLM only), the profile's joystickName,
        // else the device node's name. HKCU Joystick\OEM\<VID&PID>
        // takes precedence over HKLM for joy.cpl, and Windows ships HKCU
        // preloaded for many common clone VID:PIDs, so HKCU is written only
        // through HMOemNameOverride. A create and its release change HKCU
        // only by deleting a per-user OEMName that is HIDMaestro's own name:
        // one the profile's replacesJoystickNames lists
        // (RegistryLedger.ClaimJoystickOem), and Windows' copy of the name
        // the ledger wrote, where the user's key held none before
        // (RegistryLedger.DropUserCopy). The
        // HKLM key is shared with every real device of the same identity
        // (foundation-sunshine #1138): the
        // ledger records it before the write and puts it back when the last
        // virtual holding it goes. OEMData and Axes belong to the device and
        // are no longer deleted. A keyboard, mouse or digitizer is no joystick
        // and gets no joy.cpl entry (issue #67). The key is the HID device's
        // VID and PID (hidPid, else pid), the one DirectInput and Game
        // Controllers read.
        if (!profile.IsNoJoystick)
            RegistryLedger.ClaimJoystickOem(profile.VendorId, profile.HidProductId, profile.JoystickName ?? displayName, controllerIndex,
                                            profile.ReplacesJoystickNames);

        WriteIdentityEntry(identity.Token, controllerIndex);
    }

    /// <summary>The machine steps a USB/IP create takes before its device
    /// exists, the ones <see cref="SetupController"/> takes for a UMDF2
    /// create in its steps 0 and 1: GameInputSvc started, which serves WGI
    /// and GameInput their controllers, the GameInput table of a profile
    /// built in code, and the joy.cpl name of the identity (the profile's
    /// joystickName, else its device node's name), which the ledger
    /// records first and puts back when the last virtual holding it goes. A
    /// keyboard, mouse or digitizer is no joystick and takes no joy.cpl name.
    /// Both are keyed by the HID device's VID and PID: Windows' own drivers
    /// make the HID device on this backend, and the profile's hidPid names
    /// the PID Windows' GIP driver gives a wired Xbox pad's, 02FF.
    /// <see cref="RegistryLedger.Release"/> of the index gives the holds
    /// back.</summary>
    internal static void PrepareUsbipController(int controllerIndex, ControllerProfile profile)
    {
        EnsureGameInputService();
        ApplyGameInputMapping(controllerIndex, profile);
        if (!profile.IsNoJoystick)
            RegistryLedger.ClaimJoystickOem(profile.VendorId, profile.HidProductId,
                profile.JoystickName ?? profile.DeviceDescription ?? profile.ProductString ?? "HIDMaestro Controller", controllerIndex,
                profile.ReplacesJoystickNames);
    }

    /// <summary>The device on the USB/IP root hub port with the profile's
    /// VID and PID, or the serial's name as soon as Windows has that one
    /// present, within 10 s (scaled) of <paramref name="sw"/>'s start. Null
    /// when neither appeared. Another device of that VID and PID can only be
    /// on the port while its own removal finishes, and then it carries its
    /// own serial. One of the same serial, the controller before this one
    /// under its key, is told apart by <paramref name="arrived"/>
    /// (<see cref="Usbip.UsbipEmulatedDevice.Arrived"/>). Before 2.4.4 it was
    /// not, and a create that followed a dispose while Windows was busy
    /// returned with the old device in the tree and the new one not started
    /// (S108, 2026-12-27).</summary>
    private static string? FindOnPort(string serialInstanceId, int vhciPort, Stopwatch sw, Func<bool> arrived)
    {
        int budget = TimeoutScale.Apply(10000);
        int vidPid = serialInstanceId.LastIndexOf('\\');
        string prefix = vidPid > 0 ? serialInstanceId[..(vidPid + 1)] : serialInstanceId;
        while (vhciPort >= 1 && sw.ElapsedMilliseconds < budget)
        {
            if (!arrived()) { Thread.Sleep(5); continue; }
            if (DeviceManager.IsPresent(serialInstanceId)) return serialInstanceId;
            if (Usbip.VhciClient.DeviceOnRootHubPort(vhciPort) is { } id && id.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return id;
            Thread.Sleep(25);
        }
        return null;
    }

    /// <summary>A derived USB/IP device's start wait, the UMDF2 create's
    /// step 4 for the USB device: the USB device appears on the host
    /// controller's port <paramref name="vhciPort"/>, its HID child appears
    /// under it, then starts, so a program that opens the HID interface as
    /// the create returns finds it. A failed start throws as the UMDF2
    /// create's does. A wait that runs out is logged and the create goes on,
    /// as there. The USB device is found by its port, since Windows names it
    /// by the port instead of <paramref name="serialInstanceId"/> where a
    /// usbflags key says to ignore its serial. Returns the instance id
    /// Windows gave it, <paramref name="serialInstanceId"/> when none was
    /// found in time.
    ///
    /// <para>A plain profile can take the record of a Bluetooth pad with the
    /// same VID, PID and serial, and the first start there is refused until
    /// the pad's xinputhid values are off it
    /// (<see cref="Usbip.UsbipEmulatedDevice"/>). So a start that failed
    /// while <paramref name="settling"/> answers true is no verdict here, as
    /// it is none in <see cref="AwaitUsbipBluetoothHidStart"/>. Before
    /// 2.4.4 this wait took it for one when its look fell between the
    /// refusal and the unplug, a millisecond or two apart (S113 on the
    /// Surface, 2026-12-27).</para>
    ///
    /// <para>Where a driver package binds the device as a composite, its HID
    /// collections sit under the HID interface's own node, and the package
    /// can put a node of its own beside it. The wait is for the HID
    /// interface's node then (<see cref="StartNodeOf"/>), whichever Windows
    /// lists first, and one that fails its start throws and names the
    /// package (<see cref="UsbipStartError"/>). Before that, a package's own
    /// node in first place hid the failure, and the create returned a device
    /// without a HID collection.</para></summary>
    internal static string AwaitUsbipStart(string serialInstanceId, int vhciPort, int controllerIndex, int hidCollections,
                                           Func<bool> arrived, Func<bool> settling)
    {
        var sw = Stopwatch.StartNew();
        string? onPort = FindOnPort(serialInstanceId, vhciPort, sw, arrived);
        string usbInstanceId = onPort ?? serialInstanceId;
        int left = (int)Math.Max(0, 10000 - sw.ElapsedMilliseconds / TimeoutScale.Factor);
        var child = WaitForHidChild(usbInstanceId, controllerIndex, timeoutMs: left, settling);
        if (child == StartWait.Failed) throw UsbipStartError(usbInstanceId, controllerIndex);
        string? childId = child == StartWait.Done ? StartNodeOf(usbInstanceId) : null;
        var started = childId != null
            ? WaitForNodeStarted(childId, usbInstanceId, controllerIndex, settling)
            : StartWait.TimedOut;
        if (started == StartWait.Failed) throw UsbipStartError(usbInstanceId, controllerIndex, childId);
        // A started devnode is not yet an interface a program can open:
        // Windows publishes a collection's HID interface a moment after its
        // devnode starts, and starts a descriptor's further collections one
        // by one (measured 2026-11-19: 3 to 12 of 223 creates returned
        // before it). A driver package that names the device's VID and PID
        // can also bind it as a composite, as Logitech's binds usbccgp to
        // its mice and keyboards, and the collections then sit under an
        // interface node (USB\...&MI_nn). So the wait goes on until every
        // collection the descriptor declares has started and published its
        // interface, wherever under the device it sits. One that runs out is
        // logged and the create goes on.
        int ready = -1;
        if (started == StartWait.Done)
        {
            ready = AwaitHidCollections(usbInstanceId, controllerIndex, hidCollections, 2000, nodeFailureThrows: false, settling);
            // The HID interface's node came after another node, and Windows
            // reports a problem on it: it gets the time the first node had.
            if (ready == 0 && StartNodeOf(usbInstanceId) is { } late && !late.Equals(childId, StringComparison.OrdinalIgnoreCase)
                && DevnodeStatus(late) is (true, var lateStatus, _) && (lateStatus & DN_HAS_PROBLEM) != 0)
            {
                childId = late;
                started = WaitForNodeStarted(late, usbInstanceId, controllerIndex, settling);
                if (started == StartWait.Failed) throw UsbipStartError(usbInstanceId, controllerIndex, late);
                if (started == StartWait.Done)
                    ready = AwaitHidCollections(usbInstanceId, controllerIndex, hidCollections, 2000, nodeFailureThrows: false, settling);
            }
        }
        LogDiag($"    usbip start wait {usbInstanceId} on port {vhciPort}{(onPort == null ? " (not found on the port)" : "")}: child {childId ?? "(none)"} {child}, start {started}" +
                $"{(ready < 0 ? "" : $", {ready} of {hidCollections} HID collections open")} in {sw.ElapsedMilliseconds}ms");
        return usbInstanceId;
    }

    /// <summary><see cref="WaitForDeviceStarted"/> with the derived wait's
    /// 10 s, for the child <see cref="StartNodeOf"/> gave. An interface node
    /// that still shows a problem then, with an install pending on the
    /// machine, is on a slow PC. It gets the registration gate's wait for the
    /// installs (<see cref="DeviceManager.InstallQueueWaitMs"/>) and 2 s
    /// more before its failure stands. A HID collection's failure stands at
    /// the 10 s, as it always has.</summary>
    private static StartWait WaitForNodeStarted(string childId, string usbInstanceId, int controllerIndex, Func<bool> settling)
    {
        var started = WaitForDeviceStarted(childId, usbInstanceId, controllerIndex, timeoutMs: 10000, settling);
        if (started != StartWait.Failed || IsHidCollection(childId) || !DeviceManager.InstallsPending()) return started;
        DeviceManager.InstallsSettle(TimeoutScale.Apply(DeviceManager.InstallQueueWaitMs));
        return WaitForDeviceStarted(childId, usbInstanceId, controllerIndex, timeoutMs: 2000, settling);
    }

    /// <summary>The start wait of a form that a profile which runs on UMDF2
    /// presents on USB/IP from authored descriptors, as a Joy-Con presents
    /// the Joy-Con Charging Grip: the USB device appears on the host
    /// controller's port, as <see cref="AwaitUsbipStart"/> finds it, and
    /// each of the <paramref name="hidCollections"/> HID collections its
    /// HID interfaces declare starts and publishes its interface, under the
    /// device itself or, on a device with more than one interface, under
    /// that interface's own node. A program that opens a HID interface as
    /// the create returns then finds it, as after the profile's UMDF2
    /// create. A failed start throws as the derived wait's does. A wait
    /// that runs out, in the derived wait's two 10 s budgets, is logged and
    /// the create goes on, as there. Returns the instance id Windows gave
    /// the device, <paramref name="serialInstanceId"/> when none was found
    /// in time.</summary>
    internal static string AwaitUsbipFormStart(string serialInstanceId, int vhciPort, int controllerIndex, int hidCollections, Func<bool> arrived)
    {
        var sw = Stopwatch.StartNew();
        string? onPort = FindOnPort(serialInstanceId, vhciPort, sw, arrived);
        string usbInstanceId = onPort ?? serialInstanceId;
        int left = (int)Math.Max(0, 20000 - sw.ElapsedMilliseconds / TimeoutScale.Factor);
        int ready = AwaitHidCollections(usbInstanceId, controllerIndex, hidCollections, left, nodeFailureThrows: true);
        LogDiag($"    usbip form start wait {usbInstanceId} on port {vhciPort}{(onPort == null ? " (not found on the port)" : "")}: " +
                $"{ready} of {hidCollections} HID collections open in {sw.ElapsedMilliseconds}ms");
        return usbInstanceId;
    }

    /// <summary>Waits until <paramref name="expected"/> HID collections
    /// under the USB device are open to a program
    /// (<see cref="OpenHidCollections"/>), waking on each HID interface
    /// Windows publishes and every 25 ms. A failed start throws, as
    /// <see cref="UsbipStartError"/> names it: a collection's, a HID
    /// interface node's, which <paramref name="settling"/> can hold off
    /// (<see cref="StartVerdict"/>), and, with
    /// <paramref name="nodeFailureThrows"/>, any interface node's and the
    /// device's own. Once they are open their first install is waited out
    /// (<see cref="AwaitCollectionInstalls"/>). Returns how many were open
    /// when the wait ended, fewer than <paramref name="expected"/> when
    /// <paramref name="timeoutMs"/>, scaled, ran out.</summary>
    private static int AwaitHidCollections(string usbInstanceId, int controllerIndex, int expected, int timeoutMs, bool nodeFailureThrows,
                                           Func<bool>? settling = null)
    {
        int open = 0;
        DeviceManager.WaitOnHidInterfaces(() =>
        {
            open = OpenHidCollections(usbInstanceId, controllerIndex, nodeFailureThrows, settling);
            if (open >= expected) return true;
            if (nodeFailureThrows && StartFailed(usbInstanceId, controllerIndex)) throw UsbipStartError(usbInstanceId, controllerIndex);
            return false;
        }, timeoutMs);
        return open >= expected ? AwaitCollectionInstalls(usbInstanceId, controllerIndex, expected, nodeFailureThrows) : open;
    }

    /// <summary>Waits out the first install of the HID collections under a
    /// device. Windows starts a HID collection raw and installs it
    /// afterward, and an install it could not finish before that start
    /// restarts the collection, so a collection a program opened goes away
    /// and comes back. It happens to the first game controller a Windows
    /// ever installs once that Windows carries hidgamepad.inf, an extension
    /// INF (driver version 10.0.26100.9549) that puts the hidgamepad filter
    /// on every HID game controller: the filter's service does not exist
    /// until that install creates it. Measured 2026-11-19 in Windows
    /// Sandbox on 26100.9711 with a DualSense profile as that first
    /// controller: sc qc hidgamepad answered 1060 before the create and the
    /// service after it, Windows logged the collection as requiring further
    /// installation, the create returned 339 ms after it began with the
    /// install pending, the collection stopped 25 ms later and a handle
    /// opened at the return answered 1167. Every later collection on that
    /// Windows was configured before its start and started once.
    ///
    /// <para>So the wait goes on until Windows has no device installation
    /// pending and <paramref name="expected"/> collections are open with an
    /// INF recorded, read between two looks at the install queue so no
    /// install ran across the read, the way WinUsbBinding's WaitInstalled
    /// reads a devnode's driver. A collection in the middle of that restart
    /// is not judged: nothing here throws while an install can still be at
    /// work.</para>
    ///
    /// <para>The queue is the machine's, and the install that holds it can
    /// be any device's, such as a controller Windows is installing for the
    /// first time. So with the queue busy the collections are taken once
    /// each one's loaded stack holds every filter its record names, on two
    /// looks in a row
    /// (<see cref="DeviceNodeCreator.LoadedStackHoldsRecordedFilters"/>):
    /// the install that restarts a started collection writes its filter
    /// first, so a record and a stack that agree have no restart to come.
    /// An install that adds no filter shows none of that, so a collection
    /// this wait saw without an INF is taken once it was down after its INF
    /// was recorded and is open again (<see cref="LookAtCollections"/>).
    /// Collections that stay installed and open for
    /// <see cref="InstalledHoldMs"/> are taken as they are in any case, for
    /// a stack that cannot be read. With the queue quiet for a second and
    /// a collection still not installed and open, no install is coming, and
    /// <see cref="OpenHidCollections"/> gives the verdict on what is there,
    /// a failed start thrown as before. The whole wait is the registration
    /// gate's (<see cref="DeviceManager.InstallQueueWaitMs"/>), and one that
    /// runs out ends the same way. Returns how many collections are
    /// open.</para></summary>
    private static int AwaitCollectionInstalls(string deviceInstanceId, int controllerIndex, int expected, bool nodeFailureThrows)
    {
        var sw = Stopwatch.StartNew();
        long until = Environment.TickCount64 + TimeoutScale.Apply(DeviceManager.InstallQueueWaitMs);
        int quietMs = TimeoutScale.Apply(1000), holdMs = TimeoutScale.Apply(InstalledHoldMs);
        long quietSince = -1, heldSince = -1;
        int loadedLooks = 0, last = int.MaxValue;
        var own = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        while (true)
        {
            // The first look, and every look at collections that are
            // installed, asks the queue without waiting. While one is still
            // to install, a look waits on the queue up to a quarter second.
            bool idle = DeviceManager.InstallsSettle(last >= expected ? 0 : (int)Math.Clamp(until - Environment.TickCount64, 0, 250));
            var (installed, _, loaded) = LookAtCollections(deviceInstanceId, own);
            last = installed;
            bool quiet = idle && !DeviceManager.InstallsPending();
            long now = Environment.TickCount64;
            if (installed >= expected)
            {
                if (heldSince < 0) heldSince = now;
                loadedLooks = loaded ? loadedLooks + 1 : 0;
                if (quiet || loadedLooks >= 2 || now - heldSince >= holdMs)
                {
                    if (sw.ElapsedMilliseconds >= 50 || !quiet)
                        LogDiag($"    {deviceInstanceId}: {sw.ElapsedMilliseconds}ms for Windows' device installs, {installed} of {expected} HID collections installed and open" +
                                $"{(quiet ? "" : loadedLooks >= 2 ? ", each with its filters loaded while another device's install is pending" : ", an install of another device still pending")}");
                    return installed;
                }
            }
            else
            {
                heldSince = -1;
                loadedLooks = 0;
                if (!quiet) quietSince = -1;
                else if (quietSince < 0) quietSince = now;
                else if (now - quietSince >= quietMs) break;
            }
            if (now >= until) break;
            Thread.Sleep(20);
        }
        int open = OpenHidCollections(deviceInstanceId, controllerIndex, nodeFailureThrows);
        LogDiag($"    {deviceInstanceId}: {sw.ElapsedMilliseconds}ms for Windows' device installs, ended with {open} of {expected} HID collections open" +
                $"{(DeviceManager.InstallsPending() ? " and an install pending" : "")}");
        return open;
    }

    /// <summary>How long a device's collections stay installed and open,
    /// with the machine's install queue busy and a stack that does not show
    /// its filters loaded, before a wait takes them as settled.</summary>
    private const int InstalledHoldMs = 3000;

    /// <summary>What one look found of a device's HID collections: how many
    /// are open to a program and installed (started, with the HID interface
    /// published and an INF recorded), how many a pending install can still
    /// restart, and whether no installed one has a restart to come.</summary>
    internal readonly record struct CollectionLook(int Installed, int Unsettled, bool Loaded);

    /// <summary>Looks at each HID collection under the device, where
    /// <see cref="OpenHidCollections"/> finds them. Throws nothing.
    ///
    /// <para>An install records its INF on a started collection, takes the
    /// collection down and starts it again. On 2026-12-27 a driver package
    /// with a co-installer had the INF recorded 0.15 s after its install
    /// began, the collection down for 3.4 s and back 0.5 s later, and the
    /// install over 0.05 s after that (setupapi.dev.log). So a collection
    /// without an INF, or down with one, is unsettled while an install is
    /// pending. One whose start failed is not: no restart is on its
    /// way.</para>
    ///
    /// <para><paramref name="own"/> keeps, across the looks of one wait, the
    /// collections seen started without an INF, whose install is still to
    /// come, and true once one was down with its INF recorded. One of them
    /// that is open again has had its restart, and so has one whose loaded
    /// stack holds a filter its record names. Without either, the restart is
    /// still to come and <see cref="CollectionLook.Loaded"/> is
    /// false.</para></summary>
    internal static CollectionLook LookAtCollections(string deviceInstanceId, Dictionary<string, bool> own)
    {
        int installed = 0, unsettled = 0;
        bool all = true;
        foreach (string child in ChildIdsOf(deviceInstanceId))
        {
            if (IsHidCollection(child)) { Look(child); continue; }
            foreach (string hid in ChildIdsOf(child))
                if (IsHidCollection(hid)) Look(hid);
        }
        return new(installed, unsettled, installed > 0 && all);

        void Look(string hid)
        {
            var (present, status, problem) = DevnodeStatus(hid);
            bool open = present && (status & DN_STARTED) != 0 && HidInterfacePresent(hid);
            bool recorded = InfOf(hid) != null;
            if (open && recorded)
            {
                installed++;
                var (loaded, filters) = LoadedFilters(hid);
                all &= loaded && (filters || !own.TryGetValue(hid, out bool restarted) || restarted);
                return;
            }
            if (present && (status & DN_HAS_PROBLEM) != 0 && IsFailedStart(problem)) return;
            unsettled++;
            if (recorded) { if (own.ContainsKey(hid)) own[hid] = true; }
            else if (present && (status & DN_STARTED) != 0) own[hid] = false;
        }
    }

    private static bool IsHidCollection(string id) => id.StartsWith(@"HID\", StringComparison.OrdinalIgnoreCase);

    /// <summary>A UMDF2 create's last step: waits out an install that can
    /// still restart one of the device's HID collections, so a program that
    /// opens a collection as the create returns keeps it. The create's
    /// start wait is for the first collection
    /// (<see cref="AwaitCollectionInstalls"/>). A driver package on the PC
    /// can name another one's hardware ID, and Windows then installs it each
    /// time the device is made, as Logitech's logitechble.inf does for the
    /// second collection of two of its mice.
    ///
    /// <para>With no install pending on the machine and an INF recorded on
    /// every collection it returns at once, without a wait. Windows makes the
    /// nodes of all collections together, then configures and starts them
    /// one by one, and an install is in its queue a moment after the start it
    /// follows. So a collection with no INF and no problem has its
    /// configuration or its install still to come. With an install pending,
    /// which can be any device's, or such a collection, it returns once no
    /// collection is unsettled (<see cref="LookAtCollections"/>):
    /// at once when the queue empties, and with the queue busy after two
    /// looks in a row at collections with no restart to come, or after
    /// <see cref="InstalledHoldMs"/>. A collection still unsettled a second
    /// after the queue emptied, and the end of the registration gate's wait
    /// (<see cref="DeviceManager.InstallQueueWaitMs"/>), end it too. It
    /// throws nothing.</para></summary>
    internal static void AwaitPendingRestarts(string deviceInstanceId)
    {
        if (!DeviceManager.InstallsPending() && !AnyToConfigure(deviceInstanceId)) return;
        var sw = Stopwatch.StartNew();
        long until = Environment.TickCount64 + TimeoutScale.Apply(DeviceManager.InstallQueueWaitMs);
        int quietMs = TimeoutScale.Apply(1000), holdMs = TimeoutScale.Apply(InstalledHoldMs);
        long quietSince = -1, heldSince = -1;
        int loadedLooks = 0;
        var own = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        CollectionLook look;
        while (true)
        {
            bool idle = DeviceManager.InstallsSettle(20);
            look = LookAtCollections(deviceInstanceId, own);
            bool quiet = idle && !DeviceManager.InstallsPending();
            long now = Environment.TickCount64;
            if (look.Unsettled == 0)
            {
                if (heldSince < 0) heldSince = now;
                loadedLooks = look.Loaded ? loadedLooks + 1 : 0;
                if (quiet || loadedLooks >= 2 || now - heldSince >= holdMs) break;
            }
            else
            {
                heldSince = -1;
                loadedLooks = 0;
                if (!quiet) quietSince = -1;
                else if (quietSince < 0) quietSince = now;
                else if (now - quietSince >= quietMs) break;
            }
            if (now >= until) break;
            if (idle) Thread.Sleep(20);
        }
        LogDiag($"    {deviceInstanceId}: {sw.ElapsedMilliseconds}ms for an install that could restart a HID collection, ended with {look.Installed} installed and open, {look.Unsettled} not" +
                $"{(DeviceManager.InstallsPending() ? ", and an install pending" : "")}");
    }

    /// <summary>Whether a HID collection of the device has no INF recorded
    /// and no problem.</summary>
    private static bool AnyToConfigure(string deviceInstanceId)
    {
        foreach (string child in ChildIdsOf(deviceInstanceId))
            if (IsHidCollection(child) && InfOf(child) == null && DevnodeStatus(child) is (true, var status, _) && (status & DN_HAS_PROBLEM) == 0)
                return true;
        return false;
    }

    /// <summary>How many HID collections under the USB device a program can
    /// open now: started, with the HID interface published. They sit
    /// directly under a device HidUsb binds, and under an interface node
    /// (<c>USB\...&amp;MI_nn</c>) of a composite. A collection whose start
    /// failed throws, naming the device, and so does the failed node of a
    /// HID interface (<see cref="IsHidInterfaceNode"/>), which is the
    /// device's own. With <paramref name="nodeFailureThrows"/> any failed
    /// node does: a form's interface nodes are its HID interfaces, where a
    /// node another driver package adds beside a derived device's HID
    /// interface is not this create's.</summary>
    private static int OpenHidCollections(string usbInstanceId, int controllerIndex, bool nodeFailureThrows, Func<bool>? settling = null)
    {
        int open = 0;
        foreach (string child in ChildIdsOf(usbInstanceId))
        {
            if (IsHidCollection(child)) { if (HidCollectionOpen(child, usbInstanceId, controllerIndex, settling)) open++; continue; }
            if ((nodeFailureThrows || (IsHidInterfaceNode(child) && !DeviceManager.InstallsPending()))
                && StartVerdict(child, controllerIndex, settling))
                throw UsbipStartError(usbInstanceId, controllerIndex, child);
            foreach (string hid in ChildIdsOf(child))
                if (IsHidCollection(hid) && HidCollectionOpen(hid, usbInstanceId, controllerIndex, settling)) open++;
        }
        return open;
    }

    private static bool HidCollectionOpen(string hid, string usbInstanceId, int controllerIndex, Func<bool>? settling)
    {
        var (present, status, _) = DevnodeStatus(hid);
        if (present && (status & DN_STARTED) != 0) return HidInterfacePresent(hid);
        if (StartVerdict(hid, controllerIndex, settling)) throw UsbipStartError(usbInstanceId, controllerIndex, hid);
        return false;
    }

    /// <summary>The child of a USB device whose start is the device's: a HID
    /// collection, or the node of its HID interface where the device is
    /// bound as a composite. The first child when neither is there yet, null
    /// when there is none.</summary>
    internal static string? StartNodeOf(string usbInstanceId)
    {
        if (HidChildOf(usbInstanceId) is not { } first) return null;
        if (IsHidCollection(first) || IsHidInterfaceNode(first)) return first;
        foreach (string child in ChildIdsOf(usbInstanceId))
            if (IsHidCollection(child) || IsHidInterfaceNode(child)) return child;
        return first;
    }

    /// <summary>What a USB/IP device's failed start throws:
    /// <see cref="StartError"/>'s exception, and where a driver package that
    /// is not Windows' own binds the device or the failed node, that package
    /// and what the user can do about it.</summary>
    internal static Exception UsbipStartError(string usbInstanceId, int controllerIndex, string? childId = null)
    {
        Exception error = StartError(usbInstanceId, controllerIndex, childId);
        if (error is HMDriverVersionException) return error;
        foreach (string? node in new[] { childId, usbInstanceId })
        {
            if (node == null || InfOf(node) is not { } inf || WinUsbBinding.IsInboxOrNone(inf)) continue;
            string? provider = DriverProviderOf(node);
            if (string.Equals(provider, WinUsbBinding.Provider, StringComparison.OrdinalIgnoreCase)) continue;
            string maker = string.IsNullOrEmpty(provider) ? "" : $" from {provider}";
            return new InvalidOperationException(
                $"{error.Message} The driver package {inf}{maker} on this PC runs {node} in place of the driver Windows has for it. " +
                "Update or uninstall the program that installed that package, then create the controller again.");
        }
        return error;
    }

    /// <summary>The children a devnode has in the device tree. This and the
    /// five below are fields, so a check gives the waits a device of its
    /// own.</summary>
    internal static Func<string, List<string>> ChildIdsOf = DeviceManager.GetChildIds;

    /// <summary>Whether a HID collection's interface is published.</summary>
    internal static Func<string, bool> HidInterfacePresent = id => Usbip.VhciClient.HasPresentInterface(id, DeviceManager.HidInterfaceClass);

    /// <summary>The INF recorded on a devnode, or null.</summary>
    internal static Func<string, string?> InfOf = DeviceNodeCreator.PublishedInfOf;

    /// <summary>The provider of the driver package on a devnode, or
    /// null.</summary>
    internal static Func<string, string?> DriverProviderOf = DeviceProperties.DriverProviderOf;

    /// <summary>Whether a devnode's loaded stack holds every filter its
    /// record names, and whether it names one.</summary>
    internal static Func<string, (bool Loaded, bool Names)> LoadedFilters = DeviceNodeCreator.LoadedFilters;

    /// <summary>Whether a devnode is the HID interface of a USB device
    /// bound as a composite: Windows names an interface's node by its number
    /// (<c>&amp;MI_nn</c>) and gives it the compatible ID of its class
    /// (Microsoft Learn, "Standard USB identifiers"). A node without either
    /// is not judged as the device's own.</summary>
    internal static Func<string, bool> IsHidInterfaceNode = id =>
        id.Contains("&MI_", StringComparison.OrdinalIgnoreCase) && WinUsbBinding.HasCompatibleId(id, @"USB\Class_03");

    /// <summary>The GIP function's start wait, the UMDF2 create's xinputhid
    /// wait for the USB device: Windows' GIP driver takes the Hello, the
    /// metadata and Start, and makes the device's XInput child, whose HID
    /// child xinputhid binds and starts. Then XInput lists one slot more
    /// than <paramref name="slotsBefore"/>, read before the attach, within
    /// the UMDF2 create's slot budget. A failed
    /// start throws as the UMDF2 create's does. A wait that runs out is
    /// logged and the create goes on, as there: the controller still reaches
    /// XInput on a consumer's next poll. A device that still has a problem
    /// code when the wait ends, with no install pending on the machine,
    /// fails the create: no INF bound to its
    /// hardware IDs or its compatible ID <paramref name="compatibleId"/>
    /// (problem code 28, CM_PROB_FAILED_INSTALL), or its driver did not
    /// start, and either way it has no XInput slot. A device that bound
    /// and made no HID child in time is logged and the create goes on, as
    /// the derived device's wait does. The device is found on its port as
    /// <see cref="FindOnPort"/> finds it. Returns the instance id
    /// Windows gave it, <paramref name="serialInstanceId"/> when none was
    /// found in time.</summary>
    internal static string AwaitUsbipGipStart(string serialInstanceId, int vhciPort, int controllerIndex, int slotsBefore, Func<bool> arrived,
                                              string? compatibleId = null)
    {
        var sw = Stopwatch.StartNew();
        string usbInstanceId = FindOnPort(serialInstanceId, vhciPort, sw, arrived) ?? serialInstanceId;
        string? child = null, hid = null;
        int budget = TimeoutScale.Apply(15000);
        while (sw.ElapsedMilliseconds < budget)
        {
            child ??= HidChildOf(usbInstanceId);
            if (child != null && (hid = HidChildOf(child)) != null) break;
            if (StartFailed(usbInstanceId, controllerIndex)) throw StartError(usbInstanceId, controllerIndex, child);
            Thread.Sleep(25);
        }
        // An install still pending, of this device or another, leaves the
        // verdict open: the create goes on, as a wait that runs out does.
        if (hid == null && StartFailed(usbInstanceId, controllerIndex, final: true) && !DeviceManager.InstallsPending())
        {
            var (_, _, problem) = DevnodeStatus(usbInstanceId);
            if (problem == CM_PROB_FAILED_INSTALL)
                throw new InvalidOperationException(
                    $"The GIP device {usbInstanceId} has no driver: problem code 28 (CM_PROB_FAILED_INSTALL). No INF on this machine " +
                    $"binds its hardware IDs or its compatible ID USB\\MS_COMP_{compatibleId ?? "(none)"}, so Windows' GIP driver did not start it " +
                    "and it has no XInput slot. The create removed it.");
            throw StartError(usbInstanceId, controllerIndex, child);
        }
        var started = hid != null ? WaitForDeviceStarted(hid, child!, controllerIndex, timeoutMs: 10000) : StartWait.TimedOut;
        if (started == StartWait.Failed) throw StartError(usbInstanceId, controllerIndex, hid);
        // The HID child's first install, as the derived device's wait.
        if (started == StartWait.Done) AwaitCollectionInstalls(usbInstanceId, controllerIndex, 1, nodeFailureThrows: false);
        long hidMs = sw.ElapsedMilliseconds;
        int slotsAfter = slotsBefore;
        // Four slots taken leave none for this pad, as the UMDF2 wait reads
        // them (xinputFull).
        if (started == StartWait.Done && slotsBefore < 4)
        {
            var slotClock = Stopwatch.StartNew();
            int slotBudget = TimeoutScale.Apply(500);
            while (slotClock.ElapsedMilliseconds < slotBudget)
            {
                slotsAfter = CountConnectedXInputSlots();
                if (slotsAfter > slotsBefore) break;
                Thread.Sleep(10);
            }
        }
        LogDiag($"    usbip gip start wait {usbInstanceId} on port {vhciPort}: child {child ?? "(none)"}, HID {hid ?? "(none)"} {started} at {hidMs}ms, XInput slots {slotsBefore} to {slotsAfter} in {sw.ElapsedMilliseconds}ms");
        return usbInstanceId;
    }

    /// <summary>The start wait of a Bluetooth pad's HID form, the UMDF2
    /// create's xinputhid wait for the USB device: HidUsb starts the device
    /// with xinputhid on its transport node, xinputhid names the pad's game
    /// controller collection with <c>&amp;IG_</c> and publishes the XUSB
    /// interface on it, and XInput lists one slot more than
    /// <paramref name="slotsBefore"/>, read before the attach. A record's
    /// first start under the profile is refused and the device plugged in
    /// again once the xinputhid values are on its record
    /// (<see cref="Usbip.UsbipEmulatedDevice"/>), so while
    /// <paramref name="settling"/> answers true a failed start is no
    /// verdict. A failed start outside that throws as the UMDF2 create's
    /// does, and a wait that runs out is logged and the create goes on, as
    /// there. The device is found on its port as
    /// <see cref="FindOnPort"/> finds it. Returns the instance id Windows
    /// gave it, <paramref name="serialInstanceId"/> when none was found in
    /// time.
    ///
    /// <para>The pad collection's first install is waited out, as
    /// <see cref="AwaitCollectionInstalls"/> waits one out, and it costs
    /// this pad more than a restart. The first game controller a Windows
    /// ever installs is restarted by that install, and this pad's
    /// collection comes back from the restart without xinputhid's name and
    /// XUSB interface. The pad then sits in no XInput slot until the device
    /// is plugged in again, when the collection is installed already and
    /// starts once. Measured 2026-11-19 in Windows Sandbox on 26100.9711, a
    /// Windows that never had a game controller:
    /// HID\VID_045E&amp;PID_0B13&amp;IG_00 configured,
    /// HID\VID_045E&amp;PID_0B13 started 130 ms later, XInputGetState 1167
    /// from then on, and the next create's plug-in gave the pad its slot.
    /// So the wait reads what the installs left
    /// (<see cref="SettledXinputCollection"/>) and plugs the device in again
    /// through <paramref name="replug"/> when the collection lost the
    /// name.</para></summary>
    internal static string AwaitUsbipBluetoothHidStart(string serialInstanceId, int vhciPort, int controllerIndex, int slotsBefore,
                                                       int hidCollections, Func<bool> arrived, Func<bool> settling, Func<bool> replug)
    {
        var sw = Stopwatch.StartNew();
        string usbInstanceId = FindOnPort(serialInstanceId, vhciPort, sw, arrived) ?? serialInstanceId;
        string? pad = null;
        int budget = TimeoutScale.Apply(20000);
        while (sw.ElapsedMilliseconds < budget)
        {
            pad = XinputCollectionOf(usbInstanceId);
            if (pad != null) break;
            if (StartVerdict(usbInstanceId, controllerIndex, settling)) throw StartError(usbInstanceId, controllerIndex);
            Thread.Sleep(25);
        }
        if (pad == null && StartVerdict(usbInstanceId, controllerIndex, settling, final: true) && !DeviceManager.InstallsPending())
            throw StartError(usbInstanceId, controllerIndex);
        var started = pad != null ? WaitForDeviceStarted(pad, usbInstanceId, controllerIndex, timeoutMs: 10000, settling) : StartWait.TimedOut;
        if (started == StartWait.Failed) throw StartError(usbInstanceId, controllerIndex, pad);
        int replugs = 0;
        var left = CollectionInstall.Kept;
        while (started == StartWait.Done)
        {
            (left, string? settled) = SettledXinputCollection(usbInstanceId);
            if (left == CollectionInstall.Kept) { pad = settled; break; }
            if (left == CollectionInstall.Unsettled || replugs >= 2 || !replug()) { started = StartWait.TimedOut; break; }
            replugs++;
            pad = null;
            var again = Stopwatch.StartNew();
            while (again.ElapsedMilliseconds < budget && (pad = XinputCollectionOf(usbInstanceId)) == null) Thread.Sleep(25);
            started = pad != null ? WaitForDeviceStarted(pad, usbInstanceId, controllerIndex, timeoutMs: 10000, settling) : StartWait.TimedOut;
            if (started == StartWait.Failed) throw StartError(usbInstanceId, controllerIndex, pad);
        }
        long padMs = sw.ElapsedMilliseconds;
        // The descriptor's other collections settle too, each started with
        // its interface published or failed. A failed one is no verdict on
        // the pad: Windows starts the game controller collection through
        // xinputhid, and what it does with a collection beside it, a pad's
        // keyboard collection, is the same on the pad itself.
        int ready = -1, failed = 0;
        if (started == StartWait.Done)
        {
            var settle = Stopwatch.StartNew();
            int settleBudget = TimeoutScale.Apply(2000);
            while (true)
            {
                ready = 0; failed = 0;
                foreach (string child in DeviceManager.GetChildIds(usbInstanceId))
                {
                    if (!child.StartsWith(@"HID\", StringComparison.OrdinalIgnoreCase)) continue;
                    var (present, status, _) = DevnodeStatus(child);
                    if (present && (status & DN_STARTED) != 0)
                    {
                        if (Usbip.VhciClient.HasPresentInterface(child, DeviceManager.HidInterfaceClass)) ready++;
                    }
                    else if (StartFailed(child, controllerIndex)) failed++;
                }
                if (ready + failed >= hidCollections || settle.ElapsedMilliseconds >= settleBudget) break;
                Thread.Sleep(25);
            }
        }
        int slotsAfter = slotsBefore;
        // Four slots taken leave none for this pad, as the UMDF2 wait reads
        // them (xinputFull).
        if (started == StartWait.Done && slotsBefore < 4)
        {
            var slotClock = Stopwatch.StartNew();
            int slotBudget = TimeoutScale.Apply(500);
            while (slotClock.ElapsedMilliseconds < slotBudget)
            {
                slotsAfter = CountConnectedXInputSlots();
                if (slotsAfter > slotsBefore) break;
                Thread.Sleep(10);
            }
        }
        LogDiag($"    usbip bluetooth hid start wait {usbInstanceId} on port {vhciPort}: pad {pad ?? "(none)"} {started} at {padMs}ms" +
                $"{(replugs > 0 ? $", plugged in again {replugs} time(s) after the collection's first install" : "")}" +
                $"{(left != CollectionInstall.Kept ? $", Windows' installs left the collection {left}" : "")}" +
                $"{(ready < 0 ? "" : $", {ready} of {hidCollections} HID collections open{(failed > 0 ? $" and {failed} not started" : "")}")}, " +
                $"XInput slots {slotsBefore} to {slotsAfter} in {sw.ElapsedMilliseconds}ms");
        return usbInstanceId;
    }

    /// <summary>The UMDF2 form of <see cref="AwaitUsbipBluetoothHidStart"/>'s
    /// wait: the pad's game controller collection under
    /// <paramref name="parentId"/>, named with <c>&amp;IG_</c> by xinputhid
    /// and with its XUSB interface, once Windows' installs are done with it.
    /// The first game controller a Windows ever installs is restarted by that
    /// install and comes back without the name, so the device is then removed
    /// and created again through <paramref name="create"/>, twice at most,
    /// where the USB/IP device is plugged in again. Returns the parent's
    /// instance ID.</summary>
    private static string SettleXinputPad(int controllerIndex, string parentId, Func<string?> create)
    {
        var sw = Stopwatch.StartNew();
        int budget = TimeoutScale.Apply(10000);
        for (int creates = 0; ; creates++)
        {
            string? pad;
            var wait = Stopwatch.StartNew();
            while ((pad = XinputCollectionOf(parentId)) == null && wait.ElapsedMilliseconds < budget)
            {
                // A child that has started without the name has lost it already.
                if (HidChildOf(parentId) is { } plain && !plain.Contains("&IG_", StringComparison.OrdinalIgnoreCase)
                    && DevnodeStatus(plain) is (true, var status, _) && (status & DN_STARTED) != 0) break;
                Thread.Sleep(10);
            }
            if (pad != null && WaitForDeviceStarted(pad, parentId, controllerIndex, timeoutMs: 5000) == StartWait.Failed)
                throw StartError(parentId, controllerIndex, pad);
            var (left, settled) = SettledXinputCollection(parentId);
            LogDiag($"    xinput pad under {parentId}: {settled ?? pad ?? "(none)"}, Windows' installs left the collection {left}" +
                    $"{(creates > 0 ? $", after {creates} more create(s)" : "")} in {sw.ElapsedMilliseconds}ms");
            if (left != CollectionInstall.Lost || creates >= 2) return parentId;
            DeviceManager.RemoveDevice(parentId, timeoutMs: 120_000, forceFallbacks: true);
            parentId = create() ?? parentId;
            WaitForHidChild(parentId, controllerIndex, timeoutMs: 10000);
        }
    }

    /// <summary>What Windows' installs left of a pad's game controller
    /// collection (<see cref="SettledXinputCollection"/>).</summary>
    private enum CollectionInstall { Kept, Lost, Unsettled }

    /// <summary>The pad's game controller collection under
    /// <paramref name="usbInstanceId"/> as Windows' installs left it, read
    /// once the PnP manager has no installation pending, the way
    /// WinUsbBinding's WaitInstalled reads a devnode's driver. The device's
    /// HID collections are read between two looks at the install queue, so
    /// no install ran across the read.
    ///
    /// <para>Kept: a started collection with xinputhid's name and XUSB
    /// interface, and an INF recorded on it. Lost: a started HID collection
    /// without the name and none with it, the state the first install's
    /// restart leaves (every collection of a descriptor carries the name
    /// under xinputhid), or no named collection for a second with the queue
    /// quiet. Unsettled: installs still pending when the wait ran out, and
    /// no named collection.</para>
    ///
    /// <para>A named collection with no INF recorded yet is waited on: its
    /// install is still to come, and that install is what restarts it. The
    /// queue is the machine's, and the install that holds it can be any
    /// device's. So with the queue busy the collection is judged once its
    /// loaded stack holds every filter its record names on two looks in a
    /// row, as <see cref="AwaitCollectionInstalls"/> takes one: Kept with
    /// the name, Lost without it. A named collection that stays installed
    /// for <see cref="InstalledHoldMs"/> is Kept in any case, and so is one
    /// still there when the wait runs out. The wait is the registration
    /// gate's (<see cref="DeviceManager.InstallQueueWaitMs"/>).</para></summary>
    private static (CollectionInstall Left, string? Pad) SettledXinputCollection(string usbInstanceId)
    {
        long until = Environment.TickCount64 + TimeoutScale.Apply(DeviceManager.InstallQueueWaitMs);
        int quietMs = TimeoutScale.Apply(1000), holdMs = TimeoutScale.Apply(InstalledHoldMs);
        long quietSince = -1, heldSince = -1;
        string? held = null, loadedOn = null;
        int loadedLooks = 0;
        bool waits = false;
        while (true)
        {
            // The first look, and every look that found a collection to
            // judge, asks the queue without waiting.
            bool idle = DeviceManager.InstallsSettle(waits ? (int)Math.Clamp(until - Environment.TickCount64, 0, 250) : 0);
            string? named = null, raw = null, plain = null;
            foreach (string child in DeviceManager.GetChildIds(usbInstanceId))
            {
                if (!child.StartsWith(@"HID\", StringComparison.OrdinalIgnoreCase)) continue;
                var (present, status, _) = DevnodeStatus(child);
                if (!present || (status & DN_STARTED) == 0) continue;
                if (!child.Contains("&IG_", StringComparison.OrdinalIgnoreCase)) plain ??= child;
                else if (Usbip.VhciClient.HasPresentInterface(child, XusbInterfaceGuid))
                {
                    if (DeviceNodeCreator.PublishedInfOf(child) != null) named = child;
                    else raw = child;
                }
            }
            // The collection this look would judge: the named one, or with
            // none named and none awaiting its install, one without the name.
            string? judged = named ?? (raw == null ? plain : null);
            waits = judged == null;
            if (judged != null && DeviceNodeCreator.PublishedInfOf(judged) != null && DeviceNodeCreator.LoadedStackHoldsRecordedFilters(judged))
            {
                loadedLooks = string.Equals(judged, loadedOn, StringComparison.OrdinalIgnoreCase) ? loadedLooks + 1 : 1;
                loadedOn = judged;
            }
            else { loadedLooks = 0; loadedOn = null; }
            long now = Environment.TickCount64;
            if (named == null || !string.Equals(named, held, StringComparison.OrdinalIgnoreCase)) { held = named; heldSince = now; }
            if (idle && !DeviceManager.InstallsPending())
            {
                if (named != null) return (CollectionInstall.Kept, named);
                if (raw == null)
                {
                    if (plain != null) return (CollectionInstall.Lost, null);
                    if (quietSince < 0) quietSince = now;
                    else if (now - quietSince >= quietMs) return (CollectionInstall.Lost, null);
                }
                else quietSince = -1;
            }
            else
            {
                quietSince = -1;
                if (named != null && (loadedLooks >= 2 || now - heldSince >= holdMs)) return (CollectionInstall.Kept, named);
                if (named == null && raw == null && plain != null && loadedLooks >= 2) return (CollectionInstall.Lost, null);
            }
            if (Environment.TickCount64 >= until)
                return (named ?? raw) is { } there ? (CollectionInstall.Kept, there) : (CollectionInstall.Unsettled, null);
            Thread.Sleep(20);
        }
    }

    /// <summary>The pad's game controller collection under the device: the
    /// HID child xinputhid named with <c>&amp;IG_</c> and published the XUSB
    /// interface on. Null while there is none. A descriptor's other
    /// collections carry <c>&amp;IG_</c> too and no XUSB interface.</summary>
    private static string? XinputCollectionOf(string usbInstanceId)
    {
        foreach (string child in DeviceManager.GetChildIds(usbInstanceId))
            if (child.StartsWith(@"HID\", StringComparison.OrdinalIgnoreCase) && child.Contains("&IG_", StringComparison.OrdinalIgnoreCase)
                && Usbip.VhciClient.HasPresentInterface(child, XusbInterfaceGuid))
                return child;
        return null;
    }

    /// <summary>The XUSB function's start wait, the UMDF2 create's companion
    /// and slot waits for the USB device: xusb22 publishes the XUSB interface
    /// on the device's own instance, then XInput lists one slot more than
    /// <paramref name="slotsBefore"/>, read before the attach, then the HID
    /// collection xusb22 makes for the pad starts and publishes its
    /// interface. A failed start throws as the UMDF2 create's does. A wait
    /// that runs out is logged and the create goes on, as there: the
    /// controller still reaches XInput on a consumer's next poll. Returns
    /// the name Windows gave the device, found on its port as the derived
    /// device's wait finds it.</summary>
    internal static string AwaitUsbipXusbStart(string serialInstanceId, int vhciPort, int controllerIndex, int slotsBefore, Func<bool> arrived)
    {
        var sw = Stopwatch.StartNew();
        string? onPort = FindOnPort(serialInstanceId, vhciPort, sw, arrived);
        string usbInstanceId = onPort ?? serialInstanceId;
        int left = (int)Math.Max(0, TimeoutScale.Apply(10000) - sw.ElapsedMilliseconds);
        bool published = DeviceManager.WaitForDeviceInterface(usbInstanceId, XusbInterfaceGuid, left,
            () => StartFailed(usbInstanceId, controllerIndex));
        if (!published && StartFailed(usbInstanceId, controllerIndex, final: true))
            throw StartError(usbInstanceId, controllerIndex);
        long interfaceMs = sw.ElapsedMilliseconds;
        int slotsAfter = slotsBefore;
        if (published)
        {
            // The UMDF2 create's budget for the slot claim (SetupController).
            var slotClock = Stopwatch.StartNew();
            int budget = TimeoutScale.Apply(500);
            while (slotClock.ElapsedMilliseconds < budget)
            {
                slotsAfter = CountConnectedXInputSlots();
                if (slotsAfter > slotsBefore) break;
                Thread.Sleep(10);
            }
        }
        // xusb22 makes the pad's HID device itself: a node of its own under
        // the USB device (USB\VID_vvvv&PID_pppp&IG_00), and the HID
        // collection under that node. Both come after the XInput slot is
        // taken (S77, 2026-11-19: on the Celeron the collection was
        // announced after the create had returned, and on the Surface a wait
        // for the node above it returned before the collection was there).
        // So the wait goes on until the collection has started and published
        // its interface, as the derived device's wait does, and a program
        // that lists HID or DirectInput devices as the create returns finds
        // the pad, as after the UMDF2 create. A wait that runs out is logged
        // and the create goes on: XInput has the pad already.
        int hidOpen = -1;
        if (published) hidOpen = AwaitHidCollections(usbInstanceId, controllerIndex, 1, 2000, nodeFailureThrows: false);
        LogDiag($"    usbip xusb start wait {usbInstanceId} on port {vhciPort}{(onPort == null ? " (not found on the port)" : "")}: interface {(published ? "arrived" : "TIMEOUT")} in {interfaceMs}ms, " +
                $"XInput slots before={slotsBefore} after={slotsAfter}{(hidOpen < 0 ? "" : hidOpen > 0 ? ", HID collection open" : ", HID collection not open")} in {sw.ElapsedMilliseconds}ms");
        return usbInstanceId;
    }

    /// <summary>The XInput slots that read connected now, 0 to 4.</summary>
    internal static int ConnectedXInputSlots() => CountConnectedXInputSlots();

    /// <summary>The CachedInputReportIds value: the report IDs of a UMDF2
    /// protocol host's layouts in their order, each once, when the
    /// descriptor numbers its reports, else empty.</summary>
    internal static byte[] CachedInputReportIds(ControllerProfile profile)
    {
        if (profile.RequiresUsbipBackend || profile.Protocol == null || !profile.BuildsItsOwnReports) return Array.Empty<byte>();
        var ids = new List<byte>();
        foreach (var l in profile.GetOrCompileModel().Layouts)
            if (l.ReportId >= 0 && !ids.Contains((byte)l.ReportId)) ids.Add((byte)l.ReportId);
        return ids.ToArray();
    }

    /// <summary>2.1.0: whether HMController waits on the driver's delivery
    /// acknowledgement for a UMDF2 controller of this profile: the same three
    /// tests it makes, every report delivered (DeliversEveryReport), a
    /// protocol host (ProtocolHost's reply wait on SectionChannel.Delivered)
    /// and a Guide report of its own (GuideInItsOwnReport).</summary>
    internal static bool WaitsOnDelivery(ControllerProfile profile) =>
        (profile.HasDescriptor && profile.DeliversEveryReport(profile.GetOrBuildKeyboardMousePacker()))
        || (!profile.RequiresUsbipBackend && profile.Protocol != null)
        || profile.GuideInItsOwnReport;

    /// <summary>The LiveFeatureReport value: one plus the ID of a UMDF2
    /// protocol host's live feature report, or null for none.</summary>
    internal static int? LiveFeatureReportValue(ControllerProfile profile)
    {
        if (profile.RequiresUsbipBackend || profile.Protocol == null) return null;
        var ids = profile.GetOrCompileModel().LiveFeatureIds;
        return ids.Length > 0 ? ids[0] + 1 : null;
    }

    /// <summary>The serial the UMDF2 driver serves for an index when the
    /// profile names none (driver.c InitInstancePaths): HM-CTL- and the
    /// index, at least four digits.</summary>
    internal static string DriverSerial(int controllerIndex) => $"HM-CTL-{controllerIndex:D4}";

    /// <summary>The FeatureAnswers value of a controller: the blob of the
    /// table its resolved model compiles to, or the empty blob. An
    /// instanceSerial patch is served here as on USB/IP: the SDK writes
    /// every patch but a file's into the blob, so the driver needs nothing
    /// new. Its variant is the index, the rule the serial the driver serves
    /// follows (<see cref="DriverSerial"/>).</summary>
    internal static byte[] FeatureAnswersBlob(ControllerProfile profile, int controllerIndex) =>
        Usbip.FeatureStubTable.From(profile, controllerIndex, DriverSerial(controllerIndex), controllerIndex)?.ToBlob()
        ?? Usbip.FeatureStubTable.EmptyBlob();

    // ════════════════════════════════════════════════════════════════════
    //  CreateGamepadCompanion (xinputhid path)
    // ════════════════════════════════════════════════════════════════════

    /// <summary>A software companion that was not created ends the create,
    /// as a main devnode that was not created does: a controller without it
    /// is one no game sees (an xinputhid controller has no other device, and
    /// an Xbox 360 controller gets no XInput). The failed create's cleanup
    /// removes what the create made. <paramref name="failed"/> is the
    /// helper's failed create, whose cause the message gives and whose
    /// HRESULT the exception carries, or null when the registration gate
    /// refused.</summary>
    internal static InvalidOperationException CompanionNotCreated(string what, string instanceId, string profileId,
                                                                  int controllerIndex, SwdDeviceFactory.Result? failed)
    {
        var e = new InvalidOperationException(
            $"The {what} {instanceId} of profile '{profileId}' at index {controllerIndex} was not created: " +
            (failed is { } f
                ? f.Cause ?? $"hmswd.exe returned 0x{f.HResult:X8}."
                : "a prior life of it or a device with its ParentIdPrefix was still there after its removal." +
                  (DeviceManager.CloseFailureOf(instanceId) is { } why ? " " + why : "")));
        if (failed is { } r) e.HResult = r.HResult;
        return e;
    }

    /// <summary>Runs between the SwDeviceCreate of a HID-bearing software
    /// parent, a gamepad companion's or a plain device's, and its ParentIdPrefix
    /// write, with the parent's instance id. A check holds the write back
    /// with it until the HID child has arrived, as a loaded machine does.
    /// Null outside checks.</summary>
    internal static Action<string>? CompanionPrefixWriteHook;

    private static string? CreateGamepadCompanion(int controllerIndex, ControllerProfile profile,
                                                  PresentationPlan plan, DeviceIdentity identity, Action<string>? created)
    {
        // SWD enumerator: `HIDMAESTRO_VID_<vid>_PID_<pid>&IG_00`. The only
        // load-bearing detail vs the pre-experiment `HIDMAESTRO_VID_xxx&PID_yyy&IG_00`
        // form is the single `&` → `_` swap between VID and PID. That form
        // (still matching `VID_*&PID_*&IG_*`) triggered a Windows PnP edge
        // case where SWD devices registered but never fully enumerated
        // Status=Stopped, HID child Disconnected. Using an underscore between
        // VID and PID breaks the substring match without losing HIDMAESTRO
        // branding or the `&IG_` suffix (load-bearing for HIDAPI/SDL3
        // blocklist + xinputhid INF match).
        //
        // An Xbox pad on a cable carries its own IDs ahead of that,
        // `HIDMAESTRO_VID&<vid>_PID&<pid>_VID_<vid>_PID_<HID device's>&IG_00`,
        // for GameInput (PresentationPlan.CableSegment). That name holds no
        // `VID_*&PID_*&IG_*` either.
        //
        // Always a new device. A prior life of it still in the tree goes at
        // the registration gate (CreateSoftwareParent), by its close, which
        // no program refuses. Through 2.4.2 a prior life on this transport
        // index, one a killed program left, was taken over and restarted.
        // Windows refuses that restart while a program has the HID child
        // open, as any program that reads XInput does, and the pad was handed
        // over with HID calls that failed (DeviceManager.RestartDevice).
        //
        // Migrated from SetupDiCreateDeviceInfoW + DIF_REGISTERDEVICE (ROOT
        // enumerator) to SwDeviceCreate (SWD enumerator) on 2026-04-24 for
        // the slot-1-skip fix. xinputhid publishes the {EC87F1E3} XUSB
        // interface on this HID device's stack; xinput1_4's de2c queries
        // THIS device's ContainerId, and a real (non-sentinel) container
        // keeps bit 2 clear so the XInput slot allocator fills 0..3
        // contiguously for multi-controller setups.
        //
        // Hardware IDs unchanged from the previous SetupDi path. The first
        // entry (root\VID_xxxx&PID_yyyy&IG_00) is the xinputhid-INF match
        // anchor that makes xinputhid attach as an upper filter. The
        // &IG_00 suffix is load-bearing for SDL3 / HIDAPI blocklist
        // (makes those APIs route through XInput instead of trying to
        // read native HID).

        // Enumerator: `HIDMAESTRO_VID_<vid>_PID_<pid>&IG_00`. Two pieces
        // meet at the HID child's instance path:
        //   1. xinputhid's INF matches on HID child HardwareIds, which
        //      carry `HID\VID_xxxx&PID_yyyy&IG_00` via our parent's
        //      `root\VID_xxx&PID_yyy&IG_00` hardware ID. Unaffected by
        //      the enumerator name choice.
        //   2. HIDAPI / SDL3 blocklist substring-matches `&IG_` in the
        //      HID child's instance path (`HID\<enumerator>\<instance>`)
        //      to decide "XInput-bound, skip for HIDAPI." The `&IG_00`
        //      suffix here satisfies that match.
        // The underscore between VID and PID is load-bearing. The form
        // `HIDMAESTRO_VID_xxx&PID_yyy&IG_00` (matching `VID_*&PID_*&IG_*`)
        // triggered a Windows PnP edge case where the SWD device registered
        // but never fully enumerated: pnputil reported not-found, the
        // companion stayed Stopped, HID child Disconnected. Swapping the
        // `&` between VID and PID for `_` breaks the substring match
        // without touching anything else.
        // The device node's name. The HID child under it takes the HID
        // device's (SetupControllerCore's naming steps).
        string companionDesc = profile.DeviceDescription ?? profile.ProductString ?? "HIDMaestro Gamepad";

        return CreateSoftwareParent(controllerIndex, profile, plan, identity, "gamepad companion", companionDesc, created);
    }

    /// <summary>Makes a HID-bearing parent as a software device, under
    /// <c>SWD\&lt;plan.Enumerator&gt;\&lt;token&gt;</c> with the plan's hardware
    /// and compatible IDs, in the controller's own container
    /// (<see cref="DeviceIdentity.ContainerId"/>), and waits for its HID child
    /// under the identity's ParentIdPrefix, or the next one when a record
    /// without its driver lies on that path
    /// (<see cref="DeviceManager.ChildPrefixFor"/>). The instance name is the
    /// identity's token, the same on every life (issue #60), and the only one
    /// the driver serves (driver.c, ChooseControllerIndex). An xinputhid pad's
    /// parent is made here, a plain device's, and the one of a pad with a
    /// companion above it (<see cref="PresentationPlan.CompanionAbove"/>).
    /// <paramref name="created"/> is called with the instance ID as soon as
    /// the device exists, so a create that fails later removes it by its
    /// ID.</summary>
    private static string? CreateSoftwareParent(int controllerIndex, ControllerProfile profile, PresentationPlan plan,
                                                DeviceIdentity identity, string what, string description, Action<string>? created)
    {
        string enumerator = plan.Enumerator!;
        string[] hardwareIds = new List<string>(plan.HardwareIds).ToArray();
        string[] compatIds = new List<string>(plan.CompatibleIds).ToArray();

        // Through the registration gate (DeviceManager.EnterRegistrationGate),
        // which returns holding the machine-wide PnP lock for
        // SwDeviceCreate. A prior life of this id still in the tree goes
        // first, and must pass its removal test: Learn's promise that a
        // create after
        // SwDeviceClose "will be queued until the previous removal
        // processing completes" covers SwDeviceClose only, and the SDK
        // and programs before v2.0.0 remove these devnodes other ways
        // too. Its record stays, since SwDeviceCreate takes it over. This
        // parent has a HID child, so the one-parent-per-prefix rule
        // applies to it exactly as it does to a ROOT parent.
        string swdId = $@"SWD\{enumerator}\{identity.Token}";
        string childPrefix = DeviceManager.ChildPrefixFor(enumerator, identity.ParentIdPrefix);
        string? above = plan.WgiOnCompanion ? CreateGipParent(controllerIndex, profile, identity)
            : plan.CompanionAbove ? $@"SWD\HIDMAESTRO\{identity.Token}" : null;
        string? CreateParent()
        {
            SwdDeviceFactory.Result result;
            using (var pnp = DeviceManager.EnterRegistrationGate(swdId, DeviceManager.RegistrationKind.Software,
                       () => DeviceManager.IsHidMaestroOwned(swdId) ? DeviceManager.RemovePriorLife(swdId, timeoutMs: 120_000) : null,
                       remove => ClearGamepadParentRivals(enumerator, identity, remove, childPrefix),
                       out _))
            {
                if (pnp == null)
                    throw CompanionNotCreated(what, swdId, profile.Id, controllerIndex, null);

                // Windows.Gaming.Input passes over a plain device below that
                // filter. A Bluetooth Xbox pad's parent has it from the INF.
                if (!plan.XinputhidOnParent) TakeXinputhidOffRecord(swdId);
                DriverDeploy.RefreshRecord(swdId, "HIDMaestro", "hidmaestro.inf");

                result = SwdDeviceFactory.Create(
                    identity.Token,
                    hardwareIds,
                    compatIds,
                    identity.ContainerId,
                    description,
                    enumeratorName: enumerator,
                    parentInstanceId: above,
                    bluetoothLe: profile.IsBluetoothLe
                        ? (DeviceProperties.BluetoothAddress(controllerIndex), profile.ManufacturerString ?? "") : null);
            }

            if (result.Success && result.InstanceId != null)
            {
                created?.Invoke(result.InstanceId);
                // Write ControllerIndex so any downstream consumer that reads
                // it (companion driver, future filters) can locate its shared
                // memory. Matches pre-migration behavior.
                try
                {
                    string dpPath = $@"SYSTEM\CurrentControlSet\Enum\{result.InstanceId}\Device Parameters";
                    using var dpKey = Registry.LocalMachine.CreateSubKey(dpPath);
                    dpKey?.SetValue("ControllerIndex", controllerIndex, RegistryValueKind.DWord);
                }
                catch { }
                return result.InstanceId;
            }
            if (!result.Success)
            {
                try
                {
                    using var k = Registry.LocalMachine.CreateSubKey(RegPathForIndex(controllerIndex));
                    k?.SetValue("LastSwdGamepadHResult", result.HResult, RegistryValueKind.DWord);
                }
                catch { }
                throw CompanionNotCreated(what, swdId, profile.Id, controllerIndex, result);
            }
            return null;
        }

        // A HID child's instance id is HID\<enumerator>\<prefix>&<collection>.
        // With more than one top-level collection the segment carries &ColNN
        // and the instance keeps the same form.
        static bool CarriesPrefix(string childId, string prefix)
        {
            string instance = childId[(childId.LastIndexOf('\\') + 1)..];
            int collection = instance.LastIndexOf('&');
            return collection > 0 && string.Equals(instance[..collection], prefix, StringComparison.OrdinalIgnoreCase);
        }

        string? id = CreateParent();
        if (id == null) return null;

        // The HID child, under the identity's ParentIdPrefix (issue #60).
        // Windows names the child after the parent record's prefix as the
        // child arrives: the identity's when the record kept it from an
        // earlier life, or when the write below lands first. When Windows
        // starts the parent before the write, the child arrives under a
        // prefix of Windows' own, as it did on the development laptop on
        // 2026-11-25, 18 ms before the write. A restart cannot move it then.
        // Programs open a game controller's HID child as it arrives (dwm,
        // explorer, GameInputSvc, any program reading XInput), Windows
        // refuses the disable after about 5.5 s, and the child it leaves
        // fails its HID calls with ERROR_DEVICE_NOT_CONNECTED. So the parent
        // is removed, by a software device's close, which no program refuses
        // (RemoveDevice), and created again. Its record keeps the identity's
        // prefix through the removal, so the child of the second create
        // arrives under it. The wait polls for the child (it replaced a fixed
        // 2000 ms sleep), and a failed start fails the create in step 4.
        //
        // The parent is made again too when it started on a driver before
        // protocol 4, which writes no protocol: a program on 1.12.0 set its
        // driver up between DriverDeploy.RefreshRecord's look and the start.
        // The second create finds that driver and has this one installed.
        CompanionPrefixWriteHook?.Invoke(id);
        DeviceIdentity.ApplyParentIdPrefix(id, childPrefix, createKey: false);
        if (WaitForHidChild(id, controllerIndex, timeoutMs: 5000) == StartWait.Done && HidChildOf(id) is string early
            && (!CarriesPrefix(early, childPrefix) || DriverHalf(controllerIndex) is { Protocol: 0, ConfigError: 0 }))
        {
            LogDiag($"      {early} arrived before {id}'s ParentIdPrefix was written, or on an older driver: " +
                    $"removing the parent and creating it again under {childPrefix}");
            DeviceManager.RemoveDevice(id, timeoutMs: 120_000, forceFallbacks: true);
            id = CreateParent();
            if (id == null) return null;
            DeviceIdentity.ApplyParentIdPrefix(id, childPrefix, createKey: false);
            WaitForHidChild(id, controllerIndex, timeoutMs: 5000);
        }
        return id;
    }

    /// <summary>Takes the upper filter xinputhid off the record an earlier
    /// life left, before SwDeviceCreate takes the record over with it. A
    /// program on v1.3.16 to v2.4.3 that makes an Xbox 360 pad writes it on
    /// the record of every device under a name that starts with HIDMAESTRO
    /// or VID_ (under SWD, 2.4.3 only on a VID_ name that ends with
    /// &amp;IG_00) whose index a companion has, and through 2.4.3 every
    /// companion had it from the INF.</summary>
    internal static void TakeXinputhidOffRecord(string instanceId)
    {
        try
        {
            using var record = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Enum\{instanceId}", writable: true);
            if (record?.GetValue("UpperFilters") is string[] filters
                && Array.Exists(filters, f => f.Equals("xinputhid", StringComparison.OrdinalIgnoreCase)))
                record.DeleteValue("UpperFilters", throwOnMissingValue: false);
        }
        catch (Exception e) { LogDiag($"    xinputhid stays on the record of {instanceId}: {e.Message}"); }
    }

    /// <summary>Makes the software device above the parent of a pad that
    /// Windows.Gaming.Input reads on its companion
    /// (<see cref="PresentationPlan.WgiOnCompanion"/>), and returns its
    /// instance ID, <c>SWD\HIDMAESTRO_GIP\&lt;token&gt;</c>. It has the setup
    /// class of a real wired pad's device and no driver of ours: Windows
    /// gives it the null driver of c_swdevice.inf. Its ControllerIndex value
    /// is what the teardown and the sweeps find it by.</summary>
    private static string CreateGipParent(int controllerIndex, ControllerProfile profile, DeviceIdentity identity)
    {
        const string what = "device above the gamepad";
        string id = $@"SWD\{PresentationPlan.GipParentEnumerator}\{identity.Token}";
        SwdDeviceFactory.Result result;
        using (var pnp = DeviceManager.EnterRegistrationGate(id, DeviceManager.RegistrationKind.Software,
                   () => DeviceManager.IsHidMaestroOwned(id) ? DeviceManager.RemovePriorLife(id, timeoutMs: 120_000) : null,
                   clearRivals: null, out _))
        {
            if (pnp == null)
                throw CompanionNotCreated(what, id, profile.Id, controllerIndex, null);
            TakeXinputhidOffRecord(id);
            result = SwdDeviceFactory.Create(
                identity.Token,
                new[] { "root\\HIDMaestroGipParent" },
                Array.Empty<string>(),
                identity.ContainerId,
                profile.DeviceDescription ?? profile.ProductString ?? "HIDMaestro Gamepad",
                enumeratorName: PresentationPlan.GipParentEnumerator,
                setupClass: PresentationPlan.GipParentClass);
        }
        if (!result.Success || result.InstanceId == null)
            throw CompanionNotCreated(what, id, profile.Id, controllerIndex, result);
        try
        {
            using var dpKey = Registry.LocalMachine.CreateSubKey($@"SYSTEM\CurrentControlSet\Enum\{result.InstanceId}\Device Parameters");
            dpKey?.SetValue("ControllerIndex", controllerIndex, RegistryValueKind.DWord);
        }
        catch { }
        return result.InstanceId;
    }

    /// <summary>The registration gate's rival step for a gamepad
    /// companion's or a plain device's SWD parent: its retained record is
    /// rewritten to <paramref name="childPrefix"/> first, the identity's
    /// ParentIdPrefix when null, since SwDeviceCreate starts the HID
    /// child under the record's value, and no other parent may hold a prefix
    /// the child can arrive under (<see cref="DeviceManager.ClearParentIdPrefixRivals"/>).</summary>
    internal static bool ClearGamepadParentRivals(string swdEnumerator, DeviceIdentity identity, bool remove,
                                                  string? childPrefix = null)
        => DeviceManager.ClearParentIdPrefixRivals("SWD", swdEnumerator, identity.Token, childPrefix ?? identity.ParentIdPrefix,
                                                   remove, rewriteOwnRecord: true);

    // ════════════════════════════════════════════════════════════════════
    //  CreateXusbCompanion (non-xinputhid Xbox path)
    // ════════════════════════════════════════════════════════════════════

    private static string? CreateXusbCompanion(int controllerIndex, ControllerProfile profile,
                                               PresentationPlan plan, DeviceIdentity identity)
    {
        // Always a new device, as the gamepad companion is
        // (CreateGamepadCompanion): what a closed program left has gone by now
        // (OwnerSweep.RemoveLeftover), and a prior life still in the tree
        // goes at the registration gate.
        string? xusbInstId = null;

        // ── SWD-enumerated creation ──────────────────────────────────
        //
        // Migrated from SetupDiCreateDeviceInfoW + DIF_REGISTERDEVICE (ROOT
        // enumerator) to SwDeviceCreate (SWD enumerator) on 2026-04-24 for
        // the slot-1-skip fix. The critical change is the explicit
        // pContainerId: ROOT-enumerated devices get the null-sentinel
        // {00000000-0000-0000-FFFF-FFFFFFFFFFFF} container, which xinput1_4!
        // FUN_18000de2c treats as "embedded/primary device" (sets bit 2 on
        // its device struct), causing the fallback slot allocator to skip
        // internal slot 0 and the presentation swap to surface an empty
        // slot 1. With an explicit non-sentinel pContainerId, de2c returns
        // 0 via the HardwareIds branch (no XINPUT_EMBEDDED_DEVICE in our
        // HW IDs, verified), bit 2 stays clear, and multi-controller
        // setups fill slots 0..3 contiguously.
        //
        // docs/INTERNALS.md, SWD Migration, has the disassembly and the path.
        //
        // The hardware IDs hold the ones of the previous SetupDi path, so
        // every hidmaestro_xusb.inf binds (root\VID_045E&PID_028E&XI_00,
        // root\HIDMaestroXUSB).
        string[] hardwareIds = new List<string>(plan.CompanionHardwareIds).ToArray();
        string[] compatIds = new List<string>(plan.CompanionCompatibleIds).ToArray();
        string companionDesc = CompanionName(profile, plan);
        // The identity's token, fixed across lives (issue #60). The
        // companion has no HID child, so its XUSB interface path is
        // SWD#HIDMAESTRO#<token>#{EC87F1E3-...} on every life.
        string instanceSuffix = identity.Token;

        // Through the registration gate, as the gamepad companion in
        // CreateGamepadCompanion. It has no HID child, so no prefix rule.
        string xusbId = $@"SWD\HIDMAESTRO\{instanceSuffix}";
        SwdDeviceFactory.Result result;
        using (var pnp = DeviceManager.EnterRegistrationGate(xusbId, DeviceManager.RegistrationKind.Software,
                   () => DeviceManager.IsHidMaestroOwned(xusbId) ? DeviceManager.RemovePriorLife(xusbId, timeoutMs: 120_000) : null,
                   clearRivals: null, out _))
        {
            if (pnp == null)
                throw CompanionNotCreated("XUSB companion", xusbId, profile.Id, controllerIndex, null);
            // GameInput takes the string for an Xbox One pad's
            // (PresentationPlan.XusbPadHardwareId).
            if (plan.CompanionAbove) TakeXinputhidOffRecord(xusbId);
            DriverDeploy.RefreshRecord(xusbId, "HMXInput", "hidmaestro_xusb.inf");

            result = SwdDeviceFactory.Create(
                instanceSuffix,
                hardwareIds,
                compatIds,
                identity.ContainerId,
                companionDesc,
                enumeratorName: "HIDMAESTRO",
                friendlyName: companionDesc);
        }

        if (result.Success && result.InstanceId != null)
        {
            xusbInstId = result.InstanceId;

            // Write ControllerIndex to Device Parameters so the companion
            // driver (HMXInput.dll) reads the right shared section at
            // startup. Matches the pre-migration behavior.
            try
            {
                string dpPath = $@"SYSTEM\CurrentControlSet\Enum\{xusbInstId}\Device Parameters";
                using var dpKey = Registry.LocalMachine.CreateSubKey(dpPath);
                dpKey?.SetValue("ControllerIndex", controllerIndex, RegistryValueKind.DWord);
            }
            catch { }

            // SwDeviceCreate with DriverRequired binds the INF synchronously
            // as part of the callback; the XUSB interface should publish by
            // the time the callback fires. Still wait a short time for the
            // interface to actually register (some PnP coinstallers are
            // asynchronous even after driver load).
            // Floor-bumped 2 → 5 s base in v1.3.0: 2 s was tight even on
            // fast hw; some XUSB coinstallers can take 1–4 s to register
            // the interface even after the SwDeviceCreate callback fires.
            // Scaling is layered on top of the 5 s base by DeviceManager.
            AwaitCompanionInterface(xusbInstId, controllerIndex);
        }
        else if (!result.Success)
        {
            // SwDeviceCreate failed: record HRESULT in a trace breadcrumb
            // so post-mortem diagnostics know why the companion didn't
            // materialize, then refuse the create.
            try
            {
                using var k = Registry.LocalMachine.CreateSubKey(RegPathForIndex(controllerIndex));
                k?.SetValue("LastSwdCompanionHResult", result.HResult, RegistryValueKind.DWord);
            }
            catch { }
            throw CompanionNotCreated("XUSB companion", xusbId, profile.Id, controllerIndex, result);
        }

        // Set companion name to match the controller profile: the device
        // node's name, as the XUSB device a real pad's xusb22 binds is its
        // device node. It has no HID child, which would take the HID
        // device's name.
        if (xusbInstId != null)
        {
            string companionName = companionDesc;
            string? hidName = profile.HidDeviceDescription;
            DeviceProperties.SetBusReportedDeviceDesc(xusbInstId, companionName, hidName);
            DeviceProperties.SetDeviceFriendlyName(xusbInstId, companionName, hidName);
        }

        return xusbInstId;
    }

    /// <summary>The XUSB companion's device name: the device node's, and the
    /// HID device's for a pad that Windows.Gaming.Input reads on the
    /// companion. Windows.Gaming.Input names a controller by the node it
    /// reads (PnpDevice::GetDeviceName), so the pad keeps its name
    /// there.</summary>
    private static string CompanionName(ControllerProfile profile, PresentationPlan plan) =>
        (plan.WgiOnCompanion ? profile.HidDeviceDescription : null)
        ?? profile.DeviceDescription ?? profile.ProductString ?? "Controller";

    /// <summary>Removes a device whose record has the index of the
    /// controller being torn down, and adds a software device to
    /// <paramref name="software"/> for the last look. A software device's
    /// record outlives its close with the index in it, and its create writes
    /// the new one only once the device exists. So the record of an identity
    /// that had this index before can name it while a create, in this program
    /// or another, brings that identity back on a different index. Through
    /// 2.4.3 the teardown closed that controller's device.
    ///
    /// <para>A device of an identity other than <paramref name="ownToken"/>
    /// goes only under that identity's claim, which a create holds from
    /// before its first device to its controller's end. While anyone holds
    /// it, the device stays. The own identity is never asked about, since its
    /// claim is this controller's lease's. When the teardown was given no
    /// token, or the device has none, the device goes.</para></summary>
    internal static void RemoveOnIndex(string candidate, string? ownToken, List<string> software, string walk)
    {
        var sw = Stopwatch.StartNew();
        bool removed = false;
        Microsoft.Win32.SafeHandles.SafeFileHandle? claim = null;
        try
        {
            if (ownToken != null && DeviceManager.OwnerTokenOf(candidate) is { } token
                && !token.Equals(ownToken, StringComparison.OrdinalIgnoreCase))
            {
                // The record of a software device that is not there. There is
                // nothing to close, and its identity's next create finds the
                // claim free.
                if (DeviceManager.KeepsRecord(candidate) && !DeviceManager.InTree(candidate)) return;
                claim = DeviceManager.ClaimOwner(token, out bool heldElsewhere);
                if (heldElsewhere)
                {
                    LogDiag($"    {walk}: {candidate} has this index on its record and belongs to another controller, so it stays");
                    return;
                }
            }
            else if (DeviceManager.KeepsRecord(candidate)) software.Add(candidate);
            // The same 120 s as the parent's removal in the teardown: on a
            // slow machine the whole cascade must end before the gate lets
            // the next SetupController on.
            removed = DeviceManager.RemoveDevice(candidate, timeoutMs: 120_000, forceFallbacks: true);
        }
        catch (Exception ex) { LogDiag($"    {walk} EXCEPTION ({candidate}): {ex.Message}"); }
        finally { DeviceManager.ReleaseOwnerClaim(claim, settled: removed); }
        LogDiag($"    {walk} RemoveDevice({candidate}) returned {removed} after {sw.ElapsedMilliseconds}ms");
    }

    /// <summary>A teardown's last look at the software devices of its
    /// controller. A software device leaves by its close, which hmswd.exe
    /// makes, and a helper that fails leaves the device in the tree with no
    /// program's refusal to count. Such a device is closed once more. One
    /// that stays counts as a removal left behind, as a ROOT device a program
    /// keeps does, so the dispose keeps its lease and the record names the
    /// device for this process's exit and for the next program's sweep.
    /// Through 2.4.2 the lease went back, and only the full cleanup removed
    /// the device.</summary>
    internal static void SettleSoftwareDevices(IEnumerable<string> software)
    {
        foreach (string id in software.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!DeviceManager.InTree(id)) continue;
            try { DeviceManager.RemoveDevice(id, timeoutMs: 30_000, forceFallbacks: true); }
            catch (Exception ex) { LogDiag($"    second RemoveDevice EXCEPTION ({id}): {ex.Message}"); }
            if (!DeviceManager.InTree(id)) continue;
            DeviceManager.CountRemovalLeft();
            LogDiag($"    {id} is still in the device tree after two removals, so its lease stays");
        }
    }

    /// <summary>Remove the XUSB companion of <paramref name="token"/> when
    /// it is present on another transport index. Its driver reads the index
    /// when it starts, and a restart cannot reach it while a process that
    /// called XInput holds it open, as this one does after its first Xbox
    /// create: Windows does not stop a device with an open handle. A removal
    /// takes it down, with the HID parent an Xbox 360 pad has below it, and
    /// the create makes both again on the new index.</summary>
    private static void RemoveCompanionOnOtherIndex(string token, int controllerIndex)
    {
        string id = $@"SWD\HIDMAESTRO\{token}";
        if (CM_Locate_DevNodeW(out _, id, 0) != 0) return;
        int prior = OwnerCensus.ReadControllerIndex(id);
        if (prior < 0 || prior == controllerIndex) return;
        LogDiag($"    companion {id} is on index {prior}; removing it before this create on {controllerIndex}");
        // A helper that cannot be staged throws here, before any wait, and
        // the create fails with its reason.
        DeviceManager.RemoveDevice(id, timeoutMs: 30_000, forceFallbacks: true);
    }

    // ════════════════════════════════════════════════════════════════════
    //  StampBusType
    // ════════════════════════════════════════════════════════════════════

    /// <summary>Gives the parent this create made the bus type a real
    /// device of its connection carries (<see cref="PresentationPlan.BusType"/>):
    /// GUID_BUS_TYPE_USB, or none, deleting a stamp an earlier life left on
    /// a record the create took over. Until v2.0.0 every create stamped
    /// GUID_BUS_TYPE_USB on every HIDMaestro devnode on the machine, another
    /// program's included, and on each one's first child, Bluetooth
    /// profiles and HID children too. The stamp came from the WGI
    /// recognition experiments (668112e, 4b4f230). Under the PnP lock, so
    /// the write lands on no devnode another program is removing.</summary>
    private static void StampBusType(string? parentId, PresentationPlan plan)
    {
        if (parentId == null) return;
        var busTypeKey = new DEVPROPKEY
        {
            fmtid = new Guid(0xa45c254e, 0xdf1c, 0x4efd, 0x80, 0x20, 0x67, 0xd1, 0x46, 0xa8, 0x50, 0xe0),
            pid = 21 // DEVPKEY_Device_BusTypeGuid
        };
        using var pnp = DeviceManager.HoldPnpLock();
        if (CM_Locate_DevNodeW(out uint devInst, parentId, 0) != 0) return;
        if (plan.BusType == PresentationPlan.BusTypeStamp.ParentUsb)
        {
            byte[] usbBusGuid = new Guid("9d7debbc-c85d-11d1-9eb4-006008c3a19a").ToByteArray();
            CM_Set_DevNode_PropertyW(devInst, ref busTypeKey, 0x0D /* DEVPROP_TYPE_GUID */,
                usbBusGuid, (uint)usbBusGuid.Length, 0);
        }
        else
        {
            // DEVPROP_TYPE_EMPTY with no buffer deletes the property
            // (Learn, CM_Set_DevNode_PropertyW).
            CM_Set_DevNode_PropertyW(devInst, ref busTypeKey, 0x00 /* DEVPROP_TYPE_EMPTY */, null, 0, 0);
        }
    }

    // ════════════════════════════════════════════════════════════════════
    //  SetupController: full orchestration
    // ════════════════════════════════════════════════════════════════════

    /// <summary>Called right before step 0 maps the index's input
    /// section. Coexistence probe section U sets it through reflection to
    /// hold a create there while a v1.12.0 program starts on the same
    /// index: that program takes no claim, and the window between the
    /// lease and the mapping is too short to hit any other way. Null
    /// outside the probe.</summary>
    internal static Action<int>? BeforeInputMapping;

    /// <summary>Creates the controller's devices on an index.
    /// <paramref name="created"/> is called with the parent's instance ID
    /// as soon as the parent exists, before any later step can throw, so
    /// the caller's cleanup of a failed create removes that device by its
    /// ID: TeardownController's sweeps by index cover the HIDMAESTRO and
    /// IG_00 enumerators and no other parent's, SWD\VID_vvvv&amp;PID_pppp for
    /// a plain USB device, a Bluetooth segment without IG_00 and
    /// ROOT\HIDClass for a digitizer among them.</summary>
    public static string? SetupController(
        int controllerIndex, ControllerProfile profile, DeviceIdentity? identity = null, Action<string>? created = null)
    {
        // The read side of the gate the background phantom cleanup takes for
        // writing: creates run together, the cleanup never during one.
        OwnerSweep.CreateGate.EnterReadLock();
        try { return SetupControllerCore(controllerIndex, profile, identity, created); }
        finally { OwnerSweep.CreateGate.ExitReadLock(); }
    }

    private static string? SetupControllerCore(
        int controllerIndex, ControllerProfile profile, DeviceIdentity? identity, Action<string>? created)
    {
        if (profile == null) throw new ArgumentNullException(nameof(profile));
        if (controllerIndex < 0) throw new ArgumentOutOfRangeException(nameof(controllerIndex));
        if (!profile.HasDescriptor)
            throw new ArgumentException(
                $"Profile '{profile.Id}' has no HID descriptor.", nameof(profile));
        identity ??= DeviceIdentity.ForIndex(controllerIndex);
        var plan = PresentationPlan.Of(profile);

        // Defense-in-depth gate: block until any in-flight TeardownController
        // for this controllerIndex has fully completed (including
        // WaitForDeviceRemoval's CM_NOTIFY_ACTION_DEVICEINSTANCEREMOVED
        // event). PadForge's contract: "Dispose returns when teardown is
        // complete": is enforced primarily by RemoveDevice's
        // WaitForDeviceRemoval inside TeardownController, but if that wait
        // ever returns early (timeout, unexpected exception, future
        // regression), this gate prevents a new SetupController for the
        // same index from racing the prior teardown's kernel cascade and
        // creating a duplicate. Initial gate state is signaled, so the
        // first SetupController for an index never blocks. After a
        // successful TeardownController, the gate is Set in its finally
        // block. No-op when no teardown was in flight.
        WaitForPriorTeardown(controllerIndex);

        var setupTotalSw = Stopwatch.StartNew();
        LogDiag($">>> SETUP  ENTER ctrl={controllerIndex} profile={profile.Id} vid=0x{profile.VendorId:X4} pid=0x{profile.ProductId:X4} path={plan.Path} enumerator={plan.Enumerator ?? "-"} xusb_companion={plan.XusbCompanion} identity={identity}");
        string? returnedId = null;
        bool configWritten = false;
        try {
        using var _total = new TimingScope(controllerIndex, profile.Id, "TOTAL");

        // A companion an earlier life of this identity left on another
        // index goes before the slot count, so the count does not include it.
        if (plan.XusbCompanion)
            RemoveCompanionOnOtherIndex(identity.Token, controllerIndex);

        // Snapshot XInput slot count BEFORE any setup so the post-setup wait
        // can detect the new claim. Sony / generic profiles get -1 (skip).
        // Perf audit 2026-07-21: gate on the XInput-participating shapes,
        // not raw Microsoft VID. SideWinder (045E, no companion, no upper
        // filter) never claims a slot and paid the full 500 ms wait on
        // every create.
        int slotsBefore = plan.WaitsForXInputSlot ? CountConnectedXInputSlots() : -1;
        bool xinputFull = slotsBefore >= 4;

        // ── Step 0: pre-flight environment ───────────────────────────────
        using (var _ts = new TimingScope(controllerIndex, profile.Id, "0.shm"))
        {
            BeforeInputMapping?.Invoke(controllerIndex);
            SharedMemoryIO.EnsureInputMapping(controllerIndex);
            SharedMemoryIO.WriteIdentityTag(controllerIndex, identity.Tag);
            SharedMemoryIO.PreparePidState(controllerIndex, profile.GetDescriptorBytes());
            try
            {
                SharedMemoryIO.EnsureOutputMapping(controllerIndex);
                SharedMemoryIO.MarkOutputStart(controllerIndex);
            }
            catch { }
        }

        // Once-per-session cleanup, for a program that creates without
        // calling InstallDriver first: the devices and ledger holds of
        // programs that have exited. HMContext runs it before the lease, so
        // here it finds it done. A running program's devices, in this
        // process or another, are never touched, and the phantom-record
        // cleanup runs behind OwnerSweep.CreateGate on a thread of its own.
        // This thread holds the gate's read side, so a cleanup started here
        // while the process exits would run none. HMContext's own call,
        // before the gate, has already started it.
        using (var _ts = new TimingScope(controllerIndex, profile.Id, "0.ghost_cleanup"))
            OwnerSweep.SessionSweepOnce();

        using (var _ts = new TimingScope(controllerIndex, profile.Id, "0.gameinput_svc"))
        {
            EnsureGameInputService();
            ApplyGameInputMapping(controllerIndex, profile);
        }

        // ── Step 1: per-instance registry config ────────────────────────
        using (var _ts = new TimingScope(controllerIndex, profile.Id, "1.instance_config"))
        {
            configWritten = true;
            WriteInstanceConfig(controllerIndex, profile, identity);
        }

        // ── Step 2: ensure driver is in the store ────────────────────────
        // The deploy gate: under the machine-wide deploy lock, after this
        // controller's record entry exists, so a deploy or package removal
        // of another program either finished before this create's PnP work
        // or saw the entry and left the driver alone (DriverDeploy).
        using (var _ts = new TimingScope(controllerIndex, profile.Id, "2.driver_install_check"))
        {
            var driverSw = Stopwatch.StartNew();
            bool deployed = DriverDeploy.EnsureForCreate(identity.Token);
            LogDiag($"    driver install check (deployed={deployed}) in {driverSw.ElapsedMilliseconds}ms");
        }

        // ── Step 3: create device(s) ────────────────────────────────────
        string? mainInstanceId = null;
        string? companionId = null;
        string? xusbCompanionId = null;
        void MakeXusbCompanion(string step)
        {
            var xusbSw = Stopwatch.StartNew();
            using (var _ts = new TimingScope(controllerIndex, profile.Id, step))
                xusbCompanionId = CreateXusbCompanion(controllerIndex, profile, plan, identity);
            LogDiag($"    CreateXusbCompanion -> {(xusbCompanionId ?? "(null)")} in {xusbSw.ElapsedMilliseconds}ms");
        }

        // An Xbox 360 pad: the companion first, and the HID parent below it.
        if (plan.CompanionAbove) MakeXusbCompanion("3.create_xusb_companion");

        if (plan.Path == PresentationPlan.CreatePath.XinputhidGamepad)
        {
            // xinputhid path: companion-only (no main HID device)
            var createSw = Stopwatch.StartNew();
            using var _ts = new TimingScope(controllerIndex, profile.Id, "3.create_gamepad_companion");
            companionId = CreateGamepadCompanion(controllerIndex, profile, plan, identity, created);
            LogDiag($"    CreateGamepadCompanion -> {(companionId ?? "(null)")} in {createSw.ElapsedMilliseconds}ms");
        }
        else if (plan.Path == PresentationPlan.CreatePath.OwnContainer)
        {
            // Plain HID: a software device in the controller's own
            // container. No device of another create is ever adopted: the
            // registration gate removes a prior life first.
            var createSw = Stopwatch.StartNew();
            using var _ts = new TimingScope(controllerIndex, profile.Id, "3.create_main_devnode");
            mainInstanceId = CreateSoftwareParent(controllerIndex, profile, plan, identity, "HID device",
                                                  profile.DeviceDescription ?? profile.ProductString ?? "HIDMaestro Device", created);
            LogDiag($"    CreateSoftwareParent -> {(mainInstanceId ?? "(null)")} in {createSw.ElapsedMilliseconds}ms");
        }
        else if (plan.Path == PresentationPlan.CreatePath.Root)
        {
            // A digitizer: create main device node
            var createSw = Stopwatch.StartNew();
            using var _ts = new TimingScope(controllerIndex, profile.Id, "3.create_main_devnode");
            var result = DeviceNodeCreator.CreateDeviceNode(profile, plan, controllerIndex, identity, registered: created);
            if (!result.Success || result.InstanceId == null)
            {
                LogDiag($"    DeviceNodeCreator.CreateDeviceNode FAILED after {createSw.ElapsedMilliseconds}ms");
                throw new InvalidOperationException(
                    $"DeviceNodeCreator.CreateDeviceNode failed for profile " +
                    $"'{profile.Id}' at index {controllerIndex}.");
            }
            mainInstanceId = result.InstanceId;
            LogDiag($"    CreateDeviceNode -> {mainInstanceId} in {createSw.ElapsedMilliseconds}ms");
        }

        // ── Step 4: wait for HID child + name finalization ───────────────
        bool childSeen = false;
        //    Old: Thread.Sleep(3000): fixed worst-case wait for PnP async install.
        //    New: poll for the HID child PDO to appear, then finalize names.
        //    On a warm-start machine this exits in <500ms instead of 3000ms.
        {
            using var _ts = new TimingScope(controllerIndex, profile.Id, "4.wait_hid_child");
            string? parentId = mainInstanceId ?? companionId;
            if (parentId != null)
            {
                var hidSw = Stopwatch.StartNew();
                var gotChild = WaitForHidChild(parentId, controllerIndex, timeoutMs: 10000);
                LogDiag($"    WaitForHidChild({parentId}) -> {gotChild} in {hidSw.ElapsedMilliseconds}ms");
                if (gotChild == StartWait.Failed) throw StartError(parentId, controllerIndex);
                childSeen = gotChild == StartWait.Done;
            }
        }
        // A Bluetooth Xbox pad: its game controller collection under
        // xinputhid, past the installs that can take xinputhid's name from
        // it.
        if (plan.XinputhidOnParent && companionId != null)
        {
            using var _ts = new TimingScope(controllerIndex, profile.Id, "4.settle_xinput_pad");
            companionId = SettleXinputPad(controllerIndex, companionId,
                () => CreateGamepadCompanion(controllerIndex, profile, plan, identity, created));
        }
        // The device node's name, which the parent and any XUSB companion
        // take, and the HID device's, which the HID child takes: the
        // profile's hidDeviceDescription, and without one the name Windows
        // gives it, as a real device's HID device has. The HID child is the
        // node Windows.Gaming.Input names the controller by.
        // A real Bluetooth Xbox pad's node is xinputhid.inf's "Bluetooth
        // XINPUT compatible input device" and its HID child input.inf's
        // "HID-compliant game controller".
        string displayName = profile.DeviceDescription ?? profile.ProductString ?? "Controller";
        string? hidName = profile.HidDeviceDescription;

        // Apply names directly to the parent we just created. We already have
        // the instance ID from CreateDeviceNode/CreateGamepadCompanion, so the
        // pre-v1.3.0-T9 enumerator walk that scanned SWD\ + ROOT\ subtrees
        // matching Device Parameters\ControllerIndex is pure overhead: it
        // was finding the same devnode every time. SetAllNamingProperties is
        // a strict superset of FixHidChildNames (BusReportedDeviceDesc +
        // FriendlyName + DeviceDesc on root + first HID child), so dropping
        // the prior FixHidChildNames pre-call here is also a clean win.
        {
            using var _ts = new TimingScope(controllerIndex, profile.Id, "4.set_names_root");
            string? parentForNaming = mainInstanceId ?? companionId;
            if (parentForNaming != null)
                try { DeviceProperties.SetAllNamingProperties(parentForNaming, displayName, hidName); }
                catch { }
        }

        // Final name fix: poll for the device to be fully started (DN_STARTED)
        // rather than a fixed 2000ms sleep. For xinputhid profiles this waits
        // for xinputhid to fully bind; for others it's typically instant.
        {
            using var _ts = new TimingScope(controllerIndex, profile.Id, "4.wait_started");
            string? parentId = mainInstanceId ?? companionId;
            if (parentId != null)
            {
                string? hidChildId = DeviceManager.GetHidChildId(parentId);
                if (hidChildId != null)
                {
                    if (WaitForDeviceStarted(hidChildId, parentId, controllerIndex, timeoutMs: 5000) == StartWait.Failed)
                        throw StartError(parentId, controllerIndex, hidChildId);
                    // The child's first install, before the names below are
                    // written again and the controller is handed over: the
                    // install that follows a raw start restarts the child
                    // (AwaitCollectionInstalls). Measured 2026-11-19 in
                    // Windows Sandbox on 26100.9711 with a DualSense profile
                    // as that Windows' first game controller: the child
                    // required further installation 1 ms after its parent
                    // started and was configured and started again 75 ms on,
                    // while this create was still at work.
                    AwaitCollectionInstalls(parentId, controllerIndex, 1, nodeFailureThrows: false);

                    // Write ControllerIndex directly to the HID child's HW key
                    // so any future HID-child filter can read it without having
                    // to walk up to the parent devnode via DEVPKEY_Device_Parent.
                    // Robustness belt-and-suspenders: the parent walk works
                    // but this shortcut eliminates a failure mode if
                    // WdfDeviceQueryPropertyEx returns stale or missing parent
                    // data mid-enumeration.
                    try
                    {
                        string dpPath = $@"SYSTEM\CurrentControlSet\Enum\{hidChildId}\Device Parameters";
                        using var dpKey = Registry.LocalMachine.CreateSubKey(dpPath);
                        dpKey?.SetValue("ControllerIndex", controllerIndex, RegistryValueKind.DWord);
                    }
                    catch { /* non-fatal */ }
                }
            }
        }
        // v2.0.0: the driver that started the device serves this SDK's
        // protocol (decision (c)). A failed check throws, and the create's
        // cleanup removes the device.
        {
            string? parentId = mainInstanceId ?? companionId;
            if (parentId != null)
                CheckStartedDriver(controllerIndex, parentId, childSeen);
        }

        // Post-WaitForDeviceStarted name re-application: by this point the
        // HID class driver has bound and may have stomped on FriendlyName /
        // DeviceDesc with INF defaults; re-applying makes our names stick.
        // We have parentId already, so call directly instead of walking
        // SWD\ + ROOT\ enumerator subtrees by ControllerIndex.
        {
            using var _ts = new TimingScope(controllerIndex, profile.Id, "4.fix_hid_child_names_2");
            string? parentForRename = mainInstanceId ?? companionId;
            if (parentForRename != null)
                try { DeviceProperties.SetAllNamingProperties(parentForRename, displayName, hidName); }
                catch { }
        }

        // ── Step 5: bus type + companions ─────────────────────────────────
        using (var _ts = new TimingScope(controllerIndex, profile.Id, "5.set_bustype"))
            StampBusType(mainInstanceId ?? companionId, plan);

        // A pad that Windows.Gaming.Input reads on its companion, beside the
        // HID device the setup class above it takes out there.
        if (plan.WgiOnCompanion) MakeXusbCompanion("5.create_xusb_companion");

        // ── Step 6: final friendly name ──────────────────────────────────
        // T10: direct application on the specific instance IDs we created
        // instead of walking SWD\ + ROOT\ + HIDCLASS by ControllerIndex.
        // We have parentId (mainInstanceId or companionId) and (for
        // non-xinputhid Xbox profiles) xusbCompanionId. The original walk
        // applied to root + every child + every sibling; SetAllNamingProperties
        // applies to root + first HID child which covers the same naming
        // surface for our devices (single HID child, no second-level
        // grandchildren). Keep ApplyFriendlyNameForController as a fallback
        // commented out: easy revert if a future PnP edge surfaces a
        // device we missed here.
        using (var _ts = new TimingScope(controllerIndex, profile.Id, "6.apply_friendly_name"))
        {
            string? primaryId = mainInstanceId ?? companionId;
            if (primaryId != null)
                try { DeviceProperties.SetAllNamingProperties(primaryId, displayName, hidName); }
                catch { }
            if (xusbCompanionId != null && xusbCompanionId != primaryId)
                try { DeviceProperties.SetAllNamingProperties(xusbCompanionId, CompanionName(profile, plan), hidName); }
                catch { }
        }

        // ── Step 7: wait for XInput slot claim ───────────────────────────
        // Without this, xinputhid (slow) and our XUSB companion (fast) race
        // for slot 0 and the slot order does NOT match the creation order.
        // Only Xbox-VID profiles touch XInput, so non-Xbox profiles skip the
        // wait entirely. When XInput is already full (4/4), we skip
        // gracefully: the controller is still visible via DI/HIDAPI/Browser.
        // Timeout is non-fatal: log only, never throw, to match the proven
        // pre-SDK test app behavior.
        if (slotsBefore >= 0 && !xinputFull)
        {
            using var _ts = new TimingScope(controllerIndex, profile.Id, "7.wait_xinput_slot_claim");
            var sw = Stopwatch.StartNew();
            int slotsAfter = slotsBefore;
            // v1.3.0: short-circuit when XInput is already at the 4-slot
            // cap before we even started: there's no slot 5 to wait for.
            // Without this, every 5th-onward Xbox-family create burns the
            // full 15 s budget waiting for the impossible. The controller
            // is still functional via DI/HIDAPI/Browser/WGI; it just
            // doesn't get an XInput slot. Same outcome, 15 s faster.
            if (slotsBefore >= 4)
            {
                LogDiag($"    XInput slot wait: skipped (slotsBefore={slotsBefore} already at cap)");
            }
            else
            {
                // v1.3.2: budget 500 ms (was 15 s). The slot-claim
                // distribution is bimodal: in the working case xinputhid
                // publishes the new slot in <100 ms (typical observation:
                // ~65 ms for Xbox 360 wired, ~3-10 ms for Xbox Series BT;
                // atom Z8350 worst-case healthy was ~90 ms). In the stuck-
                // allocator case (kernel state issue, prior-session residue,
                // xinputhid recovering from a prior unbind) the slot never
                // comes, and the prior 15 s budget waited the full duration
                // only to log the failure. PadForge users observed 13-14 s
                // freeze on a single Xbox Series BT create when this hit.
                //
                // 500 ms is ~5x the slowest observed healthy-case slot
                // claim (with TimeoutScale.Apply, 1 s on atom: ~10x
                // healthy). User-validated: PadForge swaps and creates
                // are visibly instantaneous at this budget. The
                // regression battery's slot-wait timeout cases now cost
                // 500 ms each instead of 15 s: the user-perceived UX
                // win is unmistakable even though the battery's wall-
                // time delta is dominated by run-to-run noise.
                //
                // The failure mode is non-fatal: controller stays
                // functional via DI/HIDAPI/Browser/WGI when XInput
                // doesn't pick it up; XInput consumers see the slot
                // appear lazily on their next poll cycle.
                //
                // 10 ms poll cadence; CountConnectedXInputSlots is 4
                // XInputGetState P/Invokes (~few hundred µs total).
                int slotWaitBudget = TimeoutScale.Apply(500);
                while (sw.ElapsedMilliseconds < slotWaitBudget)
                {
                    slotsAfter = CountConnectedXInputSlots();
                    if (slotsAfter > slotsBefore) break;
                    Thread.Sleep(10);
                }
                LogDiag($"    XInput slot wait: before={slotsBefore} after={slotsAfter} in {sw.ElapsedMilliseconds}ms (budget={slotWaitBudget}ms)");
                if (slotsAfter == slotsBefore)
                    LogDiag($"    XInput slot wait TIMEOUT: xinputhid did not publish a slot. Controller still functional via DI/HIDAPI/Browser/WGI; XInput consumers may see it appear lazily on next poll.");
            }
        }

        // ── Step 8: an install that can still restart a HID collection ───
        if ((mainInstanceId ?? companionId) is { } made) AwaitPendingRestarts(made);

        // Return main instance ID, or companion ID for companion-only profiles
        returnedId = mainInstanceId ?? companionId;
        return returnedId;
        }
        catch (Exception e) when (RefusedBeforeDevices(e))
        {
            // A refusal: a running program started on this index during
            // the create (SharedMemoryIO.EnsureInputMapping), holds the
            // ParentIdPrefix this identity derives
            // (DeviceManager.ClearParentIdPrefixRivals). Each comes before
            // this create made a device. Only what this call wrote goes.
            // TeardownController would remove every device and the
            // configuration on the index, and those can be the other
            // program's.
            LogDiag($"    SETUP  REFUSED ctrl={controllerIndex}: releasing only this create's state");
            try { SharedMemoryIO.DestroyController(controllerIndex); } catch { }
            try { RegistryLedger.Release(controllerIndex); } catch { }
            if (configWritten)
                DeleteInstanceConfig(controllerIndex);
            throw;
        }
        finally {
            LogDiag($"<<< SETUP  EXIT  ctrl={controllerIndex} returnedId={(returnedId ?? "(null)")} total={setupTotalSw.ElapsedMilliseconds}ms");
        }
    }

    // ════════════════════════════════════════════════════════════════════
    //  v2.0.0: the start and the driver's half of the version contract
    // ════════════════════════════════════════════════════════════════════

    /// <summary>A refusal that comes before a create makes any device: a
    /// resource another running program holds. Its cleanup takes back what
    /// the create wrote and never removes devices by the index, which can be
    /// another program's.</summary>
    internal static bool RefusedBeforeDevices(Exception e) => e is HMResourceInUseException;

    /// <summary>How a wait for a device ended.</summary>
    internal enum StartWait { Done, Failed, TimedOut }

    /// <summary>A devnode's presence, status and problem number
    /// (CM_Get_DevNode_Status). A check replaces it to give the waits a
    /// device of its own.</summary>
    internal static Func<string, (bool Present, uint Status, uint Problem)> DevnodeStatus = ReadDevnodeStatus;

    /// <summary>The HID child a parent devnode has, or null.</summary>
    internal static Func<string, string?> HidChildOf = DeviceManager.GetHidChildId;

    /// <summary>The driver's half of an index's version section
    /// (<see cref="SharedMemoryIO.DriverHalf"/>).</summary>
    internal static Func<int, (int Protocol, int ProtocolMin, Version? Version, int ConfigError)> DriverHalf = SharedMemoryIO.DriverHalf;

    /// <summary>True when the devnode is one Windows will remove
    /// (DN_WILL_BE_REMOVED), as a life surprise removed while a program
    /// keeps its HID child open leaves it. A normal locate need not find
    /// such a devnode, so it is located as a phantom too, and the status
    /// call answers only for a devnode in the tree. A check replaces
    /// it.</summary>
    internal static Func<string, bool> RemovalPending = instanceId =>
        CM_Locate_DevNodeW(out uint devInst, instanceId, 1 /*CM_LOCATE_DEVNODE_PHANTOM*/) == 0
        && CM_Get_DevNode_Status(out uint status, out _, devInst, 0) == 0
        && (status & DN_WILL_BE_REMOVED) != 0;

    private static (bool Present, uint Status, uint Problem) ReadDevnodeStatus(string instanceId)
    {
        if (CM_Locate_DevNodeW(out uint devInst, instanceId, 0) != 0) return (false, 0, 0);
        return CM_Get_DevNode_Status(out uint status, out uint problem, devInst, 0) == 0 ? (true, status, problem) : (false, 0, 0);
    }

    // Problem numbers a failed add or start leaves (cfg.h): the device
    // stays down until something restarts it, so a wait need not run out.
    // cfg.h:77, 98, 104, 106 and 110: a failed start, add or DriverEntry, a
    // driver that did not load, and one that failed after it started, as a
    // crashed UMDF host leaves its device.
    private const uint CM_PROB_FAILED_INSTALL = 28;
    private const uint CM_PROB_FAILED_START = 10, CM_PROB_FAILED_ADD = 31, CM_PROB_FAILED_DRIVER_ENTRY = 37,
        CM_PROB_DRIVER_FAILED_LOAD = 39, CM_PROB_FAILED_POST_START = 43;

    /// <summary>The device's driver failed its add or start: the devnode
    /// reports one of the problems above, or the driver set its error word
    /// in the controller's version section. A record Windows flagged for
    /// reinstall (CONFIGFLAG_REINSTALL, which it sets when the driver
    /// package the record named is removed, as a full sweep removes it)
    /// comes back reporting CM_PROB_REINSTALL and then a failed start until
    /// the install it queues restarts it. So while Windows has a device
    /// installation pending a failed start is not yet final. With
    /// <paramref name="final"/>, for a wait whose time ran out, any problem
    /// the devnode reports is the verdict: a held failure whose queued
    /// install then failed reads CM_PROB_FAILED_INSTALL (28), or still
    /// CM_PROB_REINSTALL (18) when Windows put the install off, and neither
    /// device starts on its own.</summary>
    private static bool StartFailed(string instanceId, int controllerIndex, bool final = false)
    {
        if (DriverHalf(controllerIndex).ConfigError != 0) return true;
        var (present, status, problem) = DevnodeStatus(instanceId);
        // The devnode of a life that ended by surprise removal while a
        // program kept its HID child open: Windows "will send the remove
        // IRP for the child device" only "when all handles to the child
        // device are closed" ("Removing a Device in a Function Driver"), and
        // until then a create at the same instance id gets that devnode,
        // which never starts again. Measured 2026-10-19: DN_WILL_BE_REMOVED,
        // not started, no child, until the holder closed its handle.
        if (RemovalPending(instanceId)) return true;
        if (!present || (status & DN_HAS_PROBLEM) == 0) return false;
        if (final) return true;
        return IsFailedStart(problem) && !DeviceManager.InstallsPending();
    }

    private static bool IsFailedStart(uint problem) =>
        problem is CM_PROB_FAILED_START or CM_PROB_FAILED_ADD or CM_PROB_FAILED_DRIVER_ENTRY
            or CM_PROB_DRIVER_FAILED_LOAD or CM_PROB_FAILED_POST_START;

    /// <summary><see cref="StartFailed"/> for a wait on a device that can
    /// refuse a start itself. A USB/IP device whose record holds another
    /// profile's xinputhid values refuses that start, is unplugged, and is
    /// plugged in again with its own (<see cref="Usbip.UsbipEmulatedDevice"/>).
    /// From the refusal to the start it then takes,
    /// <paramref name="settling"/> answers true and a failed start is no
    /// verdict. The devnode is read before the answer: the device settles
    /// before it refuses, so the look that finds the refused start's problem
    /// finds the answer true. A thread held up between the two reads can
    /// miss the whole re-plug, so the verdict takes a second look 25 ms
    /// later: a device whose start failed stays failed, and one plugged in
    /// again has started by then or settles. Without
    /// <paramref name="settling"/>, for a device that refuses no start, the
    /// first look is the verdict.</summary>
    private static bool StartVerdict(string instanceId, int controllerIndex, Func<bool>? settling, bool final = false)
    {
        if (!StartFailed(instanceId, controllerIndex, final)) return false;
        if (settling == null) return true;
        if (settling()) return false;
        Thread.Sleep(25);
        return StartFailed(instanceId, controllerIndex, final) && !settling();
    }

    /// <summary>The ROOT path's wait for its HID child, inside
    /// <see cref="DeviceNodeCreator.CreateDeviceNode"/>: Windows' enumeration
    /// notification wakes it as the child appears, and a failed start ends it
    /// within one 25 ms re-check, so step 4 meets the failure at once. True
    /// when the child appeared. A field, so a check gives it a machine.</summary>
    internal static Func<string, int, bool> RootChildWait = (instanceId, controllerIndex) =>
        DeviceManager.WaitForHidChild(instanceId, 5000, () => StartFailed(instanceId, controllerIndex));

    /// <summary>The XUSB companion's wait for its XUSB interface, in
    /// <see cref="CreateXusbCompanion"/>: ends as the interface arrives, or
    /// within one 25 ms re-check of a failed start. True when the
    /// interface is there. A field, so a check gives it a machine.</summary>
    internal static Func<string, int, bool> CompanionInterfaceWait = (instanceId, controllerIndex) =>
        DeviceManager.WaitForDeviceInterface(instanceId, XusbInterfaceGuid, 5000, () => StartFailed(instanceId, controllerIndex));

    /// <summary>The XUSB companion's restart between its waits. A field, so
    /// a check counts the restarts.</summary>
    internal static Func<string, bool> CompanionRestart = DeviceManager.RestartDevice;

    /// <summary>Three waits for the companion's XUSB interface, with a
    /// restart after each wait that ends without it. A companion whose start
    /// failed fails the create, as the HID device's start does: a restart
    /// does not mend a failed add or start. While Windows has an
    /// installation pending the failure is not final (StartFailed). The
    /// last wait's verdict is final and reads the devnode as that wait left
    /// it, before the last restart: Learn's CM_Enable_DevNode page does not
    /// say the call returns only once the start it begins has ended. A
    /// companion that never publishes the interface and shows no problem
    /// lets the create go on, and step 7 logs the XInput slot that never
    /// came.</summary>
    internal static void AwaitCompanionInterface(string xusbInstId, int controllerIndex)
    {
        for (int attempt = 0; attempt < 3; attempt++)
        {
            if (CompanionInterfaceWait(xusbInstId, controllerIndex)) return;
            if (StartFailed(xusbInstId, controllerIndex, final: attempt == 2))
                throw StartError(xusbInstId, controllerIndex);
            CompanionRestart(xusbInstId);
        }
    }

    /// <summary>The value a driver's error word names (driver.h
    /// HIDMAESTRO_CONFIG_ERROR_*).</summary>
    internal static string ConfigErrorValue(int error) => error switch
    {
        1 => "FeatureAnswers",
        2 => "CachedInputReportIds",
        3 => "LiveFeatureReport",
        _ => $"error {error}",
    };

    /// <summary>What a program can do about a device that started on a
    /// driver older than this SDK's.</summary>
    private const string OlderDriverAdvice =
        "A program built on an older release set its driver up during this create. Create the controller again, " +
        "and Windows installs this SDK's driver for it.";

    /// <summary>What a failed start throws: an
    /// <see cref="HMDriverVersionException"/> naming the value when the
    /// driver set its error word, else the devnode's problem. With the HID
    /// child's instance ID, a child that failed while its parent started is
    /// the device named.</summary>
    internal static Exception StartError(string instanceId, int controllerIndex, string? childId = null)
    {
        var half = DriverHalf(controllerIndex);
        // The failed device's problem code goes in either message, the
        // record of which failure Windows saw (cfg.h): the parent's when it
        // has one, else the child's.
        var (_, _, problem) = DevnodeStatus(instanceId);
        if (problem == 0 && childId != null && DevnodeStatus(childId) is (_, _, not 0) failedChild)
        {
            instanceId = childId;
            problem = failedChild.Problem;
        }
        if (half.ConfigError != 0)
        {
            // A driver of an older release ran because a program built on it
            // set it up during this create (DriverDeploy.RefreshRecord). A
            // newer one is kept (DriverDeploy.Run), and one of this release
            // reads what this SDK writes.
            var ours = DriverDeploy.EmbeddedDriver().Release;
            var theirs = half.Version is { } hv ? new Version(hv.Major, hv.Minor, Math.Max(0, hv.Build)) : null;
            string advice = theirs == null || theirs < ours
                ? " " + OlderDriverAdvice
                : theirs > ours
                    ? " That driver is newer and is never replaced by this SDK's: use an SDK of its release."
                    : "";
            return new HMDriverVersionException(HMDriverVersionProblem.ValueNotRead,
                $"The HIDMaestro driver {half.Version?.ToString() ?? "(no version written)"} could not read the value " +
                $"{ConfigErrorValue(half.ConfigError)} this create wrote for {instanceId}, so the device did not start " +
                $"(problem code {problem}) and the create removed it.{advice}",
                half.Version ?? new Version(0, 0, 0), DriverDeploy.MinimumDriverVersion, new[] { instanceId });
        }
        if (RemovalPending(instanceId))
            return new InvalidOperationException(
                $"The device {instanceId} is still its previous life's, which Windows removes once no program holds its " +
                "HID child open. A program still holds it, so this create cannot start it. Create again once that " +
                "program lets go, as it does when its reads of the child fail.");
        return new InvalidOperationException($"The device {instanceId} failed its start, problem code {problem}.");
    }

    /// <summary>After the device started: its driver must serve this SDK's
    /// protocol, <see cref="SharedMemoryIO.SDK_PROTOCOL"/>, within its range
    /// from <c>DriverProtocolMin</c> to <c>DriverProtocol</c>, so a
    /// mis-stamped driver or a later one that dropped protocol 4 is refused
    /// rather than passing a check of the maximum alone. A driver that wrote
    /// no section passes only where the add may not have run yet
    /// (<paramref name="acceptNoSection"/>, <see cref="CheckStartedDriver"/>).</summary>
    internal static void CheckDriverHalf(int controllerIndex, string instanceId, bool acceptNoSection)
    {
        var half = DriverHalf(controllerIndex);
        if (half.ConfigError != 0) throw StartError(instanceId, controllerIndex);
        if (half.Protocol == 0 && acceptNoSection) return;
        if (half.ProtocolMin <= SharedMemoryIO.SDK_PROTOCOL && SharedMemoryIO.SDK_PROTOCOL <= half.Protocol) return;
        string range = half.Protocol == 0 ? "wrote no protocol" : $"serves protocols {half.ProtocolMin} to {half.Protocol}";
        // A driver whose oldest protocol is past this SDK's is newer, and a
        // newer driver is never replaced by an older SDK's.
        string advice = half.ProtocolMin > SharedMemoryIO.SDK_PROTOCOL
            ? "That driver is newer and is never replaced by this SDK's: use an SDK of its release."
            : OlderDriverAdvice;
        throw new HMDriverVersionException(HMDriverVersionProblem.ProtocolNotServed,
            $"The HIDMaestro driver {half.Version?.ToString() ?? "of an older release"} on {instanceId} {range}, " +
            $"and this SDK speaks protocol {SharedMemoryIO.SDK_PROTOCOL}. The create removed the device. {advice}",
            half.Version ?? new Version(0, 0, 0), DriverDeploy.MinimumDriverVersion, new[] { instanceId });
    }

    /// <summary>The protocol check of a started create. The driver writes its
    /// half at add, before HID class makes the child, so with the child seen
    /// a driver that wrote nothing is an older one. With no child seen
    /// within the wait the add may not have run yet: an empty section
    /// passes, and a written range without protocol 4 still fails.</summary>
    internal static void CheckStartedDriver(int controllerIndex, string parentId, bool childSeen) =>
        CheckDriverHalf(controllerIndex, parentId, acceptNoSection: !childSeen);

    /// <summary>
    /// Polls for a HID child PDO to appear under the given parent devnode.
    /// Replaces fixed Thread.Sleep calls with an event-driven poll that exits
    /// as soon as the condition is met. On fast machines this returns in
    /// &lt;100ms; on slow machines it adapts up to the timeout. v2.0.0: it
    /// also ends at once when the parent's driver failed its start, which
    /// <paramref name="settling"/> can hold off (<see cref="StartVerdict"/>).
    /// </summary>
    internal static StartWait WaitForHidChild(string parentInstanceId, int controllerIndex, int timeoutMs, Func<bool>? settling = null)
    {
        // v1.3.0 wip 12 kept this poll after the diag log showed
        // DeviceManager.WaitForHidChild returning False at once. That was
        // the registration failing on a misdeclared CM_NOTIFY_FILTER (432
        // bytes, refused as CR_INVALID_DATA), not a race with xinputhid,
        // and is fixed in DeviceManager. The poll stays: the 25 ms cadence
        // vs the v1.2.x 100 ms one saves up to 75 ms per controller after
        // the child appears.
        int budget = TimeoutScale.Apply(timeoutMs);
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < budget)
        {
            if (HidChildOf(parentInstanceId) != null)
                return StartWait.Done;
            if (StartVerdict(parentInstanceId, controllerIndex, settling))
                return StartWait.Failed;
            Thread.Sleep(25);
        }
        return StartVerdict(parentInstanceId, controllerIndex, settling, final: true) ? StartWait.Failed : StartWait.TimedOut;
    }

    /// <summary>
    /// Polls for a device to reach DN_STARTED status (driver fully bound and
    /// device functional). Replaces fixed Thread.Sleep calls that waited for
    /// xinputhid or other upper filters to finish binding. v2.0.0: it also
    /// ends at once on a failed start of the device or of its parent's
    /// driver, which <paramref name="settling"/> can hold off
    /// (<see cref="StartVerdict"/>).
    /// </summary>
    internal static StartWait WaitForDeviceStarted(string instanceId, string parentInstanceId, int controllerIndex, int timeoutMs,
                                                   Func<bool>? settling = null)
    {
        // A poll loop. Windows does report a start
        // (CM_NOTIFY_ACTION_DEVICEINSTANCESTARTED), but this poll carries the
        // measured create timings. v1.3.0: tighter poll cadence (25 ms vs 100 ms)
        // reduces the worst-case tail wait from ~99 ms to ~24 ms after
        // the device actually starts. The 75 ms saved on every Xbox-family
        // create adds up across multi-controller batches.
        int budget = TimeoutScale.Apply(timeoutMs);
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < budget)
        {
            var (present, status, _) = DevnodeStatus(instanceId);
            if (present && (status & DN_STARTED) != 0)
                return StartWait.Done;
            if (StartVerdict(instanceId, controllerIndex, settling) || StartVerdict(parentInstanceId, controllerIndex, settling))
                return StartWait.Failed;
            Thread.Sleep(25);
        }
        return StartVerdict(instanceId, controllerIndex, settling, final: true) || StartVerdict(parentInstanceId, controllerIndex, settling, final: true)
            ? StartWait.Failed : StartWait.TimedOut;
    }

    /// <summary>Count XInput slots currently reporting connected. Used by
    /// SetupController to wait for the slot claim after each Xbox controller
    /// is created so multi-Xbox setups get deterministic slot ordering.</summary>
    private static int CountConnectedXInputSlots()
    {
        int count = 0;
        for (uint slot = 0; slot < 4; slot++)
            if (XInputGetState(slot, out _) == 0) count++;
        return count;
    }

    [LibraryImport("xinput1_4.dll")]
    private static partial uint XInputGetState(uint dwUserIndex, out _XINPUT_STATE pState);

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct _XINPUT_GAMEPAD
    {
        public ushort wButtons; public byte bLeftTrigger; public byte bRightTrigger;
        public short sThumbLX; public short sThumbLY; public short sThumbRX; public short sThumbRY;
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct _XINPUT_STATE
    {
        public uint dwPacketNumber; public _XINPUT_GAMEPAD Gamepad;
    }

    // ════════════════════════════════════════════════════════════════════
    //  TeardownController
    // ════════════════════════════════════════════════════════════════════

    public static void TeardownController(int controllerIndex, string? instanceId, string? ownToken)
        => TeardownController(controllerIndex, instanceId, ownToken, skipOrphanSweep: false);

    /// <summary>Internal overload used by HMContext.Dispose's parallel batch
    /// teardown to skip the system-wide HID orphan sweep on every controller.
    /// The sweep is idempotent but expensive: running it once at the end of
    /// the batch (instead of N times concurrently) is a clean win.
    /// <paramref name="ownToken"/> is the controller's identity token, by
    /// which the walks below tell its devices from another controller's
    /// (<see cref="RemoveOnIndex"/>). Null takes every device on the index
    /// for its own.</summary>
    internal static void TeardownController(int controllerIndex, string? instanceId, string? ownToken, bool skipOrphanSweep)
    {
        var totalSw = Stopwatch.StartNew();
        LogDiag($">>> TEARDOWN ENTER ctrl={controllerIndex} instanceId={instanceId ?? "(null)"}");

        // Acquire the per-controllerIndex teardown gate IMMEDIATELY at entry.
        // SetupController for the same index will block on this gate at its
        // own entry until we Set it again at the END of this function. This
        // is the contract enforcement: no SetupController for index N can
        // proceed while a TeardownController for index N is still in flight,
        // even if HMController.Dispose returned early to the caller. Released
        // in finally below.
        BeginTeardownGate(controllerIndex);

        try
        {

        // Capture the HID children of the parent BEFORE any removal step,
        // the surprise removal below included.
        // Once the parent goes, CM_Get_Child / CM_Get_Sibling on it stops
        // working: so any explicit per-child cleanup needs the list in
        // hand first. Covers issue #11 (xbox-360-wired orphan that
        // v1.1.17's post-teardown orphan-sweep was missing because its
        // ROOT parent was still lingering as phantom when the sweep ran).
        List<string> preCapturedHidChildren = new List<string>();
        if (!string.IsNullOrEmpty(instanceId))
        {
            try { preCapturedHidChildren = DeviceManager.GetAllHidChildIds(instanceId!); }
            catch { preCapturedHidChildren = new List<string>(); }
        }
        LogDiag($"    pre-captured HID children: {preCapturedHidChildren.Count}");
        foreach (var c in preCapturedHidChildren) LogDiag($"      child: {c}");

        // A UMDF2 device the SDK registered under ROOT is first asked to go
        // as Safely Remove Hardware asks (DeviceManager.QueryRemoveSubtree):
        // every program that watches it closes its handles before the
        // removal, Windows' input stack for a keyboard or mouse among them.
        // A program that holds a HID child open without watching refuses,
        // and then the device leaves as an unplugged device does: its driver
        // fails it, and Windows removes it with its HID children by surprise
        // removal, which no open handle can refuse. A watcher closes later
        // after a surprise removal than after a query, and on 2026-10-19 a
        // create of the same identity in that gap got the old devnode back
        // and failed (S70: Logitech mice, held by Logitech's lighting
        // service). The removals below then remove the device and the
        // records once it is down. The driver answers as soon as it has
        // failed its device, and Windows takes the device down after it: on
        // the development laptop on 2026-10-25 a keyboard's first HID child
        // was still in the tree at its SetupDiRemoveDevice 9 ms after the
        // answer. So the removals wait for it (DeviceManager.WaitSurpriseRemoval).
        // A driver before protocol 5 does not answer the request, and the
        // device and its records then stay, as for any removal a program
        // refuses (DeviceManager.RemoveDevice).
        if (instanceId != null && instanceId.StartsWith(@"ROOT\", StringComparison.OrdinalIgnoreCase))
        {
            var querySw = Stopwatch.StartNew();
            bool queried = false;
            string veto = "";
            try { queried = DeviceManager.QueryRemoveSubtree(instanceId, out veto); }
            catch (Exception ex) { veto = ex.Message; }
            LogDiag($"    removal query of {instanceId}: {(queried ? "removed" : "refused, " + veto)} in {querySw.ElapsedMilliseconds}ms");
            if (!queried)
            {
                var failSw = Stopwatch.StartNew();
                bool failed = SharedMemoryIO.RequestSurpriseRemoval(controllerIndex, TimeoutScale.Apply(2000));
                LogDiag($"    surprise removal requested of {instanceId}: {(failed ? "the driver failed its device" : "no answer")} in {failSw.ElapsedMilliseconds}ms");
                if (failed)
                {
                    bool down = DeviceManager.WaitSurpriseRemoval(instanceId, preCapturedHidChildren, DeviceManager.SurpriseRemovalWaitMs);
                    LogDiag($"    surprise removal of {instanceId}: {(down ? "down" : "still up")} after {failSw.ElapsedMilliseconds}ms");
                }
            }
        }

        try { SharedMemoryIO.DestroyController(controllerIndex); } catch { }

        // The controller's software devices, for the look at the end.
        var software = new List<string>();

        // Close all SwDeviceCreate-owned handles for this controller FIRST.
        // SwDeviceCreate-managed devices (an xinputhid pad's parent at
        // SWD\HIDMAESTRO_VID_*_PID_*&IG_00 or a Bluetooth segment with
        // &IG_00, a plain device's at SWD\VID_*&PID_* or a Bluetooth segment,
        // an Xbox 360 pad's at SWD\VID_*&PID_*&REV_*&IG_00, and the XUSB
        // companion at SWD\HIDMAESTRO\<token>) clean up properly
        // only when their HSWDEVICE handle is released. Calling DIF_REMOVE on
        // a Sw-created devnode FIRST leaves the SWDEVICE kernel refcount
        // dangling: the devnode goes from PnP but the kernel-side state
        // (interface-class registrations, slot-allocator entries) lingers.
        // SwDeviceClose
        // first triggers Windows' clean cascade: devnode removal +
        // interface-class cleanup + HID children cascade-remove + Sw kernel
        // state released, in the correct order.
        //
        // On process exit, Windows handles all of this for free regardless
        // of user-mode order: that's why baseline tests (create N → exit)
        // pass even with the wrong order. Mid-process live profile swaps
        // (HMController.Dispose followed immediately by CreateController
        // for a different profile at the same ControllerIndex) require the
        // explicit ordering, otherwise the prior controller's Sw-managed
        // devnodes leave zombies that occupy XInput slots forever.
        if (!string.IsNullOrEmpty(instanceId))
        {
            // forceFallbacks: this is the live-swap teardown path. We must
            // leave nothing behind: if the old device persists as a phantom,
            // its driver's WUDFHost kept alive by it, CM IOCTLs keep being
            // served, and the new controller at the same ControllerIndex
            // shares Global\HIDMaestroOutput{N} with the zombie, surfacing
            // the zombie's rumble publishes on the new controller's SDK
            // (observed: XInput rumble bleeding onto a DS4 after live-swap
            // from xbox-360-wired, because the prior Xbox 360 HIDMAESTRO
            // failed to tear down in default-mode and the Xbox UI's Guide
            // haptic kept poking its XUSB interface).
            //
            // SwD-enumerated parents (every device's but a digitizer's) go
            // through SwdDeviceFactory.Remove
            // (lifetime-downgrade + SwDeviceClose) inside RemoveDevice's SWD\
            // branch. A digitizer's ROOT parent takes the DIF_REMOVE path.
            //
            // timeoutMs=120000: the removal of xbox-series-xs-bt takes 68 to
            // 93 ms on a Legion Pro 7 (2026-12-27), but on heavily loaded or
            // slow user machines (low-end CPU + many active HID stacks +
            // Windows running PnP coinstaller work in parallel) the cascade
            // can stretch much further. A 5s or even 15s timeout is a hard
            // error mode: RemoveDevice returns with goneAfterDif=false and
            // the caller moves on while the kernel
            // is still cleaning up, breaking PadForge's "Dispose returns
            // when teardown is fully complete" contract. 120s is the
            // historical pre-regression value: generous enough that real
            // cascades always finish inside it, capped so a truly hung
            // kernel doesn't block forever.
            if (instanceId.StartsWith(@"SWD\", StringComparison.OrdinalIgnoreCase)) software.Add(instanceId);
            var parentSw = Stopwatch.StartNew();
            bool parentRemoved = false;
            // This catch and the teardown's others below log every failure and
            // go on, a PnpLockBusyException included. During the exit the
            // refusal is counted (DeviceManager.LockTakesRefusedHere) and the
            // lease stays. Outside it, each later RemoveDevice here waits for
            // the lock again, up to ten minutes for each child and candidate.
            try { parentRemoved = DeviceManager.RemoveDevice(instanceId!, timeoutMs: 120_000, forceFallbacks: true); }
            catch (Exception ex) { LogDiag($"    parent RemoveDevice EXCEPTION: {ex.Message}"); }
            LogDiag($"    parent RemoveDevice({instanceId}) returned {parentRemoved} after {parentSw.ElapsedMilliseconds}ms");

            // Now explicitly remove each captured HID child. If Windows
            // already cascade-removed them (typical for Sw-managed parents
            // after SwDeviceClose, or for ROOT parents after DIF_REMOVE),
            // these calls are harmless no-ops. If cascade failed or is
            // still in flight, this ensures the child is cleanly torn down
            // rather than lingering as an enumerable-but-unusable PDO.
            foreach (var childId in preCapturedHidChildren)
            {
                var childSw = Stopwatch.StartNew();
                bool childRemoved = false;
                try { childRemoved = DeviceManager.RemoveDevice(childId, timeoutMs: 120_000, fast: true, forceFallbacks: true); }
                catch (Exception ex) { LogDiag($"    child RemoveDevice EXCEPTION ({childId}): {ex.Message}"); }
                LogDiag($"    child RemoveDevice({childId}) returned {childRemoved} after {childSw.ElapsedMilliseconds}ms");
            }
        }

        // Scan the parents of xinputhid pads and Xbox 360 pads (VID_*&IG_00)
        // that the removal above missed.
        // Sweep SWD (new) + ROOT (legacy) + HID (xinputhid synthesizes
        // multiple top-level HID collections per parent: when one
        // survives the kernel cascade after SwDeviceClose, the surviving
        // sibling under HID\HIDMAESTRO_VID_*_PID_*&IG_00 must be reaped
        // by ControllerIndex match here, otherwise it lingers as a
        // duplicate XInput slot until reboot. Live-swap repro: Series BT
        // → Xbox 360 wired → Series BT was leaving a HID child orphan
        // that no other sweep caught).
        foreach (var enumRoot in new[] { "SWD", "ROOT", "HID" })
        {
            try
            {
                using var enumKey = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Enum\{enumRoot}");
                if (enumKey == null) continue;
                foreach (var sub in enumKey.GetSubKeyNames())
                {
                    // A Bluetooth Xbox pad's parent carries no &IG_00 since
                    // 2.4.4: xinputhid on it gives the name to the child.
                    if (!sub.Contains("&IG_00", StringComparison.OrdinalIgnoreCase)
                        && !(enumRoot == "SWD" && PresentationPlan.IsBluetoothParent(sub))) continue;
                    using var vidKey = enumKey.OpenSubKey(sub);
                    if (vidKey == null) continue;
                    foreach (var instName in vidKey.GetSubKeyNames())
                    {
                        string candidate = $@"{enumRoot}\{sub}\{instName}";
                        using var dp = vidKey.OpenSubKey($@"{instName}\Device Parameters");
                        if (dp?.GetValue("ControllerIndex") is int ci && ci == controllerIndex)
                            RemoveOnIndex(candidate, ownToken, software, "IG_00 sweep");
                    }
                }
            }
            catch { }
        }

        // The XUSB companion, once no HID parent is under it (an Xbox 360
        // pad's is), and a backstop: scan and remove HIDMAESTRO devices by
        // ControllerIndex.
        // Sweep BOTH the SWD enumerator (post-slot-1-skip-fix path) and the
        // legacy ROOT enumerator (devices created by older versions still on
        // a pre-SWD install). Belt-and-suspenders against any path where
        // the per-controller teardown above missed an instance (e.g.,
        // crash recovery from a previous session, or hand-installed
        // legacy companions still on a pre-SWD layout).
        foreach (var enumRoot in new[] { "SWD", "ROOT" })
        {
            try
            {
                using var hmEnum = Registry.LocalMachine.OpenSubKey(
                    $@"SYSTEM\CurrentControlSet\Enum\{enumRoot}\HIDMAESTRO");
                if (hmEnum == null) continue;
                foreach (var inst in hmEnum.GetSubKeyNames())
                {
                    string candidate = $@"{enumRoot}\HIDMAESTRO\{inst}";
                    using var dp = hmEnum.OpenSubKey($@"{inst}\Device Parameters");
                    if (dp?.GetValue("ControllerIndex") is int ci && ci == controllerIndex)
                        RemoveOnIndex(candidate, ownToken, software, "HIDMAESTRO sweep");
                }
            }
            catch { }
        }

        // The device above a wired pad's parent, once nothing is under it.
        try
        {
            using var above = Registry.LocalMachine.OpenSubKey(
                $@"SYSTEM\CurrentControlSet\Enum\SWD\{PresentationPlan.GipParentEnumerator}");
            foreach (string inst in above?.GetSubKeyNames() ?? Array.Empty<string>())
            {
                using var dp = above!.OpenSubKey($@"{inst}\Device Parameters");
                if (dp?.GetValue("ControllerIndex") is int ci && ci == controllerIndex)
                    RemoveOnIndex($@"SWD\{PresentationPlan.GipParentEnumerator}\{inst}", ownToken, software, "HIDMAESTRO_GIP sweep");
            }
        }
        catch { }

        SettleSoftwareDevices(software);

        // Clear the per-instance registry config and the identity entry
        DeleteInstanceConfig(controllerIndex);

        // Sweep any HID children orphaned by the parent removals above.
        // DeviceManager.RemoveDevice on a ROOT\ parent should cascade to its
        // HID child PDOs, but in practice on Win11 26200 the child sometimes
        // survives: detached from its removed parent, enumerable by SDL /
        // RawInput / WGI, and no longer visible through a HIDMaestro PnP
        // ancestor walk. Consumers that filter on "is this ours?" by walking
        // the parent chain see an un-owned HID gamepad at VID:PID 045E:028E
        // (or the profile's VID:PID) and treat it as a real physical device.
        //
        // Specific to the XUSB companion path (xbox-360-wired) per issue #9
        // but the orphan-sweep pass is safe and general: it removes HID
        // children whose registered parent instance-id is a ROOT\ device
        // that can no longer be located (neither live nor phantom). That
        // match is intrinsically "our just-removed parents" and only our
        // just-removed parents: live controllers still anchor their HID
        // children to a locatable parent and are untouched.
        if (!skipOrphanSweep)
            try { DeviceManager.RemoveOrphanHidChildren(); } catch { }

        }
        finally
        {
            // Shared registry keys this controller held (foundation-sunshine
            // #1138) go back to their prior state once no other live
            // controller holds them.
            try { RegistryLedger.Release(controllerIndex); } catch { }

            // Release the gate: SetupController for this controllerIndex
            // can now proceed. Reached via every code path including
            // exceptions inside the teardown body.
            EndTeardownGate(controllerIndex);
            LogDiag($"<<< TEARDOWN EXIT  ctrl={controllerIndex} total={totalSw.ElapsedMilliseconds}ms");
        }
    }

    /// <summary>One-time orphan sweep used after a batch teardown
    /// (HMContext.Dispose with multiple controllers). Skipping the per-
    /// controller sweep + running this once is what avoids the redundant
    /// system-wide HID enumeration.</summary>
    internal static void RemoveOrphanHidChildrenBatch()
    {
        try { DeviceManager.RemoveOrphanHidChildren(); } catch { }
    }

    // ════════════════════════════════════════════════════════════════════
    //  RemoveAllVirtualControllers: purge every HIDMaestro virtual device
    //  from the system, including orphans from prior runs. Used by the
    //  "cleanup" CLI command and by consumers who want a clean slate.
    // ════════════════════════════════════════════════════════════════════

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial IntPtr OpenEventW(uint dwDesiredAccess, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle, string lpName);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetEvent(IntPtr hEvent);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(IntPtr hObject);

    private const uint EVENT_MODIFY_STATE = 0x0002;

    /// <summary>
    /// Signal the named HIDMaestro StopEvents for the given controller
    /// indices, then sleep 500ms to give blocked WUDFHost worker threads
    /// a chance to exit. Without this, after a force-kill the workers
    /// stay blocked on WaitForMultipleObjects(StopEvent, InputDataEvent)
    /// and PnP removal blocks ~1s/device waiting for the kernel
    /// query-remove to time out. With the signal: workers exit, WUDFHost
    /// releases, subsequent DIF_REMOVE completes in milliseconds. For
    /// graceful shutdown the signal makes cleanup near-instant.
    ///
    /// <para>Issue #38: <paramref name="targets"/> is the index set
    /// harvested from the devnodes the sweep is actually about to remove
    /// (<see cref="CollectSweepTargetIndices"/>), not an unconditional
    /// 0..15 broadcast. The named events are shared machine-wide, so the
    /// old broadcast signaled every live process's workers on every
    /// sweep. The driver's TearingDown gate makes a stray signal
    /// non-lethal now (workers recycle instead of exiting), but the
    /// sweep still should not make other sessions' workers churn. Pass
    /// null to fall back to the broadcast set (0..15 plus every
    /// Controller&lt;N&gt; config key), used when a devnode was found
    /// whose index could not be read.</para>
    /// </summary>
    private static void SignalStopEventsAndDrain(HashSet<int>? targets)
    {
        HashSet<int> indices;
        if (targets != null)
        {
            indices = targets;
        }
        else
        {
            // Broadcast fallback: 0-15 baseline plus any Controller<N>
            // config key (the 2026-07-21 perf audit: indexing is
            // unbounded, so controllers >= 16 previously missed the
            // fast-stop signal and paid the slow query-remove path).
            indices = new HashSet<int>(Enumerable.Range(0, 16));
            try
            {
                using var hmKey = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\HIDMaestro");
                if (hmKey != null)
                    foreach (var name in hmKey.GetSubKeyNames())
                        if (name.StartsWith("Controller", StringComparison.OrdinalIgnoreCase)
                            && int.TryParse(name.Substring(10), out int idx))
                            indices.Add(idx);
            }
            catch { }
        }

        bool anySignaled = false;
        foreach (int i in indices)
        {
            IntPtr ev = OpenEventW(EVENT_MODIFY_STATE, false, $@"Global\HIDMaestroStopEvent{i}");
            if (ev != IntPtr.Zero)
            {
                SetEvent(ev);
                CloseHandle(ev);
                anySignaled = true;
            }
        }
        // Drain only when a live driver worker was actually signaled. The
        // unconditional 500 ms sleep ran on EVERY launch (twice on the
        // documented InstallDriver + explicit-cleanup sequence) even with
        // zero orphans on a clean machine.
        if (anySignaled)
            Thread.Sleep(TimeoutScale.Apply(500));
    }

    /// <summary>Read-only pre-pass over the exact enumerator/ownership set
    /// the sweep below removes, harvesting each owned devnode's
    /// <c>Device Parameters\ControllerIndex</c>. Returns null when any
    /// owned devnode's index could not be read, which tells the caller to
    /// fall back to the broadcast signal so a force-killed session's
    /// worker is never left blocking PnP removal (issue #38).</summary>
    private static HashSet<int>? CollectSweepTargetIndices()
    {
        var indices = new HashSet<int>();
        bool unindexed = false;
        foreach (var enumRoot in new[] { "ROOT", "SWD" })
        try
        {
            using var enumKey = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Enum\{enumRoot}");
            if (enumKey == null) continue;
            foreach (var sub in enumKey.GetSubKeyNames())
            {
                bool exclusivelyOurs = sub.StartsWith("HIDMAESTRO", StringComparison.OrdinalIgnoreCase);
                bool shared = sub.StartsWith("VID_", StringComparison.OrdinalIgnoreCase)
                    || sub.Equals("XnaComposite", StringComparison.OrdinalIgnoreCase)
                    || sub.Equals("HID_IG_00", StringComparison.OrdinalIgnoreCase)
                    || sub.Equals("HIDCLASS", StringComparison.OrdinalIgnoreCase)
                    || sub.Equals("SYSTEM", StringComparison.OrdinalIgnoreCase)
                    || PresentationPlan.IsBluetoothParent(sub);
                if (!exclusivelyOurs && !shared) continue;

                using var subKey = enumKey.OpenSubKey(sub);
                if (subKey == null) continue;
                foreach (var inst in subKey.GetSubKeyNames())
                {
                    if (!exclusivelyOurs
                        && !DeviceManager.IsHidMaestroOwned($@"{enumRoot}\{sub}\{inst}"))
                        continue;
                    using var dp = subKey.OpenSubKey($@"{inst}\Device Parameters");
                    if (dp?.GetValue("ControllerIndex") is int ci)
                        indices.Add(ci);
                    else
                        unindexed = true;
                }
            }
        }
        catch { unindexed = true; }
        return unindexed ? null : indices;
    }

    /// <summary>Signal the stop events of these indices so their driver
    /// workers exit before their devices are removed.</summary>
    internal static void SignalStopEvents(HashSet<int> indices) => SignalStopEventsAndDrain(indices);

    /// <summary>Delete one index's per-instance configuration key and every
    /// identity entry that names the index.</summary>
    internal static void DeleteInstanceConfig(int controllerIndex)
    {
        try { Registry.LocalMachine.DeleteSubKeyTree(RegPathForIndex(controllerIndex), throwOnMissingSubKey: false); }
        catch { }
        DeleteIdentityEntries(controllerIndex);
    }

    /// <summary>v2.0.0: <c>SOFTWARE\HIDMaestro\Identity</c>. Each subkey is
    /// an identity token, with the value <see cref="IdentityIndexValue"/>
    /// naming the controller index the token's devnodes read their
    /// configuration from. A driver reads it before WdfDeviceCreate, from
    /// its own instance ID's last segment, since an SWD devnode starts
    /// before its hardware key holds the index (the design note's decision
    /// (c), "The index before the first start").</summary>
    internal const string IdentityRoot = REG_BASE + @"\Identity";
    internal const string IdentityIndexValue = "ControllerIndex";

    /// <summary>Writes the identity entry of a controller at an index,
    /// after deleting every other entry that names the index, which only a
    /// program that ended without its teardown leaves.</summary>
    internal static void WriteIdentityEntry(string token, int controllerIndex)
    {
        DeleteIdentityEntries(controllerIndex);
        using var key = Registry.LocalMachine.CreateSubKey($@"{IdentityRoot}\{token}");
        key.SetValue(IdentityIndexValue, controllerIndex, RegistryValueKind.DWord);
    }

    /// <summary>Deletes every identity entry that names the index.</summary>
    internal static void DeleteIdentityEntries(int controllerIndex)
    {
        try
        {
            using var root = Registry.LocalMachine.OpenSubKey(IdentityRoot, writable: true);
            if (root == null) return;
            foreach (string token in root.GetSubKeyNames())
            {
                object? value;
                using (var entry = root.OpenSubKey(token)) value = entry?.GetValue(IdentityIndexValue);
                if (value is int i && i == controllerIndex)
                    root.DeleteSubKeyTree(token, throwOnMissingSubKey: false);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
    }

    /// <summary>Whether the HID orphan phase of <see cref="RemoveEverything"/>
    /// walks the HID children under <c>HID\&lt;segment&gt;</c>: every
    /// segment a presentation plan gives a child
    /// (<see cref="PresentationPlan.IsHidChildEnumerator"/>), and HID_IG_*
    /// for what builds before v1.8.0 left.</summary>
    internal static bool SweepsOrphanChildren(string segment) =>
        PresentationPlan.IsHidChildEnumerator(segment)
        || segment.StartsWith("HID_IG", StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether the Device Parameters phase of
    /// <see cref="RemoveEverything"/> walks <c>ROOT</c> or <c>SWD</c>
    /// <paramref name="enumerator"/>, and whether it is HIDMaestro's alone
    /// (HIDMAESTRO*), where an instance needs no HardwareID proof. The
    /// shared ones are every VID_* key, XnaComposite and HID_IG_00, which
    /// earlier builds made, HIDClass, which a plan creates a digitizer's
    /// parent under and earlier builds every plain USB device's, and the
    /// Bluetooth profiles' parent enumerators
    /// (<see cref="PresentationPlan.IsBluetoothParent"/>).</summary>
    internal static bool SweepsDeviceParameters(string enumerator, out bool exclusivelyOurs)
    {
        exclusivelyOurs = enumerator.StartsWith("HIDMAESTRO", StringComparison.OrdinalIgnoreCase);
        return exclusivelyOurs
            || enumerator.StartsWith("VID_", StringComparison.OrdinalIgnoreCase)
            || enumerator.Equals("XnaComposite", StringComparison.OrdinalIgnoreCase)
            || enumerator.Equals("HID_IG_00", StringComparison.OrdinalIgnoreCase)
            || enumerator.Equals("HIDCLASS", StringComparison.OrdinalIgnoreCase)
            || PresentationPlan.IsBluetoothParent(enumerator);
    }

    /// <summary>Where the HID orphan phase reads a child's ownership: the
    /// registry, or for identity_derivation_check (S58) a recorded
    /// tree.</summary>
    internal interface IOrphanSource
    {
        /// <summary>The instance key is in the registry, present or
        /// phantom.</summary>
        bool RecordExists(string instanceId);
        /// <summary>The record carries a HIDMaestro hardware ID
        /// (<see cref="DeviceManager.IsHidMaestroOwned"/>).</summary>
        bool Owned(string instanceId);
        /// <summary>Every ROOT and SWD instance id.</summary>
        IEnumerable<string> ParentRecords();
        /// <summary>The record's ParentIdPrefix value, or null.</summary>
        string? ParentIdPrefix(string instanceId);
        /// <summary>The identity tokens HIDMaestro's owner records name
        /// (<see cref="MachineClaims.ReadAll"/>).</summary>
        IEnumerable<string> RecordedTokens();
    }

    internal sealed class SystemOrphanSource : IOrphanSource
    {
        internal static readonly SystemOrphanSource Instance = new();

        public bool RecordExists(string instanceId)
        {
            try { using var k = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Enum\{instanceId}"); return k != null; }
            catch { return false; }
        }

        public bool Owned(string instanceId) => DeviceManager.IsHidMaestroOwned(instanceId);

        public IEnumerable<string> ParentRecords()
        {
            var ids = new List<string>();
            foreach (string root in new[] { "ROOT", "SWD" })
            {
                try
                {
                    using var r = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Enum\{root}");
                    if (r == null) continue;
                    foreach (string e in r.GetSubKeyNames())
                    {
                        using var ek = r.OpenSubKey(e);
                        if (ek == null) continue;
                        foreach (string i in ek.GetSubKeyNames()) ids.Add($@"{root}\{e}\{i}");
                    }
                }
                catch { }
            }
            return ids;
        }

        public string? ParentIdPrefix(string instanceId)
        {
            try
            {
                using var k = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Enum\{instanceId}");
                return k?.GetValue("ParentIdPrefix") as string;
            }
            catch { return null; }
        }

        public IEnumerable<string> RecordedTokens()
        {
            try { return MachineClaims.ReadAll().SelectMany(r => r.Controllers).Select(c => c.Token).ToList(); }
            catch { return Array.Empty<string>(); }
        }
    }

    /// <summary>The prefixes a HID child of HIDMaestro's can carry: the
    /// ParentIdPrefix of every ROOT and SWD record that carries a HIDMaestro
    /// hardware ID, the prefix each such record's identity token and each
    /// token an owner record names derive
    /// (<see cref="DeviceIdentity.ParentIdPrefixOfToken"/>), and the prefix
    /// of every transport index's default identity, which a parent removed
    /// with no record left behind still names. <see cref="RemoveEverything"/>
    /// takes them before its first phase removes the records they come
    /// from.</summary>
    internal static HashSet<string> OwnedPrefixes(IOrphanSource src)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(string? prefix) { if (prefix != null) set.Add(prefix); }
        // An identity's prefix comes with the alternates a ROOT parent may
        // give its child (DeviceManager.ChildPrefixFor). A record's own
        // value is the one its child took.
        void AddIdentity(string? prefix)
        {
            if (prefix == null) return;
            set.Add(prefix);
            for (int n = 1; n <= DeviceIdentity.PrefixAlternates; n++)
                set.Add(DeviceIdentity.AlternatePrefix(prefix, n));
        }
        foreach (string id in src.ParentRecords())
        {
            if (!src.Owned(id)) continue;
            Add(src.ParentIdPrefix(id));
            AddIdentity(DeviceIdentity.ParentIdPrefixOfToken(id.Substring(id.LastIndexOf('\\') + 1)));
        }
        foreach (string token in src.RecordedTokens())
            AddIdentity(DeviceIdentity.ParentIdPrefixOfToken(token));
        for (int n = 0; n < ControllerLease.IndexLimit; n++)
            AddIdentity(DeviceIdentity.ForIndex(n).ParentIdPrefix);
        return set;
    }

    /// <summary>Whether the HID child <paramref name="childInstance"/>
    /// (the instance name under <c>HID\&lt;segment&gt;</c>) is HIDMaestro's.
    /// When its parent resolves to a record still in the registry, that
    /// record must carry a HIDMaestro hardware ID. When it resolves to
    /// nothing, to <c>HTREE\ROOT\0</c> (what PnP gives a phantom child whose
    /// parent record is gone) or to a record that is gone, the child's
    /// prefix, its name without the trailing collection number, must be one
    /// of <paramref name="ownedPrefixes"/>. Anything else is left
    /// alone.</summary>
    internal static bool OrphanChildIsOurs(string childInstance, string? parentId, IOrphanSource src, HashSet<string> ownedPrefixes)
    {
        if (parentId != null && !parentId.Equals(@"HTREE\ROOT\0", StringComparison.OrdinalIgnoreCase)
            && src.RecordExists(parentId))
            return src.Owned(parentId);
        int amp = childInstance.LastIndexOf('&');
        return amp > 0 && ownedPrefixes.Contains(childInstance.Substring(0, amp));
    }

    /// <summary>The HID children the HID orphan phase of
    /// <see cref="RemoveEverything"/> counts as HIDMaestro's, present or not:
    /// the same segments (<see cref="SweepsOrphanChildren"/>) and the same
    /// ownership test (<see cref="OrphanChildIsOurs"/>). A full removal
    /// lists them with the devnodes it removes. Reads only.</summary>
    internal static List<string> ListOwnedHidChildren()
    {
        var list = new List<string>();
        var src = SystemOrphanSource.Instance;
        var ownedPrefixes = OwnedPrefixes(src);
        try
        {
            using var hidEnum = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\HID");
            if (hidEnum == null) return list;
            foreach (var sub in hidEnum.GetSubKeyNames())
            {
                if (!SweepsOrphanChildren(sub)) continue;
                using var childEnum = hidEnum.OpenSubKey(sub);
                if (childEnum == null) continue;
                foreach (var inst in childEnum.GetSubKeyNames())
                    if (OrphanChildIsOurs(inst, TryResolveHidChildParent(childEnum, inst), src, ownedPrefixes))
                        list.Add($@"HID\{sub}\{inst}");
            }
        }
        catch { }
        return list;
    }

    /// <summary>The uninstall-grade sweep, <see cref="HMCleanupScope.Everything"/>:
    /// every HIDMaestro device and USB/IP import on the machine, whoever made
    /// it, then the ledger, and with <paramref name="preserveInstall"/> false
    /// the driver packages and <c>SOFTWARE\HIDMaestro</c>. Running programs
    /// lose their controllers. Before v2.0.0 this was what InstallDriver and
    /// every RemoveAllVirtualControllers overload ran. The 2026-07-21 perf
    /// audit's <paramref name="preserveInstall"/> keeps the packages and the
    /// manifest-hash fast path, which a battery or support tool resetting
    /// devices between runs wants.</summary>
    internal static void RemoveEverything(bool preserveInstall)
    {
        // This process's phantom cleanup uninstalls phantom records under
        // CreateGate's write side, and its creates register devnodes under
        // the read side. The walk below removes those same records and the
        // packages they are bound to, so it waits for both and holds the
        // next back until it is done.
        IDisposable? eviction = null;
        OwnerSweep.CreateGate.EnterWriteLock();
        try
        {
            BeforeEverythingActs?.Invoke();
            // The other programs leave their USB/IP devices off until the
            // sweep has ended. Its end waits outside the gate.
            eviction = Usbip.UsbipBackend.HoldEviction();
            RemoveEverythingGated(preserveInstall);
        }
        finally
        {
            OwnerSweep.CreateGate.ExitWriteLock();
            eviction?.Dispose();
        }
    }

    /// <summary>Called by <see cref="RemoveEverything"/> once it holds
    /// CreateGate, before it acts. The phantomgate probe sets it through
    /// reflection to see when the sweep would start, and throws from it so
    /// the sweep acts on nothing. Null outside the probe.</summary>
    internal static Action? BeforeEverythingActs;

    /// <summary>The device part of a full removal of HIDMaestro
    /// (HMUninstall.Run): <see cref="RemoveEverything"/> with the packages
    /// and <c>SOFTWARE\HIDMaestro</c> kept for the removal's own later steps,
    /// which delete the packages without <c>/uninstall</c> or <c>/force</c>.
    /// It differs from the preserving sweep in two ways. It always waits for
    /// the driver hosts to exit and drains the ones left, since the packages
    /// go next. And it removes present <c>HMCOMPANION*</c> devnodes, the
    /// April 2026 companion form, which only the phantom pass reaches
    /// otherwise. The caller holds <see cref="OwnerSweep.CreateGate"/> for
    /// writing.</summary>
    internal static void RemoveEverythingForUninstall()
    {
        OwnerSweep.CreateGate.EnterWriteLock();
        try { RemoveEverythingGated(preserveInstall: true, forUninstall: true); }
        finally { OwnerSweep.CreateGate.ExitWriteLock(); }
    }

    /// <summary>The full removal's request that a device's driver fail it
    /// when a program refuses its removal query (DeviceManager.RemoveDevice):
    /// the remove event of the index the devnode's Device Parameters name.
    /// The full removal removes every device, so whatever device is on that
    /// index is its to fail. Null for a software device, whose close is
    /// already a surprise removal, and for a devnode with no index.</summary>
    private static Func<bool>? FailOnIndex(string enumRoot, string instanceId)
    {
        if (enumRoot != "ROOT") return null;
        int index = OwnerCensus.ReadControllerIndex(instanceId);
        return index < 0 ? null : () => SharedMemoryIO.RequestSurpriseRemovalOfIndex(index, TimeoutScale.Apply(2000));
    }

    /// <summary>What the full removal's walk left in the device tree, read
    /// from the census taken after it, and what the removal's end keeps for
    /// it. RemoveDevice leaves a device whose removal a program refuses, and
    /// its records, when its driver cannot be asked to fail it or does not
    /// answer, so that once the program lets go a later sweep can find it by
    /// the index its Device Parameters name and the record of its
    /// owner.</summary>
    internal sealed class LeftInPlace
    {
        private readonly HashSet<string> _devnodes = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _records = new(StringComparer.OrdinalIgnoreCase);

        internal LeftInPlace(OwnerCensus after)
        {
            foreach (var g in after.Devices)
            {
                _devnodes.UnionWith(g.InstanceIds);
                // The census ties a device to the record of its owner, and a
                // dead owner's record is what a later sweep removes it by.
                if (g.Record is { Live: false } r) _records.Add(r.OwnerId);
            }
        }

        /// <summary>The HIDMaestro devnodes still in the tree.</summary>
        internal IReadOnlyCollection<string> Devnodes => _devnodes;

        /// <summary>A present devnode keeps its Device Parameters: its
        /// ControllerIndex is how the census places it and keeps its index
        /// from a new lease (OwnerCensus.IndicesInUse), and the index is
        /// what a later sweep asks its driver to fail it through.</summary>
        internal bool KeepsDeviceParameters(string instanceId) => _devnodes.Contains(instanceId);

        /// <summary>A live program's record stays, as before, and so does a
        /// dead program's record that names a present devnode. Without it the
        /// device reads as Unknown, which no sweep removes.</summary>
        internal bool KeepsRecord(MachineClaims.OwnerRecord record) => record.Live || _records.Contains(record.OwnerId);

        /// <summary>The interface class entries of present devnodes stay
        /// (DeviceOrchestrator.RemoveOwnedInterfaceEntries' phantomOnly).
        /// With nothing left in the tree, phantomOnly reaches every entry
        /// the full removal reached before.</summary>
        internal bool KeepsPresentInterfaceEntries => true;

        /// <summary>No driver host is waited for or stopped while a
        /// HIDMaestro devnode is in the tree. Nothing maps a UMDF host to the
        /// device it serves (the driver publishes no process id), and the
        /// host of a device left in place keeps serving it until the holder
        /// lets go: a wait for it ends only at its bound, and a stop fails
        /// the device. The wait and the drain protect a package removal,
        /// which waits for the same (<see cref="KeepsPackages"/>).</summary>
        internal bool LeavesDriverHosts => _devnodes.Count > 0;

        /// <summary>No driver package goes while a HIDMaestro devnode is in
        /// the tree. The full removal deletes the packages with pnputil's
        /// /delete-driver /uninstall /force, which takes the driver from a
        /// present device and leaves it in Code 14 until a restart. A later
        /// full removal or the uninstaller removes them once the device is
        /// gone, and the uninstaller never forces one.</summary>
        internal bool KeepsPackages => _devnodes.Count > 0;
    }

    /// <summary>A device id under <paramref name="enumRoot"/> whose every
    /// instance the full removal's walk removes without a HardwareID proof:
    /// HIDMAESTRO*, and for the uninstaller the April 2026 companion form
    /// HMCOMPANION*, which the census counts as HIDMaestro's alone under
    /// ROOT and SWD (OwnerCensus.IsExclusiveEnumerator) and the phantom pass
    /// reaches otherwise. So nothing the census counts is left in the tree
    /// by the uninstaller's walk alone, to keep its driver hosts from the
    /// drain.</summary>
    internal static bool WalkOwnsAlone(string enumRoot, string sub, bool forUninstall) =>
        sub.StartsWith("HIDMAESTRO", StringComparison.OrdinalIgnoreCase)
        || (forUninstall && sub.StartsWith("HMCOMPANION", StringComparison.OrdinalIgnoreCase));

    private static void RemoveEverythingGated(bool preserveInstall, bool forUninstall = false)
    {
        var sweepSw = System.Diagnostics.Stopwatch.StartNew();
        long lastMs = 0;
        // Local phase logger: no-ops unless HIDMAESTRO_DIAG=1 (LogDiag gate).
        void Phase(string name)
        {
            LogDiag($"    sweep phase {name}: {sweepSw.ElapsedMilliseconds - lastMs}ms (total {sweepSw.ElapsedMilliseconds}ms)");
            lastMs = sweepSw.ElapsedMilliseconds;
        }
        LogDiag($">>> SWEEP ENTER preserveInstall={preserveInstall}");
        HMController.ReleaseAll(removing: true);

        // The HID orphan phase knows a child whose parent is gone by its
        // prefix, and the prefixes come from the parent records the
        // ROOT and SWD walk below removes, so they are read first.
        var orphanSource = SystemOrphanSource.Instance;
        var ownedPrefixes = OwnedPrefixes(orphanSource);

        SignalStopEventsAndDrain(CollectSweepTargetIndices());
        Phase("stop-drain");

        // Composite personas first (issue #44). They are USB devices behind
        // the emulated host controller and carry no HIDMAESTRO token of
        // their own, so the enumerator walk below cannot reach them: a
        // consumer that created one and exited left it enumerated. Detach
        // before the walk so the USB devnodes are already gone when PnP
        // settles the rest.
        Usbip.UsbipBackend.DetachAllOwned();
        Phase("usbip-detach");

        // Then the device records those personas caused, each named in the
        // ledger of records HIDMaestro caused (Usbip.UsbRecords). A record
        // whose device is still present stays, and so does its entry.
        // The uninstall takes a record whose device arrived since Windows
        // started too: it read the host controller's since-boot state before
        // it removed anything. RemoveAllVirtualControllers(Everything)
        // leaves HIDMaestro installed and keeps such a record until a
        // restart.
        int usbRecordsLeft = Usbip.UsbRecords.RemoveCaused(TimeoutScale.Apply(Usbip.UsbRecords.LeaveWaitMs), sinceBoot: forUninstall);
        if (usbRecordsLeft > 0) LogDiag($"    {usbRecordsLeft} USB record(s) the ledger names stay");
        Phase("usb-records");

        // Walk ROOT + SWD enumerators and remove HIDMaestro-owned devices.
        // Enumerators we always own: VID_*, XnaComposite, HIDMAESTRO, HID_IG_00
        // Shared enumerators (HIDCLASS, SYSTEM): verify hardware ID contains "HIDMaestro"
        // The enumerators whose devices HID parents stand below come last.
        foreach (var enumRoot in new[] { "ROOT", "SWD" })
        try
        {
            using var enumKey = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Enum\{enumRoot}");
            if (enumKey == null) continue;

            foreach (var sub in enumKey.GetSubKeyNames().OrderBy(s => DeviceManager.RemovalRank($@"{enumRoot}\{s}\")))
            {
                // Issue #28 (v1.3.16): HIDMAESTRO* is the only enumerator
                // we own exclusively. VID_*, XnaComposite, HID_IG_00,
                // HIDCLASS, SYSTEM are all shared with third-party drivers
                //: require IsHidMaestroOwned on every instance under those.
                bool exclusivelyOurs = WalkOwnsAlone(enumRoot, sub, forUninstall);

                bool shared = sub.StartsWith("VID_", StringComparison.OrdinalIgnoreCase)
                    || sub.Equals("XnaComposite", StringComparison.OrdinalIgnoreCase)
                    || sub.Equals("HID_IG_00", StringComparison.OrdinalIgnoreCase)
                    || sub.Equals("HIDCLASS", StringComparison.OrdinalIgnoreCase)
                    || sub.Equals("SYSTEM", StringComparison.OrdinalIgnoreCase)
                    || PresentationPlan.IsBluetoothParent(sub);

                if (!exclusivelyOurs && !shared) continue;

                using var subKey = enumKey.OpenSubKey(sub);
                if (subKey == null) continue;

                foreach (var inst in subKey.GetSubKeyNames())
                {
                    string instId = $@"{enumRoot}\{sub}\{inst}";

                    // One device whose removal throws (an SWD parent whose
                    // helper cannot be staged) does not stop the sweep.
                    try
                    {
                        if (exclusivelyOurs)
                        {
                            DeviceManager.RemoveDevice(instId, timeoutMs: 5000, fast: true, forceFallbacks: true,
                                                       failDevice: FailOnIndex(enumRoot, instId));
                            continue;
                        }

                        // Shared: only remove if hardware ID contains "HIDMaestro"
                        if (DeviceManager.IsHidMaestroOwned(instId))
                            DeviceManager.RemoveDevice(instId, timeoutMs: 3000, fast: true, forceFallbacks: true,
                                                       failDevice: FailOnIndex(enumRoot, instId));
                    }
                    catch (Exception ex) when (ex is not DeviceManager.PnpLockBusyException)
                    {
                        // A staging failure arrives as InvalidOperationException,
                        // UnauthorizedAccessException or IOException. Any of them
                        // leaves this device and the walk goes on to the next.
                        // The PnP lock held past its bound stops this walk, as
                        // every device's removal would wait for it again. It
                        // stops this walk only: the SWD walk, the HID orphans
                        // and each interface class catch it on their own and
                        // take the lock again, so with a frozen holder the
                        // cleanup still waits once for each of them.
                        LogDiag($"    sweep RemoveDevice({instId}) refused: {ex.GetType().Name}: {ex.Message}");
                    }
                }
            }
        }
        catch { }

        Phase("root-swd-evict");

        // Remove orphaned HID children (survive parent removal as "Unknown").
        try
        {
            using var hidEnum = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\HID");
            if (hidEnum != null)
            {
                foreach (var sub in hidEnum.GetSubKeyNames())
                {
                    // The child enumerators every presentation plan gives
                    // a HID child (PresentationPlan.IsHidChildEnumerator:
                    // HIDCLASS, each VID_xxxx&PID_yyyy, each
                    // VID_xxxx&PID_yyyy&IG_00, each
                    // HIDMAESTRO_VID_xxxx_PID_yyyy&IG_00), and HID_IG_* for
                    // what builds before v1.8.0 left. Issue #28 (v1.3.16):
                    // these shapes are shared, `HID\VID_045E*` with real
                    // Xbox controllers' records and `HID\HIDCLASS` and
                    // `HID\HID_IG_*` with vJoy's HID child. HID children
                    // carry HID class hwids (`HID_DEVICE_SYSTEM_GAME`, etc.)
                    // not the HM signature, so the child's own HardwareID
                    // can't prove ownership. The ParentIdPrefix → parent
                    // instance ID lookup proves ownership via the parent's
                    // HardwareID instead.
                    if (!SweepsOrphanChildren(sub)) continue;

                    using var childEnum = hidEnum.OpenSubKey(sub);
                    if (childEnum == null) continue;
                    foreach (var inst in childEnum.GetSubKeyNames())
                    {
                        string childId = $@"HID\{sub}\{inst}";
                        // A child is HIDMaestro's when its parent's record
                        // is still in the registry and carries a HIDMaestro
                        // hardware ID, or, when its parent cannot be found,
                        // when its prefix is one a HIDMaestro parent holds or
                        // derives (OrphanChildIsOurs). A parent that is gone
                        // proves nothing: until v2.0.0 it was taken as proof,
                        // and these shapes now reach every vendor's IG_00
                        // children (issue #28: when in doubt, never claim).
                        string? parentId = TryResolveHidChildParent(childEnum, inst);
                        if (!OrphanChildIsOurs(inst, parentId, orphanSource, ownedPrefixes)) continue;
                        if (CM_Locate_DevNodeW(out uint childInst, childId, 0) == 0)
                        {
                            bool parentGone = CM_Get_Parent(out uint _, childInst, 0) != 0;
                            if (parentGone)
                                DeviceManager.RemoveDevice(childId, timeoutMs: 3000, fast: true, forceFallbacks: true);
                        }
                        else if (CM_Locate_DevNodeW(out childInst, childId, CM_LOCATE_DEVNODE_PHANTOM) == 0)
                        {
                            // CRITICAL: forceFallbacks=true is what lets devcon
                            // actually tear down the phantom. Without it the
                            // phantom HID child keeps WUDFHost alive for the
                            // prior-session driver process, and that WUDFHost
                            // has OUR DLL memory-mapped from a DriverStore
                            // directory that's since been deleted. A freshly
                            // created device from the NEW session can get
                            // assigned to that stale WUDFHost, executing the
                            // OLD driver bytes while the disk has the NEW
                            // ones: yielding "driver upgraded but behavior
                            // unchanged" mysteries. Draining the phantoms
                            // lets the stale WUDFHost exit and a fresh one
                            // start with the fresh DLL.
                            DeviceManager.RemoveDevice(childId, timeoutMs: 3000, fast: true, forceFallbacks: true);
                        }
                    }
                }
            }
        }
        catch { }

        Phase("hid-orphans");

        EndEverything(preserveInstall, forUninstall, EverythingEndCalls.Machine, Phase);
        LogDiag($"<<< SWEEP EXIT total={sweepSw.ElapsedMilliseconds}ms");
    }

    /// <summary>The full removal's end, after its walk and the HID orphans:
    /// what the walk left in the tree (<see cref="LeftInPlace"/>, from the
    /// census <paramref name="calls"/> takes), then the Device Parameters,
    /// the interface entries, the shared keys, the wait for the driver
    /// hosts, the packages, this process's sections, the records and the
    /// drain of driver hosts, each through <paramref name="calls"/>.
    /// pnp_notify_check's part 10 runs it on a census and records of its
    /// own.</summary>
    internal static void EndEverything(bool preserveInstall, bool forUninstall, EverythingEndCalls calls, Action<string> phase)
    {
        // What the walk left in the tree, read once before anything below.
        var left = new LeftInPlace(calls.Census());
        if (left.Devnodes.Count > 0)
            LogDiag($"    left in the tree: {string.Join(", ", left.Devnodes)}");

        // Clean Device Parameters under our enumerators via reg.exe (PnP ACLs
        // prevent direct writes). Leaves the PnP instance keys themselves intact.
        foreach (string id in calls.DeviceParameterOwners())
            if (!left.KeepsDeviceParameters(id)) calls.DeleteDeviceParameters(id);

        phase("device-params");

        // Clean interface registries (XUSB + WinExInput), with the same
        // ownership proof the once-per-session cleanup uses.
        calls.RemoveInterfaceEntries(left.KeepsPresentInterfaceEntries);

        phase("interface-classes");

        // Shared joy.cpl and GameInput keys (foundation-sunshine #1138).
        calls.ReleaseSharedKeys();

        phase("shared-keys");

        // The WUDFHost release-wait and the orphan drain below exist to
        // protect DriverStore FILE REPLACEMENT: a host that still has the
        // old DLL mapped can hand stale code to a new device after an
        // upgrade. When this is a launch sweep (preserveInstall) AND
        // FullDeploy will take the same-version fast path, no file is
        // going to change: the winding-down hosts hold bytes identical to
        // the current DriverStore, and ProcessSharingDisabled means a new
        // device always gets a fresh host, never a recycled one. Skipping
        // the wait removes the ~1.7 s the recovery path spent watching
        // orphaned hosts exit gracefully (2026-07-21 perf audit). Any
        // version change or full-nuke cleanup keeps the full discipline.
        bool skipWudfSteps = !forUninstall && preserveInstall && calls.FastPath();

        // Wait for WUDFHost processes to release our DLLs.
        if (!skipWudfSteps && !left.LeavesDriverHosts)
            calls.WaitForHosts();

        // Remove driver packages from store. Strict, retry-aware, verifies
        // afterward (see PnputilHelper). Catch the verification throw here
        // because cleanup is best-effort: leaving a stale package is bad
        // (it'll bite the next install) but it shouldn't kill the cleanup
        // path entirely. The next FullDeploy will try again, and FullDeploy
        // does NOT swallow this exception.
        //
        // preserveInstall (launch path): keep the packages and the
        // SOFTWARE\HIDMaestro tree (manifest hash + per-controller config)
        // so FullDeploy's same-version fast path survives. See the
        // preserving overload's doc for the measured cost of nuking these
        // every launch.
        phase("wudf-release-wait");

        if (!preserveInstall)
        {
            if (left.KeepsPackages)
                LogDiag("    the driver packages stay: a HIDMaestro device is still in the tree, and their removal would force the driver off it");
            else calls.RemovePackages();
        }
        phase("package-removal");

        // Release shared-memory mappings
        calls.ReleaseSections();

        // Records of programs that have exited describe nothing now. A
        // running program's record stays: it still holds its claims, and
        // its own dispose removes its entries.
        foreach (var rec in calls.Records())
            if (!left.KeepsRecord(rec)) calls.DeleteRecord(rec.OwnerId);

        // Drain orphaned WUDFHost processes that STILL have our stale
        // HIDMaestro.dll memory-mapped from a since-deleted DriverStore
        // directory. This is what bit us for hours: pnputil /delete-driver
        // removes the file on disk, but any WUDFHost process that had the
        // DLL mapped keeps the OLD code resident in virtual memory. When a
        // fresh device is created AFTER a driver upgrade, PnP can assign
        // the new device to an existing WUDFHost (they're reused across
        // devices of the same UMDF class): and then the new device runs
        // the OLD driver bytes while the disk has NEW ones. That's the
        // "driver upgraded but behavior unchanged" mystery.
        //
        // Termination is SAFE because we inspect the target process's
        // loaded modules first: we only kill WUDFHost instances that host
        // NOTHING but our HIDMaestro.dll / HMXInput.dll (plus framework
        // DLLs like WUDFx02000.dll, WUDFPlatform.dll). Any WUDFHost that
        // hosts ANOTHER third-party UMDF driver (e.g.
        // microsoft.bluetooth.profiles.hidovergatt.dll for a real BT Xbox
        // controller) is skipped entirely, since ending it would take that
        // driver's devices away.
        if (!skipWudfSteps && !left.LeavesDriverHosts)
            calls.DrainHosts();
        phase("wudf-drain");
    }

    /// <summary>What the full removal's end does on the machine
    /// (<see cref="EndEverything"/>): the machine's own work, or
    /// pnp_notify_check's stand-ins, with which its offline part runs the
    /// end on a census and records of its own.</summary>
    internal sealed class EverythingEndCalls
    {
        /// <summary>The machine's own work.</summary>
        internal static readonly EverythingEndCalls Machine = new();

        /// <summary>The census taken after the walk.</summary>
        public Func<OwnerCensus> Census = OwnerCensus.Take;
        /// <summary>The instances whose Device Parameters the end may
        /// delete (<see cref="OwnedDeviceParameterInstances"/>).</summary>
        public Func<List<string>> DeviceParameterOwners = OwnedDeviceParameterInstances;
        /// <summary>Deletes one instance's Device Parameters.</summary>
        public Action<string> DeleteDeviceParameters = DeleteDeviceParametersOf;
        /// <summary>The interface class entries, of phantoms alone when
        /// true (<see cref="RemoveOwnedInterfaceEntries"/>).</summary>
        public Action<bool> RemoveInterfaceEntries = phantomOnly => RemoveOwnedInterfaceEntries(phantomOnly);
        /// <summary>The shared joy.cpl and GameInput keys.</summary>
        public Action ReleaseSharedKeys = ReleaseSharedKeysForEverything;
        /// <summary>Whether FullDeploy will take its same-version fast
        /// path (DriverBuilder.WillTakeFastPath).</summary>
        public Func<bool> FastPath = DriverBuilder.WillTakeFastPath;
        /// <summary>The wait for the driver hosts to let go of the
        /// DLLs.</summary>
        public Action WaitForHosts = WaitForDriverHostsToExit;
        /// <summary>The driver packages and SOFTWARE\HIDMaestro.</summary>
        public Action RemovePackages = RemovePackagesForEverything;
        /// <summary>This process's shared-memory mappings.</summary>
        public Action ReleaseSections = () => { try { SharedMemoryIO.Cleanup(); } catch { } };
        /// <summary>The owner records.</summary>
        public Func<List<MachineClaims.OwnerRecord>> Records = MachineClaims.ReadAll;
        /// <summary>Deletes one owner record.</summary>
        public Action<string> DeleteRecord = MachineClaims.DeleteRecord;
        /// <summary>The drain of driver hosts that map nothing but
        /// HIDMaestro's DLLs (<see cref="DrainOrphanedWudfHosts"/>).</summary>
        public Action DrainHosts = DrainOrphanedWudfHosts;
    }

    /// <summary>The ROOT and SWD instances whose Device Parameters the full
    /// removal may delete. HIDMAESTRO* is ours alone. The other enumerators
    /// are shared with third-party root devices, so an instance there needs
    /// the HardwareID proof first (#28, #1138).</summary>
    private static List<string> OwnedDeviceParameterInstances()
    {
        var ids = new List<string>();
        foreach (var enumRootName in new[] { "ROOT", "SWD" })
        try
        {
            using var enumRoot = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Enum\{enumRootName}");
            if (enumRoot == null) continue;
            foreach (var sub in enumRoot.GetSubKeyNames())
            {
                if (!SweepsDeviceParameters(sub, out bool exclusivelyOurs)) continue;
                using var subKey = enumRoot.OpenSubKey(sub);
                if (subKey == null) continue;
                foreach (var inst in subKey.GetSubKeyNames())
                {
                    string id = $@"{enumRootName}\{sub}\{inst}";
                    if (exclusivelyOurs || DeviceManager.IsHidMaestroOwned(id)) ids.Add(id);
                }
            }
        }
        catch { }
        return ids;
    }

    /// <summary>Deletes one instance's Device Parameters through reg.exe,
    /// since PnP's ACLs refuse direct writes there. The instance key
    /// itself stays.</summary>
    private static void DeleteDeviceParametersOf(string instanceId)
    {
        string dpPath = $@"SYSTEM\CurrentControlSet\Enum\{instanceId}\Device Parameters";
        RunProcess("reg.exe", $"delete \"HKLM\\{dpPath}\" /f", timeoutMs: 3000);
    }

    /// <summary>Shared joy.cpl and GameInput keys (foundation-sunshine
    /// #1138). Every virtual is gone by now, so every key the ledger holds
    /// goes back to its prior state, and tables older builds left behind
    /// go. Nothing else under those roots is touched: a vendor prefix is not
    /// ownership.</summary>
    private static void ReleaseSharedKeysForEverything()
    {
        RegistryLedger.ReleaseAll();
        int legacyTables = RegistryLedger.RemoveLegacyTables();
        LogDiag($"    removed {legacyTables} legacy GameInput table(s)");
    }

    /// <summary>The full removal's package step, under the deploy lock, so
    /// no other program's deploy is between its check and its install while
    /// the packages go.</summary>
    private static void RemovePackagesForEverything()
    {
        using var deploy = DriverDeploy.Acquire();
        try
        {
            try { PnputilHelper.RemoveAllHidMaestroPackages(); } catch { }
            // The WinUSB binding packages that no devnode uses. A devnode
            // still on one keeps its driver and the package stays.
            try { WinUsbBinding.RemovePackage(); } catch { }

            // Clear registry config
            try { Registry.LocalMachine.DeleteSubKeyTree(@"SOFTWARE\HIDMaestro", false); } catch { }
        }
        finally { deploy.ReleaseMutex(); }
    }

    /// <summary>Before a package replacement with no HIDMaestro device
    /// left: wait for the hosts of the removed devices to exit, then drain
    /// any that still map the old DLL (<see cref="DrainOrphanedWudfHosts"/>).
    /// The caller has established that no device remains, so every such
    /// host is an orphan.</summary>
    internal static void ReleaseStaleDriverHosts()
    {
        WaitForDriverHostsToExit();
        DrainOrphanedWudfHosts();
    }

    private static void WaitForDriverHostsToExit()
    {
        try
        {
            string[] ourDlls = { "HIDMaestro.dll", "HMXInput.dll", "HIDMaestroCompanion.dll" };
            var hosts = new List<Process>();
            foreach (var wudf in Process.GetProcessesByName("WUDFHost"))
            {
                try
                {
                    foreach (ProcessModule mod in wudf.Modules)
                    {
                        if (ourDlls.Any(d => mod.ModuleName.Equals(d, StringComparison.OrdinalIgnoreCase)))
                        { hosts.Add(wudf); break; }
                    }
                }
                catch { }
            }
            WaitWithinOneLimit(hosts.Select(h => (Func<int, bool>)h.WaitForExit), TimeoutScale.Apply(10000), () => Environment.TickCount64);
        }
        catch { }
    }

    /// <summary>Makes each of <paramref name="waits"/> in turn, and gives
    /// all of them together <paramref name="limitMs"/> on
    /// <paramref name="clock"/>. A driver host stays for as long as a
    /// program has its removed device open. Through 2.4.3 each such host had
    /// the whole limit after the one before it, and three of them held an
    /// install for 30 seconds.</summary>
    internal static void WaitWithinOneLimit(IEnumerable<Func<int, bool>> waits, int limitMs, Func<long> clock)
    {
        long end = clock() + limitMs;
        foreach (var wait in waits)
            try { wait((int)Math.Max(0, end - clock())); } catch { }
    }

    /// <summary>Terminate WUDFHost instances that are hosting ONLY our
    /// HIDMaestro driver (plus UMDF framework DLLs). Skips any WUDFHost
    /// that has another third-party driver loaded: killing those would
    /// break real devices (most notably real Bluetooth Xbox controllers
    /// hosted by microsoft.bluetooth.profiles.hidovergatt.dll).
    ///
    /// Why this is needed: pnputil /delete-driver removes the DLL from
    /// disk but doesn't unload it from running WUDFHost processes. Those
    /// keep the OLD code mapped until the process itself exits. Fresh
    /// device creation after an INF upgrade can bind a new device into
    /// an existing WUDFHost that has the stale mapping: so the new
    /// device runs old code. Killing the safe-to-terminate instances
    /// lets PnP spawn a fresh WUDFHost that loads the fresh DLL from
    /// the current DriverStore directory.</summary>
    private static void DrainOrphanedWudfHosts()
    {
        // Framework / OS modules that every WUDFHost loads by default.
        // Presence of anything OUTSIDE this set (other than our own
        // HIDMaestro.dll / HMXInput.dll) marks the WUDFHost as hosting
        // a third-party driver we must not disrupt.
        var frameworkModules = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in new[] {
            "WUDFHost.exe", "WUDFPlatform.dll", "WUDFx02000.dll",
            "WUDFCoinstaller.dll", "WudfSMCClassExt.dll", "Mshidumdf.dll",
        }) frameworkModules.Add(name);

        // Our own UMDF drivers: fine to terminate a host that runs only these.
        var ourDrivers = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
            "HIDMaestro.dll", "HMXInput.dll", "HIDMaestroCompanion.dll",
        };

        foreach (var proc in System.Diagnostics.Process.GetProcessesByName("WUDFHost"))
        {
            try
            {
                bool hostsThirdParty = false;
                bool hostsOurs = false;

                foreach (System.Diagnostics.ProcessModule m in proc.Modules)
                {
                    string name = m.ModuleName ?? "";
                    string path = m.FileName ?? "";

                    // Framework: ignore
                    if (frameworkModules.Contains(name) ||
                        path.StartsWith(@"C:\Windows\System32\", StringComparison.OrdinalIgnoreCase) &&
                        !path.Contains(@"\DriverStore\", StringComparison.OrdinalIgnoreCase) &&
                        !path.Contains(@"\drivers\umdf\", StringComparison.OrdinalIgnoreCase))
                        continue;

                    // Ours: note it but keep scanning (a WUDFHost with BOTH
                    // ours AND third-party is still must-not-kill).
                    if (ourDrivers.Contains(name)) { hostsOurs = true; continue; }

                    // Anything else loaded from DriverStore or the UMDF drivers
                    // dir: this is another third-party UMDF driver. Abort.
                    if (path.Contains(@"\DriverStore\FileRepository\", StringComparison.OrdinalIgnoreCase) ||
                        path.Contains(@"\System32\drivers\umdf\", StringComparison.OrdinalIgnoreCase))
                    {
                        hostsThirdParty = true;
                        break;
                    }
                }

                if (hostsOurs && !hostsThirdParty)
                {
                    try { proc.Kill(); proc.WaitForExit(TimeoutScale.Apply(2000)); } catch { }
                }
            }
            catch { /* access denied, process exited, etc. Skip this host */ }
            finally { proc.Dispose(); }
        }
    }

    // ════════════════════════════════════════════════════════════════════
    //  DriverInputReport
    // ════════════════════════════════════════════════════════════════════

    /// <summary>The input report the driver sends a data-only frame as,
    /// SubmitState's and SubmitRawReport's legacy path, and its length on
    /// the wire with the report ID byte. It is the report the SDK fills:
    /// for a keyboard or mouse that gets every report delivered, the
    /// profile's dataReportId or the descriptor's first input report
    /// (HMController.SubmitRawReport), and for everything else the report
    /// HidReportBuilder lays out, which a dataReportId also names. Both come
    /// from HidReportMap, which keeps the global item stack Push and Pop
    /// work on. A profile's inputReportSize replaces the length, and
    /// DeclaredLength stays the report's own.
    ///
    /// <para>Through v1.12.0 the SDK counted the bits of whichever report
    /// ID the descriptor named first, input or not, with no Push and Pop,
    /// and the driver sent the first Report ID item it found. A descriptor
    /// whose first report is an output report (gamecube-adapter-hid) got a
    /// 1-byte report under the output report's ID, and one whose layout
    /// report is not its first input report (the NSO controllers' 0x3F)
    /// sent the layout's bytes under 0x21.</para></summary>
    internal static (byte Id, int Length, int DeclaredLength) DriverInputReport(ControllerProfile profile)
    {
        byte id;
        int declared;
        var kbm = profile.GetOrBuildKeyboardMousePacker();
        if (kbm.HasAny && profile.DeliversEveryReport(kbm))
        {
            id = profile.KeyboardMouseDataReportId(kbm);
            declared = kbm.Map.Find(HidReportKind.Input, id)?.FrameBytes ?? 0;
        }
        else
        {
            var builder = profile.GetOrBuildReportBuilder();
            id = builder.InputReportId;
            declared = builder.InputReportByteSize;
        }
        int length = (profile.InputReportSize ?? 0) > 0 ? profile.InputReportSize!.Value : declared;
        return (id, length, declared);
    }

    /// <summary>The registry value InputReportId: the report ID, its
    /// length as a 32-bit little-endian number, then the report descriptor
    /// both were read from. The driver takes the ID only when the length
    /// equals InputReportByteLength and the descriptor is the one in use,
    /// so a value a killed program left under an index never pairs its ID
    /// with the length a v1.12.0 program writes there for the same
    /// descriptor (that program writes no InputReportId). Null, and no
    /// value, when the profile's inputReportSize differs from the report's
    /// own length: Sony Bluetooth profiles send their 10-byte 0x01 at the
    /// 78 bytes of 0x31, and switch-pro names 0x31's 362 for a 12-byte
    /// 0x3F. The driver then reads the ID from the descriptor as before
    /// this value existed, and no report goes out at another's
    /// length.</summary>
    internal static byte[]? InputReportIdValue(ControllerProfile profile)
    {
        var (id, length, declared) = DriverInputReport(profile);
        byte[]? descriptor = profile.GetDescriptorBytes();
        if (descriptor == null || length <= 0 || length != declared) return null;
        var value = new byte[5 + descriptor.Length];
        value[0] = id;
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(value.AsSpan(1, 4), length);
        descriptor.CopyTo(value, 5);
        return value;
    }
}
