using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;

namespace HIDMaestro.Internal.Usbip;

/// <summary>One emulated composite USB device behind the USB/IP server
/// (issue #39). Owns the control-transfer state machine, the endpoint
/// dispatch, the pending-URB bookkeeping, and the bridges to the SDK's
/// existing per-controller shared-memory contract, so an
/// <see cref="HIDMaestro.HMController"/> works over this backend without
/// a single change to its own code:
///
/// <list type="bullet">
/// <item>Input: a pump thread waits on Global\HIDMaestroInputEvent&lt;N&gt;
/// (the same event <c>SubmitState</c> signals), seqlock-reads the input
/// section, and builds the wire report exactly as driver.c does: the
/// report is InputReportByteLength bytes, zero-filled, with
/// FirstInputReportId prepended on the legacy path and the extended
/// buffer passed through verbatim when ExtendedReportSize is set, and on a
/// device with an HID interface only at its report's declared length. A
/// read gets no more than its URB asked for.</item>
/// <item>Output: interrupt-OUT transfers and SET_REPORT writes publish to
/// the Global\HIDMaestroOutput&lt;N&gt; ring with driver.c's discipline
/// (reserve Head atomically, fill the slot, fence, publish slot.SeqNo,
/// doorbell last), so <c>HMController.OutputReceived</c> and
/// <c>OutputDecoded</c> fire identically to the UMDF2 path.</item>
/// <item>Feature reads: the profile's answer table
/// (<see cref="FeatureStubTable"/>), the one table the UMDF2 driver serves
/// as well, including the HID_FEATURE_READ ring notification that drives
/// the extendedReport.armOn watcher for an entry that publishes one.</item>
/// <item>Delivery: once a report a read carried is followed by the host's
/// next read on the endpoint, its sequence number goes into the delivery
/// acknowledgement, the driver's half for a UMDF2 controller
/// (driver.c AckInputDeliveredLocked), so a protocol host's replies and a
/// keyboard's reports wait for it on either backend.</item>
/// </list>
///
/// <para>A derived presentation (<see cref="UsbPresentation"/>) plays the
/// UMDF2 driver's half of the shared-memory contract: the data lane goes
/// out as the report <see cref="DeviceOrchestrator.DriverInputReport"/>
/// names, a live feature report is answered from the data lane, GET_STATUS
/// reads the configuration's bmAttributes, and a protocol runs in the
/// controller's protocol host, not here.</para>
///
/// <para>The UMDF2 driver's PID block runs here too
/// (UsbipEmulatedDevice.Pid.cs), by the driver's own rule: for a
/// descriptor that names the PID usage page.</para>
///
/// <para>Isochronous endpoints route to <see cref="UsbAudioEngine"/>;
/// completions come back on the pacing thread and are serialized onto the
/// connection by the server's send lock. A device with none has no audio
/// engine and no audio thread.</para></summary>
internal sealed partial class UsbipEmulatedDevice : IDisposable
{
    public UsbDescriptorSet Descriptors { get; }

    /// <summary>The audio engine, for a device with an isochronous
    /// endpoint. Null for every other device, which starts no audio
    /// thread.</summary>
    public UsbAudioEngine? Audio { get; }
    public string BusId { get; }

    /// <summary>True when the device's descriptors are derived from the
    /// profile (<see cref="UsbPresentation.Derived"/>).</summary>
    internal bool Derived => _derived;
    private readonly bool _derived;

    /// <summary>The presentation the device serves
    /// (<see cref="UsbPresentation"/>).</summary>
    internal UsbPresentation Presentation { get; }

    /// <summary>The length a raw frame must have on this device, 0 for any:
    /// on a device with no HID interface a raw frame is its input report
    /// whole.</summary>
    internal int RawFrameLength { get; }

    // The output reports the device answers or turns into packets
    // (UsbPresentation.OutputPackets), or null, and for each rule the bytes
    // of its replies, built with this device's serial.
    private readonly XusbFunction.OutputPacket[]? _outputPackets;
    private readonly byte[][][]? _ruleReplies;
    // The messages the reporting interface sends when the host sets the
    // configuration (XusbFunction.Function.StartMessages), built the same
    // way, or null.
    private readonly byte[][]? _startMessages;
    // Messages waiting for a read on an IN endpoint, by its address: an
    // answer goes out ahead of any report. Null for a device with none.
    // Guarded by _hidLock.
    // The messages waiting on each IN endpoint, by endpoint number, made at
    // create for a function that sends any.
    private readonly Queue<byte[]>?[]? _messages;

    // What the device's own transport node carries (UsbNodeStamp): for a
    // derived device, whose one HID interface HidUsb runs on the device's
    // node. An authored device's nodes are its own.
    private readonly UsbNodeStamp.Plan _stamp;
    // An output report goes to the ring without its report ID, as the
    // profile's own descriptor, which numbers no reports, has it
    // (ControllerProfile.UnnumberedOutputs).
    private readonly bool _unnumberedOutputs;
    // The device sends an input report when it differs from the last one,
    // as a Bluetooth pad does, where every other derived device sends each
    // frame it is given. xinputhid releases a pad's Guide button at each
    // layout report (SendGuideReport), so a pad that repeated its layout
    // report would never hold it.
    private readonly bool _reportsOnChange;
    // How often the device was re-plugged to bring the node's xinputhid
    // values in line, so a node that will not take them is started as it
    // is, and whether a re-plug is under way.
    private int _stampReplugs;
    private int _stampWorker;
    private volatile bool _stampSettling;

    /// <summary>True from the start the device refused because its node's
    /// xinputhid values did not match the profile until the start it then
    /// answers: the device is re-plugged with the values written in between
    /// (<see cref="TransportReady"/>), so a failed start in that time is no
    /// verdict on the device.</summary>
    internal bool StampSettling => _stampSettling;

    // When the device before this one arrived, the one Windows still had
    // under this one's name as this one was attached. 0 without one.
    private long _priorArrival;

    /// <summary>Called just before the attach. A dispose returns once the
    /// device is unplugged, and Windows takes it out of the tree when its
    /// Plug and Play queue gets there, mostly within 50 ms and seldom after
    /// some hundred. The next device of the same IDs and serial has the same
    /// name.</summary>
    internal void NotePriorLife() =>
        _priorArrival = Descriptors.UsbInstanceId is { } id ? DeviceManager.ArrivalInTree(id) : 0;

    // True for a pad on the GIP function.
    private readonly bool _gip;

    /// <summary>Called just before each attach. Windows starts the device's
    /// children from the records their last life left, so a record another
    /// program's setup changed is set up again first
    /// (<see cref="GipFunction.RefreshChildRecord"/>).</summary>
    internal void RefreshRecords()
    {
        if (_gip && Descriptors.UsbInstanceId is { } id) GipFunction.RefreshChildRecord(id);
    }

    /// <summary>False while the device in the tree under this one's name is
    /// the one before it. Windows keeps no two of one name there, and each
    /// has the time it arrived.</summary>
    internal bool Arrived =>
        _priorArrival == 0 || DeviceManager.ArrivalInTree(Descriptors.UsbInstanceId!) != _priorArrival;

    // Held across each step of a re-plug: the unplug, the write of the
    // node's values, and each attach. The server finds a device by its bus
    // id and Windows finds its record by its serial, and the next controller
    // on the index has both, so a step that ran on after its device was
    // taken off would plug in or unplug that controller's device, or write
    // its record.
    private readonly object _plugGate = new();
    private bool _retired;

    /// <summary>True once the device is being taken off for good
    /// (<see cref="Retire"/>): no step of a re-plug starts any more.</summary>
    internal bool Retired => Volatile.Read(ref _retired);

    /// <summary>Runs one step of a re-plug. False, with the step not run,
    /// once the device is being taken off.</summary>
    internal bool UnlessRetired(Action step)
    {
        lock (_plugGate)
        {
            if (Volatile.Read(ref _retired)) return false;
            step();
            return true;
        }
    }

    /// <summary>The device is being taken off for good. No step of a re-plug
    /// starts from here on, and the one that runs has ended when this
    /// returns, so the unplug that follows finds what it plugged in. An
    /// attach gives up its waits within 250 ms (<see cref="VhciClient.Attach"/>).
    /// An unplug can wait for <see cref="VhciClient.PlugoutWaitMs"/>, so this
    /// waits 45 s, scaled as that is, before the teardown goes on beside it.
    /// A second call returns.</summary>
    internal void Retire()
    {
        Volatile.Write(ref _retired, true);
        if (Monitor.TryEnter(_plugGate, TimeoutScale.Apply(45_000))) Monitor.Exit(_plugGate);
        else if (DeviceOrchestrator.DiagEnabled)
            DeviceOrchestrator.LogDiag($"usbip {BusId}: a step of its re-plug still ran 45 s into its teardown, which goes on beside it");
    }

    /// <summary>The vhci port this device is attached on, 0 while it is
    /// not. The server sets it on every import, the driver's own re-attach
    /// included, which lands on a new port. Detaching goes by location,
    /// never by this number (<see cref="VhciClient.DetachLocation"/>).</summary>
    internal int VhciPort => Volatile.Read(ref _vhciPort);
    private int _vhciPort;

    /// <summary>Called with the new vhci port whenever it changes, for the
    /// owner record, under <see cref="_portLock"/>.</summary>
    internal Action<int>? VhciPortChanged { get; set; }

    /// <summary>Called with the vhci port each time the device is plugged
    /// in on one, the host controller's own re-imports after a drop
    /// included, under <see cref="_portLock"/>. A WinUSB binding sets it to
    /// bind the device again (<see cref="WinUsbBinding"/>).</summary>
    internal Action<int>? Reattached { get; set; }

    // Every change of the vhci port, in memory and in the record, and the
    // release of the connection on a drop, so a port found for an import
    // is never written after the drop that ended it.
    private readonly object _portLock = new();

    /// <summary>The port the create's own attach returned, unless the
    /// import has dropped already.</summary>
    internal void SetVhciPortIfAttached(int port)
    {
        lock (_portLock) if (Volatile.Read(ref _connection) != null) SetVhciPortLocked(port);
    }

    /// <summary>The port the driver plugged <paramref name="connection"/>'s
    /// import into, while that connection still holds the device.</summary>
    internal void SetVhciPortFor(UsbipServer.Connection connection, int port)
    {
        lock (_portLock) if (Volatile.Read(ref _connection) == connection) SetVhciPortLocked(port);
    }

    private void SetVhciPortLocked(int port)
    {
        if (Interlocked.Exchange(ref _vhciPort, port) == port) return;
        try { VhciPortChanged?.Invoke(port); } catch { /* the record is best-effort */ }
        if (port > 0)
            try { Reattached?.Invoke(port); } catch { /* the binding logs its own failures */ }
    }

    /// <summary>Whether <paramref name="connection"/> holds the device.</summary>
    internal bool IsClaimedBy(UsbipServer.Connection connection) => Volatile.Read(ref _connection) == connection;

    /// <summary>True once Dispose has begun. The device answers nothing
    /// after that, so its connection's reader ends the connection.</summary>
    internal bool IsDisposed => _stop;

    /// <summary>The controller's transport index.</summary>
    private readonly int _index;
    public uint Devid { get; }

    private readonly HidReportBuilder _builder;
    private readonly IntPtr _inputView;
    // 2.4.0: the wide frames section, which carries a frame longer than the
    // input section's extended lane (SharedMemoryIO.WriteInputFrame).
    private readonly IntPtr _wideView;
    private readonly IntPtr _outputView;
    private readonly IntPtr _outputEvent;
    private IntPtr _inputWaitEvent;
    // Set once the thread has started, as are the clocks' threads below.
    private readonly Thread? _inputThread;
    private volatile bool _stop;

    // Teardown. StopAndRelease sets _stop under _lifetimeLock, and the input
    // pump reads the input section under it, so no read follows Dispose's
    // return and the controller unmaps the section after that. Each worker
    // thread closes the handles it waits on as it ends, and a clock's event
    // is set from other threads only under this lock while it is still
    // open: a thread Dispose's bounded join gave up on never waits on a
    // closed handle, and a late call from the connection never sets a
    // closed event. No lock is held across consumer code, so Dispose never
    // waits for a handler on the connection's thread. It waits for one on
    // the audio pump (OutFrames) or the audio event thread (ControlChanged,
    // StreamingChanged) only through that thread's bounded join, 500 ms
    // each, so up to a second when both hold a handler.
    private readonly object _lifetimeLock = new();
    // The input pump's wait handle, closed by the pump as it ends.
    private bool _inputWakeClosed;
    // Set under _publishLock: nothing writes the output section after
    // Dispose.
    private bool _outputClosed;

    // The connection's serialized sender; null until attached. Claimed
    // and released with CompareExchange so a racing second import can
    // never steal or clear another connection's ownership.
    private UsbipServer.Connection? _connection;

    private readonly object _hidLock = new();
    // Reports waiting for a read, each in a buffer of _reportCapacity bytes
    // the device keeps: the newest frame alone, or for a keyboard or mouse
    // (_deliverEvery) every frame in order, up to MaxFrameQueue. A buffer
    // goes back to _spareFrames once its read is answered or the queue drops
    // it, so a frame allocates nothing: one buffer for each frame held and
    // one the connection's reader is sending from, two in all for a device
    // that holds one frame and MaxFrameQueue + 1 for a keyboard or mouse,
    // with a few more for what a new import is owed. Guarded by _hidLock.
    private readonly FrameQueue _frameQueue = new();
    private readonly Stack<byte[]> _spareFrames = new();

    /// <summary>The queue above, with the frame that left it last, which is
    /// the one a read carries.</summary>
    private sealed class FrameQueue : Queue<QueuedFrame>
    {
        public QueuedFrame Last;
        public new QueuedFrame Dequeue() => Last = base.Dequeue();

        /// <summary>Takes out the frame at <paramref name="index"/>, counted
        /// from the oldest. The rest keep their order.</summary>
        public QueuedFrame TakeOut(int index)
        {
            QueuedFrame taken = default;
            for (int i = 0, n = Count; i < n; i++)
            {
                var f = base.Dequeue();
                if (i == index) taken = f;
                else Enqueue(f);
            }
            return taken;
        }
    }

    // Windows keeps a key or button down whose keyboard or mouse went away,
    // and lifts it when a device reports it down and then up. So after an
    // import that ended without a plug-out of HIDMaestro's, the next one
    // starts with what the host had (SendStateAgainLocked).
    // _taken is the last report the host's next read confirmed, for each slot
    // of _inputReports, and _carried is the one on its way, with a length of
    // 0 once it is confirmed. They stay out of the queue, which drops a frame
    // when it is full. _kbm is null, and none of this is kept, on any other
    // device and on a touchscreen, touchpad or pen, where one report can be a
    // part of a frame. Guarded by _hidLock.
    private readonly KeyboardMousePacker? _kbm;
    private readonly QueuedFrame[] _taken = Array.Empty<QueuedFrame>();
    private QueuedFrame _carried;

