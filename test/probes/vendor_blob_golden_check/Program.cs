// VendorBlobCodec golden-report check (issue #34).
//
// The codec is being compiled from per-frame string switches to numeric
// opcodes. This probe locks the WIRE BYTES for every shipped profile and
// every direction BEFORE the refactor, so the opcode implementation must
// reproduce the exact same reports byte for byte:
//
//   - EncodeInput: 3 successive frames per extendedReport profile with a
//     fully-populated deterministic HMGamepadState (every input field
//     type: uint8-rolling stride, uint8-axis, uint8-trigger, hat-octant,
//     button-mask, int16-le IMU, uint32-le and uint16-le timestamps,
//     touchpad-finger x2, uint8-battery, bitfield, crc32-le, constants,
//     and the DualShock 3 uint8-pressure, uint10-be and uint8-level-map).
//   - EncodeOutput: 3 successive frames per extendedOutputReport profile
//     with every semantic populated deterministically (uint8, rgb24,
//     bytes-passthrough, uint8-rolling auto-advance, crc32-le).
//   - Decode: the last encoded output frame, canonicalized field dump +
//     crcValid (locks decode behavior too).
//
// Each artifact is SHA-256 hashed. `--dump` prints the golden table to
// paste below, `--bytes` each artifact whole, and the default mode compares
// against the embedded goldens, then runs the codec vocabulary's checks
// (Vocabulary.cs), and exits 1 on any mismatch. S91 runs it. `--exhaustive`
// adds sweeps of all 2^32 floats to the vocabulary's float proofs, a one-off
// run the battery leaves out. Runs UNELEVATED (pure byte manipulation, no
// driver, no devices).

using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

using HIDMaestro;
using HIDMaestro.Internal;

internal static class Program
{
    static readonly string[] ProfileIds =
    {
        "dualsense", "dualsense-edge", "dualsense-bt", "dualsense-bt-full",
        "dualsense-edge-bt", "dualshock-4-v1", "dualshock-4-v1-full",
        "dualshock-4-v2", "dualshock-4-v2-bt",
        // v1.10.0 (PadForge discussion 476).
        "dualshock-3-full",
        // v1.10.1 (issue #65): the native-descriptor DualShock 3 decodes the
        // same output report with the same spec, so its output and decode
        // goldens equal dualshock-3-full's. Issue #78 gave it the same native
        // input report 0x01 with the same fields, so its input goldens equal
        // dualshock-3-full's too.
        "dualshock-3",
        // v2.0.0: the Valve and Nintendo personas, whose reports are the
        // codec's from the data-driven design on, a port block for the
        // GameCube adapter.
        "steam-controller-2", "steam-controller-composite", "steam-deck-composite",
        "switch2-pro-controller", "switch2-pro-controller-composite", "gamecube-adapter",
    };

