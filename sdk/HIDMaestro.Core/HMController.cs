using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using HIDMaestro.Internal;

namespace HIDMaestro;

/// <summary>
/// A live virtual controller. Created by <see cref="HMContext.CreateController"/>;
/// dispose to remove the device. The controller exposes two channels:
///
/// <para><b>Input</b> (host → game): the consumer pushes <see cref="HMGamepadState"/>
/// frames via <see cref="SubmitState"/> at whatever rate they want: typically the
/// rate of their real input source. The SDK translates the abstract state into the
/// profile's native HID descriptor format, writes it to a shared section and
/// signals the driver, which wakes for each frame and sleeps between them. There is
/// no internal pumping thread. The consumer drives the cadence.</para>
///
/// <para><b>Output</b> (game → host): the SDK runs a background reader thread that
/// captures rumble / haptics / FFB / LED commands from any host application and
/// raises <see cref="OutputReceived"/>. Since issue #34 the thread blocks on a
/// driver-signaled event (falling back to an 8 ms poll against older drivers).
/// Handlers run on the reader thread, not the consumer's UI thread. Implement
/// your handler accordingly.</para>
/// </summary>
public sealed partial class HMController : IDisposable
{
    private readonly HMContext _context;
    /// <summary>The machine-wide transport index: every section, event,
    /// pipe and registry key of this controller is named with it, and the
    /// driver reads it. Internal code says Index for it.</summary>
    internal int Index { get; }
    /// <summary>The slot within the owning context, which
    /// <see cref="HMContext.CreateControllerAt(int, HMProfile)"/> names.</summary>
    internal int Slot { get; }
    internal string? InstanceId { get; }
    internal Internal.ControllerLease? Lease { get; }

    /// <summary>The machine-wide index this controller's shared sections,
    /// events, owner pipe and registry key are named with, and the
    /// <c>ControllerIndex</c> the driver reads. A program running alone gets
    /// the slot number here, as every release before 2.0.0 did. When another
    /// program on the machine already uses that index, the controller gets the
    /// lowest free one instead. While a running program built on HIDMaestro
    /// 1.12.0 has a controller present, the controller gets 64 plus the slot
    /// when that is free, and otherwise the lowest free index from 64 up.
    /// One such program goes unseen and sets no floor: one whose
    /// controllers are all keyboards or mice, or whose ledger write failed,
    /// while its controller's index cannot be read and it shares an index
    /// with a running program built on this release
    /// (docs/design/coexistence.md, "Transport index and slot"). A
    /// device a closed program left keeps at most its own index from use. A
    /// keyed controller whose identity has a device a closed program left takes
    /// that device's index first, when no one else uses it and it is not
    /// below that floor. The value can therefore differ between runs. Native
    /// writers that open the sections themselves read the names from
    /// <see cref="SectionNames"/>.</summary>
    public int TransportIndex => Index;

    /// <summary>The kernel object names this controller's shared memory
    /// contract uses, in the order the input path creates them:
    /// <c>Global\HIDMaestroInput&lt;N&gt;</c>, <c>Global\HIDMaestroInputEvent&lt;N&gt;</c>,
    /// <c>Global\HIDMaestroCompanionInputEvent&lt;N&gt;</c>,
    /// <c>Global\HIDMaestroInputAck&lt;N&gt;</c>, <c>Global\HIDMaestroInputAckEvent&lt;N&gt;</c>,
    /// <c>Global\HIDMaestroOutput&lt;N&gt;</c>, <c>Global\HIDMaestroOutputEvent&lt;N&gt;</c>,
    /// <c>Global\HIDMaestroPidState&lt;N&gt;</c>, <c>Global\HIDMaestroVersion&lt;N&gt;</c>
    /// and the owner pipe <c>\\.\pipe\HIDMaestroOwner&lt;N&gt;</c>, with N the
    /// <see cref="TransportIndex"/>.</summary>
    public IReadOnlyList<string> SectionNames => Internal.SharedMemoryIO.ObjectNames(Index);

    /// <summary>The version of the HIDMaestro driver this controller runs
    /// on, as the driver reports it in <c>Global\HIDMaestroVersion&lt;N&gt;</c>.
    /// Null until the driver has started the device, on a driver older than
    /// 2.0.0, which does not report one, on a controller whose
    /// <see cref="Backend"/> is <see cref="HMBackend.Usbip"/>, which no
    /// HIDMaestro driver serves, and
    /// once this program's own
    /// <see cref="HMContext.RemoveAllVirtualControllers(HMCleanupScope, bool)"/>
    /// with <see cref="HMCleanupScope.Everything"/> has removed the
    /// device.</summary>
    public Version? DriverVersion => Internal.SharedMemoryIO.DriverVersion(Index)?.Version;

    /// <summary>The identity key this controller was created with. Every
    /// devnode instance id, the container id and, for USB/IP personas, the
    /// serial Windows names the USB device by derive from it, so creating a controller with the same
    /// key again brings back the same device paths (issue #60). A caller
    /// that passed no key sees <c>index:&lt;N&gt;</c> here, and passing that
    /// string back in recreates the same default identity.</summary>
    public string IdentityKey { get; }
    public HMProfile Profile { get; }

    /// <summary>The profile whose descriptor, reports, feature answers and
    /// protocol the device runs: <see cref="Profile"/>, or the form a pad
    /// that reaches XInput through xinputhid presents on this backend
    /// (<see cref="HMProfile.FormOn"/>).</summary>
    internal HMProfile Presented { get; }

    // Indexed by a raw frame's length: true for a length only Profile's own
    // form takes, when a USB/IP device presents another form. Built once at
    // create. Null otherwise, which is every other controller.
    private readonly bool[]? _otherFormRaw;

    // On the UMDF2 backend, for a device that presents another form than its
    // profile: the profile's own format and the length of a raw frame in it
    // (SubmitOwnFormat).
    private readonly HidReportBuilder? _ownFormat;
    private readonly int _ownFrameLength;
    [ThreadStatic] private static Dictionary<HMAxis, float>? t_ownAxes;

    /// <summary>A raw frame in the profile's own format, on a UMDF2 device
    /// that presents another form: the state it holds, sent in the
    /// form's.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private void SubmitOwnFormat(ReadOnlySpan<byte> report)
    {
        var state = _ownFormat!.ReadState(report, t_ownAxes ??= new());
        SubmitState(in state);
    }

    // The range HatRaw counts in: the hat of the profile the consumer fills
    // the state for, or eight directions from 0. _hatRawIsAngle: that number
    // means nothing to the encoders, which take 0 to 7, or to the presented
    // form's hat field, which counts in another range, so they get the angle
    // it stands for.
    private readonly int _hatFirst, _hatLast = 7;
    private readonly bool _hatRawIsAngle;

    /// <summary>Whether a state gives its D-pad in one of the three finer
    /// ways.</summary>
    internal static bool GivesFineHat(in HMGamepadState state) =>
        state.HatDegrees.HasValue || state.HatHundredths.HasValue || state.HatRaw.HasValue;

    /// <summary><paramref name="state"/> with the direction HatDegrees,
    /// HatHundredths or HatRaw gives in Hat as well. A descriptor's hat field
    /// and a codec field marked <c>"dpad": "resolved"</c> read all four, and
    /// every other encoder, the XUSB companion's among them, reads Hat alone.
    /// HatRaw becomes the angle it stands for where its number would be read
    /// in another range than the profile's. An angle that is no number is no
    /// direction, as an axis that is none is at its rest.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    internal HMGamepadState WithHat(in HMGamepadState state)
    {
        var s = state;
        if (s.HatDegrees is { } degrees && !float.IsFinite(degrees))
        {
            s.HatDegrees = null; s.HatHundredths = null; s.HatRaw = null;
            s.Hat = HMHat.None;
            return s;
        }
        if (s is { HatDegrees: null, HatHundredths: null, HatRaw: { } raw })
        {
            int held = Math.Clamp((int)raw, _hatFirst, _hatLast);
            if (_hatRawIsAngle)
            {
                s.HatDegrees = (held - _hatFirst) * 360f / (_hatLast - _hatFirst + 1);
                s.HatRaw = null;
            }
            // The hat field holds a number past its range at its last
            // direction, and the companion's slice goes out beside it.
            else if (_packsGipBuffer) s.HatRaw = (ushort)held;
        }
        s.Hat = VendorBlobCodec.OctantOf(in s);
        return s;
    }

    /// <summary>The raw-frame lengths <paramref name="own"/>'s form takes
    /// and <paramref name="presented"/>'s does not: the data-lane report
    /// with and without its ID, the extended report with and without its
    /// ID, and the state block. A data-lane frame carries no ID, so the
    /// presented form counts without it: a Series pad's report over
    /// Bluetooth has 17 bytes with its ID, and the profile's own report has
    /// 17 and no ID.</summary>
    private static bool[]? OtherFormRawLengths(ControllerProfile own, ControllerProfile presented)
    {
        static HashSet<int> Lengths(ControllerProfile p, bool asSubmitted)
        {
            var set = new HashSet<int>();
            if (p.HasDescriptor)
            {
                var (id, n, _) = DeviceOrchestrator.DriverInputReport(p);
                if (id == 0 || !asSubmitted) set.Add(n);
                if (id != 0 || !asSubmitted) set.Add(n - 1);
            }
            if (p.ExtendedReport is { Size: > 0 } ext) { set.Add(ext.Size); set.Add(ext.Size - 1); }
            if (p.StateBlock is { Size: > 0 } block) set.Add(block.Size);
            set.Remove(0);
            return set;
        }
        var taken = Lengths(presented, asSubmitted: true);
        if (taken.SetEquals(Lengths(own, asSubmitted: true))) return null;
        var only = Lengths(own, asSubmitted: false);
        only.ExceptWith(taken);
        only.RemoveWhere(n => n <= 0);
        if (only.Count == 0) return null;
        int max = 0;
        foreach (int n in only) max = Math.Max(max, n);
        var table = new bool[max + 1];
        foreach (int n in only) table[n] = true;
        return table;
    }

    /// <summary>The axis keys a state built for <paramref name="own"/>
    /// carries and <paramref name="form"/> reads elsewhere: the sticks' X
    /// and Y and the triggers, slot by slot. Null when they agree.</summary>
    private static (HMAxis From, HMAxis To)[]? FormAxisMoves(HMProfile own, HMProfile form)
    {
        var moves = new List<(HMAxis, HMAxis)>();
        void Pair(HMAxis from, HMAxis to)
        {
            if (from != HMAxis.None && to != HMAxis.None && from != to) moves.Add((from, to));
        }
        var (os, fs) = (own.Sticks, form.Sticks);
        for (int i = 0; i < Math.Min(os.Count, fs.Count); i++)
        {
            Pair(os[i].XAxis, fs[i].XAxis);
            Pair(os[i].YAxis, fs[i].YAxis);
        }
        var (ot, ft) = (own.Triggers, form.Triggers);
        for (int i = 0; i < Math.Min(ot.Count, ft.Count); i++) Pair(ot[i].Axis, ft[i].Axis);
        return moves.Count == 0 ? null : moves.ToArray();
    }

    // The keys the presented form reads elsewhere (FormAxisMoves), and the
    // dictionary the descriptor path reads in their place.
    private readonly (HMAxis From, HMAxis To)[]? _formAxisMoves;
    private readonly Dictionary<HMAxis, float> _formAxes = new();

    /// <summary>The state's axes with each key the presented form reads
    /// elsewhere moved to the form's key. Caller holds _submitLock.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private Dictionary<HMAxis, float>? FormAxes(Dictionary<HMAxis, float>? axes)
    {
        if (axes == null) return null;
        var moved = _formAxes;
        moved.Clear();
        foreach (var kv in axes) moved[kv.Key] = kv.Value;
        foreach (var (from, _) in _formAxisMoves!) moved.Remove(from);
        foreach (var (from, to) in _formAxisMoves!)
            if (axes.TryGetValue(from, out float v)) moved[to] = v;
        return moved;
    }

    /// <summary>Refuses a raw frame of a length only the profile's own form
    /// takes, on a device that presents another form. No data maps one
    /// form's raw bytes onto the other's: the reports differ in IDs, offsets
    /// and lengths, so the frame would go out as the wrong report.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private void ThrowIfOtherForm(int length)
    {
        throw new ArgumentException(!Presented.Inner.ReportsOnGipInterface
            ? $"Profile '{Profile.Id}' runs as the HID device the pad is over Bluetooth, its bluetoothHid block, " +
              $"and a {length}-byte raw frame is a report of the profile's own descriptor. Build raw frames for the Bluetooth HID form " +
              $"(HMProfile.FormOn(HMBackend.{Backend}) gives that profile), or submit with SubmitState, which both forms take."
            : $"Profile '{Profile.Id}' runs on the USB/IP backend as its GIP form, whose raw frame is its " +
              $"{Presented.Inner.StateBlock?.Size}-byte state block, and a {length}-byte raw frame is a report of its HID form. " +
              $"Build raw frames for the GIP form (HMProfile.FormOn(HMBackend.Usbip) gives that profile), or submit with SubmitState, which both forms take.",
            "report");
    }

    /// <summary>The backend this controller runs on:
    /// <see cref="HMBackend.Umdf2"/> or <see cref="HMBackend.Usbip"/>, never
    /// <see cref="HMBackend.Auto"/>. The create resolved it from its own
    /// backend, the context's and the machine's
    /// (<see cref="HMContext.ResolveBackend"/>).</summary>
    public HMBackend Backend => UsbipHandle != null ? HMBackend.Usbip : HMBackend.Umdf2;

    // Issue #39: non-null when this controller runs on the USB/IP
    // backend instead of the UMDF2 driver. The backend's device emulator
    // speaks the SAME shared-memory contract the driver does (it reads the
    // input section this class writes and publishes to the output ring
    // this class's poll loop reads), which is why nothing else in this
    // class changes per backend. Dispose routing in HMContext keys on it.
    internal Internal.Usbip.UsbipBackendHandle? UsbipHandle { get; }

    // The WinUSB binding BindWinUsb made, kept across re-imports of the
    // device. Set once, under WinUsbBinding's lock.
    internal Internal.WinUsbBinding.Keeper? WinUsbKeeper;

    /// <summary>Issue #39: the audio surfaces of a composite USB persona
    /// (speaker/haptic PCM out, microphone in, volume/mute control
    /// events). Non-null exactly when the controller runs on
    /// <see cref="HMBackend.Usbip"/> and an alternate setting of an
    /// interface in its USB configuration declares an isochronous endpoint,
    /// as a composite persona's audio interfaces do. Null on every other
    /// controller: every controller on <see cref="HMBackend.Umdf2"/>, every
    /// derived USB/IP device, and an authored USB/IP profile with no
    /// isochronous endpoint, such as gamecube-adapter, steam-controller-2
    /// and xbox-one-s-full, and an XUSB function. Before 2.3.0 every USB/IP
    /// controller had one.</summary>
    public HMUsbAudio? UsbAudio { get; }

    // Encoder built once from the profile descriptor at construction time;
    // SubmitState reuses it for every frame.
    private readonly HidReportBuilder _reportBuilder;
    // The section the device reads, until the SDK is about to remove the
    // device of a controller not disposed (ReleaseForGood). Changed only
    // under _submitLock.
    private IntPtr _inputView;
    // Named auto-reset event signaled by WriteInputFrame so the driver's
    // worker thread can wake immediately instead of busy-polling. Cached at
    // construction time alongside the view pointer.
    private IntPtr _inputEvent;
    // 2.1.0: the signal gate's view (SharedMemoryIO.GetSignalView), or zero.
    private readonly IntPtr _signalView;
    private uint _inputSeqNo;

    // Output passthrough reader (rumble/haptics/FFB): background thread
    // poll-reads the per-controller output section and raises OutputReceived.
    private readonly IntPtr _outputView;
    // Set once the thread has started.
    private readonly Thread? _outputThread;
    // The reader waits on this source's handle, so the reader disposes it as
    // it ends, and Dispose cancels it only while it is open. A reader that
    // Dispose's bounded join gave up on, inside a consumer's handler, never
    // waits on a disposed handle. Guarded by _outputCtsLock, which is never
    // held across a handler.
    private readonly CancellationTokenSource _outputCts = new();
    private readonly object _outputCtsLock = new();
    private bool _outputCtsClosed;

    // 14-byte GIP-format buffer reused per frame to avoid per-call alloc.
    // The XUSB companion (HMXInput.dll, used for non-xinputhid Xbox
    // profiles like Xbox 360 wired) reads ONLY this slice from shared
    // memory when servicing IOCTL_XUSB_GET_STATE: it does not read the
    // HID native bytes. For Xbox-VID profiles SubmitState packs LX/LY/RX
    // /RY/LT/RT/buttons into this buffer in the layout the companion
    // expects. For non-Xbox profiles the buffer stays zeroed (companion
    // is not bound, so the bytes are unused).
    //
    // Layout (matches the proven pre-SDK test app):
    //   [0..1]  LX  16-bit unsigned (0..65535)
    //   [2..3]  LY  16-bit unsigned
    //   [4..5]  RX  16-bit unsigned
    //   [6..7]  RY  16-bit unsigned
    //   [8..9]  LT  10-bit unsigned in the low bits
    //   [10..11] RT 10-bit unsigned in the low bits
    //   [12]    btnLow  (A=0x01 B=0x02 X=0x04 Y=0x08 LB=0x10 RB=0x20 LS=0x40 RS=0x80)
    //   [13]    btnHigh (Back=0x01 Start=0x02, the hat in bits 2 to 5,
    //           Guide=0x40, Share=0x80)
    private readonly byte[] _gipBuf = new byte[14];

    // Whether the pad beside the companion has a Share button. The
    // companion gives it to its readers, Windows.Gaming.Input and GameInput,
    // as the pad's own XUSB interface gives it to XInput.
    private readonly bool _companionShare;

    // The axes of a raw frame the companion hears of. Under _submitLock.
    private Dictionary<HMAxis, float>? _rawAxes;

    // v1.3.0: per-controller reusable HID input report buffer. SubmitState
    // calls BuildReportInto(_reportBuffer, ...) instead of BuildReport which
    // allocates a fresh byte[] each frame. At 250 Hz × N controllers the
    // alloc churn was real GC pressure; reusing avoids it entirely.
    // Sized at HidReportBuilder.InputReportByteSize, computed in the ctor.
    private readonly byte[] _reportBuffer;

    // The lookups a descriptor frame keeps for its trigger passes, which
    // then look none of their keys up again (HidReportBuilder.BuildReportInto).
    // Per controller, since a profile's builder is shared and a
    // controller's frames run one at a time under _submitLock. Null when
    // no per-axis write keeps a lookup (HidReportBuilder.KeepsLookups).
    private readonly float[]? _keptAxes;

    // v1.3.0: per-controller reusable raw report buffer. SubmitRawReport
    // (DualSense / vendor-protocol path) used to do report.ToArray() per
    // call. This buffer absorbs the copy without the alloc churn. Sized to
    // the shared section's payload, the most either raw path accepts: at 64
    // bytes a 78-byte Sony Bluetooth frame threw inside the copy.
    private readonly byte[] _rawReportBuffer = new byte[SharedMemoryIO.DATA_CAPACITY];

    // Issue #67: keyboards and mice. The packer writes SubmitMouse /
    // SubmitKeyboard / SubmitConsumer into the profile's own reports.
    // _deliverEvery holds each frame until the driver has handed the
    // previous one to HID class (SharedMemoryIO.WaitInputDelivered), so a
    // click's press, a key tap and every relative delta arrive. Gamepads
    // keep latest-wins, which is right for state. Guarded by _submitLock.
    private KeyboardMousePacker? _kbm;
    // The report a data-only frame of a keyboard or mouse goes out as: the
    // profile's dataReportId or the descriptor's first input report,
    // resolved once at create.
    private byte _kbmDataReportId;
    // The frames and lists the packer works in, this controller's own.
    // Guarded by _submitLock.
    private KeyboardMouseBuffers? _kbmBuffers;
    private bool _deliverEvery;
    private uint _deliverySeq;
    private bool _deliveryPending;
    private int _deliveryMisses;
    private uint _lastExtraButtons;
    private bool _extraButtonsSent;
    private const int DeliveryTimeoutMs = 200;
    // One report per millisecond at most, the fastest a full-speed USB
    // mouse or keyboard reports (bInterval 1). The acknowledgement says a
    // report reached HID class. HID class keeps a short queue per reader,
    // and a burst faster than mouhid and kbdhid drain it overflows that
    // queue no matter what the driver does.
    private long _lastFrameTicks;
    private static readonly long s_minFrameTicks = System.Diagnostics.Stopwatch.Frequency / 1000;

