using System;
using System.Collections.Generic;
using System.Linq;
using HIDMaestro.Internal;

namespace HIDMaestro;

/// <summary>
/// Fluent builder for constructing valid HID report descriptors from semantic
/// building blocks. The user never touches hex: they describe what they want
/// (sticks, buttons, hat, triggers) and the builder emits the correct HID
/// descriptor bytes.
///
/// <para>Example: a 5-button gamepad with two sticks and a hat:</para>
/// <code>
/// byte[] desc = new HidDescriptorBuilder()
///     .Gamepad()
///     .AddStick("Left", bits: 16)
///     .AddStick("Right", bits: 16)
///     .AddButtons(5)
///     .AddHat()
///     .Build();
/// </code>
///
/// <para>The output can be passed to <see cref="HMProfileBuilder.Descriptor(byte[])"/>
/// to create a fully custom virtual controller.</para>
/// </summary>
public sealed class HidDescriptorBuilder
{
    private readonly List<byte> _bytes = new();
    private bool _collectionOpen;
    private int _totalInputBits;
    // Position immediately after the `A1 01` Collection (Application) bytes.
    // AddPidFfbBlock injects a Report ID here, `85 01`, when the collection's
    // first report has none, so its items get tagged matching the FFB block's
    // tagged Output reports.
    private int _appCollectionEndPos;

    // Per-Usage claim flags so AddStick/AddTrigger can pull from a fixed pool
    // without ever emitting duplicate Usage codes. v1.3.15 (#124): repeated
    // AddStick("Right") used to emit the same Usage pair every time; consumers
    // with 3+ stick configs (PadForge Extended 4-stick) saw their wire bytes
    // collapse to two axes in joy.cpl because the HID parser folds duplicate
    // Usages. The eight tracked Usages are the full DIJOYSTATE2 position-
    // aspect vocabulary per Microsoft's DirectInput model:
    //   lX, lY, lZ, lRx, lRy, lRz, rglSlider[0], rglSlider[1]
    // mapped to Generic Desktop Usages 0x30, 0x31, 0x32, 0x33, 0x34, 0x35,
    // 0x36 (Slider), 0x37 (Dial). Wine's enum_objects packs Slider AND Dial
    // both into rglSlider[0..1] via a shared counter, so they cleanly serve
    // as the 4th paired-stick fallback. joy.cpl labels them "Slider"/"Dial"
    // rather than "X Rotation 2"/etc: cosmetic mismatch with PadForge's
    // "Stick 4 X/Y" UI labels; the bytes flow regardless.
    private bool _xUsed, _yUsed, _zUsed, _rxUsed, _ryUsed, _rzUsed,
                 _sliderUsed, _dialUsed;

    // Where AddStick wrote the X/Y stick and how many bits its axes have. With
    // the force feedback block the two axes have an Input item each
    // (StickCollection), whichever call came first.
    private (int At, int Bits)? _xyStick;
    private bool _hasPidFfbBlock;

    // Where AddPidFfbBlock's bytes begin. An input added later goes in front
    // of them (PutInput), because an item behind the block would inherit its
    // report ID 0x11. Null without the block, and once raw bytes have ended
    // the application collection or begun a report of their own (AddRaw).
    private int? _pidFfbBlockAt;

    // Where they end, 0 without the block. The input report among them gets
    // its ID when the descriptor is built (Build).
    private int _pidFfbBlockEnd;

    // The report ID in effect where the next control goes, as far as raw bytes
    // state it, and how many collections are open there.
    private byte _reportId;
    private int _open;

    // The Usage Page and the report ID in effect behind the block and the raw
    // bytes that follow it, and how many collections and Push items those
    // bytes have left open.
    private ushort _pageBehindBlock;
    private byte _idBehindBlock;
    private int _openBehindBlock, _pushedBehindBlock;

    // The Usage Page in effect after the last emitted item, or 0xFFFF when
    // unknown. AddStick emits no page of its own, so a stick added after
    // AddButtons used to land on the Button page. It now restates Generic
    // Desktop exactly when the page has moved, which leaves every
    // descriptor that already worked byte for byte the same.
    private ushort _currentPage = 0xFFFF;

    // The pages and report IDs Push items in raw bytes saved, which their Pop
    // items put back (HID 1.11, 6.2.2.7). This builder emits no Push or Pop
    // itself but in the force feedback block, which pops what it pushes.
    private readonly Stack<(ushort Page, byte ReportId)> _pushed = new();

    // Keyboard and mouse starters (issue #67): complete top-level
    // collections. More than one needs a report ID on each.
    private int _starterCollections;
    private bool _starterWithoutId;
    private readonly HashSet<byte> _starterIds = new();

    // Allocate the next available paired-stick Usage pair. "Left" name biases
    // the first stick to X/Y; "Right" or any other name biases the first stick
    // to Z/Rz (v1.3.14's RumblePad/vJoy convention preserved for the common
    // 2-stick case). When both biased slots are taken, fall through the pool
    // in priority order: X/Y → Z/Rz → Rx/Ry → Slider/Dial. Returns null when
    // all four pairs are exhausted.
    private (byte u1, byte u2)? AllocateStickPair(bool isLeft)
    {
        if (isLeft && !_xUsed && !_yUsed) { _xUsed = _yUsed = true; return (0x30, 0x31); }
        if (!isLeft && !_zUsed && !_rzUsed) { _zUsed = _rzUsed = true; return (0x32, 0x35); }
        if (!_xUsed && !_yUsed) { _xUsed = _yUsed = true; return (0x30, 0x31); }
        if (!_zUsed && !_rzUsed) { _zUsed = _rzUsed = true; return (0x32, 0x35); }
        if (!_rxUsed && !_ryUsed) { _rxUsed = _ryUsed = true; return (0x33, 0x34); }
        if (!_sliderUsed && !_dialUsed) { _sliderUsed = _dialUsed = true; return (0x36, 0x37); }
        return null;
    }

    // Allocate the next available trigger-slot Usage. "Left" name biases the
    // first call to Rx (0x33); "Right" or any other name biases to Ry (0x34)
    //: preserves v1.3.14's (LT=Rx, RT=Ry) layout for the 2-stick + 2-trigger
    // common case. When sticks 3+ consume Rx/Ry as a paired stick, triggers
    // cascade onto Slider then Dial in encounter order. Returns null when all
    // four single-axis trigger slots are exhausted.
    private byte? AllocateTriggerSlot(bool isLeft)
    {
        if (isLeft  && !_rxUsed) { _rxUsed = true; return 0x33; }
        if (!isLeft && !_ryUsed) { _ryUsed = true; return 0x34; }
        if (!_rxUsed) { _rxUsed = true; return 0x33; }
        if (!_ryUsed) { _ryUsed = true; return 0x34; }
        if (!_sliderUsed) { _sliderUsed = true; return 0x36; }
        if (!_dialUsed) { _dialUsed = true; return 0x37; }
        return null;
    }

    /// <summary>Begin a Gamepad application collection (Usage Page 0x01, Usage 0x05).</summary>
    public HidDescriptorBuilder Gamepad()
    {
        ThrowIfStarterBuilt();
        _bytes.AddRange(new byte[] { 0x05, 0x01 });       // Usage Page (Generic Desktop)
        _bytes.AddRange(new byte[] { 0x09, 0x05 });       // Usage (Game Pad)
        _bytes.AddRange(new byte[] { 0xA1, 0x01 });       // Collection (Application)
        _open++;
        _appCollectionEndPos = _bytes.Count;
        _collectionOpen = true;
        _currentPage = 0x01;
        return this;
    }

    /// <summary>Begin a Joystick application collection (Usage Page 0x01, Usage 0x04).</summary>
    public HidDescriptorBuilder Joystick()
    {
        ThrowIfStarterBuilt();
        _bytes.AddRange(new byte[] { 0x05, 0x01 });       // Usage Page (Generic Desktop)
        _bytes.AddRange(new byte[] { 0x09, 0x04 });       // Usage (Joystick)
        _bytes.AddRange(new byte[] { 0xA1, 0x01 });       // Collection (Application)
        _open++;
        _appCollectionEndPos = _bytes.Count;
        _collectionOpen = true;
        _currentPage = 0x01;
        return this;
    }

    private void ThrowIfStarterBuilt()
    {
        if (_starterCollections > 0)
            throw new InvalidOperationException(
                "Build a game controller collection in a HidDescriptorBuilder of its own, not after a keyboard or mouse collection.");
    }

    // ── Keyboards and mice (issue #67) ──────────────────────────────────

    private void BeginStarter(byte reportId)
    {
        if (_collectionOpen)
            throw new InvalidOperationException(
                "A keyboard or mouse collection cannot go inside the open Gamepad or Joystick collection. " +
                "Build it in a HidDescriptorBuilder of its own.");
        if (reportId == 0 && _starterCollections > 0 || _starterWithoutId && _starterCollections > 0)
            throw new InvalidOperationException(
                "A descriptor with more than one top-level collection needs a nonzero report ID on every one.");
        if (reportId != 0 && !_starterIds.Add(reportId))
            throw new ArgumentException($"Report ID {reportId} is already used.", nameof(reportId));
        _starterWithoutId |= reportId == 0;
        _starterCollections++;
    }

    private void EndStarter(int inputBits)
    {
        // The first collection's input report is the one a data-only
        // SubmitRawReport fills, so InputReportByteSize describes it.
        if (_starterCollections == 1 && _totalInputBits == 0) _totalInputBits = inputBits;
        _currentPage = 0xFFFF;
    }

    /// <summary>A complete mouse collection (Generic Desktop, Mouse), the
    /// layout Windows' mouhid reads: <paramref name="buttons"/> buttons, X
    /// and Y, then the wheel and the horizontal wheel (Consumer AC Pan)
    /// when asked for.
    ///
    /// <para>Relative X and Y are 16-bit, -32767 to 32767 counts per
    /// report, the range gaming mice use. Absolute X and Y run 0 to 32767
    /// across the screen, the convention VMulti and digitizer-backed
    /// pointers use. Raw Input's RAWMOUSE carries five buttons. Put more in
    /// a <see cref="VendorButtons"/> collection beside this one.</para>
    ///
    /// <para>One mouse is one collection. For several independent mice,
    /// create several controllers, each with its own identity key.</para></summary>
    public HidDescriptorBuilder Mouse(int buttons = 5, bool absolute = false,
                                     bool wheel = true, bool pan = true, byte reportId = 0)
    {
        if (buttons < 1 || buttons > 16)
            throw new ArgumentOutOfRangeException(nameof(buttons), "A mouse takes 1 to 16 buttons.");
        BeginStarter(reportId);
        var b = new List<byte> { 0x05, 0x01, 0x09, 0x02, 0xA1, 0x01 };   // Mouse, Application
        if (reportId != 0) b.AddRange(new byte[] { 0x85, reportId });
        b.AddRange(new byte[] { 0x09, 0x01, 0xA1, 0x00 });              // Pointer, Physical
        b.AddRange(new byte[] { 0x05, 0x09, 0x19, 0x01, 0x29, (byte)buttons,
                                0x15, 0x00, 0x25, 0x01, 0x95, (byte)buttons, 0x75, 0x01, 0x81, 0x02 });
        int bits = buttons;
        if (buttons % 8 != 0)
        {
            int pad = 8 - buttons % 8;
            b.AddRange(new byte[] { 0x95, 0x01, 0x75, (byte)pad, 0x81, 0x03 });
            bits += pad;
        }
        b.AddRange(new byte[] { 0x05, 0x01, 0x09, 0x30, 0x09, 0x31 });
        b.AddRange(absolute
            ? new byte[] { 0x15, 0x00, 0x26, 0xFF, 0x7F, 0x75, 0x10, 0x95, 0x02, 0x81, 0x02 }
            : new byte[] { 0x16, 0x01, 0x80, 0x26, 0xFF, 0x7F, 0x75, 0x10, 0x95, 0x02, 0x81, 0x06 });
        bits += 32;
        if (wheel)
        {
            b.AddRange(new byte[] { 0x09, 0x38, 0x15, 0x81, 0x25, 0x7F, 0x75, 0x08, 0x95, 0x01, 0x81, 0x06 });
            bits += 8;
        }
        if (pan)
        {
            b.AddRange(new byte[] { 0x05, 0x0C, 0x0A, 0x38, 0x02, 0x15, 0x81, 0x25, 0x7F,
                                    0x75, 0x08, 0x95, 0x01, 0x81, 0x06 });
            bits += 8;
        }
        b.AddRange(new byte[] { 0xC0, 0xC0 });
        _bytes.AddRange(b);
        EndStarter(bits);
        return this;
    }