    // The import is owed what the host had, and its reads and the frames
    // written meanwhile wait until Windows reads the collection (StateWaits).
    // _stateReadAt is when the first read came since HID class started the
    // device, 0 before it, and _windowsReads says that the keyboard's LED
    // report has come since. Both stay as they are over a port reset HID
    // class goes on after: its collections stay open.
    // _endedUnasked says that no read has come since an import ended without
    // a plug-out of HIDMaestro's. The first one then waits for Windows on a
    // keyboard with LEDs, and on another device if a key or button is down by
    // then, pressed while the device was away.
    // _stateFrames counts what the import was owed and is still in the
    // queue, at its head.
    private bool _endedUnasked;
    private volatile bool _stateOwed;
    private long _stateReadAt;
    private volatile bool _windowsReads;
    private int _stateFrames;

    // HID class reads a device as soon as it starts, and a report that comes
    // before a driver has opened the collection is lost. On an idle ARM64 PC,
    // over 20 dropped connections of each device, a keyboard's LED report
    // came at most 14 ms after the import's first read, and no report sent
    // after it was lost. This is the longest wait for it, with room for a PC
    // whose cores are all busy.
    internal const int LedWaitMs = 1000;
    // The wait of a mouse and of a keyboard with no LEDs, which get no such
    // report. A mouse lost what it sent on the first read in 19 of the 20,
    // and nothing it sent 10.5 ms after it or later.
    internal const int ReadWaitMs = 500;
    // Parked interrupt-IN URBs, keyed by endpoint address (issue #56). A
    // composite with more than one interrupt-IN endpoint must never answer
    // one endpoint's read with another endpoint's data: the Steam Deck
    // persona's keyboard and mouse interfaces poll their own endpoints
    // forever while only the controller endpoint has frames, and a single
    // shared queue would have handed a 64-byte controller report to the
    // 8-byte keyboard pipe.
    private readonly Dictionary<byte, Queue<uint>> _pendingInterruptIn = new();
    // The latest report of each input report the descriptor declares, for
    // GET_REPORT(Input), copied in place: a report never sent reads as its
    // ID and zeros, and the one a derived device's program fills as the
    // device at rest. _inputSlot maps a report ID to its slot, -1 for one the
    // descriptor does not declare. Guarded by _hidLock.
    private readonly byte[][] _inputReports;
    private readonly int[] _inputReportLength;
    // On a pad that reports on change, whether this import got what the slot
    // holds, or has it waiting for a read. Before the first report a slot
    // holds the pad at rest or zeros, which no host has got. Guarded by
    // _hidLock.
    private readonly bool[] _inputReportGiven;
    private readonly int[] _inputSlot = new int[256];
    private readonly bool _inputReportIds;
    // Each input report's declared length by report ID, 0 for an ID with
    // none, the driver's InputLengths (driver.c ExtendedFrameDeclared), or
    // null for a device with no HID interface, whose frame sizes its own
    // report. _declaredUsesIds: the descriptor's report IDs, as the driver's
    // UsesReportIds.
    private readonly int[]? _declaredInputLength;
    private readonly bool _declaredUsesIds;
    private uint _lastSharedSeqNo;

    // On a device with no HID interface, the length of its extended report,
    // which a data-only frame fills since no descriptor sizes one. 0 on
    // every other device, whose descriptor gives the length.
    private readonly int _ownReportSize;
    // The longest report the input section yields: the builder's report,
    // or an extended report.
    private readonly int _reportCapacity;
    // The input pump's report, rebuilt from the section for each frame.
    // Only the pump touches it.
    private readonly byte[] _pumpReport;
    // The data stage of a control reply the device builds for one request,
    // an input report copied from its slot or a layout built now. Only the
    // connection's reader touches it, and it serves one control transfer at
    // a time (FeatureStubTable's answer buffer relies on the same).
    private readonly byte[] _controlReply;
    // The setup packets the diag log has a line for, since this import or
    // the last port reset. Null while HIDMAESTRO_DIAG is off. Only the
    // connection's reader touches it.
    private HashSet<ulong>? _loggedSetups;

    private readonly struct QueuedFrame
    {
        public readonly byte[] Buffer;
        public readonly int Length;
        public readonly uint Seq;
        public QueuedFrame(byte[] buffer, int length, uint seq) { Buffer = buffer; Length = length; Seq = seq; }
    }

    // The data-lane report a derived device sends, as the UMDF2 driver is
    // given it (DeviceOrchestrator.DriverInputReport): its length on the
    // wire, report ID included, and the ID. A length of 0 is a device with
    // no such rule, built without its constructor by a check, which keeps
    // the report builder's.
    private readonly int _dataReportLength;
    private readonly byte _dataReportId;

    // The live feature report, its ID plus one, as the driver's
    // LiveFeatureReport value reads, 0 for none: the feature report whose
    // answer is the data lane (driver.c:2001-2009, 3371-3386). Its answer,
    // guarded by _hidLock, and the pump's copy of the lane from the frame
    // it read.
    private readonly int _liveFeatureReport;
    private readonly bool _usesReportIds;
    private readonly byte[]? _liveFeature;
    private int _liveFeatureSize;
    private readonly byte[]? _pumpFeature;
    private int _pumpFeatureSize;
    private bool _pumpExtended;

    // The delivery acknowledgement: the frame a read carried waits for the
    // host's next read on the endpoint, as the driver's waits for HID
    // class's next READ_REPORT (driver.c NoteFrameCompletedLocked). Guarded
    // by _hidLock. _ackSignal: a thread of this SDK waits on the event.
    private bool _ackPending;
    private uint _ackSeq;
    // The acknowledgement section's generation this device announced on
    // (SharedMemoryIO.AnnounceDeviceDelivery). Set in the constructor.
    private long _ackGeneration;
    private readonly bool _ackSignal;

    // Device state.
    private volatile byte _configurationValue;
    // True once the host has set the device up: a read of its serial number
    // then gets the one a real device gives (UsbDescriptorSet.ServesOwnSerial).
    // A port reset and a request for the device descriptor begin a new
    // enumeration, in which Windows reads the serial it names the device by.
    private volatile bool _enumerated;

    private const int MaxFrameQueue = 8;

    // A keyboard or mouse gets every report in order, as the HID path's
    // acknowledgement delivers it (ControllerProfile.DeliversEveryReport):
    // a press and its release are two reports, and relative motion adds up.
    // Any other device holds one frame for the read to come, its newest: an
    // endpoint carries the firmware's current report, and the HID path's
    // driver keeps one frame for a read (driver.c ProcessSharedInput).
    private readonly bool _deliverEvery;

    /// <summary>The interrupt-IN endpoint on the primary HID interface, or
    /// on the report interface of a device with none
    /// (<see cref="UsbDescriptorSet.HasHidInterface"/>): the one the input
    /// pump feeds. Any other interrupt-IN endpoint belongs to a secondary
    /// HID interface and simply parks its reads.</summary>
    private readonly byte _primaryInEndpoint;

    /// <summary>The parked reads of <see cref="_primaryInEndpoint"/>, the
    /// queue <see cref="_pendingInterruptIn"/> holds for it. Guarded by
    /// <see cref="_hidLock"/>.</summary>
    private readonly Queue<uint> _primaryPending;

    /// <summary>The answers the device gives on request (issue #56, design
    /// note mechanism 4), compiled for this controller: plain entries by
    /// report ID, message entries by the last SET on their report, which the
    /// table keeps itself. Null for a profile with none.</summary>
    private readonly FeatureStubTable? _stubs;

    /// <summary>The feature answers this device serves, compiled at its
    /// create. A check reads the served bytes off them.</summary>
    internal FeatureStubTable? FeatureAnswers => _stubs;

    // Buffer lengths of parked bulk IN reads, by seqnum, for a protocol
    // whose replies go out on a bulk IN endpoint. The seqnums park in
    // _pendingInterruptIn beside the interrupt reads, which is where
    // HandleUnlink looks.
    private readonly System.Collections.Generic.Dictionary<uint, int> _parkedBulkLength = new();
    private int _bulkReadsCanceled;

    // Buffer lengths of parked interrupt IN reads, by seqnum: an answer
    // carries at most the bytes its URB asked for. Guarded by _hidLock.
    private readonly Dictionary<uint, int> _parkedInLength = new();

    /// <summary>An interrupt IN read parked on its endpoint, with the
    /// length its URB asked for. Caller holds <see cref="_hidLock"/>.</summary>
    private void ParkInLocked(byte epAddr, uint seqnum, int transferLength)
    {
        var parked = PendingFor(epAddr);
        parked.Enqueue(seqnum);
        NoteParkedLocked(epAddr, parked.Count);
        _parkedInLength[seqnum] = Math.Max(0, transferLength);
    }

    /// <summary>How much of a <paramref name="length"/>-byte answer the
    /// parked read <paramref name="seqnum"/> takes: no more than its URB
    /// asked for. Caller holds <see cref="_hidLock"/>.</summary>
    private int TakeInLengthLocked(uint seqnum, int length) =>
        _parkedInLength.Remove(seqnum, out int want) ? Math.Min(length, want) : length;

    /// <summary>Bulk IN reads a host gave up on before a reply came. A host
    /// that only reads after a command, as SDL does, never adds to
    /// this.</summary>
    internal int BulkReadsCanceled => Volatile.Read(ref _bulkReadsCanceled);

    // Diagnostic (HIDMAESTRO_DIAG_READS=<path>): who actually reads us.
    // A consumer that claims the device but never submits an interrupt-IN
    // URB on the controller endpoint cannot see input no matter what the
    // send side does, and nothing else in the stack reveals that.
    private static readonly string? DiagPath =
        Environment.GetEnvironmentVariable("HIDMAESTRO_DIAG_READS");
    private readonly Dictionary<byte, long> _readsPerEp = new();
    private int _diagLastId = -1;

    /// <summary>One line of the read diagnostic, with the time to the
    /// millisecond.</summary>
    private void DiagLine(string text)
    {
        try { UserLog.Append(DiagPath!, $"[{DateTime.Now:HH:mm:ss.fff}] {BusId} {text}{Environment.NewLine}"); }
        catch { }
    }
    private readonly Dictionary<byte, long> _completionsPerEp = new();
    private long _diagLastDump;

    private Queue<uint> PendingFor(byte epAddr)
    {
        if (!_pendingInterruptIn.TryGetValue(epAddr, out var q))
        {
            q = new Queue<uint>();
            _pendingInterruptIn[epAddr] = q;
        }
        return q;
    }

    /// <summary>The bus id the server exports a transport index under.</summary>
    internal static string BusIdFor(int index) => $"1-{index + 1}";

