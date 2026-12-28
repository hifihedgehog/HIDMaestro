/* The recorder, the plan reader and the SDK side of a controller index.
 *
 * Output file: the records Golden.cs's NativeStreamReader reads, all
 * little-endian. 'S', a 16-bit length and the stream name; 'O', an 8-bit
 * length and the tag, a 32-bit length and the bytes; 'E' at the end.
 *
 * Plan file, written by Case5Driver.cs, ASCII lines:
 *   hm-driver-plan 1
 *   profile <group> <id>
 *   devnode <prefix>         the HID device node's instance ID up to its
 *                            token, as the SDK builds it for the profile
 *   value <name> <registry type> <hex bytes, or - for none>
 *   features <hex ids>       the feature report ids the descriptor declares
 *   reportids <0|1>          the descriptor uses report ids
 *   bluetooth <0|1>          the profile's connection is Bluetooth, which
 *                            a plan from before v2.0.0 gives as the
 *                            Bluetooth value instead
 *   nohwindex                no ControllerIndex in the hardware key
 *   noidentity               no identity entry under the tag parameters
 *   nokey                    no Controller<N> key
 *   parentkey                with nokey, the values in SOFTWARE\HIDMaestro
 *   readlength <n>           the largest input report, report id included
 *   pidrids <6 hex>          PidReportIdExtractor's ids for the PID section
 *   end
 *   body <name> <96 hex>     a 48-byte SwitchProPacker body */
#include "hm_harness.h"
#include <stdarg.h>

/* ------------------------------------------------------------------ */
/*  Recorder                                                           */
/* ------------------------------------------------------------------ */

static FILE *g_out;
static uint64_t g_outputs;
static uint32_t g_streams;
static uint32_t g_ringSeen;
static HmSection *g_ringSection;
static HmSection *g_ackSection;
static int g_recording;

void RecOpen(const char *path)
{
    if (fopen_s(&g_out, path, "wb") != 0 || !g_out) HmFail("cannot open %s", path);
    setvbuf(g_out, NULL, _IOFBF, 1 << 20);
}

static void Put(const void *p, size_t n)
{
    if (n && fwrite(p, 1, n, g_out) != n) HmFail("write to the output file failed");
}

void RecStream(const char *fmt, ...)
{
    char name[256];
    va_list ap;
    va_start(ap, fmt);
    int n = vsnprintf(name, sizeof(name), fmt, ap);
    va_end(ap);
    if (n <= 0 || n >= (int)sizeof(name)) HmFail("stream name too long");
    for (int i = 0; i < n; i++)
        if (name[i] <= ' ' || name[i] > '~') HmFail("stream name '%s' is not printable ASCII without spaces", name);
    uint16_t len = (uint16_t)n;
    Put("S", 1);
    Put(&len, 2);
    Put(name, (size_t)n);
    g_streams++;
    g_ringSeen = 0;
    g_ringSection = NULL;
    g_ackSection = NULL;
    g_recording = 1;
}

static void Out(const char *tag, const void *data, uint32_t len)
{
    size_t t = strlen(tag);
    if (t == 0 || t > 64) HmFail("tag '%s' is not 1 to 64 characters", tag);
    uint8_t tl = (uint8_t)t;
    Put("O", 1);
    Put(&tl, 1);
    Put(tag, t);
    Put(&len, 4);
    Put(data, len);
    g_outputs++;
}

void RecOut(const char *tag, const void *data, uint32_t len)
{
    if (!g_recording) HmFail("an output before any stream: %s", tag);
    RecFlushRing();
    Out(tag, data, len);
}

/* Output ring layout, driver.h:453-478 and SharedMemoryIO.cs:80-90:
 * Head at 0, slots of 264 bytes from 8 (SeqNo, Source, ReportId,
 * DataSize, Data[256]). */
#define RING_SLOTS 64u
#define RING_SLOT_SIZE 264u

