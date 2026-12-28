using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;

namespace HIDMaestro.Internal.Usbip;

/// <summary>Deploys the bundled usbip-win2 transport on demand (issue #39).
///
/// <para>Composite USB personas need a driver-backed USB device for their
/// audio endpoints, which no user-mode API can create. HIDMaestro ships
/// usbip-win2's host controller package inside HIDMaestro.Core.dll and
/// installs it itself, the same way it ships and installs its own UMDF2
/// driver: the consumer calls
/// <see cref="HIDMaestro.HMContext.CreateController"/> with a composite
/// profile and it works. There is no separate download, no second package,
/// and nothing for a user to go find.</para>
///
/// <para>The package is usbip-win2's own signed host controller driver,
/// unmodified: usbip2_ude.inf, .sys and .cat of the x64 0.9.8.1 release, and
/// the ARM64 build of the same tag from the project's signer. The build
/// unpacks them from the pinned installers and checks each against
/// UsbipPackage.json, and the SDK checks each staged file against the same
/// hash before it uses it. The BSD-2-Clause notice is written beside the
/// staged package.</para>
///
/// <para>Install is silent, needs the same elevation
/// <see cref="HIDMaestro.HMContext.InstallDriver"/> already needs, and is
/// idempotent: a host controller that answers short-circuits to a no-op.
/// The SDK registers the host controller devnode and puts the package on
/// it, the two steps usbip-win2's devnode.exe takes
/// (<see cref="InstallHostController"/>). It never runs usbip-win2's
/// installer, whose filter install restarts every USB 3 root hub on the
/// machine. It runs the same filter as a service of its own on its host
/// controller's root hub alone (<see cref="AttachHubFilterOnChange"/>). It
/// adds no Apps entry, program folder, scheduled task, Start menu folder or
/// shortcut, and it records what it installed
/// (<see cref="UsbipInstallRecord"/>) so a removal can tell its install
/// from another program's.</para></summary>
internal static partial class UsbipDriverInstaller
{
    public const string Version = "0.9.8.1";

    /// <summary>The transport's embedded resource names for an
    /// architecture: the host controller files and the root hub
    /// filter.</summary>
    internal static IEnumerable<string> UdeResourcesFor(Architecture arch)
    {
        string a = arch == Architecture.Arm64 ? "arm64" : "x64";
        foreach (string file in UdeFiles) yield return $"HIDMaestro.Usbip.{a}.{file}";
        yield return $"HIDMaestro.Usbip.{a}.{HubFilterFile}";
    }

    private const string NoticeFile = "THIRD-PARTY-NOTICES.txt";

    private static readonly object s_lock = new();

    /// <summary>True when the calling thread is inside an install or a move
    /// off an older host controller, which it waits for with this process's
    /// lock over them held.</summary>
    internal static bool InstallLockHeldHere => Monitor.IsEntered(s_lock);

    /// <summary>True when the vhci host controller is present and started,
    /// meaning composite personas can be created right now with no
    /// install step.</summary>
    public static bool IsInstalled => VhciClient.IsAvailable();

    /// <summary>Install the bundled host controller when no host controller
    /// answers. Idempotent and safe to call on every composite create.
    /// Returns true when the driver is usable.</summary>
    /// <param name="progress">Optional status callback: consumers with a
    /// UI can surface "installing controller audio support" during the
    /// one-time install, which takes a few seconds.</param>
    public static bool EnsureInstalled(Action<string>? progress = null)
    {
        HMBuildInfo.ThrowIfMissing(HMPayload.UsbipTransport);
        if (IsInstalled) ReplaceLegacyTransportOnce(progress);
        return EnsureReady(progress);
    }

    /// <summary>The same for the device of a create, whose move off an older
    /// host controller came at its start
    /// (<see cref="MoveLegacyTransport"/>).</summary>
    internal static bool EnsureReady(Action<string>? progress)
    {
        HMBuildInfo.ThrowIfMissing(HMPayload.UsbipTransport);
        if (IsInstalled)
        {
            ClearStaleVerifierOnce();
            CompleteRecordOnce();
            // One read of the host controllers' interface list for both
            // passes, each passed over while the list is the one it last
            // finished for.
            string? list = VhciClient.InterfaceList();
            StampOwnerHardwareIdOnChange(list);
            // The transport work it can wait for may have left no host
            // controller.
            if (!AttachHubFilterOnChange(list) || IsInstalled) return true;
        }

        // The wait below can be for another program's move, which ends only
        // once this thread lets go of the host controller it opened.
        VhciClient.CloseHeld();
        lock (s_lock)
        {
            if (IsInstalled) return true;

            // Every transport deploy holds the machine-wide transport lock
            // and reads the machine again under it: of two programs whose
            // first composites arrive together, one installs and the other
            // finds the host controller. Two installers at once would each
            // create a host controller devnode.
            return TransportWork.Run(work =>
            {
                if (IsInstalled) return true;
                ThrowIfRemovingHere();
                bool ok = InstallLocked(work);
                // In the install's own work, under its transport lock: the
                // new root hub carries no device yet, so the filter loads
                // before this create attaches its device.
                if (ok) HubFilterPassInInstall();
                return ok;
            }, progress);
        }
    }

    /// <summary>The caller's claim went through the removal gate before the
    /// transport lock was taken (MachineClaims.ClaimBeforeWrite), so a
    /// removal this process started since then is caught here, under the
    /// lock and before the first write, and the call writes nothing, as
    /// HMContext's calls do while that removal runs.</summary>
    private static void ThrowIfRemovingHere()
    {
        if (Uninstall.RemovalGate.RemovingHere)
            throw new InvalidOperationException(MachineClaims.RemovingHereMessage);
    }

    // ── The transport lock ───────────────────────────────────────────────

    /// <summary>The name, in <see cref="AdminNamespace"/>, of the
    /// machine-wide lock over the transport's install, its repair and the
    /// move off an older host controller.</summary>
    internal const string TransportMutexObject = "Transport";

    /// <summary>One piece of transport work: the usbip-win2 install, the
    /// repair of a host controller that stopped answering, or the move off an
    /// older one.
    ///
    /// <para>It runs on a thread of its own, which holds the machine-wide
    /// transport lock while the work runs and while any thread the work
    /// started and left behind still runs (<see cref="HoldLockFor"/>). This
    /// is not the deploy lock. A UMDF2 create waits for another program's
    /// driver deploy, and never for a transport install, which can run for
    /// minutes and changes nothing the UMDF2 driver uses.</para>
    ///
    /// <para>The calling thread holds no machine-wide lock. It raises the
    /// work's progress to the consumer's callback as each message comes, so
    /// a callback that blocks holds up only its own caller, and an exception
    /// a callback throws is dropped (<see cref="EventRaise"/>) and changes
    /// nothing about the outcome.</para></summary>
    internal sealed class TransportWork
    {
        private readonly BlockingCollection<string> _progress = new();
        private readonly List<Thread> _lingering = new();

        /// <summary>Hand a progress message to the calling thread.</summary>
        internal void Report(string message)
        {
            try { _progress.Add(message); }
            catch (InvalidOperationException) { /* the outcome has gone back already */ }
        }

        /// <summary>Keep the transport lock, after the outcome has gone back
        /// to the caller, until <paramref name="thread"/> ends.</summary>
        internal void HoldLockFor(Thread thread)
        {
            lock (_lingering) _lingering.Add(thread);
        }

        /// <summary>Run <paramref name="work"/> under the transport lock and
        /// return its result, or throw what it threw. A lock that cannot be
        /// taken throws as well, and the work does not run.</summary>
        internal static T Run<T>(Func<TransportWork, T> work, Action<string>? progress)
        {
            DeviceManager.ThrowIfPnpLockHeld("An install or move of the USB/IP host controller");
            var job = new TransportWork();
            T result = default!;
            ExceptionDispatchInfo? error = null;
            var worker = new Thread(() =>
            {
                Mutex? m = null;
                try
                {
                    m = AcquireTransportLock();
                    t_holdsTransportLock = true;
                    T r = work(job);
                    lock (job) result = r;
                }
                catch (Exception ex)
                {
                    lock (job) error = ExceptionDispatchInfo.Capture(ex);
                }
                finally
                {
                    // The outcome goes back now. The lock stays with this
                    // thread until every thread the work left behind ends.
                    job._progress.CompleteAdding();
                    t_holdsTransportLock = false;
                    if (m != null)
                    {
                        Thread[] lingering;
                        lock (job._lingering) lingering = job._lingering.ToArray();
                        foreach (var t in lingering) t.Join();
                        m.ReleaseMutex();
                        m.Dispose();
                    }
                }
            }) { IsBackground = true, Name = "HMUsbipTransport" };
            worker.Start();

            foreach (string message in job._progress.GetConsumingEnumerable())
                EventRaise.Each(progress, message, "usbip-win2 install progress");
            ExceptionDispatchInfo? thrown;
            lock (job)
            {
                thrown = error;
                if (thrown == null) return result;
            }
            thrown.Throw();
            throw thrown.SourceException; // not reached: Throw does not return
        }
    }

    /// <summary>True on the thread that runs transport work, while it holds
    /// the transport lock. Another take of the lock from that work would
    /// wait for a thread that waits for it.</summary>
    [ThreadStatic] private static bool t_holdsTransportLock;

    /// <summary>True when the calling thread runs transport work.</summary>
    internal static bool TransportLockHeldHere => t_holdsTransportLock;

