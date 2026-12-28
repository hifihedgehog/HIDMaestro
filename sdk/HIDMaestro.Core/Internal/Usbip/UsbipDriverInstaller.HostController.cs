using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;

namespace HIDMaestro.Internal.Usbip;

// The transport's install from the host controller package the assembly
// carries, with no vendor installer. usbip-win2's own installer runs
// "devnode.exe install usbip2_ude.inf ROOT\USBIP_WIN2\UDE" for the host
// controller (setup.iss at v.0.9.8.1, [Run] 176-177), and devnode.exe makes
// the devnode and puts the INF on it with four calls
// (userspace/devnode/main.cpp:232-295, install_devnode_and_driver):
// SetupDiCreateDeviceInfo with DICD_GENERATE_ID under the INF's class, the
// hardware id written with SetupDiSetDeviceRegistryProperty,
// DIF_REGISTERDEVICE, then UpdateDriverForPlugAndPlayDevices with
// INSTALLFLAG_FORCE. The SDK makes the same four calls. The last runs in
// hmswd.exe, as the move off an older host controller already runs it,
// because that call has no timeout.
//
// The installer's other step, "pnputil /add-driver usbip2_filter.inf
// /install" (the line before, 176), is the one that restarts every USB root
// hub: the filter is an extension INF on the generic USB\ROOT_HUB30
// (drivers/ude_filter/usbip2_filter.inf:32-43), and its install reconfigures
// every hub that carries that id (drivers/ude_filter/readme.txt). The SDK
// never installs it. What the filter does for usbip2_ude, and how the SDK
// does without it, is in UsbAudioEngine's notes on stream state.
internal static partial class UsbipDriverInstaller
{
    /// <summary>The setup class the host controller INF names: Class=USB,
    /// GUID_DEVCLASS_USB (usbip2_ude.inf lines 8-9).</summary>
    private const string UdeClassName = "USB";
    private static readonly Guid UdeClassGuid = new("36fc9e60-c465-11cf-8056-444553540000");

    /// <summary>Install the host controller on a machine where none is
    /// present: register a <c>ROOT\USB</c> devnode with usbip-win2's hardware
    /// id and HIDMaestro's stamp, mark it with HIDMaestro's owner token,
    /// write the install record, and force the pinned package onto it. The
    /// caller holds the transport lock and found no present host
    /// controller.</summary>
    private static bool InstallHostController(TransportWork work)
    {
        work.Report($"Installing USB audio transport (usbip-win2 {Version} host controller)...");

        // The packages the driver store held before. A published name that
        // is new after the install is one this install added, and only such
        // a package is the install record's to remove. A listing that fails
        // throws here, before anything changes.
        var before = UdePackageNames();

        string inf = StageUdePackage();
        // The staged INF is the embedded one, checked against its hash, so
        // its DriverVer is read from the resource, with no file read between
        // the registration and the record.
        string? driverVer = PinnedDriverVer();
        var (instance, token) = RegisterHostController();
        // Written before the driver install, so an install that is cut short
        // leaves a record a later create finishes from and a removal takes.
        var record = new UsbipInstallRecord(instance, token, null, false, before.ToArray(), AppsEntryStamp(), driverVer, Version, DateTime.UtcNow, MachineClaims.SdkVersion);
        UsbipInstallRecord.Write(record);
        DeviceOrchestrator.LogDiag($"UsbipDriverInstaller: registered {instance}; installing the host controller driver.");
        return FinishHostController(work, inf, record, rollBack: true);
    }

