using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Enumeration;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ForwardFactory;

public partial class Pipeline(Store store, Agent agent, Engines engines)
{
    readonly SemaphoreSlim _slot = new(1);
    readonly ConcurrentDictionary<string, CancellationTokenSource> _active = new();

    // ---------- commands of the interface ----------

    public FactoryRun Create(NewTicket t)
    {
        if (string.IsNullOrWhiteSpace(t.Title) || string.IsNullOrWhiteSpace(t.Description))
            throw new FactoryException("Title and description are required.");
        if (!Directory.Exists(t.Repo)) throw new FactoryException($"Folder not found: {t.Repo}");
        FactoryConfig.Load(t.Repo);
        var engine = engines.Current() ?? throw new FactoryException("No engine installed. Open Installation.");
        var run = new FactoryRun
        {
            Id = NewId(t.Title),
            Repo = Path.GetFullPath(t.Repo), Title = t.Title.Trim(), Description = t.Description.Trim(),
            Kind = t.Kind, AllowTestChanges = t.AllowTestChanges, Engine = engine.Id, Timed = true,
        };
        store.Save(run);
        Start(run, async ct => { await Prepare(run, ct); await WriteSpec(run, null, ct); });
        return run;
    }

    public void Approve(FactoryRun run)
    {
        Require(run, RunStatus.AwaitingSpec);
        Start(run, async ct =>
        {
            var wt = store.Worktree(run);
            await Commit(run, wt, $"spec: {run.Title}");
            run.SpecCommit = await Shell.GitOk(wt, "rev-parse", "HEAD");
            await Loop(run, null, ct);
        });
    }

    /// <summary>The human accepts the evidence: the signed report goes with the spec into the final commit.</summary>
    public async Task Sign(FactoryRun run, string name, string? condition = null)
    {
        Require(run, RunStatus.AwaitingProof);
        if (string.IsNullOrWhiteSpace(name)) throw new FactoryException("Write your name to sign.");
        run.Signature = new(name.Trim(), DateTimeOffset.Now, "the Forward Factory page", condition?.Trim());
        await Finish(run, store.Worktree(run), default);
        store.Save(run);
    }

    /// <summary>The human refuses the evidence: back to the code, with their remark.</summary>
    public void Return(FactoryRun run, string reason)
    {
        Require(run, RunStatus.AwaitingProof);
        if (string.IsNullOrWhiteSpace(reason)) throw new FactoryException("Say what is wrong with the evidence.");
        run.Returns.Add(new(reason.Trim(), DateTimeOffset.Now));
        run.GreenTree = null;
        Start(run, ct => Loop(run, Prompts.Returned + reason.Trim(), ct));
    }

    public void Revise(FactoryRun run, string comment)
    {
        Require(run, RunStatus.AwaitingSpec);
        if (string.IsNullOrWhiteSpace(comment)) throw new FactoryException("Say what must be corrected in the spec.");
        run.UserRemarks += comment + "\n";
        Start(run, ct => WriteSpec(run, comment, ct));
    }

    public void Stop(FactoryRun run) { if (_active.TryGetValue(run.Id, out var cts)) cts.Cancel(); }

    public async Task<FactoryRun> Publish(FactoryRun run)
    {
        Require(run, RunStatus.Ready);
        var wt = store.Worktree(run);
        if (!(await Shell.Git(wt, "remote", "get-url", "origin")).Ok)
            throw new FactoryException($"No remote named origin. The branch {run.Branch} is ready locally.");
        await Shell.GitOk(wt, "push", "-u", "origin", run.Branch);
        var body = Path.Combine(store.Dir(run), "pr.md");
        await File.WriteAllTextAsync(body, PrBody(run));
        var pr = await Shell.Exec(new("gh", []), ["pr", "create", "--base", run.Target, "--head", run.Branch, "--title", run.Title, "--body-file", body], wt, null, default);
        if (!pr.Ok) throw new FactoryException($"Branch pushed, but gh did not create the PR: {pr.Output.Trim()}");
        run.PrUrl = UrlRegex().Match(pr.Output).Value;
        run.Status = RunStatus.Published;
        store.Save(run);
        return run;
    }