    /// <summary>Acquire the transport lock. An abandoned one is acquired,
    /// and the work reads the machine again before it acts.</summary>
    /// <exception cref="UnauthorizedAccessException">The process is not
    /// elevated.</exception>
    private static Mutex AcquireTransportLock()
    {
        var m = new Mutex(false, AdminNamespace.Name(TransportMutexObject));
        try
        {
            if (!m.WaitOne(TimeoutScale.Apply(600_000)))
                throw new InvalidOperationException(
                    "Another program's HIDMaestro USB transport install or repair held the machine-wide transport lock for ten minutes.");
        }
        catch (AbandonedMutexException) { }
        catch
        {
            m.Dispose();
            throw;
        }
        return m;
    }

    /// <summary>Coexistence probe section Z calls this through reflection:
    /// <paramref name="work"/> under the transport lock, the way an install
    /// runs, with its progress raised to <paramref name="progress"/>.</summary>
    internal static bool RunForProbe(Func<Action<string>, bool> work, Action<string>? progress) =>
        TransportWork.Run(w => work(w.Report), progress);

    /// <summary>The host controller repair under the transport lock, with
    /// the availability check, the PnP restart and the budget the caller
    /// passes. Coexistence probe section Z calls it through reflection with
    /// stand-ins for the first two, so it never restarts a host controller.
    /// usbip_bundle_check passes the production ones, on a machine whose
    /// transport is installed and not answering.</summary>
    internal static bool RepairForProbe(Func<bool> available, Action restart, int budgetMs, Action<string>? progress) =>
        TransportWork.Run(w => TryRestartHostController(w, available, restart, budgetMs), progress);

    /// <summary>The install itself. The caller holds the transport lock and
    /// has found no host controller answering.</summary>
    private static bool InstallLocked(TransportWork work)
    {
        // Another program's usbip-win2 installer still running (VIIPER,
        // Handheld Companion, or an SDK before 2.0.1) is about to make a host
        // controller of its own: its devnode.exe registers one without
        // looking for another (userspace/devnode/main.cpp:232-295), and
        // usbip-win2's script declares no SetupMutex (setup.iss at
        // v.0.9.8.1). Wait for it to end, then read the machine again.
        if (!WaitForRunningInstallers(TimeoutScale.Apply(300_000)))
            throw new InvalidOperationException(
                "A usbip-win2 installer another program started is still running after five minutes. " +
                "Try again once it has finished.");
        if (IsInstalled) return true;

        // A present host controller that does not answer is usbip-win2
        // installed with its device merely not started, or left
        // interface-less by an interrupted PnP operation. Restarting the
        // devnode republishes the interface in seconds. A second host
        // controller beside it is never the repair.
        var present = HostControllers().FindAll(c => c.Present);
        // One HIDMaestro registered whose driver install was cut short has no
        // driver, which no restart gives it. The driver install goes by
        // hardware id to every present devnode that carries it (hmswd
        // force-driver), so it runs only when that devnode is the one present
        // host controller: it never reaches another program's.
        if (present.Count == 1 && DriverInfPathOf(present[0].Id) == null && OwnerTokenOf(present[0].Id) is string token)
            return FinishInterruptedInstall(work, present[0].Id, token);
        foreach (var (id, _) in present)
        {
            if (DriverInfPathOf(id) == null && OwnerTokenOf(id) != null)
            {
                DeviceOrchestrator.LogDiag($"UsbipDriverInstaller: {id} is HIDMaestro's and has no driver, and another host controller is present, so it is left.");
                continue;
            }
            work.Report("Repairing the existing USB audio transport...");
            if (TryRestartHostController(work)) return true;

            throw new InvalidOperationException(
                $"usbip-win2's virtual host controller ({id}) is installed on this machine but not " +
                "available, and restarting the device did not recover it. HIDMaestro does not install " +
                "a second one beside it. Repair or reinstall usbip-win2, or restart Windows, and try again.");
        }
        if (present.Count > 0)
            throw new InvalidOperationException(
                $"usbip-win2's host controllers ({string.Join(", ", present.ConvertAll(c => c.Id))}) are present with no driver, beside one " +
                "another, so HIDMaestro neither installs a driver on them nor adds another. Remove HIDMaestro's usbip-win2 install " +
                "with the uninstall tool, or repair usbip-win2, and try again.");

        return InstallHostController(work);
    }

    // ── Moving a machine off the transport earlier releases installed ────
    //
    // HIDMaestro through v1.8.1 installed usbip-win2 0.9.7.7 (x64 only),
    // and v1.9.0 and v1.9.1 installed 0.9.7.5. The pin is now 0.9.8.1,
    // which carries the fix for the attach work item that blocked driver
    // unload, and a machine still carrying one of the older host
    // controllers is moved to it here with nothing for the user to do.
    //
    // This never runs the vendor installer. Run over an existing install
    // it launches the previous version's uninstaller, which shows a
    // window and deletes the extension INF bound to every USB root hub:
    // the whole USB tree re-enumerates and the global PnP lock is held
    // for tens of minutes. Measured on 26200, 2026-09-20. So the host
    // controller's own INF, SYS and CAT ship inside the assembly, and the
    // swap is one UpdateDriverForPlugAndPlayDevices call that forces the
    // pinned INF onto the existing host controller devnode.
    //
    // Only the host controller driver (usbip2_ude) changes. The root-hub
    // filter is left exactly as it is. The filter hands the host
    // controller its select-configuration, select-interface and pipe-reset
    // requests as a tagged control transfer, whose marker 0.9.8.1 reads
    // differently from 0.9.7.x, so beside an older filter those requests
    // never reach the device (UsbAudioEngine's notes on stream state).
    //
    // It acts on host controllers whose usbip2_ude.sys bytes match a release
    // an earlier HIDMaestro installed (LegacyUdes), whoever installed them:
    // the same release from usbip-win2's own installer, as Handheld
    // Companion's 0.9.7.7, has the same bytes and is moved too. So is every
    // other host controller that speaks an older request layout than the
    // pinned release, as 0.9.7.8 and 0.9.8.0 do: none of them receives in
    // the network stack's callbacks the way the SDK asks for
    // (VhciClient.PluginRequest). One that speaks the pinned release's
    // layout, and one whose layout the SDK does not know, is left alone.

    /// <summary>An older host controller: its usbip2_ude.sys hash, and the
    /// build stamp in its INF DriverVer, which tells its package apart in
    /// %windir%\INF. An empty stamp could not be read, and the package
    /// stays.</summary>
    internal readonly record struct LegacyUde(string Version, bool Arm64, string SysSha256, string DriverVer);

    /// <summary>The ones an earlier HIDMaestro release installed.</summary>
    internal static readonly LegacyUde[] LegacyUdes =
    {
        // 04/19/2026,21.14.27.907. Installed through v1.8.1.
        new("0.9.7.7", false, "51db440065393e588a6b2585508c50eb3e1510b7b06d9afa6c5bde583751ea7d", "21.14.27.907"),
        // 01/27/2026,8.49.53.229 and 01/30/2026,8.37.35.720. v1.9.0 and v1.9.1.
        new("0.9.7.5", false, "db9d6a97a043deab8e34122dcf429eaabb4af0d10279c8fea1248976a368c1d4", "8.49.53.229"),
        new("0.9.7.5", true, "2a969ba59b3ffe33227ca1de17759a189d085d51c4f4e0f34df0b244ee558ab8", "8.37.35.720"),
    };

    private const string UdeHardwareId = "ROOT\\USBIP_WIN2\\UDE";
    private static readonly string[] UdeFiles = { "usbip2_ude.inf", "usbip2_ude.sys", "usbip2_ude.cat" };

    /// <summary>SHA-256 of each pinned host controller file for this
    /// machine's architecture. The build checks the same values against
    /// UsbipPackage.json before embedding the files.</summary>
    internal static string PinnedUdeHash(string file) =>
        (RuntimeInformation.OSArchitecture == Architecture.Arm64, file) switch
        {
            (false, "usbip2_ude.inf") => "1ae9e8dc497929de1a6be1291ae1dca6a19e7fd6c0351e8c266f65dd91f15073",
            (false, "usbip2_ude.sys") => "abd4fc43dce40e027e4acc884cbfe92433e026206f6565c5ee5284a39441169a",
            (false, "usbip2_ude.cat") => "84dd6cc5985857adf1514a9ee202210ff3ee1384c9be40fd49d6810e23e25f3a",
            (true, "usbip2_ude.inf") => "04b6ac34874198fc73b6bb11c003fc89f87df9d504f78109eb2b500d05ef09c1",
            (true, "usbip2_ude.sys") => "38c64546938ea99b6c3ec69f3e5169ad79afc47a59faceb51cfb35d038e249a2",
            (true, "usbip2_ude.cat") => "14c2aa313740e362256d4da721e18751f0ecf0dc19b5c5f3887f084145a6af78",
            _ => throw new ArgumentOutOfRangeException(nameof(file)),
        };

    // Set once the move has nothing left to do in this process, whatever it
    // found. Written under s_lock.
    private static volatile bool s_legacyChecked;

    // The last move of this process that Windows did not finish, for the
    // message of a create that then fails (AfterFailedMove). Written under
    // s_lock, null once a move is finished, by this program or another.
    private static volatile MoveResult? s_unfinished;

    private static int s_legacyMoves;

    /// <summary>How many times this process moved the host controller off
    /// an older usbip-win2 onto the bundled one.</summary>
    internal static int LegacyMoves => Volatile.Read(ref s_legacyMoves);

