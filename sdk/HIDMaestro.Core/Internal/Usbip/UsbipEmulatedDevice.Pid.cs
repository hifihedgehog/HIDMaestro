using System;
using System.Threading;

namespace HIDMaestro.Internal.Usbip;

/// <summary>PID force feedback on a USB/IP device: the UMDF2 driver's PID
/// block, played by the device over HID class requests. DirectInput reaches
/// it through HidUsb, whose HidD_GetFeature, HidD_SetFeature and
/// HidD_SetOutputReport arrive here as GET_REPORT and SET_REPORT on the
/// control pipe, where the UMDF2 driver gets them as IOCTL_UMDF_HID_GET_FEATURE,
/// IOCTL_UMDF_HID_SET_FEATURE and IOCTL_UMDF_HID_SET_OUTPUT_REPORT. The
/// state is the same section the driver reads and writes,
/// Global\HIDMaestroPidState&lt;N&gt;, which the controller's PublishPid*
/// calls make and fill, with the same report IDs, the same effect block
/// allocator and the same answers. A report that fails on the driver with
/// STATUS_NOT_SUPPORTED, STATUS_NO_SUCH_DEVICE or STATUS_BUFFER_TOO_SMALL
/// stalls here, the one failure a USB device can give.
///
/// <para>The descriptor decides, never the profile, and by the driver's own
/// rule (<see cref="PidCandidatesFor"/>): one that names the PID usage page
/// (0x0F) has the canonical PID report IDs and those of its PID reports, so
/// every profile built with <see cref="HidDescriptorBuilder.AddPidFfbBlock"/>
/// and every vendor PID layout answers as it does on UMDF2. One that does not
/// name it has no PID report, and its reports on the canonical IDs are the
/// device's own: the DualShock 4's feature report 0x12, the Thrustmaster
/// wheels' input report 0x14. The State report answers GET_REPORT(Input) in
/// the layout the descriptor declares for it (<see cref="PidStateInput"/>).
/// </para>
///
/// <para>DirectInput sends its output reports with WriteFile, which HidUsb
/// puts on the interrupt OUT endpoint, or into a SET_REPORT where the device
/// has none. The PID block acts on both, as the driver does on
/// IOCTL_HID_WRITE_REPORT and IOCTL_UMDF_HID_SET_OUTPUT_REPORT.</para></summary>
internal sealed partial class UsbipEmulatedDevice
{
    // The report IDs a PID report can arrive on, by ID (driver.c
    // BuildPidCandidates). Null for a device without the block, which
    // answers no PID report.
    private readonly bool[]? _pidCandidate;

    // The PID State report where the descriptor declares it as an input
    // report, null where it does not, its slot in _inputReports, and
    // whether the program has sent it itself, which the input pump notes
    // under _hidLock.
    private readonly PidStateInput? _pidStateInput;
    private readonly int _pidStateSlot = -1;
    private bool _pidStateSent;

    // The states that wait for a read, a bit for each effect number, and the
    // effects that play, as the driver has them in the section (driver.h
    // StateWaiting, StatePlaying). The device's flags as published last, the
    // number sent last, and whether the last read got a state and no frame.
    // Guarded by _hidLock.
    private readonly uint[] _stateWaiting = new uint[8], _statePlaying = new uint[8];
    private byte _stateFlags, _stateLast;
    private bool _stateWentLast;

    // GET_REPORT(Feature) on the Pool report the device stalled because no
    // Pool is published, which the driver fails with STATUS_NO_SUCH_DEVICE.
    // A check reads it to see whether DirectInput asks again.
    private int _pidPoolRefusals;

    /// <summary>Pool reads the device stalled for want of a published Pool
    /// (<see cref="HMController.PublishPidPool"/>).</summary>
    internal int PidPoolRefusals => Volatile.Read(ref _pidPoolRefusals);

    /// <summary>True when the device serves the PID block.</summary>
    internal bool ServesPid => _pidCandidate != null;

    // Where the reader stood when a wait for it ran out. Under _publishLock.
    private uint _readerStoodAt;