    /// <summary>A complete keyboard collection (Generic Desktop, Keyboard)
    /// in the boot keyboard's layout (HID 1.11 Appendix B.1): a modifier
    /// byte, a reserved byte, then an array of <paramref name="keys"/> key
    /// usages, plus the Num Lock, Caps Lock, Scroll Lock, Compose and Kana
    /// LED output report when <paramref name="leds"/> is set.</summary>
    public HidDescriptorBuilder Keyboard(int keys = 6, bool leds = true, byte reportId = 0)
    {
        if (keys < 1 || keys > 32)
            throw new ArgumentOutOfRangeException(nameof(keys), "A keyboard report holds 1 to 32 keys.");
        BeginStarter(reportId);
        var b = new List<byte> { 0x05, 0x01, 0x09, 0x06, 0xA1, 0x01 };   // Keyboard, Application
        if (reportId != 0) b.AddRange(new byte[] { 0x85, reportId });
        b.AddRange(new byte[] { 0x05, 0x07, 0x19, 0xE0, 0x29, 0xE7, 0x15, 0x00, 0x25, 0x01,
                                0x75, 0x01, 0x95, 0x08, 0x81, 0x02 });      // modifiers
        b.AddRange(new byte[] { 0x95, 0x01, 0x75, 0x08, 0x81, 0x01 });      // reserved
        if (leds)
            b.AddRange(new byte[] { 0x05, 0x08, 0x19, 0x01, 0x29, 0x05, 0x95, 0x05, 0x75, 0x01, 0x91, 0x02,
                                    0x95, 0x01, 0x75, 0x03, 0x91, 0x01 });
        b.AddRange(new byte[] { 0x05, 0x07, 0x19, 0x00, 0x2A, 0xFF, 0x00, 0x15, 0x00, 0x26, 0xFF, 0x00,
                                0x95, (byte)keys, 0x75, 0x08, 0x81, 0x00 });  // key array
        b.Add(0xC0);
        _bytes.AddRange(b);
        EndStarter(16 + keys * 8);
        return this;
    }

    /// <summary>A complete keyboard collection that reports every key as a
    /// bit (n-key rollover): the eight modifiers, then usages 0x00 to 0xDF,
    /// 29 bytes in all, with the same LED report as <see cref="Keyboard"/>.</summary>
    public HidDescriptorBuilder KeyboardNkro(bool leds = true, byte reportId = 0)
    {
        BeginStarter(reportId);
        var b = new List<byte> { 0x05, 0x01, 0x09, 0x06, 0xA1, 0x01 };
        if (reportId != 0) b.AddRange(new byte[] { 0x85, reportId });
        b.AddRange(new byte[] { 0x05, 0x07, 0x19, 0xE0, 0x29, 0xE7, 0x15, 0x00, 0x25, 0x01,
                                0x75, 0x01, 0x95, 0x08, 0x81, 0x02 });
        if (leds)
            b.AddRange(new byte[] { 0x05, 0x08, 0x19, 0x01, 0x29, 0x05, 0x95, 0x05, 0x75, 0x01, 0x91, 0x02,
                                    0x95, 0x01, 0x75, 0x03, 0x91, 0x01 });
        b.AddRange(new byte[] { 0x05, 0x07, 0x19, 0x00, 0x29, 0xDF, 0x15, 0x00, 0x25, 0x01,
                                0x75, 0x01, 0x95, 0xE0, 0x81, 0x02 });
        b.Add(0xC0);
        _bytes.AddRange(b);
        EndStarter(8 + 224);
        return this;
    }

    /// <summary>A complete consumer-control collection (Consumer, Consumer
    /// Control): <paramref name="slots"/> 16-bit usages held at once, any of
    /// 0x000 to 0x3FF (volume, media, browser and launcher keys).</summary>
    public HidDescriptorBuilder ConsumerControl(int slots = 1, byte reportId = 0)
    {
        if (slots < 1 || slots > 8)
            throw new ArgumentOutOfRangeException(nameof(slots), "A consumer report holds 1 to 8 usages.");
        BeginStarter(reportId);
        var b = new List<byte> { 0x05, 0x0C, 0x09, 0x01, 0xA1, 0x01 };
        if (reportId != 0) b.AddRange(new byte[] { 0x85, reportId });
        b.AddRange(new byte[] { 0x15, 0x00, 0x26, 0xFF, 0x03, 0x19, 0x00, 0x2A, 0xFF, 0x03,
                                0x75, 0x10, 0x95, (byte)slots, 0x81, 0x00, 0xC0 });
        _bytes.AddRange(b);
        EndStarter(16 * slots);
        return this;
    }

    /// <summary>A collection of <paramref name="count"/> plain buttons on a
    /// vendor-defined page (0xFF00, usage 0x01). Windows gives it to no
    /// class driver, so Raw Input reads it as a generic HID device: the
    /// place for a mouse's buttons past the five RAWMOUSE carries.
    /// <see cref="HMController.SubmitMouse"/> numbers them on from the mouse
    /// collection's own.</summary>
    public HidDescriptorBuilder VendorButtons(int count, byte reportId)
    {
        if (count < 1 || count > 32)
            throw new ArgumentOutOfRangeException(nameof(count), "1 to 32 buttons.");
        if (reportId == 0)
            throw new ArgumentException("A second collection needs a report ID.", nameof(reportId));
        BeginStarter(reportId);
        var b = new List<byte> { 0x06, 0x00, 0xFF, 0x09, 0x01, 0xA1, 0x01, 0x85, reportId,
                                 0x05, 0x09, 0x19, 0x01, 0x29, (byte)count, 0x15, 0x00, 0x25, 0x01,
                                 0x75, 0x01, 0x95, (byte)count, 0x81, 0x02 };
        int bits = count;
        if (count % 8 != 0)
        {
            int pad = 8 - count % 8;
            b.AddRange(new byte[] { 0x95, 0x01, 0x75, (byte)pad, 0x81, 0x03 });
            bits += pad;
        }
        b.Add(0xC0);
        _bytes.AddRange(b);
        EndStarter(bits);
        return this;
    }

    // ── Touchscreens, touchpads and pens (2.4.0) ─────────────────────────

    // The answers the feature reports of a digitizer starter need: the most
    // contacts, a touchpad's certification, the configuration collection's
    // modes. HMProfileBuilder.FromDescriptorBuilder makes them the profile's
    // feature answers.
    private readonly List<(byte Id, byte[] Data, bool Notify)> _featureAnswers = new();

    /// <summary>The feature answers the digitizer starters' reports need,
    /// report ID first in each.</summary>
    internal IReadOnlyList<(byte Id, byte[] Data, bool Notify)> FeatureAnswers => _featureAnswers;

    private void ClaimIds(byte first, int count)
    {
        if (first == 0 || first + count - 1 > 0xFF)
            throw new ArgumentOutOfRangeException(nameof(first), $"A digitizer takes report IDs {first} to {first + count - 1}, each 1 to 255.");
        for (int i = 1; i < count; i++)
            if (!_starterIds.Add((byte)(first + i)))
                throw new ArgumentException($"Report ID {first + i} is already used.", nameof(first));
    }

    /// <summary>A complete touchscreen (Digitizer, Touch Screen) with the
    /// configuration collection whose Device Mode Windows writes when the
    /// device starts (Digitizer, Configuration).
    ///
    /// <para>Report <paramref name="reportId"/> carries
    /// <paramref name="contacts"/> fingers, each with Tip Switch, In Range,
    /// Confidence, an 8-bit Contact Identifier, and X, Y, Width and Height
    /// from 0 to 32767 across the screen, then a Scan Time in 100 µs units
    /// and the Contact Count. Feature report <paramref name="reportId"/> + 1
    /// answers the Contact Count Maximum, and + 2 holds Device Mode and
    /// Device Identifier. The finger is the one this release's touch tests
    /// ran on all three of its test machines, Windows taking each screen as
    /// a touchscreen.</para>
    ///
    /// <para>Ten contacts make a 104-byte report, which a driver of 2.4.0 or
    /// later carries (the wide frames section). <see cref="HMController.SubmitTouch"/>
    /// packs it.</para></summary>
    public HidDescriptorBuilder Touchscreen(int contacts = 10, byte reportId = 1)
    {
        if (contacts < 1 || contacts > 20)
            throw new ArgumentOutOfRangeException(nameof(contacts), "A touchscreen report carries 1 to 20 contacts.");
        if (reportId == 0) throw new ArgumentException("A touchscreen takes report IDs: reportId must be 1 or more.", nameof(reportId));
        BeginStarter(reportId);
        ClaimIds(reportId, 3);
        var b = new List<byte> { 0x05, 0x0D, 0x09, 0x04, 0xA1, 0x01, 0x85, reportId };   // Touch Screen, Application
        for (int i = 0; i < contacts; i++)
            b.AddRange(new byte[]
            {
                0x09, 0x22, 0xA1, 0x02,                                        // Finger, Logical
                0x09, 0x42, 0x15, 0x00, 0x25, 0x01, 0x75, 0x01, 0x95, 0x01, 0x81, 0x02,   // Tip Switch
                0x09, 0x32, 0x81, 0x02,                                        // In Range
                0x09, 0x47, 0x81, 0x02,                                        // Confidence
                0x95, 0x05, 0x81, 0x03,                                        // pad 5
                0x75, 0x08, 0x26, 0xFF, 0x00, 0x09, 0x51, 0x95, 0x01, 0x81, 0x02,       // Contact Identifier 0-255
                0x05, 0x01, 0x26, 0xFF, 0x7F, 0x75, 0x10, 0x55, 0x00, 0x65, 0x00, 0x35, 0x00, 0x46, 0x00, 0x00,
                0x09, 0x30, 0x81, 0x02, 0x09, 0x31, 0x81, 0x02,                // X, Y
                0x05, 0x0D, 0x09, 0x48, 0x81, 0x02, 0x09, 0x49, 0x81, 0x02,    // Width, Height
                0xC0,
            });
        b.AddRange(new byte[]
        {
            0x55, 0x0C, 0x66, 0x01, 0x10, 0x47, 0xFF, 0xFF, 0x00, 0x00, 0x27, 0xFF, 0xFF, 0x00, 0x00,
            0x75, 0x10, 0x95, 0x01, 0x09, 0x56, 0x81, 0x02,                    // Scan Time, 100 µs
            0x55, 0x00, 0x65, 0x00, 0x35, 0x00, 0x45, 0x00,
            0x09, 0x54, 0x15, 0x00, 0x25, (byte)contacts, 0x75, 0x08, 0x95, 0x01, 0x81, 0x02,   // Contact Count
            0x85, (byte)(reportId + 1), 0x09, 0x55, 0xB1, 0x02,                // Contact Count Maximum
            0xC0,
            0x09, 0x0E, 0xA1, 0x01, 0x85, (byte)(reportId + 2),                // Configuration, Application
            0x09, 0x23, 0xA1, 0x02, 0x09, 0x52, 0x09, 0x53, 0x15, 0x00, 0x25, 0x0A,
            0x75, 0x08, 0x95, 0x02, 0xB1, 0x02, 0xC0,                           // Device Mode, Device Identifier
            0xC0,
        });
        _bytes.AddRange(b);
        _featureAnswers.Add(((byte)(reportId + 1), new[] { (byte)(reportId + 1), (byte)contacts }, false));
        _featureAnswers.Add(((byte)(reportId + 2), new byte[] { (byte)(reportId + 2), 0, 0 }, true));
        EndStarter(contacts * 80 + 24);
        return this;
    }