    /// <summary>Raised on the SDK's output-polling thread whenever a host
    /// application sends a rumble, haptic, FFB, feature, or LED command to
    /// this virtual controller. Subscribers must be thread-safe.
    ///
    /// <para><b>Cadence and ordering:</b> the reader wakes on the driver's
    /// per-packet event signal (issue #34; 8 ms poll fallback against
    /// older drivers) and drains every slot written since the last wake,
    /// in monotonic SeqNo order. Multiple <c>OutputReceived</c> invocations
    /// per wake are normal. DirectInput PID FFB writes 3 packets in
    /// 1-3 ms (Set Effect → Set Constant Force → Effect Operation Start)
    /// and all three surface here.</para>
    ///
    /// <para><b>Ring depth:</b> 64 slots × 256-byte payload. A handler
    /// that stalls while a program writes more than 64 reports loses the
    /// oldest of them, so keep it cheap (no synchronous I/O, no long
    /// locks). Since 2.4.5 a force feedback device, one whose descriptor
    /// names the PID usage page, loses none: a game's write waits while the
    /// ring is full, as it does for a real device, and goes on after 500 ms
    /// when the handler takes no report.</para>
    ///
    /// <para><b>Priority:</b> since 2.4.5 the thread runs at
    /// <see cref="ThreadPriority.Highest"/>, so that it takes the reports
    /// while other programs keep every processor busy.</para>
    ///
    /// <para><b>Exceptions:</b> an exception a handler throws is caught and
    /// dropped. The other handlers still get the packet, and the SDK still
    /// applies it: the keyboard's LED state, <see cref="OutputDecoded"/>,
    /// the ports' outputs, and a profile's switch to its extended input
    /// report.</para></summary>
    public event Action<HMController, HMOutputPacket>? OutputReceived;

    /// <summary>v1.3.5: raised when an inbound output report matches the
    /// profile's <see cref="HMProfile.HasExtendedOutput"/> spec. The SDK
    /// decodes the bytes per the profile's <c>extendedOutputReport</c> field
    /// list and surfaces parsed values (rumble amplitudes, lightbar RGB,
    /// adaptive-trigger blocks, etc.) keyed by semantic name.
    ///
    /// <para>Consumers that want raw bytes still get them via
    /// <see cref="OutputReceived"/>: both events fire for matching reports.
    /// Subscribers must be thread-safe (raised on the polling thread). An
    /// exception a handler throws is caught and dropped, as
    /// <see cref="OutputReceived"/> drops them.</para></summary>
    public event EventHandler<HMOutputDecodedEventArgs>? OutputDecoded;

    // v1.3.5: vendor-blob input encoder state. Built lazily when the profile
    // declares extendedReport. Holds rolling counters (Sony's framingTag /
    // reportCounter increment monotonically across SubmitState calls).
    private VendorBlobCodec.EncoderState? _extEncoderState;

    // The effects a host put on the pad's triggers. The output reader stores
    // them and the encoder reports them, so each report after one carries it,
    // an idle repeat included. Null for a profile whose reports do not.
    private readonly Internal.TriggerEffects? _triggerEffects;

    // The same for a raw frame that leaves that part of its report at zero.
    // Null for a profile whose reports have none, or end in a CRC the
    // program computes.
    private readonly Internal.RawTriggerStatus? _rawTriggerStatus;

    // v1.3.5: vendor-blob output encoder state. Allocated lazily on the
    // first EncodeOutput call so consumers that never call it (input-only
    // virtuals, output-via-OutputReceived consumers) skip the dictionary
    // alloc. Holds rolling counters for output direction: Sony BT effect
    // output's btTag increments stride-16 per write or real firmware drops
    // the packet.
    private VendorBlobCodec.EncoderState? _outputEncoderState;
    private readonly object _outputEncoderStateLock = new();

    // v1.3.5: buffer sized to ExtendedReport.Size, allocated once. NULL
    // when the profile has no extendedReport.
    private byte[]? _extendedReportBuffer;

    // The extended report the codec fills: the profile's extendedReport, or
    // the report a USB/IP device with no HID interface sends
    // (UsbPresentation.Report). Null when there is none.
    private readonly ExtendedReportSpec? _extSpec;

    // The length every raw frame must have, 0 for any: a USB/IP device with
    // no HID interface takes its input report whole
    // (UsbipEmulatedDevice.RawFrameLength).
    private readonly int _rawFrameLength;

    // v1.3.5: host-side arm flag. False until a host write matches one of
    // ExtendedReport.armOn triggers; true thereafter for the lifetime of
    // this controller. Until armed, SubmitState falls through to the
    // descriptor-driven BuildReportInto path so consumers that never issue
    // the handshake still see legacy Report 1 emission.
    private volatile bool _extendedModeArmed;

    // Issue #58. Resolved once: whether SubmitRawReport must emit verbatim
    // rather than letting a report id be prepended by position, and which id
    // a data-only frame should carry.
    private readonly bool _rawEmitsVerbatim;
    private readonly byte _rawVerbatimReportId;

    // Idle streaming (issue #56). A device that only writes on change is
    // invisible to any consumer that probes it before touching it, and
    // Valve's drivers do exactly that. These hold the consumer's last frame
    // so the pump can re-publish it at the profile's declared cadence.
    //
    // Every submit path records its frame under _submitLock, and the pump
    // repeats under the same lock. A raw consumer's frame is repeated as
    // its own bytes, never as a default state, and a repeat can never
    // interleave its shared-section write with a consumer's.
    // _lastSubmitTimestamp is Stopwatch ticks: Environment.TickCount64
    // moves in 15.6 ms steps, too coarse for a 4 ms cadence.
    private readonly object _submitLock = new();
    private HMGamepadState _lastSubmitted;
    private long _lastSubmitTimestamp;
    private bool _lastSubmitWasRaw;
    private bool _lastRawWasExtended;
    private byte[]? _lastRawFrame;
    private int _lastRawLength;
    // The idle repeat's thread, the device clock's, set while one runs. A
    // submit remembers its frame for the repeat only while it is set.
    private Thread? _idleThread;
    private IDeviceClock? _idleClock;
    private StreamClock? _stream;
    // Issue #72: extendedReport.send "clock". Every report goes out on the
    // device clock, one a period, carrying the consumer's latest frame, and
    // a submit only stores that frame.
    private readonly bool _sendOnClock;
    // The controller's own copy of the kept state's axes. The clock encodes
    // that state again after the submit that gave it has returned, as the
    // next report of a profile that reports on its own clock or as an idle
    // repeat, while the consumer may be rewriting its dictionary for its
    // next frame. Guarded by _submitLock.
    private readonly Dictionary<HMAxis, float> _clockAxes = new();

    // v2.0.0: a device that builds its own reports (design note, mechanism
    // 2). SubmitState encodes the profile's state block, and the device
    // builds each report from it on its own clock, in the layout its
    // protocol selects.
    private readonly ExtendedReportSpec? _stateBlockSpec;
    private readonly byte[]? _stateBlockBuffer;
    private readonly VendorBlobCodec.EncoderState? _stateBlockEncoder;

    // v2.0.0: the protocol's decoders, bound to their generated kernels or
    // the interpreter, and the buffer one decodes from, the report with the
    // slack a read's 32-bit load needs past it. The output reader alone
    // touches the buffer.
    private readonly DecoderRunner[]? _decoders;
    private readonly byte[]? _decodeInput;
    private readonly byte[]? _decodeOutput;
    // The state block's program, generated or interpreted, null for a block
    // the codec encodes.
    private readonly Internal.StateRunner? _stateRunner;

    // The protocol a USB/IP device runs, whose registers a stream's
    // condition and a codec field's holdWhile read.
    private readonly Internal.Usbip.ProtocolEngine? _protocolEngine;
    // v2.0.0: a UMDF2 device's protocol, run here behind the HID driver
    // (design note, decision (b)).
    private readonly Internal.ProtocolHost? _host;
    // The output reader's command buffer for the host: the report ID, then
    // the ring slot's bytes, or the report a rule emits in their place.
    private readonly byte[]? _hostCommand;

    /// <summary>v2.0.0: the controller ports of a device that carries
    /// several controllers in one report, as the profile's
    /// <c>extendedReport.ports</c> declares them. Empty for a profile with
    /// one controller. On a device with ports, <see cref="SubmitState"/>
    /// submits to port 1.</summary>
    public HMPortSet Ports { get; }

    /// <summary>The protocol of a USB/IP device whose profile declares a
    /// <c>protocol</c>, else null: its registers, counters and poll periods.
    /// On switch2-pro-controller-composite the protocol answers the host's
    /// bulk commands and builds the input reports from the state block on
    /// its own clock. On steam-controller-2 it reads SDL's settings writes
    /// into the <c>imuMode</c> register, which holds the IMU timestamp while
    /// the IMU is off, and the SDK's reports go out as the host reads them.
    /// Neither runs a clock on the host's poll, so
    /// <see cref="HMDeviceProtocol.HostPollInterval"/> refuses a period on
    /// both.</summary>
    public HMDeviceProtocol? DeviceProtocol { get; }

    // Cached layout projections (audit 1n): Profile.Sticks / Profile.Triggers
    // allocate on every access, so snapshot them once in the ctor and read
    // the cached lists on the SubmitState hot path. The profile's layout is
    // immutable for the controller's lifetime.
    private readonly System.Collections.Generic.IReadOnlyList<HMSimpleStick> _cachedSticks;
    private readonly System.Collections.Generic.IReadOnlyList<HMSimpleTrigger> _cachedTriggers;

    // The simple slots' keys, read from the cached layout once: the left
    // stick's (X and Y without a declared stick), the right stick's with the
    // axis read when a program leaves the first out (None for none), and
    // each declared trigger field's. ResolveSimpleSlots reads the dictionary
    // at these and touches no list.
    private readonly HMAxis _slotLx, _slotLy, _slotRx, _slotRy, _slotRxElse, _slotRyElse, _slotLtField, _slotRtField;
    private readonly bool _slotLtDeclared, _slotRtDeclared;
    // The right stick's X at rest: 0.5, and 0 on a guitar, whose whammy bar
    // it is.
    private readonly double _slotRxRest;

    // Companion input doorbell (perf audit 2026-07-21): signaled per
    // GIP-carrying frame so the XUSB companion can complete a parked
    // WAIT_FOR_INPUT at frame arrival instead of its 8 ms timer tick.
    // IntPtr.Zero for non-Xbox profiles.
    private readonly IntPtr _companionInputEvent;

    // Canonical trigger positions, resolved once (issue #34). The axisMap
    // walk (case-insensitive role compare + hex key parse) ran inside
    // every SubmitState, twice, for values that are constant per profile.
    private readonly HMAxis _canonicalLt;
    private readonly HMAxis _canonicalRt;

    /// <summary>Optional diagnostic: invoked at the end of every successful
    /// <see cref="SubmitState"/> with the elapsed microseconds. Wire this
    /// when investigating per-frame submit latency (e.g. issue #21 USB
    /// stalls). Called inline on the caller's thread once the submit is
    /// done, with no SDK lock held, so a handler may dispose a controller.
    /// Two submits on different threads can run the handler at the same
    /// time, so a handler that keeps state must synchronize it. Keep the
    /// handler short: log to a ring buffer or counter, and don't
    /// block. On a profile that reports on its own clock
    /// (<c>extendedReport.send</c> <c>"clock"</c>) it times the call alone,
    /// which stores the state: the frame goes out on the device clock's next
    /// tick, up to one period later, and the tick's own encode is not
    /// counted.</summary>
    public Action<long>? OnSubmitLatencyMicros { get; set; }

    // PID FFB state section. The create makes it for a descriptor that
    // declares PID Block Load or PID Pool (SharedMemoryIO.PreparePidState),
    // and the first PublishPid* call for any other. The
    // driver's IOCTL_UMDF_HID_GET_FEATURE handler reads from it on every
    // HidD_GetFeature for the PID Report IDs (canonically 0x12, 0x13, 0x14).
    private IntPtr _pidStateView;
    private uint _pidStateSeqNo;
    private readonly object _pidStateLock = new();

    /// <summary>Run by each PID member between its first disposed check and
    /// its lock. usbip_e2e_check's offline pid-dispose case sets it through
    /// reflection to hold a call there while the controller is torn down,
    /// so the check inside the lock is what refuses the call. Null outside
    /// the probe.</summary>
    internal static Action? BeforePidLock;

    private IntPtr EnsurePidStateViewLocked()
    {
        if (_pidStateView == IntPtr.Zero)
        {
            // The section carries the report IDs of the descriptor's PID
            // reports before any IOCTL handler reads them (v1.3.7). They are
            // 0x11 to 0x1C with HidDescriptorBuilder.AddPidFfbBlock's block
            // and in the catalog. A descriptor taken from a device can have
            // others, as a real SideWinder Force Feedback 2 has its Pool on
            // 0x03 and its Block Load on 0x02, and then the driver answers
            // on those. PidReportIdExtractor finds them by the usage of the
            // collection around each report.
            _pidStateView = SharedMemoryIO.EnsurePidStateMapping(Index, Presented.Inner.GetDescriptorBytes());
        }
        return _pidStateView;
    }

    /// <summary>Replace the PID Pool Report (HID PID 1.0 §5.7): how many
    /// effects a game can hold at once, and how much RAM it sees for them.
    ///
    /// <para>A controller whose descriptor has
    /// <see cref="HidDescriptorBuilder.AddPidFfbBlock"/>'s block, or declares
    /// a PID Pool or PID Block Load report of its own, has a pool from the
    /// moment it exists: the one its profile gives as the PID Pool report's
    /// answer in <c>featureStubs</c>, or 40 effects, or as many as its Block
    /// Load report can number. Call this for a device that holds fewer. With
    /// any other descriptor <c>HidD_GetFeature</c> on the Pool Report fails
    /// until the first call.</para>
    ///
    /// <para>The driver numbers the effects from 1. It takes a number back at
    /// Block Free, and every number at Device Control's Device Reset, and
    /// gives it to the game's next effect. The number is the first byte of
    /// each effect report <c>OutputReceived</c> delivers. Drop an effect at
    /// its Block Free and all of them at Device Reset, and start a new one at
    /// the first report with a number you hold no effect for.</para></summary>
    /// <param name="ramPoolSize">Total RAM pool size in bytes. The report
    /// carries 32767 for anything larger, the most a game reads from
    /// it.</param>
    /// <param name="simultaneousEffectsMax">Max effects the device can play
    /// simultaneously, up to 40. 0 leaves it at 40. Past it the game's
    /// CreateEffect returns DIERR_DEVICEFULL.</param>
    /// <param name="deviceManagedPool">True if the device manages effect block allocation.</param>
    /// <param name="sharedParameterBlocks">True if effect parameter blocks can be shared.</param>
    public void PublishPidPool(ushort ramPoolSize, byte simultaneousEffectsMax,
                               bool deviceManagedPool, bool sharedParameterBlocks)
    {
        ThrowIfDisposed();
        BeforePidLock?.Invoke();
        lock (_pidStateLock)
        {
            // Again under the lock: StopThreads marks the controller
            // disposed under it before the teardown unmaps the section, as
            // it does under the submit lock for the submit paths.
            ThrowIfDisposed();
            IntPtr view = EnsurePidStateViewLocked();
            if (view == IntPtr.Zero) return;
            SharedMemoryIO.WritePidPool(view, ref _pidStateSeqNo,
                ramPoolSize, simultaneousEffectsMax,
                deviceManagedPool, sharedParameterBlocks);
        }
    }

    /// <summary>The Block Load Report as it stands: the number the driver
    /// gave the most recent Create New Effect, how that went, and the RAM
    /// left. The driver fills it before the game's call returns, so a game
    /// can have made its next effect by the time <c>OutputReceived</c>
    /// delivers this one. Take an effect's number from the first byte of its
    /// own reports, which name it, and this for a look at the pool.
    ///
    /// All zero until a game makes the first effect.</summary>
    public HMPidBlockLoad GetCurrentPidBlockLoad()
    {
        ThrowIfDisposed();
        BeforePidLock?.Invoke();
        lock (_pidStateLock)
        {
            ThrowIfDisposed();
            IntPtr view = EnsurePidStateViewLocked();
            if (view == IntPtr.Zero) return default;
            var (ebi, stat, ram) = SharedMemoryIO.ReadPidBlockLoad(view);
            return new HMPidBlockLoad(ebi, stat, ram);
        }
    }

    /// <summary>Legacy / override: manually publish the Block Load
    /// Report state. The driver numbers effects and fills this report itself
    /// at each Create New Effect, before the game's call returns, and a
    /// program has no need to. Calling this overwrites the report until the
    /// next Create New Effect. The game has read its number by the time
    /// <c>OutputReceived</c> delivers the Create New Effect report, so a call
    /// from that handler does not change it.</summary>
    public void PublishPidBlockLoad(byte effectBlockIndex, PidLoadStatus loadStatus,
                                    ushort ramPoolAvailable)
    {
        ThrowIfDisposed();
        BeforePidLock?.Invoke();
        lock (_pidStateLock)
        {
            ThrowIfDisposed();
            IntPtr view = EnsurePidStateViewLocked();
            if (view == IntPtr.Zero) return;
            SharedMemoryIO.WritePidBlockLoad(view, ref _pidStateSeqNo,
                effectBlockIndex, (byte)loadStatus, ramPoolAvailable);
        }
    }

    /// <summary>Send the PID State report (HID PID 1.0 §5.8), which tells a
    /// game what became of an effect.
    ///
    /// <para>Call it when an effect starts, when it is stopped, and when it
    /// has run its time, with that effect's number and
    /// <see cref="PidStateFlags.EffectPlaying"/> set or clear. Windows marks
    /// an effect as playing when the game starts it and takes the mark back
    /// when this report says so. Without the call an effect that has run its
    /// time stays "playing" for the game: <c>GetEffectStatus</c> returns
    /// <c>DIEGES_PLAYING</c>, and the effect's state in
    /// Windows.Gaming.Input is Running. Call it as well when a Device Control
    /// report pauses the device, continues it, resets it or switches the
    /// actuators, since a game reads those flags with
    /// <c>GetForceFeedbackState</c>.</para>
    ///
    /// <para>Each call sends one input report, in the layout the descriptor
    /// declares. It takes turns with the input frames, so neither holds up the
    /// other. A state that still waits for a read is replaced by the next one
    /// of the same effect. The report
    /// goes out on a controller whose descriptor declares PID State as an
    /// input report of its own, which
    /// <see cref="HidDescriptorBuilder.AddPidFfbBlock"/>'s block does and
    /// the SideWinder Force Feedback 2. Through 2.4.4 no report went out.
    /// On the UMDF2 backend it takes the 2.4.5 driver.</para>
    ///
    /// <para>A program can also ask for the latest state with
    /// <c>HidD_GetInputReport</c>, or with <c>HidD_GetFeature</c> where the
    /// descriptor declares it as a feature report. Until the first call it
    /// says power on and actuators enabled. At a Device Reset the library
    /// sends the state itself: no effect plays, a pause has ended, the
    /// actuators are enabled, and the power and the two switches stay as
    /// published.</para></summary>
    /// <param name="effectBlockIndex">The effect's number, 0 for a change
    /// that belongs to no effect. On a descriptor that counts 0 as an
    /// effect's number the report does not go out with it.</param>
    /// <param name="flags">The effect's and the device's state.</param>
    public void PublishPidState(byte effectBlockIndex, PidStateFlags flags)
    {
        ThrowIfDisposed();
        BeforePidLock?.Invoke();
        lock (_pidStateLock)
        {
            ThrowIfDisposed();
            IntPtr view = EnsurePidStateViewLocked();
            if (view == IntPtr.Zero) return;
            // Under the lock to the end: the teardown marks the controller
            // disposed under it before it closes the event and the USB/IP
            // device.
            if (UsbipHandle is { } usbip)
            {
                usbip.Device.SendPidState(view, ref _pidStateSeqNo, effectBlockIndex, (byte)flags);
                return;
            }
            bool sends = _pidStateInput is { } report && report.CanSend(effectBlockIndex);
            SharedMemoryIO.WritePidState(view, ref _pidStateSeqNo, effectBlockIndex, (byte)flags, sends);
            if (sends) SharedMemoryIO.SignalInput(_inputEvent);
        }
    }

    // The PID State input report of the descriptor Windows has, null for a
    // descriptor without one.
    private readonly Internal.PidStateInput? _pidStateInput;

    // T26-2: set once at ctor, read every frame in SubmitState. Only Xbox-
    // VID profiles have an XUSB companion (HMXInput.dll) that reads the
    // GIP-format byte slice; for every other profile the bytes are
    // unconditionally unused, so we can skip the per-frame packing AND the
    // 14-byte Marshal.Copy entirely. ~60-80 instructions saved per frame.
    private readonly bool _packsGipBuffer;

    // Set once at ctor for a pad Windows.Gaming.Input reads on the XUSB
    // companion (PresentationPlan.WgiOnCompanion): the companion's rumble
    // packets are raised as xinputhid's HID output report, or dropped when
    // they set no motor.
    private readonly bool _rumbleByCompanion;
    private readonly XinputhidRumble? _companionRumble;

