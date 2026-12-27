// What HMProfile.Sticks and HMProfile.Triggers call each control, and where
// each axis rests when a program leaves it unwritten, over the catalog.
//
// Through 2.4.3 the report of a program that wrote no axes held controls:
// the SNES, SEGA, PC Engine, Neo Geo, Joy-Con and N64 pads held up and
// left, wheels were turned hard left and rudders lay hard over.
// HMGamepadStateHelpers.StandardAxes with its default values, a pad at
// rest, gave another report than no axes at all for 56 profiles, a clutch
// half pressed among them. Some lists named controls for what they are not:
// a wheel's accelerator as the brake, two triggers as a stick.
//
// The names below are those of the drivers that read these devices:
//   Logitech wheels: Oversteer, oversteer/device.py normalize_event, and
//     Linux hid-lg4ff.c lg4ff_raw_event, which holds a combined pedal axis
//     at 0x7F with both pedals up
//   Thrustmaster wheels: hid-tmff2, hid-tmt300rs.c, brake, gas and clutch,
//     and BeamNG's input maps for 044F:B65E and 044F:B669
//   SRW-S1: Linux hid-steelseries.c and https://lwn.net/Articles/535763/
//   T-Rudder, X52: FlightGear fgdata, Input/Joysticks
//   PhoenixRC: Linux drivers/input/joystick/pxrc.c
//   Xbox 360 devices: Windows' own driver, xbox_combined_trigger_check
//   Luna, SInput: SDL_hidapi_luna.c, SDL_hidapi_sinput.c
//   Joypad, P5General: the firmware the descriptor comes from, joypad-os
//     and GP2040-CE
//
// A released pedal of most wheels, and an idle throttle of most flight
// sticks, is the high end of its field. Through 2.4.3 the report held the
// low end, so a game that knows the wheel saw every pedal pressed. The
// values in Wire, Idle and Moved are typed from the code that reads the
// real devices and from reports recorded on them, never computed here:
//   Logitech wheels: lgff_wheel_adapter, reports.h and the reports its .ino
//     starts with
//   G PRO: logitech-trueforce-linux-driver, docs/PROTOCOL_SPECIFICATION.md,
//     Example Reports
//   G920 and G923 for Xbox: the same project's issues 27 and 72
//   Thrustmaster wheels: t150_driver, Oversteer's normalize_event and
//     LibreCorsa's docs/WHEEL-HARDWARE.md
//   T300RS and G29 in PlayStation 4 mode: GIMX, gimxcontroller
//   T80: thrustmaster-t80-macos and Thrustmaster-T80-Linux-Driver
//   T.Flight HOTAS 4: tflight4
//   T.Flight HOTAS One: reports recorded on one, 044F:B68D
//   Flight sticks and rudder pedals: FlightGear fgdata, Input/Joysticks
//     and Nasal/controls.nas
//   SRW-S1: the patch that added hid-steelseries.c to Linux
//   Saitek X52: libx52, libx52io/parser.c
//   Mega Drive Mini, Astro City Mini, Egret II Mini: GP2040-CE, src/drivers
// Buttons holds the button numbers of SDL_GameControllerDB, GP2040-CE's
// descriptor headers and libx52.
using System;
using System.Collections.Generic;
using System.Linq;
using HIDMaestro;
using HIDMaestro.Internal;

