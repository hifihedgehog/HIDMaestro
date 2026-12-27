/*
 * hmswd.c: HIDMaestro SWD-enumerated device creation helper.
 *
 * Why a separate native binary: .NET 10 P/Invoke to cfgmgr32!SwDeviceCreate
 * on Win11 26200 returns hr=0x8007007E (ERROR_MOD_NOT_FOUND) synchronously,
 * while the identical C call succeeds. Neither CoInitializeEx, preloaded
 * DLLs, UnmanagedCallersOnly function pointers, nor explicit function-ptr
 * marshaling fixed it. Rather than ship a broken .NET migration path, this
 * small native helper takes HWID / ContainerID / description arguments,
 * calls SwDeviceCreate with SWDeviceLifetimeParentPresent so the device
 * persists past process exit, prints the resulting instance-id to stdout,
 * and exits. The SDK invokes it via Process.Start and records the instance
 * ID. The device stays until `remove` below takes it away.
 *
 * Usage:
 *   hmswd.exe create <enumerator> <instance-id-suffix> <container-guid>
 *                    <hw-ids-csv> <compat-ids-csv> <description>
 *                    [<parent-instance-id> [<class-guid> [<name>
 *                    [<bluetooth-address> [<maker>]]]]]
 *   hmswd.exe remove <enumerator> <instance-id-suffix> <container-guid>
 *                    <hw-ids-csv> <compat-ids-csv> <description>
 *       enumerator         string, becomes SWD\<enumerator>\<suffix>
 *       instance-id-suffix unique ID for the device
 *       container-guid     {XXXXXXXX-XXXX-XXXX-XXXX-XXXXXXXXXXXX}
 *       hw-ids-csv         pipe-separated list of hardware IDs
 *       compat-ids-csv     pipe-separated list of compatible IDs (can be empty)
 *       description        human-readable description
 *       parent-instance-id the device it is made under, the root of the
 *                          device tree when it is empty or left out
 *       class-guid         the setup class of a device that needs no driver
 *                          of ours, empty for none. The create sets the
 *                          class with the device and does not wait for a
 *                          driver.
 *       name               the device's friendly name, set with the device,
 *                          so it has the name before a program hears of it.
 *                          The description of its driver's INF replaces the
 *                          description above. Empty for none.
 *       bluetooth-address  the address and the maker of a Bluetooth LE
 *       maker              device, set as the device's properties
 *
 *   `remove` reconnects to a previously-created SWD device by calling
 *   SwDeviceCreate with identical arguments (per the docs, this returns a
 *   fresh handle to the existing device), under the parent the device has
 *   in the tree, downgrades its lifetime from
 *   ParentPresent to Handle, then SwDeviceClose: which is the only
 *   documented path to tear down SWDeviceLifetimeParentPresent devices.
 *   When the flags, the description or one of the two ID lists differ from
 *   the create's, Windows takes the device out and makes it again before it
 *   hands over the handle: "the device might stop being enumerated and
 *   immediately re-enumerated to apply the changes" (SwDeviceSetLifetime on
 *   Learn). Through 2.4.3 every remove did that, and the driver started
 *   once more before the device went. The caller gives the create's IDs,
 *   without the ones Windows put behind them, and the flags and the
 *   description come from the device. A difference in the properties, the
 *   setup class among them, changes nothing.
 *   pnputil /remove-device /force and DIF_REMOVE both silently no-op on
 *   FAILEDINSTALL-state SWD phantoms, which is why this helper exists.
 *
 *   hmswd.exe release <section> <changed> <ready> <program> <epoch>
 *       Four handles the program let this process inherit, in hex, and
 *       the number of this helper among the program's. Lets go
 *       of the keys and buttons a program's USB/IP keyboards, mice, touch
 *       devices and pens hold when the program ends without disposing them
 *       (see "Release on exit" below). Starts itself again as release-wait
 *       with the same handles and exits.
 *
 * Steps: create and remove print each step they reach to stdout, one
 * line each, flushed at once, so the SDK can tell how far a run it waits
 * for has got. "STEP STARTED" comes before SwDeviceCreate, "STEP CREATED"
 * once it returns S_OK, "STEP ENUMERATED" once the callback has fired or
 * the devnode is found started, and "STEP CLOSING <code>" right before
 * every SwDeviceClose, with the exit code the helper returns after it. A
 * create prints "OK <full-instance-id>" once the device's lifetime is
 * ParentPresent, so the device outlives the handle. A remove prints "STEP
 * LIFETIME HANDLE" once the lifetime is Handle: from then on the handle's
 * close removes the device, whether SwDeviceClose closes it or the end of
 * the process does. SwDeviceClose "returns before this removal is
 * complete" (Learn), so after CLOSING only the close is left. One that
 * does not return (issue #18, a stale WUDFHost holding the device) can be
 * ended by stopping the process, which closes the handle the same way.
 *
 * Exit codes:
 *   0   success (stdout: "OK <full-instance-id>" for create, "OK REMOVED" for remove)
 *   1   usage error
 *   2   SwDeviceCreate HRESULT (stderr: "ERR SwDeviceCreate: <hresult>")
 *   3   callback timeout (stderr: "ERR callback timeout")
 *   4   callback returned a failure HRESULT, create only
 *       (stderr: "ERR callback hr=<hresult>")
 *   5   SwDeviceSetLifetime HRESULT (stderr: "ERR SwDeviceSetLifetime: <hresult>"),
 *       for a create only after its creation callback
 */