    internal HMController(HMContext context, int slot, Internal.ControllerLease lease, HMProfile profile, string? instanceId,
                          Internal.Usbip.UsbipBackendHandle? usbipHandle = null,
                          string? identityKey = null, HMProfile? presented = null)
        : this(context, lease.TransportIndex, profile, instanceId, usbipHandle, identityKey, presented ?? profile)
    {
        Slot = slot;
        Lease = lease;
    }

    // The form the checks build a controller through by reflection: the
    // profile runs as it is.
    private HMController(HMContext context, int index, HMProfile profile, string? instanceId,
                         Internal.Usbip.UsbipBackendHandle? usbipHandle,
                         string? identityKey)
        : this(context, index, profile, instanceId, usbipHandle, identityKey, profile)
    {
    }

    private HMController(HMContext context, int index, HMProfile profile, string? instanceId,
                         Internal.Usbip.UsbipBackendHandle? usbipHandle,
                         string? identityKey, HMProfile presented)
    {
        _context = context;
        Index = index;
        InstanceId = instanceId;
        IdentityKey = identityKey ?? Internal.DeviceIdentity.DefaultKey(index);
        Profile = profile;
        Presented = presented;
        if (!ReferenceEquals(presented, profile) && usbipHandle == null && profile.Inner.HasDescriptor)
        {
            var (id, bytes, _) = Internal.DeviceOrchestrator.DriverInputReport(profile.Inner);
            _ownFormat = profile.Inner.GetOrBuildReportBuilder();
            _ownFrameLength = id == 0 ? bytes : bytes - 1;
        }
        else if (!ReferenceEquals(presented, profile)) _otherFormRaw = OtherFormRawLengths(profile.Inner, presented.Inner);
        UsbipHandle = usbipHandle;
        if (usbipHandle?.Device.Audio != null)
            UsbAudio = new HMUsbAudio(presented.Inner, usbipHandle.Device);

        // v1.3.0 T10: cached per-profile builder; same descriptor + same
        // maps produce identical output, so each CreateController for a
        // given profile reuses the same configured builder instead of
        // re-parsing the descriptor on every ctor.
        _reportBuilder = presented.Inner.GetOrBuildReportBuilder();
        _reportBuffer = new byte[_reportBuilder.InputReportByteSize];
        // HatRaw is a number in the range of the profile the consumer fills
        // the state for.
        if (profile.Inner.HasDescriptor && profile.Inner.GetOrBuildReportBuilder().HatSwitch is { } ownHat)
            (_hatFirst, _hatLast) = (ownHat.LogicalMin, ownHat.LogicalMax);
        _hatRawIsAngle = (_hatFirst, _hatLast) != (0, 7)
            || _reportBuilder.HatSwitch is { } sent && (sent.LogicalMin, sent.LogicalMax) != (_hatFirst, _hatLast);
        // A USB/IP device built from the descriptor sends the report a pad
        // carries its Guide button in, when the descriptor declares one
        // outside the layout report.
        // A button map that places the button in the layout report says
        // where this pad sends it.
        if (usbipHandle is { Device.Derived: true }
            && !(presented.Inner.ButtonMap is { Length: > 10 } map && map[10] >= 0))
            _guideReport = _reportBuilder.GuideReport;
        // On UMDF2 the same for a Bluetooth Xbox pad's form.
        else if (usbipHandle == null && presented.Inner.GuideInItsOwnReport)
            _guideReport = _reportBuilder.GuideReport;
        _pidStateInput = presented.Inner.HasDescriptor ? Internal.PidStateInput.Find(presented.Inner.GetOrBuildReportMap()) : null;
        _unnumberedOutputs = usbipHandle == null && presented.Inner.UnnumberedOutputs;
        _keptAxes = _reportBuilder.KeepsLookups ? new float[HidReportBuilder.MaxKeptWrites] : null;

        // Snapshot the layout projections once (audit 1n): see the field
        // declarations. Profile.Sticks/Triggers allocate per access. The
        // slots are the profile's the consumer fills the state for,
        // Profile, whose layout can differ from the presented form's
        // (switch-pro's right stick is Rx/Ry, switch-pro-usb's Z/Rz). The
        // presented form encodes what the slots read.
        _cachedSticks = profile.Sticks;
        _cachedTriggers = profile.Triggers;
        _slotLtDeclared = _cachedTriggers.Count > 0;
        _slotRtDeclared = _cachedTriggers.Count > 1;
        _slotLtField = _slotLtDeclared ? _cachedTriggers[0].Axis : HMAxis.None;
        _slotRtField = _slotRtDeclared ? _cachedTriggers[1].Axis : HMAxis.None;

        // Resolve the canonical trigger axes once (issue #34): axisMap-
        // declared override wins, else the Z/Rz defaults PadForge writes.
        // An axis has one use, so a default counts only when the profile has
        // no stick there and not the other trigger.
        // HidDescriptorBuilder puts a right stick on Z and Rz and the
        // triggers on Rx and Ry, and an Xbox 360 pad with such a descriptor
        // had both triggers half pulled in XInput while the stick was at
        // rest.
        var axisMap = profile.Inner.AxisMap;
        HMAxis Named(string role) => ResolveCanonicalAxis(axisMap, role, HMAxis.None);
        HMAxis namedLt = Named("lefttrigger"), namedRt = Named("righttrigger");
        HMAxis namedLx = Named("leftstickx"), namedLy = Named("leftsticky");
        HMAxis namedRx = Named("rightstickx"), namedRy = Named("rightsticky");
        bool OnAStick(HMAxis axis)
        {
            foreach (var s in _cachedSticks) if (s.XAxis == axis || s.YAxis == axis) return true;
            return axis == namedLx || axis == namedLy || axis == namedRx || axis == namedRy;
        }
        _canonicalLt = namedLt != HMAxis.None ? namedLt : OnAStick(HMAxis.Z) || _slotRtField == HMAxis.Z ? HMAxis.None : HMAxis.Z;
        _canonicalRt = namedRt != HMAxis.None ? namedRt : OnAStick(HMAxis.Rz) || _slotLtField == HMAxis.Rz ? HMAxis.None : HMAxis.Rz;
        // A stick the profile does not list, or lists with one way, takes
        // the axis its axisMap names, else its usual one, but never one that
        // another stick or a trigger has: a wheel's pedals are not a stick.
        HMAxis Usual(HMAxis axis) =>
            OnAStick(axis) || axis == _slotLtField || axis == _slotRtField || axis == namedLt || axis == namedRt ? HMAxis.None : axis;
        HMAxis LeftAxis(HMAxis listed, HMAxis named, HMAxis usual) =>
            listed != HMAxis.None ? listed : named != HMAxis.None ? named : Usual(usual);
        _slotLx = LeftAxis(_cachedSticks.Count > 0 ? _cachedSticks[0].XAxis : HMAxis.None, namedLx, HMAxis.X);
        _slotLy = LeftAxis(_cachedSticks.Count > 0 ? _cachedSticks[0].YAxis : HMAxis.None, namedLy, HMAxis.Y);
        // The right stick is the second stick the profile lists, or the axes
        // its axisMap names, as a guitar's does for its whammy bar and tilt.
        // A profile with neither takes Rx and Ry, or Sony's Z and Rz when a
        // program writes those instead.
        (HMAxis First, HMAxis Else) RightAxis(bool x)
        {
            if (_cachedSticks.Count > 1) return (x ? _cachedSticks[1].XAxis : _cachedSticks[1].YAxis, HMAxis.None);
            HMAxis usual = x ? HMAxis.Rx : HMAxis.Ry, other = x ? HMAxis.Z : HMAxis.Rz;
            HMAxis named = x ? namedRx : namedRy;
            if (named != HMAxis.None) return (named, usual == named ? HMAxis.None : Usual(usual));
            return (Usual(usual), Usual(other));
        }
        (_slotRx, _slotRxElse) = RightAxis(true);
        (_slotRy, _slotRyElse) = RightAxis(false);
        _slotRxRest = _slotRx != HMAxis.None && _slotRx == ControllerProfile.WhammyAxisOf(profile.Inner.Layout) ? 0.0 : 0.5;
        // The descriptor path reads the state's axes by key itself
        // (BuildReportInto), so a presented form that puts a stick or trigger
        // on other axes than Profile gets the keys moved to its own, once per
        // frame, into a dictionary of its own. Null for every other
        // controller.
        if (!ReferenceEquals(presented, profile)) _formAxisMoves = FormAxisMoves(profile, presented);

        // Only a controller with an XUSB companion (HMXInput.dll) has a
        // reader of the GIP-format slice, on IOCTL_XUSB_GET_STATE. An
        // xinputhid controller publishes XInput through the upper filter,
        // and every other controller has no XInput at all, so the 14-byte
        // packing is skipped for them: the presentation plan decides it
        // with the companion it makes (PresentationPlan.PacksGip). A USB/IP
        // controller has no companion.
        var plan = PresentationPlan.Of(presented.Inner);
        _packsGipBuffer = usbipHandle == null && plan.PacksGip;
        _rumbleByCompanion = usbipHandle == null && plan.WgiOnCompanion;
        if (_rumbleByCompanion) _companionRumble = XinputhidRumble.For(presented.Inner.GetOrBuildReportMap());
        _companionShare = _packsGipBuffer && presented.Layout is HMGamepadLayout pad
                          && System.Linq.Enumerable.Any(pad.ExtraButtons, b => b.Role == HMButtonRole.Share);
        // From here a sweep's release of this process's sections leaves the
        // ones this controller's threads write until its own Dispose
        // (SharedMemoryIO.Hold). The create mapped them before this, and
        // its hold on CreateGate's read side kept the release out until now.
        SharedMemoryIO.Hold(index, OnDeviceRemoved);
        _inputView = SharedMemoryIO.EnsureInputMapping(index);
        // 2.1.0: count from above every frame a driver worker on the index
        // may have read, so the signal gate never takes this controller's
        // frame for one already read.
        _inputSeqNo = SharedMemoryIO.InputSeqStart(index);
        _inputEvent = SharedMemoryIO.GetInputEvent(index);
        _companionInputEvent = _packsGipBuffer
            ? SharedMemoryIO.GetCompanionInputEvent(index) : IntPtr.Zero;
        // A USB/IP device's input pump waits on the input event too and
        // counts itself nowhere, so its frames always signal.
        _signalView = usbipHandle == null ? SharedMemoryIO.GetSignalView(index) : IntPtr.Zero;

        // Issue #67. A keyboard, mouse or digitizer profile gets every frame
        // delivered, and so does an "other" profile whose descriptor has
        // such a collection, the shape a consumer built before the types
        // existed. On either backend: a USB/IP device acknowledges delivery
        // from its side as the UMDF2 driver does (UsbipEmulatedDevice,
        // NoteCarriedLocked).
        if (presented.Inner.HasDescriptor)
        {
            var kbm = presented.Inner.GetOrBuildKeyboardMousePacker();
            if (kbm.HasAny) _kbm = kbm;
            _deliverEvery = presented.Inner.DeliversEveryReport(kbm);
            _kbmDataReportId = presented.Inner.KeyboardMouseDataReportId(kbm);
        }

        // v1.3.5: pre-allocate vendor-blob buffer + encoder state ONLY when
        // the profile arms (a Sony Bluetooth pad after the handshake) or is
        // always armed. Profiles with extendedReport metadata but neither
        // (every generic profile) never run the codec, so the buffer would
        // be dead memory and the SubmitState hot path would carry an unused
        // extended-write branch (issue #21). Since 2.3.0 the USB Sony
        // profiles are always armed: a pad on USB streams its whole report
        // from power-on, and only the codec carries SubmitState's motion,
        // touch and battery, which their descriptors' own fields lack.
        // alwaysArmed profiles (Switch 2 Pro) skip the handshake entirely:
        // their real firmware streams the vendor report from power-on, and
        // their descriptor's FIRST declared input report is an opaque
        // vendor blob, so the legacy fallback path has no buttons or axes
        // to fill and every consumer would read a live device that never
        // moves.
        // The extended report this controller sends: the presented profile's,
        // or on a USB/IP device with no HID interface the one its
        // presentation sends, as the XUSB function sends its 20-byte input
        // report for a profile whose descriptor is the UMDF2 backend's.
        _extSpec = usbipHandle is { Device.Descriptors.HasHidInterface: false } noHid
            ? noHid.Device.Presentation.Report
            : presented.Inner.ExtendedReport;
        _rawFrameLength = usbipHandle?.Device.RawFrameLength ?? 0;
        bool alwaysArmed = _extSpec?.AlwaysArmed == true;
        _rawVerbatimReportId = _extSpec?.ReportIdByte ?? 0;
        _rawEmitsVerbatim = alwaysArmed && _rawVerbatimReportId != 0;
        bool armOnDeclared = _extSpec?.ArmOn != null
                          && _extSpec.ArmOn.Count > 0;
        if (_extSpec != null && (armOnDeclared || alwaysArmed))
        {
            _extendedReportBuffer = new byte[_extSpec.Size];
            _extEncoderState = new VendorBlobCodec.EncoderState { NoBatteryYet = true };
            if (VendorBlobProgram.Get(_extSpec).ReportsEffects)
                _extEncoderState.Effects = _triggerEffects = Internal.TriggerEffects.For(presented.Inner.ExtendedOutputReport);
            _rawTriggerStatus = Internal.RawTriggerStatus.For(_extSpec, _triggerEffects);
            _extendedModeArmed = alwaysArmed;
        }

        // v2.0.0: the device model. The profile compiled at load and at
        // create's validation, so this reuses that work.
        var model = presented.Inner.GetOrCompileModel();
        // The UMDF2 form of a protocol runs here, behind the input section:
        // on the UMDF2 driver, and on a derived USB/IP device, which plays
        // the driver's half of the section. An authored USB/IP device runs
        // its protocol itself, and so does a USB/IP profile's controller a
        // check builds on process memory alone.
        if (presented.Inner.Protocol != null
            && (usbipHandle != null ? usbipHandle.Device.Derived : !presented.Inner.RequiresUsbipBackend))
        {
            var compiled = Internal.Usbip.CompiledProtocol.Compile(presented.Inner, null)!;
            _host = new Internal.ProtocolHost(presented.Inner, compiled, index, new SectionChannel(this), _submitLock);
            _hostCommand = new byte[Math.Max(SharedMemoryIO.DATA_CAPACITY + 1, Internal.Programs.ProgramForm.MaxReport)];
        }
        _protocolEngine = usbipHandle?.Device.Protocol ?? _host?.Engine;
        if (presented.Inner.StateBlock != null)
        {
            _stateBlockSpec = presented.Inner.StateBlockSpecForCodec();
            _stateBlockBuffer = new byte[_stateBlockSpec.Size];
            _stateBlockEncoder = new VendorBlobCodec.EncoderState();
            // The block's fields as a state program, bound once: the kernel
            // the build generated from the same JSON, or the interpreter. A
            // block the program form cannot say stays with the codec.
            if (model.StateProgram is { } stateProgram) _stateRunner = Internal.ProgramBinder.BindState(stateProgram);
        }
        if (model.Decoders.Length > 0)
        {
            _decoders = ProgramBinder.BindDecoders(model);
            int need = 1;
            foreach (var d in model.Decoders) need = Math.Max(need, d.MinLength);
            _decodeInput = GC.AllocateArray<byte>(Math.Max(need, SharedMemoryIO.DATA_CAPACITY + 1) + Internal.Programs.ProgramForm.Slack + 1, pinned: true);
            _decodeOutput = GC.AllocateArray<byte>(Internal.Programs.ProgramForm.MaxReport, pinned: true);
        }
        // A sensor timestamp that holds while a register's condition does, as
        // a Triton's holds while its IMU is off.
        if (_extEncoderState != null && _extSpec != null
            && VendorBlobProgram.Get(_extSpec).HoldWhile is { } hold)
        {
            _extEncoderState.Hold = ConditionParser.Parse(hold, model.Registers, "$.extendedReport.fields[].holdWhile");
            _extEncoderState.HoldRegisters = _protocolEngine?.RegisterWords ?? model.Registers.Initial;
        }

        // v2.0.0: the profile's controller ports, whose report goes out
        // once now so the device starts from it, and its USB/IP protocol.
        Ports = new HMPortSet(this, presented.Inner);
        lock (_submitLock) Ports.PublishInitialLocked();
        if (_protocolEngine is { } engine)
            DeviceProtocol = new HMDeviceProtocol(engine);

        // Output passthrough is best-effort. If the section can't be created
        // (rare: only LocalService permission issues) we just don't raise
        // OutputReceived events.
        _stream = StreamClock.Compile(presented.Inner, model.Registers);
        if (_stream != null && _extSpec is { SendsOnClock: true })
        {
            // Issue #72: the device reports on its own clock. The first
            // report goes out now, so the device streams before any driver
            // opens it, and the grid runs from it: a report each period,
            // whatever the consumer submits. MissedTick.NextPoll holds the
            // grid, and a late wake skips the periods it missed rather than
            // sending them in a burst (DeviceClock.NextDue). A submit never
            // moves the clock: its NotBefore is 0 and no submit path calls
            // FrameSent.
            _sendOnClock = true;
            _lastSubmitted = new HMGamepadState();
            long origin;
            lock (_submitLock)
            {
                // A frame that fails to go out does not end the device, as
                // a tick that fails does not end the clock (DeviceClock.Loop).
                try { SubmitStateCore(in _lastSubmitted); } catch { }
                origin = System.Diagnostics.Stopwatch.GetTimestamp();
            }
            var grid = new StreamGridTick(_stream.PeriodTicks, origin, RepeatLastFrame);
            var clock = new DeviceClock<StreamGridTick>(grid, MissedTick.NextPoll, $"HMIdleFrames_{index}",
                everyChangeWakes: true);
            _idleClock = clock;
            _idleThread = clock.Thread;
            clock.Start();
        }
        else if (_stream != null)
        {
            // Publish one frame immediately so the device is already
            // streaming when a driver opens it, then keep the cadence up
            // whenever the consumer goes quiet. A device with ports repeats
            // the ports' report as it stands, which went out above: a default
            // state would go to port 1 and plug a controller into it.
            if (Ports.Count > 0)
                lock (_submitLock) Ports.RememberReportLocked();
            else
                _lastSubmitted = new HMGamepadState();
            var tick = new StreamTick(_stream, _protocolEngine?.RegisterWords, RepeatLastFrame,
                () => Volatile.Read(ref _lastSubmitTimestamp));
            // Every change the tick reads wakes the clock or only moves its
            // next repeat later: a consumer's frame moves the timer
            // (FrameSent), and a command or a reset that changes the
            // registers a stream's condition or period reads wakes it
            // through the engine.
            var clock = new DeviceClock<StreamTick>(tick, MissedTick.Drop, $"HMIdleFrames_{index}",
                everyChangeWakes: true);
            _idleClock = clock;
            _idleThread = clock.Thread;
            if (_stream.ReadsRegisters && _protocolEngine != null)
                _protocolEngine.RegistersChanged = WakeIdleClock;
            clock.Start();
        }

        try
        {
            _outputView = SharedMemoryIO.EnsureOutputMapping(index);
            // A game that makes 40 effects at once writes 164 reports in
            // about 6 ms, and the ring holds 64. With this priority the
            // thread takes them while other programs keep every processor
            // busy. On a force feedback device the game waits for it when it
            // is late all the same (driver.c WaitForReader).
            var output = new Thread(OutputPollLoop)
            {
                IsBackground = true,
                Name = $"HMOutputReader_{index}",
                Priority = ThreadPriority.Highest,
            };
            output.Start();
            _outputThread = output;
            // Publish the thread so the teardown's unmap
            // (SharedMemoryIO.DestroyController) stops it first (issue #45).
            // The sweep leaves a held index's view alone.
            SharedMemoryIO.RegisterOutputPump(index, _outputCts, _outputThread);
        }
        catch
        {
            _outputView = IntPtr.Zero;
        }
        if (_deliverEvery) lock (s_deliverEvery) s_deliverEvery.Add(this);
    }

    /// <summary>Starts the protocol host's clock. The create calls it once
    /// the device has started and this controller runs its output reader,
    /// so a command a host wrote while the device started waits in the
    /// output ring. A controller built on process memory, as the probes
    /// build one, runs no clock.</summary>
    internal void StartProtocol() => _host?.Start();