internal static class Controls
{
    /// <summary>Profile, left stick or steering wheel with its clutch, right
    /// stick, left and right trigger, and the axes that rest in the middle.
    /// A dash is none. Every other axis rests where its control is released,
    /// the high end for one that Wire has counting down and the low end
    /// else.</summary>
    const string Pinned = @"
        xbox-360-flight-stick        X/Y       Rx/Ry  Rz        Z   X,Y,Rx,Ry
        xbox-360-wheel-v1            X/None    -      Throttle  Z   X
        xbox-360-wheel-v2            X/None    -      Rz        Z   X,Z
        xbox-360-guitar-v1           -         -      -         -   Rz
        xbox-360-guitar-v2           -         -      -         -   Rz
        logitech-driving-force       X/None    -      -         -   X,Y
        logitech-driving-force-pro   X/None    -      -         -   X,Y
        logitech-gt-force            X/None    -      -         -   X,Y
        logitech-momo-force          X/None    -      -         -   X,Y
        logitech-momo-racing         X/None    -      -         -   X,Y
        logitech-wingman-formula-gp  X/None    -      -         -   X,Y
        logitech-driving-force-gt    X/None    -      Y         Z   X
        logitech-formula-vibration   X/None    -      -         -   X,Y
        logitech-speed-force-wireless X/None   -      Y         Z   X
        logitech-g25                 X/Y       -      Z         Rz  X
        logitech-g27                 X/Y       -      Z         Rz  X
        logitech-g29                 X/Y       -      Z         Rz  X
        logitech-g923-ps             X/Y       -      Z         Rz  X
        logitech-g-pro-ps            X/Rz      -      Rx        Ry  X
        logitech-g920                X/Rz      -      Y         Z   X
        logitech-g923-xbox           X/Rz      -      Y         Z   X
        logitech-g-pro-xbox          X/Rz      -      Rx        Ry  X
        thrustmaster-t150            X/Slider  -      Rz        Y   X
        thrustmaster-t248            X/Slider  -      Rz        Y   X
        thrustmaster-t300rs-ps3-adv  X/Slider  -      Rz        Y   X
        thrustmaster-t300rs-ps3      X/Slider  -      Rz        Y   X
        thrustmaster-t500rs          X/Slider  -      Rz        Y   X
        thrustmaster-ts-pc-racer     X/Slider  -      Rz        Y   X
        thrustmaster-ts-xw           X/Slider  -      Rz        Y   X
        thrustmaster-tx-xbox         X/Slider  -      Rz        Y   X
        logitech-g29-ps4             X/Y       -      Rx        Ry  X,Z,Rz
        thrustmaster-t300rs          X/Y       -      Rx        Ry  X,Z,Rz
        thrustmaster-t80             X/None    -      Ry        Rx  X,Y,Z,Rz
        steelseries-srws1            Steering/None - Throttle   Brake Steering
        thrustmaster-t-rudder-pedals -         -      Z         X   Z
        thrustmaster-t-flight-hotas-4 X/Y      -      Z         Rz  X,Y,Rz
        thrustmaster-t-flight-hotas-one X/Y    -      Z         Rz  X,Y,Rz,Slider,Dial
        saitek-x52                   X/Y       MoveRightLeft/MoveUpDown  Z  Rz  X,Y,Rz,MoveRightLeft,MoveUpDown
        thrustmaster-t16000m         X/Y       -      Slider    Rz  X,Y,Rz
        sidewinder-force-feedback-2  X/Y       -      Slider    Rz  X,Y,Rz
        phoenixrc-pxrc               X/Y       Z/Rx   Rz        Ry  X,Y,Z,Rx,Ry
        razer-panthera-ps4           -         -      -         -   X,Y,Z,Rz
        hori-pokken-controller       -         -      -         -   X,Y,Z,Rz
        amazon-luna-usb              X/Y       Z/Rz   Rx        Ry  X,Y,Z,Rz
        sinput                       X/Y       Z/Rz   Rx        Ry  X,Y,Z,Rz
        joypad-steam-input           X/Y       Z/Rz   Rx        Ry  X,Y,Z,Rz,Vx,Vy,Vz
        joypad-generic-hid           X/Y       Z/Rz   Rx        Ry  X,Y,Z,Rz
        p5general-activtor           X/Y       Z/Rz   Rx        Ry  X,Y,Z,Rz
        ibuffalo-snes                X/Y       -      -         -   X,Y
        snk-neogeo-mini              X/Y       Z/Rz   Brake     Accelerator  X,Y,Z,Rz
        joycon-l                     X/Y       Rx/Ry  -         -   X,Y,Rx,Ry";

    /// <summary>What a real device's field holds with the control released,
    /// or idle, and with it pressed, or full.</summary>
    const string Wire = @"
        logitech-g25                    Z:255:0 Rz:255:0 Y:255:0
        logitech-g27                    Z:255:0 Rz:255:0 Y:255:0
        logitech-g29                    Z:255:0 Rz:255:0 Y:255:0
        logitech-g923-ps                Z:255:0 Rz:255:0 Y:255:0
        logitech-g920                   Y:255:0 Z:255:0 Rz:255:0
        logitech-g923-xbox              Y:255:0 Z:255:0 Rz:255:0
        logitech-driving-force-gt       Y:255:0 Z:255:0
        logitech-speed-force-wireless   Y:255:0 Z:255:0
        logitech-g-pro-ps               Rx:0:65535 Ry:0:65535 Rz:0:65535
        logitech-g-pro-xbox             Rx:0:65535 Ry:0:65535 Rz:0:65535
        thrustmaster-t150               Rz:1023:0 Y:1023:0 Slider:1023:0
        thrustmaster-t248               Rz:1023:0 Y:1023:0 Slider:1023:0
        thrustmaster-t300rs-ps3         Rz:1023:0 Y:1023:0 Slider:1023:0
        thrustmaster-t300rs-ps3-adv     Rz:1023:0 Y:1023:0 Slider:1023:0
        thrustmaster-t500rs             Rz:1023:0 Y:1023:0 Slider:1023:0
        thrustmaster-ts-pc-racer        Rz:1023:0 Y:1023:0 Slider:1023:0
        thrustmaster-ts-xw              Rz:1023:0 Y:1023:0 Slider:1023:0
        thrustmaster-tx-xbox            Rz:1023:0 Y:1023:0 Slider:1023:0
        thrustmaster-t80                Ry:0:255 Rx:0:255
        steelseries-srws1               Throttle:0:1023 Brake:0:1023
        saitek-x52                      Z:255:0
        thrustmaster-t16000m            Slider:255:0
        sidewinder-force-feedback-2     Slider:127:0
        thrustmaster-t-flight-hotas-4   Z:255:0
        thrustmaster-t-flight-hotas-one Z:255:0 Rx:255:0 Ry:255:0
        thrustmaster-t-rudder-pedals    X:1023:0 Y:1023:0
        xbox-360-flight-stick           Z:0:255
        xbox-360-wheel-v1               Z:0:255 Throttle:0:255";

