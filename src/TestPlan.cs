using System.Text.Json;

namespace ForwardFactory;

/// <summary>The risk of a scenario and how to test it. Probability and Impact from 1 to 3; their product, the score, is computed by the factory.</summary>
public record PlanItem(string Requirement, string Scenario, int Probability, int Impact, string? Priority, string? Level, string? Why, string? Mitigation)
{
    public int Score => Probability * Impact;
}

/// <summary>
/// The risk-based test plan, written with the spec and therefore approved with it. Scales, priorities and levels come from
/// BMAD Test Architect (bmad-tea-test-design). The agent judges, the factory computes the score and rejects an incomplete or inconsistent plan.
/// </summary>
public static class TestPlan
{
    public const string FileName = "test-plan.json";
    static readonly string[] Levels = ["unit", "integration", "e2e"], Priorities = ["P0", "P1", "P2", "P3"];

    public static string Format(string id) => $$"""
        Write `openspec/changes/{{id}}/test-plan.json`, the risk-based test plan (BMAD Test Architect method). One entry per scenario of the change, same names as in the spec:
        [
          { "requirement": "exact name", "scenario": "exact name", "probability": 2, "impact": 3, "priority": "P0", "level": "unit",
            "why": "one sentence, in the language of the ticket: what goes wrong for whom if this breaks", "mitigation": "what the tests must exercise to bring the risk down" }
        ]
        - probability that it breaks: 1 unlikely, standard code; 2 possible, edge cases or unknowns; 3 likely, new integration or ambiguity.
        - impact if it breaks: 1 minor, easy workaround; 2 degraded, manual workaround; 3 critical, blocks users or touches money, data, security or regulation.
        - priority: P0 money, security, data integrity, compliance, or something that broke before; P1 core journeys and complex logic; P2 secondary; P3 rare or cosmetic. The factory multiplies probability by impact: from 6, only P0 or P1 holds; at 9, only P0.
        - level: "unit" for pure logic and validation, "integration" for a database, an API or several components, "e2e" only for a critical journey. The lowest level that proves the scenario.
        - mitigation is mandatory from a score of 6.
        Do not lower a risk to make the plan easier: the user reads these scores before approving.
        """;

    public static List<PlanItem> Read(string? folder)
    {
        var file = folder is null ? "" : Path.Combine(folder, FileName);
        if (!File.Exists(file)) return [];
        try { return JsonSerializer.Deserialize<List<PlanItem>>(File.ReadAllText(file), Json.Options) ?? []; }
        catch (JsonException) { return []; }
    }

    static string Key(PlanItem p) => Provenance.Key(new(p.Requirement ?? "", "", p.Scenario ?? "", []));
    public static PlanItem? Of(List<PlanItem> all, SpecScenario s) => all.FirstOrDefault(p => Key(p) == Provenance.Key(s));

    /// <summary>What is missing or contradictory, null if the plan holds.</summary>
    public static string? Problem(string id, string folder)
    {
        var spec = Trace.Scenarios(folder);
        if (spec.Count == 0) return null;
        if (!File.Exists(Path.Combine(folder, FileName))) return "The test plan is missing.\n" + Format(id);
        var all = Read(folder);
        List<string> bad = [];
        foreach (var s in spec)
        {
            var at = $"\"{s.Requirement}\" / \"{s.Name}\"";
            if (Of(all, s) is not { } p) { bad.Add($"{at}: no entry."); continue; }
            if (p.Probability is < 1 or > 3 || p.Impact is < 1 or > 3) { bad.Add($"{at}: probability and impact go from 1 to 3."); continue; }
            if (!Levels.Contains(p.Level)) bad.Add($"{at}: level is one of {string.Join(", ", Levels)}.");
            if (string.IsNullOrWhiteSpace(p.Why)) bad.Add($"{at}: say what goes wrong if this breaks.");
            if (!Priorities.Contains(p.Priority)) bad.Add($"{at}: priority is one of {string.Join(", ", Priorities)}.");
            else if (p.Score >= 9 && p.Priority != "P0" || p.Score >= 6 && p.Priority is not ("P0" or "P1")) bad.Add($"{at}: a risk of {p.Score} out of 9 does not go with {p.Priority}. Judge both again.");
            if (p.Score >= 6 && string.IsNullOrWhiteSpace(p.Mitigation)) bad.Add($"{at}: a risk of {p.Score} out of 9 needs a mitigation.");
        }
        return bad.Count == 0 ? null : "The test plan does not hold:\n" + string.Join('\n', bad.Take(30)) + "\n\n" + Format(id);
    }

    public static List<(SpecScenario Scenario, PlanItem Plan)> HighRisk(string? folder)
    {
        var all = Read(folder);
        return [.. Trace.Scenarios(folder).Select(s => (s, Of(all, s))).Where(x => x.Item2 is { Score: >= 6 }).Select(x => (x.s, x.Item2!)).OrderByDescending(x => x.Item2.Score)];
    }

    /// <summary>The user renamed a scenario on the page: its risk follows it. The page neither adds nor removes any.</summary>
    public static void Remove(string folder, HashSet<string> keys)
    {
        if (Read(folder) is { Count: > 0 } all) File.WriteAllText(Path.Combine(folder, FileName), JsonSerializer.Serialize(all.Where(p => !keys.Contains(Key(p))), Json.Options));
    }

    public static void Rename(string folder, List<SpecScenario> before)
    {
        var after = Trace.Scenarios(folder);
        var all = Read(folder);
        if (after.Count != before.Count || all.Count == 0) return;
        var renamed = before.Zip(after).Where(x => Provenance.Key(x.First) != Provenance.Key(x.Second)).ToList();
        if (renamed.Count == 0) return;
        all = [.. all.Select(p => renamed.FirstOrDefault(x => Provenance.Key(x.First) == Key(p)) is { Second: { } now } ? p with { Requirement = now.Requirement, Scenario = now.Name } : p)];
        File.WriteAllText(Path.Combine(folder, FileName), JsonSerializer.Serialize(all, Json.Options));
    }
}
