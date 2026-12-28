using System;
using System.Collections.Generic;
using System.Linq;
using HIDMaestro.Internal;
using HIDMaestro.Internal.Usbip;

namespace HIDMaestro;

/// <summary>The audio surfaces of a composite USB controller (issue #39).
/// Non-null on <see cref="HMController.UsbAudio"/> only when the profile
/// runs on the USB/IP backend; every UMDF2 controller leaves it null.
///
/// <para>Two directions, shaped like the existing state surfaces:
/// <see cref="Output"/> is host-to-consumer (the game renders to the
/// controller's audio endpoint; the SDK delivers the PCM windows,
/// channel-role map attached, so channels 3/4's voice-coil haptic lanes
/// are addressable without decoding USB Audio Class topology), and
/// <see cref="Microphone"/> is consumer-to-host (feed PCM; the backend
/// streams it to whatever is recording, silence when the buffer runs
/// dry).</para>
///
/// <para>FramesSubmitted and FramesReceived fire on the audio pump, which
/// paces the stream, so their handlers must be quick, the same contract as
/// <see cref="HMController.OutputReceived"/>. ControlChanged and both
/// StreamingChanged events fire on the device's audio event thread, in the
/// order the host made the changes. Handlers must be thread-safe.</para></summary>
public sealed class HMUsbAudio
{
    /// <summary>The render direction: speaker plus haptic channels.</summary>
    public HMAudioOutput Output { get; }

    /// <summary>The capture direction: the emulated microphone.</summary>
    public HMMicrophoneInput Microphone { get; }

    /// <summary>Raised when the host writes a UAC control (volume or mute
    /// on either feature unit). Windows drives these from the volume
    /// mixer and the recording control panel. Raised on the device's audio
    /// event thread, in the order the host made the changes, together with
    /// the streams' StreamingChanged. A handler that takes its time delays
    /// the events after it and no transfer: the device goes on answering
    /// the host. Meanwhile a newer write to a control replaces the one of
    /// that control still waiting, so a handler gets each control's latest
    /// value, not every value between. Stream changes are never merged, so
    /// while a handler blocks the changes waiting are at most one per
    /// control (mute and volume of each feature unit) plus every stream
    /// open and park the host makes meanwhile. A change the host made
    /// before the controller is disposed is still raised, after Dispose
    /// returns if a handler is still running then. Dispose waits for a
    /// running handler 500 ms at most. A process out of threads or memory
    /// may fail to start the audio event thread. A change then waits until
    /// the next change or Dispose starts it, and Dispose drops what is
    /// waiting if it cannot start the thread either. A change the process
    /// has no memory left to queue is dropped. Under HIDMAESTRO_DIAG=1 the
    /// diagnostic log records each of these. An exception a handler throws
    /// is caught and dropped.</summary>
    public event EventHandler<HMAudioControlChangedEventArgs>? ControlChanged;

    private readonly Dictionary<byte, string> _unitFunctions = new();
    private readonly UsbAudioEngine _engine;

    /// <summary>True on a thread that raises this device's audio
    /// events.</summary>
    internal bool RunsOnCurrentThread => _engine.RunsOnCurrentThread;

    internal HMUsbAudio(ControllerProfile profile, UsbipEmulatedDevice device)
        : this(profile, device.Audio ?? throw new InvalidOperationException($"Profile '{profile.Id}' presents no audio interface."))
    {
    }

    internal HMUsbAudio(ControllerProfile profile, UsbAudioEngine engine)
    {
        _engine = engine;
        var cfg = UsbPresentation.Resolve(profile).Spec;

        UsbAudioStreamSpec? outStream = null, inStream = null;
        byte outIface = 0xFF, inIface = 0xFF;
        foreach (var iface in cfg.Interfaces)
        {
            foreach (var alt in iface.AltSettings)
            {
                if (alt.AudioStream == null) continue;
                if (iface.Function == "audioStreamingOut") { outStream = alt.AudioStream; outIface = iface.InterfaceNumber; }
                else if (iface.Function == "audioStreamingIn") { inStream = alt.AudioStream; inIface = iface.InterfaceNumber; }
            }
        }

        Output = new HMAudioOutput(outStream, outIface, engine);
        Microphone = new HMMicrophoneInput(inStream, inIface, engine);

        foreach (var ctl in cfg.AudioControls ?? new List<UsbAudioControlSpec>())
            _unitFunctions[ctl.UnitId] = ctl.Function;

        engine.OutFrames += pcm => Output.RaiseFrames(pcm);
        engine.AltSettingChanged += (iface, alt) =>
        {
            if (iface == outIface) Output.SetStreaming(alt != 0);
            else if (iface == inIface) Microphone.SetStreaming(alt != 0);
        };
        engine.ControlChanged += (unit, selector, channel, raw) =>
        {
            var handler = ControlChanged;
            if (handler == null) return;
            EventRaise.Each(handler, this, new HMAudioControlChangedEventArgs
            {
                Function = _unitFunctions.TryGetValue(unit, out var fn) ? fn : $"unit{unit}",
                IsMute = selector == 1,
                MuteValue = selector == 1 && raw != 0,
                RawValue = raw,
                VolumeDb = selector == 2 ? raw / 256.0 : 0.0,
            }, nameof(ControlChanged));
        };
    }
}