    /// <summary>The whole report of a device nobody touches, its wheel or
    /// stick centered. Dots stand for bytes that say nothing about a
    /// control.</summary>
    const string Idle = @"
        saitek-x52                      00 04 20 80 FF 00 00 00 00 00 00 00 00 88
        sega-mega-drive-mini            01 7F 7F 7F 7F 0F 00 00
        sega-astro-city-mini            01 7F 7F 7F 7F 0F 00 00
        taito-egret-ii-mini             00 00 7F 7F
        ps3-remote                      01 00 00 00 FF FF FF FF FF FF 00 05
        logitech-g25                    08 00 00 02 80 FF FF FF 80 80 03
        logitech-g27                    08 00 00 00 80 FF FF FF 80 80 1C
        logitech-g29                    08 00 00 00 00 80 FF FF FF 80 80 04
        logitech-g923-ps                08 00 00 00 00 80 FF FF FF 80 80 94
        logitech-g920                   01 08 00 00 00 00 80 FF FF FF 00
        logitech-g923-xbox              01 08 00 00 00 00 80 FF FF FF 00
        logitech-g-pro-ps               08 00 00 00 00 80 00 00 00 00 00 00 00 00 00 00 00 00 01 00 00 00 00 00 00 00 00 00 00 00
        logitech-g-pro-xbox             08 00 00 00 00 80 00 00 00 00 00 00 00 00 00 00 00 00 01 00 00 00 00 00 00 00 00 00 00 00
        logitech-driving-force          00 02 00 7F 28 FF FF
        logitech-driving-force-pro      00 20 00 80 7F FF FF 1B
        logitech-driving-force-gt       08 00 00 5E 00 20 FF FF
        logitech-formula-vibration      00 02 00 7F 08 FF FF
        logitech-gt-force               00 02 00 7F FF FF 00
        logitech-momo-force             00 02 00 7F FF 00 00
        logitech-momo-racing            00 02 00 7F FF FF 00
        logitech-wingman-formula-gp     80 00 7F FF FF
        logitech-speed-force-wireless   00 0A 80 FF FF
        thrustmaster-t150               07 00 80 FF 03 FF 03 FF 03 .. .. 00 00 00 08
        thrustmaster-t300rs-ps3         07 00 80 FF 03 FF 03 FF 03 .. .. 00 00 00 08
        thrustmaster-t80                01 80 80 80 80 08 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 80 FF FF FF FF 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00
        thrustmaster-t300rs             01 80 .. 80 80 08 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 80 FF FF FF FF FF FF 00 FF FF 00 00 00 00 00 00 00 00 00 00
        logitech-g29-ps4                01 80 .. 80 80 08 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 80 FF FF FF FF FF FF 00 FF FF 00 00 00 00 00 00 00 00 00 00
        steelseries-srws1               00 00 00 00 00 08 00 00 .. .. .. .. .. .. .. ..";

