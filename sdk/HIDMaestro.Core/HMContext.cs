using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using HIDMaestro.Internal;

namespace HIDMaestro;

/// <summary>
/// The top-level entry point for the HIDMaestro SDK. Owns the in-process
/// state for one consuming application: loaded profile catalog, allocated
/// controller indices, and the lifecycle of every <see cref="HMController"/>
/// it creates.
///
/// <para><b>Lifecycle:</b> create one <see cref="HMContext"/> at app startup,
/// dispose at shutdown. Disposing the context disposes every controller it
/// owns. Each context numbers its controllers in slots of its own, and
/// <see cref="CreateControllerAt(int, HMProfile)"/> names a slot. Every
/// controller also holds a machine-wide transport index
/// (<see cref="HMController.TransportIndex"/>), so several contexts in one
/// process, and several programs that embed HIDMaestro on one machine, run
/// side by side without sharing a section, an identity or a device.</para>
///
/// <para><b>Backends:</b> a controller runs on HIDMaestro's own UMDF2
/// driver or on the USB/IP host controller this assembly carries, which
/// Windows' own class drivers serve (<see cref="HMBackend"/>). Every
/// context and every create defaults to <see cref="HMBackend.Auto"/>: a
/// profile only the USB/IP backend presents runs there, and every other
/// profile on <see cref="MachineBackend"/>, the UMDF2 driver where Windows
/// installs it and the USB/IP backend where it does not, as on Windows on
/// ARM64. A program written for one backend runs on either with no code
/// change.</para>
///
/// <para><b>Driver install:</b> the UMDF2 driver and its XUSB companion are
/// embedded as resources inside this assembly, and so is the USB/IP host
/// controller. On first run on a given machine, call
/// <see cref="InstallDriver"/>. On the UMDF2 backend it stages the driver
/// under <c>%ProgramFiles%\HIDMaestro\Staging</c>, in directories only
/// Administrators and SYSTEM can write, and registers it with Windows via
/// pnputil. On the USB/IP backend it installs the host controller. This
/// requires admin and only needs to happen once per machine: subsequent runs
/// find the driver installed and skip the install. Nothing is written to the
/// consuming app's directory.</para>
///
/// <para><b>Admin requirement:</b> Windows requires SeLoadDriverPrivilege
/// (admin) for both <see cref="InstallDriver"/> and <see cref="CreateController"/>.
/// This matches every other virtual-controller library on Windows
/// (ViGEmBus, vJoy, etc.) and is fundamental: there is no API path that
/// lets a standard user create a HIDClass device.</para>
/// </summary>
public sealed class HMContext : IDisposable
{
    private readonly object _lock = new();
    private readonly Dictionary<int, HMController> _controllers = new();
    // Slots a create in flight has taken, so two threads creating at once
    // never pick the same one.
    private readonly HashSet<int> _pendingSlots = new();
    private readonly List<HMProfile> _profiles = new();
    private readonly Dictionary<string, HMProfile> _profilesById = new(StringComparer.OrdinalIgnoreCase);
    // v2.0.0: what each loaded profile was read from, so a second file with
    // its id is refused by name, and every file a load refused.
    private readonly Dictionary<string, string> _profileSources = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<HMProfileLoadIssue> _loadIssues = new();
    // The named models and identity defaults this context's profiles take:
    // the catalog's, and each loaded directory's models folder.
    private Internal.ModelRegistry? _registry;
    // Directory loads run one at a time: each reads the registry, loads
    // under it and writes back the registry with its own models added, and
    // two at once would keep only the later one's.
    private readonly object _directoryLoadLock = new();
    private bool _disposed;

    /// <summary>Create a new SDK context. Loading profiles and creating
    /// controllers are separate steps; this constructor only allocates the
    /// in-process state.
    ///
    /// <para>v1.3.0: fires a background warm-up that pre-computes the
    /// manifest hash and, when a driver deploy is coming, pre-stages the
    /// embedded driver payload. Both are otherwise done synchronously by the
    /// first <see cref="InstallDriver"/> call. Doing them in parallel with
    /// whatever the consumer is doing on the foreground thread (UI init,
    /// profile lookups, settings UI) hides 200–500 ms of cold-start cost
    /// in the consumer's think-time budget. Failures are silently
    /// swallowed: if the warm-up couldn't stage for some reason, the
    /// foreground InstallDriver path will retry it.</para></summary>
    public HMContext() : this(HMBackend.Auto) { }

    /// <summary>Create a new SDK context whose creates default to
    /// <paramref name="backend"/>, and whose <see cref="InstallDriver"/> and
    /// <see cref="IsDriverInstalled"/> answer for that backend.
    /// <see cref="HMBackend.Auto"/> is what <see cref="HMContext()"/> gives.
    /// A create's own backend argument overrides the context's.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="backend"/>
    /// is not one of the three values.</exception>
    public HMContext(HMBackend backend)
    {
        if (backend is not (HMBackend.Auto or HMBackend.Umdf2 or HMBackend.Usbip))
            throw new ArgumentOutOfRangeException(nameof(backend));
        Backend = backend;
        // T28: fan out independent prewarm tasks in parallel. The original
        // serial sequence was: Sha256Hex → EnsureExtracted → LoadEmbedded →
        // IsDriverInstalled → PrewarmGameInputService, taking ~150-250 ms
        // total on a cold launch. Splitting into independent threads lets
        // CPU-bound (Sha256, JSON parse) overlap with I/O-bound (filesystem
        // staging dir creation, the GameInputSvc query). Saves 50-100 ms in worst
        // case where the consumer's foreground InstallDriver fires before
        // prewarm completes. Catches per-task so one failure doesn't kill
        // the rest.
        var staging = System.Threading.Tasks.Task.Run(() =>
        {
            try { _ = Internal.EmbeddedManifest.Sha256Hex; } catch { }
            // The backend InstallDriver installs decides what to stage. It is
            // read here, off the constructor's thread: on a machine that
            // refuses the package it reads the driver store.
            bool installsDriver = false;
            try
            {
                installsDriver = backend == HMBackend.Umdf2
                    || (backend == HMBackend.Auto && Internal.BackendSelection.Machine == HMBackend.Umdf2);
            }
            catch { }
            // Only a deploy reads the staged payload. On a machine already
            // running this build's driver, InstallDriver takes the fast path
            // and never touches it, so the prewarm stages (and hashes) the
            // payload only when a deploy is coming. Staging needs elevation;
            // a non-elevated context skips it here and fails nothing.
            // On a machine whose Windows will not install the driver, nothing
            // is staged and no owner claim is taken for it.
            try
            {
                if (installsDriver &&
                    HMBuildInfo.Carries(HMPayload.Driver, System.Runtime.InteropServices.RuntimeInformation.OSArchitecture) &&
                    !Internal.DriverBuilder.WillTakeFastPath() &&
                    !Internal.DriverDeploy.SigningStopsDeploy())
                {
                    // Staging needs this process's owner claim. It is taken
                    // here, holding no lock, through the removal gate, which
                    // waits for a removal another process runs. While this
                    // process runs a removal itself it takes no claim, and
                    // nothing is staged in the removal's wake.
                    if (Internal.MachineClaims.TryEnsureOwner())
                        Internal.DriverBuilder.EnsureExtracted();
                }
            }
            catch { }
            if (installsDriver)
                try { Internal.DriverBuilder.IsDriverInstalled(); } catch { }
        });
        var catalog = System.Threading.Tasks.Task.Run(() =>
        {
            try { _ = Internal.ProfileDatabase.LoadEmbedded(); } catch { }
        });
        var service = System.Threading.Tasks.Task.Run(() =>
        {
            // GameInputSvc serves the controllers of both backends: WGI and
            // GameInput read a USB/IP pad through it as they read a UMDF2
            // one.
            try { Internal.DeviceOrchestrator.PrewarmGameInputService(); }
            catch { }
        });
        Prewarmed = System.Threading.Tasks.Task.WhenAll(staging, catalog, service);
    }

    /// <summary>Completes when the constructor's warm-up tasks have all
    /// ended. Each catches its own failures, so it never faults.
    /// driver_signing_check (S104) waits on it before it reads what the
    /// warm-up left on a machine that refuses the package.</summary>
    internal System.Threading.Tasks.Task Prewarmed { get; }

    /// <summary>The backend this context's creates default to, as it was
    /// given: <see cref="HMBackend.Auto"/> unless the context was built
    /// with another.</summary>
    public HMBackend Backend { get; }

    /// <summary>What <see cref="HMBackend.Auto"/> resolves to on this
    /// machine for a profile both backends present:
    /// <see cref="HMBackend.Umdf2"/> where this build carries the driver for
    /// the machine's architecture and Windows installs its package, or this
    /// build's driver is installed whole already, else
    /// <see cref="HMBackend.Usbip"/> where the build carries either
    /// payload. A build that carries the driver alone then names the
    /// USB/IP transport it lacks rather than a driver Windows refuses.
    /// Windows on ARM64 and Windows in S mode, which do not install
    /// HIDMaestro's package, read <see cref="HMBackend.Usbip"/> unless this
    /// build's driver is installed there already. Needs no
    /// elevation and changes nothing. The environment variable
    /// <c>HIDMAESTRO_BACKEND</c>, <c>umdf2</c> or <c>usbip</c>, read once per
    /// process, replaces the answer, for diagnostics.</summary>
    public static HMBackend MachineBackend => Internal.BackendSelection.Machine;

    /// <summary>The backend <see cref="InstallDriver"/> and
    /// <see cref="IsDriverInstalled"/> answer for: the context's own, or the
    /// machine's for <see cref="HMBackend.Auto"/>.</summary>
    private HMBackend InstallBackend => Backend != HMBackend.Auto ? Backend : MachineBackend;

