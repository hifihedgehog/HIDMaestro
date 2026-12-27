using System;
using System.Collections.Generic;
using System.Numerics;
using System.Text.Json.Serialization;
using System.Threading;

namespace HIDMaestro.Internal;

/// <summary>What a pad's triggers can be told to do by a host, and what the
/// pad reports back (<see cref="ExtendedReportSpec.TriggerEffects"/>). Each
/// trigger has a block in the output report, applied when its enable bits
/// are set: a mode byte, and a little-endian 16-bit mask of the zones of the
/// pull the effect works in. The pad's input report carries the running
/// effect and how far the pull has come in it, which
/// <c>trigger-effect</c> fields write.</summary>
internal sealed class TriggerEffectsSpec
{
    /// <summary>The right trigger's block.</summary>
    [JsonPropertyName("right")]
    public TriggerEffectBlockSpec? Right { get; set; }

    /// <summary>The left trigger's block.</summary>
    [JsonPropertyName("left")]
    public TriggerEffectBlockSpec? Left { get; set; }

    /// <summary>The byte of a block where its zone mask starts. The mode is
    /// at byte 0.</summary>
    [JsonPropertyName("zonesAt")]
    public int ZonesAt { get; set; }

    /// <summary>The pull at which each zone begins, in the counts of an
    /// 8-bit trigger, the first at 0.</summary>
    [JsonPropertyName("zoneStarts")]
    public List<int>? ZoneStarts { get; set; }

    /// <summary>The modes the pad reports. A block of any other mode ends
    /// the effect and reports 0.</summary>
    [JsonPropertyName("modes")]
    public List<TriggerEffectModeSpec>? Modes { get; set; }

    /// <summary>Where the values come from. Documentation only.</summary>
    [JsonPropertyName("comment")]
    public string? Comment { get; set; }

    /// <summary>A copy of every JSON key, for ExtendedReportSpec.Clone.</summary>
    internal TriggerEffectsSpec Clone() => new()
    {
        Right = Right?.Clone(), Left = Left?.Clone(), ZonesAt = ZonesAt, ZoneStarts = SpecLists.Copy(ZoneStarts),
        Modes = SpecLists.Copy(Modes, m => m.Clone()), Comment = Comment,
    };
}

/// <summary>One trigger's block in the output report. Both keys name fields
/// of the report, so the block is found in each framing and carrier the
/// report has.</summary>
internal sealed class TriggerEffectBlockSpec
{
    /// <summary>The semantic of the bytes-passthrough field that holds the
    /// block.</summary>
    [JsonPropertyName("field")]
    public string Field { get; set; } = "";

    /// <summary>The semantic of the uint8 field that holds the enable
    /// bits.</summary>
    [JsonPropertyName("enableField")]
    public string EnableField { get; set; } = "";

    /// <summary>The bits of that byte that must be set for the block to
    /// count.</summary>
    [JsonPropertyName("enableMask")]
    public int EnableMask { get; set; }

    /// <summary>A copy of every JSON key, for ExtendedReportSpec.Clone.</summary>
    internal TriggerEffectBlockSpec Clone() => new() { Field = Field, EnableField = EnableField, EnableMask = EnableMask };
}

/// <summary>One mode a block can hold and what the pad reports in it.</summary>
internal sealed class TriggerEffectModeSpec
{
    /// <summary>The block's mode byte, as a hex byte.</summary>
    [JsonPropertyName("mode")]
    public string Mode { get; set; } = "";

    /// <summary>The number the pad reports for the running effect, 1 to
    /// 15.</summary>
    [JsonPropertyName("reports")]
    public int Reports { get; set; }

    /// <summary><c>"zone"</c>: the status is 1 while the pull is in a zone
    /// of the mask, else 0. <c>"stroke"</c>: the mask holds a start and an
    /// end zone. The status is 0 before the start, 1 from the start to the
    /// end, and 2 from the end on until the pull is back before the
    /// start.</summary>
    [JsonPropertyName("status")]
    public string Status { get; set; } = "";

    internal const string Zone = "zone";
    internal const string Stroke = "stroke";

    /// <summary>A copy of every JSON key, for ExtendedReportSpec.Clone.</summary>
    internal TriggerEffectModeSpec Clone() => new() { Mode = Mode, Reports = Reports, Status = Status };
}

/// <summary>The effects on one controller's triggers. The output reader
/// stores what the host last sent (<see cref="Read"/>), and the encoder
/// turns it and the pull into the values of the next input report
/// (<see cref="Next"/>). An effect is one 32-bit word, so a report made
/// while the host's arrives carries the old effect or the new one, whole.
/// Neither side locks or allocates.</summary>
internal sealed class TriggerEffects
{
    // An effect's word: the zone mask in the low 16 bits, the number the
    // pad reports above it, then whether the mode is a stroke. 0 is none.
    private const int ReportsShift = 16;
    private const int StrokeBit = 1 << 20;