    public UsbipEmulatedDevice(ControllerProfile profile, int index, DeviceIdentity? identity = null)
    {
        _index = index;
        var presentation = UsbPresentation.Resolve(profile);
        Presentation = presentation;
        _derived = presentation.Derived;
        _gip = profile.ReportsOnGipInterface;
        _stamp = _derived ? UsbNodeStamp.For(profile) : default;
        _unnumberedOutputs = _derived && profile.UnnumberedOutputs;
        _reportsOnChange = _derived && profile.XinputhidOnTransport;
        _outputPackets = presentation.OutputPackets;
        Descriptors = new UsbDescriptorSet(profile, index, identity);
        if (presentation.Function is { } function)
        {
            string? serial = Descriptors.SerialString;
            byte subType = presentation.SubType;
            ushort? revision = XusbAnswers.OwnRevisionOf(XInputPresentation.Resolve(profile).Spec);
            bool replies = false;
            _ruleReplies = new byte[function.OutputPackets.Length][][];
            for (int r = 0; r < _ruleReplies.Length; r++)
            {
                var messages = function.OutputPackets[r].Replies;
                _ruleReplies[r] = new byte[messages.Length][];
                for (int m = 0; m < messages.Length; m++) _ruleReplies[r][m] = XusbFunction.Bytes(messages[m], serial, subType, revision);
                replies |= messages.Length > 0;
            }
            _startMessages = new byte[function.StartMessages.Length][];
            for (int m = 0; m < _startMessages.Length; m++) _startMessages[m] = XusbFunction.Bytes(function.StartMessages[m], serial, subType, revision);
            if (_startMessages.Length > 0 || replies)
            {
                _messages = new Queue<byte[]>?[16];
                foreach (var kv in Descriptors.Endpoints)
                    if (kv.Value is { TransferType: 3, IsIn: true } e) _messages[e.Address & 0x0F] = new Queue<byte[]>();
            }
        }
        BusId = BusIdFor(index);
        // Before any section or thread exists, so a profile whose protocol
        // does not fit its descriptors is refused with nothing to undo. A
        // device that builds its reports binds its layouts here: to the
        // kernels generated from the catalog's JSON, or to the interpreter.
        // A derived device's protocol is the UMDF2 form, which names no
        // endpoint: the controller's protocol host runs it, behind the input
        // section, as it does behind the UMDF2 driver.
        LayoutRunner? runner = null;
        if (!_derived && CompiledProtocol.Compile(profile, Descriptors) is { } protocol)
        {
            runner = ProgramBinder.BindLayouts(protocol.Model);
            _engine = new ProtocolEngine(protocol, Descriptors.SerialString, index, runner);
            // A device that builds its reports starts from a pad at rest.
            if (protocol.BuildsReports) _engine.SetStateBlock(profile.StateBlockAtRest());
        }
        _stubs = FeatureStubTable.From(profile, index, Descriptors.SerialString, Descriptors.SerialVariant);
        // The PID block (UsbipEmulatedDevice.Pid.cs), for a descriptor with
        // PID reports, by the driver's own rule.
        _pidCandidate = PidCandidatesFor(profile.GetDescriptorBytes());
        _primaryInEndpoint = 0;
        foreach (var kv in Descriptors.Endpoints)
        {
            var ep = kv.Value;
            if (ep.TransferType == 3 && ep.IsIn && ep.InterfaceNumber == Descriptors.HidInterfaceNumber)
            {
                _primaryInEndpoint = ep.Address;
                break;
            }
        }
        // The input pump's queue, found once rather than per frame.
        _primaryPending = PendingFor(_primaryInEndpoint);
        Devid = (1u << 16) | (uint)(index + 1);

        _builder = profile.GetOrBuildReportBuilder();
        // A derived device whose descriptor sends the Guide button in a
        // report of its own queues that report on its IN endpoint
        // (SendGuideReport).
        if (_derived && _messages == null && _builder.GuideReport != null && _primaryInEndpoint != 0)
        {
            _messages = new Queue<byte[]>?[16];
            _messages[_primaryInEndpoint & 0x0F] = new Queue<byte[]>();
        }
        // As DeviceOrchestrator.WaitsOnDelivery decides it for the HID path.
        _deliverEvery = profile.HasDescriptor && profile.DeliversEveryReport(profile.GetOrBuildKeyboardMousePacker());
        if (_derived)
        {
            var (dataId, dataLength, _) = DeviceOrchestrator.DriverInputReport(profile);
            _dataReportId = dataId;
            _dataReportLength = dataLength;
            _usesReportIds = profile.GetOrBuildReportMap().UsesReportIds;
            if (profile.Protocol != null && profile.GetOrCompileModel().LiveFeatureIds is { Length: > 0 } live)
            {
                _liveFeatureReport = live[0] + 1;
                _liveFeature = new byte[SharedMemoryIO.DATA_CAPACITY];
                _pumpFeature = new byte[SharedMemoryIO.DATA_CAPACITY];
            }
        }
        // The driver's AckSignal: a protocol host waits for its replies, and
        // a keyboard or mouse writer for every report.
        _ackSignal = _deliverEvery || (_derived && profile.Protocol != null);
        // A device with no HID interface has no descriptor to size its report
        // by: a data frame fills its extended report, whole. The XUSB
        // function's profile has a HID descriptor, the UMDF2 backend's, which
        // sizes nothing here.
        _ownReportSize = !Descriptors.HasHidInterface && presentation.Report is { Size: > 0 } sized ? sized.Size : 0;
        RawFrameLength = _ownReportSize;
        int expectedSize = _ownReportSize > 0 ? _ownReportSize
            : _dataReportLength > 0 ? _dataReportLength
            : _builder.InputReportByteSize > 0 ? _builder.InputReportByteSize : 17;
        // 2.4.0: every declared input report whole, the widest of a
        // touchscreen's included, which the wide frames section carries.
        int widest = _ownReportSize;
        foreach (var (_, size) in _builder.InputReports) widest = Math.Max(widest, size);
        _reportCapacity = Math.Max(Math.Max(expectedSize, SharedMemoryIO.EXTENDED_DATA_CAPACITY), widest);
        _pumpReport = new byte[_reportCapacity];
        // One slot per declared input report, and one for the builder's
        // report when the descriptor declares none the parser read.
        var declared = _ownReportSize > 0
            ? new[] { (Id: presentation.Report!.ReportIdByte, ByteSize: _ownReportSize) }
            : _builder.InputReports.Count > 0
            ? _builder.InputReports
            : new[] { (Id: _builder.InputReportId, ByteSize: _builder.InputReportByteSize) };
        _inputReportIds = declared[0].Id != 0;
        Array.Fill(_inputSlot, -1);
        _inputReports = new byte[declared.Count][];
        _inputReportLength = new int[declared.Count];
        _inputReportGiven = new bool[declared.Count];
        for (int r = 0; r < declared.Count; r++)
        {
            _inputReports[r] = new byte[_reportCapacity];
            _inputReports[r][0] = declared[r].Id;
            _inputReportLength[r] = Math.Clamp(declared[r].ByteSize, 1, _reportCapacity);
            _inputSlot[declared[r].Id] = r;
        }
        if (_deliverEvery && profile.GetOrBuildKeyboardMousePacker() is { HasTouch: false, HasPen: false } kbm)
        {
            _kbm = kbm;
            _taken = new QueuedFrame[declared.Count];
            for (int r = 0; r < declared.Count; r++) _taken[r] = new QueuedFrame(new byte[_reportCapacity], 0, 0);
            _carried = new QueuedFrame(new byte[_reportCapacity], 0, 0);
        }
        // Until its first frame a derived device is at rest. Zeros would put
        // its sticks in a corner and press the pedals of a wheel that counts
        // them down.
        if (_derived && profile.Protocol == null && _builder.AxisFields.Count > 0
            && _inputSlot[_builder.InputReportId] is int layoutSlot and >= 0
            && _inputReportLength[layoutSlot] == _builder.InputReportByteSize)
            profile.ReportAtRest().CopyTo(_inputReports[layoutSlot], 0);
        if (_pidCandidate != null && PidStateInput.Find(profile.GetOrBuildReportMap()) is { } pidState
            && _inputSlot[pidState.ReportId] is int stateSlot and >= 0)
        {
            _pidStateInput = pidState;
            _pidStateSlot = stateSlot;
            // The device sends the state by itself, on its IN endpoint
            // (SendPidState).
            if (_primaryInEndpoint != 0)
            {
                _messages ??= new Queue<byte[]>?[16];
                _messages[_primaryInEndpoint & 0x0F] ??= new Queue<byte[]>();
            }
        }
        if (Descriptors.HasHidInterface && _builder.InputReports.Count > 0)
        {
            _declaredInputLength = new int[256];
            foreach (var (id, size) in _builder.InputReports) _declaredInputLength[id] = size;
            _declaredUsesIds = profile.GetOrBuildReportMap().UsesReportIds;
        }
        // A device that sends its extended report from power-on answers
        // GET_REPORT(Input) with it from the first request, so until a frame
        // comes its slot holds that report of a pad at rest, encoded as
        // SubmitState encodes one. A device with no HID interface has to
        // ([MS-XUSBI] 2.2.8.2). So does a pad that sends that report once a
        // program has asked for it, a DualShock 4 or DualSense on Bluetooth:
        // zeros would be both sticks in a corner and an empty battery. One
        // whose protocol builds its reports asks the engine.
        var extended = !Descriptors.HasHidInterface ? presentation.Report
                     : profile.Protocol == null ? profile.ExtendedReport : null;
        if (extended is { } atRest && (atRest.AlwaysArmed || atRest.ArmOn is { Count: > 0 })
            && atRest.Size <= _reportCapacity && _inputSlot[atRest.ReportIdByte] is int restSlot and >= 0)
        {
            var rest = new HMGamepadState();
            VendorBlobCodec.EncodeInput(atRest, in rest, 0.5f, 0.5f, 0.5f, 0.5f, 0f, 0f,
                                        _inputReports[restSlot], new VendorBlobCodec.EncoderState { NoBatteryYet = true });
            _inputReportLength[restSlot] = atRest.Size;
        }

        try
        {
            // The device clock owns a timer and an event, which the catch
            // releases if anything after this throws.
            if (runner != null) CreateLayoutClock(runner);
            _controlReply = new byte[Math.Max(Math.Max(_reportCapacity, _layoutReport.Length),
                                              _engine?.ReportCapacity ?? 0)];

            // Sections and events first, so both this device and the
            // HMController constructed after it see the same objects.
            _inputView = SharedMemoryIO.EnsureInputMapping(index);
            _wideView = SharedMemoryIO.WideView(index);
            _outputView = SharedMemoryIO.EnsureOutputMapping(index);
            SharedMemoryIO.MarkOutputStart(index);
            if (_pidCandidate != null) SharedMemoryIO.PreparePidState(index, profile);
            _outputEvent = SharedMemoryIO.EnsureOutputEvent(index);
            _inputWaitEvent = SharedMemoryIO.OpenInputEventForWait(index);

            if (presentation.HasIsochronous)
                Audio = new UsbAudioEngine(profile, CompleteIsoOnWire, AnswerIsoUnlink);
            _ackGeneration = SharedMemoryIO.AnnounceDeviceDelivery(index);

            var input = new Thread(InputPumpLoop)
            {
                IsBackground = true,
                Name = $"HMUsbipInput_{index}",
                Priority = ThreadPriority.AboveNormal,
            };
            input.Start();
            _inputThread = input;
            AfterInputPumpStart?.Invoke(index);

            // A device that builds its reports sends them on its own clock.
            _layoutClock?.Start();

            // A device that sends the SDK's report on a declared protocol
            // answers its IN endpoint on the host's poll clock
            // (UsbipEmulatedDevice.Protocol.cs).
            if (_engine is { Protocol.BuildsReports: false, Protocol.InputEndpoint: > 0 })
                StartProtocolClock();
        }
        catch
        {
            // Nothing outside holds this device yet, so nobody disposes
            // it. Its threads stop here, before the caller unmaps the
            // sections the input pump reads.
            StopAndRelease(Timeout.Infinite);
            throw;
        }
    }

    /// <summary>Claim this device for one connection. A second import
    /// while attached is refused ST_DEV_BUSY by the server.</summary>
    public bool TryClaimConnection(UsbipServer.Connection connection)
    {
        // A device disposed after the server found it is gone.
        if (_stop) return false;
        if (Interlocked.CompareExchange(ref _connection, connection, null) != null)
            return false;
        if (_stop)
        {
            Interlocked.CompareExchange(ref _connection, null, connection);
            return false;
        }
        // Attach is power-on for a declared protocol's state, and for the
        // messages a function had waiting.
        ResetLayoutState();
        ResetProtocolState();
        NewImportHasNoRestart();
        if (_messages != null)
        {
            lock (_hidLock) foreach (var q in _messages) q?.Clear();
            // A function that announces itself, as a receiver announces the
            // pad on its first slot, sends its start messages on the
            // reporting interface's first reads. Windows reads that
            // endpoint once the device is configured.
            if (_startMessages is { Length: > 0 } start)
                foreach (var m in start) QueueMessage(_primaryInEndpoint, m);
            QueuePidStateAtAttach();
        }
        // A pad that reports on change has sent this import nothing yet.
        lock (_hidLock)
            if (_lastSharedSeqNo != 0 && _frameQueue.Count == 0) QueueLastReportLocked();
        // Set before the import's reply goes out, on the reader that then
        // serves the import's requests.
        _loggedSetups = DeviceOrchestrator.DiagEnabled ? new HashSet<ulong>() : null;
        return true;
    }

    /// <summary>The connection's reader thread, as it ends. Dispose can be
    /// running on another thread: a controller's teardown plugs the device
    /// out first, which closes the socket (UsbipBackendHandle.Dispose).
    /// Everything here is either managed state or a write Dispose has
    /// closed off.</summary>
    public void DetachConnection(UsbipServer.Connection connection)
    {
        if (_stop) return; // Dispose released the device already
        if (Volatile.Read(ref _connection) != connection)
            return; // a different connection owns the device
        // The import is gone with its connection. Its reads, the frames
        // queued for them and the protocol state go while the connection
        // still holds the device: a new import claims it only once it is
        // let go, so nothing the new import parks is cleared here.
        // Its audio streams end with it, and the program hears of it now.
        Audio?.Clear();
        ResetAltSettings();
        lock (_hidLock)
        {
            // After a plug-out of HIDMaestro's nothing is sent again, except
            // what an earlier end left owed.
            if (_kbm != null && !connection.EndsWithPlugout)
            {
                _endedUnasked = true;
                if (MayHoldLocked()) _stateOwed = true;
            }
            _stateReadAt = 0;
            _windowsReads = false;
            foreach (var q in _pendingInterruptIn.Values) q.Clear();
            _parkedInLength.Clear();
            ForgetReadsLocked();
            ClearFrameQueue();
            if (_reportsOnChange) Array.Clear(_inputReportGiven);
            _ackPending = false;
        }
        ResetLayoutState();
        ResetProtocolState();
        // Cleared and released under one lock, so neither the next
        // import's port nor this one's is ever overwritten by the other.
        lock (_portLock)
        {
            if (Volatile.Read(ref _connection) != connection) return;
            SetVhciPortLocked(0);
            Interlocked.Exchange(ref _connection, null);
        }
    }

    // ── Input pump: shared section → interrupt IN ────────────────────────

    private void InputPumpLoop()
    {
        try
        {
            InputPump();
        }
        finally
        {
            // Under the lock, so StopAndRelease never sets a closed handle.
            lock (_lifetimeLock) _inputWakeClosed = true;
            if (_inputWaitEvent != IntPtr.Zero) CloseHandle(_inputWaitEvent);
        }
    }