void RecFlushRing(void)
{
    if (!g_ringSection) return;
    const uint8_t *b = g_ringSection->buf;
    uint32_t head;
    memcpy(&head, b, 4);
    if (head == g_ringSeen) return;
    if (head - g_ringSeen > RING_SLOTS) {
        uint32_t lost = head - g_ringSeen - RING_SLOTS;
        Out("ring.overrun", &lost, 4);
        g_ringSeen = head - RING_SLOTS;
    }
    while (g_ringSeen != head) {
        uint32_t seq = ++g_ringSeen;
        const uint8_t *slot = b + 8 + ((seq - 1) % RING_SLOTS) * RING_SLOT_SIZE;
        uint32_t slotSeq;
        uint16_t size;
        memcpy(&slotSeq, slot, 4);
        memcpy(&size, slot + 6, 2);
        if (slotSeq != seq) { Out("ring.unwritten", &seq, 4); continue; }
        if (size > 256) HmFail("ring slot size %u", size);
        uint8_t rec[4 + 256];
        rec[0] = slot[4];               /* Source */
        rec[1] = slot[5];               /* ReportId */
        memcpy(rec + 2, &size, 2);
        memcpy(rec + 4, slot + 8, size);
        Out("ring", rec, 4u + size);
    }
}

void RecordAck(void)
{
    if (!g_ackSection) HmFail("acknowledgement signaled without its section");
    RecOut("ack", g_ackSection->buf, 4);   /* DeliveredSeqNo */
}

void RecEnd(void)
{
    Put("E", 1);
    if (fflush(g_out) != 0 || fclose(g_out) != 0) HmFail("closing the output file failed");
    g_out = NULL;
}

uint64_t RecOutputCount(void) { return g_outputs; }
uint32_t RecStreamCount(void) { return g_streams; }

/* ------------------------------------------------------------------ */
/*  Plan                                                               */
/* ------------------------------------------------------------------ */

Plan g_plan;

static int HexNibble(int c)
{
    if (c >= '0' && c <= '9') return c - '0';
    if (c >= 'A' && c <= 'F') return c - 'A' + 10;
    if (c >= 'a' && c <= 'f') return c - 'a' + 10;
    return -1;
}

static size_t Unhex(const char *s, uint8_t *dst, size_t cap)
{
    if (strcmp(s, "-") == 0) return 0;
    size_t n = strlen(s);
    if (n % 2 || n / 2 > cap) HmFail("plan: bad hex '%.40s'", s);
    for (size_t i = 0; i < n / 2; i++) {
        int hi = HexNibble(s[2 * i]), lo = HexNibble(s[2 * i + 1]);
        if (hi < 0 || lo < 0) HmFail("plan: bad hex '%.40s'", s);
        dst[i] = (uint8_t)(hi << 4 | lo);
    }
    return n / 2;
}

