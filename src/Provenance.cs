using System.Text.Json;
using System.Text.RegularExpressions;

namespace DarkFactory;

/// <summary>Source : « ticket » (demandé, avec la phrase), « user » (corrigé sur la page), « chat » (dit dans le chat, invérifiable ici) ou « added » (choix de l'agent).</summary>
public record Origin(string Requirement, string Scenario, string Source, string? Quote, string? Why);

/// <summary>
/// D'où vient chaque scénario. L'agent le déclare en écrivant la spec, l'usine vérifie que la phrase citée est bien dans le ticket.
/// Ce qui vient de l'utilisateur prime ; ce que l'agent a ajouté est relu plus durement et accepté un par un.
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

    /// <summary>Un modèle recopie rarement les guillemets, les espaces et le Markdown à l'identique : on compare les mots et la ponctuation.</summary>
    static string Norm(string s) => Regex.Replace(Regex.Replace(Regex.Replace(s.Replace('’', '\''), @"[*_`""«»“”]", " "), @"\s+", " "), @" (?=[,.;:!?)])", "").Trim().ToLowerInvariant();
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

    /// <summary>Ce qui manque ou ne tient pas, null si tout est en ordre. words : le ticket et les remarques de l'utilisateur.</summary>
    public static string? Problem(FactoryRun run, string folder)
    {
        var spec = Trace.Scenarios(folder);
        if (spec.Count == 0) return null;
        if (!File.Exists(Path.Combine(folder, FileName))) return "The origin of the scenarios is missing.\n" + Format(run.Id);
        var all = Read(folder);
        var words = Norm(run.Description + "\n" + run.UserRemarks);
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

    public static string Key(SpecScenario s) => Norm(s.Requirement) + " / " + Norm(s.Name);

    /// <summary>Les scénarios que personne n'a demandés, à accepter un par un.</summary>
    public static List<(SpecScenario Scenario, Origin Origin)> Added(string? folder)
    {
        var all = Read(folder);
        return [.. Trace.Scenarios(folder).Select(s => (s, Of(all, s))).Where(x => x.Item2 is { Source: "added" }).Select(x => (x.s, x.Item2!))];
    }

    /// <summary>L'utilisateur a corrigé la spec sur la page : les scénarios qu'il a changés deviennent les siens. La page n'en ajoute ni n'en retire, l'ordre suffit donc.</summary>
    public static void MarkEdited(FactoryRun run, string folder, List<SpecScenario> before)
    {
        var after = Trace.Scenarios(folder);
        if (after.Count != before.Count) return;
        var all = Read(folder);
        for (var i = 0; i < after.Count; i++)
        {
            var (was, now) = (before[i], after[i]);
            // Corriger la règle ne rend pas siens des exemples qu'il n'a pas touchés.
            var changed = Norm(was.Name) != Norm(now.Name) || !was.Steps.SequenceEqual(now.Steps);
            if (!changed && Key(was) == Key(now)) continue;
            var old = Of(all, was);
            if (old is not null) all.Remove(old);
            // Renommer l'exigence déplace ses scénarios sans en changer le sens.
            if (changed) { all.Add(new(now.Requirement, now.Name, "user", null, null)); run.UserEdits.Remove(Key(was)); run.UserEdits.Add(Key(now)); }
            else if (old is not null) all.Add(old with { Requirement = now.Requirement, Scenario = now.Name });
        }
        if (all.Count > 0) Write(folder, all);
    }
}