    /// <summary>driver.c WaitForReader: wait until the slot the next packet
    /// refills holds one the program has read, for a reader that takes
    /// nothing 500 ms at most, and once. The caller holds
    /// <c>_publishLock</c>.</summary>
    private void WaitForReaderLocked(IntPtr view)
    {
        const int WaitMs = 500;
        long start = 0;
        while (true)
        {
            uint next = SharedMemoryIO.ReadOutputReader(view);
            uint head = (uint)System.Runtime.InteropServices.Marshal.ReadInt32(view, 0);
            if (next == 0 || (int)(head + 1 - next) < SharedMemoryIO.OUTPUT_RING_SLOTS) return;
            if (next == _readerStoodAt || _stop) return;
            long now = Environment.TickCount64;
            if (start == 0) start = now;
            if (now - start >= WaitMs)
            {
                _readerStoodAt = next;
                return;
            }
            Thread.Sleep(1);
        }
    }

    // driver.h HIDMAESTRO_PID_*_REPORT_ID: the canonical IDs, used where the
    // section holds no override.
    private const byte PidCreateNewEffectId = 0x11;
    private const byte PidBlockLoadId = 0x12;
    private const byte PidPoolId = 0x13;
    private const byte PidStateId = 0x14;
    private const byte PidBlockFreeId = 0x1B;
    private const byte PidDeviceControlId = 0x1C;

    /// <summary>The candidates of driver.c BuildPidCandidates, built from
    /// the same descriptor, line for line: the canonical six, then the report
    /// ID of every main item inside a Logical Collection whose usage is Set
    /// Effect, Create New Effect, Block Free, Device Control, Pool, Block
    /// Load or State, the innermost such collection, with the report ID read
    /// both with Push and Pop and without. Null for a descriptor that does
    /// not name the PID usage page, in a Usage Page item or a four-byte
    /// usage: it has no PID report. One the walk cannot follow to its end
    /// makes every ID a candidate, since the page can stand past the point
    /// where the walk stopped.</summary>
    internal static bool[]? PidCandidatesFor(byte[]? d)
    {
        if (d == null || d.Length == 0) return null;
        bool pidPage = false;
        var cand = new bool[256];
        Span<byte> collType = stackalloc byte[32];
        Span<byte> collUsage = stackalloc byte[32];
        Span<byte> idStack = stackalloc byte[8];
        int depth = 0, idDepth = 0;
        byte ridScoped = 0, ridFlat = 0;
        bool haveUsage = false, complete = true;
        byte firstUsage = 0;
        int n = d.Length, i = 0;
        foreach (byte id in stackalloc byte[] { PidCreateNewEffectId, PidBlockLoadId, PidPoolId, PidStateId, PidBlockFreeId, PidDeviceControlId })
            cand[id] = true;
        while (i < n)
        {
            byte prefix = d[i];
            if (prefix == 0xFE)
            {
                // A long item: size, tag, data.
                if (i + 2 >= n) { complete = false; break; }
                i += 3 + d[i + 1];
                continue;
            }
            int sz = prefix & 0x03;
            if (sz == 3) sz = 4;
            if (i + 1 + sz > n) { complete = false; break; }
            uint val = 0;
            for (int k = 0; k < sz; k++) val |= (uint)d[i + 1 + k] << (8 * k);
            int type = (prefix >> 2) & 0x03, tag = prefix >> 4;
            if (type == 0)
            {
                if (tag == 10)
                {
                    // Collection.
                    if (depth == collType.Length) { complete = false; break; }
                    collType[depth] = (byte)val;
                    collUsage[depth] = haveUsage ? firstUsage : (byte)0;
                    depth++;
                }
                else if (tag == 12)
                {
                    // End Collection.
                    if (depth > 0) depth--;
                }
                else if (tag == 8 || tag == 9 || tag == 11)
                {
                    // Input, Output, Feature.
                    for (int k = depth - 1; k >= 0; k--)
                    {
                        byte u = collUsage[k];
                        if (collType[k] != 0x02) continue;
                        if (u == 0x21 || u == 0xAB || u == 0x88 || u == 0x90 || u == 0x96 || u == 0x7F || u == 0x89 || u == 0x92)
                        {
                            if (ridScoped != 0) cand[ridScoped] = true;
                            if (ridFlat != 0) cand[ridFlat] = true;
                            break;
                        }
                    }
                }
                // Locals end at every main item.
                haveUsage = false;
            }
            else if (type == 1)
            {
                if (tag == 0 && val == 0x0F) pidPage = true;          // Usage Page (PID)
                else if (tag == 8) { ridScoped = (byte)val; ridFlat = (byte)val; }
                else if (tag == 10)
                {
                    // Push.
                    if (idDepth == idStack.Length) { complete = false; break; }
                    idStack[idDepth++] = ridScoped;
                }
                else if (tag == 11 && idDepth > 0)
                {
                    // Pop.
                    ridScoped = idStack[--idDepth];
                }
            }
            else if (type == 2 && tag == 0)
            {
                if (sz == 4 && (val >> 16) == 0x0F) pidPage = true;   // a usage that names the PID page
                if (!haveUsage)
                {
                    firstUsage = (byte)val;
                    haveUsage = true;
                }
            }
            i += 1 + sz;
        }
        if (!complete) Array.Fill(cand, true);
        else if (!pidPage) return null;
        return cand;
    }