#define INITGUID
#define WIN32_LEAN_AND_MEAN
#include <winsock2.h>
#include <windows.h>
#include <objbase.h>
#include <stdio.h>
#include <stdlib.h>
#include <wchar.h>
#include <initguid.h>
#include <swdevice.h>
#include <cfgmgr32.h>
#include <devpkey.h>
#pragma comment(lib, "cfgmgr32.lib")
#include <newdev.h>
#pragma comment(lib, "newdev.lib")
#pragma comment(lib, "ws2_32.lib")

/* DEVPKEY_Bluetooth_DeviceAddress and DEVPKEY_Bluetooth_DeviceManufacturer
 * of the WDK's kernel header bthguid.h, both strings. */
DEFINE_DEVPROPKEY(BluetoothAddressKey, 0x2bd67d8b, 0x8beb, 0x48d5, 0x87, 0xe0, 0x6c, 0xda, 0x34, 0x28, 0x04, 0x0a, 1);
DEFINE_DEVPROPKEY(BluetoothMakerKey, 0x2bd67d8b, 0x8beb, 0x48d5, 0x87, 0xe0, 0x6c, 0xda, 0x34, 0x28, 0x04, 0x0a, 4);

static HANDLE  g_done;
static HRESULT g_cb_hr = E_FAIL;
static WCHAR   g_inst_id[256];

static VOID WINAPI CreationCallback(
    HSWDEVICE hSwDevice,
    HRESULT   CreateResult,
    PVOID     pContext,
    PCWSTR    pszDeviceInstanceId)
{
    (void)hSwDevice; (void)pContext;
    g_cb_hr = CreateResult;
    if (pszDeviceInstanceId)
        wcsncpy_s(g_inst_id, 256, pszDeviceInstanceId, _TRUNCATE);
    SetEvent(g_done);
}

/* Replace '|' separators with NUL to build a PCZZWSTR. Returns heap alloc.
 * Caller must free with free(). 'outCount' gets the number of strings. */
static wchar_t *make_multi_sz(const wchar_t *pipe_list, size_t *outLen)
{
    if (!pipe_list) { *outLen = 2; wchar_t *buf = (wchar_t*)calloc(2, sizeof(wchar_t)); return buf; }
    size_t n = wcslen(pipe_list);
    /* n chars + extra for final double-null */
    wchar_t *buf = (wchar_t*)calloc(n + 2, sizeof(wchar_t));
    for (size_t i = 0; i < n; i++) buf[i] = (pipe_list[i] == L'|') ? L'\0' : pipe_list[i];
    buf[n]     = 0;
    buf[n + 1] = 0;
    *outLen = n + 2;
    return buf;
}

/* One step a create or remove has reached (see Steps above). */
static void step(const wchar_t *what)
{
    wprintf(L"STEP %s\n", what);
    fflush(stdout);
}

/* Close the handle, after saying so with the exit code that follows. */
static int close_and_exit(HSWDEVICE hDev, int code)
{
    wprintf(L"STEP CLOSING %d\n", code);
    fflush(stdout);
    if (hDev) SwDeviceClose(hDev);
    return code;
}

static int parse_guid(const wchar_t *s, GUID *out)
{
    /* Accept either {XXXXXXXX-...} or bare form */
    IID iid;
    HRESULT hr = IIDFromString(s, &iid);
    if (FAILED(hr)) return 0;
    *out = iid;
    return 1;
}

/* ── Release on exit ──────────────────────────────────────────────────
 *
 * On USB/IP a device lives in the program that made it. When the program
 * ends, Windows closes the device's connection and the host controller
 * unplugs it, and a key it held stays down in Windows. This process holds a
 * second descriptor of each connection (WSADuplicateSocketW: the connection
 * "remains open until the last descriptor is closed", Learn), so the device
 * outlives the program for as long as it takes to let go: it answers the
 * reads the host still has out with the release reports the program kept,
 * waits until the host has taken them, and closes the connection.
 *
 * It is no child of the program by then. The SDK starts "release", which
 * starts "release-wait" and exits, so ending the program with everything it
 * started does not end this process first.
 *
 * The section is the program's, one for all of its devices, and its layout
 * is UsbipReleaseHelper.cs's: the head, then a slot for each device.
 */
#define HOLD_MAGIC       0x484D5248
#define HOLD_SLOTS       32
#define HOLD_SLOT_AT     4096
#define HOLD_SLOT_SIZE   0x13000
#define HOLD_READS       16
#define HOLD_RELEASE_AT  1024
#define HOLD_RELEASE_CAP 0x9000
#define HOLD_FRAME_MAX   1024