    // Resolve a canonical trigger axis from a profile's axisMap: the
    // axisMap-declared role position wins, else the given default. Runs
    // ONCE per controller at construction (issue #34). The walk's
    // case-insensitive compares and hex parse used to run inside every
    // SubmitState, twice, for a per-profile constant.
    internal static HMAxis ResolveCanonicalAxis(
        Dictionary<string, string>? axisMap,
        string roleName,
        HMAxis canonicalDefault)
    {
        if (axisMap == null) return canonicalDefault;
        // LAST match wins on duplicate roles (audit of #34): ApplyAxisMap
        // assigns semantic slots last-wins, so canonical resolution must
        // agree or a malformed duplicate-role map would read one axis and
        // write another. Shipped maps declare each role once.
        HMAxis resolved = canonicalDefault;
        foreach (var kvp in axisMap)
        {
            if (kvp.Value == null) continue;
            if (!string.Equals(kvp.Value, roleName, StringComparison.OrdinalIgnoreCase))
                continue;
            ushort usage;
            try { usage = Convert.ToUInt16(kvp.Key, 16); }
            catch { continue; }
            if (usage <= 0xFF) usage |= 0x0100;
            resolved = (HMAxis)usage;
        }
        return resolved;
    }

    // Canonical-first, field-key-fallback trigger resolution. PadForge writes
    // axes[Z]/axes[Rz] via ResolveAxisByRole canonical defaults; the
    // HIDMaestroTest / StandardAxes path writes axes[layout.triggers[N].Axis]
    // (Vx/Vy for the unified xbox-360-* profiles). Both must feed the GIP
    // buffer that drives the XUSB companion's XInput / WGI dispatch. Same
    // resolution rule that HidReportBuilder's combined-Z synthesis uses.
    // The canonical axis arrives pre-resolved (ctor-cached, issue #34).
    internal static double ResolveTrigger(
        Dictionary<HMAxis, float>? axes,
        IReadOnlyList<HMSimpleTrigger> triggers,
        int slot,
        HMAxis canonical)
    {
        if (axes == null) return 0.0;
        bool declared = slot < triggers.Count;
        return SlotTrigger(axes, canonical, declared, declared ? triggers[slot].Axis : HMAxis.None);
    }

    /// <summary><see cref="ResolveTrigger"/> with the trigger field's key
    /// already read from the layout, as ResolveSimpleSlots passes the keys
    /// its constructor read.</summary>
    private static double SlotTrigger(Dictionary<HMAxis, float> axes, HMAxis canonical, bool declared, HMAxis field)
    {
        if (canonical != HMAxis.None && axes.TryGetValue(canonical, out var v)) return WireArith.Normalized(v, 0.0);
        if (declared && axes.TryGetValue(field, out v)) return WireArith.Normalized(v, 0.0);
        // A descriptor with no declared triggers (every Valve state
        // packet, both Switch 2 Pro profiles) has no field to fall back
        // to. The canonical axis above is the whole answer, and it is
        // what StandardAxes writes. Reading Z and Rz here regardless of
        // the axisMap took the Switch 2 Pro's right stick Y, which is
        // Rz, for its right trigger (issue #66).
        return 0.0;
    }

    // The report the pad sends its Guide button in, outside the layout
    // report, and the button as that report last carried it. Written under
    // _submitLock.
    private readonly (byte ReportId, int FrameBytes, int BitOffset)? _guideReport;
    private bool _guideReportDown;

    // A Bluetooth Xbox pad's form on UMDF2: its output report is numbered and
    // the profile's own is not, so OutputReceived gets it without its ID, as
    // UsbipEmulatedDevice hands it over on USB/IP.
    private readonly bool _unnumberedOutputs;

    // On UMDF2, the layout report SubmitState last wrote for a pad with a
    // Guide report, whether it is still the last one the device got, and
    // whether this submit left it unwritten. Under _submitLock.
    private byte[]? _guideLayout;
    private bool _guideLayoutStands;
    private bool _layoutSkipped;
    private byte[]? _guideFrame;

    // How long a frame around the Guide report waits for the driver to have
    // handed the one before it to Windows.
    private const int GuideDeliveryTimeoutMs = 50;

    /// <summary>On UMDF2, whether a pad that sends its Guide button in a
    /// report of its own leaves this layout report unwritten: the button is
    /// down and the report equals the last one. xinputhid reads the button as
    /// released at each layout report, so a repeated one would let go of it.
    /// The USB/IP device drops an equal report the same way
    /// (UsbipEmulatedDevice, _reportsOnChange). Caller holds
    /// _submitLock.</summary>
    private bool LeavesLayoutOut(ReadOnlySpan<byte> layout)
    {
        var last = _guideLayout ??= new byte[layout.Length];
        _layoutSkipped = _guideReportDown && _guideLayoutStands && last.AsSpan().SequenceEqual(layout);
        if (_layoutSkipped) return true;
        layout.CopyTo(last);
        _guideLayoutStands = true;
        return false;
    }

    /// <summary>On UMDF2, what a raw frame changes in what a pad with a Guide
    /// report last got. A layout report takes the place of the one
    /// SubmitState wrote, and xinputhid reads the button as released at it,
    /// so the next state goes out whole even when it equals the one before
    /// the frame. The button's own report still stands for a program that
    /// reads HID, so a state with the button up sends it. A raw Guide report
    /// carries the button itself. Caller holds _submitLock.</summary>
    private void NoteRawFrame(ReadOnlySpan<byte> report, bool extended)
    {
        if (_guideReport is not { } guide || UsbipHandle != null) return;
        if (!extended || report[0] == _reportBuilder.InputReportId) _guideLayoutStands = false;
        else if (report[0] == guide.ReportId)
        {
            int at = 1 + guide.BitOffset / 8;
            _guideReportDown = at < report.Length && (report[at] >> (guide.BitOffset % 8) & 1) != 0;
        }
    }

    /// <summary>The Guide report on UMDF2. The driver holds one frame, the
    /// newest, so the layout report before it and the Guide report itself are
    /// each waited for until the driver has handed them to Windows, and the
    /// Guide report follows every layout report while the button is down. A
    /// submit with the button up waits for nothing. Caller holds
    /// _submitLock.</summary>
    private void WriteGuideReport((byte ReportId, int FrameBytes, int BitOffset) guide, bool down)
    {
        if (down ? _guideReportDown && _layoutSkipped : !_guideReportDown) return;
        _guideReportDown = down;
        var report = _guideFrame ??= new byte[guide.FrameBytes];
        Array.Clear(report);
        report[0] = guide.ReportId;
        if (down) report[1 + guide.BitOffset / 8] |= (byte)(1 << (guide.BitOffset % 8));
        if (!_layoutSkipped) AwaitGuideDelivery();
        SubmitRawExtendedReportCore(report);
        AwaitGuideDelivery();
    }

    private void AwaitGuideDelivery()
    {
        if (!SharedMemoryIO.InputAckSupported(Index)) return;
        int timeout = _deliveryMisses >= 3 ? 0 : GuideDeliveryTimeoutMs;
        _deliveryMisses = SharedMemoryIO.WaitInputDelivered(Index, _inputSeqNo, timeout) ? 0 : _deliveryMisses + 1;
    }

    private void SubmitGuideReport((byte ReportId, int FrameBytes, int BitOffset) guide, bool down)
    {
        if (UsbipHandle == null) { WriteGuideReport(guide, down); return; }
        if (down == _guideReportDown) return;
        _guideReportDown = down;
        var report = new byte[guide.FrameBytes];
        report[0] = guide.ReportId;
        if (down) report[1 + guide.BitOffset / 8] |= (byte)(1 << (guide.BitOffset % 8));
        UsbipHandle!.Device.SendGuideReport(report, down);
    }

    /// <summary>On USB/IP, a raw frame that is the pad's Guide report goes
    /// the way a state's button does: the device sends it as it is, again
    /// after each layout report while the button is down, and the next state
    /// starts from the button it carried. False for any other frame. Caller
    /// holds _submitLock.</summary>
    private bool SubmitRawGuideReport(ReadOnlySpan<byte> report)
    {
        if (_guideReport is not { } guide || report.Length != guide.FrameBytes || report[0] != guide.ReportId) return false;
        bool down = (report[1 + guide.BitOffset / 8] >> (guide.BitOffset % 8) & 1) != 0;
        _guideReportDown = down;
        UsbipHandle!.Device.SendGuideReport(report.ToArray(), down);
        return true;
    }

    /// <summary>Push the next input frame to the virtual controller.
    /// The SDK encodes <paramref name="state"/> into the active profile's
    /// HID report layout and publishes it via shared memory. The SDK copies
    /// whatever it keeps of the state for a later report, an idle repeat or
    /// the device clock's next report, <see cref="HMGamepadState.Axes"/>
    /// included, so the dictionary may be rewritten for the next frame once
    /// this returns.
    ///
    /// <para>A profile whose <c>extendedReport.send</c> is <c>"clock"</c>
    /// (the Steam Deck, the 2015 Steam Controller and the 2026 Steam
    /// Controller) reports on its own clock, one report every
    /// <c>idleFrameIntervalMs</c>, as the real device does. On it this call
    /// stores the state and sends nothing: the next report carries it,
    /// encoded then, so the device's packet counter advances once a report.
    /// An accumulating sensor timestamp (the 2026 Steam Controller's) advances
    /// once a report while <see cref="HMGamepadState.SensorTimestamp"/> is 0,
    /// on the SDK's own clock, and once per new consumer stamp otherwise: a
    /// report that carries a stamp already counted repeats the field.
    /// A state that a later call replaces before that report never goes
    /// out. The report rate is the device's whatever rate this is called
    /// at, and the state reaches the wire up to one period later, half a
    /// period on average.</para></summary>
    public void SubmitState(in HMGamepadState state)
    {
        ThrowIfDisposed();

        var latency = OnSubmitLatencyMicros;
        long micros;
        if (_sendOnClock)
        {
            long start = latency != null ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
            lock (_submitLock)
            {
                ThrowIfDisposed();
                KeepStateForClock(in state);
            }
            if (latency != null) latency(ElapsedMicros(start));
            return;
        }
        // Every submit path writes the shared section under _submitLock.
        // The section is a single-writer seqlock: two threads writing one
        // controller's frames at once could publish a frame mixed from both.
        lock (_submitLock)
        {
            ThrowIfDisposed();
            AwaitPreviousDelivery();
            micros = SubmitStateCore(in state, timed: latency != null);
            NoteFrameWritten();
            if (_guideReport is { } guide) SubmitGuideReport(guide, (state.Buttons & HMButton.Guide) != 0);
            if (_idleThread != null)
            {
                // Remembered for the idle pump, its axes copied, and the
                // timestamp is what keeps the pump from competing with a
                // live consumer. The pump's clock moves its timer past this
                // frame, so it does not wake while frames keep coming.
                KeepStateForClock(in state);
                long at = System.Diagnostics.Stopwatch.GetTimestamp();
                Volatile.Write(ref _lastSubmitTimestamp, at);
                _idleClock?.FrameSent(at);
            }
        }
        // Consumer code runs with no SDK lock held: a handler that disposes
        // this controller, on this thread or another, finds the lock free.
        if (latency != null) latency(micros);
    }

    /// <summary>Keep a state for the device clock, which encodes it after
    /// the submit returns: the next report of a profile that reports on its
    /// own clock (issue #72), or the idle repeat. The state as given, with
    /// its axes copied into the controller's own dictionary, whose entries
    /// are rewritten in place, so a call allocates nothing once the
    /// dictionary has held as many axes. A consumer that reuses its
    /// dictionary may rewrite it as soon as the submit returns. Caller holds
    /// _submitLock.</summary>
    private void KeepStateForClock(in HMGamepadState state)
    {
        Dictionary<HMAxis, float>? own = null;
        if (state.Axes is { } axes)
        {
            own = _clockAxes;
            own.Clear();
            foreach (var kv in axes) own[kv.Key] = kv.Value;
        }
        _lastSubmitted = state;
        _lastSubmitted.Axes = own;
        _lastSubmitWasRaw = false;
    }

    /// <summary>Encode and write one state. Returns the microseconds it took
    /// when <paramref name="timed"/>, the caller's own submit timed for
    /// <see cref="OnSubmitLatencyMicros"/>, else 0. Caller holds
    /// _submitLock.</summary>
    private long SubmitStateCore(in HMGamepadState state, bool timed = false)
    {
        if (!GivesFineHat(in state)) return EncodeStateLocked(in state, timed);
        var whole = WithHat(in state);
        return EncodeStateLocked(in whole, timed);
    }

    private long EncodeStateLocked(in HMGamepadState state, bool timed)
    {
        long startTicks = timed ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;

        // The arm flag is read once a frame, here: the output reader sets it
        // from another thread, and the slots below and the branch further
        // down must agree on it. The buffer, allocated only for a profile
        // that arms, is tested first, so any other profile's frame stops
        // at one field.
        bool useExtended = _extendedReportBuffer != null
                        && _extEncoderState != null
                        && _extSpec != null
                        && _extendedModeArmed;
        // Before the first arming as well, so a level given then counts.
        _extEncoderState?.NoteBattery(in state);

        // The six simple slots feed the ports, the state block, the codec
        // and the XUSB slice. The descriptor path reads the axes itself
        // (BuildReportInto), so a frame that takes it alone, every plain HID
        // profile's, skips their dictionary lookups. Resolving them has no
        // side effect.
        double mlx = 0, mly = 0, mrx = 0, mry = 0, mlt = 0, mrt = 0;
        if (useExtended || _packsGipBuffer || _stateBlockSpec != null || Ports.Count > 0)
            ResolveSimpleSlots(in state, out mlx, out mly, out mrx, out mry, out mlt, out mrt);

        // A device with controller ports: SubmitState is port 1.
        if (Ports.Count > 0)
        {
            Ports.SubmitLocked(0, in state, direct: false,
                (float)mlx, (float)mly, (float)mrx, (float)mry, (float)mlt, (float)mrt);
            return ElapsedMicros(startTicks);
        }

        // A device that builds its own reports (mechanism 2): encode its
        // state block. The device picks the layout, stamps its counters and
        // sends on its own clock whatever rate this is called at, so a submit
        // only replaces what the next report is built from. The block travels
        // in the section's extended lane, which the device reads back byte
        // for byte.
        if (_stateBlockSpec != null)
        {
            if (_stateRunner is { } runner)
                RunStateProgram(runner, in state, (float)mlx, (float)mly, (float)mrx, (float)mry, (float)mlt, (float)mrt);
            else
            {
                VendorBlobCodec.EncodeInput(_stateBlockSpec, in state, (float)mlx, (float)mly, (float)mrx, (float)mry,
                    (float)mlt, (float)mrt, _stateBlockBuffer!, _stateBlockEncoder!);
            }
            // On UMDF2 the block stays here: the protocol host builds the
            // reports the driver sends from it.
            if (_host != null)
            {
                _host.OnState(_stateBlockBuffer!);
                return ElapsedMicros(startTicks);
            }
            SharedMemoryIO.WriteInputFrame(
                _inputView, _inputEvent, ref _inputSeqNo,
                Array.Empty<byte>(), 0, null,
                dataOffset: 0,
                extendedData: _stateBlockBuffer!, extendedLen: _stateBlockSpec.Size, signalView: _signalView,
                wideView: WideFor(_stateBlockSpec.Size));

            return ElapsedMicros(startTicks);
        }

        byte[] report;
        // v1.3.5: vendor-blob path is gated on the host-side arm flag.
        // Sony BT controllers default to legacy short Report 0x01; the host
        // (Steam Input, Chrome's Gamepad API, dualsense-tester, ds.daidr.me)
        // issues a Get_Feature on 0x05 / 0x09 / 0x20 to switch real firmware
        // into vendor-blob mode (Report 0x31 / 0x11). The arm-watcher in
        // OutputPollLoop flips _extendedModeArmed when any of those reads
        // arrives via HidFeatureRead. Until then, fall through to the
        // descriptor-driven BuildReportInto path so joy.cpl, RawInput, and
        // generic HID consumers see structured X/Y/Rx/Ry through Report 0x01.
        // A profile whose extendedReport sets alwaysArmed starts armed and
        // never takes the legacy path, for controllers that stream the
        // vendor report from power-on rather than switching into it.
        // The codec runs after the host-side arm-handshake has fired, or
        // from the first frame on an always-armed profile. Profiles with
        // neither (every generic profile) take the legacy BuildReportInto
        // path, the one v1.3.4 used, and skip the per-frame codec cost
        // (field-list walk, CRC compute, byte re-encode). Bug #21: commit
        // 0cec81d gave the USB Sony profiles extendedReport metadata and
        // put them on the codec without the sensors that justify it. Since
        // 2.3.0 they are always armed on purpose, because a pad on USB
        // sends its whole report 0x01, motion, touch and battery included,
        // which the descriptor path cannot fill. useExtended is read at the
        // top of this method.
        if (useExtended)
        {
            // _extSpec's field list drives byte placement.
            // Sticks / triggers / buttons / hat encode through
            // VendorBlobCodec; CRC32 (if declared) is computed last. For
            // Sony BT, the buffer is full 78 bytes including byte[0] = RID
            // (0x31 / 0x11), so the driver must NOT prepend its own RID.
            // The driver-side WriteToInputReport recognizes the extended
            // path via the SHARED_INPUT.ExtendedReportSize > 0 hint set
            // alongside the legacy bytes below.
            VendorBlobCodec.EncodeInput(_extSpec!, in state,
                (float)mlx, (float)mly, (float)mrx, (float)mry, (float)mlt, (float)mrt,
                _extendedReportBuffer!, _extEncoderState!);
            report = _extendedReportBuffer!;
        }
        else
        {
            // v1.3.9: unified axes dict drives every declared analog input.
            // Hat priority chain (HatDegrees > HatHundredths > HatRaw > Hat)
            // picks the first non-null and ignores the rest.
            // _keptAxes holds the lookups the trigger passes reread, and is
            // null, an empty span, for a profile whose passes read none.
            _reportBuilder.BuildReportInto(_reportBuffer,
                axes: _formAxisMoves == null ? state.Axes : FormAxes(state.Axes),
                kept: _keptAxes,
                hatValue: (int)state.Hat,
                buttonMask: (uint)state.Buttons,
                hatDegrees: state.HatDegrees,
                hatHundredths: state.HatHundredths,
                hatRaw: state.HatRaw,
                highButtons: state.HighButtons);

            // v1.3.5: overlay profile-declared fixed bytes (e.g. DS5 Edge
            // USB activeProfile = 0x80 at byte 49 so dualsense-tester's
            // useInNormalMode check `byte && (byte & 3) === 0` succeeds
            // see profiles/sony/dualsense-edge.json inputDefaults). Codec
            // path doesn't need this: it walks ExtendedReport.fields which
            // already lists these as uint8 entries with `initial` values,
            // so the constants participate in CRC32 computation. Legacy
            // path has no CRC, so a post-encode overlay is fine.
            var inputDefaults = Presented.Inner.InputDefaults;
            if (inputDefaults != null)
            {
                int len = _reportBuffer.Length;
                foreach (var p in inputDefaults)
                {
                    if ((uint)p.Byte < (uint)len)
                        _reportBuffer[p.Byte] = (byte)p.Value;
                }
            }

            report = _reportBuffer;
        }

        // T26-2: pack the GIP-format buffer ONLY for Xbox-VID profiles.
        // The XUSB companion (HMXInput.dll) reads this slice on
        // IOCTL_XUSB_GET_STATE; non-Xbox profiles have no XUSB companion
        // bound, so the bytes are unused: skip the per-frame packing
        // entirely (~60-80 instructions saved). The downstream Marshal.Copy
        // is also skipped via the gipData=null path in WriteInputFrame.
        if (_packsGipBuffer)
        {
            PackXusbSlice(in state, mlx, mly, mrx, mry, mlt, mrt, _gipBuf);
            if (_companionShare && (state.Buttons & HMButton.Share) != 0) _gipBuf[13] |= 0x80;
        }

        if (_host != null) AwaitHostReply();

        // v1.3.5: two write paths, mutually exclusive per frame:
        //
        //  • Legacy (default, _extendedModeArmed=false or no ExtendedReport):
        //    SDK strips the Report ID byte at position 0 and the driver
        //    re-prepends ctx->FirstInputReportId, the ID the SDK gives it
        //    (DeviceOrchestrator.DriverInputReport). Result: the report this
        //    builder fills arrives at the kernel HID stack under its own ID
        //    (e.g. Report 0x01 for Sony BT). joy.cpl, RawInput, and generic
        //    HID consumers see structured X/Y/Rx/Ry per the legacy descriptor.
        //
        //  • Extended (post-arm, useExtended=true): SDK passes the full
        //    RID-included buffer (e.g. 78-byte Sony BT Report 0x31 with
        //    CRC32 trailer) via WriteInputFrame's extendedData parameter.
        //    Driver emits ExtendedReportData verbatim (no RID prepend).
        //    Steam Input, dualsense-tester, ds.daidr.me, and Chrome's
        //    Gamepad API decode the vendor-blob format. joy.cpl loses
        //    sticks in this state: same as real Sony hardware behavior
        //    once Steam runs and switches the controller to extended mode.
        //
        // dataLen capped at SharedMemoryIO.DATA_CAPACITY (256 bytes; widened
        // from 64 in 2026-04-23). T26-2: pass null for gipData on non-Xbox
        // profiles so WriteInputFrame skips the 14-byte Marshal.Copy.
        if (useExtended)
        {
            int extLen = _extSpec!.Size;
            SharedMemoryIO.WriteInputFrame(
                _inputView, _inputEvent, ref _inputSeqNo,
                Array.Empty<byte>(), 0,
                _packsGipBuffer ? _gipBuf : null,
                companionEvent: _companionInputEvent,
                dataOffset: 0,
                extendedData: report, extendedLen: extLen, signalView: _signalView, wideView: WideFor(extLen));
        }
        else
        {
            int dataStart = _reportBuilder.InputReportId != 0 ? 1 : 0;
            int dataLen = Math.Min(report.Length - dataStart, SharedMemoryIO.DATA_CAPACITY);
            if (_guideReport != null && UsbipHandle == null && LeavesLayoutOut(report.AsSpan(dataStart, dataLen)))
                return ElapsedMicros(startTicks);
            SharedMemoryIO.WriteInputFrame(
                _inputView, _inputEvent, ref _inputSeqNo, report, dataLen,
                _packsGipBuffer ? _gipBuf : null, dataStart,
                companionEvent: _companionInputEvent, signalView: _signalView);
        }

        return ElapsedMicros(startTicks);
    }

