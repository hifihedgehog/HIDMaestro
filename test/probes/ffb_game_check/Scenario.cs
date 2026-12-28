// What a game does and what has to come back. This file reads no device: it
// talks to a table, which is the real game on a real controller (Live.cs) or
// the recorded lines of one, with or without a fault in them (SelfTest.cs).
// Both go through the same checks.

using System;
using System.Collections.Generic;
using System.Linq;
using HIDMaestro;

/// <summary>One controller and the game that plays on it.</summary>
internal interface ITable
{
    /// <summary>Starts the game and returns its first line, "ready 64".</summary>
    string Start(int bits);
    /// <summary>One command and its answer. Throws <see cref="Stopped"/> when
    /// the game crashes or does not answer.</summary>
    string Ask(string command);
    /// <summary>The reports that arrived and have not been taken, waited for
    /// until <paramref name="enough"/> holds. Returns what there is once no
    /// more can be expected.</summary>
    List<string> Reports(Func<List<string>, bool> enough);
    void Take(int count);
    /// <summary>What is left a moment after the last call.</summary>
    List<string> Rest();
    /// <summary>Asks until the answer is there. A state the program publishes
    /// reaches the game in a report of its own, some time after the call.
    /// False when it does not come.</summary>
    bool Until(Func<bool> there);
    /// <summary>The Block Load report as the program sees it.</summary>
    (int Number, PidLoadStatus Status, int Ram) Load();
    void PublishPool(ushort ram, byte effects);
    void PublishState(byte number, PidStateFlags flags);
    /// <summary>A thread that publishes the state without a pause.</summary>
    void Publishing(bool on);
    void Kill();
    void Quit();
}

/// <summary>The game is gone or silent, or a report never came. Nothing
/// after it can be checked on this controller.</summary>
internal sealed class Stopped(string why) : Exception(why);

internal sealed class Scenario(ITable table, string label, Action<string, bool, string> check)
{
    // DirectInput sends these from more than one thread after an acquire, so
    // their order means nothing (HID PID 1.0, 5.13: Device Control 3 stops
    // every effect, and Device Gain).
    const string StopAll = "O1C:03", Gain = "O1D:FF", Reset = "O1C:04";
    const string Ok = "0x00000000", Full = "0x80040201";   // DIERR_DEVICEFULL
    const PidStateFlags Ready = PidStateFlags.ActuatorsEnabled | PidStateFlags.ActuatorPower, Playing = PidStateFlags.EffectPlaying;

    readonly List<string> _problems = new();
    readonly SortedSet<int> _held = new();
    // What DirectInput may still send for an acquire or a reset. It sends the
    // gain once, and at times twice while the controller sends states. On a
    // busy machine its thread does so some effects later, or when the game has
    // closed the controller already.
    readonly List<string> _owed = new();
    int _cap = 40;
    const int Ram = 32767;
    string _group = "";

    // ── The two plays ────────────────────────────────────────────────────