/// <summary>The host-to-consumer audio stream of one composite
/// controller: interleaved PCM windows as the host renders them, at the
/// endpoint's real cadence.</summary>
public sealed class HMAudioOutput
{
    /// <summary>Interleaved channel count (4 on a DualSense: two speaker,
    /// two voice-coil haptic).</summary>
    public int Channels { get; }
    public int SampleRateHz { get; }
    public int BitsPerSample { get; }

    /// <summary>What each interleaved channel carries, in order:
    /// <c>speakerLeft</c>, <c>speakerRight</c>, <c>hapticLeft</c>,
    /// <c>hapticRight</c>. This is the routing key for haptics
    /// passthrough.</summary>
    public IReadOnlyList<string> ChannelRoles { get; }

    /// <summary>True while the host has the stream open: from its
    /// SET_INTERFACE to a streaming alternate setting until the one that
    /// parks it. Where SET_INTERFACE does not arrive, as on a root hub that
    /// has not loaded HIDMaestro's filter yet, true from the first
    /// isochronous transfer until the transfers stop. The same holds for a
    /// device Windows restarted, once it has carried sound for 200 ms. It
    /// reads the device's state, so it changes the moment the host's request
    /// does, before <see cref="StreamingChanged"/> reports the change if an
    /// earlier audio handler is still running.</summary>
    public bool IsStreaming => _engine.GetAltSetting(_interfaceNumber) != 0;

    /// <summary>Interleaved 16-bit little-endian PCM for one paced
    /// window (typically a few milliseconds). The memory is only valid
    /// for the duration of the callback. Copy it to keep it. Raised on the
    /// audio pump thread. An exception a handler throws is caught and
    /// dropped, and the host's transfer still completes.</summary>
    public event Action<HMAudioOutput, ReadOnlyMemory<byte>>? FramesReceived;

    /// <summary>The PCM of <see cref="FramesReceived"/>, handed over when
    /// the host's transfer arrives and not when its window ends. A program
    /// that plays the stream on another device gets it that much earlier.
    /// Raised once for each transfer, in the order the transfers arrive, and
    /// always before FramesReceived carries the same bytes. The host sends
    /// transfers ahead of time and in its own rhythm, so this event is not
    /// paced as FramesReceived is. A transfer that the host takes back
    /// afterward raises nothing more, and FramesReceived never carries it.
    /// The memory is only valid for the duration of the callback. Copy it to
    /// keep it. Raised on the audio pump thread. An exception a handler
    /// throws is caught and dropped, and the host's transfer still
    /// completes.</summary>
    public event Action<HMAudioOutput, ReadOnlyMemory<byte>>? FramesSubmitted
    {
        add
        {
            lock (_submittedLock)
            {
                bool first = _framesSubmitted == null;
                _framesSubmitted += value;
                // The engine wakes its pump for arrivals only while somebody
                // subscribes.
                if (first && _framesSubmitted != null) _engine.OutSubmitted += RaiseSubmitted;
            }
        }
        remove
        {
            lock (_submittedLock)
            {
                if (_framesSubmitted == null) return;
                _framesSubmitted -= value;
                if (_framesSubmitted == null) _engine.OutSubmitted -= RaiseSubmitted;
            }
        }
    }

    private readonly object _submittedLock = new();
    private Action<HMAudioOutput, ReadOnlyMemory<byte>>? _framesSubmitted;

    /// <summary>Raised when the host opens or parks the stream. Where the
    /// transport never forwards SET_INTERFACE, the close is raised within
    /// about half a second of the last isochronous transfer. Raised on the
    /// device's audio event thread, in order with
    /// <see cref="HMUsbAudio.ControlChanged"/>, so it can come after
    /// <see cref="IsStreaming"/> has changed. Opens and parks wait in the
    /// queue unmerged, so a host that opens and parks the stream for each
    /// sound adds two waiting changes per sound while an audio handler
    /// blocks. A change the host made before the controller is disposed is
    /// still raised, after Dispose returns if a handler is still running
    /// then, unless the audio event thread cannot start, as
    /// <see cref="HMUsbAudio.ControlChanged"/> describes. An exception a
    /// handler throws is caught and dropped.</summary>
    public event Action<HMAudioOutput, bool>? StreamingChanged;

