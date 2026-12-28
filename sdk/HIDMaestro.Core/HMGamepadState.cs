using System;
using System.Collections.Generic;

namespace HIDMaestro;

/// <summary>
/// Abstract gamepad state pushed to a virtual controller. The SDK translates
/// this into the profile's native HID report format using the descriptor
/// the consumer doesn't need to know whether the target is a DualSense, an
/// Xbox 360, an arcade stick, a wheel, or a flight stick.
///
/// <para>v1.3.9: single unified <see cref="Axes"/> dictionary keyed by
/// <see cref="HMAxis"/> drives every analog input the descriptor declares.
/// Discovery: <see cref="HMProfile.Sticks"/> and
/// <see cref="HMProfile.Triggers"/> enumerate which axes the profile
/// exposes; the consumer writes <c>state.Axes[stick.XAxis] = value</c>.
/// No special-cased stick/trigger slots, no two-range convention. Buttons
/// stay as the <see cref="HMButton"/> bitmask (mapped via the profile's
/// ButtonMap). Sensor surface (touchpad, IMU, battery) keeps its native
/// representation since those aren't analog axes in the HMAxis sense.</para>
/// </summary>
public struct HMGamepadState
{
    /// <summary>Drive any descriptor-declared analog axis by HID usage.
    /// Each value normalizes to <c>[0.0 .. 1.0]</c>; the SDK scales into
    /// the descriptor field's <c>LogicalMin..LogicalMax</c>. A stick, a
    /// steering wheel and a rudder are centered at <c>0.5</c>, and rest
    /// there when the consumer doesn't write them. A trigger, a pedal, a
    /// throttle and a slider are at <c>0.0</c> released or idle, where they
    /// rest, and at <c>1.0</c> pressed or full. Where the real device counts
    /// one of them down, as the Logitech G29 does its pedals, the SDK sends
    /// the high end for <c>0.0</c>
    /// (<see cref="HMProfile.AxesThatCountDown"/>).
    ///
    /// <para>Discovery: <see cref="HMProfile.Sticks"/> /
    /// <see cref="HMProfile.Triggers"/> list which axes this profile
    /// exposes and what role each serves. Consumers iterate those lists
    /// and write <c>state.Axes[entry.Axis] = value</c>.</para>
    ///
    /// <para>Null on the hot path is free: the encoder skips the dict
    /// walk entirely when no axis has been written. Allocate once and
    /// reuse.</para></summary>
    public Dictionary<HMAxis, float>? Axes;

    /// <summary>Pressed buttons as a bitmask. Mapped to descriptor button
    /// indices via the profile's <see cref="HMProfile.ButtonMap"/> (Sony
    /// profiles remap so <c>HMButton.A</c> → Cross, etc.).</summary>
    public HMButton Buttons;

    /// <summary>Buttons 33 to 96 of a controller that has more than 32, as
    /// <see cref="HMProfile.ButtonCount"/> says: bit 0 is button 33, bit 1
    /// is button 34. The Saitek X52's scroll wheel is its buttons 33 and
    /// 34. A bit past the last button is ignored.</summary>
    public ulong HighButtons;

    /// <summary>Octant direction (8 cardinal+diagonal positions). Use this
    /// for XInput-style or 8-way gamepad sources. For higher-resolution
    /// hat targets (flight sticks, HOTAS), see <see cref="HatDegrees"/>,
    /// <see cref="HatHundredths"/>, or <see cref="HatRaw"/>.</summary>
    public HMHat Hat;

    /// <summary>Continuous angle in degrees, 0 = North, clockwise. The encoder
    /// normalizes to [0, 360) and snaps to the nearest descriptor position.
    /// Use when the source produces an angle. Takes priority over
    /// <see cref="HatHundredths"/>, <see cref="HatRaw"/>, and <see cref="Hat"/>
    /// when set.</summary>
    public float? HatDegrees;

    /// <summary>Angle in hundredths of a degree, 0..35999. Same effect as
    /// <see cref="HatDegrees"/>, for a source that counts in hundredths, as
    /// vJoy's continuous POV does. vJoy's -1 is no direction: leave the field
    /// null for it. Used when <see cref="HatDegrees"/> is null; takes
    /// priority over <see cref="HatRaw"/> and <see cref="Hat"/>.</summary>
    public int? HatHundredths;

