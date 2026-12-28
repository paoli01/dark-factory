using System.Text.Json;
using System.Text.RegularExpressions;

namespace DarkFactory;

/// <summary>
/// Mode IDE : l'agent est le chat Copilot de VS Code ou Visual Studio. L'usine ne le lance pas, elle lui sert de juge.
/// Elle travaille dans le repo ouvert, donc elle ne restaure jamais un fichier : elle refuse et dit quoi annuler.
/// Les messages sont en anglais : c'est l'agent qui les lit.
/// </summary>
public class Ide(Store store, Pipeline pipeline, string repo)
{
    const int MaxStopBlocks = 3;

    public static bool Handles(string[] args) =>
        args is ["start" or "spec" or "approve" or "check" or "finish" or "resume" or "stop" or "status" or "hook-stop" or "hook-tool", ..];

    public static async Task<int> Run(string[] args)
    {
        Console.OutputEncoding = new System.Text.UTF8Encoding(false);
        var hook = args[0].StartsWith("hook-");
        try
        {
            if (args[0] == "hook-tool") { Console.WriteLine(HookTool(await Console.In.ReadToEndAsync())); return 0; }
            var top = await Shell.Git(Directory.GetCurrentDirectory(), "rev-parse", "--show-toplevel");
            if (!top.Ok) throw new FactoryException("Run this from inside the repository.");
            var store = new Store("ide");
            var ide = new Ide(store, new Pipeline(store, null!, null!), Path.GetFullPath(top.Output.Trim()));
            Console.WriteLine(args[0] switch
            {
                "start" => await ide.Start(args.Contains("--safety-net") ? TicketKind.SafetyNet : args.Contains("--new") ? TicketKind.NewSoftware : TicketKind.Feature, args.Contains("--allow-test-changes")),
                "spec" => await ide.Spec(),
                "approve" => await ide.Approve(),
                "check" => await ide.Check(),
                "finish" => await ide.Finish(),
                "resume" => await ide.Resume(),
                "stop" => await ide.Stop(),
                "hook-stop" => await ide.HookStop(),
                _ => await ide.Status(),
            });
            return 0;
        }
        // Un hook ne doit jamais bloquer Copilot parce que l'usine a un problème.
        catch (Exception) when (hook) { Console.WriteLine("{}"); return 0; }
        catch (FactoryException ex) { Console.WriteLine(ex.Message); return 1; }
    }

    // ---------- appelé par l'interface, messages en français ----------

    static async Task<Ide> At(string repo)
    {
        var store = new Store("ide");
        var top = await Shell.Git(repo, "rev-parse", "--show-toplevel");
        if (!top.Ok) throw new FactoryException($"Ce dossier n'est pas un repo git : {repo}");
        return new Ide(store, new Pipeline(store, null!, null!), Path.GetFullPath(top.Output.Trim()));
    }

    static bool InProgress(FactoryRun run) => run.Status is not (RunStatus.Ready or RunStatus.Stopped);

    /// <summary>Le titre du ticket ouvert dans ce repo, null s'il est libre.</summary>
    public static async Task<string?> OpenTicket(string repo) =>
        await (await At(repo)).Current() is { } run && InProgress(run) ? run.Title : null;

    /// <summary>Remet le repo sur sa branche de départ et y pose le ticket, que l'agent du chat n'a plus qu'à lancer.</summary>
    public static async Task<string> WriteTicket(IdeTicket t) => await (await At(t.Repo)).Write(t);

    /// <summary>Remet le repo sur sa branche de départ, prêt pour un autre ticket.</summary>
    public static async Task Free(string repo, bool setAside) => await (await At(repo)).Free(setAside);

    /// <summary>« Valider la spec » dans l'interface : la même validation que `factory approve`.</summary>
    public static async Task ApproveFromPage(string id)
    {
        var (ide, _) = await Reviewed(id);
        if (File.Exists(ide.Comments)) throw new FactoryException("Tes remarques attendent encore l'agent. Dis-lui de continuer dans le chat : il corrige la spec, puis tu valides.");
        await ide.Approve();
    }

