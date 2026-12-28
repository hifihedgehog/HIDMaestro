using System;
using System.Collections.Generic;

namespace HIDMaestro.Internal;

/// <summary>
/// Parses a HID report descriptor and builds input reports with correct bit packing.
/// This is fully data-driven: works with ANY HID descriptor, no controller-specific code.
/// </summary>
public class HidReportBuilder
{
    public record InputField(
        ushort UsagePage, ushort Usage,
        int BitOffset, int BitSize,
        int LogicalMin, int LogicalMax,
        bool IsConstant,
        int ReportCount = 1,
        bool IsArray = false);

    public byte InputReportId { get; private set; }

    /// <summary>Every input report the descriptor declares, in declaration
    /// order: its ID (0 when the descriptor uses none) and its length on
    /// the wire, the ID's byte included.</summary>
    public IReadOnlyList<(byte Id, int ByteSize)> InputReports { get; private set; } = Array.Empty<(byte, int)>();

    // Issue #58. The layout report is chosen by position, which is right
    // for every descriptor whose gamepad report comes first and wrong for
    // the one that puts a lizard-mode mouse ahead of its controller
    // state. A profile that declares which report carries its input is
    // the authority on that question; this is how it says so.
    private byte _preferredReportId;
    public int InputReportBitSize { get; private set; }
    public int InputReportByteSize => (InputReportBitSize + 7) / 8 + (InputReportId != 0 ? 1 : 0);
    public List<InputField> InputFields { get; } = new();

    /// <summary>Optional axis semantic override. When set, applied after
    /// ResolveSemantics to correct axis assignments for profiles where the
    /// default heuristic is wrong (e.g. Sony uses Z/Rz for right stick,
    /// Rx/Ry for triggers: opposite of the Xbox convention).</summary>
    // Canonical trigger positions for the combined-Z synthesis, resolved
    // into the frame plan (issue #34). Every repo path assigns AxisMap
    // during Parse, before any frame is built, but the setter still drops
    // the plan (audit of #34) so a late assignment can never leave stale
    // canonicals behind.
    private Dictionary<string, string>? _axisMap;

    public Dictionary<string, string>? AxisMap
    {
        get => _axisMap;
        set { _axisMap = value; _plan = null; }
    }

    // The per-axis pass, compiled when the builder is parsed and again when
    // the profile sets its sticks or its centers, all at create, so no
    // frame builds it: each declared analog field with the value it rests
    // at when the consumer leaves it out or writes NaN and, for a field its
    // profile centers, the center and the two slopes WireArith.Centered
    // takes. Min and Span are the field's WireArith.Linear terms, so an
    // input already clamped takes WireArith.Unit. IsPlain marks the fields
    // that take it as it is: one without a center of its own whose value 0
    // is its low end.
    // Skip marks a field the combined-trigger pass writes after this one,
    // over every bit of it. Keep marks a key a trigger pass reads, which
    // the per-axis pass keeps for it, so that pass looks it up once.
    private readonly record struct AxisWrite(HMAxis Key, InputField Field, double Rest, int Min, double Span,
                                             bool IsPlain, bool IsCentered, int Center, double SlopeLow, double SlopeStep,
                                             bool Skip = false, bool Keep = false);

    // One value of the profile's vendorBytes that follows an axis, in one
    // byte or in two, low byte first. The axis's value runs from Low over
    // Span, turned around first when IsDown, or through Center with the two
    // slopes of a field that has a value of its own at 0.5.
    private readonly record struct VendorWrite(HMAxis Key, int Byte, bool IsWide, double Rest, int Low, double Span, bool IsDown,
                                               bool IsCentered, int Center, double SlopeLow, double SlopeStep);

    /// <summary>Where a trigger pass reads one key: the per-axis write at
    /// Index, which kept its lookup, or the dictionary when Index is
    /// -1.</summary>
    private readonly record struct TriggerKey(HMAxis Key, int Index);

    /// <summary>The frame's compiled form: the per-axis writes and the
    /// keys the trigger passes read. Immutable, so a frame reads it once
    /// and a builder shared across controllers stays safe. Compiled by
    /// Parse, SetStickAxes, SetUpwardAxis, SetAxesThatCountDown,
    /// SetAxisCenters, SetVendorBytes and ApplyLayoutSemantics, and dropped
    /// by the AxisMap and TriggerButtons setters.</summary>
    private sealed class FramePlan
    {
        public required AxisWrite[] Writes { get; init; }
        /// <summary>Some write keeps its lookup.</summary>
        public bool Keeps { get; init; }
        /// <summary>The report before its declared fields are written: its
        /// ID and the constants of the profile's <c>vendorBytes</c>. Null
        /// for a profile with none, whose report starts at zero.</summary>
        public byte[]? Start { get; init; }
        /// <summary>The values of <c>vendorBytes</c> that follow an
        /// axis.</summary>
        public required VendorWrite[] VendorWrites { get; init; }
        /// <summary>The field both triggers move, and each trigger's own
        /// field where the descriptor has one beside it.</summary>
        public InputField? Combined { get; init; }
        public InputField? LeftField { get; init; }
        public InputField? RightField { get; init; }
        /// <summary>The right trigger moves <see cref="Combined"/> up and the
        /// left one down. False is the other way around.</summary>
        public bool RightMovesUp { get; init; }
        public TriggerKey CanonLt { get; init; }
        public TriggerKey CanonRt { get; init; }
        /// <summary>The LeftTrigger and RightTrigger fields' own keys, read
        /// when both slots are set.</summary>
        public bool HasFieldKeys { get; init; }
        public TriggerKey FieldLt { get; init; }
        public TriggerKey FieldRt { get; init; }
    }
    private FramePlan? _plan;
    private HashSet<HMAxis>? _stickAxes, _endAxes;
    private HMAxis _upwardAxis;
    private HashSet<HMAxis>? _downAxes;
    private Dictionary<HMAxis, int>? _axisCenters;
    private byte[]? _start;
    private VendorWrite[] _vendorWrites = Array.Empty<VendorWrite>();

    /// <summary>The most writes whose lookup a frame keeps: one bit each in
    /// its found mask, and the length of the buffer a controller keeps
    /// them in. AxisFields holds only defined <see cref="HMAxis"/> values
    /// other than the hat, at most 43 of them.</summary>
    internal const int MaxKeptWrites = 64;

    /// <summary>Some per-axis write keeps its lookup for a trigger pass,
    /// which a frame does in a buffer its caller passes. The per-axis pass
    /// keeps nothing, and the trigger passes look their keys up again,
    /// when the buffer is empty.</summary>
    internal bool KeepsLookups => (_plan ??= CompilePlan()).Keeps;

    /// <summary>The axes the profile's layout names as sticks. One that the
    /// consumer leaves out of <see cref="HMGamepadState.Axes"/> rests at
    /// 0.5, its center, as a real stick at rest does, and so does one that
    /// <see cref="SetAxisCenters"/> gives a center. Other axes rest at 0.5
    /// in a signed field and at 0 in an unsigned one. Null, the default,
    /// treats only signed fields as centered.</summary>
    public void SetStickAxes(IEnumerable<HMAxis>? sticks)
    {
        _stickAxes = sticks == null ? null : new HashSet<HMAxis>(sticks);
        _plan = CompilePlan();
    }

    /// <summary>Both sets of <see cref="ControllerProfile.RestingAxesOf"/>:
    /// the axes that rest at their center, and those that rest at 0 in a
    /// signed field too.</summary>
    internal void SetRestingAxes(HashSet<HMAxis> centered, HashSet<HMAxis> atEnd)
    {
        _endAxes = atEnd;
        SetStickAxes(centered);
    }

    /// <summary>Names the axis whose value 0, a stick pushed up, is the high
    /// end of its field: a guitar's tilt
    /// (<see cref="ControllerProfile.TiltAxisOf"/>). None names no
    /// axis.</summary>
    internal void SetUpwardAxis(HMAxis axis)
    {
        _upwardAxis = axis;
        _plan = CompilePlan();
    }

    /// <summary>The profile's <c>axesThatCountDown</c>: the axes whose value
    /// 0 is the high end of their field and whose value 1 is the low end, as
    /// a real wheel's pedal or a real throttle counts. The field carries
    /// 1 - value. Each must name an analog field of this descriptor. Throws
    /// <see cref="InvalidOperationException"/> naming the entry
    /// otherwise.</summary>
    internal void SetAxesThatCountDown(IReadOnlyList<HMAxis> axes)
    {
        for (int i = 0; i < axes.Count; i++)
            if (!AxisFields.ContainsKey(axes[i]))
                throw new InvalidOperationException($"axesThatCountDown[{i}]: the descriptor declares no analog field for {axes[i]}.");
        _downAxes = axes.Count == 0 ? null : new HashSet<HMAxis>(axes);
        _plan = CompilePlan();
    }

    /// <summary>The profile's <c>vendorBytes</c>, already read by
    /// <see cref="ControllerProfile"/>: what the bytes the descriptor leaves
    /// to the vendor hold. A constant is written before the declared fields,
    /// so one that shares its byte keeps its own bits. A value that follows
    /// an axis is written after them and shares no byte with any. Call it
    /// after the setters that say where the axes rest. Throws
    /// <see cref="InvalidOperationException"/> naming the entry that does
    /// not fit the report.</summary>
    internal void SetVendorBytes(IReadOnlyList<VendorByte> entries)
    {
        _start = null;
        _vendorWrites = Array.Empty<VendorWrite>();
        if (entries.Count > 0)
        {
            int idBits = InputReportId != 0 ? 8 : 0;
            var start = new byte[InputReportByteSize];
            start[0] = InputReportId;
            bool constants = false;
            var writes = new List<VendorWrite>();
            for (int i = 0; i < entries.Count; i++)
            {
                var e = entries[i];
                int first = InputReportId != 0 ? 1 : 0;
                if (e.Byte < first || e.Byte + e.Size > start.Length)
                    throw new InvalidOperationException(
                        $"vendorBytes[{i}].byte {e.Byte}: the report's own bytes are {first} to {start.Length - e.Size}{(e.Size == 2 ? " for a 16-bit value" : "")}.");
                if (e.Axis == HMAxis.None)
                {
                    constants = true;
                    start[e.Byte] = (byte)e.Values[0];
                    if (e.Size == 2) start[e.Byte + 1] = (byte)(e.Values[0] >> 8);
                    continue;
                }
                if (!AxisFields.TryGetValue(e.Axis, out var field))
                    throw new InvalidOperationException($"vendorBytes[{i}].axis: the descriptor declares no analog field for {e.Axis}.");
                int from = e.Byte * 8 - idBits, to = from + e.Size * 8;
                if (DeclaredFieldIn(from, to) is { } taken)
                    throw new InvalidOperationException($"vendorBytes[{i}].byte {e.Byte}: the descriptor's {taken} is there.");
                double rest = RestOf(e.Axis, field);
                int at0 = e.Values[0], at1 = e.Values[^1];
                var (low, step) = e.Values.Length == 3 ? WireArith.Slopes(at0, e.Values[1], at1) : default;
                writes.Add(new VendorWrite(e.Axis, e.Byte, e.Size == 2, rest, Math.Min(at0, at1), Math.Abs(at1 - at0), at1 < at0,
                                           e.Values.Length == 3, e.Values.Length == 3 ? e.Values[1] : 0, low, step));
            }
            if (constants) _start = start;
            _vendorWrites = writes.ToArray();
        }
        _plan = CompilePlan();
    }

