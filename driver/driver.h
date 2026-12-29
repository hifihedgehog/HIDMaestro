/*
 * HIDMaestro: UMDF2 Virtual HID Minidriver (driver-internal header)
 *
 * This is a lower filter driver under MsHidUmdf.sys. The pass-through
 * driver handles HID class registration; we just respond to IOCTLs.
 *
 * UMDF2 differences from KMDF:
 *   - Compiles as a DLL, not .sys
 *   - Uses EvtIoDeviceControl (not InternalDeviceControl)
 *   - HID_XFER_PACKET is marshalled differently (IOCTL_UMDF_HID_*)
 *   - Includes <windows.h> instead of <ntddk.h>
 */

#ifndef DRIVER_H
#define DRIVER_H

#define WIN32_NO_STATUS
#include <windows.h>
#undef WIN32_NO_STATUS
#include <ntstatus.h>
#include <wdf.h>
#include <hidport.h>
#include <devpropdef.h>

/* Hard caps on the descriptor and report buffers the driver allocates.
 * Previously lived in include/hidmaestro.h alongside an old IOCTL-based
 * design that's now obsolete (the driver and SDK communicate via shared
 * memory, not IOCTLs). Inlined here so the obsolete header can go away. */
#define HIDMAESTRO_MAX_DESCRIPTOR_SIZE  4096
#define HIDMAESTRO_MAX_REPORT_SIZE      1024

/* Release frames in the delivery acknowledgement (HIDMAESTRO_INPUT_ACK). */
#define HIDMAESTRO_RELEASE_SLOTS         8
#define HIDMAESTRO_RELEASE_FRAME_CAP     80

/* 2.4.0: release frames in the wide frames section (HIDMAESTRO_WIDE_FRAMES),
 * each up to HIDMAESTRO_MAX_REPORT_SIZE bytes. */
#define HIDMAESTRO_WIDE_RELEASE_SLOTS    32

/* v2.0.0: FeatureAnswers, REG_BINARY in SOFTWARE\HIDMaestro\Controller<N>,
 * the answers to GET_FEATURE the SDK compiles for one controller (the design
 * note's mechanism 4, FeatureStubTable.ToBlob). Every value little-endian.
 *
 * Header, 16 bytes: ULONG Length (the whole blob), ULONG Format (4), USHORT
 * EntryCount, UCHAR OnReportCount, UCHAR reserved, UCHAR OnReports[4], the
 * reports message entries follow.
 *
 * Entries, 16 bytes each (HM_FEATURE_ENTRY), then the arena: each entry's
 * message bytes, its sizes largest first, then its pages, Size bytes each.
 * An echo entry has no page and answers with the last SET on its report.
 * Successive GETs take an entry's pages in turn. A message entry stays on
 * its last until a SET on its report, a plain entry goes on to its first.
 *
 * The SDK carries the same limits (FeatureStubTable.Max*) and refuses a
 * model past one at load. A blob past one fails the start.
 *
 * 2.4.0: format 5 is the same blob with each entry's Size and MinLength
 * 16 bits wide (HM_FEATURE_ENTRY_WIDE), for answers past 64 bytes up to
 * HM_FEATURE_MAX_ANSWER: a precision touchpad's certification report is 257
 * bytes with its ID (Microsoft, Windows Precision Touchpad collection). The
 * SDK writes format 5 only when an answer is that long, so a table that
 * fits format 4 reads the same to every driver. */
#define HM_FEATURE_FORMAT           4
#define HM_FEATURE_FORMAT_WIDE      5
#define HM_FEATURE_MAX_ANSWER       1024
#define HM_FEATURE_HEADER           16
#define HM_FEATURE_ENTRY_SIZE       16
#define HM_FEATURE_MAX_ENTRIES      64
#define HM_FEATURE_MAX_DATA         64
#define HM_FEATURE_MAX_PAGES        16
#define HM_FEATURE_MAX_ONREPORTS    4
#define HM_FEATURE_MAX_ARENA        16384
#define HM_FEATURE_MAX_MESSAGE      8
#define HM_FEATURE_MAX_SIZES        4
#define HM_FEATURE_MAX_BLOB         (HM_FEATURE_HEADER + HM_FEATURE_MAX_ENTRIES * HM_FEATURE_ENTRY_SIZE + HM_FEATURE_MAX_ARENA)
#define HM_FEATURE_FLAG_MESSAGE     0x01
#define HM_FEATURE_FLAG_PARAM       0x02
#define HM_FEATURE_FLAG_ECHO        0x04
#define HM_FEATURE_FLAG_REPLY_HEAD  0x08
#define HM_FEATURE_FLAG_NOTIFY      0x10
#define HM_FEATURE_FLAGS_KNOWN      0x1F

#pragma pack(push, 1)
typedef struct _HM_FEATURE_ENTRY {
    UCHAR   Id;             /* the report ID the GET arrives on, 0 without IDs */
    UCHAR   Flags;          /* HM_FEATURE_FLAG_* */
    UCHAR   OnSlot;         /* index into OnReports, message entries */
    UCHAR   At;             /* the message's offset in the kept SET */
    UCHAR   ValueLength;    /* the message's length */
    UCHAR   ParamAt;        /* the parameter's offset, HM_FEATURE_FLAG_PARAM */
    UCHAR   ParamValue;
    UCHAR   PageCount;
    UCHAR   Size;           /* each page's length */
    UCHAR   MinLength;      /* a shorter request is too small */
    UCHAR   SizeCount;      /* the sizes served, largest first, or 0 */
    UCHAR   Reserved1;
    USHORT  ArenaOffset;    /* the message's first byte in the arena */
    USHORT  Reserved2;
} HM_FEATURE_ENTRY;
#pragma pack(pop)
C_ASSERT(sizeof(HM_FEATURE_ENTRY) == HM_FEATURE_ENTRY_SIZE);

/* 2.4.0: a format 5 entry, 16 bytes: the same fields, with Size and
 * MinLength 16 bits wide after SizeCount. */
#pragma pack(push, 1)
typedef struct _HM_FEATURE_ENTRY_WIDE {
    UCHAR   Id;
    UCHAR   Flags;
    UCHAR   OnSlot;
    UCHAR   At;
    UCHAR   ValueLength;
    UCHAR   ParamAt;
    UCHAR   ParamValue;
    UCHAR   PageCount;
    UCHAR   SizeCount;
    UCHAR   Reserved1;
    USHORT  Size;           /* each page's length, up to HM_FEATURE_MAX_ANSWER */
    USHORT  MinLength;
    USHORT  ArenaOffset;
} HM_FEATURE_ENTRY_WIDE;
#pragma pack(pop)
C_ASSERT(sizeof(HM_FEATURE_ENTRY_WIDE) == HM_FEATURE_ENTRY_SIZE);

/* An entry as the driver keeps it, read from either format. */
typedef struct _HM_FEATURE_SLOT {
    UCHAR   Id;
    UCHAR   Flags;
    UCHAR   OnSlot;
    UCHAR   At;
    UCHAR   ValueLength;
    UCHAR   ParamAt;
    UCHAR   ParamValue;
    UCHAR   PageCount;
    UCHAR   SizeCount;
    USHORT  Size;
    USHORT  MinLength;
    USHORT  ArenaOffset;
} HM_FEATURE_SLOT;

