// The checks checked. A table of recorded lines answers as the game on a
// controller does (the forms of a 64-bit and a 32-bit game on both drivers,
// recorded 2026-12-28), and with one fault at a time in it. Without a fault
// every check passes. With one, the check that is there for it fails.

using System;
using System.Collections.Generic;
using System.Linq;
using HIDMaestro;

internal static class SelfTest
{
    /// <summary>A fault, and a part of the name of a check that has to fail
    /// for it.</summary>
    static readonly (string Fault, string Fails)[] Faults =
    {
        ("the force's own report has number 0", "every report names its effect"),
        ("the envelope has number 0", "every report names its effect"),
        ("a change without a start has number 0", "every report names its effect"),
        ("every effect is number 1", "every report names its effect"),
        ("Set Effect comes before the force's own report", "every report names its effect"),
        ("a start is lost", "the play runs to its end"),
        ("a report comes twice", "every report names its effect"),
        ("a number does not come back", "released effects give their numbers back"),
        ("Block Free of a number above 32 does nothing", "40 effects have the numbers"),
        ("the driver has 32 numbers", "40 effects have the numbers"),
        ("a full pool answers with number 0", "40 effects have the numbers"),
        ("the 41st effect is made", "40 effects have the numbers"),
        ("a published pool is not kept to", "a published pool of 16"),
        ("the RAM size is 65535", "a published pool of 16"),
        ("a reset does nothing", "a reset frees every number"),
        ("the state after a reset is as published", "a reset frees every number"),
        ("a reset sends no state", "a reset frees every number"),
        ("the game never learns that an effect has ended", "the game learns from the published state"),
        ("one effect's end ends every effect", "the game learns from the published state"),
        ("a pause does not show", "a pause, the actuators"),
        ("the two switches are swapped", "a pause, the actuators"),
        ("no state reaches the game", "a published state reaches the game"),
        ("a new controller has no pool", "a new controller has a pool"),
        ("a new controller has no power", "a new controller has a pool"),
        ("Y is listed before X", "the game finds the controller"),
        ("a force on the first axis points along Y", "arrives as direction 90 degrees"),
        ("no force feedback", "the game finds the controller"),
        ("ten effects are offered", "the game finds the controller"),
        ("one effect fails while the state is published", "60 effects come and go"),
        ("a killed game's numbers stay taken", "a game ended with five effects running"),
        ("a new game sends no reset", "a published pool of 16"),
        ("a closing game leaves an effect", "a game that closes stops and frees"),
        ("device commands are swapped", "each of the other device commands"),
        ("the second axis of a spring is missing", "the play runs to its end"),
        ("a report nobody asked for comes at the end", "no report came that no call explains"),
        ("the gain comes three times", "every report names its effect"),
        ("the friction effect is refused", "all 11 types"),
        ("the game crashes", "the play runs to its end"),
        ("the game does not answer", "the play runs to its end"),
        ("the game is of the other width", "the play runs to its end"),
    };

    internal static void Run(Action<string, bool, string> check)
    {
        Console.WriteLine("\n-- The checks, on recorded lines --");
        foreach (int bits in new[] { 64, 32 })
        {
            var (passed, failed) = Play(bits, "");
            check($"without a fault every check of a {bits}-bit game passes", failed.Count == 0 && passed == Groups,
                failed.Count == 0 ? $"{passed} checks, {Groups} expected" : string.Join(" | ", failed));
        }
        foreach (var (form, what) in new[]
        {
            ("the gain comes before the stop after an acquire", "the order of the two reports after an acquire does not matter"),
            ("the gain comes after the first effect", "a gain that comes only after a new game's first effect is the acquire's"),
            ("the gain comes after the game has closed", "and so is one that comes when that game has closed the controller"),
            ("the gain comes twice", "a second gain after an acquire or a reset is DirectInput's own"),
        })
        {
            var (_, failed) = Play(64, form);
            check(what, failed.Count == 0, string.Join(" | ", failed));
        }
        foreach (var (fault, fails) in Faults)
        {
            var (_, failed) = Play(64, fault);
            check($"\"{fault}\" fails", failed.Any(f => f.Contains(fails, StringComparison.Ordinal)),
                failed.Count == 0 ? $"nothing failed, expected \"{fails}\"" : string.Join(" | ", failed.Select(f => f.Length > 200 ? f[..200] + "..." : f).Take(2)));
        }
    }

    /// <summary>The checks of the two plays without a fault: 17 groups on
    /// the joystick, 3 on the gamepad, and the last line of each.</summary>
    const int Groups = 17 + 3 + 2;

