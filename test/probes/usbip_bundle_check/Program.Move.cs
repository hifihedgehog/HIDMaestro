using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;

using HIDMaestro.Internal.Usbip;

// The move off an older host controller, with stand-ins for the forced
// driver install, the driver's answer and the clock. The move itself runs in
// Windows Sandbox (usbip_install_check).
internal static partial class Program
{
    const string Older = "0.9.8.0";

    /// <summary>A PC for one move: what is asked of it, in order, and its
    /// clock, which goes on with every wait and update.</summary>
    sealed class Bench
    {
        public readonly List<string> Asked = new();
        public long Now;
        public Func<int, string?> InUse = _ => null;
        public Func<long, string?> HeldBy = _ => null;
        public string? Doubt;
        public Func<int, (int Exit, string? Layout, int TookMs)> Update = _ => (0, UsbipDriverInstaller.Version, 300);
        /// <summary>What the update throws before its helper runs, and once
        /// it runs.</summary>
        public Exception? FailsBefore, FailsAfter;
        /// <summary>What was noted as a failed update.</summary>
        public string? Noted;
        /// <summary>When the layout an update leaves is first answered,
        /// counted from its return.</summary>
        public long AnswersAfterMs;
        public string? Layout = Older;
        public int Updates, Uses;
        long _from;
        string? _next = Older;

        public UsbipDriverInstaller.MoveSteps Steps() => new(
            InUse: () => { Asked.Add("use"); return InUse(++Uses); },
            HeldBy: () => { if (Asked.Count == 0 || Asked[^1] != "holders") Asked.Add("holders"); return HeldBy(Now); },
            Doubt: () => { Asked.Add("doubt"); return Doubt; },
            Prepare: () => Asked.Add("package"),
            Update: asked =>
            {
                if (FailsBefore != null) throw FailsBefore;
                Asked.Add("update");
                asked();
                if (FailsAfter != null) throw FailsAfter;
                var (exit, layout, took) = Update(++Updates);
                Now += took;
                (_from, _next, Layout) = (Now + AnswersAfterMs, layout, AnswersAfterMs > 0 ? null : layout);
                return exit;
            },
            Failed: why => Noted = why,
            Filter: () => Asked.Add("filter"),
            Layout: () => { if (Asked[^1] != "answer") Asked.Add("answer"); return Now >= _from ? _next : Layout; },
            Clock: () => Now, Sleep: ms => Now += ms);

        public string Order => string.Join(", ", Asked);
    }

    static (UsbipDriverInstaller.MoveResult? Result, string? Error) RunMove(Bench b, bool unfinished = false)
    {
        try { return (UsbipDriverInstaller.Move(b.Steps(), unfinished), null); }
        catch (Exception e) when (e is InvalidOperationException or IOException) { return (null, e.Message); }
    }