/* v2.0.0: CachedInputReportIds, REG_BINARY beside it: the input report IDs
 * the polled GET_INPUT_REPORT answers, and it refuses every other. Empty
 * answers each input report's ID. */
#define HM_CACHED_INPUT_IDS_MAX     16

/* The items of the PID State report a program publishes: the effect block
 * index and the six flags of State_Flags (k_pidStateUsages). */
#define HM_PID_STATE_ITEMS          7
/* The words of a bitmap with one bit for each effect number a report can
 * carry, 0 to 255 (HIDMAESTRO_SHARED_PID_STATE.StateWaiting). */
#define HM_PID_STATE_WORDS          8

/* v2.0.0: what the driver writes into DriverConfigError before it fails a
 * start under the version contract, naming the value it could not read. */
#define HIDMAESTRO_CONFIG_ERROR_FEATURE_ANSWERS     1
#define HIDMAESTRO_CONFIG_ERROR_CACHED_INPUT_IDS    2
#define HIDMAESTRO_CONFIG_ERROR_LIVE_FEATURE        3

/*
 * Common definitions shared with the vhidmini2 sample.
 * These must match what MsHidUmdf.sys expects.
 */
/*
 * v1.1.39: IOCTL_UMDF_HID_* corrected values per WDK
 * <hidport.h> (10.0.26100/km/hidport.h:196-200):
 *
 *   #define IOCTL_UMDF_HID_SET_FEATURE        HID_CTL_CODE(20)  = 0x000B0053
 *   #define IOCTL_UMDF_HID_GET_FEATURE        HID_CTL_CODE(21)  = 0x000B0057
 *   #define IOCTL_UMDF_HID_SET_OUTPUT_REPORT  HID_CTL_CODE(22)  = 0x000B005B
 *   #define IOCTL_UMDF_HID_GET_INPUT_REPORT   HID_CTL_CODE(23)  = 0x000B005F
 *
 * Pre-1.1.39, this header defined fabricated values (0x210003, 0x210007,
 * 0x21000B, 0x21000F) that DO NOT match what mshidumdf delivers. Every
 * SetFeature/GetFeature/SetOutputReport/GetInputReport handler we
 * shipped since v1.1.35 has compiled but never fired: the case
 * statement constants didn't match the framework's IoControlCode, so
 * dispatch fell through to default and returned STATUS_NOT_IMPLEMENTED.
 *
 * <hidport.h> already provides the right values via <hidclass.h> +
 * HID_CTL_CODE; we just include hidport.h in driver.h above. These
 * #ifndef guards are kept only as a safety net in case the WDK header
 * is unavailable, but should never actually fire on a current WDK.
 */
#ifndef IOCTL_UMDF_HID_SET_FEATURE
#define IOCTL_UMDF_HID_SET_FEATURE          HID_CTL_CODE(20)
#endif
#ifndef IOCTL_UMDF_HID_GET_FEATURE
#define IOCTL_UMDF_HID_GET_FEATURE          HID_CTL_CODE(21)
#endif
#ifndef IOCTL_UMDF_HID_SET_OUTPUT_REPORT
#define IOCTL_UMDF_HID_SET_OUTPUT_REPORT    HID_CTL_CODE(22)
#endif
#ifndef IOCTL_UMDF_HID_GET_INPUT_REPORT
#define IOCTL_UMDF_HID_GET_INPUT_REPORT     HID_CTL_CODE(23)
#endif

/* ------------------------------------------------------------------ */
/*  Device context                                                     */
/* ------------------------------------------------------------------ */

/* Shared memory layout: written by user-mode, read by driver
 * Contains BOTH native HID report data AND GIP data for XUSB GET_STATE.
 * Total size: 4 + 4 + 256 + 14 = 278 bytes.
 *
 * Data[] is 256 bytes to cover every HID input report size in the profile
 * database without truncation. DualSense BT report 0x31 is 78 bytes;
 * Switch Pro standard input reports can run to ~64; gyro/accelerometer
 * passthrough on these pads writes motion values LATE in the report, so
 * the prior 64-byte pipe clipped exactly the motion fields consumers
 * (Dolphin, Cemu, yuzu/Citron, RetroArch) need. 256 matches the mirror
 * in SHARED_OUTPUT and gives headroom for custom profile descriptors. */
#pragma pack(push, 1)
typedef struct _HIDMAESTRO_SHARED_INPUT {
    volatile ULONG  SeqNo;           /* Incremented each write */
    ULONG           DataSize;        /* HID input report data size (excluding Report ID) */
    UCHAR           Data[256];       /* HID input report data (native descriptor format) */
    UCHAR           GipData[14];     /* GIP-format data for XUSB GET_STATE (always 14 bytes) */
    /* v1.3.5: vendor-blob mode-switch path. Driver passes
     * ExtendedReportData verbatim when ExtendedReportSize > 0. */
    ULONG           ExtendedReportSize;
    UCHAR           ExtendedReportData[80];
} HIDMAESTRO_SHARED_INPUT, *PHIDMAESTRO_SHARED_INPUT;
#pragma pack(pop)