    /// <summary>Everything on a joystick, with a game of
    /// <paramref name="bits"/> and then one of the other width.</summary>
    public void Joystick(int bits, string product) => Run(() =>
    {
        Group("the game finds the controller, its 11 effects and its axes, X first", () =>
        {
            Begin(bits, product);
            string effects = Answer("effects", Ok);
            if (!effects.Contains(" count=11 ")) Problem($"effects: {effects}");
            Answer("autocenter 0", Ok);
            AcquireAgain();
        });
        Group("a new controller has a pool of 40, 32767 RAM, and a state with power on and actuators enabled", () =>
        {
            Exact("feature 13", Ok + " 13-FF-7F-28-03 | 80: 32767, scaled 32767 | 83: 40, scaled 40");
            Begins("feature 12", Ok + " 12-00-03-FF-7F ");
            Begins("input 14", Ok + " 14-00-12-00");
        });
        Group("a published state reaches the game", () =>
        {
            // Windows starts to read the controller for the game on a thread
            // of its own, some time after the acquire.
            string want = State(Ready, held: false), answer = "";
            if (!table.Until(() => { table.PublishState(0, Ready); return (answer = Ask("state")) == want; })) throw new Stopped($"state: {answer}, expected {want}");
        });
        Group("every report names its effect, and a change without a start does too", () =>
        {
            Make("a", "constant", "5000");
            Start(1, "a");
            Send("set a type type=6000", $"O15:01{Word(6000)}");
            Send("set a type+norestart type=-3000", $"O15:01{Word(-3000)}");
            Make("b", "constant", "3000");
            Start(2, "b");
            Send("set a type+norestart type=1000", $"O15:01{Word(1000)}");
            Send("set b type+norestart type=2000", $"O15:02{Word(2000)}");
            Make("s1", "spring", "0,8000,8000,10000,10000,0");
            Start(3, "s1");
            Make("s2", "spring", "100,4000,4000,10000,10000,0");
            Start(4, "s2");
            Send("set s1 type+norestart type=0,7000,7000,10000,10000,0", "O13:03" + Condition(0, 7000));
            Send("set s2 type+norestart type=100,3000,3000,10000,10000,0", "O13:04" + Condition(100, 3000));
            Take(5);
            Send("make w sine axes=@X dir=c:0 type=4000,0,0,50000 envelope=0,200000,0,100000",
                "F11:040000", "O14:05A00F0000000032000000", "O12:0500000000C800000064000000", Effect(5, 4));
            Loaded(5);
            Start(5, "w");
            Send("set w envelope+norestart envelope=0,300000,0,100000", "O12:05000000002C01000064000000");
            Sees("state", State(Ready, held: true));
            Begins("feature 12", $"{Ok} 12-05-01-{Left(5) & 0xFF:X2}-{Left(5) >> 8:X2} | 22: 5, scaled 5 | AC: {Left(5)}, scaled {Left(5)}");
            Send("stop a", "O1A:010300");
        });
        Group("the game learns from the published state which of its effects has ended", () =>
        {
            table.PublishState(2, Ready | Playing);
            table.PublishState(3, Ready | Playing);
            Exact("status b", Ok + " status=1");
            table.PublishState(2, Ready);
            Sees("status b", Ok + " status=0");
            Exact("status s1", Ok + " status=1");
            table.PublishState(3, Ready);
            Sees("status s1", Ok + " status=0");
            Exact("status w", Ok + " status=1");
            Start(2, "b");
            Exact("status b", Ok + " status=1");
            table.PublishState(2, Ready);
            Sees("status b", Ok + " status=0");
        });
        Group("a pause, the actuators, the power and both switches show in the game's state", () =>
        {
            foreach (var flags in new[] { Ready | PidStateFlags.DeviceIsPaused, PidStateFlags.SafetySwitch, PidStateFlags.ActuatorOverrideSwitch, Ready })
            {
                table.PublishState(0, flags);
                Sees("state", State(flags, held: true));
            }
        });
        Group("released effects give their numbers back, and the next one is number 1", () =>
        {
            foreach (var (n, name) in new[] { (1, "a"), (2, "b"), (3, "s1"), (4, "s2"), (5, "w") }) Drop(n, name);
            Make("c", "constant", "1234");
            Start(1, "c");
            Drop(1, "c");
        });
        Group("a force on X, on the first axis listed, or on two axes pointing along the first arrives as direction 90 degrees", () =>
        {
            int i = 0;
            foreach (string way in new[] { "axes=X dir=c:0", "axes=first dir=c:0", "axes=first,second dir=c:5000,0", "axes=@X,@Y dir=c:5000,0", "axes=@X,@Y dir=p:9000,0" })
            {
                Make($"x{++i}", "constant", "5000", way);
                Start(1, $"x{i}");
                Drop(1, $"x{i}");
            }
        });
        Group("a spring on two axes sends a condition for each", () =>
        {
            Take(1);
            Send("make two spring axes=@X,@Y dir=c:0,0 type=100,8000,8000,10000,10000,0,200,4000,4000,10000,10000,0",
                "F11:080000", "O13:01" + Condition(100, 8000), "O13:01" + Condition(200, 4000, axis: 1), Effect(1, 8));
            Drop(1, "two");
        });
        Group("40 effects have the numbers 1 to 40, the 41st is refused with DIERR_DEVICEFULL, and a freed number comes back", () =>
        {
            Fill(40);
            Send("set f40 type+norestart type=9999", "O15:28" + Word(9999));
            // One of the first 32 numbers, then one past them.
            foreach (int n in new[] { 3, 35 })
            {
                Drop(n, $"f{n}");
                Make($"g{n}", "constant", "777");
                if (!_held.Contains(n)) Problem($"the freed number {n} was not the next one");
            }
            foreach (int n in _held.ToArray()) Drop(n, n is 3 or 35 ? $"g{n}" : $"f{n}");
        });
        Group("a reset frees every number and the state says so, and an effect loads itself again", () =>
        {
            Make("r", "constant", "5000");
            Start(1, "r");
            table.PublishState(1, PidStateFlags.ActuatorPower | Playing);
            Sees("state", State(PidStateFlags.ActuatorPower, held: true));
            Send("command 1", "O1A:010300", "O1B:01", Reset);
            _owed.AddRange(new[] { Gain, Gain });
            _held.Clear();
            // Nobody published this one: the controller sent it.
            Sees("state", State(Ready, held: false));
            Begins("input 14", Ok + " 14-00-12-00");
            Take(1);
            Send("start r", "F11:010000", "O15:01" + Word(5000), Effect(1, 1), "O1A:010101");
            Loaded(1);
            Make("q", "constant", "4000");
            Start(2, "q");
        });
        Group("each of the other device commands arrives as itself", () =>
        {
            Send("command 4", "O1C:05");
            Send("command 8", "O1C:06");
            Send("command 16", "O1C:01");
            Send("command 32", "O1C:02");
        });
        Group("a game that lets the controller go and takes it back plays under number 1", () =>
        {
            Send("unacquire", "O1A:010300", "O1B:01", "O1A:020300", "O1B:02", Reset);
            _held.Clear();
            AcquireAgain();
            Take(1);
            Send("start q", "F11:010000", "O15:01" + Word(4000), Effect(1, 1), "O1A:010101");
            Loaded(1);
        });
        Group("a game that closes stops and frees what it holds, then resets", Close);

        Group("a published pool of 16 holds 16, and the 17th is refused with DIERR_DEVICEFULL", () =>
        {
            // More RAM than a game reads, which the report has as 32767.
            table.PublishPool(0xFFFF, 16);
            _cap = 16;
            Begin(bits, product);
            Acquire();
            Begins("feature 13", Ok + " 13-FF-7F-10-03 | 80: 32767, scaled 32767 | 83: 16, scaled 16");
            Fill(16, first: true);
            Close();
        });
        Group("60 effects come and go as number 1 while the program publishes its state without a pause", () =>
        {
            Begin(bits, product);
            Acquire();
            table.Publishing(true);
            try
            {
                for (int i = 1; i <= 60; i++)
                {
                    Make($"c{i}", "constant", $"{i}", first: i == 1);
                    Start(1, $"c{i}");
                    Drop(1, $"c{i}");
                }
            }
            finally { table.Publishing(false); }
        });
        Group($"a game ended with five effects running leaves the next one, of {96 - bits} bits, number 1", () =>
        {
            for (int i = 1; i <= 5; i++)
            {
                Make($"k{i}", "constant", $"{100 * i}");
                Start(i, $"k{i}");
            }
            table.Kill();
            _held.Clear();
            Begin(96 - bits, product);
            Acquire();
            Make("n", "constant", "5000", first: true);
            Start(1, "n");
            Close();
        });
    });