    /// <summary>Raw value written directly into the descriptor's hat field,
    /// clamped to the descriptor's LogicalMin..LogicalMax. Use only when you
    /// have queried <see cref="HMProfile.HatLogicalMin"/> /
    /// <see cref="HMProfile.HatLogicalMax"/> and want exact bits. Used when
    /// both angle fields are null; takes priority over <see cref="Hat"/>.</summary>
    public ushort? HatRaw;

    // ── Touchpad (Sony two-finger packet) ─────────────────────────────────

    /// <summary>True when finger 0 is touching the touchpad.</summary>
    public bool TouchpadFinger0Active;

    /// <summary>Finger 0 X coordinate, 0..1919 (DualSense / DS4 native range).</summary>
    public ushort TouchpadFinger0X;

    /// <summary>Finger 0 Y coordinate, 0..1079 (DualSense / DS4 native range).</summary>
    public ushort TouchpadFinger0Y;

    /// <summary>Finger 0 tracking ID (7 bits, 0..127). Increments per new
    /// touch. Bit 7 (0x80) is the firmware "lifted" flag: encoder OR's
    /// it with the active flag automatically when <see cref="TouchpadFinger0Active"/>
    /// is false.</summary>
    public byte TouchpadFinger0Id;

    /// <summary>True when finger 1 is touching the touchpad.</summary>
    public bool TouchpadFinger1Active;

    /// <summary>Finger 1 X coordinate, 0..1919.</summary>
    public ushort TouchpadFinger1X;

    /// <summary>Finger 1 Y coordinate, 0..1079.</summary>
    public ushort TouchpadFinger1Y;

    /// <summary>Finger 1 tracking ID (7 bits).</summary>
    public byte TouchpadFinger1Id;

    // A trackpad that measures how hard it is pressed reports a pressure
    // beside each contact. Profiles with a uint16-pressure field (the
    // Steam Deck and the Steam Controller 2, whose two pads are finger 0
    // and finger 1) send these, by the same rule as the pressure-sensitive
    // buttons below: a pressure of 0 on an active finger is sent as full
    // pressure, so a consumer that only knows touch still presses fully. A
    // nonzero pressure is sent as given, whether or not the finger is
    // active. NaN reads as 0, and a value outside 0 to 1 is clamped.

    /// <summary>Finger 0 pressure, 0 to 1, for a profile with a
    /// uint16-pressure field. 0 on an active finger sends full pressure, so
    /// a consumer that only knows touch still presses fully. A nonzero
    /// pressure is sent as given, whether or not the finger is active. NaN
    /// reads as 0, and a value outside 0 to 1 is clamped.</summary>
    public float TouchpadFinger0Pressure;

    /// <summary>Finger 1 pressure, 0 to 1, for a profile with a
    /// uint16-pressure field. 0 on an active finger sends full pressure, so
    /// a consumer that only knows touch still presses fully. A nonzero
    /// pressure is sent as given, whether or not the finger is active. NaN
    /// reads as 0, and a value outside 0 to 1 is clamped.</summary>
    public float TouchpadFinger1Pressure;

    /// <summary>Monotonic touchpad packet counter, intended to increment per
    /// touch event. The DualShock 4 profiles send it in the touch report's
    /// packet-counter byte (USB byte 34, Bluetooth byte 36), the
    /// <c>touchpadPacketCounter</c> semantic. SDL and Linux ignore that
    /// byte, so 0 is harmless.</summary>
    public byte TouchpadPacketCounter;

    // ── IMU (raw firmware units) ──────────────────────────────────────────
    //
    // The Sony profiles read these: the DualSense, DualShock 4 and
    // DualShock 3 families copy them to the wire as they are. Every other
    // profile with motion reads the calibrated channel below.

    /// <summary>Gyro pitch, signed 16-bit. Raw firmware units (no calibration).</summary>
    public short GyroPitch;

    /// <summary>Gyro yaw, signed 16-bit.</summary>
    public short GyroYaw;

    /// <summary>Gyro roll, signed 16-bit.</summary>
    public short GyroRoll;

    /// <summary>Accelerometer X, signed 16-bit.</summary>
    public short AccelX;

    /// <summary>Accelerometer Y, signed 16-bit.</summary>
    public short AccelY;

    /// <summary>Accelerometer Z, signed 16-bit.</summary>
    public short AccelZ;