typedef struct _DEVICE_CONTEXT {

    WDFDEVICE   Device;

    /* HID report descriptor (set by user-mode, returned to HID class) */
    UCHAR   ReportDescriptor[HIDMAESTRO_MAX_DESCRIPTOR_SIZE];
    ULONG   ReportDescriptorSize;

    /* HID device descriptor (wraps ReportDescriptorSize) */
    HID_DESCRIPTOR          HidDescriptor;
    HID_DEVICE_ATTRIBUTES   HidDeviceAttributes;

    /* Input report byte length (Report ID + data, from HID caps) */
    ULONG   InputReportByteLength;

    /* The input report a data-only frame goes out as (0 if no Report
     * IDs): the SDK's InputReportId, or without it the first Report ID
     * item of the descriptor's first Application Collection. */
    UCHAR   FirstInputReportId;

    /* FirstInputReportId came from the registry's InputReportId. */
    BOOLEAN InputReportIdConfigured;

    /* v2.0.0: the descriptor declares report IDs, and each input report's
     * declared length, its ID byte included, by ID. Without IDs the one
     * input report's length is at [0]. Built from the descriptor at add
     * (BuildInputLengths). An extended frame goes out only at its report's
     * length. */
    BOOLEAN UsesReportIds;
    USHORT  InputLengths[256];

    /* The report IDs a PID report can arrive on, by ID: the canonical six
     * and each report of a Logical Collection whose usage an SDK's
     * PidReportIdExtractor reads as a PID report. Built at add
     * (BuildPidCandidates). A request on any other ID takes no part of the
     * PID block, so it never needs the PID state section. A descriptor that
     * does not name the PID usage page has none: its reports on those IDs
     * are the device's own. */
    BOOLEAN PidCandidate[256];

    /* The PID State report where the descriptor declares it as an input
     * report (BuildPidStateLayout): its ID, 0 for none, and where each item
     * a program publishes lies in it, from the first bit after the ID byte.
     * Bits is 0 for an item the descriptor leaves out. */
    UCHAR   PidStateInputId;
    struct {
        USHORT Bit;
        UCHAR  Bits;
    } PidStateItem[HM_PID_STATE_ITEMS];

    /* 2.4.5: the effect number of the last state a read carried, behind
     * which the search for the next one starts, and whether a state was the
     * last report of all, so that a waiting frame has the next turn
     * (TakeReportLocked). Under InputLock. */
    UCHAR   StateLast;
    BOOLEAN StateWentLast;
    /* The section's StateReportCount as the worker read it last. Worker
     * thread only. */
    ULONG   StateSeen;

    /* v2.0.0: the version contract held at add (decision (c)): the version
     * section of the index the identity entry names speaks protocol 4 and
     * carries this devnode's identity tag. Only then does the driver read
     * the controller's v2.0.0 values. Set once, for the devnode's life. */
    BOOLEAN Contract;
    WCHAR   IdentityToken[40];

    /* v2.0.0: FeatureAnswers, parsed at add under the contract. The data
     * of the last SET_FEATURE on each report a message entry follows, up
     * to HM_FEATURE_MAX_DATA bytes, from the report ID for a descriptor
     * with IDs and from the first data byte for one without, and each
     * entry's next page. FeatureLock guards the kept data and the pages. */
    SRWLOCK FeatureLock;
    ULONG   FeatureCount;
    ULONG   FeatureOnReportCount;
    UCHAR   FeatureOnReports[HM_FEATURE_MAX_ONREPORTS];
    HM_FEATURE_SLOT FeatureEntries[HM_FEATURE_MAX_ENTRIES];
    UCHAR   FeatureArena[HM_FEATURE_MAX_ARENA];
    ULONG   FeatureArenaSize;
    UCHAR   FeatureKept[HM_FEATURE_MAX_ONREPORTS][HM_FEATURE_MAX_DATA];
    ULONG   FeatureKeptLength[HM_FEATURE_MAX_ONREPORTS];
    UCHAR   FeaturePage[HM_FEATURE_MAX_ENTRIES];

    /* v2.0.0: CachedInputReportIds, read under the contract. With a list,
     * GET_INPUT_REPORT answers the listed IDs alone, so a reply a protocol
     * host sends is never the polled report. */
    ULONG   CachedInputIdCount;
    UCHAR   CachedInputIds[HM_CACHED_INPUT_IDS_MAX];

    /* The latest report of each input report ID, for GET_INPUT_REPORT
     * (AllocateLatestReports, KeepLatestLocked, LatestReportLocked): where
     * each ID's begins in LatestReports, the room it has there, which is
     * its declared length, and the length held, 0 until one goes out. NULL
     * on a descriptor with one input report, whose latest is InputReport.
     * The held lengths and bytes are under InputLock. */
    UCHAR  *LatestReports;
    ULONG   LatestOffset[256];
    USHORT  LatestRoom[256];
    USHORT  LatestSize[256];

    /* The held reports are an ended program's, or the all-zero one of a
     * zeroed section: the owner pipe closed (OwnerGone), or the worker read
     * a section zeroed since or the first frame of a program that counts
     * from 0 (ProcessSharedInput). They stand until the next program's
     * first report, which ends those of every ID. Worker thread only. */
    BOOLEAN LatestEnded;
    /* The held reports are the next program's, whose frame the worker read
     * after the pipe closed and before OwnerGone (NextProgramWrites).
     * OwnerGone then leaves them: its release frames let go of what the
     * ended program held. Worker thread only. */
    BOOLEAN LatestNext;

    /* The frame the worker read last, which a frame read must differ from
     * to go out: its SeqNo, and from 2.1.0 its data, the data lane's and
     * the extended lane's sizes as the frame path clamps them and their
     * bytes (SameAsSeen). A next program before 2.1.0 counts from 0 and can
     * repeat the SeqNo with other data, a frame v2.0.3 skipped. All zero is
     * a zeroed section or none. Kept across OwnerGone and the recycle, where
     * v2.0.3 forgot the SeqNo, unless they drop a frame no read carried, as
     * v2.0.3 dropped it. A frame the driver does not send leaves
     * SharedMemSeqNo and the cache as they were. The worker reads the
     * section into Frames[SeenFrame ^ 1] and a frame it keeps flips
     * SeenFrame, so the frame read last stays in Frames[SeenFrame] with no
     * copy. Worker thread only. */
    ULONG   SeenSeqNo;
    ULONG   SeenDataSize;
    ULONG   SeenExtSize;
    ULONG   SeenFrame;
    HIDMAESTRO_SHARED_INPUT Frames[2];
    /* 2.4.0: a frame longer than ExtendedReportData, whole, read from the
     * wide frames section with the Frames buffer of the same index
     * (ReadSharedInput). Worker thread only. */
    UCHAR   WideFrames[2][HIDMAESTRO_MAX_REPORT_SIZE];

    /* 2.1.0: the worker has read a frame since the device context's add, so
     * a frame read now was written after the context before it went
     * (ProcessSharedInput, InputReportFirstRead). Worker thread only. */
    BOOLEAN ReadAFrame;

    /* 2.1.0: the frame read last was read since the last reset, OwnerGone
     * or the recycle, where v2.0.3 forgot the SeqNo, so v2.0.3's SeqNo is
     * the same. A frame that repeats it with other data is skipped as v2.0.3
     * skipped it only then (ProcessSharedInput). Worker thread only. */
    BOOLEAN SeenSinceReset;

    /* 2.1.0: the frame path skipped a frame that repeats the SeqNo with
     * other data once the watched program's pipe had closed, the next
     * program's. OwnerGone clears it, and the worker reads the section
     * after OwnerGone when it was set. Worker thread only. */
    BOOLEAN SkippedAtEnd;

    /* 2.1.0: the worker read a next program's start with no watch open
     * (ProcessSharedInput), and the cache write that follows resets the
     * delivered gate. Worker thread only. */
    BOOLEAN RestartSeen;

    /* v2.0.0: LiveFeatureReport, read under the contract: one plus the
     * ID of the feature report whose answer is the device's state, or 0
     * for none. The SDK writes that answer on each frame's data lane, and
     * the worker keeps the latest in LiveFeature, under InputLock, for
     * GET_FEATURE to copy out. On a descriptor without report IDs every
     * GET is report 0's. */
    ULONG   LiveFeatureReport;
    UCHAR   LiveFeature[256];
    ULONG   LiveFeatureSize;

    /* Latest raw input report for HID READ_REPORT (native descriptor format) */
    UCHAR   InputReport[HIDMAESTRO_MAX_REPORT_SIZE];
    ULONG   InputReportSize;
    BOOLEAN InputReportReady;

    /* Product string (returned on IOCTL_HID_GET_STRING / HID_STRING_ID_IPRODUCT) */
    WCHAR   ProductString[128];
    ULONG   ProductStringBytes; /* size in bytes including null terminator */

    /* Manufacturer string (returned on IOCTL_HID_GET_STRING / HID_STRING_ID_IMANUFACTURER).
     * Empty for a profile without one. ManufacturerStringKnown is FALSE for a
     * controller of an SDK before 2.4.4, which writes no value for it. */
    WCHAR   ManufacturerString[128];
    ULONG   ManufacturerStringBytes; /* size in bytes including null terminator */
    BOOLEAN ManufacturerStringKnown;

    /* Serial number string (returned on IOCTL_HID_GET_STRING / HID_STRING_ID_ISERIALNUMBER).
     * The SDK's SerialString value: the serial a real device of the kind
     * gives, empty when it has none. Without the value, as an SDK before
     * 2.4.4 leaves it, HM-CTL- and the controller index. */
    WCHAR   SerialString[64];
    ULONG   SerialStringBytes;

    /* Queues */
    WDFQUEUE    DefaultQueue;        /* Parallel: HID IOCTLs + our custom IOCTLs */
    WDFQUEUE    ManualQueue;         /* Manual: pending IOCTL_HID_READ_REPORT */

    /* Synchronization. Slim reader/writer locks, taken exclusive only:
     * an uncontended acquire and release stay in this process. UMDF's wait
     * lock is an auto-reset event, a WaitForSingleObjectEx to acquire and a
     * SetEvent to release, two system calls on every frame that takes it
     * (WDF's mxeventum.h, MxEvent::WaitFor and MxEvent::Set). Zeroed with
     * the context, which is SRWLOCK_INIT, and nothing to free. */
    SRWLOCK InputLock;
    SRWLOCK OutputLock;

    /* 2.4.5: where the reader stood when a wait for it ran out
     * (WaitForReader), under OutputLock. */
    ULONG   ReaderStoodAt;

    /* Shared memory data injection (bypasses upper filter drivers) */
    HANDLE  SharedMemHandle;     /* CreateFileMapping handle */
    PVOID   SharedMemPtr;        /* MapViewOfFile pointer */
    ULONG   SharedMemSeqNo;      /* Last sequence number we processed */

    /* Sequence-number gate for IOCTL_HID_READ_REPORT. The READ_REPORT
     * handler returns a cached input report immediately ONLY when there's
     * new data since the last delivery: from 2.1.0 a pending frame whose
     * SeqNo comes after LastDeliveredInputSeqNo (CachedAfterDeliveredLocked),
     * 0 for none delivered since a reset. Otherwise the request is parked in
     * ManualQueue and the worker thread
     * completes it on the next ProcessSharedInput tick, or the handler's
     * look after parking finds a frame the worker cached meanwhile
     * (DeliverParked). Without this gate,
     * HIDClass hammers READ_REPORT in a tight loop because every call
     * returns instantly with stale data: the original CPU saturation
     * culprit. */
    ULONG   LastDeliveredInputSeqNo;

    /* 2.1.0: the cached report is a frame no READ_REPORT has carried yet.
     * The worker sets it as it caches a frame it sends, before it looks for
     * a read parked, and whichever read carries the frame clears it, so a
     * frame goes out once. A zeroed section clears it. The recycle keeps it,
     * and OwnerGone keeps it with no release frames and puts it ahead of
     * them otherwise, unless it is InputReportFirstRead, or
     * InputReportAfterEnd at the recycle or beside release frames. Under
     * InputLock. */
    BOOLEAN InputReportPending;

    /* 2.1.0: InputReportFirstRead, the pending frame is the first frame
     * this device context read, which a context before it may have sent
     * (the device added again): OwnerGone and the recycle drop it as v2.0.3
     * dropped it. InputReportAfterEnd, it was read once the watched
     * program's pipe had closed, so it can be the next program's: a late
     * READ_REPORT takes it under v2.0.3's greater-than test, and the recycle
     * drops it, and OwnerGone beside release frames. Each holds only while
     * InputReportPending does. Under InputLock. */
    BOOLEAN InputReportFirstRead;
    BOOLEAN InputReportAfterEnd;

    /* 2.1.0: frames the worker has cached. A READ_REPORT that parks looks
     * again once it is in the queue and takes the pending frame only when
     * one was cached since its first look: that frame came while the read
     * was waiting, and a read parked then gets it. A frame cached before
     * the first look stays under the test of a read that comes after a
     * frame (CachedAfterDeliveredLocked). Under InputLock. */
    ULONG   InputPublishCount;

    /* Event-driven IPC: SDK signals InputDataEvent after every seqlock write,
     * the worker thread (WorkerThread) waits on (StopEvent, InputDataEvent)
     * and processes frames. Replaces the old 1ms WdfTimer busy-poll which
     * saturated CPU cores at scale. A 50 ms safety timeout on WaitForMultiple
     * Objects keeps things moving if a signal is ever dropped. */
    HANDLE  InputDataEvent;      /* OpenEvent on Global\HIDMaestroInputEvent<N> */
    HANDLE  StopEvent;            /* Named: Global\HIDMaestroStopEvent<N>, or
                                  * unnamed when that name is unusable
                                  * (CreateHostEvent) */
    volatile LONG TearingDown;   /* issue #38: set by ReleaseIndexObjects
                                  * BEFORE it signals StopEvent. StopEvent is
                                  * a named object shared with every other
                                  * context at this index and with foreign
                                  * processes' sweeps, so a signal alone does
                                  * not mean THIS device is going away. The
                                  * worker exits only when this flag is set;
                                  * any other StopEvent wake is absorbed
                                  * (reset + recycle), so a live device can
                                  * never be left worker-less. */
    HANDLE  WorkerThread;        /* CreateThread handle */

    /* Delivery acknowledgement (issue #67). The SDK pre-creates
     * Global\HIDMaestroInputAck<N> (HIDMAESTRO_INPUT_ACK) and the auto-reset
     * Global\HIDMaestroInputAckEvent<N> beside the input section. When a
     * READ_REPORT completes with a frame, the driver notes that frame's
     * SeqNo (AckPending). When HID class sends its next READ_REPORT, which
     * it does only after its completion routine has put that frame in its
     * buffer, the driver stores the SeqNo and signals the event. A keyboard
     * or mouse writer holds the next frame until then, so a click's press,
     * a key tap and every relative delta arrive, and arrive in order:
     * acknowledging at completion let the next frame's completion overtake
     * this one's on a busy machine. Opened with the input section, best
     * effort. An SDK that does not create them gets the latest-wins
     * behavior every gamepad uses. Every access is under InputLock, which
     * the read path already holds. */
    BOOLEAN AckPending;
    ULONG   AckPendingSeqNo;
    HANDLE  InputAckMemHandle;
    volatile LONG *InputAckMemPtr;
    HANDLE  InputAckEvent;
    WCHAR   InputAckMappingName[64];  /* e.g. L"Global\\HIDMaestroInputAck0" */
    /* 2.4.0: the wide frames section (HIDMAESTRO_WIDE_FRAMES), mapped and
     * let go with the acknowledgement, under InputLock. The worker reads
     * its input frame without the lock: the worker alone maps it. */
    HANDLE  WideMemHandle;
    PVOID   WideMemPtr;
    WCHAR   WideMappingName[64];      /* e.g. L"Global\\HIDMaestroWideFrames0" */
    WCHAR   InputAckEventName[64];    /* e.g. L"Global\\HIDMaestroInputAckEvent0" */
    WCHAR   RemoveEventName[64];      /* e.g. L"Global\\HIDMaestroRemoveEvent0" */
    WCHAR   RemovedEventName[64];     /* e.g. L"Global\\HIDMaestroRemovedEvent0" */

    /* The SDK's request that the device leave as an unplugged one does
     * (OpenEvent on RemoveEventName, SYNCHRONIZE), and the driver's answer
     * that it has failed itself (OpenEvent on RemovedEventName,
     * EVENT_MODIFY_STATE). Both NULL against an SDK that makes neither.
     * Opened and closed with InputDataEvent, on the worker thread. */
    HANDLE  RemoveEvent;
    HANDLE  RemovedEvent;

    /* Owner watch (issue #67). The SDK holds the server end of
     * \\.\pipe\HIDMaestroOwner<N> for as long as the controller lives. The
     * worker connects and keeps one read pending, which completes when that
     * end closes, on Dispose or when the consumer's process ends however
     * it ends. The worker then queues the release frames from the
     * acknowledgement section. Opened and closed by the worker only. */
    HANDLE  OwnerPipe;
    HANDLE  OwnerReadEvent;               /* manual reset, the read's OVERLAPPED event */
    OVERLAPPED OwnerOverlapped;
    UCHAR   OwnerReadByte;
    WCHAR   OwnerPipeName[64];            /* e.g. L"\\\\.\\pipe\\HIDMaestroOwner0" */

    /* Version handshake (v2.0.0). The SDK creates
     * Global\HIDMaestroVersion<N> (HIDMAESTRO_VERSION_INFO) beside the input
     * section with its own half filled in. The driver writes its half each
     * time it opens the input section, then lets go of the section. An SDK
     * that predates it creates no section, and the open fails quietly. */
    WCHAR   VersionMappingName[64];       /* e.g. L"Global\\HIDMaestroVersion0" */

    /* 2.1.0: the signal gate (hm_contract.h, HIDMAESTRO_SIGNAL). The worker
     * maps the section with the input section, sets
     * HIDMAESTRO_SIGNAL_CAP_INPUT_WAITERS, counts itself in InputWaiters
     * across each wait on the input event and takes InputHandoff before
     * it. Kept mapped until the device goes, as the acknowledgement is.
     * NULL against an SDK that makes no such section, and the SDK signals
     * every frame. */
    WCHAR   SignalMappingName[64];        /* e.g. L"Global\\HIDMaestroSignal0" */
    HANDLE  SignalMemHandle;
    struct _HIDMAESTRO_SIGNAL *SignalPtr;  /* hm_contract.h, included below */
    BOOLEAN SignalBroken;                  /* the count was found below zero: never announce again */

    /* 2.1.0: AckSignal under the contract. FALSE when the controller's SDK
     * said no thread waits on the acknowledgement's event: DeliveredSeqNo
     * is still stored on every delivery, and only the SetEvent is skipped.
     * TRUE otherwise, a program before 2.1.0 included. Set at add. */
    BOOLEAN AckSignal;

    /* Release frames waiting for a READ_REPORT, under InputLock. 2.1.0: one
     * slot more, for the program's last frame no read carried, which
     * OwnerGone puts ahead of them. 2.4.0: as many as the wide frames
     * section holds, each up to a whole report. ReleaseFromWide: they came
     * from that section, which counts the ones a read carries
     * (ReleaseServed), from ReleaseServedFrom on. */
    UCHAR   ReleaseFrames[HIDMAESTRO_WIDE_RELEASE_SLOTS + 1][HIDMAESTRO_MAX_REPORT_SIZE];
    ULONG   ReleaseSizes[HIDMAESTRO_WIDE_RELEASE_SLOTS + 1];
    ULONG   ReleaseCount;
    ULONG   ReleaseNext;
    BOOLEAN ReleaseFromWide;
    ULONG   ReleaseServedFrom;

    WCHAR   InputEventName[64];  /* e.g. L"Global\\HIDMaestroInputEvent0" */
    WCHAR   StopEventName[64];   /* e.g. L"Global\\HIDMaestroStopEvent0" */
    WCHAR   OutputEventName[64]; /* e.g. L"Global\\HIDMaestroOutputEvent0" */

    /* Output-ring doorbell (issue #34). Auto-reset named event created at
     * EvtDeviceAdd; PublishOutput signals it after the ring Head is
     * published so the SDK's reader can block instead of polling every
     * 8 ms. NULL when creation failed; publish simply skips the signal
     * and an event-less SDK falls back to its poll cadence. While NULL the
     * worker tries again each time it maps the input section, on each idle
     * timeout and every 256 frames (TryCreateDoorbell). */
    HANDLE  OutputSignalEvent;

    /* Multi-instance: controller index (0, 1, 2, 3) */
    ULONG   ControllerIndex;
    WCHAR   ConfigRegPath[64];      /* e.g. L"SOFTWARE\\HIDMaestro\\Controller0" */
    WCHAR   SharedMappingName[64];  /* e.g. L"Global\\HIDMaestroInput0" */
    WCHAR   OutputMappingName[64];  /* e.g. L"Global\\HIDMaestroOutput0" */

    /* Output channel: host→device pass-through (rumble, haptics, FFB, LED).
     * Driver/companion are dumb pass-throughs; the consumer (PadForge or test
     * app) opens this section read-only and decodes by (Source, ReportId). */
    HANDLE  OutputMemHandle;
    PVOID   OutputMemPtr;
    ULONG   OutputWriteCount;       /* Stale-detection: writes since last re-open (#2) */

    /* PID FFB state channel. Consumer→driver state for HidD_GetFeature
     * responses on the canonical PID Report IDs (0x12 Block Load, 0x13
     * Pool, 0x14 State), and to HidD_GetInputReport on the PID State
     * report. Driver reads via seqlock on IOCTL_UMDF_HID_GET_FEATURE and
     * GET_INPUT_REPORT; consumer writes via HMController.PublishPid* methods.
     * Lazy-mapped: NULL until the SDK creates Global\HIDMaestroPidState<N>. */
    HANDLE  PidStateMemHandle;
    PVOID   PidStateMemPtr;
    WCHAR   PidStateMappingName[64]; /* e.g. L"Global\\HIDMaestroPidState0" */

} DEVICE_CONTEXT, *PDEVICE_CONTEXT;

