// screen_guard: what the tests send stays off the signed-in user's desktop.
//
// A virtual controller, touchscreen or keyboard is a device of the whole
// machine. A battery that runs in session 0, as over SSH, makes its devices
// there, and Windows gives their input to the window in front in the session
// at the console. Start, Search, Quick Settings and the notification center
// take a game controller as navigation while one of them is in front:
// the left stick and the D-pad move the focus, A presses what has it, B goes
// back. A touch lands on whatever is under it, and a key goes to the window
// in front.
//
// guard --battery <process id> --pipe <name> --log <file>
//     A dark window over every monitor, in front of everything, until the
//     process ends, however it ends, and for six hours at most. It takes
//     every key, click, touch and pen stroke of the session and does nothing
//     with them. The edge swipes of a touchscreen are off while it is in
//     front. When another window comes to the front, it writes the time and
//     the program to the log and comes back in front. A person closes it by
//     holding Esc, or by pressing on its text and holding. The battery then
//     stops (GuardWindow.cs, Pipe.cs).
// console
//     The session at the console, in one line: "none", or "unlocked" or
//     "locked" with the session's number and its user.
// switches
//     What a press in Quick Settings turns on and off, one a line, "WiFi: on":
//     each radio, and what the user signed in at the console has on of the
//     accessibility settings (Switches.cs).
//
// Exit codes: 0 the battery ended or the line was printed, 2 a wrong
// command line, 3 a person closed the guard, 4 the guard could not start.
using System;
using System.Linq;
using System.Runtime.InteropServices;

internal static unsafe partial class Program
{
    [STAThread]
    static int Main(string[] args)
    {
        string Option(string name) { int i = Array.IndexOf(args, name); return i >= 0 && i + 1 < args.Length ? args[i + 1] : ""; }
        switch (args.FirstOrDefault())
        {
            case "console": Console.WriteLine(ConsoleSession()); return 0;
            case "switches":
                foreach (var (name, state) in Switches.Read(AtConsole(out string user), user)) Console.WriteLine($"{name}: {state}");
                return 0;
            case "guard" when int.TryParse(Option("--battery"), out int battery) && Option("--pipe") != "" && Option("--log") != "":
                return new GuardWindow(battery, Option("--pipe"), Option("--log"), 6).Run();
        }
        Console.Error.WriteLine("usage: ScreenGuard guard --battery <process id> --pipe <name> --log <file> | console | switches");
        return 2;
    }

    const int WTSUserName = 5, WTSDomainName = 7, WTSSessionInfoEx = 25;

    [LibraryImport("kernel32.dll")] private static partial uint WTSGetActiveConsoleSessionId();
    [LibraryImport("wtsapi32.dll", EntryPoint = "WTSQuerySessionInformationW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WTSQuerySessionInformation(IntPtr server, uint session, int what, out IntPtr buffer, out int bytes);
    [LibraryImport("wtsapi32.dll")] private static partial void WTSFreeMemory(IntPtr memory);

    static string SessionText(uint session, int what)
    {
        if (!WTSQuerySessionInformation(IntPtr.Zero, session, what, out IntPtr p, out _)) return "";
        try { return Marshal.PtrToStringUni(p) ?? ""; } finally { WTSFreeMemory(p); }
    }

    // WTSINFOEXW (wtsapi32.h): Level, then WTSINFOEX_LEVEL1_W with SessionId,
    // SessionState and SessionFlags, which is 0 while the session is locked
    // and 1 while it is not.
    static string ConsoleSession()
    {
        uint session = AtConsole(out string user);
        if (user == "") return "none";
        if (!WTSQuerySessionInformation(IntPtr.Zero, session, WTSSessionInfoEx, out IntPtr p, out int bytes) || bytes < 20) return "none";
        int flags;
        try { flags = Marshal.ReadInt32(p, 16); } finally { WTSFreeMemory(p); }
        return $"{(flags == 0 ? "locked" : "unlocked")} {session} {user}";
    }

    // The session at the console and its user, domain\user, or "".
    static uint AtConsole(out string user)
    {
        uint session = WTSGetActiveConsoleSessionId();
        string name = session == uint.MaxValue ? "" : SessionText(session, WTSUserName);
        user = name == "" ? "" : SessionText(session, WTSDomainName) + "\\" + name;
        return session;
    }
}