    /// <summary>The move at the start of a USB/IP create, before the create
    /// holds a lock, a lease or the host controller: Windows takes a driver
    /// off a device only once every handle to it is closed. Where no host
    /// controller answers there is nothing to move, and the install comes
    /// with the device (<see cref="EnsureReady"/>). A create goes on whatever
    /// came of the move, on the driver that answers.
    ///
    /// <para>The move takes the host controller and its root hub out of the
    /// tree and back, which Windows asks about as it does about a removal,
    /// and it can last a minute. So a thread that owns a window lets the
    /// window answer meanwhile, as in the session sweep
    /// (<see cref="WindowThread.Run"/>).</para></summary>
    /// <param name="progress">Called on the calling thread. What a move on
    /// a thread of its own reports comes once it has ended.</param>
    /// <exception cref="InvalidOperationException">This process is removing
    /// HIDMaestro.</exception>
    internal static void MoveLegacyTransport(Action<string>? progress = null)
    {
        if (s_legacyChecked || !IsInstalled) return;
        // This thread's own handle, which the thread that runs the move
        // cannot close.
        VhciClient.CloseHeld();
        var later = new List<string>();
        int caller = Environment.CurrentManagedThreadId;
        WindowThread.Run(() =>
        {
            // The claim through the removal gate, with no lock of the SDK's
            // held, as before every machine-wide write.
            if (!MachineClaims.ClaimBeforeWrite()) throw new InvalidOperationException(MachineClaims.RemovingHereMessage);
            ReplaceLegacyTransportOnce(progress == null || Environment.CurrentManagedThreadId == caller ? progress : later.Add);
        });
        foreach (string message in later) EventRaise.Each(progress, message, "usbip-win2 install progress");
    }

    /// <summary>The move, once in this process. <paramref name="olderAnswers"/>
    /// stands in for <see cref="OlderDriverAnswers"/> in the offline
    /// check.</summary>
    internal static void ReplaceLegacyTransportOnce(Action<string>? progress, Func<bool>? olderAnswers = null)
    {
        if (s_legacyChecked) return;
        // Neither this move nor another program's, which this thread may
        // wait for, ends while the thread keeps the host controller open.
        VhciClient.CloseHeld();
        lock (s_lock)
        {
            if (s_legacyChecked) return;
            // The look takes no lock but the hub restart gate, for a moment.
            // On a machine whose host controller runs the pinned release,
            // which is every machine once moved, a composite create takes no
            // transport lock and starts no thread here.
            if (!(olderAnswers ?? OlderDriverAnswers)())
            {
                // Another program may have finished a move this one could
                // not. What this process noted while the older driver ran
                // is void then.
                s_unfinished = null;
                ForgetHubFilterPass();
                s_legacyChecked = true;
                return;
            }
            // The move is a transport deploy like the install: under the
            // transport lock, so two programs never force the host
            // controller's driver at once, and read again under it. A second
            // program waits here for the first one's move, with no handle to
            // the host controller. A lock this process could not take leaves
            // the move for its next composite create.
            bool ran = false, removing = false;
            MoveResult? result = null;
            try
            {
                TransportWork.Run(work =>
                {
                    // This process's own removal, started after the caller's
                    // claim: no move, and the move stays for a later create.
                    if (Uninstall.RemovalGate.RemovingHere)
                    {
                        Volatile.Write(ref removing, true);
                        return false;
                    }
                    Volatile.Write(ref ran, true);
                    result = ReplaceLegacyTransport(work);
                    return true;
                }, progress);
            }
            catch (Exception ex)
            {
                // The older package stays in the driver store. Whether its
                // driver still takes devices is open once Windows was asked
                // for the update, and a create that fails after that says
                // that Windows has to be restarted (AfterFailedMove).
                DeviceOrchestrator.LogDiag(Volatile.Read(ref ran)
                    ? $"UsbipDriverInstaller: legacy replace stopped: {ex.GetType().Name}: {ex.Message}"
                    : $"UsbipDriverInstaller: legacy replace not checked, the transport lock was not taken: {ex.GetType().Name}: {ex.Message}");
            }
            if (Volatile.Read(ref removing)) throw new InvalidOperationException(MachineClaims.RemovingHereMessage);
            // The next create tries a move that is not finished again. One
            // that did not get the lock learned nothing new.
            if (!Volatile.Read(ref ran)) return;
            s_unfinished = result is { End: MoveEnd.Unfinished } ? result : null;
            s_legacyChecked = s_unfinished == null;
        }
    }

    /// <summary>Whether an older driver answers now, or one may be on its
    /// way out or in: a hub restart or another program's move holds the gate,
    /// and the transport lock is where to wait for it. Read under the gate,
    /// so this program's handle never stands in the way of another's
    /// move.</summary>
    private static bool OlderDriverAnswers()
    {
        try
        {
            using var gate = HoldHubRestartGate(EndExitedAttaches);
            return InstalledLegacyUde() != null;
        }
        catch (Exception e) when (e is InvalidOperationException or UnauthorizedAccessException) { return true; }
    }

    /// <summary>What a wait for the gate does as it goes: a program killed
    /// inside its attach holds the gate until its connection ends
    /// (<see cref="VhciClient.Attach"/>).</summary>
    private static void EndExitedAttaches() => TcpConnectionOwner.EndConnectionsToExitedServers(UsbipBackend.IsOurPort);

    /// <summary>How a move ended.</summary>
    internal enum MoveEnd
    {
        /// <summary>The pinned driver answers.</summary>
        Current,
        /// <summary>The older driver runs on and takes devices.</summary>
        LeftAlone,
        /// <summary>The older driver runs on after Windows asked it to go,
        /// and may take no device until the pinned one replaces it.</summary>
        Unfinished,
    }

    /// <summary>A move's end, why the older driver runs on, and the programs
    /// that hold its host controller open when that is the reason.</summary>
    internal sealed record MoveResult(MoveEnd End, string Why = "", string? HeldBy = null);

    /// <summary>What a move does and asks, in one place, so the order can be
    /// checked with no host controller: why the host controller is in use,
    /// the programs that hold it open, why the last look for them leaves a
    /// doubt, the package's staging, the forced driver install with its exit
    /// code, which calls its argument once Windows is being asked, the note
    /// of an update that failed, the root hub filter over the new driver,
    /// the request layout of the driver that answers, and a clock.</summary>
    internal sealed record MoveSteps(Func<string?> InUse, Func<string?> HeldBy, Func<string?> Doubt, Action Prepare,
        Func<Action, int> Update, Action<string> Failed, Action Filter, Func<string?> Layout, Func<long> Clock, Action<int> Sleep);

    /// <summary>The move itself. Windows is asked for the update only while
    /// nothing uses the host controller and no program holds it open: a
    /// driver that Windows asked to go, and that stayed for a program's
    /// handle, takes no more devices. Both are read again right before the
    /// update. The move is done when the driver that answers speaks the
    /// pinned release's layout, whatever the update returned.
    ///
    /// <para><paramref name="unfinished"/> says that an earlier update left
    /// the older driver running. That one is waited for longer, since no
    /// device can be created before it is replaced. A program that opens the
    /// host controller between the last look and the update can still keep
    /// the older driver. The same update goes through once that program has
    /// let go, so it is made once more.</para>
    ///
    /// <para>A doubt about who holds the host controller open leaves a
    /// driver that takes devices alone. One that an update left running has
    /// nothing to lose. An update that fails before Windows was asked leaves
    /// the older driver as it was, and is no failed update. The root hub
    /// filter goes on last, while the caller still holds the gate every
    /// attach waits for.</para></summary>
    /// <exception cref="InvalidOperationException">No driver answered after
    /// the update, or the older one did after one that asked for no
    /// restart.</exception>
    internal static MoveResult Move(MoveSteps steps, bool unfinished)
    {
        const int pollMs = 250, lookMs = 100;
        string pinned = VhciClient.Layouts[0].Name;
        MoveResult Stays(string why, string? heldBy = null) => new(unfinished ? MoveEnd.Unfinished : MoveEnd.LeftAlone, why, heldBy);
        MoveResult Held(string by) => Stays($"{by} holds the host controller open", by);
        string? WaitForHolders()
        {
            long until = steps.Clock() + TimeoutScale.Apply(unfinished ? 5_000 : 1_000);
            while (true)
            {
                string? by = steps.HeldBy();
                if (by == null || steps.Clock() >= until) return by;
                steps.Sleep(lookMs);
            }
        }

        bool asked = false;
        try
        {
            if (steps.InUse() is { } use) return Stays(use);
            if (WaitForHolders() is { } holder) return Held(holder);
            if (steps.Doubt() is { } doubt && !unfinished) return Stays(doubt);
            steps.Prepare();
            for (int attempt = 1; ; attempt++)
            {
                if (steps.InUse() is { } usedNow) return Stays(usedNow);
                if (steps.HeldBy() is { } heldNow) return Held(heldNow);
                int exit = steps.Update(() => asked = true);
                unfinished = true;
                // The update has its own limit. The one for the answer
                // starts here. An older driver that answers after an update
                // that asks for a restart is the one that stays.
                long limit = steps.Clock() + TimeoutScale.Apply(60_000);
                string? layout;
                while ((layout = steps.Layout()) != pinned && (layout == null || exit != RestartWanted) && steps.Clock() < limit)
                    steps.Sleep(pollMs);
                if (layout == pinned) break;
                if (layout == null || exit != RestartWanted)
                    throw new InvalidOperationException(layout == null
                        ? $"The usbip-win2 {Version} host controller did not come up within the timeout after the driver update."
                        : $"The older host controller, with the request layout of {layout}, still answers after the driver update.");
                if (WaitForHolders() is { } late) return Held(late);
                if (attempt == 2) return Stays("Windows kept the older driver");
            }
        }
        catch (Exception ex) when (asked)
        {
            steps.Failed($"{ex.GetType().Name}: {ex.Message}");
            throw;
        }
        // The next create tries again, and this one can say why it failed.
        catch (Exception ex) when (unfinished)
        {
            return Stays($"its update did not start, {ex.GetType().Name}: {ex.Message.TrimEnd('.')}");
        }
        steps.Filter();
        return new(MoveEnd.Current);
    }