/* Delivery acknowledgement, Global\HIDMaestroInputAck<N> (issue #67). A
 * separate section, so no existing layout changes: readers of the input,
 * output and PID sections never see it. The SDK creates and zeroes it, and the
 * driver sets Capabilities when it opens the section and stores each
 * delivered frame's SeqNo in DeliveredSeqNo. A writer that finds
 * Capabilities zero is talking to a driver without acknowledgement and
 * must not wait for one.
 *
 * Release frames: for a keyboard or mouse, the SDK keeps here, per input
 * report, the report that lets go of everything the last one held (keys and
 * buttons up, relative motion zero, absolute axes where they were). The
 * driver sends them when the consumer's end of the owner pipe closes,
 * whether by Dispose or because its process ended, so a key held at that
 * moment does not repeat until the device is removed. ReleaseSeq is a
 * seqlock, odd while the SDK rewrites the frames. */
#define HIDMAESTRO_INPUT_ACK_CAP_DELIVERED  0x00000001u
#define HIDMAESTRO_INPUT_ACK_CAP_RELEASE    0x00000002u  /* owner pipe is watched */
/* 2.4.0: the driver has the wide frames section mapped (HIDMAESTRO_WIDE_FRAMES):
 * it sends an input frame longer than ExtendedReportData and the release
 * frames kept there. DriverCapabilities of the version section carries it
 * from the add on. */
