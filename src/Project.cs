using System.Text.Json;

namespace DarkFactory;

/// <summary>Le projet de bout en bout, lu dans le repo et dans l'état de l'usine. Rien n'est stocké en plus : le Markdown et les preuves commitées font foi.</summary>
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
        // Le dernier contrôle qui a parlé ; à défaut, la base relevée à l'ouverture du ticket : c'est l'existant.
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
            zones = cfg?.Zones ?? [], defaultZone = cfg?.DefaultZone, golden = cfg?.Holdout is not null,
            tickets = history.Select(e => new { e.Ticket, e.Title, e.At, e.SignedBy, scenarios = e.Items.Count, tests = e.Items.SelectMany(i => i.Tests).Distinct().Count() }),
            open = open.Run is null ? null : new { open.Run.Id, open.Run.Title, open.Run.Status, chat = open.Run.Engine == Engines.Ide, impact = await Impact.Of(open.Store, new Pipeline(open.Store, null!, null!), open.Run), deltas = Impact.Deltas(new Pipeline(open.Store, null!, null!).SpecFolder(open.Run)) },
        };
    }

    /// <summary>Le rapport signé d'un ticket archivé. Le nom vient du navigateur : il doit être l'un de ceux du repo.</summary>
    public static string? ReportOf(string repo, string ticket)
    {
        var archive = Path.Combine(repo, "openspec", "changes", "archive");
        return !Directory.Exists(archive) ? null : Directory.EnumerateDirectories(archive).Where(d => Path.GetFileName(d).EndsWith("-" + ticket) || Path.GetFileName(d) == ticket)
            .Select(d => Path.Combine(d, Report.FileName)).FirstOrDefault(File.Exists);
    }
}