    /// <summary>The 14-byte slice the XUSB companion reads on
    /// IOCTL_XUSB_GET_STATE: thumbs, triggers and buttons. Its own method,
    /// so the one arithmetic's six conversions inline here and not into
    /// SubmitStateCore.</summary>
    private static void PackXusbSlice(in HMGamepadState state, double mlx, double mly, double mrx, double mry,
                                      double mlt, double mrt, byte[] gip)
    {
        // The one arithmetic (WireArith) on XInput's own ranges. A thumb
        // X is 0..65535 here, which companion.c reads as g - 32768.
        // XInput's thumb Y grows upward, the other way from the SDK's Y,
        // so it is an inverted field, sThumbY = Linear(v, -32768, 32767,
        // invert), and the slice carries 32767 - sThumbY, which
        // companion.c turns back. A trigger is the XInput byte t the
        // rule gives, carried as the smallest 10-bit g whose
        // g * 255 / 1023 (companion.c's integer decode) is t, so every
        // companion reads back the byte the rule chose.
        //
        // ResolveSimpleSlots gives all six in [0, 1], a NaN axis already at
        // its rest (0.5 for a thumb, 0 for a trigger), so each takes
        // WireArith.Unit, the same value as WireArith.Linear on such an
        // input. A thumb at rest reads 0 on both axes.
        ushort gipLx = (ushort)WireArith.Unit(mlx, 65535);
        ushort gipLy = (ushort)(32767 - ThumbY(mly));
        ushort gipRx = (ushort)WireArith.Unit(mrx, 65535);
        ushort gipRy = (ushort)(32767 - ThumbY(mry));
        ushort gipLt = XusbTrigger(mlt);
        ushort gipRt = XusbTrigger(mrt);
        gip[0]  = (byte)(gipLx & 0xFF); gip[1]  = (byte)(gipLx >> 8);
        gip[2]  = (byte)(gipLy & 0xFF); gip[3]  = (byte)(gipLy >> 8);
        gip[4]  = (byte)(gipRx & 0xFF); gip[5]  = (byte)(gipRx >> 8);
        gip[6]  = (byte)(gipRy & 0xFF); gip[7]  = (byte)(gipRy >> 8);
        gip[8]  = (byte)(gipLt & 0xFF); gip[9]  = (byte)(gipLt >> 8);
        gip[10] = (byte)(gipRt & 0xFF); gip[11] = (byte)(gipRt >> 8);
        // Button low byte: A,B,X,Y,LB,RB,LS,RS (XInput XUSB convention).
        // HMButton holds A through RightBumper at bits 0..5, where this
        // byte holds them, and LeftStick and RightStick at bits 8 and 9,
        // which go to 0x40 and 0x80.
        uint b = (uint)state.Buttons;
        const uint LowSix = (uint)(HMButton.A | HMButton.B | HMButton.X | HMButton.Y
                                   | HMButton.LeftBumper | HMButton.RightBumper);
        const uint Thumbs = (uint)(HMButton.LeftStick | HMButton.RightStick);
        gip[12] = (byte)((b & LowSix) | ((b & Thumbs) >> 2));
        // Button high byte. Bits 0..1 are Back/Start, bits 2..5 carry the
        // 4-bit hat: companion.c does (btnHigh >> 2) & 0x0F and switches
        // the result into wButtons.DPAD_* (companion.c:421-426). Guide
        // sits above the hat at bit 6 (0x40). HMXInput.dll's
        // IOCTL_XUSB_GET_STATE handler translates 0x40 to the undocumented
        // XINPUT_GAMEPAD_GUIDE bit (0x0400) returned by XInputGetStateEx.
        // Pre-v1.3.3 the hat bits were never written, so XInput consumers
        // hitting xusb22 directly (SDL3 XInput backend, sample-quality
        // XInput apps) saw no d-pad on Xbox 360 wired (#19). HID-derived
        // consumers (joy.cpl/DI, SDL3-HID, browsers via WGI) were
        // unaffected because BuildReportInto correctly populates the
        // descriptor's Hat Switch usage. Mask against 0x0F so a future
        // HMHat extension can't smear into Back/Start bits below.
        // HMButton holds Back and Start at bits 6 and 7, which go to 0x01
        // and 0x02, and Guide at bit 10, which goes to 0x40.
        const uint BackStart = (uint)(HMButton.Back | HMButton.Start);
        uint btnHigh = ((b & BackStart) >> 6)
                     | (((uint)(byte)state.Hat & 0x0F) << 2)
                     | ((b & (uint)HMButton.Guide) >> 4);
        gip[13] = (byte)btnHigh;
    }

    /// <summary>The companion's slice of a raw frame, so its readers get
    /// what the frame says and not the last <see cref="SubmitState"/>.
    /// Caller holds <see cref="SubmitLock"/>.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private void PackXusbSliceOfRaw(ReadOnlySpan<byte> report)
    {
        var state = _reportBuilder.ReadState(report, _rawAxes ??= new());
        ResolveSimpleSlots(in state, out double mlx, out double mly, out double mrx,
                           out double mry, out double mlt, out double mrt);
        PackXusbSlice(in state, mlx, mly, mrx, mry, mlt, mrt, _gipBuf);
        if (_companionShare && (state.Buttons & HMButton.Share) != 0) _gipBuf[13] |= 0x80;
    }

    /// <summary>The XUSB slice's 10-bit trigger for <paramref name="v"/>, in [0, 1]:
    /// the smallest g whose g * 255 / 1023 is the 8-bit XInput trigger the
    /// one arithmetic gives.</summary>
    internal static ushort XusbTrigger(double v) => (ushort)((WireArith.Unit(v, 255) * 1023 + 254) / 255);

    /// <summary>XInput's sThumbY for a thumb Y value in [0, 1]:
    /// Linear(v, -32768, 32767, invert), from WireArith.Unit.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    private static int ThumbY(double v) => -32768 + WireArith.Unit(1.0 - v, 65535);

    private static long ElapsedMicros(long startTicks) => startTicks == 0 ? 0
        : (System.Diagnostics.Stopwatch.GetTimestamp() - startTicks) * 1_000_000L / System.Diagnostics.Stopwatch.Frequency;

    /// <summary>The six simple-slot values (left stick X/Y, right stick X/Y,
    /// LT, RT) every encoder starts from, resolved from
    /// <see cref="HMGamepadState.Axes"/> through the profile's declared
    /// sticks and triggers. v1.3.9: a single unified Axes dict drives every
    /// analog input. Auto-default: 0.5 (centered) for sticks, 0.0
    /// (released) for triggers and a guitar's whammy bar.</summary>
    private void ResolveSimpleSlots(in HMGamepadState state, out double mlx, out double mly,
                                    out double mrx, out double mry, out double mlt, out double mrt)
    {
        var axes = state.Axes;
        if (axes == null)
        {
            mlx = mly = mry = 0.5;
            mrx = _slotRxRest;
            mlt = mrt = 0.0;
            return;
        }

        // The keys come from the layout the constructor cached (audit 1n),
        // resolved there once, so a frame reads the dictionary and nothing
        // else. Sticks resolve canonical-first when the descriptor declares
        // none, mirroring the triggers below (issue #56). Profile.Sticks
        // derives from the descriptor-built report builder, so a profile
        // whose descriptor is an opaque vendor blob - every Valve state
        // packet - has no declared sticks at all. Hard-defaulting those to
        // 0.5 put a live device on the wire whose sticks never left center,
        // while its triggers worked, because only triggers had a fallback.
        // The right stick accepts either convention: Rx/Ry, or Sony's Z/Rz.
        mlx = SlotAxis(axes, _slotLx, 0.5);
        mly = SlotAxis(axes, _slotLy, 0.5);
        mrx = SlotAxis(axes, _slotRx, _slotRxElse, _slotRxRest);
        mry = SlotAxis(axes, _slotRy, _slotRyElse, 0.5);
        // Triggers resolve canonical-first, then fall back to the descriptor's
        // declared trigger field, as ResolveTrigger does. PadForge writes
        // axes[Z]/axes[Rz] via ResolveAxisByRole (canonical defaults when no
        // axisMap). HIDMaestroTest and StandardAxes write
        // axes[triggers[N].Axis] directly. Both must feed the GIP buffer that
        // drives XInput, WGI and Raw Input. Otherwise the unified xbox-360-*
        // descriptors (layout.triggers = Vx/Vy) silently drop PadForge's
        // writes and triggers freeze in non-DirectInput APIs.
        mlt = SlotTrigger(axes, _canonicalLt, _slotLtDeclared, _slotLtField);
        mrt = SlotTrigger(axes, _canonicalRt, _slotRtDeclared, _slotRtField);
    }

    private static double SlotAxis(Dictionary<HMAxis, float> axes, HMAxis key, double rest) =>
        key != HMAxis.None && axes.TryGetValue(key, out var v) ? WireArith.Normalized(v, rest) : rest;

    /// <summary>The value at <paramref name="key"/>, or without one the value
    /// at <paramref name="other"/>, when there is another axis to
    /// read.</summary>
    private static double SlotAxis(Dictionary<HMAxis, float> axes, HMAxis key, HMAxis other, double rest) =>
        (key != HMAxis.None && axes.TryGetValue(key, out var v)) || (other != HMAxis.None && axes.TryGetValue(other, out v)) ? WireArith.Normalized(v, rest) : rest;

    /// <summary>The six simple-slot values as the port encoders take them.</summary>
    internal void ResolveSlots(in HMGamepadState state, out float lx, out float ly, out float rx,
                               out float ry, out float lt, out float rt)
    {
        ResolveSimpleSlots(in state, out double mlx, out double mly, out double mrx,
                           out double mry, out double mlt, out double mrt);
        lx = (float)mlx; ly = (float)mly; rx = (float)mrx;
        ry = (float)mry; lt = (float)mlt; rt = (float)mrt;
    }

    /// <summary>The lock every submit path writes the input section under.</summary>
    internal object SubmitLock => _submitLock;

    internal void ThrowIfDisposedInternal() => ThrowIfDisposed();

    /// <summary>The ports' whole report through the extended lane, which a
    /// USB/IP device reads back byte for byte. <paramref name="direct"/> is
    /// true for a port call of the consumer's own, which this records as
    /// SubmitRawExtendedReport records a frame, and false inside
    /// SubmitState, which records its own. Caller holds
    /// <see cref="SubmitLock"/>.</summary>
    internal void WritePortsReportLocked(byte[] report, bool direct)
    {
        if (!direct)
        {
            SubmitRawExtendedReportCore(report);
            return;
        }
        AwaitPreviousDelivery();
        SubmitRawExtendedReportCore(report);
        NoteFrameWritten();
        if (_idleThread != null)
            RememberRawFrame(report, extended: true);
    }

    /// <summary>The ports' report for the idle pump, which repeats it as
    /// it repeats a SubmitRawExtendedReport frame. Caller holds
    /// <see cref="SubmitLock"/>.</summary>
    internal void RememberPortsReportLocked(byte[] report) => RememberRawFrame(report, extended: true);

    /// <summary>v2.0.0: bind WinUSB to this controller's virtual USB/IP
    /// device, so libusb hosts can open it, for a profile that declares
    /// <c>usbConfiguration.winUsb</c>. Nothing the device reports changes,
    /// and the driver goes on this device's devnode alone. The binding is
    /// recorded. Once the controller is disposed or its program ends and the
    /// devnode is gone, the devnode is marked to install by rank at its next
    /// arrival by the first of these: a HIDMaestro program disposing a
    /// controller, its cleanup, its reclaim of the controllers of a program
    /// that has ended, a binding that moves to the devnode a dropped adapter
    /// came back on, or the follow-up that watches the devnode for five
    /// minutes after its holder lets go. None of these changes the driver of
    /// a present devnode, so a device that sits on the devnode keeps
    /// WinUSB: a real adapter of the same serial that takes the instance
    /// while the virtual one is gone opens on WinUSB until it is unplugged,
    /// and comes back on WinUSB if it is plugged in again before any of
    /// those has marked the devnode. Requires elevation, as creating the
    /// controller does.
    ///
    /// <para>On a machine where Windows installs no package signed as
    /// HIDMaestro's driver is (Windows on ARM64), the
    /// device asks for Windows' own WinUSB driver instead: from the bind on
    /// it serves the Microsoft OS 1.0 descriptors that name WinUSB and the
    /// profile's <c>winUsb.interfaceGuid</c>, and it is plugged in again so
    /// Windows reads them. No package is installed there. A real device
    /// serves none of these descriptors, so on such a machine the virtual
    /// device differs from it from the bind on. The usbflags key in which
    /// Windows keeps the device's answer is put back as it was when the
    /// last controller of the identity goes.</para></summary>
    /// <returns><see cref="HMWinUsbBinding.Bound"/>, or
    /// <see cref="HMWinUsbBinding.AlreadyBound"/> when the device already
    /// carries a driver libusb opens, or <see cref="HMWinUsbBinding.OtherDriver"/>
    /// when it carries a driver from outside Windows, which this step leaves
    /// alone.</returns>
    /// <exception cref="InvalidOperationException">The profile declares no
    /// winUsb, or no driver Windows has ranks above the package, which would
    /// let Windows choose the package for real devices, or the re-plug that
    /// makes Windows read the Microsoft OS descriptors failed, after which
    /// the device is plugged in again as it was before the call.</exception>
    /// <exception cref="HMDriverSigningException">Windows on this machine
    /// does not install HIDMaestro's driver package, its driver store holds
    /// a HIDMaestro WinUSB package from before, and Windows refuses the
    /// binding's package, which is signed as HIDMaestro's driver is. Where
    /// the store holds none, the binding goes by the Microsoft OS
    /// descriptors and adds no package.</exception>
    public HMWinUsbBinding BindWinUsb()
    {
        ThrowIfDisposed();
        // The bind holds locks a Dispose of this controller waits for, the
        // controller's own among them, and waits for Windows with them held.
        Internal.WindowThread.LockTaken();
        try { return Internal.WinUsbBinding.Bind(this); }
        finally { Internal.WindowThread.LockReleased(); }
    }

    /// <summary>Push a raw HID input report for data that
    /// <see cref="HMGamepadState"/> has no field for, such as a DualSense's
    /// trigger feedback or a vendor's own bytes. The state has the touchpad,
    /// motion and the battery.
    ///
    /// <para>Pass <b>data bytes only</b>: do NOT include a Report ID prefix.
    /// The driver prepends the Report ID automatically (same as
    /// <see cref="SubmitState"/>). For a DualSense with Report ID 0x01 and
    /// 64-byte InputReportByteLength, pass 63 bytes of data.</para>
    ///
    /// <para>A profile whose <c>extendedReport</c> is <c>alwaysArmed</c> is
    /// the exception: it is never in legacy mode, so the frame is emitted
    /// verbatim on the report that profile declares rather than on whichever
    /// report the descriptor happens to list first. Data-only still works and
    /// gets the declared id prepended; a frame already carrying its own id is
    /// passed through untouched. Both are accepted, discriminated by length.
    /// <see cref="SubmitRawExtendedReport"/> is the explicit form. This
    /// matters for the Steam Controller 2, whose descriptor puts a
    /// lizard-mode mouse ahead of its controller state (issue #58).</para>
    ///
    /// <para>For profiles with no Report ID (e.g. Xbox 360 Wired), pass the
    /// full report as-is.</para>
    ///
    /// <para>A DualSense's USB report also tells the host what its adaptive
    /// triggers do. A frame of a report without a checksum that leaves all of
    /// that at zero, as no real pad does, gets it filled in from the effect
    /// the host last set and the pull in the frame's own trigger bytes. Any
    /// other frame keeps the bytes the program wrote, and
    /// <paramref name="report"/> itself is never written to.</para>
    ///
    /// <para>On an Xbox controller, XInput, Windows.Gaming.Input and
    /// GameInput get what the frame's own fields say: its sticks, triggers,
    /// D-pad and buttons. A button the HID report has no place for, such as
    /// Guide on the Xbox 360 controllers, reads released after a raw
    /// frame.</para>
    ///
    /// <para>A pad whose device has another form than its profile, such as
    /// the five Bluetooth Xbox profiles, takes the raw frames of that form,
    /// which <see cref="HMProfile.FormOn"/> gives. On the UMDF2 backend it
    /// takes a frame in the profile's own format as well, told by its length,
    /// and sends the state it holds in the form's. On the USB/IP backend a
    /// frame of a length only the profile's own form has throws
    /// <see cref="ArgumentException"/>.</para>
    ///
    /// <para>Tip: use <see cref="HMProfile.InputReportSize"/> and
    /// <see cref="HMProfile.GetDescriptorBytes"/> to determine the expected
    /// data layout. The test app's <c>info</c> command shows every field's
    /// bit offset.</para>
    ///
    /// <para>A device that builds its own reports
    /// (<see cref="HMProfile.BuildsItsOwnReports"/>) takes a raw report as its
    /// state block, verbatim and of the state block's size, and throws
    /// <see cref="ArgumentException"/> naming the size for any other length.
    /// Which report it sends, and when, belongs to the device, as it does on
    /// the real one.</para>
    ///
    /// <para>On a profile that reports on its own clock
    /// (<c>extendedReport.send</c> <c>"clock"</c>, as on
    /// <see cref="SubmitState"/>) the frame is stored and goes out, byte for
    /// byte, on the clock's next tick, which repeats it until the next
    /// submit.</para>
    /// </summary>
    /// <exception cref="ArgumentException"><paramref name="report"/> is
    /// empty, longer than 256 bytes, or a length this controller's raw frames
    /// do not take.</exception>
    /// <exception cref="NotSupportedException">The profile emits the frame
    /// verbatim, and it is longer than the driver serving this controller
    /// carries whole: 80 bytes on a UMDF2 driver older than 2.4.0. Nothing is
    /// sent.</exception>
    public void SubmitRawReport(ReadOnlySpan<byte> report)
    {
        ThrowIfDisposed();
        if (_ownFormat != null && report.Length == _ownFrameLength)
        {
            SubmitOwnFormat(report);
            return;
        }
        if (_rawFrameLength != 0 && report.Length != _rawFrameLength) ThrowRawFrameLength(report.Length);
        if (_otherFormRaw is { } other && (uint)report.Length < (uint)other.Length && other[report.Length]) ThrowIfOtherForm(report.Length);
        if (_stateBlockSpec != null && SubmitRawStateBlock(report)) return;
        if ((uint)(report.Length - 1) >= SharedMemoryIO.DATA_CAPACITY)
            ThrowReportLength(report.Length, SharedMemoryIO.DATA_CAPACITY, "shared section payload");

        lock (_submitLock)
        {
            ThrowIfDisposed();
            if (_sendOnClock)
            {
                RememberRawFrame(report, extended: false);
                return;
            }
            AwaitPreviousDelivery();
            SubmitRawReportCore(report);
            NoteRawFrame(report, extended: false);
            NoteFrameWritten();
            if (_deliverEvery && _kbm != null) NoteRawReleaseFrame(report);
            if (_idleThread != null)
                RememberRawFrame(report, extended: false);
        }
    }

    /// <summary>A keyboard or mouse raw frame's release frame, kept as the
    /// driver sends the frame. Its own method, so its buffers stay out of
    /// SubmitRawReport's frame. Caller holds _submitLock.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private void NoteRawReleaseFrame(ReadOnlySpan<byte> report)
    {
        // The driver sends this lane's data under the profile's
        // dataReportId or the descriptor's first input report ID
        // (DeviceOrchestrator.DriverInputReport).
        byte id = _kbmDataReportId;
        if (id == 0) NoteReleaseFrame(report);
        else
        {
            var b = _kbmBuffers ??= new KeyboardMouseBuffers();
            var full = b.RawFrame ??= new byte[SharedMemoryIO.DATA_CAPACITY + 1];
            full[0] = id;
            report.CopyTo(full.AsSpan(1));
            NoteReleaseFrame(full.AsSpan(0, report.Length + 1));
        }
    }