    private void InputPump()
    {
        var failures = new LoopFailures();
        bool heldAfter = false;
        while (!_stop)
        {
            failures.NextPass();
            try
            {
                // What the last pass's frame did not replace.
                if (heldAfter)
                {
                    heldAfter = false;
                    DeliverHeld(MayGoOut(Volatile.Read(ref _answersHeld)));
                }
                if (_inputWaitEvent != IntPtr.Zero)
                {
                    // A wait that fails returns at once, and with no new
                    // frame the pass would go round again at once. The pump
                    // sleeps instead, 1 ms doubling up to the poll it runs
                    // with no event, then reads the section all the same.
                    // The error is read before the test hook runs.
                    BeforeInputWait?.Invoke(this);
                    // An answer that waits for the one before it goes out
                    // from here if the host sends no read in the meantime.
                    uint woke = WaitForSingleObject(_inputWaitEvent, Volatile.Read(ref _answersHeld) != 0 ? 1u : 500u);
                    int waitError = woke == WAIT_FAILED ? Marshal.GetLastPInvokeError() : 0;
                    AfterInputWait?.Invoke(this, woke);
                    if (woke == WAIT_FAILED)
                        Thread.Sleep(failures.WaitFailed(waitError, PollMs));
                }
                else
                    Thread.Sleep(PollMs);
                if (_stop) break;

                if (DiagPath != null)
                {
                    long now = Environment.TickCount64;
                    if (now - _diagLastDump > 2000)
                    {
                        _diagLastDump = now;
                        try
                        {
                            // Build the line under the lock, which the counters
                            // need, then release it before the write. The write
                            // impersonates the user and touches the disk
                            // (UserLog.Append), neither of which belongs under
                            // the lock the send path takes.
                            string line;
                            lock (_hidLock)
                            {
                                var sb = new System.Text.StringBuilder();
                                sb.Append($"[{DateTime.Now:HH:mm:ss}] primaryEp=0x{_primaryInEndpoint:X2} reads:");
                                foreach (var kv in _readsPerEp) sb.Append($" 0x{kv.Key:X2}={kv.Value}");
                                sb.Append("  completions:");
                                foreach (var kv in _completionsPerEp) sb.Append($" 0x{kv.Key:X2}={kv.Value}");
                                sb.Append($"  queued={_frameQueue.Count}");
                                foreach (var kv in _pendingInterruptIn)
                                    sb.Append($" parked[0x{kv.Key:X2}]={kv.Value.Count}");
                                // A reply waiting beside a parked read is one
                                // the device owes and has not sent.
                                if (_engine != null)
                                    sb.Append($"  replyWaiting={_engine.ReplyWaiting} reportOwed={_reportOwed}");
                                line = sb.ToString();
                            }
                            // Written as the user: the path comes from the
                            // environment, and the SDK runs elevated. Every
                            // device of every program appends its line whole
                            // at the log's end.
                            UserLog.Append(DiagPath, line + Environment.NewLine);
                        }
                        catch { }
                    }
                }
                int length;
                bool fresh, extended;
                lock (_lifetimeLock)
                {
                    if (_stop) break;
                    fresh = TryReadInputFrame(_pumpReport, out length, out extended);
                }
                if (Volatile.Read(ref _answersHeld) is int held and not 0)
                {
                    // A new frame takes the place of one that waits, before
                    // the parked read is spent on the older one. A keyboard
                    // or mouse sends every report, and a reply goes ahead of a
                    // report, so on those what waits goes first.
                    if (fresh && (_stateOwed || (!_deliverEvery && !RepliesOnLayoutEndpoint))) heldAfter = true;
                    else DeliverHeld(MayGoOut(held));
                }
                if (!fresh) continue;
                var report = new ReadOnlySpan<byte>(_pumpReport, 0, length);

                // With a live feature report the data lane is that report's
                // answer, never an input report, and a frame that carries
                // nothing else only replaces the answer (driver.c:2001-2009).
                if (_liveFeature != null)
                {
                    lock (_hidLock)
                    {
                        _pumpFeature.AsSpan(0, _pumpFeatureSize).CopyTo(_liveFeature);
                        _liveFeatureSize = _pumpFeatureSize;
                    }
                    if (!_pumpExtended) continue;
                }

                // A device that builds its reports sends nothing from here.
                // The frame is the state block its own clock builds the next
                // report from.
                if (_engine is { Protocol.BuildsReports: true })
                {
                    _engine.SetStateBlock(report);
                    SubmitLayoutReport();
                    continue;
                }

                // A declared protocol that sends the SDK's report sends
                // nothing from here either. The frame is the report its next
                // host poll gets.
                if (_engine is { Protocol.InputEndpoint: > 0 })
                {
                    _engine.SetReport(report, System.Diagnostics.Stopwatch.GetTimestamp(),
                                      Volatile.Read(ref _protocolClockOrigin));
                    continue;
                }

                // The last report stands for the reads and for
                // GET_REPORT(Input) when an extended frame is not sent.
                if (extended && !SendsExtendedFrame(report[0], length))
                    continue;

                uint seq = 0;
                int send = length;
                bool answer = false;
                bool behind = false;
                UsbipServer.Connection? conn = null;
                lock (_hidLock)
                {
                    int slot = _inputSlot[_inputReportIds && length > 0 ? report[0] : 0];
                    // A pad that reports on change sends a report once: a
                    // frame equal to the last one is not sent again. The
                    // first one goes out also with the pad at rest.
                    if (_reportsOnChange && slot >= 0)
                    {
                        if (_inputReportGiven[slot] && _inputReportLength[slot] == length
                            && report[..length].SequenceEqual(_inputReports[slot].AsSpan(0, length)))
                            continue;
                        _inputReportGiven[slot] = true;
                    }
                    if (slot >= 0)
                    {
                        report.CopyTo(_inputReports[slot]);
                        _inputReportLength[slot] = length;
                        if (slot == _pidStateSlot) _pidStateSent = true;
                    }
                    var pending = _primaryPending;
                    if (DiagPath != null && extended && length > 0 && report[0] != _diagLastId)
                    {
                        _diagLastId = report[0];
                        DiagLine($"pump: frame seq {_lastSharedSeqNo} starts {Convert.ToHexString(report[..Math.Min(2, length)])}, {(pending.Count > 0 ? "answers a parked read" : _frameQueue.Count > 0 ? "replaces the frame no read took" : "waits for a read")}");
                    }
                    // A message goes ahead of any report, and a keyboard's
                    // or mouse's reports go in order. On any other device
                    // this frame replaces one that still waits.
                    bool ahead = _messages?[_primaryInEndpoint & 0x0F] is { Count: > 0 } || (_deliverEvery && (_frameQueue.Count > 0 || _stateOwed));
                    if (!ahead && MayAnswerLocked(_primaryInEndpoint, pending.Count))
                    {
                        ClearFrameQueue();
                        seq = TakeReadLocked(_primaryInEndpoint, pending);
                        send = TakeInLengthLocked(seq, length);
                        answer = true;
                        CountPrimaryCompletionLocked();
                        NoteCarriedLocked(_lastSharedSeqNo, report);
                        conn = HoldSendLocked();
                        behind = FollowWithGuideLocked();
                    }
                    else
                    {
                        // No read may be answered now. The frame takes over
                        // the buffer of the frame no read took, which it
                        // replaces, or for a keyboard or mouse the buffer of
                        // the frame a full queue drops.
                        behind = pending.Count > 0 && !_stateOwed;
                        int full = _deliverEvery ? MaxFrameQueue : 1;
                        byte[] buffer = _frameQueue.Count >= full ? (full > 1 ? DropFrameLocked(report) : _frameQueue.Dequeue().Buffer)
                            : _spareFrames.Count > 0 ? _spareFrames.Pop()
                            : new byte[_reportCapacity];
                        report.CopyTo(buffer);
                        _frameQueue.Enqueue(new QueuedFrame(buffer, length, _lastSharedSeqNo));
                    }
                }
                if (answer) SendHeld(conn, seq, 0, send, report[..send]);
                // What waits for its turn behind this report, or this report
                // itself behind another.
                if (behind) DeliverWaiting(_primaryInEndpoint, onPump: true);
            }
            catch (Exception e)
            {
                // A pass that throws does not end the pump. The SDK's
                // per-frame SetEvent redelivers within one frame interval.
                // The pump sleeps before the next pass, 1 ms doubling up to
                // the poll, so a pass that throws on every frame settles at
                // one a poll.
                Thread.Sleep(failures.Threw(e, PollMs));
            }
        }
    }

    /// <summary>Whether an extended frame of <paramref name="length"/> bytes
    /// whose first byte is <paramref name="firstByte"/> goes out: on a device
    /// with an HID interface only at the declared length of the input report
    /// that byte names, or without report IDs of the one input report, as
    /// driver.c ExtendedFrameDeclared lets one out. A device that builds its
    /// reports, or sends the SDK's report on a declared protocol's endpoint,
    /// takes the frame as its state and sends what its protocol says.</summary>
    internal bool SendsExtendedFrame(byte firstByte, int length) =>
        _engine is { Protocol.BuildsReports: true } or { Protocol.InputEndpoint: > 0 }
        || _declaredInputLength is not { } declared
        || declared[_declaredUsesIds ? firstByte : 0] == length;

    /// <summary>A read is answered with the frame written with
    /// <paramref name="seq"/>, which left the queue last. Its
    /// acknowledgement waits for the host's next read. Caller holds
    /// <see cref="_hidLock"/>.</summary>
    private void NoteCarriedLocked(uint seq) =>
        NoteCarriedLocked(seq, _frameQueue.Last.Buffer.AsSpan(0, _frameQueue.Last.Length));

    /// <summary>The same for a frame that went past the queue.</summary>
    private void NoteCarriedLocked(uint seq, ReadOnlySpan<byte> report)
    {
        _ackPending = true;
        _ackSeq = seq;
        if (_kbm == null) return;
        if (_stateFrames > 0) _stateFrames--;
        report.CopyTo(_carried.Buffer);
        _carried = new QueuedFrame(_carried.Buffer, report.Length, seq);
    }

    /// <summary>Makes room in the full queue of a keyboard or mouse for
    /// <paramref name="report"/>. The oldest frame goes that a later one of
    /// the same input report follows, so the last frame of each report stays,
    /// and with it a key's release that mouse movement on the same device
    /// would push out. What a new import is owed stays as well. Returns the
    /// buffer. Caller holds <see cref="_hidLock"/>.</summary>
    private byte[] DropFrameLocked(ReadOnlySpan<byte> report)
    {
        int first = Math.Min(_stateFrames, _frameQueue.Count - 1), drop = first, at = 0;
        // Without report IDs every frame is of the same report.
        if (_inputReportIds)
            foreach (var f in _frameQueue)
            {
                if (at++ < first) continue;
                bool followed = report.Length > 0 && report[0] == f.Buffer[0];
                int later = 0;
                foreach (var g in _frameQueue)
                    if (later++ >= at && g.Buffer[0] == f.Buffer[0]) followed = true;
                if (!followed) continue;
                drop = at - 1;
                break;
            }
        return _frameQueue.TakeOut(drop).Buffer;
    }

    /// <summary>Caller holds <see cref="_hidLock"/>.</summary>
    private void CountPrimaryCompletionLocked()
    {
        if (DiagPath != null)
            _completionsPerEp[_primaryInEndpoint] =
                _completionsPerEp.TryGetValue(_primaryInEndpoint, out var cc) ? cc + 1 : 1;
    }

    /// <summary>The pump's poll without an event, in milliseconds, and the
    /// longest wait after a pass that failed. Dispose cannot wake a sleep,
    /// so it is short.</summary>
    private const int PollMs = 4;

    private const uint WAIT_FAILED = 0xFFFFFFFF;

    /// <summary>Seqlock read of the shared input section plus the wire
    /// report build, mirroring driver.c ReadSharedInput + the report
    /// assembly in its worker (driver.c:1240-1296). The report goes into
    /// <paramref name="report"/>, <see cref="_reportCapacity"/> bytes long.</summary>
    private unsafe bool TryReadInputFrame(Span<byte> report, out int length, out bool extended)
    {
        length = 0;
        extended = false;
        IntPtr view = _inputView;
        if (view == IntPtr.Zero) return false;

        // Between the two reads of the sequence number, only the bytes the
        // report takes are copied: the two sizes, then the extended report
        // or the data. A size read while the writer was mid-frame is caught
        // by the sequence check like any other byte, and each length is cut
        // to its region before the copy.
        int expectedSize = _ownReportSize > 0 ? _ownReportSize
            : _dataReportLength > 0 ? _dataReportLength
            : _builder.InputReportByteSize > 0 ? _builder.InputReportByteSize : 17;
        // A report with no HID interface is the frame whole, its report ID
        // its own first byte.
        byte dataReportId = _ownReportSize > 0 ? (byte)0 : _dataReportLength > 0 ? _dataReportId : _builder.InputReportId;
        bool hasReportId = dataReportId != 0;
        int maxData = hasReportId ? Math.Max(expectedSize - 1, 16) : expectedSize;
        if (hasReportId && expectedSize > 1) maxData = expectedSize - 1;
        uint seq1, seq2;
        int retries = 4;
        do
        {
            seq1 = (uint)Marshal.ReadInt32(view, 0);
            Thread.MemoryBarrier();
            int extSize = Unsafe.ReadUnaligned<int>((byte*)view + SharedMemoryIO.EXTENDED_SIZE_OFFSET);
            if (_pumpFeature != null)
            {
                // The data lane whole, for the live feature report's answer,
                // clamped as driver.c KeepLiveFeatureLocked clamps it.
                int lane = Unsafe.ReadUnaligned<int>((byte*)view + 4);
                lane = Math.Clamp(lane, 0, SharedMemoryIO.DATA_CAPACITY);
                new ReadOnlySpan<byte>((byte*)view + SharedMemoryIO.DATA_OFFSET, lane).CopyTo(_pumpFeature);
                _pumpFeatureSize = lane;
                _pumpExtended = extSize > 0 && extSize <= SharedMemoryIO.WIDE_FRAME_CAP;
            }
            if (extSize > 0 && extSize <= SharedMemoryIO.EXTENDED_DATA_CAPACITY)
            {
                new ReadOnlySpan<byte>((byte*)view + SharedMemoryIO.EXTENDED_DATA_OFFSET, extSize).CopyTo(report);
                length = extSize;
                extended = true;
            }
            else if (extSize > SharedMemoryIO.EXTENDED_DATA_CAPACITY)
            {
                // 2.4.0: a frame longer than the extended lane, whole, from the
                // wide frames section, inside the same check of the sequence
                // number (driver.c CopyWideInput). One this pump cannot carry
                // is no frame, never the data lane's report of zeros.
                extended = true;
                IntPtr wide = _wideView;
                if (wide != IntPtr.Zero && extSize <= SharedMemoryIO.WIDE_FRAME_CAP && extSize <= report.Length)
                {
                    new ReadOnlySpan<byte>((byte*)wide + SharedMemoryIO.WIDE_OFFSET_INPUT, extSize).CopyTo(report);
                    length = extSize;
                }
                else length = 0;
            }
            else
            {
                extended = false;
                int dataLen = Unsafe.ReadUnaligned<int>((byte*)view + 4);
                if (dataLen > maxData) dataLen = maxData;
                if (dataLen > SharedMemoryIO.DATA_CAPACITY) dataLen = SharedMemoryIO.DATA_CAPACITY;
                if (dataLen < 0) dataLen = 0;

                // The report is expectedSize bytes, zero past the data.
                var r = report[..expectedSize];
                r.Clear();
                var data = new ReadOnlySpan<byte>((byte*)view + SharedMemoryIO.DATA_OFFSET, dataLen);
                if (hasReportId)
                {
                    r[0] = dataReportId;
                    data[..Math.Min(dataLen, expectedSize - 1)].CopyTo(r[1..]);
                }
                else
                {
                    data.CopyTo(r);
                }
                length = expectedSize;
            }
            Thread.MemoryBarrier();
            seq2 = (uint)Marshal.ReadInt32(view, 0);
        } while ((seq1 != seq2 || (seq1 & 1) != 0) && --retries > 0);
        if (seq1 != seq2 || (seq1 & 1) != 0) { length = 0; return false; }
        if (seq1 == _lastSharedSeqNo) { length = 0; return false; } // no new frame
        // A wide frame this pump could not carry is seen and not sent.
        if (extended && length == 0) { _lastSharedSeqNo = seq1; return false; }
        // The section holds one frame, so a frame written over before this
        // pump read it is gone. With the read diagnostic on, each one is
        // named: a writer adds 2 to the sequence number for each frame.
        if (DiagPath != null && _lastSharedSeqNo != 0 && seq1 - _lastSharedSeqNo > 2)
            DiagLine($"pump: {(seq1 - _lastSharedSeqNo) / 2 - 1} frame(s) written over unread, between seq {_lastSharedSeqNo} and {seq1}");
        _lastSharedSeqNo = seq1;
        return true;
    }

    // ── Output ring publish (driver.c PublishOutput discipline) ──────────

    public const byte SourceHidOutput = 0;       // driver.h HIDMAESTRO_OUTPUT_SOURCE_*
    public const byte SourceHidFeature = 1;
    public const byte SourceXInput = 2;
    public const byte SourceHidFeatureRead = 3;

    private readonly object _publishLock = new();