typedef struct _HOLD_HEAD {
    volatile LONG Magic;
    volatile LONG HelperPid;    /* this process, once it waits */
    volatile LONG HelperEpoch;  /* its epoch, written after the pid */
    volatile LONG EndEpoch;     /* the program: helpers up to this one end */
} HOLD_HEAD;

typedef struct _HOLD_READ {
    volatile LONG Seq;          /* the read's sequence number, 0 for none */
    volatile LONG Length;       /* the bytes it asked for, HOLD_ANSWERING added */
} HOLD_READ;

/* The program was about to answer the read. */
#define HOLD_ANSWERING   0x80000000u

typedef struct _HOLD_SLOT {
    volatile LONG Want;         /* the connection the program hands over, 0 none */
    volatile LONG Have;         /* the one this process holds, -1 when it could not take it */
    volatile LONG Partial;      /* the program has read a command in part */
    volatile LONG Endpoint;     /* the number of the endpoint the reports leave on */
    volatile LONG Side;         /* which of the two release sets counts */
    LONG Reserved[3];
    HOLD_READ Reads[HOLD_READS];
    WSAPROTOCOL_INFOW Socket;   /* WSADuplicateSocketW's, for this process */
} HOLD_SLOT;

C_ASSERT(FIELD_OFFSET(HOLD_SLOT, Reads) == 32);
C_ASSERT(FIELD_OFFSET(HOLD_SLOT, Socket) == 160);
C_ASSERT(sizeof(WSAPROTOCOL_INFOW) == 628);
C_ASSERT(sizeof(HOLD_SLOT) <= HOLD_RELEASE_AT);
C_ASSERT(HOLD_RELEASE_AT + 2 * HOLD_RELEASE_CAP <= HOLD_SLOT_SIZE);

typedef struct _HELD {
    HOLD_SLOT *Slot;
    SOCKET     Socket;
    LONG       Number;          /* the connection Socket is of */
} HELD;

static HELD g_held[HOLD_SLOTS];

/* Take over every connection the program handed over since the last call,
 * and let go of every one it took back. */
static void hold_sync(BYTE *view)
{
    for (int i = 0; i < HOLD_SLOTS; i++) {
        HELD *h = &g_held[i];
        h->Slot = (HOLD_SLOT *)(view + HOLD_SLOT_AT + (SIZE_T)i * HOLD_SLOT_SIZE);
        LONG want = InterlockedCompareExchange(&h->Slot->Want, 0, 0);
        if (want == h->Number) continue;
        if (h->Socket != INVALID_SOCKET) closesocket(h->Socket);
        h->Socket = INVALID_SOCKET;
        h->Number = want;
        if (want != 0) {
            WSAPROTOCOL_INFOW info;
            CopyMemory(&info, (const void *)&h->Slot->Socket, sizeof(info));
            h->Socket = WSASocketW(FROM_PROTOCOL_INFO, FROM_PROTOCOL_INFO, FROM_PROTOCOL_INFO,
                                   &info, 0, WSA_FLAG_OVERLAPPED | WSA_FLAG_NO_HANDLE_INHERIT);
        }
        InterlockedExchange(&h->Slot->Have, want != 0 && h->Socket == INVALID_SOCKET ? -1 : want);
    }
}

static UINT32 get32(const BYTE *b) { return ((UINT32)b[0] << 24) | ((UINT32)b[1] << 16) | ((UINT32)b[2] << 8) | b[3]; }
static void put32(BYTE *b, UINT32 v) { b[0] = (BYTE)(v >> 24); b[1] = (BYTE)(v >> 16); b[2] = (BYTE)(v >> 8); b[3] = (BYTE)v; }

#define USBIP_HEADER     48
#define USBIP_SUBMIT     1
#define USBIP_UNLINK     2
#define USBIP_EPIPE      (-32)
#define USBIP_ECONNRESET (-104)

typedef struct _RELEASING {
    SOCKET Socket;
    UINT32 Endpoint;
    UINT32 Seq[64], Length[64]; /* the reads the host has out, oldest first */
    int    Count;
    int    Arrived;             /* reads that came since the program ended */
} RELEASING;

/* 1 with bytes to read, 0 when the time is up, -1 when the connection ended. */
static int hold_readable(SOCKET s, ULONGLONG until)
{
    ULONGLONG now = GetTickCount64();
    LONG left = now >= until ? 0 : (LONG)min(until - now, 10000);
    fd_set set;
    struct timeval t = { left / 1000, (left % 1000) * 1000 };
    FD_ZERO(&set);
#pragma warning(suppress: 4127)
    FD_SET(s, &set);
    int r = select(0, &set, NULL, NULL, &t);
    return r == SOCKET_ERROR ? -1 : r > 0 ? 1 : 0;
}

/* The rest of a command that has begun: 1, or -1 when it does not come. */
static int hold_read(SOCKET s, BYTE *to, int n)
{
    ULONGLONG until = GetTickCount64() + 1000;
    while (n > 0) {
        if (hold_readable(s, until) != 1) return -1;
        int got = recv(s, (char *)to, n, 0);
        if (got <= 0) return -1;
        to += got;
        n -= got;
    }
    return 1;
}