    /// <summary>Sensor packet timestamp in 1/3 µs ticks, so microseconds
    /// times 3. That is the DualSense's own unit (SDL_hidapi_ps5.c "Sensor
    /// timestamp is in 0.33us units"). It is 32 bits wide and rolls over.
    /// Maps to the <c>sensorTimestamp</c>
    /// semantic. The DualSense profiles send it as is. The DualShock 4
    /// profiles divide it by 16 into that pad's 16/3 µs ticks, and while it
    /// is 0 they stamp each report with the time since the controller's
    /// first report instead, so their timestamp always advances.</summary>
    public uint SensorTimestamp;

    // ── IMU (calibrated physical units) ───────────────────────────────────
    //
    // The motion channel of the Switch Pro, Switch 2 Pro composite, PS Move,
    // Steam Deck, Steam Controller and Steam Controller 2 profiles (issue
    // #33, issue #72). Accel in g, gyro in deg/s.
    //
    // Frame: the SDL-STANDARD sensor frame, the cross-controller
    // convention SDL normalizes every pad to ("shuffled to match
    // PlayStation controllers ... users will want consistent axis
    // mappings across devices", SDL_hidapi_switch.c SendSensorUpdate).
    // With the controller held flat, sticks up: +X right, +Y up through
    // the top face (~+1.0 g at rest), +Z toward the player. Gyro is
    // angular velocity, right-hand rule around the same axes.
    //
    // Consumers that read motion FROM SDL (PadForge's MotionSnapshot)
    // submit those values verbatim. The profile's fields own the
    // conversion to each wire's native frame and units (Switch Pro: its
    // stateBlock permutes SDL->wire and scales g x 4096,
    // deg/s x 13371/936), so an SDL-reading consumer's vector
    // round-trips bit-consistent to SDL on the client side. Distinct
    // from the RAW shorts above, which carry Sony-firmware units and which
    // these profiles do not read.

    /// <summary>Accelerometer X in g (SDL sensor frame: + right).</summary>
    public float AccelGX;

    /// <summary>Accelerometer Y in g (SDL sensor frame: + up; ~1.0 at
    /// rest, flat on a table).</summary>
    public float AccelGY;

    /// <summary>Accelerometer Z in g (SDL sensor frame: + toward the
    /// player).</summary>
    public float AccelGZ;

    /// <summary>Gyro X in deg/s (right-hand rule around accel X:
    /// pitch-up positive).</summary>
    public float GyroDpsX;

    /// <summary>Gyro Y in deg/s (yaw-left positive).</summary>
    public float GyroDpsY;

    /// <summary>Gyro Z in deg/s (roll toward the player's left,
    /// positive).</summary>
    public float GyroDpsZ;

    // ── Pressure-sensitive buttons ────────────────────────────────────────
    //
    // A DualShock 3 measures how hard ten of its buttons are pressed, 0
    // (released) to 255 (fully pressed). Its L2 and R2 pressures are the
    // trigger axes. Profiles that carry pressure (dualshock-3 and the
    // dualshock-3-full persona) send these. A pressure of 0 on a button
    // that Buttons or Hat marks as pressed is sent as 255, so a consumer
    // that only knows digital state still presses the button fully. A
    // nonzero pressure is sent as given, whether or not the button is
    // pressed.

    /// <summary>Cross (<see cref="HMButton.A"/>) pressure, 0..255.</summary>
    public byte PressureA;

    /// <summary>Circle (<see cref="HMButton.B"/>) pressure, 0..255.</summary>
    public byte PressureB;

    /// <summary>Square (<see cref="HMButton.X"/>) pressure, 0..255.</summary>
    public byte PressureX;

    /// <summary>Triangle (<see cref="HMButton.Y"/>) pressure, 0..255.</summary>
    public byte PressureY;

    /// <summary>L1 (<see cref="HMButton.LeftBumper"/>) pressure, 0..255.</summary>
    public byte PressureLeftBumper;

    /// <summary>R1 (<see cref="HMButton.RightBumper"/>) pressure, 0..255.</summary>
    public byte PressureRightBumper;

    /// <summary>D-pad up pressure, 0..255. Pressed means <see cref="Hat"/>
    /// includes up.</summary>
    public byte PressureDpadUp;

    /// <summary>D-pad right pressure, 0..255.</summary>
    public byte PressureDpadRight;

    /// <summary>D-pad down pressure, 0..255.</summary>
    public byte PressureDpadDown;

