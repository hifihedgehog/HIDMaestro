// L. A key or button held as a USB/IP connection drops (--drop-held).
//
// The SDK plugs a USB/IP device in again when its connection drops. Windows
// keeps a key or button down whose keyboard or mouse went away, and lifts it
// when a device reports it down and then up. The program's own release can
// come while the device is away or after its return, and has to lift it both
// times. A report that comes before Windows reads the device is lost, so
// after a drop the SDK holds a key or button back until then.
//
//   - F24 on a keyboard: let go while the keyboard is away, held until it is
//     back and let go then, and pressed while it is away.
//   - The first and the last on a keyboard without LEDs. Windows sends that
//     one nothing by which it could tell that it is read.
//   - Button five of a mouse, all three ways.
//
// The connection is closed under the device, as a failed network ends it, and
// the device's turn to be re-plugged is held until the test wants it back.
// Low-level hooks follow F24 and the button. F24, which nothing on Windows
// binds, goes on from there, and GetAsyncKeyState has to agree that it is up.
// The battery's screen guard keeps it from Windows' own key state, so the
// hook alone says that it is down. The button goes to no program. With
// --pass-button it goes on like the key. On 2026-12-27 on Windows 11 the
// button of a mouse that was gone read down in GetAsyncKeyState until
// another press and release, as a key does.
//
// Both modes need a desktop. In session 0, as over SSH, the probe runs them
// in the session of the user signed in at the console, through a task that
// starts once and has no window, and prints what they printed.
//
// --return-timing N  How soon after a connection's end Windows reads a
//                    keyboard, a mouse and a keyboard without LEDs again, N
//                    ends each. A report waits for the first read of the new
//                    import, and more follow it, each once the host has read
//                    again: two of the keys F13 to F24, no two pairs alike
//                    within 132, or a move of one count. The first pair at a
//                    low-level hook, which keeps the keys from every program,
//                    and the counts Raw Input adds up to, tell how many
//                    reports Windows lost. Times count from the first read.
//
// --return-timing 20, twice on the ARM64 Surface on 2026-12-27: the report on
// the first read reached Windows from 39 of 40 keyboards with LEDs, from all
// 40 without and from 1 of 40 mice. The LED report came 14 ms after the first
// read at most, and the first report of a mouse to arrive went out 12 ms
// after it at most.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security;
using System.Text;
using System.Threading;
using HIDMaestro;
using HIDMaestro.Internal.Usbip;

internal static class DropHeld
{
    const int VK_F13 = 0x7C, VK_F24 = 0x87, VK_XBUTTON2 = 0x06;