void PlanLoad(const char *path)
{
    FILE *f;
    if (fopen_s(&f, path, "rb") != 0 || !f) HmFail("cannot open the plan %s", path);
    static char line[1 << 16];
    static uint8_t bin[1 << 15];
    PlanProfile *p = NULL;
    int lineNo = 0;
    if (!fgets(line, sizeof(line), f) || strncmp(line, "hm-driver-plan 1", 16) != 0) HmFail("not a driver plan: %s", path);
    while (fgets(line, sizeof(line), f)) {
        lineNo++;
        size_t n = strlen(line);
        while (n && (line[n - 1] == '\n' || line[n - 1] == '\r')) line[--n] = 0;
        if (!n) continue;
        char *ctx = NULL;
        char *word = strtok_s(line, " ", &ctx);
        if (strcmp(word, "profile") == 0) {
            if (g_plan.profileCount >= (int)ARRAYSIZE(g_plan.profiles)) HmFail("plan: too many profiles");
            p = &g_plan.profiles[g_plan.profileCount++];
            strcpy_s(p->group, sizeof(p->group), strtok_s(NULL, " ", &ctx));
            strcpy_s(p->id, sizeof(p->id), strtok_s(NULL, " ", &ctx));
        } else if (strcmp(word, "devnode") == 0 && p) {
            char *d = strtok_s(NULL, " ", &ctx);
            if (!d) HmFail("plan line %d: devnode needs a prefix", lineNo + 1);
            strcpy_s(p->devnode, sizeof(p->devnode), d);
        } else if (strcmp(word, "value") == 0 && p) {
            if (p->valueCount >= (int)ARRAYSIZE(p->values)) HmFail("plan: too many values");
            PlanValue *v = &p->values[p->valueCount++];
            strcpy_s(v->name, sizeof(v->name), strtok_s(NULL, " ", &ctx));
            v->type = (DWORD)strtoul(strtok_s(NULL, " ", &ctx), NULL, 10);
            v->size = (DWORD)Unhex(strtok_s(NULL, " ", &ctx), bin, sizeof(bin));
            v->data = (uint8_t *)malloc(v->size ? v->size : 1);
            if (!v->data) HmFail("out of memory");
            memcpy(v->data, bin, v->size);
        } else if (strcmp(word, "features") == 0 && p) {
            for (char *t = strtok_s(NULL, " ", &ctx); t; t = strtok_s(NULL, " ", &ctx)) {
                if (p->featureCount >= (int)ARRAYSIZE(p->features)) HmFail("plan: too many feature ids");
                p->features[p->featureCount++] = (uint8_t)strtoul(t, NULL, 16);
            }
        } else if (strcmp(word, "reportids") == 0 && p) {
            p->usesReportIds = atoi(strtok_s(NULL, " ", &ctx));
        } else if (strcmp(word, "nohwindex") == 0 && p) {
            p->noHardwareIndex = 1;
        } else if (strcmp(word, "noidentity") == 0 && p) {
            p->noIdentity = 1;
        } else if (strcmp(word, "nokey") == 0 && p) {
            p->noConfigKey = 1;
        } else if (strcmp(word, "parentkey") == 0 && p) {
            p->parentKey = 1;
        } else if (strcmp(word, "bluetooth") == 0 && p) {
            p->bluetooth = atoi(strtok_s(NULL, " ", &ctx));
            p->bluetoothLine = 1;
        } else if (strcmp(word, "readlength") == 0 && p) {
            p->readLength = (uint32_t)strtoul(strtok_s(NULL, " ", &ctx), NULL, 10);
        } else if (strcmp(word, "pidrids") == 0 && p) {
            for (int i = 0; i < 6; i++) p->pidRids[i] = (uint8_t)strtoul(strtok_s(NULL, " ", &ctx), NULL, 16);
            p->hasPidRids = 1;
        } else if (strcmp(word, "end") == 0) {
            if (p && !p->bluetoothLine) p->bluetooth = (int)PlanDword(p, "Bluetooth", 0);
            p = NULL;
        } else if (strcmp(word, "sdk") == 0 && !p) {
            /* The SDK the plan's default streams model: 2 for this tree's,
             * which writes the version contract (SdkWritesContract). */
            int sdk = atoi(strtok_s(NULL, " ", &ctx));
            g_sdkV2 = sdk >= 2;
            g_sdkSignal = sdk >= 3;
        } else if (strcmp(word, "body") == 0) {
            if (g_plan.bodyCount >= (int)ARRAYSIZE(g_plan.bodies)) HmFail("plan: too many bodies");
            PlanBody *b = &g_plan.bodies[g_plan.bodyCount++];
            strcpy_s(b->name, sizeof(b->name), strtok_s(NULL, " ", &ctx));
            if (Unhex(strtok_s(NULL, " ", &ctx), b->data, sizeof(b->data)) != 48) HmFail("plan: a body is 48 bytes");
        } else {
            HmFail("plan line %d: unknown '%s'", lineNo + 1, word);
        }
    }
    fclose(f);
}

PlanProfile *PlanFind(const char *group, const char *id)
{
    for (int i = 0; i < g_plan.profileCount; i++)
        if ((!group || strcmp(g_plan.profiles[i].group, group) == 0) && (!id || strcmp(g_plan.profiles[i].id, id) == 0))
            return &g_plan.profiles[i];
    return NULL;
}

PlanValue *PlanValueFind(PlanProfile *p, const char *name)
{
    for (int i = 0; i < p->valueCount; i++)
        if (strcmp(p->values[i].name, name) == 0) return &p->values[i];
    return NULL;
}

uint32_t PlanDword(PlanProfile *p, const char *name, uint32_t fallback)
{
    PlanValue *v = PlanValueFind(p, name);
    uint32_t x;
    if (!v || v->type != REG_DWORD || v->size != 4) return fallback;
    memcpy(&x, v->data, 4);
    return x;
}

/* ------------------------------------------------------------------ */
/*  The SDK side                                                       */
/* ------------------------------------------------------------------ */

/* Section sizes, SharedMemoryIO.cs: the input section (SHARED_INPUT_SIZE,
 * driver.h:327-338), the acknowledgement (INPUT_ACK_SIZE, driver.h:364-376),
 * the version handshake (64, driver.h:392-402), the output ring
 * (SHARED_OUTPUT_SIZE, 8 + 64 x 264) and the PID state (PID_STATE_SIZE). */