    // Microsoft's default certification blob for a precision touchpad, as
    // the Windows Precision Touchpad pages give it and mac-precision-touchpad
    // carries it (AmtPtpDeviceUsbUm\include\Hid.h, DEFAULT_PTP_HQA_BLOB).
    private static readonly byte[] PtpBlob = Convert.FromHexString(
        "fc28fe8440cb9a870dbe573cb670098807972d2be33834b66cedb0f7e59cf6c22e841be8b45178431f284b7c2d53affc47701b596f7443c4f34718531aa2a171" +
        "c7950e315521d3b51ee90cbaecb889193eb3af75819d53b94157f46d3925297c87d9b498457da7269c653b856889d73bbdff1467f22bf02a4154f0fd2c667cf8" +
        "c08f331303f1d3c10b89d91b62cd51b780b8af3a10c18a5be88a56f08caafa35e942c4d855c338cc2b535c6952d5c87302387c73b641e7ff05d82b799ae23460" +
        "8fa3321f097862bc80e30fbd65200813c1e2ee532d867ea75ac5d37d98be31481ffbdaafa2a86a89d6bff2d3322a9ae4cf17b7b8f4e13308248bc443a5e524c2");

    /// <summary>A complete precision touchpad (Digitizer, Touch Pad) with its
    /// configuration collection, in the layout mac-precision-touchpad gives
    /// Windows (AmtPtpDeviceUsbUm\include\DeviceFamily\WellspringMt2.h and
    /// Hid.h).
    ///
    /// <para>Report <paramref name="reportId"/> carries
    /// <paramref name="contacts"/> fingers, each with Confidence, Tip Switch,
    /// an 8-bit Contact Identifier, and X and Y from 0 to 4095 over
    /// <paramref name="widthMm"/> by <paramref name="heightMm"/>
    /// millimeters, then Scan Time, Contact Count and Button 1, the click.
    /// Feature report + 1 answers the most contacts and the pad type, a click
    /// pad, + 2 Microsoft's default certification blob, + 3 the Input Mode
    /// Windows writes (3 once it takes the touchpad), and + 4 the button and
    /// surface switches.</para>
    ///
    /// <para>Windows' hybrid mode carries more contacts than one report
    /// holds: <see cref="HMController.SubmitTouch"/> sends them in as many
    /// reports as they take, the first with the whole count.</para></summary>
    public HidDescriptorBuilder Touchpad(int contacts = 5, int widthMm = 110, int heightMm = 70, byte reportId = 1)
    {
        if (contacts < 1 || contacts > 5)
            throw new ArgumentOutOfRangeException(nameof(contacts), "A precision touchpad report carries 1 to 5 contacts.");
        if (widthMm < 10 || widthMm > 300 || heightMm < 10 || heightMm > 300)
            throw new ArgumentOutOfRangeException(nameof(widthMm), "A touchpad is 10 to 300 millimeters each way.");
        if (reportId == 0) throw new ArgumentException("A touchpad takes report IDs: reportId must be 1 or more.", nameof(reportId));
        BeginStarter(reportId);
        ClaimIds(reportId, 5);
        // Physical extents in units of 0.01 cm, a tenth of a millimeter.
        ushort w = (ushort)(widthMm * 10), h = (ushort)(heightMm * 10);
        var b = new List<byte> { 0x05, 0x0D, 0x09, 0x05, 0xA1, 0x01, 0x85, reportId };   // Touch Pad, Application
        for (int i = 0; i < contacts; i++)
            b.AddRange(new byte[]
            {
                0x05, 0x0D, 0x09, 0x22, 0xA1, 0x02,                            // Finger, Logical
                0x15, 0x00, 0x25, 0x01, 0x09, 0x47, 0x09, 0x42, 0x95, 0x02, 0x75, 0x01, 0x81, 0x02,   // Confidence, Tip Switch
                0x95, 0x06, 0x81, 0x03,                                        // pad 6
                0x95, 0x01, 0x75, 0x08, 0x26, 0xFF, 0x00, 0x09, 0x51, 0x81, 0x02,       // Contact Identifier 0-255
                0x05, 0x01, 0x26, 0xFF, 0x0F, 0x75, 0x10, 0x55, 0x0E, 0x65, 0x11,       // 0-4095, 0.01 cm
                0x35, 0x00, 0x46, (byte)w, (byte)(w >> 8), 0x09, 0x30, 0x81, 0x02,     // X
                0x46, (byte)h, (byte)(h >> 8), 0x09, 0x31, 0x81, 0x02,                 // Y
                0x55, 0x00, 0x65, 0x00, 0x45, 0x00,
                0xC0,
            });
        b.AddRange(new byte[]
        {
            0x05, 0x0D, 0x55, 0x0C, 0x66, 0x01, 0x10, 0x47, 0xFF, 0xFF, 0x00, 0x00, 0x27, 0xFF, 0xFF, 0x00, 0x00,
            0x75, 0x10, 0x95, 0x01, 0x09, 0x56, 0x81, 0x02,                    // Scan Time, 100 µs
            0x55, 0x00, 0x65, 0x00, 0x35, 0x00, 0x45, 0x00,
            0x09, 0x54, 0x25, (byte)contacts, 0x75, 0x08, 0x81, 0x02,          // Contact Count, at most the contacts
            0x05, 0x09, 0x09, 0x01, 0x25, 0x01, 0x75, 0x01, 0x81, 0x02, 0x95, 0x07, 0x81, 0x03,   // Button 1, pad 7
            0x05, 0x0D, 0x85, (byte)(reportId + 1), 0x09, 0x55, 0x09, 0x59, 0x15, 0x00, 0x26, 0xFF, 0x00,
            0x75, 0x08, 0x95, 0x02, 0xB1, 0x02,                                // Contact Count Maximum, Pad Type
            0x06, 0x00, 0xFF, 0x85, (byte)(reportId + 2), 0x09, 0xC5, 0x15, 0x00, 0x26, 0xFF, 0x00,
            0x75, 0x08, 0x96, 0x00, 0x01, 0xB1, 0x02,                          // certification, 256 bytes
            0xC0,
            0x05, 0x0D, 0x09, 0x0E, 0xA1, 0x01, 0x85, (byte)(reportId + 3),    // Configuration, Application
            0x09, 0x22, 0xA1, 0x02, 0x09, 0x52, 0x15, 0x00, 0x25, 0x0A, 0x75, 0x08, 0x95, 0x01, 0xB1, 0x02, 0xC0,   // Input Mode
            0xA1, 0x00, 0x85, (byte)(reportId + 4), 0x09, 0x57, 0x09, 0x58, 0x75, 0x01, 0x95, 0x02, 0x25, 0x01, 0xB1, 0x02,
            0x95, 0x06, 0xB1, 0x03, 0xC0,                                      // Surface Switch, Button Switch
            0xC0,
        });
        _bytes.AddRange(b);
        _featureAnswers.Add(((byte)(reportId + 1), new byte[] { (byte)(reportId + 1), (byte)contacts, 0 }, false));
        var cert = new byte[1 + PtpBlob.Length];
        cert[0] = (byte)(reportId + 2);
        PtpBlob.CopyTo(cert, 1);
        _featureAnswers.Add(((byte)(reportId + 2), cert, false));
        _featureAnswers.Add(((byte)(reportId + 3), new byte[] { (byte)(reportId + 3), 0 }, true));
        _featureAnswers.Add(((byte)(reportId + 4), new byte[] { (byte)(reportId + 4), 0x03 }, true));
        EndStarter(contacts * 48 + 32);
        return this;
    }

    /// <summary>A complete pen (Digitizer, Pen) with one stylus, in the
    /// layout of Microsoft's sample pen descriptor: Tip Switch, Barrel
    /// Switch, Invert, Eraser and In Range, X from 0 to 21240 over 8.25
    /// inches and Y from 0 to 15980 over 6.188, Tip Pressure 0 to 255, and X
    /// and Y Tilt -127 to 127, 10 bytes with the report ID.
    /// <see cref="HMController.SubmitPen"/> packs it.</summary>
    public HidDescriptorBuilder Pen(byte reportId = 1)
    {
        if (reportId == 0) throw new ArgumentException("A pen takes a report ID: reportId must be 1 or more.", nameof(reportId));
        BeginStarter(reportId);
        _bytes.AddRange(new byte[]
        {
            0x05, 0x0D, 0x09, 0x02, 0xA1, 0x01, 0x85, reportId,               // Pen, Application
            0x09, 0x20, 0xA1, 0x00,                                            // Stylus, Physical
            0x09, 0x42, 0x09, 0x44, 0x09, 0x3C, 0x09, 0x45, 0x15, 0x00, 0x25, 0x01, 0x75, 0x01, 0x95, 0x04, 0x81, 0x02,
            0x95, 0x01, 0x81, 0x03, 0x09, 0x32, 0x81, 0x02, 0x95, 0x02, 0x81, 0x03,   // In Range
            0x05, 0x01, 0x09, 0x30, 0x75, 0x10, 0x95, 0x01, 0xA4, 0x55, 0x0D, 0x65, 0x13, 0x35, 0x00,
            0x46, 0x3A, 0x20, 0x26, 0xF8, 0x52, 0x81, 0x02,                    // X
            0x09, 0x31, 0x46, 0x2C, 0x18, 0x26, 0x6C, 0x3E, 0x81, 0x02, 0xB4,  // Y
            0x05, 0x0D, 0x09, 0x30, 0x26, 0xFF, 0x00, 0x81, 0x02,              // Tip Pressure
            0x75, 0x08, 0x09, 0x3D, 0x15, 0x81, 0x25, 0x7F, 0x81, 0x02,        // X Tilt
            0x09, 0x3E, 0x15, 0x81, 0x25, 0x7F, 0x81, 0x02,                    // Y Tilt
            0xC0, 0xC0,
        });
        EndStarter(72);
        return this;
    }