static int hold_send(SOCKET s, const BYTE *from, int n)
{
    while (n > 0) {
        int sent = send(s, (const char *)from, n, 0);
        if (sent <= 0) return -1;
        from += sent;
        n -= sent;
    }
    return 1;
}

/* A reply to a submit or an unlink. A server's reply leaves the device id,
 * the direction and the endpoint zero (usbip-win2 libdrv/pdu.cpp). */
static int hold_reply(SOCKET s, UINT32 command, UINT32 seq, INT32 status, int actual, const BYTE *data, int length)
{
    BYTE b[USBIP_HEADER + HOLD_FRAME_MAX] = { 0 };
    put32(b, command + 2);
    put32(b + 4, seq);
    put32(b + 20, (UINT32)status);
    if (command == USBIP_SUBMIT) {
        put32(b + 24, (UINT32)actual);
        put32(b + 32, (UINT32)-1);      /* not isochronous */
    }
    if (length > 0) CopyMemory(b + USBIP_HEADER, data, length);
    return hold_send(s, b, USBIP_HEADER + length);
}

/* One command of the host: 1 when it was read and answered as far as it
 * needs an answer, 0 when none came in time, -1 when the connection ended or
 * carries what this process cannot follow. */
static int hold_command(RELEASING *r, ULONGLONG until)
{
    BYTE h[USBIP_HEADER];
    int state = hold_readable(r->Socket, until);
    if (state != 1) return state;
    if (hold_read(r->Socket, h, USBIP_HEADER) != 1) return -1;
    UINT32 command = get32(h), seq = get32(h + 4), in = get32(h + 12), ep = get32(h + 16);
    if (in > 1 || ep > 15) return -1;
    if (command == USBIP_UNLINK) {
        UINT32 victim = get32(h + 20);
        int found = 0;
        for (int i = 0; i < r->Count; i++) {
            if (r->Seq[i] != victim) continue;
            found = 1;
            r->Count--;
            MoveMemory(&r->Seq[i], &r->Seq[i + 1], (r->Count - i) * sizeof(UINT32));
            MoveMemory(&r->Length[i], &r->Length[i + 1], (r->Count - i) * sizeof(UINT32));
            break;
        }
        return hold_reply(r->Socket, command, seq, found ? USBIP_ECONNRESET : 0, 0, NULL, 0);
    }
    INT32 length = (INT32)get32(h + 24);
    if (command != USBIP_SUBMIT || get32(h + 32) != (UINT32)-1) return -1;
    if (in == 0) {
        /* A write, a keyboard's lights among them, is taken. */
        BYTE scrap[512];
        if (length < 0 || length > 65536) return -1;
        for (int left = length; left > 0; left -= (int)min(left, (int)sizeof(scrap)))
            if (hold_read(r->Socket, scrap, (int)min(left, (int)sizeof(scrap))) != 1) return -1;
        return hold_reply(r->Socket, command, seq, 0, length, NULL, 0);
    }
    if (ep == 0) return hold_reply(r->Socket, command, seq, USBIP_EPIPE, 0, NULL, 0);
    if (ep != r->Endpoint) return 1;    /* waits, as the device lets it */
    r->Arrived++;
    if (r->Count < ARRAYSIZE(r->Seq)) {
        r->Seq[r->Count] = seq;
        r->Length[r->Count++] = length < 0 ? 0 : (UINT32)length;
    }
    return 1;
}

