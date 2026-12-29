using System.Text.RegularExpressions;

namespace ForwardFactory;

/// <summary>A decision left to the user. To: null while it is still waiting.</summary>
public record Wait(string Kind, DateTimeOffset From, DateTimeOffset? To);

/// <summary>
/// The figures a manager reads across the tickets of this machine: what was delivered, how long it took,
/// what the gates stopped, and what waits for a person. Computed from the tickets themselves, nothing is stored twice.
/// </summary>
public static class Overview
{
    static double? Median(IEnumerable<double> values)
    {
        var s = values.Order().ToList();
        return s.Count == 0 ? null : s.Count % 2 == 1 ? s[s.Count / 2] : (s[s.Count / 2 - 1] + s[s.Count / 2]) / 2;
    }

    static double Waited(FactoryRun r, DateTimeOffset end) => r.Waits.Sum(w => Math.Max(0, ((w.To ?? end) - w.From).TotalMinutes));

    /// <summary>Where a ticket went: after the request, after the approval, at the end.</summary>
    static string Path(FactoryRun r)
    {
        var stopped = r.Status is RunStatus.Failed or RunStatus.Stopped;
        if (r.SpecCommit == "") return r.Status == RunStatus.AwaitingSpec ? "awaiting" : stopped ? "stopped" : "spec";
        var end = r.Signature is not null ? r.Conditions.Count > 0 ? "condition" : "signed" : r.Status == RunStatus.AwaitingProof ? "tosign" : null;
        if (end is null) return "approved|" + (stopped ? "halted" : "working");
        return $"approved|{(r.Iterations.Count > 0 && !r.Iterations[0].Green ? "fixed" : "first")}|{end}";
    }

    /// <summary>"security (1 part(s) not verified)" and "hidden acceptance tests 3/4" are one gate each.</summary>
    static string Gate(string check)
    {
        var name = Regex.Replace(check.Split(" (")[0].Split(':')[0], @"\s+\d+/\d+$", "").Trim();
        if (name.StartsWith("holdout")) name = "hidden acceptance tests";
        return name.Length == 0 ? "Other" : char.ToUpperInvariant(name[0]) + name[1..];
    }

    /// <summary>A project is a repository, its tickets are the stories delivered into it. repo: one project, "*" for all those of this machine, nothing for the one worked on last.</summary>
    public static object Read(IEnumerable<(FactoryRun Run, bool Chat)> tickets, int days, string? repo)
    {
        days = days is 7 or 90 ? days : 30;
        var known = tickets.Where(t => Directory.Exists(t.Run.Repo)).ToList();
        var projects = known.Select(t => t.Run.Repo).Distinct().Order().Select(p => new { repo = p, name = System.IO.Path.GetFileName(p) }).ToList();
        if (repo != "*" && !projects.Any(p => p.repo == repo)) repo = known.OrderByDescending(t => t.Run.CreatedAt).FirstOrDefault().Run?.Repo;
        var all = known.Where(t => repo is null or "*" || t.Run.Repo == repo).ToList();
        var now = DateTimeOffset.Now;
        var since = now.AddDays(-days);
        List<FactoryRun> Delivered(DateTimeOffset from, DateTimeOffset to) => [.. all.Select(t => t.Run).Where(r => r.Signature is { } s && s.At >= from && s.At < to)];
        var cur = Delivered(since, now.AddMinutes(1));
        var old = Delivered(since.AddDays(-days), since);
        static double? Lead(List<FactoryRun> l) => Median(l.Select(r => (r.Signature!.At - r.CreatedAt).TotalMinutes));
        static double? First(List<FactoryRun> l) => l.Where(r => r.Iterations.Count > 0).ToList() is { Count: > 0 } run ? 100.0 * run.Count(r => r.Iterations[0].Green) / run.Count : null;
        var timed = cur.Where(r => r.Timed).ToList();
        var lead = timed.Sum(r => (r.Signature!.At - r.CreatedAt).TotalMinutes);
        var opened = all.Select(t => t.Run).Where(r => r.CreatedAt >= since).ToList();

        string? Kind(FactoryRun r) => r.Status switch
        {
            RunStatus.AwaitingSpec => "spec", RunStatus.AwaitingProof => "proof",
            RunStatus.Failed when r.SpecCommit != "" && r.Iterations.Count > 0 && r.Signature is null => "stuck", _ => null,
        };
        object Row(FactoryRun r, bool chat) => new
        {
            r.Id, r.Title, r.Reference, project = System.IO.Path.GetFileName(r.Repo), r.Stage, r.Status, kind = Kind(r), chat, r.Scenarios, r.Proven, r.CreatedAt,
            reds = r.RedsSinceReturn, since = r.Waits.LastOrDefault(w => w.To is null)?.From,
        };
        return new
        {
            days, projects, repo = repo == "*" ? null : repo, total = all.Count,
            delivered = cur.Count, deliveredBefore = old.Count,
            lead = Lead(cur), leadBefore = Lead(old),
            first = First(cur), firstBefore = First(old),
            scenarios = cur.Sum(r => r.Scenarios), proven = cur.Sum(r => r.Proven), conditions = cur.Sum(r => r.Conditions.Count),
            waitShare = lead > 0 ? 100 * timed.Sum(r => Waited(r, r.Signature!.At)) / lead : (double?)null,
            paths = opened.GroupBy(Path).ToDictionary(g => g.Key, g => g.Count()),
            gates = all.SelectMany(t => t.Run.Iterations).Where(i => i.StartedAt >= since).SelectMany(i => i.Checks).Where(c => !c.Ok)
                .GroupBy(c => Gate(c.Name)).Select(g => new { name = g.Key, count = g.Count() }).OrderByDescending(g => g.count).ThenBy(g => g.name).Take(8),
            time = timed.OrderBy(r => r.Signature!.At).TakeLast(10).Select(r => new
            {
                r.Title, at = r.Signature!.At, wait = Waited(r, r.Signature.At), agent = Math.Max(0, (r.Signature.At - r.CreatedAt).TotalMinutes - Waited(r, r.Signature.At)),
            }),
            waiting = all.Where(t => Kind(t.Run) is not null).OrderBy(t => t.Run.CreatedAt).Take(6).Select(t => Row(t.Run, t.Chat)),
            open = all.Where(t => t.Run.Status is RunStatus.Queued or RunStatus.Running or RunStatus.AwaitingSpec or RunStatus.AwaitingProof || Kind(t.Run) == "stuck")
                .OrderByDescending(t => t.Run.CreatedAt).Take(12).Select(t => Row(t.Run, t.Chat)),
        };
    }
}