    private void SubmitRawReportCore(ReadOnlySpan<byte> report)
    {
        if (_host != null) AwaitHostReply();
        if (_packsGipBuffer) PackXusbSliceOfRaw(report);
        // A frame with no fixed bytes to overlay and no report id to prepend
        // goes into the section from the caller's own span, in the one copy
        // the section takes.
        var rawDefaults = Presented.Inner.InputDefaults;
        if (rawDefaults == null && !_rawEmitsVerbatim)
        {
            SharedMemoryIO.WriteInputFrame(
                _inputView, _inputEvent, ref _inputSeqNo, report, report.Length,
                _packsGipBuffer ? _gipBuf : null,
                companionEvent: _companionInputEvent, signalView: _signalView);
            return;
        }

        // v1.3.0: copy into the per-controller reusable buffer instead of
        // report.ToArray()'ing per call. Vendor-protocol consumers (PadForge
        // DualSense path, etc.) hit this path at the same rate as
        // SubmitState; the alloc-per-call cost was visible.
        report.CopyTo(_rawReportBuffer.AsSpan());

        // v1.3.5: overlay profile-declared fixed bytes. Note that
        // SubmitRawReport's `report` arg is DATA-ONLY (no report ID byte
        // prepended); inputDefaults entries are JSON-keyed by ON-WIRE byte
        // (where byte 0 is the report ID), so we subtract 1 to land in
        // the data-buffer coordinate system. PadForge's USB DS5 raw packers
        // build the standard Sony layout but don't know about Edge-specific
        // status bytes (activeProfile at struct[48]); without overlaying
        // here, SubmitRawReport clobbers whatever SubmitState wrote a few
        // microseconds earlier.
        if (rawDefaults != null)
        {
            int len = Math.Min(report.Length, _rawReportBuffer.Length);
            byte rid = (byte)(_reportBuilder.InputReportId);
            // A profile that is always in extended mode also takes a frame
            // of the whole report, its report id included (EmitExtendedFrame
            // tells the two by length). That frame is in wire coordinates
            // already, so the fixed bytes land unshifted.
            bool carriesId = _rawEmitsVerbatim && report.Length == Presented.Inner.ExtendedReport!.Size;
            int dataShift = rid != 0 && !carriesId ? 1 : 0;
            foreach (var p in rawDefaults)
            {
                int idx = p.Byte - dataShift;
                if ((uint)idx < (uint)len)
                    _rawReportBuffer[idx] = (byte)p.Value;
            }
        }
        // The companion's slice was packed from this frame above
        // (PackXusbSliceOfRaw).
        // T30-2: pass null for gipData on non-Xbox profiles, same logic as
        // SubmitState's Xbox-only GIP packing. Saves the 14-byte Marshal.Copy
        // per raw frame on DualSense / Switch Pro / generic gamepad paths.
        // Issue #58. A profile that is always in extended mode has no legacy
        // report to fall back to: whatever the descriptor happens to declare
        // first is not where its input belongs. The Steam Controller 2 puts
        // its lizard-mode mouse (0x40) and keyboard (0x41) ahead of its
        // controller state (0x42) on one interface, exactly as the hardware
        // does, so a prepend by position re-heads every frame as a mouse
        // report and the rolling sequence number lands on relative X.
        //
        // For these profiles the frame goes out verbatim through the same
        // extended path SubmitState uses. Both caller conventions are
        // accepted, discriminated by length rather than by guessing at byte
        // 0: a frame the size of the declared report already carries its own
        // report id, and a data-only frame one byte shorter gets the
        // declared id prepended. Anything else is the caller's own layout
        // and is passed through untouched.
        if (_rawEmitsVerbatim)
        {
            EmitExtendedFrame(_rawReportBuffer, report.Length);
            return;
        }

        SharedMemoryIO.WriteInputFrame(
            _inputView, _inputEvent, ref _inputSeqNo, _rawReportBuffer, report.Length,
            _packsGipBuffer ? _gipBuf : null,
            companionEvent: _companionInputEvent, signalView: _signalView);
    }

    /// <summary>Submit a complete extended report, emitted verbatim with no
    /// report-id prepend, whatever the profile declares.
    ///
    /// <para>This is the explicit form of what <see cref="SubmitRawReport"/>
    /// does automatically for an <c>alwaysArmed</c> profile. Use it when the
    /// caller owns the whole frame including its report id and wants that
    /// guaranteed regardless of profile (issue #58).</para>
    ///
    /// <para>A device that builds its own reports takes it as its state
    /// block, as <see cref="SubmitRawReport"/> does. A frame that leaves a
    /// DualSense's trigger status at zero has it filled in as
    /// <see cref="SubmitRawReport"/> says.</para>
    ///
    /// <para>On a profile that reports on its own clock the frame goes out
    /// on the clock's next tick, as <see cref="SubmitRawReport"/>
    /// says.</para>
    /// </summary>
    /// <param name="report">The complete frame, report id included.</param>
    /// <exception cref="ArgumentException"><paramref name="report"/> is
    /// empty, longer than 1024 bytes, or a length this controller's raw
    /// frames do not take.</exception>
    /// <exception cref="NotSupportedException"><paramref name="report"/> is
    /// longer than the driver serving this controller carries whole: 80 bytes
    /// on a UMDF2 driver older than 2.4.0. Nothing is sent.</exception>
    public void SubmitRawExtendedReport(ReadOnlySpan<byte> report)
    {
        ThrowIfDisposed();
        if (_ownFormat != null && report.Length == _ownFrameLength)
        {
            SubmitOwnFormat(report);
            return;
        }
        if (_rawFrameLength != 0 && report.Length != _rawFrameLength) ThrowRawFrameLength(report.Length);
        if (_otherFormRaw is { } other && (uint)report.Length < (uint)other.Length && other[report.Length]) ThrowIfOtherForm(report.Length);
        if (_stateBlockSpec != null && SubmitRawStateBlock(report)) return;
        // The extended lane carries the whole frame in an 80-byte field, and
        // from 2.4.0 the wide frames section one up to 1024 bytes, where the
        // device's reader takes it (WideFor). The writer used to cut a
        // longer one without a word. It refuses one now.
        if ((uint)(report.Length - 1) >= SharedMemoryIO.WIDE_FRAME_CAP)
            ThrowReportLength(report.Length, SharedMemoryIO.WIDE_FRAME_CAP, "input report lane");

        lock (_submitLock)
        {
            ThrowIfDisposed();
            if (_sendOnClock)
            {
                RememberRawFrame(report, extended: true);
                return;
            }
            if (UsbipHandle != null && SubmitRawGuideReport(report)) return;
            AwaitPreviousDelivery();
            SubmitRawExtendedReportCore(report);
            NoteRawFrame(report, extended: true);
            NoteFrameWritten();
            if (_deliverEvery && _kbm != null) NoteReleaseFrame(report);
            if (_idleThread != null)
                RememberRawFrame(report, extended: true);
        }
    }

    // ── Keyboards and mice (issue #67) ───────────────────────────────────

    /// <summary>True when this controller sends every report to HID class
    /// in order instead of the latest one: a keyboard or mouse profile (or
    /// an "other" profile whose descriptor is a keyboard or mouse) where the
    /// device acknowledges delivery: the UMDF2 driver, or the USB/IP device
    /// itself. Gamepads keep latest-wins, which
    /// suits state. False once this program's own Everything sweep has
    /// removed the device.</summary>
    public bool DeliversEveryReport =>
        _deliverEvery && SharedMemoryIO.InputAckSupported(Index);

    /// <summary>True when every key and button this keyboard or mouse holds
    /// is let go if the consuming process is killed: keys and buttons go up,
    /// relative motion stops, and an absolute pointer stays where it was. The
    /// UMDF2 driver does it. False on the USB/IP backend
    /// (<see cref="Backend"/>), where the device lives in the consuming
    /// process and goes with it, as a real keyboard goes whose cable is
    /// pulled: a key that was down then stays down in Windows until it is
    /// pressed and released again. On both backends <see cref="Dispose"/>
    /// sends the release itself, and so does the SDK when the program exits
    /// or ends on an unhandled exception without disposing. False once this
    /// program's own Everything sweep has removed the device.</summary>
    public bool ReleasesOnConsumerExit =>
        _deliverEvery && SharedMemoryIO.ReleaseOnExitSupported(Index);

    /// <summary>Raised on the output thread when the host sets the
    /// keyboard's LEDs (Num Lock, Caps Lock, Scroll Lock, Compose, Kana).
    /// Windows sends a keyboard the current state when it arrives and again
    /// on every change. Only for profiles whose keyboard collection declares
    /// an LED output report. An exception a handler throws is caught and
    /// dropped, as <see cref="OutputReceived"/> drops them.</summary>
    public event Action<HMController, HMKeyboardLeds>? KeyboardLedsChanged;

    /// <summary>The LED state the host last set on this keyboard, or null
    /// until it sets one. Windows sends the state at arrival while
    /// <see cref="HMContext.CreateController(HMProfile, string)"/> is still
    /// running, so it can land here before any
    /// <see cref="KeyboardLedsChanged"/> handler is attached. Attach the
    /// handler, then read this property, and one of the two has
    /// it.</summary>
    public HMKeyboardLeds? KeyboardLeds
    {
        get { int v = _keyboardLeds; return v < 0 ? null : (HMKeyboardLeds)v; }
    }
    private volatile int _keyboardLeds = -1;

    /// <summary>The Device Mode the host last wrote to this touchscreen's or
    /// touchpad's configuration collection (Digitizer, Device Configuration),
    /// or null until it writes one: 2 for a touchscreen's multiple input, 3
    /// when Windows reads a touchpad's own reports, 0 for its mouse
    /// collection. Windows writes it while the device starts, so the SDK
    /// keeps it from the first write, before a program can subscribe to
    /// <see cref="OutputReceived"/>.</summary>
    public int? TouchDeviceMode
    {
        get { int v = _touchDeviceMode; return v < 0 ? null : v; }
    }
    private volatile int _touchDeviceMode = -1;

    /// <summary>Send one mouse report, built from the profile's own mouse
    /// collection. Buttons past the ones that collection declares go to the
    /// profile's second, non-system collection when it has one (the
    /// <see cref="HidDescriptorBuilder.VendorButtons"/> shape), since Raw
    /// Input's RAWMOUSE carries five. A relative movement larger than the
    /// report can hold is sent as several reports. Thread-safe. On a
    /// keyboard or mouse profile it returns once the previous report has
    /// been delivered, which takes well under a millisecond while Windows
    /// is reading the device. On a profile whose state report goes out on
    /// its own clock (<c>extendedReport.send</c> <c>"clock"</c>) the mouse
    /// report still goes out at once: the clock carries only the state
    /// report.</summary>
    /// <exception cref="InvalidOperationException">The profile's descriptor
    /// declares no mouse collection.</exception>
    public void SubmitMouse(in HMMouseState state)
    {
        ThrowIfDisposed();
        ThrowIfDeviceBuildsReports();
        var packer = KbmPacker();
        lock (_submitLock)
        {
            ThrowIfDisposed();
            var buffers = _kbmBuffers ??= new KeyboardMouseBuffers();
            var frames = packer.PackMouse(in state, ref _lastExtraButtons, ref _extraButtonsSent, buffers);
            for (int i = 0; i < frames.Count; i++)
                WriteKbmFrame(frames[i]);
            buffers.TrimMotion();
        }
    }

    /// <summary>Send one keyboard report: the modifiers and up to as many
    /// keys as the profile's keyboard report holds, all held down. Send
    /// another report without a key to release it. More keys than the
    /// report holds report ErrorRollOver, as a real keyboard does. On a
    /// profile whose state report goes out on its own clock the keyboard
    /// report still goes out at once.</summary>
    /// <exception cref="InvalidOperationException">The profile's descriptor
    /// declares no keyboard collection.</exception>
    public void SubmitKeyboard(HMKeyModifiers modifiers, ReadOnlySpan<HMKey> keys)
    {
        ThrowIfDisposed();
        ThrowIfDeviceBuildsReports();
        var packer = KbmPacker();
        lock (_submitLock)
        {
            ThrowIfDisposed();
            WriteKbmFrame(packer.PackKeyboard(modifiers, keys, _kbmBuffers ??= new KeyboardMouseBuffers()));
        }
    }

    /// <summary>Send one consumer-control report with these usages held
    /// (HID Usage Tables, Consumer page: 0x00E9 Volume Increment, 0x00CD
    /// Play/Pause and so on). Send an empty span to release them. On a
    /// profile whose state report goes out on its own clock the consumer
    /// control report still goes out at once.</summary>
    /// <exception cref="InvalidOperationException">The profile's descriptor
    /// declares no consumer control collection.</exception>
    public void SubmitConsumer(ReadOnlySpan<ushort> usages)
    {
        ThrowIfDisposed();
        ThrowIfDeviceBuildsReports();
        var packer = KbmPacker();
        lock (_submitLock)
        {
            ThrowIfDisposed();
            WriteKbmFrame(packer.PackConsumer(usages, _kbmBuffers ??= new KeyboardMouseBuffers()));
        }
    }

    private KeyboardMousePacker KbmPacker() =>
        _kbm ??= Presented.Inner.GetOrBuildKeyboardMousePacker();

    /// <summary>Report the contacts on a touchscreen or touchpad: every
    /// contact down or in range now, in the profile's own descriptor
    /// (<see cref="HMProfile.Touch"/>). A contact the last submit carried and
    /// this one does not is lifted where it was. An empty span lifts them
    /// all. More contacts than one report carries go out as several reports,
    /// the first with the whole count, as Windows' hybrid mode reads them.
    /// <paramref name="buttons"/> are a touchpad's buttons, Button 1 the
    /// click. Every report is delivered in order, and the submit returns once
    /// the previous one has been, as a keyboard or mouse submit does. If the
    /// program goes away with a contact down, the driver lifts it.</summary>
    /// <exception cref="InvalidOperationException">The profile's descriptor
    /// declares no touchscreen or touchpad collection.</exception>
    /// <exception cref="ArgumentException">More contacts than
    /// <see cref="HMTouchLayout.MaxContacts"/>, one identifier twice, or an
    /// identifier past <see cref="HMTouchLayout.MaxContactId"/>.</exception>
    public void SubmitTouch(ReadOnlySpan<HMTouchContact> contacts, HMMouseButtons buttons = HMMouseButtons.None)
    {
        ThrowIfDisposed();
        ThrowIfDeviceBuildsReports();
        var packer = KbmPacker();
        lock (_submitLock)
        {
            ThrowIfDisposed();
            var buffers = _kbmBuffers ??= new KeyboardMouseBuffers();
            var frames = packer.Digitizer.PackTouch(contacts, buttons, buffers.Digitizer ??= new DigitizerBuffers());
            for (int i = 0; i < frames.Count; i++)
                WriteKbmFrame(frames[i]);
        }
    }

    /// <summary>Report the pen (<see cref="HMProfile.Pen"/>): in range or
    /// not, the tip, its buttons, position, pressure and tilt. A pen out of
    /// range reports every switch off at its last position. The report is
    /// delivered in order as <see cref="SubmitTouch"/>'s are, and if the
    /// program goes away with the pen in range, the driver takes it out of
    /// range.</summary>
    /// <exception cref="InvalidOperationException">The profile's descriptor
    /// declares no pen collection.</exception>
    public void SubmitPen(in HMPenState state)
    {
        ThrowIfDisposed();
        ThrowIfDeviceBuildsReports();
        var packer = KbmPacker();
        lock (_submitLock)
        {
            ThrowIfDisposed();
            var buffers = _kbmBuffers ??= new KeyboardMouseBuffers();
            WriteKbmFrame(packer.Digitizer.PackPen(in state, buffers.Digitizer ??= new DigitizerBuffers()));
        }
    }

    /// <summary>A whole frame, report ID included, through the extended
    /// lane, which sends it at its own length. Caller holds _submitLock.</summary>
    private void WriteKbmFrame(byte[] frame)
    {
        AwaitPreviousDelivery();
        SubmitRawExtendedReportCore(frame);
        NoteFrameWritten();
        if (_deliverEvery) NoteReleaseFrame(frame);
    }

    // The report that releases each input report this controller has sent,
    // in the order the reports first appeared, and every lift frame of the
    // touch report. All of them go out at Dispose. The driver keeps what its
    // release slots hold (SharedMemoryIO.WriteReleaseFrames). Guarded by
    // _submitLock.
    private readonly List<byte[]> _releaseFrames = new();

    /// <summary>Keep the release frame for the report just written, and hand
    /// the set to the driver when it changed, so a consumer that goes away
    /// with a key or button held does not leave it held. Caller holds
    /// _submitLock.</summary>
    private void NoteReleaseFrame(ReadOnlySpan<byte> frame)
    {
        if (_kbm == null) return;
        var b = _kbmBuffers ??= new KeyboardMouseBuffers();
        // A touch report's release lifts every contact SubmitTouch left down,
        // in as many reports as they take (DigitizerPacker.LiftFrames).
        if (b.Digitizer is { } touch && _kbm.Digitizer.IsTouchFrame(frame, _kbm.Map.UsesReportIds))
        {
            NoteTouchRelease(_kbm.Digitizer.LiftFrames(touch), _kbm.Map.UsesReportIds ? frame[0] : (byte)0);
            return;
        }
        int length = _kbm.ReleaseOf(frame, b);
        if (length < 0) return;
        var release = b.Release.AsSpan(0, length);
        bool withIds = _kbm.Map.UsesReportIds;
        int slot = 0;
        while (slot < _releaseFrames.Count && withIds && _releaseFrames[slot][0] != release[0]) slot++;
        bool input = !frame[..length].SequenceEqual(release);
        NoteInput(withIds ? release[0] : (byte)0, input && _kbm.Holds(frame, release), input);
        if (slot < _releaseFrames.Count)
        {
            byte[] kept = _releaseFrames[slot];
            if (kept.AsSpan().SequenceEqual(release)) return;
            // One report keeps one length, so the frame is rewritten in place.
            if (kept.Length == length) release.CopyTo(kept);
            else _releaseFrames[slot] = release.ToArray();
        }
        else
        {
            _releaseFrames.Add(release.ToArray());
        }
        SharedMemoryIO.WriteReleaseFrames(Index, _releaseFrames, withIds);
    }

    /// <summary>Make the touch report's release frames
    /// <paramref name="lifts"/>, in place of the ones kept for it, and hand
    /// the set to the driver when it changed. None when nothing is down.
    /// Caller holds _submitLock.</summary>
    private void NoteTouchRelease(List<byte[]> lifts, byte reportId)
    {
        NoteInput(reportId, lifts.Count > 0, lifts.Count > 0);
        bool withIds = _kbm!.Map.UsesReportIds;
        bool Touch(byte[] f) => !withIds || f[0] == reportId;
        var kept = _releaseFrames.FindAll(Touch);
        bool same = kept.Count == lifts.Count;
        for (int i = 0; same && i < kept.Count; i++) same = kept[i].AsSpan().SequenceEqual(lifts[i]);
        if (same) return;
        _releaseFrames.RemoveAll(Touch);
        _releaseFrames.AddRange(lifts);
        SharedMemoryIO.WriteReleaseFrames(Index, _releaseFrames, withIds);
    }

    // The IDs of the reports whose last frame holds something down, and when
    // the last frame with input in it, or the one that let go, went out.
    // Guarded by _submitLock.
    private readonly List<byte> _holding = new();
    private long _lastInputTicks;

    /// <summary>A frame of the report <paramref name="id"/> went out. It
    /// holds a key, button or contact, or has motion alone in it, or
    /// neither. Caller holds _submitLock.</summary>
    private void NoteInput(byte id, bool holds, bool input)
    {
        bool held = _holding.Contains(id);
        if (input || held) _lastInputTicks = _lastFrameTicks;
        if (holds == held) return;
        if (holds) _holding.Add(id);
        else _holding.Remove(id);
    }

    // How long a USB/IP device stays after its last input.
    private const int InputSettleMs = 100;

    /// <summary>Hold the removal of a USB/IP device until Windows has had
    /// <see cref="InputSettleMs"/> to read the device's last input. The host
    /// controller unplugs a device about 2 ms after Dispose begins. HID
    /// class has the last report by then (AwaitPreviousDelivery), and the
    /// keyboard or mouse class driver keeps it until Windows' input thread
    /// reads it. A key's release that thread had not read went with the
    /// device, and the key stayed down. A device at rest for that long is
    /// removed at once, and a UMDF2 device's removal takes longer than this
    /// anyway.</summary>
    internal void AwaitInputRead()
    {
        long at = Volatile.Read(ref _lastInputTicks);
        if (UsbipHandle == null || at == 0) return;
        double gone = System.Diagnostics.Stopwatch.GetElapsedTime(at).TotalMilliseconds;
        if (gone < InputSettleMs) Thread.Sleep((int)Math.Ceiling(InputSettleMs - gone));
    }