    /// <summary>The PID report IDs in force: the section's overrides, which
    /// the controller writes from PidReportIdExtractor when it makes the
    /// section, else the canonical IDs (driver.c, the
    /// <c>if (sec-&gt;XxxReportId)</c> lines of each PID case). Caller holds
    /// <see cref="SharedMemoryIO.PidStateLock"/>.</summary>
    private static byte PidIdLocked(IntPtr view, int offset, byte canonical)
    {
        if (view == IntPtr.Zero) return canonical;
        byte v = System.Runtime.InteropServices.Marshal.ReadByte(view, offset);
        return v != 0 ? v : canonical;
    }

    /// <summary>A report from the host the PID block acts on before the
    /// device publishes it, as the driver acts on it before PublishOutput
    /// (driver.c ActOnPidReport): Create New Effect allocates an effect block
    /// (a feature report only), Block Free frees one, and Device Control with
    /// Control 4 (DISFFC_RESET) resets the block. It comes in a SET_REPORT or,
    /// as an output report (type 2), on the interrupt OUT endpoint.
    /// <paramref name="reportId"/> is the data's first byte and
    /// <paramref name="data"/> the rest, as the driver splits its
    /// buffer.</summary>
    private void PidOnSetReport(byte reportType, byte reportId, ReadOnlySpan<byte> data)
    {
        if (reportType != 0x02 && reportType != 0x03) return;
        // Only an ID a PID report can arrive on opens the section.
        if (!_pidCandidate![reportId]) return;
        bool reset = false;
        lock (SharedMemoryIO.PidStateLock)
        {
            IntPtr view = SharedMemoryIO.PidStateViewLocked(_index, _ackGeneration);
            if (view == IntPtr.Zero) return;
            byte createNewEffect = PidIdLocked(view, SharedMemoryIO.PID_OFFSET_NEW_EFFECT_RID, PidCreateNewEffectId);
            byte blockFree = PidIdLocked(view, SharedMemoryIO.PID_OFFSET_BLOCK_FREE_RID, PidBlockFreeId);
            byte deviceControl = PidIdLocked(view, SharedMemoryIO.PID_OFFSET_DEVICE_CONTROL_RID, PidDeviceControlId);
            // Create New Effect is a feature report. On the output path the
            // same ID is Set Effect, which selects a block and allocates
            // none.
            if (reportType == 0x03 && reportId == createNewEffect)
                AllocateEbiInBlockLoad(view);
            else if (reportId == blockFree && data.Length >= 1)
                FreeEbi(view, data[0]);
            else if (reportId == deviceControl && data.Length >= 1 && data[0] == 4)
            {
                ResetPidState(view);
                reset = true;
                if (ReadPidState(view, out var pid)) MarkPidState(0, pid.StateFlags, first: true);
            }
        }
        // The state of a reset goes out as any change of it does.
        if (reset) DeliverWaiting(_primaryInEndpoint);
    }

