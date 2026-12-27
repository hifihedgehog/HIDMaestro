// What HIDMaestro leaves on a machine, read directly from the registry, the
// driver database, the certificate stores and the file system, so the
// probe's verdict does not rest on the SDK code it checks. A snapshot is
// compared with a later one to show a preview changed nothing, and read
// after a removal to show nothing is left.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Microsoft.Win32;

internal sealed class Inventory
{
    /// <summary>Device records whose ID or hardware IDs name HIDMaestro,
    /// each with "present" or "phantom", and every record under Enum\HID
    /// by name.</summary>
    public SortedSet<string> Devnodes { get; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>The driver store's packages whose provider is HIDMaestro,
    /// each "folder|published name": every folder under one of HIDMaestro's
    /// INF names, with an empty published name when none is published from
    /// it, and every entry in either hive of the driver database.</summary>
    public SortedSet<string> Packages { get; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Certificates whose subject names HIDMaestro, by store and
    /// thumbprint.</summary>
    public SortedSet<string> Certificates { get; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Each watched registry key, dumped with its values and
    /// subkeys, or "absent".</summary>
    public SortedDictionary<string, string> Keys { get; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Each file and folder under the watched folders, with its
    /// length and last write time.</summary>
    public SortedSet<string> Files { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Each usbflags entry, by its VID, PID and revision name,
    /// dumped. Windows writes entries for every USB device it meets, so only
    /// the entries HIDMaestro claimed count (<see cref="ChangedUsbFlags"/>).</summary>
    public SortedDictionary<string, string> UsbFlags { get; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>The usbflags entries the registry ledger holds a claim
    /// on.</summary>
    public SortedSet<string> LedgeredUsbFlags { get; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>For each claimed usbflags entry, what the registry ledger
    /// recorded it held before HIDMaestro, dumped, or "absent": the state a
    /// removal puts the entry back to.</summary>
    public SortedDictionary<string, string> LedgerPrior { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The USB 3 root hub records, present or not, whose
    /// UpperFilters name HIDMaestro's filter.</summary>
    public SortedSet<string> FilterHubs { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>HIDMaestro's run of usbip-win2's filter on its own USB/IP
    /// root hub (#76): the service a hub's UpperFilters names, and its
    /// key.</summary>
    internal const string HubFilterService = "HIDMaestroUsbipFilter";
    internal const string HubFilterServiceKey = @"HKLM\SYSTEM\CurrentControlSet\Services\" + HubFilterService;
    /// <summary>The volatile note of the hub restarts tried this Windows
    /// session.</summary>
    internal const string HubRestartKey = @"HKLM\SOFTWARE\HIDMaestroUsbipHubRestart";

    internal const string UsbFlagsKey = @"HKLM\SYSTEM\CurrentControlSet\Control\usbflags";
    internal const string LedgerUsbFlagsKey = @"HKLM\SOFTWARE\HIDMaestroRegistryLedger\UsbFlags";

    /// <summary>The entries among <paramref name="names"/> that differ
    /// between two readings of usbflags. An entry another device's arrival
    /// wrote is not among them.</summary>
    internal static List<string> ChangedUsbFlags(IReadOnlyDictionary<string, string> a, IReadOnlyDictionary<string, string> b, IEnumerable<string> names) =>
        names.Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(n => (a.TryGetValue(n, out var x) ? x : "absent") != (b.TryGetValue(n, out var y) ? y : "absent")).ToList();

    /// <summary>What a later reading of a usbflags entry holds beyond an
    /// earlier one, when it holds every line of the earlier one and more.
    /// Null otherwise: a line gone, a line with other data, the entry gone
    /// or a reading that failed.</summary>
    internal static string? Gained(string earlier, string later)
    {
        if (later == "absent" || later.StartsWith("unreadable", StringComparison.Ordinal)
            || earlier.StartsWith("unreadable", StringComparison.Ordinal)) return null;
        string[] had = earlier == "absent" ? Array.Empty<string>() : earlier.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        string[] has = later.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var more = has.Except(had, StringComparer.Ordinal).ToList();
        return more.Count > 0 && had.All(line => has.Contains(line, StringComparer.Ordinal)) ? string.Join(", ", more) : null;
    }

    /// <summary>How a claimed usbflags entry that differs between two
    /// readings is reported. Windows writes a device's entry in steps while
    /// it enumerates the device: osvc, its answer to string 0xEE, and
    /// NewInterfaceUsage after it for a composite. A removal puts the entry
    /// back to what the ledger recorded (<paramref name="prior"/>). So an
    /// entry that only gained lines, and whose values do not read as that
    /// record, is Windows' write and is reported as gained. Everything else
    /// is a change.</summary>
    internal static string UsbFlagsLine(string name, string was, string now, string prior) =>
        Gained(was, now) is { } more && RootValues(now) != RootValues(prior)
            ? $"usbflags entry gained: {name} ({more})"
            : $"usbflags entry changed: {name}";

    // A dump's first block: the key's own values, without its subkeys.
    private static string RootValues(string dump)
    {
        int next = dump.IndexOf("\n[", StringComparison.Ordinal);
        return next < 0 ? dump : dump[..(next + 1)];
    }

    private void ReadUsbFlags()
    {
        foreach (string n in SubKeyNames(UsbFlagsKey)) UsbFlags[n] = Dump($@"{UsbFlagsKey}\{n}");
        foreach (string n in SubKeyNames(LedgerUsbFlagsKey))
        {
            LedgeredUsbFlags.Add(n);
            LedgerPrior[n] = Dump($@"{LedgerUsbFlagsKey}\{n}\Prior");
        }
    }

    internal static string[] SubKeyNames(string path)
    {
        var (hive, sub) = Split(path);
        try { using var k = hive.OpenSubKey(sub); return k?.GetSubKeyNames() ?? Array.Empty<string>(); }
        catch { return Array.Empty<string>(); }
    }

    internal static readonly string[] WatchedKeys =
    {
        @"HKLM\SOFTWARE\HIDMaestro",
        @"HKLM\SOFTWARE\HIDMaestroOwners",
        @"HKLM\SOFTWARE\HIDMaestroRegistryLedger",
        @"HKLM\SOFTWARE\HIDMaestroPackagesLeft",
        @"HKLM\SOFTWARE\HIDMaestroOemOverrides",
        @"HKLM\SOFTWARE\HIDMaestroGameInputSvc",
        @"HKLM\SOFTWARE\HIDMaestroUsbRecords",
        HubRestartKey,
        HubFilterServiceKey,
        @"HKLM\SYSTEM\CurrentControlSet\Control\DeviceOverrides",
        @"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\WUDF\Services\HIDMaestro",
        @"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\WUDF\Services\HMXInput",
        @"HKLM\SYSTEM\CurrentControlSet\Control\MediaProperties\PrivateProperties\DirectInput",
        @"HKLM\SYSTEM\CurrentControlSet\Control\MediaProperties\PrivateProperties\Joystick\OEM",
        @"HKCU\SYSTEM\CurrentControlSet\Control\MediaProperties\PrivateProperties\Joystick\OEM",
        @"HKLM\SYSTEM\CurrentControlSet\Control\GameInput\Devices",
        @"HKLM\SYSTEM\CurrentControlSet\Control\DeviceClasses\{ec87f1e3-c13b-4100-b5f7-8b84d54260cb}",
        @"HKLM\SYSTEM\CurrentControlSet\Control\DeviceClasses\{6c53d5fd-6480-440f-b618-476750c5e1a6}",
    };

    /// <summary>Whether a removal takes the watched key itself: HIDMaestro's
    /// own roots and its WUDF service keys. The others are Windows' keys
    /// that hold HIDMaestro's entries among others', read for their
    /// contents, and the filter's service key, which a running hub can hold
    /// until Windows next starts and which the removal checks on its
    /// own.</summary>
    internal static bool GoesWithRemoval(string key) =>
        key.StartsWith(@"HKLM\SOFTWARE\HIDMaestro", StringComparison.OrdinalIgnoreCase)
        || key.StartsWith(@"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\WUDF\Services\", StringComparison.OrdinalIgnoreCase);

    internal static string ProgramFilesFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "HIDMaestro");
    internal static string ProgramDataFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "HIDMaestro");

    /// <summary>The OpenVR path registries the watch reads: this account's
    /// and SYSTEM's.</summary>
    internal static IEnumerable<string> OpenVrFiles() => new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "openvr", "openvrpaths.vrpath"),
            Path.Combine(Environment.SystemDirectory, @"config\systemprofile\AppData\Local\openvr\openvrpaths.vrpath"),
        }.Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase);

    internal static Inventory Take()
    {
        var inv = new Inventory();
        inv.ReadDevnodes();
        inv.ReadPackages();
        inv.ReadCertificates();
        foreach (string k in WatchedKeys) inv.Keys[k] = Dump(k);
        inv.ReadUsbFlags();
        foreach (string h in HubsListingFilter()) inv.FilterHubs.Add(h);
        inv.ReadFiles(ProgramFilesFolder);
        inv.ReadFiles(ProgramDataFolder);
        foreach (string f in HubFilterImages()) inv.ReadFiles(f);
        foreach (string temp in TempRoots())
        {
            try
            {
                foreach (string d in Directory.EnumerateFileSystemEntries(temp, "HIDMaestro*"))
                {
                    string n = Path.GetFileName(d);
                    // The battery's own transcripts and the sandbox probes'
                    // result folders change while this probe runs.
                    if (n.StartsWith("HIDMaestro_probe_", StringComparison.OrdinalIgnoreCase)
                        || n.StartsWith("HIDMaestro_sandbox_", StringComparison.OrdinalIgnoreCase)
                        || n.StartsWith("HIDMaestro_uninstall_", StringComparison.OrdinalIgnoreCase)) continue;
                    inv.ReadFiles(d);
                }
            }
            catch { }
        }
        foreach (string f in OpenVrFiles())
            inv.Files.Add($"{f}|{(File.Exists(f) ? Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(f))) : "absent")}");
        return inv;
    }

    /// <summary>What differs between two snapshots, one line each.</summary>
    internal IEnumerable<string> Diff(Inventory later)
    {
        foreach (var (name, a, b) in new[]
                 {
                     ("devnode", Devnodes, later.Devnodes), ("package", Packages, later.Packages),
                     ("certificate", Certificates, later.Certificates), ("file", Files, later.Files),
                     ("hub listing the filter", FilterHubs, later.FilterHubs),
                 })
        {
            foreach (string x in a.Except(b, StringComparer.OrdinalIgnoreCase)) yield return $"{name} gone: {x}";
            foreach (string x in b.Except(a, StringComparer.OrdinalIgnoreCase)) yield return $"{name} new: {x}";
        }
        foreach (var (k, v) in Keys)
            if (!later.Keys.TryGetValue(k, out var w) || w != v) yield return $"registry key changed: {k}";
        foreach (string n in ChangedUsbFlags(UsbFlags, later.UsbFlags, LedgeredUsbFlags.Union(later.LedgeredUsbFlags, StringComparer.OrdinalIgnoreCase)))
            yield return UsbFlagsLine(n, UsbFlags.TryGetValue(n, out var was) ? was : "absent",
                                      later.UsbFlags.TryGetValue(n, out var now) ? now : "absent",
                                      later.LedgerPrior.TryGetValue(n, out var prior) ? prior : "absent");
    }

    // ── Devices ──────────────────────────────────────────────────────────

    private void ReadDevnodes()
    {
        using var enumKey = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum");
        if (enumKey == null) return;
        foreach (string e in enumKey.GetSubKeyNames())
        {
            RegistryKey? ek;
            try { ek = enumKey.OpenSubKey(e); } catch { continue; }
            using (ek)
            {
                if (ek == null) continue;
                foreach (string d in ek.GetSubKeyNames())
                {
                    RegistryKey? dk;
                    try { dk = ek.OpenSubKey(d); } catch { continue; }
                    using (dk)
                    {
                        if (dk == null) continue;
                        foreach (string i in dk.GetSubKeyNames())
                        {
                            string id = $@"{e}\{d}\{i}";
                            if (e.Equals("HID", StringComparison.OrdinalIgnoreCase)) { Devnodes.Add($"{id}|record"); }
                            if (!IsHidMaestroRecord(dk, i, id)) continue;
                            Devnodes.Add($"{id}|{(Present(id) ? "present" : "phantom")}");
                        }
                    }
                }
            }
        }
    }

    private static bool IsHidMaestroRecord(RegistryKey device, string instance, string id)
    {
        if (id.Contains("HIDMAESTRO", StringComparison.OrdinalIgnoreCase) || id.Contains("HMCOMPANION", StringComparison.OrdinalIgnoreCase))
            return true;
        try
        {
            using var k = device.OpenSubKey(instance);
            return k?.GetValue("HardwareID") is string[] hw && hw.Any(h => h.Contains("HIDMaestro", StringComparison.OrdinalIgnoreCase));
        }
        catch { return false; }
    }

    /// <summary>The HIDMaestro device records, without usbip-win2's host
    /// controllers, which carry the SDK's ROOT\HIDMAESTRO_UDE stamp and are
    /// usbip-win2's.</summary>
    internal List<string> HidMaestroDevnodes() =>
        Devnodes.Where(x => !x.EndsWith("|record", StringComparison.Ordinal))
                .Select(x => x[..x.LastIndexOf('|')])
                .Where(id => !HardwareIdsOf(id).Any(h => h.Contains("USBIP_WIN2", StringComparison.OrdinalIgnoreCase)))
                .ToList();

    /// <summary>HID records of the shapes only HIDMaestro makes on a clean
    /// machine: HIDCLASS, an IG_ segment, HIDMAESTRO_*, since 2.4.2 a
    /// Bluetooth profile's segment on UMDF2, the classic HID service's or
    /// the LE HID service's (issue #80), and VID_xxxx&amp;PID_yyyy with an
    /// instance ID that starts with 1&amp;, a parent right below the root of
    /// the device tree, where no USB device is. That is a mouse since 2.4.3
    /// (issue #81) and every plain USB device since 2.4.4, which was
    /// HIDCLASS before. A paired Bluetooth pad makes the two Bluetooth ones
    /// as well, so the list is read on a clean machine only.</summary>
    internal List<string> HidMaestroShapedHidRecords() =>
        Devnodes.Where(x => x.EndsWith("|record", StringComparison.Ordinal))
                .Select(x => x[..x.LastIndexOf('|')])
                .Where(id =>
                {
                    string[] parts = id.Split('\\');
                    string seg = parts[1];
                    return seg.Equals("HIDCLASS", StringComparison.OrdinalIgnoreCase)
                        || (parts[2].StartsWith("1&", StringComparison.Ordinal) && PlainSegment.IsMatch(seg))
                        || seg.Contains("IG_", StringComparison.OrdinalIgnoreCase)
                        || seg.StartsWith("HIDMAESTRO", StringComparison.OrdinalIgnoreCase)
                        || seg.StartsWith("{00001124-0000-1000-8000-00805F9B34FB}_VID&", StringComparison.OrdinalIgnoreCase)
                        || seg.StartsWith("{00001812-0000-1000-8000-00805F9B34FB}&DEV&VID_", StringComparison.OrdinalIgnoreCase);
                })
                .ToList();

    private static readonly System.Text.RegularExpressions.Regex PlainSegment = new(
        "^VID_[0-9A-F]{4}&PID_[0-9A-F]{4}(&COL[0-9A-F]{2})?$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    internal static string[] HardwareIdsOf(string id)
    {
        try
        {
            using var k = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Enum\{id}");
            return k?.GetValue("HardwareID") as string[] ?? Array.Empty<string>();
        }
        catch { return Array.Empty<string>(); }
    }

    // ── Packages and certificates ────────────────────────────────────────

    /// <summary>The two packages an install adds. A snapshot of a machine
    /// that holds HIDMaestro has to find both: Windows 11 records them in
    /// two hives, and a list that reads one calls the machine clean with the
    /// other package left on it.</summary>
    internal static readonly string[] DriverInfs = { "hidmaestro.inf", "hidmaestro_xusb.inf" };

    /// <summary>Whether the snapshot holds a published package of each INF
    /// of <see cref="DriverInfs"/>.</summary>
    internal bool HoldsBothDriverPackages => DriverInfs.All(inf =>
        Packages.Any(p => p.StartsWith(inf + "_", StringComparison.OrdinalIgnoreCase) && !p.EndsWith('|')));

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetupGetInfPublishedNameW(string driverStoreLocation, StringBuilder returnBuffer, int returnBufferSize, out int requiredSize);

    private void ReadPackages()
    {
        string repository = Path.Combine(Environment.SystemDirectory, @"DriverStore\FileRepository");
        foreach (string pattern in new[] { "hidmaestro*.inf_*", "hmwinusb_*.inf_*" })
            foreach (string folder in Directory.EnumerateDirectories(repository, pattern))
            {
                string id = Path.GetFileName(folder);
                string inf = Path.Combine(folder, id[..(id.LastIndexOf(".inf_", StringComparison.OrdinalIgnoreCase) + 4)]);
                var name = new StringBuilder(260);
                Packages.Add($"{id}|{(SetupGetInfPublishedNameW(inf, name, name.Capacity, out _) ? Path.GetFileName(name.ToString()) : "")}");
            }
        // Windows loads HKLM\DRIVERS while it uses it, as the reads above
        // have it do.
        foreach (string hive in new[] { "SYSTEM", "DRIVERS" })
        {
            using var root = Registry.LocalMachine.OpenSubKey($@"{hive}\DriverDatabase\DriverPackages");
            if (root == null) continue;
            foreach (string id in root.GetSubKeyNames())
            {
                try
                {
                    using var k = root.OpenSubKey(id);
                    if (string.Equals(k?.GetValue("Provider") as string, "HIDMaestro", StringComparison.OrdinalIgnoreCase))
                        Packages.Add($"{id}|{k!.GetValue("")}");
                }
                catch { }
            }
        }
    }

    // ── DeviceOverrides ──────────────────────────────────────────────────

    internal const string DeviceOverridesKey = @"HKLM\SYSTEM\CurrentControlSet\Control\DeviceOverrides";

    /// <summary>The DeviceOverrides keys in the layout HIDMaestro wrote up to
    /// 2.4.3: root#VID_..., one subkey *, and in it Removable = 1
    /// alone.</summary>
    internal static List<string> HidMaestroOverrides() =>
        SubKeyNames(DeviceOverridesKey)
            .Where(n => n.StartsWith("root#VID_", StringComparison.OrdinalIgnoreCase)
                        && Dump($@"{DeviceOverridesKey}\{n}") == "[]\n[\\*]\nRemovable=DWord:1\n")
            .ToList();

    private void ReadCertificates()
    {
        foreach (var name in new[] { StoreName.My, StoreName.Root, StoreName.TrustedPublisher })
        {
            using var store = new X509Store(name, StoreLocation.LocalMachine);
            try { store.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly); }
            catch (CryptographicException) { continue; }
            foreach (var c in store.Certificates)
                using (c)
                    if (c.Subject.Contains("HIDMaestro", StringComparison.OrdinalIgnoreCase))
                        Certificates.Add($@"{name}\{c.Thumbprint}");
        }
    }

    // ── Registry ─────────────────────────────────────────────────────────

    internal static string Dump(string path)
    {
        var (hive, sub) = Split(path);
        try
        {
            using var k = hive.OpenSubKey(sub);
            if (k == null) return "absent";
            var sb = new StringBuilder();
            DumpInto(k, "", sb);
            return sb.ToString();
        }
        catch (Exception e) { return "unreadable: " + e.GetType().Name; }
    }

    private static void DumpInto(RegistryKey k, string rel, StringBuilder sb)
    {
        sb.Append('[').Append(rel).Append("]\n");
        foreach (string v in k.GetValueNames().OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
        {
            object? value = k.GetValue(v, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
            string text = value switch
            {
                byte[] b => Convert.ToHexString(b),
                string[] m => string.Join("|", m),
                null => "null",
                _ => Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture) ?? "",
            };
            sb.Append(v).Append('=').Append(k.GetValueKind(v)).Append(':').Append(text).Append('\n');
        }
        foreach (string s in k.GetSubKeyNames().OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                using var c = k.OpenSubKey(s);
                if (c != null) DumpInto(c, rel + "\\" + s, sb);
            }
            catch { sb.Append('[').Append(rel).Append('\\').Append(s).Append("] unreadable\n"); }
        }
    }

    internal static bool KeyExists(string path)
    {
        var (hive, sub) = Split(path);
        try { using var k = hive.OpenSubKey(sub); return k != null; }
        catch { return true; }
    }

    /// <summary>Whether the service control manager marked the service under
    /// <paramref name="path"/> for deletion: its DeleteFlag value is set.</summary>
    internal static bool MarkedForDeletion(string path)
    {
        var (hive, sub) = Split(path);
        try { using var k = hive.OpenSubKey(sub); return k?.GetValue("DeleteFlag") is int flag && flag != 0; }
        catch { return false; }
    }

    /// <summary>Each USB 3 root hub record, present or not, whose
    /// UpperFilters value names HIDMaestro's filter, read from the
    /// registry.</summary>
    internal static List<string> HubsListingFilter()
    {
        var found = new List<string>();
        try
        {
            using var hubs = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\USB\ROOT_HUB30");
            if (hubs == null) return found;
            foreach (string i in hubs.GetSubKeyNames())
            {
                try
                {
                    using var k = hubs.OpenSubKey(i);
                    if (k?.GetValue("UpperFilters") is string[] upper
                        && upper.Any(f => f.Equals(HubFilterService, StringComparison.OrdinalIgnoreCase)))
                        found.Add($@"USB\ROOT_HUB30\{i}");
                }
                catch { }
            }
        }
        catch { }
        return found;
    }

    /// <summary>Every image of HIDMaestro's filter in System32\drivers, of
    /// any pin, and a partial write's file.</summary>
    internal static List<string> HubFilterImages()
    {
        string dir = Path.Combine(Environment.SystemDirectory, "drivers");
        var found = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string pattern in new[] { HubFilterService + "_*.sys", HubFilterService + "_*.sys.new" })
        {
            try { found.UnionWith(Directory.EnumerateFiles(dir, pattern)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return found.ToList();
    }

    internal static (RegistryKey Hive, string Sub) Split(string path) =>
        path.StartsWith(@"HKCU\", StringComparison.OrdinalIgnoreCase) ? (Registry.CurrentUser, path[5..]) : (Registry.LocalMachine, path[5..]);

    // ── Files ────────────────────────────────────────────────────────────

    private void ReadFiles(string root)
    {
        if (!Directory.Exists(root) && !File.Exists(root)) return;
        // A folder is listed by name only. The times a directory listing gives
        // come from the parent's index entry, and two listings seconds apart
        // read different write times for folders last written two hours
        // earlier (2026-10-20, one of them 43 microseconds apart), so they
        // say nothing about a change. Its entries show any change in it. A
        // file's length and write time are read again from the file itself.
        static string Line(FileSystemInfo e)
        {
            if (e is not FileInfo f) return $"{e.FullName}|dir";
            f.Refresh();
            return $"{f.FullName}|{f.Length.ToString(System.Globalization.CultureInfo.InvariantCulture)}|{f.LastWriteTimeUtc.Ticks}";
        }
        try
        {
            Files.Add(Line(Directory.Exists(root) ? new DirectoryInfo(root) : new FileInfo(root)));
            if (!Directory.Exists(root)) return;
            foreach (var e in new DirectoryInfo(root).EnumerateFileSystemInfos("*",
                         new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = 0 }))
                Files.Add(Line(e));
        }
        catch (Exception ex) { Files.Add($"{root}|unreadable {ex.GetType().Name}"); }
    }

    /// <summary>This account's %TEMP%, Windows' Temp folder and every
    /// profile's AppData\Local\Temp.</summary>
    internal static List<string> TempRoots()
    {
        var list = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(string p)
        {
            try { p = Path.GetFullPath(p).TrimEnd('\\'); } catch { return; }
            if (Directory.Exists(p) && seen.Add(p)) list.Add(p);
        }
        Add(Path.GetTempPath());
        Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Temp"));
        using var profiles = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList");
        if (profiles != null)
            foreach (string sid in profiles.GetSubKeyNames())
            {
                using var k = profiles.OpenSubKey(sid);
                if (k?.GetValue("ProfileImagePath") is string p) Add(Path.Combine(p, "AppData", "Local", "Temp"));
            }
        return list;
    }

    // ── Plug and Play ────────────────────────────────────────────────────

    [StructLayout(LayoutKind.Sequential)]
    private struct DEVPROPKEY { public Guid fmtid; public uint pid; }

    // devpkey.h: DEVPKEY_Device_LastArrivalDate {83da6326-...},102.
    private static readonly DEVPROPKEY LastArrivalKey = new() { fmtid = new Guid("83da6326-97a6-4088-9453-a1923f573b29"), pid = 102 };

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern uint CM_Locate_DevNodeW(out uint devInst, string id, uint flags);
    [DllImport("cfgmgr32.dll")]
    private static extern uint CM_Get_DevNode_PropertyW(uint devInst, ref DEVPROPKEY key, out uint type, byte[]? buffer, ref uint size, uint flags);

    internal static bool Present(string id) => CM_Locate_DevNodeW(out _, id, 0) == 0;

    /// <summary>Each present USB root hub with its last arrival: a hub that
    /// restarted arrives again and carries a later time.</summary>
    internal static SortedDictionary<string, long> RootHubs()
    {
        var hubs = new SortedDictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        using var usb = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\USB");
        if (usb == null) return hubs;
        foreach (string d in usb.GetSubKeyNames())
        {
            if (!d.StartsWith("ROOT_HUB", StringComparison.OrdinalIgnoreCase)) continue;
            using var dk = usb.OpenSubKey(d);
            if (dk == null) continue;
            foreach (string i in dk.GetSubKeyNames())
            {
                string id = $@"USB\{d}\{i}";
                if (CM_Locate_DevNodeW(out uint dev, id, 0) != 0) continue;
                var key = LastArrivalKey;
                var buf = new byte[8];
                uint size = 8;
                hubs[id] = CM_Get_DevNode_PropertyW(dev, ref key, out _, buf, ref size, 0) == 0 ? BitConverter.ToInt64(buf, 0) : 0;
            }
        }
        return hubs;
    }

    /// <summary>Every path PendingFileRenameOperations names, without the
    /// \??\ prefix. Sources and targets are not told apart, which the
    /// probe's questions (is this path queued, is anything under that
    /// folder queued) do not need.</summary>
    internal static List<string> PendingDeletes()
    {
        // Read raw: the list holds empty strings, which a REG_MULTI_SZ
        // reader may take for its end.
        var list = new List<string>();
        uint size = 0;
        const uint RRF_RT_ANY = 0xFFFF;
        const string key = @"SYSTEM\CurrentControlSet\Control\Session Manager", value = "PendingFileRenameOperations";
        if (RegGetValueW(HKEY_LOCAL_MACHINE, key, value, RRF_RT_ANY, out _, null, ref size) != 0 || size == 0) return list;
        var buf = new byte[size];
        if (RegGetValueW(HKEY_LOCAL_MACHINE, key, value, RRF_RT_ANY, out _, buf, ref size) != 0) return list;
        foreach (string raw in Encoding.Unicode.GetString(buf, 0, (int)size).Split('\0'))
        {
            // Windows 11 writes a source as *1\??\C:\..., with a flag
            // before the NT path prefix (read in Windows Sandbox,
            // 2026-10-21).
            string op = raw;
            if (op.StartsWith('*')) op = op.TrimStart('*').TrimStart("0123456789".ToCharArray());
            if (op.StartsWith(@"\??\", StringComparison.Ordinal)) op = op[4..];
            if (op.Length > 0) list.Add(op);
        }
        return list;
    }

    private static readonly IntPtr HKEY_LOCAL_MACHINE = unchecked((IntPtr)(int)0x80000002);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegGetValueW(IntPtr hkey, string subKey, string value, uint flags, out uint type, byte[]? data, ref uint size);
}