    /// <summary>D-pad left pressure, 0..255.</summary>
    public byte PressureDpadLeft;

    // ── Battery + housekeeping ────────────────────────────────────────────

    /// <summary>Battery capacity, 0..10 (Sony firmware convention). Profiles
    /// that emit a 0..100 percentage scale via the <c>uint8</c> field type
    /// should pre-scale before populating; the codec writes the byte verbatim.
    ///
    /// <para>A program with no battery to report leaves this at 0 and both
    /// flags off, and a DualShock 4 or DualSense then shows a full charge.
    /// From the first state that carries a value on, a level above 0,
    /// <see cref="BatteryCharging"/> or <see cref="BatteryFull"/>, every
    /// state goes out as given, a level of 0 included.</para></summary>
    public byte BatteryLevel;

    /// <summary>Battery is currently charging.</summary>
    public bool BatteryCharging;

    /// <summary>Battery is at full charge (some pads emit a separate "full" bit
    /// in addition to the charging bit).</summary>
    public bool BatteryFull;

    /// <summary>Microphone is muted at the firmware level (DS5 only).</summary>
    public bool MicMuted;

    /// <summary>Headphones detected on the 3.5 mm jack.</summary>
    public bool HeadphonesConnected;
}

/// <summary>Static helpers for populating <see cref="HMGamepadState.Axes"/>
/// from the canonical "left stick X/Y, right stick X/Y, LT, RT" 6-slot
/// convention. Resolves the actual HID axes from
/// <see cref="HMProfile.Sticks"/> / <see cref="HMProfile.Triggers"/> so the
/// caller doesn't have to know whether the active profile's left stick is
/// X+Y or Rx+Ry. All values are <c>[0..1]</c> (0.5 = center on signed axes;
/// 0.0 = released on triggers).</summary>
public static class HMGamepadStateHelpers
{
    /// <summary>Produce a fresh axes dict from the 6-slot convention. For
    /// hot paths, allocate the dict once and update entries by axis key
    /// directly via <see cref="HMProfile.Sticks"/>/<see cref="HMProfile.Triggers"/>
    /// lookups; this helper exists for tests, demos, and one-shot frames
    /// where ergonomics matter more than allocation.</summary>
    public static Dictionary<HMAxis, float> StandardAxes(
        HMProfile profile,
        float leftStickX = 0.5f, float leftStickY = 0.5f,
        float rightStickX = 0.5f, float rightStickY = 0.5f,
        float leftTrigger = 0.0f, float rightTrigger = 0.0f)
    {
        var axes = new Dictionary<HMAxis, float>();
        var sticks = profile.Sticks;
        var triggers = profile.Triggers;
        // A value at rest, 0.5 for a stick and 0 for a trigger, leaves its
        // axis at rest, and one at its end puts the axis there. The two
        // differ on a wheel's clutch, listed as its stick's Y, which rests
        // at 0, and on a rudder, listed as a trigger, which rests at its
        // center. The first value written to an axis stays.
        void Write(HMAxis axis, float value, float rest)
        {
            if (axis == HMAxis.None) return;
            double at = profile.RestOf(axis) ?? rest;
            axes.TryAdd(axis, at == rest ? value : at > rest ? 0.5f + value / 2 : Math.Max(0f, 2 * value - 1));
        }
        void Stick(HMAxis axis, float value) => Write(axis, value, 0.5f);
        if (sticks.Count > 0) { Stick(sticks[0].XAxis, leftStickX); Stick(sticks[0].YAxis, leftStickY); }
        if (sticks.Count > 1) { Stick(sticks[1].XAxis, rightStickX); Stick(sticks[1].YAxis, rightStickY); }
        // A trigger value never lands on an axis a stick holds: a profile
        // whose layout declares no triggers and whose right stick sits on
        // the canonical trigger axes (switch-pro-usb, logitech-f310: Z and
        // Rz) keeps its right stick, and the trigger values go nowhere.
        // dualshock-3's axisMap names Rx and Ry for its triggers, axes no
        // stick holds, so its trigger values go there and its report sends
        // them as L2 and R2.
        void Trigger(HMAxis axis, float value)
        {
            foreach (var s in sticks) if (s.XAxis == axis || s.YAxis == axis) return;
            Write(axis, value, 0f);
        }
        if (triggers.Count > 0) Trigger(triggers[0].Axis, leftTrigger);
        if (triggers.Count > 1) Trigger(triggers[1].Axis, rightTrigger);
        // A profile whose descriptor is an opaque vendor blob declares no
        // sticks or triggers at all (every Valve state packet), so the loops
        // above write nothing and the caller submits an empty dict. The
        // controller then centers all six analog inputs and the device looks
        // alive but frozen. Fall back to the canonical usages, which is what
        // SubmitState resolves against in the same situation: the axes the
        // profile's axisMap names, as a guitar's names Slider and Rz for its
        // whammy bar and tilt, else X, Y, Rx and Ry.
        if (sticks.Count == 0)
        {
            void Named(string role, HMAxis usual, float value) =>
                Stick(HMController.ResolveCanonicalAxis(profile.Inner.AxisMap, role, usual), value);
            Named("leftstickx", HMAxis.X, leftStickX);   Named("leftsticky", HMAxis.Y, leftStickY);
            Named("rightstickx", HMAxis.Rx, rightStickX); Named("rightsticky", HMAxis.Ry, rightStickY);
        }
        // The trigger axes are the ones SubmitState reads: the profile's
        // axisMap roles when it names them, else Z and Rz. The Switch 2 Pro
        // profiles put their right stick on Rx and Rz and map the right
        // trigger to Ry, so writing Rz here would overwrite the stick's Y
        // (issue #66).
        if (triggers.Count == 0)
        {
            Trigger(HMController.ResolveCanonicalAxis(profile.Inner.AxisMap, "lefttrigger", HMAxis.Z), leftTrigger);
            Trigger(HMController.ResolveCanonicalAxis(profile.Inner.AxisMap, "righttrigger", HMAxis.Rz), rightTrigger);
        }
        return axes;
    }
}