    /// <summary>GET_REPORT(Feature) on a report the answer table does not
    /// hold, the driver's PID part of IOCTL_UMDF_HID_GET_FEATURE: Create New
    /// Effect succeeds with nothing written, Block Load, Pool and State are
    /// answered from the section once the program has published a Pool, and
    /// everything else fails.</summary>
    private void AnswerPidFeature(uint seqnum, byte reportId, ushort wLength)
    {
        // A request for no bytes fails first, as the driver's outSize < 1
        // does (STATUS_BUFFER_TOO_SMALL).
        if (wLength < 1 || !_pidCandidate![reportId]) { SendError(seqnum, -UsbipProtocol.EPipe); return; }
        Span<byte> reply = stackalloc byte[5];
        int n = -1;
        bool poolRefused = false;
        lock (SharedMemoryIO.PidStateLock)
        {
            IntPtr view = SharedMemoryIO.PidStateViewLocked(_index, _ackGeneration);
            byte createNewEffect = PidIdLocked(view, SharedMemoryIO.PID_OFFSET_NEW_EFFECT_RID, PidCreateNewEffectId);
            byte pool = PidIdLocked(view, SharedMemoryIO.PID_OFFSET_POOL_RID, PidPoolId);
            byte state = PidIdLocked(view, SharedMemoryIO.PID_OFFSET_STATE_RID, PidStateId);
            byte blockLoad = PidIdLocked(view, SharedMemoryIO.PID_OFFSET_BL_RID, PidBlockLoadId);
            if (reportId == createNewEffect)
            {
                // Silent success, the buffer untouched (vJoy's
                // vJoyGetFeature has no case for it).
                n = 0;
            }
            else if (!ReadPidState(view, out var pid) || !pid.Enabled)
            {
                // No Pool published: the driver fails the Pool read with
                // STATUS_NO_SUCH_DEVICE and the others with
                // STATUS_NOT_SUPPORTED.
                poolRefused = reportId == pool;
            }
            else if (reportId == blockLoad)
            {
                if (wLength >= 5)
                {
                    reply[0] = reportId;
                    reply[1] = pid.BlockLoadEbi;
                    reply[2] = pid.BlockLoadStatus is >= 1 and <= 3 ? pid.BlockLoadStatus : (byte)3;
                    reply[3] = (byte)(pid.BlockLoadRamAvailable & 0xFF);
                    reply[4] = (byte)(pid.BlockLoadRamAvailable >> 8);
                    n = 5;
                }
            }
            else if (reportId == pool)
            {
                if (wLength >= 5)
                {
                    reply[0] = reportId;
                    reply[1] = (byte)(pid.PoolRamSize & 0xFF);
                    reply[2] = (byte)(pid.PoolRamSize >> 8);
                    reply[3] = pid.PoolMaxSimultaneous;
                    reply[4] = pid.PoolMemoryManagement;
                    n = 5;
                }
            }
            else if (reportId == state)
            {
                if (wLength >= 3)
                {
                    reply[0] = reportId;
                    reply[1] = pid.StateEbi;
                    reply[2] = pid.StateFlags;
                    n = 3;
                }
            }
        }
        if (poolRefused) Interlocked.Increment(ref _pidPoolRefusals);
        if (n < 0) SendError(seqnum, -UsbipProtocol.EPipe);
        else SendRetSubmitSpan(seqnum, 0, n, reply[..n]);
    }

    /// <summary>Send the PID State input report with this state, which the
    /// program publishes in <paramref name="view"/> (SharedMemoryIO
    /// WritePidState). Both under the section's lock, so the state comes
    /// before a Device Reset, which takes it back, or after it.</summary>
    internal void SendPidState(IntPtr view, ref uint seqNo, byte effectBlockIndex, byte flags)
    {
        lock (SharedMemoryIO.PidStateLock)
        {
            SharedMemoryIO.WritePidState(view, ref seqNo, effectBlockIndex, flags);
            MarkPidState(effectBlockIndex, flags);
        }
        if (_pidStateInput != null) DeliverWaiting(_primaryInEndpoint);
    }

    /// <summary>The state of an effect waits for a read. While nothing reads
    /// the device one bit waits for each number, and the report is made when
    /// it goes out, so the host gets each effect's newest state with the
    /// device's newest flags. With <paramref name="first"/>, a Device Reset's
    /// or a new import's, none from before goes out any more: the host has
    /// given up the effects they name.</summary>
    private void MarkPidState(byte effectBlockIndex, byte flags, bool first = false)
    {
        if (_pidStateInput is not { } layout || _primaryInEndpoint == 0) return;
        uint bit = 1u << effectBlockIndex % 32;
        lock (_hidLock)
        {
            _stateFlags = flags;
            if (first)
            {
                Array.Clear(_stateWaiting);
                Array.Clear(_statePlaying);
            }
            if (!layout.CanSend(effectBlockIndex)) return;
            if ((flags & (byte)PidStateFlags.EffectPlaying) != 0) _statePlaying[effectBlockIndex / 32] |= bit;
            else _statePlaying[effectBlockIndex / 32] &= ~bit;
            _stateWaiting[effectBlockIndex / 32] |= bit;
        }
    }