static DWORD WINAPI hold_release(void *arg)
{
    HELD *held = (HELD *)arg;
    HOLD_SLOT *slot = held->Slot;
    RELEASING r = { 0 };
    r.Socket = held->Socket;
    r.Endpoint = (UINT32)slot->Endpoint;

    const BYTE *set = (const BYTE *)slot + HOLD_RELEASE_AT + (slot->Side & 1) * HOLD_RELEASE_CAP;
    LONG frames = *(const LONG *)set;
    ULONGLONG until = GetTickCount64() + 3000;
    /* A command the program had read in part cannot be finished here, and
     * the next bytes are not the start of one. */
    if (slot->Partial || frames <= 0) goto done;

    for (int i = 0; i < HOLD_READS; i++) {
        UINT32 seq = (UINT32)slot->Reads[i].Seq, length = (UINT32)slot->Reads[i].Length;
        if (seq == 0) continue;
        int at = r.Count++;
        for (; at > 0 && (INT32)(r.Seq[at - 1] - seq) > 0; at--) {
            r.Seq[at] = r.Seq[at - 1];
            r.Length[at] = r.Length[at - 1];
        }
        r.Seq[at] = seq;
        r.Length[at] = length;
    }
    /* What the host sent before the program ended and nobody read. */
    for (int state; (state = hold_command(&r, 0)) != 0; ) if (state < 0) goto done;

    const BYTE *frame = set + sizeof(LONG), *end = set + HOLD_RELEASE_CAP;
    for (LONG i = 0; i < frames; i++) {
        if (frame + sizeof(LONG) > end) goto done;
        LONG length = *(const LONG *)frame;
        frame += sizeof(LONG);
        if (length <= 0 || length > HOLD_FRAME_MAX || frame + length > end) goto done;
        int before;
        UINT32 room;
        do {
            while (r.Count == 0) if (hold_command(&r, until) != 1) goto done;
            UINT32 seq = r.Seq[0];
            room = r.Length[0];
            int send = (int)min((UINT32)length, room & ~HOLD_ANSWERING);
            r.Count--;
            MoveMemory(&r.Seq[0], &r.Seq[1], r.Count * sizeof(UINT32));
            MoveMemory(&r.Length[0], &r.Length[1], r.Count * sizeof(UINT32));
            before = r.Arrived;
            if (hold_reply(r.Socket, USBIP_SUBMIT, seq, 0, send, frame, send) != 1) goto done;
            /* A read the program may have answered as it ended. The host
             * then drops this answer, so the report goes on the next read
             * too, and one that arrives twice changes nothing. */
        } while (room & HOLD_ANSWERING);
        frame += (length + 3) & ~3;
        /* HID class sends its next read once it has the report, the rule
         * the SDK's own delivery waits by. */
        ULONGLONG taken = GetTickCount64() + 250;
        while (r.Arrived == before) {
            int state = hold_command(&r, taken);
            if (state < 0) goto done;
            if (state == 0) break;
        }
    }
    /* The keyboard and mouse class drivers pass the report on before the
     * device goes. */
    until = GetTickCount64() + 100;
    while (hold_command(&r, until) == 1) { }
done:
    shutdown(r.Socket, SD_BOTH);
    closesocket(r.Socket);
    return 0;
}

static int hold_handles(int argc, wchar_t **argv, HANDLE *h)
{
    if (argc < 7) return 0;
    for (int i = 0; i < 4; i++) {
        h[i] = (HANDLE)(ULONG_PTR)_wcstoui64(argv[2 + i], NULL, 16);
        if (h[i] == NULL) return 0;
    }
    return 1;
}

/* release: the same handles and the epoch, in a process of its own. */
static int hold_start(int argc, wchar_t **argv)
{
    HANDLE h[4];
    if (!hold_handles(argc, argv, h)) return 1;
    WCHAR self[1024], line[1280], home[MAX_PATH];
    DWORD n = GetModuleFileNameW(NULL, self, ARRAYSIZE(self));
    if (n == 0 || n >= ARRAYSIZE(self)) return ERROR_BUFFER_OVERFLOW;
    if (!GetSystemDirectoryW(home, ARRAYSIZE(home))) return (int)GetLastError();
    swprintf_s(line, ARRAYSIZE(line), L"\"%s\" release-wait %s %s %s %s %s", self, argv[2], argv[3], argv[4], argv[5], argv[6]);

    BYTE room[128];
    SIZE_T size = sizeof(room);
    STARTUPINFOEXW si = { 0 };
    PROCESS_INFORMATION pi = { 0 };
    si.StartupInfo.cb = sizeof(si);
    si.lpAttributeList = (LPPROC_THREAD_ATTRIBUTE_LIST)room;
    if (!InitializeProcThreadAttributeList(si.lpAttributeList, 1, 0, &size)) return (int)GetLastError();
    if (!UpdateProcThreadAttribute(si.lpAttributeList, 0, PROC_THREAD_ATTRIBUTE_HANDLE_LIST, h, sizeof(h), NULL, NULL)
        || !CreateProcessW(self, line, NULL, NULL, TRUE, DETACHED_PROCESS | EXTENDED_STARTUPINFO_PRESENT,
                           NULL, home, &si.StartupInfo, &pi))
        return (int)GetLastError();
    CloseHandle(pi.hThread);
    CloseHandle(pi.hProcess);
    return 0;
}

/* release-wait: hold what the program hands over until it says to end, or
 * until it is gone, and then let go for it. */