    /// <summary>Answer an output report on interface
    /// <paramref name="interfaceNumber"/> by the first of the presentation's
    /// rules (<see cref="UsbPresentation.OutputPackets"/>) that reads that
    /// interface, whose bytes the report starts with and whose length it
    /// meets: its replies go out on the interface's IN endpoint, and its
    /// packet to the ring. False when no rule takes the report, which then
    /// goes to the ring as it came.</summary>
    private bool ApplyOutputRule(byte interfaceNumber, ReadOnlySpan<byte> report)
    {
        var rules = _outputPackets;
        if (rules == null) return false;
        for (int i = 0; i < rules.Length; i++)
        {
            var rule = rules[i];
            bool here = rule.Interfaces == null ? interfaceNumber == Descriptors.HidInterfaceNumber
                                                : Array.IndexOf(rule.Interfaces, interfaceNumber) >= 0;
            if (!here || report.Length < rule.MinLength || !rule.Matches(report)) continue;
            if (DeviceOrchestrator.DiagEnabled)
                DeviceOrchestrator.LogDiag($"usbip output {BusId}: interface {interfaceNumber} {Convert.ToHexString(report)} rule {rule.Name}");
            if (_ruleReplies is { } replies && replies[i].Length > 0)
            {
                byte inEp = InEndpointOf(interfaceNumber);
                foreach (var m in replies[i]) QueueMessage(inEp, m);
            }
            if (rule.Packet is { } template)
            {
                Span<byte> packet = stackalloc byte[template.Length];
                template.CopyTo(packet);
                foreach (var (from, to, mask) in rule.Copies) packet[to] = (byte)(report[from] & mask);
                // The companion's form: report ID 0 and the whole buffer
                // (driver/companion.c, IOCTL_XUSB_SET_STATE).
                PublishOutput(rule.Source, 0, packet);
            }
            return true;
        }
        if (DeviceOrchestrator.DiagEnabled)
            DeviceOrchestrator.LogDiag($"usbip output {BusId}: interface {interfaceNumber} {Convert.ToHexString(report)} no rule");
        return false;
    }

    /// <summary>The interrupt IN endpoint of interface
    /// <paramref name="interfaceNumber"/>, 0 for none.</summary>
    private byte InEndpointOf(byte interfaceNumber)
    {
        foreach (var kv in Descriptors.Endpoints)
            if (kv.Value is { TransferType: 3, IsIn: true } e && e.InterfaceNumber == interfaceNumber) return e.Address;
        return 0;
    }

    /// <summary>Sends the report a pad carries its Guide button in
    /// (<see cref="HidReportBuilder.GuideReport"/>), whole and with its
    /// report ID, to the host's next read, and while the button is
    /// <paramref name="down"/> again after every layout report. xinputhid
    /// holds the button from that report until the pad's next layout
    /// report, which carries no Guide button and reads as released
    /// (measured on 19044 with the One S pad's descriptor: held through 60
    /// reads after the report alone, released at the next layout
    /// report).</summary>
    internal void SendGuideReport(byte[] report, bool down)
    {
        lock (_hidLock)
        {
            _guideHeld = down ? report : null;
            // GET_REPORT(Input) answers with the report's latest bytes.
            int slot = _inputSlot[report[0]];
            if (slot >= 0 && report.Length <= _inputReports[slot].Length)
            {
                report.CopyTo(_inputReports[slot], 0);
                _inputReportLength[slot] = report.Length;
            }
        }
        QueueMessage(_primaryInEndpoint, report);
    }

    // The Guide report to send again after each layout report, while the
    // button is down. Guarded by _hidLock.
    private byte[]? _guideHeld;

    /// <summary>Called under _hidLock as a layout report goes to the host:
    /// while the button is down the Guide report is queued behind it. True
    /// when it was, and the caller then calls <see cref="DeliverWaiting"/>
    /// once it has left the lock and sent the layout report.</summary>
    private bool FollowWithGuideLocked()
    {
        if (_guideHeld is not { } held || _messages?[_primaryInEndpoint & 0x0F] is not { } q) return false;
        q.Enqueue(held);
        return true;
    }

    /// <summary>Send <paramref name="message"/> on IN endpoint
    /// <paramref name="endpoint"/>: to a read parked there now, or to the
    /// next read, ahead of any report and behind the messages that already
    /// wait.</summary>
    private void QueueMessage(byte endpoint, byte[] message)
    {
        if (endpoint == 0 || _messages?[endpoint & 0x0F] is not { } q) return;
        lock (_hidLock) q.Enqueue(message);
        DeliverWaiting(endpoint);
    }

    private void PublishOutput(byte source, byte reportId, ReadOnlySpan<byte> data)
    {
        if (_kbm != null && !_windowsReads && source == SourceHidOutput && _kbm.DecodeLeds(reportId, data) != null) _windowsReads = true;
        IntPtr view = _outputView;
        if (view == IntPtr.Zero) return;
        int size = Math.Min(data.Length, SharedMemoryIO.DATA_CAPACITY);
        lock (_publishLock)
        {
            if (_outputClosed) return;
            uint newSeq;
            unsafe { newSeq = (uint)Interlocked.Increment(ref *(int*)view); }
            int slotIdx = (int)((newSeq - 1) % SharedMemoryIO.OUTPUT_RING_SLOTS);
            int slotBase = SharedMemoryIO.OUTPUT_HEADER_SIZE + slotIdx * SharedMemoryIO.OUTPUT_SLOT_SIZE;
            // A reader OUTPUT_RING_SLOTS packets behind reads the very slot
            // this packet refills, checking its SeqNo before and after the
            // copy (SharedMemoryIO.TryReadOutputFrame). Left in place through
            // the refill, the old SeqNo passes both checks for a copy mixed
            // from two packets. Zero, the never-written value, goes in first.
            // Volatile.WriteBarrier keeps every store of the fields behind it,
            // as WriteInputFrame's odd number is kept: no instruction on x64,
            // whose stores stay in order, and dmb ish on ARM64.
            unsafe { Volatile.Write(ref *(int*)((byte*)view + slotBase + SharedMemoryIO.OUTPUT_SLOT_OFFSET_SEQNO), 0); }
            Volatile.WriteBarrier();
            Marshal.WriteByte(view, slotBase + SharedMemoryIO.OUTPUT_SLOT_OFFSET_SOURCE, source);
            Marshal.WriteByte(view, slotBase + SharedMemoryIO.OUTPUT_SLOT_OFFSET_REPORT_ID, reportId);
            Marshal.WriteInt16(view, slotBase + SharedMemoryIO.OUTPUT_SLOT_OFFSET_SIZE, (short)size);
            if (size > 0)
            {
                unsafe
                {
                    fixed (byte* src = data)
                        Buffer.MemoryCopy(src, (byte*)view + slotBase + SharedMemoryIO.OUTPUT_SLOT_OFFSET_DATA,
                            SharedMemoryIO.DATA_CAPACITY, size);
                }
            }
            // A release store: the fields are visible before the number
            // (docs/design/specs/Memory-model.md, "Volatile writes"). stlr on
            // ARM64, a plain store on x64.
            unsafe { Volatile.Write(ref *(int*)((byte*)view + slotBase + SharedMemoryIO.OUTPUT_SLOT_OFFSET_SEQNO), (int)newSeq); }
            // Under the lock too: the controller closes the event with the
            // section.
            if (_outputEvent != IntPtr.Zero) SetEvent(_outputEvent);
        }
    }

    // ── URB dispatch (called on the connection reader thread) ────────────

    /// <summary>A CMD_SUBMIT. One the connection's reader passed in while
    /// Dispose ran goes unanswered, and the reader ends the connection at
    /// the next one (<see cref="IsDisposed"/>).</summary>
    public void HandleSubmit(in UsbipProtocol.CommandHeader cmd, ReadOnlySpan<byte> outPayload,
                             ReadOnlySpan<(uint Offset, uint Length)> isoPackets)
    {
        if (_stop) return;
        if (cmd.Ep == 0)
        {
            HandleControl(cmd, outPayload);
            return;
        }

        // A halted protocol answers nothing until a port reset.
        if (_engine is { Protocol.HasHalt: true } halting && halting.IsHalted)
        {
            SendError(cmd.Seqnum, halting.Protocol.HaltStatus);
            return;
        }

        byte epAddr = (byte)(cmd.Ep | (cmd.IsIn ? 0x80u : 0u));
        if (!Descriptors.Endpoints.TryGetValue(epAddr, out var ep))
        {
            SendError(cmd.Seqnum, -UsbipProtocol.EPipe);
            return;
        }

        if (ep.TransferType == 1 && Audio != null) // isochronous → audio engine
        {
            // The engine's own URB, since the packets and data arrived in the
            // reader's reused buffers and the URB waits for its due tick.
            var urb = Audio.RentUrb(isoPackets.Length, cmd.IsIn ? 0 : outPayload.Length);
            urb.Seqnum = cmd.Seqnum;
            // The import that sent it, which holds the device while its
            // reader runs this: the answer goes there, whatever imports the
            // device by the time the URB's tick comes.
            urb.Import = Volatile.Read(ref _connection);
            urb.IsIn = cmd.IsIn;
            urb.TransferBufferLength = cmd.TransferBufferLength;
            urb.InterfaceNumber = ep.InterfaceNumber;
            urb.AltSetting = ep.AltSetting;
            isoPackets.CopyTo(urb.Packets);
            if (!cmd.IsIn) outPayload.CopyTo(urb.OutPayload);
            Audio.SubmitIso(urb);
            return;
        }

        if (ep.TransferType == 3) // interrupt
        {
            if (cmd.IsIn)
            {
                if (_engine is { Protocol.BuildsReports: true } && epAddr == _engine.Protocol.InputEndpoint)
                {
                    SubmitLayoutRead(cmd.Seqnum, cmd.TransferBufferLength);
                    return;
                }
                if (_engine != null && epAddr == _engine.Protocol.InputEndpoint)
                {
                    ProtocolSubmitRead(cmd.Seqnum, cmd.TransferBufferLength);
                    return;
                }

                uint delivered = 0;
                bool ack = false, waits;
                lock (_hidLock)
                {
                    // The host's next read on the endpoint: the report the
                    // last one carried is delivered.
                    if (epAddr == _primaryInEndpoint && _ackPending)
                    {
                        ack = true;
                        delivered = _ackSeq;
                        _ackPending = false;
                        if (_carried.Length > 0 && SlotOf(_carried) is >= 0 and var slot)
                            (_taken[slot], _carried) = (_carried, new QueuedFrame(_taken[slot].Buffer, 0, 0));
                    }
                    // Only the primary HID interface's endpoint has frames.
                    // A secondary interface (the Deck's keyboard and mouse)
                    // parks its reads and never completes them, which is
                    // exactly what the real device does once lizard mode is
                    // off: those pipes go quiet rather than reporting.
                    if (DiagPath != null)
                        _readsPerEp[epAddr] = _readsPerEp.TryGetValue(epAddr, out var rc) ? rc + 1 : 1;
                    ParkInLocked(epAddr, cmd.Seqnum, cmd.TransferBufferLength);
                    waits = _kbm != null && epAddr == _primaryInEndpoint && ReadWaitsLocked();
                }
                if (ack) SharedMemoryIO.StoreDeviceDelivered(_index, _ackGeneration, delivered, _ackSignal);
                if (waits) WakeInputPump();
                else DeliverWaiting(epAddr);
                return;
            }

            // A declared protocol reads its command endpoint as packets of
            // commands.
            if (_engine != null && _engine.Protocol.Source == CommandSource.InterruptOut && epAddr == _engine.Protocol.CommandEndpoint)
            {
                ProtocolSubmitOut(cmd.Seqnum, outPayload);
                return;
            }

            // Interrupt OUT: a full output report, Report ID first when the
            // descriptor declares IDs. Same split as driver.c WRITE_REPORT,
            // which takes the first byte for the ID whatever the descriptor
            // declares: on a descriptor with no IDs both get the data alone,
            // and both publish its first byte as the ID.
            var payload = outPayload;
            // A device with no HID interface reports on one interface. Its
            // other interfaces, an XUSB pad's headset and plug-in module
            // ports, take a write and carry it nowhere, as a retail pad does
            // with nothing plugged in.
            if (ApplyOutputRule(ep.InterfaceNumber, payload)
                || (!Descriptors.HasHidInterface && ep.InterfaceNumber != Descriptors.HidInterfaceNumber))
            {
                SendRetSubmit(cmd.Seqnum, 0, payload.Length, null);
                return;
            }
            {
                // The ring's packet, which for a form that hands on the
                // profile's unnumbered report starts after the report ID.
                // The transfer's own length is the whole report's.
                var packet = _unnumberedOutputs && payload.Length > 1 ? payload[1..] : payload;
                byte rid = packet.Length > 0 ? packet[0] : (byte)0;
                var data = packet.Length > 0 ? packet[1..] : ReadOnlySpan<byte>.Empty;
                if (_pidCandidate != null) PidOnSetReport(0x02, rid, data);
                PublishOutput(SourceHidOutput, rid, data);
            }
            SendRetSubmit(cmd.Seqnum, 0, payload.Length, null);
            return;
        }

        if (ep.TransferType == 2 && _engine != null) // bulk: a protocol's command channel
        {
            var p = _engine.Protocol;
            if (cmd.IsIn && p.Channel == ReplyChannel.BulkIn && epAddr == p.ReplyEndpoint)
            {
                SubmitBulkRead(cmd.Seqnum, cmd.TransferBufferLength);
                return;
            }
            if (!cmd.IsIn && p.Source == CommandSource.BulkOut && epAddr == p.CommandEndpoint)
            {
                HandleBulkCommand(cmd.Seqnum, outPayload);
                return;
            }
        }

        SendError(cmd.Seqnum, -UsbipProtocol.EPipe);
    }

    /// <summary>A CMD_UNLINK. A read still parked is removed, and the answer
    /// is -ECONNRESET. A read the device has answered gets status 0 and
    /// nothing more: usbip-win2 drops a RET_SUBMIT that comes for a read it
    /// canceled (request_list.cpp cancel and find_sent_request), so that
    /// answer is lost. A real device served by Linux's usbip-host loses it
    /// the same way. The stub sends a completed URB's RET_SUBMIT and answers
    /// an unlink of it with status 0 (stub_rx.c stub_recv_cmd_unlink,
    /// stub_tx.c stub_tx_loop), and the device has handed its data over and
    /// never sends it again. Neither does this device. A device that reports
    /// on a period, as every catalog USB/IP persona does through its stream,
    /// its idle frames or its own clock, sends its current state again
    /// within that period, as the real one does.</summary>
    public void HandleUnlink(uint seqnum, uint victimSeqnum)
    {
        if (_stop) return;
        var audio = Audio?.TryUnlink(victimSeqnum, seqnum, Volatile.Read(ref _connection)) ?? UsbAudioEngine.UnlinkResult.NotFound;
        // An isochronous URB the audio pump is completing: the pump answers
        // the unlink once the URB's RET_SUBMIT is on the wire.
        if (audio == UsbAudioEngine.UnlinkResult.Completing) return;
        bool removed = audio == UsbAudioEngine.UnlinkResult.Removed;
        UsbipServer.Connection? conn;
        lock (_hidLock)
        {
            // Reads a host-polled protocol holds park in its own list. Every
            // other read, a device that builds its reports included, parks by
            // endpoint.
            if (!removed && _engine is { Protocol.BuildsReports: false, Protocol.InputEndpoint: > 0 })
                removed = TryUnlinkProtocolReadLocked(victimSeqnum);
            if (!removed)
            {
                // Queue<T> has no random removal, so the queue is rebuilt
                // without the victim.
                Queue<uint>? holder = null;
                byte at = 0;
                foreach (var kv in _pendingInterruptIn)
                    if (kv.Value.Contains(victimSeqnum)) { holder = kv.Value; at = kv.Key; break; }
                if (holder != null)
                {
                    var keep = new List<uint>(holder.Count);
                    while (holder.Count > 0)
                    {
                        uint s = holder.Dequeue();
                        if (s != victimSeqnum) keep.Add(s);
                        else removed = true;
                    }
                    _parkedInLength.Remove(victimSeqnum);
                    foreach (var s in keep) holder.Enqueue(s);
                    NoteUnlinkedLocked(at, holder.Count);
                }
                if (_parkedBulkLength.Remove(victimSeqnum)) _bulkReadsCanceled++;
            }
            // Whoever answered the read took the send lock in its own hold of
            // this lock, before this one, so the RET_UNLINK follows the read's
            // RET_SUBMIT (HoldSendLocked).
            conn = HoldSendLocked();
        }
        // Protocol rule (usbip-win2 wsk_receive.cpp cites usbip_protocol.rst):
        // -ECONNRESET when the URB was still queued, 0 when already answered.
        try { conn?.SendRetUnlink(seqnum, removed ? -UsbipProtocol.EConnReset : 0); }
        catch { }
        finally { conn?.ExitSend(); }
        if (DeviceOrchestrator.DiagEnabled)
            DeviceOrchestrator.LogDiag($"usbip unlink {BusId}: {victimSeqnum} {(removed ? "was parked" : "had already been answered")}");
    }