/// <summary>HID-usage-addressable analog axes. Values encode the (UsagePage,
/// Usage) pair as <c>(page &lt;&lt; 8) | usage</c> so consumers can switch
/// directly on a descriptor's declared usages.
///
/// <para>Generic Desktop (page 0x01): X, Y, Z, Rx, Ry, Rz are standard stick
/// and trigger usages. Slider, Dial, Wheel cover throttle quadrants and
/// steering. Vx-Vno are the velocity/relative usages (HM uses Vx/Vy as
/// the hidden separate-trigger pair the WGI Xbox path needs).</para>
///
/// <para>Simulation Controls (page 0x02): the analog flight/automotive/
/// marine/cycling control set. Anything declared as an Input axis can be
/// driven through <see cref="HMGamepadState.Axes"/>.</para>
///
/// <para>Game Controls (page 0x05): the two directions of the mini stick on
/// the Saitek X52's throttle.</para></summary>
public enum HMAxis : ushort
{
    None = 0,

    // Generic Desktop (page 0x01)
    X       = 0x0130,
    Y       = 0x0131,
    Z       = 0x0132,
    Rx      = 0x0133,
    Ry      = 0x0134,
    Rz      = 0x0135,
    Slider  = 0x0136,
    Dial    = 0x0137,
    Wheel   = 0x0138,
    Hat     = 0x0139,    // Hat Switch (POV / d-pad). Not analog itself but referenced
                          // by layouts as the dpad/hat field's HID-usage handle.
    Vx      = 0x0140,
    Vy      = 0x0141,
    Vz      = 0x0142,
    Vbrx    = 0x0143,
    Vbry    = 0x0144,
    Vbrz    = 0x0145,
    Vno     = 0x0146,

    // Simulation Controls (page 0x02)
    Aileron          = 0x02B0,
    AileronTrim      = 0x02B1,
    AntiTorque       = 0x02B2,
    CollectiveControl= 0x02B5,
    DiveBrake        = 0x02B6,
    Elevator         = 0x02B8,
    ElevatorTrim     = 0x02B9,
    Rudder           = 0x02BA,
    Throttle         = 0x02BB,
    LandingGear      = 0x02BE,
    ToeBrake         = 0x02BF,
    WingFlaps        = 0x02C3,
    Accelerator      = 0x02C4,
    Brake            = 0x02C5,
    Clutch           = 0x02C6,
    Shifter          = 0x02C7,
    Steering         = 0x02C8,
    TurretDirection  = 0x02C9,
    BarrelElevation  = 0x02CA,
    DivePlane        = 0x02CB,
    Ballast          = 0x02CC,
    BicycleCrank     = 0x02CD,
    HandleBars       = 0x02CE,
    FrontBrake       = 0x02CF,
    RearBrake        = 0x02D0,

