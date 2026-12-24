using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using HIDMaestro;
using HIDMaestro.Internal;
using HIDMaestro.Internal.Programs;

/// <summary>What the compile makes of an orientation: the layouts sent on the
/// clock that copy its block read the state block and the block after it,
/// every other layout reads the state block alone and keeps the kernel it had
/// without one, and a profile none of whose layouts reads the block has no
/// orientation. The refusals are RuleOrientationCases.</summary>
internal static class OrientationChecks
{
    public static int Run()
    {
        int before = Checks.Failures;
        Console.WriteLine("== Orientations: the layouts that read the block, and a profile none of whose layouts does");
        int profiles = 0;
        foreach (var p in ProfileDatabase.LoadEmbedded().All.Where(p => p.Protocol?.Orientation != null))
        {
            profiles++;
            var m = p.GetOrCompileModel();
            if (m.Orientation is not { } o) { Checks.Fail($"{p.Id}: its orientation is not in its model"); continue; }
            foreach (var l in m.Layouts)
            {
                int state = l.Program.Spec.StateSize, want = l.ReadsOrientation ? m.StateSize + o.Size : m.StateSize;
                string what = $"{p.Id} layout {l.Name}: {(l.ReadsOrientation ? "reads" : "does not read")} the orientation block, {state} state bytes";
                if (state == want && (!l.ReadsOrientation || l.Send == SendRule.Clock)) Console.WriteLine(what);
                else Checks.Fail($"{what}, sent on {l.Send}, where {want} on the clock were due");
            }
            if (!m.Layouts.Any(l => l.ReadsOrientation)) Checks.Fail($"{p.Id}: no layout reads the block its model keeps");

            // A copy whose layouts leave the block out, as one that builds
            // reports of its own does: it loads with the orientation still in
            // its protocol, keeps none, and a layout that read none before
            // has the program it had.
            string text = CatalogChecks.Text(p.Id);
            var bare = Edited(text, root =>
            {
                foreach (var layout in root["inputReports"]!.AsArray())
                {
                    var program = layout!["program"]!.AsArray();
                    for (int i = program.Count - 1; i >= 0; i--)
                        if (ReadsBlock(program[i]!, m.StateSize)) program.RemoveAt(i);
                }
            });
            Null(p.Id, "with no layout that reads the block", bare, m);
            Null(p.Id, "with neither a state block nor input reports", Edited(text, root =>
            {
                root.Remove("stateBlock");
                root.Remove("inputReports");
            }), null);

            // The same copy with a state block, a clock or registers of its
            // own, which the orientation it leaves behind does not fit.
            void Own(string what, int state, Action<JsonNode> edit) => Null(p.Id, "with a report of its own and " + what, Edited(text, root =>
            {
                root["stateBlock"] = JsonNode.Parse($$"""{ "size": {{state}}, "fields": [ { "byte": 0, "type": "button-mask", "buttons": [ "A", "B" ] } ] }""");
                root["inputReports"] = JsonNode.Parse("""[ { "name": "mine", "reportId": "0x09", "size": 64, "program": [ { "const": { "0": "09" } }, { "copy": "0-1", "to": 3 } ] } ]""");
                edit(root["protocol"]!);
            }), null);
            Own("a state block that ends before the rates", 12, _ => { });
            Own("a state block the orientation block does not fit behind", 250, _ => { });
            Own("a clock faster than the sensor", m.StateSize, protocol => protocol["input"]!["clock"]!["periodMs"] = 1);
            Own("a clock whose reports carry more samples than the step holds", m.StateSize, protocol =>
            {
                protocol["input"]!["clock"]!["periodMs"] = 100;
                protocol["orientation"]!["step"]![1] = 4;
            });
            Own("registers without the one it waits for", m.StateSize, protocol =>
            {
                protocol["state"] = JsonNode.Parse("""[ { "name": "reportsOn" } ]""");
                protocol["commands"]!["rules"] = JsonNode.Parse("""[ { "match": "..", "reply": [] } ]""");
            });
        }
        if (profiles == 0) Checks.Fail("no catalog profile keeps an orientation, so this check reads nothing");
        return Checks.Failures - before;
    }

    static void Null(string id, string what, string text, CompiledModel? original)
    {
        CompiledModel m;
        try { m = ModelCompiler.Compile(ProfilePrograms.Read(Encoding.UTF8.GetBytes(text))); }
        catch (FormException e) { Checks.Fail($"{id} {what}: refused at {e.Path}: {e.Reason}"); return; }
        var wide = m.Layouts.Where(l => l.ReadsOrientation || l.Program.Spec.StateSize != m.StateSize).Select(l => l.Name).ToList();
        var moved = original == null ? new List<string>()
            : original.Layouts.Where(l => !l.ReadsOrientation && m.Layouts.First(x => x.Name == l.Name).Program.Hash != l.Program.Hash).Select(l => l.Name).ToList();
        if (m.Orientation == null && wide.Count == 0 && moved.Count == 0)
            Console.WriteLine($"{id} {what}: compiles, keeps no orientation, {m.Layouts.Length} layouts read the state block alone");
        else Checks.Fail($"{id} {what}: orientation {(m.Orientation == null ? "none" : "kept")}, layouts that read past the state block: {string.Join(", ", wide)}, layouts whose program changed: {string.Join(", ", moved)}");
    }

    /// <summary>Whether an op, or an op of a block, copies bytes at or past
    /// <paramref name="size"/>.</summary>
    static bool ReadsBlock(JsonNode op, int size)
    {
        if (op["ops"] is JsonArray ops) return ops.Any(o => ReadsBlock(o!, size));
        return op["copy"] is JsonValue v && int.Parse(((string)v!).Split('-')[^1]) >= size;
    }

    static string Edited(string text, Action<JsonObject> edit)
    {
        var root = JsonNode.Parse(text)!.AsObject();
        edit(root);
        return root.ToJsonString();
    }
}