    private void PutInput(byte[] items)
    {
        _bytes.InsertRange(_pidFfbBlockAt ?? _bytes.Count, items);
        if (_pidFfbBlockAt != null) _pidFfbBlockEnd += items.Length;
        _pidFfbBlockAt += items.Length;
    }

    /// <summary>Add a paired-axis stick inside a Physical collection. The Usage
    /// pair is drawn from the four-slot pool [X/Y, Z/Rz, Rx/Ry, Slider/Dial] in
    /// priority order; each call claims the next free pair so repeated
    /// AddStick calls never emit duplicate Usage codes.</summary>
    /// <param name="name">"Left" biases the first call to X/Y (0x30/0x31).
    /// "Right" or any other name biases the first call to Z/Rz (0x32/0x35)
    /// the Logitech RumblePad / vJoy stick-2 convention preserved from v1.3.14
    /// (issue #27): pre-Xbox-360-era DirectInput games bind the right stick
    /// from DIJOYSTATE.lZ/lRz. Subsequent calls fall through the pool: stick 3
    /// → Rx/Ry, stick 4 → Slider/Dial. joy.cpl labels stick 4 as
    /// "Slider"/"Dial" (HUT 1.5 Section 4.3 Miscellaneous Controls), not
    /// "X Rotation 2"/etc: cosmetic mismatch with consumer-side "Stick 4 X/Y"
    /// UI labels; the wire bytes are addressable by HMAxis.Slider/Dial. After
    /// 4 sticks the pool throws: DirectInput's DIJOYSTATE2 has exactly 8
    /// position-aspect slots (lX..lRz + rglSlider[2]) and no axis Usage
    /// remains. Real Xbox 360 / DualSense profiles override the pool via
    /// their JSON layout + axisMap fields.</param>
    /// <param name="bits">Axis resolution: 8 for [0..255], 16 for [0..65535].</param>
    public HidDescriptorBuilder AddStick(string name, int bits = 16)
    {
        bool isLeft = name.Equals("Left", StringComparison.OrdinalIgnoreCase)
                   || name.Equals("L", StringComparison.OrdinalIgnoreCase);
        var pair = AllocateStickPair(isLeft);
        if (pair == null)
            throw new InvalidOperationException(
                "HidDescriptorBuilder.AddStick: all four paired-stick Usage slots " +
                "(X+Y, Z+Rz, Rx+Ry, Slider+Dial) are already claimed. Microsoft's " +
                "DIJOYSTATE2 has exactly 8 position-aspect axes; no additional " +
                "paired-stick allocation is possible. Use AddAxis(HMAxis.*) for " +
                "extra single-axis controls (rudders, throttles, brake/clutch pedals).");
        byte usage1 = pair.Value.u1, usage2 = pair.Value.u2;

        if (_currentPage != 0x01)
        {
            PutInput(new byte[] { 0x05, 0x01 });   // Usage Page (Generic Desktop)
            _currentPage = 0x01;
        }
        bool isXy = usage1 == 0x30;
        if (isXy && !_hasPidFfbBlock) _xyStick = (_bytes.Count, bits);
        PutInput(StickCollection(usage1, usage2, bits, itemPerAxis: isXy && _hasPidFfbBlock));

        _totalInputBits += bits * 2;
        return this;
    }

    /// <summary>One stick: a Physical collection with one Input item for both
    /// axes, or one for each. The report's bytes are the same either way.
    /// <c>HidReportBuilder.ResolveSemantics</c> takes Z and Rz, or Rx and Ry,
    /// for a stick when one item holds both and for triggers when each has its
    /// own, so only the X/Y stick may be split.</summary>
    private static byte[] StickCollection(byte usage1, byte usage2, int bits, bool itemPerAxis)
    {
        int logMax = (1 << bits) - 1;
        var b = new List<byte>(24) { 0xA1, 0x00 };          // Collection (Physical)
        if (!itemPerAxis)
            b.AddRange(new byte[] { 0x09, usage1, 0x09, usage2 });   // Usage (X or Z), Usage (Y or Rz)
        b.AddRange(new byte[] { 0x15, 0x00 });              // Logical Minimum (0)
        if (bits <= 8)
            b.AddRange(new byte[] { 0x26, (byte)(logMax & 0xFF), (byte)(logMax >> 8) });
        else
            b.AddRange(new byte[] { 0x27, (byte)(logMax & 0xFF), (byte)((logMax >> 8) & 0xFF),
                                          (byte)((logMax >> 16) & 0xFF), (byte)(logMax >> 24) });
        b.AddRange(new byte[] { 0x95, (byte)(itemPerAxis ? 1 : 2) });   // Report Count
        b.AddRange(new byte[] { 0x75, (byte)bits });        // Report Size (bits)
        if (itemPerAxis)
        {
            b.AddRange(new byte[] { 0x09, usage1, 0x81, 0x02 });     // Usage, Input (Data,Var,Abs)
            b.AddRange(new byte[] { 0x09, usage2 });
        }
        b.AddRange(new byte[] { 0x81, 0x02 });              // Input (Data,Var,Abs)
        // The two forms leave the same count for raw bytes behind the stick.
        if (itemPerAxis) b.AddRange(new byte[] { 0x95, 0x02 });  // Report Count (2)
        b.Add(0xC0);                                        // End Collection
        return b.ToArray();
    }

    /// <summary>Add a single-axis trigger. The Usage is drawn from the four-
    /// slot trigger pool [Rx, Ry, Slider, Dial] in priority order, cascading
    /// past any slots already claimed by AddStick. For the common 2-stick +
    /// 2-trigger gamepad layout this still yields the v1.3.14 Rx/Ry trigger
    /// pair; when 3 sticks already consumed Rx/Ry as a paired stick, triggers
    /// fall to Slider/Dial. After 4 sticks the trigger pool is empty and this
    /// throws: consumers should reduce stick count or combine triggers.</summary>
    /// <param name="name">"Left" biases the first call to Rx (0x33),
    /// "Right" to Ry (0x34): preserves v1.3.14's (LT=Rx, RT=Ry) layout for
    /// the 2-stick + 2-trigger common case. Beyond the Rx/Ry slots (when
    /// sticks 3+ consume them, or when both Rx/Ry are already trigger-
    /// claimed) the allocator cascades onto Slider then Dial regardless of
    /// name.</param>
    /// <param name="bits">Axis resolution: 8 for [0..255], 16 for [0..65535].
    /// Must be a multiple of 8 to keep the report byte-aligned. 10-bit or
    /// other non-aligned sizes would force a Const pad item that Chromium's
    /// RawInput parser surfaces as a phantom axis (see issue #6).</param>
    public HidDescriptorBuilder AddTrigger(string name, int bits = 8)
    {
        if (bits % 8 != 0)
            throw new ArgumentException(
                $"AddTrigger bits must be a multiple of 8 (got {bits}). " +
                "Non-aligned sizes introduce phantom axes in Chromium's Gamepad API.",
                nameof(bits));

        bool isLeft = name.Equals("Left", StringComparison.OrdinalIgnoreCase)
                   || name.Equals("L", StringComparison.OrdinalIgnoreCase);
        var allocated = AllocateTriggerSlot(isLeft);
        if (allocated == null)
            throw new InvalidOperationException(
                "HidDescriptorBuilder.AddTrigger: trigger pool [Rx, Ry, Slider, Dial] " +
                "is exhausted by prior AddStick/AddTrigger calls. Reduce stick count " +
                "or combine triggers into a single signed axis.");
        byte usage = allocated.Value;

        int logMax = (1 << bits) - 1;

        PutInput(new byte[] { 0x05, 0x01 });        // Usage Page (Generic Desktop)
        _currentPage = 0x01;
        PutInput(new byte[] { 0x09, usage });        // Usage (Rx or Ry)
        PutInput(new byte[] { 0x15, 0x00 });        // Logical Minimum (0)
        if (bits <= 8)
            PutInput(new byte[] { 0x26, (byte)(logMax & 0xFF), (byte)(logMax >> 8) });
        else
            PutInput(new byte[] { 0x27, (byte)(logMax & 0xFF), (byte)((logMax >> 8) & 0xFF),
                                                (byte)((logMax >> 16) & 0xFF), (byte)(logMax >> 24) });
        PutInput(new byte[] { 0x95, 0x01 });        // Report Count (1)
        PutInput(new byte[] { 0x75, (byte)bits });   // Report Size (bits)
        PutInput(new byte[] { 0x81, 0x02 });        // Input (Data,Var,Abs)

        _totalInputBits += bits;

        return this;
    }

    /// <summary>Add an analog axis identified by HID usage. Covers everything
    /// outside the standard sticks-and-triggers layout: throttle sliders,
    /// rudders, separate brake/throttle/clutch pedals, steering wheels,
    /// flight-stick rudder pedals, etc. The matching <see cref="HMAxis"/>
    /// becomes addressable via <see cref="HMGamepadState.Axes"/> at
    /// runtime.
    ///
    /// <para><c>bits</c> must be a multiple of 8 to keep the report byte-aligned
    /// (see <see cref="AddTrigger"/> for the same Chromium phantom-axis
    /// constraint). <c>logicalMin</c>/<c>logicalMax</c> default to
    /// [0..(2^bits)-1]: the typical convention for unidirectional axes.
    /// Pass an explicit signed range for centered axes (e.g. wheels:
    /// [-32768..32767] at 16 bits).</para></summary>
    public HidDescriptorBuilder AddAxis(HMAxis axis, int bits = 8,
                                        int? logicalMin = null,
                                        int? logicalMax = null)
    {
        if (axis == HMAxis.None)
            throw new ArgumentException("HMAxis.None is not a valid axis.", nameof(axis));
        if (bits % 8 != 0)
            throw new ArgumentException(
                $"AddAxis bits must be a multiple of 8 (got {bits}). " +
                "Non-aligned sizes introduce phantom axes in Chromium's Gamepad API.",
                nameof(bits));

        byte page  = (byte)((ushort)axis >> 8);
        byte usage = (byte)((ushort)axis & 0xFF);
        int min = logicalMin ?? 0;
        int max = logicalMax ?? (int)((1L << bits) - 1);

        PutInput(new byte[] { 0x05, page });        // Usage Page
        _currentPage = page;
        PutInput(new byte[] { 0x09, usage });       // Usage

        // Logical Minimum: pick the smallest item form that fits.
        if (min >= sbyte.MinValue && min <= sbyte.MaxValue)
            PutInput(new byte[] { 0x15, (byte)min });
        else if (min >= short.MinValue && min <= short.MaxValue)
            PutInput(new byte[] { 0x16, (byte)(min & 0xFF), (byte)((min >> 8) & 0xFF) });
        else
            PutInput(new byte[] { 0x17, (byte)min, (byte)(min >> 8),
                                                 (byte)(min >> 16), (byte)(min >> 24) });

        // Logical Maximum: same item-size selection rule.
        if (max >= 0 && max <= sbyte.MaxValue)
            PutInput(new byte[] { 0x25, (byte)max });
        else if (max >= 0 && max <= ushort.MaxValue)
            PutInput(new byte[] { 0x26, (byte)(max & 0xFF), (byte)((max >> 8) & 0xFF) });
        else
            PutInput(new byte[] { 0x27, (byte)max, (byte)(max >> 8),
                                                 (byte)(max >> 16), (byte)(max >> 24) });

        PutInput(new byte[] { 0x95, 0x01 });        // Report Count (1)
        PutInput(new byte[] { 0x75, (byte)bits });  // Report Size
        PutInput(new byte[] { 0x81, 0x02 });        // Input (Data,Var,Abs)

        _totalInputBits += bits;
        return this;
    }