    /// <summary>A report with controls moved: the axes a program writes, and
    /// the device's own report for them. The two of the G PRO and the two of
    /// the HOTAS One were recorded on real ones. A tilde stands before a
    /// 16-bit value of a sensor, held to 128 of it.</summary>
    const string Moved = @"
        saitek-x52                    Z=1,MoveRightLeft=1,MoveUpDown=0   00 04 20 80 00 00 00 00 00 00 00 00 00 0F
        sega-mega-drive-mini          X=0         01 7F 7F 00 7F 0F 00 00
        sega-mega-drive-mini          Y=1         01 7F 7F 7F FF 0F 00 00
        sega-astro-city-mini          X=1,Y=0     01 7F 7F FF 00 0F 00 00
        logitech-driving-force        Y=0         00 02 00 00 28 00 FF
        logitech-driving-force        Y=1         00 02 00 FF 28 FF 00
        logitech-driving-force        Y=0.3       00 02 00 4C 28 99 FF
        logitech-driving-force-pro    Y=0         00 20 00 80 00 00 FF 1B
        logitech-driving-force-pro    Y=1         00 20 00 80 FF FF 00 1B
        logitech-formula-vibration    Y=1         00 02 00 FF 08 FF 00
        logitech-gt-force             Y=0         00 02 00 00 00 FF 00
        logitech-momo-racing          Y=1         00 02 00 FF FF 00 00
        logitech-momo-force           Y=1         00 02 00 FF FF FF 00
        logitech-wingman-formula-gp   Y=0         80 00 00 00 FF
        logitech-g29                  Z=1,X=1     08 00 00 00 FF FF 00 FF FF 80 80 04
        logitech-g-pro-ps             X=0.500923,Rx=1   08 00 00 00 3C 80 FF FF 00 00 00 00 00 00 00 00 00 00 01 00 00 00 00 00 00 00 00 00 00 00
        logitech-g-pro-xbox           X=0.500252,Ry=0.282338   08 00 00 00 10 80 00 00 47 48 00 00 00 00 00 00 00 00 01 00 00 00 00 00 00 00 00 00 00 00
        thrustmaster-t80              X=1,Ry=1    01 FF 80 80 80 08 00 00 00 FF 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 FF FF 00 00 FF FF 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00
        thrustmaster-t300rs           X=0,Rx=1,Ry=0.5,Y=1   01 00 FF 80 80 08 00 00 FF 80 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 80 00 00 00 FF FF 00 00 00 00 00 00 00 00 00 00
        thrustmaster-t-flight-hotas-4 X=1,Y=0,Rz=1,Z=1   01 FF 00 00 FF 08 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 FF FF 00 00 FF 00 80 00 00 00 00 00 00 00 00 00 00 00 00 00 00
        thrustmaster-t-flight-hotas-one X=0.5005,Y=0.5005,Z=0.498039,Rz=0.501961,Rx=0,Ry=0,Slider=0.501961,Dial=0.501961   01 00 02 00 02 80 80 FF FF 80 80 08 00 00 ~9D10 ~4B10 ~B410 .. .. .. .. ~2710 .. .. ~3C10 .. 00 .. 00 .. 00 .. 00 .. 00 .. 00 A0 00 A0 00 C0 00 C0 00 .. 00 .. 00 A0 00 A0 00 .. 00 .. 00 03 01
        thrustmaster-t-flight-hotas-one X=0.5005,Y=0.5005,Z=0.498039,Rz=0        01 00 02 00 02 80 00 FF FF 80 80 08 00 00 ~5510 ~2210 ~A505 .. .. .. .. ~AD0F .. .. ~0F10 70 00 70 00 70 00 70 00 .. 00 A0 00 A0 00 A0 00 C0 00 C0 00 A0 00 A0 00 A0 00 A0 00 B0 00 B0 00 03 01";

    /// <summary>The button of the left and of the right paddle, counted from
    /// 0.</summary>
    const string Paddles = @"
        logitech-g25 5 4    logitech-g27 5 4    logitech-g29 5 4    logitech-g923-ps 5 4
        logitech-g920 5 4   logitech-g923-xbox 5 4   logitech-g-pro-ps 5 4   logitech-g-pro-xbox 5 4
        logitech-driving-force 5 4   logitech-driving-force-pro 5 4   logitech-driving-force-gt 5 4
        logitech-gt-force 0 1   logitech-momo-force 0 1   logitech-momo-racing 0 1   logitech-wingman-formula-gp 0 1
        logitech-g29-ps4 4 5    logitech-formula-vibration 4 5   thrustmaster-t300rs 4 5   thrustmaster-t80 4 5
        thrustmaster-t150 0 1   thrustmaster-t248 0 1   thrustmaster-t300rs-ps3 0 1   thrustmaster-t300rs-ps3-adv 0 1
        thrustmaster-t500rs 0 1   thrustmaster-ts-pc-racer 0 1   thrustmaster-ts-xw 0 1   thrustmaster-tx-xbox 0 1
        steelseries-srws1 16 8";