    /// <summary>One entry of a profile's <c>vendorBytes</c>: the values an
    /// axis gives it at 0 and 1, or at 0, 0.5 and 1, or, where
    /// <see cref="Axis"/> is None, its one constant. <see cref="Byte"/>
    /// counts the report ID, and <see cref="Size"/> is 1 or 2
    /// bytes.</summary>
    internal readonly record struct VendorByte(int Byte, int Size, HMAxis Axis, int[] Values);

    /// <summary>What the descriptor declares between two bits of the report,
    /// its ID left out: an axis, the hat or a button. Null where the bits
    /// are the vendor's.</summary>
    private string? DeclaredFieldIn(int from, int to)
    {
        bool In(InputField f) => f.BitOffset < to && f.BitOffset + f.BitSize > from;
        foreach (var (key, f) in AxisFields) if (In(f)) return key.ToString();
        if (HatSwitch is { } hat && In(hat)) return "hat";
        if (SystemMainMenu is { } menu && In(menu)) return "System Main Menu button";
        for (int b = 0; b < Buttons.Count; b++) if (In(Buttons[b])) return $"button {b}";
        return null;
    }

    /// <summary>The value an axis takes when a consumer leaves it out: 0.5,
    /// its center, or 0, the end of its travel. Null for one the descriptor
    /// does not declare.</summary>
    internal double? RestOf(HMAxis axis) => AxisFields.TryGetValue(axis, out var f) ? RestOf(axis, f) : null;

    private double RestOf(HMAxis axis, InputField f) =>
        _endAxes?.Contains(axis) == true ? 0.0
        : f.LogicalMin < 0 || _stickAxes?.Contains(axis) == true || _axisCenters?.ContainsKey(axis) == true ? 0.5
        : 0.0;

    /// <summary>The profile's <c>axisCenters</c>: for a device whose hosts
    /// read a stick at rest somewhere other than its field's midpoint, the
    /// wire value at 0.5 per axis. Each must name an analog field of this
    /// descriptor and lie inside its logical range. Throws
    /// <see cref="InvalidOperationException"/> naming the axis
    /// otherwise.</summary>
    public void SetAxisCenters(IReadOnlyDictionary<HMAxis, int>? centers)
    {
        if (centers != null)
            foreach (var (axis, c) in centers)
            {
                if (!AxisFields.TryGetValue(axis, out var f))
                    throw new InvalidOperationException($"axisCenters.{axis}: the descriptor declares no analog field for this axis.");
                if (c < f.LogicalMin || c > f.LogicalMax)
                    throw new InvalidOperationException(
                        $"axisCenters.{axis} {c} is outside the field's logical range {f.LogicalMin}..{f.LogicalMax}.");
            }
        _axisCenters = centers == null ? null : new Dictionary<HMAxis, int>(centers);
        _plan = CompilePlan();
    }

    private FramePlan CompilePlan()
    {
        var writes = CompileAxisWrites();
        // A key a trigger pass reads, kept by the write that looks it up,
        // when its index fits the found mask.
        TriggerKey Read(HMAxis key)
        {
            for (int i = 0; i < writes.Length && i < MaxKeptWrites; i++)
            {
                if (writes[i].Key != key) continue;
                writes[i] = writes[i] with { Keep = true };
                return new TriggerKey(key, i);
            }
            return new TriggerKey(key, -1);
        }

        bool hasFieldKeys = LeftTrigger != null && RightTrigger != null;
        // A key no pass reads keeps index -1, so a read without its guard
        // would look it up rather than take write 0's value.
        var none = new TriggerKey(HMAxis.None, -1);
        TriggerKey fieldLt = none, fieldRt = none, canonLt = none, canonRt = none;
        InputField? combined = null;
        bool rightMovesUp = false;
        if (hasFieldKeys)
        {
            // Only the combined pass and the trigger-button pass read the
            // two fields' keys.
            bool read = CombinedTrigger != null || TriggerButtons is { Length: >= 2 };
            HMAxis lk = FieldKey(LeftTrigger!), rk = FieldKey(RightTrigger!);
            fieldLt = read ? Read(lk) : new TriggerKey(lk, -1);
            fieldRt = read ? Read(rk) : new TriggerKey(rk, -1);
        }
        if (CombinedTrigger != null && (hasFieldKeys || _sharedLeft != HMAxis.None))
        {
            // Shares HMController.ResolveCanonicalAxis so both lanes
            // resolve identically (the v1.3.17 lesson: fix all readers
            // in lockstep).
            combined = CombinedTrigger;
            HMAxis lt = HMController.ResolveCanonicalAxis(AxisMap, "lefttrigger", HMAxis.Z);
            HMAxis rt = HMController.ResolveCanonicalAxis(AxisMap, "righttrigger", HMAxis.Rz);
            canonLt = Read(lt);
            canonRt = Read(rt);
            // Two triggers with no field of their own have no second key.
            if (!hasFieldKeys) { fieldLt = canonLt; fieldRt = canonRt; }
            // The field moves up with the trigger whose axis it is: the left
            // one's Z on the Xbox 360 pads, and on the racing wheel, whose
            // axisMap says so, the right one's, the accelerator.
            HMAxis own = FieldKey(CombinedTrigger);
            rightMovesUp = rt == own && lt != own;
            // The combined pass writes these fields after the per-axis
            // pass, over every bit of each, so their per-axis writes never
            // reach the report.
            for (int i = 0; i < writes.Length; i++)
            {
                var f = writes[i].Field;
                if (ReferenceEquals(f, CombinedTrigger) || ReferenceEquals(f, LeftTrigger) || ReferenceEquals(f, RightTrigger))
                    writes[i] = writes[i] with { Skip = true };
            }
        }
        return new FramePlan
        {
            Writes = writes,
            Keeps = Array.Exists(writes, w => w.Keep),
            Start = _start,
            VendorWrites = _vendorWrites,
            Combined = combined, LeftField = combined != null ? LeftTrigger : null, RightField = combined != null ? RightTrigger : null,
            RightMovesUp = rightMovesUp,
            CanonLt = canonLt, CanonRt = canonRt,
            HasFieldKeys = hasFieldKeys, FieldLt = fieldLt, FieldRt = fieldRt,
        };
    }

    private AxisWrite[] CompileAxisWrites()
    {
        var writes = new AxisWrite[AxisFields.Count];
        int i = 0;
        foreach (var (key, field) in AxisFields)
        {
            double rest = RestOf(key, field);
            int min = field.LogicalMin;
            double span = (long)field.LogicalMax - min;
            bool down = key == _upwardAxis || _downAxes?.Contains(key) == true;
            if (_axisCenters != null && _axisCenters.TryGetValue(key, out int c))
            {
                var (low, step) = down ? WireArith.Slopes(field.LogicalMax, c, min) : WireArith.Slopes(min, c, field.LogicalMax);
                writes[i++] = new AxisWrite(key, field, rest, min, span, false, true, c, low, step);
            }
            else
            {
                writes[i++] = new AxisWrite(key, field, rest, min, span, !down, false, 0, 0, 0);
            }
        }
        return writes;
    }

    /// <summary>Optional button remapping table. Maps HMButton bit positions
    /// (index) to descriptor button indices (value). When set, BuildReport
    /// uses this to place semantic buttons at the correct descriptor positions
    /// for the profile's controller family. When null, identity mapping is
    /// assumed (bit N → descriptor button N).</summary>
    public int[]? ButtonMap { get; set; }

    /// <summary>Optional trigger-to-button derivation. When set, BuildReport
    /// automatically sets the specified descriptor buttons when the corresponding
    /// trigger axis is nonzero. Array of two: [LT_button_index, RT_button_index].
    /// DS4/DualSense hardware reports L2/R2 as both analog axis AND digital button;
    /// this field replicates that behavior so consumers see both.</summary>
    public int[]? TriggerButtons
    {
        get => _triggerButtons;
        // The frame plan keeps the two trigger keys only for a pass that
        // reads them.
        set { _triggerButtons = value; _plan = null; }
    }
    private int[]? _triggerButtons;

    // Semantic axis mapping (resolved after parsing)
    public InputField? LeftStickX { get; private set; }
    public InputField? LeftStickY { get; private set; }
    public InputField? RightStickX { get; private set; }
    public InputField? RightStickY { get; private set; }
    /// <summary>Third paired stick (v1.3.15, #124). Surfaced when a
    /// builder-emitted descriptor calls AddStick three times; the SDK's
    /// slot-pool allocator routes stick 3 onto Rx (0x33) + Ry (0x34) once
    /// X/Y and Z/Rz are claimed. Real-hardware profiles populate this via
    /// JSON layout when applicable.</summary>
    public InputField? ThirdStickX { get; private set; }
    /// <summary>Third paired stick Y axis. See <see cref="ThirdStickX"/>.</summary>
    public InputField? ThirdStickY { get; private set; }
    /// <summary>Fourth paired stick (v1.3.15, #124). Routes onto Slider
    /// (0x36) + Dial (0x37). joy.cpl labels them by HUT 1.5 Section 4.3
    /// names ("Slider" / "Dial"); consumer-side UIs may overlay a generic
    /// "Stick 4 X/Y" label and address the wire bytes via
    /// HMAxis.Slider / HMAxis.Dial.</summary>
    public InputField? FourthStickX { get; private set; }
    /// <summary>Fourth paired stick Y axis. See <see cref="FourthStickX"/>.</summary>
    public InputField? FourthStickY { get; private set; }
    public InputField? LeftTrigger { get; private set; }
    public InputField? RightTrigger { get; private set; }
    /// <summary>The field both triggers move, which DirectInput programs
    /// read: Z on every Xbox 360 profile that has one. Beside it the pads
    /// carry a field for each trigger, Vx and Vy, and the racing wheel's
    /// second descriptor carries none
    /// (<see cref="ShareTriggerField"/>).</summary>
    public InputField? CombinedTrigger { get; private set; }