    private readonly struct Mode
    {
        public readonly byte Wire;
        public readonly int Word;
        public Mode(byte wire, int word) { Wire = wire; Word = word; }
    }

    private struct Trigger
    {
        public int Effect;      // the host's, written by the output reader
        public int Counted;     // the effect the encoder last counted with
        public bool Past;       // a stroke that reached its end
    }

    private readonly ExtendedReportSpec _spec;
    private readonly TriggerEffectBlockSpec? _rightBlock, _leftBlock;
    private readonly byte[] _starts;
    private readonly Mode[] _modes;
    private readonly int _zonesAt, _zoneMask;
    private readonly byte[] _report;
    private Trigger _right, _left;

    /// <summary>The effects of a controller whose output report is
    /// <paramref name="spec"/>, or null when it declares none.</summary>
    public static TriggerEffects? For(ExtendedReportSpec? spec) =>
        spec?.TriggerEffects is { } effects ? new TriggerEffects(spec, effects) : null;

    private TriggerEffects(ExtendedReportSpec spec, TriggerEffectsSpec effects)
    {
        _spec = spec;
        _rightBlock = effects.Right;
        _leftBlock = effects.Left;
        _zonesAt = effects.ZonesAt;
        _starts = effects.ZoneStarts!.ConvertAll(x => (byte)x).ToArray();
        _zoneMask = (1 << _starts.Length) - 1;
        _modes = effects.Modes!.ConvertAll(m => new Mode(ReportIds.Parse(m.Mode),
            m.Reports << ReportsShift | (m.Status == TriggerEffectModeSpec.Stroke ? StrokeBit : 0))).ToArray();
        _report = new byte[SharedMemoryIO.DATA_CAPACITY + 1];
    }

    /// <summary>Stores the effects an output report sets. One whose CRC does
    /// not match sets none, as the pad drops it. Called by the output reader
    /// alone.</summary>
    /// <param name="reportId">The report's ID.</param>
    /// <param name="data">Its bytes after the ID.</param>
    /// <param name="carrierLength">The length the descriptor declares for a
    /// report that carries the state as a packet, its ID included, or
    /// 0.</param>
    public void Read(byte reportId, ReadOnlySpan<byte> data, int carrierLength)
    {
        if (data.Length >= _report.Length) return;
        _report[0] = reportId;
        data.CopyTo(_report.AsSpan(1));
        var report = new ReadOnlySpan<byte>(_report, 0, data.Length + 1);
        // The report's own layout reads its bytes where they are. A carrier's
        // packet holds the same fields a fixed distance away.
        ExtendedReportSpec layout;
        int moved = 0, end = report.Length;
        if (reportId == _spec.ReportIdByte)
        {
            layout = _spec.LayoutFor(report);
            if (!VendorBlobCodec.CrcHolds(layout, report)) return;
        }
        else
        {
            if (!VendorBlobCodec.TryFindCarried(_spec, report, out int dataAt, out int dataLength)
                || VendorBlobCodec.CarrierCrc(_spec.Packets!, report, carrierLength) == false) return;
            layout = _spec.CarriedLayout();
            moved = dataAt - _spec.Packets!.At;
            end = dataAt + dataLength;
        }
        var fields = VendorBlobProgram.Get(layout).Fields;
        Read(_rightBlock, fields, report, moved, end, ref _right.Effect);
        Read(_leftBlock, fields, report, moved, end, ref _left.Effect);
    }

    private void Read(TriggerEffectBlockSpec? block, VendorBlobProgram.CompiledField[] fields, ReadOnlySpan<byte> report,
                      int moved, int end, ref int effect)
    {
        if (block == null) return;
        int enable = -1, at = -1;
        foreach (ref readonly var f in fields.AsSpan())
        {
            if (f.B >= 0 && f.Src.Semantic == block.EnableField) enable = f.B + moved;
            else if (f.RangeLo >= 0 && f.Src.Semantic == block.Field) at = f.RangeLo + moved;
        }
        int zonesAt = at + _zonesAt;
        // A report too short to hold the block sets nothing.
        if (enable < 0 || at < 0 || enable >= end || zonesAt + 1 >= end) return;
        if ((report[enable] & block.EnableMask) != block.EnableMask) return;
        int word = 0;
        foreach (var mode in _modes)
            if (mode.Wire == report[at])
            {
                word = mode.Word | (report[zonesAt] | report[zonesAt + 1] << 8) & _zoneMask;
                break;
            }
        Volatile.Write(ref effect, word);
    }

    /// <summary>The values of the next input report at this pull of each
    /// trigger, four bits each from the low end: the right trigger's status
    /// and effect, then the left's. Called by the encoder alone, whose
    /// submits take turns.</summary>
    public int Next(float leftPull, float rightPull) =>
        Next(ref _right, rightPull) | Next(ref _left, leftPull) << 8;