    /// <summary>Add N buttons (Button Page, Usage 1..N, 1 bit each). The
    /// declared Report Count is rounded UP to the next multiple of 8 (with
    /// extra Usage Max bump so the round-up bits are "dummy" buttons the
    /// caller never sets). No Const pad item follows: Chromium's RawInput
    /// parser surfaces any trailing Const Input item as a phantom axis,
    /// even on the Vendor-Defined Usage Page. Absorbing the pad as
    /// additional buttons keeps the report byte-aligned without introducing
    /// a Const item. See issue #6: the round-up approach eliminates the
    /// "AXIS 9 = 1227133568" phantom seen in Chrome's Gamepad API.</summary>
    public HidDescriptorBuilder AddButtons(int count)
    {
        // Round the total bits after this block up to the next byte boundary
        // by declaring extra "dummy" buttons. User still wires `count` real
        // buttons; the extras stay zero.
        int bitsBefore = _totalInputBits;
        int declaredCount = count;
        int total = bitsBefore + count;
        int pad = (8 - (total % 8)) % 8;
        declaredCount += pad;

        PutInput(new byte[] { 0x05, 0x09 });        // Usage Page (Button)
        _currentPage = 0x09;
        PutInput(new byte[] { 0x19, 0x01 });        // Usage Minimum (1)
        PutInput(new byte[] { 0x29, (byte)declaredCount }); // Usage Maximum (declaredCount)
        PutInput(new byte[] { 0x15, 0x00 });        // Logical Minimum (0)
        PutInput(new byte[] { 0x25, 0x01 });        // Logical Maximum (1)
        PutInput(new byte[] { 0x95, (byte)declaredCount }); // Report Count
        PutInput(new byte[] { 0x75, 0x01 });        // Report Size (1)
        PutInput(new byte[] { 0x81, 0x02 });        // Input (Data,Var,Abs)

        _totalInputBits += declaredCount;

        return this;
    }

    /// <summary>Add a hat switch (D-pad / POV) with the given number of
    /// distinct positions. Default 8 (octants). Useful values:
    /// 8 (gamepad d-pad / standard 8-way), 16 (HOTAS 22.5° hats), 360 or
    /// higher (pro flight-stick continuous hats). Uses Report Size 8 for
    /// byte-aligned wire format when positions ≤ 256; auto-extends to
    /// Report Size 16 for higher resolutions. Declares LogicalMin=0,
    /// LogicalMax=positions-1 (the HID standard convention), so values
    /// 0..positions-1 encode the positions and any value outside that
    /// range (via the Null-state flag) is null. No following Const pad
    /// item: see AddButtons docs for rationale.
    ///
    /// <para>v1.3.4: added <paramref name="positions"/> parameter.
    /// Pre-v1.3.4 this declared LogicalMax=8 for an 8-position hat
    /// (one too many: wasted one wire value); v1.3.4 corrects to
    /// LogicalMax=7 to match Xbox 360 / standard HID convention. The
    /// on-wire byte values for the eight HMHat directions are
    /// unchanged (encoder writes 0..7 either way), but consumers that
    /// inspect the descriptor's LogicalMax will see 7 instead of 8.</para>
    /// </summary>
    public HidDescriptorBuilder AddHat(int positions = 8)
    {
        if (positions < 4)
            throw new ArgumentOutOfRangeException(nameof(positions),
                "Hat must declare at least 4 positions.");

        // Wire size: 8-bit accommodates up to 256 positions; beyond that
        // we extend to 16-bit. The encoder's WriteBits handles both.
        bool wide = positions > 256;
        byte reportSize = wide ? (byte)16 : (byte)8;
        int logicalMax = positions - 1;
        // Physical Max in degrees, the conventional formula:
        // (positions-1) * 360 / positions. 8 → 315, 16 → 337, 360 → 359.
        int physicalMax = (positions - 1) * 360 / positions;

        PutInput(new byte[] { 0x05, 0x01 });        // Usage Page (Generic Desktop)
        _currentPage = 0x01;
        PutInput(new byte[] { 0x09, 0x39 });        // Usage (Hat switch)
        PutInput(new byte[] { 0x15, 0x00 });        // Logical Minimum (0)
        if (logicalMax <= 0x7F)
        {
            PutInput(new byte[] { 0x25, (byte)logicalMax });         // Logical Maximum (1-byte)
        }
        else
        {
            PutInput(new byte[] { 0x26, (byte)(logicalMax & 0xFF),
                                                (byte)((logicalMax >> 8) & 0xFF) }); // Logical Maximum (2-byte)
        }
        PutInput(new byte[] { 0x35, 0x00 });        // Physical Minimum (0)
        PutInput(new byte[] { 0x46, (byte)(physicalMax & 0xFF),
                                            (byte)((physicalMax >> 8) & 0xFF) }); // Physical Maximum
        PutInput(new byte[] { 0x66, 0x14, 0x00 });  // Unit (Degrees)
        PutInput(new byte[] { 0x75, reportSize });  // Report Size
        PutInput(new byte[] { 0x95, 0x01 });        // Report Count (1)
        PutInput(new byte[] { 0x81, 0x42 });        // Input (Data,Var,Abs,Null)

        _totalInputBits += reportSize;

        // Reset physical max and unit so they don't bleed into subsequent items.
        PutInput(new byte[] { 0x45, 0x00 });        // Physical Maximum (0)
        PutInput(new byte[] { 0x65, 0x00 });        // Unit (None)

        return this;
    }

    /// <summary>Add raw descriptor bytes. For advanced use: appends arbitrary
    /// HID descriptor items without validation.
    ///
    /// <para>Behind <see cref="AddPidFfbBlock"/>'s bytes an item would be in
    /// the block's last report, 0x11. So bytes added after the block stand in
    /// front of it, as a control does. Bytes that have a Report ID item, or
    /// that end the controller's collection, follow the block, and the
    /// controls that later calls add are then in the report whose ID the
    /// bytes leave in effect. They find the block's last sizes and ranges in
    /// effect, so they state their own.</para></summary>
    public HidDescriptorBuilder AddRaw(byte[] bytes)
    {
        if (_pidFfbBlockAt == null || GoInFrontOfBlock(bytes))
        {
            PutInput(bytes);
            Follow(bytes, ref _currentPage, ref _reportId, ref _open);
            return this;
        }
        _bytes.AddRange(bytes);
        int pushed = _pushed.Count, open = _open + _openBehindBlock;
        int lowest = Follow(bytes, ref _pageBehindBlock, ref _idBehindBlock, ref open);
        _openBehindBlock = open - _open;
        _pushedBehindBlock += _pushed.Count - pushed;
        if (lowest < 1 || _idBehindBlock != PidCreateNewEffectId)
        {
            _pidFfbBlockAt = null;
            (_currentPage, _reportId, _open) = (_pageBehindBlock, _idBehindBlock, open);
        }
        return this;
    }

    /// <summary>Whether raw bytes added after the block stand in front of it:
    /// they begin no report of their own, they leave the application
    /// collection open, and no earlier ones behind the block wait for their
    /// end.</summary>
    private bool GoInFrontOfBlock(byte[] bytes)
    {
        if (_openBehindBlock != 0 || _pushedBehindBlock != 0) return false;
        int open = _open;
        foreach (var (prefix, _, size, _) in Items(bytes))
        {
            if (prefix == 0x84 && size > 0) return false;
            if (prefix == 0xA0) open++;
            if (prefix == 0xC0 && --open < 1) return false;
        }
        return true;
    }

    /// <summary>Follow the Usage Page, Report ID, Push, Pop and collection
    /// items in bytes this builder did not write itself. Returns the lowest
    /// number of open collections among them.</summary>
    private int Follow(byte[] bytes, ref ushort page, ref byte reportId, ref int open)
    {
        int lowest = open;
        foreach (var (prefix, data, size, _) in Items(bytes))
        {
            if (prefix == 0x04 && size > 0) page = (ushort)data;
            else if (prefix == 0x84 && size > 0) reportId = (byte)data;
            else if (prefix == 0xA4) _pushed.Push((page, reportId));
            else if (prefix == 0xB4 && _pushed.Count > 0) (page, reportId) = _pushed.Pop();
            else if (prefix == 0xA0) open++;
            else if (prefix == 0xC0) lowest = Math.Min(lowest, --open);
        }
        return lowest;
    }

    /// <summary>The short items in descriptor bytes: the prefix without the
    /// size in its low two bits, the data, its size, and where the item ends.
    /// A long item is passed over.</summary>
    private static IEnumerable<(int Prefix, uint Data, int Size, int End)> Items(IReadOnlyList<byte> bytes)
    {
        for (int i = 0; i < bytes.Count;)
        {
            byte head = bytes[i++];
            if (head == 0xFE)
            {
                if (i >= bytes.Count) yield break;
                i += 2 + bytes[i];
                continue;
            }
            int size = (head & 0x03) == 3 ? 4 : head & 0x03;
            if (i + size > bytes.Count) yield break;
            uint data = 0;
            for (int k = 0; k < size; k++) data |= (uint)bytes[i + k] << (8 * k);
            i += size;
            yield return (head & 0xFC, data, size, i);
        }
    }