    /// <summary>Fast Startup keeps the drivers of the last session through a
    /// shutdown, and a restart does not.</summary>
    private const string RestartOnce = "Restart Windows once, with Restart and not Shut down, and create the controller again.";

    /// <summary>The exception of a USB/IP create that failed after a move
    /// that is not finished, or after a driver update that failed in this
    /// Windows session. It says what a user can do. Null when there was
    /// neither, or the create failed for a reason of its own: the pinned
    /// driver answers by now, or the older one does and refused the device
    /// with another error than the one it has for every device once Windows
    /// asked it to go.</summary>
    internal static InvalidOperationException? AfterFailedMove(Exception failure) =>
        MoveFailure(failure, s_unfinished, SessionValue(MoveFailedValue), VhciClient.InstalledLayout);

    /// <summary>The same with what it reads given: this process's unfinished
    /// move, the session's note of a failed update and the request layout of
    /// the driver that answers.</summary>
    internal static InvalidOperationException? MoveFailure(Exception failure, MoveResult? unfinished, string? failedUpdate, Func<string?> layout)
    {
        if (failure is not (System.ComponentModel.Win32Exception or TimeoutException) && failure.GetType() != typeof(InvalidOperationException)) return null;
        if (unfinished == null && failedUpdate == null) return null;
        if (layout() is { } spoken && (spoken == VhciClient.Layouts[0].Name
            || failure is not System.ComponentModel.Win32Exception { NativeErrorCode: ErrorOperationAborted })) return null;
        string what = $"usbip-win2's USB/IP host controller takes no device until its driver of release {Version} runs";
        if (unfinished is { } open)
            return open.HeldBy is { } by
                ? new HMResourceInUseException($"{what}, and {by} holds the older driver open. Close that program and create the controller again, or restart Windows.",
                    "USB/IP host controller", null, failure)
                : new InvalidOperationException($"{what} ({open.Why}). {RestartOnce}", failure);
        return new InvalidOperationException($"{what}, and its update failed in this Windows session ({failedUpdate}). {RestartOnce}", failure);
    }

    /// <summary>ERROR_OPERATION_ABORTED (winerror.h), which a driver's
    /// STATUS_CANCELLED becomes. usbip2_ude of 0.9.7.5 to 0.9.8.0 completes
    /// every plug-in with it once Windows asked it to go
    /// (vhci_ioctl.cpp).</summary>
    private const int ErrorOperationAborted = 995;

    /// <summary>The older host controller this machine runs, or null when it
    /// runs none, or its owner keeps the transport as it is. The driver that
    /// answers decides, not the file behind its service: after an update
    /// Windows did not finish, the file is the pinned one and the older
    /// driver still runs.</summary>
    private static LegacyUde? InstalledLegacyUde()
    {
        // A machine whose owner wants the transport left as it is, and the
        // battery, which has to be able to run a composite on an older
        // transport first.
        if (Environment.GetEnvironmentVariable("HIDMAESTRO_KEEP_TRANSPORT") == "1")
        {
            DeviceOrchestrator.LogDiag("UsbipDriverInstaller: HIDMAESTRO_KEEP_TRANSPORT=1; not replacing the host controller.");
            return null;
        }

        string? layout = VhciClient.InstalledLayout();
        if (layout == null) return null;
        if (layout == VhciClient.Layouts[0].Name)
        {
            DeviceOrchestrator.LogDiag($"UsbipDriverInstaller: host controller speaks the layout of {Version}.");
            return null;
        }
        string? sys = InstalledUdeImagePath();
        if (sys == null || !File.Exists(sys)) return null;
        string installed = Sha256Of(sys);
        bool arm64 = RuntimeInformation.OSArchitecture == Architecture.Arm64;
        return IsPinnedUde(installed)
            ? new LegacyUde(layout, arm64, installed, SessionValue(MovedFromValue) ?? "")
            : LegacyUdeOf(installed, arm64, () => layout, InstalledUdeDriverVersion);
    }

    private static bool IsPinnedUde(string sysSha256) =>
        sysSha256.Equals(PinnedUdeHash("usbip2_ude.sys"), StringComparison.OrdinalIgnoreCase);

    /// <summary>The host controller to move off, or null when the installed
    /// one stays: one of <see cref="LegacyUdes"/> by its bytes, or one that
    /// speaks an older request layout than the pinned release. The layout
    /// and the driver version are read only for bytes that are neither
    /// pinned nor known.</summary>
    internal static LegacyUde? LegacyUdeOf(string sysSha256, bool arm64, Func<string?> layout, Func<string?> driverVersion)
    {
        foreach (var legacy in LegacyUdes)
            if (legacy.Arm64 == arm64 && sysSha256.Equals(legacy.SysSha256, StringComparison.OrdinalIgnoreCase))
                return legacy;
        if (IsPinnedUde(sysSha256)) return null;
        return layout() is { } spoken && spoken != VhciClient.Layouts[0].Name
            ? new LegacyUde(spoken, arm64, sysSha256, driverVersion() ?? "")
            : null;
    }

    /// <summary>The version part of the DriverVer the running host
    /// controller was installed with, or null.</summary>
    private static string? InstalledUdeDriverVersion()
    {
        foreach (var (id, present) in HostControllers())
            if (present && CM_Locate_DevNodeW(out uint devInst, id, CM_LOCATE_DEVNODE_NORMAL) == CR_SUCCESS &&
                GetStringProperty(devInst, DEVPKEY_Device_DriverVersion) is { Length: > 0 } version)
                return version;
        return null;
    }

    /// <summary>The move with its real steps, under the transport lock. It
    /// holds the hub restart gate from the first check to the filter on the
    /// new driver's root hub, so no attach of another program lands between
    /// a check and the update, or on the hub before its filter, and an
    /// attach that comes meanwhile waits with no handle
    /// (<see cref="VhciClient.Attach"/>).</summary>
    private static MoveResult ReplaceLegacyTransport(TransportWork work)
    {
        if (InstalledLegacyUde() is not LegacyUde old)
        {
            // Another program moved it while this one waited for the lock.
            ForgetHubFilterPass();
            return new(MoveEnd.Current);
        }
        bool unfinished = IsPinnedUde(old.SysSha256);
        var sw = Stopwatch.StartNew();
        string inf = "";
        IDisposable gate;
        try { gate = HoldHubRestartGate(EndExitedAttaches); }
        catch (InvalidOperationException)
        {
            return new(unfinished ? MoveEnd.Unfinished : MoveEnd.LeftAlone, "another program's attach or a hub restart did not end in time");
        }
        Volatile.Write(ref s_moveGateAt, Stopwatch.GetTimestamp());
        MoveResult result;
        VhciClient.HandleLook look = VhciClient.HandleLook.Nothing;
        using (gate)
        {
            result = Move(new MoveSteps(
                InUse,
                HeldBy: () => (look = VhciClient.LookForHolders()).HeldBy,
                Doubt: () => HolderDoubt(look),
                Prepare: () =>
                {
                    work.Report($"Updating the USB audio transport to usbip-win2 {Version}...");
                    DeviceOrchestrator.LogDiag($"UsbipDriverInstaller: replacing the usbip-win2 {old.Version} host controller with {Version}" +
                        $"{(unfinished ? ", after an update that left it running" : "")}.");
                    inf = StageUdePackage();
                    // The 0.9.7.5 INF wrote KMDF's debug values, and the
                    // pinned INF does not: clear them before the new driver
                    // loads.
                    ClearStaleVerifier(new[] { ReadInfText(inf) }, "before the move");
                },
                // hmswd force-driver puts this INF on every device carrying
                // the hardware id whatever the installed package's
                // DriverVer.
                Update: asked => ForceDriver(inf, asked),
                Failed: why => NoteForThisSession(MoveFailedValue, why),
                // The passes while the older driver ran left its hub alone,
                // and the host controller's interface is the same one now.
                Filter: () =>
                {
                    ForgetHubFilterPass();
                    HubFilterPassInInstall(gateHeld: true);
                },
                VhciClient.InstalledLayout, () => Environment.TickCount64, Thread.Sleep), unfinished);
        }

        if (result.End != MoveEnd.Current)
        {
            // The package of the driver that runs on stays in the store, and
            // its version is kept for the create that finishes the move.
            if (result.End == MoveEnd.Unfinished && old.DriverVer.Length > 0) NoteForThisSession(MovedFromValue, old.DriverVer);
            DeviceOrchestrator.LogDiag($"UsbipDriverInstaller: {old.Version} host controller {(result.End == MoveEnd.LeftAlone ? "left alone" : "still runs after an update")}: {result.Why}.");
            return result;
        }

        // Only now is the old package unused, so a plain delete works and
        // nothing has to be forced. Best effort: a package left behind is
        // inert, it just ranks first again if the devnode is ever recreated.
        foreach (string oem in old.DriverVer.Length > 0 ? LegacyUdePackages(old.DriverVer) : new())
        {
            int rc = RunPnputil($"/delete-driver {oem}");
            DeviceOrchestrator.LogDiag($"UsbipDriverInstaller:   pnputil /delete-driver {oem} -> {rc}");
        }
        ForgetMovedFrom();
        // A host controller HIDMaestro installed stays HIDMaestro's on its
        // new package.
        UsbipInstallRecord.RefreshDriver();
        Interlocked.Increment(ref s_legacyMoves);
        DeviceOrchestrator.LogDiag($"UsbipDriverInstaller: host controller is {Version} after {sw.ElapsedMilliseconds} ms.");
        work.Report("USB audio transport ready.");
        return result;
    }

