using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Enumeration;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace DarkFactory;

public partial class Pipeline(Store store, Agent agent, Engines engines)
{
    readonly SemaphoreSlim _slot = new(1);
    readonly ConcurrentDictionary<string, CancellationTokenSource> _active = new();

    // ---------- commandes de l'interface ----------

    public FactoryRun Create(NewTicket t)
    {
        if (string.IsNullOrWhiteSpace(t.Title) || string.IsNullOrWhiteSpace(t.Description))
            throw new FactoryException("Titre et description sont obligatoires.");
        if (!Directory.Exists(t.Repo)) throw new FactoryException($"Dossier introuvable : {t.Repo}");
        FactoryConfig.Load(t.Repo);
        var engine = engines.Current() ?? throw new FactoryException("Aucun moteur installé. Ouvre Installation.");
        var run = new FactoryRun
        {
            Id = NewId(t.Title),
            Repo = Path.GetFullPath(t.Repo), Title = t.Title.Trim(), Description = t.Description.Trim(),
            Kind = t.Kind, AllowTestChanges = t.AllowTestChanges, Engine = engine.Id,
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

    /// <summary>L'humain accepte les preuves : le rapport signé part avec la spec, dans le commit final.</summary>
    public async Task Sign(FactoryRun run, string name)
    {
        Require(run, RunStatus.AwaitingProof);
        if (string.IsNullOrWhiteSpace(name)) throw new FactoryException("Écris ton nom pour signer.");
        run.Signature = new(name.Trim(), DateTimeOffset.Now, "la page de Dark Factory");
        await Finish(run, store.Worktree(run), default);
        store.Save(run);
    }

    /// <summary>L'humain refuse les preuves : retour au code, avec sa remarque.</summary>
    public void Return(FactoryRun run, string reason)
    {
        Require(run, RunStatus.AwaitingProof);
        if (string.IsNullOrWhiteSpace(reason)) throw new FactoryException("Dis ce qui ne va pas dans les preuves.");
        run.Returns.Add(new(reason.Trim(), DateTimeOffset.Now));
        run.GreenTree = null;
        Start(run, ct => Loop(run, Prompts.Returned + reason.Trim(), ct));
    }

    public void Revise(FactoryRun run, string comment)
    {
        Require(run, RunStatus.AwaitingSpec);
        if (string.IsNullOrWhiteSpace(comment)) throw new FactoryException("Dis ce qu'il faut corriger dans la spec.");
        run.UserRemarks += comment + "\n";
        Start(run, ct => WriteSpec(run, comment, ct));
    }

    public void Stop(FactoryRun run) { if (_active.TryGetValue(run.Id, out var cts)) cts.Cancel(); }

    public async Task<FactoryRun> Publish(FactoryRun run)
    {
        Require(run, RunStatus.Ready);
        var wt = store.Worktree(run);
        if (!(await Shell.Git(wt, "remote", "get-url", "origin")).Ok)
            throw new FactoryException($"Pas de remote origin. La branche {run.Branch} est prête en local.");
        await Shell.GitOk(wt, "push", "-u", "origin", run.Branch);
        var body = Path.Combine(store.Dir(run), "pr.md");
        await File.WriteAllTextAsync(body, PrBody(run));
        var pr = await Shell.Exec(new("gh", []), ["pr", "create", "--base", run.Target, "--head", run.Branch, "--title", run.Title, "--body-file", body], wt, null, default);
        if (!pr.Ok) throw new FactoryException($"Branche poussée, mais gh n'a pas créé la PR : {pr.Output.Trim()}");
        run.PrUrl = UrlRegex().Match(pr.Output).Value;
        run.Status = RunStatus.Published;
        store.Save(run);
        return run;
    }

    static void Require(FactoryRun run, RunStatus s)
    {
        if (run.Status != s) throw new FactoryException($"Action impossible : le ticket est à l'état {run.Status}.");
    }

    void Start(FactoryRun run, Func<CancellationToken, Task> work)
    {
        var cts = new CancellationTokenSource();
        if (!_active.TryAdd(run.Id, cts)) throw new FactoryException("Ce ticket est déjà en cours.");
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
            catch (OperationCanceledException) { End(run, RunStatus.Stopped, "Arrêté à la demande."); }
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

    // ---------- étapes ----------

    async Task Prepare(FactoryRun run, CancellationToken ct)
    {
        Enter(run, Stage.Prepare);
        if (Shell.OpenSpec() is null) throw new FactoryException("OpenSpec introuvable dans le PATH. Lance setup.ps1.");
        run.BaseBranch = await Shell.GitOk(run.Repo, "rev-parse", "--abbrev-ref", "HEAD");
        run.TargetBranch = await TargetOf(run.Repo, run.BaseBranch);
        run.BaseCommit = await Shell.GitOk(run.Repo, "rev-parse", "HEAD");
        if (!(await Shell.Git(run.Repo, "cat-file", "-e", "HEAD:openspec/config.yaml")).Ok)
            throw new FactoryException("OpenSpec n'est pas commité dans ce repo. Commite le résultat de setup.ps1 puis relance.");

        var wt = store.Worktree(run);
        Directory.CreateDirectory(Path.GetDirectoryName(wt)!);
        await Shell.GitOk(run.Repo, "worktree", "add", "-b", run.Branch, wt, run.BaseCommit);
        await ExcludeFactoryDir(wt);

        // Une base rouge ferait réparer à l'agent des pannes sans rapport avec le ticket.
        var failed = (await RunSensors(run, FactoryConfig.Load(run.Repo), ct, true)).FirstOrDefault(c => !c.Ok);
        await IgnoreLeftovers(wt);
        // Un logiciel qui n'existe pas encore n'a rien à casser.
        if (failed is not null && run.Kind != TicketKind.NewSoftware) throw new FactoryException($"La base est déjà rouge avant toute modification (capteur « {failed.Name} »). Répare-la d'abord.\n{failed.Detail}");
    }

    public static async Task ExcludeFactoryDir(string dir)
    {
        var exclude = await Shell.GitOk(dir, "rev-parse", "--path-format=absolute", "--git-path", "info/exclude");
        Directory.CreateDirectory(Path.GetDirectoryName(exclude)!);
        if (!File.Exists(exclude) || !File.ReadLines(exclude).Contains(".factory/")) await File.AppendAllTextAsync(exclude, "\n.factory/\n");
    }

    /// <summary>
    /// Les contrôles viennent de tourner sur un arbre propre : les fichiers nouveaux sont leurs restes (binaires, caches).
    /// On les ignore localement, sans toucher au .gitignore du repo, sinon ils passeraient pour le travail de l'agent.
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

    /// <summary>Sur un logiciel existant, les fichiers de l'usine vivent sur leur propre branche : la principale reste intacte jusqu'à la PR.</summary>
    public const string SetupBranch = "dark-factory/setup";

    /// <summary>La branche que la PR vise.</summary>
    public static async Task<string> TargetOf(string repo, string branch) =>
        branch == SetupBranch && await Shell.Git(repo, "config", "dark-factory.target") is { Ok: true } t ? t.Output.Trim() : "";

    /// <summary>Une fois l'usine fusionnée dans la branche principale, les tickets repartent de celle-ci.</summary>
    public static async Task LeaveSetupBranch(string repo)
    {
        var at = (await Shell.Git(repo, "rev-parse", "--abbrev-ref", "HEAD")).Output.Trim();
        var target = await TargetOf(repo, at);
        if (target == "" || !(await Shell.Git(repo, "cat-file", "-e", target + ":factory.json")).Ok || (await Shell.Git(repo, "status", "--porcelain")).Output.Trim() != "") return;
        await Shell.Git(repo, "switch", target);
    }

    /// <summary>Le dernier ticket fini de ce repo, si son travail n'est pas encore dans la branche d'où partira le suivant.</summary>
    public static async Task<FactoryRun?> Unmerged(IEnumerable<FactoryRun> runs, string repo)
    {
        var same = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var last = runs.Where(r => r.Status == RunStatus.Ready && string.Equals(Path.GetFullPath(r.Repo), Path.GetFullPath(repo), same)).MaxBy(r => r.CreatedAt);
        if (last is null || !(await Shell.Git(repo, "rev-parse", "--verify", "-q", last.Branch)).Ok) return null;
        return (await Shell.Git(repo, "merge-base", "--is-ancestor", last.Branch, last.BaseBranch)).Ok ? null : last;
    }

    /// <summary>À la demande de l'utilisateur seulement, en local. Un conflit annule tout.</summary>
    public static async Task Merge(FactoryRun run, string repo)
    {
        if ((await Shell.GitOk(repo, "rev-parse", "--abbrev-ref", "HEAD")) != run.BaseBranch) throw new FactoryException($"Passe d'abord le repo sur {run.BaseBranch}, puis recommence.");
        var merge = await Shell.Git(repo, "merge", "--no-ff", "-m", $"merge: {run.Title}", run.Branch);
        if (merge.Ok) return;
        await Shell.Git(repo, "merge", "--abort");
        throw new FactoryException($"La fusion de « {run.Title} » a échoué, rien n'a changé. Fais-la à la main.\n{merge.Output.Trim()}");
    }

    /// <summary>Verdict du poisson rouge : null s'il n'en a pas rendu.</summary>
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
            if (v.Ok && TestPlan.Problem(run.Id, Path.Combine(wt, "openspec", "changes", run.Id)) is { } plan) v = new(1, plan);
            if (v.Ok)
            {
                Enter(run, Stage.SpecReview);
                run.SpecReview = Agent.Tail(await agent.Ask(run, cfg, "goldfish", Prompts.Goldfish(run), cfg.Models.Review, true, ct), 4000);
                run.SpecReviews++;
                // Un seul aller-retour : ensuite, c'est à l'humain de juger ce qui reste.
                if (Ready(run.SpecReview) == false && attempt == 0) { Enter(run, Stage.Spec); problem = Prompts.Gaps + run.SpecReview; continue; }
                run.Stage = Stage.Approve;
                run.Status = RunStatus.AwaitingSpec;
                store.Log(run, "⏸ spec valide, en attente de ta validation");
                return;
            }
            problem = v.Output;
        }
        throw new FactoryException($"La spec ne passe pas openspec validate après trois essais.\n{Agent.Tail(problem!, 1000)}");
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
            if (violations.Count > 0) it.Checks.Add(new($"verrous : {violations.Count} fichier(s) restauré(s)", true, 0, string.Join(", ", violations)));
            it.Checks.AddRange(await Gates(run, cfg, ct));
            await Report.Write(store, this, run);
            store.Save(run);
            if (Red(it) is { } red) { feedback = red; continue; }

            if (cfg.Holdout is not null)
            {
                Enter(run, Stage.Holdout);
                var h = await RunHoldout(run, cfg.Holdout, ct);
                it.Checks.Add(h);
                store.Save(run);
                if (!h.Ok) { feedback = h.Detail; continue; }
            }

            Enter(run, Stage.Review);
            await Shell.GitOk(wt, "add", "-A");
            await File.WriteAllTextAsync(Path.Combine(wt, ".factory", "diff.patch"), await Shell.GitOk(wt, "diff", "--cached", run.SpecCommit), ct);
            var sw = Stopwatch.StartNew();
            var review = await agent.Ask(run, cfg, "review", Prompts.Review(run), cfg.Models.Review, true, ct);
            var verdict = Verdict(review);
            run.ReviewSummary = Agent.Tail(review, 4000);
            it.Checks.Add(new("revue", verdict == "PASS", sw.Elapsed.TotalSeconds, verdict is null ? "Le relecteur n'a pas rendu de verdict." : run.ReviewSummary));
            store.Save(run);
            if (verdict != "PASS") { feedback = "Independent review rejected the change:\n" + run.ReviewSummary; continue; }

            it.Green = true;
            run.GreenTree = await Shell.GitOk(wt, "write-tree");
            run.Stage = Stage.Sign;
            run.Status = RunStatus.AwaitingProof;
            await Report.Write(store, this, run);
            store.Log(run, "⏸ tout est vert, les preuves attendent ta signature");
            return;
        }
        throw new FactoryException($"Toujours rouge après {cfg.MaxIterations} itérations. Le worktree est conservé : {wt}");
    }