    // Golden table captured from the pre-opcode string-switch codec at
    // 84b8361 (v1.3.18). Regenerate with --dump ONLY when the wire format
    // is intentionally changed, never to make a refactor pass. In v1.10.0
    // (issue #64) the DualShock 4 input rows were regenerated when those
    // maps moved to the layout SDL and Linux parse, and the Bluetooth
    // DualSense input rows when their maps gained the L2 and R2 digital
    // bits. The DualShock 3 rows were added in v1.10.0. In v2.0.0 every
    // input row was regenerated for the one arithmetic (WireArith): with
    // --bytes before and after, each changed report differs only in a
    // uint8-trigger byte, by one count, and in its CRC. Every output and
    // decode row still matches the v1.3.18 capture.
    // The Valve, Switch 2 Pro and GameCube adapter rows were added in
    // v2.0.0 and record the one arithmetic and the Triton's accumulating
    // timestamp. In v2.0.2 (issue #72) the nine Valve rows were
    // regenerated: with --bytes before and after, each report differs only
    // in its six motion words, now the calibrated channel in SDL's axes,
    // in a pad pressure the state sets above 0, and in the trigger bits,
    // LT_DIGITAL clear below 90 percent on the Deck and the Triton and
    // both clear below 255 on the 2015 controller.
    // In v2.3.0 the three dualsense-edge input rows were regenerated when
    // its report map gained the Edge's fixed bytes 49 to 52 as constants
    // (the USB Sony profiles send that report from the start): with --bytes
    // before and after, each report differs only in byte 49, 0x00 to 0x80.
    // In v2.4.4 the six Switch 2 Pro input rows were regenerated when both
    // sticks' Y was turned to grow upward as the pad's does: with --bytes
    // before and after, each report differs only in the two Y values.
    // The fifteen DualSense input rows were regenerated when their report
    // maps gained the trigger bytes: with --bytes before and after, each
    // report differs only in the two stop locations, 0x00 to the 0x09 a
    // real pad sends, at bytes 42 and 43 by USB and 43 and 44 by Bluetooth,
    // and there in its CRC.
    static readonly string[] Goldens =
    {
        "golden dualsense in 0 D032C901A5CC71440E1F04799A6376D172EF5D55C0865813D90603A08AFCD8B6",
        "golden dualsense in 1 E44629ACFC6134176736BB7E621021425733A28051034E678EB05AFBB9F74C09",
        "golden dualsense in 2 565AA860289F183A4FD8CD6CB559D05F44522D7912B5EE76DB344A0E52B67FE9",
        "golden dualsense out 0 83807013E95889568F83AFD0DDD4BA218A9AEA757D8E57FE694D9BEB3A29F17C",
        "golden dualsense out 1 D12BD0586374C7816F9474A0FCA296BE2B6E10A98C85894B58E2C4F60F694F5F",
        "golden dualsense out 2 A94544952CCCB8A14C0FB46D6424AED8146D3C46DD7A0C79BC26732785552505",
        "golden dualsense dec 0 52756DE5DB40B971507510186D306B288AD5C352841FE8D253EC995A6143DD40",
        "golden dualsense-edge in 0 E4E74942FD72A2C1900ED81202A5696B6DF5F3CAB79DA0B9815C8355F564154E",
        "golden dualsense-edge in 1 8D258A867AF1D7C388D8D6A9400E7C7FA9B2E1750247621DA8E3F96B16BFC014",
        "golden dualsense-edge in 2 2392A11DA8A887765277A94319046590FA5014AF1C3F6FD63EC138A2BCF1F95F",
        "golden dualsense-edge out 0 953E8E28585A6BD2D2C45EFE53853CEAD310F32636A61E5C3EF25178571564EC",
        "golden dualsense-edge out 1 2ED5B6C68433FEECF72737E28F62310F1AF20A9CB5FACACB13967C0B25CA6D09",
        "golden dualsense-edge out 2 EF86AAE9971624DE0319A35D9E8A168B27A96803F9A672FB3106152B2C172774",
        "golden dualsense-edge dec 0 52756DE5DB40B971507510186D306B288AD5C352841FE8D253EC995A6143DD40",
        "golden dualsense-bt in 0 D99E8308ED52EBE142D48211BF92DA308DACC00A6A1850A0AD384A9155E72859",
        "golden dualsense-bt in 1 CDCF623CFFDAC5F5257702CB37125D97CD8EF137724DFD299E5E3B5F3E9C947A",
        "golden dualsense-bt in 2 F3A5A3D610600A9142049DF6A28504343412A7F421BB99D42F28EA084832992E",
        "golden dualsense-bt out 0 6816CBEC199754791F3D942FA95456760291063D4A92DA99014B32687B24D333",
        "golden dualsense-bt out 1 F6CA9E6EE5D8C3771812E3D931D5314471EFD0AB438A351E1807F72C641DC9BF",
        "golden dualsense-bt out 2 1896ACEA1C3C8709891E9B9AB50F97AD7616709625E887353E4572F4600349F4",
        "golden dualsense-bt dec 0 69D6D7461B7B3D7307FFB3E361681753507849B1D02BC78AF7B323A82C9A5BAB",
        "golden dualsense-bt-full in 0 D99E8308ED52EBE142D48211BF92DA308DACC00A6A1850A0AD384A9155E72859",
        "golden dualsense-bt-full in 1 CDCF623CFFDAC5F5257702CB37125D97CD8EF137724DFD299E5E3B5F3E9C947A",
        "golden dualsense-bt-full in 2 F3A5A3D610600A9142049DF6A28504343412A7F421BB99D42F28EA084832992E",
        "golden dualsense-bt-full out 0 6816CBEC199754791F3D942FA95456760291063D4A92DA99014B32687B24D333",
        "golden dualsense-bt-full out 1 F6CA9E6EE5D8C3771812E3D931D5314471EFD0AB438A351E1807F72C641DC9BF",
        "golden dualsense-bt-full out 2 1896ACEA1C3C8709891E9B9AB50F97AD7616709625E887353E4572F4600349F4",
        "golden dualsense-bt-full dec 0 69D6D7461B7B3D7307FFB3E361681753507849B1D02BC78AF7B323A82C9A5BAB",
        "golden dualsense-edge-bt in 0 6B9420915BF1A37AC4BCA01AA38BAA10AD76E84CAD51A51A4EA2183E852D06BA",
        "golden dualsense-edge-bt in 1 A3F8CCC1E59EE3AEE1B14E8AAD8AB949AF00249C9291701ABB1C73C3E4A6AD7B",
        "golden dualsense-edge-bt in 2 7199B74113A14DF507D29BB04BF34B069261BDE1F52A5D4947A3CB5EE872F901",
        "golden dualsense-edge-bt out 0 6816CBEC199754791F3D942FA95456760291063D4A92DA99014B32687B24D333",
        "golden dualsense-edge-bt out 1 F6CA9E6EE5D8C3771812E3D931D5314471EFD0AB438A351E1807F72C641DC9BF",
        "golden dualsense-edge-bt out 2 1896ACEA1C3C8709891E9B9AB50F97AD7616709625E887353E4572F4600349F4",
        "golden dualsense-edge-bt dec 0 69D6D7461B7B3D7307FFB3E361681753507849B1D02BC78AF7B323A82C9A5BAB",
        "golden dualshock-4-v1 in 0 02E5D9BA9BC34AE154A6F6E0FF6EEB443CB438F8B78AB36A327C765579B9E3D9",
        "golden dualshock-4-v1 in 1 52E64C54A76192BE211EBC5BE61953025699C7A9A435284EF63B99B2EAA13A60",
        "golden dualshock-4-v1 in 2 87347CE349493A7FE679676C794472D7D369E9E0371C3F623B380338A3D17F5F",
        "golden dualshock-4-v1 out 0 4B7A785C65BAA747572BE6787D8CDA352CF3147A6DF1674918B52DFE099F2299",
        "golden dualshock-4-v1 out 1 392D0B472E16392FB865637AFE56F0D97D5C8630B64DB2E1671D367A77C489C6",
        "golden dualshock-4-v1 out 2 79AB7B18E68124DDD5C19445AE30DCF2D65E6BE5FB70D110A614BAAEF2462C42",
        "golden dualshock-4-v1 dec 0 2F0580BB72322624CE3EF9C03BEC29ED21B61C1F6EA2A55CC4D845AC9F43DEE7",
        "golden dualshock-4-v1-full in 0 02E5D9BA9BC34AE154A6F6E0FF6EEB443CB438F8B78AB36A327C765579B9E3D9",
        "golden dualshock-4-v1-full in 1 52E64C54A76192BE211EBC5BE61953025699C7A9A435284EF63B99B2EAA13A60",
        "golden dualshock-4-v1-full in 2 87347CE349493A7FE679676C794472D7D369E9E0371C3F623B380338A3D17F5F",
        "golden dualshock-4-v1-full out 0 4B7A785C65BAA747572BE6787D8CDA352CF3147A6DF1674918B52DFE099F2299",
        "golden dualshock-4-v1-full out 1 392D0B472E16392FB865637AFE56F0D97D5C8630B64DB2E1671D367A77C489C6",
        "golden dualshock-4-v1-full out 2 79AB7B18E68124DDD5C19445AE30DCF2D65E6BE5FB70D110A614BAAEF2462C42",
        "golden dualshock-4-v1-full dec 0 2F0580BB72322624CE3EF9C03BEC29ED21B61C1F6EA2A55CC4D845AC9F43DEE7",
        "golden dualshock-4-v2 in 0 02E5D9BA9BC34AE154A6F6E0FF6EEB443CB438F8B78AB36A327C765579B9E3D9",
        "golden dualshock-4-v2 in 1 52E64C54A76192BE211EBC5BE61953025699C7A9A435284EF63B99B2EAA13A60",
        "golden dualshock-4-v2 in 2 87347CE349493A7FE679676C794472D7D369E9E0371C3F623B380338A3D17F5F",
        "golden dualshock-4-v2 out 0 4B7A785C65BAA747572BE6787D8CDA352CF3147A6DF1674918B52DFE099F2299",
        "golden dualshock-4-v2 out 1 392D0B472E16392FB865637AFE56F0D97D5C8630B64DB2E1671D367A77C489C6",
        "golden dualshock-4-v2 out 2 79AB7B18E68124DDD5C19445AE30DCF2D65E6BE5FB70D110A614BAAEF2462C42",
        "golden dualshock-4-v2 dec 0 2F0580BB72322624CE3EF9C03BEC29ED21B61C1F6EA2A55CC4D845AC9F43DEE7",
        "golden dualshock-4-v2-bt in 0 90C9C82A8DF453C28F905FDA14C076568AD9234B0C8FDDB1E6298093C61D0D01",
        "golden dualshock-4-v2-bt in 1 C30654128FAD93BB36B8462AB68A4646C0516CA63BB213541159F30F31A560A1",
        "golden dualshock-4-v2-bt in 2 6D3E8E87E3CE443B2D9FA91B8A9EE3B2AFDDC44883733CD9DBD11F70547E0468",
        "golden dualshock-4-v2-bt out 0 753BCBF657E30B407A7F4ADC26077B671B58C767F53513967A8FD40E0E90D722",
        "golden dualshock-4-v2-bt out 1 F43E0A404EEE79E47B825691DF71BBBF0A4E52980B5C5BB68CBD22E00E7E9B34",
        "golden dualshock-4-v2-bt out 2 04FA1DE1110169E9A669C3D7B1951F6E3491342F3BDB434F83ABF732FDBE63AF",
        "golden dualshock-4-v2-bt dec 0 BA2EC300DF7B4D788866A9CFCD8FCBBC1597DF71EE115BCD27FE0786CF4FFBFB",
        "golden dualshock-3-full in 0 4B603F154EB5F63CF20156E9D652FC8A170A9C8580892337A8DE15CB4D0F8ADB",
        "golden dualshock-3-full in 1 66ECB0E68E87A9291D9FAF56DEE9F82A6543D042682B825AB130DE9323547375",
        "golden dualshock-3-full in 2 C6F4908783E37875FD85B6E1A69ED625916535676B94F9F5547EBBD77C5458A8",
        "golden dualshock-3-full out 0 07FCEF7A57C97780DC992A36E93E835A7436DE9186DF30881AD49BD300CED7A5",
        "golden dualshock-3-full out 1 E39DCB23E21D2275F87D4B91219F8B4B9FA006CA0AC9F619F499BF6DF73DBB51",
        "golden dualshock-3-full out 2 3554DA9900A9966F77128BF999984D3012AF0A7C653AC6409522E69D63576FAC",
        "golden dualshock-3-full dec 0 C317D8EC38CC58B36E3AFA5C53AF37BF02C90C18CE30EF18E257E45874E08F09",
        "golden dualshock-3 in 0 4B603F154EB5F63CF20156E9D652FC8A170A9C8580892337A8DE15CB4D0F8ADB",
        "golden dualshock-3 in 1 66ECB0E68E87A9291D9FAF56DEE9F82A6543D042682B825AB130DE9323547375",
        "golden dualshock-3 in 2 C6F4908783E37875FD85B6E1A69ED625916535676B94F9F5547EBBD77C5458A8",
        "golden dualshock-3 out 0 07FCEF7A57C97780DC992A36E93E835A7436DE9186DF30881AD49BD300CED7A5",
        "golden dualshock-3 out 1 E39DCB23E21D2275F87D4B91219F8B4B9FA006CA0AC9F619F499BF6DF73DBB51",
        "golden dualshock-3 out 2 3554DA9900A9966F77128BF999984D3012AF0A7C653AC6409522E69D63576FAC",
        "golden dualshock-3 dec 0 C317D8EC38CC58B36E3AFA5C53AF37BF02C90C18CE30EF18E257E45874E08F09",
        "golden steam-controller-2 in 0 D9ECB25187D4865CDE7A18FF930BC4BB679C2651846B9F82852616BD4B5874BF",
        "golden steam-controller-2 in 1 87919187E859CF55D1D47B1E8CFF561C40B941343D4F8EE25BD2A64EACBF7842",
        "golden steam-controller-2 in 2 4D6A447F7F48B6D9F0770588B70D92C818C4A59CBF547BB127F46969F0F25D79",
        "golden steam-controller-composite in 0 62E24A0E0AF5EDB3505CF6397C59E73AA75AAB6D45D17B991012E9A7670D98C0",
        "golden steam-controller-composite in 1 0B500CC2CD13BBCBFB7D6D970DDB7C017298616C5E53B9929CE83B376A9813E8",
        "golden steam-controller-composite in 2 48D940E99CCA4F48B968CA25E08F5578C936BDB3A5432CB97741CE87EC95EF01",
        "golden steam-deck-composite in 0 DD18B466F0CDA79A5653E6F300535227F1CC59AB474ACDFE50502702A9B4FE5A",
        "golden steam-deck-composite in 1 8FD14BB08E57ADEAD765AA2ABC6CE808EEFD05C6764806C549509A433CD2B446",
        "golden steam-deck-composite in 2 A7A493DA9D0FC8EEF3B44C303E40CB911231B38C7BE2FD9127319A08F394584B",
        "golden switch2-pro-controller in 0 06742DC337AA16D162ED0A1A8CC26E2E548486E8FFB4BCE5CA473434204506C2",
        "golden switch2-pro-controller in 1 A5F10069CB19C228BC93483BA658AEDF44E387942E36ECB70D21534D5EF17219",
        "golden switch2-pro-controller in 2 024BBBC6F4B834D9F1DE5EEA901D0881AB7DE26A8AF28CEC6ED9C0958E3284C3",
        "golden switch2-pro-controller-composite in 0 06742DC337AA16D162ED0A1A8CC26E2E548486E8FFB4BCE5CA473434204506C2",
        "golden switch2-pro-controller-composite in 1 A5F10069CB19C228BC93483BA658AEDF44E387942E36ECB70D21534D5EF17219",
        "golden switch2-pro-controller-composite in 2 024BBBC6F4B834D9F1DE5EEA901D0881AB7DE26A8AF28CEC6ED9C0958E3284C3",
        "golden gamecube-adapter in 0 FD49E43C4ED431F875514EF5648BD6E5C18F0915F61E9F681351DFEA603FF707",
        "golden gamecube-adapter in 1 25A0E779F33C7EF1153A29B883FCED2C24940C916937E102225F328ED4089952",
        "golden gamecube-adapter in 2 038951E8CFD66DC74D4EC568AA7451F8E27DF5DD7369AC63BC4817FC6E4CB2CE",
        "golden gamecube-adapter out 0 4B227777D4DD1FC61C6F884F48641D02B4D121D3FD328CB08B5531FCACDABF8A",
        "golden gamecube-adapter out 1 EF2D127DE37B942BAAD06145E54B0C619A1F22327B2EBBCFBEC78F5564AFE39D",
        "golden gamecube-adapter out 2 E7F6C011776E8DB7CD330B54174FD76F7D0216B612387A5FFCFB81E6F0919683",
        "golden gamecube-adapter dec 0 AA73C9AA14869500EC1A0E249BC1CD2E72BC55FA719BB61923B7F86FF28C763E",
    };