    /// <summary>Buttons a layout names, counted from 0, by role or, where no
    /// role fits, by label. LeftStick and RightStick are the stick clicks.
    /// </summary>
    const string Buttons = @"
        xbox-360-dance-pad    FaceA=0 FaceB=1 FaceX=2 FaceY=3 Back=6 Start=7
        ps-classic            FaceY=0 FaceB=1 FaceA=2 FaceX=3 LeftTriggerClick=4 RightTriggerClick=5 LeftBumper=6 RightBumper=7 Back=8 Start=9
        dualsense             FaceX=0 FaceA=1 FaceB=2 FaceY=3 Share=8 Options=9 LeftStick=10 RightStick=11 Ps=12 Touchpad=13 Mute=14
        dualsense-bt          LeftStick=10 RightStick=11 Ps=12 Touchpad=13
        dualsense-bt-full     LeftStick=10 RightStick=11 Ps=12 Touchpad=13
        dualsense-composite   LeftStick=10 RightStick=11 Ps=12 Touchpad=13 Mute=14
        dualsense-edge        LeftStick=10 RightStick=11 Ps=12 Touchpad=13 Mute=14
        dualsense-edge-bt     LeftStick=10 RightStick=11 Ps=12 Touchpad=13
        dualsense-edge-composite LeftStick=10 RightStick=11 Ps=12 Touchpad=13 Mute=14
        dualshock-4-v1        FaceX=0 FaceA=1 FaceB=2 FaceY=3 Share=8 Options=9 LeftStick=10 RightStick=11 Ps=12 Touchpad=13
        dualshock-4-v1-full   LeftStick=10 RightStick=11 Ps=12 Touchpad=13
        dualshock-4-v2        LeftStick=10 RightStick=11 Ps=12 Touchpad=13
        dualshock-4-v2-bt     LeftStick=10 RightStick=11 Ps=12 Touchpad=13
        dualshock-4-v2-composite LeftStick=10 RightStick=11 Ps=12 Touchpad=13
        amazon-luna-usb       FaceA=0 FaceB=1 FaceX=2 FaceY=3 LeftBumper=4 RightBumper=5 Back=6 Start=7 Guide=8 Microphone=9 LeftStick=10 RightStick=11
        amazon-luna-ble       FaceA=0 FaceB=1 FaceX=2 FaceY=3 LeftBumper=4 RightBumper=5 Start=6 LeftStick=7 RightStick=8 Back=9 Microphone=10
        stadia-controller-usb FaceA=0 FaceB=1 FaceX=2 FaceY=3 LeftBumper=4 RightBumper=5 Back=6 Start=7 Guide=8 LeftStick=9 RightStick=10
        vader-4-pro           FaceA=0 FaceB=1 C=2 FaceX=3 FaceY=4 Z=5 LeftBumper=6 RightBumper=7 LeftTriggerClick=8 RightTriggerClick=9 View=10 Menu=11 LeftStick=12 RightStick=13 PaddleP3=14 PaddleP4=15 PaddleP1=16 PaddleP2=17
        hori-horipad-steam    FaceA=0 FaceB=1 FaceX=3 FaceY=4 PaddleP1=5 LeftBumper=6 RightBumper=7 LeftTriggerClick=8 RightTriggerClick=9 View=10 Menu=11 Guide=12 LeftStick=13 RightStick=14 PaddleP2=15 PaddleP3=18 PaddleP4=19
        hori-horipad-switch   FaceY=0 FaceB=1 FaceA=2 FaceX=3 LeftBumper=4 RightBumper=5 LeftTriggerClick=6 RightTriggerClick=7 Back=8 Start=9 LeftStick=10 RightStick=11 Guide=12 Capture=13
        hori-pokken-controller FaceY=0 FaceB=1 FaceA=2 FaceX=3 Back=8 Start=9 Guide=12
        hori-pcengine-mini    FaceA=1 FaceB=2 Back=8 Start=9
        sega-mega-drive-mini  FaceY=0 FaceB=1 FaceA=2 FaceX=3 Z=4 C=5 Back=8 Start=9
        sega-astro-city-mini  E=0 FaceB=1 FaceA=2 D=3 F=4 C=5 Back=8 Start=9
        taito-egret-ii-mini   F=0 C=1 FaceB=2 E=3 FaceA=4 D=8 Menu=9
        snk-neogeo-mini       FaceA=0 FaceB=1 C=3 D=4 Options=9 Back=10 Start=11
        saitek-x52            Thumb=1 A=2 B=3 C=4 Pinkie=5 D=6 E=7 ModeSwitchLow=23 ModeSwitchMid=24 ModeSwitchHigh=25 Clutch=29";