    /// <summary>driver.c NextStateLocked: the effect number of the next state
    /// that waits, or -1. The search starts behind the last number sent, so a
    /// program that publishes one effect's state without a pause holds up no
    /// other effect's. While a frame waits too the two take turns: after a
    /// state it is the frame's turn. Caller holds
    /// <see cref="_hidLock"/>.</summary>
    private int NextStateLocked(bool frameWaits)
    {
        if (_pidStateInput == null || frameWaits && _stateWentLast) return -1;
        for (int k = 1; k <= 256; k++)
        {
            int number = (_stateLast + k) & 0xFF;
            uint bits = _stateWaiting[number / 32] >> number % 32;
            if ((bits & 1) != 0) return number;
            // Nothing more in this word.
            if (bits == 0) k += 31 - number % 32;
        }
        return -1;
    }

    /// <summary>driver.c TakeStateLocked. Caller holds
    /// <see cref="_hidLock"/>.</summary>
    private byte[] TakeStateLocked(int number)
    {
        uint bit = 1u << number % 32;
        _stateWaiting[number / 32] &= ~bit;
        _stateLast = (byte)number;
        _stateWentLast = true;
        int flags = _stateFlags & ~(byte)PidStateFlags.EffectPlaying;
        if ((_statePlaying[number / 32] & bit) != 0) flags |= (byte)PidStateFlags.EffectPlaying;
        return _pidStateInput!.Compose((byte)number, (byte)flags);
    }

    /// <summary>What a new import reads first: the device's own state as the
    /// section holds it, with no effect playing, since the host has loaded
    /// none yet. Under the section's lock to the end, so a state published
    /// meanwhile comes after it.</summary>
    private void MarkPidStateAtAttach()
    {
        if (_pidStateInput == null) return;
        lock (SharedMemoryIO.PidStateLock)
            if (ReadPidState(SharedMemoryIO.PidStateViewLocked(_index, _ackGeneration), out var pid))
                MarkPidState(0, (byte)(pid.StateFlags & ~(byte)PidStateFlags.EffectPlaying), first: true);
    }

    /// <summary>GET_REPORT(Input) on the PID State report, the driver's PID
    /// part of IOCTL_UMDF_HID_GET_INPUT_REPORT: the state from the section,
    /// zeros past the ID while it holds none. Where the descriptor declares
    /// the report as an input report the answer has its layout, and once the
    /// program has sent that report itself the latest one sent answers.
    /// Elsewhere it is the three bytes GET_REPORT(Feature) gets. False for
    /// any other report, one the descriptor declares as an input report
    /// under the State report's ID among them: the input reports
    /// answer.</summary>
    private bool TryAnswerPidState(uint seqnum, byte reportId, ushort wLength)
    {
        if (_pidStateInput is { } layout)
        {
            if (reportId != layout.ReportId) return false;
            lock (_hidLock)
                if (_pidStateSent) return false;
            byte[] report;
            lock (SharedMemoryIO.PidStateLock)
            {
                bool have = ReadPidState(SharedMemoryIO.PidStateViewLocked(_index, _ackGeneration), out var pid);
                report = layout.Compose(have ? pid.StateEbi : (byte)0, have ? pid.StateFlags : (byte)0);
            }
            int n = Math.Min(report.Length, wLength);
            SendRetSubmitSpan(seqnum, 0, n, report.AsSpan(0, n));
            return true;
        }
        if (!_pidCandidate![reportId] || _inputSlot[reportId] >= 0) return false;
        Span<byte> reply = stackalloc byte[3];
        lock (SharedMemoryIO.PidStateLock)
        {
            IntPtr view = SharedMemoryIO.PidStateViewLocked(_index, _ackGeneration);
            if (reportId != PidIdLocked(view, SharedMemoryIO.PID_OFFSET_STATE_RID, PidStateId)) return false;
            bool have = ReadPidState(view, out var pid);
            reply[0] = reportId;
            reply[1] = have ? pid.StateEbi : (byte)0;
            reply[2] = have ? pid.StateFlags : (byte)0;
        }
        if (wLength < 3) SendError(seqnum, -UsbipProtocol.EPipe);
        else SendRetSubmitSpan(seqnum, 0, 3, reply);
        return true;
    }