    async Task Finish(FactoryRun run, string wt, CancellationToken ct)
    {
        Enter(run, Stage.Publish);
        // Le rapport signé part dans le même commit que le code : la preuve le suit.
        await Report.Write(store, this, run, Path.Combine(Impact.HistoryOf(wt), run.Id));
        var archive = await Shell.Exec(Shell.OpenSpec()!, ["archive", run.Id, "--yes"], wt, l => store.Log(run, "  " + l), ct);
        if (!archive.Ok) store.Log(run, "⚠ archivage OpenSpec impossible, à faire à la main avant le merge");
        await Commit(run, wt, $"feat: {run.Title}");
        await File.WriteAllTextAsync(Path.Combine(store.Dir(run), "final.diff"), await Shell.GitOk(wt, "diff", run.BaseCommit, "HEAD", "--", ".", ":(exclude)openspec"), ct);
        End(run, RunStatus.Ready);
    }

    // ---------- capteurs et garde-fous ----------

    /// <summary>Les fichiers que le ticket a touchés, même pas encore commités.</summary>
    static async Task<string[]> Touched(FactoryRun run, string repo)
    {
        var diff = await Shell.GitOk(repo, "-c", "core.quotePath=false", "diff", "--name-only", "--no-renames", run.BaseCommit);
        var fresh = await Shell.GitOk(repo, "-c", "core.quotePath=false", "ls-files", "--others", "--exclude-standard");
        return [.. (diff + "\n" + fresh).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct()];
    }