    static void Require(FactoryRun run, RunStatus s)
    {
        if (run.Status != s) throw new FactoryException($"Action not possible: the ticket is in state {run.Status}.");
    }

    void Start(FactoryRun run, Func<CancellationToken, Task> work)
    {
        var cts = new CancellationTokenSource();
        if (!_active.TryAdd(run.Id, cts)) throw new FactoryException("This ticket is already running.");
        run.Status = RunStatus.Queued;
        store.Save(run);
        _ = Task.Run(async () =>
        {
            var entered = false;
            try
            {
                await _slot.WaitAsync(cts.Token);
                entered = true;
                run.Status = RunStatus.Running;
                store.Save(run);
                await work(cts.Token);
            }
            catch (OperationCanceledException) { End(run, RunStatus.Stopped, "Stopped on request."); }
            catch (Exception ex) { End(run, RunStatus.Failed, ex is FactoryException ? ex.Message : ex.ToString()); }
            finally
            {
                if (entered) _slot.Release();
                _active.TryRemove(run.Id, out _);
                store.Save(run);
            }
        });
    }

    void End(FactoryRun run, RunStatus status, string? error = null)
    {
        run.Status = status;
        run.Error = error;
        run.FinishedAt = DateTimeOffset.Now;
        store.Log(run, error is null ? $"■ {status}" : $"■ {status} : {error}");
    }

    void Enter(FactoryRun run, Stage stage)
    {
        run.Stage = stage;
        store.Log(run, $"== {stage}");
        store.Save(run);
    }

    // ---------- steps ----------

    async Task Prepare(FactoryRun run, CancellationToken ct)
    {
        Enter(run, Stage.Prepare);
        if (Shell.OpenSpec() is null) throw new FactoryException("OpenSpec not found in the PATH. Run setup.ps1.");
        run.BaseBranch = await Shell.GitOk(run.Repo, "rev-parse", "--abbrev-ref", "HEAD");
        run.TargetBranch = await TargetOf(run.Repo, run.BaseBranch);
        run.BaseCommit = await Shell.GitOk(run.Repo, "rev-parse", "HEAD");
        if (!(await Shell.Git(run.Repo, "cat-file", "-e", "HEAD:openspec/config.yaml")).Ok)
            throw new FactoryException("OpenSpec is not committed in this repo. Commit the result of setup.ps1, then run again.");

        var wt = store.Worktree(run);
        Directory.CreateDirectory(Path.GetDirectoryName(wt)!);
        await Shell.GitOk(run.Repo, "worktree", "add", "-b", run.Branch, wt, run.BaseCommit);
        TestCases.Attach(run.Repo, wt, run.Description);
        await ExcludeFactoryDir(wt);

        // A red baseline would make the agent repair failures unrelated to the ticket.
        var failed = (await RunSensors(run, FactoryConfig.Load(run.Repo), ct, true)).FirstOrDefault(c => !c.Ok);
        await IgnoreLeftovers(wt);
        // Software that does not exist yet has nothing to break.
        if (failed is not null && run.Kind != TicketKind.NewSoftware) throw new FactoryException($"The baseline is already red before any change (sensor '{failed.Name}'). Fix it first.\n{failed.Detail}");
    }

    public static async Task ExcludeFactoryDir(string dir)
    {
        var exclude = await Shell.GitOk(dir, "rev-parse", "--path-format=absolute", "--git-path", "info/exclude");
        Directory.CreateDirectory(Path.GetDirectoryName(exclude)!);
        if (!File.Exists(exclude) || !File.ReadLines(exclude).Contains(".factory/")) await File.AppendAllTextAsync(exclude, "\n.factory/\n");
    }