    /// <summary>Append the HID PID 1.0 force-feedback report block to the
    /// descriptor. Emits the full Output-report set DirectInput
    /// drives: Set Effect (0x11), Set Envelope
    /// (0x12), Set Condition (0x13), Set Periodic (0x14), Set Constant
    /// Force (0x15), Set Ramp Force (0x16), Custom Force Data (0x17),
    /// Download Force Sample (0x18), Effect Operation (0x1A), Block Free
    /// (0x1B), Device Control (0x1C), Device Gain (0x1D), Set Custom
    /// Force (0x1E): plus three Feature reports, Create New Effect
    /// (0x11), Block Load (0x12) and PID Pool (0x13), and one Input report,
    /// PID State (0x14).
    ///
    /// <para><b>The controller numbers the effects.</b> For each effect a
    /// game makes, DirectInput sends Create New Effect, reads the effect's
    /// number from Block Load, and writes that number into every report of
    /// the effect from then on. A game that changes two springs at once says
    /// which is which. HIDMaestro hands out the numbers 1 to 40 and takes one
    /// back at Block Free, and all of them at Device Control's Device Reset.
    /// Your program reads the number from the first byte of each effect
    /// report. When every number is taken, the game's CreateEffect returns
    /// DIERR_DEVICEFULL. Through 2.4.4 the block declared neither Block Load
    /// nor PID Pool, and the reports 0x12 to 0x16 carried number 0.</para>
    ///
    /// <para><b>The pool.</b> A controller with this block has a pool of 40
    /// effects from the moment it exists.
    /// <see cref="HMController.PublishPidPool"/> replaces it with your
    /// device's own numbers.</para>
    ///
    /// <para><b>The end of an effect.</b> A game learns that an effect is
    /// over from the PID State report, which the controller sends at each
    /// <see cref="HMController.PublishPidState"/>. Call it when an effect
    /// starts, when it is stopped and when its time has run out. The report
    /// has ID 0x14, or the first free one from 0x1F up where an input report
    /// of your own has 0x14.</para>
    ///
    /// <para><b>The place of the call among the controls does not
    /// matter.</b> The block stands behind every control that this builder
    /// adds, before the call or after it, and the descriptor is the same byte
    /// for byte. A second call changes nothing. Through 2.4.4 a control added
    /// after the block took the block's report ID, and with other controls in
    /// front of the block it never moved. Bytes from <see cref="AddRaw"/>
    /// stand in front of the block too, unless they begin a report of their
    /// own after it. Where they have a Block Load or PID Pool report, or
    /// another feature report 0x12 or 0x13, the block leaves its own out, and
    /// PID State with them.</para>
    ///
    /// <para><b>A descriptor from an earlier release.</b> One that a program
    /// saved with 2.4.4 or older, or read with
    /// <see cref="HMDeviceExtractor"/> from a controller of such a release,
    /// lacks Block Load, PID Pool and PID State. A profile gets them, and an
    /// Input item each for X and Y, when it is loaded or built. The bytes of
    /// the reports it had stay as they were.</para>
    ///
    /// <para><b>Report ID prefix on input is required and auto-injected.</b>
    /// HID validation rejects a descriptor that mixes untagged input
    /// items with the FFB block's tagged Output reports (0x11, 0x14,
    /// 0x15, ...). Where the collection's first report has no Report ID,
    /// this method inserts <c>85 01</c> (Report ID 0x01, or the first free
    /// one when raw bytes have 0x01) immediately after the Application
    /// Collection open so all preceding input items pick up the tag. Another
    /// application collection that raw bytes begin in front of the block gets
    /// the next free ID the same way, since two collections cannot share a
    /// report. The
    /// total wire input report size is then <c>InputReportByteSize + 1</c>;
    /// <see cref="HMProfileBuilder.FromDescriptorBuilder"/> derives
    /// this automatically.</para>
    ///
    /// <para><b>X is the first axis.</b> With the block, the stick on X and Y
    /// has an Input item for each axis. DirectInput lists the axes of one item
    /// from the last to the first, and a program that steers with the first
    /// axis that takes a force (SDL's <c>SDL_HAPTIC_STEERING_AXIS</c>) would
    /// push Y, which turns no wheel. The report's bytes are the same.</para>
    /// </summary>
    public HidDescriptorBuilder AddPidFfbBlock()
    {
        if (_hasPidFfbBlock) return this;
        if (_bytes.Count == 0)
            throw new InvalidOperationException(
                "The force feedback block goes inside a game controller's collection. Call Gamepad() or Joystick() first.");
        if (_xyStick is { } xy)
        {
            _bytes.RemoveRange(xy.At, StickCollection(0x30, 0x31, xy.Bits, itemPerAxis: false).Length);
            _bytes.InsertRange(xy.At, StickCollection(0x30, 0x31, xy.Bits, itemPerAxis: true));
        }

        // Auto-inject a Report ID prefix, 0x01, on input items that have
        // none. The FFB block's tagged Output reports (0x11, 0x14, 0x15,
        // ...) require input items to also be tagged or HID validation
        // rejects the mix. Position: immediately after the Application
        // Collection open, so every prior input item inherits the tag. If
        // the caller already emitted a Report ID for them via AddRaw or by
        // manually composing items, we leave it alone.
        NumberFirstReports();

        _hasPidFfbBlock = true;
        _pidFfbBlockAt = _bytes.Count;
        _bytes.AddRange(MinimumViablePidFfbBlock);
        _pidFfbBlockEnd = _bytes.Count;
        // What Create New Effect, the last collection in front of the
        // block's Push and behind its Pop, leaves in effect.
        _pageBehindBlock = 0x01;
        _idBehindBlock = PidCreateNewEffectId;
        return this;
    }

    /// <summary>Give each application collection whose first report lacks an
    /// ID the first that no report has, right behind the item that opens it.
    /// A report has one when a Report ID item stands in front of the first
    /// Input, Output or Feature item in the collection, or right in front of
    /// the collection. Windows wants one in an empty collection too, and an ID
    /// that another collection states is that one's. The collection Gamepad
    /// or Joystick began last comes first.</summary>
    private void NumberFirstReports()
    {
        var taken = new bool[256];
        foreach (var r in HidReportMap.Parse(MinimumViablePidFfbBlock).Reports) taken[r.ReportId] = true;
        var lacking = new List<int>();
        // Whether an ID is in effect that no other collection has.
        bool free = false;
        int open = 0;
        // Where the application collection's items begin, null once its first
        // report is known.
        int? undecided = null;
        foreach (var (prefix, data, size, end) in Items(_bytes))
        {
            if (prefix == 0xA0) { if (open++ == 0) undecided = end; }
            else if (prefix == 0xC0)
            {
                if (--open != 0) continue;
                if (undecided is int empty && !free) lacking.Add(empty);
                (free, undecided) = (false, null);
            }
            else if (prefix == 0x84 && size > 0)
            {
                taken[(byte)data] = true;
                (free, undecided) = (data != 0, null);
            }
            // Input, Output, Feature.
            else if (prefix is 0x80 or 0x90 or 0xB0)
            {
                if (undecided is int at && !free) lacking.Add(at);
                (free, undecided) = (false, null);
            }
        }
        if (undecided is int last && !free) lacking.Add(last);

        var ids = new SortedList<int, byte>();
        foreach (int at in lacking.OrderBy(a => a != _appCollectionEndPos))
        {
            int id = Array.IndexOf(taken, false, 1);
            if (id < 0) break;
            taken[id] = true;
            ids.Add(at, (byte)id);
        }
        foreach (var (at, id) in ids.Reverse())
            _bytes.InsertRange(at, new byte[] { 0x85, id });
    }

    /// <summary>True if the descriptor (as built so far) contains at least
    /// one HID Report ID Global item (<c>0x85 NN</c>). Used by
    /// <see cref="HMProfileBuilder.FromDescriptorBuilder"/> to decide
    /// whether the wire input report size needs the +1 byte for the
    /// Report ID prefix.</summary>
    public bool DescriptorContainsReportId()
    {
        int i = 0;
        int n = _bytes.Count;
        while (i < n)
        {
            byte head = _bytes[i++];
            if (head == 0xFE)
            {
                // Long item: 0xFE bDataSize bLongItemTag <data>
                if (i + 1 >= n) break;
                int longSize = _bytes[i];
                i += 2 + longSize;
                continue;
            }
            int bSize = head & 0x03;
            int dataLen = bSize == 3 ? 4 : bSize;
            // Report ID = type Global (01), tag 1000 -> bits [7:2] = 0b100001
            // (head & 0xFC) == 0x84. bSize must be >= 1 (one byte of data).
            if ((head & 0xFC) == 0x84 && bSize >= 1) return true;
            i += dataLen;
        }
        return false;
    }

    /// <summary>The exact descriptor bytes <see cref="AddPidFfbBlock"/>
    /// appends. Exposed for probe and test code that needs to verify
    /// the canonical block byte-for-byte; consumers should call the
    /// fluent <see cref="AddPidFfbBlock"/> method instead.</summary>
    public static byte[] MinimumViablePidFfbBlock { get; } = BuildMinimumViablePidFfbBlock();