    static int Main(string[] args)
    {
        bool dump = args.Contains("--dump");
        // --exhaustive adds the vocabulary's sweeps of all 2^32 floats, a
        // one-off proof the battery's default run leaves out.
        Vocabulary.Exhaustive = args.Contains("--exhaustive");
        // --bytes prints each artifact whole beside its hash, so a deliberate
        // regeneration can be checked byte by byte against the tree before.
        bool bytes = args.Contains("--bytes");
        var hex = new List<string>();
        var lines = new List<string>();

        using var ctx = new HMContext();
        ctx.LoadDefaultProfiles();

        foreach (var id in ProfileIds)
        {
            var profile = ctx.GetProfile(id);
            if (profile == null) { lines.Add($"golden {id} MISSING-PROFILE"); continue; }

            // A report with ports is written block by block (HMPort), so a
            // port block is the spec its bytes come from.
            var inSpec = PortBlock(profile.ExtendedReport, output: false);
            if (inSpec != null)
            {
                var encState = new VendorBlobCodec.EncoderState();
                var buf = new byte[inSpec.Size];
                for (int frame = 0; frame < 3; frame++)
                {
                    var state = MakeState(frame);
                    VendorBlobCodec.EncodeInput(inSpec, in state,
                        0.25f + frame * 0.1f, 0.75f, 0.40f, 0.60f,
                        0.10f + frame * 0.2f, 0.90f,
                        buf, encState);
                    lines.Add($"golden {id} in {frame} {Sha(buf)}");
                    hex.Add($"bytes {id} in {frame} {Convert.ToHexString(buf)}");
                }
            }

            var outSpec = PortBlock(profile.ExtendedOutputReport, output: true);
            if (outSpec != null)
            {
                var encState = new VendorBlobCodec.EncoderState();
                byte[] last = Array.Empty<byte>();
                for (int frame = 0; frame < 3; frame++)
                {
                    var fields = MakeOutputFields(outSpec, frame);
                    last = VendorBlobCodec.EncodeOutput(outSpec, fields, encState);
                    lines.Add($"golden {id} out {frame} {Sha(last)}");
                    hex.Add($"bytes {id} out {frame} {Convert.ToHexString(last)}");
                }
                var (decoded, crcValid) = VendorBlobCodec.Decode(outSpec, last);
                lines.Add($"golden {id} dec 0 {Sha(Encoding.UTF8.GetBytes(Canonical(decoded, crcValid)))}");
                hex.Add($"bytes {id} dec 0 {Canonical(decoded, crcValid)}");
            }
        }

        if (bytes)
        {
            foreach (var l in hex) Console.WriteLine(l);
            return 0;
        }
        if (dump)
        {
            foreach (var l in lines) Console.WriteLine($"        \"{l}\",");
            return 0;
        }

        int failures = 0;
        var expected = new HashSet<string>(Goldens);
        foreach (var l in lines)
        {
            bool ok = expected.Contains(l);
            if (!ok) failures++;
            Console.WriteLine($"  [{(ok ? "PASS" : "FAIL")}] {l}");
        }
        if (Goldens.Length != lines.Count)
        {
            failures++;
            Console.WriteLine($"  [FAIL] artifact count {lines.Count} != golden count {Goldens.Length}");
        }
        Console.WriteLine($"\n=== {lines.Count - failures}/{lines.Count} golden checks passed ===");
        failures += Vocabulary.Run();
        return failures == 0 ? 0 : 1;
    }