    static (int Passed, List<string> Failed) Play(int bits, string fault)
    {
        int passed = 0;
        var failed = new List<string>();
        void Note(string name, bool ok, string detail) { if (ok) passed++; else failed.Add($"{name}: {detail}"); }
        new Scenario(new Recorded(fault), "joystick", Note).Joystick(bits, Live.JoystickProduct);
        new Scenario(new Recorded(fault), "gamepad", Note).Gamepad(bits, Live.GamepadProduct);
        return (passed, failed);
    }

    /// <summary>The recorded game: what it answers and which reports it
    /// sends for each command.</summary>
    sealed class Recorded(string fault) : ITable
    {
        sealed class Effect { public int Number, Kind; public string Type = "", Envelope = ""; public string[] Axes = Array.Empty<string>(); }

        readonly List<string> _reports = new();
        readonly SortedDictionary<int, Effect> _numbers = new();
        readonly Dictionary<string, Effect> _effects = new();
        (int, PidLoadStatus, int) _load = (0, 0, 0x7FFF);
        int _cap = 40, _made;
        byte _stateNumber, _state = 0x12;
        // What the game's side of Windows has heard of it.
        readonly HashSet<int> _playing = new();
        int _flags;
        bool _fresh = true, _publishing, _killed, _gainOwed;

        bool Fault(string name) => fault == name;

        public string Start(int bits)
        {
            _fresh = true;
            _playing.Clear();
            _flags = 0;
            return $"ready {(Fault("the game is of the other width") ? 96 - bits : bits)}";
        }

        public List<string> Reports(Func<List<string>, bool> enough) => _reports.ToList();
        public List<string> Rest() => _reports.ToList();
        public void Take(int count) => _reports.RemoveRange(0, count);
        public (int Number, PidLoadStatus Status, int Ram) Load() => _load;
        public void PublishPool(ushort ram, byte effects) { if (!Fault("a published pool is not kept to")) _cap = effects; }
        public bool Until(Func<bool> there) => there();
        public void PublishState(byte number, PidStateFlags flags)
        {
            (_stateNumber, _state) = (number, (byte)flags);
            SendState();
        }

        /// <summary>The PID State report on its way to the game.</summary>
        void SendState()
        {
            if (Fault("no state reaches the game")) return;
            bool Has(PidStateFlags f) => (_state & (byte)f) != 0;
            bool safety = Has(PidStateFlags.SafetySwitch), over = Has(PidStateFlags.ActuatorOverrideSwitch);
            if (Fault("the two switches are swapped")) (safety, over) = (over, safety);
            _flags = (Has(PidStateFlags.DeviceIsPaused) && !Fault("a pause does not show") ? 0x4 : 0) | (Has(PidStateFlags.ActuatorsEnabled) ? 0x10 : 0x20)
                | (Has(PidStateFlags.ActuatorPower) ? 0x40 : 0x80) | (safety ? 0x100 : 0x200) | (over ? 0x400 : 0x800);
            if (Has(PidStateFlags.EffectPlaying)) _playing.Add(_stateNumber);
            else if (!Fault("the game never learns that an effect has ended")) _playing.Remove(_stateNumber);
            if (!Has(PidStateFlags.EffectPlaying) && _stateNumber != 0 && Fault("one effect's end ends every effect")) _playing.Clear();
        }
        public void Publishing(bool on) => _publishing = on;
        public void Kill() { _effects.Clear(); _killed = true; }
        public void Quit()
        {
            if (Fault("a report nobody asked for comes at the end")) _reports.Add("O1A:010300");
        }

        void Out(string report)
        {
            if (Fault("a start is lost") && report == "O1A:020101") return;
            _reports.Add(report);
            if (Fault("a report comes twice") && report == "O15:017017") _reports.Add(report);
        }

        void Reset(bool asked = false)
        {
            Out("O1C:04");
            if (Fault("a reset does nothing") || Fault("a killed game's numbers stay taken") && _killed) return;
            _numbers.Clear();
            _load = (0, 0, 0x7FFF);
            if (Fault("the state after a reset is as published")) return;
            (_stateNumber, _state) = (0, (byte)(_state & ~0x21 | 0x02));
            if (!asked || !Fault("a reset sends no state")) SendState();
        }

        void AfterAcquire(bool all)
        {
            Reset();
            bool gainFirst = Fault("the gain comes before the stop after an acquire");
            if (all && !gainFirst) Out("O1C:03");
            if (!all && (Fault("the gain comes after the first effect") || Fault("the gain comes after the game has closed"))) _gainOwed = true;
            else Gains();
            if (all && gainFirst) Out("O1C:03");
        }