    /// <summary>Every type of effect on a gamepad's collection.</summary>
    public void Gamepad(int bits, string product) => Run(() =>
    {
        Group("the game finds a gamepad with force feedback, X first", () =>
        {
            Begin(bits, product);
            Answer("autocenter 0", Ok);
            AcquireAgain();
        });
        Group("all 11 types of effect play on it", () =>
        {
            foreach (string kind in Types)
            {
                Make(kind, kind, Defaults(kind));
                Start(1, kind);
                Send($"stop {kind}", "O1A:010300");
                Drop(1, kind);
            }
        });
        Group("a game that closes resets the gamepad", Close);
    });

    // ── The game's calls ─────────────────────────────────────────────────

    static readonly string[] Types = { "constant", "ramp", "square", "sine", "triangle", "sawup", "sawdown", "spring", "damper", "inertia", "friction" };

    static string Defaults(string kind) => Array.IndexOf(Types, kind) switch
    {
        0 => "5000",
        1 => "1000,6000",
        < 7 => "4000,0,0,50000",
        _ => "0,8000,8000,10000,10000,0",
    };

    void Begin(int bits, string product)
    {
        string ready = table.Start(bits);
        if (ready != $"ready {bits}") throw new Stopped($"the {bits}-bit game began with \"{ready}\"");
        string open = Answer($"open {product}", Ok);
        if (!open.Contains(" force=yes ")) Problem($"no force feedback: {open}");
        if (!open.Contains(" axes=X*#0/0,Y*#1/0,") || !open.EndsWith(" felt=X,Y")) Problem($"X and Y are not the first two axes, both with a motor: {open}");
    }

    /// <summary>A new game's acquire, whose reports come with its first
    /// effect.</summary>
    void Acquire()
    {
        Answer("acquire", Ok);
        _owed.AddRange(new[] { Reset, Gain, Gain });
    }