    // Game Controls (page 0x05)
    MoveRightLeft    = 0x0524,
    MoveUpDown       = 0x0526,
}

/// <summary>Standard gamepad button bitmask. Profile-specific renames (Cross/A, Circle/B,
/// Square/X, Triangle/Y) are handled by the SDK based on the active profile.</summary>
[Flags]
public enum HMButton : uint
{
    None         = 0,
    A            = 1u << 0,
    B            = 1u << 1,
    X            = 1u << 2,
    Y            = 1u << 3,
    LeftBumper   = 1u << 4,
    RightBumper  = 1u << 5,
    Back         = 1u << 6,   // Select / Share / View
    Start        = 1u << 7,   // Options / Menu
    LeftStick    = 1u << 8,   // L3
    RightStick   = 1u << 9,   // R3
    Guide        = 1u << 10,  // Xbox / PS / Home
    Touchpad     = 1u << 11,  // PS touchpad click (DualShock 4 / DualSense)
    Share        = 1u << 12,  // Xbox Series Share button (not present on earlier Xbox or Sony)

    // Rear paddles. Named by side rather than by number because the pads
    // that have them (Switch 2 Pro's GR/GL, DualSense Edge's back
    // buttons, Xbox Elite) agree on side and disagree on numbering. SDL
    // uses the same split, SDL_GAMEPAD_BUTTON_RIGHT_PADDLE1 /
    // LEFT_PADDLE1.
    RightPaddle  = 1u << 13,
    LeftPaddle   = 1u << 14,

    // Vendor-extra slot with no cross-vendor meaning: the Switch 2
    // family's C button (opens GameChat), and the DualSense's mic mute.
    // SDL models both the same way, as SDL_GAMEPAD_BUTTON_MISC1 rather
    // than as one of the standard gamepad roles.
    Misc1        = 1u << 15,

    // Second paddle pair: the DualSense Edge's front Fn buttons and the
    // Steam Deck's and Steam Controller's lower rear buttons (R5 / L5, while the
    // upper R4 / L4 are the first pair). Same side-naming rationale as the
    // first pair. SDL folds these into SDL_GAMEPAD_BUTTON_RIGHT_PADDLE2 /
    // LEFT_PADDLE2.
    RightPaddle2 = 1u << 16,
    LeftPaddle2  = 1u << 17,

    // Two-trackpad controllers (Steam Deck, Steam Controller, Steam
    // Controller 2). The left pad's click is Touchpad, the button SDL maps
    // to SDL_GAMEPAD_BUTTON_TOUCHPAD on the Deck and the Steam Controller 2.
    // LeftTouchpad names the same bit. The right pad's click is SDL's
    // SDL_GAMEPAD_BUTTON_MISC2 on those two.
    RightTouchpad = 1u << 18,

    // Capacitive touch, which SDL reports as SDL_GamepadCapSenseType
    // rather than as buttons: the thumbstick tops on the Steam Deck and the
    // Steam Controller 2, the grips on the Steam Controller 2.
    LeftStickTouch  = 1u << 19,
    RightStickTouch = 1u << 20,
    LeftGripTouch   = 1u << 21,
    RightGripTouch  = 1u << 22,

    // A trigger's own digital click, apart from its analog travel. The
    // GameCube controller's L and R report both: the analog value, and a
    // click once the trigger bottoms out. A profile names these where its
    // report carries the click, and the axis stays the analog value.
    LeftTriggerClick  = 1u << 23,
    RightTriggerClick = 1u << 24,

    // The left trackpad's click on a two-trackpad controller.
    LeftTouchpad = Touchpad,

    // Aliases for clarity when programming against PlayStation profiles
    Cross    = A,
    Circle   = B,
    Square   = X,
    Triangle = Y,
}

/// <summary>D-pad / hat-switch direction. The SDK encodes this into whatever the profile's
/// descriptor declares (4-bit hat, individual buttons, etc.).</summary>
public enum HMHat : byte
{
    None      = 0,
    North     = 1,
    NorthEast = 2,
    East      = 3,
    SouthEast = 4,
    South     = 5,
    SouthWest = 6,
    West      = 7,
    NorthWest = 8,
}