    /// <summary>The install record's value with the time, in UTC ticks, at
    /// which a move first met a program that would not let its handles be
    /// read.</summary>
    private const string HolderDoubtValue = "HolderDoubtSince";

    /// <summary>Why the older driver stays although no program was found to
    /// hold it open, or null.
    ///
    /// <para>With SeDebugPrivilege the look reads every process but two
    /// kinds. One that Windows itself keeps every program out of is on every
    /// PC: Windows' own, and the service of an antivirus. Windows runs only
    /// programs signed for it that way, which no client of usbip-win2 is, so
    /// it is passed over. A process that a driver guards, as an antivirus or
    /// a game's protection does, could be anyone's. The driver that runs
    /// works, and one that Windows asked to go under an open handle takes no
    /// device until Windows restarts, so the older driver stays, for a day
    /// at most (<see cref="DoubtHolds"/>): some of these refuse as long as
    /// they are installed.</para></summary>
    private static string? HolderDoubt(VhciClient.HandleLook look)
    {
        static string Names(IReadOnlyList<int> pids) => string.Join(", ", System.Linq.Enumerable.Select(pids, VhciClient.Named));
        if (look.Protected.Count > 0 && DeviceOrchestrator.DiagEnabled)
            DeviceOrchestrator.LogDiag($"UsbipDriverInstaller: processes that Windows keeps every program out of, their handles not read: {Names(look.Protected)}.");
        if (look.Guarded.Count == 0) return null;
        string guarded = Names(look.Guarded);
        DeviceOrchestrator.LogDiag($"UsbipDriverInstaller: other processes whose handles were not read: {guarded}.");
        try
        {
            using var k = Microsoft.Win32.Registry.LocalMachine.CreateSubKey(UsbipInstallRecord.Key);
            DateTime now = DateTime.UtcNow;
            DateTime? since = k.GetValue(HolderDoubtValue) is long ticks ? new DateTime(ticks, DateTimeKind.Utc) : null;
            if (since == null) k.SetValue(HolderDoubtValue, now.Ticks, Microsoft.Win32.RegistryValueKind.QWord);
            return DoubtHolds(since, now) ? $"the handles of {guarded} could not be read, and one can be to the host controller" : null;
        }
        // A doubt that cannot be dated would last for good.
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException or ArgumentException) { return null; }
    }

    /// <summary>Whether a doubt first met at <paramref name="since"/> still
    /// keeps the older driver at <paramref name="now"/>. One from the future
    /// is of a clock that was set back, and is over.</summary>
    internal static bool DoubtHolds(DateTime? since, DateTime now) =>
        since is not { } from || (now >= from && now - from < TimeSpan.FromDays(1));

    /// <summary>Why the older host controller is in use, or null when
    /// nothing uses it. Its driver never changes under a device someone uses,
    /// this program's or another's.
    ///
    /// <para>A host controller that has carried a device since Windows
    /// started does not answer Windows' request to go. Measured on 26200,
    /// 2026-09-20: the forced update then waits four minutes for it, the old
    /// image stays loaded, the new package cannot start, and the transport
    /// is gone until Windows next starts. An unused controller lets go at
    /// once. Windows keeps the last arrival time of every device that ever
    /// attached through the controller, whoever attached it, so that is what
    /// decides. A device the driver has saved is attached at every start of
    /// the driver, and tried again while its server does not answer
    /// (persistent.cpp <c>plugin_persistent_devices</c>), which leaves no
    /// arrival, so one counts as well. Any doubt means in use.</para></summary>
    private static string? InUse()
    {
        int imports = VhciClient.GetImportedDevices().Count;
        if (imports > 0) return $"{imports} attached device(s)";
        int saved = VhciClient.SavedDevices();
        if (saved != 0) return saved > 0 ? $"{saved} saved device(s), which its driver attaches by itself" : "its saved devices could not be read";
        return HostControllerUsedSinceBoot(out string why) ? why : null;
    }

    /// <summary>True when any device has arrived through a usbip host
    /// controller since Windows started, or when that cannot be ruled
    /// out.</summary>
    private static bool HostControllerUsedSinceBoot(out string why)
    {
        try
        {
            // A failed update leaves a host controller whose driver may no
            // longer be there to read.
            if (SessionValue(MoveFailedValue) is { } failed) { why = failed; return true; }
            var (startNow, startThen) = WindowsStarted();

            // The controller's one present child is its virtual root hub,
            // and every attached device is a child of that hub.
            var hubs = new System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int driven = 0;
            for (int n = 0; n < 16; n++)
            {
                if (CM_Locate_DevNodeW(out uint devInst, $"ROOT\\USB\\{n:D4}", CM_LOCATE_DEVNODE_NORMAL) != CR_SUCCESS) continue;
                bool isUde = false;
                foreach (var id in GetMultiSz(devInst, CM_DRP_HARDWAREID))
                    if (id.IndexOf("USBIP_WIN2", StringComparison.OrdinalIgnoreCase) >= 0) { isUde = true; break; }
                if (!isUde) continue;
                // A host controller with no driver, an install cut short
                // before it, has loaded nothing and carried nothing.
                if (string.IsNullOrEmpty(GetStringProperty(devInst, DEVPKEY_Device_DriverInfPath))) continue;
                driven++;
                if (CM_Get_Child(out uint hub, devInst, 0) != CR_SUCCESS) { why = $"ROOT\\USB\\{n:D4} has no root hub to inspect"; return true; }
                var buf = new char[512];
                if (CM_Get_Device_IDW(hub, buf, buf.Length, 0) != CR_SUCCESS) { why = "root hub id unreadable"; return true; }
                hubs.Add(new string(buf).TrimEnd('\0'));
            }
            if (driven == 0) { why = ""; return false; }
            if (hubs.Count == 0) { why = "no usbip root hub found"; return true; }

            if (CM_Get_Device_ID_List_SizeW(out uint len, "USB", CM_GETIDLIST_FILTER_ENUMERATOR) != CR_SUCCESS) { why = "device list unreadable"; return true; }
            var list = new char[len];
            if (CM_Get_Device_ID_ListW("USB", list, len, CM_GETIDLIST_FILTER_ENUMERATOR) != CR_SUCCESS) { why = "device list unreadable"; return true; }

            foreach (string id in new string(list).Split('\0', StringSplitOptions.RemoveEmptyEntries))
            {
                // Phantom lookup: a device that attached and left is what
                // this is looking for.
                if (CM_Locate_DevNodeW(out uint dev, id, CM_LOCATE_DEVNODE_PHANTOM) != CR_SUCCESS) continue;
                string? parent = GetStringProperty(dev, DEVPKEY_Device_Parent);
                if (parent == null || !hubs.Contains(parent)) continue;
                DateTime? arrived = GetFileTimeProperty(dev, DEVPKEY_Device_LastArrivalDate);
                if (arrived == null) { why = $"{id} has no arrival time"; return true; }
                if (SinceStart(arrived.Value, startNow, startThen)) { why = $"{id} arrived at {arrived.Value:HH:mm:ss}Z, after Windows started"; return true; }
            }
            // An uninstall that kept the host controller for this reason
            // removed the records above and left a note for the rest of the
            // Windows session (NoteCarriedThisSession).
            if (CarriedThisSession() is { } noted) { why = noted; return true; }
            why = "";
            return false;
        }
        catch (Exception ex)
        {
            why = $"could not be determined ({ex.GetType().Name})";
            return true;
        }
    }

    /// <summary>Whether <paramref name="stamp"/>, a time Windows wrote,
    /// came after Windows started, whose start is given on the clock as it is
    /// now and as it was at the start. A clock that was set since has stamps
    /// of both kinds, so the earlier start decides, and a stamp that could be
    /// from before the start counts as after it.</summary>
    internal static bool SinceStart(DateTime stamp, DateTime startNow, DateTime startThen) =>
        stamp >= (startNow < startThen ? startNow : startThen);

    /// <summary>When Windows started, on the clock as it is now and as it was
    /// at the start.</summary>
    private static (DateTime Now, DateTime Then) WindowsStarted()
    {
        var info = new byte[48];
        int status = NtQuerySystemInformation(3 /* SystemTimeOfDayInformation */, info, info.Length, out _);
        if (status != 0) throw new InvalidOperationException($"the start time of Windows was not read (0x{status:X8})");
        return (DateTime.UtcNow - TimeSpan.FromMilliseconds(Environment.TickCount64), StartThen(info));
    }

    /// <summary>The start of Windows on the clock of that moment, from a
    /// SYSTEM_TIMEOFDAY_INFORMATION (phnt ntexapi.h): BootTime at 0, and
    /// BootTimeBias at 32. A change of the clock moves both by the same
    /// amount (KeSetSystemTime in ReactOS's ntoskrnl/ke/clock.c), so their
    /// difference is the start as the clock read it then.</summary>
    internal static DateTime StartThen(ReadOnlySpan<byte> timeOfDay) =>
        DateTime.FromFileTimeUtc(BitConverter.ToInt64(timeOfDay) - BitConverter.ToInt64(timeOfDay[32..]));

    [LibraryImport("ntdll.dll")]
    private static partial int NtQuerySystemInformation(int infoClass, [Out] byte[] info, int length, out int written);

    /// <summary>The volatile key with what this Windows session has to know
    /// about the host controller: that it carried a device, or that a driver
    /// update failed on it. Windows drops a volatile key at the next restart,
    /// which is when both stop being true. A release before 2.4.4 takes the
    /// key alone for a note that the host controller was used.</summary>
    internal const string CarriedThisSessionKey = @"SOFTWARE\HIDMaestroUsbipSession";
    private const string CarriedValue = "Carried";

    /// <summary>Why a driver update failed after Windows was asked for it.
    /// No program asks again in this Windows session.</summary>
    private const string MoveFailedValue = "MoveFailed";

    /// <summary>The version in the DriverVer of the package whose driver runs
    /// on after an update Windows did not finish. The create that finishes
    /// the move deletes that package.</summary>
    private const string MovedFromValue = "MovedFrom";

    /// <summary>Note that a host controller carried a device since Windows
    /// started, with the reading's reason. The uninstall writes it before
    /// it removes anything: it keeps such a host controller until a restart
    /// and removes the device records <see cref="HostControllerUsedSinceBoot"/>
    /// reads, and without the note a second removal in the same session, or
    /// the move off an older host controller, would take the controller for
    /// one that is safe to remove.</summary>
    internal static void NoteCarriedThisSession(string why) => NoteForThisSession(CarriedValue, why);

    private static void NoteForThisSession(string value, string text)
    {
        try
        {
            using var k = Microsoft.Win32.Registry.LocalMachine.CreateSubKey(CarriedThisSessionKey,
                Microsoft.Win32.RegistryKeyPermissionCheck.Default, Microsoft.Win32.RegistryOptions.Volatile);
            // The first text stands: a later reading is this note's own.
            if (k.GetValue(value) == null) k.SetValue(value, text);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            DeviceOrchestrator.LogDiag($"UsbipDriverInstaller: the session note was not written: {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>One value of the session key, or null when it is not
    /// there.</summary>
    private static string? SessionValue(string value)
    {
        try
        {
            using var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(CarriedThisSessionKey);
            return k?.GetValue(value) as string is { Length: > 0 } text ? text : null;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException) { return null; }
    }

    /// <summary>Delete the older package's version once the move is
    /// finished, and the key with it when it holds nothing else.</summary>
    private static void ForgetMovedFrom()
    {
        try
        {
            bool empty;
            using (var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(CarriedThisSessionKey, writable: true))
            {
                if (k == null) return;
                k.DeleteValue(MovedFromValue, throwOnMissingValue: false);
                empty = k.ValueCount == 0;
            }
            if (empty) ClearCarriedThisSession();
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException) { }
    }

    /// <summary>The note's reason, or null when no note stands. The older
    /// package's version alone is no note of use.</summary>
    internal static string? CarriedThisSession()
    {
        try
        {
            using var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(CarriedThisSessionKey);
            return k == null ? null : NoteIn(value => k.GetValue(value) as string, k.GetValueNames());
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException) { return null; }
    }

    /// <summary>The note in the session key's values.</summary>
    internal static string? NoteIn(Func<string, string?> read, string[] names)
    {
        foreach (string value in new[] { CarriedValue, MoveFailedValue })
            if (read(value) is { Length: > 0 } why) return why;
        return names.Length == 1 && names[0].Equals(MovedFromValue, StringComparison.OrdinalIgnoreCase)
            ? null
            : "noted by a removal earlier in this Windows session";
    }

    /// <summary>Whether the session key is there, whatever it holds.</summary>
    internal static bool SessionKeyExists()
    {
        try
        {
            using var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(CarriedThisSessionKey);
            return k != null;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException) { return false; }
    }

    /// <summary>Delete the note, once no host controller is left for it to
    /// describe. True when no note stands afterward.</summary>
    internal static bool ClearCarriedThisSession()
    {
        try { Microsoft.Win32.Registry.LocalMachine.DeleteSubKeyTree(CarriedThisSessionKey, throwOnMissingSubKey: false); }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException) { }
        return !SessionKeyExists();
    }

    private static string? GetStringProperty(uint devInst, DEVPROPKEY key)
    {
        uint size = 0;
        CM_Get_DevNode_PropertyW(devInst, ref key, out _, null, ref size, 0);
        if (size == 0) return null;
        var buf = new byte[size];
        if (CM_Get_DevNode_PropertyW(devInst, ref key, out uint type, buf, ref size, 0) != CR_SUCCESS || type != DEVPROP_TYPE_STRING) return null;
        return System.Text.Encoding.Unicode.GetString(buf, 0, (int)size).TrimEnd('\0');
    }

    private static DateTime? GetFileTimeProperty(uint devInst, DEVPROPKEY key)
    {
        uint size = 8;
        var buf = new byte[8];
        if (CM_Get_DevNode_PropertyW(devInst, ref key, out uint type, buf, ref size, 0) != CR_SUCCESS || type != DEVPROP_TYPE_FILETIME) return null;
        return DateTime.FromFileTimeUtc(BitConverter.ToInt64(buf, 0));
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DEVPROPKEY { public Guid fmtid; public uint pid; }

    private static readonly DEVPROPKEY DEVPKEY_Device_Parent =
        new() { fmtid = new Guid("4340a6c5-93fa-4706-972c-7b648008a5a7"), pid = 8 };
    private static readonly DEVPROPKEY DEVPKEY_Device_LastArrivalDate =
        new() { fmtid = new Guid("83da6326-97a6-4088-9453-a1923f573b29"), pid = 102 };
    private const uint DEVPROP_TYPE_FILETIME = 0x10;
    private const uint DEVPROP_TYPE_STRING = 0x12;
    private const uint CM_LOCATE_DEVNODE_PHANTOM = 1;
    private const uint CM_GETIDLIST_FILTER_ENUMERATOR = 1;

    [LibraryImport("cfgmgr32.dll")]
    private static partial int CM_Get_DevNode_PropertyW(uint dnDevInst, ref DEVPROPKEY propertyKey, out uint propertyType, byte[]? buffer, ref uint bufferSize, uint flags);
    [LibraryImport("cfgmgr32.dll")]
    private static partial int CM_Get_Child(out uint child, uint parent, uint flags);
    [LibraryImport("cfgmgr32.dll")]
    private static partial int CM_Get_Parent(out uint parent, uint devInst, uint flags);
    [LibraryImport("cfgmgr32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int CM_Get_Device_IDW(uint dnDevInst, [Out] char[] buffer, int bufferLen, uint flags);
    [LibraryImport("cfgmgr32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int CM_Get_Device_ID_List_SizeW(out uint length, string? filter, uint flags);
    [LibraryImport("cfgmgr32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int CM_Get_Device_ID_ListW(string? filter, [Out] char[] buffer, uint length, uint flags);

    /// <summary>Write the pinned host controller files to an
    /// administrators-only directory, verify each against its pinned hash,
    /// write the BSD-2-Clause notice beside them, and return the INF's
    /// path.</summary>
    internal static string StageUdePackage()
    {
        string arch = RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "arm64" : "x64";
        string dir = ProtectedStaging.DirFor(ProtectedStaging.OperationUsbipUde);

        var asm = typeof(UsbipDriverInstaller).Assembly;
        foreach (string file in UdeFiles)
        {
            string logical = $"HIDMaestro.Usbip.{arch}.{file}";
            using var src = asm.GetManifestResourceStream(logical)
                ?? throw new InvalidOperationException($"Embedded resource '{logical}' is missing from HIDMaestro.Core.dll.");
            // Verified against the pinned per-file hash from UsbipPackage.json.
            ProtectedStaging.StageStream(dir, file, src, PinnedUdeHash(file));
        }

        // The license's "documentation and/or other materials provided with
        // the distribution", met where the driver is deployed from. The
        // notice is embedded in the assembly as well.
        try
        {
            using var notice = asm.GetManifestResourceStream("HIDMaestro.Resources." + NoticeFile);
            if (notice != null)
            {
                using var nf = File.Create(Path.Combine(dir, NoticeFile));
                notice.CopyTo(nf);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return Path.Combine(dir, "usbip2_ude.inf");
    }

    /// <summary>Pin the staged host controller package's directory and
    /// every directory above it (<see cref="ProtectedStaging.Pin"/>), and
    /// hold each of its files, checked against its pinned hash through the
    /// hold.</summary>
    private static ProtectedStaging.Pinned PinUdePackage(string inf)
    {
        string dir = Path.GetDirectoryName(inf)!;
        var pin = ProtectedStaging.Pin(dir);
        try
        {
            foreach (string file in UdeFiles)
                pin.Hold(Path.Combine(dir, file), PinnedUdeHash(file));
            return pin;
        }
        catch
        {
            pin.Dispose();
            throw;
        }
    }

    /// <summary>Full path of the usbip2_ude.sys the service is set to load,
    /// or null when the service does not exist.</summary>
    internal static string? InstalledUdeImagePath() => InstalledImagePath("usbip2_ude");

    /// <summary>Full path of the image the driver service
    /// <paramref name="service"/> is set to load, or null when the service
    /// does not exist. An INF that leaves its image in the driver store has
    /// the service load it from there.</summary>
    private static string? InstalledImagePath(string service)
    {
        try
        {
            using var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{service}");
            if (k?.GetValue("ImagePath") is not string image || image.Length == 0) return null;
            string windir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            const string sysroot = @"\SystemRoot\";
            if (image.StartsWith(sysroot, StringComparison.OrdinalIgnoreCase))
                return Path.Combine(windir, image[sysroot.Length..]);
            if (image.StartsWith(@"\??\", StringComparison.Ordinal))
                return image[4..];
            if (image.StartsWith("System32", StringComparison.OrdinalIgnoreCase))
                return Path.Combine(windir, image);
            return image;
        }
        catch { return null; }
    }

    /// <summary>Published names (oemNN.inf) of every driver-store package
    /// that is the given release's usbip2_ude. Read from the INF files themselves, so
    /// it does not depend on the language pnputil prints in.</summary>
    private static System.Collections.Generic.List<string> LegacyUdePackages(string driverVer)
    {
        var found = new System.Collections.Generic.List<string>();
        try
        {
            string infDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "INF");
            foreach (string path in Directory.EnumerateFiles(infDir, "oem*.inf"))
            {
                string text;
                try
                {
                    byte[] raw = File.ReadAllBytes(path);
                    text = raw.Length >= 2 && raw[0] == 0xFF && raw[1] == 0xFE
                        ? System.Text.Encoding.Unicode.GetString(raw)
                        : System.Text.Encoding.UTF8.GetString(raw);
                }
                catch { continue; }
                if (text.IndexOf("usbip2_ude", StringComparison.OrdinalIgnoreCase) < 0) continue;
                if (text.IndexOf(driverVer, StringComparison.Ordinal) < 0) continue;
                found.Add(Path.GetFileName(path));
            }
        }
        catch { }
        return found;
    }

    private static string Sha256Of(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
    }

    /// <summary>pnputil from System32, through the same runner as every
    /// other pnputil call: its output drained as it comes, so the timeout
    /// holds when pnputil hangs.</summary>
    private static int RunPnputil(string arguments) => PnputilHelper.Run(arguments, timeoutMs: 60_000).exitCode;

    /// <summary>The INF of usbip-win2's host controller package.</summary>
    internal const string ProductInf = "usbip2_ude.inf";

    /// <summary>Wait up to <paramref name="timeoutMs"/> for every running
    /// usbip-win2 installer, another program's, to end. Returns false when
    /// one still runs. An installer is a process whose name starts with
    /// <c>USBip-</c>: the release installers' own name, and the setup Inno
    /// Setup's loader extracts and runs under the same name with
    /// <c>.tmp</c> (issrc Projects/SetupLdr.dpr, the temporary directory
    /// and <c>PathChangeExt(PathExtractName(SelfFilename), '.tmp')</c>).
    /// Coexistence probe section Z calls this through reflection.</summary>
    internal static bool WaitForRunningInstallers(int timeoutMs)
    {
        var until = Environment.TickCount64 + timeoutMs;
        while (true)
        {
            var running = new List<Process>();
            foreach (var p in Process.GetProcesses())
            {
                bool installer = false;
                try { installer = p.Id != Environment.ProcessId && p.ProcessName.StartsWith("USBip-", StringComparison.OrdinalIgnoreCase); }
                catch (InvalidOperationException) { /* exited while read */ }
                if (installer) running.Add(p);
                else p.Dispose();
            }
            try
            {
                if (running.Count == 0) return true;
                DeviceOrchestrator.LogDiag($"UsbipDriverInstaller: waiting for a running usbip-win2 installer (pid {running[0].Id}).");
                foreach (var p in running)
                {
                    int left = (int)Math.Max(0, until - Environment.TickCount64);
                    try { if (!p.WaitForExit(left)) return false; }
                    catch (InvalidOperationException) { /* not ours to wait on, or gone */ }
                    catch (System.ComponentModel.Win32Exception) { /* access denied: polled below */ }
                }
                if (Environment.TickCount64 >= until) return false;
            }
            finally { foreach (var p in running) p.Dispose(); }
            Thread.Sleep(100);
        }
    }

    /// <summary>usbip-win2's uninstall entry, from its <c>AppId</c>.</summary>
    internal const string UninstallEntryKey =
        @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{199505b0-b93d-4521-a8c7-897818e0205a}_is1";

    /// <summary>Restart the vhci devnode so it republishes its device
    /// interface. This is the cheap repair for an installed-but-unusable
    /// transport, and it never touches the root-hub filter INF.
    ///
    /// <para>Done through CfgMgr rather than <c>pnputil /restart-device</c>
    /// because that command's <c>/deviceid</c> form does not exist on
    /// Windows 10's pnputil, where it prints usage and exits zero: a
    /// silent no-op that would make this repair look like it ran. The
    /// remove-then-setup pair below is the documented restart sequence
    /// and behaves the same on 10 and 11.</para></summary>
    private static bool TryRestartHostController(TransportWork work) =>
        TryRestartHostController(work, VhciClient.IsAvailable, RestartHostControllerDevnode, TimeoutScale.Apply(30_000));

    private static bool TryRestartHostController(TransportWork work, Func<bool> available, Action restart, int budgetMs)
    {
        // Every CfgMgr call here can block indefinitely inside the PnP
        // subsystem: CM_Query_And_Remove_SubTree waits on the driver
        // stack's removal, and a wedged PnP operation elsewhere on the
        // machine holds a global lock that stalls all of them. Observed
        // during development, where an unrelated stuck pnputil made this
        // sequence hang for tens of minutes.
        //
        // A repair must never be able to hang a consumer's
        // CreateController call, so the PnP work runs on a background
        // thread and this method only ever waits a bounded time for the
        // OUTCOME it cares about: the device interface reappearing. If
        // the thread is still stuck when the budget expires, the repair
        // reports failure and the thread is left to finish (background, so
        // it cannot keep the process alive). The transport lock stays held
        // until it does: a second program waits for it, or gives up after
        // the lock's timeout, and never repairs the same devnode alongside
        // it.
        var worker = new Thread(() =>
        {
            try { restart(); }
            catch { /* the poll below is the only verdict that matters */ }
        })
        { IsBackground = true, Name = "HMUsbipRepair" };
        worker.Start();
        work.HoldLockFor(worker);

        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < budgetMs)
        {
            if (available())
            {
                work.Report("USB audio transport ready.");
                return true;
            }
            Thread.Sleep(250);
        }
        return false;
    }

    /// <summary>The restart itself: start the vhci devnode, and when that
    /// fails, remove and set it up again.</summary>
    private static void RestartHostControllerDevnode()
    {
        // Same instance-number caveat as StampOwnerHardwareId: the vhci root
        // is not always 0000. Repair the first present controller that
        // carries the usbip UDE id and has a driver: one with no driver, an
        // install of HIDMaestro's cut short, has nothing a restart starts,
        // and InstallLocked finishes it or leaves it.
        uint devInst = 0;
        bool located = false;
        for (int n = 0; n < 16 && !located; n++)
        {
            if (CM_Locate_DevNodeW(out devInst, $"ROOT\\USB\\{n:D4}", CM_LOCATE_DEVNODE_NORMAL) != CR_SUCCESS)
                continue;
            if (string.IsNullOrEmpty(GetStringProperty(devInst, DEVPKEY_Device_DriverInfPath)))
                continue;
            foreach (var hwid in GetMultiSz(devInst, CM_DRP_HARDWAREID))
                if (hwid.IndexOf("USBIP_WIN2", StringComparison.OrdinalIgnoreCase) >= 0) { located = true; break; }
        }
        if (!located)
            return;

        // Start it first. The common broken state is a devnode that is
        // root-enumerated with its driver loaded but never started
        // (DN_STARTED clear, no problem code), and for that a plain setup is
        // the whole fix: cheap, and it does not block the way a subtree
        // removal does. Only escalate to remove-and-setup when starting
        // fails.
        if (CM_Setup_DevNode(devInst, CM_SETUP_DEVNODE_READY) == CR_SUCCESS)
            return;

        CM_Query_And_Remove_SubTreeW(devInst, out _, IntPtr.Zero, 0, 0);
        if (CM_Setup_DevNode(devInst, CM_SETUP_DEVNODE_READY) != CR_SUCCESS
            && CM_Locate_DevNodeW(out uint root, null, CM_LOCATE_DEVNODE_NORMAL) == CR_SUCCESS)
        {
            // Still not up, so ask the root to re-enumerate and let PnP
            // rebuild the devnode.
            CM_Reenumerate_DevNode(root, 0);
        }
    }

    /// <summary>Additional hardware ID stamped onto the emulated host
    /// controller so a composite persona's devnode ancestry names
    /// HIDMaestro (issue #42).
    ///
    /// <para>A composite persona is byte-for-byte a real Sony pad at every
    /// level a filter can inspect, which is required for the UAC class
    /// driver to bind and must not change. That leaves a host with nothing
    /// of its own to match on: the standard HIDMAESTRO token every UMDF2
    /// virtual carries in its hardware IDs is absent from the whole chain,
    /// so a consumer filtering its own virtual pads out of enumeration
    /// picks the persona up as a second controller. On hardware that
    /// showed up as SDL assigning player index 1 and lighting a lone pad
    /// red.</para>
    ///
    /// <para>The token goes on the host controller, the one node
    /// HIDMaestro brings to the tree, and never on the persona. It is
    /// added to the existing hardware IDs rather than replacing them: the
    /// upstream ROOT\USBIP_WIN2\UDE id stays first, so driver matching
    /// resolves exactly as before and the write is additive.</para></summary>
    private const string OwnerHardwareId = "ROOT\\HIDMAESTRO_UDE";

    /// <summary>Append <see cref="OwnerHardwareId"/> to the host
    /// controller's hardware IDs if it is not already there. Idempotent,
    /// cheap enough to run on every composite create (one registry read,
    /// and a write only on the first call per machine), and best-effort:
    /// a machine where this cannot be written still creates controllers,
    /// it just cannot be filtered by the token.</summary>
    internal static bool StampOwnerHardwareId() => StampAll() > 0;

    /// <summary>The host controllers' interface list that the last stamp
    /// pass on a create found every controller of stamped, or null.</summary>
    private static string? s_stampedFor;

    /// <summary><see cref="StampOwnerHardwareId"/> for a composite create,
    /// passed over while the host controllers' interface list is the one
    /// a pass found each of them stamped for. A host controller added,
    /// reinstalled under a new instance number or removed changes the
    /// list, and the pass runs again. The pass reads sixteen instance
    /// numbers, about 90 microseconds of each composite create on the bench
    /// machine on 2026-10-19. The count compared is one interface per host
    /// controller: a list that holds more interfaces than the pass stamped
    /// controllers is not kept, and the next create runs the pass
    /// again.
    ///
    /// <para>The pass writes under the transport lock taken with no wait
    /// (<see cref="WithTransportLockNow"/>). When another program holds it,
    /// or this process's own removal runs, which takes the stamp off,
    /// nothing is written and the list is not kept, so a later create runs
    /// the pass. A lock that cannot be opened is the same.
    /// <paramref name="list"/> is the create's one read of the interface
    /// list, which the root hub filter's pass shares.</para></summary>
    private static void StampOwnerHardwareIdOnChange(string? list)
    {
        if (list != null && string.Equals(list, Volatile.Read(ref s_stampedFor), StringComparison.Ordinal)) return;
        int stamped = 0;
        try
        {
            if (!WithTransportLockNow(() => stamped = StampAll())) return;
        }
        catch (Exception ex)
        {
            DeviceOrchestrator.LogDiag($"UsbipDriverInstaller: owner stamp not checked: {ex.GetType().Name}: {ex.Message}");
            return;
        }
        if (list != null && stamped == list.Split('\0', StringSplitOptions.RemoveEmptyEntries).Length)
            Volatile.Write(ref s_stampedFor, list);
    }

    /// <summary>Stamp every present host controller of the transport, and
    /// count those that carry the stamp after it.</summary>
    private static int StampAll()
    {
        // The vhci host controller is ROOT-enumerated, and its instance
        // NUMBER is not stable: deleting and reinstalling the transport
        // (or a second install racing a phantom of the first) makes PnP
        // allocate ROOT\USB\0001 while a stamped 0000 lingers, and every
        // attach then rides the unstamped sibling. Found live 2026-08-07:
        // 0000 present and stamped, 0001 present, unstamped, and carrying
        // the personas, which broke the #42 ancestry filter downstream.
        // So: enumerate the instance-number space and stamp EVERY present
        // controller whose hardware IDs mark it as the usbip UDE root,
        // rather than assuming instance 0000.
        int stamped = 0;
        for (int n = 0; n < 16; n++)
        {
            string instanceId = $"ROOT\\USB\\{n:D4}";
            if (StampOne(instanceId))
                stamped++;
        }
        return stamped;
    }

    private static bool StampOne(string instanceId)
    {
        try
        {
            if (CM_Locate_DevNodeW(out uint devInst, instanceId, CM_LOCATE_DEVNODE_NORMAL) != CR_SUCCESS)
                return false;

            string[] ids = GetMultiSz(devInst, CM_DRP_HARDWAREID);
            bool isUde = false;
            foreach (var id in ids)
            {
                if (string.Equals(id, OwnerHardwareId, StringComparison.OrdinalIgnoreCase))
                    return true; // already stamped
                if (id.IndexOf("USBIP_WIN2", StringComparison.OrdinalIgnoreCase) >= 0)
                    isUde = true;
            }
            if (!isUde)
                return false; // some other root-enumerated USB controller: leave it alone

            // Upstream's id stays at index 0 so driver matching is unchanged.
            var merged = new string[ids.Length + 1];
            Array.Copy(ids, merged, ids.Length);
            merged[ids.Length] = OwnerHardwareId;

            // SetupDi, not CM_Set_DevNode_Registry_Property. The CfgMgr
            // setter reports CR_SUCCESS on this devnode and the Enum key is
            // left untouched, so the stamp silently does nothing. The
            // SPDRP_HARDWAREID path below is what usbip-win2's own
            // installer uses to write this exact property
            // (userspace/devnode/main.cpp, install_devnode_and_driver).
            byte[] buf = MultiSzToBytes(merged);
            IntPtr set = SetupDiCreateDeviceInfoList(IntPtr.Zero, IntPtr.Zero);
            if (set == INVALID_HANDLE_VALUE) return false;
            try
            {
                var data = new SP_DEVINFO_DATA { cbSize = Marshal.SizeOf<SP_DEVINFO_DATA>() };
                if (!SetupDiOpenDeviceInfoW(set, instanceId, IntPtr.Zero, 0, ref data))
                    return false;
                if (!SetupDiSetDeviceRegistryPropertyW(set, ref data, SPDRP_HARDWAREID, buf, (uint)buf.Length))
                    return false;
            }
            finally { SetupDiDestroyDeviceInfoList(set); }

            DeviceOrchestrator.LogDiag(
                $"UsbipDriverInstaller: stamped {OwnerHardwareId} onto {instanceId} " +
                $"(was {ids.Length} id(s)).");
            return true;
        }
        catch { return false; }
    }

    /// <summary>Read a REG_MULTI_SZ devnode property, or an empty array.</summary>
    private static string[] GetMultiSz(uint devInst, uint prop)
    {
        uint len = 0, type = 0;
        CM_Get_DevNode_Registry_PropertyW(devInst, prop, ref type, null, ref len, 0);
        if (len == 0) return Array.Empty<string>();
        var buf = new byte[len];
        if (CM_Get_DevNode_Registry_PropertyW(devInst, prop, ref type, buf, ref len, 0) != CR_SUCCESS)
            return Array.Empty<string>();
        return System.Text.Encoding.Unicode.GetString(buf, 0, (int)len)
            .Split('\0', StringSplitOptions.RemoveEmptyEntries);
    }

    private static byte[] MultiSzToBytes(string[] values)
    {
        var sb = new System.Text.StringBuilder();
        foreach (var v in values) { sb.Append(v); sb.Append('\0'); }
        sb.Append('\0'); // REG_MULTI_SZ terminator
        return System.Text.Encoding.Unicode.GetBytes(sb.ToString());
    }

    // cfgmgr32.h and setupapi.h number these DIFFERENTLY, and the two
    // sets are one apart on exactly this property: CM_DRP_DEVICEDESC is
    // 1 and CM_DRP_HARDWAREID is 2, while SPDRP_DEVICEDESC is 0 and
    // SPDRP_HARDWAREID is 1. Reading with the SetupDi number returns the
    // device description, which then gets written back as the hardware
    // id and unbinds the driver.
    private const uint CM_DRP_HARDWAREID = 0x00000002; // cfgmgr32.h
    private const uint SPDRP_HARDWAREID = 0x00000001;  // setupapi.h
    private static readonly IntPtr INVALID_HANDLE_VALUE = new(-1);

    [StructLayout(LayoutKind.Sequential)]
    private struct SP_DEVINFO_DATA
    {
        public int cbSize;
        public Guid ClassGuid;
        public uint DevInst;
        public IntPtr Reserved;
    }

    [LibraryImport("cfgmgr32.dll")]
    private static partial int CM_Get_DevNode_Registry_PropertyW(uint dnDevInst, uint ulProperty, ref uint pulRegDataType, byte[]? Buffer, ref uint pulLength, uint ulFlags);

    [LibraryImport("setupapi.dll", SetLastError = true)]
    private static partial IntPtr SetupDiCreateDeviceInfoList(IntPtr ClassGuid, IntPtr hwndParent);

    [LibraryImport("setupapi.dll", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetupDiOpenDeviceInfoW(IntPtr DeviceInfoSet, string DeviceInstanceId, IntPtr hwndParent, uint Flags, ref SP_DEVINFO_DATA DeviceInfoData);

    [LibraryImport("setupapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetupDiSetDeviceRegistryPropertyW(IntPtr DeviceInfoSet, ref SP_DEVINFO_DATA DeviceInfoData, uint Property, byte[] PropertyBuffer, uint PropertyBufferSize);

    [LibraryImport("setupapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetupDiDestroyDeviceInfoList(IntPtr DeviceInfoSet);

    private const uint CM_LOCATE_DEVNODE_NORMAL = 0;
    private const uint CM_SETUP_DEVNODE_READY = 0;
    private const int CR_SUCCESS = 0;

    [LibraryImport("cfgmgr32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int CM_Locate_DevNodeW(out uint pdnDevInst, string? pDeviceID, uint ulFlags);

    [LibraryImport("cfgmgr32.dll")]
    private static partial int CM_Query_And_Remove_SubTreeW(uint dnAncestor, out uint pVetoType, IntPtr pszVetoName, uint ulNameLength, uint ulFlags);

    [LibraryImport("cfgmgr32.dll")]
    private static partial int CM_Setup_DevNode(uint dnDevInst, uint ulFlags);

    [LibraryImport("cfgmgr32.dll")]
    private static partial int CM_Reenumerate_DevNode(uint dnDevInst, uint ulFlags);
}
