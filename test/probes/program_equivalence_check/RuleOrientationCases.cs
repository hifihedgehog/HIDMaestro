using System;
using System.Collections.Generic;
using System.Text.Json.Nodes;

/// <summary>The orientation a device keeps (ModelCompiler.Orientation) and
/// the layouts that read its block, each rule broken by one edit of
/// switch2-pro-controller-composite, the catalog's profile with one. The two
/// unknown keys are refused while the file is read, before any rule, and
/// take the every-op base. The build tool's parse refuses each at the same
/// path.</summary>
internal static partial class RuleChecks
{
    const string S2 = "switch2-pro-controller-composite", Or = "$.protocol.orientation";

    static Case O(string rule, string expect, Action<JsonNode> edit) => new(rule, S2, expect, edit) { Tool = true };

    static IEnumerable<Case> OrientationCases()
    {
        // The op that copies the block into the report, the first of the
        // layout's last block.
        const string Block = "$.inputReports[0].program[7].ops[0].copy";
        yield return E("a key an orientation does not define", $"{Or}.sise", Set(Or, "{\"sise\":16}")) with { Tool = true };
        yield return E("a key a rate does not define", $"{Or}.rates[0].wrd", Set(Or, "{\"rates\":[{\"wrd\":22}]}")) with { Tool = true };
        yield return O("an orientation while on a register that does not exist", $"{Or}.while", Set($"{Or}.while", "\"nosuch\""));

        // The rates.
        yield return O("an orientation with no rates", $"{Or}.rates", Remove($"{Or}.rates"));
        yield return O("an orientation of two rates", $"{Or}.rates", Remove($"{Or}.rates[2]"));
        yield return O("a null rate", $"{Or}.rates[1]", Set($"{Or}.rates[1]", "null"));
        yield return O("a rate with no word", $"{Or}.rates[0].word", Remove($"{Or}.rates[0].word"));
        yield return O("a rate before the state block", $"{Or}.rates[0].word", Set($"{Or}.rates[0].word", "-1"));
        yield return O("a rate that runs past the state block", $"{Or}.rates[2].word", Set($"{Or}.rates[2].word", "23"));
        yield return O("a rate at byte 2^31-1", $"{Or}.rates[0].word", Set($"{Or}.rates[0].word", "2147483647"));
        yield return O("rates with no counts for a degree", $"{Or}.countsPerDegree", Remove($"{Or}.countsPerDegree"));
        yield return O("rates of 0 counts for a degree", $"{Or}.countsPerDegree", Set($"{Or}.countsPerDegree", "0"));
        yield return O("rates of endless counts for a degree", $"{Or}.countsPerDegree", Set($"{Or}.countsPerDegree", "1e999"));

        // The samples.
        yield return O("an orientation with no sensor rate", $"{Or}.samplesPerSecond", Remove($"{Or}.samplesPerSecond"));
        yield return O("a sensor of 0 samples a second", $"{Or}.samplesPerSecond", Set($"{Or}.samplesPerSecond", "0"));
        yield return O("a sensor of 100,001 samples a second", $"{Or}.samplesPerSecond", Set($"{Or}.samplesPerSecond", "100001"));
        yield return O("a sensor slower than the reports", $"{Or}.samplesPerSecond", Set($"{Or}.samplesPerSecond", "249"));
        // The device counts by the clock's period in whole microseconds: 312
        // here, 0.9984 of a sample, where 0.3125 ms is one exactly.
        yield return O("a sensor slower than the reports by the clock's rounding", $"{Or}.samplesPerSecond",
            All(Set("$.protocol.input.clock.periodMs", "0.3125"), Set($"{Or}.samplesPerSecond", "3200")));
        yield return O("a step too narrow for a report's samples", $"{Or}.step", Set($"{Or}.step", "[12,2]"));

        // The orientation it starts at.
        yield return O("a start of three components", $"{Or}.initial", Set($"{Or}.initial", "[1,0,0]"));
        yield return O("a start of zeros", $"{Or}.initial", Set($"{Or}.initial", "[0,0,0,0]"));
        yield return O("a start whose length is endless", $"{Or}.initial", Set($"{Or}.initial", "[1e200,0,0,0]"));

        // The block.
        yield return O("a block with no size", $"{Or}.size", Remove($"{Or}.size"));
        yield return O("a block of 0 bytes", $"{Or}.size", Set($"{Or}.size", "0"));
        yield return O("a block of 33 bytes", $"{Or}.size", Set($"{Or}.size", "33"));
        yield return O("a block past the 256 bytes a program reads", $"{Or}.size", All(Set("$.stateBlock.size", "250"), Set(Block, "\"250-265\"")));
        yield return O("a run of one number", $"{Or}.sample", Set($"{Or}.sample", "[0]"));
        yield return O("a run of 0 bits", $"{Or}.sample", Set($"{Or}.sample", "[0,0]"));
        yield return O("a run of 33 bits", $"{Or}.step", Set($"{Or}.step", "[70,33]"));
        yield return O("a run before the block", $"{Or}.sample", Set($"{Or}.sample", "[-1,12]"));
        yield return O("a run past the block", $"{Or}.others[2]", Set($"{Or}.others[2]", "[104,25]"));
        yield return O("a run at bit 2^31-1", $"{Or}.sample", Set($"{Or}.sample", "[2147483647,2]"));
        yield return O("two runs over one bit", $"{Or}.step", Set($"{Or}.step", "[11,12]"));
        yield return O("a block with no largest component", $"{Or}.largest", Remove($"{Or}.largest"));
        yield return O("a largest component of one bit", $"{Or}.largest", Set($"{Or}.largest", "[32,1]"));
        yield return O("a block with no other components", $"{Or}.others", Remove($"{Or}.others"));
        yield return O("a block of two other components", $"{Or}.others", Remove($"{Or}.others[2]"));
        yield return O("a null component", $"{Or}.others[1]", Set($"{Or}.others[1]", "null"));

        // The layouts. Only one sent on the clock reads the block, up to
        // its last byte.
        yield return O("a clock layout that reads past the block", Block, Set(Block, "\"24-40\""));
        yield return O("a layout sent on change that reads the block", Block, Set("$.inputReports[0].send", "\"change\""));
        yield return O("a layout that reads the block of a device with no orientation", Block, Remove(Or));
        yield return O("an orientation no layout reads, of 0 counts for a degree", $"{Or}.countsPerDegree", All(Remove("$.inputReports[0].program[7]"), Set($"{Or}.countsPerDegree", "0")));
    }
}