    private static HMAxis FieldKey(InputField f) => (HMAxis)((f.UsagePage << 8) | f.Usage);

    // The axes of two triggers that share CombinedTrigger and have no field
    // of their own. None for every other builder.
    private HMAxis _sharedLeft = HMAxis.None, _sharedRight = HMAxis.None;

    /// <summary>The axis a program writes the left trigger to: its field's,
    /// or for two triggers on one field the one the profile's axisMap names,
    /// Z by default. None for a profile with no left trigger.</summary>
    internal HMAxis LeftTriggerAxis => LeftTrigger != null ? FieldKey(LeftTrigger) : _sharedLeft;

    /// <summary><see cref="LeftTriggerAxis"/> for the right trigger, whose
    /// default is Rz.</summary>
    internal HMAxis RightTriggerAxis => RightTrigger != null ? FieldKey(RightTrigger) : _sharedRight;
    public InputField? HatSwitch { get; private set; }
    public List<InputField> Buttons { get; } = new();

    /// <summary>Vendor-page 1-bit input fields that directly continue the
    /// button array on the wire (issue #48). The DualSense family declares
    /// 15 buttons and then a 13x1-bit vendor field (usage 0xFF00/0x21); the
    /// Edge's back paddles and Fn buttons live in that field's bits, NOT in
    /// declared buttons. A real Edge's extras are invisible to DirectInput
    /// and are read from the raw report by SDL, Steam Input, DS4Windows and
    /// dualsense-tester. <see cref="ButtonMap"/> values at or above
    /// <c>Buttons.Count</c> address this run (value N = bit N - Count), so a
    /// profile can place those buttons exactly where real firmware puts them
    /// without widening its descriptor away from the real device's shape.
    /// Only explicit map values reach it: identity mapping and out-of-range
    /// map indices never spill into vendor bits. Empty when the descriptor
    /// has no such contiguous run (DS4's 6-bit sequence counter and the Sony
    /// BT legacy 6-bit pad are single multi-bit fields and do not qualify).</summary>
    public List<InputField> VendorButtonBits { get; } = new();

    /// <summary>System Control / System Main Menu bit. On Xbox Series / Xbox
    /// One controllers the Guide (Xbox) button lives here, not in the regular
    /// gamepad button array. xinputhid parses this bit and exposes it via
    /// XInputGetStateEx (ordinal 100) as XINPUT_GAMEPAD_GUIDE. When this field
    /// is present, <see cref="BuildReport"/> routes <c>HMButton.Guide</c> to
    /// it; otherwise Guide falls back to the normal button-array path so
    /// profiles where Guide is a regular button (Xbox 360, Sony, etc.) still
    /// work via <see cref="ButtonMap"/>.</summary>
    public InputField? SystemMainMenu { get; private set; }

    /// <summary>The input report that carries the Guide button alone, for a
    /// descriptor that declares it outside the layout report: its report
    /// ID, its length with the ID, and the button's bit after the ID. An
    /// Xbox One S pad sends the Xbox button so over Bluetooth, as System
    /// Main Menu in report 2 (SDL_hidapi_xboxone.c,
    /// HIDAPI_DriverXboxOneBluetooth_HandleGuidePacket). Null when the
    /// layout report carries the button or the descriptor has none.</summary>
    public (byte ReportId, int FrameBytes, int BitOffset)? GuideReport { get; private set; }

    /// <summary>Every analog input field whose HID usage maps to a known
    /// <see cref="HMAxis"/>. Populated during ResolveSemantics from BOTH
    /// Generic Desktop (page 0x01) and Simulation Controls (page 0x02).
    /// Keyed by the encoded (page &lt;&lt; 8 | usage) pair so consumers can
    /// drive any descriptor-declared axis via
    /// <see cref="HMGamepadState.Axes"/> regardless of whether it
    /// also lands in a semantic slot. First field wins on duplicate
    /// usages: matches the <c>??=</c> behavior of the semantic
    /// classifier.</summary>
    public Dictionary<HMAxis, InputField> AxisFields { get; } = new();

    /// <param name="preferredReportId">The report the profile itself
    /// declares as its input report, or 0 to select by position. Only a
    /// report the descriptor actually carries an Input item for is
    /// honored, so a stale declaration falls back rather than naming a
    /// report that does not exist (issue #58).</param>
    public static HidReportBuilder Parse(byte[] descriptor, Dictionary<string, string>? axisMap = null,
                                         byte preferredReportId = 0) =>
        Parse(HidReportMap.Parse(descriptor), axisMap, preferredReportId);

    /// <summary>The same over a parse already made, the one a profile
    /// shares with its keyboard and mouse packer.</summary>
    internal static HidReportBuilder Parse(HidReportMap map, Dictionary<string, string>? axisMap = null,
                                           byte preferredReportId = 0)
    {
        var builder = new HidReportBuilder();
        builder._preferredReportId = preferredReportId;
        builder.ReadInputReports(map);
        builder.ResolveSemantics();
        if (axisMap != null)
        {
            builder.AxisMap = axisMap;
            builder.ApplyAxisMap(axisMap);
        }
        builder._plan = builder.CompilePlan();
        return builder;
    }

    /// <summary>v1.3.9: apply role-tagged Layout overrides on top of the
    /// classifier's resolved semantic slots. Profiles whose JSON authors a
    /// <c>layout</c> block deterministically map their axes into the
    /// classic 4-slot stick + 2-slot trigger framework based on the
    /// layout's role tags, so consumers reading <see cref="HMProfile.StickCount"/>
    /// / <see cref="HMProfile.TriggerCount"/> see the authored truth
    /// rather than the descriptor-shape heuristic.
    ///
    /// <para>Mapping rules per kind. Every kind but gamepad clears the
    /// slots the classifier filled and fills those it names:
    /// <list type="bullet">
    /// <item>gamepad: leave classifier output alone (already author-aligned)</item>
    /// <item>joystick / flight_stick: stick.x/y → LeftStick, throttle.axis → LeftTrigger,
    ///       rudder.axis → RightTrigger</item>
    /// <item>hotas: stick.x/y → LeftStick, throttle_primary.axis → LeftTrigger,
    ///       stick_rudder.axis → RightTrigger,
    ///       throttle_secondary[role=mini_stick_x|mini_stick_y] → ThirdStick</item>
    /// <item>wheel: wheel.axis → LeftStickX, pedal[role=clutch] → LeftStickY,
    ///       pedal[role=accelerator|throttle] → LeftTrigger,
    ///       pedal[role=brake] → RightTrigger</item>
    /// <item>pedals: pedal[role=accelerator|throttle] → LeftTrigger, or
    ///       pedal[role=rudder] on rudder pedals, pedal[role=brake] → RightTrigger</item>
    /// <item>handbrake / single_axis_accessory: axis → LeftTrigger</item>
    /// <item>arcade_stick / dance_pad / guitar / motion_wand / remote /
    ///       controller_adapter / shifter: none (these devices don't fit
    ///       the simple-slot framework)</item>
    /// </list></para>
    ///
    /// <para>Where the profile has an axisMap too, the names it gives
    /// outrank the order above: XInput reads the accelerator of the Xbox 360
    /// racing wheel as the right trigger, and its axisMap says so.</para>
    ///
    /// <para>Buttons are left untouched: descriptor's button array is the
    /// truth and ButtonMap remaps as before. Layout's button-role
    /// information is exposed via <see cref="HMProfile.AsGamepad"/> et al.
    /// without affecting the encoder.</para></summary>
    public void ApplyLayoutSemantics(HMLayout layout)
    {
        // A gamepad's layout names what the classifier and the axisMap
        // found already.
        if (layout is HMUnspecifiedLayout or HMGamepadLayout) return;

        InputField? FindByAxis(HMAxis axis) =>
            AxisFields.TryGetValue(axis, out var f) ? f : null;

        InputField? FindPedal(IReadOnlyList<HMPedal> pedals, params HMAxisRole[] roles)
        {
            foreach (var p in pedals)
                if (Array.IndexOf(roles, p.Role) >= 0)
                    return FindByAxis(p.Axis);
            return null;
        }

        InputField? FindSecondary(IReadOnlyList<HMRotaryEncoder> axes, HMAxisRole role)
        {
            foreach (var a in axes)
                if (a.Role == role) return FindByAxis(a.Axis);
            return null;
        }

        // Every other layout names all of its controls, so the classifier's
        // go, a third and a fourth stick among them.
        LeftStickX = null; LeftStickY = null;
        RightStickX = null; RightStickY = null;
        ThirdStickX = null; ThirdStickY = null;
        FourthStickX = null; FourthStickY = null;
        LeftTrigger = null; RightTrigger = null;
        CombinedTrigger = null;

        switch (layout)
        {
            case HMJoystickLayout j:
                LeftStickX  = FindByAxis(j.Stick.XAxis);
                LeftStickY  = FindByAxis(j.Stick.YAxis);
                LeftTrigger  = j.Throttle is { } jt ? FindByAxis(jt.Axis) : null;
                RightTrigger = j.Rudder   is { } jr ? FindByAxis(jr.Axis) : null;
                break;

            case HMFlightStickLayout f:
                LeftStickX  = FindByAxis(f.Stick.XAxis);
                LeftStickY  = FindByAxis(f.Stick.YAxis);
                LeftTrigger  = f.Throttle is { } ft ? FindByAxis(ft.Axis) : null;
                RightTrigger = f.Rudder   is { } fr ? FindByAxis(fr.Axis) : null;
                break;

            case HMHotasLayout h:
                LeftStickX  = FindByAxis(h.Stick.XAxis);
                LeftStickY  = FindByAxis(h.Stick.YAxis);
                ThirdStickX = FindSecondary(h.ThrottleSecondary, HMAxisRole.MiniStickX);
                ThirdStickY = FindSecondary(h.ThrottleSecondary, HMAxisRole.MiniStickY);
                LeftTrigger  = h.ThrottlePrimary is { } hp ? FindByAxis(hp.Axis) : null;
                RightTrigger = h.StickRudder    is { } hr ? FindByAxis(hr.Axis) : null;
                break;

            case HMWheelLayout w:
                LeftStickX  = FindByAxis(w.Wheel.Axis);
                LeftStickY  = FindPedal(w.Pedals, HMAxisRole.Clutch);
                LeftTrigger  = FindPedal(w.Pedals, HMAxisRole.Accelerator, HMAxisRole.Throttle);
                RightTrigger = FindPedal(w.Pedals, HMAxisRole.Brake);
                break;

            case HMPedalsLayout p:
                LeftTrigger  = FindPedal(p.Pedals, HMAxisRole.Accelerator, HMAxisRole.Throttle)
                               ?? FindPedal(p.Pedals, HMAxisRole.Rudder);
                RightTrigger = FindPedal(p.Pedals, HMAxisRole.Brake);
                break;

            case HMHandbrakeLayout hb:
                LeftTrigger  = FindByAxis(hb.Axis);
                break;

            case HMSingleAxisAccessoryLayout sa:
                LeftTrigger  = FindByAxis(sa.Axis);
                break;

            case HMArcadeStickLayout:
            case HMDancePadLayout:
            case HMGuitarLayout:
            case HMMotionWandLayout:
            case HMRemoteLayout:
            case HMShifterLayout:
            case HMControllerAdapterLayout:
                // None of these map onto the simple stick/trigger framework.
                // Consumers that need to drive them read AvailableAxes /
                // ExtraAxes / per-kind layout accessors directly.
                _plan = CompilePlan();
                return;
        }
        if (AxisMap != null) AssignAxisMap(AxisMap);
        // The trigger passes read the slots just set.
        _plan = CompilePlan();
    }