    // ── The transport node ───────────────────────────────────────────────

    /// <summary>The instance Windows gave the device: the one its serial
    /// names, or the one on its port where Windows names it by the port.
    /// Null when neither is there yet.</summary>
    private string? NodeId()
    {
        if (Descriptors.UsbInstanceId is { } bySerial && DeviceManager.IsPresent(bySerial)) return bySerial;
        // The create's attach returns the port as the host starts to
        // enumerate, so a start can ask before the port is known here.
        int port = VhciPort;
        for (int i = 0; port <= 0 && i < 40; i++) { Thread.Sleep(5); port = VhciPort; }
        return port > 0 ? VhciClient.DeviceOnRootHubPort(port) : null;
    }

    /// <summary>Called on the control path when the host asks for the HID
    /// report descriptor, which HidUsb does each time it starts the device
    /// and before any HID collection exists. Writes the bus marker of a
    /// Bluetooth identity, which Windows drops at every start
    /// (<see cref="UsbNodeStamp.EnsureMarker"/>), and a Bluetooth LE one's
    /// address and maker. Then compares the node's
    /// xinputhid values with the profile's. Windows reads them when it
    /// builds the node's stack, before this start, so values that differ
    /// mean this stack is the wrong one: the request is refused, and every
    /// repeat of it, so the start fails with no HID collection made, and
    /// the device is unplugged, the values written on its record while it
    /// is away, and plugged in again (<see cref="UsbipBackend.ReplugForStamp"/>),
    /// off this thread. The values change only while the device is away, so
    /// no request of a start is answered from values its stack was not
    /// built with. Returns false to refuse. A record's first start under a
    /// profile is the one that differs, and a record another profile of the
    /// same VID, PID and serial left behind. The re-plug ends where it is
    /// when the device is taken off meanwhile (<see cref="Retire"/>).</summary>
    private bool TransportReady()
    {
        string? id = NodeId();
        if (id == null) { _stampSettling = false; return true; }
        if (_stamp.BusMarker is { } marker) UsbNodeStamp.EnsureMarker(id, marker);
        else UsbNodeStamp.ClearMarker(id);
        if (_stamp.BusMarker == UsbNodeStamp.LeMarker) DeviceProperties.SetBluetoothLe(id, _index, _stamp.Maker);
        else DeviceProperties.ClearBluetoothLe(id);
        if (UsbNodeStamp.XinputhidOn(id) == _stamp.Xinputhid)
        {
            _stampSettling = false;
            return true;
        }
        if (Interlocked.CompareExchange(ref _stampWorker, 1, 0) != 0) return false;
        if (++_stampReplugs > 2)
        {
            // Two re-plugs did not bring the values in: the node is started
            // as it is, and the create's wait reports what it then finds.
            if (DeviceOrchestrator.DiagEnabled)
                DeviceOrchestrator.LogDiag($"usbip node stamp {id}: xinputhid values still differ after two re-plugs, starting the node as it is");
            Volatile.Write(ref _stampWorker, 0);
            _stampSettling = false;
            return true;
        }
        _stampSettling = true;
        bool wanted = _stamp.Xinputhid;
        ThreadPool.QueueUserWorkItem(_ =>
        {
            bool plugged = false;
            try { plugged = UsbipBackend.ReplugForStamp(this, id, wanted) == true; }
            catch (Exception e)
            {
                if (DeviceOrchestrator.DiagEnabled) DeviceOrchestrator.LogDiag($"usbip node stamp {id}: {e.GetType().Name}: {e.Message}");
            }
            finally { Volatile.Write(ref _stampWorker, 0); }
            // No start follows, so none will clear the flag.
            if (!plugged) _stampSettling = false;
        });
        return false;
    }

    /// <summary>Unplugs the device and plugs it in again with its node's
    /// values as its profile has them. The create's wait asks for this when
    /// the pad's game controller collection lost xinputhid's name to its
    /// first install (<see cref="DeviceOrchestrator.AwaitUsbipBluetoothHidStart"/>).
    /// False when the device has no node to name, another re-plug runs, the
    /// device is being taken off, or it could not be plugged in
    /// again.</summary>
    internal bool Replug()
    {
        string? id = NodeId();
        if (id == null || Interlocked.CompareExchange(ref _stampWorker, 1, 0) != 0) return false;
        // A start that fails while the device is away is no verdict.
        _stampSettling = true;
        bool plugged = false;
        try
        {
            plugged = UsbipBackend.ReplugForStamp(this, id, _stamp.Xinputhid) != null;
        }
        catch (Exception e)
        {
            if (DeviceOrchestrator.DiagEnabled) DeviceOrchestrator.LogDiag($"usbip re-plug {id}: {e.GetType().Name}: {e.Message}");
        }
        finally
        {
            Volatile.Write(ref _stampWorker, 0);
            // No start follows a failed plug-in, so none will clear the flag.
            if (!plugged) _stampSettling = false;
        }
        return plugged;
    }

    // ── Control transfers ────────────────────────────────────────────────

    private void HandleControl(in UsbipProtocol.CommandHeader cmd, ReadOnlySpan<byte> outPayload)
    {
        Span<byte> setup = stackalloc byte[8];
        BitConverter.TryWriteBytes(setup, cmd.Setup);
        byte bmRequestType = setup[0];
        byte bRequest = setup[1];
        ushort wValue = (ushort)(setup[2] | (setup[3] << 8));
        ushort wIndex = (ushort)(setup[4] | (setup[5] << 8));
        ushort wLength = (ushort)(setup[6] | (setup[7] << 8));

        byte type = (byte)((bmRequestType >> 5) & 0x03);      // 0 standard, 1 class, 2 vendor
        byte recipient = (byte)(bmRequestType & 0x1F);        // 0 device, 1 interface, 2 endpoint, 3 other
        bool deviceToHost = (bmRequestType & 0x80) != 0;
        // Each setup packet once per import and port reset: the requests a
        // host sets the device up with, and every distinct one after. A
        // request a host repeats while the device runs, a feature report
        // read again, costs one line rather than a line and a disk write
        // per transfer on the thread that answers it.
        if (_loggedSetups != null && _loggedSetups.Add(cmd.Setup))
            DeviceOrchestrator.LogDiag($"usbip control {BusId}: {Convert.ToHexString(setup)} seq {cmd.Seqnum} buffer {cmd.TransferBufferLength}");

        // Hub port reset arrives as USB_RT_PORT SET_FEATURE(PORT_RESET)
        // (usbip-win2 device_ioctl.cpp make_reset_port: "meaningless for a
        // server which ignores it"). Reset to the unconfigured state.
        if (bmRequestType == 0x23 && bRequest == 0x03)
        {
            ResetDeviceState();
            _loggedSetups?.Clear();
            SendRetSubmit(cmd.Seqnum, 0, 0, null);
            return;
        }

        if (_engine != null && ProtocolControl(cmd, bmRequestType, bRequest, wLength))
            return;

        if (type == 0) // standard
        {
            switch (bRequest)
            {
                case 0x06: // GET_DESCRIPTOR
                {
                    byte descType = (byte)(wValue >> 8);
                    byte descIndex = (byte)(wValue & 0xFF);
                    // HidUsb asks for the report descriptor while it starts
                    // the device, before the HID collections exist: the
                    // moment to bring the device's transport node in line
                    // (TransportReady). A refusal fails that start, and the
                    // restart that follows asks again.
                    if (recipient == 1 && descType == 0x22 && _derived && !TransportReady())
                    {
                        SendError(cmd.Seqnum, -UsbipProtocol.EPipe);
                        return;
                    }
                    if (recipient == 1 && descType == 0x22)
                    {
                        _enumerated = true;
                        if ((_kbm != null || _reportsOnChange) && (wIndex & 0xFF) == Descriptors.HidInterfaceNumber)
                            lock (_hidLock)
                                // With a read parked its collections are open.
                                if (_primaryPending.Count == 0)
                                {
                                    OweStateLocked();
                                    _stateReadAt = 0;
                                    _windowsReads = false;
                                    if (_lastSharedSeqNo != 0 && _frameQueue.Count == 0) QueueLastReportLocked();
                                }
                        HostStartsHid();
                    }
                    else if (recipient == 0 && descType == 0x01) _enumerated = false;
                    else if (recipient == 0 && descType == 0x02) HostReadConfiguration(wLength);
                    byte[]? d = recipient == 1
                        ? Descriptors.GetHidDescriptor(descType, (byte)(wIndex & 0xFF))
                        : descType == 0x03 && _enumerated && Descriptors.ServesOwnSerial(descIndex)
                            ? Descriptors.OwnSerialDescriptor
                            : Descriptors.GetDescriptor(descType, descIndex, wIndex);
                    if (d == null) { SendError(cmd.Seqnum, -UsbipProtocol.EPipe); return; }
                    int n = Math.Min(d.Length, wLength);
                    SendRetSubmitSpan(cmd.Seqnum, 0, n, d.AsSpan(0, n));
                    return;
                }
                case 0x00: // GET_STATUS
                {
                    if (!deviceToHost) break;
                    // Device: the self-powered bit. An authored device answers
                    // self-powered, as the captured pads do, unless its
                    // protocol reads the descriptor. A derived device reads
                    // its configuration's bmAttributes (USB 2.0 9.4.5).
                    // The XUSB function reads it too: its configuration is a
                    // retail pad's, bus powered.
                    bool selfPowered = (!_derived && Presentation?.Kind != UsbPresentationKind.XusbFunction)
                                       || (Descriptors.ConfigurationDescriptor[7] & 0x40) != 0;
                    ushort status = recipient == 0 && selfPowered ? (ushort)0x0001 : (ushort)0x0000;
                    Span<byte> d = stackalloc byte[2];
                    d[0] = (byte)(status & 0xFF);
                    d[1] = (byte)(status >> 8);
                    int n = Math.Min(d.Length, wLength);
                    SendRetSubmitSpan(cmd.Seqnum, 0, n, d[..n]);
                    return;
                }
                case 0x09: // SET_CONFIGURATION
                    _configurationValue = (byte)(wValue & 0xFF);
                    _enumerated = _configurationValue != 0;
                    HostSelected();
                    ResetAltSettings();
                    SendRetSubmit(cmd.Seqnum, 0, 0, null);
                    return;
                case 0x08: // GET_CONFIGURATION
                {
                    Span<byte> d = stackalloc byte[1];
                    d[0] = _configurationValue;
                    int n = Math.Min(1, (int)wLength);
                    SendRetSubmitSpan(cmd.Seqnum, 0, n, d[..n]);
                    return;
                }
                case 0x0B: // SET_INTERFACE
                    Audio?.SetAltSetting((byte)(wIndex & 0xFF), (byte)(wValue & 0xFF));
                    SendRetSubmit(cmd.Seqnum, 0, 0, null);
                    return;
                case 0x0A: // GET_INTERFACE
                {
                    Span<byte> d = stackalloc byte[1];
                    d[0] = Audio?.GetAltSetting((byte)(wIndex & 0xFF)) ?? 0;
                    int n = Math.Min(1, (int)wLength);
                    SendRetSubmitSpan(cmd.Seqnum, 0, n, d[..n]);
                    return;
                }
                case 0x01: // CLEAR_FEATURE (ENDPOINT_HALT arrives via ude clear_endpoint_stall)
                case 0x03: // SET_FEATURE
                    SendRetSubmit(cmd.Seqnum, 0, 0, null);
                    return;
                case 0x05: // SET_ADDRESS (UDE normally handles this itself)
                    SendRetSubmit(cmd.Seqnum, 0, 0, null);
                    return;
                case 0x1A when bmRequestType == 0 && wIndex == 0xFFFF:
                    // An earlier filter's word for a selection, which this
                    // release's host controller passes on as it is
                    // (UsbAudioEngine, _explicitAlt). Refused as before.
                    HostSelected();
                    break;
            }
            SendError(cmd.Seqnum, -UsbipProtocol.EPipe);
            return;
        }

        if (type == 1 && recipient == 1) // class, interface recipient
        {
            byte ifaceNum = (byte)(wIndex & 0xFF);
            if (Descriptors.IsHidInterface(ifaceNum))
            {
                HandleHidClassRequest(cmd, bRequest, wValue, wLength, deviceToHost, outPayload,
                                      ifaceNum == Descriptors.HidInterfaceNumber);
                return;
            }

            // The report interface of a device with no HID interface. An
            // XUSB interface keeps two of the HID class's requests,
            // GET_REPORT(Input) and SET_REPORT(Output), and stalls the rest
            // ([MS-XUSBI] 2.2.8.1, table 29: the device stalls every request
            // the table leaves out). A GIP data interface has no class
            // requests, so it stalls every one (the GIP specification's
            // control endpoint, table 31, lists standard requests alone).
            if (!Descriptors.HasHidInterface && ifaceNum == Descriptors.HidInterfaceNumber)
            {
                byte reportType = (byte)(wValue >> 8);
                bool kept = Descriptors.ReportFunction == "xusb"
                          && (bRequest == 0x01 ? deviceToHost && reportType == 0x01
                              : bRequest == 0x09 && !deviceToHost && reportType == 0x02);
                if (kept) HandleHidClassRequest(cmd, bRequest, wValue, wLength, deviceToHost, outPayload);
                else SendError(cmd.Seqnum, -UsbipProtocol.EPipe);
                return;
            }

            // UAC1 feature-unit request: wIndex high byte is the entity. A
            // device with no audio engine has no such unit.
            if (Audio == null) { SendError(cmd.Seqnum, -UsbipProtocol.EPipe); return; }
            byte unitId = (byte)(wIndex >> 8);
            byte selector = (byte)(wValue >> 8);
            byte channel = (byte)(wValue & 0xFF);
            if (deviceToHost)
            {
                Span<byte> d = stackalloc byte[2];
                int size = Audio.HandleUacGet(bRequest, unitId, selector, channel, wLength, d);
                if (size < 0) { SendError(cmd.Seqnum, -UsbipProtocol.EPipe); return; }
                int n = Math.Min(size, wLength);
                SendRetSubmitSpan(cmd.Seqnum, 0, n, d[..n]);
            }
            else
            {
                bool ok = bRequest == 0x01 // SET_CUR
                    && Audio.HandleUacSet(unitId, selector, channel, outPayload);
                if (ok) SendRetSubmit(cmd.Seqnum, 0, outPayload.Length, null);
                else SendError(cmd.Seqnum, -UsbipProtocol.EPipe);
            }
            return;
        }

        if (type == 1 && recipient == 2) // class, endpoint recipient: UAC sampling frequency
        {
            // The high-speed blob advertises no endpoint controls
            // (AS iso endpoint bmAttributes 0x00), so usbaudio does not
            // send these on the operating speed. Accept SET_CUR / answer
            // GET_CUR for SAMPLING_FREQ anyway: the device has exactly one
            // discrete rate and refusing a redundant set would fail a host
            // that sends it regardless.
            byte selector = (byte)(wValue >> 8);
            if (selector == 0x01)
            {
                if (deviceToHost)
                {
                    ReadOnlySpan<byte> freq = [0x80, 0xBB, 0x00]; // 48000, 3-byte UAC1 rate
                    int n = Math.Min(freq.Length, wLength);
                    SendRetSubmitSpan(cmd.Seqnum, 0, n, freq[..n]);
                }
                else
                {
                    SendRetSubmit(cmd.Seqnum, 0, outPayload.Length, null);
                }
                return;
            }
            SendError(cmd.Seqnum, -UsbipProtocol.EPipe);
            return;
        }

        // Microsoft OS 1.0 feature descriptors (issue #66), for a persona
        // that declares them. Windows asks with a vendor request whose
        // wIndex names the feature: 4 the extended compatible ID, 5 the
        // extended properties. Only wIndex is read. bRequest is the vendor
        // code Windows stored for this VID, PID and revision, which a real
        // pad of the same revision may have set before this persona was ever
        // attached, so every code is answered. Windows reads each header
        // before the whole descriptor, hence the cut to wLength.
        if (type == 2 && deviceToHost)
        {
            var feature = Descriptors.GetMicrosoftOsFeature(wIndex);
            if (feature != null)
            {
                int n = Math.Min(feature.Length, wLength);
                SendRetSubmitSpan(cmd.Seqnum, 0, n, feature.AsSpan(0, n));
                return;
            }
        }

        SendError(cmd.Seqnum, -UsbipProtocol.EPipe);
    }