    public static void Run(HMContext ctx, Action<string, bool, string> check)
    {
        List<string> differ = new(), twice = new(), held = new(), many = new();
        int descriptors = 0;
        foreach (var p in ctx.AllProfiles)
        {
            if (p.GetDescriptorBytes() == null) continue;
            var rb = p.Inner.GetOrBuildReportBuilder();
            descriptors++;
            // A program that sends a pad at rest and one that writes no axes
            // send the same report.
            var helper = rb.BuildReport(HMGamepadStateHelpers.StandardAxes(p));
            var none = rb.BuildReport(null);
            if (!helper.AsSpan().SequenceEqual(none))
                differ.Add($"{p.Id} ({string.Join(" ", rb.AxisFields.Where(kv => Read(helper, kv.Value, rb) != Read(none, kv.Value, rb)).Select(kv => $"{kv.Key} {Read(helper, kv.Value, rb)} and {Read(none, kv.Value, rb)}"))})");
            var named = p.Sticks.SelectMany(s => new[] { s.XAxis, s.YAxis }).Concat(p.Triggers.Select(t => t.Axis)).Where(a => a != HMAxis.None).ToList();
            if (named.Distinct().Count() != named.Count) twice.Add(p.Id);
            // A stick at rest is centered, but for a wheel's clutch.
            foreach (var s in p.Sticks)
                foreach (var a in p.AsWheel() != null ? new[] { s.XAxis } : new[] { s.XAxis, s.YAxis })
                    if (a != HMAxis.None && rb.AxisFields.TryGetValue(a, out var f) && Place(none, f, rb) != 'c') held.Add($"{p.Id} {a}={Read(none, f, rb)}");
        }
        check($"{descriptors} profiles: StandardAxes with its default values gives the report of no axes at all", differ.Count == 0, string.Join("; ", differ));
        check("no axis is listed as two controls", twice.Count == 0, string.Join(" ", twice));
        check("every listed stick and steering wheel rests in the middle", held.Count == 0, string.Join("; ", held));

        var downOf = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var line in Lines(Wire))
        {
            var c = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            downOf[c[0]] = c[1..].Select(w => w.Split(':')).Where(w => long.Parse(w[1]) > long.Parse(w[2])).Select(w => w[0]).ToHashSet();
        }
        foreach (var line in Lines(Pinned))
        {
            var c = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var p = ctx.GetProfile(c[0]);
            if (p == null) { check($"{c[0]}: in the catalog", false, ""); continue; }
            var rb = p.Inner.GetOrBuildReportBuilder();
            string Stick(int i) => p.Sticks.Count > i ? $"{p.Sticks[i].XAxis}/{p.Sticks[i].YAxis}" : "-";
            string Trigger(int i) => p.Triggers.Count > i ? p.Triggers[i].Axis.ToString() : "-";
            string got = $"{Stick(0)} {Stick(1)} {Trigger(0)} {Trigger(1)}", want = string.Join(' ', c[1..5]);
            check($"{c[0]}: the lists are {want}", got == want && p.Sticks.Count <= 2, $"got {got}, {p.Sticks.Count} sticks");
            var none = rb.BuildReport(null);
            var middle = c[5].Split(',').ToHashSet();
            var down = downOf.GetValueOrDefault(c[0]) ?? new HashSet<string>();
            var wrong = rb.AxisFields.Where(kv => Place(none, kv.Value, rb) != (middle.Contains(kv.Key.ToString()) ? 'c' : down.Contains(kv.Key.ToString()) ? 'h' : 'e')).Select(kv => $"{kv.Key}={Read(none, kv.Value, rb)}").ToList();
            check($"{c[0]}: at rest {c[5]} in the middle and the rest released", wrong.Count == 0 && middle.All(m => rb.AxisFields.Keys.Any(k => k.ToString() == m)), string.Join(" ", wrong));
        }

