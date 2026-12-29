using System.Text.Json;
using System.Text.RegularExpressions;

namespace ForwardFactory;

public record SpecScenario(string Requirement, string Rule, string Name, List<string> Steps);

/// <summary>The link from a scenario to the design, the code and its tests. Written by the agent in .factory/trace.json, verified by the factory.</summary>
public record TraceItem(string Requirement, string Scenario, string? Design, List<string>? Code, List<string>? Tests, string? Manual);
public record TraceFile(List<TraceItem>? Scenarios, List<string>? Setup, string? Start);

public static class Trace
{
    /// <summary>Given to the agent when it is about to code, and repeated when the file is missing.</summary>
    public const string Format = """
        Write `.factory/trace.json`: it links every scenario of the spec to what implements and proves it. The factory checks it.
        {
          "setup": ["commands a tester runs once, from a fresh clone, to build the software"],
          "start": "command that starts the software, or null if each manual test has its own",
          "scenarios": [{
            "requirement": "exact requirement name", "scenario": "exact scenario name",
            "design": "one sentence: the design choice that covers it",
            "code": ["path/to/file.ext: Class.Method"],
            "tests": ["Namespace.Class.TestMethod, as the test tool names it"],
            "manual": "exact command or clicks with which a person checks this scenario by hand"
          }]
        }
        Every scenario needs at least one code entry and one test that really proves it. Write "design" and "manual" in the language of the ticket.
        """;

    public static List<SpecScenario> Scenarios(string? specFolder)
    {
        List<SpecScenario> all = [];
        if (specFolder is null || !Directory.Exists(Path.Combine(specFolder, "specs"))) return all;
        foreach (var file in Pipeline.SpecFiles(Path.Combine(specFolder, "specs")))
        {
            string req = "", rule = ""; SpecScenario? at = null; var fence = false;
            foreach (var line in File.ReadLines(file))
            {
                if (line.TrimStart().StartsWith("```")) fence = !fence;
                else if (!fence && Regex.Match(line, @"^###\s+Requirement:\s*(.+)$", RegexOptions.IgnoreCase) is { Success: true } r) { req = r.Groups[1].Value.Trim(); rule = ""; at = null; continue; }
                else if (!fence && Regex.Match(line, @"^####\s+Scenario:\s*(.+)$", RegexOptions.IgnoreCase) is { Success: true } s) { all.Add(at = new(req, rule.Trim(), s.Groups[1].Value.Trim(), [])); continue; }
                else if (!fence && Regex.IsMatch(line, @"^#{1,3}\s")) { req = ""; at = null; continue; }
                if (line.Trim().Length == 0 || req == "") continue;
                if (at is null) rule += line.Trim() + " ";
                else if (at.Steps.Count > 0 && !Regex.IsMatch(line, @"^\s*[-*]\s")) at.Steps[^1] += " " + line.Trim();
                else at.Steps.Add(Regex.Replace(line.Trim(), @"^[-*]\s+", ""));
            }
        }
        return all;
    }

    static string Key(string s) => Regex.Replace(s.Replace("`", "").Trim(), @"\s+", " ").ToLowerInvariant();

    public static TraceItem? For(TraceFile? trace, SpecScenario s) =>
        trace?.Scenarios?.FirstOrDefault(i => Key(i.Scenario ?? "") == Key(s.Name) && Key(i.Requirement ?? "") == Key(s.Requirement));

    /// <summary>A cited test can stand for several: one per data set.</summary>
    public static List<TestResult> Matching(string cited, List<TestResult> results)
    {
        var name = cited.Trim().Replace("()", "");
        // Often cited with its file in front, as in "test/cli.test.js: TC01" or "test/cli.test.js > TC01": the test is the same.
        var bareName = Regex.Replace(name, @"^[\w./\\-]+\.\w{1,4}\s*(?:::|:|>|#)\s*", "");
        return Named(name) is { Count: > 0 } exact || bareName == name || bareName == "" ? Named(name) : Named(bareName);
        List<TestResult> Named(string name) => [.. results.Where(r =>
        {
            var full = r.Name.Replace("()", "");
            var bare = Regex.Match(full, @"^[^(\[]*").Value.Trim();
            return full == name || bare == name || bare.EndsWith("." + name) || bare.EndsWith("::" + name);
        })];
    }

    public static async Task<(TraceFile? Trace, string? Problem)> Load(string file)
    {
        if (!File.Exists(file)) return (null, ".factory/trace.json is missing.");
        try { return (JsonSerializer.Deserialize<TraceFile>(await File.ReadAllTextAsync(file), Json.Options), null); }
        catch (JsonException ex) { return (null, $".factory/trace.json is not valid: {ex.Message}"); }
    }

    /// <summary>Every scenario of the spec must cite code that exists and tests that the factory saw pass.</summary>
    public static Check Verify(List<SpecScenario> spec, TraceFile? trace, string? problem, List<TestResult> results, string repo, bool red = false)
    {
        List<string> bad = problem is null ? [] : [problem];
        if (trace is not null)
            foreach (var s in spec)
            {
                var at = $"\"{s.Requirement}\" / \"{s.Name}\"";
                if (For(trace, s) is not { } item) { bad.Add($"{at}: not in trace.json."); continue; }
                if (item.Code is not { Count: > 0 }) bad.Add($"{at}: no code cited.");
                foreach (var c in item.Code ?? [])
                    if (!Exists(repo, c)) bad.Add($"{at}: the file of \"{c}\" does not exist.");
                if (item.Tests is not { Count: > 0 }) bad.Add($"{at}: no test proves it.");
                if (results.Count == 0) continue;
                foreach (var t in item.Tests ?? [])
                {
                    var runs = Matching(t, results);
                    if (runs.Count == 0) bad.Add($"{at}: the test \"{t}\" did not run.");
                    else if (!red && runs.Any(r => r.Outcome != "passed")) bad.Add($"{at}: the test \"{t}\" did not pass.");
                }
            }
        // Without the real names, the agent guesses and burns a round each time.
        if (bad.Any(b => b.EndsWith("did not run.")))
            bad = [.. bad.Take(30), "The tests that ran, to cite exactly as written here:\n" + string.Join('\n', results.Select(r => "- " + Regex.Match(r.Name, @"^[^(\[]*").Value.Trim()).Distinct().Take(80))];
        // A tool that does not name its tests does not block the ticket, but the report says so.
        var name = results.Count == 0 ? "traceability (this test tool does not name its tests, links not verified)" : "traceability";
        return new(name, bad.Count == 0, 0, bad.Count == 0 ? "" : string.Join('\n', bad.Take(31)) + "\n\n" + Format);
    }

    static bool Exists(string repo, string cited)
    {
        var path = Regex.Match(cited.Trim(), @"^[^:#]+").Value.Trim();
        var full = Path.GetFullPath(path.Length == 0 ? "." : path, repo);
        return full.StartsWith(Path.GetFullPath(repo) + Path.DirectorySeparatorChar) && File.Exists(full);
    }
}