    private void HandleHidClassRequest(in UsbipProtocol.CommandHeader cmd, byte bRequest,
        ushort wValue, ushort wLength, bool deviceToHost, ReadOnlySpan<byte> outPayload,
        bool primaryInterface = true)
    {
        byte reportType = (byte)(wValue >> 8); // 1 input, 2 output, 3 feature
        byte reportId = (byte)(wValue & 0xFF);

        // A secondary HID interface (the Deck's keyboard and mouse) carries
        // no reports of its own here. SET_IDLE and friends still succeed,
        // because a host that cannot configure the interface treats the
        // device as broken; report traffic stalls, as it does on the real
        // pad with lizard mode off.
        if (!primaryInterface)
        {
            switch (bRequest)
            {
                case 0x0A: // SET_IDLE
                case 0x0B: // SET_PROTOCOL
                    SendRetSubmit(cmd.Seqnum, 0, 0, null);
                    return;
                case 0x02 when deviceToHost: // GET_IDLE
                    SendIdleRate(cmd.Seqnum, wLength);
                    return;
                default:
                    SendError(cmd.Seqnum, -UsbipProtocol.EPipe);
                    return;
            }
        }

        switch (bRequest)
        {
            case 0x01 when deviceToHost: // GET_REPORT
            {
                if (_engine != null && ProtocolGetReport(cmd, reportType, reportId, wLength))
                    return;
                // The PID State report, ahead of the input reports, as the
                // driver answers it ahead of the latest of each input report.
                if (reportType == 0x01 && _pidCandidate != null && TryAnswerPidState(cmd.Seqnum, reportId, wLength))
                    return;
                if (reportType == 0x01)
                {
                    int length;
                    // A report ID the descriptor does not declare is a
                    // value the request cannot take, which USB 2.0 9.2.7
                    // answers with a STALL. A firmware stack stalls the
                    // same way when its class driver cannot answer
                    // (tinyusb usbd.c, the failed-request path, and
                    // hid_device.c's TU_ASSERT(xferlen > 0) on an empty
                    // report). No host in the references asks for an
                    // undeclared ID. A protocol whose getReport is
                    // deviceReport also answers report ID 0 with its
                    // selected layout, as VIIPER's ns2pro does
                    // (device.go:171-176).
                    bool deviceReport = _engine is { Protocol.GetReport: GetReportMode.DeviceReport };
                    bool declaredId = deviceReport && reportId == 0
                        || (reportId != 0) == _inputReportIds && _inputSlot[reportId] >= 0;
                    if (!declaredId)
                    {
                        SendError(cmd.Seqnum, -UsbipProtocol.EPipe);
                        return;
                    }
                    if (deviceReport)
                    {
                        // The layout asked for, built now and not counted.
                        length = _engine!.Peek(reportId, _controlReply);
                    }
                    else
                    {
                        // Copied under the lock the input pump writes the
                        // slot under, and sent after it.
                        int slot = _inputSlot[reportId];
                        lock (_hidLock)
                        {
                            length = _inputReportLength[slot];
                            _inputReports[slot].AsSpan(0, length).CopyTo(_controlReply);
                        }
                    }
                    int n = Math.Min(length, wLength);
                    SendRetSubmitSpan(cmd.Seqnum, 0, n, _controlReply.AsSpan(0, n));
                    return;
                }
                if (reportType == 0x03 && _liveFeature != null
                    && (!_usesReportIds || reportId == (byte)(_liveFeatureReport - 1)))
                {
                    // The live feature report of a derived device: the data
                    // lane the protocol host last wrote, as far as the
                    // request holds it (driver.c:3371-3386).
                    int n;
                    lock (_hidLock)
                    {
                        n = Math.Min(_liveFeatureSize, wLength);
                        _liveFeature.AsSpan(0, n).CopyTo(_controlReply);
                    }
                    SendRetSubmitSpan(cmd.Seqnum, 0, n, _controlReply.AsSpan(0, n));
                    return;
                }
                if (reportType == 0x03 && _engine != null)
                {
                    // A live feature report: its program over the state
                    // block as it stands, built for this read.
                    Span<byte> live = stackalloc byte[Internal.Programs.ProgramForm.MaxReport];
                    int size = _engine.BuildLiveFeature(reportId, live);
                    if (size >= 0)
                    {
                        PublishOutput(SourceHidFeatureRead, reportId, ReadOnlySpan<byte>.Empty);
                        int n = Math.Min(size, wLength);
                        SendRetSubmitSpan(cmd.Seqnum, 0, n, live[..n]);
                        return;
                    }
                }
                if (reportType == 0x03)
                {
                    // An answer the table holds, cut to what the host asked
                    // for. No entry, or a request shorter than the entry
                    // serves, stalls, as a real device does.
                    bool notify = false;
                    int n = _stubs?.Lookup(reportId, wLength, out notify) ?? -1;
                    // No entry: the PID block, as the driver goes on to it.
                    if (n == -1 && _pidCandidate != null) { AnswerPidFeature(cmd.Seqnum, reportId, wLength); return; }
                    if (n < 0) { SendError(cmd.Seqnum, -UsbipProtocol.EPipe); return; }
                    if (notify) PublishOutput(SourceHidFeatureRead, reportId, ReadOnlySpan<byte>.Empty);
                    SendRetSubmitSpan(cmd.Seqnum, 0, n, _stubs!.Answer(n));
                    return;
                }
                break;
            }
            case 0x09 when !deviceToHost && reportType == 0x02
                           && _engine is { Protocol.CommandsFromSetReport: true, Protocol.Source: not CommandSource.SetReport }: // SET_REPORT(Output)
            {
                // The protocol reads the data stage as one command, report
                // ID first.
                var payload = outPayload;
                var effect = ProtocolHandleReport(payload, reportId);
                SendRetSubmit(cmd.Seqnum, 0, payload.Length, null);
                CompleteBulkReplies(effect);
                return;
            }
            case 0x0B when !deviceToHost && _engine is { Protocol.AckSetProtocol: true }: // SET_PROTOCOL
                SendRetSubmit(cmd.Seqnum, 0, 0, null);
                return;
            case 0x09 when !deviceToHost: // SET_REPORT
            {
                var payload = outPayload;
                // A protocol whose commands come from SET_REPORT alone reads
                // the data stage as one command too, report ID first, and the
                // device answers and publishes it as before: the answer table
                // keeps a feature report, and the ring gets both kinds.
                ProtocolEngine.CommandResult? command = _engine is { Protocol.Source: CommandSource.SetReport }
                    ? _engine.HandleCommand(payload, System.Diagnostics.Stopwatch.GetTimestamp())
                    : null;
                byte rid = payload.Length > 0 ? payload[0] : reportId;
                var data = payload.Length > 0 ? payload[1..] : ReadOnlySpan<byte>.Empty;
                // The data a message entry follows, as the SET carried it:
                // from the report ID for a descriptor that declares report
                // IDs, from the first data byte for one that declares none.
                if (reportType == 0x03) _stubs?.OnSetFeature(reportId, payload);
                // The PID block acts on the report before it is published,
                // as the driver acts on it before PublishOutput.
                // The driver reads ID 0 for an empty buffer (driver.c, the
                // IOCTL_UMDF_HID_SET_FEATURE case), where rid falls back to
                // the request's ID.
                if (_pidCandidate != null) PidOnSetReport(reportType, payload.Length > 0 ? rid : (byte)0, data);
                // After the answer table has read the write, the command goes
                // to the ring as every protocol's commands do: as the host
                // sent it, as the report its rule emits, or not at all when
                // the rule or the protocol consumes it. It keeps its kind.
                byte source = reportType == 0x03 ? SourceHidFeature : SourceHidOutput;
                if (command is { } c && payload.Length > 0) PublishCommand(c, payload, source);
                else if (reportType == 0x02 && _unnumberedOutputs && payload.Length > 1) PublishOutput(source, payload[1], payload[2..]);
                else if (reportType != 0x02 || !ApplyOutputRule(Descriptors.HidInterfaceNumber, payload)) PublishOutput(source, rid, data);
                // What the command did, as on the OUT endpoint and the
                // SET_REPORT(Output) path: a halt fails the parked reads, and
                // a change wakes the clocks.
                if (command is { } applied) ProtocolApply(applied.Effect);
                SendRetSubmit(cmd.Seqnum, 0, payload.Length, null);
                if (command is { } done) CompleteBulkReplies(done.Effect);
                return;
            }
            case 0x0A when !deviceToHost: // SET_IDLE
                SendRetSubmit(cmd.Seqnum, 0, 0, null);
                return;
            case 0x02 when deviceToHost: // GET_IDLE
                SendIdleRate(cmd.Seqnum, wLength);
                return;
        }
        // GET/SET_PROTOCOL and anything else: the pad is not a boot device;
        // a real one stalls these.
        SendError(cmd.Seqnum, -UsbipProtocol.EPipe);
    }

    /// <summary>GET_IDLE: an idle rate of 0, cut to the request's
    /// length.</summary>
    private void SendIdleRate(uint seqnum, ushort wLength)
    {
        Span<byte> rate = stackalloc byte[1];
        rate[0] = 0;
        int n = Math.Min(1, (int)wLength);
        SendRetSubmitSpan(seqnum, 0, n, rate[..n]);
    }

    private void ResetDeviceState()
    {
        _configurationValue = 0;
        _enumerated = false;
        ResetAltSettings();
        Audio?.Clear();
        lock (_hidLock)
        {
            OweStateLocked();
            foreach (var q in _pendingInterruptIn.Values) q.Clear();
            _parkedInLength.Clear();
            ForgetReadsLocked();
            ClearFrameQueue();
            _ackPending = false;
            QueueLastReportLocked();
        }
        ResetLayoutState();
        ResetProtocolState(portReset: true);
    }

    /// <summary>A pad that reports on change has sent the host nothing since
    /// the port reset, the new import or HID class's new start, and sends
    /// nothing more until its state changes: the report it last sent goes to
    /// the host's first read, as a pad reports its state when it connects.
    /// Caller holds <see cref="_hidLock"/>.</summary>
    private void QueueLastReportLocked()
    {
        if (!_reportsOnChange) return;
        int slot = _inputSlot[_inputReportIds ? _dataReportId : 0];
        if (slot < 0 || _inputReportLength[slot] <= 0) return;
        int length = _inputReportLength[slot];
        byte[] buffer = _spareFrames.Count > 0 ? _spareFrames.Pop() : new byte[_reportCapacity];
        _inputReports[slot].AsSpan(0, length).CopyTo(buffer);
        _frameQueue.Enqueue(new QueuedFrame(buffer, length, _lastSharedSeqNo));
        _inputReportGiven[slot] = true;
    }

    private int SlotOf(in QueuedFrame frame) => _inputSlot[_inputReportIds ? frame.Buffer[0] : 0];

    /// <summary>The host resets the port, which clears the frames that
    /// wait, or HID class starts the device anew. A key's release can be
    /// among those frames, or reach a collection no driver has opened yet, so
    /// an import that was read before is owed what the host had, with the
    /// current report behind it. Caller holds <see cref="_hidLock"/>.</summary>
    private void OweStateLocked()
    {
        if (_kbm != null && _stateReadAt != 0 && MayHoldLocked()) _stateOwed = true;
    }

    /// <summary>A read of a keyboard's or mouse's reports came. True when it
    /// waits until Windows reads the collection (<see cref="StateWaits"/>).
    /// Caller holds <see cref="_hidLock"/>.</summary>
    private bool ReadWaitsLocked()
    {
        if (_stateReadAt == 0) _stateReadAt = System.Diagnostics.Stopwatch.GetTimestamp();
        if (_endedUnasked)
        {
            _endedUnasked = false;
            if (_kbm!.HasKeyboardLeds || MayHoldLocked()) _stateOwed = true;
        }
        if (_stateOwed) SetHeldLocked(_primaryInEndpoint, true);
        return _stateOwed;
    }