#define HIDMAESTRO_INPUT_ACK_CAP_WIDE       0x00000004u
/* 2.4.0: the SDK's, not the driver's. The program on this index writes the
 * wide frames section. The SDK sets it once it has zeroed both sections,
 * and the driver's rebuild of the word keeps it. A program before 2.4.0
 * zeroes this section and never the wide one, so a driver that outlives a
 * 2.4.0 program does not send that program's release frames for the next. */
#define HIDMAESTRO_INPUT_ACK_SDK_WIDE       0x40000000u
/* Driver state, not a capability. The driver sets it in Capabilities when
 * the owner watch it held ends (OwnerGone) and connects a watch only while
 * it is clear. A program that starts on the index creates this section and
 * zeroes it, which clears the bit. A program that is not elevated can only
 * open the section for reading, so it cannot. The SDK's census reads it
 * (OwnerCensus.LegacyPipeLive). No SDK tests it as a capability. */
#define HIDMAESTRO_INPUT_ACK_WATCH_ENDED    0x80000000u
#pragma pack(push, 1)
typedef struct _HIDMAESTRO_RELEASE_FRAME {
    ULONG           Size;
    UCHAR           Data[HIDMAESTRO_RELEASE_FRAME_CAP];   /* report ID first when used */
} HIDMAESTRO_RELEASE_FRAME;

