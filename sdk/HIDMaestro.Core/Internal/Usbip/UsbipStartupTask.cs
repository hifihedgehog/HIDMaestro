using System;
using System.Diagnostics;
using System.IO;
using System.Threading;

using Microsoft.Win32;

namespace HIDMaestro.Internal.Usbip;

/// <summary>The wait before a process's first attach on a PC that has the
/// task of usbip-win2's own setup
/// (<see cref="UsbipRemoval.DetachTaskName"/>). The task closes the
/// connection of every USB/IP device, and it can run in the first seconds
/// after Windows starts. A program that starts with Windows plugs its first
/// device in once that run is over, or once Windows has run for 30 seconds.
/// HIDMaestro's own install has no such task, and a PC without it pays for
/// one look at a file.</summary>
internal static class UsbipStartupTask
{
    /// <summary>How long after Windows started the task is waited
    /// for.</summary>
    internal const int SettledAfterMs = 30_000;

    private static readonly object s_gate = new();
    private static bool s_done;

    /// <summary>Whether an attach waits now: the task is there, Windows
    /// started less than <see cref="SettledAfterMs"/> ago, and no run of the
    /// task began and ended since then. A run that began before Windows
    /// started is the last session's. One that ends later than
    /// <paramref name="boot"/> plus <paramref name="uptimeMs"/> has the time
    /// of a clock that was corrected since, and does not count. All times
    /// are UTC.</summary>
    internal static bool MustWait(long uptimeMs, bool taskPresent, DateTime? runBegan, DateTime? runEnded, DateTime boot) =>
        taskPresent
        && uptimeMs < SettledAfterMs
        && !(runBegan is { } began && runEnded is { } ended
             && began >= boot && ended >= began && ended <= boot.AddMilliseconds(uptimeMs));

    /// <summary>Wait before the first attach of this process. Later calls
    /// return at once, and a call beside the first waits with it.</summary>
    internal static void WaitOnce()
    {
        if (Volatile.Read(ref s_done)) return;
        lock (s_gate)
        {
            if (s_done) return;
            try
            {
                string file = Path.Combine(Environment.SystemDirectory, "Tasks", UsbipRemoval.DetachTaskName);
                long waited = Wait(() => Environment.TickCount64, () => File.Exists(file), LastRun, () => DateTime.UtcNow, Thread.Sleep);
                if (waited > 0)
                    DeviceOrchestrator.LogDiag($"usbip: the first attach waited {waited} ms for the task '{UsbipRemoval.DetachTaskName}', {Environment.TickCount64} ms after Windows started.");
            }
            catch (Exception ex)
            {
                DeviceOrchestrator.LogDiag($"usbip: the wait for the task '{UsbipRemoval.DetachTaskName}' ended: {ex.GetType().Name}: {ex.Message}");
            }
            Volatile.Write(ref s_done, true);
        }
    }

    /// <summary>The wait itself, with its clock and its readings given.
    /// Returns how many milliseconds it took.</summary>
    internal static long Wait(Func<long> uptime, Func<bool> present, Func<(DateTime? Began, DateTime? Ended)> lastRun, Func<DateTime> utcNow, Action<int> sleep)
    {
        long from = uptime();
        // The uptime goes first, so a PC that has run for a while does not
        // look for the file.
        if (from >= SettledAfterMs || !present()) return 0;
        while (true)
        {
            long now = uptime();
            var (began, ended) = lastRun();
            if (!MustWait(now, true, began, ended, utcNow().AddMilliseconds(-now))) return now - from;
            sleep(200);
        }
    }

    /// <summary>When the task's last run began and ended, UTC. Task
    /// Scheduler keeps both in the task's DynamicInfo value: a version, then
    /// the times of its registration and of its last run, its state, the
    /// last run's result, and the time the last run ended. Checked against
    /// Get-ScheduledTaskInfo on Windows 11 on 2026-12-27: the time at offset
    /// 12 was the last run time of all 14 tasks compared, and the one at
    /// offset 28 was later by the run's length. Null for what is not
    /// there.</summary>
    internal static (DateTime? Began, DateTime? Ended) LastRun() => LastRunOf(UsbipRemoval.DetachTaskName);

    internal static (DateTime? Began, DateTime? Ended) LastRunOf(string task)
    {
        const string cache = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Schedule\TaskCache";
        using var tree = Registry.LocalMachine.OpenSubKey($@"{cache}\Tree\{task}");
        if (tree?.GetValue("Id") is not string id) return (null, null);
        using var entry = Registry.LocalMachine.OpenSubKey($@"{cache}\Tasks\{id}");
        return ParseDynamicInfo(entry?.GetValue("DynamicInfo") as byte[]);
    }

    internal static (DateTime? Began, DateTime? Ended) ParseDynamicInfo(byte[]? info)
    {
        DateTime? Time(int at)
        {
            if (info == null || info.Length < at + 8) return null;
            long t = BitConverter.ToInt64(info, at);
            return t > 0 && t <= DateTime.MaxValue.ToFileTimeUtc() ? DateTime.FromFileTimeUtc(t) : null;
        }
        return (Time(12), Time(28));
    }
}