    /// <summary>Gives both triggers the one field the descriptor has for
    /// them, for a profile whose <c>triggerMode</c> is "combined". The Xbox
    /// 360 racing wheel's second descriptor is one: the accelerator and the
    /// brake share Z, as Windows' own driver has it. The field is a trigger
    /// already, by the layout or the classifier, and the axis of one of the
    /// two triggers, while the other's axis has no field. Every other
    /// descriptor keeps what it has.</summary>
    internal void ShareTriggerField()
    {
        if (CombinedTrigger != null || (LeftTrigger == null) == (RightTrigger == null)) return;
        var field = (LeftTrigger ?? RightTrigger)!;
        HMAxis lt = HMController.ResolveCanonicalAxis(AxisMap, "lefttrigger", HMAxis.Z);
        HMAxis rt = HMController.ResolveCanonicalAxis(AxisMap, "righttrigger", HMAxis.Rz);
        HMAxis own = FieldKey(field);
        if (own != lt && own != rt || AxisFields.ContainsKey(lt) == AxisFields.ContainsKey(rt)) return;
        CombinedTrigger = field;
        LeftTrigger = null; RightTrigger = null;
        _sharedLeft = lt; _sharedRight = rt;
        _plan = CompilePlan();
    }

    /// <summary>The names an axisMap value takes, in any case.</summary>
    static readonly string[] AxisMapNames = { "leftStickX", "leftStickY", "rightStickX", "rightStickY", "leftTrigger", "rightTrigger" };

    /// <summary>The axis an axisMap key names: a usage up to 0xFF is one of
    /// the Generic Desktop page's, "0x32" for Z, and a longer one carries
    /// its page, "0x02BB" for the Simulation page's Throttle, as
    /// <see cref="HMController.ResolveCanonicalAxis"/> reads it.</summary>
    private static ushort AxisOf(string key)
    {
        ushort usage = Convert.ToUInt16(key, 16);
        return usage <= 0xFF ? (ushort)(0x0100 | usage) : usage;
    }