    /// <summary>Put the pinned package on the host controller HIDMaestro
    /// registered, update the install record, and wait for the controller to
    /// answer. A driver install that fails outright removes the devnode and
    /// the record when <paramref name="rollBack"/> says this run registered
    /// it. One that times out leaves both: a driver install still running
    /// cannot be undone from here. When it binds on its own, the next create
    /// finds the transport answering and completes the record
    /// (<see cref="CompleteRecordOnce"/>), and when it does not, the next
    /// create installs the driver again (<see cref="InstallLocked"/>).</summary>
    private static bool FinishHostController(TransportWork work, string inf, UsbipInstallRecord record, bool rollBack)
    {
        // The service key outlives a host controller removed without its
        // package, and may hold KMDF's debug values. The driver reads them
        // when it loads, which the forced install below does.
        ClearStaleVerifier(new[] { ReadInfText(inf) }, "before the install");

        var began = Stopwatch.StartNew();
        try { RunForceDriver(inf); }
        catch (TimeoutException) { throw; }
        catch when (rollBack)
        {
            UnregisterHostController(record.Instance);
            UsbipInstallRecord.Delete();
            throw;
        }

        string? oem = DriverInfPathOf(record.Instance);
        bool added = oem != null && !record.PackagesBefore.Contains(oem, StringComparer.OrdinalIgnoreCase);
        UsbipInstallRecord.Write(record with { OemInf = oem, PackageAdded = added });
        DeviceOrchestrator.LogDiag($"UsbipDriverInstaller: {record.Instance} runs {oem ?? "an unknown package"} ({(added ? "added by this install" : "already in the driver store")}).");

        // The driver install has its own limit (RunForceDriver). The one for
        // the answer starts here.
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < TimeoutScale.Apply(60_000))
        {
            if (VhciClient.IsAvailable())
            {
                StampOwnerHardwareId();
                DeviceOrchestrator.LogDiag($"UsbipDriverInstaller: the host controller answers {began.ElapsedMilliseconds} ms after its driver install began.");
                work.Report("USB audio transport ready.");
                return true;
            }
            Thread.Sleep(250);
        }
        throw new InvalidOperationException(
            $"The usbip-win2 {Version} host controller ({record.Instance}) was installed but did not answer within the timeout. " +
            "Check Device Manager for 'USBip 3.X Emulated Host Controller'.");
    }

    /// <summary>Finish the install of a present host controller HIDMaestro
    /// registered that has no driver: an install a timeout or a killed
    /// process cut short between the registration and the driver. A restart
    /// cannot help a devnode with no driver, so the package goes on it again,
    /// which is what devnode.exe install does after its registration
    /// (main.cpp:276-283). Its record is completed, or written again from the
    /// devnode's owner token when the process ended before it.</summary>
    private static bool FinishInterruptedInstall(TransportWork work, string instance, string token)
    {
        work.Report($"Finishing the USB audio transport install (usbip-win2 {Version} host controller)...");
        DeviceOrchestrator.LogDiag($"UsbipDriverInstaller: {instance} is HIDMaestro's and has no driver, so the driver install runs again.");
        string inf = StageUdePackage();
        var known = UsbipInstallRecord.Read();
        // The process that registered the devnode ended before its record.
        // Every usbip2_ude package in the store now counts as one it held
        // before: a pinned package that install may have added outlives a
        // default removal, which is safe, where taking one a user's own
        // usbip-win2 install added would not be. Either way the record names
        // this assembly's release, the package forced on below, with its
        // usbip-win2 and SDK versions: the process that registered the
        // devnode may have carried another pin.
        var record = known != null && string.Equals(known.Instance, instance, StringComparison.OrdinalIgnoreCase) && known.Token == token
            ? known with { DriverVer = PinnedDriverVer(), Version = UsbipDriverInstaller.Version, SdkVersion = MachineClaims.SdkVersion }
            : new UsbipInstallRecord(instance, token, null, false, UdePackageNames().ToArray(), AppsEntryStamp(), PinnedDriverVer(), Version, DateTime.UtcNow, MachineClaims.SdkVersion);
        UsbipInstallRecord.Write(record);
        return FinishHostController(work, inf, record, rollBack: false);
    }

    /// <summary>The whole value of an INF's DriverVer line, date and
    /// version, with the spaces around each part taken out
    /// ("DriverVer = 09/22/2026, 12.1.30.403" gives "09/22/2026,12.1.30.403"),
    /// or null. Both sides of a comparison are read from INF text this way,
    /// never from pnputil's listing, which formats the value its own way
    /// (PnputilHelper.DriverVersionText).</summary>
    internal static string? DriverVerOf(string infText)
    {
        foreach (string raw in infText.Split('\n'))
        {
            int semi = raw.IndexOf(';');
            string line = (semi >= 0 ? raw[..semi] : raw).Trim();
            if (!line.StartsWith("DriverVer", StringComparison.OrdinalIgnoreCase)) continue;
            int eq = line.IndexOf('=');
            if (eq < 0) return null;
            string[] parts = line[(eq + 1)..].Split(',');
            for (int i = 0; i < parts.Length; i++) parts[i] = parts[i].Trim();
            return string.Join(",", parts);
        }
        return null;
    }

    private static string? s_pinnedDriverVer;

    /// <summary>The DriverVer of the host controller package this assembly
    /// carries for this machine, from its embedded INF.</summary>
    internal static string? PinnedDriverVer()
    {
        if (s_pinnedDriverVer != null) return s_pinnedDriverVer;
        string a = RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "arm64" : "x64";
        using var s = typeof(UsbipDriverInstaller).Assembly.GetManifestResourceStream($"HIDMaestro.Usbip.{a}.usbip2_ude.inf");
        if (s == null) return null;
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        byte[] raw = ms.ToArray();
        string text = raw.Length >= 2 && raw[0] == 0xFF && raw[1] == 0xFE
            ? System.Text.Encoding.Unicode.GetString(raw, 2, raw.Length - 2)
            : System.Text.Encoding.UTF8.GetString(raw);
        return s_pinnedDriverVer = DriverVerOf(text);
    }

    /// <summary>True when the published INF (oemNN.inf) is a package of the
    /// pinned release: its DriverVer is the embedded INF's.</summary>
    internal static bool IsPinnedPackage(string publishedInf) => IsPackageOf(publishedInf, PinnedDriverVer());

    /// <summary>True when the published INF (oemNN.inf) is a package of the
    /// release an install record names: its own DriverVer, or this
    /// assembly's pin for a record that has none.</summary>
    internal static bool IsRecordedRelease(UsbipInstallRecord record, string publishedInf) =>
        IsPackageOf(publishedInf, record.DriverVer ?? PinnedDriverVer());

    private static bool IsPackageOf(string publishedInf, string? driverVer)
    {
        try
        {
            string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "INF", Path.GetFileName(publishedInf));
            return driverVer != null && File.Exists(path) && DriverVerOf(ReadInfText(path)) == driverVer;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    private static volatile bool s_recordChecked;

    /// <summary>What this process's record check did: -1 when
    /// <see cref="UsbipInstallRecord.CompleteLateBind"/> has not run, 0 when
    /// it ran and recorded nothing, 1 when it recorded a package.</summary>
    private static volatile int s_lateBindResult = -1;

    /// <summary>Once per process, on a machine whose transport answers:
    /// record the package of an install whose driver install timed out and
    /// then bound on its own (<see cref="UsbipInstallRecord.CompleteLateBind"/>).
    /// Under the transport lock, taken with no wait: a removal or an install
    /// in another program holds it while it changes the record, and then this
    /// is left for a later create.</summary>
    private static void CompleteRecordOnce()
    {
        if (s_recordChecked) return;
        try
        {
            using var m = new Mutex(false, AdminNamespace.Name(TransportMutexObject));
            bool held;
            try { held = m.WaitOne(0); }
            catch (AbandonedMutexException) { held = true; }
            if (!held) return;
            try
            {
                // This process's own removal, started after the caller's
                // claim, owns the record: left for a later create.
                if (Uninstall.RemovalGate.RemovingHere) return;
                s_recordChecked = true;
                s_lateBindResult = UsbipInstallRecord.CompleteLateBind() ? 1 : 0;
                CompleteRestartedMove();
            }
            finally { m.ReleaseMutex(); }
        }
        catch (Exception ex)
        {
            s_recordChecked = true;
            DeviceOrchestrator.LogDiag($"UsbipInstallRecord: not checked: {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>A move that Windows finished at a restart left the older
    /// package in the driver store and in the install record. Once the pinned
    /// driver answers, the record takes the package its devnode runs
    /// (<see cref="UsbipInstallRecord.RefreshDriver"/>), and the older one
    /// goes when HIDMaestro's install had added it.</summary>
    private static void CompleteRestartedMove()
    {
        if (UsbipInstallRecord.Read() is not { OemInf: string older } r
            || DriverInfPathOf(r.Instance) is not string now || now.Equals(older, StringComparison.OrdinalIgnoreCase)
            || VhciClient.InstalledLayout() != VhciClient.Layouts[0].Name) return;
        UsbipInstallRecord.RefreshDriver();
        if (!string.Equals(UsbipInstallRecord.Read()?.OemInf, now, StringComparison.OrdinalIgnoreCase) || !r.PackageAdded) return;
        // The name is a usbip2_ude package's still, and not one the driver
        // store gave to another since.
        if (!UdePackageNames().Contains(older, StringComparer.OrdinalIgnoreCase)) return;
        DeviceOrchestrator.LogDiag($"UsbipDriverInstaller:   pnputil /delete-driver {older} -> {RunPnputil($"/delete-driver {older}")}, after a move a restart finished");
    }

    /// <summary>The state of usbip-win2's Apps entry in the two views of HKLM
    /// its installer writes: each view's key, its last-write time and its
    /// DisplayVersion, or "" when there is none. An install records it, and
    /// a removal compares: any change means usbip-win2's installer, or
    /// something else, wrote the entry since. No clock is compared.
    ///
    /// <para>HKCU is not read: usbip-win2's installer always installs for
    /// all users, so Inno Setup writes its entry under HKLM. 0.9.8.1's script
    /// sets <c>PrivilegesRequired=admin</c> (userspace/innosetup/setup.iss
    /// line 115), the scripts of 0.9.7.7 and 0.9.8.0 leave it at Inno Setup's
    /// default, admin, and none sets <c>PrivilegesRequiredOverridesAllowed</c>,
    /// which a per-user install needs. Reading HKCU would also make the stamp
    /// depend on which account runs the install and the removal.</para></summary>
    internal static string AppsEntryStamp()
    {
        var parts = new List<string>();
        foreach (var (view, label) in new[] { (Microsoft.Win32.RegistryView.Registry64, "64"), (Microsoft.Win32.RegistryView.Registry32, "32") })
        {
            try
            {
                using var root = Microsoft.Win32.RegistryKey.OpenBaseKey(Microsoft.Win32.RegistryHive.LocalMachine, view);
                using var k = root.OpenSubKey(UninstallEntryKey);
                if (k == null) continue;
                long written = RegQueryInfoKeyW(k.Handle, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero,
                    IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, out long fileTime) == 0 ? fileTime : 0;
                parts.Add(FormattableString.Invariant($"{label}:{written}:{k.GetValue("DisplayVersion") as string}"));
            }
            catch { parts.Add($"{label}:unreadable"); }
        }
        return string.Join(";", parts);
    }

    [LibraryImport("advapi32.dll")]
    private static partial int RegQueryInfoKeyW(Microsoft.Win32.SafeHandles.SafeRegistryHandle hKey, IntPtr lpClass, IntPtr lpcchClass, IntPtr lpReserved,
        IntPtr lpcSubKeys, IntPtr lpcbMaxSubKeyLen, IntPtr lpcbMaxClassLen, IntPtr lpcValues, IntPtr lpcbMaxValueNameLen,
        IntPtr lpcbMaxValueLen, IntPtr lpcbSecurityDescriptor, out long lpftLastWriteTime);

    /// <summary>The custom device property HIDMaestro writes on the host
    /// controller it registers: a token its install record keeps too. Windows
    /// deletes it with the devnode, so a host controller another installer
    /// registers later, on the same instance id, does not carry it.</summary>
    private static readonly DEVPROPKEY OwnerTokenKey =
        new() { fmtid = new Guid("48494430-4d41-4553-5553-4249504f574e"), pid = 2 };

    /// <summary>The owner token on a devnode, present or not, or null.</summary>
    internal static string? OwnerTokenOf(string instanceId)
    {
        if (CM_Locate_DevNodeW(out uint devInst, instanceId, CM_LOCATE_DEVNODE_NORMAL) != CR_SUCCESS &&
            CM_Locate_DevNodeW(out devInst, instanceId, CM_LOCATE_DEVNODE_PHANTOM) != CR_SUCCESS)
            return null;
        string? token = GetStringProperty(devInst, OwnerTokenKey);
        return string.IsNullOrEmpty(token) ? null : token;
    }

    /// <summary>Register the host controller's devnode, as devnode.exe does
    /// (main.cpp:248-265), with HIDMaestro's stamp after usbip-win2's id and
    /// HIDMaestro's owner token, and return its instance id and the token.
    /// Under the PnP lock, as every devnode registration of the SDK is.</summary>
    private static (string Instance, string Token) RegisterHostController()
    {
        using var pnp = DeviceManager.HoldPnpLock();
        Guid cls = UdeClassGuid;
        IntPtr set = SetupDiCreateDeviceInfoListForClass(ref cls, IntPtr.Zero);
        if (set == INVALID_HANDLE_VALUE)
            throw new InvalidOperationException($"SetupDiCreateDeviceInfoList failed ({Marshal.GetLastWin32Error()}).");
        try
        {
            var data = new SP_DEVINFO_DATA { cbSize = Marshal.SizeOf<SP_DEVINFO_DATA>() };
            if (!SetupDiCreateDeviceInfoW(set, UdeClassName, ref cls, null, IntPtr.Zero, DICD_GENERATE_ID, ref data))
                throw new InvalidOperationException($"SetupDiCreateDeviceInfo for the usbip-win2 host controller failed ({Marshal.GetLastWin32Error()}).");

            // usbip-win2's id first, so driver matching is what devnode.exe
            // gets. The stamp after it is the one StampOne adds to a host
            // controller someone else installed.
            byte[] ids = MultiSzToBytes(new[] { UdeHardwareId, OwnerHardwareId });
            if (!SetupDiSetDeviceRegistryPropertyW(set, ref data, SPDRP_HARDWAREID, ids, (uint)ids.Length))
                throw new InvalidOperationException($"Writing the host controller's hardware ids failed ({Marshal.GetLastWin32Error()}).");
            if (!SetupDiCallClassInstaller(DIF_REGISTERDEVICE, set, ref data))
                throw new InvalidOperationException($"DIF_REGISTERDEVICE for the usbip-win2 host controller failed ({Marshal.GetLastWin32Error()}).");

            string token = Guid.NewGuid().ToString("N");
            byte[] value = System.Text.Encoding.Unicode.GetBytes(token + "\0");
            var buf = new char[512];
            int err = 0;
            var key = OwnerTokenKey;
            if (!SetupDiSetDevicePropertyW(set, ref data, ref key, DEVPROP_TYPE_STRING, value, (uint)value.Length, 0))
                err = Marshal.GetLastWin32Error();
            else if (!SetupDiGetDeviceInstanceIdW(set, ref data, buf, (uint)buf.Length, out uint len) || len == 0)
                err = Marshal.GetLastWin32Error();
            else
                return (new string(buf, 0, (int)len - 1), token);
            SetupDiCallClassInstaller(DIF_REMOVE, set, ref data);
            throw new InvalidOperationException($"The registered host controller could not be marked or named ({err}).");
        }
        finally { SetupDiDestroyDeviceInfoList(set); }
    }
    /// <summary>Remove a host controller devnode this install registered
    /// and could not put a driver on, as devnode.exe's rollback does
    /// (main.cpp:267-269). A devnode with no driver has nothing to stop, so
    /// this does not wait on a driver stack.</summary>
    private static void UnregisterHostController(string instanceId)
    {
        try
        {
            using var pnp = DeviceManager.HoldPnpLock();
            IntPtr set = SetupDiCreateDeviceInfoList(IntPtr.Zero, IntPtr.Zero);
            if (set == INVALID_HANDLE_VALUE) return;
            try
            {
                var data = new SP_DEVINFO_DATA { cbSize = Marshal.SizeOf<SP_DEVINFO_DATA>() };
                if (SetupDiOpenDeviceInfoW(set, instanceId, IntPtr.Zero, 0, ref data))
                {
                    bool removed = SetupDiCallClassInstaller(DIF_REMOVE, set, ref data);
                    DeviceOrchestrator.LogDiag($"UsbipDriverInstaller: removed the registered {instanceId} after its failed install: {removed}.");
                }
            }
            finally { SetupDiDestroyDeviceInfoList(set); }
        }
        catch (Exception ex)
        {
            DeviceOrchestrator.LogDiag($"UsbipDriverInstaller: {instanceId} left after its failed install: {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>Put <paramref name="inf"/> on every present devnode with
    /// usbip-win2's hardware id: hmswd force-driver, which calls
    /// UpdateDriverForPlugAndPlayDevices with INSTALLFLAG_FORCE, the call
    /// devnode.exe makes (main.cpp:280). It runs in the helper because that
    /// call has no timeout: a host controller that will not let go of its
    /// driver would hold the calling thread forever, and that thread belongs
    /// to the consumer. The helper and the package are held, and checked
    /// under the hold, until the helper has exited: the update reads the
    /// package's files while it runs. Returns the helper's exit code, 0 or
    /// <see cref="RestartWanted"/>.</summary>
    /// <exception cref="TimeoutException">The helper did not return within
    /// 90 s and was ended.</exception>
    /// <exception cref="InvalidOperationException">The helper returned an
    /// error.</exception>
    private static int RunForceDriver(string inf) => ForceDriver(inf, null);

    /// <summary><see cref="RunForceDriver"/>, which calls
    /// <paramref name="started"/> once the helper runs: from then on Windows
    /// may have been asked for the update.</summary>
    private static int ForceDriver(string inf, Action? started)
    {
        var sw = Stopwatch.StartNew();
        using (SwdDeviceFactory.PinHelper(out string helper))
        using (PinUdePackage(inf))
        {
            using var p = Process.Start(BuildForceDriverStartInfo(helper, inf)) ?? throw new InvalidOperationException("Could not start hmswd.exe.");
            started?.Invoke();
            // Drained as it comes, so hmswd never blocks on a full pipe
            // while this waits for it to exit.
            var stderr = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(TimeoutScale.Apply(90_000)))
            {
                try { p.Kill(entireProcessTree: true); } catch { }
                throw new TimeoutException($"The driver install for {UdeHardwareId} did not return in time.");
            }
            if (p.ExitCode != 0 && p.ExitCode != RestartWanted)
                throw new InvalidOperationException(
                    $"hmswd force-driver returned {p.ExitCode}: {(stderr.Wait(TimeoutScale.Apply(5_000)) ? stderr.Result.Trim() : "")}");
            DeviceOrchestrator.LogDiag($"UsbipDriverInstaller:   driver install returned {p.ExitCode} in {sw.ElapsedMilliseconds} ms.");
            return p.ExitCode;
        }
    }

    /// <summary>ERROR_SUCCESS_REBOOT_REQUIRED (winerror.h): hmswd's exit
    /// code when Windows put the package on the device and asks for a
    /// restart (driver/hmswd/hmswd.c). The driver that ran before the update
    /// can still be the one that runs.</summary>
    internal const int RestartWanted = 3010;

    /// <summary>The driver install's <see cref="ProcessStartInfo"/>: hmswd
    /// force-driver with the package and usbip-win2's hardware id, no
    /// window, and its working directory, TEMP and TMP confined to the
    /// helper's protected staging folder. A seam
    /// <see cref="RunForceDriver"/> and coexistence probe OF10 both use, so
    /// dropping the confinement shows in the test.</summary>
    internal static ProcessStartInfo BuildForceDriverStartInfo(string helper, string inf)
    {
        var psi = new ProcessStartInfo
        {
            FileName = helper,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            WorkingDirectory = Path.GetDirectoryName(helper)!,
        };
        ProtectedStaging.ConfineChildTemp(psi, Path.GetDirectoryName(helper)!);
        psi.ArgumentList.Add("force-driver");
        psi.ArgumentList.Add(inf);
        psi.ArgumentList.Add(UdeHardwareId);
        return psi;
    }

    // ── Host controllers ─────────────────────────────────────────────────

    /// <summary>Every <c>ROOT\USB</c> devnode whose hardware ids carry
    /// usbip-win2's, present or not, with whether it is present.</summary>
    internal static List<(string Id, bool Present)> HostControllers()
    {
        var found = new List<(string, bool)>();
        foreach (string id in DeviceIdList("ROOT"))
        {
            if (!id.StartsWith(@"ROOT\USB\", StringComparison.OrdinalIgnoreCase)) continue;
            bool present = CM_Locate_DevNodeW(out uint devInst, id, CM_LOCATE_DEVNODE_NORMAL) == CR_SUCCESS;
            if (!present && CM_Locate_DevNodeW(out devInst, id, CM_LOCATE_DEVNODE_PHANTOM) != CR_SUCCESS) continue;
            foreach (string hw in GetMultiSz(devInst, CM_DRP_HARDWAREID))
                if (hw.IndexOf("USBIP_WIN2", StringComparison.OrdinalIgnoreCase) >= 0) { found.Add((id, present)); break; }
        }
        return found;
    }

    /// <summary>Every device instance id under an enumerator, present or
    /// not, or every one when <paramref name="enumerator"/> is null.</summary>
    internal static List<string> DeviceIdList(string? enumerator)
    {
        uint flags = enumerator == null ? 0 : CM_GETIDLIST_FILTER_ENUMERATOR;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            if (CM_Get_Device_ID_List_SizeW(out uint len, enumerator, flags) != CR_SUCCESS) break;
            var list = new char[len];
            // A device that arrives between the two calls makes the list
            // longer than the size read: read the size again.
            if (CM_Get_Device_ID_ListW(enumerator, list, len, flags) != CR_SUCCESS) continue;
            return new List<string>(new string(list).Split('\0', StringSplitOptions.RemoveEmptyEntries));
        }
        return new List<string>();
    }

    /// <summary>The published INF (oemNN.inf) the devnode's driver came
    /// from, present or not, or null.</summary>
    internal static string? DriverInfPathOf(string instanceId)
    {
        if (CM_Locate_DevNodeW(out uint devInst, instanceId, CM_LOCATE_DEVNODE_NORMAL) != CR_SUCCESS &&
            CM_Locate_DevNodeW(out devInst, instanceId, CM_LOCATE_DEVNODE_PHANTOM) != CR_SUCCESS)
            return null;
        string? inf = GetStringProperty(devInst, DEVPKEY_Device_DriverInfPath);
        return string.IsNullOrEmpty(inf) ? null : inf;
    }

    /// <summary>A devnode's parent, present or not, or null.</summary>
    internal static string? ParentOf(string instanceId)
    {
        if (CM_Locate_DevNodeW(out uint devInst, instanceId, CM_LOCATE_DEVNODE_NORMAL) != CR_SUCCESS &&
            CM_Locate_DevNodeW(out devInst, instanceId, CM_LOCATE_DEVNODE_PHANTOM) != CR_SUCCESS)
            return null;
        return GetStringProperty(devInst, DEVPKEY_Device_Parent);
    }

    /// <summary>A devnode's hardware ids, present or not.</summary>
    internal static string[] HardwareIdsOf(string instanceId)
    {
        if (CM_Locate_DevNodeW(out uint devInst, instanceId, CM_LOCATE_DEVNODE_NORMAL) != CR_SUCCESS &&
            CM_Locate_DevNodeW(out devInst, instanceId, CM_LOCATE_DEVNODE_PHANTOM) != CR_SUCCESS)
            return Array.Empty<string>();
        return GetMultiSz(devInst, CM_DRP_HARDWAREID);
    }

    /// <summary>True when the devnode is in the tree now.</summary>
    internal static bool IsPresent(string instanceId) =>
        CM_Locate_DevNodeW(out _, instanceId, CM_LOCATE_DEVNODE_NORMAL) == CR_SUCCESS;

    /// <summary>True when Windows holds any record of the devnode, present
    /// or not.</summary>
    internal static bool IsKnown(string instanceId) =>
        CM_Locate_DevNodeW(out _, instanceId, CM_LOCATE_DEVNODE_NORMAL) == CR_SUCCESS ||
        CM_Locate_DevNodeW(out _, instanceId, CM_LOCATE_DEVNODE_PHANTOM) == CR_SUCCESS;

    /// <summary><see cref="HostControllerUsedSinceBoot(out string)"/> for
    /// the removal.</summary>
    internal static bool UsedSinceBoot(out string why) => HostControllerUsedSinceBoot(out why);

    /// <summary>Take <see cref="OwnerHardwareId"/> off a present host
    /// controller's hardware ids, leaving the rest in their order. True when
    /// the devnode no longer carries it.</summary>
    internal static bool Unstamp(string instanceId)
    {
        using var pnp = DeviceManager.HoldPnpLock();
        if (CM_Locate_DevNodeW(out uint devInst, instanceId, CM_LOCATE_DEVNODE_NORMAL) != CR_SUCCESS) return false;
        string[] ids = GetMultiSz(devInst, CM_DRP_HARDWAREID);
        var kept = Array.FindAll(ids, id => !string.Equals(id, OwnerHardwareId, StringComparison.OrdinalIgnoreCase));
        if (kept.Length == ids.Length) return true;
        if (kept.Length == 0) return false;
        IntPtr set = SetupDiCreateDeviceInfoList(IntPtr.Zero, IntPtr.Zero);
        if (set == INVALID_HANDLE_VALUE) return false;
        try
        {
            var data = new SP_DEVINFO_DATA { cbSize = Marshal.SizeOf<SP_DEVINFO_DATA>() };
            if (!SetupDiOpenDeviceInfoW(set, instanceId, IntPtr.Zero, 0, ref data)) return false;
            byte[] buf = MultiSzToBytes(kept);
            return SetupDiSetDeviceRegistryPropertyW(set, ref data, SPDRP_HARDWAREID, buf, (uint)buf.Length);
        }
        finally { SetupDiDestroyDeviceInfoList(set); }
    }

    /// <summary>The published names of every usbip2_ude.inf package in the
    /// driver store.</summary>
    /// <exception cref="InvalidOperationException">The driver store could not
    /// be read.</exception>
    internal static List<string> UdePackageNames() =>
        UdePackageNames(() => PnputilHelper.ListPackages(n => string.Equals(n, ProductInf, StringComparison.OrdinalIgnoreCase)));

    /// <summary>Every usbip2_ude.inf package in the driver store, with its
    /// DriverVer.</summary>
    /// <exception cref="InvalidOperationException">The driver store could not
    /// be read.</exception>
    internal static List<PnputilHelper.DriverRecord> UdePackages() =>
        PnputilHelper.ListPackages(n => string.Equals(n, ProductInf, StringComparison.OrdinalIgnoreCase));

    /// <summary>The same, with <paramref name="list"/> for the listing.
    /// Coexistence probe OF11 calls it through reflection with listings
    /// that fail. A failed listing is never an empty one: it throws with
    /// the reason.</summary>
    internal static List<string> UdePackageNames(Func<List<PnputilHelper.DriverRecord>> list)
    {
        List<PnputilHelper.DriverRecord> listing;
        try { listing = list(); }
        catch (InvalidOperationException ex)
        {
            throw new InvalidOperationException(
                $"HIDMaestro could not read the driver store to tell whether usbip-win2 is installed ({ex.Message.TrimEnd('.')}), so it does not install it.", ex);
        }
        var names = new List<string>();
        foreach (var r in listing)
            if (string.Equals(r.OriginalName, ProductInf, StringComparison.OrdinalIgnoreCase)) names.Add(r.PublishedName);
        return names;
    }

    // ── KMDF's debug values ──────────────────────────────────────────────
    //
    // usbip-win2 0.9.7.5's INF writes HKR,Parameters\Wdf,VerboseOn and
    // VerifierOn, each the DWORD 1 (extracted INF lines 77-78). 0.9.7.7 and
    // 0.9.8.1 carry the same lines commented out (usbip2_ude.inf at
    // v.0.9.8.1, lines 54-58). Nothing deletes a value an older INF wrote, so
    // a machine that ever ran 0.9.7.5, from any installer, keeps the KMDF
    // verifier on for every later driver, read at each load. The pair is
    // deleted, only while each holds 1, once no driver in use has an INF that
    // writes them. Nothing else under the key is touched.

    private static volatile bool s_verifierChecked;

    private const string WdfParametersKey = @"SYSTEM\CurrentControlSet\Services\usbip2_ude\Parameters\Wdf";
    internal static readonly string[] WdfDebugValues = { "VerifierOn", "VerboseOn" };

    /// <summary>Once per process, on a machine whose transport answers:
    /// clear the stale values when no present host controller's INF writes
    /// them. The values take effect at the driver's next load. The clear
    /// runs under the transport lock taken with no wait
    /// (<see cref="WithTransportLockNow"/>). When another program holds it,
    /// or this process's own removal runs, nothing is written and a later
    /// create checks again.</summary>
    private static void ClearStaleVerifierOnce()
    {
        if (s_verifierChecked) return;
        if (Environment.GetEnvironmentVariable("HIDMAESTRO_KEEP_TRANSPORT") == "1") { s_verifierChecked = true; return; }
        try
        {
            if (StaleVerifierValues().Count == 0) { s_verifierChecked = true; return; }
            bool ran = WithTransportLockNow(() =>
            {
                var texts = new List<string>();
                foreach (var (id, present) in HostControllers())
                {
                    if (!present) continue;
                    // A controller whose INF cannot be read could be one that
                    // writes them: leave them.
                    if (DriverInfPathOf(id) is not string oem) return;
                    texts.Add(ReadInfText(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "INF", oem)));
                }
                if (texts.Count > 0) ClearStaleVerifier(texts, "for the installed driver");
            });
            if (ran) s_verifierChecked = true;
        }
        catch (Exception ex)
        {
            s_verifierChecked = true;
            DeviceOrchestrator.LogDiag($"UsbipDriverInstaller: KMDF debug values not checked: {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>Run <paramref name="write"/>, a write of the fast path, under
    /// the transport lock taken with no wait, as CompleteRecordOnce does, and
    /// read RemovingHere again under it. False, with nothing run, when
    /// another program holds the lock or this process's own removal runs:
    /// the caller leaves the work to a later call. A removal that starts
    /// after the caller's claim waits for the lock or finds this done.</summary>
    internal static bool WithTransportLockNow(Action write) => WithTransportLock(0, write);

    /// <summary>The same after a wait of up to <paramref name="waitMs"/>
    /// (already scaled) for the lock.</summary>
    private static bool WithTransportLock(int waitMs, Action write)
    {
        using var m = new Mutex(false, AdminNamespace.Name(TransportMutexObject));
        bool held;
        try { held = WindowThread.WaitOne(m, waitMs); }
        catch (AbandonedMutexException) { held = true; }
        if (!held) return false;
        try
        {
            if (Uninstall.RemovalGate.RemovingHere) return false;
            write();
            return true;
        }
        finally { m.ReleaseMutex(); }
    }

    /// <summary>The KMDF debug values the service key holds now, only the
    /// ones set to 1, the value the 0.9.7.5 INF writes.</summary>
    internal static List<string> StaleVerifierValues()
    {
        var found = new List<string>();
        try
        {
            using var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(WdfParametersKey);
            if (k == null) return found;
            // Only a REG_DWORD reads back as an int, and a missing value as
            // null, so each value is read on its own and none throws.
            foreach (string v in WdfDebugValues)
                if (k.GetValue(v) is int one && one == 1) found.Add(v);
        }
        catch { }
        return found;
    }

    /// <summary>Delete VerifierOn and VerboseOn under the service's
    /// Parameters\Wdf, each only when it is the DWORD 1 the 0.9.7.5 INF
    /// writes, and none when one of <paramref name="infTexts"/> writes them.
    /// Returns the values deleted.</summary>
    internal static List<string> ClearStaleVerifier(IEnumerable<string> infTexts, string when)
    {
        var deleted = new List<string>();
        foreach (string text in infTexts)
            if (InfWritesWdfDebugValues(text)) return deleted;
        var stale = StaleVerifierValues();
        if (stale.Count == 0) return deleted;
        try
        {
            using var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(WdfParametersKey, writable: true);
            if (k == null) return deleted;
            foreach (string v in stale)
            {
                k.DeleteValue(v, throwOnMissingValue: false);
                deleted.Add(v);
            }
        }
        catch (Exception ex)
        {
            DeviceOrchestrator.LogDiag($"UsbipDriverInstaller: KMDF debug values not cleared: {ex.GetType().Name}: {ex.Message}");
        }
        if (deleted.Count > 0)
            DeviceOrchestrator.LogDiag($"UsbipDriverInstaller: deleted {string.Join(" and ", deleted.Select(v => v + "=1"))} under usbip2_ude's Parameters\\Wdf {when}; the driver reads them at its next load.");
        return deleted;
    }

    /// <summary>True when an INF line that is not a comment writes VerifierOn
    /// or VerboseOn under Parameters\Wdf.</summary>
    internal static bool InfWritesWdfDebugValues(string infText)
    {
        foreach (string raw in infText.Split('\n'))
        {
            int semi = raw.IndexOf(';');
            string line = semi >= 0 ? raw[..semi] : raw;
            if (line.IndexOf(@"Parameters\Wdf", StringComparison.OrdinalIgnoreCase) < 0) continue;
            foreach (string v in WdfDebugValues)
                if (line.IndexOf(v, StringComparison.OrdinalIgnoreCase) >= 0) return true;
        }
        return false;
    }

    /// <summary>An INF's text, UTF-16 with a byte order mark or UTF-8.</summary>
    internal static string ReadInfText(string path)
    {
        byte[] raw = File.ReadAllBytes(path);
        return raw.Length >= 2 && raw[0] == 0xFF && raw[1] == 0xFE
            ? System.Text.Encoding.Unicode.GetString(raw, 2, raw.Length - 2)
            : System.Text.Encoding.UTF8.GetString(raw);
    }

    // ── Win32 ────────────────────────────────────────────────────────────

    private const uint DICD_GENERATE_ID = 0x00000001;
    private const uint DIF_REGISTERDEVICE = 0x00000019;
    private const uint DIF_REMOVE = 0x00000005;

    private static readonly DEVPROPKEY DEVPKEY_Device_DriverInfPath =
        new() { fmtid = new Guid("a8b865dd-2e3d-4094-ad97-e593a70c75d6"), pid = 5 };

    private static readonly DEVPROPKEY DEVPKEY_Device_DriverVersion =
        new() { fmtid = new Guid("a8b865dd-2e3d-4094-ad97-e593a70c75d6"), pid = 3 };

    [LibraryImport("setupapi.dll", EntryPoint = "SetupDiCreateDeviceInfoList", SetLastError = true)]
    private static partial IntPtr SetupDiCreateDeviceInfoListForClass(ref Guid ClassGuid, IntPtr hwndParent);

    [LibraryImport("setupapi.dll", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetupDiCreateDeviceInfoW(IntPtr DeviceInfoSet, string DeviceName, ref Guid ClassGuid, string? DeviceDescription, IntPtr hwndParent, uint CreationFlags, ref SP_DEVINFO_DATA DeviceInfoData);

    [LibraryImport("setupapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetupDiCallClassInstaller(uint InstallFunction, IntPtr DeviceInfoSet, ref SP_DEVINFO_DATA DeviceInfoData);

    [LibraryImport("setupapi.dll", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetupDiGetDeviceInstanceIdW(IntPtr DeviceInfoSet, ref SP_DEVINFO_DATA DeviceInfoData, [Out] char[] DeviceInstanceId, uint DeviceInstanceIdSize, out uint RequiredSize);

    [LibraryImport("setupapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetupDiSetDevicePropertyW(IntPtr DeviceInfoSet, ref SP_DEVINFO_DATA DeviceInfoData, ref DEVPROPKEY PropertyKey, uint PropertyType, byte[] PropertyBuffer, uint PropertyBufferSize, uint Flags);
}

/// <summary>What HIDMaestro installed of usbip-win2 on this machine:
/// <c>HKLM\SOFTWARE\HIDMaestroUsbip</c>, written when the SDK registers a
/// host controller, before its driver install, and completed after it. It
/// sits outside <c>HKLM\SOFTWARE\HIDMaestro</c>, which the Everything
/// cleanup deletes, because it answers a question a removal asks later:
/// whether that host controller and package are HIDMaestro's to take away.
/// A machine holds one record, of the last install.</summary>
/// <param name="Instance">The host controller devnode the install
/// registered (<c>ROOT\USB\000N</c>).</param>
/// <param name="Token">The owner token the install wrote on that devnode
/// (<see cref="UsbipDriverInstaller.OwnerTokenOf"/>). A devnode another
/// installer registers later under the same instance id carries none.</param>
/// <param name="OemInf">The published INF the devnode's driver came from,
/// null until the driver install has returned.</param>
/// <param name="PackageAdded">True when that package was not in the driver
/// store before the install.</param>
/// <param name="PackagesBefore">The usbip2_ude packages the driver store
/// held before the install. A package not among them that the devnode runs
/// is the install's.</param>
/// <param name="AppsEntry">The state of usbip-win2's Apps entry when the
/// install ran (<see cref="UsbipDriverInstaller.AppsEntryStamp"/>). A
/// different state later means its installer, or something else, wrote the
/// entry since.</param>
/// <param name="DriverVer">The whole DriverVer of the package the install
/// put on, date and version (<see cref="UsbipDriverInstaller.DriverVerOf"/>),
/// so a program on another pin still knows the release. Null in a record
/// that predates it, read then as the running assembly's pin.</param>
/// <param name="Version">The usbip-win2 release installed.</param>
/// <param name="InstalledUtc">When.</param>
/// <param name="SdkVersion">The HIDMaestro version that installed it.</param>
internal sealed record UsbipInstallRecord(string Instance, string? Token, string? OemInf, bool PackageAdded, string[] PackagesBefore,
                                          string AppsEntry, string? DriverVer, string Version, DateTime InstalledUtc, string SdkVersion)
{
    internal const string Key = @"SOFTWARE\HIDMaestroUsbip";

    /// <summary>Write the record. Instance goes last, and a record of
    /// another instance or another token loses its Instance first: a record that names an
    /// instance always carries that install's token and the rest, so a crash
    /// part way through leaves no record rather than a wrong one.</summary>
    internal static void Write(UsbipInstallRecord r)
    {
        try
        {
            using var k = Microsoft.Win32.Registry.LocalMachine.CreateSubKey(Key);
            if (!string.Equals(k.GetValue("Instance") as string, r.Instance, StringComparison.OrdinalIgnoreCase)
                || k.GetValue("Token") as string != r.Token)
                k.DeleteValue("Instance", throwOnMissingValue: false);
            if (r.Token != null) k.SetValue("Token", r.Token, Microsoft.Win32.RegistryValueKind.String);
            else k.DeleteValue("Token", throwOnMissingValue: false);
            if (r.OemInf != null) k.SetValue("OemInf", r.OemInf, Microsoft.Win32.RegistryValueKind.String);
            else k.DeleteValue("OemInf", throwOnMissingValue: false);
            k.SetValue("PackageAdded", r.PackageAdded ? 1 : 0, Microsoft.Win32.RegistryValueKind.DWord);
            k.SetValue("PackagesBefore", r.PackagesBefore, Microsoft.Win32.RegistryValueKind.MultiString);
            k.SetValue("AppsEntry", r.AppsEntry, Microsoft.Win32.RegistryValueKind.String);
            if (r.DriverVer != null) k.SetValue("DriverVer", r.DriverVer, Microsoft.Win32.RegistryValueKind.String);
            else k.DeleteValue("DriverVer", throwOnMissingValue: false);
            k.SetValue("Version", r.Version, Microsoft.Win32.RegistryValueKind.String);
            k.SetValue("InstalledUtc", r.InstalledUtc.ToString("o", System.Globalization.CultureInfo.InvariantCulture), Microsoft.Win32.RegistryValueKind.String);
            k.SetValue("SdkVersion", r.SdkVersion, Microsoft.Win32.RegistryValueKind.String);
            k.SetValue("Instance", r.Instance, Microsoft.Win32.RegistryValueKind.String);
        }
        catch (Exception ex)
        {
            DeviceOrchestrator.LogDiag($"UsbipInstallRecord: not written: {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>The record, or null when there is none or it names no
    /// instance.</summary>
    internal static UsbipInstallRecord? Read()
    {
        try
        {
            using var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(Key);
            if (k?.GetValue("Instance") is not string instance || instance.Length == 0) return null;
            DateTime.TryParse(k.GetValue("InstalledUtc") as string, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.RoundtripKind, out DateTime when);
            return new UsbipInstallRecord(
                instance,
                k.GetValue("Token") as string,
                k.GetValue("OemInf") as string,
                k.GetValue("PackageAdded") is int added && added != 0,
                k.GetValue("PackagesBefore") as string[] ?? Array.Empty<string>(),
                k.GetValue("AppsEntry") as string ?? "",
                k.GetValue("DriverVer") as string,
                k.GetValue("Version") as string ?? "",
                when,
                k.GetValue("SdkVersion") as string ?? "");
        }
        catch { return null; }
    }

    /// <summary>True when a record key exists, whatever it holds.</summary>
    internal static bool Exists()
    {
        try
        {
            using var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(Key);
            return k != null;
        }
        catch { return false; }
    }

    internal static void Delete()
    {
        try { Microsoft.Win32.Registry.LocalMachine.DeleteSubKeyTree(Key, throwOnMissingSubKey: false); }
        catch (Exception ex) { DeviceOrchestrator.LogDiag($"UsbipInstallRecord: not deleted: {ex.GetType().Name}: {ex.Message}"); }
    }

    /// <summary>After the SDK moved the devnode the record names to the
    /// pinned driver, having checked the image it replaced
    /// (ReplaceLegacyTransport), record the package it runs now and its
    /// release. Only on the devnode that carries the record's token, and only
    /// for a package of the pinned release, the one the move put on. It
    /// changes no other part of the proof: a removal still needs the token
    /// and an unchanged Apps entry, and an installer that put an older driver
    /// on the devnode before a move has usually written that entry.</summary>
    internal static void RefreshDriver()
    {
        var r = Read();
        if (r?.Token == null || UsbipDriverInstaller.OwnerTokenOf(r.Instance) != r.Token) return;
        string? oem = UsbipDriverInstaller.DriverInfPathOf(r.Instance);
        if (oem == null || string.Equals(oem, r.OemInf, StringComparison.OrdinalIgnoreCase)) return;
        if (!UsbipDriverInstaller.IsPinnedPackage(oem)) return;
        Record(r with { DriverVer = UsbipDriverInstaller.PinnedDriverVer(), Version = UsbipDriverInstaller.Version, SdkVersion = MachineClaims.SdkVersion }, oem);
    }

    /// <summary>An install whose driver install timed out and then bound
    /// recorded no package: record the one its devnode runs, only when the
    /// record still has none, the devnode carries the record's token,
    /// usbip-win2's Apps entry is as the install found it, and the package
    /// is of the release the record names, which is what the install put on
    /// it. Another program's package bound to the devnode, or one a vendor
    /// install brought since, is never taken for HIDMaestro's. Returns
    /// whether it recorded one.</summary>
    internal static bool CompleteLateBind()
    {
        var r = Read();
        if (r == null || r.OemInf != null || r.Token == null || UsbipDriverInstaller.OwnerTokenOf(r.Instance) != r.Token) return false;
        if (UsbipDriverInstaller.AppsEntryStamp() != r.AppsEntry) return false;
        string? oem = UsbipDriverInstaller.DriverInfPathOf(r.Instance);
        if (oem == null || !UsbipDriverInstaller.IsRecordedRelease(r, oem)) return false;
        Record(r, oem);
        return true;
    }

    private static void Record(UsbipInstallRecord r, string oem)
    {
        bool added = !Array.Exists(r.PackagesBefore, p => string.Equals(p, oem, StringComparison.OrdinalIgnoreCase));
        Write(r with { OemInf = oem, PackageAdded = added });
        DeviceOrchestrator.LogDiag($"UsbipInstallRecord: {r.Instance} now runs {oem}.");
    }
}