#define INPUT_SIZE     362u
#define ACK_SIZE       (16u + 8u * (4u + 80u))
#define VERSION_SIZE   64u
#define OUTPUT_SIZE    (8u + RING_SLOTS * RING_SLOT_SIZE)
#define PID_SIZE       108u
#define PID_SIZE_244   40u     /* of SDK 2.4.4 */
#define SIGNAL_SIZE    256u

/* SharedMemoryIO.EvenAbove: the later of two SeqNos as numbers that count
 * up, an odd one taken up to the even one it becomes, stepping over 0. 0 is
 * no SeqNo and never the later one. */
static uint32_t EvenAbove(uint32_t a, uint32_t b)
{
    uint32_t m = a == 0 ? b : b == 0 ? a : (int32_t)(b - a) > 0 ? b : a;
    if ((m & 1) == 0) return m;
    return m + 1 == 0 ? 2u : m + 1;
}

static void Name(WCHAR *dst, size_t cap, const WCHAR *prefix, int index)
{
    swprintf_s(dst, cap, L"%s%d", prefix, index);
}

SdkPidSetup g_sdkPidSetup;
static void PidStateWrite(Sdk *s, uint8_t effectBlockIndex, uint8_t flags, int send);

/* The objects SharedMemoryIO.EnsureInputMapping makes: the owner pipe
 * first, then the input section, the companion input event, the
 * acknowledgement and its event, the version section with the SDK's half,
 * the signal section of a 2.1.0 SDK, and the input event last. The SDK
 * makes the signal section right after it zeroes the input section, and
 * nothing the driver reads lies between. Then the output ring
 * (HMController's EnsureOutputMapping). All exist before the device node,
 * as DeviceOrchestrator creates them first. */