    /// <summary>The backend a create of <paramref name="profile"/> with
    /// <paramref name="backend"/> would run on, never
    /// <see cref="HMBackend.Auto"/>. It changes nothing. Throws what the
    /// create would throw for the backend before it takes anything
    /// machine-wide.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="profile"/> is null.</exception>
    /// <exception cref="HMProfileException">The profile cannot be deployed.</exception>
    /// <exception cref="HMBackendNotSupportedException">The profile's data has
    /// no presentation on the backend the request resolves to.</exception>
    /// <exception cref="HMDriverSigningException">The request names
    /// <see cref="HMBackend.Umdf2"/>, on the call or the context, and Windows
    /// on this machine does not install HIDMaestro's driver.</exception>
    /// <exception cref="HMPayloadMissingException">This build lacks the
    /// resolved backend's payload.</exception>
    public HMBackend ResolveBackend(HMProfile profile, HMBackend backend = HMBackend.Auto)
    {
        if (profile == null) throw new ArgumentNullException(nameof(profile));
        ThrowIfDisposed();
        ThrowIfNotDeployable(profile);
        return ResolveFor(profile, backend);
    }

    /// <summary>The selection's five steps for one create
    /// (<see cref="Internal.BackendSelection"/>).</summary>
    private HMBackend ResolveFor(HMProfile profile, HMBackend backend)
    {
        if (backend is not (HMBackend.Auto or HMBackend.Umdf2 or HMBackend.Usbip))
            throw new ArgumentOutOfRangeException(nameof(backend));
        var requested = Internal.BackendSelection.Requested(backend, Backend);
        var resolved = Internal.BackendSelection.ForProfile(profile.Inner, requested, () => MachineBackend);
        Internal.BackendSelection.ThrowIfMachineRefuses(profile.Inner, resolved, requested != HMBackend.Auto);
        return resolved;
    }

    private static void ThrowIfNotDeployable(HMProfile profile)
    {
        if (!profile.IsDeployable)
            throw new HMProfileException(profile.Id, profile.Inner.SourceFile, "$.descriptor",
                "the profile has no HID descriptor and cannot be deployed.");
    }

    // ════════════════════════════════════════════════════════════════════
    //  Driver lifecycle
    // ════════════════════════════════════════════════════════════════════

    /// <summary>True when the driver of the context's backend is installed:
    /// on the UMDF2 backend, the HIDMaestro driver registered in the Windows
    /// driver store, and on the USB/IP backend, the USB/IP host controller
    /// answering. The backend is the context's own, or
    /// <see cref="MachineBackend"/> for <see cref="HMBackend.Auto"/>. Does not
    /// require admin to check. It answers from what it can read, and a
    /// driver store whose packages it cannot list answers false. The reason
    /// goes to the diagnostic log, and <see cref="InstallDriver"/> then
    /// reports it.</summary>
    /// <exception cref="ObjectDisposedException">The context was
    /// disposed.</exception>
    public bool IsDriverInstalled
    {
        get
        {
            ThrowIfDisposed();
            if (InstallBackend == HMBackend.Usbip)
                return AnswerInstalled(() => IsUsbipBackendAvailable);
            return AnswerInstalled(DriverBuilder.IsDriverInstalled);
        }
    }

