using System.Text.Json;
using System.Text.RegularExpressions;

namespace ForwardFactory;

/// <summary>
/// IDE mode: the agent is the Copilot chat of VS Code or Visual Studio. The factory does not launch it, it acts as its judge.
/// It works in the open repo, so it never restores a file: it refuses and says what to undo.
/// The messages address the agent: it is the one that reads them.
/// </summary>
public class Ide(Store store, Pipeline pipeline, string repo)
{
    readonly Store store = store;
    readonly Pipeline pipeline = pipeline;
    string Repo => repo;
    const int MaxStopBlocks = 3;

    public static bool Handles(string[] args) =>
        args.Length > 0 && (Commands.Contains(args[0]) || args[0] is "hook-stop" or "hook-tool");

    public static readonly string[] Commands = ["start", "spec", "spec-review", "approve", "check", "finish", "sign", "return", "resume", "stop", "status", "clarify", "revise", "allow-tests"];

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
            var said = args[0] switch
            {
                "start" => await ide.Start(args.Contains("--safety-net") ? TicketKind.SafetyNet : args.Contains("--new") ? TicketKind.NewSoftware : TicketKind.Feature, args.Contains("--allow-test-changes")),
                "spec" => await ide.Spec(),
                "spec-review" => await ide.ReadSpecReview(),
                "approve" => await ide.Approve(),
                "check" => await ide.Check(),
                "finish" => await ide.Finish(),
                "sign" => await ide.Sign((await Shell.Git(ide.Repo, "config", "user.name")).Output.Trim(), "the chat, command authorized by the user"),
                "return" => await ide.Return(string.Join(' ', args.Skip(1))),
                "resume" => await ide.Resume(string.Join(' ', args.Skip(1))),
                "clarify" => await ide.Clarify(),
                "allow-tests" => await ide.AllowTests(),
                "revise" => await ide.Revise(string.Join(' ', args.Skip(1))),
                "stop" => await ide.Stop(),
                "hook-stop" => await ide.HookStop(),
                _ => await ide.Status(),
            };
            Console.WriteLine(hook ? said : (await ide.Current() is { } at ? Flow(at) + await Follow(at) + "\n\n" : "") + said);
            return 0;
        }
        // A hook must never block Copilot because the factory has a problem.
        catch (Exception) when (hook) { Console.WriteLine("{}"); return 0; }
        catch (FactoryException ex) { Console.WriteLine(ex.Message); return 1; }
    }

    // ---------- called by the interface ----------

    static async Task<Ide> At(string repo)
    {
        var store = new Store("ide");
        var top = await Shell.Git(repo, "rev-parse", "--show-toplevel");
        if (!top.Ok) throw new FactoryException($"This folder is not a git repo: {repo}");
        return new Ide(store, new Pipeline(store, null!, null!), Path.GetFullPath(top.Output.Trim()));
    }

    static bool InProgress(FactoryRun run) => run.Status is not (RunStatus.Ready or RunStatus.Stopped);

    /// <summary>The title of the ticket open in this repo, null if it is free.</summary>
    public static async Task<string?> OpenTicket(string repo) =>
        await (await At(repo)).Current() is { } run && InProgress(run) ? run.Title : null;

    /// <summary>Puts the repo back on its starting branch and writes the ticket there, ready for the chat agent to start.</summary>
    public static async Task<string> WriteTicket(IdeTicket t) => await (await At(t.Repo)).Write(t);

    /// <summary>Puts the repo back on its starting branch, ready for another ticket.</summary>
    public static async Task Free(string repo, bool setAside) => await (await At(repo)).Free(setAside);

    /// <summary>"Approve the spec" in the interface: the same approval as `factory approve`.</summary>
    public static async Task ApproveFromPage(string id, Approval a)
    {
        var (ide, run) = await Reviewed(id);
        ide.SameSpec(run);
        if (File.Exists(ide.Comments)) throw new FactoryException("Your comments are still waiting for the agent. Tell it to continue in the chat: it corrects the spec, then you approve.");
        await SpecReview.Decide(ide.store, ide.pipeline, run, a);
        await ide.Approve();
    }

    /// <summary>Leaves the comments for the agent, which reads them when the user tells it to continue.</summary>
    public static async Task CommentFromPage(string id, string comment)
    {
        if (string.IsNullOrWhiteSpace(comment)) throw new FactoryException("Say what must be corrected in the spec.");
        var (ide, run) = await Reviewed(id);
        run.UserRemarks += comment.Trim() + "\n";
        ide.store.Save(run);
        Directory.CreateDirectory(Path.GetDirectoryName(ide.Comments)!);
        await File.AppendAllTextAsync(ide.Comments, comment.Trim() + "\n");
        // Back to the agent: the page shows it, and waits for the corrected spec.
        run.Stage = Stage.Spec;
        run.Status = RunStatus.Running;
        ide.store.Save(run);
    }

    /// <summary>Conditional acceptance of a test that is not met. On the page only: no command does it, so the agent cannot.</summary>
    public static async Task WaiveFromPage(string id, WaiverRequest w)
    {
        var run = new Store("ide").Get(id) ?? throw new FactoryException("Ticket not found.");
        var ide = await At(run.Repo);
        if ((await ide.Current()) is not { } open || open.Id != id || open.SpecCommit == "" || !(InProgress(open) || open.Status is RunStatus.Failed or RunStatus.Stopped)) throw new FactoryException("A test is accepted with a condition after the approval of the spec, and before the signature.");
        await TestCases.Waive(ide.store, open, ide.Names(open), w, (await Shell.Git(ide.Repo, "config", "user.name")).Output.Trim());
    }

    List<string> Names(FactoryRun run) => [.. Trace.Scenarios(pipeline.SpecFolder(run)).Select(s => s.Name)];

    public static async Task SignFromPage(string id, string name, string? condition = null)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new FactoryException("Write your name to sign.");
        var (ide, run) = await Reviewed(id, RunStatus.AwaitingProof);
        if (run.GreenTree != await ide.Tree()) throw new FactoryException("The code changed after this evidence was produced, so it cannot be signed. Send it back to the agent so that it runs the checks again.");
        await ide.Sign(name.Trim(), "the Forward Factory page", condition);
    }

    public static async Task ReturnFromPage(string id, string reason)
    {
        if (string.IsNullOrWhiteSpace(reason)) throw new FactoryException("Say what is wrong with the evidence.");
        await (await Reviewed(id, RunStatus.AwaitingProof)).Item1.Return(reason);
    }

    /// <summary>The agent is stuck: the user lets it try again, with a hint if they have one.</summary>
    public static async Task ResumeFromPage(string id, string hint)
    {
        var run = new Store("ide").Get(id) ?? throw new FactoryException("Ticket not found.");
        var ide = await At(run.Repo);
        if ((await ide.Current())?.Id != id) throw new FactoryException($"The repository is no longer on the branch of this ticket. Run `git switch {run.Branch}`, then try again.");
        await ide.Resume(hint);
    }

    static async Task<(Ide, FactoryRun)> Reviewed(string id, RunStatus waiting = RunStatus.AwaitingSpec)
    {
        var run = new Store("ide").Get(id) ?? throw new FactoryException("Ticket not found.");
        var ide = await At(run.Repo);
        if (await ide.Current() is not { } open || open.Id != id || open.Status != waiting)
            throw new FactoryException("This ticket is no longer waiting for your decision here. Check where the chat stands.");
        return (ide, open);
    }

    string Comments => Path.Combine(repo, ".factory", "spec-comments.md");

    /// <summary>Where the ticket stands, in one line that any chat can display. A Mermaid diagram does not render everywhere.</summary>
    static string Flow(FactoryRun run)
    {
        var at = (run.Status, run.Stage) switch { (RunStatus.Ready, _) => 8, (_, Stage.Sign) => 7, (_, Stage.Spec) => 1, (_, Stage.SpecReview) => 2, (_, Stage.Approve) => 3, (_, Stage.Sensors) => 5, (_, Stage.Review) => 6, _ => 4 };
        var reds = run.RedsSinceReturn;
        var steps = new[] { "Ticket", "Spec", "Spec review", "Your approval", "Code", "Checks", "Review", "Your signature", "Your pull request" }.Select((s, i) =>
            i < at ? $"✅ {s}" : i > at ? $"⬜ {s}" : $"{(run.Status is RunStatus.Failed or RunStatus.Stopped ? "⛔" : i is 3 or 7 or 8 ? "👉" : "🔵")} **{s}**{(i == 4 && reds > 0 ? $" (red {reds} time{(reds > 1 ? "s" : "")})" : "")}");
        return "Progress, to show to the user, translated:\n" + string.Join(" → ", steps) + "\nNow: " + at switch
        {
            1 => run.Kind == TicketKind.NewSoftware ? "the agent frames the need (lightweight BMAD), then writes the spec with OpenSpec and its risk-based test plan (BMAD Test Architect)." : "the agent writes the spec with OpenSpec and its risk-based test plan (BMAD Test Architect).",
            2 => "an agent without context reads the spec and says what is missing (EGM, Elephant-Goldfish Model).",
            3 => "the user reads the spec and freezes it.",
            4 => "the agent codes the tasks of the OpenSpec change, at least one test per scenario.",
            5 => "the factory runs the gates: zones, build, tests, test quality (BMAD Test Architect), security, traceability, and the Golden Master if there is one.",
            6 => "a second agent, with its own context, reviews the diff.",
            7 => "the user reads the evidence, then signs it or sends it back.",
            _ => "the user reads the diff and opens the pull request.",
        };
    }

    static async Task<string> Follow(FactoryRun run) => await Pages.Ticket(run.Id) is { } page
        ? $"\nFollow it live, give this link too: {page}"
        : "\nThe Forward Factory page is closed. Tell the user: double-click `Forward Factory.cmd`, and the ticket shows up in the browser.";

    /// <summary>The box that tells the user what is expected of them. The factory writes it, the agent copies it.</summary>
    static string YourTurn(string step, params (string Label, string Text)[] lines) =>
        "\n\nEnd your reply with this block, translated into the user's language, links unchanged, and write nothing after it:\n\n"
        + $"---\n### 👉 YOUR TURN: {step}\n" + string.Join('\n', lines.Select(l => $"- **{l.Label}:** {l.Text}"));

    async Task<string> SpecTurn(FactoryRun run)
    {
        var page = await Pages.Ticket(run.Id);
        var hidden = (await TestCases.Load(repo, await Config(run)))?.Cases.Count ?? 0;
        if (page is not null) { Pages.Show(run, "spec", page); store.Save(run); }
        return YourTurn("step 4 of 9, approve the spec",
            ("To do", page is null ? $"read `openspec/changes/{run.Id}/`. To read it as a page, double-click `Forward Factory.cmd`" : $"[read the spec as a page]({page}), and correct it there if you like"),
            ("If it is right", page is null ? "reply \"I approve\"" : "click \"Approve\" on the page, or reply \"I approve\" here"),
            ("Customer acceptance tests", $"{TestCases.Covered(run)} in the spec, {hidden} hidden, replayed at the end" + (hidden == 0 ? ". You can add hidden ones on the page, before approving" : "")),
            ("If not", "say here what to change"),
            ("Then", "the factory codes and tests on its own until the review"));
    }

    async Task Free(bool setAside)
    {
        await Pipeline.ExcludeFactoryDir(repo);
        if (await Current() is { } open && InProgress(open))
        {
            if (!setAside) throw new FactoryException($"The ticket '{open.Title}' is still open in this repo. Finish it in the chat, or tick 'Set it aside'.");
            // Its work stays on its branch, including what was not committed.
            await Shell.GitOk(repo, "add", "-A");
            await Pipeline.CommitIndex(open, repo, $"wip: {open.Title}");
            Close(open, RunStatus.Stopped);
        }
        if (await Shell.GitOk(repo, "status", "--porcelain") is { Length: > 0 } dirty)
            throw new FactoryException($"The repo has uncommitted changes. Commit or stash them, then try again.\n{dirty}");
        await LeaveFinishedTicket();
    }

    async Task<string> Write(IdeTicket t)
    {
        if (string.IsNullOrWhiteSpace(t.Title) || string.IsNullOrWhiteSpace(t.Description)) throw new FactoryException("A title and an expected behaviour are required.");
        await Free(t.SetAside);
        var file = Path.Combine(Directory.CreateDirectory(Path.Combine(repo, ".factory")).FullName, "ticket.md");
        await File.WriteAllTextAsync(file, $"# {t.Title.Trim()}\n\n{t.Description.Trim()}\n");
        var options = (t.Kind switch { TicketKind.SafetyNet => " --safety-net", TicketKind.NewSoftware => " --new", _ => "" }) + (t.AllowTestChanges ? " --allow-test-changes" : "");
        return $"Follow the instructions in .github/agents/forward-factory.agent.md and answer me in the language of the ticket. The ticket is already written in .factory/ticket.md, do not rewrite it. First tell me in a short list what you are about to add to the software, then run `factory start{options}` and write the spec.";
    }

    /// <summary>A finished ticket leaves the repo on its branch: the next one starts again from the original branch.</summary>
    async Task LeaveFinishedTicket()
    {
        if (await Current() is { } done && !InProgress(done)) await Shell.GitOk(repo, "switch", done.BaseBranch);
        await Pipeline.LeaveSetupBranch(repo);
    }

    // ---------- before the ticket: the idea is refined with the user ----------

    /// <summary>
    /// The agent brings its question or its brief, then the command waits for the user, who answers on the page: one chat for the whole
    /// conversation, and no model call while they think. If they take longer, the chat stops and the page calls it back.
    /// </summary>
    async Task<string> Clarify()
    {
        if (Clarification.Open(repo) is not { } c) throw new FactoryException("No idea is being refined in this repository. Run `factory status`.");
        if (!c.Seen) { c.Seen = true; c.Save(); }
        var file = Clarification.ReplyFile(repo);
        var brought = File.Exists(file);
        if (brought && c.AgentTurn)
        {
            var text = await File.ReadAllTextAsync(file);
            try { c.Take(text); }
            catch (FactoryException ex) { throw new FactoryException($"{ex.Message}\nCorrect .factory/clarify-reply.json, then run `factory clarify` again."); }
        }
        File.Delete(file);
        if (c.AgentTurn) return Prompts.Clarify(c, true, null);

        var most = int.TryParse(Environment.GetEnvironmentVariable("FORWARD_FACTORY_WAIT"), out var s) ? s : 180;
        var now = await Clarification.Wait(c.Id, TimeSpan.FromSeconds(most));
        if (now is null) return "The user discarded this idea. Stop here, there is nothing to do.";
        if (now.Done) return "The user is done refining, and the ticket is written in .factory/ticket.md.\nNext: " + now.Prompt;
        if (now.AgentTurn) return brought ? Prompts.ClarifyNext(now) : Prompts.Clarify(now, true, null);
        return "The user needs more time. Stop here and end your reply, do not run anything else: the page calls you back when they have answered."
            + YourTurn("refine the idea", ("To do", $"{(now.Brief is null ? "answer the question" : "read the brief")} on the Forward Factory page, http://127.0.0.1:{Pages.Port}/?idea={now.Id}"));
    }

    async Task<string> Start(TicketKind kind, bool allowTestChanges)
    {
        await Pipeline.ExcludeFactoryDir(repo);
        if (await Current() is { } open && InProgress(open))
            throw new FactoryException($"Ticket {open.Id} is already open on this branch. Run `factory status`.");
        if (Clarification.Open(repo) is not null) throw new FactoryException("The user is still refining this idea, there is no ticket yet. Run `factory clarify`.");
        var ticket = Path.Combine(repo, ".factory", "ticket.md");
        if (!File.Exists(ticket)) throw new FactoryException("Write the ticket to .factory/ticket.md first: title on the first line, then the expected behaviour.");
        var text = (await File.ReadAllTextAsync(ticket)).Trim();
        var title = text.Split('\n')[0].TrimStart('#', ' ').Trim();
        if (title.Length == 0) throw new FactoryException(".factory/ticket.md is empty.");
        if (await Shell.GitOk(repo, "status", "--porcelain") is { Length: > 0 } dirty)
            throw new FactoryException($"The working tree has uncommitted changes. Ask the user to commit or stash them, then retry.\n{dirty}");
        await LeaveFinishedTicket();
        if (Shell.OpenSpec() is null) throw new FactoryException("OpenSpec is not installed. Ask the user to run the Forward Factory installer.");
        foreach (var f in new[] { "openspec/config.yaml", "factory.json" })
            if (!(await Shell.Git(repo, "cat-file", "-e", "HEAD:" + f)).Ok)
                throw new FactoryException($"{f} is not committed. Ask the user to commit the files added by the installer, then retry.");
        var baseBranch = await Shell.GitOk(repo, "rev-parse", "--abbrev-ref", "HEAD");
        if (baseBranch.StartsWith("factory/")) throw new FactoryException("You are on the branch of a previous ticket. Ask the user to switch to their main branch, then retry.");

        var run = new FactoryRun
        {
            Id = Pipeline.NewId(title), Repo = repo, Title = title.Length > 100 ? title[..100] : title, Description = text, Engine = "ide",
            Kind = kind, AllowTestChanges = allowTestChanges, Timed = true,
            BaseBranch = baseBranch, TargetBranch = await Pipeline.TargetOf(repo, baseBranch), BaseCommit = await Shell.GitOk(repo, "rev-parse", "HEAD"), Status = RunStatus.Running, Stage = Stage.Spec,
        };
        store.Save(run);
        // Software that does not exist yet has nothing to break: the installer has just built its skeleton.
        var fresh = kind == TicketKind.NewSoftware;
        var red = fresh ? null : (await pipeline.RunSensors(run, await Config(run), default, true)).FirstOrDefault(c => !c.Ok);
        await Pipeline.IgnoreLeftovers(repo);
        if (red is not null)
        {
            Close(run, RunStatus.Failed);
            throw new FactoryException($"The code is already red before any change (check \"{red.Name}\"). Tell the user to repair it first, do not fix it as part of this ticket.\n{red.Detail}");
        }
        await Shell.GitOk(repo, "switch", "-c", run.Branch);
        await Refresh(run);
        await Shell.Exec(Shell.OpenSpec()!, ["new", "change", run.Id], repo, null, default);
        await File.WriteAllTextAsync(Path.Combine(repo, ".factory", "spec-guide.md"), Prompts.Guide(run) + (Impact.Digest(repo) is { Length: > 0 } past ? "\n## " + past + "\n" : ""));
        return $"Ticket opened on branch {run.Branch}. {(fresh ? "The project is still empty." : "The existing checks are green.")}\nNext: read `.factory/spec-guide.md`, it holds the ticket and every format. Write all the files of the change `{run.Id}` in one go, then run `factory spec` once.\n{Direct}";
    }

    /// <summary>A chat may delegate each command to a sub-agent: one more model call, and its summary drops the link and the box for the user.</summary>
    const string Direct = "Run every `factory` command yourself in the terminal, never through an execution sub-agent: you need its exact output. Do not run `openspec` and do not load skills for this. "
        + "Create and edit files with your file editor, never from the terminal. In the terminal, one simple command per call: no script, no variable, no loop, otherwise the user has to confirm it by hand. Group what does not depend on each other: read all the files you need in one turn, write them all in one turn.";

    async Task<string> Spec()
    {
        var run = await Need(Stage.Spec, Stage.SpecReview, Stage.Approve);
        // Otherwise the agent goes on correcting on its own, and the user loses the spec they are reading.
        if (run.Stage == Stage.Approve) throw new FactoryException("The spec is in the hands of the user, who is reading it. Do not change it any more, even if the reviewer still sees gaps: they decide. Stop here and end your reply.\n"
            + "Only if the user asked for a change in a new message: run `factory revise <their words>`, apply it, then run `factory spec`.");
        var outside = (await Changes(run.BaseCommit, await Tree(), "")).Where(f => !f.StartsWith($"openspec/changes/{run.Id}/")).ToList();
        if (outside.Count > 0) throw new FactoryException($"The spec step may only write under openspec/changes/{run.Id}/. Undo these changes:\n{string.Join('\n', outside)}");
        // Everything at once: each problem reported alone would cost one more round trip.
        var change = Path.Combine(repo, "openspec", "changes", run.Id);
        string?[] problems = [
            await Invalid(run),
            run.Kind == TicketKind.NewSoftware && !File.Exists(Path.Combine(change, "brief.md")) ? "brief.md is missing. " + Prompts.Framing(run.Id) : null,
            Provenance.Problem(run, change),
            TestCases.Problem(run, change),
            TestPlan.Problem(run.Id, change)];
        if (problems.Any(p => p is not null)) throw new FactoryException(string.Join("\n\n", problems.Where(p => p is not null)) + "\n\nFix all of it in one go, then run `factory spec` again.");
        // The agent has just revised the spec: the comments from the page are handled.
        File.Delete(Comments);
        // A repo prepared before this step does not have the reviewer.
        if (!File.Exists(Path.Combine(repo, ".github", "agents", "forward-factory-goldfish.agent.md"))) return await AskApproval(run);
        File.Delete(SpecReviewFile);
        run.Stage = Stage.SpecReview;
        run.Status = RunStatus.Running;
        store.Save(run);
        return $"The spec is valid.\nNext: call the custom agent named exactly `Forward Factory Goldfish` as a sub-agent. Not `Forward Factory`, which is you. Give it only the change name, `{run.Id}`: no summary, no context. It only reads files and needs no command. If this chat cannot call it, ask the user to open a new chat, pick `Forward Factory Goldfish`, type the change name and paste the answer here. Save its full answer, unedited, to .factory/spec-review.md, then run `factory spec-review`.";
    }

    string SpecReviewFile => Path.Combine(repo, ".factory", "spec-review.md");

    async Task<string> ReadSpecReview()
    {
        var run = await Need(Stage.SpecReview);
        var review = File.Exists(SpecReviewFile) ? await File.ReadAllTextAsync(SpecReviewFile) : throw new FactoryException("No spec review yet. Call the `Forward Factory Goldfish` agent and save its answer to .factory/spec-review.md.");
        if (Pipeline.Ready(review) is not { } ready) throw new FactoryException("The answer has no `VERDICT: READY` or `VERDICT: GAPS` line. Call the agent again.");
        run.SpecReview = Agent.Tail(review, 4000);
        run.SpecReviews++;
        // A single round trip: after that, the human judges what is left.
        if (!ready && run.SpecReviews == 1)
        {
            run.Stage = Stage.Spec;
            store.Save(run);
            return Prompts.Gaps + "Then run `factory spec` again.";
        }
        return await AskApproval(run);
    }

    /// <summary>The spec changed since it was given to the user: they read it again before it is frozen.</summary>
    void SameSpec(FactoryRun run)
    {
        var now = SpecReview.Print(pipeline, run);
        if (run.SpecShown is null || run.SpecShown == now) return;
        run.SpecShown = now;
        store.Save(run);
        throw new FactoryException("The agent changed the spec after giving it to you, so nothing was approved. The new version is displayed: read it again, then approve.");
    }

    /// <summary>The user asks for a change in the chat: the only way back from their approval to the spec, with the comments of the page.</summary>
    /// <summary>The agents, the hook and the launcher of this version, committed apart at the start of the ticket: nobody has to run the installer again after an update.</summary>
    async Task Refresh(FactoryRun run)
    {
        var from = Path.Combine(AppContext.BaseDirectory, "ide");
        if (!Directory.Exists(from)) return;
        List<string> changed = [];
        foreach (var file in Directory.EnumerateFiles(from, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 }))
        {
            var name = Path.GetRelativePath(from, file).Replace('\\', '/');
            var to = Path.Combine(repo, name);
            static string Text(string f) => File.ReadAllText(f).Replace("\r\n", "\n");
            if (File.Exists(to) && Text(to) == Text(file)) continue;
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            File.Copy(file, to, true);
            changed.Add(name);
        }
        if (changed.Count == 0) return;
        await Shell.GitOk(repo, ["add", "-f", "--", .. changed]);
        await Pipeline.CommitIndex(run, repo, "chore: update the Forward Factory files of the project");
        run.BaseCommit = await Shell.GitOk(repo, "rev-parse", "HEAD");
        store.Save(run);
    }

    /// <summary>The approved spec contradicts an existing test: without this, the agent can only go round in circles until it is stopped.</summary>
    async Task<string> AllowTests()
    {
        // The agent may have stopped the ticket to ask: the yes of the user resumes it.
        var run = await Current() is { Status: RunStatus.Failed or RunStatus.Stopped, SpecCommit: not "" } stopped ? stopped
            : await Need(Stage.Spec, Stage.SpecReview, Stage.Approve, Stage.Code, Stage.Sensors, Stage.Review);
        if (run.Status is RunStatus.Failed or RunStatus.Stopped)
        {
            run.Resumes.Add(new("Existing tests may change where the spec changes the behaviour they check.", DateTimeOffset.Now));
            (run.StopBlocks, run.Status, run.Stage, run.FinishedAt) = (0, RunStatus.Running, Stage.Code, null);
        }
        run.AllowTestChanges = true;
        run.GreenTree = null;
        store.Save(run);
        return "The user allows changes to existing tests, only where the approved spec changes the behaviour they check.\nNext: change these tests and nothing else in them, then go on where you were (`factory status` says where).";
    }

    async Task<string> Revise(string words)
    {
        var run = await Need(Stage.Approve);
        if (string.IsNullOrWhiteSpace(words)) throw new FactoryException("Give the words of the user: `factory revise <what they asked for>`.");
        run.Stage = Stage.Spec;
        run.Status = RunStatus.Running;
        store.Save(run);
        return "The spec is yours again.\nNext: apply what the user asked, nothing more, then run `factory spec`.";
    }

    async Task<string> AskApproval(FactoryRun run)
    {
        run.Stage = Stage.Approve;
        run.Status = RunStatus.AwaitingSpec;
        run.SpecShown = SpecReview.Print(pipeline, run);
        store.Save(run);
        var impact = await Impact.Of(store, pipeline, run);
        var touched = impact.Requirements.Count == 0 ? "" : "\nThis ticket changes EXISTING behaviour. Tell the user first, clearly set apart:\n"
            + string.Join('\n', impact.Requirements.Select(t => $"- {t.Kind}: \"{t.Requirement}\"{(t.Items.Count == 0 ? "" : ", proved until now by " + string.Join(", ", t.Items.SelectMany(i => i.Tests).Distinct().Select(n => $"`{n}`")))}"));
        var added = Provenance.Added(pipeline.SpecFolder(run));
        var extra = added.Count == 0 ? "" : "\nNobody asked for these scenarios, the agent ADDED them. List them apart, so that the user can refuse each one:\n" + string.Join('\n', added.Select(a => $"- \"{a.Scenario.Name}\": {a.Origin.Why}"));
        var high = TestPlan.HighRisk(pipeline.SpecFolder(run));
        var risks = high.Count == 0 ? "" : "\nHighest risks of the test plan (BMAD Test Architect). Give them to the user, who may correct a score:\n" + string.Join('\n', high.Take(10).Select(x => $"- \"{x.Scenario.Name}\": {x.Plan.Score} out of 9, {x.Plan.Priority}, {x.Plan.Level} test. {x.Plan.Why}"));
        var gaps = run.SpecReview is { } r && Pipeline.Ready(r) == false ? "\nThe context-free reader still sees gaps. Give them to the user, they decide." : "";
        return "The spec is ready for the user.\nNext: summarize the scenarios and assumptions for the user, then STOP: end your reply and wait. The spec is theirs now: do not correct anything, do not run `factory spec` again. Run `factory approve` only after they approve in a new message. If they ask for a change there, run `factory revise <their words>` first." + touched + extra + risks + gaps + await SpecTurn(run);
    }

    async Task<string> Approve()
    {
        var run = await Need(Stage.Approve);
        SameSpec(run);
        if (File.Exists(Comments)) throw new FactoryException("The user left comments in .factory/spec-comments.md. Apply them to the spec, then run `factory spec`.");
        await Validate(run);
        await Shell.GitOk(repo, "add", "--", $"openspec/changes/{run.Id}");
        await Pipeline.CommitIndex(run, repo, $"spec: {run.Title}");
        run.SpecCommit = await Shell.GitOk(repo, "rev-parse", "HEAD");
        run.Stage = Stage.Code;
        run.Status = RunStatus.Running;
        store.Save(run);
        return "The spec is frozen and committed. The user may have edited it on the page: read it again before coding.\nNext: " + CodeStep(run);
    }

    /// <summary>Everything the code step needs. A chat restarted from the page has no memory: without this it reads the whole repository again, and never sees the rules below.</summary>
    static string CodeStep(FactoryRun run) =>
        $"read these files of `openspec/changes/{run.Id}/` once: `specs/*/spec.md`, `test-plan.json`, `tasks.md`. They replace the ticket, the spec guide, the brief, the proposal, the history and the chat before the approval: do not read those again. "
        + (run.Kind == TicketKind.NewSoftware && run.Iterations.Count == 0 ? "The software is new: there is no code of its own to analyse, only the starting skeleton. " : "In the code, read only what the spec touches. ")
        + Context.Reminder(run)
        + (run.AllowTestChanges ? "Existing tests may change only where the spec changes the behaviour they check. " : "Existing tests are locked: never change or delete them. If the approved spec contradicts one of them, do not look for a way around and do not check again: name the test, ask the user whether it may change, end your reply, and run `factory allow-tests` only after their yes. ") + "Everything under `openspec/` except tasks.md is locked. Then implement it with one test per scenario in new test files, tick tasks.md. Put many inputs of the same kind in one data-driven test (Theory, test.each, parametrize). Do not replay the cases by hand in the terminal, one command each: the tests do it in one go. Then run `factory check`: it runs the build, the tests and every gate, and lists every problem at once.\n" + Direct + "\n\n" + TestQuality.Rules + "\n" + Prompts.Limits + "\nA separate review comes next. Check your own work against its criteria before `factory check`, a rejection costs a whole round:\n" + Prompts.Reasons + "\n" + "\n" + Trace.Format;

    static string ReviewStep(FactoryRun run) => $"Next: call the custom agent named exactly `Forward Factory Review` as a sub-agent for `{run.Id}`. Not `Forward Factory`, which is you. Save its full answer to .factory/review.md, then run `factory finish`." + (run.ReviewedTree is null ? "" : " Give it this message too, word for word:" + Prompts.Again);

    async Task<string> Check()
    {
        var run = await Need(Stage.Code, Stage.Sensors, Stage.Review);
        var cfg = await Config(run);
        run.StopBlocks = 0;
        // Asked again without any change, of the code or of the hidden tests: the answer is known.
        if (run.GreenTree is { } green && run.Stage == Stage.Review && green == await Tree() && new[] { Path.Combine(repo, ".factory", "trace.json"), TestCases.FileOf(repo) }.All(f => File.GetLastWriteTimeUtc(f) < File.GetLastWriteTimeUtc(Report.PathOf(store, run))))
            return $"GREEN already: nothing changed since the last check.\n{ReviewStep(run)}";
        run.GreenTree = null;
        await KeepReview(run);
        if (run.Iterations.LastOrDefault() is { Green: false } refused && refused.Checks[^1].Name == "review" && run.RedsSinceReturn >= cfg.MaxIterations)
        {
            await Report.Write(store, pipeline, run);
            return Stuck(run, cfg, Pipeline.Red(refused)!);
        }
        // Saved right away: the page shows the check in progress.
        run.Stage = Stage.Sensors;
        store.Save(run);
        run.Stage = Stage.Code;
        var it = new Iteration { Number = run.Iterations.Count + 1 };
        run.Iterations.Add(it);

        // Additions are allowed, except in the factory's own files.
        var tree = await Tree();
        var modified = await Changes(run.SpecCommit, tree, "MDT");
        var added = (await Changes(run.SpecCommit, tree, "A")).Where(Pipeline.IsFactoryFile);
        var locked = modified.Where(f => Pipeline.IsLocked(run, cfg, f)).Concat(added).ToList();
        if (locked.Count > 0)
            it.Checks.Add(new("locked files", false, 0, $"These files are locked. Restore each one with `git restore --source={run.SpecCommit[..10]} -- <file>`, or delete it if it is new:\n{string.Join('\n', locked)}"));
        else
        {
            it.Checks.AddRange(await pipeline.Gates(run, cfg, default));
            if (Pipeline.Runnable(cfg, it.Checks) && await TestCases.Load(repo, cfg) is { } hidden) it.Checks.Add(await TestCases.Replay(store, run, hidden, default));
        }
        var summary = string.Join('\n', it.Checks.Select(c => $"{(c.Ok ? "PASS" : "FAIL")} {c.Name}"));
        it.Green = it.Checks.All(c => c.Ok);
        if (it.Green) run.GreenTree = tree;
        await Report.Write(store, pipeline, run);
        if (Pipeline.Red(it) is { } red)
        {
            if (run.RedsSinceReturn >= cfg.MaxIterations)
            {
                return $"{summary}\n\n{Stuck(run, cfg, red)}";
            }
            store.Save(run);
            return $"{summary}\n\n{red}\n\nRED ({run.RedsSinceReturn} of {cfg.MaxIterations}).\nNext: fix every cause above in one go. A test renamed or replaced must be renamed in .factory/trace.json too. Then run `factory check` again.";
        }
        run.Stage = Stage.Review;
        var dir = Directory.CreateDirectory(Path.Combine(repo, ".factory")).FullName;
        await File.WriteAllTextAsync(Path.Combine(dir, "diff.patch"), await Shell.GitOk(repo, "diff", run.SpecCommit, tree));
        run.ToReview = tree;
        if (run.ReviewedTree is { } seen) await File.WriteAllTextAsync(Path.Combine(dir, Prompts.Since), await Shell.GitOk(repo, "diff", seen, tree));
        // A review is only valid for the code it read.
        File.Delete(Path.Combine(dir, "review.md"));
        store.Save(run);
        return $"{summary}\n\nGREEN.\n{ReviewStep(run)}";
    }

    /// <summary>Too many red rounds, whether from the checks or from the review: the user takes over.</summary>
    string Stuck(FactoryRun run, FactoryConfig cfg, string red)
    {
        Close(run, RunStatus.Failed);
        return $"{red}\n\nRED {cfg.MaxIterations} times. Stop now. Explain to the user what still fails and what you tried. Only they can decide to run `factory resume`."
            + YourTurn("the factory is stuck", ("To do", "read what still fails above, or on the page"), ("To try again", "write a hint on the page and click \"Try again\", or reply here with a hint or \"resume\""), ("To give up", "reply \"stop\". The code stays on its branch"));
    }

    /// <summary>The review that has just been answered: a rejection is a red round like the others, and the next review starts from it.</summary>
    async Task KeepReview(FactoryRun run)
    {
        var file = Path.Combine(repo, ".factory", "review.md");
        if (!File.Exists(file)) return;
        // Without a green check of this ticket before it, the file comes from another ticket.
        if (run.ToReview is not null && await File.ReadAllTextAsync(file) is var text && Pipeline.Verdict(text) is { } verdict)
        {
            if (verdict != "PASS" && run.Iterations.LastOrDefault() is { Green: true } last)
            {
                last.Checks.Add(new("review", false, 0, Agent.Tail(text, 4000)));
                last.Green = false;
            }
            run.ReviewedTree = run.ToReview;
            File.Move(file, Path.Combine(repo, ".factory", Prompts.Previous), true);
        }
        else File.Delete(file);
    }

    async Task<string> Finish()
    {
        var run = await Need(Stage.Code, Stage.Review);
        if (run.GreenTree is null || run.GreenTree != await Tree())
            throw new FactoryException("The code changed since the last green check, or was never green. Run `factory check`.");
        var file = Path.Combine(repo, ".factory", "review.md");
        var review = File.Exists(file) ? await File.ReadAllTextAsync(file) : throw new FactoryException("No review yet. Call the `Forward Factory Review` agent and save its answer to .factory/review.md.");
        if (Pipeline.Verdict(review) != "PASS") throw new FactoryException("The review did not end with VERDICT: PASS. Fix the findings, run `factory check`, then ask for a new review.");
        run.ReviewSummary = Agent.Tail(review, 4000);
        run.Stage = Stage.Sign;
        run.Status = RunStatus.AwaitingProof;
        File.Delete(Refusal);
        await Report.Write(store, pipeline, run);
        store.Save(run);
        return "Everything is green and reviewed. The user must now read the evidence and sign it. Stop and wait. Run `factory sign` only after they say they sign, in a new message. If they refuse, run `factory return <their remark>`." + await ProofTurn(run);
    }

    async Task<string> ProofTurn(FactoryRun run)
    {
        var page = await Pages.Ticket(run.Id);
        if (page is not null) { Pages.Show(run, "proof", page); store.Save(run); }
        var tryIt = await Report.TryIt(store, run);
        return YourTurn("step 8 of 9, sign the evidence",
            ("Read", page is null ? $"the test report, `{Report.PathOf(store, run)}`: every requirement with its code, its tests and their result" : $"[the test report](http://127.0.0.1:{Pages.Port}/api/report/{run.Id}): every requirement with its code, its tests and their result"),
            ("To confirm", Pipeline.ToConfirm(run.ReviewSummary) is { Count: > 0 } open ? string.Join(" / ", open) : "nothing: the reviewer found no rule that can be read in two ways"),
            ("Try it by hand", (tryIt.Count == 0 ? "" : string.Join(" then ", tryIt.Select(c => $"`{c}`")) + ". ") + "Section 10 of the report lists every case to replay, with the expected result"),
            ("If the evidence holds", page is null ? "reply \"I sign\"" : $"[sign on the page]({page}), or reply \"I sign\" here"),
            ("Acceptable for now", "on the page, write your condition and click \"Sign with this condition\": it does not block the pull request and stays in the report"),
            ("If not", "say what is wrong: the agent goes back to the code and brings new evidence"));
    }

    string Refusal => Path.Combine(repo, ".factory", "proof-comments.md");

    /// <summary>The human refuses the evidence: back to the code, with their remark.</summary>
    async Task<string> Return(string reason)
    {
        var run = await Need(Stage.Sign);
        if (string.IsNullOrWhiteSpace(reason)) throw new FactoryException("Give the user's remark: `factory return <what is wrong>`.");
        run.Returns.Add(new(reason.Trim(), DateTimeOffset.Now));
        run.Stage = Stage.Code;
        run.Status = RunStatus.Running;
        run.GreenTree = null;
        run.ReviewSummary = null;
        Directory.CreateDirectory(Path.GetDirectoryName(Refusal)!);
        await File.WriteAllTextAsync(Refusal, reason.Trim() + "\n");
        store.Save(run);
        return $"{Prompts.Returned}{reason.Trim()}\nNext: fix it, then run `factory check`.";
    }

    async Task<string> Sign(string name, string via, string? condition = null)
    {
        var run = await Need(Stage.Sign);
        if (run.GreenTree != await Tree())
        {
            run.Stage = Stage.Code;
            run.Status = RunStatus.Running;
            store.Save(run);
            throw new FactoryException("The code changed after the evidence was produced, so it cannot be signed. Run `factory check` again.");
        }
        run.Signature = new(name.Length > 0 ? name : "Unknown name", DateTimeOffset.Now, via, condition?.Trim());
        // The signed report goes into the same commit as the code: the evidence follows it.
        await Report.Write(store, pipeline, run, Path.Combine(Impact.HistoryOf(repo), run.Id));
        var archive = await Shell.Exec(Shell.OpenSpec()!, ["archive", run.Id, "--yes"], repo, l => store.Log(run, "  " + l), default);
        await Shell.GitOk(repo, "add", "-A");
        await Pipeline.CommitIndex(run, repo, $"feat: {run.Title}");
        Close(run, RunStatus.Ready);
        var report = $".forward-factory/history/{run.Id}/{Report.FileName}";
        return $"Done. Branch {run.Branch} is committed locally, nothing was pushed.{Try()}{(archive.Ok ? "" : "\nThe OpenSpec change could not be archived: tell the user to do it before merging.")}\nNext: ask the user to read the diff against {run.Target} and open the pull request themselves."
            + YourTurn("step 9 of 9, open the pull request", ("Read the code", $"the diff of `{run.Branch}` against `{run.Target}`, which was not modified"), ("If it is right", $"it is for you to push: `git push -u origin {run.Branch}`, then open a pull request to `{run.Target}`. Nothing was pushed"),
                ("Evidence", $"the signed report is in the branch: `{report}`"), ("If not", "open a new ticket with what to change"));
    }

    /// <summary>What it takes to try the software right away, in front of the person who asked for it.</summary>
    string Try()
    {
        var dist = Path.Combine(repo, "dist");
        var exe = Directory.Exists(dist) && Directory.EnumerateFileSystemEntries(dist).Any() ? "\nTell the user that the executable is in `dist/`, ready to run on this kind of system." : "";
        if (!File.Exists(Path.Combine(repo, "Dockerfile"))) return exe;
        var image = Regex.Replace(Path.GetFileName(repo).ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
        var port = File.ReadLines(Path.Combine(repo, "Dockerfile")).Select(l => Regex.Match(l, @"^\s*EXPOSE\s+(\d+)", RegexOptions.IgnoreCase)).FirstOrDefault(m => m.Success)?.Groups[1].Value;
        return $"{exe}\nTell the user how to try it where Docker is installed: `docker build -t {image} .` then `docker run --rm {(port is null ? "" : $"-p {port}:{port} ")}{image}`{(port is null ? "" : $", and open http://localhost:{port}")}.";
    }

    async Task<string> Resume(string hint)
    {
        var run = await Current();
        if (run is not { Status: RunStatus.Failed or RunStatus.Stopped } || run.SpecCommit == "") throw new FactoryException("Nothing to resume on this branch.");
        // The failed passes stay: the evidence must show the round trips.
        run.Resumes.Add(new(hint.Trim(), DateTimeOffset.Now));
        run.StopBlocks = 0;
        run.Status = RunStatus.Running;
        run.Stage = Stage.Code;
        run.FinishedAt = null;
        store.Save(run);
        return "Resumed.\nNext: " + (LastRed(run) ?? CodeStep(run));
    }

    /// <summary>What still fails, word for word: a new chat has not seen it, and running the check only to see it would cost a round.</summary>
    string? LastRed(FactoryRun run) => run.Iterations.LastOrDefault() is { Green: false } last && Pipeline.Red(last) is { } red
        ? $"the last check is red. Fix ALL of this in one go, then run `factory check`.\n\n{red}\n\n" + TestCases.Waived(run, Names(run)) + (run.Returns.LastOrDefault() is { } r ? $"The user had refused the evidence, their remark still holds: {r.Reason}\n\n" : "") + (run.Resumes.LastOrDefault() is { Reason: not "" } x ? $"The user's hint: {x.Reason}\n\n" : "") + "If you do not have the context of this ticket, " + CodeStep(run)
        : null;

    async Task<string> Stop()
    {
        var run = await Current() ?? throw new FactoryException("No ticket on this branch.");
        Close(run, RunStatus.Stopped);
        return $"Ticket {run.Id} stopped. The files are untouched, on branch {run.Branch}.";
    }

    async Task<string> Status()
    {
        if (Clarification.Open(repo) is not null) return "The user is refining an idea, there is no ticket yet.\nNext: run `factory clarify`.";
        if (await Current() is not { } run) return "No ticket on this branch.\nNext: write .factory/ticket.md, then run `factory start`.";
        var next = (run.Status, run.Stage) switch
        {
            (RunStatus.Ready, _) => "nothing, the ticket is finished.",
            (RunStatus.Failed or RunStatus.Stopped, _) => "ask the user. They can run `factory resume`.",
            (_, Stage.Spec) when File.Exists(Comments) => $"the user left comments on the spec in .factory/spec-comments.md. Read them and the files of `openspec/changes/{run.Id}/`, nothing else. Apply them, then run `factory spec`.",
            (_, Stage.Spec) => $"write the OpenSpec change named exactly `{run.Id}` with .factory/spec-guide.md, then run `factory spec`.",
            (_, Stage.SpecReview) => $"call the custom agent named exactly `Forward Factory Goldfish` as a sub-agent, not `Forward Factory`, with only the change name, `{run.Id}`, save its answer to .factory/spec-review.md, then run `factory spec-review`.",
            (_, Stage.Approve) when File.Exists(Comments) => "the user left comments on the spec in .factory/spec-comments.md. Apply them to the spec, then run `factory spec`.",
            (_, Stage.Approve) => "stop and wait for the user's approval, then run `factory approve`. Change nothing in the spec meanwhile." + await SpecTurn(run),
            (_, Stage.Review) => "call the custom agent named exactly `Forward Factory Review` as a sub-agent, not `Forward Factory`, save its answer to .factory/review.md, then run `factory finish`.",
            (_, Stage.Sign) => "wait for the user: `factory sign` if they sign the evidence, `factory return <their remark>` if they refuse it." + await ProofTurn(run),
            // After a refusal the last check is still the green one: a red one is more recent than the remark.
            _ when LastRed(run) is { } red => red,
            _ when File.Exists(Refusal) => $"{Prompts.Returned}{(await File.ReadAllTextAsync(Refusal)).Trim()}\n\nIf you do not have the context of this ticket, {CodeStep(run)}",
            _ => "the spec is approved and frozen. If you have just started, " + CodeStep(run),
        };
        return $"Ticket {run.Id}: {run.Title}\nStatus: {run.Status}, step: {run.Stage}, checks run: {run.Iterations.Count}\nNext: {next}";
    }

    // ---------- VS Code hooks ----------

    /// <summary>The agent wants to hand back. This is refused until the factory has concluded, with a limit: the human may want to stop.</summary>
    async Task<string> HookStop()
    {
        if (await Current() is not { Status: RunStatus.Running } run || run.SpecCommit == "" || run.StopBlocks >= MaxStopBlocks) return "{}";
        var reason = run.GreenTree is not null && run.GreenTree == await Tree()
            ? "The checks are green but the ticket is not finished. Get the independent review, save it to .factory/review.md, then run `factory finish`."
            : "The ticket is not finished: the current code has not passed `factory check`. Run it and fix what is red. If you need the user, run `factory stop` and explain why.";
        run.StopBlocks++;
        store.Save(run);
        // Two formats: the Copilot runtime reads the root, the older local engine of VS Code reads hookSpecificOutput.
        return JsonSerializer.Serialize(new { decision = "block", reason, hookSpecificOutput = new { hookEventName = "Stop", decision = "block", reason } });
    }

    /// <summary>Filters commands. Tool names change from one IDE to another, the "command" field does not.</summary>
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
        var tool = root.TryGetProperty("tool_name", out var name) || root.TryGetProperty("toolName", out name) ? name.GetString() ?? "" : "";
        Record(tool, args);
        if (args.ValueKind != JsonValueKind.Object || !args.TryGetProperty("command", out var c) || c.ValueKind != JsonValueKind.String) return "{}";
        var command = c.GetString()!;
        if (OnFactoryBranch() && Regex.IsMatch(command, @"holdouts|hidden-results|/api/(review|cases)"))
            return Decide("deny", "Forward Factory: the hidden acceptance tests of the user stay hidden.");
        if (OnFactoryBranch() && Writes.IsMatch(command))
            return Decide("deny", "Forward Factory: create and edit files with your file editor, not from the terminal, where the user has to confirm each time. Then run the command alone.");
        if (OnFactoryBranch() && ByHand.IsMatch(command) && Activity.Count(Folder(), "Runs ", ByHand, "▶ sensor") > MaxByHand)
            return Decide("deny", $"Forward Factory: {MaxByHand} runs by hand since the last check, that is enough. Put the remaining cases in one data-driven test (Theory, test.each, parametrize), then run `factory check`.");
        if (Regex.IsMatch(command, @"factory\.(cmd|sh)\S*\s+(approve|resume|sign|allow-tests)\b"))
            return Decide("ask", "Forward Factory: this command is yours. Accept only if you have read the spec or the evidence, if you want to restart a stopped ticket, or if existing tests may change.");
        if (Regex.IsMatch(command, @"(^|[\s;&|(])(git\s+(-[Cc]\s+\S+\s+|-\S+\s+)*(push|commit|reset|checkout|switch|worktree|merge|rebase)|gh|npm\s+publish|dotnet\s+nuget)(\s|$)") && OnFactoryBranch())
            return Decide("deny", "Forward Factory: commits, branch changes and publishing are done by `factory` or by the user, not by the agent.");
        if (Harmless(command)) return Decide("allow", "Forward Factory: this command reads, builds, runs or checks the software, or changes only this project on the branch of the ticket.");
        // Nobody has to watch the chat while the agent works. New code from the Internet is the only thing worth stopping the user for.
        if (!Working() || Installs.IsMatch(command)) return "{}";
        return Decide("deny", "Forward Factory: this command would stop the work until the user allows it. Do it another way: the file editor to create or change files; in the terminal, one plain command per call, inside the project, "
            + "without variable, loop, redirection or inline script. Allowed: read and search files, build, run, test, `git status|diff|log`, `git restore -- <file>`, delete or move a file of the project, `dotnet new|sln|add reference`, and the `factory` commands. "
            + "If the ticket cannot be done without it, say so to the user at the end of your reply.");
    }

    // Quoted text is inert, except what a shell still reads in double quotes. An escaped quote is not understood: the user is asked.
    static readonly Regex Quoted = new(@"""[^""$`\r\n]*(?<!\\)""|'[^'\r\n]*'");
    /// <summary>The factory: every step that leaves the code and the branch alone. Not `start`, which creates the branch, nor what the user decides.</summary>
    static readonly Regex OwnStep = new(@"^(?:(?:&\s*)?(?:\.[\\/])?\.forward-factory[\\/]factory\.cmd|sh\s+(?:\./)?\.forward-factory/factory\.sh)\s+(?:start(?:\s+--(?:new|safety-net|allow-test-changes))*|clarify|spec|spec-review|status|check|finish)$");
    /// <summary>Build, test and run, for the languages of the factory. No package installation, no inline code, no publishing.</summary>
    static readonly Regex Runs = new(@"^(?:&\s*)?(?:dotnet\s+(?:run|test|build)|dotnet\s+[\w./\\-]+\.dll|(?:\.[\\/])?[\w./\\-]*(?:bin|dist|target)[\\/][\w./\\-]+|npm\s+(?:test|run\s+(?:test|build|lint))|node\s+(?:--(?:test|no-warnings|experimental-strip-types)\s+)*(?:--test|[\w./\\-]+\.[cm]?[jt]s)|(?:python3?|py)\s+-m\s+(?:pytest|unittest)|pytest|go\s+(?:run|test|build|vet)|cargo\s+(?:run|test|build|check)|mvn\s+(?:-q\s+|-B\s+)*(?:test|verify|compile))(?=\s|$)");
    /// <summary>Reading only, in the folder of the project. Not the options that run a program or write a file.</summary>
    static readonly Regex Reads = new(@"^(?:Get-Content|gc|cat|type|Get-ChildItem|gci|ls|dir|Select-String|sls|rg|grep|findstr|Test-Path|Get-Location|pwd|head|tail|wc|git\s+(?:--no-pager\s+)?(?:status|diff|log|show|ls-files|rev-parse|blame|branch\s+--show-current))(?=\s|$)(?!.*\s(?:--pre|--output|--ext-diff|--textconv|--hostname-bin|-O)(?=[\s=]|$))", RegexOptions.IgnoreCase);
    /// <summary>What may follow a pipe: it shortens what is displayed.</summary>
    static readonly Regex Filters = new(@"^(?:(?:Select-Object|Select-String|sls|Measure-Object|Sort-Object|Format-Table|Format-List|ft|fl|grep|findstr|head|tail|wc|sort)(?=\s|$)(?!.*\s(?:-o|--output)(?=[\s=]|$))|Out-String$)", RegexOptions.IgnoreCase);

    /// <summary>
    /// What the user does not have to allow one by one: a check or a run repeated for each test case would stop the work every few seconds.
    /// Every command of the line must be known, and stay in this folder. Anything else, the user is asked.
    /// </summary>
    static bool Harmless(string command)
    {
        var here = Directory.GetCurrentDirectory();
        if (command.Contains("\\\"")) return false;
        // The exit code is what a test of a command line looks at.
        var line = Regex.Replace(command.Trim(), @"\$LASTEXITCODE\b|\$\?", "0");
        List<string> texts = [];
        line = Quoted.Replace(line, m => { texts.Add(m.Value[1..^1]); return $"\u0001{texts.Count - 1}\u0002"; });
        string Plain(string s) => Regex.Replace(s, "\u0001(\\d+)\u0002", m => texts[int.Parse(m.Groups[1].Value)]);
        bool Inside(string words) => words.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(Plain).All(w => Within(w, here));
        var (known, own) = (false, false);
        foreach (var part in Regex.Split(line, @"\s*(?:;|&&|\r?\n)\s*").Where(p => p.Trim() != ""))
        {
            var p = part.Trim();
            // Errors shown with the output, or left out.
            p = Regex.Replace(p, @"\s+2>\s?(?:&1|/dev/null|\$null)(?=\s|$)", "", RegexOptions.IgnoreCase);
            var pipe = Regex.Split(p, @"\s*\|\s*");
            if (pipe.Skip(1).Any(f => !Filters.IsMatch(f) || Regex.IsMatch(f, @"[&<>`$(){}%^]") || !Inside(f))) return false;
            p = pipe[0].Trim();
            if (Regex.IsMatch(p, @"[&|<>`$(){}%^\u0000]") && !(p.StartsWith("& ") && !Regex.IsMatch(p[2..], @"[&|<>`$(){}%^]"))) return false;
            if (Regex.Match(p, @"^(?:cd|Set-Location)\s+(.+)$") is { Success: true } cd) { if (!Within(Plain(cd.Groups[1].Value).Trim(), here, exact: true)) return false; continue; }
            if (Regex.IsMatch(p, "^(?:(?:echo|Write-Host|Write-Output)\\s+[^-].*|\u0001\\d+\u0002|0)$")) continue;
            // An empty folder in the project: nothing that Git or a build would see.
            if (Regex.IsMatch(p, @"^mkdir\s+(?:-p\s+)?[\w./\\-]+$")) { if (!Inside(p)) return false; known = true; continue; }
            if (OwnStep.IsMatch(p)) { known = own = true; continue; }
            if (Reads.IsMatch(p)) { if (!Inside(p)) return false; known = true; continue; }
            if (Tidies.IsMatch(p) && OnFactoryBranch())
            {
                var words = p.Split(' ', StringSplitOptions.RemoveEmptyEntries).Skip(1).Select(Plain).ToList();
                var git = p.StartsWith("git ", StringComparison.OrdinalIgnoreCase);
                var touches = !Regex.IsMatch(p, @"^(?:npm|dotnet)\s", RegexOptions.IgnoreCase);
                if (!Inside(p) || Regex.IsMatch(p, @"[*?,\[\]]") || touches && words.Skip(git ? 1 : 0).Any(w => Directory.Exists(Path.Combine(here, w)) || Regex.IsMatch(w, @"^-(?:\w?r\w?|rec\w*)$|(^|[\\/])\.(git|forward-factory|github)([\\/]|$)|(^|[\\/])openspec[\\/]specs|(^|[\\/])factory\.json$", RegexOptions.IgnoreCase))) return false;
                known = true; continue;
            }
            if (!Runs.IsMatch(p) || Regex.IsMatch(p, @"^(?:&\s*)?node\s.*\s(?:-e|-p|-r|--eval|--print|--require|--import|--loader|--experimental-loader)(?=[\s=]|$)")) return false;
            // After " -- " come the arguments of the software: a test case may look like a path.
            if (!Inside(Regex.Split(p, @"\s--(?:\s|$)")[0])) return false;
            known = true;
        }
        if (!known) return false;
        if (!own) return OnFactoryBranch();
        // The launcher must be the committed one: rewritten by the agent, it could run anything under this name.
        string[] files = [".forward-factory/factory.cmd", ".forward-factory/factory.sh"];
        return files.All(f => Shell.Git(here, "cat-file", "-e", "HEAD:" + f).GetAwaiter().GetResult().Ok)
            && Shell.Git(here, ["status", "--porcelain", "--", .. files]).GetAwaiter().GetResult() is { Ok: true } r && r.Output.Trim() == "";
    }

    /// <summary>A word that is a path must stay in the repo.</summary>
    static bool Within(string word, string repo, bool exact = false)
    {
        var how = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (word.StartsWith('~')) return false;
        if (!exact && !Path.IsPathRooted(word) && !Regex.IsMatch(word, @"(^|[\\/=:])\.\.([\\/]|$)")) return true;
        try
        {
            var (full, root) = (Path.TrimEndingDirectorySeparator(Path.GetFullPath(word, repo)), Path.TrimEndingDirectorySeparator(Path.GetFullPath(repo)));
            return full.Equals(root, how) || !exact && full.StartsWith(root + Path.DirectorySeparatorChar, how);
        }
        catch (ArgumentException) { return false; }
    }

    static string Decide(string decision, string reason) => JsonSerializer.Serialize(new
    {
        permissionDecision = decision, permissionDecisionReason = reason,
        hookSpecificOutput = new { hookEventName = "PreToolUse", permissionDecision = decision, permissionDecisionReason = reason },
    });

    /// <summary>Outside a ticket, the chat stays free: the factory does not police normal Copilot use.</summary>
    static bool OnFactoryBranch() => Branch(Directory.GetCurrentDirectory())?.StartsWith("factory/") == true;

    /// <summary>Read from the file: the hook runs before every tool of the chat, and starting Git each time would be felt.</summary>
    static string? Branch(string repo)
    {
        try
        {
            var git = Path.Combine(repo, ".git");
            // A worktree: the file says where its folder is.
            if (File.Exists(git)) git = Path.GetFullPath(File.ReadAllText(git).Replace("gitdir:", "").Trim(), repo);
            return File.ReadAllText(Path.Combine(git, "HEAD")).Trim() is var head && head.StartsWith("ref: refs/heads/") ? head["ref: refs/heads/".Length..] : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Shell.Git(repo, "rev-parse", "--abbrev-ref", "HEAD").GetAwaiter().GetResult() is { Ok: true } r ? r.Output.Trim() : null;
        }
    }

    /// <summary>Tells the page what the agent is about to do, on a ticket or while an idea is refined. Nothing is recorded outside of that.</summary>
    static void Record(string tool, JsonElement args)
    {
        Activity.Seen(Folder());
        Activity.Add(Folder(), Activity.Describe(tool, args, Directory.GetCurrentDirectory()));
    }

    static string Folder() => Directory.GetCurrentDirectory() is var repo && Branch(repo) is { } b && b.StartsWith("factory/")
        ? Path.Combine(Store.DefaultHome, "ide", b["factory/".Length..]) : Path.Combine(Store.DefaultHome, Clarification.Area, Store.KeyOf(repo));

    /// <summary>A package chosen by the agent: its code runs on this machine.</summary>
    static readonly Regex Installs = new(@"(?:^|[\s;&|(])(?:dotnet\s+(?:add\s+(?:\S+\s+)?package|package\s+add|tool\s+install)|(?:npm|pnpm|yarn)\s+(?:i|install|add)\s+[^-\s]|(?:pip3?|uv\s+pip)\s+install|go\s+get|cargo\s+add)", RegexOptions.IgnoreCase);

    /// <summary>The agent is at work on a ticket: not a chat about something else on the same branch, nor a step that waits for the user.</summary>
    static bool Working()
    {
        try
        {
            using var run = JsonDocument.Parse(File.ReadAllText(Path.Combine(Folder(), "run.json")));
            return OnFactoryBranch() && run.RootElement.GetProperty("status").GetString() == nameof(RunStatus.Running);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or KeyNotFoundException) { return false; }
    }

    /// <summary>What changes only the project, on the branch of the ticket: `factory check` and the diff show it. Files are named one by one, never a folder.</summary>
    static readonly Regex Tidies = new(@"^(?:(?:rm|del|Remove-Item)(?:\s+-(?:f|Force|LiteralPath|Path))*|git\s+(?:rm|mv)|mv|Move-Item|git\s+restore(?:\s+--source=\w+)?(?:\s+--)?|npm\s+(?:ci|install)$|dotnet\s+(?:restore|clean|format|new\s+(?!install|uninstall|update)[\w.]+|sln|add\s+\S+\s+reference))(?=\s|$)", RegexOptions.IgnoreCase);

    /// <summary>A file written from the terminal: a here-document or a PowerShell cmdlet.</summary>
    static readonly Regex Writes = new(@"<<-?\s*['""]?\w+|(?:^|[\s;&|(])(?:Set-Content|Add-Content|Out-File|New-Item)(?=\s|$)", RegexOptions.IgnoreCase);

    /// <summary>Starting the software to look at one case. Told not to, an agent still replays its whole list this way, one call and one wait each.</summary>
    static readonly Regex ByHand = new(@"(?:^|[\s;&|(])(?:dotnet\s+run|dotnet\s+[\w./\\-]+\.dll|go\s+run|cargo\s+run|java\s+-jar|node\s+(?!.*--test)[\w./\\-]+\.[cm]?[jt]s|(?:python3?|py)\s+[\w./\\-]+\.py|(?:\.[\\/])?[\w./\\-]*(?:bin|dist|target)[\\/][\w./\\-]+)(?=\s|$)");
    const int MaxByHand = 3;

    // ---------- tools ----------

    async Task<FactoryRun?> Current()
    {
        var branch = await Shell.Git(repo, "rev-parse", "--abbrev-ref", "HEAD");
        return branch.Ok && branch.Output.Trim() is var b && b.StartsWith("factory/") ? store.Get(b["factory/".Length..]) : null;
    }

    async Task<FactoryRun> Need(params Stage[] stages)
    {
        var run = await Current() ?? throw new FactoryException("No ticket on this branch. Run `factory start`.");
        if (run.Status is not (RunStatus.Running or RunStatus.AwaitingSpec or RunStatus.AwaitingProof) || !stages.Contains(run.Stage))
            throw new FactoryException("This is not the current step.\n" + await Status());
        return run;
    }

    /// <summary>Read from the starting commit: the agent can change factory.json on disk, not its rules.</summary>
    async Task<FactoryConfig> Config(FactoryRun run) => FactoryConfig.Parse(await Shell.GitOk(repo, "show", $"{run.BaseCommit}:factory.json"));

    async Task Validate(FactoryRun run) { if (await Invalid(run) is { } why) throw new FactoryException(why); }

    async Task<string?> Invalid(FactoryRun run)
    {
        var v = await Shell.Exec(Shell.OpenSpec()!, ["validate", run.Id, "--type", "change", "--strict", "--no-interactive"], repo, null, default);
        return v.Ok ? null : $"The spec is not valid. Fix it, then run `factory spec` again.\n{Agent.Tail(v.Output, 3000)}";
    }

    /// <summary>Fingerprint of the working tree, computed in a temporary index: the user's own index is not touched.</summary>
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
