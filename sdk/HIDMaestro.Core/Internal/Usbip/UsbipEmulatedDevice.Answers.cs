using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;

namespace HIDMaestro.Internal.Usbip;

// One answer at a time on each IN endpoint. A USB host controller completes
// an endpoint's transfers in order. The answers of this server complete on
// whichever processors the network stack delivers them on, so two that are on
// their way at once can complete in either order, and Windows' HID class
// driver queues a report as its read completes: the older of two would then
// read as the newer. So an answer goes out once the one before it has
// completed, which the host shows by its next read. What waits meanwhile
// goes to that read's elder: the newest frame, or a keyboard's frames and a
// function's messages in order.
internal sealed partial class UsbipEmulatedDevice
{
    /// <summary>The host's reads on one IN endpoint, as they come and are
    /// answered. Guarded by <see cref="_hidLock"/>.</summary>
    private struct AnswerGate
    {
        private static readonly long Ms = Stopwatch.Frequency / 1000;

        private int _most;         // the most reads the host has kept parked here
        private long _firstAt;     // when the first of them came
        private long _answeredAt;  // when the last answer went out

        /// <summary>A read came, and <paramref name="count"/> are parked
        /// now.</summary>
        public void Parked(int count)
        {
            if (count <= _most) return;
            if (_most == 0) _firstAt = Stopwatch.GetTimestamp();
            _most = count;
        }

        /// <summary>The host took a read back, and <paramref name="count"/>
        /// are parked now. The host may keep fewer from here on.</summary>
        public void TookBack(int count)
        {
            _most = count;
            _firstAt = Stopwatch.GetTimestamp();
        }

        public void Answered() => _answeredAt = Stopwatch.GetTimestamp();

        /// <summary>Whether another answer may go out with
        /// <paramref name="count"/> reads parked: every read the host keeps
        /// here is parked again, so none is on its way, or
        /// <paramref name="holdMicros"/> have passed since the last answer. A
        /// host starts with one read and adds its second right after, so a
        /// single read says that only once the endpoint has run for
        /// 20 ms.</summary>
        public readonly bool Open(int count, int holdMicros)
        {
            if (count >= _most && _most > 1) return true;
            long now = Stopwatch.GetTimestamp();
            return (now - _answeredAt) * 1000 >= holdMicros * Ms
                || (count >= _most && now - _firstAt >= 20 * Ms);
        }
    }

    /// <summary>The longest an answer waits for the host's next read: the
    /// shortest time between two reports of a full-speed device.</summary>
    internal static int AnswerHoldMicros = 1000;

    // One for each endpoint number. A device that device_oracle_check builds
    // without its constructor leaves it null, and every answer then goes out
    // at once.
    private readonly AnswerGate[]? _gates = new AnswerGate[16];

    // The IN endpoints, one bit for each number, where an answer waits though
    // a read is parked. The host's next read sends it, or the input pump once
    // the longest wait is over. Written under _hidLock.
    private int _answersHeld;

    /// <summary>Caller holds <see cref="_hidLock"/>.</summary>
    private void NoteParkedLocked(byte endpoint, int count)
    {
        if (_gates != null) _gates[endpoint & 0x0F].Parked(count);
    }

    /// <summary>Caller holds <see cref="_hidLock"/>.</summary>
    private void NoteUnlinkedLocked(byte endpoint, int count)
    {
        if (_gates != null) _gates[endpoint & 0x0F].TookBack(count);
    }

    /// <summary>The reads went with the import or a reset, and nothing waits
    /// for one. Caller holds <see cref="_hidLock"/>.</summary>
    private void ForgetReadsLocked()
    {
        if (_gates != null) Array.Clear(_gates);
        Volatile.Write(ref _answersHeld, 0);
    }

    /// <summary>Whether a read is parked on the endpoint and may be answered
    /// now. Caller holds <see cref="_hidLock"/>.</summary>
    private bool MayAnswerLocked(byte endpoint, int parked) => MayAnswerLocked(endpoint, parked, AnswerHoldMicros);

    /// <summary>The same with a hold of <paramref name="holdMicros"/>. Caller
    /// holds <see cref="_hidLock"/>.</summary>
    private bool MayAnswerLocked(byte endpoint, int parked, int holdMicros) =>
        parked > 0 && (_gates == null || _gates[endpoint & 0x0F].Open(parked, holdMicros));

    /// <summary>The oldest parked read, for an answer that goes out now.
    /// Caller holds <see cref="_hidLock"/>.</summary>
    private uint TakeReadLocked(byte endpoint, Queue<uint> parked)
    {
        NoteAnsweredLocked(endpoint);
        return parked.Dequeue();
    }