    /// <summary>The acquire of a game that has set a property of the
    /// controller before, whose reports come at once.</summary>
    void AcquireAgain()
    {
        // A gain has to come, and one still owed from before may be it.
        int before = _owed.RemoveAll(r => r == Gain);
        Answer("acquire", Ok);
        Expect("acquire", new[] { Reset, StopAll, Gain }, anyOrder: true);
        _owed.AddRange(Enumerable.Repeat(Gain, before + 1));
    }

    void Fill(int cap, bool first = false)
    {
        for (int i = 1; i <= cap; i++) Make($"f{i}", "constant", $"{100 * i}", first: first && i == 1);
        if (!_held.SequenceEqual(Enumerable.Range(1, cap))) Problem($"the numbers held are {string.Join(",", _held)}");
        string refused = Ask($"make f{cap + 1} constant axes=@X dir=c:0 type=100");
        if (refused != Full) Problem($"effect {cap + 1}: {refused}, expected {Full}");
        Expect($"make f{cap + 1}", new[] { "F11:010000" });
        var load = table.Load();
        if (load != (cap + 1, PidLoadStatus.Full, 0)) Problem($"effect {cap + 1}: Block Load has {load}, expected ({cap + 1}, Full, 0)");
    }

    /// <summary>An effect made, which has to get the lowest free number and
    /// name it in each of its reports.</summary>
    void Make(string name, string kind, string type, string way = "axes=@X dir=c:0", bool first = false)
    {
        int n = Enumerable.Range(1, _cap).First(i => !_held.Contains(i)), t = Array.IndexOf(Types, kind) + 1;
        int[] v = type.Split(',').Select(int.Parse).ToArray();
        string parameters = t switch
        {
            1 => $"O15:{n:X2}{Word(v[0])}",
            2 => $"O16:{n:X2}{Word(v[0])}{Word(v[1])}",
            < 8 => $"O14:{n:X2}{Word(v[0])}{Word(v[1])}{Word(v[2])}{Word(v[3] / 1000)}0000",
            _ => $"O13:{n:X2}{Condition(v[0], v[1])}",
        };
        Take(n);
        string command = $"make {name} {kind} {way} type={type}";
        Answer(command, Ok);
        Expect(command, new[] { $"F11:{t:X2}0000", parameters, Effect(n, t) }, first: first);
        Loaded(n);
    }

    void Start(int n, string name) => Send($"start {name}", $"O1A:{n:X2}0101");

    void Drop(int n, string name)
    {
        Send($"drop {name}", $"O1A:{n:X2}0300", $"O1B:{n:X2}");
        _held.Remove(n);
    }

    void Take(int n) => _held.Add(n);

    void Close()
    {
        Answer("close", Ok);
        // Windows takes the effects in an order of its own.
        var got = table.Reports(l => Own(l).Contains(Reset));
        int at = Enumerable.Range(0, got.Count).FirstOrDefault(i => Own(got.Take(i + 1)).Contains(Reset), -1);
        if (at < 0) throw new Stopped($"close: no Device Reset among {Show(got)}");
        var before = Own(got.Take(at), settle: true);
        foreach (int n in _held)
            if (before.IndexOf($"O1A:{n:X2}0300") is var stop && before.IndexOf($"O1B:{n:X2}") is var free && !(stop >= 0 && free > stop))
                Problem($"close: effect {n} was not stopped and then freed");
        if (before.Count != 2 * _held.Count) Problem($"close: {before.Count} reports before the reset for {_held.Count} effects: {Show(before)}");
        table.Take(at + 1);
        _held.Clear();
        table.Quit();
    }

    // ── One call, its answer and its reports ─────────────────────────────

    string Ask(string command) => table.Ask(command);

    string Answer(string command, string begins)
    {
        string answer = Ask(command);
        if (!answer.StartsWith(begins, StringComparison.Ordinal)) Problem($"{command}: {answer}, expected {begins}");
        return answer;
    }

    void Begins(string command, string begins) => Answer(command, begins);

    void Exact(string command, string want)
    {
        string answer = Ask(command);
        if (answer != want) Problem($"{command}: {answer}, expected {want}");
    }

    /// <summary>The answer once the state published before has reached the
    /// game.</summary>
    void Sees(string command, string want)
    {
        string answer = "";
        if (!table.Until(() => (answer = Ask(command)) == want)) throw new Stopped($"{command}: {answer}, expected {want}");
    }