static int hold_wait(int argc, wchar_t **argv)
{
    HANDLE h[4];
    WSADATA wsa;
    if (!hold_handles(argc, argv, h)) return 1;
    LONG epoch = _wtol(argv[6]);
    HANDLE changed = h[1], ready = h[2], program = h[3];
    BYTE *view = (BYTE *)MapViewOfFile(h[0], FILE_MAP_READ | FILE_MAP_WRITE, 0, 0, 0);
    if (view == NULL) return (int)GetLastError();
    HOLD_HEAD *head = (HOLD_HEAD *)view;
    if (head->Magic != HOLD_MAGIC) return ERROR_INVALID_DATA;
    int err = WSAStartup(MAKEWORD(2, 2), &wsa);
    if (err != 0) return err;
    /* A held key repeats while this process waits for a processor. */
    SetPriorityClass(GetCurrentProcess(), HIGH_PRIORITY_CLASS);
    for (int i = 0; i < HOLD_SLOTS; i++) g_held[i].Socket = INVALID_SOCKET;
    InterlockedExchange(&head->HelperPid, (LONG)GetCurrentProcessId());
    InterlockedExchange(&head->HelperEpoch, epoch);
    SetEvent(ready);

    HANDLE wait[2] = { program, changed };
    for (;;) {
        /* The bound is for a signal that went to the program's next helper,
         * which waits on the same event. */
        DWORD r = WaitForMultipleObjects(2, wait, FALSE, 10000);
        if (r == WAIT_OBJECT_0) break;
        if (r != WAIT_OBJECT_0 + 1 && r != WAIT_TIMEOUT) return (int)GetLastError();
        if (head->EndEpoch - epoch >= 0) return 0;
        hold_sync(view);
        SetEvent(ready);
    }

    /* The program is gone, and nothing writes the section any more. */
    if (head->EndEpoch - epoch >= 0) return 0;
    hold_sync(view);
    HANDLE threads[HOLD_SLOTS];
    DWORD n = 0;
    for (int i = 0; i < HOLD_SLOTS; i++) {
        if (g_held[i].Socket == INVALID_SOCKET) continue;
        HANDLE t = CreateThread(NULL, 0, hold_release, &g_held[i], 0, NULL);
        if (t != NULL) threads[n++] = t;
        else hold_release(&g_held[i]);
    }
    if (n > 0) WaitForMultipleObjects(n, threads, TRUE, 10000);
    return 0;
}

/* The create's flag DriverRequired, read back from a device that has
 * started: Windows gives a software device made without it the capability
 * RawDeviceOK. No for a device that has not started. It may have no driver,
 * which is a reason to remove it, and SwDeviceCreate with the flag would
 * then wait for one that never comes. */
static int made_with_driver_required(DEVINST di)
{
    ULONG status = 0, problem = 0, caps = 0, size = sizeof(caps);
    return CM_Get_DevNode_Status(&status, &problem, di, 0) == CR_SUCCESS
        && (status & DN_STARTED) != 0
        && CM_Get_DevNode_Registry_PropertyW(di, CM_DRP_CAPABILITIES, NULL, &caps, &size, 0) == CR_SUCCESS
        && (caps & CM_DEVCAP_RAWDEVICEOK) == 0;
}

