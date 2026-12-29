using System.Text.Json;

namespace ForwardFactory;

/// <summary>The project end to end, read from the repo and the factory state. Nothing more is stored: the Markdown and the committed evidence are authoritative.</summary>
public static class Project
{
    static string Key(string s) => s.Replace("`", "").Trim().ToLowerInvariant();

    public static async Task<object> Read(string repo, params Store[] stores)
    {
        bool Same(FactoryRun r) => string.Equals(Path.GetFullPath(r.Repo), Path.GetFullPath(repo), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        var runs = stores.SelectMany(s => s.Runs.Where(Same).Select(r => (Store: s, Run: r))).OrderByDescending(x => x.Run.CreatedAt).ToList();
        var history = Impact.History(repo);
        var (last, tests) = (runs.FirstOrDefault(), new List<TestResult>());
        SecurityReport? security = null;
        // The last check that reported results; failing that, the baseline taken when the ticket opened: the existing software.
        foreach (var (s, r) in runs)
        {
            if (tests.Count == 0) tests = await Report.Tests(s, r);
            if (tests.Count == 0) tests = await Report.Tests(s, r, "tests-before.json");
            security ??= await Report.LoadSecurity(s, r);
        }
        var business = history.SelectMany(e => e.Items).SelectMany(i => i.Tests).ToHashSet();
        FactoryConfig? cfg = null;
        try { cfg = FactoryConfig.Load(repo); } catch (FactoryException) { }

        var open = last.Run is { Status: not (RunStatus.Ready or RunStatus.Published or RunStatus.Stopped) } ? last : default;
        return new
        {
            requirements = Trace.Scenarios(Path.Combine(repo, "openspec")).GroupBy(s => s.Requirement).Select(g =>
            {
                var proof = history.FirstOrDefault(e => e.Items.Any(i => Key(i.Requirement) == Key(g.Key)));
                var names = proof?.Items.Where(i => Key(i.Requirement) == Key(g.Key)).SelectMany(i => i.Tests).Distinct().ToList() ?? [];
                return new
                {
                    name = g.Key, rule = g.First().Rule, ticket = proof?.Title, proof?.SignedBy, proof?.At,
                    scenarios = g.Select(s => new { s.Name, s.Steps }), tests = names.Select(n => new { name = n, outcome = tests.FirstOrDefault(t => t.Name == n)?.Outcome ?? "missing" }),
                };
            }),
            tests = tests.Select(t => new { t.Name, t.Outcome, t.Seconds, t.Message, business = business.Contains(t.Name) }),
            security,
            zones = cfg?.Zones ?? [], defaultZone = cfg?.DefaultZone, golden = (await TestCases.Load(repo, cfg))?.Cases.Count ?? 0,
            tickets = history.Select(e => new { e.Ticket, e.Title, e.At, e.SignedBy, conditions = e.Conditions ?? [], scenarios = e.Items.Count, tests = e.Items.SelectMany(i => i.Tests).Distinct().Count() }),
            open = open.Run is null ? null : new { open.Run.Id, open.Run.Title, open.Run.Status, chat = open.Run.Engine == Engines.Ide, impact = await Impact.Of(open.Store, new Pipeline(open.Store, null!, null!), open.Run), deltas = Impact.Deltas(new Pipeline(open.Store, null!, null!).SpecFolder(open.Run)) },
        };
    }

    /// <summary>The signed report of a ticket. The name comes from the browser: it must be one of those in the repo.</summary>
    public static string? ReportOf(string repo, string ticket) =>
        Impact.History(repo).Any(e => e.Ticket == ticket) && Path.Combine(Impact.HistoryOf(repo), ticket, Report.FileName) is var f && File.Exists(f) ? f : null;
}