    private static byte[] BuildMinimumViablePidFfbBlock()
    {
        var d = new List<byte>(640);
        d.AddRange(new byte[] { 0x05, 0x0F });                 // Usage Page Physical Interface

        // Set Effect Report (Output, ID 0x11)
        d.AddRange(new byte[] { 0x09, 0x21, 0xA1, 0x02, 0x85, 0x11 });
        d.AddRange(new byte[] { 0x09, 0x22, 0x15, 0x01, 0x25, 0x28, 0x35, 0x01, 0x45, 0x28 });
        d.AddRange(new byte[] { 0x75, 0x08, 0x95, 0x01, 0x91, 0x02 });
        d.AddRange(new byte[] { 0x09, 0x25, 0xA1, 0x02 });
        d.AddRange(new byte[] {
            0x09, 0x26, 0x09, 0x27, 0x09, 0x30, 0x09, 0x31, 0x09, 0x32,
            0x09, 0x33, 0x09, 0x34, 0x09, 0x40, 0x09, 0x41, 0x09, 0x42,
            0x09, 0x43, 0x09, 0x29
        });
        d.AddRange(new byte[] { 0x25, 0x0C, 0x15, 0x01, 0x35, 0x01, 0x45, 0x0C });
        d.AddRange(new byte[] { 0x75, 0x08, 0x95, 0x01, 0x91, 0x00 });
        d.Add(0xC0);
        d.AddRange(new byte[] { 0x09, 0x50, 0x09, 0x54, 0x09, 0x51, 0x09, 0xA7 });
        d.AddRange(new byte[] { 0x15, 0x00, 0x26, 0xFF, 0x7F, 0x35, 0x00, 0x46, 0xFF, 0x7F });
        d.AddRange(new byte[] { 0x66, 0x03, 0x10, 0x55, 0xFD });
        d.AddRange(new byte[] { 0x75, 0x10, 0x95, 0x04, 0x91, 0x02 });
        d.AddRange(new byte[] { 0x55, 0x00, 0x66, 0x00, 0x00 });
        d.AddRange(new byte[] { 0x09, 0x52 });
        d.AddRange(new byte[] { 0x15, 0x00, 0x26, 0xFF, 0x00, 0x35, 0x00, 0x46, 0x10, 0x27 });
        d.AddRange(new byte[] { 0x75, 0x08, 0x95, 0x01, 0x91, 0x02 });
        d.AddRange(new byte[] { 0x09, 0x53 });
        d.AddRange(new byte[] { 0x15, 0x01, 0x25, 0x08, 0x35, 0x01, 0x45, 0x08 });
        d.AddRange(new byte[] { 0x75, 0x08, 0x95, 0x01, 0x91, 0x02 });
        d.AddRange(new byte[] { 0x09, 0x55, 0xA1, 0x02 });
        d.AddRange(new byte[] { 0x05, 0x01 });
        d.AddRange(new byte[] { 0x09, 0x30, 0x09, 0x31 });
        d.AddRange(new byte[] { 0x15, 0x00, 0x25, 0x01 });
        d.AddRange(new byte[] { 0x75, 0x01, 0x95, 0x02, 0x91, 0x02 });
        d.Add(0xC0);
        d.AddRange(new byte[] { 0x05, 0x0F });
        d.AddRange(new byte[] { 0x09, 0x56, 0x95, 0x01, 0x91, 0x02 });
        d.AddRange(new byte[] { 0x95, 0x05, 0x91, 0x03 });
        d.AddRange(new byte[] { 0x09, 0x57, 0xA1, 0x02 });
        d.AddRange(new byte[] { 0x0B, 0x01, 0x00, 0x0A, 0x00 });
        d.AddRange(new byte[] { 0x0B, 0x02, 0x00, 0x0A, 0x00 });
        d.AddRange(new byte[] { 0x66, 0x14, 0x00, 0x55, 0xFE });
        d.AddRange(new byte[] { 0x15, 0x00, 0x27, 0xFF, 0x7F, 0x00, 0x00 });
        d.AddRange(new byte[] { 0x35, 0x00, 0x47, 0xA0, 0x8C, 0x00, 0x00 });
        d.AddRange(new byte[] { 0x66, 0x00, 0x00 });
        d.AddRange(new byte[] { 0x75, 0x10, 0x95, 0x02, 0x91, 0x02 });
        d.AddRange(new byte[] { 0x55, 0x00, 0x66, 0x00, 0x00 });
        d.Add(0xC0);
        d.AddRange(new byte[] { 0x05, 0x0F, 0x09, 0x58, 0xA1, 0x02 });
        d.AddRange(new byte[] { 0x0B, 0x01, 0x00, 0x0A, 0x00 });
        d.AddRange(new byte[] { 0x0B, 0x02, 0x00, 0x0A, 0x00 });
        d.AddRange(new byte[] { 0x26, 0xFD, 0x7F, 0x75, 0x10, 0x95, 0x02, 0x91, 0x02 });
        d.Add(0xC0);
        d.Add(0xC0);

        // Set Envelope (Output, ID 0x12)
        d.AddRange(new byte[] { 0x09, 0x5A, 0xA1, 0x02, 0x85, 0x12 });
        d.AddRange(new byte[] { 0x09, 0x22, 0x15, 0x01, 0x25, 0x28, 0x35, 0x01, 0x45, 0x28 });
        d.AddRange(new byte[] { 0x75, 0x08, 0x95, 0x01, 0x91, 0x02 });
        d.AddRange(new byte[] { 0x09, 0x5B, 0x09, 0x5D });
        d.AddRange(new byte[] { 0x16, 0x00, 0x00, 0x26, 0x10, 0x27, 0x36, 0x00, 0x00, 0x46, 0x10, 0x27 });
        d.AddRange(new byte[] { 0x75, 0x10, 0x95, 0x02, 0x91, 0x02 });
        d.AddRange(new byte[] { 0x09, 0x5C, 0x09, 0x5E });
        d.AddRange(new byte[] { 0x66, 0x03, 0x10, 0x55, 0xFD });
        d.AddRange(new byte[] { 0x27, 0xFF, 0x7F, 0x00, 0x00, 0x47, 0xFF, 0x7F, 0x00, 0x00 });
        d.AddRange(new byte[] { 0x75, 0x20, 0x91, 0x02 });
        d.AddRange(new byte[] { 0x45, 0x00, 0x66, 0x00, 0x00, 0x55, 0x00 });
        d.Add(0xC0);

        // Set Condition (Output, ID 0x13)
        d.AddRange(new byte[] { 0x09, 0x5F, 0xA1, 0x02, 0x85, 0x13 });
        d.AddRange(new byte[] { 0x09, 0x22, 0x15, 0x01, 0x25, 0x28, 0x35, 0x01, 0x45, 0x28 });
        d.AddRange(new byte[] { 0x75, 0x08, 0x95, 0x01, 0x91, 0x02 });
        d.AddRange(new byte[] { 0x09, 0x23, 0x15, 0x00, 0x25, 0x03, 0x35, 0x00, 0x45, 0x03 });
        d.AddRange(new byte[] { 0x75, 0x04, 0x95, 0x01, 0x91, 0x02 });
        d.AddRange(new byte[] { 0x09, 0x58, 0xA1, 0x02 });
        d.AddRange(new byte[] { 0x0B, 0x01, 0x00, 0x0A, 0x00, 0x0B, 0x02, 0x00, 0x0A, 0x00 });
        d.AddRange(new byte[] { 0x75, 0x02, 0x95, 0x02, 0x91, 0x02 });
        d.Add(0xC0);
        d.AddRange(new byte[] { 0x16, 0xF0, 0xD8, 0x26, 0x10, 0x27, 0x36, 0xF0, 0xD8, 0x46, 0x10, 0x27 });
        d.AddRange(new byte[] { 0x09, 0x60, 0x75, 0x10, 0x95, 0x01, 0x91, 0x02 });
        d.AddRange(new byte[] { 0x36, 0xF0, 0xD8, 0x46, 0x10, 0x27 });
        d.AddRange(new byte[] { 0x09, 0x61, 0x09, 0x62, 0x95, 0x02, 0x91, 0x02 });
        d.AddRange(new byte[] { 0x16, 0x00, 0x00, 0x26, 0x10, 0x27, 0x36, 0x00, 0x00, 0x46, 0x10, 0x27 });
        d.AddRange(new byte[] { 0x09, 0x63, 0x09, 0x64, 0x75, 0x10, 0x95, 0x02, 0x91, 0x02 });
        d.AddRange(new byte[] { 0x09, 0x65 });
        d.AddRange(new byte[] { 0x16, 0x00, 0x00, 0x26, 0x10, 0x27, 0x36, 0x00, 0x00, 0x46, 0x10, 0x27 });
        d.AddRange(new byte[] { 0x95, 0x01, 0x91, 0x02 });
        d.Add(0xC0);

        // Set Periodic (Output, ID 0x14)
        d.AddRange(new byte[] { 0x09, 0x6E, 0xA1, 0x02, 0x85, 0x14 });
        d.AddRange(new byte[] { 0x09, 0x22, 0x15, 0x01, 0x25, 0x28, 0x35, 0x01, 0x45, 0x28 });
        d.AddRange(new byte[] { 0x75, 0x08, 0x95, 0x01, 0x91, 0x02 });
        d.AddRange(new byte[] { 0x09, 0x70, 0x16, 0x00, 0x00, 0x26, 0x10, 0x27, 0x36, 0x00, 0x00, 0x46, 0x10, 0x27 });
        d.AddRange(new byte[] { 0x75, 0x10, 0x95, 0x01, 0x91, 0x02 });
        d.AddRange(new byte[] { 0x09, 0x6F, 0x16, 0xF0, 0xD8, 0x26, 0x10, 0x27, 0x36, 0xF0, 0xD8, 0x46, 0x10, 0x27 });
        d.AddRange(new byte[] { 0x95, 0x01, 0x75, 0x10, 0x91, 0x02 });
        d.AddRange(new byte[] { 0x09, 0x71, 0x66, 0x14, 0x00, 0x55, 0xFE });
        d.AddRange(new byte[] { 0x15, 0x00, 0x27, 0x9F, 0x8C, 0x00, 0x00, 0x35, 0x00, 0x47, 0x9F, 0x8C, 0x00, 0x00 });
        d.AddRange(new byte[] { 0x75, 0x10, 0x95, 0x01, 0x91, 0x02 });
        d.AddRange(new byte[] { 0x09, 0x72, 0x15, 0x00, 0x27, 0xFF, 0x7F, 0x00, 0x00 });
        d.AddRange(new byte[] { 0x35, 0x00, 0x47, 0xFF, 0x7F, 0x00, 0x00 });
        d.AddRange(new byte[] { 0x66, 0x03, 0x10, 0x55, 0xFD });
        d.AddRange(new byte[] { 0x75, 0x20, 0x95, 0x01, 0x91, 0x02 });
        d.AddRange(new byte[] { 0x66, 0x00, 0x00, 0x55, 0x00 });
        d.Add(0xC0);

        // Set Constant Force (Output, ID 0x15)
        d.AddRange(new byte[] { 0x09, 0x73, 0xA1, 0x02, 0x85, 0x15 });
        d.AddRange(new byte[] { 0x09, 0x22, 0x15, 0x01, 0x25, 0x28, 0x35, 0x01, 0x45, 0x28 });
        d.AddRange(new byte[] { 0x75, 0x08, 0x95, 0x01, 0x91, 0x02 });
        d.AddRange(new byte[] { 0x09, 0x70 });
        d.AddRange(new byte[] { 0x16, 0xF0, 0xD8, 0x26, 0x10, 0x27, 0x36, 0xF0, 0xD8, 0x46, 0x10, 0x27 });
        d.AddRange(new byte[] { 0x75, 0x10, 0x95, 0x01, 0x91, 0x02 });
        d.Add(0xC0);

        // Set Ramp Force (Output, ID 0x16)
        d.AddRange(new byte[] { 0x09, 0x74, 0xA1, 0x02, 0x85, 0x16 });
        d.AddRange(new byte[] { 0x09, 0x22, 0x15, 0x01, 0x25, 0x28, 0x35, 0x01, 0x45, 0x28 });
        d.AddRange(new byte[] { 0x75, 0x08, 0x95, 0x01, 0x91, 0x02 });
        d.AddRange(new byte[] { 0x09, 0x75, 0x09, 0x76 });
        d.AddRange(new byte[] { 0x16, 0xF0, 0xD8, 0x26, 0x10, 0x27, 0x36, 0xF0, 0xD8, 0x46, 0x10, 0x27 });
        d.AddRange(new byte[] { 0x75, 0x10, 0x95, 0x02, 0x91, 0x02 });
        d.Add(0xC0);

        // Custom Force Data (Output, ID 0x17)
        d.AddRange(new byte[] { 0x09, 0x68, 0xA1, 0x02, 0x85, 0x17 });
        d.AddRange(new byte[] { 0x09, 0x22, 0x15, 0x01, 0x25, 0x28, 0x35, 0x01, 0x45, 0x28 });
        d.AddRange(new byte[] { 0x75, 0x08, 0x95, 0x01, 0x91, 0x02 });
        d.AddRange(new byte[] { 0x09, 0x6C, 0x15, 0x00, 0x26, 0x10, 0x27, 0x35, 0x00, 0x46, 0x10, 0x27 });
        d.AddRange(new byte[] { 0x75, 0x10, 0x95, 0x01, 0x91, 0x02 });
        d.AddRange(new byte[] { 0x09, 0x69, 0x15, 0x81, 0x25, 0x7F, 0x35, 0x00, 0x46, 0xFF, 0x00 });
        d.AddRange(new byte[] { 0x75, 0x08, 0x95, 0x0C, 0x92, 0x02, 0x01 });
        d.Add(0xC0);

        // Download Force Sample (Output, ID 0x18)
        d.AddRange(new byte[] { 0x09, 0x66, 0xA1, 0x02, 0x85, 0x18 });
        d.AddRange(new byte[] { 0x05, 0x01, 0x09, 0x30, 0x09, 0x31 });
        d.AddRange(new byte[] { 0x15, 0x81, 0x25, 0x7F, 0x35, 0x00, 0x46, 0xFF, 0x00 });
        d.AddRange(new byte[] { 0x75, 0x08, 0x95, 0x02, 0x91, 0x02 });
        d.Add(0xC0);

        // Effect Operation (Output, ID 0x1A)
        d.AddRange(new byte[] { 0x05, 0x0F });
        d.AddRange(new byte[] { 0x09, 0x77, 0xA1, 0x02, 0x85, 0x1A });
        d.AddRange(new byte[] { 0x09, 0x22, 0x15, 0x01, 0x25, 0x28, 0x35, 0x01, 0x45, 0x28 });
        d.AddRange(new byte[] { 0x75, 0x08, 0x95, 0x01, 0x91, 0x02 });
        d.AddRange(new byte[] { 0x09, 0x78, 0xA1, 0x02 });
        d.AddRange(new byte[] { 0x09, 0x79, 0x09, 0x7A, 0x09, 0x7B });
        d.AddRange(new byte[] { 0x15, 0x01, 0x25, 0x03, 0x75, 0x08, 0x95, 0x01, 0x91, 0x00 });
        d.Add(0xC0);
        d.AddRange(new byte[] { 0x09, 0x7C });
        d.AddRange(new byte[] { 0x15, 0x00, 0x26, 0xFF, 0x00, 0x35, 0x00, 0x46, 0xFF, 0x00 });
        d.AddRange(new byte[] { 0x91, 0x02 });
        d.Add(0xC0);

        // PID Block Free (Output, ID 0x1B)
        d.AddRange(new byte[] { 0x09, 0x90, 0xA1, 0x02, 0x85, 0x1B });
        d.AddRange(new byte[] { 0x09, 0x22, 0x25, 0x28, 0x15, 0x01, 0x35, 0x01, 0x45, 0x28 });
        d.AddRange(new byte[] { 0x75, 0x08, 0x95, 0x01, 0x91, 0x02 });
        d.Add(0xC0);

        // PID Device Control (Output, ID 0x1C)
        d.AddRange(new byte[] { 0x09, 0x96, 0xA1, 0x02, 0x85, 0x1C });
        d.AddRange(new byte[] { 0x09, 0x97, 0x09, 0x98, 0x09, 0x99, 0x09, 0x9A, 0x09, 0x9B, 0x09, 0x9C });
        d.AddRange(new byte[] { 0x15, 0x01, 0x25, 0x06, 0x75, 0x08, 0x95, 0x01, 0x91, 0x00 });
        d.Add(0xC0);

        // Device Gain (Output, ID 0x1D)
        d.AddRange(new byte[] { 0x09, 0x7D, 0xA1, 0x02, 0x85, 0x1D });
        d.AddRange(new byte[] { 0x09, 0x7E, 0x15, 0x00, 0x26, 0xFF, 0x00, 0x35, 0x00, 0x46, 0x10, 0x27 });
        d.AddRange(new byte[] { 0x75, 0x08, 0x95, 0x01, 0x91, 0x02 });
        d.Add(0xC0);

        // Set Custom Force (Output, ID 0x1E)
        d.AddRange(new byte[] { 0x09, 0x6B, 0xA1, 0x02, 0x85, 0x1E });
        d.AddRange(new byte[] { 0x09, 0x22, 0x15, 0x01, 0x25, 0x28, 0x35, 0x01, 0x45, 0x28 });
        d.AddRange(new byte[] { 0x75, 0x08, 0x95, 0x01, 0x91, 0x02 });
        d.AddRange(new byte[] { 0x09, 0x6D, 0x15, 0x00, 0x26, 0xFF, 0x00, 0x35, 0x00, 0x46, 0xFF, 0x00 });
        d.AddRange(new byte[] { 0x75, 0x08, 0x95, 0x01, 0x91, 0x02 });
        d.AddRange(new byte[] { 0x09, 0x51, 0x66, 0x03, 0x10, 0x55, 0xFD });
        d.AddRange(new byte[] { 0x15, 0x00, 0x26, 0xFF, 0x7F, 0x35, 0x00, 0x46, 0xFF, 0x7F });
        d.AddRange(new byte[] { 0x75, 0x10, 0x95, 0x01, 0x91, 0x02 });
        d.AddRange(new byte[] { 0x55, 0x00, 0x66, 0x00, 0x00 });
        d.Add(0xC0);

        // Create New Effect (Feature, ID 0x11)
        d.AddRange(new byte[] { 0x09, 0xAB, 0xA1, 0x02, 0x85, 0x11 });
        d.AddRange(new byte[] { 0x09, 0x25, 0xA1, 0x02 });
        d.AddRange(new byte[] {
            0x09, 0x26, 0x09, 0x27, 0x09, 0x30, 0x09, 0x31, 0x09, 0x32,
            0x09, 0x33, 0x09, 0x34, 0x09, 0x40, 0x09, 0x41, 0x09, 0x42,
            0x09, 0x43, 0x09, 0x29
        });
        d.AddRange(new byte[] { 0x25, 0x0C, 0x15, 0x01, 0x35, 0x01, 0x45, 0x0C });
        d.AddRange(new byte[] { 0x75, 0x08, 0x95, 0x01, 0xB1, 0x00 });
        d.Add(0xC0);
        d.AddRange(new byte[] { 0x05, 0x01, 0x09, 0x3B });
        d.AddRange(new byte[] { 0x15, 0x00, 0x26, 0xFF, 0x01, 0x35, 0x00, 0x46, 0xFF, 0x01 });
        d.AddRange(new byte[] { 0x75, 0x0A, 0x95, 0x01, 0xB1, 0x02 });
        d.AddRange(new byte[] { 0x75, 0x06, 0xB1, 0x01 });
        d.Add(0xC0);

        d.AddRange(PidAnswerReports());

        return d.ToArray();
    }