typedef struct _HIDMAESTRO_INPUT_ACK {
    volatile LONG   DeliveredSeqNo;  /* SeqNo of the last frame a READ_REPORT carried */
    volatile LONG   Capabilities;    /* HIDMAESTRO_INPUT_ACK_CAP_* */
    volatile LONG   ReleaseSeq;
    volatile LONG   ReleaseCount;    /* frames in Release, at most HIDMAESTRO_RELEASE_SLOTS */
    HIDMAESTRO_RELEASE_FRAME Release[HIDMAESTRO_RELEASE_SLOTS];
} HIDMAESTRO_INPUT_ACK, *PHIDMAESTRO_INPUT_ACK;

/* 2.4.0: frames longer than the input section's ExtendedReportData and than
 * a release slot of the acknowledgement, Global\HIDMaestroWideFrames<N>. A
 * separate section, as the acknowledgement is, so no layout before it
 * changes. The SDK creates and zeroes it beside the acknowledgement, before
 * the input event, and the driver maps it with the acknowledgement.
 *
 * Input: a frame longer than ExtendedReportData, whole, report ID first
 * when used. The SDK writes it while the input section's SeqNo is odd and
 * sets ExtendedReportSize to its length, and the driver copies it inside
 * its read of the input section, so that one SeqNo covers both. A frame
 * the driver cannot read here is not sent. It never falls back to the data
 * lane, whose report would be the first input report, zero.
 *
 * Release: the frames HIDMAESTRO_INPUT_ACK keeps, at any length up to a
 * whole report and up to HIDMAESTRO_WIDE_RELEASE_SLOTS of them, with the
 * same seqlock. The SDK writes both sets. The driver sends these when the
 * program set HIDMAESTRO_INPUT_ACK_SDK_WIDE and the acknowledgement's
 * otherwise. ReleaseServed is the driver's: the release frames a
 * READ_REPORT has carried since the program went away. */
typedef struct _HIDMAESTRO_WIDE_FRAME {
    ULONG           Size;
    UCHAR           Data[HIDMAESTRO_MAX_REPORT_SIZE];   /* report ID first when used */
} HIDMAESTRO_WIDE_FRAME;

typedef struct _HIDMAESTRO_WIDE_FRAMES {
    UCHAR           Input[HIDMAESTRO_MAX_REPORT_SIZE];
    volatile LONG   ReleaseSeq;
    volatile LONG   ReleaseCount;    /* frames in Release, at most HIDMAESTRO_WIDE_RELEASE_SLOTS */
    volatile LONG   ReleaseServed;
    LONG            Reserved;
    HIDMAESTRO_WIDE_FRAME Release[HIDMAESTRO_WIDE_RELEASE_SLOTS];
} HIDMAESTRO_WIDE_FRAMES, *PHIDMAESTRO_WIDE_FRAMES;

/* The SDK reads and writes both sections by these offsets
 * (SharedMemoryIO INPUT_ACK_* and WIDE_*), and profile_model_check holds the
 * two sides to them. */
C_ASSERT(sizeof(HIDMAESTRO_INPUT_ACK) == 688);
C_ASSERT(FIELD_OFFSET(HIDMAESTRO_INPUT_ACK, Capabilities) == 4);
C_ASSERT(FIELD_OFFSET(HIDMAESTRO_INPUT_ACK, ReleaseSeq) == 8);
C_ASSERT(FIELD_OFFSET(HIDMAESTRO_INPUT_ACK, ReleaseCount) == 12);
C_ASSERT(FIELD_OFFSET(HIDMAESTRO_INPUT_ACK, Release) == 16);
C_ASSERT(sizeof(HIDMAESTRO_WIDE_FRAMES) == 33936);
C_ASSERT(FIELD_OFFSET(HIDMAESTRO_WIDE_FRAMES, ReleaseSeq) == 1024);
C_ASSERT(FIELD_OFFSET(HIDMAESTRO_WIDE_FRAMES, ReleaseCount) == 1028);
C_ASSERT(FIELD_OFFSET(HIDMAESTRO_WIDE_FRAMES, ReleaseServed) == 1032);
C_ASSERT(FIELD_OFFSET(HIDMAESTRO_WIDE_FRAMES, Release) == 1040);

#pragma pack(pop)

/* The version contract both drivers share: the version section, the
 * identity tag and the identity entry. */
#include "hm_contract.h"

/* Output passthrough section: written by driver/companion, read by consumer.
 * Game sends rumble/haptics/FFB → we capture bytes and publish here.
 * Latest-wins (no ring): old commands are stale and shouldn't be replayed.
 * Total size: 4 + 1 + 1 + 2 + 256 = 264 bytes
 *
 * Source enum tells the consumer which API the game used:
 *   0 = HID output report  (HidD_SetOutputReport, dinput8 PID, HIDAPI write)
 *   1 = HID feature report (HidD_SetFeature)
 *   2 = XInput rumble      (XInputSetState: companion-side)
 *
 * For Source=HID*, ReportId is the HID Report ID byte (0 if none).
 * For Source=XInputRumble, ReportId is reserved (0); Data is the 5-byte
 *   XINPUT_VIBRATION-style payload from the IOCTL_XUSB_SET_STATE input buffer.
 *
 * Consumer is expected to interpret bytes per (profile, Source, ReportId).
 * The driver does NOT classify rumble vs haptic vs adaptive trigger: that
 * distinction is semantic and lives in the consumer. */