        void Gains()
        {
            for (int i = Fault("the gain comes three times") ? 2 : 1; i > 0; i--) Out("O1D:FF");
            _gainOwed = Fault("the gain comes three times") || Fault("the gain comes twice");
        }

        void SendGain()
        {
            if (_gainOwed) Out("O1D:FF");
            _gainOwed = false;
        }

        static string Word(int v) => $"{v & 0xFF:X2}{(v >> 8) & 0xFF:X2}";

        int Seen(Effect e) => Fault("every effect is number 1") ? 1 : e.Number;

        void Parameters(Effect e, bool change)
        {
            int n = Fault("the force's own report has number 0") || change && Fault("a change without a start has number 0") ? 0 : Seen(e);
            int[] v = e.Type.Split(',').Select(int.Parse).ToArray();
            if (e.Kind == 1) Out($"O15:{n:X2}{Word(v[0])}");
            else if (e.Kind == 2) Out($"O16:{n:X2}{Word(v[0])}{Word(v[1])}");
            else if (e.Kind < 8) Out($"O14:{n:X2}{Word(v[0])}{Word(v[1])}{Word(v[2])}{Word(v[3] / 1000)}0000");
            else
                for (int a = 0; a * 6 < v.Length; a++)
                {
                    if (a == 1 && Fault("the second axis of a spring is missing")) break;
                    Out($"O13:{n:X2}{a:X2}{Word(v[a * 6])}{Word(v[a * 6 + 1])}{Word(v[a * 6 + 2])}{Word(v[a * 6 + 3])}{Word(v[a * 6 + 4])}{Word(v[a * 6 + 5])}");
                }
        }

        void EnvelopeOf(Effect e)
        {
            if (e.Envelope.Length == 0) return;
            int[] v = e.Envelope.Split(',').Select(int.Parse).ToArray();
            Out($"O12:{(Fault("the envelope has number 0") ? 0 : Seen(e)):X2}{Word(v[0])}{Word(v[2])}{Word(v[1] / 1000)}0000{Word(v[3] / 1000)}0000");
        }

        /// <summary>An effect on its way to the controller: a number asked
        /// for, then the reports. False when every number is taken.</summary>
        bool Download(Effect e)
        {
            if (_fresh && !Fault("a new game sends no reset")) AfterAcquire(all: false);
            _fresh = false;
            Out($"F11:{e.Kind:X2}0000");
            int cap = Fault("the driver has 32 numbers") ? Math.Min(_cap, 32) : _cap;
            int n = Enumerable.Range(1, cap).FirstOrDefault(i => !_numbers.ContainsKey(i));
            if (n == 0 && !Fault("the 41st effect is made"))
            {
                _load = (Fault("a full pool answers with number 0") ? 0 : cap + 1, PidLoadStatus.Full, 0);
                return false;
            }
            e.Number = n == 0 ? cap + 1 : n;
            _numbers[e.Number] = e;
            _load = (e.Number, PidLoadStatus.Success, 32767 / _cap * Math.Max(0, _cap - _numbers.Count));
            string set = $"O11:{Seen(e):X2}{e.Kind:X2}FFFF000000000000FFFF04" + (Fault("a force on the first axis points along Y") && e.Axes[0] == "first" ? "0000" : "FF1F") + "000000000000";
            if (Fault("Set Effect comes before the force's own report")) { Out(set); Parameters(e, false); return true; }
            Parameters(e, false);
            EnvelopeOf(e);
            Out(set);
            return true;
        }

        void Unload(Effect e)
        {
            if (e.Number == 0) return;
            Out($"O1A:{Seen(e):X2}0300");
            Out($"O1B:{Seen(e):X2}");
            if (!Fault("a number does not come back") && !(Fault("Block Free of a number above 32 does nothing") && e.Number > 32)) _numbers.Remove(e.Number);
            e.Number = 0;
        }