    /// <summary>The report IDs of the block's Create New Effect, Block Load,
    /// PID Pool and PID State.</summary>
    private const byte PidCreateNewEffectId = 0x11, PidBlockLoadId = 0x12, PidPoolId = 0x13, PidStateId = 0x14;

    /// <summary>Whether a descriptor has a Block Load or PID Pool report, or
    /// feature reports of another kind under the IDs the block gives
    /// them.</summary>
    internal static bool HasPidAnswers(byte[] descriptor)
    {
        var map = HidReportMap.Parse(descriptor);
        if (map.Find(HidReportKind.Feature, PidBlockLoadId) != null || map.Find(HidReportKind.Feature, PidPoolId) != null) return true;
        var ids = PidReportIdExtractor.Extract(descriptor);
        return ids.DeclaresBlockLoad || ids.DeclaresPool;
    }

    /// <summary>The ID that report gets beside the other reports of a
    /// descriptor: 0x14, or where an input report among them has that ID, the
    /// first from 0x1F up that none of them has.</summary>
    internal static byte PidStateIdBeside(byte[] others)
    {
        var map = HidReportMap.Parse(others);
        if (map.Find(HidReportKind.Input, PidStateId) == null) return PidStateId;
        for (int id = 0x1F; id <= 0xFF; id++)
        {
            bool free = true;
            foreach (var r in map.Reports) free &= r.ReportId != id;
            if (free) return (byte)id;
        }
        return PidStateId;
    }

    /// <summary>The end of the block: the two feature reports the driver
    /// answers, and the input report that tells a game an effect's end.
    /// Through 2.4.4 the block ended before them, and
    /// <see cref="EarlierPidBlock"/> gives them to a descriptor of that
    /// time.</summary>
    internal static byte[] PidAnswerReports(byte stateId = PidStateId)
    {
        // Push and Pop leave the global items as Create New Effect does, for
        // whatever a program appends after the block.
        var d = new List<byte>(160) { 0xA4 };
        d.AddRange(new byte[] { 0x05, 0x0F });

        // PID Block Load (Feature, ID 0x12). Its Effect Block Index goes to
        // 41, one past the numbers of every other report: that is the number
        // the answer to a full pool carries (driver.c, AllocateEbiInBlockLoad).
        d.AddRange(new byte[] { 0x09, 0x89, 0xA1, 0x02, 0x85, 0x12 });
        d.AddRange(new byte[] { 0x09, 0x22, 0x15, 0x01, 0x25, 0x29, 0x35, 0x01, 0x45, 0x29 });
        d.AddRange(new byte[] { 0x75, 0x08, 0x95, 0x01, 0xB1, 0x02 });
        d.AddRange(new byte[] { 0x09, 0x8B, 0xA1, 0x02 });
        d.AddRange(new byte[] { 0x09, 0x8C, 0x09, 0x8D, 0x09, 0x8E });
        d.AddRange(new byte[] { 0x15, 0x01, 0x25, 0x03, 0x35, 0x01, 0x45, 0x03 });
        d.AddRange(new byte[] { 0x75, 0x08, 0x95, 0x01, 0xB1, 0x00 });
        d.Add(0xC0);
        d.AddRange(new byte[] { 0x09, 0xAC });
        d.AddRange(new byte[] { 0x15, 0x00, 0x27, 0xFF, 0xFF, 0x00, 0x00, 0x35, 0x00, 0x47, 0xFF, 0xFF, 0x00, 0x00 });
        d.AddRange(new byte[] { 0x75, 0x10, 0x95, 0x01, 0xB1, 0x02 });
        d.Add(0xC0);

        // PID Pool (Feature, ID 0x13)
        d.AddRange(new byte[] { 0x09, 0x7F, 0xA1, 0x02, 0x85, 0x13 });
        d.AddRange(new byte[] { 0x09, 0x80, 0x75, 0x10, 0x95, 0x01, 0xB1, 0x02 });
        d.AddRange(new byte[] { 0x09, 0x83, 0x26, 0xFF, 0x00, 0x46, 0xFF, 0x00 });
        d.AddRange(new byte[] { 0x75, 0x08, 0x95, 0x01, 0xB1, 0x02 });
        d.AddRange(new byte[] { 0x09, 0xA9, 0x09, 0xAA, 0x25, 0x01, 0x45, 0x01 });
        d.AddRange(new byte[] { 0x75, 0x01, 0x95, 0x02, 0xB1, 0x02 });
        d.AddRange(new byte[] { 0x75, 0x06, 0x95, 0x01, 0xB1, 0x03 });
        d.Add(0xC0);

        // PID State (Input, ID 0x14), the flags in the order of
        // PidStateFlags. The effect's number starts at 1, as PID 1.0 has it,
        // so number 0 is none (PidStateInput.CanSend).
        d.AddRange(new byte[] { 0x09, 0x92, 0xA1, 0x02, 0x85, stateId });
        d.AddRange(new byte[] { 0x09, 0x22, 0x15, 0x01, 0x25, 0x28, 0x35, 0x01, 0x45, 0x28 });
        d.AddRange(new byte[] { 0x75, 0x08, 0x95, 0x01, 0x81, 0x02 });
        d.AddRange(new byte[] { 0x09, 0x9F, 0x09, 0xA0, 0x09, 0xA4, 0x09, 0xA5, 0x09, 0xA6, 0x09, 0x94 });
        d.AddRange(new byte[] { 0x15, 0x00, 0x25, 0x01, 0x35, 0x00, 0x45, 0x01, 0x75, 0x01, 0x95, 0x06, 0x81, 0x02 });
        d.AddRange(new byte[] { 0x75, 0x02, 0x95, 0x01, 0x81, 0x03 });
        d.Add(0xC0);
        d.Add(0xB4);

        return d.ToArray();
    }

    /// <summary>Build the descriptor. Closes the Application Collection if open
    /// and returns the raw byte array suitable for <see cref="HMProfileBuilder.Descriptor(byte[])"/>.</summary>
    public byte[] Build()
    {
        var result = new List<byte>(_bytes);
        if (_collectionOpen)
            result.Add(0xC0); // End Collection (Application)
        if (_pidFfbBlockEnd > 0)
        {
            // Known only now, since an input can come before the block or
            // after it.
            int length = PidAnswerReports().Length, at = _pidFfbBlockEnd - length;
            result.RemoveRange(at, length);
            byte[] others = result.ToArray();
            // A program that numbers the effects in reports of its own, as it
            // had to through 2.4.4, keeps them.
            if (!HasPidAnswers(others))
                result.InsertRange(at, PidAnswerReports(PidStateIdBeside(others)));
        }
        return result.ToArray();
    }

    /// <summary>The total number of input bits declared so far (for computing report size).</summary>
    public int TotalInputBits => _totalInputBits;

    /// <summary>The input report size in bytes (rounded up from bits).</summary>
    public int InputReportByteSize => (_totalInputBits + 7) / 8;
}