#define HIDMAESTRO_OUTPUT_SOURCE_HID_OUTPUT       0
#define HIDMAESTRO_OUTPUT_SOURCE_HID_FEATURE      1
#define HIDMAESTRO_OUTPUT_SOURCE_XINPUT           2
/* v1.3.5: feature READ (Get_Feature). Notifies the SDK that the host
 * issued IOCTL_HID_GET_FEATURE for this report ID. Used by the
 * extendedReport.armOn watcher to flip vendor-blob emission on Sony BT. */
#define HIDMAESTRO_OUTPUT_SOURCE_HID_FEATURE_READ 3

/* Output channel: RING BUFFER as of v1.1.40.
 *
 * Pre-1.1.40 was a single slot, latest-write-wins. That coalesced
 * pid.dll's tight three-packet PID FFB write bursts (Set Effect,
 * Set Constant Force / Set Periodic, Effect Operation Start) within
 * 1-3 ms vs the SDK's 8 ms poll interval: middle packets dropped,
 * magnitude never reached the consumer. See issue #16.
 *
 * Now: 64-slot ring with monotonic seqlock per slot. Writer (this
 * driver, multiple threads via OutputLock) increments a global Head
 * counter, writes slot[(Head-1) % N], readers (the SDK's poll loop)
 * track LastSeen and process slots from LastSeen+1 to Head.
 *
 * Slot capacity 256 bytes covers DualSense reports (78 bytes) and
 * any current PID FFB Output (largest is Set Effect at 22 bytes).
 *
 * Single-producer (driver IOCTL handler thread) → single-consumer
 * (SDK poll thread) ring; OutputLock serializes producer races.
 * Reader uses per-slot SeqNo for torn-write detection within a slot.
 * If reader falls behind by more than N writes, the oldest packets
 * get overwritten. A game that makes 40 effects at once writes 164
 * reports in about 6 ms, so on a force feedback device the writer
 * waits for the reader (driver.c WaitForReader). */
#define HIDMAESTRO_OUTPUT_RING_SLOTS     64u
#define HIDMAESTRO_OUTPUT_SLOT_DATA_CAP  256u

#pragma pack(push, 1)
typedef struct _HIDMAESTRO_OUTPUT_SLOT {
    volatile ULONG  SeqNo;           /* Per-slot. Equal to Head value at the time of write. */
    UCHAR           Source;          /* HIDMAESTRO_OUTPUT_SOURCE_* */
    UCHAR           ReportId;        /* HID Report ID (0 if descriptor uses no IDs) */
    USHORT          DataSize;        /* Bytes valid in Data[] */
    UCHAR           Data[HIDMAESTRO_OUTPUT_SLOT_DATA_CAP];
} HIDMAESTRO_OUTPUT_SLOT, *PHIDMAESTRO_OUTPUT_SLOT;

typedef struct _HIDMAESTRO_SHARED_OUTPUT {
    /* Monotonically-increasing total writes by the driver. The slot at
     * index ((Head - 1) % HIDMAESTRO_OUTPUT_RING_SLOTS) holds the most
     * recent write. SeqNo=0 is reserved for "never written": first
     * write is SeqNo=1. */
    volatile ULONG  Head;

    /* 2.4.5: the SeqNo the program's reader takes next, which the SDK
     * writes after each read. 0: no reader, or one of an SDK before 2.4.5,
     * which left this field alone. */
    volatile ULONG  ReaderNext;

    HIDMAESTRO_OUTPUT_SLOT Slots[HIDMAESTRO_OUTPUT_RING_SLOTS];
} HIDMAESTRO_SHARED_OUTPUT, *PHIDMAESTRO_SHARED_OUTPUT;
#pragma pack(pop)

/* PID Force-Feedback state section: written by SDK consumer
 * (HMController.PublishPid*), read by driver on IOCTL_UMDF_HID_GET_FEATURE.
 * Single-slot last-write-wins per the HID PID 1.0 spec (Block Load Report
 * is "the result of the most recent Create New Effect"). Mirrors vJoy's
 * device-extension PID storage shape, but on the user side of the shared
 * mapping because HIDMaestro is UMDF2 (driver runs in user-mode WUDFHost).
 *
 * PidEnabled gate: zero-initialized when the SDK creates the section.
 * The first Pool flips it to 1, the one the SDK publishes for a descriptor
 * that declares a Pool or Block Load report (SharedMemoryIO.PreparePidState)
 * or HMController.PublishPidPool's, atomic with
 * the Pool fields write under the same seqlock cycle. Driver checks
 * PidEnabled before reading any other field: when 0, returns
 * STATUS_NO_SUCH_DEVICE for Pool (matches vJoy's "FFB not enabled"
 * convention) and STATUS_NOT_SUPPORTED for Block Load / State.
 *
 * Wire layout matches the PID 1.0 report formats so the driver can copy
 * fields straight into the IOCTL output buffer with minimal packing. */