    /// <summary>The getter's answer from <paramref name="check"/>: false, with
    /// the reason logged, when the check throws. Coexistence probe OF11
    /// calls it through reflection with checks that throw.</summary>
    internal static bool AnswerInstalled(Func<bool> check)
    {
        try { return check(); }
        catch (Exception ex)
        {
            DeviceOrchestrator.LogDiag($"IsDriverInstalled: answered false, the driver store could not be read: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    /// <summary>Issue #39: true when the USB transport that controllers on
    /// <see cref="HMBackend.Usbip"/> ride (usbip-win2's virtual host
    /// controller) is already installed on this machine.
    ///
    /// <para>This is NOT a gate on creating USB/IP controllers. The
    /// transport is bundled inside HIDMaestro.Core.dll and installs itself
    /// on the first USB/IP create, the same way the UMDF2 driver does, so
    /// <see cref="CreateController"/> works either way. Read this only when
    /// you want to tell the user that the first such controller will
    /// trigger a one-time driver install of a few seconds. No USB device
    /// disconnects.</para>
    ///
    /// <para>Pure presence probe: requires no admin and installs
    /// nothing. False in a build that carries no USB/IP transport for this
    /// machine (<see cref="HMBuildInfo.UsbipArchitectures"/>), which creates
    /// no USB/IP controller whatever the machine has installed.</para></summary>
    public static bool IsUsbipBackendAvailable =>
        HMBuildInfo.Carries(HMPayload.UsbipTransport, System.Runtime.InteropServices.RuntimeInformation.OSArchitecture) &&
        Internal.Usbip.UsbipBackend.IsAvailable;

    /// <summary>Issue #39: install the bundled USB transport now instead
    /// of on the first USB/IP create. Optional, and only worth calling
    /// when a consumer wants the one-time install to happen at a moment
    /// it controls (an onboarding step, a settings toggle) rather than
    /// mid-session. Idempotent, requires elevation, and reports progress
    /// through <paramref name="progress"/>, on the calling thread. The
    /// install runs on a thread of its own, so a callback that blocks holds
    /// up no other program, and an exception the callback throws is dropped
    /// and does not change the outcome. When an older host controller is
    /// updated from a thread that owns a window, the window goes on
    /// answering Windows meanwhile, and the update's messages come once it
    /// has ended.</summary>
    /// <exception cref="HMPayloadMissingException">This build carries no
    /// USB/IP transport for this machine's architecture.</exception>
    /// <exception cref="InvalidOperationException">This process is running
    /// <see cref="HMUninstall.Run"/>. Nothing is installed.</exception>
    public static void InstallUsbipBackend(Action<string>? progress = null)
    {
        HMBuildInfo.ThrowIfMissing(HMPayload.UsbipTransport);
        // The owner claim first, through the removal gate
        // (Uninstall.RemovalGate), so the install waits for a removal
        // another process runs and a removal sees this program.
        if (!Internal.MachineClaims.ClaimBeforeWrite())
            throw new InvalidOperationException(Internal.MachineClaims.RemovingHereMessage);
        // The move off an older host controller as a create makes it, with a
        // window of this thread answering meanwhile.
        Internal.Usbip.UsbipDriverInstaller.MoveLegacyTransport(progress);
        Internal.Usbip.UsbipDriverInstaller.EnsureReady(progress);
    }

    /// <summary>Install the driver of the context's backend: the context's
    /// own, or <see cref="MachineBackend"/> for <see cref="HMBackend.Auto"/>.
    ///
    /// <para>On the UMDF2 backend: stage the embedded driver files under
    /// <c>%ProgramFiles%\HIDMaestro\Staging</c>, verifying each against its
    /// embedded SHA-256, install the self-signed code-signing certificate to
    /// the trusted root and trusted publisher stores, sign the driver
    /// binaries, and register them with Windows via pnputil. A deploy also
    /// removes the staging of SDK versions no running program uses. If this
    /// build's driver is already installed with both its packages, this
    /// returns <see cref="HMDriverInstallOutcome.AlreadyCurrent"/> without
    /// deploying, and without elevation.</para>
    ///
    /// <para>On the USB/IP backend: install the bundled USB/IP host
    /// controller (<see cref="InstallUsbipBackend"/>), reported as
    /// <see cref="HMDriverInstallOutcome.Installed"/>, or
    /// <see cref="HMDriverInstallOutcome.AlreadyCurrent"/> when it was
    /// already answering. A create installs it on first use either way.</para>
    ///
    /// <para>Requires admin. Idempotent and silent: no user prompts beyond
    /// the elevation that brought the calling process here. In an elevated
    /// process the controllers of programs that have exited are removed
    /// first.</para>
    /// </summary>
    /// <exception cref="UnauthorizedAccessException">The calling process is
    /// not elevated, and this build's driver is not installed.</exception>
    /// <exception cref="InvalidOperationException">A step of the install
    /// failed: staging, the certificate install, signing or pnputil. Staging
    /// refuses a directory on its path that it can neither reset nor move
    /// aside, one another program created while HIDMaestro was creating it,
    /// one it could not hold or found changed between its repair and its use,
    /// a staged file that no longer matches its embedded SHA-256, and a TEMP
    /// directory for its child processes that it cannot protect. Also thrown
    /// when another program held the deploy lock for ten minutes or the
    /// staging lock for two.</exception>
    /// <exception cref="HMPayloadMissingException">This build carries no
    /// driver, or no USB/IP transport, for this machine's architecture.</exception>
    /// <exception cref="HMDriverSigningException">The context was built with
    /// <see cref="HMBackend.Umdf2"/>, and Windows on this machine does not
    /// install HIDMaestro's driver, as Windows on ARM64 and Windows in S
    /// mode do not. On a machine that holds no HIDMaestro driver it is thrown
    /// before anything changes. <see cref="MachineBackend"/> says so without
    /// the exception.</exception>
    /// <exception cref="System.Threading.LockRecursionException">A window
    /// procedure called it while its thread was inside a create that was
    /// registering its device, and there was something to install. Nothing is
    /// installed. Call it once the create has returned.</exception>
    public void InstallDriver() => Internal.WindowThread.Run(InstallDriverCore);

    private void InstallDriverCore()
    {
        ThrowIfDisposed();
        if (InstallBackend == HMBackend.Usbip)
        {
            InstallUsbipDriver();
            return;
        }
        HMBuildInfo.ThrowIfMissing(HMPayload.Driver);

        // Before the sweep below takes this process's owner claim, so a
        // machine whose Windows will not install the driver keeps no record
        // of the call.
        Internal.DriverDeploy.ThrowIfSigningStopsDeploy();

        // Devices of programs that have exited go first: a device bound to
        // the old INF keeps pnputil from replacing the package. Only
        // provably dead owners' devices are removed. A running program's
        // controllers, this one's included, stay. When they run on an older
        // driver, the deploy below adds this release's packages beside it,
        // and those devices keep the binary they loaded until they restart.
        Internal.OwnerSweep.ReclaimDeadOwners();

        LastDriverInstall = Internal.DriverDeploy.Run();
    }

    /// <summary><see cref="InstallDriver"/> on the USB/IP backend.</summary>
    private void InstallUsbipDriver()
    {
        HMBuildInfo.ThrowIfMissing(HMPayload.UsbipTransport);
        bool present = Internal.Usbip.UsbipDriverInstaller.IsInstalled;
        if (!present && !Internal.BackendSelection.ProcessElevated)
            throw new UnauthorizedAccessException(
                "Installing the USB/IP host controller needs an elevated process, and it is not installed.");
        // The owner claim first, through the removal gate, as
        // InstallUsbipBackend takes it.
        if (Internal.BackendSelection.ProcessElevated && !Internal.MachineClaims.ClaimBeforeWrite())
            throw new InvalidOperationException(Internal.MachineClaims.RemovingHereMessage);
        Internal.OwnerSweep.ReclaimDeadOwners();
        int moves = Internal.Usbip.UsbipDriverInstaller.LegacyMoves;
        Internal.Usbip.UsbipDriverInstaller.EnsureInstalled();
        LastDriverInstall = UsbipInstallOutcome(present, moved: Internal.Usbip.UsbipDriverInstaller.LegacyMoves != moves);
    }

    /// <summary>What an install of the USB/IP host controller did:
    /// <see cref="HMDriverInstallOutcome.Installed"/> when it installed the
    /// host controller, or moved one already there off an older usbip-win2
    /// onto the bundled one, else
    /// <see cref="HMDriverInstallOutcome.AlreadyCurrent"/>.</summary>
    internal static HMDriverInstallOutcome UsbipInstallOutcome(bool presentBefore, bool moved) =>
        !presentBefore || moved ? HMDriverInstallOutcome.Installed : HMDriverInstallOutcome.AlreadyCurrent;

    /// <summary>What the last <see cref="InstallDriver"/> call on this
    /// context did, or null before the first one.</summary>
    public HMDriverInstallOutcome? LastDriverInstall { get; private set; }

    /// <summary>Removes the virtual controllers of programs that have
    /// exited without removing theirs, then the driver packages and
    /// <c>HKLM\SOFTWARE\HIDMaestro</c> once no controller of any program
    /// remains on the driver. A running program's controllers, this one's
    /// included, are never touched: dispose a controller to remove it.
    /// Static (no HMContext instance needed). Requires admin.
    ///
    /// <para>Before 2.0.0 this removed every HIDMaestro controller on the
    /// machine. That is now
    /// <see cref="RemoveAllVirtualControllers(HMCleanupScope, bool)"/> with
    /// <see cref="HMCleanupScope.Everything"/>. A program that exits without
    /// disposing its controllers has their devices removed by the SDK as it
    /// exits, and a program that is killed has them removed by the next
    /// sweep of any program on the machine.</para>
    ///
    /// <para>Each device it removes, and each interface registration it
    /// deletes for a device that is gone, waits for the machine-wide lock
    /// that programs built on this release hold while they register or
    /// remove a device, for up to ten minutes, or once the process is
    /// exiting within the exit's 10 seconds. With nothing to remove it takes
    /// no lock.</para>
    ///
    /// <para>The records Windows keeps of removed devices, shown only with
    /// hidden devices, go with a cleanup that runs once per process on a
    /// background thread: the first of <see cref="InstallDriver"/>, the
    /// first create and this call starts it and returns without waiting for
    /// it to end, and a later call removes none of them. While it runs, a
    /// create in this process and the <see cref="HMCleanupScope.Everything"/>
    /// cleanup wait for it to end: one pass over the records, their
    /// uninstalls, at most 5 seconds of waiting in all, for the machine-wide
    /// PnP lock before each uninstall and for Windows to let the record go
    /// after it, and two passes over interface registrations that wait for
    /// the lock within those 5 seconds. The ones left go with
    /// the next process's first cleanup. When the runtime has already begun
    /// process exit, which the SDK learns from
    /// <c>AssemblyLoadContext.Default.Unloading</c>, raised before
    /// ProcessExit, that first call runs the cleanup itself before it
    /// returns, waiting at most 10 seconds for a create in flight to let it
    /// start. Under .NET the SDK learns this only when code of the program
    /// that refers to the SDK ran or was compiled before exit began: for a
    /// program that uses the SDK only inside its own ProcessExit handler,
    /// the cleanup ends with the process, and the next process's first
    /// cleanup removes what it left.</para></summary>
    public static void RemoveAllVirtualControllers()
        => RemoveAllVirtualControllers(HMCleanupScope.Orphaned, preserveInstall: false);

    /// <summary>The same removal as <see cref="RemoveAllVirtualControllers()"/>.
    /// With <paramref name="preserveInstall"/> true the driver packages and
    /// <c>HKLM\SOFTWARE\HIDMaestro</c>, which holds the manifest hash behind
    /// <see cref="InstallDriver"/>'s same-version fast path, are kept. Use
    /// that from a program's own launch or exit sweep: removing them forces
    /// the next <see cref="InstallDriver"/> through the multi-second full
    /// deploy for nothing when the version has not changed.</summary>
    public static void RemoveAllVirtualControllers(bool preserveInstall)
        => RemoveAllVirtualControllers(HMCleanupScope.Orphaned, preserveInstall);

    /// <summary>Remove the virtual controllers <paramref name="scope"/>
    /// names. <see cref="HMCleanupScope.Everything"/> removes every
    /// HIDMaestro controller and USB/IP import on the machine, whoever made
    /// it and whether or not that program still runs, which is what an
    /// uninstall, a test harness or a support tool wants. With
    /// <paramref name="preserveInstall"/> false it also removes the driver
    /// packages and <c>HKLM\SOFTWARE\HIDMaestro</c>, once no HIDMaestro
    /// device is left in the tree: a device a program holds against its
    /// removal keeps them, since their removal would force the driver off
    /// it.
    ///
    /// <para>A controller the calling program still holds stays a usable
    /// object with no device behind it. Its submits and PID calls return
    /// normally and reach nothing. Its output events stop.
    /// <see cref="HMController.DriverVersion"/> is null,
    /// <see cref="HMController.DeliversEveryReport"/> and
    /// <see cref="HMController.ReleasesOnConsumerExit"/> are false, and a
    /// keyboard or mouse submit no longer waits for delivery. The device
    /// does not come back. Dispose the controller: until then it keeps its
    /// transport index and its sections.</para></summary>
    /// <exception cref="System.Threading.LockRecursionException">
    /// <paramref name="scope"/> is <see cref="HMCleanupScope.Everything"/>,
    /// and a window procedure called it while its thread was inside a create,
    /// which that cleanup waits for. Nothing is removed. Call it once the
    /// create has returned.</exception>
    public static void RemoveAllVirtualControllers(HMCleanupScope scope, bool preserveInstall) =>
        Internal.WindowThread.Run(() => RemoveScope(scope, preserveInstall));

    private static void RemoveScope(HMCleanupScope scope, bool preserveInstall)
    {
        // Each branch takes the owner claim first, through the removal gate
        // (Uninstall.RemovalGate): RemoveOrphaned does it itself.
        if (scope == HMCleanupScope.Everything)
        {
            // While this process runs a removal, which removes all of it,
            // the cleanup does nothing, as RemoveOrphaned does.
            if (!Internal.MachineClaims.ClaimBeforeWrite()) return;
            Internal.DeviceOrchestrator.RemoveEverything(preserveInstall);
        }
        else
            Internal.OwnerSweep.RemoveOrphaned(preserveInstall);
    }

    /// <summary>Disposes a set of controllers from parallel threads,
    /// suppressing the per-controller HID orphan sweep and running it once at
    /// the end. Each devnode removal holds a machine-wide lock, so the
    /// removals themselves run one after another, and the wall clock is
    /// about the sum of the controllers' removals. The per-controller
    /// wall-clock for each Dispose() call is reported through
    /// <paramref name="perControllerCallback"/> so callers can log a
    /// "disposed slot N in M ms" line for each, and it includes the time
    /// that controller's removals waited behind the others'. Use from any
    /// caller that already has a list of HMControllers to dispose together,
    /// such as a test harness's end-of-run cleanup. HMContext.Dispose itself
    /// uses an equivalent path internally. Called from a controller's event
    /// handler, it disposes that controller on the handler's own thread, so
    /// the controller's Dispose does not wait for that thread. On a thread
    /// that owns a window every controller of a longer list, and its
    /// callback, runs on another thread while this one answers messages sent
    /// to its windows.
    ///
    /// <para>A window procedure can call it while its thread is inside
    /// another call. When that call is waiting for a removal, its own or one
    /// it has to wait its turn behind, and answers messages, this one returns
    /// at once. The held keys go up first. The controllers go right after
    /// that removal, before the other call returns, and each callback runs
    /// then, once its controller is gone, on another thread unless the other
    /// call holds one of the SDK's locks. In any other wait of a create that
    /// holds one of those locks, it disposes them on its own thread, one
    /// after another, and returns when they are gone.</para>
    ///
    /// <para>An exception <paramref name="perControllerCallback"/> throws
    /// stops nothing: every controller is disposed and the orphan sweep runs,
    /// and then the exceptions come out as one
    /// <see cref="AggregateException"/> holding each one thrown. When this
    /// call has returned before that, they go to the diagnostic
    /// log.</para></summary>
    public void DisposeControllersInParallel(
        IEnumerable<HMController> controllers,
        Action<HMController, long>? perControllerCallback = null)
    {
        if (controllers == null) throw new ArgumentNullException(nameof(controllers));
        var arr = controllers.Where(c => c != null).ToArray();
        if (arr.Length == 0) return;
        if (arr.Length == 1 && !Internal.WindowThread.WaitsHere)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            try { arr[0].Dispose(); } catch { }
            // Wrapped as the set path below wraps it.
            try { perControllerCallback?.Invoke(arr[0], sw.ElapsedMilliseconds); }
            catch (Exception ex) { throw new AggregateException(ex); }
            return;
        }
        // A callback's exception is kept, not thrown in the loop:
        // Parallel.ForEach starts no new iteration once one has thrown, which
        // would leave the controllers after it undisposed.
        var failures = new System.Collections.Concurrent.ConcurrentQueue<Exception>();
        void DisposeAll()
        {
            _batchDisposing = true;
            try
            {
                DisposeConcurrently(arr, c =>
                {
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    try { c.Dispose(); } catch { }
                    try { perControllerCallback?.Invoke(c, sw.ElapsedMilliseconds); }
                    catch (Exception ex) { failures.Enqueue(ex); }
                });
            }
            finally
            {
                _batchDisposing = false;
                Internal.DeviceOrchestrator.RemoveOrphanHidChildrenBatch();
            }
            // Thrown here, so WindowThread hands it to the caller, or logs it
            // when the caller did not wait.
            if (!failures.IsEmpty) throw new AggregateException(failures);
        }
        // Keys go up here, as in Dispose.
        HMController.ReleaseAll(arr);
        // A controller's own event thread disposes that controller itself
        // (DisposeConcurrently), window or not.
        if (Array.Exists(arr, c => c.RunsOnCurrentThread)) DisposeAll();
        else Internal.WindowThread.Run(DisposeAll, mayFollow: true);
    }

    // ════════════════════════════════════════════════════════════════════
    //  Profile catalog
    // ════════════════════════════════════════════════════════════════════

    /// <summary>All profiles currently loaded in this context, in stable
    /// order by ID. Empty until you call one of the <c>LoadProfiles*</c>
    /// methods.</summary>
    public IReadOnlyList<HMProfile> AllProfiles
    {
        get { ThrowIfDisposed(); lock (_lock) return _profiles.ToArray(); }
    }

    /// <summary>Look up a profile by its stable ID slug. Returns null if
    /// no profile with that ID is loaded.</summary>
    public HMProfile? GetProfile(string id)
    {
        if (id == null) throw new ArgumentNullException(nameof(id));
        ThrowIfDisposed();
        lock (_lock)
            return _profilesById.TryGetValue(id, out var p) ? p : null;
    }

    /// <summary>Every profile file a load refused, and every profile that
    /// loaded with a model problem, with the file, the JSON path and the
    /// reason, in the order the loads read them. A file that does not
    /// parse, a key the schema lacks, a key written twice, a value a check
    /// refuses and an id already loaded each refuse the file, and a file
    /// with no id is not a profile. A program whose own loader swallows
    /// exceptions can show these to say why a profile is missing.</summary>
    public IReadOnlyList<HMProfileLoadIssue> ProfileLoadIssues
    {
        get { ThrowIfDisposed(); lock (_lock) return _loadIssues.ToArray(); }
    }

    /// <summary>Load profiles from a directory containing .json files
    /// matching the HIDMaestro profile schema, recursively. schema.json and
    /// the <c>models</c> folder at the directory's top are not read as
    /// profiles. Files load in ordinal order of their paths. A file whose
    /// id is already loaded, from an earlier load or an earlier file, is
    /// refused and names where the id came from, so a user's edited copy of
    /// a catalog profile needs an id of its own. Every refused file is
    /// listed in <see cref="ProfileLoadIssues"/>. Returns the number of
    /// profiles added.
    ///
    /// <para>The <c>models</c> folder holds what a JSON author would otherwise
    /// need a rebuild for, in the catalog's formats: named device models a
    /// profile takes with <c>deviceModelFrom</c>, and an
    /// <c>identity-defaults.json</c> that gives profiles outside the
    /// catalog a model by their identity, tried before the catalog's. They
    /// resolve for this directory's profiles and for later loads.</para></summary>
    public int LoadProfilesFromDirectory(string profilesDir)
    {
        if (profilesDir == null) throw new ArgumentNullException(nameof(profilesDir));
        ThrowIfDisposed();
        if (!Directory.Exists(profilesDir))
            throw new DirectoryNotFoundException($"Profiles directory not found: {profilesDir}");

        // The catalog's registry, taken outside the context's lock, which
        // creates and disposes wait on. It loads no catalog profile until a
        // name or an identity entry asks for one, and that load, inside the
        // directory load below, takes no lock of this context.
        var catalog = Internal.ModelRegistry.Catalog;
        lock (_directoryLoadLock)
        {
            Internal.ModelRegistry registry;
            lock (_lock) registry = _registry ??= catalog;
            var db = ProfileDatabase.Load(profilesDir, registry);
            lock (_lock) _registry = db.Registry;
            return Add(db);
        }
    }

    /// <summary>Load the default profile catalog embedded in the SDK
    /// assembly. The catalog ships with every supported controller: Xbox
    /// 360, Xbox One/Series, DualShock 4, DualSense, Stadia, common
    /// third-party gamepads: so consumers don't need to ship profile JSONs
    /// alongside their app. Loading it again adds nothing.</summary>
    public int LoadDefaultProfiles()
    {
        ThrowIfDisposed();
        return Add(ProfileDatabase.LoadEmbedded());
    }

    /// <summary>The path of a profile file's id as the file spells it, read
    /// again from the file, since the load keeps no text past itself.
    /// <c>$.id</c> for a catalog profile, or a file gone or locked since its
    /// load.</summary>
    private static string IdPath(string? file)
    {
        if (file == null || !File.Exists(file)) return "$.id";
        try { return ProfileDefects.Spell(File.ReadAllText(file), "$.id"); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return "$.id"; }
    }

    /// <summary>Adds a database's profiles and issues. A profile whose id is
    /// loaded from another file is refused, and one loaded from the same
    /// file, as when the catalog loads twice, is the same profile and adds
    /// nothing.</summary>
    private int Add(ProfileDatabase db)
    {
        int added = 0;
        lock (_lock)
        {
            foreach (var issue in db.Issues)
                if (!_loadIssues.Any(x => x.File == issue.File && x.JsonPath == issue.JsonPath && x.Reason == issue.Reason))
                    _loadIssues.Add(issue);
            foreach (var inner in db.All)
            {
                string source = inner.SourceFile ?? inner.Id;
                if (_profileSources.TryGetValue(inner.Id, out var earlier))
                {
                    if (string.Equals(earlier, source, StringComparison.OrdinalIgnoreCase)) continue;
                    // Listed once, however often the file is loaded again.
                    var repeat = new HMProfileLoadIssue(source, inner.Id, IdPath(inner.SourceFile),
                        $"the id '{inner.Id}' is already loaded from {earlier}. Give the profile an id of its own.",
                        HMProfileLoadIssueKind.Refused);
                    if (!_loadIssues.Any(x => x.File == repeat.File && x.JsonPath == repeat.JsonPath && x.Reason == repeat.Reason))
                        _loadIssues.Add(repeat);
                    continue;
                }
                var pub = new HMProfile(inner);
                _profiles.Add(pub);
                _profilesById[inner.Id] = pub;
                _profileSources[inner.Id] = source;
                added++;
            }
            _profiles.Sort((a, b) => string.Compare(a.Id, b.Id, StringComparison.Ordinal));
        }
        return added;
    }

    // ════════════════════════════════════════════════════════════════════
    //  Controller lifecycle
    // ════════════════════════════════════════════════════════════════════

    /// <summary>Create a new virtual controller using the given profile.
    /// Allocates the next free controller index, creates the device node
    /// via SetupAPI, sets up per-controller shared memory sections for
    /// input and output, and waits for any XInput slot claim before
    /// returning. Requires admin.
    ///
    /// <para>Returns a live <see cref="HMController"/> ready for input via
    /// <see cref="HMController.SubmitState"/>. Dispose the returned
    /// controller to remove the device, or dispose the entire context to
    /// remove all controllers it owns.</para>
    ///
    /// <para>On the UMDF2 backend all three profile paths are supported:
    /// plain HID (DualSense, generic gamepads), xinputhid companion-only
    /// (Xbox Series BT, Xbox One), and non-xinputhid Xbox with XUSB companion
    /// (Xbox 360 Wired). On the USB/IP backend the controller is a USB
    /// device the USB/IP host controller presents, and the create returns
    /// once Windows has started its HID interface. The backend is the
    /// context's (<see cref="Backend"/>), resolved as
    /// <see cref="ResolveBackend"/> says.</para>
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="profile"/> is null.</exception>
    /// <exception cref="HMProfileException">A defect of the profile itself:
    /// it has no descriptor, its descriptor's hex does not parse, its layout
    /// names an axis or button the descriptor lacks, or its device model does
    /// not compile. The exception names the profile's file and the JSON path.
    /// That refusal comes before the create takes anything machine-wide.</exception>
    /// <exception cref="HMDriverVersionException">The driver that started
    /// a UMDF2 create's device does not serve protocol 4, or could not read
    /// a value the create wrote. The create installs this SDK's driver over
    /// an older one first, whoever runs on it, so this is a newer driver
    /// that dropped protocol 4, or a mis-stamped one.</exception>
    /// <exception cref="InvalidOperationException">This build lacks the
    /// profile's payload (<see cref="HMPayloadMissingException"/>), the
    /// driver install failed, or the device node creation failed. The
    /// profile has no presentation on the resolved backend
    /// (<see cref="HMBackendNotSupportedException"/>), or the context names
    /// <see cref="HMBackend.Umdf2"/> on a machine whose Windows does not
    /// install HIDMaestro's driver (<see cref="HMDriverSigningException"/>).</exception>
    /// <exception cref="ObjectDisposedException">The context was disposed,
    /// before the call or while it ran. A device the create had made is
    /// removed again.</exception>
    public HMController CreateController(HMProfile profile) => CreateController(profile, null, HMBackend.Auto);

    /// <summary>Create a new virtual controller with a durable identity
    /// (issue #60). <paramref name="identityKey"/> names the controller
    /// the way the consumer thinks of it, such as a slot number plus a
    /// profile id. Every device path, the container id and, for USB/IP
    /// personas, the serial Windows names the USB device by derive from the
    /// key, so a controller
    /// created again with the same key comes back at the same paths
    /// after a dispose, a process restart, a reboot or a driver upgrade.
    /// Programs that store a binding against a device path keep it across
    /// those lives. The serial number a program reads from the HID device is
    /// the one a real device of the profile's kind gives, or none, where the
    /// profile names it (its <c>serialNumber</c>).
    ///
    /// <para>A null or empty key uses the controller's transport index (see
    /// <see cref="HMController.TransportIndex"/>), which is what
    /// <see cref="CreateController(HMProfile)"/> does. That index is the
    /// slot number when no other program on the machine uses it and no
    /// running program built on HIDMaestro 1.12.0 has a controller present
    /// (a device a closed one left keeps at most its own index from use), so
    /// a keyless controller's index and default identity can differ between
    /// runs when other programs that embed HIDMaestro are running. Pass a
    /// key for paths that must stay put. The form <c>index:&lt;N&gt;</c> is
    /// reserved for the default: it names the identity of index N wherever
    /// it is passed. One identity is held by one live controller on the
    /// whole machine, in whichever program created it: dispose the first
    /// before creating the second. A different profile at the same key
    /// keeps the container id and the parts of the paths that come from the
    /// key. The paths of most devices also hold the vendor and product ID,
    /// so with a profile whose IDs differ a program that goes by the path
    /// sees another device.</para></summary>
    /// <exception cref="ArgumentNullException"><paramref name="profile"/> is null.</exception>
    /// <exception cref="HMProfileException">A defect of the profile itself:
    /// it has no descriptor, its descriptor's hex does not parse, its layout
    /// names an axis or button the descriptor lacks, or its device model does
    /// not compile. The exception names the profile's file and the JSON path.
    /// That refusal comes before the create takes anything machine-wide.</exception>
    /// <exception cref="HMDriverVersionException">The driver that started
    /// a UMDF2 create's device does not serve protocol 4, or could not read
    /// a value the create wrote. The create installs this SDK's driver over
    /// an older one first, whoever runs on it, so this is a newer driver
    /// that dropped protocol 4, or a mis-stamped one.</exception>
    /// <exception cref="HMResourceInUseException">A create whose key another
    /// program's cleanup holds, while it removes a device a closed program
    /// left under that key, first waits up to 120 seconds for that cleanup.
    /// Thrown when a live controller on this machine, in this program or
    /// another, holds the key. A key <c>index:&lt;N&gt;</c> with N below 64
    /// is taken as asked while a running program built on HIDMaestro 1.12.0
    /// has a controller present, though that program gives the identity to
    /// its own controller on index N and its next create there replaces a
    /// device of that name. A device a closed program left does not refuse
    /// its own key: the create removes it and makes its own. It does the
    /// same with a device of a program built on HIDMaestro 1.12.0 or older
    /// that gives no sign of whether it still runs. One that stays, as it can
    /// while a program has it open, refuses the create, and the message names
    /// it. A prior life of the controller's own device that stays can refuse
    /// the create with a plain <see cref="InvalidOperationException"/>
    /// instead. A controller of a context this process dropped without
    /// disposing holds its key until the process exits. One whose device
    /// stayed when it was disposed holds it until a later create in this
    /// process finds that device gone, and a create of the key asks the
    /// device to go once more.</exception>
    /// <exception cref="InvalidOperationException">This build lacks the
    /// profile's payload (<see cref="HMPayloadMissingException"/>), the
    /// driver install failed, or the device node creation failed.</exception>
    /// <exception cref="ObjectDisposedException">As for
    /// <see cref="CreateController(HMProfile)"/>.</exception>
    public HMController CreateController(HMProfile profile, string? identityKey) =>
        CreateController(profile, identityKey, HMBackend.Auto);

    /// <summary>Create a controller with a durable identity on
    /// <paramref name="backend"/>. See
    /// <see cref="CreateController(HMProfile, string)"/> for the identity
    /// key. <see cref="HMBackend.Auto"/> takes the context's
    /// <see cref="Backend"/>, and when that is Auto too, the profile's and
    /// the machine's (<see cref="ResolveBackend"/>). The controller's
    /// <see cref="HMController.Backend"/> says which it got.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="profile"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="backend"/>
    /// is not one of the three values.</exception>
    /// <exception cref="HMBackendNotSupportedException">The profile's data has
    /// no presentation on the resolved backend. Nothing machine-wide is
    /// taken.</exception>
    /// <exception cref="HMDriverSigningException">The request names
    /// <see cref="HMBackend.Umdf2"/> on a machine whose Windows does not
    /// install HIDMaestro's driver. Nothing changes.</exception>
    /// <exception cref="HMResourceInUseException">As for
    /// <see cref="CreateController(HMProfile, string)"/>, and on the USB/IP
    /// backend when every port of the host controller holds a device, or
    /// when a program keeps an older driver on it that takes no device. The
    /// message names that program.</exception>
    /// <exception cref="HMProfileException">As for
    /// <see cref="CreateController(HMProfile)"/>, and a <c>usbConfiguration</c>
    /// pin that does not fit the profile.</exception>
    /// <exception cref="ObjectDisposedException">As for
    /// <see cref="CreateController(HMProfile)"/>.</exception>
    public HMController CreateController(HMProfile profile, string? identityKey, HMBackend backend)
    {
        if (profile == null) throw new ArgumentNullException(nameof(profile));
        ThrowIfNotDeployable(profile);
        ThrowIfDisposed();

        // The lowest slot free in this context. Linear scan from 0, no
        // upper bound on the SDK side. XInput's 4-slot limit only constrains
        // Xbox-family profiles (xbox-360-wired, xbox-series-xs-bt, etc.);
        // non-XInput profiles can run beyond 4 simultaneously.
        int slot;
        lock (_lock)
        {
            slot = 0;
            while (_controllers.ContainsKey(slot) || _pendingSlots.Contains(slot)) slot++;
            _pendingSlots.Add(slot);
        }
        try { return CreateAtSlot(slot, profile, identityKey, backend); }
        finally { lock (_lock) _pendingSlots.Remove(slot); }
    }

    /// <summary>The machine-wide half of a create: the lease on a
    /// transport index and an identity, taken before any PnP work, then the
    /// backend's create on them.</summary>
    private HMController CreateAtSlot(int slot, HMProfile profile, string? identityKey, HMBackend backend)
    {
        // A profile whose device model does not compile, and a payload this
        // build lacks, refuse the create before the lease, so the refusal
        // touches nothing machine-wide. The profile's checks are the ones it
        // met at load, run again for a profile built or changed since.
        try
        {
            profile.Inner.ValidateAtLoad();
            profile.Inner.ResolveForCreate();
        }
        catch (Exception e) when (Internal.ProfileDefects.IsDefect(e))
        {
            throw Internal.ProfileDefects.ToProfileException(profile.Inner, e);
        }
        // The backend, checked against the profile and the machine: an
        // unsupported profile, an explicit UMDF2 request where Windows does
        // not install the driver and a payload this build lacks all refuse
        // here, before the lease.
        var resolved = ResolveFor(profile, backend);
        // The profile the device runs: the one asked for, or the form a pad
        // that reaches XInput through xinputhid presents (HMProfile.FormOn).
        var presented = profile;
        if (resolved == HMBackend.Umdf2)
        {
            try
            {
                if (profile.Inner.Umdf2Form() is var form && !ReferenceEquals(form, profile.Inner)) presented = new HMProfile(form);
            }
            catch (Exception e) when (Internal.ProfileDefects.IsDefect(e))
            {
                throw Internal.ProfileDefects.ToProfileException(profile.Inner, e);
            }
        }
        if (resolved == HMBackend.Usbip)
        {
            // The USB device the profile presents, so a pin that does not fit
            // is refused with nothing to undo.
            try
            {
                // A Bluetooth pad that reaches XInput through xinputhid
                // presents the HID device it is over the air, its
                // bluetoothHid block (ControllerProfile.BluetoothHidForm).
                if (profile.Inner.PresentsBluetoothHid)
                    presented = new HMProfile(profile.Inner.BluetoothHidForm());
                // A wired pad that reaches XInput through xinputhid presents its
                // GIP form, the GIP model's device with the profile's identity
                // (Internal.Usbip.GipFunction).
                else if (Internal.Usbip.GipFunction.Applies(profile.Inner))
                    presented = new HMProfile(Internal.Usbip.GipFunction.FormOf(profile.Inner));
                _ = Internal.Usbip.UsbPresentation.Resolve(presented.Inner);
            }
            catch (Exception e) when (e is not HMBackendNotSupportedException && Internal.ProfileDefects.IsDefect(e))
            {
                throw Internal.ProfileDefects.ToProfileException(profile.Inner, e);
            }
            // Before this create holds a lock, a lease or the host
            // controller: the move off an older one needs every handle to it
            // closed.
            Internal.Usbip.UsbipStartupTask.WaitOnce();
            Internal.Usbip.UsbipDriverInstaller.MoveLegacyTransport();
        }

        // What programs that have exited left goes first, once per
        // process, before this create claims anything: a keyless program
        // restarted after a crash gets its index and identity back, and a
        // program that only creates composites clears what a killed one
        // left as well.
        Internal.OwnerSweep.SessionSweepOnce();

        // From the lease to the last write of the controller's entry, so the
        // exit handler never deletes the record of a create in flight
        // (OwnerSweep.RegisterExitCleanup). Creates in one process are meant
        // to run one at a time, since creation order anchors every API's
        // view of the controllers. A second create on another thread waits
        // here while the phantom cleanup waits for the write side, since
        // ReaderWriterLockSlim admits no new reader while a writer is
        // waiting. This is the gate's only first entry on a create path.
        // SetupController, called below on this thread, enters it again,
        // and a thread that already holds the read side enters again at once
        // under LockRecursionPolicy.SupportsRecursion, a writer waiting or
        // not (ReaderWriterLockSlim.TryEnterReadLockCore).
        Internal.OwnerSweep.CreateGate.EnterReadLock();
        try { return CreateUnderLease(slot, profile, presented, identityKey, resolved); }
        catch (Exception e) when (resolved == HMBackend.Usbip && Internal.Usbip.UsbipDriverInstaller.AfterFailedMove(e) is { } told) { throw told; }
        finally { Internal.OwnerSweep.CreateGate.ExitReadLock(); }
    }

    /// <summary>The create's steps that act on the machine: the lease, the
    /// devices and their teardown, and a point after the controller is built.
    /// usbip_e2e_check's offline create case sets them through reflection to
    /// drive a create that fails once its controller holds its index, with no
    /// device. The SDK's own steps, and no hook, outside the probe.</summary>
    internal static Func<int, string?, string, string, Internal.ControllerLease> AcquireLease = Internal.ControllerLease.Acquire;
    internal static Func<int, ControllerProfile, DeviceIdentity?, Action<string>?, string?> SetupDevices = Internal.DeviceOrchestrator.SetupController;
    internal static Action<int, string?, string?> TeardownDevices = Internal.DeviceOrchestrator.TeardownController;
    internal static Action<HMController>? AfterControllerBuilt;

    private HMController CreateUnderLease(int slot, HMProfile profile, HMProfile presented, string? identityKey, HMBackend backend)
    {
        bool usbip = backend == HMBackend.Usbip;
        // A USB/IP create opens the host controller for its lease's census
        // and again for its attach: one open serves both
        // (VhciClient.HoldOpen), closed as this create returns.
        using var vhci = usbip ? Internal.Usbip.VhciClient.HoldOpen() : null;
        // A host controller whose USB 2.0 ports all hold a device, refused
        // before the lease and the host controller's install. After the
        // session sweep, which plugs out what programs that have exited
        // left on its ports, and inside the create gate: work between the
        // sweep and the gate lets the phantom cleanup the sweep started
        // take the gate first, and the create then waits for all of it.
        if (usbip) Internal.Usbip.UsbipBackend.ThrowIfPortsFull();
        // The record's backend tag is the resolved backend, which the sweeps
        // and the deploy policy read.
        var lease = AcquireLease(slot, identityKey, usbip ? "usbip" : "umdf", profile.Id);
        bool keepLease = false;
        try
        {
            // What a closed program left of this identity, all but a prior
            // life of this create's own parent under ROOT, before either
            // backend makes a device and before the XInput slots are counted.
            if (lease.Leftover is { } leftover)
            {
                string? ownParent = usbip ? null : Internal.PresentationPlan.Of(presented.Inner).ParentId(lease.Identity.Token);
                Internal.WindowThread.Run(() => Internal.OwnerSweep.RemoveLeftover(leftover, lease.TransportIndex, ownParent), inCreate: true);
            }

            // The USB/IP backend: a composite persona, whose audio
            // interfaces UMDF2 cannot present, any profile on a machine
            // whose Windows does not install the UMDF2 driver, and any
            // profile a program asked to run there. The transport is bundled
            // and deploys itself on first use, so this path needs no
            // precondition from the consumer.
            if (usbip)
                return CreateUsbipController(slot, lease, profile, presented);

            string? instanceId = null;
            long refused = Internal.DeviceManager.LockTakesRefusedHere;
            // Set once SetupController returns. From then on the index's
            // devices and sections are this create's, and so is the
            // controller's hold once its constructor runs.
            bool setUp = false;
            try
            {
                // The parent's ID arrives as soon as the parent exists, so a
                // start that fails after it is torn down by that ID below.
                instanceId = SetupDevices(lease.TransportIndex, presented.Inner, lease.Identity, id => instanceId = id);
                setUp = true;
                if (instanceId != null)
                    Internal.MachineClaims.SetControllerValue(lease.Identity.Token, "InstanceId", instanceId);

                var controller = new HMController(this, slot, lease, profile, instanceId, identityKey: lease.Identity.Key, presented: presented);
                try
                {
                    AfterControllerBuilt?.Invoke(controller);
                    controller.StartProtocol();
                    if (instanceId != null)
                        controller.WatchRecords(Internal.PresentationPlan.Of(presented.Inner), lease.Identity.Token);
                    Keep(slot, controller);
                }
                catch
                {
                    // The controller's output reader and any idle repeat or
                    // protocol clock already run, and the teardown below
                    // unmaps the sections they use. Nothing else would ever
                    // stop them. The create's own failure is what goes out.
                    try { controller.StopThreads(); } catch { }
                    throw;
                }
                return controller;
            }
            catch (Exception e) when (!setUp && Internal.DeviceOrchestrator.RefusedBeforeDevices(e))
            {
                // SetupController refused before it made a device and took
                // back what it wrote: a resource another running program
                // holds. The index's devices and configuration can be
                // another running program's. Only SetupController's own
                // refusal: the same exception from anything after it, the
                // controller's constructor or StartProtocol, goes to the
                // teardown below, which ends the controller's hold and
                // unmaps its sections.
                throw;
            }
            catch
            {
                // Best-effort cleanup of any partial state, then rethrow.
                // The devices go before the lease below gives their index
                // and identity back to the machine.
                long left = Internal.DeviceManager.RemovalsLeftHere;
                try { Internal.WindowThread.Run(() => TeardownDevices(lease.TransportIndex, instanceId, lease.Identity.Token), inCreate: true); } catch { }
                // A create cut short by the exit's bound on the PnP lock keeps
                // its lease, as a dispose does, so the record names what it
                // made for the next sweep. So does one whose own device another
                // program kept by refusing the teardown's removal. A prior life
                // or a rival that another program kept, which refused the
                // create before it registered a devnode (instanceId null), is
                // not this create's device: the lease goes back, or every later
                // create of the key in this process would be refused as in use
                // by this process until it exits.
                if (Internal.DeviceManager.LockTakesRefusedHere != refused
                    || (instanceId != null && Internal.DeviceManager.RemovalsLeftHere != left)) keepLease = true;
                throw;
            }
        }
        catch
        {
            if (!keepLease) lease.Dispose();
            else lease.DevicesStayed = true;
            throw;
        }
    }

    /// <summary>The last step of a create: the context has the controller. A
    /// context disposed meanwhile, by another thread or by a window procedure
    /// that ran inside the create, has disposed its controllers already, so
    /// the create fails here and takes its device back.</summary>
    private void Keep(int slot, HMController controller)
    {
        lock (_lock)
        {
            ThrowIfDisposed();
            _controllers[slot] = controller;
        }
    }

    // Issue #39: the USB/IP create path. The machine steps a UMDF2 create
    // takes first (GameInputSvc, the GameInput table, the joy.cpl name),
    // then the backend's device emulator pre-creates the per-index shared
    // sections and events, attaches through usbip-win2's vhci, and the
    // HMController then binds to the same sections it always does. No INF,
    // no HIDMaestro driver.
    private HMController CreateUsbipController(int slot, Internal.ControllerLease lease, HMProfile profile, HMProfile presented)
    {
        int index = lease.TransportIndex;
        Internal.Usbip.UsbipBackendHandle? handle = null;
        try
        {
            Internal.DeviceOrchestrator.PrepareUsbipController(index, presented.Inner);
            // The XUSB and GIP functions' start waits end when XInput has one
            // slot more than before the attach, as the UMDF2 create's slot
            // wait and its xinputhid create's.
            bool xusb = Internal.Usbip.UsbPresentation.Resolve(presented.Inner).Kind == Internal.Usbip.UsbPresentationKind.XusbFunction;
            bool gip = presented.Inner.ReportsOnGipInterface;
            // A Bluetooth pad's HID form takes its slot through xinputhid on
            // the device's transport node.
            bool bluetoothHid = presented.Inner.XinputhidOnTransport;
            int slotsBefore = xusb || gip || bluetoothHid ? Internal.DeviceOrchestrator.ConnectedXInputSlots() : -1;
            // The device emulator maps the index's sections before its
            // attach, so a failed attach leaves them for the catch below.
            handle = Internal.Usbip.UsbipBackend.CreateDevice(presented.Inner, index, lease.Identity);
            // The USB instance the device's records sit under is in the owner
            // record, and in the ledger of records HIDMaestro caused when it
            // had none, from before the attach (UsbipBackend.CreateDevice). A
            // derived device's HID interface is started before the create
            // returns, as the UMDF2 create's is. The wait finds the device on
            // its port, and when Windows named it by its port, not its
            // serial, the owner record and the ledger take that name
            // (UsbipBackendHandle.ResolveRecord).
            Func<bool> arrived = () => handle.Device.Arrived;
            if (handle.Device.Descriptors.UsbInstanceId is { } padId && bluetoothHid)
                handle.ResolveRecord(Internal.DeviceOrchestrator.AwaitUsbipBluetoothHidStart(padId, handle.Device.VhciPort, index, slotsBefore,
                    handle.Device.Descriptors.HidCollectionCount, arrived, () => handle.Device.StampSettling, () => handle.Device.Replug()));
            else if (handle.Device.Descriptors.UsbInstanceId is { } usbId && handle.Device.Derived)
                handle.ResolveRecord(Internal.DeviceOrchestrator.AwaitUsbipStart(usbId, handle.Device.VhciPort, index,
                    handle.Device.Descriptors.HidCollectionCount, arrived, () => handle.Device.StampSettling));
            // The XUSB function's XUSB interface is there and its XInput slot
            // taken before the create returns, as the UMDF2 create's companion
            // is, the device found and named the same way.
            else if (handle.Device.Descriptors.UsbInstanceId is { } xusbId && xusb)
                handle.ResolveRecord(Internal.DeviceOrchestrator.AwaitUsbipXusbStart(xusbId, handle.Device.VhciPort, index, slotsBefore, arrived));
            // The GIP function's HID child is started under xinputhid and its
            // XInput slot taken, as the UMDF2 xinputhid create's, and the
            // records take the name Windows gave the device the same way.
            else if (handle.Device.Descriptors.UsbInstanceId is { } gipId && gip)
                handle.ResolveRecord(Internal.DeviceOrchestrator.AwaitUsbipGipStart(gipId, handle.Device.VhciPort, index, slotsBefore, arrived,
                    Internal.Usbip.GipFunction.CompatibleIdOf(presented.Inner)));
            // A form that a profile which runs on UMDF2 presents from authored
            // descriptors, a Joy-Con's Charging Grip, starts its HID
            // interfaces before the create returns too, as the profile's
            // UMDF2 create does.
            else if (handle.Device.Descriptors.UsbInstanceId is { } formId && !ReferenceEquals(presented, profile)
                     && handle.Device.Descriptors.HasHidInterface)
                handle.ResolveRecord(Internal.DeviceOrchestrator.AwaitUsbipFormStart(formId, handle.Device.VhciPort, index,
                    handle.Device.Descriptors.HidCollectionCount, arrived));
            var controller = new HMController(this, slot, lease, profile, instanceId: null, handle, lease.Identity.Key, presented);
            try
            {
                AfterControllerBuilt?.Invoke(controller);
                // A protocol the controller runs for a derived device starts
                // once the device has started and the output reader runs, as
                // on UMDF2.
                controller.StartProtocol();
                Keep(slot, controller);
            }
            catch
            {
                try { controller.StopThreads(); } catch { }
                throw;
            }
            return controller;
        }
        catch
        {
            try { handle?.Dispose(); } catch { }
            try { Internal.SharedMemoryIO.DestroyController(index); } catch { }
            try { Internal.RegistryLedger.Release(index); } catch { }
            throw;
        }
    }

    /// <summary>Create a controller pinned to a specific slot of this
    /// context. Used by live profile-switching workflows where the consumer
    /// wants to dispose the existing controller at slot N and replace it with
    /// one running a different profile while keeping the same N. The slot
    /// must be free in this context (the previous controller at that slot
    /// must already be disposed). The controller's transport index is N when
    /// no other program on the machine uses N, and otherwise the lowest free
    /// index. While a running program built on HIDMaestro 1.12.0 has a
    /// controller present, it is 64 plus N when that is free. One such
    /// program goes unseen and sets no floor: one whose controllers are all
    /// keyboards or mice, or whose ledger write failed, while its
    /// controller's index cannot be read and it shares an index with a
    /// running program built on this release (docs/design/coexistence.md,
    /// "Transport index and slot"). A device a closed program left
    /// keeps at most its own index from use.
    /// A keyed create first takes back the index of a device a closed
    /// program left under its identity (see
    /// <see cref="HMController.TransportIndex"/>).</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="index"/>
    /// is negative.</exception>
    /// <exception cref="InvalidOperationException">If the slot is already
    /// in use by another live controller of this context, and for the
    /// reasons <see cref="CreateController(HMProfile)"/> gives.</exception>
    /// <exception cref="HMProfileException">As for
    /// <see cref="CreateController(HMProfile)"/>.</exception>
    /// <exception cref="ObjectDisposedException">As for
    /// <see cref="CreateController(HMProfile)"/>.</exception>
    public HMController CreateControllerAt(int index, HMProfile profile) => CreateControllerAt(index, profile, null, HMBackend.Auto);

    /// <summary>Create a controller pinned to a specific slot with a
    /// durable identity key. See <see cref="CreateController(HMProfile, string)"/>
    /// for what the key does. A null or empty key uses the transport index.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="index"/>
    /// is negative.</exception>
    /// <exception cref="InvalidOperationException">If the slot is already
    /// in use by another live controller of this context, and for the
    /// reasons <see cref="CreateController(HMProfile)"/> gives.</exception>
    /// <exception cref="HMProfileException">As for
    /// <see cref="CreateController(HMProfile)"/>.</exception>
    /// <exception cref="HMResourceInUseException">A create whose key another
    /// program's cleanup holds, while it removes a device a closed program
    /// left under that key, first waits up to 120 seconds for that cleanup.
    /// Thrown when a live controller on this machine, in this program or
    /// another, holds the key. A key <c>index:&lt;N&gt;</c> with N below 64
    /// is taken as asked while a running program built on HIDMaestro 1.12.0
    /// has a controller present, though that program gives the identity to
    /// its own controller on index N and its next create there replaces a
    /// device of that name. A device a closed program left does not refuse
    /// its own key: the create removes it and makes its own. It does the
    /// same with a device of a program built on HIDMaestro 1.12.0 or older
    /// that gives no sign of whether it still runs. One that stays, as it can
    /// while a program has it open, refuses the create, and the message names
    /// it. A prior life of the controller's own device that stays can refuse
    /// the create with a plain <see cref="InvalidOperationException"/>
    /// instead. A controller of a context this process dropped without
    /// disposing holds its key until the process exits. One whose device
    /// stayed when it was disposed holds it until a later create in this
    /// process finds that device gone, and a create of the key asks the
    /// device to go once more.</exception>
    /// <exception cref="ObjectDisposedException">As for
    /// <see cref="CreateController(HMProfile)"/>.</exception>
    public HMController CreateControllerAt(int index, HMProfile profile, string? identityKey) =>
        CreateControllerAt(index, profile, identityKey, HMBackend.Auto);

    /// <summary>Create a controller pinned to a specific slot with a
    /// durable identity key on <paramref name="backend"/>. See
    /// <see cref="CreateControllerAt(int, HMProfile, string)"/> for the slot
    /// and <see cref="CreateController(HMProfile, string, HMBackend)"/> for
    /// the backend.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="index"/>
    /// is negative, or <paramref name="backend"/> is not one of the three
    /// values.</exception>
    /// <exception cref="InvalidOperationException">If the slot is already
    /// in use by another live controller of this context, and for the
    /// reasons <see cref="CreateController(HMProfile, string, HMBackend)"/>
    /// gives.</exception>
    /// <exception cref="HMProfileException">As for
    /// <see cref="CreateController(HMProfile)"/>.</exception>
    /// <exception cref="ObjectDisposedException">As for
    /// <see cref="CreateController(HMProfile)"/>.</exception>
    public HMController CreateControllerAt(int index, HMProfile profile, string? identityKey, HMBackend backend)
    {
        if (profile == null) throw new ArgumentNullException(nameof(profile));
        ThrowIfNotDeployable(profile);
        if (index < 0) throw new ArgumentOutOfRangeException(nameof(index));
        ThrowIfDisposed();

        lock (_lock)
        {
            if (_controllers.ContainsKey(index) || _pendingSlots.Contains(index))
                throw new InvalidOperationException(
                    $"Controller index {index} is already in use. Dispose the existing controller first.");
            _pendingSlots.Add(index);
        }
        try { return CreateAtSlot(index, profile, identityKey, backend); }
        finally { lock (_lock) _pendingSlots.Remove(index); }
    }

    /// <summary>All currently-live controllers owned by this context.</summary>
    public IReadOnlyCollection<HMController> ActiveControllers
    {
        get { ThrowIfDisposed(); lock (_lock) return _controllers.Values.ToArray(); }
    }

    /// <summary>Re-apply friendly names to every live controller. Call it
    /// once after creating ALL controllers, and again after each controller
    /// you add later: there is a Windows PnP race where the
    /// first controller's friendly name gets overwritten by the SECOND
    /// controller's driver-bind activity. Re-applying after all PnP has
    /// settled makes the writes stick. The proven pre-SDK test app called
    /// this as "Phase 1.5: Finalizing device names".
    ///
    /// Instead of a fixed 2-second sleep, polls for every controller's HID
    /// child to reach DN_STARTED (driver fully bound) before re-applying.
    /// On fast machines this exits in &lt;100ms; on slow machines it adapts
    /// up to 5 seconds rather than failing from an insufficient fixed sleep.
    /// </summary>
    public void FinalizeNames()
    {
        ThrowIfDisposed();

        HMController[] all;
        lock (_lock) all = _controllers.Values.ToArray();

        // Wait until every controller's HID child is in DN_STARTED state,
        // which means PnP is done binding drivers on that device tree.
        // Replaces a fixed Thread.Sleep(2000) that wasted time on fast
        // machines and was fragile on slow ones. T24-2: tightened poll
        // cadence (100 ms → 25 ms). On fast-machine cases where DN_STARTED
        // is already true on entry, this exits in ≤25 ms instead of waiting
        // up to 100 ms for the next poll. CM_Get_DevNode_Status is sub-µs
        // so the per-poll cost is negligible. Budget remains 5000 ms (scaled).
        int budget = Internal.TimeoutScale.Apply(5000);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < budget)
        {
            bool allStarted = true;
            foreach (var c in all)
            {
                if (c.InstanceId == null) continue;
                if (!Internal.DeviceManager.IsDeviceStarted(c.InstanceId))
                    { allStarted = false; break; }
            }
            if (allStarted) break;
            System.Threading.Thread.Sleep(25);
        }

        foreach (var c in all)
        {
            // The device node's name for the nodes a create made, and the HID
            // device's for every node under them, which is Windows' own
            // unless the profile has one.
            string name = c.Profile.Inner.DeviceDescription
                          ?? c.Profile.Inner.ProductString
                          ?? "Controller";
            try { Internal.DeviceProperties.ApplyFriendlyNameForController(c.Index, name, c.Profile.Inner.HidDeviceDescription); }
            catch { /* per-controller failure shouldn't break the whole pass */ }
        }
    }

    // Called by HMController.Dispose; the context tears down its half of the state.
    /// <summary>Set during HMContext.Dispose's parallel batch teardown so
    /// per-controller TeardownController calls skip the system-wide HID
    /// orphan sweep: the sweep runs ONCE after the batch instead of N
    /// times concurrently.</summary>
    private bool _batchDisposing;

    internal void OnControllerDisposing(HMController controller)
    {
        lock (_lock) _controllers.Remove(controller.Slot);
        bool keepLease = false;

        try
        {
            // Issue #39: usbip-backend controllers have no PnP devnode and no
            // driver binding. Teardown is detach-from-vhci plus the shared
            // sections; running the UMDF2 PnP teardown would sweep for devices
            // that never existed.
            if (controller.UsbipHandle != null)
            {
                // No WinUSB bind after a re-import lands once the ledger
                // below has released the controller's holds.
                try { Internal.WinUsbBinding.StopKeeping(controller); } catch { }
                // A device Windows names by its port is found on that port
                // while it is still there, so the ledger names its record.
                try { Internal.WinUsbBinding.ResolveRecord(controller.UsbipHandle); } catch { }
                controller.AwaitInputRead();
                try { controller.UsbipHandle.Dispose(); } catch { }
                try { Internal.SharedMemoryIO.DestroyController(controller.Index); } catch { }
                // A WinUSB binding (HMController.BindWinUsb) and the usbflags
                // claim go back once the device is gone. The device's records
                // stay, so its next life has the same USB instance and HID
                // paths. The full removal and the uninstall remove them.
                try { Internal.RegistryLedger.Release(controller.Index); } catch { }
                return;
            }

            long refused = Internal.DeviceManager.LockTakesRefusedHere;
            long left = Internal.DeviceManager.RemovalsLeftHere;
            try
            {
                Internal.DeviceOrchestrator.TeardownController(
                    controller.Index, controller.InstanceId, controller.Lease?.Identity.Token, skipOrphanSweep: _batchDisposing);
            }
            finally
            {
                // A teardown during the process's exit that another program's
                // hold of the PnP lock cut short left devices present. The
                // lease, and so the record's entry for them, stays until the
                // process ends, and the next sweep removes them through it.
                // So does a teardown whose device another program kept by
                // refusing its removal when the driver did not take it down,
                // or whose software device hmswd.exe could not close.
                if (Internal.DeviceManager.LockTakesRefusedHere != refused
                    || Internal.DeviceManager.RemovalsLeftHere != left)
                    keepLease = true;
            }
        }
        finally
        {
            // The index and identity go back to the machine only once the
            // devices they name are gone. The next create here gives them
            // back when they are, and one of the same key asks a device that
            // stayed to go once more.
            if (!keepLease) controller.Lease?.Dispose();
            else if (controller.Lease is { } kept) kept.DevicesStayed = true;
        }
    }

    private void ThrowIfDisposed()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(HMContext));
    }

    /// <summary>Runs <paramref name="dispose"/> on every controller at
    /// once. Called from a controller's event handler, it disposes that
    /// controller on the calling thread, the handler's own, where
    /// HMController.Dispose skips the wait for its own thread.
    /// Parallel.ForEach alone could hand that controller to a pool thread,
    /// which would wait 500 ms for the thread the handler holds.
    ///
    /// <para>On a thread that holds a lock of the SDK's, as one inside a
    /// create does (<see cref="Internal.WindowThread.HoldsLock"/>), every
    /// controller is disposed on that thread, one after another: a pool
    /// thread would wait for the lock, and this one for the pool.</para></summary>
    private static void DisposeConcurrently(HMController[] controllers, Action<HMController> dispose)
    {
        if (Internal.WindowThread.HoldsLock())
        {
            var failures = new List<Exception>();
            foreach (var c in controllers)
            {
                try { dispose(c); }
                catch (Exception ex) { failures.Add(ex); }
            }
            if (failures.Count > 0) throw new AggregateException(failures);
            return;
        }
        int own = Array.FindIndex(controllers, c => c.RunsOnCurrentThread);
        if (own < 0)
        {
            System.Threading.Tasks.Parallel.ForEach(controllers, dispose);
            return;
        }
        var others = controllers.Where((_, i) => i != own).ToArray();
        var rest = System.Threading.Tasks.Task.Run(() => System.Threading.Tasks.Parallel.ForEach(others, dispose));
        Exception? ownFailure = null;
        try { dispose(controllers[own]); }
        catch (Exception ex) { ownFailure = ex; }
        // Every failure comes out in one AggregateException, as it does
        // from Parallel.ForEach alone.
        try { rest.GetAwaiter().GetResult(); }
        catch (AggregateException ex) when (ownFailure != null)
        {
            throw new AggregateException(ex.InnerExceptions.Prepend(ownFailure));
        }
        if (ownFailure != null) throw new AggregateException(ownFailure);
    }

    /// <summary>Disposes every controller this context owns and frees its
    /// resources. Safe to call multiple times. A context dropped without
    /// Dispose keeps its controllers' devices, transport indices and identity
    /// keys until the process exits: a create of one of those keys in this
    /// process throws <see cref="HMResourceInUseException"/> until then, and
    /// the SDK removes the devices as the process exits.
    ///
    /// <para>A controller's teardown waits for Windows to remove its
    /// devnodes. The dispose calls run on parallel threads, but every
    /// devnode removal holds a machine-wide lock that every registration and
    /// removal of a program built on this release holds, so the removals run
    /// one at a time, in this program and across programs, and the wall
    /// clock is about the sum of the controllers' removals rather than the
    /// longest one. Another program's create or removal waits that long
    /// too.</para>
    ///
    /// <para>Called while the process exits, from the program's own
    /// ProcessExit handler, the removals wait for another program's hold of
    /// that lock within one 10 s budget the process shares, as the SDK's own
    /// exit does. This program's removals queue for the lock one at a time
    /// without counting against it, unless one of them holds the lock longer
    /// than the whole 10 s, which refuses the removal queued behind it as if
    /// that hold were stuck. Threads that wait together spend the budget
    /// once. A controller whose removal the budget cuts short keeps its
    /// devices, its identity and its entry in the program's record. The
    /// runtime runs ProcessExit handlers one after another in the order they
    /// were added, and the SDK adds its own at the program's first create,
    /// InstallDriver or cleanup. When the program added its handler before
    /// that, the SDK's handler runs next and removes such a controller,
    /// waiting for the lock within its own 10 s. When the program added its
    /// handler later, when another program holds the lock past those 10 s
    /// too, or when the SDK was loaded in a load context that unloads, the
    /// devices stay until the process's claims close and a program built on
    /// this release next sweeps.</para>
    ///
    /// <para>Called from a controller's event handler, it disposes that
    /// controller on the handler's own thread, so the controller's Dispose
    /// does not wait for that thread.</para>
    ///
    /// <para>Called on a thread that owns a window, it answers messages sent
    /// to the thread's windows while it waits, as
    /// <see cref="HMController.Dispose"/> does.</para>
    ///
    /// <para>A create of this context that is under way, on another thread or
    /// on the one a window procedure calls this from, removes its device and
    /// throws <see cref="ObjectDisposedException"/>.</para>
    /// </summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        HMController[] toDispose;
        lock (_lock)
        {
            toDispose = _controllers.Values.ToArray();
            _controllers.Clear();
        }
        if (toDispose.Length == 0) return;
        if (toDispose.Length == 1)
        {
            try { toDispose[0].Dispose(); } catch { /* swallow during shutdown */ }
            return;
        }
        // Keys go up here, before a dispose a window procedure called waits
        // its turn behind the call it interrupted (WindowThread.Run).
        HMController.ReleaseAll(toDispose);
        void DisposeAll()
        {
            _batchDisposing = true;
            try
            {
                DisposeConcurrently(toDispose, c =>
                {
                    try { c.Dispose(); } catch { /* swallow during shutdown */ }
                });
            }
            finally
            {
                _batchDisposing = false;
            }
            // Run the system-wide HID orphan sweep ONCE after all per-controller
            // teardowns complete. This avoids N concurrent system-wide HID
            // enumerations during the parallel batch.
            Internal.DeviceOrchestrator.RemoveOrphanHidChildrenBatch();
        }
        if (Array.Exists(toDispose, c => c.RunsOnCurrentThread)) DisposeAll();
        else Internal.WindowThread.Run(DisposeAll, mayFollow: true);
    }
}