void SdkCreate(Sdk *s, int index, int flags)
{
    WCHAR n[96];
    memset(s, 0, sizeof(*s));
    s->index = index;
    if (flags & SDK_PIPE) {
        Name(n, ARRAYSIZE(n), L"\\\\.\\pipe\\HIDMaestroOwner", index);
        s->pipe = PipeServerNew(n, 0x1F44);
        Hold(&s->pipe->o);
    }
    if (flags & SDK_SECTIONS) {
        Name(n, ARRAYSIZE(n), L"Global\\HIDMaestroInput", index);
        /* The SeqNo a section of this name that a driver host still holds
         * carries, which a 2.1.0 SDK counts its frames from above. */
        uint32_t seqLeft = 0;
        HmObj *oldInput = ObjFindNamed(n);
        if (oldInput && oldInput->kind == HK_SECTION) memcpy(&seqLeft, ((HmSection *)oldInput)->buf, 4);
        s->input = SectionNew(n, INPUT_SIZE); Hold(&s->input->o);
        Name(n, ARRAYSIZE(n), L"Global\\HIDMaestroCompanionInputEvent", index);
        s->companionEv = EventNew(n, FALSE, FALSE, OWN_ADMINS, TRUE); Hold(&s->companionEv->o);
        Name(n, ARRAYSIZE(n), L"Global\\HIDMaestroInputAck", index);
        s->ack = SectionNew(n, ACK_SIZE); Hold(&s->ack->o);
        Name(n, ARRAYSIZE(n), L"Global\\HIDMaestroInputAckEvent", index);
        s->ackEv = EventNew(n, FALSE, FALSE, OWN_ADMINS, TRUE); Hold(&s->ackEv->o);
        s->ackEv->role = EV_ACK;
        if (g_versionParam != VERSION_ABSENT) {
            Name(n, ARRAYSIZE(n), L"Global\\HIDMaestroVersion", index);
            s->version = SectionNew(n, VERSION_SIZE); Hold(&s->version->o);
            /* The SDK's half: layout 1, protocols 2 to 3, version 1.13.0
             * (SharedMemoryIO.cs:171-181, 410-421). The parameters at 4
             * write SdkProtocolMax 4 and nothing else differs. */
            int max4 = g_versionParam == VERSION_MAX4 || g_versionParam == VERSION_CLEARED
                       || g_versionParam == VERSION_CLOSED;
            int32_t layout = 1, min = 2, max = max4 ? 4 : 3;
            uint16_t ver[4] = { 1, 13, 0, 0 };
            /* The tag parameters write what the design note's v2.0.0 SDK
             * writes: protocols 4 to 4, and at offset 48 the identity tag
             * of this controller's token (ControllerToken) or of another
             * one. The other is the token HarnessToken gives the index
             * when the controller carries a different one, so a driver
             * that builds its expected tag from the index takes the
             * section for its own, and HM_0123456789ABCDEF otherwise. */
            int tagged = SdkWritesContract();
            if (tagged) { min = 4; max = 4; }
            if (g_versionParam == VERSION_RANGE5) min = 5, max = 5;
            if (g_versionParam == VERSION_RANGE45) max = 5;
            memcpy(s->version->buf + 0, &layout, 4);
            memcpy(s->version->buf + 4, &min, 4);
            memcpy(s->version->buf + 8, &max, 4);
            memcpy(s->version->buf + 12, ver, 8);
            if (tagged) {
                WCHAR token[24], byIndex[24];
                ControllerToken(index, token, ARRAYSIZE(token));
                HarnessToken(index, byIndex, ARRAYSIZE(byIndex));
                uint64_t tag = g_versionParam != VERSION_TAG_OTHER ? IdentityTag(token)
                             : wcscmp(token, byIndex) != 0 ? IdentityTag(byIndex)
                             : IdentityTag(L"HM_0123456789ABCDEF");
                memcpy(s->version->buf + 48, &tag, 8);
            }
        }
        if (SdkWritesSignal()) {
            /* 2.1.0: the signal gate's section, opened when a driver host
             * holds it and never zeroed then, layout 1 when made, its
             * handoff left as found. The SDK counts its frames from above the
             * SeqNo a section of the index left, with the acknowledgement
             * starting there (SharedMemoryIO.EnsureInputMapping). */
            Name(n, ARRAYSIZE(n), L"Global\\HIDMaestroSignal", index);
            HmObj *held = ObjFindNamed(n);
            s->signal = held && held->kind == HK_SECTION ? (HmSection *)held : SectionNew(n, SIGNAL_SIZE);
            Hold(&s->signal->o);
            int32_t layout = 1;
            if (!held) memcpy(s->signal->buf, &layout, 4);
            s->seq = EvenAbove(seqLeft, 0);
            memcpy(s->ack->buf, &s->seq, 4);
        }
        if (flags & SDK_REMOVE) {
            /* Before the input event, which the worker opens them with,
             * auto-reset as CreateNamedEvent makes them (CreateEventExW
             * with flags 0, SharedMemoryIO.EnsureInputMapping). */
            Name(n, ARRAYSIZE(n), L"Global\\HIDMaestroRemoveEvent", index);
            s->removeEv = EventNew(n, FALSE, FALSE, OWN_ADMINS, TRUE); Hold(&s->removeEv->o);
            Name(n, ARRAYSIZE(n), L"Global\\HIDMaestroRemovedEvent", index);
            s->removedEv = EventNew(n, FALSE, FALSE, OWN_ADMINS, TRUE); Hold(&s->removedEv->o);
        }
        Name(n, ARRAYSIZE(n), L"Global\\HIDMaestroInputEvent", index);
        s->inputEv = EventNew(n, FALSE, FALSE, OWN_ADMINS, TRUE); Hold(&s->inputEv->o);
        g_ackSection = s->ack;
        if (g_sdkPidSetup.ready) {
            SdkPidSetup p = g_sdkPidSetup;
            g_sdkPidSetup.ready = 0;
            SdkPidCreate(s, p.rids, p.blockLoadIndexMax);
            SdkPidPool(s, p.ramPoolSize, p.maxSim, p.memMgmt);
            /* StateReportAtReset, then the state of a device that is ready
             * to play, actuators enabled and powered. No event: the worker
             * looks when it starts. */
            if (p.sends) s->pid->buf[35] = 1;
            PidStateWrite(s, 0, 0x12, p.sends);
        }
    }
    if (flags & SDK_OUTPUT) {
        Name(n, ARRAYSIZE(n), L"Global\\HIDMaestroOutput", index);
        s->output = SectionNew(n, OUTPUT_SIZE); Hold(&s->output->o);
        g_ringSection = s->output;
        g_ringSeen = 0;
    }
}