    /// <summary>
    /// The checks have just run on a clean tree: the new files are their leftovers (binaries, caches).
    /// They are ignored locally, without touching the repo's .gitignore, otherwise they would pass for the agent's work.
    /// </summary>
    public static async Task IgnoreLeftovers(string dir)
    {
        var status = (await Shell.GitOk(dir, "-c", "core.quotePath=false", "status", "--porcelain", "-z")).Split('\0', StringSplitOptions.RemoveEmptyEntries);
        var left = status.Where(l => l.StartsWith("?? ")).Select(l => l[3..]).ToList();
        if (left.Count == 0) return;
        string[] anywhere = ["__pycache__", ".pytest_cache", "node_modules", "obj"];
        var patterns = left.Select(f => f.Split('/').FirstOrDefault(anywhere.Contains) is { } name ? name + "/" : "/" + f).Distinct();
        var exclude = await Shell.GitOk(dir, "rev-parse", "--path-format=absolute", "--git-path", "info/exclude");
        await File.AppendAllTextAsync(exclude, string.Join('\n', patterns) + "\n");
    }

    /// <summary>On existing software, the factory's files live on their own branch: the main one stays untouched until the PR.</summary>
    public const string SetupBranch = "forward-factory/setup";

    /// <summary>The same branch, when the product was called Dark Factory. Renamed once, when the application starts.</summary>
    public const string OldSetupBranch = "dark-factory/setup";

    public static async Task RenameSetupBranch(string repo)
    {
        if (!Directory.Exists(repo) || !(await Shell.Git(repo, "rev-parse", "-q", "--verify", "refs/heads/" + OldSetupBranch)).Ok) return;
        if (!(await Shell.Git(repo, "branch", "-m", OldSetupBranch, SetupBranch)).Ok) return;
        if (await Shell.Git(repo, "config", "dark-factory.target") is { Ok: true } t) await Shell.Git(repo, "config", "forward-factory.target", t.Output.Trim());
    }

    /// <summary>The branch the PR targets.</summary>
    public static async Task<string> TargetOf(string repo, string branch) =>
        branch == SetupBranch && await Shell.Git(repo, "config", "forward-factory.target") is { Ok: true } t ? t.Output.Trim() : "";

    /// <summary>Once the factory is merged into the main branch, tickets start from that one again.</summary>
    public static async Task LeaveSetupBranch(string repo)
    {
        var at = (await Shell.Git(repo, "rev-parse", "--abbrev-ref", "HEAD")).Output.Trim();
        var target = await TargetOf(repo, at);
        if (target == "" || !(await Shell.Git(repo, "cat-file", "-e", target + ":factory.json")).Ok || (await Shell.Git(repo, "status", "--porcelain")).Output.Trim() != "") return;
        await Shell.Git(repo, "switch", target);
    }

    /// <summary>The last finished ticket of this repo, if its work is not yet in the branch the next one will start from.</summary>
    public static async Task<FactoryRun?> Unmerged(IEnumerable<FactoryRun> runs, string repo)
    {
        var same = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var last = runs.Where(r => r.Status == RunStatus.Ready && string.Equals(Path.GetFullPath(r.Repo), Path.GetFullPath(repo), same)).MaxBy(r => r.CreatedAt);
        if (last is null || !(await Shell.Git(repo, "rev-parse", "--verify", "-q", last.Branch)).Ok) return null;
        return (await Shell.Git(repo, "merge-base", "--is-ancestor", last.Branch, last.BaseBranch)).Ok ? null : last;
    }

    /// <summary>Only when the user asks, and locally. A conflict cancels everything.</summary>
    public static async Task Merge(FactoryRun run, string repo)
    {
        if ((await Shell.GitOk(repo, "rev-parse", "--abbrev-ref", "HEAD")) != run.BaseBranch) throw new FactoryException($"First switch the repo to {run.BaseBranch}, then try again.");
        var merge = await Shell.Git(repo, "merge", "--no-ff", "-m", $"merge: {run.Title}", run.Branch);
        if (merge.Ok) { await KeepHistory(repo); return; }
        await Shell.Git(repo, "merge", "--abort");
        throw new FactoryException($"Merging '{run.Title}' failed, nothing changed. Do it by hand.\n{merge.Output.Trim()}");
    }