        public string Ask(string command)
        {
            string[] w = command.Split(' ');
            var a = w.Where(x => x.Contains('=')).ToDictionary(x => x[..x.IndexOf('=')], x => x[(x.IndexOf('=') + 1)..]);
            const string Ok = "0x00000000";
            if (Fault("the game crashes") && command.StartsWith("make b ")) throw new Stopped($"{command}: the game crashed, exit code 0xC0000005");
            if (Fault("the game does not answer") && command.StartsWith("start s1")) throw new Stopped($"{command}: no answer in 60 s");
            switch (w[0])
            {
                case "open":
                    SendState();
                    string axes = Fault("Y is listed before X") ? "Y*#1/0,X*#0/0" : "X*#0/0,Y*#1/0";
                    return Ok + $" name=\"HIDMaestro Ffb Trial\" force={(Fault("no force feedback") ? "no" : "yes")} axes={axes},Z#2,Rz#5,Rx#3,Ry#4 felt={(Fault("Y is listed before X") ? "Y,X" : "X,Y")}";
                case "effects": return Ok + $" count={(Fault("ten effects are offered") ? 10 : 11)} GUID_ConstantForce,GUID_RampForce";
                case "autocenter": _fresh = false; return Ok;
                case "acquire": if (!_fresh) AfterAcquire(all: true); return Ok;
                case "unacquire":
                    foreach (var e in _effects.Values.OrderBy(e => e.Number)) Unload(e);
                    Reset();
                    return Ok;
                case "state": return Ok + $" state=0x{(_numbers.Count == 0 ? 3 : _flags == 0 ? 2 : 0) | _flags:X8}";
                case "status": return Ok + $" status={(_playing.Contains(_effects[w[1]].Number) ? 1 : 0)}";
                case "feature" or "input": return Feature(w[1]);
                case "command":
                    if (w[1] == "1")
                    {
                        foreach (var e in _effects.Values.OrderBy(e => e.Number)) Unload(e);
                        Reset(asked: true);
                        Gains();
                    }
                    else
                    {
                        int c = w[1] switch { "4" => 5, "8" => 6, "16" => 1, _ => 2 };
                        Out($"O1C:{(Fault("device commands are swapped") ? c ^ 3 : c):X2}");
                    }
                    return Ok;
                case "make":
                    if (Fault("the friction effect is refused") && w[2] == "friction") return "0x80070057";
                    if (Fault("one effect fails while the state is published") && _publishing && ++_made == 30) return "0x80004005";
                    var made = new Effect
                    {
                        Kind = Array.IndexOf(new[] { "constant", "ramp", "square", "sine", "triangle", "sawup", "sawdown", "spring", "damper", "inertia", "friction" }, w[2]) + 1,
                        Type = a["type"], Axes = a["axes"].Split(','), Envelope = a.GetValueOrDefault("envelope", ""),
                    };
                    if (!Download(made)) return "0x80040201";
                    _effects[w[1]] = made;
                    return Ok;
                case "set":
                    var set = _effects[w[1]];
                    if (a.TryGetValue("type", out string? type)) { set.Type = type; Parameters(set, w[2].Contains("norestart")); }
                    if (a.TryGetValue("envelope", out string? envelope)) { set.Envelope = envelope; EnvelopeOf(set); }
                    return Ok;
                case "start":
                    if (_effects[w[1]].Number == 0) Download(_effects[w[1]]);
                    if (!Fault("the gain comes after the game has closed")) SendGain();
                    Out($"O1A:{Seen(_effects[w[1]]):X2}0101");
                    _playing.Add(_effects[w[1]].Number);
                    return Ok;
                case "stop": Out($"O1A:{Seen(_effects[w[1]]):X2}0300"); _playing.Remove(_effects[w[1]].Number); return Ok;
                case "drop": Unload(_effects[w[1]]); _effects.Remove(w[1]); return Ok + " left=0";
                case "close":
                    if (!Fault("the gain comes after the game has closed")) SendGain();
                    foreach (var e in _effects.Values.Where(e => e.Number > 0).Skip(Fault("a closing game leaves an effect") ? 1 : 0)) Unload(e);
                    _effects.Clear();
                    Reset();
                    SendGain();
                    return Ok;
            }
            throw new InvalidOperationException(command);
        }

        string Feature(string id)
        {
            const string Ok = "0x00000000";
            switch (id)
            {
                case "13":
                    if (Fault("a new controller has no pool") && _cap == 40) return "0x80070037 error 55";
                    return Fault("the RAM size is 65535") && _cap == 16 ? Ok + " 13-FF-FF-10-03 | 80: 65535, scaled -1 | 83: 16, scaled 16"
                        : Ok + $" 13-FF-7F-{_cap:X2}-03 | 80: 32767, scaled 32767 | 83: {_cap}, scaled {_cap}";
                case "12":
                    var (n, status, ram) = _load;
                    return Ok + $" 12-{n:X2}-{(status == 0 ? 3 : (int)status):X2}-{ram & 0xFF:X2}-{ram >> 8:X2} | 22: {n}, scaled {(n == 0 ? "refused 0xC0110005" : n)} | AC: {ram}, scaled {ram}";
                default: return Ok + $" 14-{_stateNumber:X2}-{(Fault("a new controller has no power") ? _state & ~0x10 : _state):X2}-00-00 | 22: {_stateNumber}, scaled {_stateNumber}";
            }
        }
    }
}