    private struct PidSnapshot
    {
        public bool Enabled;
        public byte BlockLoadEbi, BlockLoadStatus;
        public ushort BlockLoadRamAvailable;
        public ushort PoolRamSize;
        public byte PoolMaxSimultaneous, PoolMemoryManagement;
        public byte StateEbi, StateFlags;
    }

    /// <summary>driver.c ReadPidState: the section's fields, false when the
    /// section is not there. Every writer of a USB/IP device's section and
    /// this reader hold <see cref="SharedMemoryIO.PidStateLock"/>, so one
    /// copy is whole.</summary>
    private static unsafe bool ReadPidState(IntPtr view, out PidSnapshot s)
    {
        s = default;
        if (view == IntPtr.Zero) return false;
        byte* p = (byte*)view;
        s.Enabled = p[SharedMemoryIO.PID_OFFSET_ENABLED] != 0;
        s.BlockLoadEbi = p[SharedMemoryIO.PID_OFFSET_BL_EBI];
        s.BlockLoadStatus = p[SharedMemoryIO.PID_OFFSET_BL_LOADSTATUS];
        s.BlockLoadRamAvailable = *(ushort*)(p + SharedMemoryIO.PID_OFFSET_BL_RAMAVAIL);
        s.PoolRamSize = *(ushort*)(p + SharedMemoryIO.PID_OFFSET_POOL_RAMSIZE);
        s.PoolMaxSimultaneous = p[SharedMemoryIO.PID_OFFSET_POOL_MAXSIM];
        s.PoolMemoryManagement = p[SharedMemoryIO.PID_OFFSET_POOL_MEMMGMT];
        s.StateEbi = p[SharedMemoryIO.PID_OFFSET_STATE_EBI];
        s.StateFlags = p[SharedMemoryIO.PID_OFFSET_STATE_FLAGS];
        return true;
    }

    /// <summary>driver.c PidEffectCap: how many effects the device holds at
    /// once, the number the program published, 40 at most, and one less than
    /// the highest number the descriptor's Block Load report carries.</summary>
    private static unsafe int EffectCap(byte* p)
    {
        int cap = p[SharedMemoryIO.PID_OFFSET_POOL_MAXSIM], last = p[SharedMemoryIO.PID_OFFSET_BL_INDEX_MAX];
        if (cap == 0 || cap > SharedMemoryIO.PID_MAX_EFFECTS) cap = SharedMemoryIO.PID_MAX_EFFECTS;
        if (last >= 2 && cap >= last) cap = last - 1;
        return cap;
    }

    /// <summary>driver.c PidEffectBit: the bitmap word that holds an effect
    /// number from 1 to 40, and its bit.</summary>
    private static unsafe ref int EffectBit(byte* p, int ebi, out int bit)
    {
        bit = 1 << ((ebi - 1) & 31);
        return ref *(int*)(p + (ebi <= 32 ? SharedMemoryIO.PID_OFFSET_EBI_BITMAP : SharedMemoryIO.PID_OFFSET_EBI_BITMAP_HIGH));
    }