    /// <summary>A ticket finished when the product was called Dark Factory brings its evidence under the old name.</summary>
    static async Task KeepHistory(string repo)
    {
        var old = Path.Combine(repo, ".dark-factory", "history");
        if (!Directory.Exists(old)) return;
        Directory.CreateDirectory(Impact.HistoryOf(repo));
        foreach (var name in Directory.GetDirectories(old).Select(d => Path.GetFileName(d)!).Where(n => !Directory.Exists(Path.Combine(Impact.HistoryOf(repo), n))))
            await Shell.GitOk(repo, "mv", $".dark-factory/history/{name}", $".forward-factory/history/{name}");
        await Shell.GitOk(repo, "commit", "-q", "--amend", "--no-edit");
    }

    /// <summary>Verdict of the goldfish: null if it gave none.</summary>
    public static bool? Ready(string review) => Regex.Matches(review, @"^\W*VERDICT:\s*(READY|GAPS)\b", RegexOptions.Multiline | RegexOptions.IgnoreCase).LastOrDefault()?.Groups[1].Value.ToUpperInvariant() switch { "READY" => true, "GAPS" => false, _ => null };

    async Task WriteSpec(FactoryRun run, string? comment, CancellationToken ct)
    {
        Enter(run, Stage.Spec);
        var cfg = FactoryConfig.Load(run.Repo);
        var wt = store.Worktree(run);
        string? problem = null;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            await agent.Ask(run, cfg, "spec", Prompts.Spec(run, comment, problem) + "\n" + Impact.Digest(wt), cfg.Models.Spec, false, ct);
            await RestoreOutsideOpenSpec(run, wt);
            var v = await Shell.Exec(Shell.OpenSpec()!, ["validate", run.Id, "--type", "change", "--strict", "--no-interactive"], wt, l => store.Log(run, "  " + l), ct);
            if (v.Ok && run.Kind == TicketKind.NewSoftware && !File.Exists(Path.Combine(wt, "openspec", "changes", run.Id, "brief.md")))
                v = new(1, Prompts.Framing(run.Id));
            if (v.Ok && Provenance.Problem(run, Path.Combine(wt, "openspec", "changes", run.Id)) is { } origin) v = new(1, origin);
            if (v.Ok && TestCases.Problem(run, Path.Combine(wt, "openspec", "changes", run.Id)) is { } forgotten) v = new(1, forgotten);
            if (v.Ok && TestPlan.Problem(run.Id, Path.Combine(wt, "openspec", "changes", run.Id)) is { } plan) v = new(1, plan);
            if (v.Ok)
            {
                Enter(run, Stage.SpecReview);
                run.SpecReview = Agent.Tail(await agent.Ask(run, cfg, "goldfish", Prompts.Goldfish(run), cfg.Models.Review, true, ct), 4000);
                run.SpecReviews++;
                // A single round trip: after that, the human judges what is left.
                if (Ready(run.SpecReview) == false && attempt == 0) { Enter(run, Stage.Spec); problem = Prompts.Gaps + run.SpecReview; continue; }
                run.Stage = Stage.Approve;
                run.Status = RunStatus.AwaitingSpec;
                store.Log(run, "⏸ spec valid, waiting for your approval");
                return;
            }
            problem = v.Output;
        }
        throw new FactoryException($"The spec does not pass openspec validate after three attempts.\n{Agent.Tail(problem!, 1000)}");
    }

    async Task Loop(FactoryRun run, string? feedback, CancellationToken ct)
    {
        var cfg = FactoryConfig.Load(run.Repo);
        var wt = store.Worktree(run);

        for (var n = 1; n <= cfg.MaxIterations; n++)
        {
            var it = new Iteration { Number = run.Iterations.Count + 1 };
            run.Iterations.Add(it);

            Enter(run, Stage.Code);
            await agent.Ask(run, cfg, "code", Prompts.Code(run, feedback), cfg.Models.Code, false, ct);

            Enter(run, Stage.Sensors);
            var violations = await RestoreLocked(run, cfg, wt);
            if (violations.Count > 0) it.Checks.Add(new($"locks: {violations.Count} file(s) restored", true, 0, string.Join(", ", violations)));
            it.Checks.AddRange(await Gates(run, cfg, ct));
            await Report.Write(store, this, run);
            store.Save(run);
            if (Runnable(cfg, it.Checks) && await TestCases.Load(run.Repo, cfg) is { } hidden)
            {
                Enter(run, Stage.Holdout);
                var h = await TestCases.Replay(store, run, hidden, ct);
                it.Checks.Add(h);
                store.Save(run);
            }
            if (Red(it) is { } red) { feedback = red; continue; }

            Enter(run, Stage.Review);
            await Shell.GitOk(wt, "add", "-A");
            await File.WriteAllTextAsync(Path.Combine(wt, ".factory", "diff.patch"), await Shell.GitOk(wt, "diff", "--cached", run.SpecCommit), ct);
            var sw = Stopwatch.StartNew();
            // The second review looks at the corrections, not at everything again.
            var before = run.ReviewedTree;
            run.ReviewedTree = await Shell.GitOk(wt, "write-tree");
            var again = before is not null && File.Exists(Path.Combine(wt, ".factory", Prompts.Previous));
            if (again) await File.WriteAllTextAsync(Path.Combine(wt, ".factory", Prompts.Since), await Shell.GitOk(wt, "diff", before!, run.ReviewedTree), ct);
            var review = await agent.Ask(run, cfg, "review", Prompts.Review(run) + (again ? Prompts.Again : ""), cfg.Models.Review, true, ct);
            if (Verdict(review) is null) run.ReviewedTree = before;
            else await File.WriteAllTextAsync(Path.Combine(wt, ".factory", Prompts.Previous), review, ct);
            var verdict = Verdict(review);
            run.ReviewSummary = Agent.Tail(review, 4000);
            it.Checks.Add(new("review", verdict == "PASS", sw.Elapsed.TotalSeconds, verdict is null ? "The reviewer gave no verdict." : run.ReviewSummary));
            store.Save(run);
            if (verdict != "PASS") { feedback = "Independent review rejected the change:\n" + run.ReviewSummary; continue; }

            it.Green = true;
            run.GreenTree = await Shell.GitOk(wt, "write-tree");
            run.Stage = Stage.Sign;
            run.Status = RunStatus.AwaitingProof;
            await Report.Write(store, this, run);
            store.Log(run, "⏸ everything is green, the evidence is waiting for your signature");
            return;
        }
        throw new FactoryException($"Still red after {cfg.MaxIterations} iterations. The worktree is kept: {wt}");
    }

    async Task Finish(FactoryRun run, string wt, CancellationToken ct)
    {
        Enter(run, Stage.Publish);
        // The signed report goes into the same commit as the code: the evidence follows it.
        await Report.Write(store, this, run, Path.Combine(Impact.HistoryOf(wt), run.Id));
        var archive = await Shell.Exec(Shell.OpenSpec()!, ["archive", run.Id, "--yes"], wt, l => store.Log(run, "  " + l), ct);
        if (!archive.Ok) store.Log(run, "⚠ OpenSpec archiving failed, do it by hand before the merge");
        await Commit(run, wt, $"feat: {run.Title}");
        await File.WriteAllTextAsync(Path.Combine(store.Dir(run), "final.diff"), await Shell.GitOk(wt, "diff", run.BaseCommit, "HEAD", "--", ".", ":(exclude)openspec"), ct);
        End(run, RunStatus.Ready);
    }

    // ---------- sensors and guardrails ----------

    /// <summary>The files the ticket touched, even if not committed yet.</summary>
    static async Task<string[]> Touched(FactoryRun run, string repo)
    {
        var diff = await Shell.GitOk(repo, "-c", "core.quotePath=false", "diff", "--name-only", "--no-renames", run.BaseCommit);
        var fresh = await Shell.GitOk(repo, "-c", "core.quotePath=false", "ls-files", "--others", "--exclude-standard");
        return [.. (diff + "\n" + fresh).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct()];
    }

    /// <summary>Everything a check verifies, from the cheapest gate to the most expensive. A red build or test spares the security audit only.</summary>
    public async Task<List<Check>> Gates(FactoryRun run, FactoryConfig cfg, CancellationToken ct)
    {
        var repo = store.Worktree(run);
        var touched = await Touched(run, repo);
        List<Check> checks = [];
        Report.FreshResults(store, run);
        if (Zones.Verify(cfg, repo, touched) is { } zones) { checks.Add(zones); if (!zones.Ok) return checks; }
        checks.AddRange(await RunSensors(run, cfg, ct));
        var red = checks.FindIndex(c => !c.Ok);
        var quality = await TestQuality.Audit(repo, run, cfg, touched);
        await Report.SaveQuality(store, run, quality);
        checks.Add(TestQuality.Judge(quality));
        if (red >= 0)
        {
            // Each problem kept for the next check costs the agent a whole round: what can be known now is said now.
            checks.Add(await Report.Trace(store, this, run, checks[red].Name == cfg.Sensors[^1].Name));
            return [.. checks.Where((c, i) => i <= red || !c.Ok)];
        }
        var sw = Stopwatch.StartNew();
        var audit = await Security.Audit(repo, cfg, touched, l => store.Log(run, l), ct);
        await Report.SaveSecurity(store, run, audit);
        checks.Add(Security.Judge(audit) with { Seconds = sw.Elapsed.TotalSeconds });
        checks.Add(await Report.Trace(store, this, run));
        return checks;
    }

    /// <summary>baseline: before the agent's work. The Dockerfile may be missing then, the agent has to write it.</summary>
    public async Task<List<Check>> RunSensors(FactoryRun run, FactoryConfig cfg, CancellationToken ct, bool baseline = false)
    {
        List<Check> checks = [];
        var results = Report.FreshResults(store, run);
        var (since, output) = (DateTime.UtcNow.AddSeconds(-2), "");
        foreach (var s in cfg.Sensors)
        {
            if (s.Requires == "docker")
            {
                if (!File.Exists(Path.Combine(store.Worktree(run), "Dockerfile")))
                {
                    if (baseline) continue;
                    checks.Add(new(s.Name, false, 0, "There is no Dockerfile at the repository root. Write one that builds and starts the software."));
                    break;
                }
                if (!(await Shell.Exec(new("docker", []), ["info"], store.Worktree(run), null, ct)).Ok)
                {
                    checks.Add(new($"{s.Name} (not checked, Docker is not running on this machine)", true, 0, ""));
                    store.Log(run, $"⚠ {s.Name}: skipped, Docker is not running on this machine");
                    continue;
                }
            }
            store.Log(run, $"▶ sensor {s.Name}: {s.Command}");
            var sw = Stopwatch.StartNew();
            var r = await Shell.Command(s.Command, store.Worktree(run), l => store.Log(run, "  " + l), ct, env: TestResults.Environment(results));
            output += r.Output;
            checks.Add(new(s.Name, r.Ok, sw.Elapsed.TotalSeconds, r.Ok ? "" : Agent.Tail(r.Output, 6000)));
            store.Log(run, $"{(r.Ok ? "✔" : "✘")} {s.Name}");
            if (!r.Ok) break;
        }
        await Report.SaveTests(store, run, TestResults.Read(results, store.Worktree(run), since, output), baseline ? "tests-before.json" : "tests.json");
        return checks;
    }

    /// <summary>The hidden tests need software that builds and passes its own tests, not a complete trace.</summary>
    public static bool Runnable(FactoryConfig cfg, List<Check> checks) => !checks.Any(c => !c.Ok && (c.Name.StartsWith("zones") || cfg.Sensors.Any(s => s.Name == c.Name)));

    /// <summary>What the reviewer could not settle: the spec can be read in two ways, and only the user knows which one is theirs.</summary>
    public static List<string> ToConfirm(string? review) => [.. Regex.Matches(review ?? "", @"TO CONFIRM[*`]*:[*`]*\s*(?<t>.+?)(?=\r?\n\s*\r?\n|\r?\n\s*(?:[-*]\s|\d+\.\s)|\n\W*(?:TO CONFIRM|VERDICT)|$)", RegexOptions.Singleline)
        .Select(m => Regex.Replace(m.Groups["t"].Value, @"\*\*|\s+", x => x.Value == "**" ? "" : " ").Trim()).Where(t => t.Length > 30).Distinct()];

    /// <summary>What is wrong, without the instructions to the agent that follow.</summary>
    public static string Cause(Check c) => c.Detail.Split("\n\n")[0].Trim();

    public static string? Red(Iteration it)
    {
        var red = it.Checks.Where(c => !c.Ok).ToList();
        return red.Count == 0 ? null : string.Join("\n\n", red.Select(c => $"### {c.Name}\n{c.Detail}"));
    }

    /// <summary>An existing file that the agent may not change or delete.</summary>
    public static bool IsLocked(FactoryRun run, FactoryConfig cfg, string f) =>
        f != $"openspec/changes/{run.Id}/tasks.md"
        && (f.StartsWith("openspec/") || IsFactoryFile(f)
            || run.Kind == TicketKind.SafetyNet
            || !run.AllowTestChanges && cfg.Locked.Any(p => Glob(p, f)));

    /// <summary>The rules of the game: the agent never touches them, not even to add some.</summary>
    public static bool IsFactoryFile(string f) =>
        f == "factory.json" || f.StartsWith(".forward-factory/") || f.StartsWith(".github/hooks/") || f.StartsWith(".github/agents/forward-factory") || f.StartsWith(".github/prompts/forward-factory") || f == ".github/workflows/forward-factory.yml";

    /// <summary>Restores any locked file the agent changed or deleted. Adding a file is still allowed.</summary>
    async Task<List<string>> RestoreLocked(FactoryRun run, FactoryConfig cfg, string wt)
    {
        List<string> restored = [];
        await Shell.GitOk(wt, "add", "-A");
        foreach (var f in await Changed(wt, run.SpecCommit))
        {
            if (!IsLocked(run, cfg, f)) continue;
            await Shell.GitOk(wt, "checkout", run.SpecCommit, "--", f);
            restored.Add(f);
            store.Log(run, $"🔒 restored: {f}");
        }
        return restored;
    }

    /// <summary>The spec phase must produce OpenSpec files only.</summary>
    async Task RestoreOutsideOpenSpec(FactoryRun run, string wt)
    {
        await Shell.GitOk(wt, "add", "-A");
        await Shell.GitOk(wt, "restore", $"--source={run.BaseCommit}", "--staged", "--worktree", "--", ".", ":(exclude)openspec/changes");
    }

    static async Task<string[]> Changed(string wt, string from) =>
        (await Shell.GitOk(wt, "-c", "core.quotePath=false", "diff", "--cached", "--name-only", "--no-renames", "--diff-filter=MDT", from))
        .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    static bool Glob(string pattern, string path) => FileSystemName.MatchesSimpleExpression(pattern.Replace("**", "*"), path);

    static async Task Commit(FactoryRun run, string wt, string message)
    {
        await Shell.GitOk(wt, "add", "-A");
        await CommitIndex(run, wt, message);
    }

    public static async Task CommitIndex(FactoryRun run, string wt, string message)
    {
        if ((await Shell.Git(wt, "diff", "--cached", "--quiet")).Ok) return;
        await Shell.GitOk(wt, "commit", "-m", message, "-m", $"Produced by Forward Factory ({Engines.LabelOf(run.Engine)}). Human review required.");
    }

    // ---------- reading for the interface ----------

    /// <summary>The spec folder, even once archived. Null if it is not written.</summary>
    public string? SpecFolder(FactoryRun run)
    {
        var changes = Path.Combine(store.Worktree(run), "openspec", "changes");
        var dir = Path.Combine(changes, run.Id);
        if (Directory.Exists(dir)) return dir;
        var archive = Path.Combine(changes, "archive");
        return Directory.Exists(archive) ? Directory.EnumerateDirectories(archive, "*" + run.Id).FirstOrDefault() : null;
    }

    public static IEnumerable<string> SpecFiles(string dir)
    {
        static int Rank(string f) => Path.GetFileName(f) switch { "proposal.md" => 0, "spec.md" => 1, "design.md" => 2, _ => 3 };
        return Directory.EnumerateFiles(dir, "*.md", SearchOption.AllDirectories).OrderBy(Rank).ThenBy(f => f);
    }

    public async Task<string> SpecText(FactoryRun run)
    {
        if (SpecFolder(run) is not { } dir) return "";
        var parts = await Task.WhenAll(SpecFiles(dir)
            .Select(async f => $"───── {Path.GetRelativePath(dir, f).Replace('\\', '/')} ─────\n\n{await File.ReadAllTextAsync(f)}"));
        return string.Join("\n\n", parts);
    }

    public async Task<string> Diff(FactoryRun run)
    {
        var final = Path.Combine(store.Dir(run), "final.diff");
        if (File.Exists(final)) return await File.ReadAllTextAsync(final);
        var wt = store.Worktree(run);
        return Directory.Exists(wt) && run.SpecCommit != "" ? (await Shell.Git(wt, "diff", run.SpecCommit, "--", ".", ":(exclude)openspec")).Output : "";
    }

    static string PrBody(FactoryRun run) => $"""
        {run.Description}

        ---
        Produced by Forward Factory with {Engines.LabelOf(run.Engine)}. **To be reviewed by a human before merging.**

        - Iterations: {run.Iterations.Count}
        - Checks of the last pass: {string.Join(", ", run.Iterations[^1].Checks.Select(c => $"{c.Name} {(c.Ok ? "✔" : "✘")}"))}
        - Cost: {Cost(run)}{run.AgentCalls} sessions
        """;

    static string Cost(FactoryRun r) =>
        (r.Credits > 0 ? $"{r.Credits:0.##} AI credits, " : "") + (r.Usd > 0 ? $"{r.Usd:0.00} USD estimated, " : "") + (r.Tokens > 0 ? $"{r.Tokens} tokens excluding cache, " : "");

    public static string NewId(string title) => $"{Slug(title)}-{DateTime.Now:MMddHHmmss}";
    public static string? Verdict(string review) => VerdictRegex().Matches(review).LastOrDefault()?.Groups[1].Value;

    static string Slug(string s)
    {
        // Without culture data (InvariantGlobalization), Normalize does not separate accents.
        const string accents = "àâäáãåçèéêëìíîïñòóôöõùúûüýÿ", plain = "aaaaaaceeeeiiiinooooouuuuyy";
        s = string.Concat(s.ToLowerInvariant().Select(c => accents.IndexOf(c) is >= 0 and var i ? plain[i] : c));
        var ascii = new string([.. s.Normalize(System.Text.NormalizationForm.FormD).Where(c => c < 128)]).ToLowerInvariant();
        var slug = SlugRegex().Replace(ascii, "-").Trim('-');
        // OpenSpec requires a name that starts with a letter; short to stay under MAX_PATH.
        if (slug.Length == 0 || !char.IsLetter(slug[0])) slug = "t-" + slug;
        return slug[..Math.Min(slug.Length, 24)].Trim('-');
    }

    [GeneratedRegex("[^a-z0-9]+")] private static partial Regex SlugRegex();
    [GeneratedRegex(@"VERDICT:\s*(PASS|FAIL)")] private static partial Regex VerdictRegex();
    [GeneratedRegex(@"https://\S+")] private static partial Regex UrlRegex();
}