    /// <summary>Tout ce qu'un contrôle vérifie, de la porte la moins chère à la plus chère. Un rouge arrête la suite.</summary>
    public async Task<List<Check>> Gates(FactoryRun run, FactoryConfig cfg, CancellationToken ct)
    {
        var repo = store.Worktree(run);
        var touched = await Touched(run, repo);
        List<Check> checks = [];
        Report.FreshResults(store, run);
        if (Zones.Verify(cfg, repo, touched) is { } zones) { checks.Add(zones); if (!zones.Ok) return checks; }
        checks.AddRange(await RunSensors(run, cfg, ct));
        if (checks.Any(c => !c.Ok)) return checks;
        var quality = await TestQuality.Audit(repo, run, cfg, touched);
        await Report.SaveQuality(store, run, quality);
        checks.Add(TestQuality.Judge(quality));
        var sw = Stopwatch.StartNew();
        var audit = await Security.Audit(repo, cfg, touched, l => store.Log(run, l), ct);
        await Report.SaveSecurity(store, run, audit);
        checks.Add(Security.Judge(audit) with { Seconds = sw.Elapsed.TotalSeconds });
        checks.Add(await Report.Trace(store, this, run));
        return checks;
    }

    /// <summary>baseline : avant le travail de l'agent. Le Dockerfile peut alors manquer, c'est à lui de l'écrire.</summary>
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
                    store.Log(run, $"⚠ {s.Name} : sauté, Docker ne tourne pas sur ce poste");
                    continue;
                }
            }
            store.Log(run, $"▶ capteur {s.Name} : {s.Command}");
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

    /// <summary>L'agent n'apprend que le nombre d'échecs. Le détail va dans holdout.log, réservé à l'humain.</summary>
    public async Task<Check> RunHoldout(FactoryRun run, HoldoutConfig h, CancellationToken ct)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var file = Path.GetFullPath(h.Cases.StartsWith("~/") ? Path.Combine(home, h.Cases[2..]) : h.Cases, run.Repo);
        if (file.StartsWith(run.Repo + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new FactoryException("Le holdout doit être stocké hors du repo, sinon l'agent peut le lire.");
        if (!File.Exists(file)) throw new FactoryException($"Holdout introuvable : {file}");
        var cases = JsonSerializer.Deserialize<List<HoldoutCase>>(await File.ReadAllTextAsync(file, ct), Json.Options)!;
        if (cases.Count == 0) throw new FactoryException("Le holdout ne contient aucun cas.");
        var sw = Stopwatch.StartNew();
        var failed = 0;
        List<string> report = [$"--- itération {run.Iterations.Count}"];
        foreach (var c in cases)
        {
            var r = await Shell.Command(h.Command.Replace("{args}", c.Args), store.Worktree(run), null, ct, c.Stdin);
            var ok = Normalize(r.Output) == Normalize(c.Expected);
            if (!ok) failed++;
            report.Add($"{(ok ? "OK " : "KO ")} {c.Name} | attendu: {Normalize(c.Expected)} | obtenu: {Normalize(r.Output)}");
        }
        await File.AppendAllLinesAsync(Path.Combine(store.Dir(run), "holdout.log"), report, ct);
        store.Log(run, $"{(failed == 0 ? "✔" : "✘")} holdout : {cases.Count - failed}/{cases.Count}");
        var detail = failed == 0 ? "" : $"{failed} of {cases.Count} hidden acceptance scenarios fail. They are hidden on purpose: re-read the spec and look for boundaries, rounding and invalid input you missed.";
        return new($"holdout {cases.Count - failed}/{cases.Count}", failed == 0, sw.Elapsed.TotalSeconds, detail);
    }

    static string Normalize(string s) => s.Replace("\r\n", "\n").Trim();

    public static string? Red(Iteration it)
    {
        var red = it.Checks.Where(c => !c.Ok).ToList();
        return red.Count == 0 ? null : string.Join("\n\n", red.Select(c => $"### {c.Name}\n{c.Detail}"));
    }

    /// <summary>Un fichier existant que l'agent n'a pas le droit de modifier ou supprimer.</summary>
    public static bool IsLocked(FactoryRun run, FactoryConfig cfg, string f) =>
        f != $"openspec/changes/{run.Id}/tasks.md"
        && (f.StartsWith("openspec/") || IsFactoryFile(f)
            || run.Kind == TicketKind.SafetyNet
            || !run.AllowTestChanges && cfg.Locked.Any(p => Glob(p, f)));

    /// <summary>Les règles du jeu : l'agent n'y touche jamais, même pour en ajouter.</summary>
    public static bool IsFactoryFile(string f) =>
        f == "factory.json" || f.StartsWith(".dark-factory/") || f.StartsWith(".github/hooks/") || f.StartsWith(".github/agents/dark-factory") || f.StartsWith(".github/prompts/dark-factory") || f == ".github/workflows/dark-factory.yml";

    /// <summary>Restaure tout fichier verrouillé que l'agent a modifié ou supprimé. Ajouter un fichier reste permis.</summary>
    async Task<List<string>> RestoreLocked(FactoryRun run, FactoryConfig cfg, string wt)
    {
        List<string> restored = [];
        await Shell.GitOk(wt, "add", "-A");
        foreach (var f in await Changed(wt, run.SpecCommit))
        {
            if (!IsLocked(run, cfg, f)) continue;
            await Shell.GitOk(wt, "checkout", run.SpecCommit, "--", f);
            restored.Add(f);
            store.Log(run, $"🔒 restauré : {f}");
        }
        return restored;
    }

    /// <summary>La phase spec ne doit produire que des fichiers OpenSpec.</summary>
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
        await Shell.GitOk(wt, "commit", "-m", message, "-m", $"Produced by Dark Factory ({Engines.LabelOf(run.Engine)}). Human review required.");
    }

    // ---------- lecture pour l'interface ----------

    /// <summary>Le dossier de la spec, y compris une fois archivé. Null si elle n'est pas écrite.</summary>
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
        Produit par Dark Factory avec {Engines.LabelOf(run.Engine)}. **À relire par un humain avant merge.**

        - Itérations : {run.Iterations.Count}
        - Contrôles du dernier passage : {string.Join(", ", run.Iterations[^1].Checks.Select(c => $"{c.Name} {(c.Ok ? "✔" : "✘")}"))}
        - Coût : {Cost(run)}{run.AgentCalls} sessions
        """;

    static string Cost(FactoryRun r) =>
        (r.Credits > 0 ? $"{r.Credits:0.##} crédits IA, " : "") + (r.Usd > 0 ? $"{r.Usd:0.00} $ estimés, " : "") + (r.Tokens > 0 ? $"{r.Tokens} tokens hors cache, " : "");

    public static string NewId(string title) => $"{Slug(title)}-{DateTime.Now:MMddHHmmss}";
    public static string? Verdict(string review) => VerdictRegex().Matches(review).LastOrDefault()?.Groups[1].Value;

    static string Slug(string s)
    {
        // Sans données de culture (InvariantGlobalization), Normalize ne sépare pas les accents.
        const string accents = "àâäáãåçèéêëìíîïñòóôöõùúûüýÿ", plain = "aaaaaaceeeeiiiinooooouuuuyy";
        s = string.Concat(s.ToLowerInvariant().Select(c => accents.IndexOf(c) is >= 0 and var i ? plain[i] : c));
        var ascii = new string([.. s.Normalize(System.Text.NormalizationForm.FormD).Where(c => c < 128)]).ToLowerInvariant();
        var slug = SlugRegex().Replace(ascii, "-").Trim('-');
        // OpenSpec exige un nom qui commence par une lettre ; court pour rester sous MAX_PATH.
        if (slug.Length == 0 || !char.IsLetter(slug[0])) slug = "t-" + slug;
        return slug[..Math.Min(slug.Length, 24)].Trim('-');
    }

    [GeneratedRegex("[^a-z0-9]+")] private static partial Regex SlugRegex();
    [GeneratedRegex(@"VERDICT:\s*(PASS|FAIL)")] private static partial Regex VerdictRegex();
    [GeneratedRegex(@"https://\S+")] private static partial Regex UrlRegex();
}