        // Released and pressed, on the wire. Any other profile's axes grow
        // with their value and are not in AxesThatCountDown.
        foreach (var line in Lines(Wire))
        {
            var c = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var p = ctx.GetProfile(c[0])!;
            var rb = p.Inner.GetOrBuildReportBuilder();
            var wrong = new List<string>();
            var none = rb.BuildReport(null);
            foreach (var w in c[1..].Select(w => w.Split(':')))
            {
                if (!Enum.TryParse<HMAxis>(w[0], out var axis) || !rb.AxisFields.TryGetValue(axis, out var f)) { wrong.Add($"{w[0]} is not in the descriptor"); continue; }
                long At(float v) => Read(rb.BuildReport(new Dictionary<HMAxis, float> { [axis] = v }), f, rb);
                long released = long.Parse(w[1]), pressed = long.Parse(w[2]);
                if (At(0f) != released || At(1f) != pressed || Read(none, f, rb) != released)
                    wrong.Add($"{axis} is {At(0f)} at 0, {At(1f)} at 1 and {Read(none, f, rb)} left out");
            }
            check($"{c[0]}: released and pressed read {string.Join(" ", c[1..])}", wrong.Count == 0, string.Join("; ", wrong));
        }
        var listed = new List<string>();
        foreach (var p in ctx.AllProfiles)
        {
            // By name, so the test also runs against a library without it.
            var got = (typeof(HMProfile).GetProperty("AxesThatCountDown")?.GetValue(p) as IReadOnlyList<HMAxis>)?.Select(a => a.ToString()).ToHashSet();
            var want = downOf.GetValueOrDefault(p.Id) ?? new HashSet<string>();
            if (got == null || !got.SetEquals(want)) listed.Add($"{p.Id} has {(got == null ? "no list" : string.Join(',', got))}");
        }
        check("HMProfile.AxesThatCountDown is those axes, and empty for every other profile", listed.Count == 0, $"{listed.Count} differ: {string.Join("; ", listed.Take(4))}");