    /// <summary>Laisse les remarques à l'agent, qui les lit quand l'utilisateur lui dit de continuer.</summary>
    public static async Task CommentFromPage(string id, string comment)
    {
        if (string.IsNullOrWhiteSpace(comment)) throw new FactoryException("Dis ce qu'il faut corriger dans la spec.");
        var (ide, _) = await Reviewed(id);
        Directory.CreateDirectory(Path.GetDirectoryName(ide.Comments)!);
        await File.AppendAllTextAsync(ide.Comments, comment.Trim() + "\n");
    }

    static async Task<(Ide, FactoryRun)> Reviewed(string id)
    {
        var run = new Store("ide").Get(id) ?? throw new FactoryException("Ticket introuvable.");
        var ide = await At(run.Repo);
        if (await ide.Current() is not { Status: RunStatus.AwaitingSpec } open || open.Id != id)
            throw new FactoryException("Cette spec n'attend plus ta validation. Regarde où en est le chat.");
        return (ide, open);
    }

    string Comments => Path.Combine(repo, ".factory", "spec-comments.md");

    /// <summary>L'encadré qui dit à l'utilisateur ce qu'on attend de lui. L'usine l'écrit, l'agent le recopie.</summary>
    static string YourTurn(string step, params (string Label, string Text)[] lines) =>
        "\n\nEnd your reply with this block, translated into the user's language, links unchanged, and write nothing after it:\n\n"
        + $"---\n### 👉 YOUR TURN: {step}\n" + string.Join('\n', lines.Select(l => $"- **{l.Label}:** {l.Text}"));

    async Task<string> SpecTurn(FactoryRun run)
    {
        var page = await Pages.Spec(run.Id);
        return YourTurn("step 3 of 7, approve the spec",
            ("To do", page is null ? $"read `openspec/changes/{run.Id}/`. To read it as a page, start Dark Factory" : $"[read the spec as a page]({page}), and correct it there if you like"),
            ("If it is right", page is null ? "reply \"I approve\"" : "click \"Approve\" on the page, or reply \"I approve\" here"),
            ("If not", "say here what to change"),
            ("Then", "the factory codes and tests on its own until the review"));
    }

    async Task Free(bool setAside)
    {
        await Pipeline.ExcludeFactoryDir(repo);
        if (await Current() is { } open && InProgress(open))
        {
            if (!setAside) throw new FactoryException($"Le ticket « {open.Title} » est encore ouvert dans ce repo. Termine-le dans le chat, ou coche « Le mettre de côté ».");
            // Son travail reste sur sa branche, y compris ce qui n'était pas commité.
            await Shell.GitOk(repo, "add", "-A");
            await Pipeline.CommitIndex(open, repo, $"wip: {open.Title}");
            Close(open, RunStatus.Stopped);
        }
        if (await Shell.GitOk(repo, "status", "--porcelain") is { Length: > 0 } dirty)
            throw new FactoryException($"Le repo a des modifications non commitées. Commite-les ou remise-les, puis recommence.\n{dirty}");
        await LeaveFinishedTicket();
    }

    async Task<string> Write(IdeTicket t)
    {
        if (string.IsNullOrWhiteSpace(t.Title) || string.IsNullOrWhiteSpace(t.Description)) throw new FactoryException("Il faut un titre et un comportement attendu.");
        await Free(t.SetAside);
        var file = Path.Combine(Directory.CreateDirectory(Path.Combine(repo, ".factory")).FullName, "ticket.md");
        await File.WriteAllTextAsync(file, $"# {t.Title.Trim()}\n\n{t.Description.Trim()}\n");
        var options = (t.Kind switch { TicketKind.SafetyNet => " --safety-net", TicketKind.NewSoftware => " --new", _ => "" }) + (t.AllowTestChanges ? " --allow-test-changes" : "");
        return $"Suis les instructions de .github/agents/dark-factory.agent.md. Le ticket est déjà écrit dans .factory/ticket.md, ne le réécris pas. Dis-moi d'abord en une courte liste ce que tu vas ajouter au logiciel, puis lance `factory start{options}` et rédige la spec.";
    }

