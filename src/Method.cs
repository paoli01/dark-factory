namespace ForwardFactory;

/// <summary>State: "done", "now", "red", "todo" or "off" (this step does not exist for this ticket).</summary>
public record MethodStep(string Name, string Who, string How, string Proof, string State);

/// <summary>What was done, by whom, with which method, and where the evidence stands. Shown by the page and by the report.</summary>
public static class Method
{
    public static async Task<List<MethodStep>> Steps(Store store, FactoryRun run)
    {
        var chat = run.Engine == Engines.Ide;
        var agent = chat ? "The Copilot chat agent" : $"The agent, {Engines.LabelOf(run.Engine)}";
        var repo = store.Worktree(run);
        var last = run.Iterations.LastOrDefault();
        FactoryConfig? cfg = null;
        try { cfg = FactoryConfig.Load(run.Repo); } catch (FactoryException) { }

        var stopped = run.Status is RunStatus.Failed or RunStatus.Stopped;
        var finished = run.Status is RunStatus.Ready or RunStatus.Published || run.Signature is not null;
        var signing = run.Stage == Stage.Sign;
        var approved = run.SpecCommit != "";
        Check? Found(Func<Check, bool> f) => last?.Checks.FirstOrDefault(f);
        string Of(Check? c, bool reached) => c is null ? (reached && !stopped ? "now" : "todo") : c.Ok ? "done" : "red";

        var trace = Found(c => c.Name.StartsWith("traceability"));
        var quality = Found(c => c.Name.StartsWith("test quality"));
        var folder = new Pipeline(store, null!, null!).SpecFolder(run);
        var plan = TestPlan.Read(folder);
        var security = Found(c => c.Name.StartsWith("security"));
        var holdout = Found(c => c.Name.StartsWith("hidden") || c.Name.StartsWith("holdout"));
        HiddenCases? hidden = null;
        try { hidden = await TestCases.Load(run.Repo, cfg); } catch (FactoryException) { }
        var covered = TestCases.Covered(run);
        var review = Found(c => c.Name == "review");
        var sensors = last?.Checks.Where(c => c != trace && c != holdout && c != review && c != security && c != quality && c.Name != "zones").ToList() ?? [];
        var approval = approved ? (await Shell.Git(repo, "log", "-1", "--format=%an, commit %h", run.SpecCommit)).Output.Trim() : "";
        var checking = run.Stage is Stage.Sensors or Stage.Holdout;

        return [
            new("Ticket", "You", "The need, in free text", run.Title, "done"),
            run.Clarified is { } idea && idea.StartsWith("done")
                ? new("Clarification", "You and the agent", "BMAD product brief: one question at a time, then a brief. Each proposal of the agent is accepted or refused", idea, "done")
                : new("Clarification", "You and the agent", "BMAD product brief: one question at a time, then a brief", run.Clarified is not null ? "Ignored by the user" : "Not offered for this ticket", "off"),
            new("Baseline", "The factory", "Checks run before any change", run.Kind == TicketKind.NewSoftware ? "New project: a red baseline is accepted" : "The baseline must be green, otherwise the ticket does not open", run.Stage == Stage.Prepare ? "now" : "done"),
            run.Kind == TicketKind.NewSoftware
                ? new("Framing", agent, "Lightweight BMAD: need, scope, principles, risks", "brief.md, reviewed with the spec", run.Stage == Stage.Prepare ? "todo" : run.Stage == Stage.Spec ? "now" : "done")
                : new("Zones", "The factory", "Green, yellow, red: what the agent may change", cfg is { Zones.Count: > 0 } ? $"{cfg.Zones.Count} zone(s) in factory.json, checked on every pass" : "No zone in factory.json: nothing is off limits to the agent except locked files", cfg is { Zones.Count: > 0 } ? Of(Found(c => c.Name == "zones"), checking) : "off"),
            new("Spec", agent, "OpenSpec: requirements and When / Then scenarios", "openspec validate --strict" + (Provenance.Added(folder).Count is > 0 and var extra ? $", {extra} scenario(s) added by the agent" : ""), approved || run.Stage is Stage.Approve or Stage.SpecReview ? "done" : run.Stage == Stage.Spec ? "now" : "todo"),
            covered > 0
                ? new("Customer acceptance tests", "You", "Given in the ticket. Each one is a scenario of the spec, then a test", $"{covered} given, checked by name in the spec", approved || run.Stage is Stage.Approve or Stage.SpecReview ? "done" : "todo")
                : new("Customer acceptance tests", "You", "Given in the ticket. Each one is a scenario of the spec, then a test", "None given: the scenarios come from the text of the ticket and from the agent", "off"),
            new("Test plan", agent, "BMAD Test Architect: probability x impact, priority P0 to P3, test level", plan.Count > 0 ? $"{plan.Count} scenario(s) rated, {plan.Count(p => p.Score >= 6)} at high risk (6 or more out of 9)" : approved ? "Not done: spec approved before this step existed" : "", plan.Count > 0 && run.Stage != Stage.Spec ? "done" : approved ? "off" : run.Stage == Stage.Spec ? "now" : "todo"),
            new("Spec review", "An agent without context", "EGM, the goldfish: it reads only the spec and says what is missing", run.SpecReview is { } sr ? $"{(Pipeline.Ready(sr) == true ? "VERDICT: READY" : "Gaps remain, for you to judge")}, {run.SpecReviews} pass(es)" : approved || run.Stage == Stage.Approve ? "Not done: repo prepared before this step existed" : "", run.SpecReview is not null && run.Stage != Stage.SpecReview ? "done" : run.Stage == Stage.SpecReview ? "now" : approved || run.Stage == Stage.Approve ? "off" : "todo"),
            new("Your approval", "You", "You read it, then the spec is frozen in a commit", approval + (run.RefusedAdditions.Count is > 0 and var no ? $", {no} addition(s) of the agent refused" : ""), approved ? "done" : run.Stage == Stage.Approve ? "now" : "todo"),
            new("Code and tests", agent, (chat ? "Tasks of the OpenSpec change" : "OpenSpec, openspec-apply-change skill") + ": at least one test per scenario", run.Iterations.Count > 0 ? $"{run.Iterations.Count} pass(es)" : "", finished || signing || run.Stage == Stage.Review || checking ? "done" : approved ? "now" : "todo"),
            new("Checks", "The factory", cfg is null ? "Commands from factory.json, locked files" : string.Join(", ", cfg.Sensors.Select(s => s.Name)) + ", locked files", string.Join(", ", sensors.Select(c => $"{c.Name} {(c.Ok ? "✔" : "✘")}")), sensors.Count == 0 ? (checking ? "now" : "todo") : sensors.All(c => c.Ok) ? "done" : "red"),
            new("Test quality", "The factory, then the review", "BMAD Test Architect criteria: a test must be able to fail", quality is null ? "" : !quality.Ok ? "A test does not meet the criteria" : quality.Name.Contains("no test file") ? "No test file found" : "Nothing found in new or cited tests", Of(quality, false)),
            new("Security", "The factory", "Code security rules, vulnerable dependencies, secrets", security is null ? "" : security.Ok ? security.Name.Contains("not verified") ? "Nothing found, but one part could not be verified" : "Nothing found in the files of the ticket" : "Problem in a file of the ticket", Of(security, false)),
            new("Traceability", "The factory", "Each scenario linked to code that exists and tests that passed", trace is null ? "" : trace.Ok ? "Matrix complete" : "Matrix incomplete", Of(trace, false)),
            hidden is null && holdout is null
                ? new("Hidden acceptance tests", "The factory", "Golden Master: real cases of the customer, unknown to the agent, compared with the real output", "None given: nothing was compared. They are added in the ticket or before the approval", "off")
                : new("Hidden acceptance tests", "The factory", "Golden Master: real cases of the customer, unknown to the agent, compared with the real output", holdout is null ? $"{hidden?.Cases.Count} to replay" : holdout.Name.Replace("hidden acceptance tests ", "") + " as expected", Of(holdout, false)),
            new("Review", chat ? "A second chat agent, separate context" : "A separate session of the agent, read-only", "Reads the diff, the spec and the cited tests, highest risks first (BMAD Test Architect criteria)" + (chat ? ". Answer copied by the main agent" : ""), finished || signing ? "VERDICT: PASS" : "", finished || signing ? "done" : review is { Ok: false } ? "red" : run.Stage == Stage.Review ? "now" : "todo"),
            new("Evidence signature", "You", "You read the report and try the software by hand, then sign or send it back to the code", (run.Signature is { } s ? $"Signed by {s.Name}" : "") + (run.Returns.Count > 0 ? $"{(run.Signature is null ? "" : ", ")}{run.Returns.Count} time(s) sent back" : ""), finished ? "done" : signing ? "now" : "todo"),
            new("PR", "You", "You read the diff, then merge", run.PrUrl ?? "", run.Status == RunStatus.Published ? "done" : finished ? "now" : "todo"),
        ];
    }
}