    /// <summary>Whether what the import is owed still waits for Windows to
    /// read the collection: for the LED report of a keyboard with LEDs, else
    /// for a time. The input pump asks once a read is parked, each
    /// millisecond, and what is owed is in the queue once this says
    /// no.</summary>
    private bool StateWaits()
    {
        if (!_stateOwed) return false;
        lock (_hidLock)
        {
            if (!_stateOwed) return false;
            if (_stateReadAt == 0) return true;
            if (!_windowsReads && System.Diagnostics.Stopwatch.GetElapsedTime(_stateReadAt).TotalMilliseconds
                < (_kbm!.HasKeyboardLeds ? LedWaitMs : ReadWaitMs)) return true;
            SendStateAgainLocked();
            return false;
        }
    }

    /// <summary>The endpoints in <paramref name="held"/> the input pump may
    /// answer now: not the one with what the import is owed while that
    /// waits.</summary>
    private int MayGoOut(int held) => StateWaits() ? held & ~(1 << (_primaryInEndpoint & 0x0F)) : held;

    // How long a Dispose waits for a device that is away, unscaled. On an
    // idle ARM64 PC a dropped keyboard was read again within half a second.
    private const int AwayWaitMs = 2000;
    // How soon after an import's first read a report goes out at a Dispose:
    // a keyboard's LED report took 14 ms, and a mouse lost nothing after
    // 10.5 ms.
    private const int OpenedMs = 50;

    /// <summary>The controller goes away, and what the import is owed goes
    /// out before it. A device that is away comes back first, for the SDK is
    /// plugging it in again and Windows keeps its key down: with
    /// <paramref name="wait"/> this waits for that import's first read, up to
    /// <see cref="AwayWaitMs"/>, and for the keyboard's LED report or
    /// <see cref="OpenedMs"/> after the read. True when it was still
    /// owed.</summary>
    internal bool EndStateWait(bool wait)
    {
        if (!_stateOwed) return false;
        long from = System.Diagnostics.Stopwatch.GetTimestamp();
        int away = TimeoutScale.Apply(AwayWaitMs);
        while (wait && _stateOwed && !_windowsReads && !_stop && !Retired)
        {
            long read = Volatile.Read(ref _stateReadAt);
            if (System.Diagnostics.Stopwatch.GetElapsedTime(read != 0 ? read : from).TotalMilliseconds >= (read != 0 ? OpenedMs : away)) break;
            Thread.Sleep(1);
        }
        _windowsReads = true;
        WakeInputPump();
        return true;
    }

    /// <summary>Whether Windows may hold a key or button of this device down,
    /// or has not had one that is down. Caller holds
    /// <see cref="_hidLock"/>.</summary>
    private bool MayHoldLocked()
    {
        if (HoldsKeyOrButton(_carried)) return true;
        for (int s = 0; s < _taken.Length; s++)
            if (HoldsKeyOrButton(_taken[s]) || HoldsKeyOrButton(new QueuedFrame(_inputReports[s], _inputReportLength[s], 0))) return true;
        return false;
    }

    /// <summary>An import after one that ended without a plug-out of
    /// HIDMaestro's, or one whose port was reset or whose device HID class
    /// started anew. Of each input report the host gets the last one it took,
    /// then the one that was on its way, each if it holds a key or button,
    /// then the frames written since, and the current one if none of those is
    /// it. A press on its way that the host had taken reads as a key repeat.
    /// A media or power key is not pressed again, since Windows acts on its
    /// press and keeps none down, and movement is not made again. Caller
    /// holds <see cref="_hidLock"/>.</summary>
    private void SendStateAgainLocked()
    {
        _stateOwed = false;
        int waiting = _frameQueue.Count;
        // The last report queued for each slot.
        var last = new byte[]?[_taken.Length];
        foreach (var f in _taken) Again(f);
        Again(_carried);
        _carried = new QueuedFrame(_carried.Buffer, 0, 0);
        _stateFrames = _frameQueue.Count - waiting;
        for (; waiting > 0; waiting--)
        {
            var f = _frameQueue.Dequeue();
            _frameQueue.Enqueue(f);
            if (SlotOf(f) is >= 0 and var slot) last[slot] = f.Buffer;
        }
        for (int s = 0; s < last.Length; s++)
        {
            var now = new QueuedFrame(_inputReports[s], _inputReportLength[s], _lastSharedSeqNo);
            if (last[s] is not { } sent) Again(now);
            else if (_kbm!.Holds(sent, now.Buffer)) QueueStateLocked(now);
        }

        void Again(in QueuedFrame f)
        {
            if (SlotOf(f) is >= 0 and var slot && HoldsKeyOrButton(f)) last[slot] = QueueStateLocked(f);
        }
    }

    /// <summary>Whether a keyboard key (usage page 0x07) or a button (0x09)
    /// is down in <paramref name="report"/>.</summary>
    private bool HoldsKeyOrButton(in QueuedFrame report)
    {
        int id = _inputReportIds ? 1 : 0;
        if (report.Length <= id || !report.Buffer.AsSpan(id, report.Length - id).ContainsAnyExcept((byte)0)) return false;
        var b = new KeyboardMouseBuffers();
        if (_kbm!.ReleaseOf(report.Buffer.AsSpan(0, report.Length), b) < 0
            || _kbm.Map.Find(HidReportKind.Input, _inputReportIds ? report.Buffer[0] : (byte)0) is not { } layout) return false;
        foreach (var f in layout.Fields)
        {
            if (f.Constant || f.Relative || HidField.PageOf(f.UsageAt(0)) is not (0x07 or 0x09)) continue;
            for (int e = 0; e < f.Count; e++)
                if (HidReportMap.ReadData(report.Buffer.AsSpan(id), f, e) != HidReportMap.ReadData(b.Release.AsSpan(id), f, e)) return true;
        }
        return false;
    }

    /// <summary>Queue a copy of <paramref name="report"/> with its relative
    /// fields at zero, so no movement is made twice. Returns the copy. Caller
    /// holds <see cref="_hidLock"/>.</summary>
    private byte[] QueueStateLocked(in QueuedFrame report)
    {
        byte[] buffer = _spareFrames.Count > 0 ? _spareFrames.Pop() : new byte[_reportCapacity];
        report.Buffer.AsSpan(0, report.Length).CopyTo(buffer);
        if (_kbm!.Map.Find(HidReportKind.Input, _inputReportIds ? buffer[0] : (byte)0) is { } layout)
            foreach (var f in layout.Fields)
                for (int e = 0; f.Relative && !f.Constant && e < f.Count; e++) HidReportMap.Write(buffer, f, e, 0);
        _frameQueue.Enqueue(new QueuedFrame(buffer, report.Length, report.Seq));
        return buffer;
    }

    /// <summary>Drop the queued reports and keep their buffers: the reads
    /// went with the import or the port reset. Caller holds
    /// <see cref="_hidLock"/>.</summary>
    private void ClearFrameQueue()
    {
        _stateFrames = 0;
        while (_frameQueue.Count > 0) _spareFrames.Push(_frameQueue.Dequeue().Buffer);
    }

    private void ResetAltSettings()
    {
        foreach (var kv in Descriptors.Endpoints)
        {
            if (kv.Value.TransferType == 1)
                Audio?.ResetAltSetting(kv.Value.InterfaceNumber);
        }
    }

    // ── Reply plumbing ───────────────────────────────────────────────────
    //
    // Sends are guarded: the pacing pump and the input pump complete URBs
    // from their own threads, and a socket being torn down mid-completion
    // must not take a background thread (and with it the process) down.
    // The connection's own reader thread notices the closed socket and
    // runs the detach path.

    private void SendError(uint seqnum, int status)
        => SendRetSubmit(seqnum, status, 0, null);

    /// <summary>The connection that holds the device, its send lock taken,
    /// or null, for an answer to a read the caller dequeues in this hold of
    /// <see cref="_hidLock"/>. The answer's place on the wire is fixed here:
    /// answers leave in the order their reads were dequeued, whichever thread
    /// sends them, and a RET_UNLINK of the read, which HandleUnlink sends
    /// only after a hold of its own, follows the read's RET_SUBMIT, as its
    /// status 0 says it does (usbip_protocol.rst, USBIP_RET_UNLINK). A
    /// completed URB's RET_SUBMIT goes ahead of the RET_UNLINK in Linux's
    /// stub too (stub_tx.c stub_tx_loop), and Linux's vhci gives the URB
    /// back on the RET_UNLINK and drops the connection on a RET_SUBMIT that
    /// follows it (vhci_rx.c). The answer also goes to the import that sent
    /// the read: DetachConnection clears an import's reads in a hold of
    /// this lock before it lets the device go, so a read still parked here
    /// is the current import's. The caller sends with
    /// <see cref="SendHeld"/>, which releases the send lock, and takes no
    /// lock in between. Caller holds <see cref="_hidLock"/>.</summary>
    private UsbipServer.Connection? HoldSendLocked()
    {
        var c = Volatile.Read(ref _connection);
        c?.EnterSend();
        return c;
    }

    /// <summary>A RET_SUBMIT on a connection <see cref="HoldSendLocked"/>
    /// returned, then its send lock released.</summary>
    private static void SendHeld(UsbipServer.Connection? c, uint seqnum, int status, int actualLength, ReadOnlySpan<byte> inPayload)
    {
        if (c == null) return;
        try { c.SendRetSubmitNonIso(seqnum, status, actualLength, inPayload); }
        catch (Exception e)
        {
            // The read's answer is lost with the connection that failed.
            // Logged, so a host that waits on it has a cause on record.
            DeviceOrchestrator.LogDiag($"usbip send: the answer to read {seqnum} was not sent: {e.GetType().Name}: {e.Message}");
        }
        finally { c.ExitSend(); }
    }

    private void SendRetSubmit(uint seqnum, int status, int actualLength, byte[]? inPayload)
    {
        var c = _connection;
        if (c == null) return;
        try { c.SendRetSubmitNonIso(seqnum, status, actualLength, inPayload); } catch { }
    }

    /// <summary>The same reply from a span, for a caller that answers from
    /// a pooled or stack buffer.</summary>
    private void SendRetSubmitSpan(uint seqnum, int status, int actualLength, ReadOnlySpan<byte> inPayload)
    {
        var c = _connection;
        if (c == null) return;
        try { c.SendRetSubmitNonIso(seqnum, status, actualLength, inPayload); } catch { }
    }

    /// <summary>Completion callback from the audio engine's pacing thread.
    /// Builds the isochronous RET_SUBMIT per the 0.9.7.5 receive rules, on
    /// the connection the URB came on. After a drop that connection is
    /// closing, and a new import counts its seqnums from its own start
    /// (usbip-win2 context.cpp next_seqnum, a counter per device context), so
    /// the answer never goes to the device's connection of the moment.</summary>
    private void CompleteIsoOnWire(UsbAudioEngine.PendingIso p, ReadOnlySpan<byte> inCompacted, int perPacketActual)
    {
        var c = p.Import;
        if (c == null || _stop) return;
        try { c.SendRetSubmitIso(p, inCompacted, perPacketActual); } catch { }
    }

    /// <summary>The audio engine's answer to an unlink that came while it
    /// completed the URB, after the URB's RET_SUBMIT
    /// (<see cref="UsbAudioEngine.TryUnlink"/>).</summary>
    private void AnswerIsoUnlink(UsbipServer.Connection? import, uint unlinkSeqnum)
    {
        if (import == null || _stop) return;
        try { import.SendRetUnlink(unlinkSeqnum, 0); } catch { }
    }

    public void Dispose()
    {
        Retire();
        StopAndRelease(600);
    }

    /// <summary>Stop every thread this device started and close what it
    /// opened. Dispose ends here, and so does a constructor that throws
    /// partway, so every field may still be unset. Each loop checks
    /// <c>_stop</c> after a wait of at most 500 ms, and each wait on an event
    /// is woken here, so Dispose waits for none of them to time out. The
    /// input pump sleeps instead, at most <see cref="PollMs"/>, when it has
    /// no event and after a pass that failed.
    ///
    /// <para>The controller unmaps the sections once Dispose returns, so
    /// nothing here waits on the connection, and no thread reads or writes
    /// a section afterward. A thread that started closes the handles it
    /// waits on as it ends. What a constructor opened for a thread it never
    /// started is closed here. A sweep disposes the device and the
    /// controller's own teardown disposes it again: the second call
    /// returns.</para></summary>
    private void StopAndRelease(int joinMs)
    {
        lock (_lifetimeLock)
        {
            if (_stop) return;
            _stop = true;
            _connection = null;
            // Inside the lifetime lock, so a second Dispose racing this one
            // returns only once nothing can write the output section.
            lock (_publishLock) _outputClosed = true;
            // The input pump waits up to 500 ms for a frame and sees _stop
            // only when it wakes. Wake it now, as the clocks are woken
            // below, so Dispose does not wait out its timeout. It ends while
            // the audio engine stops.
            if (!_inputWakeClosed && _inputWaitEvent != IntPtr.Zero) SetEvent(_inputWaitEvent);
        }
        Audio?.Dispose();
        if (_inputThread is { } input)
            try { input.Join(joinMs); } catch { }
        else if (_inputWaitEvent != IntPtr.Zero)
        {
            lock (_lifetimeLock) _inputWakeClosed = true;
            CloseHandle(_inputWaitEvent);
        }
        _layoutClock?.Stop(joinMs);
        DisposeProtocol(joinMs);
    }

    /// <summary>Called on the constructor's thread right after the input
    /// pump starts. Coexistence probe section U sets it through reflection
    /// to fail a constructor at that point: no real failure there can be
    /// caused safely, since thread and event creation fail only when the
    /// process runs out of resources. Null outside the probe.</summary>
    internal static Action<int>? AfterInputPumpStart;

    /// <summary>Called on the input pump right before each wait for a frame.
    /// usbip_server_check (S43) sets it to hold a pump there while Dispose
    /// runs, and lets the pump go once Dispose has signaled, so the wait
    /// that follows shows whether Dispose's signal ends it: on a loaded
    /// machine no clock tells the signal from the wait's 500 ms timeout.
    /// Null outside the probe.</summary>
    internal static Action<UsbipEmulatedDevice>? BeforeInputWait;

    /// <summary>Called on the input pump right after each wait for a frame,
    /// with the wait's result: WAIT_OBJECT_0 when the input event ended it,
    /// WAIT_TIMEOUT when its 500 ms ran out (<see cref="BeforeInputWait"/>).
    /// Null outside the probe.</summary>
    internal static Action<UsbipEmulatedDevice, uint>? AfterInputWait;

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial uint WaitForSingleObject(IntPtr handle, uint ms);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetEvent(IntPtr h);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(IntPtr h);
}