    /// <summary>Un ticket fini laisse le repo sur sa branche : le suivant repart de la branche d'origine.</summary>
    async Task LeaveFinishedTicket()
    {
        if (await Current() is { } done && !InProgress(done)) await Shell.GitOk(repo, "switch", done.BaseBranch);
    }

    async Task<string> Start(TicketKind kind, bool allowTestChanges)
    {
        await Pipeline.ExcludeFactoryDir(repo);
        if (await Current() is { } open && InProgress(open))
            throw new FactoryException($"Ticket {open.Id} is already open on this branch. Run `factory status`.");
        var ticket = Path.Combine(repo, ".factory", "ticket.md");
        if (!File.Exists(ticket)) throw new FactoryException("Write the ticket to .factory/ticket.md first: title on the first line, then the expected behaviour.");
        var text = (await File.ReadAllTextAsync(ticket)).Trim();
        var title = text.Split('\n')[0].TrimStart('#', ' ').Trim();
        if (title.Length == 0) throw new FactoryException(".factory/ticket.md is empty.");
        if (await Shell.GitOk(repo, "status", "--porcelain") is { Length: > 0 } dirty)
            throw new FactoryException($"The working tree has uncommitted changes. Ask the user to commit or stash them, then retry.\n{dirty}");
        await LeaveFinishedTicket();
        if (Shell.OpenSpec() is null) throw new FactoryException("OpenSpec is not installed. Ask the user to run the Dark Factory installer.");
        foreach (var f in new[] { "openspec/config.yaml", "factory.json" })
            if (!(await Shell.Git(repo, "cat-file", "-e", "HEAD:" + f)).Ok)
                throw new FactoryException($"{f} is not committed. Ask the user to commit the files added by the installer, then retry.");
        var baseBranch = await Shell.GitOk(repo, "rev-parse", "--abbrev-ref", "HEAD");
        if (baseBranch.StartsWith("factory/")) throw new FactoryException("You are on the branch of a previous ticket. Ask the user to switch to their main branch, then retry.");

        var run = new FactoryRun
        {
            Id = Pipeline.NewId(title), Repo = repo, Title = title.Length > 100 ? title[..100] : title, Description = text, Engine = "ide",
            Kind = kind, AllowTestChanges = allowTestChanges,
            BaseBranch = baseBranch, BaseCommit = await Shell.GitOk(repo, "rev-parse", "HEAD"), Status = RunStatus.Running, Stage = Stage.Spec,
        };
        store.Save(run);
        var red = (await pipeline.RunSensors(run, await Config(run), default, true)).FirstOrDefault(c => !c.Ok);
        await Pipeline.IgnoreLeftovers(repo);
        // Un logiciel qui n'existe pas encore n'a rien à casser : sa base peut être rouge.
        if (red is not null && kind != TicketKind.NewSoftware)
        {
            Close(run, RunStatus.Failed);
            throw new FactoryException($"The code is already red before any change (check \"{red.Name}\"). Tell the user to repair it first, do not fix it as part of this ticket.\n{red.Detail}");
        }
        await Shell.GitOk(repo, "switch", "-c", run.Branch);
        return $"Ticket opened on branch {run.Branch}. {(red is null ? "The existing checks are green." : $"The project is still empty and \"{red.Name}\" fails: this ticket must make it pass.")}\nNext: write the OpenSpec change named exactly `{run.Id}`, then run `factory spec`.{(kind == TicketKind.NewSoftware ? "\n" + Prompts.NewSoftware : "")}";
    }

    async Task<string> Spec()
    {
        var run = await Need(Stage.Spec, Stage.Approve);
        var outside = (await Changes(run.BaseCommit, await Tree(), "")).Where(f => !f.StartsWith($"openspec/changes/{run.Id}/")).ToList();
        if (outside.Count > 0) throw new FactoryException($"The spec step may only write under openspec/changes/{run.Id}/. Undo these changes:\n{string.Join('\n', outside)}");
        await Validate(run);
        run.Stage = Stage.Approve;
        run.Status = RunStatus.AwaitingSpec;
        store.Save(run);
        // La spec vient d'être revue par l'agent : les remarques de la page sont traitées.
        File.Delete(Comments);
        return "The spec is valid.\nNext: summarize the scenarios and assumptions for the user, then stop and wait. Run `factory approve` only after they approve." + await SpecTurn(run);
    }

    async Task<string> Approve()
    {
        var run = await Need(Stage.Approve);
        if (File.Exists(Comments)) throw new FactoryException("The user left comments in .factory/spec-comments.md. Apply them to the spec, then run `factory spec`.");
        await Validate(run);
        await Shell.GitOk(repo, "add", "--", $"openspec/changes/{run.Id}");
        await Pipeline.CommitIndex(run, repo, $"spec: {run.Title}");
        run.SpecCommit = await Shell.GitOk(repo, "rev-parse", "HEAD");
        run.Stage = Stage.Code;
        run.Status = RunStatus.Running;
        store.Save(run);
        return "The spec is frozen and committed. The user may have edited it on the page: read it again before coding.\nNext: implement it with one test per scenario in new test files, tick tasks.md, then run `factory check`.";
    }

    async Task<string> Check()
    {
        var run = await Need(Stage.Code, Stage.Review);
        var cfg = await Config(run);
        run.StopBlocks = 0;
        run.GreenTree = null;
        run.Stage = Stage.Code;
        var it = new Iteration { Number = run.Iterations.Count + 1 };
        run.Iterations.Add(it);

        // Les ajouts sont permis, sauf dans les fichiers de l'usine.
        var tree = await Tree();
        var modified = await Changes(run.SpecCommit, tree, "MDT");
        var added = (await Changes(run.SpecCommit, tree, "A")).Where(Pipeline.IsFactoryFile);
        var locked = modified.Where(f => Pipeline.IsLocked(run, cfg, f)).Concat(added).ToList();
        if (locked.Count > 0)
            it.Checks.Add(new("locked files", false, 0, $"These files are locked. Restore each one with `git restore --source={run.SpecCommit[..10]} -- <file>`, or delete it if it is new:\n{string.Join('\n', locked)}"));
        else
        {
            it.Checks.AddRange(await pipeline.RunSensors(run, cfg, default));
            if (cfg.Holdout is not null && it.Checks.All(c => c.Ok)) it.Checks.Add(await pipeline.RunHoldout(run, cfg.Holdout, default));
        }
        var summary = string.Join('\n', it.Checks.Select(c => $"{(c.Ok ? "PASS" : "FAIL")} {c.Name}"));
        if (Pipeline.Red(it) is { } red)
        {
            if (run.Iterations.Count(i => !i.Green) >= cfg.MaxIterations)
            {
                Close(run, RunStatus.Failed);
                return $"{summary}\n\n{red}\n\nRED {cfg.MaxIterations} times. Stop now. Explain to the user what still fails and what you tried. Only they can decide to run `factory resume`."
                    + YourTurn("the factory is stuck", ("To do", "read what still fails above"), ("To try again", "reply with a hint, or \"resume\""), ("To give up", "reply \"stop\". The code stays on its branch"));
            }
            store.Save(run);
            return $"{summary}\n\n{red}\n\nRED ({run.Iterations.Count(i => !i.Green)} of {cfg.MaxIterations}).\nNext: fix the cause, then run `factory check` again.";
        }
        it.Green = true;
        run.GreenTree = tree;
        run.Stage = Stage.Review;
        var dir = Directory.CreateDirectory(Path.Combine(repo, ".factory")).FullName;
        await File.WriteAllTextAsync(Path.Combine(dir, "diff.patch"), await Shell.GitOk(repo, "diff", run.SpecCommit, tree));
        // Une revue ne vaut que pour le code qu'elle a lu.
        File.Delete(Path.Combine(dir, "review.md"));
        store.Save(run);
        return $"{summary}\n\nGREEN.\nNext: call the `Dark Factory Review` agent for `{run.Id}`, save its full answer to .factory/review.md, then run `factory finish`.";
    }

    async Task<string> Finish()
    {
        var run = await Need(Stage.Code, Stage.Review);
        if (run.GreenTree is null || run.GreenTree != await Tree())
            throw new FactoryException("The code changed since the last green check, or was never green. Run `factory check`.");
        var file = Path.Combine(repo, ".factory", "review.md");
        var review = File.Exists(file) ? await File.ReadAllTextAsync(file) : throw new FactoryException("No review yet. Call the `Dark Factory Review` agent and save its answer to .factory/review.md.");
        if (Pipeline.Verdict(review) != "PASS") throw new FactoryException("The review did not end with VERDICT: PASS. Fix the findings, run `factory check`, then ask for a new review.");
        run.ReviewSummary = Agent.Tail(review, 4000);
        var archive = await Shell.Exec(Shell.OpenSpec()!, ["archive", run.Id, "--yes"], repo, l => store.Log(run, "  " + l), default);
        await Shell.GitOk(repo, "add", "-A");
        await Pipeline.CommitIndex(run, repo, $"feat: {run.Title}");
        Close(run, RunStatus.Ready);
        return $"Done. Branch {run.Branch} is committed locally, nothing was pushed.{Try()}{(archive.Ok ? "" : "\nThe OpenSpec change could not be archived: tell the user to do it before merging.")}\nNext: ask the user to read the diff against {run.BaseBranch} and open the pull request themselves."
            + YourTurn("step 7 of 7, read the result", ("To do", $"read the diff of `{run.Branch}` against `{run.BaseBranch}`"), ("If it is right", "push the branch and open the pull request"), ("If not", "open a new ticket with what to change"), ("Note", "nothing was pushed"));
    }

    /// <summary>De quoi essayer le logiciel tout de suite, devant celui qui l'a demandé.</summary>
    string Try()
    {
        var dist = Path.Combine(repo, "dist");
        var exe = Directory.Exists(dist) && Directory.EnumerateFileSystemEntries(dist).Any() ? "\nTell the user that the executable is in `dist/`, ready to run on this kind of system." : "";
        if (!File.Exists(Path.Combine(repo, "Dockerfile"))) return exe;
        var image = Regex.Replace(Path.GetFileName(repo).ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
        var port = File.ReadLines(Path.Combine(repo, "Dockerfile")).Select(l => Regex.Match(l, @"^\s*EXPOSE\s+(\d+)", RegexOptions.IgnoreCase)).FirstOrDefault(m => m.Success)?.Groups[1].Value;
        return $"{exe}\nTell the user how to try it where Docker is installed: `docker build -t {image} .` then `docker run --rm {(port is null ? "" : $"-p {port}:{port} ")}{image}`{(port is null ? "" : $", and open http://localhost:{port}")}.";
    }

    async Task<string> Resume()
    {
        var run = await Current();
        if (run is not { Status: RunStatus.Failed or RunStatus.Stopped } || run.SpecCommit == "") throw new FactoryException("Nothing to resume on this branch.");
        run.Iterations.Clear();
        run.Status = RunStatus.Running;
        run.Stage = Stage.Code;
        run.FinishedAt = null;
        store.Save(run);
        return "Resumed. Next: fix the cause of the last failure, then run `factory check`.";
    }

    async Task<string> Stop()
    {
        var run = await Current() ?? throw new FactoryException("No ticket on this branch.");
        Close(run, RunStatus.Stopped);
        return $"Ticket {run.Id} stopped. The files are untouched, on branch {run.Branch}.";
    }

    async Task<string> Status()
    {
        if (await Current() is not { } run) return "No ticket on this branch.\nNext: write .factory/ticket.md, then run `factory start`.";
        var next = (run.Status, run.Stage) switch
        {
            (RunStatus.Ready, _) => "nothing, the ticket is finished.",
            (RunStatus.Failed or RunStatus.Stopped, _) => "ask the user. They can run `factory resume`.",
            (_, Stage.Spec) => $"write the OpenSpec change named exactly `{run.Id}`, then run `factory spec`.",
            (_, Stage.Approve) when File.Exists(Comments) => "the user left comments on the spec in .factory/spec-comments.md. Apply them to the spec, then run `factory spec`.",
            (_, Stage.Approve) => "wait for the user's approval, then run `factory approve`." + await SpecTurn(run),
            (_, Stage.Review) => "call the `Dark Factory Review` agent, save its answer to .factory/review.md, then run `factory finish`.",
            _ => "the spec is approved and frozen. Read it, implement it, then run `factory check`.",
        };
        return $"Ticket {run.Id}: {run.Title}\nStatus: {run.Status}, step: {run.Stage}, checks run: {run.Iterations.Count}\nNext: {next}";
    }

    // ---------- hooks de VS Code ----------

    /// <summary>L'agent veut rendre la main. On refuse tant que l'usine n'a pas conclu, avec une limite : l'humain peut vouloir s'arrêter.</summary>
    async Task<string> HookStop()
    {
        if (await Current() is not { Status: RunStatus.Running } run || run.SpecCommit == "" || run.StopBlocks >= MaxStopBlocks) return "{}";
        var reason = run.GreenTree is not null && run.GreenTree == await Tree()
            ? "The checks are green but the ticket is not finished. Get the independent review, save it to .factory/review.md, then run `factory finish`."
            : "The ticket is not finished: the current code has not passed `factory check`. Run it and fix what is red. If you need the user, run `factory stop` and explain why.";
        run.StopBlocks++;
        store.Save(run);
        // Deux formats : le runtime Copilot lit la racine, l'ancien moteur local de VS Code lit hookSpecificOutput.
        return JsonSerializer.Serialize(new { decision = "block", reason, hookSpecificOutput = new { hookEventName = "Stop", decision = "block", reason } });
    }

    /// <summary>Filtre les commandes. Les noms d'outils changent d'un IDE à l'autre, le champ « command » non.</summary>
    public static string HookTool(string input)
    {
        using var doc = JsonDocument.Parse(input);
        var root = doc.RootElement;
        if (!root.TryGetProperty("tool_input", out var args) && !root.TryGetProperty("toolArgs", out args)) return "{}";
        if (args.ValueKind == JsonValueKind.String)
        {
            var raw = args.GetString()!;
            if (!raw.TrimStart().StartsWith('{')) return "{}";
            using var inner = JsonDocument.Parse(raw);
            args = inner.RootElement.Clone();
        }
        if (args.ValueKind != JsonValueKind.Object || !args.TryGetProperty("command", out var c) || c.ValueKind != JsonValueKind.String) return "{}";
        var command = c.GetString()!;
        if (Regex.IsMatch(command, @"factory\.(cmd|sh)\S*\s+(approve|resume)\b"))
            return Decide("ask", "Dark Factory : cette commande t'appartient. Accepte seulement si tu as relu la spec, ou si tu veux relancer un ticket arrêté.");
        if (Regex.IsMatch(command, @"(^|[\s;&|(])(git\s+(-[Cc]\s+\S+\s+|-\S+\s+)*(push|commit|reset|checkout|switch|worktree|merge|rebase)|gh|npm\s+publish|dotnet\s+nuget)(\s|$)") && OnFactoryBranch())
            return Decide("deny", "Dark Factory: commits, branch changes and publishing are done by `factory` or by the user, not by the agent.");
        return "{}";
    }

    static string Decide(string decision, string reason) => JsonSerializer.Serialize(new
    {
        permissionDecision = decision, permissionDecisionReason = reason,
        hookSpecificOutput = new { hookEventName = "PreToolUse", permissionDecision = decision, permissionDecisionReason = reason },
    });

    /// <summary>Hors ticket, le chat reste libre : l'usine ne régente pas l'usage normal de Copilot.</summary>
    static bool OnFactoryBranch() =>
        Shell.Git(Directory.GetCurrentDirectory(), "rev-parse", "--abbrev-ref", "HEAD").GetAwaiter().GetResult() is { Ok: true } r && r.Output.StartsWith("factory/");

    // ---------- outils ----------

    async Task<FactoryRun?> Current()
    {
        var branch = await Shell.Git(repo, "rev-parse", "--abbrev-ref", "HEAD");
        return branch.Ok && branch.Output.Trim() is var b && b.StartsWith("factory/") ? store.Get(b["factory/".Length..]) : null;
    }

    async Task<FactoryRun> Need(params Stage[] stages)
    {
        var run = await Current() ?? throw new FactoryException("No ticket on this branch. Run `factory start`.");
        if (run.Status is not (RunStatus.Running or RunStatus.AwaitingSpec) || !stages.Contains(run.Stage))
            throw new FactoryException("This is not the current step.\n" + await Status());
        return run;
    }

    /// <summary>Lu dans le commit de départ : l'agent peut modifier factory.json sur le disque, pas ses règles.</summary>
    async Task<FactoryConfig> Config(FactoryRun run) => FactoryConfig.Parse(await Shell.GitOk(repo, "show", $"{run.BaseCommit}:factory.json"));

    async Task Validate(FactoryRun run)
    {
        var v = await Shell.Exec(Shell.OpenSpec()!, ["validate", run.Id, "--type", "change", "--strict", "--no-interactive"], repo, null, default);
        if (!v.Ok) throw new FactoryException($"The spec is not valid. Fix it, then run `factory spec` again.\n{Agent.Tail(v.Output, 3000)}");
    }

    /// <summary>Empreinte de l'arbre de travail, calculée dans un index temporaire : celui de l'utilisateur n'est pas touché.</summary>
    async Task<string> Tree()
    {
        var index = Path.Combine(store.Home, $"index-{Environment.ProcessId}");
        var env = new Dictionary<string, string> { ["GIT_INDEX_FILE"] = index };
        var real = await Shell.GitOk(repo, "rev-parse", "--path-format=absolute", "--git-path", "index");
        try
        {
            if (File.Exists(real)) File.Copy(real, index, true);
            var git = new Tool("git", []);
            var add = await Shell.Exec(git, ["-c", "core.safecrlf=false", "add", "-A"], repo, null, default, env);
            if (!add.Ok) throw new FactoryException(add.Output);
            var tree = await Shell.Exec(git, ["write-tree"], repo, null, default, env);
            return tree.Ok ? tree.Output.Trim() : throw new FactoryException(tree.Output);
        }
        finally { File.Delete(index); }
    }

    async Task<string[]> Changes(string from, string to, string filter)
    {
        List<string> args = ["-c", "core.quotePath=false", "diff", "--name-only", "--no-renames"];
        if (filter != "") args.Add("--diff-filter=" + filter);
        return (await Shell.GitOk(repo, [.. args, from, to])).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    void Close(FactoryRun run, RunStatus status)
    {
        run.Status = status;
        run.FinishedAt = DateTimeOffset.Now;
        store.Save(run);
    }
}