    static ExtendedReportSpec? PortBlock(ExtendedReportSpec? spec, bool output) =>
        spec?.Ports == null ? spec : PortLayout.Of(spec, "ports", output)!.FieldSpec;

    // Deterministic, fully-populated input state. Every input-direction
    // field type across the 9 specs draws from one of these fields.
    static HMGamepadState MakeState(int frame) => new()
    {
        Buttons = (HMButton)(0x0000_A5A5u ^ (uint)(frame * 0x1111)),
        Hat = HMHat.NorthEast,
        GyroPitch = (short)(1000 + frame * 17),
        GyroYaw = (short)(-2000 + frame * 13),
        GyroRoll = (short)(300 - frame * 7),
        AccelX = (short)(4096 + frame),
        AccelY = (short)(-8192 + frame * 3),
        AccelZ = (short)(512 + frame * 5),
        SensorTimestamp = 0xDEAD0000u + (uint)(frame * 1333),
        TouchpadFinger0Active = true,
        TouchpadFinger0X = (ushort)(960 + frame * 10),
        TouchpadFinger0Y = (ushort)(540 - frame * 10),
        TouchpadFinger0Id = (byte)(1 + frame),
        TouchpadFinger1Active = frame != 1,
        TouchpadFinger1X = 100,
        TouchpadFinger1Y = 200,
        TouchpadFinger1Id = 7,
        // Only the DualShock 4 maps read this, so adding it in v1.10.0 left
        // the DualSense rows untouched.
        TouchpadPacketCounter = (byte)(0x40 + frame * 3),
        BatteryLevel = 8,
        BatteryCharging = true,
        BatteryFull = false,
        MicMuted = frame == 2,
        HeadphonesConnected = true,
        // v2.0.2 (issue #72): of the reports listed, only the Valve
        // personas' read the calibrated motion and the pad pressures, so
        // adding them left every other row untouched. Frame 0 presses
        // finger 0 at 0, which a contact sends as full pressure, and frame
        // 1 lifts finger 1 with its pressure at 0.
        AccelGX = 0.25f + frame * 0.125f,
        AccelGY = 1f - frame * 0.0625f,
        AccelGZ = -0.5f + frame * 0.03125f,
        GyroDpsX = 30f + frame * 7.5f,
        GyroDpsY = 90f - frame * 11f,
        GyroDpsZ = -60f + frame * 13f,
        TouchpadFinger0Pressure = 0.25f * frame,
        TouchpadFinger1Pressure = frame == 2 ? 0.75f : 0f,
    };

