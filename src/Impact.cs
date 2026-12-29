using System.Text.Json;
using System.Text.RegularExpressions;

namespace ForwardFactory;

/// <summary>What a finished ticket proved. Committed in .forward-factory/history, next to its report, so that later tickets know what they touch.</summary>
public record Evidence(string Ticket, string Title, DateTimeOffset At, string? SignedBy, List<EvidenceItem> Items, List<string>? Conditions = null);
public record EvidenceItem(string Requirement, string Scenario, List<string> Tests, string? Source = null, string? Quote = null);
public record Delta(string Kind, string Requirement);
public record Touched(string Kind, string Requirement, string? Ticket, List<EvidenceItem> Items);
public record ImpactReport(List<Touched> Requirements, List<string> Gone, List<string> Broken, List<string> Added, List<string> EditedTests, bool Compared);

/// <summary>What the ticket changes in the existing software: requirements modified or removed, and the business tests that proved them.</summary>
public static class Impact
{
    public const string EvidenceFile = "evidence.json";

    /// <summary>The project history, in the repo. The agent may not write in .forward-factory: past evidence no longer moves.</summary>
    public static string HistoryOf(string repo) => Path.Combine(repo, ".forward-factory", "history");

    public static List<Delta> Deltas(string? specFolder)
    {
        List<Delta> all = [];
        if (specFolder is null || !Directory.Exists(Path.Combine(specFolder, "specs"))) return all;
        foreach (var file in Pipeline.SpecFiles(Path.Combine(specFolder, "specs")))
        {
            var kind = "";
            foreach (var line in File.ReadLines(file))
                if (Regex.Match(line, @"^##\s+(ADDED|MODIFIED|REMOVED|RENAMED)\b", RegexOptions.IgnoreCase) is { Success: true } k) kind = k.Groups[1].Value.ToUpperInvariant();
                else if (kind != "" && Regex.Match(line, @"^(?:###\s+|\s*-\s*FROM:\s*`?###\s+)Requirement:\s*(.+?)`?\s*$", RegexOptions.IgnoreCase) is { Success: true } r) all.Add(new(kind, r.Groups[1].Value.Trim()));
        }
        return all;
    }

    /// <summary>The evidence of signed tickets, most recent first.</summary>
    public static List<Evidence> History(string repo)
    {
        var archive = HistoryOf(repo);
        if (!Directory.Exists(archive)) return [];
        List<Evidence> all = [];
        foreach (var f in Directory.EnumerateFiles(archive, EvidenceFile, SearchOption.AllDirectories))
            try { if (JsonSerializer.Deserialize<Evidence>(File.ReadAllText(f), Json.Options) is { } e) all.Add(e); } catch (JsonException) { }
        return [.. all.OrderByDescending(e => e.At)];
    }

    /// <summary>What the agent must know about the project before writing a spec. Short: it opens the detail only if it needs it.</summary>
    public static string Digest(string repo)
    {
        const int Max = 40;
        var history = History(repo);
        var known = Trace.Scenarios(Path.Combine(repo, "openspec")).GroupBy(s => s.Requirement).ToList();
        if (known.Count == 0) return "";
        var lines = known.Take(Max).Select(g =>
        {
            var past = history.FirstOrDefault(e => e.Items.Any(i => Key(i.Requirement) == Key(g.Key)));
            var items = past?.Items.Where(i => Key(i.Requirement) == Key(g.Key)).ToList() ?? [];
            var asked = items.Count(i => i.Source is "ticket" or "user" or "chat");
            return $"- \"{g.Key}\", {g.Count()} scenario(s)" + (past is null ? "" : $", ticket `{past.Ticket}`{(past.SignedBy is null ? "" : $" signed by {past.SignedBy}")}, {asked} asked by the user");
        });
        return $"""
            Project history: {history.Count} signed ticket(s), {known.Count} requirement(s) in force.
            {string.Join('\n', lines)}{(known.Count > Max ? $"\n- and {known.Count - Max} more in openspec/specs/" : "")}
            Before writing the spec, read in openspec/specs/ the requirements this ticket may touch, and in .forward-factory/history/<ticket>/ their
            provenance.json and evidence.json, to know who asked for them and what proves them. That folder is read-only for you. Changing one of them is a MODIFIED or REMOVED requirement, never a silent side effect. What the user asked for in a past ticket stands until they say otherwise.
            """;
    }

    static string Key(string s) => Regex.Replace(s.Replace("`", "").Trim(), @"\s+", " ").ToLowerInvariant();

    public static async Task<ImpactReport> Of(Store store, Pipeline pipeline, FactoryRun run)
    {
        var repo = store.Worktree(run);
        var history = History(repo);
        var touched = Deltas(pipeline.SpecFolder(run)).Where(d => d.Kind != "ADDED").Select(d =>
        {
            var last = history.FirstOrDefault(e => e.Items.Any(i => Key(i.Requirement) == Key(d.Requirement)));
            return new Touched(d.Kind, d.Requirement, last?.Title, last?.Items.Where(i => Key(i.Requirement) == Key(d.Requirement)).ToList() ?? []);
        }).ToList();
        var before = await Report.Tests(store, run, "tests-before.json");
        var after = await Report.Tests(store, run);
        var names = after.Select(t => t.Name).ToHashSet();
        var compared = before.Count > 0 && after.Count > 0;
        string[] edited = [];
        if (run.SpecCommit != "")
            edited = [.. (await Shell.GitOk(repo, "-c", "core.quotePath=false", "diff", "--name-only", "--no-renames", "--diff-filter=MD", run.BaseCommit, "--", ".", ":(exclude)openspec"))
                .Split('\n', StringSplitOptions.RemoveEmptyEntries).Where(f => Regex.IsMatch(f, @"test|spec\.", RegexOptions.IgnoreCase))];
        return new(touched,
            compared ? [.. before.Where(t => !names.Contains(t.Name)).Select(t => t.Name)] : [],
            compared ? [.. after.Where(t => t.Outcome != "passed" && before.Any(b => b.Name == t.Name && b.Outcome == "passed")).Select(t => t.Name)] : [],
            compared ? [.. names.Except(before.Select(b => b.Name)).Order()] : [], [.. edited], compared);
    }

    public static bool Any(ImpactReport i) => i.Requirements.Count + i.Gone.Count + i.Broken.Count + i.EditedTests.Count > 0;
}