    /// <summary>Caller holds <see cref="_hidLock"/>.</summary>
    private void NoteAnsweredLocked(byte endpoint)
    {
        if (_gates != null) _gates[endpoint & 0x0F].Answered();
    }

    /// <summary>Whether an answer waits on the endpoint for the one before
    /// it. Caller holds <see cref="_hidLock"/>.</summary>
    private void SetHeldLocked(byte endpoint, bool held)
    {
        int bit = 1 << (endpoint & 0x0F);
        Volatile.Write(ref _answersHeld, held ? _answersHeld | bit : _answersHeld & ~bit);
    }

    private bool HeldLocked(byte endpoint) => (_answersHeld & (1 << (endpoint & 0x0F))) != 0;

    /// <summary>Wakes the input pump, which then sends what is held once the
    /// longest wait is over.</summary>
    private void WakeInputPump()
    {
        lock (_lifetimeLock)
            if (!_inputWakeClosed && _inputWaitEvent != IntPtr.Zero) SetEvent(_inputWaitEvent);
    }

    /// <summary>Gives the reads parked on IN endpoint
    /// <paramref name="endpoint"/> what waits for them, one answer at a time:
    /// the messages, oldest first, then on the reporting endpoint the
    /// force feedback states and the frames in turns (NextStateLocked). Every
    /// message goes through the endpoint's queue, so none passes an older
    /// one.</summary>
    private void DeliverWaiting(byte endpoint, bool onPump = false)
    {
        var messages = _messages?[endpoint & 0x0F];
        bool frames = endpoint == _primaryInEndpoint;
        if (messages == null && !frames) return;
        while (true)
        {
            uint seq;
            int send, parkedAfter, waitingAfter = 0, state = -1;
            byte[] buffer;
            bool message, held = false;
            UsbipServer.Connection? conn = null;
            lock (_hidLock)
            {
                var parked = frames ? _primaryPending : PendingFor(endpoint);
                message = messages is { Count: > 0 };
                if (frames && !message) state = NextStateLocked(_frameQueue.Count > 0);
                if ((!message && state < 0 && (!frames || _frameQueue.Count == 0)) || parked.Count == 0)
                {
                    SetHeldLocked(endpoint, false);
                    if (message && DeviceOrchestrator.DiagEnabled)
                        DeviceOrchestrator.LogDiag($"usbip message {BusId}: endpoint 0x{endpoint:X2}, {messages!.Count} wait for a read, the oldest {Convert.ToHexString(messages.Peek())}");
                    return;
                }
                held = !MayAnswerLocked(endpoint, parked.Count);
                SetHeldLocked(endpoint, held);
                if (held)
                {
                    seq = 0; send = 0; parkedAfter = 0; buffer = Array.Empty<byte>();
                }
                else
                {
                    seq = TakeReadLocked(endpoint, parked);
                    // No more than the read's URB asked for.
                    if (message)
                    {
                        buffer = messages!.Dequeue();
                        send = TakeInLengthLocked(seq, buffer.Length);
                        waitingAfter = messages.Count;
                    }
                    else if (state >= 0)
                    {
                        buffer = TakeStateLocked(state);
                        send = TakeInLengthLocked(seq, buffer.Length);
                    }
                    else
                    {
                        var frame = _frameQueue.Dequeue();
                        buffer = frame.Buffer;
                        send = TakeInLengthLocked(seq, frame.Length);
                        _stateWentLast = false;
                        NoteCarriedLocked(frame.Seq);
                        FollowWithGuideLocked();
                    }
                    parkedAfter = parked.Count;
                    conn = HoldSendLocked();
                }
            }
            if (held)
            {
                if (!onPump) WakeInputPump();
                return;
            }
            SendHeld(conn, seq, 0, send, buffer.AsSpan(0, send));
            // A frame's buffer goes back once the send has read it.
            if (!message && state < 0) lock (_hidLock) _spareFrames.Push(buffer);
            else if (DeviceOrchestrator.DiagEnabled)
                DeviceOrchestrator.LogDiag($"usbip message {BusId}: endpoint 0x{endpoint:X2} {Convert.ToHexString(buffer)} sent, {parkedAfter} reads more parked, {waitingAfter} messages wait");
        }
    }

    /// <summary>The input pump's turn at what is held on the endpoints in
    /// <paramref name="held"/>: the host has sent no read since.</summary>
    private void DeliverHeld(int held)
    {
        for (int n = 0; held != 0; n++, held >>= 1)
        {
            if ((held & 1) == 0) continue;
            byte endpoint = (byte)(0x80 | n);
            if (_engine is { Protocol.BuildsReports: true } && endpoint == _layoutInEndpoint) DeliverHeldLayout();
            else DeliverWaiting(endpoint, onPump: true);
        }
    }
}