        foreach (var line in Lines(Idle))
        {
            var c = line.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
            Whole(ctx, check, c[0], new Dictionary<HMAxis, float>(), "nobody touches it", c[1]);
        }
        foreach (var line in Lines(Moved))
        {
            var c = line.Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
            var axes = c[1].Split(',').Select(a => a.Split('=')).ToDictionary(a => Enum.Parse<HMAxis>(a[0]), a => float.Parse(a[1], System.Globalization.CultureInfo.InvariantCulture));
            Whole(ctx, check, c[0], axes, c[1], c[2]);
        }
        var words = Paddles.Split(new[] { ' ', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
        var paddles = new List<string>();
        for (int i = 0; i < words.Length; i += 3)
        {
            var s = ctx.GetProfile(words[i])?.AsWheel()?.Shifters;
            string got = $"{s?.FirstOrDefault(x => x.Kind == HMShifterKind.PaddleLeft)?.ButtonIndex} {s?.FirstOrDefault(x => x.Kind == HMShifterKind.PaddleRight)?.ButtonIndex}";
            if (got != $"{words[i + 1]} {words[i + 2]}") paddles.Add($"{words[i]} has {got}, not {words[i + 1]} {words[i + 2]}");
        }
        check($"the left and right paddle of {words.Length / 3} wheels are the buttons the real ones send", paddles.Count == 0, string.Join("; ", paddles));

        foreach (var line in Lines(Buttons))
        {
            var c = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var layout = ctx.GetProfile(c[0])?.Layout;
            var named = layout switch
            {
                HMGamepadLayout g => g.FaceButtons.Concat(g.ShoulderButtons).Concat(g.SystemButtons).Concat(g.ExtraButtons)
                    .Select(b => (b.Role == HMButtonRole.Unknown ? b.Label : b.Role.ToString(), b.ButtonIndex))
                    .Concat(g.Sticks.Where(s => s.ClickButton != null).Select(s => ((string?)$"{s.Side}Stick", s.ClickButton!.Value))),
                HMArcadeStickLayout a => a.FaceButtons.Concat(a.SystemButtons).Select(b => (b.Role == HMButtonRole.Unknown ? b.Label : b.Role.ToString(), b.ButtonIndex)),
                HMDancePadLayout d => d.Pads.Values.Concat(d.SystemButtons).Select(b => (b.Role == HMButtonRole.Unknown ? b.Label : b.Role.ToString(), b.ButtonIndex)),
                HMHotasLayout h => h.StickButtons.Concat(h.ThrottleButtons).Select(b => (b.Role == HMButtonRole.Unknown ? b.Label : b.Role.ToString(), b.ButtonIndex)),
                _ => Array.Empty<(string?, int)>(),
            };
            var got = named.ToLookup(b => b.Item1 ?? "", b => b.Item2);
            var wrong = c[1..].Select(w => w.Split('=')).Where(w => got[w[0]].Count() != 1 || got[w[0]].First() != int.Parse(w[1])).Select(w => $"{w[0]} is {string.Join(",", got[w[0]])}, not {w[1]}").ToList();
            check($"{c[0]}: the layout numbers {c.Length - 1} buttons as the real one does", wrong.Count == 0, string.Join("; ", wrong));
        }
        try { HighButtons(ctx, check); }
        catch (Exception e) when (e is MissingMethodException or MissingFieldException) { check("a program can press buttons past the 32nd", false, "the library has no field for them"); }
    }

    /// <summary>Every button past the 32nd sets its own bit of the report
    /// and no other, and a bit past the last button sets none.</summary>
    static void HighButtons(HMContext ctx, Action<string, bool, string> check)
    {
        foreach (var (id, count) in new[] { ("saitek-x52", 34), ("logitech-g-pro-ps", 92), ("logitech-g-pro-xbox", 92) })
        {
            var p = ctx.GetProfile(id)!;
            var rb = p.Inner.GetOrBuildReportBuilder();
            var none = rb.BuildReport(null);
            var wrong = new List<string>();
            for (int b = 32; b < 96; b++)
            {
                var got = rb.BuildReport(null, highButtons: 1ul << (b - 32));
                var set = Enumerable.Range(0, got.Length * 8).Where(i => ((got[i / 8] ^ none[i / 8]) >> (i % 8) & 1) != 0).ToList();
                if (b < count ? set.Count != 1 || set[0] != rb.Buttons[b].BitOffset || rb.Buttons[b].Usage != b + 1 : set.Count != 0) wrong.Add($"button {b + 1} sets {set.Count} bits");
            }
            check($"{id}: HighButtons presses buttons 33 to {count}", p.ButtonCount == count && wrong.Count == 0, $"{p.ButtonCount} buttons; {string.Join("; ", wrong.Take(4))}");
        }
    }

    /// <summary>Reports a program sends, as Windows' HID driver hands them
    /// to a reader. Without axes the state is the default one, and high= is
    /// <see cref="HMGamepadState.HighButtons"/>.</summary>
    internal const string OnTheWire = @"
        logitech-g29          -                                           08 00 00 00 00 80 FF FF FF 80 80 04
        logitech-g29          Z=1                                         08 00 00 00 00 80 00 FF FF 80 80 04
        saitek-x52            -                                           00 04 20 80 FF 00 00 00 00 00 00 00 00 88
        saitek-x52            Z=1,MoveRightLeft=1,MoveUpDown=0,high=3     00 04 20 80 00 00 00 00 00 00 00 00 03 0F
        sega-mega-drive-mini  X=0                                         01 7F 7F 00 7F 0F 00 00";

    internal static string[] Lines(string table) => table.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

    /// <summary>The report of <paramref name="axes"/>, byte for byte.</summary>
    static void Whole(HMContext ctx, Action<string, bool, string> check, string id, Dictionary<HMAxis, float> axes, string when, string want)
    {
        var p = ctx.GetProfile(id)!;
        var got = p.Inner.GetOrBuildReportBuilder().BuildReport(axes);
        foreach (var d in p.Inner.InputDefaults ?? new()) got[d.Byte] = (byte)d.Value;
        int at = 0;
        var wrong = new List<string>();
        foreach (var w in want.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (w[0] == '~')
            {
                int v = Convert.ToInt32(w[3..5] + w[1..3], 16), g = at + 1 < got.Length ? got[at] | got[at + 1] << 8 : -1;
                if (Math.Abs(v - g) > 128) wrong.Add($"byte {at} holds {g}, not {v}");
                at += 2;
                continue;
            }
            if (w != ".." && (at >= got.Length || got[at] != Convert.ToByte(w, 16))) wrong.Add($"byte {at} is {(at < got.Length ? got[at].ToString("X2") : "past the end")}, not {w}");
            at++;
        }
        if (at != got.Length) wrong.Add($"{got.Length} bytes, not {at}");
        check($"{id}: the report is the real one's, {when}", wrong.Count == 0, string.Join("; ", wrong));
    }

    /// <summary>'c' in the middle of the field's range, 'e' at its low end,
    /// 'h' at its high end, '-' elsewhere.</summary>
    static char Place(byte[] report, HidReportBuilder.InputField f, HidReportBuilder rb)
    {
        long v = Read(report, f, rb);
        return Math.Abs(2 * v - f.LogicalMin - f.LogicalMax) <= 1 ? 'c' : v == f.LogicalMin ? 'e' : v == f.LogicalMax ? 'h' : '-';
    }

    static long Read(byte[] report, HidReportBuilder.InputField f, HidReportBuilder rb)
    {
        int bit = f.BitOffset + (rb.InputReportId != 0 ? 8 : 0);
        long v = 0;
        for (int i = 0; i < f.BitSize; i++) if ((report[(bit + i) / 8] & (1 << ((bit + i) % 8))) != 0) v |= 1L << i;
        if (f.LogicalMin < 0 && (v & (1L << (f.BitSize - 1))) != 0) v -= 1L << f.BitSize;
        return v;
    }
}