/* SharedMemoryIO.WriteInputFrame (SharedMemoryIO.cs:844-910). */
void SdkWriteFrame(Sdk *s, const uint8_t *data, uint32_t dataLen, const uint8_t *gip,
                   const uint8_t *ext, uint32_t extLen)
{
    uint8_t *b = s->input->buf;
    uint32_t pending = s->seq + 1;
    memcpy(b, &pending, 4);
    memcpy(b + 4, &dataLen, 4);
    if (dataLen) memcpy(b + 8, data, dataLen > 256 ? 256 : dataLen);
    if (gip) memcpy(b + 264, gip, 14);
    if (ext && extLen) {
        uint32_t n = extLen > 80 ? 80 : extLen;
        memcpy(b + 282, ext, n);
        memcpy(b + 278, &n, 4);
    } else {
        uint32_t zero = 0;
        memcpy(b + 278, &zero, 4);
    }
    s->seq = pending + 1;
    /* 2.1.0's SDK never stores SeqNo 0: at the wrap it steps to 2
     * (SharedMemoryIO.NextEvenSeq). */
    if (s->signal && s->seq == 0) s->seq = 2;
    memcpy(b, &s->seq, 4);
    int input = 1, companion = gip != NULL;
    if (s->signal) {
        /* 2.1.0: the gate (docs/design/signal-gate.md,
         * SharedMemoryIO.WriteInputFrame), then the companion's count. Every
         * path has a full fence between the even SeqNo's store and that
         * count's read: a compare-exchange or the exchange, or
         * Thread.MemoryBarrier() where a worker is counted or the HID
         * driver has no capability. */
        int32_t ccaps, parked;
        memcpy(&ccaps, s->signal->buf + 8, 4);
        input = SdkHandOver(s) != 0;
        if (companion) {
            memcpy(&parked, s->signal->buf + 128, 4);
            if (g_sdkParkedHook) { void (*hook)(void) = g_sdkParkedHook; g_sdkParkedHook = NULL; hook(); }
            if ((ccaps & 1) && parked == 0) companion = 0;
        }
    }
    if (input) EventSet(s->inputEv);
    if (companion) EventSet(s->companionEv);
}

void (*g_sdkParkedHook)(void);

/* With the capability the frame is handed over: in place of a final SeqNo
 * still waiting for its take, or, with a worker counted, signaled with the
 * handoff untouched, or as a provisional SeqNo (low bit set) made final
 * with the capability still set and no worker counted, or taken back. */
int SdkHandOver(Sdk *s)
{
    int32_t caps, waiters, handoff;
    if (!s->signal) return 1;
    memcpy(&caps, s->signal->buf + 4, 4);
    if (!(caps & 1)) return 1;
    int32_t fin = (int32_t)s->seq, prov = fin | 1;
    memcpy(&handoff, s->signal->buf + 68, 4);
    if (handoff != 0 && (handoff & 1) == 0) {
        memcpy(s->signal->buf + 68, &fin, 4);
        return 0;
    }
    memcpy(&waiters, s->signal->buf + 64, 4);
    if (waiters != 0) return 2;
    memcpy(s->signal->buf + 68, &prov, 4);
    memcpy(&caps, s->signal->buf + 4, 4);
    memcpy(&waiters, s->signal->buf + 64, 4);
    memcpy(&handoff, s->signal->buf + 68, 4);
    if ((caps & 1) && waiters == 0) {
        if (handoff == prov) { memcpy(s->signal->buf + 68, &fin, 4); return 0; }
    } else if (handoff == prov) {
        memset(s->signal->buf + 68, 0, 4);
    }
    return 1;
}

static void PidSection(Sdk *s, const uint8_t rids[6], uint32_t size)
{
    WCHAR n[96];
    Name(n, ARRAYSIZE(n), L"Global\\HIDMaestroPidState", s->index);
    s->pid = SectionNew(n, size); Hold(&s->pid->o);
    uint16_t pool = 200;
    memcpy(s->pid->buf + 12, &pool, 2);
    s->pid->buf[14] = 10;
    memcpy(s->pid->buf + 28, rids, 6);
}

/* SharedMemoryIO.EnsurePidStateMapping and WritePidReportIds, as
 * HMController.EnsurePidStateViewLocked calls them. */
void SdkPidCreate(Sdk *s, const uint8_t rids[6], uint8_t blockLoadIndexMax)
{
    PidSection(s, rids, PID_SIZE);
    s->pid->buf[34] = blockLoadIndexMax;
}

void SdkPidCreateEarlier(Sdk *s, const uint8_t rids[6])
{
    PidSection(s, rids, PID_SIZE_244);
}