    /// <summary>driver.c AllocateEbiInBlockLoad: the first free effect
    /// block becomes the Block Load's index, with Success, or, when none is
    /// free, the number past the last one the device hands out, with Full.
    /// DirectInput releases the number of an effect that did not load, and
    /// it has no entry for number zero. A game can hold numbers past the last
    /// one when the program published a smaller pool meanwhile, and the
    /// answer is past those too. The RAM still available is
    /// (pool size / cap) * (cap - allocated).</summary>
    private static unsafe void AllocateEbiInBlockLoad(IntPtr view)
    {
        byte* p = (byte*)view;
        int cap = EffectCap(p);
        ref int count = ref *(int*)(p + SharedMemoryIO.PID_OFFSET_EBI_COUNT);
        byte allocated = (byte)(cap + 1);
        while (allocated <= SharedMemoryIO.PID_MAX_EFFECTS)
        {
            int taken = Volatile.Read(ref EffectBit(p, allocated, out int held));
            if ((taken & held) == 0) break;
            allocated++;
        }
        byte loadStatus = 2;   // Full (PID 1.0, 5.5)
        uint remaining = 0;
        for (int ebi = 1; ebi <= cap; ebi++)
        {
            ref int word = ref EffectBit(p, ebi, out int bit);
            if ((Interlocked.Or(ref word, bit) & bit) == 0)
            {
                // This call turned the bit on: the block is its own.
                allocated = (byte)ebi;
                loadStatus = 1;   // Success
                Interlocked.Increment(ref count);
                break;
            }
        }
        ushort poolSize = *(ushort*)(p + SharedMemoryIO.PID_OFFSET_POOL_RAMSIZE);
        uint allocCount = (uint)Volatile.Read(ref count);
        if (allocCount <= (uint)cap) remaining = (uint)(poolSize / cap) * ((uint)cap - allocCount);
        // The section's SeqNo, as the driver counts on it and the program's
        // writers do (SharedMemoryIO.PidStateBeginWrite).
        uint seq = 0;
        SharedMemoryIO.PidStateBeginWrite(view, ref seq);
        p[SharedMemoryIO.PID_OFFSET_BL_EBI] = allocated;
        p[SharedMemoryIO.PID_OFFSET_BL_LOADSTATUS] = loadStatus;
        *(ushort*)(p + SharedMemoryIO.PID_OFFSET_BL_RAMAVAIL) = (ushort)remaining;
        SharedMemoryIO.PidStateEndWrite(view, ref seq);
    }

    /// <summary>driver.c ResetPidState: every effect block freed, the Block
    /// Load cleared, the RAM available back to the pool size. The State names
    /// no effect, neither paused nor playing, with the actuators enabled, and
    /// its power and switches stay, as the Pool does: they are the
    /// program's.</summary>
    private static unsafe void ResetPidState(IntPtr view)
    {
        byte* p = (byte*)view;
        Interlocked.Exchange(ref *(int*)(p + SharedMemoryIO.PID_OFFSET_EBI_BITMAP), 0);
        Interlocked.Exchange(ref *(int*)(p + SharedMemoryIO.PID_OFFSET_EBI_BITMAP_HIGH), 0);
        Interlocked.Exchange(ref *(int*)(p + SharedMemoryIO.PID_OFFSET_EBI_COUNT), 0);
        uint seq = 0;
        SharedMemoryIO.PidStateBeginWrite(view, ref seq);
        p[SharedMemoryIO.PID_OFFSET_BL_EBI] = 0;
        p[SharedMemoryIO.PID_OFFSET_BL_LOADSTATUS] = 0;
        *(ushort*)(p + SharedMemoryIO.PID_OFFSET_BL_RAMAVAIL) = *(ushort*)(p + SharedMemoryIO.PID_OFFSET_POOL_RAMSIZE);
        p[SharedMemoryIO.PID_OFFSET_STATE_EBI] = 0;
        p[SharedMemoryIO.PID_OFFSET_STATE_FLAGS] = (byte)((PidStateFlags)p[SharedMemoryIO.PID_OFFSET_STATE_FLAGS]
            & ~(PidStateFlags.DeviceIsPaused | PidStateFlags.EffectPlaying) | PidStateFlags.ActuatorsEnabled);
        SharedMemoryIO.PidStateEndWrite(view, ref seq);
    }

    /// <summary>driver.c FreeEbi: the block's bit cleared, and the count
    /// lowered only when this call cleared it.</summary>
    private static unsafe void FreeEbi(IntPtr view, byte ebi)
    {
        if (ebi < 1 || ebi > SharedMemoryIO.PID_MAX_EFFECTS) return;
        byte* p = (byte*)view;
        ref int word = ref EffectBit(p, ebi, out int bit);
        if ((Interlocked.And(ref word, ~bit) & bit) != 0) Interlocked.Decrement(ref *(int*)(p + SharedMemoryIO.PID_OFFSET_EBI_COUNT));
    }
}