    /// <summary>Send every release frame, so a key or button the consumer
    /// still holds is let go before the device goes away. With
    /// <paramref name="wait"/> a device whose connection dropped comes back
    /// first (<see cref="Internal.Usbip.UsbipEmulatedDevice.EndStateWait"/>).</summary>
    private void SendReleaseFrames(bool wait = true)
    {
        if (!_deliverEvery) return;
        lock (_submitLock)
        {
            if (_disposed || _releaseFrames.Count == 0) return;
            // A key an earlier import left down goes up first, and Windows
            // gets its time to read that too.
            bool owed = UsbipHandle?.Device.EndStateWait(wait) ?? false;
            // The device is read again, whatever it missed while it was away.
            if (owed && wait) _deliveryMisses = 0;
            foreach (var f in _releaseFrames.ToArray())
            {
                AwaitPreviousDelivery();
                SubmitRawExtendedReportCore(f);
                NoteFrameWritten();
            }
            AwaitPreviousDelivery();
            if (_holding.Count > 0 || owed) _lastInputTicks = System.Diagnostics.Stopwatch.GetTimestamp();
            _holding.Clear();
        }
    }

    // The controllers that send every report, from the end of their
    // constructor until StopThreads.
    private static readonly HashSet<HMController> s_deliverEvery = new();

    // The longest ReleaseAll waits for HID class to take the release frames
    // of all the controllers together. The rest are sent without a wait.
    private const int ReleaseAllMs = 1000;

    /// <summary>For the ends of this program's devices that come with no
    /// Dispose before them, the exit handler
    /// (OwnerSweep.RemoveOwnDevicesAtExit), an unhandled exception
    /// (OwnerSweep.RegisterExitCleanup) and the program's own Everything
    /// sweep (DeviceOrchestrator.RemoveEverything): every key and button the
    /// program holds goes up first, as <see cref="Dispose"/> sends it. The
    /// UMDF2 driver lets go only once the process has ended, and on USB/IP
    /// the devices go with the process. Runs again harmlessly, and with
    /// <paramref name="removing"/> waits until Windows has had time to read
    /// what went out (<see cref="AwaitInputRead"/>). A controller another
    /// thread keeps busy past <paramref name="lockMs"/> is left
    /// out.</summary>
    internal static void ReleaseAll(bool removing, int lockMs = Timeout.Infinite)
    {
        HMController[] all;
        lock (s_deliverEvery)
        {
            all = new HMController[s_deliverEvery.Count];
            s_deliverEvery.CopyTo(all);
        }
        ReleaseAll(all, lockMs);
        // Each waits by its own clock, and they all started above.
        if (removing) foreach (var c in all) c.AwaitInputRead();
    }

    /// <summary>True on a thread inside a submit of a controller that
    /// <see cref="ReleaseAll(bool, int)"/> waits for. A lock that submit
    /// waits for can run a window procedure there, on a thread of a
    /// single-threaded apartment.</summary>
    internal static bool SubmitsHere
    {
        get
        {
            lock (s_deliverEvery)
                foreach (var c in s_deliverEvery)
                    if (Monitor.IsEntered(c._submitLock)) return true;
            return false;
        }
    }

    /// <summary>The same for the controllers a context disposes together, so
    /// the waits of <see cref="AwaitInputRead"/> run side by side however
    /// few threads dispose them.</summary>
    internal static void ReleaseAll(HMController[] all, int lockMs = Timeout.Infinite)
    {
        long end = Environment.TickCount64 + Internal.TimeoutScale.Apply(ReleaseAllMs);
        foreach (var c in all)
            try { c.ReleaseForGood(wait: Environment.TickCount64 < end, lockMs); } catch { }
    }

    /// <summary>Send the release frames, then let the device go. The
    /// program's other threads still run, and one that goes on submitting
    /// would press the key again before the device is removed. So from here
    /// this controller's frames go into memory no device reads, and wait for
    /// no delivery.</summary>
    private void ReleaseForGood(bool wait, int lockMs)
    {
        if (!Monitor.TryEnter(_submitLock, lockMs)) return;
        try
        {
            if (_disposed || !_deliverEvery) return;
            if (!wait) _deliveryMisses = 3;
            try { SendReleaseFrames(wait); } catch { }
            _inputView = SharedMemoryIO.UnreadInput();
            _inputEvent = IntPtr.Zero;
            _deliverEvery = false;
        }
        finally { Monitor.Exit(_submitLock); }
    }

    /// <summary>Hold the next frame until the driver has delivered the last
    /// one. Gives up after DeliveryTimeoutMs (Windows not reading the
    /// device, say while it starts), and after three misses in a row stops
    /// waiting until an acknowledgement shows up again. Caller holds
    /// _submitLock. The test inlines into every submit, and a gamepad's
    /// frame, which never waits, makes no call.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    private void AwaitPreviousDelivery()
    {
        if (_deliverEvery && _deliveryPending) AwaitPreviousDeliveryCore();
    }

    /// <summary>A frame the controller writes to the input section itself
    /// waits for a protocol reply the driver has not delivered. On a device
    /// with a protocol host and no state block (sinput, joypad-steam-input)
    /// the program's frames and the host's replies share the section's one
    /// frame, and a frame written first would replace the reply, which SDL
    /// asks for once (SDL_hidapi_sinput.c:564-609, 659-661). The host's own
    /// sends wait the same way (ProtocolHost.Tick, PumpLocked). Caller holds
    /// _submitLock, the host's send lock.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private void AwaitHostReply() => _host!.AwaitReplyForFrame(Internal.ProtocolHost.DeliveryTimeoutMs);

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private void AwaitPreviousDeliveryCore()
    {
        if (SharedMemoryIO.InputAckSupported(Index))
        {
            int timeout = _deliveryMisses >= 3 ? 0 : DeliveryTimeoutMs;
            if (SharedMemoryIO.WaitInputDelivered(Index, _deliverySeq, timeout))
                _deliveryMisses = 0;
            else
                _deliveryMisses++;
        }
        long due = _lastFrameTicks + s_minFrameTicks;
        while (System.Diagnostics.Stopwatch.GetTimestamp() < due)
            Thread.SpinWait(64);
    }

    private void NoteFrameWritten()
    {
        if (!_deliverEvery) return;
        _deliverySeq = _inputSeqNo;
        _deliveryPending = true;
        _lastFrameTicks = System.Diagnostics.Stopwatch.GetTimestamp();
    }

    /// <summary>Keep a raw consumer's frame for the idle pump, which repeats
    /// it through the same path, byte for byte. The frame kept is the
    /// consumer's own, so a trigger status it left out is filled in anew for
    /// each repeat. Called under
    /// <see cref="_submitLock"/> once the frame has gone out, or in its
    /// place on a profile that reports on its own clock, whose next tick
    /// sends it. That clock keeps its grid, so the frame's time is not
    /// recorded for it.</summary>
    private void RememberRawFrame(ReadOnlySpan<byte> report, bool extended)
    {
        _lastRawFrame ??= new byte[SharedMemoryIO.DATA_CAPACITY];
        report.CopyTo(_lastRawFrame);
        _lastRawLength = report.Length;
        _lastRawWasExtended = extended;
        _lastSubmitWasRaw = true;
        if (_sendOnClock) return;
        long at = System.Diagnostics.Stopwatch.GetTimestamp();
        Volatile.Write(ref _lastSubmitTimestamp, at);
        _idleClock?.FrameSent(at);
    }

    /// <summary>2.4.0: the wide frames section for an extended frame of
    /// <paramref name="length"/> bytes, when that is longer than the
    /// extended lane and the device's reader takes it: a USB/IP device's
    /// pump always does, and a UMDF2 driver once its version handshake says
    /// so (HIDMAESTRO_INPUT_ACK_CAP_WIDE). Zero otherwise, and
    /// SharedMemoryIO.WriteInputFrame refuses a longer frame.</summary>
    private IntPtr WideFor(int length) =>
        length > SharedMemoryIO.EXTENDED_DATA_CAPACITY ? WideLane() : IntPtr.Zero;

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private IntPtr WideLane() =>
        Backend == HMBackend.Usbip || SharedMemoryIO.DriverCarriesWideFrames(Index) ? SharedMemoryIO.WideView(Index) : IntPtr.Zero;

    private void SubmitRawExtendedReportCore(ReadOnlySpan<byte> report)
    {
        if (_host != null) AwaitHostReply();
        // The span is the caller's, so the trigger status goes into a copy.
        if (_rawTriggerStatus is { } triggers && triggers.LeftOut(report))
        {
            var filled = _rawReportBuffer.AsSpan(0, report.Length);
            report.CopyTo(filled);
            triggers.Fill(filled);
            report = filled;
        }
        // Straight from the caller's span: the section's copy is the only one.
        SharedMemoryIO.WriteInputFrame(
            _inputView, _inputEvent, ref _inputSeqNo,
            Array.Empty<byte>(), 0,
            _packsGipBuffer ? _gipBuf : null,
            companionEvent: _companionInputEvent,
            dataOffset: 0,
            extendedData: report, extendedLen: report.Length, signalView: _signalView, wideView: WideFor(report.Length));
    }

    /// <summary>Emit through the extended path, prepending the declared
    /// report id when the caller passed a data-only frame. Shared by the raw
    /// path so both conventions land on the same wire bytes.
    /// <paramref name="buffer"/> is the controller's own copy of the
    /// frame.</summary>
    private void EmitExtendedFrame(byte[] buffer, int length)
    {
        int declaredSize = _extSpec!.Size;
        byte rid = _rawVerbatimReportId;
        int emitLen = length;

        if (length == declaredSize - 1 && length + 1 <= buffer.Length)
        {
            // Data-only, the contract SubmitRawReport documents. Shift up one
            // byte and head the frame with the id the profile declares.
            Array.Copy(buffer, 0, buffer, 1, length);
            buffer[0] = rid;
            emitLen = length + 1;
        }
        if (_rawTriggerStatus is { } triggers && triggers.LeftOut(new ReadOnlySpan<byte>(buffer, 0, emitLen)))
            triggers.Fill(buffer.AsSpan(0, emitLen));

        SharedMemoryIO.WriteInputFrame(
            _inputView, _inputEvent, ref _inputSeqNo,
            Array.Empty<byte>(), 0,
            _packsGipBuffer ? _gipBuf : null,
            companionEvent: _companionInputEvent,
            dataOffset: 0,
            extendedData: buffer, extendedLen: emitLen, signalView: _signalView, wideView: WideFor(emitLen));
    }

    /// <summary>v1.3.5: instance-level <see cref="HMOutputEncoder.Encode"/>
    /// that threads per-controller rolling-counter state through the codec.
    ///
    /// <para>Required for DS5 BT effect output: the spec's <c>btTag</c> field
    /// is a stride-16 rolling counter, and real Sony firmware drops the
    /// effect packet if consecutive writes don't carry the next tag value.
    /// The static <see cref="HMOutputEncoder.Encode"/> overload is stateless
    /// and falls back to <c>initial</c>; use this method instead so the
    /// SDK owns the increment.</para>
    ///
    /// <para>Per-controller: multiple virtuals never share counter state.
    /// The internal lock makes this safe to call from any thread.</para>
    ///
    /// <para>Throws <see cref="InvalidOperationException"/> if the profile
    /// has no <c>extendedOutputReport</c> spec.</para></summary>
    public byte[] EncodeOutput(IReadOnlyDictionary<string, object> fields)
    {
        ThrowIfDisposed();
        if (fields == null) throw new ArgumentNullException(nameof(fields));

        // A form with another descriptor has none, and the profile's own is
        // the one the caller names its fields by.
        var spec = Presented.Inner.ExtendedOutputReport ?? Profile.Inner.ExtendedOutputReport;
        if (spec == null)
            throw new InvalidOperationException(
                $"Profile '{Profile.Id}' has no extendedOutputReport spec: nothing to encode against.");

        lock (_outputEncoderStateLock)
        {
            _outputEncoderState ??= new VendorBlobCodec.EncoderState();
            return VendorBlobCodec.EncodeOutput(spec, fields, _outputEncoderState);
        }
    }

    /// <summary>The idle repeat, on the device clock (<see cref="StreamClock"/>):
    /// the consumer's last frame again one period after the last frame went
    /// out, while the stream's condition holds. A <see cref="SubmitState"/>
    /// frame is encoded again for each repeat rather than copied, so rolling
    /// counters advance the way a real device's do: SDL_hidapi_steam.c treats
    /// a repeated unPacketNum as no new data at all. With the stream's
    /// timestamps rule "advance", the repeat's sensor timestamp moves on by
    /// the time since the consumer's frame, as a real device stamps every
    /// report. A raw frame is the consumer's own bytes and is repeated as
    /// they are, through the path that sent it, so a trigger status the SDK
    /// fills in is the one at the time of the repeat.
    ///
    /// <para>One idle repeat of the consumer's last frame, under the same
    /// lock every submit path takes. The clock read the last frame's time
    /// before this lock, so a frame the consumer sent since then is found
    /// here, and the repeat goes a period after that frame instead
    /// (<see cref="Internal.StreamTick.NotBefore"/>). On a profile that
    /// reports on its own clock this is every report: no submit sends one,
    /// so none is skipped for a recent submit. A repeat that throws does not
    /// end the clock, which logs it and waits before the next tick
    /// (DeviceClock.Loop).</para></summary>
    private void RepeatLastFrame()
    {
        lock (_submitLock)
        {
            if (_disposed) return;
            if (_stream != null && !_sendOnClock)
            {
                long last = Volatile.Read(ref _lastSubmitTimestamp);
                if (last != 0 && System.Diagnostics.Stopwatch.GetTimestamp() - last < _stream.Period(_protocolEngine?.RegisterWords))
                    return;
            }
            if (_lastSubmitWasRaw && _lastRawFrame != null)
            {
                var frame = new ReadOnlySpan<byte>(_lastRawFrame, 0, _lastRawLength);
                if (_lastRawWasExtended) SubmitRawExtendedReportCore(frame);
                else SubmitRawReportCore(frame);
            }
            else
            {
                var st = _lastSubmitted;
                if (_stream is { AdvanceTimestamps: true })
                    st.SensorTimestamp = StreamClock.Advance(st.SensorTimestamp,
                        System.Diagnostics.Stopwatch.GetTimestamp() - Volatile.Read(ref _lastSubmitTimestamp));
                SubmitStateCore(in st);
            }
        }
    }

    /// <summary>Background reader for the per-controller output shared
    /// section, raising <see cref="OutputReceived"/> for each new packet.
    ///
    /// Event-driven since issue #34: the driver creates
    /// <c>Global\HIDMaestroOutputEvent&lt;N&gt;</c> and signals it after every
    /// published packet, so this thread blocks on the event (500 ms safety
    /// timeout, ~2 wakes/s idle) instead of polling every 8 ms
    /// (125 wakes/s idle). Open success doubles as capability detection:
    /// against an older driver that never created the event, the loop
    /// keeps the historical 8 ms poll cadence and retries the open every
    /// 64 cycles (~0.5 s) in case the driver device finishes starting
    /// after this thread does. Output latency with the event is dispatch
    /// cost instead of up-to-8-ms poll quantization; the drain-to-Head
    /// loop below is unchanged, so burst coalescing behaves identically
    /// in both modes.</summary>
    private void OutputPollLoop()
    {
        try
        {
            OutputPoll();
        }
        finally
        {
            SharedMemoryIO.EndOutputReader(Index, _outputView);
            CloseOutputCts();
        }
    }

    /// <summary>Dispose the reader's cancellation source: by the reader as
    /// it ends, or by Dispose when the reader never started.</summary>
    private void CloseOutputCts()
    {
        lock (_outputCtsLock)
        {
            if (_outputCtsClosed) return;
            _outputCtsClosed = true;
        }
        _outputCts.Dispose();
    }