/* SharedMemoryIO.PidStateBeginWrite and PidStateEndWrite, with no other
 * writer in between: the harness runs one thread at a time. */
static uint32_t PidBeginWrite(uint8_t *b)
{
    uint32_t seq;
    memcpy(&seq, b, 4);
    seq = (seq + 1) | 1;
    memcpy(b, &seq, 4);
    return seq;
}

static void PidEndWrite(uint8_t *b, uint32_t start)
{
    uint32_t end = start + 1;
    memcpy(b, &end, 4);
}

/* SharedMemoryIO.WritePidPool. */
void SdkPidPool(Sdk *s, uint16_t ramPoolSize, uint8_t maxSim, uint8_t memMgmt)
{
    uint8_t *b = s->pid->buf;
    uint32_t start = PidBeginWrite(b);
    b[4] = 1;
    memcpy(b + 12, &ramPoolSize, 2);
    b[14] = maxSim;
    b[15] = memMgmt;
    PidEndWrite(b, start);
}

/* SharedMemoryIO.WritePidState: the state, and with send the effect's bit in
 * StatePlaying (offset 76) set or cleared, its bit in StateWaiting (offset
 * 44) set, and StateReportCount (offset 40) one higher. */
static void PidStateWrite(Sdk *s, uint8_t effectBlockIndex, uint8_t flags, int send)
{
    uint8_t *b = s->pid->buf;
    uint32_t start = PidBeginWrite(b);
    b[16] = effectBlockIndex;
    b[17] = flags;
    if (send) {
        uint32_t word = effectBlockIndex / 32 * 4, bit = 1u << (effectBlockIndex % 32), playing, waiting, count;
        if (s->pid->size < PID_SIZE) HmFail("a section of %u bytes holds no state to send", (unsigned)s->pid->size);
        memcpy(&playing, b + 76 + word, 4);
        memcpy(&waiting, b + 44 + word, 4);
        memcpy(&count, b + 40, 4);
        playing = (flags & 0x20) ? playing | bit : playing & ~bit;
        waiting |= bit;
        count++;
        memcpy(b + 76 + word, &playing, 4);
        memcpy(b + 44 + word, &waiting, 4);
        memcpy(b + 40, &count, 4);
    }
    PidEndWrite(b, start);
}

/* HMController.PublishPidState: the state, and with send the input event,
 * whose turn of the worker is the caller's to give. */
void SdkPidState(Sdk *s, uint8_t effectBlockIndex, uint8_t flags, int send)
{
    PidStateWrite(s, effectBlockIndex, flags, send);
    if (send) EventSet(s->inputEv);
}

/* SharedMemoryIO.WriteReleaseFrames (SharedMemoryIO.cs:1280-1318) for the
 * set that stands and one frame more: the acknowledgement's release slots,
 * a seqlock write. The harness makes no wide frames section, so the tree's
 * driver takes the set from here too, as it does with an SDK before
 * 2.4.0. */
void SdkReleaseFrame(Sdk *s, const uint8_t *frame, uint32_t len)
{
    uint8_t *b = s->ack->buf;
    int32_t seq, count;
    memcpy(&seq, b + 8, 4);
    memcpy(&count, b + 12, 4);
    if (count >= 8 || len == 0 || len > 80) HmFail("no release slot for frame %d of %u bytes", count, len);
    seq++;
    memcpy(b + 8, &seq, 4);
    uint8_t *slot = b + 16 + count * (4 + 80);
    memcpy(slot, &len, 4);
    memcpy(slot + 4, frame, len);
    count++;
    memcpy(b + 12, &count, 4);
    seq++;
    memcpy(b + 8, &seq, 4);
}

static void ConfigPath(WCHAR *dst, size_t cap, int index)
{
    swprintf_s(dst, cap, L"SOFTWARE\\HIDMaestro\\Controller%d", index);
}

static void Widen(const char *s, WCHAR *dst, size_t cap)
{
    size_t i = 0;
    for (; s[i] && i + 1 < cap; i++) dst[i] = (WCHAR)(unsigned char)s[i];
    dst[i] = 0;
}