#pragma pack(push, 1)
typedef struct _HIDMAESTRO_SHARED_PID_STATE {
    volatile ULONG  SeqNo;           /* Incremented each write: seqlock */
    UCHAR           PidEnabled;      /* 0 until the first Pool */
    UCHAR           _pad0[3];

    /* Block Load Report (Report ID 0x12, per HID PID 1.0 §5.5) */
    UCHAR           BL_EffectBlockIndex;
    UCHAR           BL_LoadStatus;        /* 1=Success, 2=Full, 3=Error */
    USHORT          BL_RAMPoolAvailable;

    /* PID Pool Report (Report ID 0x13, per HID PID 1.0 §5.7) */
    USHORT          Pool_RAMPoolSize;
    UCHAR           Pool_MaxSimultaneousEffects;
    UCHAR           Pool_MemoryManagement;  /* bit0=DeviceManagedPool, bit1=SharedParamBlocks */

    /* PID State Report (Report ID 0x14, per HID PID 1.0 §5.8) */
    UCHAR           State_EffectBlockIndex;
    UCHAR           State_Flags;
    UCHAR           _pad1[2];

    /* v1.1.37: driver-side EBI free-list. Bit N (0..31) set ⇒ EBI N+1
     * is allocated, and EbiAllocBitmapHigh below goes on with 33 to 40.
     * Driver atomically allocates next free EBI on
     * SetFeature(0x11 Create New Effect) inside the IOCTL handler so
     * dinput8's follow-up GetFeature(0x12) reads consistent state.
     * Mirrors vJoy's `Ffb_GetNextFreeEffect`.
     *
     * Update protocol: driver uses InterlockedOr/And to flip bits;
     * the field is OUTSIDE the seqlock'd block intentionally so EBI
     * alloc/free never has to synchronize with PublishPid* writers.
     * BL_* fields ARE inside the seqlock and the driver writes them
     * atomically with SeqNo increment after a successful allocation. */
    volatile ULONG  EbiAllocBitmap;

    /* v1.1.37: driver tracks EBI count for fast pool-exhaustion check.
     * Updated atomically alongside EbiAllocBitmap. */
    volatile ULONG  EbiAllocatedCount;

    /* v1.3.7: descriptor-driven PID Report ID overrides. SDK populates
     * these by walking the profile's HID descriptor at controller-create
     * time (see PidReportIdExtractor) so the driver can serve PID
     * Pool/State/BlockLoad and dispatch SetFeature handlers for vendor
     * descriptors that use non-canonical Report IDs.
     *
     * Example: real Microsoft SideWinder Force Feedback 2 firmware uses
     * Pool=0x03, BlockLoad=0x02, Set Effect=0x01 (Microsoft's chosen
     * IDs from the SideWinder design pre-PID-1.0-spec); dinput8
     * enumerates by usage and queries HidD_GetFeature on those exact
     * RIDs. Pre-v1.3.7 the driver hardcoded 0x12/0x13/0x14 and any
     * non-canonical RID hit STATUS_NOT_SUPPORTED, breaking FFB
     * enumeration on the SideWinder virtual.
     *
     * Zero means "use canonical default": every existing profile built
     * via HidDescriptorBuilder.AddPidFfbBlock keeps the original 0x11/
     * 0x12/0x13/0x14/0x1B/0x1C IDs and unchanged behavior. */
    UCHAR PoolReportId;
    UCHAR StateReportId;
    UCHAR BlockLoadReportId;
    UCHAR CreateNewEffectReportId;
    UCHAR BlockFreeReportId;
    UCHAR DeviceControlReportId;

    /* 2.4.5: the highest effect number the descriptor's Block Load report
     * can carry, written by the SDK with the IDs above. Zero when the
     * descriptor declares no Block Load, and from a program before 2.4.5.
     * The driver keeps one number of that range for the answer to a full
     * pool (AllocateEbiInBlockLoad). */
    UCHAR BlockLoadIndexMax;

    /* 2.4.5: 1 when the descriptor has a PID State input report that can
     * carry a state without an effect's number. The driver then sends the
     * state a Device Reset leaves (ResetPidState). */
    UCHAR StateReportAtReset;

    /* 2.4.5: bits 0 to 7 are EBI 33 to 40. The section has been 40 bytes
     * long and zeroed by the SDK since v1.3.7, so a program before 2.4.5
     * leaves zeros here. */
    volatile ULONG  EbiAllocBitmapHigh;

    /* 2.4.5: the states that wait for a read, for the PID State input report
     * (TakeStateLocked). A game learns that an effect is over from the report
     * the device sends by itself, so each effect's newest state goes out
     * however many the program publishes before a read comes. Each effect
     * number has a bit in StateWaiting and in StatePlaying, number 0 for a
     * change that belongs to no effect. The device's own flags are those of
     * State_Flags above, the latest published. The SDK writes the state, sets
     * the number's bit in StateWaiting last, and counts StateReportCount up,
     * by which the worker tells a wake that brought a state from one that
     * brought nothing. The driver clears the bit before it reads the state it
     * sends. A Device Reset takes every state back and leaves one of its own,
     * where the SDK set StateReportAtReset above (ResetPidState). An SDK
     * before 2.4.5 leaves all of it zero: its section is shorter and ends
     * inside the same page. */
    volatile ULONG  StateReportCount;
    volatile LONG   StateWaiting[HM_PID_STATE_WORDS];
    volatile LONG   StatePlaying[HM_PID_STATE_WORDS];
} HIDMAESTRO_SHARED_PID_STATE, *PHIDMAESTRO_SHARED_PID_STATE;
#pragma pack(pop)
C_ASSERT(FIELD_OFFSET(HIDMAESTRO_SHARED_PID_STATE, BlockLoadIndexMax) == 34);
C_ASSERT(FIELD_OFFSET(HIDMAESTRO_SHARED_PID_STATE, StateReportAtReset) == 35);
C_ASSERT(FIELD_OFFSET(HIDMAESTRO_SHARED_PID_STATE, EbiAllocBitmapHigh) == 36);
C_ASSERT(FIELD_OFFSET(HIDMAESTRO_SHARED_PID_STATE, StateReportCount) == 40);
C_ASSERT(FIELD_OFFSET(HIDMAESTRO_SHARED_PID_STATE, StateWaiting) == 44);
C_ASSERT(FIELD_OFFSET(HIDMAESTRO_SHARED_PID_STATE, StatePlaying) == 76);
C_ASSERT(sizeof(HIDMAESTRO_SHARED_PID_STATE) == 108);

/* The most effects a game holds at once on any device: the effect numbers
 * the PID reports of HidDescriptorBuilder.AddPidFfbBlock declare, 1 to 40. */
#define HIDMAESTRO_PID_MAX_EFFECTS 40

/* State_Flags bits (PidStateFlags): Effect Playing, what runs (that one and
 * Device Paused), and Actuators Enabled. */
#define HIDMAESTRO_PID_STATE_PLAYING 0x20
#define HIDMAESTRO_PID_STATE_RUN     0x21
#define HIDMAESTRO_PID_STATE_ENABLED 0x02

/* Default PID Report IDs per the canonical HID PID 1.0 descriptor.
 * Profiles may use different IDs; the driver falls back to STATUS_NOT_SUPPORTED
 * for unknown IDs, preserving today's behavior. */
#define HIDMAESTRO_PID_CREATE_NEW_EFFECT_REPORT_ID  0x11
/* PID Block Free Report: 0x1B (NOT 0x1F as v1.1.37 had).
 * vJoy emits BLKFRREP+0x10*TLID = 0x0B+0x10 = 0x1B for TLID=1
 * (vJoy-Brunner/driver/sys/hidReportDescSingle.h:558). PadForge's
 * transcribed descriptor uses the same ID at HMaestroFfbDescriptor.cs:220.
 * The v1.1.37 0x1F constant was a guess and FreeEbi was dead code on
 * the hot path. */
#define HIDMAESTRO_PID_BLOCK_FREE_REPORT_ID         0x1B
/* PID Device Control Report: 0x1C. vJoy handles CTRL_DEVRST=4 by
 * resetting the entire PID state (vJoy-Brunner/driver/sys/hid.c:2849).
 * dinput8's IDirectInputDevice8::SendForceFeedbackCommand(DISFFC_RESET)
 * lands here. */
#define HIDMAESTRO_PID_DEVICE_CONTROL_REPORT_ID     0x1C
#define HIDMAESTRO_PID_BLOCK_LOAD_REPORT_ID  0x12
#define HIDMAESTRO_PID_POOL_REPORT_ID        0x13
#define HIDMAESTRO_PID_STATE_REPORT_ID       0x14

WDF_DECLARE_CONTEXT_TYPE_WITH_NAME(DEVICE_CONTEXT, GetDeviceContext)

/* ------------------------------------------------------------------ */
/*  Function prototypes                                                */
/* ------------------------------------------------------------------ */

DRIVER_INITIALIZE                   DriverEntry;
EVT_WDF_DRIVER_DEVICE_ADD           EvtDeviceAdd;
EVT_WDF_IO_QUEUE_IO_DEVICE_CONTROL  EvtIoDeviceControl;

#endif /* DRIVER_H */