    /// <summary>GetForceFeedbackState (dinput.h, DIGFFS_*): no effect held
    /// and so none that plays, then each flag of the device as on or
    /// off.</summary>
    static string State(PidStateFlags flags, bool held)
    {
        int state = held ? 0 : 0x3;
        if (flags.HasFlag(PidStateFlags.DeviceIsPaused)) state |= 0x4;
        state |= flags.HasFlag(PidStateFlags.ActuatorsEnabled) ? 0x10 : 0x20;
        state |= flags.HasFlag(PidStateFlags.ActuatorPower) ? 0x40 : 0x80;
        state |= flags.HasFlag(PidStateFlags.SafetySwitch) ? 0x100 : 0x200;
        state |= flags.HasFlag(PidStateFlags.ActuatorOverrideSwitch) ? 0x400 : 0x800;
        return $"{Ok} state=0x{state:X8}";
    }

    void Send(string command, params string[] want)
    {
        Answer(command, Ok);
        Expect(command, want);
    }

    /// <summary>The reports without those DirectInput may still send, each of
    /// them as often as it is owed. With <paramref name="settle"/> the ones
    /// that came are owed no more.</summary>
    List<string> Own(IEnumerable<string> reports, bool settle = false)
    {
        var owed = settle ? _owed : _owed.ToList();
        return reports.Where(r => !owed.Remove(r)).ToList();
    }

    /// <summary>The next reports are these. A game that has not played yet
    /// resets the controller ahead of its <paramref name="first"/> effect,
    /// which is where the numbers of a game that was killed come
    /// back.</summary>
    void Expect(string command, string[] want, bool anyOrder = false, bool first = false)
    {
        var got = table.Reports(l => Own(l).Count >= want.Length);
        int taken = 0;
        while (taken < got.Count && Own(got.Take(taken)).Count < want.Length) taken++;
        var mine = got.Take(taken).ToList();
        if (first && !mine.TakeWhile(r => !r.StartsWith("F11:", StringComparison.Ordinal)).Contains(Reset))
            Problem($"{command}: no Device Reset ahead of a new game's first effect: {Show(mine)}");
        var kept = Own(mine, settle: true).ToArray();
        bool same = anyOrder ? kept.OrderBy(r => r, StringComparer.Ordinal).SequenceEqual(want.OrderBy(r => r, StringComparer.Ordinal)) : kept.SequenceEqual(want);
        if (!same) Problem($"{command}: {Show(kept)}, expected {Show(want)}");
        if (kept.Length < want.Length) throw new Stopped($"{command}: {want.Length - kept.Length} of {want.Length} reports never came");
        table.Take(taken);
        // Whatever came beside them would be taken for the next call's.
        if (!same) table.Take(table.Rest().Count);
    }

    int Left(int held) => Ram / _cap * (_cap - held);

    void Loaded(int n)
    {
        var load = table.Load();
        var want = (n, PidLoadStatus.Success, Left(_held.Count));
        if (load != want) Problem($"effect {n}: Block Load has {load}, expected {want}");
    }

    // ── The reports' bytes ───────────────────────────────────────────────

    static string Word(int v) => $"{v & 0xFF:X2}{(v >> 8) & 0xFF:X2}";

    /// <summary>Set Effect: the number, the type, no end, no repeat, no
    /// sample period, no delay, full gain, no button, a direction of its own
    /// and 0x1FFF, 90 degrees, which is a force from the east.</summary>
    static string Effect(int n, int type) => $"O11:{n:X2}{type:X2}FFFF000000000000FFFF04FF1F000000000000";

    /// <summary>Set Condition past the number: the axis, the offset, the same
    /// strength to both sides, both saturations at 10000 and no dead band.</summary>
    static string Condition(int offset, int strength, int axis = 0) => $"{axis:X2}{Word(offset)}{Word(strength)}{Word(strength)}{Word(10000)}{Word(10000)}0000";

    static string Show(IEnumerable<string> reports)
    {
        string s = string.Join(" ", reports);
        return s.Length == 0 ? "(no report)" : s.Length > 240 ? s[..240] + "..." : s;
    }

    // ── Groups ───────────────────────────────────────────────────────────

    void Problem(string what) => _problems.Add(what);

    void Group(string name, Action body)
    {
        _group = name;
        _problems.Clear();
        try { body(); }
        finally
        {
            if (_problems.Count > 0)
                check($"{label}: {name}", false, string.Join("; ", _problems.Take(3)) + (_problems.Count > 3 ? $"; and {_problems.Count - 3} more" : ""));
        }
        if (_problems.Count == 0) check($"{label}: {name}", true, "");
    }

    void Run(Action play)
    {
        try
        {
            play();
            // A report nothing asked for.
            var rest = Own(table.Rest());
            check($"{label}: no report came that no call explains", rest.Count == 0, rest.Count == 0 ? "" : Show(rest));
        }
        catch (Stopped e) { check($"{label}: the play runs to its end", false, $"stopped in \"{_group}\": {e.Message}"); }
    }
}
