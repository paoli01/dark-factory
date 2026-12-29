using System.Text.Json;
using System.Text.RegularExpressions;

namespace ForwardFactory;

/// <summary>Source: "ticket" (requested, with the sentence), "user" (corrected on the page), "chat" (said in the chat, cannot be verified here) or "added" (the agent's choice).</summary>
public record Origin(string Requirement, string Scenario, string Source, string? Quote, string? Why);

/// <summary>
/// Where each scenario comes from. The agent declares it when writing the spec, the factory checks that the quoted sentence is in the ticket.
/// What comes from the user prevails; what the agent added is reviewed more strictly and accepted one by one.
/// </summary>
public static class Provenance
{
    public const string FileName = "provenance.json";

    public static string Format(string id) => $$"""
        Write `openspec/changes/{{id}}/provenance.json`: where each scenario comes from. One entry per scenario of the change, same names as in the spec:
        [
          { "requirement": "exact name", "scenario": "exact name", "source": "ticket", "quote": "the exact words of the ticket that ask for it" },
          { "requirement": "exact name", "scenario": "exact name", "source": "chat", "quote": "what the user said in the chat after the ticket" },
          { "requirement": "exact name", "scenario": "exact name", "source": "added", "why": "one sentence: why you added it" }
        ]
        The factory looks the quote up in the ticket. When the ticket does not ask for it, the source is "added": that is allowed, hiding it is not.
        Keep entries whose source is "user" as they are: the user wrote those scenarios. Never weaken what comes from the user to fit what you added.
        """;

    /// <summary>A model rarely copies quotation marks, spaces and Markdown exactly: words and punctuation are compared.</summary>
    public static string Norm(string s) => Regex.Replace(Regex.Replace(Regex.Replace(s.Replace('’', '\''), @"[*_`""«»“”]", " "), @"\s+", " "), @" (?=[,.;:!?)])", "").Trim().ToLowerInvariant();
    static bool Same(Origin o, SpecScenario s) => Norm(o.Scenario ?? "") == Norm(s.Name) && Norm(o.Requirement ?? "") == Norm(s.Requirement);

    public static Origin? Of(List<Origin> all, SpecScenario s) => all.FirstOrDefault(o => Same(o, s));

    public static List<Origin> Read(string? specFolder)
    {
        var file = specFolder is null ? "" : Path.Combine(specFolder, FileName);
        if (!File.Exists(file)) return [];
        try { return JsonSerializer.Deserialize<List<Origin>>(File.ReadAllText(file), Json.Options) ?? []; }
        catch (JsonException) { return []; }
    }

    static void Write(string folder, List<Origin> all) => File.WriteAllText(Path.Combine(folder, FileName), JsonSerializer.Serialize(all, Json.Options));

    /// <summary>What is missing or does not hold, null if all is well. words: the ticket and the user's comments.</summary>
    public static string? Problem(FactoryRun run, string folder)
    {
        var spec = Trace.Scenarios(folder);
        if (spec.Count == 0) return null;
        if (!File.Exists(Path.Combine(folder, FileName))) return "The origin of the scenarios is missing.\n" + Format(run.Id);
        var all = Read(folder);
        var words = Norm(Clarification.UserWords(run.Description + "\n" + run.UserRemarks));
        List<string> bad = [];
        foreach (var s in spec)
        {
            var at = $"\"{s.Requirement}\" / \"{s.Name}\"";
            var o = Of(all, s);
            var quote = Norm(o?.Quote ?? "");
            if (o is null) bad.Add($"{at}: no entry.");
            else if (o.Source is "user") { if (!run.UserEdits.Contains(Key(s))) bad.Add($"{at}: only the factory writes \"user\", when the user edits the scenario on the page."); }
            else if (o.Source is "ticket")
            {
                if (quote.Length < 8) bad.Add($"{at}: quote the sentence of the ticket that asks for it.");
                else if (!words.Contains(quote)) bad.Add($"{at}: \"{o.Quote}\" is not in the ticket. Quote it exactly, or use \"added\".");
            }
            else if (o.Source is "chat") { if (quote.Length < 2) bad.Add($"{at}: quote what the user said."); }
            else if (o.Source is not "added") bad.Add($"{at}: unknown source \"{o.Source}\".");
            else if (string.IsNullOrWhiteSpace(o.Why)) bad.Add($"{at}: say why you added it.");
        }
        return bad.Count == 0 ? null : "The origin of some scenarios does not hold:\n" + string.Join('\n', bad.Take(30)) + "\n\n" + Format(run.Id);
    }

    public static void Remove(string folder, HashSet<string> keys)
    {
        if (Read(folder) is { Count: > 0 } all) Write(folder, [.. all.Where(o => !keys.Contains(Key(new(o.Requirement ?? "", "", o.Scenario ?? "", []))))]);
    }

    public static string Key(SpecScenario s) => Norm(s.Requirement) + " / " + Norm(s.Name);

    /// <summary>The scenarios nobody asked for, to accept one by one.</summary>
    public static List<(SpecScenario Scenario, Origin Origin)> Added(string? folder)
    {
        var all = Read(folder);
        return [.. Trace.Scenarios(folder).Select(s => (s, Of(all, s))).Where(x => x.Item2 is { Source: "added" }).Select(x => (x.s, x.Item2!))];
    }

    /// <summary>The user corrected the spec on the page: the scenarios they changed become theirs. The page neither adds nor removes any, so the order is enough.</summary>
    public static void MarkEdited(FactoryRun run, string folder, List<SpecScenario> before)
    {
        var after = Trace.Scenarios(folder);
        if (after.Count != before.Count) return;
        var all = Read(folder);
        for (var i = 0; i < after.Count; i++)
        {
            var (was, now) = (before[i], after[i]);
            // Correcting the rule does not make the untouched examples theirs.
            var changed = Norm(was.Name) != Norm(now.Name) || !was.Steps.SequenceEqual(now.Steps);
            if (!changed && Key(was) == Key(now)) continue;
            var old = Of(all, was);
            if (old is not null) all.Remove(old);
            // Renaming the requirement moves its scenarios without changing their meaning.
            if (changed) { all.Add(new(now.Requirement, now.Name, "user", null, null)); run.UserEdits.Remove(Key(was)); run.UserEdits.Add(Key(now)); }
            else if (old is not null) all.Add(old with { Requirement = now.Requirement, Scenario = now.Name });
        }
        if (all.Count > 0) Write(folder, all);
    }
}
