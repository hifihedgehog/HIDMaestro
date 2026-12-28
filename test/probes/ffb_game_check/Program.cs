// ffb_game_check: a real DirectInput game plays forces on a virtual
// controller, and every report it sends has to arrive as it was sent.
//
//   offline              no device. The numbers, a full pool, a reset, the
//                        pool and the state of a USB/IP device over a socket
//                        of this process, then the self test.
//   selftest             the checks of the live run against recorded lines:
//                        without a fault each passes, and with one fault at
//                        a time the check that is there for it fails.
//   live <umdf2|usbip>   game\FfbGame.cs as a 64-bit and as a 32-bit
//                        program, each on a joystick and on a gamepad with
//                        HidDescriptorBuilder.AddPidFfbBlock. Elevated.
//
// The live run checks that
//   - DirectInput lists X first, and a force on the first axis listed comes
//     along it,
//   - every report names its effect by the number the driver gave it, also
//     when a game changes a force without starting it,
//   - 40 effects can be held and the 41st is refused with DIERR_DEVICEFULL,
//     and 16 and the 17th once the program publishes a pool of 16,
//   - numbers come back when a game releases its effects, resets the device,
//     closes, or is killed,
//   - the pool and the state answer from the controller's creation,
//   - the game learns from the state the program publishes that an effect
//     has ended, that the device pauses, and what its switches say, and a
//     reset sends its state by itself,
//   - the 11 types of effect play on a gamepad as well,
//   - 60 effects play while the program publishes its state without a pause,
//   - a program that reads the controller itself gets every state among the
//     input frames, and every last frame,
//   - an effect of a Windows.Gaming.Input program runs until the published
//     state says it has ended, and such a program holds 40 effects too.
//
// Each command waits for the reports it has to cause. The reports are
// compared in their order, but for the two that DirectInput sends from more
// than one thread after an acquire or a reset. One of them, Device Gain,
// comes once or twice, and up to about a second late.
//
// Exit 0 PASS, 1 FAIL, 2 bad arguments or another HIDMaestro program runs,
// 3 not elevated.

using System;
using System.Security.Principal;
using HIDMaestro;

internal static class Program
{
    static int s_total, s_failures;

    static void Check(string name, bool ok, string detail)
    {
        s_total++;
        if (!ok) s_failures++;
        Console.WriteLine($"  [{(ok ? "PASS" : "FAIL")}] {name}{(detail.Length > 0 ? "  " + detail : "")}");
    }

    static int Main(string[] args)
    {
        Console.WriteLine("=== DirectInput force feedback, as a game plays it ===");
        switch (args.Length > 0 ? args[0] : "")
        {
            case "offline": Wire.Run(Check); SelfTest.Run(Check); break;
            case "selftest": SelfTest.Run(Check); break;
            case "live" when args.Length == 2 && Enum.TryParse(args[1], ignoreCase: true, out HMBackend b) && b is HMBackend.Umdf2 or HMBackend.Usbip:
                using (var who = WindowsIdentity.GetCurrent())
                    if (!new WindowsPrincipal(who).IsInRole(WindowsBuiltInRole.Administrator))
                    {
                        Console.WriteLine("  refused: live needs elevation");
                        return 3;
                    }
                if (SdkConsumers.Find() is { } other)
                {
                    Console.WriteLine($"  SKIP: {other} holds HIDMaestro state on this machine, and two programs that embed HIDMaestro never test at once.");
                    return 2;
                }
                Live.Run(b, Check);
                break;
            default:
                Console.WriteLine("usage: FfbGameCheck offline | selftest | live <umdf2|usbip>");
                return 2;
        }
        Console.WriteLine($"\n=== {s_total - s_failures}/{s_total} checks passed ===");
        return s_failures == 0 ? 0 : 1;
    }
}