    /// <summary>The run's timeout scale, HIDMAESTRO_TIMEOUT_SCALE, at least 1.</summary>
    static readonly double Scale = Math.Max(1.0,
        double.TryParse(Environment.GetEnvironmentVariable("HIDMAESTRO_TIMEOUT_SCALE"),
            NumberStyles.Float, CultureInfo.InvariantCulture, out double scale) ? scale : 1.0);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_connection")]
    static extern ref UsbipServer.Connection? ConnectionOf(UsbipEmulatedDevice device);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_endedUnasked")]
    static extern ref bool HoldsBack(UsbipEmulatedDevice device);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_ackSeq")]
    static extern ref uint CarriedOf(UsbipEmulatedDevice device);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_lastFrameTicks")]
    static extern ref long LastFrameOf(HMController controller);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_inputSeqNo")]
    static extern ref uint WrittenOf(HMController controller);
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "ForgetPlugIns")]
    static extern void ForgetPlugIns(UsbipServer server, UsbipEmulatedDevice device);

    static double Ms(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;
    static string F1(double ms) => ms.ToString("F1", CultureInfo.InvariantCulture);

    static bool Wait(Func<bool> done, double ms)
    {
        var sw = Stopwatch.StartNew();
        while (!done())
        {
            if (sw.Elapsed.TotalMilliseconds > ms * Scale) return done();
            Thread.Sleep(1);
        }
        return true;
    }

    // ── L ────────────────────────────────────────────────────────────────

    internal static void Run(HMContext ctx, bool passButton, Action<string, bool, string> check)
    {
        Console.WriteLine("L. A key or button held as a USB/IP connection drops");
        var clock = Stopwatch.StartNew();
        var none = Array.Empty<HMKey>();
        using var button = new ButtonFollower(passButton);
        using var f24 = new KeyFollower(VK_F24);
        Bench.LetGo(VK_F24);
        foreach (var (what, key, profile) in new[]
        {
            ("a keyboard", "kbm-live-drop-keyboard", Custom(0xF0D4, "HIDMaestro Return Keyboard", "keyboard", new HidDescriptorBuilder().Keyboard())),
            ("a keyboard without LEDs", "kbm-live-drop-plain", Custom(0xF0D6, "HIDMaestro Return Plain Keyboard", "keyboard", new HidDescriptorBuilder().Keyboard(leds: false))),
            ("a mouse", "kbm-live-drop-mouse", ctx.GetProfile("logitech-g502-hero")!),
        })
        {
            using var c = ctx.CreateController(profile, key, HMBackend.Usbip);
            bool leds = what == "a keyboard";
            if (leds && !Wait(() => c.KeyboardLeds != null, 60_000)) { check("Windows reads the keyboard", false, "no LED report"); continue; }
            if (what == "a mouse")
                Parts(c, what, "button five", down => c.SubmitMouse(new HMMouseState { Buttons = down ? HMMouseButtons.Forward : HMMouseButtons.None }),
                      () => button.Down || Bench.IsDown(VK_XBUTTON2), true, check);
            else
                Parts(c, what, "F24", down => c.SubmitKeyboard(HMKeyModifiers.None, down ? new[] { HMKey.F24 } : none),
                      () => f24.Down || Bench.IsDown(VK_F24), leds, check);
            Bench.LetGo(VK_F24);
            if (passButton && Bench.IsDown(VK_XBUTTON2)) mouse_event(0x0100 /* XUP */, 0, 0, 2 /* XBUTTON2 */, 0);
        }
        Console.WriteLine($"  took {F1(clock.Elapsed.TotalSeconds)} s");
    }

    /// <summary>The drops of one device. <paramref name="press"/> presses
    /// and lets go of <paramref name="name"/>, and
    /// <paramref name="isDown"/> says whether Windows has it down.</summary>
    static void Parts(HMController c, string what, string name, Action<bool> press, Func<bool> isDown, bool after, Action<string, bool, string> check)
    {
        // A press before Windows reads a new device is lost, and one that
        // Windows has is no other press when it is sent again.
        bool Pressed() => Wait(() => { press(true); Thread.Sleep(20); return isDown(); }, 10_000);
        // Let go while the device is away.
        bool pressed = Pressed();
        double gone = Drop(c);
        press(false);
        Thread.Sleep(50);
        bool kept = isDown();
        long back = Return(c);
        bool up = Wait(() => !isDown(), 5000);
        double ms = Ms(Stopwatch.GetTimestamp() - back);
        check($"{what}: {name} let go while the device is away goes up once it is back", pressed && kept && up,
              $"down before the drop {pressed}, down with the device gone {kept} (gone {F1(gone)} ms after the drop), {(up ? $"up {F1(ms)} ms after the new import" : "still down 5 s after the new import")}");
        Lift(press, isDown);

        // Held until the device is back, and let go a second after that.
        if (after)
        {
            pressed = Pressed();
            Drop(c);
            Return(c);
            Thread.Sleep((int)(1000 * Scale));
            kept = isDown();
            press(false);
            back = Stopwatch.GetTimestamp();
            up = Wait(() => !isDown(), 2000);
            ms = Ms(Stopwatch.GetTimestamp() - back);
            check($"{what}: {name} held until the device is back goes up when it is let go", pressed && kept && up,
                  $"down before the drop {pressed}, down a second after the new import {kept}, {(up ? $"up {F1(ms)} ms after its release" : "still down 2 s after its release")}");
            Lift(press, isDown);
        }

        // Pressed while the device is away.
        Drop(c);
        bool idle = !isDown();
        press(true);
        back = Return(c);
        bool arrived = Wait(isDown, 5000);
        ms = Ms(Stopwatch.GetTimestamp() - back);
        press(false);
        up = Wait(() => !isDown(), 2000);
        check($"{what}: {name} pressed while the device is away goes down once it is back, and up when it is let go", idle && arrived && up,
              $"up before {idle}, {(arrived ? $"down {F1(ms)} ms after the new import" : "still up 5 s after the new import")}, {(up ? "then up" : "and still down 2 s after its release")}");
        Lift(press, isDown);
    }

    /// <summary>Press and let go again where a failed check left the key or
    /// button down.</summary>
    static void Lift(Action<bool> press, Func<bool> isDown)
    {
        if (!isDown()) return;
        press(true);
        Thread.Sleep(50);
        press(false);
        if (!Wait(() => !isDown(), 2000)) Console.WriteLine("  still down after another press and release");
    }

    /// <summary>Close the device's connection under it, wait until Windows no
    /// longer has the device, and keep it away until <see cref="Return"/>.
    /// Returns how long that took, in milliseconds.</summary>
    static double Drop(HMController c)
    {
        var device = c.UsbipHandle!.Device;
        if (!device.TakeReplugTurn()) throw new InvalidOperationException("the device is being taken off");
        long from = Stopwatch.GetTimestamp();
        ConnectionOf(device)!.Close();
        if (!Wait(() => Volatile.Read(ref ConnectionOf(device)) == null && !UsbRecords.Present(device.Descriptors.UsbInstanceId!), 30_000))
            throw new TimeoutException("the device was still there 30 s after its connection dropped");
        return Ms(Stopwatch.GetTimestamp() - from);
    }

    /// <summary>Let the SDK plug the device in again, and return the
    /// Stopwatch timestamp of the new import.</summary>
    static long Return(HMController c)
    {
        var device = c.UsbipHandle!.Device;
        device.EndReplugTurn();
        if (!Wait(() => Volatile.Read(ref ConnectionOf(device)) != null, 30_000))
            throw new TimeoutException("the device was not back 30 s after its connection dropped");
        return Stopwatch.GetTimestamp();
    }

    // ── From session 0 ───────────────────────────────────────────────────

    /// <summary>Run --drop-held in the session of the user signed in at the
    /// console and print its output. Returns its exit code, or 3 when nobody
    /// is signed in there or the session is locked.</summary>
    internal static int InUsersSession(string arguments)
    {
        uint session = WTSGetActiveConsoleSessionId();
        string name = Session(session, 5 /* WTSUserName */), user = Session(session, 7 /* WTSDomainName */) + "\\" + name;
        // WTSINFOEXW: Level, SessionId, SessionState, then SessionFlags, 0
        // while the session is locked.
        bool locked = true;
        if (name.Length > 0 && WTSQuerySessionInformationW(IntPtr.Zero, session, 25 /* WTSSessionInfoEx */, out IntPtr info, out int bytes))
        {
            locked = bytes < 20 || Marshal.ReadInt32(info, 16) == 0;
            WTSFreeMemory(info);
        }
        if (locked)
        {
            Console.WriteLine($"  [SKIP] not run here: this program runs in session 0, and {(name.Length == 0 ? "nobody is signed in at the console" : "the session at the console is locked")}.");
            return 3;
        }

        string task = $"HIDMaestro drop check {Environment.ProcessId}";
        string dir = Path.Combine(Path.GetTempPath(), $"hm-drop-check-{Environment.ProcessId}");
        Directory.CreateDirectory(dir);
        try
        {
            string exe = Environment.ProcessPath!, dll = typeof(DropHeld).Assembly.Location;
            string run = Path.GetFileNameWithoutExtension(exe).Equals("dotnet", StringComparison.OrdinalIgnoreCase) ? $"\"{exe}\" \"{dll}\"" : $"\"{exe}\"";
            var script = new StringBuilder("@chcp 65001 >nul\r\n");
            foreach (System.Collections.DictionaryEntry v in Environment.GetEnvironmentVariables())
                if (((string)v.Key).StartsWith("HIDMAESTRO_", StringComparison.OrdinalIgnoreCase)) script.Append($"@set \"{v.Key}={v.Value}\"\r\n");
            // The battery knows its own processes by their parent, which is
            // Task Scheduler here, and this one by its last argument
            // (test\regression\HMForeign.cs).
            script.Append($"@{run} {arguments} --for {Environment.ProcessId} > \"%~dp0out.txt\" 2>&1\r\n@>\"%~dp0exit.txt\" echo %errorlevel%\r\n");
            File.WriteAllText(Path.Combine(dir, "run.cmd"), script.ToString(), new UTF8Encoding(false));
            // conhost --headless gives the program a console with no window.
            File.WriteAllText(Path.Combine(dir, "task.xml"), $"""
                <?xml version="1.0" encoding="UTF-16"?>
                <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
                  <Principals><Principal id="A"><UserId>{SecurityElement.Escape(user)}</UserId><LogonType>InteractiveToken</LogonType><RunLevel>HighestAvailable</RunLevel></Principal></Principals>
                  <Settings><DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries><StopIfGoingOnBatteries>false</StopIfGoingOnBatteries><ExecutionTimeLimit>PT30M</ExecutionTimeLimit></Settings>
                  <Actions Context="A"><Exec><Command>conhost.exe</Command><Arguments>{SecurityElement.Escape($"--headless cmd.exe /d /c \"{Path.Combine(dir, "run.cmd")}\"")}</Arguments></Exec></Actions>
                </Task>
                """, Encoding.Unicode);
            string at = Path.Combine(dir, "exit.txt"), said = Path.Combine(dir, "out.txt");
            var (rc, output) = Tool("schtasks.exe", "/create", "/tn", task, "/xml", Path.Combine(dir, "task.xml"), "/f");
            if (rc == 0) (rc, output) = Tool("schtasks.exe", "/run", "/tn", task);
            if (rc != 0) { Console.WriteLine($"  [FAIL] the part did not start in session {session}: schtasks {rc}: {output}"); return 1; }
            int code = -1;
            bool ended = Wait(() => TryRead(at) is { } text && int.TryParse(text, out code), 180_000);
            Console.WriteLine($"  [INFO] run in session {session}, at the console");
            Console.Write(TryRead(said));
            if (ended) return code;
            Tool("schtasks.exe", "/end", "/tn", task);
            Console.WriteLine($"  [FAIL] the part in session {session} did not end in {180 * Scale:F0} s");
            return 1;
        }
        finally
        {
            Tool("schtasks.exe", "/delete", "/tn", task, "/f");
            try { Directory.Delete(dir, true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>A file the other program writes, or null while there is none
    /// to read.</summary>
    static string? TryRead(string path)
    {
        try
        {
            using var r = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
            return r.ReadToEnd();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    static (int Code, string Output) Tool(string exe, params string[] args)
    {
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, exe)) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string a in args) start.ArgumentList.Add(a);
        using var p = Process.Start(start)!;
        var error = p.StandardError.ReadToEndAsync();
        string output = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        return (p.ExitCode, (output + error.Result).Trim());
    }

    static string Session(uint session, int what)
    {
        if (session == uint.MaxValue || !WTSQuerySessionInformationW(IntPtr.Zero, session, what, out IntPtr p, out _)) return "";
        try { return Marshal.PtrToStringUni(p) ?? ""; } finally { WTSFreeMemory(p); }
    }

    // ── --return-timing ──────────────────────────────────────────────────

    static HMProfile Custom(ushort pid, string name, string type, HidDescriptorBuilder d) =>
        new HMProfileBuilder().Id($"kbm-live-{pid:x4}").Name(name).Vendor("HIDMaestro")
            .Vid(0xBEEF).Pid(pid).ProductString(name).ManufacturerString("HIDMaestro")
            .Type(type).Connection("usb").FromDescriptorBuilder(d).Build();

    internal static int ReturnTiming(HMContext ctx, int returns)
    {
        Console.WriteLine($"=== A dropped connection's return, {returns} for each device, ms from the new import's first read ===");
        int unknown = 0;
        using var sink = new RawInputSink((0x01, 0x02));
        using var keys = new KeyCatcher();
        foreach (var (kind, profile) in new[]
        {
            ("keyboard", Custom(0xF0D4, "HIDMaestro Return Keyboard", "keyboard", new HidDescriptorBuilder().Keyboard())),
            ("mouse", Custom(0xF0D5, "HIDMaestro Return Mouse", "mouse", new HidDescriptorBuilder().Mouse())),
            ("keyboard without LEDs", Custom(0xF0D6, "HIDMaestro Return Plain Keyboard", "keyboard", new HidDescriptorBuilder().Keyboard(leds: false))),
        })
        {
            bool mouse = kind == "mouse";
            var all = new Dictionary<string, List<double>>();
            using var c = ctx.CreateController(profile, $"kbm-return-{profile.ProductId:x4}", HMBackend.Usbip);
            var outputs = new ConcurrentQueue<long>();
            c.OutputReceived += (_, _) => outputs.Enqueue(Stopwatch.GetTimestamp());
            Thread.Sleep(1500);
            GetCursorPos(out POINT cursor);
            for (int r = 1; r <= returns; r++)
            {
                var times = OneReturn(c, mouse, sink, keys, outputs, out bool known);
                if (!known) unknown++;
                foreach (var (name, value) in times)
                {
                    if (!all.TryGetValue(name, out var list)) all[name] = list = new();
                    list.Add(value);
                }
                Console.WriteLine($"  {kind} {r}: {string.Join(", ", times.Select(t => $"{t.Name} {F1(t.Value)}"))}");
                Thread.Sleep(300);
            }
            if (mouse) SetCursorPos(cursor.X, cursor.Y);
            foreach (var (name, list) in all)
            {
                list.Sort();
                Console.WriteLine($"  {kind}, {name}: least {F1(list[0])}, median {F1(list[list.Count / 2])}, most {F1(list[^1])} over {list.Count}");
            }
        }
        Console.WriteLine($"=== {unknown} returns whose first report shown is not known ===");
        return unknown == 0 ? 0 : 1;
    }

    static List<(string Name, double Value)> OneReturn(HMController c, bool mouse, RawInputSink sink, KeyCatcher keys, ConcurrentQueue<long> outputs, out bool known)
    {
        var device = c.UsbipHandle!.Device;
        string usb = device.Descriptors.UsbInstanceId!;
        // A device whose connection ends more than five times in a minute is
        // left to the host controller, which takes 30 s.
        ForgetPlugIns(UsbipServer.Current!, device);
        Drop(c);
        while (outputs.TryDequeue(out _)) { }
        sink.Clear();
        keys.Clear();
        long claim = Return(c);
        // The SDK would hold the first keys back until Windows reads the
        // device, which is what this measures.
        HoldsBack(device) = false;
        bool stop = false;
        long started = 0;
        var watcher = new Thread(() =>
        {
            while (!Volatile.Read(ref stop) && started == 0)
            {
                if (CollectionStarted(usb)) started = Stopwatch.GetTimestamp();
                else for (long next = Stopwatch.GetTimestamp() + Stopwatch.Frequency / 2000; Stopwatch.GetTimestamp() < next;) Thread.SpinWait(20);
            }
        }) { IsBackground = true };
        watcher.Start();

        // The first report waits in the queue for the first read. Each of the
        // others goes out as soon as the host has read again after the one
        // before, so all of them go out, in order, when they are submitted.
        var sent = new List<long>(4096);
        var pair = new HMKey[2];
        void Send(int n)
        {
            LastFrameOf(c) = 0;
            if (mouse) c.SubmitMouse(new HMMouseState { X = 1 });
            else
            {
                (pair[0], pair[1]) = Pair(n);
                c.SubmitKeyboard(HMKeyModifiers.None, pair);
            }
        }
        Send(0);
        uint firstSeq = WrittenOf(c);
        while (Volatile.Read(ref CarriedOf(device)) != firstSeq && Ms(Stopwatch.GetTimestamp() - claim) < 20_000) Thread.SpinWait(4);
        long first = Stopwatch.GetTimestamp();
        sent.Add(first);
        long seenAt = 0;
        while (sent.Count < 4096 && Ms(Stopwatch.GetTimestamp() - first) < 3000 && (seenAt == 0 || Ms(Stopwatch.GetTimestamp() - seenAt) < 30))
        {
            // At most one every 0.3 ms, so what follows the first one shown
            // does not fill Windows' queues.
            for (long next = sent[^1] + Stopwatch.Frequency * 3 / 10_000; Stopwatch.GetTimestamp() < next;) Thread.SpinWait(8);
            Send(sent.Count);
            sent.Add(Stopwatch.GetTimestamp());
            if (seenAt == 0) seenAt = mouse ? sink.Mice.TryPeek(out var m) ? m.Ticks : 0 : keys.Events.TryPeek(out var k) ? k.Ticks : 0;
        }
        if (mouse) c.SubmitMouse(new HMMouseState()); else c.SubmitKeyboard(HMKeyModifiers.None, ReadOnlySpan<HMKey>.Empty);
        Thread.Sleep(200);
        Volatile.Write(ref stop, true);
        watcher.Join();

        var times = new List<(string, double)> { ("connected", Ms(claim - first)) };
        if (started != 0) times.Add(("collection started", Ms(started - first)));
        if (outputs.TryPeek(out long led)) times.Add(("first output report", Ms(led - first)));

        // Which report was the first Windows showed. This thread can note the
        // first read late, so the first report counts whenever it was seen.
        int at = -1;
        if (mouse) at = sent.Count - sink.Mice.Sum(m => m.X);
        else
        {
            var downs = keys.Events.Where(e => e.Down).Take(2).Select(e => e.Key - VK_F13).ToHashSet();
            for (int i = 0; downs.Count == 2 && i < sent.Count && (i == 0 || sent[i] <= seenAt + Stopwatch.Frequency / 1000); i++)
            {
                var (a, b) = Pair(i);
                if (downs.Contains((int)a - 0x68) && downs.Contains((int)b - 0x68)) at = i;
            }
        }
        // The way back, so the pointer ends where it began.
        for (int i = 0; mouse && i < sent.Count; i += 100) c.SubmitMouse(new HMMouseState { X = -Math.Min(100, sent.Count - i) });
        known = at >= 0 && at < sent.Count;
        if (!known) return times;
        times.Add(("first report shown went out", Ms(sent[at] - first)));
        times.Add(("and was seen", Ms(seenAt - first)));
        times.Add(("reports lost before it", at));
        return times;
    }

    /// <summary>Two different keys of F13 to F24, the same two again after
    /// 132 reports.</summary>
    static (HMKey, HMKey) Pair(int n)
    {
        int a = n % 12, b = (a + 1 + n / 12 % 11) % 12;
        return ((HMKey)(0x68 + a), (HMKey)(0x68 + b));
    }

    /// <summary>Whether the first collection of the USB device is
    /// started.</summary>
    static bool CollectionStarted(string usbInstance) =>
        CM_Locate_DevNodeW(out uint usb, usbInstance, 0) == 0 && CM_Get_Child(out uint child, usb, 0) == 0
        && CM_Get_DevNode_Status(out uint status, out _, child, 0) == 0 && (status & 0x8) != 0;

    // ── Hooks ────────────────────────────────────────────────────────────

    /// <summary>A low-level hook on a thread of its own. An injected event
    /// goes on and is not counted.</summary>
    abstract class Catcher : IDisposable
    {
        readonly Thread _thread;
        readonly ManualResetEventSlim _ready = new();
        readonly HookProc _proc;
        IntPtr _hook;
        uint _id;

        protected Catcher(int kind)
        {
            _proc = (code, wParam, lParam) => code >= 0 && Holds((int)wParam, lParam) ? 1 : CallNextHookEx(_hook, code, wParam, lParam);
            _thread = new Thread(() =>
            {
                _id = GetCurrentThreadId();
                _hook = SetWindowsHookExW(kind, _proc, GetModuleHandleW(null), 0);
                _ready.Set();
                while (GetMessageW(out _, IntPtr.Zero, 0, 0) > 0) { }
                if (_hook != IntPtr.Zero) UnhookWindowsHookEx(_hook);
            }) { IsBackground = true, Priority = ThreadPriority.Highest };
            _thread.Start();
            _ready.Wait();
            if (_hook == IntPtr.Zero) throw new InvalidOperationException("the low-level hook was not installed");
        }

        /// <summary>Count one event, and say whether it is kept from every
        /// program.</summary>
        protected abstract bool Holds(int message, IntPtr data);

        public void Dispose() { PostThreadMessageW(_id, 0x12 /* WM_QUIT */, IntPtr.Zero, IntPtr.Zero); _thread.Join(2000); }
    }

    /// <summary>Mouse button five, down or up as Windows last heard of it.
    /// Windows calls the newest hook first, so this one hears of it before
    /// the screen guard's.</summary>
    sealed class ButtonFollower(bool pass) : Catcher(14 /* WH_MOUSE_LL */)
    {
        volatile bool _down;
        public bool Down => _down;

        protected override bool Holds(int message, IntPtr data)
        {
            // MSLLHOOKSTRUCT: pt, mouseData with the button in its high
            // word, flags (bit 0 injected).
            if (message is not (0x020B or 0x020C) || Marshal.ReadInt32(data, 8) >> 16 != 2 || (Marshal.ReadInt32(data, 12) & 1) != 0) return false;
            _down = message == 0x020B;
            return !pass;
        }
    }

    /// <summary>One key, the same way. It goes on to the other hooks.</summary>
    sealed class KeyFollower(int key) : Catcher(13 /* WH_KEYBOARD_LL */)
    {
        volatile bool _down;
        public bool Down => _down;

        protected override bool Holds(int message, IntPtr data)
        {
            int flags = Marshal.ReadInt32(data, 8);
            if (Marshal.ReadInt32(data) == key && (flags & 0x10) == 0) _down = (flags & 0x80) == 0;
            return false;
        }
    }

    /// <summary>The keys F13 to F24.</summary>
    sealed class KeyCatcher() : Catcher(13 /* WH_KEYBOARD_LL */)
    {
        public readonly ConcurrentQueue<(int Key, bool Down, long Ticks)> Events = new();
        public void Clear() { while (Events.TryDequeue(out _)) { } }

        protected override bool Holds(int message, IntPtr data)
        {
            // KBDLLHOOKSTRUCT: vkCode, scanCode, flags (0x10 injected, 0x80
            // a release).
            int key = Marshal.ReadInt32(data), flags = Marshal.ReadInt32(data, 8);
            if (key is < VK_F13 or > VK_F24 || (flags & 0x10) != 0) return false;
            Events.Enqueue((key, (flags & 0x80) == 0, Stopwatch.GetTimestamp()));
            return true;
        }
    }

    delegate IntPtr HookProc(int code, IntPtr wParam, IntPtr lParam);
    [StructLayout(LayoutKind.Sequential)] struct POINT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] struct MSG { public IntPtr Hwnd; public uint Message; public IntPtr WParam, LParam; public uint Time; public POINT At; public uint Private; }

    [DllImport("user32.dll")] static extern bool GetCursorPos(out POINT p);
    [DllImport("user32.dll")] static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] static extern void mouse_event(uint flags, int x, int y, uint data, nuint extra);
    [DllImport("user32.dll", SetLastError = true)] static extern IntPtr SetWindowsHookExW(int kind, HookProc proc, IntPtr module, uint thread);
    [DllImport("user32.dll")] static extern bool UnhookWindowsHookEx(IntPtr hook);
    [DllImport("user32.dll")] static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] static extern int GetMessageW(out MSG msg, IntPtr hwnd, uint first, uint last);
    [DllImport("user32.dll")] static extern bool PostThreadMessageW(uint thread, uint message, IntPtr wParam, IntPtr lParam);
    [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern IntPtr GetModuleHandleW(string? name);
    [DllImport("kernel32.dll")] static extern uint WTSGetActiveConsoleSessionId();
    [DllImport("wtsapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool WTSQuerySessionInformationW(IntPtr server, uint session, int what, out IntPtr buffer, out int bytes);
    [DllImport("wtsapi32.dll")] static extern void WTSFreeMemory(IntPtr memory);
    [DllImport("CfgMgr32.dll", CharSet = CharSet.Unicode)] static extern uint CM_Locate_DevNodeW(out uint devInst, string deviceId, uint flags);
    [DllImport("CfgMgr32.dll")] static extern uint CM_Get_Child(out uint child, uint devInst, uint flags);
    [DllImport("CfgMgr32.dll")] static extern uint CM_Get_DevNode_Status(out uint status, out uint problem, uint devInst, uint flags);
}