    static void MoveChecks()
    {
        const string window = "wusbip (process 1234)";
        const int restart = UsbipDriverInstaller.RestartWanted;
        string pinned = UsbipDriverInstaller.Version;

        Console.WriteLine("\n-- The move off an older host controller --");
        {
            var b = new Bench();
            var (r, _) = RunMove(b);
            Check("the checks come first, and once more right before the update", b.Order == "use, holders, doubt, package, use, holders, update, answer, filter", b.Order);
            Check("the pinned driver's answer finishes the move", r?.End == UsbipDriverInstaller.MoveEnd.Current && b.Updates == 1);

            b = new Bench { InUse = _ => "2 attached device(s)" };
            (r, _) = RunMove(b);
            Check("a host controller in use is left alone, with nothing asked of Windows",
                  r is { End: UsbipDriverInstaller.MoveEnd.LeftAlone, HeldBy: null } && b.Order == "use", $"{b.Order}: {r?.Why}");

            b = new Bench { InUse = n => n == 2 ? "1 attached device(s)" : null };
            (r, _) = RunMove(b);
            Check("one that a device came to since the first check is left alone too",
                  r?.End == UsbipDriverInstaller.MoveEnd.LeftAlone && b.Updates == 0, b.Order);

            b = new Bench { HeldBy = _ => window };
            (r, _) = RunMove(b);
            Check("one that a program holds open is left alone, with the program named and nothing asked of Windows",
                  r is { End: UsbipDriverInstaller.MoveEnd.LeftAlone, HeldBy: window } && b.Order == "use, holders", $"{b.Order}, {b.Now} ms: {r?.Why}");
            Check("and the create waits a second for that program", b.Now is >= 1000 and <= 1200, $"{b.Now} ms");

            b = new Bench { HeldBy = now => now < 600 ? window : null };
            (r, _) = RunMove(b);
            Check("a program that lets go within that second does not stop the move", r?.End == UsbipDriverInstaller.MoveEnd.Current, $"{b.Now} ms");

            const string doubt = "the handles of guarded (process 77) could not be read";
            b = new Bench { Doubt = doubt };
            (r, _) = RunMove(b);
            Check("a program whose handles nobody can read leaves a driver that works alone, with nothing asked of Windows",
                  r is { End: UsbipDriverInstaller.MoveEnd.LeftAlone, HeldBy: null, Why: doubt } && b.Order == "use, holders, doubt", $"{b.Order}: {r?.Why}");
            b = new Bench { Doubt = doubt };
            (r, _) = RunMove(b, unfinished: true);
            Check("it does not stop the move of one that takes no device anyway", r?.End == UsbipDriverInstaller.MoveEnd.Current && b.Updates == 1, b.Order);
            var met = new DateTime(2026, 12, 27, 12, 0, 0, DateTimeKind.Utc);
            Check("the doubt lasts a day and no longer",
                  UsbipDriverInstaller.DoubtHolds(null, met) && UsbipDriverInstaller.DoubtHolds(met, met) && UsbipDriverInstaller.DoubtHolds(met, met.AddHours(23))
                  && !UsbipDriverInstaller.DoubtHolds(met, met.AddHours(24)) && !UsbipDriverInstaller.DoubtHolds(met, met.AddDays(30)));
            Check("and is over when the clock was set back since", !UsbipDriverInstaller.DoubtHolds(met, met.AddHours(-1)));
        }

        Console.WriteLine("\n-- The root hub filter over the new driver --");
        {
            // The move runs under the gate every attach waits for, so its
            // last step comes before the attach of any program.
            var b = new Bench();
            var (r, _) = RunMove(b);
            Check("it goes on once the pinned driver answers, as the move's last step", b.Order.EndsWith("answer, filter"), b.Order);
            b = new Bench();
            (r, _) = RunMove(b, unfinished: true);
            Check("the create that finishes an earlier move puts it on too", r?.End == UsbipDriverInstaller.MoveEnd.Current && b.Asked.Count(a => a == "filter") == 1, b.Order);
            b = new Bench { Update = _ => (restart, Older, 5800) };
            (r, _) = RunMove(b);
            Check("an older driver that stays gets none", r?.End == UsbipDriverInstaller.MoveEnd.Unfinished && !b.Asked.Contains("filter"), b.Order);
            b = new Bench { Update = _ => (0, null, 300) };
            (r, _) = RunMove(b);
            Check("nor does a host controller that does not answer", r == null && !b.Asked.Contains("filter"), b.Order);
        }

        Console.WriteLine("\n-- What a failed update leaves --");
        {
            var full = new IOException("There is not enough space on the disk.");
            var b = new Bench { FailsBefore = full };
            var (r, error) = RunMove(b);
            Check("one that fails before hmswd.exe runs is no failed update: Windows was never asked, and the older driver works on",
                  r == null && error == full.Message && b.Noted == null, $"noted: {b.Noted ?? "nothing"}");
            b = new Bench { FailsBefore = full };
            (r, error) = RunMove(b, unfinished: true);
            Check("on a driver that an earlier update left running it leaves the move unfinished, with its reason, for the next create",
                  r is { End: UsbipDriverInstaller.MoveEnd.Unfinished, HeldBy: null } && r.Why.Contains("not enough space") && b.Noted == null, $"{error ?? r?.Why}, noted: {b.Noted ?? "nothing"}");
            b = new Bench { InUse = _ => throw new InvalidOperationException("the host controller was not read") };
            (r, error) = RunMove(b, unfinished: true);
            Check("the same when its host controller cannot be read",
                  r is { End: UsbipDriverInstaller.MoveEnd.Unfinished } && r.Why.Contains("was not read"), error ?? r?.Why ?? "");
            b = new Bench { FailsAfter = new InvalidOperationException("hmswd force-driver returned 5: ") };
            (r, error) = RunMove(b);
            Check("one that fails once hmswd.exe runs is noted", r == null && b.Noted == "InvalidOperationException: hmswd force-driver returned 5: ", $"noted: {b.Noted ?? "nothing"}");
            b = new Bench { Update = _ => (0, null, 300) };
            (r, error) = RunMove(b);
            Check("so is one after which no driver answers", r == null && b.Noted != null, $"noted: {b.Noted ?? "nothing"}");
        }

        Console.WriteLine("\n-- What a create that fails after a move says --");
        {
            const string note = "TimeoutException: The driver install did not return in time.";
            var refused = new Win32Exception(995, "attach failed with Windows error 995.");
            var slow = new TimeoutException("the interface did not arrive");
            var unfinishedMove = new UsbipDriverInstaller.MoveResult(UsbipDriverInstaller.MoveEnd.Unfinished, "held", window);
            Exception? Told(Exception failure, UsbipDriverInstaller.MoveResult? unfinished, string? noted, string? layout) =>
                UsbipDriverInstaller.MoveFailure(failure, unfinished, noted, () => layout);
            string Said(Exception failure, UsbipDriverInstaller.MoveResult? unfinished, string? noted, string? layout) =>
                Told(failure, unfinished, noted, layout)?.Message ?? "nothing";
            Check("after an update that failed, with no driver answering, it asks for one restart of Windows",
                  Told(slow, null, note, null) is { } a && a.Message.Contains("Restart Windows once"), Said(slow, null, note, null));
            Check("the same with the older driver refusing the device as one that was asked to go does",
                  Told(refused, null, note, Older) is { } c && c.Message.Contains("Restart Windows once"), Said(refused, null, note, Older));
            Check("the pinned driver that answers in the end has nothing to do with a later failure",
                  Told(slow, null, note, pinned) == null && Told(refused, null, note, pinned) == null, Said(slow, null, note, pinned));
            Check("nor has a move another program finished", Told(slow, unfinishedMove, null, pinned) == null, Said(slow, unfinishedMove, null, pinned));
            Check("a failure of another kind keeps its own message while the older driver answers",
                  Told(slow, null, note, Older) == null && Told(new Win32Exception(632), unfinishedMove, null, Older) == null, Said(slow, null, note, Older));
            Check("the program that holds the older driver open is named",
                  Told(refused, unfinishedMove, null, Older) is HIDMaestro.HMResourceInUseException named && named.Message.Contains(window), Said(refused, unfinishedMove, null, Older));
            Check("with no move behind it a failure is asked nothing", UsbipDriverInstaller.MoveFailure(slow, null, null, () => throw new InvalidOperationException("asked")) == null);
        }

        Console.WriteLine("\n-- A move that another program finished --");
        {
            // This process as its own unfinished move left it, and the
            // pinned driver answering when it creates again.
            FieldInfo Kept(string name) => typeof(UsbipDriverInstaller).GetField(name, BindingFlags.NonPublic | BindingFlags.Static)!;
            FieldInfo done = Kept("s_legacyChecked"), left = Kept("s_unfinished"), passed = Kept("s_hubFilteredFor");
            var before = (done.GetValue(null), left.GetValue(null), passed.GetValue(null));
            try
            {
                done.SetValue(null, false);
                left.SetValue(null, new UsbipDriverInstaller.MoveResult(UsbipDriverInstaller.MoveEnd.Unfinished, "held", window));
                passed.SetValue(null, @"\\?\ROOT#USB#0000#{usbip}");
                UsbipDriverInstaller.ReplaceLegacyTransportOnce(null, olderAnswers: () => false);
                Check("the next create finds nothing left to move", done.GetValue(null) is true);
                Check("and forgets its own move that was not finished", left.GetValue(null) == null, $"{left.GetValue(null)}");
                Check("and looks at the root hub again, which it left alone while the older driver ran", passed.GetValue(null) == null, $"{passed.GetValue(null)}");
                // Only an elevated program can take the transport lock.
                if (!Environment.IsPrivilegedProcess)
                {
                    done.SetValue(null, false);
                    left.SetValue(null, new UsbipDriverInstaller.MoveResult(UsbipDriverInstaller.MoveEnd.Unfinished, "held", window));
                    UsbipDriverInstaller.ReplaceLegacyTransportOnce(null, olderAnswers: () => true);
                    Check("a create that cannot take the transport lock keeps what the process knows of its move",
                          done.GetValue(null) is false && left.GetValue(null) is UsbipDriverInstaller.MoveResult { HeldBy: window }, $"{done.GetValue(null)}, {left.GetValue(null)}");
                }
            }
            finally
            {
                done.SetValue(null, before.Item1);
                left.SetValue(null, before.Item2);
                passed.SetValue(null, before.Item3);
            }
        }

        Console.WriteLine("\n-- What finishes the move --");
        {
            var b = new Bench { Update = n => n == 1 ? (restart, Older, 5800) : (0, pinned, 300) };
            var (r, _) = RunMove(b);
            Check("an update that asks for a restart, with the older driver still answering, is made again",
                  r?.End == UsbipDriverInstaller.MoveEnd.Current && b.Updates == 2, b.Order);

            b = new Bench { Update = _ => (restart, Older, 5800) };
            (r, _) = RunMove(b);
            Check("the older driver after two such updates is no finished move, and there is no third",
                  r is { End: UsbipDriverInstaller.MoveEnd.Unfinished, HeldBy: null } && b.Updates == 2, $"{b.Order}: {r?.Why}");

            b = new Bench { Update = _ => (restart, pinned, 5800) };
            (r, _) = RunMove(b);
            Check("the pinned driver's answer counts, whatever the update returned", r?.End == UsbipDriverInstaller.MoveEnd.Current && b.Updates == 1);

            b = new Bench { HeldBy = now => now >= 5800 ? window : null, Update = _ => (restart, Older, 5800) };
            (r, _) = RunMove(b);
            Check("a program that opened it during the update is named, and Windows is not asked again",
                  r is { End: UsbipDriverInstaller.MoveEnd.Unfinished, HeldBy: window } && b.Updates == 1, $"{b.Order}, {b.Now} ms: {r?.Why}");

            b = new Bench { HeldBy = now => now >= 5800 && now < 9000 ? window : null, Update = n => n == 1 ? (restart, Older, 5800) : (0, pinned, 300) };
            (r, _) = RunMove(b);
            Check("the move goes on once that program lets go", r?.End == UsbipDriverInstaller.MoveEnd.Current && b.Updates == 2, $"{b.Now} ms");

            b = new Bench { HeldBy = now => now < 3000 ? window : null };
            (r, _) = RunMove(b, unfinished: true);
            Check("a create that finds an unfinished move waits up to five seconds for the program and finishes it",
                  r?.End == UsbipDriverInstaller.MoveEnd.Current && b.Updates == 1, $"{b.Now} ms");

            b = new Bench { HeldBy = _ => window };
            (r, _) = RunMove(b, unfinished: true);
            Check("and names the program when it does not let go",
                  r is { End: UsbipDriverInstaller.MoveEnd.Unfinished, HeldBy: window } && b.Updates == 0 && b.Now is >= 5000 and <= 5200, $"{b.Now} ms");
        }

        Console.WriteLine("\n-- The limit for the driver's answer --");
        {
            var b = new Bench { Update = _ => (0, pinned, 80_000), AnswersAfterMs = 59_000 };
            var (r, error) = RunMove(b);
            Check("it starts when the update has returned: 80 s of update and 59 s to the answer are a finished move",
                  r?.End == UsbipDriverInstaller.MoveEnd.Current, error ?? $"{b.Now} ms");

            b = new Bench { Update = _ => (0, null, 300) };
            (r, error) = RunMove(b);
            Check("no answer within 60 s is an error", r == null && error != null && b.Now is >= 60_300 and <= 60_600, $"{b.Now} ms: {error}");

            b = new Bench { Update = _ => (0, Older, 300) };
            (r, error) = RunMove(b);
            Check("so is the older driver after an update that asked for no restart", r == null && error != null && b.Updates == 1, $"{b.Now} ms: {error}");
        }

        Console.WriteLine("\n-- When Windows started, and what came since --");
        {
            var start = new DateTime(2026, 12, 27, 12, 0, 0, DateTimeKind.Utc);
            var hour = TimeSpan.FromHours(1);
            bool Since(TimeSpan arrived, TimeSpan clockSetBy) => UsbipDriverInstaller.SinceStart(start + arrived, start + clockSetBy, start);
            Check("a device from before the start is not since it", !Since(-hour, TimeSpan.Zero));
            Check("one from after the start is", Since(hour, TimeSpan.Zero));
            Check("one that came before the clock was set forward is since the start", Since(hour, 5 * hour));
            Check("one that came after the clock was set back is since the start", Since(-4 * hour, -5 * hour));
            Check("one from before the earlier of the two starts is not", !Since(-hour, 5 * hour) && !Since(-6 * hour, -5 * hour));

            // SYSTEM_TIMEOFDAY_INFORMATION of a PC whose clock was set
            // forward by five hours after the start.
            var info = new byte[48];
            BitConverter.TryWriteBytes(info.AsSpan(0), (start + 5 * hour).ToFileTimeUtc());
            BitConverter.TryWriteBytes(info.AsSpan(32), (5 * hour).Ticks);
            Check("the start on the clock of that moment is BootTime less BootTimeBias", UsbipDriverInstaller.StartThen(info) == start, $"{UsbipDriverInstaller.StartThen(info):u}");
            BitConverter.TryWriteBytes(info.AsSpan(0), (start - 5 * hour).ToFileTimeUtc());
            BitConverter.TryWriteBytes(info.AsSpan(32), (-5 * hour).Ticks);
            Check("and the same for a clock that was set back", UsbipDriverInstaller.StartThen(info) == start, $"{UsbipDriverInstaller.StartThen(info):u}");

            int status = NtQuerySystemInformation(3, info, info.Length, out int got);
            var now = DateTime.UtcNow - TimeSpan.FromMilliseconds(Environment.TickCount64);
            var bias = TimeSpan.FromTicks(BitConverter.ToInt64(info, 32));
            var then = UsbipDriverInstaller.StartThen(info);
            Check("Windows gives the structure, and its two starts lie apart by the changes of the clock",
                  status == 0 && got == 48 && Math.Abs((now - then - bias).TotalSeconds) < 5,
                  $"status 0x{status:X8}, {got} bytes, start {now:u} now and {then:u} then, changes {bias.TotalMilliseconds:F0} ms");
        }

        Console.WriteLine("\n-- The driver's saved devices --");
        {
            int Count(string s) => VhciClient.CountStrings(Encoding.Unicode.GetBytes(s));
            Check("an empty list has none", Count("") == 0 && Count("\0") == 0 && Count("\0\0") == 0);
            Check("each string is one device", Count("host,3240,1-1\0\0") == 1 && Count("host,3240,1-1\0host,3240,1-2\0\0") == 2);
        }

        Console.WriteLine("\n-- The note for this Windows session --");
        {
            string? Note(params (string Name, string Text)[] values) => UsbipDriverInstaller.NoteIn(
                name => { foreach (var v in values) if (v.Name == name) return v.Text; return null; },
                Array.ConvertAll(values, v => v.Name));
            Check("a removal's note counts as use", Note(("Carried", "used")) == "used");
            Check("so does a failed update's", Note(("MoveFailed", "timed out")) == "timed out");
            Check("the older package's version alone does not", Note(("MovedFrom", "1.2.3.4")) == null);
            Check("a key with nothing this release knows does", Note() != null && Note(("Other", "x")) != null);
        }

        Console.WriteLine("\n-- The programs that hold a device open --");
        {
            string device = @"\\.\NUL";
            VhciClient.HandleLook Look() => VhciClient.LookForHolders(new[] { device }, 20_000);
            string? Holders() => Look().HeldBy;
            string self = Environment.ProcessPath!;
            Process Holder(params string[] how) => Process.Start(new ProcessStartInfo(self, new[] { "--hold", device }.Concat(how))
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardInput = true,
            })!;
            using var child = Holder();
            string? ready = child.StandardOutput.ReadLine();
            string named = $"{child.ProcessName} (process {child.Id})";
            var sw = Stopwatch.StartNew();
            string? held = Holders();
            sw.Stop();
            Check("a program with a handle is named with its process", ready == "holding" && held != null && held.Contains(named), $"{named} in {sw.ElapsedMilliseconds} ms");
            child.StandardInput.Close();
            child.WaitForExit(10_000);
            Check("and no longer once it let go", Holders() is var after && (after == null || !after.Contains(named)));

            // A file on another PC whose read is pending, as Windows' WebDAV
            // service keeps two of while it runs. Windows tells the kind of
            // such a file's device only after the read.
            using var busy = Holder("busy");
            ready = busy.StandardOutput.ReadLine();
            named = $"{busy.ProcessName} (process {busy.Id})";
            sw.Restart();
            var beside = Look();
            Check("a program that also reads from another PC is named without a wait for that read",
                  ready == "holding" && beside.HeldBy != null && beside.HeldBy.Contains(named) && sw.ElapsedMilliseconds < 20_000, $"{ready}: {named} in {sw.ElapsedMilliseconds} ms");
            busy.StandardInput.Close();
            busy.WaitForExit(10_000);
            Check("a device that is not there names no program and counts as held",
                  VhciClient.LookForHolders(new[] { @"\\.\HidMaestroNoSuchDevice" }, 20_000).HeldBy is { } unknown && !unknown.Contains("process"));

            // A program that gives nobody a right to it, as a service's
            // gives an administrator none to its handles. SeDebugPrivilege,
            // which an elevated program has, reads it all the same.
            using var locked = Holder("locked");
            ready = locked.StandardOutput.ReadLine();
            named = $"{locked.ProcessName} (process {locked.Id})";
            bool elevated = Environment.IsPrivilegedProcess;
            // The runtime switches the privilege on in the process's token
            // once, when a program first asks it for another process's name.
            // Off, this program cannot open the other, and the look has to
            // take the privilege itself.
            bool off = DebugPrivilegeOff();
            IntPtr own = OpenProcess(0x40 /* PROCESS_DUP_HANDLE */, false, locked.Id);
            int refusal = own == IntPtr.Zero ? Marshal.GetLastWin32Error() : 0;
            if (own != IntPtr.Zero) CloseHandle(own);
            var look = Look();
            Check("this program has no right to the handles of one that gives nobody any", off && refusal == 5, $"privilege off: {off}, OpenProcess: {refusal}");
            Check(elevated ? "a program this one has no right to is named too" : "a program this one has no right to is reported as not read, and as not protected (not elevated)",
                  ready == "holding" && (elevated
                      ? look.HeldBy != null && look.HeldBy.Contains(named) && !look.Guarded.Contains(locked.Id)
                      : (look.HeldBy == null || !look.HeldBy.Contains(named)) && look.Guarded.Contains(locked.Id)) && !look.Protected.Contains(locked.Id),
                  $"{ready}: {named}");
            own = OpenProcess(0x40, false, locked.Id);
            refusal = own == IntPtr.Zero ? Marshal.GetLastWin32Error() : 0;
            if (own != IntPtr.Zero) CloseHandle(own);
            Check("and has none after the look, whose privilege was its own thread's alone", refusal == 5, $"OpenProcess: {refusal}");
            if (elevated)
                Check("Windows' own protected processes are told from the rest", look.Protected.Any(pid => VhciClient.Named(pid).StartsWith("csrss ")) && !look.Guarded.Any(pid => VhciClient.Named(pid).StartsWith("LsaIso ")));
            Console.WriteLine($"  [NOTE] not read on this PC{(elevated ? "" : ", without the privilege")}: {look.Protected.Count} protected ({string.Join(", ", look.Protected.Select(VhciClient.Named))}), " +
                $"{look.Guarded.Count} other{(elevated ? $" ({string.Join(", ", look.Guarded.Select(VhciClient.Named))})" : "")}");
            locked.StandardInput.Close();
            locked.WaitForExit(10_000);
        }
    }

    /// <summary>The other program of the check above: holds the device until
    /// its input closes. A "locked" one first takes every right to it from
    /// everyone, with an empty DACL on its process. A "busy" one also waits
    /// for a byte from a pipe that it opened as another PC's.</summary>
    static int Hold(string device, string how)
    {
        if (how == "busy")
        {
            string name = $"hm-bundle-check-{Environment.ProcessId}";
            var server = new System.IO.Pipes.NamedPipeServerStream(name);
            IntPtr far = CreateFileW($@"\\localhost\pipe\{name}", 0x80000000, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
            if (far == new IntPtr(-1)) { Console.WriteLine($"no pipe through the network: error {Marshal.GetLastWin32Error()}"); return 1; }
            server.WaitForConnection();
            using var asked = new System.Threading.ManualResetEventSlim();
            new System.Threading.Thread(() => { asked.Set(); ReadFile(far, new byte[1], 1, out _, IntPtr.Zero); }) { IsBackground = true }.Start();
            asked.Wait();
            System.Threading.Thread.Sleep(200);
        }
        if (how == "locked")
        {
            // SECURITY_DESCRIPTOR_RELATIVE: revision 1, SE_SELF_RELATIVE and
            // SE_DACL_PRESENT, and an ACL of revision 2 with no entry.
            var nobody = new byte[28];
            nobody[0] = 1;
            nobody[2] = 0x04;
            nobody[3] = 0x80;
            nobody[16] = 20;
            nobody[20] = 2;
            nobody[22] = 8;
            if (!SetKernelObjectSecurity(new IntPtr(-1), 4 /* DACL_SECURITY_INFORMATION */, nobody)) { Console.WriteLine($"not locked: error {Marshal.GetLastWin32Error()}"); return 1; }
        }
        IntPtr h = CreateFileW(device, 0xC0000000, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
        Console.WriteLine(h == new IntPtr(-1) ? $"error {Marshal.GetLastWin32Error()}" : "holding");
        Console.In.ReadToEnd();
        return 0;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool ReadFile(IntPtr file, byte[] buffer, int length, out int read, IntPtr overlapped);

    [DllImport("advapi32.dll", SetLastError = true)]
    static extern bool SetKernelObjectSecurity(IntPtr handle, uint info, byte[] descriptor);

    /// <summary>Switches SeDebugPrivilege off in this process's token. True
    /// also where the token does not have it.</summary>
    static bool DebugPrivilegeOff()
    {
        if (!OpenProcessToken(new IntPtr(-1), 0x20 /* TOKEN_ADJUST_PRIVILEGES */, out IntPtr token)) return false;
        try
        {
            // TOKEN_PRIVILEGES: a count of one, the LUID at 4, no attribute.
            var state = new byte[16];
            state[0] = 1;
            return LookupPrivilegeValueW(null, "SeDebugPrivilege", out long luid) && BitConverter.TryWriteBytes(state.AsSpan(4), luid)
                && AdjustTokenPrivileges(token, false, state, 0, IntPtr.Zero, IntPtr.Zero);
        }
        finally { CloseHandle(token); }
    }

    [DllImport("advapi32.dll", SetLastError = true)]
    static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool LookupPrivilegeValueW(string? system, string name, out long luid);

    [DllImport("advapi32.dll", SetLastError = true)]
    static extern bool AdjustTokenPrivileges(IntPtr token, bool disableAll, byte[] state, int length, IntPtr previous, IntPtr returned);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern IntPtr OpenProcess(uint access, bool inherit, int pid);

    [DllImport("kernel32.dll")]
    static extern bool CloseHandle(IntPtr handle);

    [DllImport("ntdll.dll")]
    static extern int NtQuerySystemInformation(int infoClass, byte[] info, int length, out int written);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr CreateFileW(string name, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);
}