    private void OutputPoll()
    {
        if (_outputView == IntPtr.Zero) return;
        // Start where this controller's setup found the ring
        // (SharedMemoryIO.MarkOutputStart), so a packet a host sent while
        // the device was starting is read too: Windows sends a new keyboard
        // its LED state then (issue #67). Whatever an earlier controller at
        // this index left stays behind the mark. With no mark, start at the
        // current Head, so nothing from a prior session fires.
        uint lastSeq = SharedMemoryIO.TakeOutputStart(Index)
            ?? (uint)System.Runtime.InteropServices.Marshal.ReadInt32(_outputView, 0);
        SharedMemoryIO.WriteOutputReader(_outputView, lastSeq + 1);
        byte[] buf = new byte[256];
        var ct = _outputCts.Token;

        IntPtr rawEvt = SharedMemoryIO.TryOpenOutputEvent(Index);
        AutoResetEvent? doorbell = null;
        WaitHandle[]? waitPair = null;
        int openRetryCountdown = 64;
        // Adaptive missed-signal healing (#34 audit): in event mode the
        // 500 ms timeout is supposed to be pure paranoia. If a TIMEOUT
        // wake (not an event wake) finds ring data, some producer
        // advanced Head without signaling (version-skewed companion,
        // event-create failure, a foreign waiter stealing wakes). Drop
        // to the historical 8 ms cadence so delivery and ring headroom
        // return to pre-#34 behavior. A drain aborted by a failure also
        // shortens the next wait: the consumed signal
        // can cover a packet the aborted drain never reached.
        int eventTimeoutMs = 500;
        int missedSignalStrikes = 0;
        bool drainFaulted = false;
        bool lastWakeWasTimeout = false;
        if (rawEvt != IntPtr.Zero)
        {
            doorbell = new AutoResetEvent(false);
            doorbell.SafeWaitHandle = new Microsoft.Win32.SafeHandles.SafeWaitHandle(rawEvt, ownsHandle: true);
            waitPair = new WaitHandle[] { ct.WaitHandle, doorbell };
        }
        var failures = new LoopFailures();
        try
        {
        while (!ct.IsCancellationRequested)
        {
            failures.NextPass();
            bool drainedAny = false;
            try
            {
                // v1.1.40: drain the ring on every poll. pid.dll writes
                // Set Effect → Set Constant Force → Effect Operation Start
                // within 1-3 ms; the pre-1.1.40 single-slot channel was
                // coalescing those bursts vs the 8 ms poll cadence and
                // losing the middle (magnitude) packet.
                while (SharedMemoryIO.TryReadOutputFrame(_outputView, ref lastSeq,
                        out byte source, out byte reportId, out int dataSize, buf))
                {
                    drainedAny = true;
                    // A protocol device's return to its initial state. It
                    // came from the device, not a host, so it is not output.
                    if (source == Internal.Usbip.UsbipEmulatedDevice.SourceDeviceReset)
                    {
                        Ports.OnDeviceReset();
                        if (ct.IsCancellationRequested) break;
                        continue;
                    }
                    // v2.0.0: a UMDF2 device's protocol reads each output
                    // report first (decision (b)). What the events raise is
                    // the report as written, the report the rule emits in
                    // its place, or nothing when the rule consumes it.
                    if (_host != null && source == (byte)HMOutputSource.HidOutput)
                    {
                        var command = _hostCommand!;
                        command[0] = reportId;
                        Buffer.BlockCopy(buf, 0, command, 1, dataSize);
                        int n = _host.OnOutput(command, dataSize + 1, Internal.ProtocolHost.DeliveryTimeoutMs);
                        if (n == 0)
                        {
                            if (ct.IsCancellationRequested) break;
                            continue;
                        }
                        reportId = command[0];
                        dataSize = Math.Min(n - 1, buf.Length);
                        Buffer.BlockCopy(command, 1, buf, 0, dataSize);
                    }
                    // Rumble a Windows.Gaming.Input program sent to the
                    // companion of a pad XInput reaches through xinputhid.
                    if (_rumbleByCompanion && source == (byte)HMOutputSource.XInput)
                    {
                        dataSize = _companionRumble?.Convert(new ReadOnlySpan<byte>(buf, 0, dataSize), buf, out reportId) ?? 0;
                        if (dataSize == 0)
                        {
                            if (ct.IsCancellationRequested) break;
                            continue;
                        }
                        source = (byte)HMOutputSource.HidOutput;
                    }
                    if (_unnumberedOutputs && source == (byte)HMOutputSource.HidOutput && dataSize > 1)
                    {
                        reportId = buf[0];
                        dataSize--;
                        Buffer.BlockCopy(buf, 1, buf, 0, dataSize);
                    }
                    // Before any handler runs, so a frame a handler submits
                    // carries the effect this report set.
                    if (_triggerEffects != null && source == (byte)HMOutputSource.HidOutput)
                        ReadTriggerEffects(reportId, buf, dataSize);
                    var data = new ReadOnlyMemory<byte>(buf, 0, dataSize);
                    var pkt = new HMOutputPacket((HMOutputSource)source, reportId, data, lastSeq);
                    EventRaise.Each(OutputReceived, this, pkt, nameof(OutputReceived));

                    // Issue #67: the keyboard's LED report, decoded by its
                    // own descriptor.
                    if (_kbm is { HasKeyboardLeds: true } kbm
                        && (HMOutputSource)source == HMOutputSource.HidOutput
                        && kbm.DecodeLeds(reportId, data.Span) is HMKeyboardLeds leds)
                    {
                        _keyboardLeds = (int)leds;
                        EventRaise.Each(KeyboardLedsChanged, this, leds, nameof(KeyboardLedsChanged));
                    }

                    // The Device Mode Windows writes to a touchscreen's or
                    // touchpad's configuration collection, usually while the
                    // device starts.
                    if (_kbm is { } dk && (HMOutputSource)source == HMOutputSource.HidFeature
                        && dk.Digitizer.DecodeDeviceMode(reportId, data.Span) is int mode)
                        _touchDeviceMode = mode;

                    // v1.3.5: vendor-blob output decode. When the profile
                    // declares an extendedOutputReport with a matching
                    // reportId, decode the bytes into a parsed-field
                    // dictionary and surface as OutputDecoded. Consumers
                    // get named values (rumble amplitudes, lightbar RGB,
                    // adaptive-trigger blocks) instead of raw bytes.
                    var extOut = Presented.Inner.ExtendedOutputReport;
                    // Issue #80: a report that carries the state as a packet
                    // (extOut.packets, a DualSense's 0x32 to 0x39 on
                    // Bluetooth) decodes to the same fields.
                    bool carried = extOut?.Packets?.Carries(reportId) == true;
                    if (extOut != null && (reportId == extOut.ReportIdByte || carried)
                        && OutputDecoded != null)
                    {
                        try
                        {
                            // Reconstruct the full report (RID + data) for
                            // the codec: VendorBlobCodec expects the RID
                            // at offset 0. The shared output ring stores
                            // the RID separately so we synthesize it here.
                            var full = new byte[dataSize + 1];
                            full[0] = reportId;
                            Buffer.BlockCopy(buf, 0, full, 1, dataSize);

                            Dictionary<string, object> fields;
                            bool crcValid, crcChecked;
                            bool decoded = true;
                            if (carried)
                                decoded = VendorBlobCodec.TryDecodeCarried(extOut, full,
                                    Presented.Inner.GetOrBuildReportMap().Find(HidReportKind.Output, reportId)?.FrameBytes ?? 0,
                                    out fields, out crcValid, out crcChecked);
                            else
                                (fields, crcValid) = VendorBlobCodec.Decode(extOut, full, out crcChecked);
                            if (decoded)
                            {
                                Ports.AddDecoded(fields, reportId, new ReadOnlySpan<byte>(buf, 0, dataSize));
                                EventRaise.Each(OutputDecoded, this, new HMOutputDecodedEventArgs
                                {
                                    ReportId = reportId,
                                    Fields = fields,
                                    RawBytes = full,
                                    CrcValid = crcValid,
                                    CrcChecked = crcChecked,
                                }, nameof(OutputDecoded));
                            }
                        }
                        catch
                        {
                            // Swallow decode errors so a malformed packet
                            // doesn't kill the polling thread. OutputReceived
                            // already fired with the raw bytes; consumers
                            // that need them have them.
                        }
                    }
                    else if (_decoders != null && source == (byte)HMOutputSource.HidOutput && OutputDecoded != null)
                    {
                        try { RunDecoder(reportId, buf, dataSize); }
                        catch
                        {
                            // Same containment contract as the codec path.
                        }
                    }

                    // Each port's output fields, from an output report that
                    // covers every port. A shorter one sets nothing.
                    if (Ports.Count > 0 && source == (byte)HMOutputSource.HidOutput)
                        Ports.OnOutputReport(reportId, new ReadOnlySpan<byte>(buf, 0, dataSize));

                    // v1.3.5: arm-handshake watcher. When the profile
                    // declares armOn triggers and a matching host action
                    // arrives, flip the armed flag: SubmitState then
                    // switches from legacy Report 0x01 emission to
                    // vendor-blob Report 0x31 / 0x11 emission via the
                    // extended shared-memory path (see SubmitState's
                    // useExtended branch). Sony BT profiles arm on
                    // Get_Feature 0x05 / 0x09 / 0x20 reads: the same
                    // handshake real Sony firmware uses to switch from
                    // basic to extended mode (ref: Linux hid-playstation
                    // dualsense_create init flow). featureWrite and
                    // outputWrite trigger types stay supported for
                    // future profiles that arm on writes (e.g. Switch
                    // Pro init handshake).
                    var extIn = _extSpec;
                    if (extIn?.ArmOn != null && !_extendedModeArmed)
                    {
                        bool isFeature     = source == (byte)HMOutputSource.HidFeature;
                        bool isOutput      = source == (byte)HMOutputSource.HidOutput;
                        bool isFeatureRead = source == (byte)HMOutputSource.HidFeatureRead;
                        foreach (var trig in extIn.ArmOn)
                        {
                            if ((trig.Type == "featureWrite" && isFeature     && trig.ReportIdByte == reportId)
                             || (trig.Type == "outputWrite"  && isOutput      && trig.ReportIdByte == reportId)
                             || (trig.Type == "featureRead"  && isFeatureRead && trig.ReportIdByte == reportId))
                            {
                                _extendedModeArmed = true;
                                break;
                            }
                        }
                    }

                    if (ct.IsCancellationRequested) break;
                }
            }
            catch (Exception e)
            {
                // A drain that throws does not end the reader. An aborted
                // drain may have consumed a coalesced signal that covered a
                // packet it never reached, so the next wait must be short
                // (see below). The packet that threw is behind the reader,
                // so a drain throws at most once a packet and needs no
                // longer wait.
                drainFaulted = true;
                failures.Threw(e);
            }

            // Missed-signal evidence (audit of #34): data discovered by a
            // TIMEOUT wake means a producer published without a signal
            // reaching us. Two strikes before degrading: a packet landing
            // in the instant between timeout expiry and the drain leaves
            // its signal LATCHED (the next wait returns immediately), so a
            // single occurrence is a benign race, while a producer that
            // truly never signals accumulates strikes fast. On the second
            // strike, degrade event mode's timeout to the historical 8 ms
            // permanently; correctness beats idle savings.
            if (lastWakeWasTimeout && drainedAny && ++missedSignalStrikes >= 2)
                eventTimeoutMs = 8;

            // Event mode (issue #34): block on {cancel, doorbell} with a
            // safety timeout (500 ms while signals are proving reliable,
            // 8 ms after any missed-signal evidence, one 8 ms retry after
            // a faulted drain). The driver signals after publishing Head,
            // so an event wake always finds the packet. Poll fallback
            // (older driver, no event): the historical 8 ms CTS-handle
            // wait (T10), plus a throttled re-open attempt every 64 cycles
            // so a driver device that starts after this thread still
            // upgrades the loop to event mode.
            try
            {
                if (waitPair != null)
                {
                    int timeout = drainFaulted ? 8 : eventTimeoutMs;
                    drainFaulted = false;
                    int woke = WaitHandle.WaitAny(waitPair, timeout);
                    lastWakeWasTimeout = woke == WaitHandle.WaitTimeout;
                }
                else
                {
                    ct.WaitHandle.WaitOne(8);
                    if (--openRetryCountdown <= 0)
                    {
                        openRetryCountdown = 64;
                        IntPtr raw = SharedMemoryIO.TryOpenOutputEvent(Index);
                        if (raw != IntPtr.Zero)
                        {
                            doorbell = new AutoResetEvent(false);
                            doorbell.SafeWaitHandle = new Microsoft.Win32.SafeHandles.SafeWaitHandle(raw, ownsHandle: true);
                            waitPair = new WaitHandle[] { ct.WaitHandle, doorbell };
                        }
                    }
                }
            }
            catch (Exception e)
            {
                // A wait that throws would throw again at once on the same
                // handles. The reader ends, with a line in the diagnostic
                // log, and raises no more output.
                LoopFailures.Ended(e);
                break;
            }
        }
        }
        finally
        {
            doorbell?.Dispose();
        }
    }

    /// <summary>Stores the trigger effects of one output report, when it is
    /// the report that sets them or carries it as a packet.</summary>
    private void ReadTriggerEffects(byte reportId, byte[] data, int dataSize)
    {
        var spec = Presented.Inner.ExtendedOutputReport!;
        bool carried = spec.Packets?.Carries(reportId) == true;
        if (!carried && reportId != spec.ReportIdByte) return;
        int length = carried ? Presented.Inner.GetOrBuildReportMap().Find(HidReportKind.Output, reportId)?.FrameBytes ?? 0 : 0;
        _triggerEffects!.Read(reportId, new ReadOnlySpan<byte>(data, 0, dataSize), length);
    }

    /// <summary>The state block from the state program, the six slots in
    /// the order the program reads them.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    private unsafe void RunStateProgram(Internal.StateRunner runner, in HMGamepadState state,
        float lx, float ly, float rx, float ry, float lt, float rt)
    {
        float* slots = stackalloc float[6];
        slots[0] = lx; slots[1] = ly; slots[2] = rx; slots[3] = ry; slots[4] = lt; slots[5] = rt;
        fixed (byte* block = _stateBlockBuffer!) runner.Run(in state, slots, block);
    }

    /// <summary>Decodes one output report, its ID and
    /// <paramref name="dataSize"/> bytes of <paramref name="data"/>, with the
    /// decoder its ID or its command's rule names, and raises OutputDecoded
    /// with each field boxed as a byte.</summary>
    private unsafe void RunDecoder(byte reportId, byte[] data, int dataSize)
    {
        var decoders = _decoders!;
        int index = -1;
        int length = dataSize + 1;
        for (int i = 0; i < decoders.Length && index < 0; i++)
            if (Array.IndexOf(decoders[i].Form.Reports, reportId) >= 0) index = i;
        if (index < 0 && _protocolEngine != null)
        {
            var input = _decodeInput!;
            input[0] = reportId;
            Buffer.BlockCopy(data, 0, input, 1, Math.Min(dataSize, input.Length - 1));
            int rule = _protocolEngine.Match(input.AsSpan(0, Math.Min(length, input.Length)));
            if (rule >= 0) index = _protocolEngine.Protocol.Rules[rule].Decode;
        }
        if (index < 0) return;
        var decoder = decoders[index];
        fixed (byte* d = _decodeOutput!)
            if (!decoder.RunOutput(reportId, data, dataSize, _decodeInput!, d)) return;
        var semantics = decoder.Form.Semantics;
        var fields = new Dictionary<string, object>(semantics.Length);
        for (int i = 0; i < semantics.Length; i++) fields[semantics[i]] = _decodeOutput![i];
        var full = new byte[length];
        full[0] = reportId;
        Buffer.BlockCopy(data, 0, full, 1, dataSize);
        EventRaise.Each(OutputDecoded, this, new HMOutputDecodedEventArgs
        {
            ReportId = reportId,
            Fields = fields,
            RawBytes = full,
            CrcValid = true,
        }, nameof(OutputDecoded));
    }

    private bool _disposed;
    private void ThrowIfDisposed()
    {
        if (_disposed) ThrowDisposed();
    }

    // The throws of the submit paths, out of line: an exception built in
    // the method itself, a formatted message most of all, grows the frame
    // every call sets up and zeroes.
    [System.Diagnostics.CodeAnalysis.DoesNotReturn]
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static void ThrowDisposed() => throw new ObjectDisposedException(nameof(HMController));

    /// <summary>A raw frame on a USB/IP device with no HID interface, such as
    /// the XUSB function, is the device's input report whole, report ID
    /// first, and no other length is one.</summary>
    [System.Diagnostics.CodeAnalysis.DoesNotReturn]
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private void ThrowRawFrameLength(int length) =>
        throw new ArgumentException(
            $"A raw frame on this controller is its {_rawFrameLength}-byte input report whole, report ID first, " +
            $"and this frame is {length} bytes. Profile '{Profile.Id}' presents a USB device with no HID interface on the USB/IP backend.",
            "report");

    [System.Diagnostics.CodeAnalysis.DoesNotReturn]
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static void ThrowReportLength(int length, int capacity, string field)
    {
        if (length == 0) throw new ArgumentException("Report cannot be empty.", "report");
        throw new ArgumentException(
            $"Report length {length} exceeds the {capacity}-byte {field}.", "report");
    }

    /// <summary>A device that builds each report from its state block has no
    /// keyboard, mouse or consumer report for a caller's to land in.</summary>
    private void ThrowIfDeviceBuildsReports()
    {
        if (_stateBlockSpec != null)
            throw new NotSupportedException(
                $"Profile '{Profile.Id}' builds its own input reports from its state block. Use SubmitState or SubmitRawReport.");
    }

    /// <summary>A raw submit on a device that builds its own reports: the
    /// state block, verbatim. Returns false on any other device.</summary>
    private bool SubmitRawStateBlock(ReadOnlySpan<byte> block)
    {
        if (_stateBlockSpec == null) return false;
        if (block.Length != _stateBlockSpec.Size)
            throw new ArgumentException(
                $"Profile '{Profile.Id}' builds its reports from a {_stateBlockSpec.Size}-byte state block, " +
                $"and a raw submit is that block: {block.Length} bytes is not.", nameof(block));
        lock (_submitLock)
        {
            ThrowIfDisposed();
            if (_host != null)
            {
                _host.OnState(block);
                return true;
            }
            AwaitPreviousDelivery();
            SubmitRawExtendedReportCore(block);
            NoteFrameWritten();
            if (_idleThread != null)
                RememberRawFrame(block, extended: true);
        }
        return true;
    }

    /// <summary>The input section as a protocol host's channel: the
    /// controller's own view, event and sequence number, written under its
    /// submit lock, which the host holds for every send. Once the controller
    /// is disposed it writes and waits for nothing, as RepeatLastFrame does:
    /// a clock tick that outlived Dispose's bounded join of the host's clock
    /// finds the section unmapped.</summary>
    private sealed class SectionChannel : Internal.IHostChannel
    {
        private readonly HMController _c;
        public SectionChannel(HMController c) { _c = c; }

        public uint Write(byte[] data, int dataLen, byte[] extended, int extendedLen)
        {
            if (_c._disposed) return _c._inputSeqNo;
            SharedMemoryIO.WriteInputFrame(_c._inputView, _c._inputEvent, ref _c._inputSeqNo,
                data, dataLen, null, extendedData: extendedLen > 0 ? extended : null, extendedLen: extendedLen, signalView: _c._signalView,
                wideView: _c.WideFor(extendedLen));
            return _c._inputSeqNo;
        }

        public bool Delivered(uint seq, int waitMs) =>
            !_c._disposed && SharedMemoryIO.WaitInputDelivered(_c.Index, seq, waitMs);

        public bool AcknowledgesDelivery => SharedMemoryIO.InputAckSupported(_c.Index);
    }

    /// <summary>True on a thread that raises this controller's events: its
    /// output reader, or its USB/IP audio's pump or event thread.</summary>
    internal bool RunsOnCurrentThread =>
        Thread.CurrentThread == _outputThread || (UsbAudio?.RunsOnCurrentThread ?? false);

    /// <summary>Removes the virtual device from PnP and frees the per-controller
    /// shared memory section. Idempotent: safe to call multiple times. Called
    /// automatically when the owning <see cref="HMContext"/> is disposed.
    /// Called from this controller's <see cref="OutputReceived"/>,
    /// <see cref="OutputDecoded"/> or <see cref="KeyboardLedsChanged"/>
    /// handler, or from a port's <see cref="HMPort.OutputChanged"/> handler,
    /// it does not wait for the output reader that runs the handler. Once
    /// the handler returns, the reader raises the rest of that packet's
    /// events on the disposed controller, then ends without reading another
    /// packet.
    ///
    /// <para>Called on a thread that owns a window, it removes the device on
    /// another thread and answers messages sent to the thread's windows
    /// until that has ended. Windows sends one to a window that registered a
    /// handle to the device with RegisterDeviceNotification, and waits for
    /// its answer before it removes a device it asks about. Posted messages,
    /// input, timers and paints stay in the queue. A Dispose the window
    /// procedure calls meanwhile returns at once, and its device is gone
    /// when the first call returns. A create on such a thread answers
    /// messages the same way while it removes an older device, and on a
    /// thread outside a single-threaded apartment also while it waits its
    /// turn behind another removal. In a WPF or Windows Forms program the
    /// runtime's own waits run the window procedure inside a create, and a
    /// Dispose it calls then removes its device on that thread before it
    /// returns.</para></summary>
    public void Dispose()
    {
        if (_disposed) return;
        // Issue #67: a key or button still held goes up before the device
        // goes away, as it would if the hardware were unplugged. The
        // controller ends in the same hold of the submit lock, so no other
        // thread of the program presses it again in between.
        lock (_submitLock)
        {
            try { SendReleaseFrames(); } catch { }
            lock (_pidStateLock) _disposed = true;
        }
        StopThreads();
        // On this controller's own event thread in place: the teardown skips
        // its wait for the thread it runs on.
        if (RunsOnCurrentThread) _context.OnControllerDisposing(this);
        else Internal.WindowThread.Run(() => _context.OnControllerDisposing(this), mayFollow: true);
    }

    /// <summary>Marks the controller disposed and ends every thread it
    /// started that uses its sections, so the teardown that follows can
    /// unmap them. Dispose runs it, and so does a create that fails once
    /// the controller is built (HMContext.CreateUnderLease), whose own
    /// teardown then unmaps the sections.</summary>
    internal void StopThreads()
    {
        // Under the submit and PID locks, so a submit or a PID call that
        // passed its in-lock check has finished writing before the teardown
        // unmaps the sections, and every later one sees the controller
        // disposed. No path holds either lock while it calls Dispose, and
        // no path takes the submit lock while it holds the PID lock.
        lock (_submitLock)
            lock (_pidStateLock) _disposed = true;
        lock (s_deliverEvery) s_deliverEvery.Remove(this);
        StopWorkers();
    }

    /// <summary>The sweep removed this controller's device and left its
    /// sections to it (SharedMemoryIO.Cleanup). Nothing reads what the idle
    /// repeat and a protocol host's clock write, and nothing writes the
    /// output ring, so those threads stop. A protocol reply the driver never
    /// delivered is not waited for. Submits and PID calls keep writing the
    /// controller's own sections until Dispose. Runs on the sweep's thread,
    /// under CreateGate's write side, with no lock of this controller held.</summary>
    private void OnDeviceRemoved()
    {
        StopWorkers();
        _host?.DeviceRemoved();
    }

    /// <summary>A command or a reset changed the protocol's registers: the
    /// idle repeat's clock looks at its stream's condition and period again.
    /// Runs on the thread that ran the command, outside the engine's lock,
    /// and for a USB/IP device's bulk OUT command under the device's report
    /// lock (UsbipEmulatedDevice.HandleBulkCommand). It takes only the
    /// clock's own lock, which nothing else is taken under
    /// (DeviceClock.Wake).</summary>
    private void WakeIdleClock() => _idleClock?.Wake();

    /// <summary>Watches the controller's records for the filter an older
    /// program writes there (<see cref="Internal.RecordFilterWatch"/>), from
    /// the end of its create on.</summary>
    internal void WatchRecords(Internal.PresentationPlan plan, string token) =>
        _filterWatch = Internal.RecordFilterWatch.Start(plan, InstanceId!, token);
    private Internal.RecordFilterWatch? _filterWatch;

    /// <summary>Ends the watch of the records, and stops the idle repeat, a
    /// protocol host's clock and the output reader. Runs again harmlessly:
    /// Dispose after a sweep runs it a second time.</summary>
    private void StopWorkers()
    {
        _filterWatch?.Dispose();
        // Idle frames stop before the output pump, so no repeat can
        // land on a section the teardown is about to unmap.
        try { _idleClock?.Stop(Internal.TimeoutScale.Apply(500)); } catch { }
        try { _host?.Dispose(); } catch { }
        lock (_outputCtsLock)
            if (!_outputCtsClosed) _outputCts.Cancel();
        // The reader disposes the cancellation source as it ends. A reader
        // still inside a consumer's handler when this join gives up ends
        // once the handler returns, and waits on nothing disposed. Called
        // from one of the reader's own handlers, Dispose does not wait for
        // its own thread: the reader ends when the handler returns, before
        // its next read of the section.
        if (_outputThread is { } output)
        {
            if (Thread.CurrentThread != output)
                try { output.Join(Internal.TimeoutScale.Apply(500)); } catch { }
        }
        else
        {
            CloseOutputCts();
        }
        // The thread is canceled and joined above, so this only needs to
        // forget it, not stop it again.
        try { Internal.SharedMemoryIO.UnregisterOutputPump(Index); } catch { }
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(IntPtr h);
}