    private readonly UsbAudioEngine _engine;
    private readonly byte _interfaceNumber;
    // The state last raised, on the audio event thread alone.
    private bool _raised;

    internal HMAudioOutput(UsbAudioStreamSpec? stream, byte interfaceNumber, UsbAudioEngine engine)
    {
        Channels = stream?.Channels ?? 0;
        SampleRateHz = stream?.SampleRateHz ?? 0;
        BitsPerSample = stream?.BitsPerSample ?? 0;
        ChannelRoles = stream?.ChannelRoles?.ToArray() ?? Array.Empty<string>();
        _engine = engine;
        _interfaceNumber = interfaceNumber;
    }

    internal void RaiseFrames(ReadOnlyMemory<byte> pcm) => EventRaise.Each(FramesReceived, this, pcm, nameof(FramesReceived));

    private void RaiseSubmitted(ReadOnlyMemory<byte> pcm) => EventRaise.Each(_framesSubmitted, this, pcm, nameof(FramesSubmitted));

    internal void SetStreaming(bool streaming)
    {
        if (_raised == streaming) return;
        _raised = streaming;
        EventRaise.Each(StreamingChanged, this, streaming, nameof(StreamingChanged));
    }
}

/// <summary>The consumer-to-host microphone of one composite controller.
/// Feed interleaved PCM; the backend paces it onto the isochronous IN
/// endpoint and fills silence when the buffer runs dry, which is what a
/// muted real microphone sounds like.</summary>
public sealed class HMMicrophoneInput
{
    public int Channels { get; }
    public int SampleRateHz { get; }
    public int BitsPerSample { get; }

    /// <summary>True while the host has the capture stream open, by the
    /// same rule as <see cref="HMAudioOutput.IsStreaming"/>.</summary>
    public bool IsStreaming => _engine.GetAltSetting(_interfaceNumber) != 0;

    /// <summary>Raised when the host opens or parks the capture stream,
    /// by the same rule as <see cref="HMAudioOutput.StreamingChanged"/>. An
    /// exception a handler throws is caught and dropped.</summary>
    public event Action<HMMicrophoneInput, bool>? StreamingChanged;

    private readonly UsbAudioEngine _engine;
    private readonly byte _interfaceNumber;
    // The state last raised, on the audio event thread alone.
    private bool _raised;

    internal HMMicrophoneInput(UsbAudioStreamSpec? stream, byte interfaceNumber, UsbAudioEngine engine)
    {
        Channels = stream?.Channels ?? 0;
        SampleRateHz = stream?.SampleRateHz ?? 0;
        BitsPerSample = stream?.BitsPerSample ?? 0;
        _engine = engine;
        _interfaceNumber = interfaceNumber;
    }

    /// <summary>Append interleaved 16-bit little-endian PCM at the
    /// stream's declared format. Returns the bytes accepted; the buffer
    /// holds roughly a quarter second and drops the excess so producer
    /// overrun cannot grow capture latency without bound.</summary>
    public int Submit(ReadOnlySpan<byte> interleavedPcm) => _engine.SubmitMicSamples(interleavedPcm);

    /// <summary>Bytes buffered and not yet streamed to the host.</summary>
    public int BufferedBytes => _engine.MicBufferedBytes;

    internal void SetStreaming(bool streaming)
    {
        if (_raised == streaming) return;
        _raised = streaming;
        EventRaise.Each(StreamingChanged, this, streaming, nameof(StreamingChanged));
    }
}

/// <summary>One UAC control write from the host (volume slider, mute).</summary>
public sealed class HMAudioControlChangedEventArgs : EventArgs
{
    /// <summary>The name in the profile's audioControls declaration:
    /// <c>"speaker"</c> or, on the DualShock 4 composite, <c>"headset"</c>
    /// for the output, <c>"microphone"</c> for the input.</summary>
    public string Function { get; init; } = "";

    /// <summary>True for a Mute write, false for Volume.</summary>
    public bool IsMute { get; init; }

    /// <summary>The mute state, when <see cref="IsMute"/>.</summary>
    public bool MuteValue { get; init; }

    /// <summary>Volume in dB (UAC1 s16 raw / 256), when a volume write, in
    /// the range the profile's audioControls declare. An output's range ends
    /// at or below 0 dB. A microphone's is a gain: 0 to +48 dB on the
    /// DualSense composite, -23.25 to +24 dB on the DualShock 4's.</summary>
    public double VolumeDb { get; init; }

    /// <summary>The raw UAC1 wire value.</summary>
    public short RawValue { get; init; }
}
