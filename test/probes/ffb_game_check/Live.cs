// The game on a controller of the library's.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using HIDMaestro;
using Microsoft.Win32;

internal static class Live
{
    // Two identities of this probe's own. DirectInput keeps what it learned
    // of an identity in the registry, so one that had another descriptor
    // before would not do.
    const ushort Vid = 0xBEEF, JoystickPid = 0xF1D0, GamepadPid = 0xF1D1;
    internal static readonly string JoystickProduct = $"{JoystickPid:X4}{Vid:X4}", GamepadProduct = $"{GamepadPid:X4}{Vid:X4}";

    internal static void Run(HMBackend backend, Action<string, bool, string> check)
    {
        // The game takes this process's mode over: a crash ends it with no
        // message box.
        SetErrorMode(SEM_FAILCRITICALERRORS | SEM_NOGPFAULTERRORBOX | SEM_NOOPENFILEERRORBOX);
        Forget();
        try
        {
            using var ctx = new HMContext();
            ctx.LoadDefaultProfiles();
            ctx.InstallDriver();
            foreach (int bits in new[] { 64, 32 })
            {
                Play(ctx, Profile(gamepad: false), backend, $"{bits}-bit game, joystick", check, s => s.Joystick(bits, JoystickProduct));
                Play(ctx, Profile(gamepad: true), backend, $"{bits}-bit game, gamepad", check, s => s.Gamepad(bits, GamepadProduct));
            }
            With(ctx, backend, "a plain reader", check, (pad, label) => Beside.Frames(pad, Vid, JoystickPid, label, check));
            With(ctx, backend, "a program that stands still", check, (pad, label) => Beside.Burst(pad, Vid, JoystickPid, label, check));
            With(ctx, backend, "Windows.Gaming.Input", check, (pad, label) => Beside.Wgi(pad, Vid, JoystickPid, label, Until, check));
        }
        finally
        {
            string[] left = Forget();
            check("nothing of this probe's two identities is left in DirectInput's part of the registry", left.Length == 0, string.Join(", ", left));
        }
    }

    // Liveness limits. A loaded machine stays far below them, and only a
    // game that hangs or a report that never comes reaches them.
    const int AnswerMs = 120_000, ReportMs = 60_000;

    static bool Until(Func<bool> there)
    {
        for (var clock = Stopwatch.StartNew(); !there(); Thread.Sleep(5))
            if (clock.ElapsedMilliseconds >= ReportMs) return false;
        return true;
    }

    static HMProfile Profile(bool gamepad)
    {
        var b = gamepad ? new HidDescriptorBuilder().Gamepad() : new HidDescriptorBuilder().Joystick();
        b.AddStick("Left", 16).AddStick("Right", 16).AddTrigger("Left", 16).AddTrigger("Right", 16).AddHat().AddButtons(11).AddPidFfbBlock();
        string name = gamepad ? "gamepad" : "joystick";
        return new HMProfileBuilder().Id($"ffb-game-{name}").Name($"FFB Game Check {name}").Vendor("HIDMaestro")
            .Vid(Vid).Pid(gamepad ? GamepadPid : JoystickPid).ProductString($"HIDMaestro FFB Game {name}").ManufacturerString("HIDMaestro")
            .Type(name).Connection("usb").FromDescriptorBuilder(b).Build();
    }

    static void Play(HMContext ctx, HMProfile profile, HMBackend backend, string label, Action<string, bool, string> check, Action<Scenario> play)
    {
        var clock = Stopwatch.StartNew();
        using var pad = ctx.CreateController(profile, profile.Id, backend);
        check($"{label}: the controller is on {backend}", pad.Backend == backend, pad.Backend == backend ? "" : $"{pad.Backend}");
        using var table = new Table(pad);
        try { play(new Scenario(table, label, check)); }
        catch (Exception e) when (e is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            check($"{label}: the play runs to its end", false, $"{e.GetType().Name}: {e.Message}");
        }
        Console.WriteLine($"  [NOTE] {label}: {clock.Elapsed.TotalSeconds:N1} s");
    }