    /// <summary>Override semantic axis assignments from an explicit map.
    /// Keys are hex usage codes (e.g. "0x32"), values are semantic names
    /// (leftStickX, leftStickY, rightStickX, rightStickY, leftTrigger,
    /// rightTrigger). Clears the affected slots before reassigning so
    /// there are no duplicates.</summary>
    void ApplyAxisMap(Dictionary<string, string> map)
    {
        // A profile's axisMap: each key a hex usage, named once, each value
        // one of the six names the assignment below reads, given to one
        // usage. An unknown name left its usage in no slot at all, two
        // spellings of one usage put it in two, and a name given twice left
        // the first usage in none.
        var keyOf = new Dictionary<ushort, string>();
        var keyOfName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var kvp in map)
        {
            if (kvp.Value == null)
                throw new ProfileDefectException(HMLayoutValidator.Member("$.axisMap", kvp.Key), "is null. Name the semantic the usage takes, or leave the key out.");
            ushort usage;
            try { usage = Convert.ToUInt16(kvp.Key, 16); }
            catch (Exception e) when (e is FormatException or OverflowException or ArgumentException)
            {
                throw new ProfileDefectException(HMLayoutValidator.Member("$.axisMap", kvp.Key), $"the key is not a 16-bit hex usage such as \"0x32\": {e.Message}");
            }
            ushort axis = AxisOf(kvp.Key);
            if (keyOf.TryGetValue(axis, out var first))
                throw new ProfileDefectException(HMLayoutValidator.Member("$.axisMap", kvp.Key), $"names usage 0x{usage:X2}, which the key \"{first}\" names too.");
            keyOf[axis] = kvp.Key;
            if (!Array.Exists(AxisMapNames, n => string.Equals(n, kvp.Value, StringComparison.OrdinalIgnoreCase)))
                throw new ProfileDefectException(HMLayoutValidator.Member("$.axisMap", kvp.Key),
                    $"\"{kvp.Value}\" is not one of {string.Join(", ", AxisMapNames)}.");
            if (keyOfName.TryGetValue(kvp.Value, out var named))
                throw new ProfileDefectException(HMLayoutValidator.Member("$.axisMap", kvp.Key),
                    $"names {kvp.Value}, which the key \"{named}\" gives its usage. A name takes one usage.");
            keyOfName[kvp.Value] = kvp.Key;
        }
        AssignAxisMap(map);
    }

    /// <summary><see cref="ApplyAxisMap"/>'s assignment, for a map it
    /// checked.</summary>
    void AssignAxisMap(Dictionary<string, string> map)
    {
        // Build a lookup from page and usage to InputField
        var fieldByUsage = new Dictionary<ushort, InputField>();
        foreach (var f in InputFields)
        {
            if (f.IsConstant || f.UsagePage is not (0x01 or 0x02)) continue;
            fieldByUsage.TryAdd((ushort)((f.UsagePage << 8) | f.Usage), f);
        }

        // v1.3.15 (#124): collect every InputField that the axisMap is about
        // to reassign, then scrub each of them out of ALL semantic slots
        // before any assignment runs. ResolveSemantics may have cascaded
        // those fields into ThirdStickX/Y / FourthStickX/Y (e.g. Sony BT Rx
        // at ReportCount==2 gets claimed as ThirdStickX before axisMap
        // overrides it to leftTrigger), and the prior clear-slot loop only
        // covered the 6 target-named slots: the cascade ghosts survived and
        // bloated Profile.Sticks.Count.
        var assignedFields = new HashSet<InputField>();
        foreach (var kvp in map)
        {
            if (fieldByUsage.TryGetValue(AxisOf(kvp.Key), out var f))
                assignedFields.Add(f);
        }
        if (LeftStickX  != null && assignedFields.Contains(LeftStickX))  LeftStickX  = null;
        if (LeftStickY  != null && assignedFields.Contains(LeftStickY))  LeftStickY  = null;
        if (RightStickX != null && assignedFields.Contains(RightStickX)) RightStickX = null;
        if (RightStickY != null && assignedFields.Contains(RightStickY)) RightStickY = null;
        if (ThirdStickX != null && assignedFields.Contains(ThirdStickX)) ThirdStickX = null;
        if (ThirdStickY != null && assignedFields.Contains(ThirdStickY)) ThirdStickY = null;
        if (FourthStickX != null && assignedFields.Contains(FourthStickX)) FourthStickX = null;
        if (FourthStickY != null && assignedFields.Contains(FourthStickY)) FourthStickY = null;
        if (LeftTrigger  != null && assignedFields.Contains(LeftTrigger))  LeftTrigger  = null;
        if (RightTrigger != null && assignedFields.Contains(RightTrigger)) RightTrigger = null;

        // Apply the overrides
        foreach (var kvp in map)
        {
            if (!fieldByUsage.TryGetValue(AxisOf(kvp.Key), out var field)) continue;
            switch (kvp.Value.ToLowerInvariant())
            {
                case "leftstickx":  LeftStickX = field; break;
                case "leftsticky":  LeftStickY = field; break;
                case "rightstickx": RightStickX = field; break;
                case "rightsticky": RightStickY = field; break;
                case "lefttrigger": LeftTrigger = field; break;
                case "righttrigger": RightTrigger = field; break;
            }
        }
    }

    void ReadInputReports(HidReportMap map)
    {
        // HidReportMap reads the items as HID 1.11 section 6.2.2 defines
        // them and hid-core.c applies them: Push and Pop save and restore
        // every global item, the report ID among them, a long item is
        // skipped whole, locals clear at every main item, End Collection
        // included, and a 4-byte usage keeps its own page. This builder
        // used to walk the items itself and missed Push and Pop, so a
        // descriptor using them (logitech-wingman-formula-gp) came out 3
        // bytes long where it declares 5, with Y read as six 1-bit fields.

        // Fields per input report, in declaration order. The parser
        // historically kept only the FIRST input report, which held for
        // every profile because their gamepad report came first. The real
        // Switch Pro BT descriptor (issue #37) declares its vendor-blob
        // inputs (0x21/0x30/0x31-0x33, page 0xFF01) BEFORE the parseable
        // gamepad report 0x3F, so collect every input report and select
        // afterward.
        var inputs = new List<(HidReportLayout Layout, List<InputField> Fields)>();
        foreach (var r in map.Reports)
        {
            if (r.Kind != HidReportKind.Input) continue;
            // Sized up front: the elements of every field, at most 65536.
            // A 4-byte Report Count can read negative or past that.
            long elements = 0;
            foreach (var f in r.Fields) elements += Math.Max(0, f.Count);
            var fields = new List<InputField>((int)Math.Min(elements, 1 << 16));
            foreach (var f in r.Fields)
            {
                // One InputField per element. Element i takes the field's
                // i-th usage, and elements past the last usage repeat it
                // (HID 1.11, 6.2.2.8). A field that names no usage, most
                // often padding, keeps the page in force. The usages are
                // walked range by range rather than looked up per element.
                var ranges = f.Usages;
                int range = 0;
                uint next = ranges.Length > 0 ? ranges[0].Min : 0;
                for (int c = 0; c < f.Count; c++)
                {
                    ushort page = f.UsagePage, usage = 0;
                    if (ranges.Length > 0)
                    {
                        uint u = next;
                        if (next < ranges[range].Max) next++;
                        else if (range + 1 < ranges.Length) next = ranges[++range].Min;
                        page = HidField.PageOf(u);
                        usage = HidField.IdOf(u);
                    }
                    fields.Add(new InputField(page, usage,
                        f.BitOffset + c * f.BitSize, f.BitSize,
                        f.LogicalMin, f.LogicalMax, f.Constant, f.Count, !f.Variable));
                }
            }
            inputs.Add((r, fields));
        }

        // Select the layout report: the first input report carrying a
        // non-constant field on a gamepad-parseable page (Generic
        // Desktop 0x01 for axes/hats, Simulation 0x02 for pedals,
        // Button 0x09). Identical to the old first-report rule for
        // every descriptor whose first input report is the gamepad
        // report; picks 0x3F on the Switch-family BT descriptors where
        // the vendor blobs come first. Falls back to the plain first
        // input report when no report qualifies (e.g. a vendor channel
        // plus a Consumer-page media-key report), preserving the old
        // rule exactly for descriptors with no gamepad report at all.
        int chosen = -1;
        // The profile's own declaration outranks position, but only for a
        // report the descriptor really declares Input items for.
        if (_preferredReportId != 0)
            chosen = inputs.FindIndex(r => r.Layout.ReportId == _preferredReportId);
        for (int r = 0; chosen < 0 && r < inputs.Count; r++)
        {
            foreach (var f in inputs[r].Fields)
            {
                if (!f.IsConstant &&
                    (f.UsagePage == 0x01 || f.UsagePage == 0x02 || f.UsagePage == 0x09))
                {
                    chosen = r;
                    break;
                }
            }
        }
        // The force feedback block's PID State is no input of the pad.
        if (chosen < 0) chosen = inputs.FindIndex(r => !GameInputMapping.IsForceFeedbackState(r.Layout));
        if (chosen >= 0)
        {
            InputReportId = inputs[chosen].Layout.ReportId;
            InputFields.AddRange(inputs[chosen].Fields);
            InputReportBitSize = inputs[chosen].Layout.Bits;
        }
        // A pad can send its Guide button in an input report of its own:
        // System Main Menu (0x01, 0x85) or AC Home (0x0C, 0x0223) as a
        // 1-bit field of another numbered report. The first such field
        // names the report, which the device sends when the button changes
        // (GuideReport).
        for (int r = 0; r < inputs.Count && GuideReport == null; r++)
        {
            if (r == chosen || inputs[r].Layout.ReportId == 0) continue;
            foreach (var f in inputs[r].Fields)
                if (!f.IsConstant && f.BitSize == 1
                    && ((f.UsagePage == 0x01 && f.Usage == 0x85) || (f.UsagePage == 0x0C && f.Usage == 0x0223)))
                {
                    GuideReport = (inputs[r].Layout.ReportId, inputs[r].Layout.FrameBytes, f.BitOffset);
                    break;
                }
        }
        var reports = new (byte Id, int ByteSize)[inputs.Count];
        for (int r = 0; r < reports.Length; r++)
            reports[r] = (inputs[r].Layout.ReportId, inputs[r].Layout.FrameBytes);
        InputReports = reports;
    }

    void ResolveSemantics()
    {
        // Pre-scan for two right-stick patterns that fall outside the default
        // "Rx/Ry = right stick, Z/Rz = triggers" Xbox 360 wire convention:
        //
        //   (a) fourAxisDInput: no Rx/Ry at all, Z+Rz both present (WebKit/
        //       Chromium's "standard gamepad", Logitech F310 DInput mode).
        //       Z/Rz are the right stick.
        //   (b) zRzAreSticksByCount: Z or Rz declared with Report Count >= 2,
        //       i.e. paired-axis stick shape rather than single-axis trigger
        //       shape. The Rx/Ry-as-triggers convention HidDescriptorBuilder
        //       emits since v1.3.14 (issue #27: pre-2005 DInput games like
        //       Jedi Outcast / Serious Sam TFE bind right-stick from
        //       DIJOYSTATE.lZ/lRz and miss Rx/Ry-only virtuals).
        //
        // Z OR Rz alone (no pair, no wide count) means a single trigger axis,
        // not half a stick. See issues #5, #22, #27.
        bool hasRxOrRy = false;
        bool hasZ = false;
        bool hasRz = false;
        bool zRzAreSticksByCount = false;
        foreach (var f in InputFields)
        {
            if (f.IsConstant || f.UsagePage != 0x01) continue;
            if (f.Usage == 0x33 || f.Usage == 0x34) hasRxOrRy = true;
            else if (f.Usage == 0x32) { hasZ = true; if (f.ReportCount >= 2) zRzAreSticksByCount = true; }
            else if (f.Usage == 0x35) { hasRz = true; if (f.ReportCount >= 2) zRzAreSticksByCount = true; }
        }
        bool fourAxisDInput = !hasRxOrRy && hasZ && hasRz;
        bool zRzAreSticks = fourAxisDInput || zRzAreSticksByCount;

        // A Generic Desktop field declared with Report Count == 1 and unsigned
        // range starting at 0 is unambiguously a trigger (matches what
        // HidDescriptorBuilder.AddTrigger emits). This wins over the
        // right-stick fallback so a (1 stick, 1 trigger) or (2 sticks, 1
        // trigger) Custom layout doesn't get its lone trigger silently
        // claimed as right-stick X. See issue #22.
        static bool LooksLikeTrigger(InputField f) =>
            f.ReportCount == 1 && f.LogicalMin == 0;

        // Cascade claim helpers (v1.3.15, #124). Stick-shaped axes flow
        // RightStickX → ThirdStickX → FourthStickX in field-encounter order;
        // trigger-shaped axes flow LeftTrigger → RightTrigger. The builder's
        // slot-pool allocator emits sticks 1-4 onto X+Y / Z+Rz / Rx+Ry /
        // Slider+Dial, and these cascades land each declared pair into the
        // next free semantic slot regardless of which Usage code it sits on.
        void ClaimRightStickX(InputField f)
        {
            if (RightStickX == null) RightStickX = f;
            else if (ThirdStickX == null) ThirdStickX = f;
            else if (FourthStickX == null) FourthStickX = f;
        }
        void ClaimRightStickY(InputField f)
        {
            if (RightStickY == null) RightStickY = f;
            else if (ThirdStickY == null) ThirdStickY = f;
            else if (FourthStickY == null) FourthStickY = f;
        }
        // Trigger-claim with preference: case 0x32/0x33/0x36 (Z, Rx, Slider)
        // prefer LeftTrigger; case 0x34/0x35/0x37 (Ry, Rz, Dial) prefer
        // RightTrigger. Cascade to the other slot when the preferred one is
        // already taken. Preserves the v1.3.14 (LT=Rx, RT=Ry) layout for the
        // 2-stick + 2-trigger common case while letting Slider/Dial cascade
        // naturally for 3-stick + 2-trigger configs (#124).
        void ClaimLeftTrigger(InputField f)
        {
            if (LeftTrigger == null) LeftTrigger = f;
            else if (RightTrigger == null) RightTrigger = f;
        }
        void ClaimRightTrigger(InputField f)
        {
            if (RightTrigger == null) RightTrigger = f;
            else if (LeftTrigger == null) LeftTrigger = f;
        }

        // An X or a Y that the next field names again holds still. A pad
        // whose report is X, X, X, X, Y, as the Sega Mega Drive Mini's is,
        // moves the last X: SDL_GameControllerDB maps left and right to a3
        // and up and down to a4 on every such pad.
        bool HoldsStill(int i) =>
            InputFields[i] is { UsagePage: 0x01, Usage: 0x30 or 0x31 } f && i + 1 < InputFields.Count
            && InputFields[i + 1] is { UsagePage: 0x01, IsConstant: false } next && next.Usage == f.Usage;

        // Map HID usages to semantic gamepad axes/buttons
        // This works for any standard gamepad descriptor
        for (int i = 0; i < InputFields.Count; i++)
        {
            var f = InputFields[i];
            if (f.IsConstant || HoldsStill(i)) continue;

            // Catalog every recognized ANALOG usage by HMAxis. Skip Hat
            // Switch (0x39): Hat is its own input shape with the
            // descriptor's HatSwitch field handling, not part of the
            // analog-axis encoder pass. HMAxis.Hat exists for layout
            // references (HMHatBinding.Axis) but doesn't get registered
            // into AxisFields. An element of an array field holds the number
            // of a usage and is no axis: the GameCube adapter declares its
            // whole report as such an array on page 0x05.
            if (f.UsagePage is 0x01 or 0x02 or 0x05 && !f.IsArray
                && !(f.UsagePage == 0x01 && f.Usage == 0x39))
            {
                var key = (HMAxis)((f.UsagePage << 8) | f.Usage);
                if (Enum.IsDefined(typeof(HMAxis), key) && !AxisFields.ContainsKey(key))
                    AxisFields[key] = f;
            }

            if (f.UsagePage == 0x01) // Generic Desktop
            {
                switch (f.Usage)
                {
                    case 0x30: LeftStickX ??= f; break;    // X
                    case 0x31: LeftStickY ??= f; break;    // Y
                    case 0x32:                               // Z
                        if (LooksLikeTrigger(f))
                            ClaimLeftTrigger(f);
                        else if (zRzAreSticks)
                            ClaimRightStickX(f);
                        else
                            ClaimLeftTrigger(f);
                        break;
                    case 0x33:                               // Rx
                        if (LooksLikeTrigger(f))
                            ClaimLeftTrigger(f);
                        else
                            ClaimRightStickX(f);
                        break;
                    case 0x34:                               // Ry
                        if (LooksLikeTrigger(f))
                            ClaimRightTrigger(f);
                        else
                            ClaimRightStickY(f);
                        break;
                    case 0x35:                               // Rz
                        if (LooksLikeTrigger(f))
                            ClaimRightTrigger(f);
                        else if (zRzAreSticks)
                            ClaimRightStickY(f);
                        else
                            ClaimRightTrigger(f);
                        break;
                    case 0x36:                               // Slider: also stick 4 X under v1.3.15 pool
                        if (LooksLikeTrigger(f))
                            ClaimLeftTrigger(f);
                        else
                            ClaimRightStickX(f);
                        break;
                    case 0x37:                               // Dial: also stick 4 Y under v1.3.15 pool
                        if (LooksLikeTrigger(f))
                            ClaimRightTrigger(f);
                        else
                            ClaimRightStickY(f);
                        break;
                    case 0x39: HatSwitch ??= f; break;     // Hat Switch
                    case 0x85: SystemMainMenu ??= f; break; // System Main Menu (Xbox Guide)
                    case 0x40:                               // Vx: hidden separate LT for WGI
                        CombinedTrigger ??= LeftTrigger;     // Save Z as combined before override
                        LeftTrigger = f; break;
                    case 0x41:                               // Vy: hidden separate RT for WGI
                        RightTrigger = f; break;
                }
            }
            else if (f.UsagePage == 0x02) // Simulation
            {
                switch (f.Usage)
                {
                    case 0xC4: RightTrigger ??= f; break;  // Accelerator
                    case 0xC5: LeftTrigger ??= f; break;    // Brake
                    case 0xBB: LeftTrigger ??= f; break;    // Throttle
                    case 0xBA: RightTrigger ??= f; break;   // Rudder
                }
            }
            else if (f.UsagePage == 0x09) // Button
            {
                Buttons.Add(f);
            }
            else if (f.UsagePage == 0x0C) // Consumer
            {
                Buttons.Add(f); // Consumer buttons (e.g., Share/Record)
            }
        }

        // Collect the vendor 1-bit run that continues the button array
        // (issue #48). Strictly contiguous from the last declared button:
        // each qualifying bit extends the run by one, anything else ends
        // it. InputFields is in declaration order, so a single ordered
        // pass suffices.
        if (Buttons.Count > 0)
        {
            int runEnd = Buttons[^1].BitOffset + Buttons[^1].BitSize;
            foreach (var f in InputFields)
            {
                if (f.UsagePage < 0xFF00 || f.IsConstant || f.BitSize != 1)
                    continue;
                if (f.BitOffset != runEnd) continue;
                VendorButtonBits.Add(f);
                runEnd += 1;
            }
        }

        OrderButtonsByUsage(Buttons);
    }

    /// <summary>Button index n is the Button-page button with the n-th
    /// lowest usage, then the other pages' buttons in the order the
    /// descriptor declares them. A profile's layout numbers a device's
    /// buttons by usage, and a reader that tests report bits finds each
    /// button where the device sends it, so a descriptor that declares
    /// its usages out of order (the Stadia controller declares 0x12 first)
    /// still gets HMButton bit n on button n. A descriptor that declares its
    /// buttons in usage order keeps its order. Runs once per parse.</summary>
    private static void OrderButtonsByUsage(List<InputField> buttons)
    {
        bool ordered = true;
        int lastUsage = -1;
        bool otherSeen = false;
        foreach (var f in buttons)
        {
            if (f.UsagePage != 0x09) { otherSeen = true; continue; }
            if (otherSeen || f.Usage < lastUsage) { ordered = false; break; }
            lastUsage = f.Usage;
        }
        if (ordered) return;
        var page = new List<InputField>(buttons.Count);
        var others = new List<InputField>();
        foreach (var f in buttons)
            (f.UsagePage == 0x09 ? page : others).Add(f);
        // List.Sort is not stable: the declaration index breaks ties, so
        // two fields on one usage keep their declared order.
        var index = new Dictionary<InputField, int>(ReferenceEqualityComparer.Instance);
        for (int i = 0; i < page.Count; i++) index[page[i]] = i;
        page.Sort((a, b) => a.Usage != b.Usage ? a.Usage.CompareTo(b.Usage) : index[a].CompareTo(index[b]));
        buttons.Clear();
        buttons.AddRange(page);
        buttons.AddRange(others);
    }

    /// <summary>v1.3.9: single-source axis-dict encoder. Caller writes
    /// state.Axes keyed by HID usage; the encoder iterates every declared
    /// analog input field in the descriptor, reads the dict, and writes
    /// the report. Axes the consumer doesn't write default to centered
    /// (sticks and signed axes) or released (other unsigned axes)
    /// automatically.
    /// All values are <c>[0.0..1.0]</c> normalized.</summary>
    /// <summary>v1.3.9: convenience: build an axes dict from the canonical
    /// 6-slot convention (leftStickX/Y, rightStickX/Y, leftTrigger,
    /// rightTrigger) using the classifier-resolved semantic slots
    /// (<see cref="LeftStickX"/>, etc.) as keys. Mainly for tests and one-shot
    /// frame submissions; production hot paths should pre-populate the dict
    /// once and update entries by HMAxis directly.</summary>
    public Dictionary<HMAxis, float> StandardAxes(
        double leftX = 0.5, double leftY = 0.5,
        double rightX = 0.5, double rightY = 0.5,
        double leftTrigger = 0.0, double rightTrigger = 0.0)
    {
        var d = new Dictionary<HMAxis, float>();
        if (LeftStickX  != null) d[FieldKey(LeftStickX)]  = (float)leftX;
        if (LeftStickY  != null) d[FieldKey(LeftStickY)]  = (float)leftY;
        if (RightStickX != null) d[FieldKey(RightStickX)] = (float)rightX;
        if (RightStickY != null) d[FieldKey(RightStickY)] = (float)rightY;
        // A trigger value never lands on a field a stick holds, so a
        // descriptor whose trigger slot resolves to a stick's axis keeps
        // the stick.
        if (LeftTriggerAxis != HMAxis.None) d.TryAdd(LeftTriggerAxis, (float)leftTrigger);
        if (RightTriggerAxis != HMAxis.None) d.TryAdd(RightTriggerAxis, (float)rightTrigger);
        return d;
    }

    public byte[] BuildReport(
        IReadOnlyDictionary<HMAxis, float>? axes = null,
        int hatValue = 0,
        uint buttonMask = 0,
        float? hatDegrees = null,
        int? hatHundredths = null,
        ushort? hatRaw = null,
        ulong highButtons = 0)
    {
        byte[] report = new byte[InputReportByteSize];
        BuildReportInto(report, axes, hatValue, buttonMask, hatDegrees, hatHundredths, hatRaw, highButtons);
        return report;
    }

    /// <summary>v1.3.9: buffer-reuse encoder. Caller supplies a byte[]
    /// of length <see cref="InputReportByteSize"/>; we zero it and pack
    /// the report into it. Avoids the per-frame byte[] alloc on the
    /// SubmitState hot path.
    ///
    /// <para>The encoder iterates every analog input field declared in
    /// the descriptor and reads its value from <paramref name="axes"/>:
    /// sticks (<see cref="SetStickAxes"/>) and signed axes default to 0.5
    /// (centered) when not in the dict, and other unsigned axes to 0.0
    /// (released). Combined-Z trigger
    /// synthesis, hat priority chain (HatDegrees &gt; HatHundredths &gt;
    /// HatRaw &gt; Hat), trigger-to-button derivation, Guide routing, and
    /// button packing all run as before: only the axis-write path
    /// changed from named slots to dict-driven.</para>
    ///
    /// <para>A field the combined pass writes over is not written before
    /// it (the frame plan).</para></summary>
    public void BuildReportInto(byte[] report,
        IReadOnlyDictionary<HMAxis, float>? axes,
        int hatValue = 0,
        uint buttonMask = 0,
        float? hatDegrees = null,
        int? hatHundredths = null,
        ushort? hatRaw = null,
        ulong highButtons = 0)
        => BuildReportInto(report, axes, Span<float>.Empty, hatValue, buttonMask, hatDegrees, hatHundredths, hatRaw, highButtons);

    /// <summary><see cref="BuildReportInto(byte[], IReadOnlyDictionary{HMAxis, float}?, int, uint, float?, int?, ushort?, ulong)"/>
    /// that looks each key up once a frame: a key a trigger pass reads is
    /// kept in <paramref name="kept"/> by the per-axis write that looks it
    /// up, when <paramref name="kept"/> holds its index. The caller owns
    /// the buffer, one per controller, whose frames its submit lock
    /// serializes, so the frame needs no stack buffer.</summary>
    internal void BuildReportInto(byte[] report, IReadOnlyDictionary<HMAxis, float>? axes, Span<float> kept,
        int hatValue, uint buttonMask, float? hatDegrees, int? hatHundredths, ushort? hatRaw, ulong highButtons = 0)
    {
        if (report == null) throw new ArgumentNullException(nameof(report));
        if (report.Length < InputReportByteSize)
            throw new ArgumentException(
                $"BuildReportInto: caller buffer is {report.Length} bytes, "
              + $"need {InputReportByteSize}.", nameof(report));

        // A builder made other than by Parse compiles its plan here, once.
        var plan = _plan ??= CompilePlan();
        if (plan.Start is { } start)
            start.CopyTo(report, 0);
        else
        {
            Array.Clear(report, 0, InputReportByteSize);
            if (InputReportId != 0)
                report[0] = InputReportId;
        }

        int idOffset = InputReportId != 0 ? 8 : 0; // Bit offset for Report ID byte

        // Decision (a) of the data-driven design: nearest, ties to even, in
        // double (WireArith). Until v2.0.0 this truncated, which sent a
        // value a consumer normalized from a raw count one count low.
        void WriteField(InputField? field, double normalized)
        {
            if (field == null) return;
            WriteBits(report, field.BitOffset + idOffset, field.BitSize,
                      WireArith.Linear(normalized, field.LogicalMin, field.LogicalMax, invert: false, rest: 0));
        }

        // Per-axis pass: write every declared analog input from the dict.
        // An axis the dict leaves out, or gives NaN, rests at 0.5 when it is
        // a stick or a signed field, and at 0.0 otherwise (CompileAxisWrites).
        // Until v2.0.0 an unsigned stick left out rested at 0, full left or
        // up. A NaN writes the field's rest, what an unwritten one takes. A
        // write marked Keep keeps its lookup for the trigger passes below,
        // its value in kept and its bit in found, when kept holds its index.
        // kept[i] is read only where found has bit i, set after kept[i] is
        // written.
        ulong found = 0;
        var axisWrites = plan.Writes;
        for (int i = 0; i < axisWrites.Length; i++)
        {
            ref readonly var w = ref axisWrites[i];
            // v is a value in [0, 1], a NaN at the field's rest, so each
            // field takes WireArith's form for such an input, Linear's or
            // Centered's value on it.
            double v = w.Rest;
            if (axes != null && axes.TryGetValue(w.Key, out var f))
            {
                v = WireArith.Normalized(f, w.Rest);
                if (w.Keep && (uint)i < (uint)kept.Length)
                {
                    kept[i] = f;
                    found |= 1UL << i;
                }
            }
            if (w.Skip) continue;
            int raw = w.IsPlain ? unchecked(w.Min + WireArith.Unit(v, w.Span))
                : w.IsCentered ? WireArith.CenteredUnit(v, w.Center, w.SlopeLow, w.SlopeStep)
                : unchecked(w.Min + WireArith.Unit(1.0 - v, w.Span));
            WriteBits(report, w.Field.BitOffset + idOffset, w.Field.BitSize, raw);
        }

        // The vendor's own copies of an axis: a wheel's separate pedal bytes
        // beside the one axis both share, or its 16-bit values in a report
        // laid out as a gamepad's.
        foreach (ref readonly var w in plan.VendorWrites.AsSpan())
        {
            double v = axes != null && axes.TryGetValue(w.Key, out var f) ? WireArith.Normalized(f, w.Rest) : w.Rest;
            int raw = w.IsCentered ? WireArith.CenteredUnit(v, w.Center, w.SlopeLow, w.SlopeStep)
                : w.Low + WireArith.Unit(w.IsDown ? 1.0 - v : v, w.Span);
            report[w.Byte] = (byte)raw;
            if (w.IsWide) report[w.Byte + 1] = (byte)(raw >> 8);
        }

        // The field both triggers move (Z on the Xbox 360 profiles), which
        // DirectInput programs read, and beside it each trigger's own field
        // where the descriptor has one, the Vx and Vy that WGI reads. The
        // two values come from the axes a program writes triggers to, the
        // axisMap's or Z and Rz (PadForge#130: reading Vx and Vy first left
        // both triggers at the value a program fills every axis with).
        if (plan.Combined != null)
        {
            // A trigger the program wrote to its own field's axis instead,
            // as StandardAxes does, is read there.
            double lt = TryRead(plan.CanonLt, kept, found, axes, out var cl) ? WireArith.Normalized(cl, 0.0)
                      : TryRead(plan.FieldLt, kept, found, axes, out var fl) ? WireArith.Normalized(fl, 0.0) : 0.0;
            double rt = TryRead(plan.CanonRt, kept, found, axes, out var cr) ? WireArith.Normalized(cr, 0.0)
                      : TryRead(plan.FieldRt, kept, found, axes, out var fr) ? WireArith.Normalized(fr, 0.0) : 0.0;
            // From the two XInput triggers, as Windows' driver makes it.
            int steps = WireArith.Unit(lt, 255) - WireArith.Unit(rt, 255);
            if (plan.RightMovesUp) steps = -steps;
            WriteBits(report, plan.Combined.BitOffset + idOffset, plan.Combined.BitSize,
                      WireArith.Shared(steps, plan.Combined.LogicalMin, plan.Combined.LogicalMax));
            WriteField(plan.LeftField,  lt);
            WriteField(plan.RightField, rt);
        }

        if (HatSwitch != null)
        {
            // Priority chain: hatDegrees > hatHundredths > hatRaw > hatValue > null.
            // First non-null wins; remaining inputs ignored for this frame.
            int range = HatSwitch.LogicalMax - HatSwitch.LogicalMin + 1;
            int hatRawWritten;
            if (hatDegrees.HasValue)
            {
                hatRawWritten = HatSwitch.LogicalMin + NearestPosition(hatDegrees.Value, range);
            }
            else if (hatHundredths.HasValue)
            {
                hatRawWritten = HatSwitch.LogicalMin + NearestPosition(hatHundredths.Value / 100.0, range);
            }
            else if (hatRaw.HasValue)
            {
                // Bit-exact: clamp into descriptor's range silently.
                hatRawWritten = Math.Clamp((int)hatRaw.Value,
                                           HatSwitch.LogicalMin,
                                           HatSwitch.LogicalMax);
            }
            else if (hatValue == 0)
            {
                // Neutral: write null state (value outside logical range).
                // LogMin=1,Max=8: null=0. LogMin=0,Max=7: null=Max+1.
                hatRawWritten = HatSwitch.LogicalMin == 0
                    ? HatSwitch.LogicalMax + 1
                    : 0;
            }
            else
            {
                // Octant 1-8 (N,NE,E,SE,S,SW,W,NW). Scale into the
                // descriptor's range so high-res hats place octants at
                // the matching 45° positions instead of crowding into
                // the first 8 indices. For range=8 this collapses to
                // (hatValue-1): backwards-compatible with the legacy
                // 8-position behavior. For range=16: NE → idx 2,
                // E → idx 4, SE → idx 6, etc. Truncating int division
                // matches the descriptor's quantization.
                int octantIdx = (hatValue - 1) * range / 8;
                hatRawWritten = HatSwitch.LogicalMin + octantIdx;
            }
            WriteBits(report, HatSwitch.BitOffset + idOffset, HatSwitch.BitSize, hatRawWritten);
        }

        // Trigger-to-button derivation: DS4/DualSense hardware reports L2/R2
        // as both analog axes AND digital buttons (buttons 7/8 in the DS4
        // descriptor). When TriggerButtons is set, any nonzero trigger value
        // automatically engages the corresponding descriptor button.
        // The plan has the two fields' keys when both trigger slots are set.
        if (TriggerButtons != null && TriggerButtons.Length >= 2 && plan.HasFieldKeys)
        {
            double lt = TryRead(plan.FieldLt, kept, found, axes, out var tl) ? WireArith.Normalized(tl, 0.0) : 0.0;
            double rt = TryRead(plan.FieldRt, kept, found, axes, out var tr) ? WireArith.Normalized(tr, 0.0) : 0.0;
            if (lt > 0.0 && TriggerButtons[0] >= 0 && TriggerButtons[0] < Buttons.Count)
                WriteBits(report, Buttons[TriggerButtons[0]].BitOffset + idOffset,
                          Buttons[TriggerButtons[0]].BitSize, 1);
            if (rt > 0.0 && TriggerButtons[1] >= 0 && TriggerButtons[1] < Buttons.Count)
                WriteBits(report, Buttons[TriggerButtons[1]].BitOffset + idOffset,
                          Buttons[TriggerButtons[1]].BitSize, 1);
        }

        // Guide (bit 10) routing: on descriptors where the Xbox Guide button
        // lives in the System Control collection (Xbox Series / Xbox One BT
        // family), write the dedicated System Main Menu 1-bit field. The
        // regular button-array path below will skip bit 10 in that case so
        // we don't double-write. On descriptors where Guide is a regular
        // button (Xbox 360, PS4/PS5 PS Home button via buttonMap), the
        // regular path handles it.
        const int GUIDE_BIT = 10;
        bool guideRoutedToSysMenu = false;
        if (SystemMainMenu != null && ((buttonMask >> GUIDE_BIT) & 1) != 0)
        {
            WriteBits(report, SystemMainMenu.BitOffset + idOffset,
                      SystemMainMenu.BitSize, 1);
            guideRoutedToSysMenu = true;
        }

        // Button packing with optional remapping. When ButtonMap is set,
        // HMButton bit positions are translated to descriptor button indices
        // so that semantic names (A, B, LB, Start, etc.) land at the correct
        // positions for the profile's controller family.
        // T31-2: bit-pop instead of full 32-bit scan. With BitOperations
        // we extract the lowest set bit, process, clear it, and loop only
        // while bits remain. For a typical state with 0–4 buttons held,
        // this is 0–4 iterations vs the full 32. Saves ~28 branches per
        // frame at default state. No-op cost when no buttons held.
        uint mask = buttonMask;
        if (guideRoutedToSysMenu) mask &= ~(1u << GUIDE_BIT);
        while (mask != 0)
        {
            int b = System.Numerics.BitOperations.TrailingZeroCount(mask);
            mask &= mask - 1;  // clear lowest set bit
            Press(b);
        }
        for (; highButtons != 0; highButtons &= highButtons - 1)
            Press(32 + System.Numerics.BitOperations.TrailingZeroCount(highButtons));

        void Press(int b)
        {
            // A -1 map entry is the explicit "this profile does not carry
            // this button" sentinel (issue #48): it fails both range checks
            // below and the bit is dropped. Sony maps use it for Share and,
            // on non-Edge pads, the paddles, so those HMButton bits no
            // longer alias onto PS / Touchpad / Mute by identity fallback.
            bool mapped = ButtonMap is { } map && b < map.Length;
            int descBtn = mapped ? ButtonMap![b] : b;
            if ((uint)descBtn < (uint)Buttons.Count)
                WriteBits(report, Buttons[descBtn].BitOffset + idOffset,
                          Buttons[descBtn].BitSize, 1);
            else if (mapped && (uint)(descBtn - Buttons.Count) < (uint)VendorButtonBits.Count)
            {
                // Explicit map values past the declared buttons address the
                // contiguous vendor-bit run (DualSense Edge paddles / Fn,
                // see VendorButtonBits). Identity-mapped bits never land
                // here: only a profile that opts in via buttonMap can write
                // vendor bits.
                var vb = VendorButtonBits[descBtn - Buttons.Count];
                WriteBits(report, vb.BitOffset + idOffset, vb.BitSize, 1);
            }
        }

    }

    /// <summary>The state a raw frame holds, read back from the fields
    /// <see cref="BuildReportInto(byte[], IReadOnlyDictionary{HMAxis, float}?, int, uint, float?, int?, ushort?, ulong)"/>
    /// writes: the axes into <paramref name="axes"/>, which the caller owns,
    /// the hat, and the first 32 buttons. Two triggers with no field of
    /// their own come out of the one they share as the one pulled further,
    /// which is all that field tells. <paramref name="frame"/> has no report
    /// ID, and a bit past its end is 0.</summary>
    internal HMGamepadState ReadState(ReadOnlySpan<byte> frame, Dictionary<HMAxis, float> axes)
    {
        axes.Clear();
        var plan = _plan ??= CompilePlan();
        foreach (ref readonly var w in plan.Writes.AsSpan()) axes[w.Key] = (float)ValueOf(ReadBits(frame, w.Field), in w);
        if (plan.Combined is { } shared)
        {
            double lt, rt;
            if (plan.LeftField != null && plan.RightField != null)
            {
                lt = UnitOf(frame, plan.LeftField);
                rt = UnitOf(frame, plan.RightField);
            }
            else
            {
                // WireArith.Shared, backwards.
                double size = (long)shared.LogicalMax - shared.LogicalMin + 1;
                double steps = Math.Round(((long)ReadBits(frame, shared) - shared.LogicalMin) * 512.0 / size) - 256;
                if (plan.RightMovesUp) steps = -steps;
                lt = Math.Clamp(steps, 0, 255) / 255;
                rt = Math.Clamp(-steps, 0, 255) / 255;
            }
            axes[plan.CanonLt.Key] = (float)lt;
            axes[plan.CanonRt.Key] = (float)rt;
        }

        uint buttons = 0;
        for (int b = 0; b < 32; b++)
        {
            bool mapped = ButtonMap is { } map && b < map.Length;
            int at = mapped ? ButtonMap![b] : b;
            var field = 1u << b == (uint)HMButton.Guide && SystemMainMenu != null ? SystemMainMenu
                      : (uint)at < (uint)Buttons.Count ? Buttons[at]
                      : mapped && (uint)(at - Buttons.Count) < (uint)VendorButtonBits.Count ? VendorButtonBits[at - Buttons.Count] : null;
            if (field != null && ReadBits(frame, field) != 0) buttons |= 1u << b;
        }

        var hat = HMHat.None;
        if (HatSwitch is { } h && ReadBits(frame, h) is int position && position >= h.LogicalMin && position <= h.LogicalMax)
            hat = (HMHat)((position - h.LogicalMin) * 8 / (h.LogicalMax - h.LogicalMin + 1) + 1);
        return new HMGamepadState { Axes = axes, Buttons = (HMButton)buttons, Hat = hat };
    }

    /// <summary>The value the per-axis pass writes as <paramref name="raw"/>.
    /// The step 0.5 rounds to reads as exactly 0.5, a stick at rest: a range
    /// with an even number of steps has none in its middle.</summary>
    private static double ValueOf(int raw, in AxisWrite w)
    {
        if (w.IsCentered)
        {
            // WireArith.CenteredUnit, backwards: one slope below 0.5 and one
            // above it, both negative on an axis that counts down.
            double off = (long)raw - w.Center, high = w.SlopeLow + w.SlopeStep;
            double t = w.SlopeLow != 0 ? off / w.SlopeLow : 0;
            if (t >= 0) t = high != 0 ? Math.Max(off / high, 0) : 0;
            return Math.Clamp(t + 0.5, 0, 1);
        }
        if (!(w.Span > 0)) return w.Rest;
        if (raw == unchecked(w.Min + WireArith.Unit(0.5, w.Span))) return 0.5;
        double v = Math.Clamp(((long)raw - w.Min) / w.Span, 0, 1);
        return w.IsPlain ? v : 1 - v;
    }

    private static double UnitOf(ReadOnlySpan<byte> frame, InputField f)
    {
        double span = (long)f.LogicalMax - f.LogicalMin;
        return span <= 0 ? 0 : Math.Clamp(((long)ReadBits(frame, f) - f.LogicalMin) / span, 0, 1);
    }

    private static int ReadBits(ReadOnlySpan<byte> frame, InputField f)
    {
        int at = f.BitOffset >> 3, shift = f.BitOffset & 7, size = Math.Min(f.BitSize, 32);
        ulong bytes = 0;
        for (int i = 0; i < shift + size + 7 >> 3 && at + i < frame.Length; i++) bytes |= (ulong)frame[at + i] << 8 * i;
        long v = (long)(bytes >> shift & (1UL << size) - 1);
        if (f.LogicalMin < 0 && (v >> size - 1 & 1) != 0) v -= 1L << size;
        return (int)v;
    }

    /// <summary>The frame's lookup of <paramref name="k"/>: the value its
    /// write kept, when the plan keeps it, or the dictionary's. The same
    /// answer as a lookup of the key, since the write looked it up in this
    /// frame, and a lookup has no side effect.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    private static bool TryRead(in TriggerKey k, ReadOnlySpan<float> kept, ulong found,
                                IReadOnlyDictionary<HMAxis, float>? axes, out float v)
    {
        // An index past kept, -1 among them, was not kept this frame.
        if ((uint)k.Index < (uint)kept.Length)
        {
            bool has = ((found >> k.Index) & 1) != 0;
            v = has ? kept[k.Index] : 0f;
            return has;
        }
        if (axes != null) return axes.TryGetValue(k.Key, out v);
        v = 0f;
        return false;
    }

    /// <summary>The position of a hat with <paramref name="positions"/>
    /// positions nearest to an angle in degrees clockwise from north, counted
    /// from 0. Halfway between two it is the even one, the one
    /// <see cref="VendorBlobCodec.ResolveDpad"/> takes of eight.</summary>
    static int NearestPosition(double degrees, int positions)
    {
        double a = ((degrees % 360.0) + 360.0) % 360.0;
        // An angle just below 360 rounds up to the position past the last,
        // which is the first.
        return (int)Math.Round(a / 360.0 * positions) % positions;
    }

    static void WriteBits(byte[] buffer, int bitOffset, int bitSize, int value)
    {
        // T27-2: fast path for byte-aligned, byte-multiple fields. The vast
        // majority of HID descriptor fields fit this case: 8-bit triggers/
        // hat (single byte), 16-bit sticks (two bytes), 32-bit composite
        // axes (four bytes). Bit-by-bit fallback is only needed for
        // odd-sized button bitmaps, mid-byte alignment etc. Writing whole
        // bytes drops per-field cost from ~16-32 ops to ~2-4 ops on the
        // common case: the dominant gain in SubmitState's hot path on
        // descriptor-heavy profiles like DualSense.
        if ((bitOffset & 7) == 0 && (bitSize & 7) == 0)
        {
            int byteIdx = bitOffset >> 3;
            int byteCnt = bitSize >> 3;
            uint v = (uint)value;
            for (int i = 0; i < byteCnt; i++)
            {
                if ((uint)(byteIdx + i) >= (uint)buffer.Length) break;
                buffer[byteIdx + i] = (byte)(v & 0xFF);
                v >>= 8;
            }
            return;
        }

        // Any other field of 1 to 32 bits: one masked read-modify-write of
        // the smallest 1-, 2-, 4- or 8-byte window from its first byte that
        // holds it, where the loop below took one pass per bit: a button's
        // bit, a hat's nibble, a 10-bit trigger. The field takes the low
        // bitSize bits of value, as the loop sets them, and every bit
        // outside it goes back as it was. A window past the buffer's end
        // leaves the field to the loop. The window reads little-endian, as
        // the report's bits count.
        int first = bitOffset >> 3;
        if (BitConverter.IsLittleEndian && (uint)(bitSize - 1) < 32u && first >= 0)
        {
            int shift = bitOffset & 7;
            int span = shift + bitSize;
            ulong mask = (ulong.MaxValue >> (64 - bitSize)) << shift;
            ulong bits = ((ulong)(uint)value << shift) & mask;
            ref byte at = ref System.Runtime.InteropServices.MemoryMarshal.GetArrayDataReference(buffer);
            if (span <= 8 && first < buffer.Length)
            {
                ref byte b = ref System.Runtime.CompilerServices.Unsafe.Add(ref at, first);
                b = (byte)((b & ~(uint)mask) | (uint)bits);
                return;
            }
            if (span <= 16 && first <= buffer.Length - 2)
            {
                ref byte b = ref System.Runtime.CompilerServices.Unsafe.Add(ref at, first);
                uint w = System.Runtime.CompilerServices.Unsafe.ReadUnaligned<ushort>(ref b);
                System.Runtime.CompilerServices.Unsafe.WriteUnaligned(ref b, (ushort)((w & ~(uint)mask) | (uint)bits));
                return;
            }
            if (span <= 32 && first <= buffer.Length - 4)
            {
                ref byte b = ref System.Runtime.CompilerServices.Unsafe.Add(ref at, first);
                uint w = System.Runtime.CompilerServices.Unsafe.ReadUnaligned<uint>(ref b);
                System.Runtime.CompilerServices.Unsafe.WriteUnaligned(ref b, (w & ~(uint)mask) | (uint)bits);
                return;
            }
            if (first <= buffer.Length - 8)
            {
                ref byte b = ref System.Runtime.CompilerServices.Unsafe.Add(ref at, first);
                ulong w = System.Runtime.CompilerServices.Unsafe.ReadUnaligned<ulong>(ref b);
                System.Runtime.CompilerServices.Unsafe.WriteUnaligned(ref b, (w & ~mask) | bits);
                return;
            }
        }

        // Fall-through: arbitrary alignment / non-byte-multiple size. Used
        // for HID button bitmaps that pack 1 bit per button starting at
        // mid-byte offsets and similar oddly-aligned fields.
        for (int b = 0; b < bitSize; b++)
        {
            int bit = (value >> b) & 1;
            int byteIdx = (bitOffset + b) >> 3;
            int bitIdx = (bitOffset + b) & 7;
            if ((uint)byteIdx < (uint)buffer.Length)
            {
                if (bit != 0)
                    buffer[byteIdx] |= (byte)(1 << bitIdx);
                else
                    buffer[byteIdx] &= (byte)~(1 << bitIdx);
            }
        }
    }

    public void PrintLayout()
    {
        Console.WriteLine($"  Input Report: ID=0x{InputReportId:X2}, {InputReportByteSize} bytes ({InputReportBitSize} bits)");
        if (LeftStickX != null) Console.WriteLine($"    Left X:   bit {LeftStickX.BitOffset}, {LeftStickX.BitSize}b, range [{LeftStickX.LogicalMin}..{LeftStickX.LogicalMax}]");
        if (LeftStickY != null) Console.WriteLine($"    Left Y:   bit {LeftStickY.BitOffset}, {LeftStickY.BitSize}b, range [{LeftStickY.LogicalMin}..{LeftStickY.LogicalMax}]");
        if (RightStickX != null) Console.WriteLine($"    Right X:  bit {RightStickX.BitOffset}, {RightStickX.BitSize}b, range [{RightStickX.LogicalMin}..{RightStickX.LogicalMax}]");
        if (RightStickY != null) Console.WriteLine($"    Right Y:  bit {RightStickY.BitOffset}, {RightStickY.BitSize}b, range [{RightStickY.LogicalMin}..{RightStickY.LogicalMax}]");
        if (LeftTrigger != null) Console.WriteLine($"    LTrigger: bit {LeftTrigger.BitOffset}, {LeftTrigger.BitSize}b, range [{LeftTrigger.LogicalMin}..{LeftTrigger.LogicalMax}]");
        if (RightTrigger != null) Console.WriteLine($"    RTrigger: bit {RightTrigger.BitOffset}, {RightTrigger.BitSize}b, range [{RightTrigger.LogicalMin}..{RightTrigger.LogicalMax}]");
        if (HatSwitch != null) Console.WriteLine($"    Hat:      bit {HatSwitch.BitOffset}, {HatSwitch.BitSize}b");
        if (SystemMainMenu != null) Console.WriteLine($"    SysMenu:  bit {SystemMainMenu.BitOffset}, {SystemMainMenu.BitSize}b (Xbox Guide)");
        Console.WriteLine($"    Buttons:  {Buttons.Count}");
    }
}