int wmain(int argc, wchar_t **argv)
{
    if (argc < 2) {
usage:
        fwprintf(stderr,
            L"Usage: hmswd.exe {create|remove} <enumerator> <suffix> <{container-guid}> "
            L"<hw-ids-pipe-sep> <compat-ids-pipe-sep> <description> [<parent> [<{class-guid}> [<name> [<bluetooth-address> [<maker>]]]]]\n"
            L"       hmswd.exe force-driver <inf-path> <hardware-id>\n");
        return 1;
    }

    /* force-driver <inf> <hardware-id>: put one INF on every device that
       carries the hardware id, even when a package with a higher DriverVer
       is in the store. The SDK uses it to move the usbip-win2 host
       controller from 0.9.7.7 to the pinned release, and runs it here
       rather than in its own process so that a driver that will not let
       go can be abandoned on a timeout instead of freezing the consumer.
       Exit 0 done, 3010 done and Windows wants a restart, otherwise the
       Win32 error. */
    if (_wcsicmp(argv[1], L"force-driver") == 0) {
        if (argc < 4) goto usage;
        BOOL reboot = FALSE;
        if (!UpdateDriverForPlugAndPlayDevicesW(NULL, argv[3], argv[2], INSTALLFLAG_FORCE, &reboot)) {
            DWORD err = GetLastError();
            fwprintf(stderr, L"force-driver failed: 0x%08lX\n", err);
            return err ? (int)err : 1;
        }
        return reboot ? 3010 : 0;
    }

    if (_wcsicmp(argv[1], L"release") == 0) return hold_start(argc, argv);
    if (_wcsicmp(argv[1], L"release-wait") == 0) return hold_wait(argc, argv);

    int isCreate = _wcsicmp(argv[1], L"create") == 0;
    int isRemove = _wcsicmp(argv[1], L"remove") == 0;
    if (!isCreate && !isRemove) goto usage;
    if (argc < 8) goto usage;

    const wchar_t *enumerator  = argv[2];
    const wchar_t *suffix      = argv[3];
    const wchar_t *guid_str    = argv[4];
    const wchar_t *hw_list     = argv[5];
    const wchar_t *compat_list = argv[6];
    const wchar_t *desc        = argv[7];

    GUID container;
    if (!parse_guid(guid_str, &container)) {
        fwprintf(stderr, L"ERR BAD_GUID: %s\n", guid_str);
        return 1;
    }

    /* The parent: the one named for a create, and for a remove the one the
     * device has. A remove takes the description and DriverRequired from the
     * device too, since the description in its record is the one of the
     * driver's INF, or a name given to it later. A device made with an empty
     * description has none. */
    const wchar_t *parent = L"HTREE\\ROOT\\0";
    wchar_t current[MAX_DEVICE_ID_LEN], given[512];
    int hasClass = isCreate && argc > 9 && argv[9][0];
    int driverRequired = isCreate && !hasClass;
    if (isCreate && argc > 8 && argv[8][0]) parent = argv[8];
    if (isRemove) {
        DEVINST di, up;
        swprintf_s(current, MAX_DEVICE_ID_LEN, L"SWD\\%s\\%s", enumerator, suffix);
        if (CM_Locate_DevNodeW(&di, current, CM_LOCATE_DEVNODE_NORMAL) == CR_SUCCESS) {
            DEVPROPTYPE type = 0;
            ULONG size = sizeof(given);
            CONFIGRET found = CM_Get_DevNode_PropertyW(di, &DEVPKEY_Device_BusReportedDeviceDesc, &type, (PBYTE)given, &size, 0);
            if (found == CR_SUCCESS && type == DEVPROP_TYPE_STRING) desc = given;
            else if (found == CR_NO_SUCH_VALUE) desc = L"";
            driverRequired = made_with_driver_required(di);
            if (CM_Get_Parent(&up, di, 0) == CR_SUCCESS
                && CM_Get_Device_IDW(up, current, MAX_DEVICE_ID_LEN, 0) == CR_SUCCESS)
                parent = current;
        }
    }

    GUID setupClass;
    DEVPROPERTY properties[4] = {0};
    ULONG propertyCount = 0;
    if (hasClass) {
        if (!parse_guid(argv[9], &setupClass)) {
            fwprintf(stderr, L"ERR BAD_GUID: %s\n", argv[9]);
            return 1;
        }
        DEVPROPERTY *p = &properties[propertyCount++];
        p->CompKey.Key = DEVPKEY_Device_ClassGuid;
        p->CompKey.Store = DEVPROP_STORE_SYSTEM;
        p->Type = DEVPROP_TYPE_GUID;
        p->BufferSize = sizeof(setupClass);
        p->Buffer = &setupClass;
    }
    if (isCreate && argc > 10 && argv[10][0]) {
        DEVPROPERTY *p = &properties[propertyCount++];
        p->CompKey.Key = DEVPKEY_Device_FriendlyName;
        p->CompKey.Store = DEVPROP_STORE_SYSTEM;
        p->Type = DEVPROP_TYPE_STRING;
        p->BufferSize = (ULONG)((wcslen(argv[10]) + 1) * sizeof(wchar_t));
        p->Buffer = argv[10];
    }

    /* A Bluetooth LE device's address and maker, which Windows' Bluetooth
     * enumerator puts on a real one's node. SwDeviceCreate sets them before
     * the device starts, so they are there when its HID device arrives and
     * hidapi reads them (windows/hid.c, hid_internal_get_ble_info). */
    for (int a = 11; isCreate && a <= 12 && a < argc; a++) {
        if (!argv[a][0]) continue;
        DEVPROPERTY *p = &properties[propertyCount++];
        p->CompKey.Key = a == 11 ? BluetoothAddressKey : BluetoothMakerKey;
        p->CompKey.Store = DEVPROP_STORE_SYSTEM;
        p->Type = DEVPROP_TYPE_STRING;
        p->BufferSize = (ULONG)((wcslen(argv[a]) + 1) * sizeof(wchar_t));
        p->Buffer = argv[a];
    }

    size_t hwLen, compLen;
    wchar_t *hw_multi    = make_multi_sz(hw_list,     &hwLen);
    wchar_t *compat_multi = make_multi_sz(compat_list, &compLen);

    /* No compatible IDs and no description are NULL. Windows takes an empty
     * one for another one each time, also for the one of the create. */
    SW_DEVICE_CREATE_INFO ci = {0};
    ci.cbSize               = sizeof(ci);
    ci.pszInstanceId        = suffix;
    ci.pszzHardwareIds      = hw_multi;
    ci.pszzCompatibleIds    = compat_list[0] ? compat_multi : NULL;
    ci.pContainerId         = &container;
    // SilentInstall + NoDisplayInUI suppress UAC prompts and Device-Setup
    // balloons. For create we also pass DriverRequired so SwDeviceCreate
    // blocks until the matching INF is installed and bound. A remove passes
    // it for a device that has it and has started. For any other we
    // intentionally drop DriverRequired: the device we're reconnecting to
    // may be in CONFIGFLAG_FAILEDINSTALL state (the whole reason we're
    // removing it), and DriverRequired would make SwDeviceCreate block
    // forever waiting for a bind that will never succeed.
    ci.CapabilityFlags      = SWDeviceCapabilitiesSilentInstall
                            | SWDeviceCapabilitiesNoDisplayInUI;
    if (driverRequired) ci.CapabilityFlags |= SWDeviceCapabilitiesDriverRequired;
    ci.pszDeviceDescription = desc[0] ? desc : NULL;

    g_done = CreateEventW(NULL, TRUE, FALSE, NULL);
    HSWDEVICE hDev = NULL;

    step(L"STARTED");
    HRESULT hr = SwDeviceCreate(
        enumerator,
        parent,
        &ci, propertyCount, propertyCount ? properties : NULL,
        CreationCallback, NULL,
        &hDev);

    if (FAILED(hr)) {
        fwprintf(stderr, L"ERR SwDeviceCreate: 0x%08X\n", hr);
        free(hw_multi);
        free(compat_multi);
        return 2;
    }
    step(L"CREATED");

    /* Poll BOTH the callback event AND CM_Locate_DevNodeW / CM_Get_DevNode_Status,
     * so a create whose device reaches the PnP tree started is seen even if
     * the callback never fires. */
    DWORD wait = WAIT_TIMEOUT;
    int startedWithoutCallback = 0;
    wchar_t expectedInstId[512];
    swprintf_s(expectedInstId, 512, L"SWD\\%s\\%s", enumerator, suffix);
    for (int polled = 0; polled < 600; polled++) {     /* 60s upper bound */
        if (WaitForSingleObject(g_done, 100) == WAIT_OBJECT_0) {
            wait = WAIT_OBJECT_0;
            break;
        }
        DEVINST di;
        CONFIGRET cr = CM_Locate_DevNodeW(&di, expectedInstId, CM_LOCATE_DEVNODE_NORMAL);
        ULONG devStatus = 0, problem = 0;
        if (cr == CR_SUCCESS)
            CM_Get_DevNode_Status(&devStatus, &problem, di, 0);
        /* Treat "live in PnP tree with DN_STARTED set" as authoritative
         * success: but only for CREATE. The fast path was added for
         * the subsequent-run SwDeviceCreate reuse-fast-path scenario
         * where the callback never fires even though the devnode is
         * live. For REMOVE, the SwDevice handle returned by
         * SwDeviceCreate must be fully bound (callback fired) before
         * SwDeviceSetLifetime(Handle) is legal: taking the fast path
         * on REMOVE leaves hDev half-bound and SetLifetime fails with
         * hr=0x80070032 ERROR_NOT_SUPPORTED, after which a subsequent
         * SwDeviceClose does NOT downgrade lifetime, the kernel
         * re-enumerates the SWDeviceLifetimeParentPresent devnode (and
         * any HID children with bumped instance IDs &1&), and the
         * harness's leftover detector trips. Reproduces deterministically
         * on Atom under S08/S11's parallel teardown stress. */
        if (!isRemove && cr == CR_SUCCESS && (devStatus & 0x00000008 /*DN_STARTED*/) != 0) {
            wait = WAIT_OBJECT_0;
            startedWithoutCallback = 1;
            g_cb_hr = S_OK;
            wcsncpy_s(g_inst_id, 256, expectedInstId, _TRUNCATE);
            break;
        }
    }
    free(hw_multi);
    free(compat_multi);

    if (wait != WAIT_OBJECT_0) {
        fwprintf(stderr, L"ERR callback timeout\n");
        return close_and_exit(hDev, 3);
    }
    step(L"ENUMERATED");

    /* For create, a failed callback HR means install failed and we return
     * non-zero. For remove, we intentionally proceed even if the callback
     * reported an error: the point of remove is to clean up a broken-state
     * device, so a non-success callback HR on reconnect is expected and
     * does not prevent the lifetime downgrade from tearing the device down. */
    if (isCreate && FAILED(g_cb_hr)) {
        fwprintf(stderr, L"ERR callback hr=0x%08X\n", g_cb_hr);
        return close_and_exit(hDev, 4);
    }

    if (isCreate) {
        /* Lifetime = ParentPresent. Device persists past our exit. After the
         * creation callback, a lifetime that did not take would leave the
         * default Handle lifetime, and the close below would remove the
         * device reported created, so the create fails instead. A devnode
         * found started without a callback is the reuse fast path above:
         * Learn allows SwDeviceSetLifetime only after the callback, and a
         * device an earlier create marked ParentPresent keeps that lifetime
         * when SwDeviceCreate reconnects to it, so a failure there is
         * printed and changes nothing, as before. */
        hr = SwDeviceSetLifetime(hDev, SWDeviceLifetimeParentPresent);
        if (FAILED(hr) && !startedWithoutCallback) {
            fwprintf(stderr, L"ERR SwDeviceSetLifetime: 0x%08X\n", hr);
            return close_and_exit(hDev, 5);
        }
        if (FAILED(hr)) {
            wprintf(L"STEP LIFETIME UNCHANGED 0x%08X\n", (unsigned)hr);
            fflush(stdout);
        }
        wprintf(L"OK %s\n", g_inst_id);
        fflush(stdout);
        return close_and_exit(hDev, 0);
    }

    /* remove: downgrade lifetime to Handle, then Close: PnP will remove the
     * devnode when the last HSWDEVICE handle goes away. This is the only
     * documented path that tears down SWDeviceLifetimeParentPresent devices
     * stuck in FAILEDINSTALL state. */
    hr = SwDeviceSetLifetime(hDev, SWDeviceLifetimeHandle);
    if (FAILED(hr)) {
        fwprintf(stderr, L"ERR SwDeviceSetLifetime: 0x%08X\n", hr);
        return close_and_exit(hDev, 5);
    }
    step(L"LIFETIME HANDLE");
    close_and_exit(hDev, 0);
    wprintf(L"OK REMOVED\n");
    fflush(stdout);
    return 0;
}