    // Deterministic per-semantic values: scalars from a name hash, rgb24
    // as a byte triple, passthrough blobs as a sized pattern. Rolling
    // counters are left OUT of the dict so the codec's auto-advance path
    // (the stride behavior) is what gets locked.
    static Dictionary<string, object> MakeOutputFields(ExtendedReportSpec spec, int frame)
    {
        var fields = new Dictionary<string, object>();
        foreach (var f in spec.Fields)
        {
            if (f.Semantic == null) continue;
            if (f.Type == "crc32-le" || f.Type == "uint8-rolling") continue;
            if (fields.ContainsKey(f.Semantic)) continue;

            switch (f.Type)
            {
                case "rgb24":
                    fields[f.Semantic] = new byte[]
                    {
                        (byte)(10 + frame), (byte)(20 + frame), (byte)(30 + frame),
                    };
                    break;
                case "bytes-passthrough":
                {
                    int len = RangeLen(f.Bytes, 4);
                    var blob = new byte[len];
                    for (int i = 0; i < len; i++)
                        blob[i] = (byte)(NameByte(f.Semantic) + i + frame);
                    fields[f.Semantic] = blob;
                    break;
                }
                default:
                    fields[f.Semantic] = (byte)(NameByte(f.Semantic) + frame);
                    break;
            }
        }
        return fields;
    }

    static byte NameByte(string s)
    {
        uint h = 2166136261;
        foreach (char c in s) h = (h ^ c) * 16777619;
        return (byte)(h & 0x7F);
    }

    static int RangeLen(string? bytes, int fallback)
    {
        if (bytes == null) return fallback;
        var parts = bytes.Split('-');
        if (parts.Length == 2 && int.TryParse(parts[0], out int lo) && int.TryParse(parts[1], out int hi))
            return hi - lo + 1;
        return fallback;
    }

    static string Canonical(Dictionary<string, object> decoded, bool crcValid)
    {
        var sb = new StringBuilder();
        foreach (var kv in decoded.OrderBy(k => k.Key, StringComparer.Ordinal))
        {
            sb.Append(kv.Key).Append('=');
            sb.Append(kv.Value switch
            {
                byte[] arr => "hex:" + Convert.ToHexString(arr),
                _ => Convert.ToString(kv.Value, System.Globalization.CultureInfo.InvariantCulture),
            });
            sb.Append(';');
        }
        sb.Append("crcValid=").Append(crcValid);
        return sb.ToString();
    }

    static string Sha(byte[] data) => Convert.ToHexString(SHA256.HashData(data));
}