void ConfigWrite(PlanProfile *p, int index)
{
    WCHAR path[96], name[64];
    ConfigPath(path, ARRAYSIZE(path), index);
    HmRegKey *k = p->noConfigKey ? (p->parentKey ? KeyMake(L"SOFTWARE\\HIDMaestro") : NULL) : KeyMake(path);
    for (int i = 0; k && i < p->valueCount; i++) {
        Widen(p->values[i].name, name, ARRAYSIZE(name));
        ValueSet(k, name, p->values[i].type, p->values[i].data, p->values[i].size);
    }
    /* DeviceNodeCreator writes the index into the new device node's
     * hardware key, where InitInstancePaths and CompanionDeviceAdd read it. */
    g_nextHwKey = KeyNewDetached(L"hw");
    g_nextHwSubKey = KeyNewDetached(L"hw-sub");
    g_nextDevnodeProfile = p;
    g_nextDevnodeIndex = index;
    DWORD idx = (DWORD)index;
    if (!p->noHardwareIndex) ValueSet(g_nextHwKey, L"ControllerIndex", REG_DWORD, &idx, 4);
    /* The tag parameters model the v2.0.0 SDK, which also writes the
     * controller's index under SOFTWARE\HIDMaestro\Identity\<token> before
     * any PnP work (the design note's decision (c), "The index before the
     * first start"), where a driver reads it before WdfDeviceCreate. */
    if (SdkWritesContract() && !p->noIdentity) {
        WCHAR token[24], idPath[96];
        ControllerToken(index, token, ARRAYSIZE(token));
        swprintf_s(idPath, ARRAYSIZE(idPath), L"SOFTWARE\\HIDMaestro\\Identity\\%s", token);
        ValueSet(KeyMake(idPath), L"ControllerIndex", REG_DWORD, &idx, 4);
    }
}

void ConfigOverrideDword(int index, const char *name, DWORD value)
{
    WCHAR path[96], w[64];
    ConfigPath(path, ARRAYSIZE(path), index);
    Widen(name, w, ARRAYSIZE(w));
    ValueSet(KeyMake(path), w, REG_DWORD, &value, 4);
}

void ConfigDropValue(int index, const char *name)
{
    WCHAR path[96], w[64];
    ConfigPath(path, ARRAYSIZE(path), index);
    Widen(name, w, ARRAYSIZE(w));
    HmRegKey *k = KeyFind(path);
    if (k) ValueDrop(k, w);
}

void RecordSections(Sdk *s)
{
    if (s->version) RecOut("section.version", s->version->buf, VERSION_SIZE);
    if (s->ack) RecOut("section.ack", s->ack->buf, 16);
}

int g_versionParam;
int g_sdkV2;
int g_sdkSignal;

int SdkWritesSignal(void)
{
    return g_sdkSignal && g_versionParam == VERSION_SDK;
}

int SdkWritesContract(void)
{
    return VersionTagged(g_versionParam) || (g_versionParam == VERSION_SDK && g_sdkV2);
}

int VersionTagged(int param)
{
    return param == VERSION_TAG_OWN || param == VERSION_TAG_OTHER
        || param == VERSION_RANGE5 || param == VERSION_RANGE45;
}

const char *VersionLabel(int param)
{
    static const char *const labels[VERSION_PARAMS] = { "sdk", "absent", "max3", "max4", "cleared", "closed", "tag-own", "tag-other",
                                                         "range5", "range45" };
    if (param < 0 || param >= VERSION_PARAMS) HmFail("no version parameter %d", param);
    return labels[param];
}

/* The SDK's side part way through a stream. Cleared: all 64 bytes zero,
 * the SDK's half and whatever the driver wrote, the section still open.
 * Closed: the SDK lets go of its handle (SharedMemoryIO's release of
 * s_versionHandles), so the name leaves the namespace once nothing else
 * holds it. The bytes as they stand are recorded before and after. */
void SdkVersionMidRun(Sdk *s)
{
    if (g_versionParam == VERSION_SDK) return;
    RecOut("version.midrun", VersionLabel(g_versionParam), (uint32_t)strlen(VersionLabel(g_versionParam)));
    RecordSections(s);
    if (g_versionParam == VERSION_CLEARED && s->version) {
        memset(s->version->buf, 0, VERSION_SIZE);
        RecordSections(s);
    } else if (g_versionParam == VERSION_CLOSED && s->version) {
        ObjRelease(&s->version->o);
        uint8_t named = ObjFindNamed(s->version->o.name) != NULL;
        RecOut("version.named", &named, 1);
        s->version = NULL;
    }
}
