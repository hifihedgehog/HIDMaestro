// The wait before a process's first attach on a PC with the task of
// usbip-win2's own setup. "startup-task" runs these alone.

using System;
using System.Diagnostics;
using System.IO;

using HIDMaestro.Internal.Usbip;

internal static partial class Program
{
    static void StartupTask()
    {
        Console.WriteLine("\n-- The first attach after Windows started --");
        var boot = new DateTime(2026, 12, 27, 10, 0, 0, DateTimeKind.Utc);
        DateTime At(double s) => boot.AddSeconds(s);
        bool Must(long uptime, bool present, DateTime? began, DateTime? ended) => UsbipStartupTask.MustWait(uptime, present, began, ended, boot);

        Check("no task, no wait", !Must(5_000, false, null, null));
        Check("a task that never ran is waited for", Must(5_000, true, null, null));
        Check("a run of the last session does not count", Must(5_000, true, At(-30), At(-29)));
        Check("a run that began since the start and has not ended is waited for", Must(9_200, true, At(9), At(-29)));
        Check("a run that began in the last session and ended in this one does not count", Must(9_200, true, At(-1), At(2)));
        Check("a run that began and ended since the start ends the wait", !Must(9_700, true, At(9), At(9.5)));
        Check("a run later than now does not count", Must(9_700, true, At(3600), At(3601)));
        Check("30 s after the start nothing is waited for", !Must(UsbipStartupTask.SettledAfterMs, true, null, null) && Must(UsbipStartupTask.SettledAfterMs - 1, true, null, null));

        long clock = 0;
        int looks = 0, reads = 0;
        long Run(long from, bool present, double began, double ended)
        {
            clock = from; looks = 0; reads = 0;
            return UsbipStartupTask.Wait(() => clock, () => { looks++; return present; },
                () => { reads++; return (clock >= began * 1000 ? At(began) : At(-30), clock >= ended * 1000 ? At(ended) : At(-29)); },
                () => boot.AddMilliseconds(clock), ms => clock += ms);
        }
        long waited = Run(3_000, true, 9, 9.6);
        Check("the wait ends when the run does", clock is >= 9_600 and < 9_900 && waited == clock - 3_000, $"at {clock} ms");
        waited = Run(3_000, true, 1000, 1000);
        Check("with no run it ends 30 s after the start", clock is >= UsbipStartupTask.SettledAfterMs and < UsbipStartupTask.SettledAfterMs + 250 && waited == clock - 3_000, $"at {clock} ms");
        waited = Run(3_000, false, 9, 9.6);
        Check("with no task it looks for one file and reads no registry", waited == 0 && looks == 1 && reads == 0);
        waited = Run(3_600_000, true, 9, 9.6);
        Check("an hour after the start it looks for nothing", waited == 0 && looks == 0 && reads == 0);

        // DynamicInfo as Task Scheduler writes it: version 3, registered,
        // began, state, result, ended.
        var info = new byte[36];
        BitConverter.GetBytes(3).CopyTo(info, 0);
        BitConverter.GetBytes(At(-86400).ToFileTimeUtc()).CopyTo(info, 4);
        BitConverter.GetBytes(At(9).ToFileTimeUtc()).CopyTo(info, 12);
        BitConverter.GetBytes(At(9.6).ToFileTimeUtc()).CopyTo(info, 28);
        Check("the last run is read from DynamicInfo", UsbipStartupTask.ParseDynamicInfo(info) == (At(9), At(9.6)));
        Check("a task with no run has none", UsbipStartupTask.ParseDynamicInfo(new byte[36]) == (null, null)
              && UsbipStartupTask.ParseDynamicInfo(null) == (null, null) && UsbipStartupTask.ParseDynamicInfo(new byte[20]).Ended == null);

        // One of Windows' own tasks, with the times this PC has for it.
        var (b, e) = UsbipStartupTask.LastRunOf(@"Microsoft\Windows\.NET Framework\.NET Framework NGEN v4.0.30319 64");
        // A task that runs now began after its last run ended.
        bool Past(DateTime? t) => t > new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc) && t < DateTime.UtcNow;
        Check("a task of this PC has its last run in the registry", Past(b) && Past(e), $"{b:o} to {e:o}");
        Check("a task that is not there has none", UsbipStartupTask.LastRunOf("HIDMaestro has no such task") == (null, null));

        var sw = Stopwatch.StartNew();
        UsbipStartupTask.WaitOnce();
        Check("on this PC the first attach does not wait", sw.ElapsedMilliseconds < UsbipStartupTask.SettledAfterMs || Environment.TickCount64 < 2 * UsbipStartupTask.SettledAfterMs, $"{sw.ElapsedMilliseconds} ms");
    }
}
