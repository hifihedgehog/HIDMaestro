using System;

namespace HIDMaestro;

/// <summary>
/// Block Load Status values per HID PID 1.0 §5.5. Returned to the host in the
/// Block Load Report's <c>LoadStatus</c> field after a Create New Effect
/// request. Consumers pass this to
/// <see cref="HMController.PublishPidBlockLoad(byte, PidLoadStatus, ushort)"/>.
/// </summary>
public enum PidLoadStatus : byte
{
    /// <summary>Effect block was successfully allocated.</summary>
    Success = 1,

    /// <summary>Effect block could not be allocated because the device's
    /// effect pool is full. The host should fail or retry the create.</summary>
    Full = 2,

    /// <summary>Effect block allocation failed for some other reason.</summary>
    Error = 3,
}

/// <summary>
/// PID State report flags per HID PID 1.0 §5.8: the device's force feedback
/// state, and whether the effect the report names is playing. A program passes
/// them to <see cref="HMController.PublishPidState(byte, PidStateFlags)"/>.
/// </summary>
[Flags]
public enum PidStateFlags : byte
{
    /// <summary>No flags set.</summary>
    None = 0,

    /// <summary>Device is paused: effects are suspended but not freed.</summary>
    DeviceIsPaused = 1 << 0,

    /// <summary>Actuators are enabled; the device can render force.</summary>
    ActuatorsEnabled = 1 << 1,

    /// <summary>Safety switch is engaged: the device must not render force.</summary>
    SafetySwitch = 1 << 2,

    /// <summary>Actuator override switch is engaged.</summary>
    ActuatorOverrideSwitch = 1 << 3,

    /// <summary>Actuator power is on.</summary>
    ActuatorPower = 1 << 4,

    /// <summary>The effect the state names is playing. Clear it when the
    /// effect is stopped or has run its time.</summary>
    EffectPlaying = 1 << 5,
}

/// <summary>The PID Block Load Report as the driver last filled it, for the
/// most recent Create New Effect on the controller. Returned by
/// <see cref="HMController.GetCurrentPidBlockLoad"/>.</summary>
public readonly struct HMPidBlockLoad
{
    /// <summary>Effect Block Index (1..N) the driver allocated. 0 means
    /// no effect has been created yet. With <see cref="LoadStatus"/> Full it
    /// is the number past the pool's last, which no effect has.</summary>
    public byte EffectBlockIndex { get; }

    /// <summary>Result per HID PID 1.0 §5.5: Success/Full/Error.</summary>
    public PidLoadStatus LoadStatus { get; }

    /// <summary>RAM pool bytes still free after the driver's last
    /// allocation.</summary>
    public ushort RAMPoolAvailable { get; }

    internal HMPidBlockLoad(byte ebi, byte status, ushort ram)
    {
        EffectBlockIndex = ebi;
        LoadStatus = (PidLoadStatus)status;
        RAMPoolAvailable = ram;
    }
}