    static void With(HMContext ctx, HMBackend backend, string label, Action<string, bool, string> check, Action<HMController, string> body)
    {
        var clock = Stopwatch.StartNew();
        var profile = Profile(gamepad: false);
        using (var pad = ctx.CreateController(profile, profile.Id, backend)) body(pad, label);
        Console.WriteLine($"  [NOTE] {label}: {clock.Elapsed.TotalSeconds:N1} s");
    }

    /// <summary>Removes what Windows wrote about the probe's two identities
    /// while the game played, and returns what would not go. No real device
    /// has them. The library takes back its own name for them when the
    /// controller goes.</summary>
    static string[] Forget()
    {
        const string Root = @"System\CurrentControlSet\Control\MediaProperties\PrivateProperties\";
        var left = new List<string>();
        foreach (var hive in new[] { Registry.CurrentUser, Registry.LocalMachine })
            foreach (string part in new[] { @"Joystick\OEM", "DirectInput" })
                foreach (ushort pid in new[] { JoystickPid, GamepadPid })
                {
                    string key = $@"{Root}{part}\VID_{Vid:X4}&PID_{pid:X4}";
                    try { hive.DeleteSubKeyTree(key, throwOnMissingSubKey: false); }
                    catch (Exception e) when (e is UnauthorizedAccessException or System.Security.SecurityException or IOException) { }
                    using var still = hive.OpenSubKey(key);
                    if (still != null) left.Add($@"{hive.Name}\{key}");
                }
        return left.ToArray();
    }

    const uint SEM_FAILCRITICALERRORS = 1, SEM_NOGPFAULTERRORBOX = 2, SEM_NOOPENFILEERRORBOX = 0x8000;
    [DllImport("kernel32.dll")]
    static extern uint SetErrorMode(uint mode);

    /// <summary>The game's process and the reports that arrive meanwhile.</summary>
    sealed class Table : ITable, IDisposable
    {
        readonly HMController _pad;
        readonly object _gate = new();
        readonly List<string> _reports = new();
        readonly GameJob _job = new();
        Process? _game;
        Thread? _publisher;
        bool _publish;

        public Table(HMController pad)
        {
            _pad = pad;
            pad.OutputReceived += (_, p) =>
            {
                string kind = p.Source == HMOutputSource.HidFeature ? "F" : p.Source == HMOutputSource.HidOutput ? "O" : $"{p.Source} ";
                lock (_gate)
                {
                    _reports.Add($"{kind}{p.ReportId:X2}:{Convert.ToHexString(p.Data.Span)}");
                    Monitor.PulseAll(_gate);
                }
            };
        }

        public string Start(int bits)
        {
            Kill();
            string exe = Path.Combine(AppContext.BaseDirectory, $"FfbGame-{(bits == 64 ? "x64" : "x86")}.exe");
            if (!File.Exists(exe)) throw new Stopped($"{exe} is not there. Building this probe builds it.");
            _game = Process.Start(new ProcessStartInfo(exe) { RedirectStandardInput = true, RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true })!;
            _job.Add(_game);
            return Line("its start");
        }

        public string Ask(string command)
        {
            if (_game == null) throw new Stopped($"{command}: there is no game");
            // A game that is gone shows in the read.
            try { _game.StandardInput.WriteLine(command); } catch (IOException) { }
            return Line(command);
        }

        string Line(string command)
        {
            var read = _game!.StandardOutput.ReadLineAsync();
            if (!read.Wait(AnswerMs)) { Kill(); throw new Stopped($"{command}: the game did not answer in {AnswerMs / 1000} s"); }
            if (read.Result is { } line) return line;
            string how = _game.WaitForExit(20_000) ? $"exit code 0x{_game.ExitCode:X8}" : "its output is closed and it still runs";
            Kill();
            throw new Stopped($"{command}: the game crashed, {how}");
        }