    private int Next(ref Trigger t, float pull)
    {
        int effect = Volatile.Read(ref t.Effect);
        // A stroke keeps its end until the pull is back before its start. A
        // host that sends the same effect again changes nothing.
        if (effect != t.Counted)
        {
            t.Counted = effect;
            t.Past = false;
        }
        if (effect == 0) return 0;
        // The zone by the count the trigger's own 8-bit value carries.
        int count = WireArith.Linear(pull, 0, 255, invert: false, rest: 0);
        int zone = _starts.Length - 1;
        while (zone > 0 && count < _starts[zone]) zone--;
        int zones = effect & 0xFFFF, status = 0;
        if ((effect & StrokeBit) == 0) status = zones >> zone & 1;
        else if (zones != 0)
        {
            bool started = zone >= BitOperations.TrailingZeroCount(zones);
            t.Past = started && (t.Past || zone >= BitOperations.Log2((uint)zones));
            status = t.Past ? 2 : started ? 1 : 0;
        }
        return status | (effect >> ReportsShift & 0xF) << 4;
    }
}

/// <summary>The trigger status of the raw frames a program builds itself. No
/// pad that reports its triggers' effects sends zero in every byte of it, so
/// a frame that does comes from a program with no status to give. It gets
/// what a report built from a state holds there: the resting values, the
/// effect the host last set, and its status at the pull the frame itself
/// carries. A frame with any other value there is the program's own, and so
/// is one of a report with a CRC, which the program computed over the bytes
/// it wrote.</summary>
internal sealed class RawTriggerStatus
{
    private readonly TriggerEffects? _effects;
    private readonly VendorBlobProgram.CompiledField[] _status, _pulls;
    private readonly int[] _bytes;
    private readonly byte[] _rest;
    private readonly byte _reportId;
    private readonly int _size;

    /// <summary>The status of raw frames of <paramref name="spec"/>'s
    /// report, or null when the report has none or carries a CRC.</summary>
    public static RawTriggerStatus? For(ExtendedReportSpec spec, TriggerEffects? effects)
    {
        var program = VendorBlobProgram.Get(spec);
        if (!program.ReportsEffects || spec.Size > SharedMemoryIO.DATA_CAPACITY
            || Array.Exists(program.Fields, f => f.Op == VendorBlobProgram.FieldOp.Crc32)) return null;
        return new RawTriggerStatus(spec, program.Fields, effects);
    }

    private RawTriggerStatus(ExtendedReportSpec spec, VendorBlobProgram.CompiledField[] fields, TriggerEffects? effects)
    {
        _effects = effects;
        _reportId = spec.ReportIdByte;
        _size = spec.Size;
        _status = Array.FindAll(fields, f => f.Op == VendorBlobProgram.FieldOp.TriggerEffect && f.B >= 0 && f.B < spec.Size);
        _pulls = Array.FindAll(fields, f => f.Op is VendorBlobProgram.FieldOp.U8Trigger or VendorBlobProgram.FieldOp.U16Trigger);
        var bytes = new SortedSet<int>();
        foreach (var f in _status) bytes.Add(f.B);
        _bytes = new int[bytes.Count];
        bytes.CopyTo(_bytes);
        // What the bytes hold with no effect set, from the codec itself: the
        // fields that share them, such as a stop location, are in it.
        var idle = new byte[spec.Size];
        var state = new HMGamepadState();
        VendorBlobCodec.EncodeInput(spec, in state, 0.5f, 0.5f, 0.5f, 0.5f, 0f, 0f, idle, new VendorBlobCodec.EncoderState());
        _rest = Array.ConvertAll(_bytes, b => idle[b]);
    }

    /// <summary>Whether <paramref name="frame"/> is the whole report, its ID
    /// first, with zero in every byte of the trigger status.</summary>
    public bool LeftOut(ReadOnlySpan<byte> frame)
    {
        if (frame.Length != _size || frame[0] != _reportId) return false;
        foreach (int b in _bytes)
            if (frame[b] != 0) return false;
        return true;
    }

    /// <summary>Writes the status into a frame that left it out. Called
    /// under the submit lock, as the encoder is.</summary>
    public void Fill(Span<byte> frame)
    {
        float left = 0f, right = 0f;
        foreach (ref readonly var f in _pulls.AsSpan())
        {
            if (f.Source == VendorBlobProgram.SrcOp.LeftTrigger) left = VendorBlobCodec.ReadTrigger(in f, frame);
            else if (f.Source == VendorBlobProgram.SrcOp.RightTrigger) right = VendorBlobCodec.ReadTrigger(in f, frame);
        }
        int effects = _effects?.Next(left, right) ?? 0;
        for (int i = 0; i < _bytes.Length; i++) frame[_bytes[i]] = _rest[i];
        foreach (ref readonly var f in _status.AsSpan()) VendorBlobCodec.WriteTriggerEffect(in f, effects, frame);
    }
}
