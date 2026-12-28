using System;
using System.Collections.Generic;
using System.Diagnostics;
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
        public Func<int, (int Exit, string? Layout, int TookMs)> Update = _ => (0, UsbipDriverInstaller.Version, 300);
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
            Prepare: () => Asked.Add("package"),
            Update: () =>
            {
                Asked.Add("update");
                var (exit, layout, took) = Update(++Updates);
                Now += took;
                (_from, _next, Layout) = (Now + AnswersAfterMs, layout, AnswersAfterMs > 0 ? null : layout);
                return exit;
            },
            Layout: () => { if (Asked[^1] != "answer") Asked.Add("answer"); return Now >= _from ? _next : Layout; },
            Clock: () => Now, Sleep: ms => Now += ms);

        public string Order => string.Join(", ", Asked);
    }

    static (UsbipDriverInstaller.MoveResult? Result, string? Error) RunMove(Bench b, bool unfinished = false)
    {
        try { return (UsbipDriverInstaller.Move(b.Steps(), unfinished), null); }
        catch (InvalidOperationException e) { return (null, e.Message); }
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
            Check("the checks come first, and once more right before the update", b.Order == "use, holders, package, use, holders, update, answer", b.Order);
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
            string? Holders() => VhciClient.HoldersOf(new[] { device }, 20_000);
            string self = Environment.ProcessPath!;
            using var child = Process.Start(new ProcessStartInfo(self, new[] { "--hold", device })
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardInput = true,
            })!;
            string? ready = child.StandardOutput.ReadLine();
            string named = $"{child.ProcessName} (process {child.Id})";
            var sw = Stopwatch.StartNew();
            string? held = Holders();
            sw.Stop();
            Check("a program with a handle is named with its process", ready == "holding" && held != null && held.Contains(named), $"{named} in {sw.ElapsedMilliseconds} ms");
            child.StandardInput.Close();
            child.WaitForExit(10_000);
            Check("and no longer once it let go", Holders() is var after && (after == null || !after.Contains(named)));
            Check("a device that is not there names no program and counts as held",
                  VhciClient.HoldersOf(new[] { @"\\.\HidMaestroNoSuchDevice" }, 20_000) is { } unknown && !unknown.Contains("process"));
        }
    }

    /// <summary>The other program of the check above: holds the device until
    /// its input closes.</summary>
    static int Hold(string device)
    {
        IntPtr h = CreateFileW(device, 0xC0000000, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
        Console.WriteLine(h == new IntPtr(-1) ? $"error {Marshal.GetLastWin32Error()}" : "holding");
        Console.In.ReadToEnd();
        return 0;
    }

    [DllImport("ntdll.dll")]
    static extern int NtQuerySystemInformation(int infoClass, byte[] info, int length, out int written);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr CreateFileW(string name, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);
}