        public List<string> Reports(Func<List<string>, bool> enough)
        {
            var clock = Stopwatch.StartNew();
            lock (_gate)
            {
                while (!enough(_reports) && clock.ElapsedMilliseconds < ReportMs) Monitor.Wait(_gate, 100);
                return _reports.ToList();
            }
        }

        public List<string> Rest()
        {
            Thread.Sleep(250);
            lock (_gate) return _reports.ToList();
        }

        public bool Until(Func<bool> there) => Live.Until(there);

        public void Take(int count) { lock (_gate) _reports.RemoveRange(0, count); }

        public (int Number, PidLoadStatus Status, int Ram) Load()
        {
            var l = _pad.GetCurrentPidBlockLoad();
            return (l.EffectBlockIndex, l.LoadStatus, l.RAMPoolAvailable);
        }

        public void PublishPool(ushort ram, byte effects) => _pad.PublishPidPool(ram, effects, deviceManagedPool: true, sharedParameterBlocks: true);
        public void PublishState(byte number, PidStateFlags flags) => _pad.PublishPidState(number, flags);

        public void Publishing(bool on)
        {
            Volatile.Write(ref _publish, on);
            if (!on) { _publisher?.Join(); _publisher = null; return; }
            _publisher = new Thread(() =>
            {
                for (bool playing = false; Volatile.Read(ref _publish); playing = !playing)
                    _pad.PublishPidState(1, PidStateFlags.ActuatorsEnabled | PidStateFlags.ActuatorPower | (playing ? PidStateFlags.EffectPlaying : 0));
            }) { IsBackground = true, Name = "PublishPidState" };
            _publisher.Start();
        }

        public void Kill()
        {
            if (_game == null) return;
            try { if (!_game.HasExited) _game.Kill(); } catch (InvalidOperationException) { }
            _game.WaitForExit();
            _game.Dispose();
            _game = null;
        }

        public void Quit()
        {
            if (_game == null) return;
            try { _game.StandardInput.WriteLine("quit"); } catch (IOException) { }
            if (!_game.WaitForExit(AnswerMs)) { Kill(); throw new Stopped("the game did not end"); }
            int code = _game.ExitCode;
            Kill();
            if (code != 0) throw new Stopped($"the game ended with 0x{code:X8}");
        }

        public void Dispose()
        {
            Publishing(false);
            Kill();
            _job.Dispose();
        }
    }

    /// <summary>A job that ends the game with this process, however this
    /// process ends.</summary>
    sealed class GameJob : IDisposable
    {
        readonly IntPtr _job = CreateJobObjectW(IntPtr.Zero, null);

        public GameJob()
        {
            var limits = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
            limits.Basic.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
            if (_job == IntPtr.Zero || !SetInformationJobObject(_job, JobObjectExtendedLimitInformation, ref limits, Marshal.SizeOf(limits)))
                throw new System.ComponentModel.Win32Exception();
        }

        public void Add(Process game)
        {
            if (!AssignProcessToJobObject(_job, game.Handle)) throw new System.ComponentModel.Win32Exception();
        }

        public void Dispose() => CloseHandle(_job);

        const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x2000;
        const int JobObjectExtendedLimitInformation = 9;

        [StructLayout(LayoutKind.Sequential)]
        struct JOBOBJECT_BASIC_LIMIT_INFORMATION
        {
            public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
            public uint LimitFlags;
            public UIntPtr MinimumWorkingSetSize, MaximumWorkingSetSize;
            public uint ActiveProcessLimit;
            public UIntPtr Affinity;
            public uint PriorityClass, SchedulingClass;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
        {
            public JOBOBJECT_BASIC_LIMIT_INFORMATION Basic;
            public ulong ReadOperations, WriteOperations, OtherOperations, ReadBytes, WriteBytes, OtherBytes;
            public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
        }

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern IntPtr CreateJobObjectW(IntPtr security, string? name);
        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        static extern bool SetInformationJobObject(IntPtr job, int kind, ref JOBOBJECT_EXTENDED_LIMIT_INFORMATION limits, int size);
        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
        [DllImport("kernel32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        static extern bool CloseHandle(IntPtr handle);
    }
}
