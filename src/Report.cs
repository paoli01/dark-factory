using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ForwardFactory;

/// <summary>
/// The test report: matrix of requirement, design, code and tests, then the evidence and what it takes to test by hand.
/// A single HTML file, with no script and no external resource: it can be committed, archived and printed.
/// </summary>
public static class Report
{
    public const string FileName = "test-report.html";

    public static string PathOf(Store store, FactoryRun run) => Path.Combine(store.Dir(run), FileName);
    static string TestsOf(Store store, FactoryRun run, string file = "tests.json") => Path.Combine(store.Dir(run), file);
    static string TraceOf(Store store, FactoryRun run) => Path.Combine(store.Dir(run), "trace.json");

    /// <summary>Folder where the test tools write their results, emptied before each check.</summary>
    public static string FreshResults(Store store, FactoryRun run)
    {
        var dir = Path.Combine(store.Dir(run), "results");
        if (Directory.Exists(dir)) Directory.Delete(dir, true);
        File.Delete(TestsOf(store, run));
        File.Delete(SecurityOf(store, run));
        File.Delete(QualityOf(store, run));
        return Directory.CreateDirectory(dir).FullName;
    }

    public static Task SaveTests(Store store, FactoryRun run, List<TestResult> tests, string file = "tests.json") => File.WriteAllTextAsync(TestsOf(store, run, file), JsonSerializer.Serialize(tests, Json.Options));

    public static async Task<List<TestResult>> Tests(Store store, FactoryRun run, string file = "tests.json") =>
        File.Exists(TestsOf(store, run, file)) ? JsonSerializer.Deserialize<List<TestResult>>(await File.ReadAllTextAsync(TestsOf(store, run, file)), Json.Options)! : [];

    static string SecurityOf(Store store, FactoryRun run) => Path.Combine(store.Dir(run), "security.json");
    public static Task SaveSecurity(Store store, FactoryRun run, SecurityReport r) => File.WriteAllTextAsync(SecurityOf(store, run), JsonSerializer.Serialize(r, Json.Options));
    public static async Task<SecurityReport?> LoadSecurity(Store store, FactoryRun run) =>
        File.Exists(SecurityOf(store, run)) ? JsonSerializer.Deserialize<SecurityReport>(await File.ReadAllTextAsync(SecurityOf(store, run)), Json.Options) : null;

    static string QualityOf(Store store, FactoryRun run) => Path.Combine(store.Dir(run), "test-quality.json");
    public static Task SaveQuality(Store store, FactoryRun run, QualityReport r) => File.WriteAllTextAsync(QualityOf(store, run), JsonSerializer.Serialize(r, Json.Options));
    static async Task<QualityReport?> LoadQuality(Store store, FactoryRun run) =>
        File.Exists(QualityOf(store, run)) ? JsonSerializer.Deserialize<QualityReport>(await File.ReadAllTextAsync(QualityOf(store, run)), Json.Options) : null;

    /// <summary>The traceability check. The checked version is set aside: it is the one the report shows, even if the agent changes the file later.</summary>
    public static async Task<Check> Trace(Store store, Pipeline pipeline, FactoryRun run, bool? complete = null)
    {
        var repo = store.Worktree(run);
        var file = Path.Combine(repo, ".factory", "trace.json");
        var (trace, problem) = await ForwardFactory.Trace.Load(file);
        if (trace is not null) File.Copy(file, TraceOf(store, run), true); else File.Delete(TraceOf(store, run));
        return ForwardFactory.Trace.Verify([.. ForwardFactory.Trace.Scenarios(pipeline.SpecFolder(run)).Where(s => run.WaiverOf(s.Name) is null)], trace, problem, complete == false ? [] : await Tests(store, run), repo, complete is not null);
    }

    /// <summary>The commands to try the software, as the agent gives them.</summary>
    public static async Task<List<string>> TryIt(Store store, FactoryRun run)
    {
        var (t, _) = await ForwardFactory.Trace.Load(TraceOf(store, run));
        return [.. t?.Setup ?? [], .. string.IsNullOrWhiteSpace(t?.Start) ? (t?.Scenarios?.Select(s => s.Manual).FirstOrDefault(m => !string.IsNullOrWhiteSpace(m)) is { } m ? new[] { m } : []) : [t.Start]];
    }

    static string When(DateTimeOffset t) => t.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
    static string E(string? s) => WebUtility.HtmlEncode(s ?? "");
    static string Md(string? s) => Regex.Replace(Regex.Replace(E(s), @"\*\*([^*]+)\*\*", "<b>$1</b>"), "`([^`]+)`", "<code>$1</code>");
    static string Sec(double s) => s < 1 ? $"{Math.Max(1, Math.Round(s * 1000))} ms" : s.ToString("0.0", CultureInfo.InvariantCulture) + " s";
    static readonly Dictionary<string, string> Words = new(StringComparer.OrdinalIgnoreCase) { ["GIVEN"] = "Given", ["WHEN"] = "When", ["THEN"] = "Then", ["AND"] = "And", ["BUT"] = "But" };

    static (string? Word, string Text) Step(string s) =>
        Regex.Match(s, @"^(?:\*\*)?(GIVEN|WHEN|THEN|AND|BUT)(?:\*\*)?:?\s*(.*)$", RegexOptions.IgnoreCase | RegexOptions.Singleline) is { Success: true } m ? (m.Groups[1].Value.ToUpperInvariant(), m.Groups[2].Value) : (null, s);

    static string Steps(IEnumerable<string> steps) => string.Concat(steps.Select(Step).Select(s => $"<div>{(s.Word is null ? "" : $"<b class=w>{Words[s.Word]}</b> ")}{Md(s.Text)}</div>"));

    /// <summary>What follows THEN: the expected result.</summary>
    static IEnumerable<string> Expected(SpecScenario s) => s.Steps.SkipWhile(x => Step(x).Word != "THEN");

    static readonly Dictionary<string, string> Kinds = new() { ["MODIFIED"] = "Modified", ["REMOVED"] = "Removed", ["RENAMED"] = "Renamed" };

    static string Badge(string outcome) => outcome switch
    {
        "passed" => "<span class='b ok'>✔ green</span>", "failed" => "<span class='b ko'>✘ red</span>", "skipped" => "<span class='b na'>skipped</span>",
        "unverified" => "<span class='b na'>not verified</span>", "condition" => "<span class='b co'>accepted with a condition</span>", _ => "<span class='b na'>not run</span>",
    };

    public static async Task Write(Store store, Pipeline pipeline, FactoryRun run, string? copyTo = null)
    {
        var tests = await Tests(store, run);
        var spec = ForwardFactory.Trace.Scenarios(pipeline.SpecFolder(run));
        var (trace, _) = await ForwardFactory.Trace.Load(TraceOf(store, run));
        var last = run.Iterations.LastOrDefault();
        var testsRan = last?.Checks.Any(c => c.Name.StartsWith("traceability")) == true;
        var repo = store.Worktree(run);

        var reqs = spec.GroupBy(s => s.Requirement).ToList();
        var rows = reqs.SelectMany((g, r) => g.Select((s, n) =>
        {
            var item = ForwardFactory.Trace.For(trace, s);
            var cited = (item?.Tests ?? []).Select(t => (Name: t, Runs: ForwardFactory.Trace.Matching(t, tests))).ToList();
            var runs = cited.SelectMany(c => c.Runs).ToList();
            var status = runs.Any(t => t.Outcome == "failed") ? "failed" : cited.Count == 0 ? "missing"
                : tests.Count == 0 ? (testsRan ? "unverified" : "missing") : cited.Any(c => c.Runs.Count == 0) ? "missing" : runs.Any(t => t.Outcome == "skipped") ? "skipped" : "passed";
            if (status != "passed" && run.WaiverOf(s.Name) is not null) status = "condition";
            return (Id: $"R{r + 1}.{n + 1}", Spec: s, Item: item, Cited: cited, Status: status);
        })).ToList();

        var origins = Provenance.Read(pipeline.SpecFolder(run));
        string From(SpecScenario s) => Provenance.Of(origins, s) switch
        {
            { Source: "ticket" } o => $"<b>Ticket</b><br>“{E(o.Quote)}”", { Source: "user" } => "<b>You</b><br>corrected on the page", { Source: "chat" } o => $"<b>You, in the chat</b><br>“{E(o.Quote)}”, reported by the agent",
            { } o => $"<b>Added by the agent</b><br>{E(o.Why)}{(run.AcceptedAdditions.Contains(Provenance.Key(s)) ? "<br>Accepted on the page" : run.SpecCommit != "" ? "<br>Accepted with the spec" : "")}", _ => "",
        };

        var plan = TestPlan.Read(pipeline.SpecFolder(run));
        string Risk(SpecScenario s) => TestPlan.Of(plan, s) is { } p ? $"<b class='{(p.Score >= 6 ? "hot" : "")}'>{p.Score}/9</b> {E(p.Priority)}<br>{LevelOf(p)}" : "";

        var business = rows.SelectMany(r => r.Cited.SelectMany(c => c.Runs)).Distinct().ToList();
        var technical = tests.Except(business).ToList();
        var proved = rows.Count(r => r.Status == "passed");
        var done = run.Signature is not null;
        run.Scenarios = rows.Count;
        run.Proven = rows.Count(r => r.Status is "passed" or "condition");
        var allGood = rows.All(r => r.Status is "passed" or "condition") && rows.Count > 0 && last?.Green == true;
        var conditions = run.Conditions;
        var approval = run.SpecCommit == "" ? "" : (await Shell.Git(repo, "log", "-1", "--format=%an, on %ad", "--date=format:%Y-%m-%d %H:%M", run.SpecCommit)).Output.Trim();

        // Said at the top: a green report must not hide that a security check did not run.
        var skipped = (await LoadSecurity(store, run))?.Tools.Where(t => t.State.StartsWith("not verified")).Select(t => t.Name).ToList() ?? [];
        var blind = skipped.Count == 0 ? "" : $"<div>Security not verified: {E(string.Join(", ", skipped))}. Read section 7 before signing.</div>";

        var h = new StringBuilder();
        h.Append($"<!doctype html><html lang=en><head><meta charset=utf-8><meta name=viewport content='width=device-width,initial-scale=1'><title>Test report: {E(run.Title)}</title><style>{Css}</style></head><body>");
        h.Append($"<h1>Test report</h1><p class=sub>{E(run.Title)}</p>");
        h.Append($"<div class='verdict {(allGood ? conditions.Count > 0 ? "co" : "ok" : "ko")}'><b>{(allGood ? conditions.Count > 0 ? $"Accepted with {conditions.Count} condition{(conditions.Count > 1 ? "s" : "")}" : "All requirements are proven" : rows.Count > 0 && rows.All(r => r.Status is "passed" or "unverified") && last?.Green == true ? "Checks are green, but the links to the tests are not verified" : "Some requirements are not proven or some checks are red")}</b>"
            + $"<span>{proved} scenario{(proved > 1 ? "s" : "")} proven out of {rows.Count}{(done ? "" : run.Stage == Stage.Sign ? ". Evidence to sign" : ". Provisional report: the ticket is not finished")}</span>{(conditions.Count == 0 ? "" : "<ul>" + string.Concat(conditions.Select(c => $"<li>{E(c)}</li>")) + "</ul>")}{blind}</div>");
        h.Append("<table class=facts>");
        void Fact(string k, string v) { if (v != "") h.Append($"<tr><th>{k}</th><td>{v}</td></tr>"); }
        Fact("Ticket", E(run.Id));
        Fact("Reference", run.Reference is not { } origin ? "" : Uri.TryCreate(origin, UriKind.Absolute, out var link) && link.Scheme is "http" or "https" ? $"<a href='{E(origin)}'>{E(origin)}</a>" : E(origin));
        Fact("Context given", string.Join("<br>", Context.Sources(run.Description).Select(E)));
        Fact("Branch", $"<code>{E(run.Branch)}</code>, meant for <code>{E(run.Target)}</code>, which was not modified");
        Fact("Spec approved by", approval == "" ? "" : $"{E(approval)}, commit <code>{E(run.SpecCommit[..Math.Min(10, run.SpecCommit.Length)])}</code>");
        if (run.RefusedAdditions.Count > 0) Fact("Refused at approval", "Proposed by the agent, taken out of the spec by the user, neither built nor tested:<br>" + string.Join("<br>", run.RefusedAdditions.Select(E)));
        Fact("Code checked", run.GreenTree is { Length: > 10 } g ? $"git tree <code>{E(g[..10])}</code>" : "");
        Fact("Business tests", Count(business));
        Fact("Technical tests", Count(technical));
        Fact("Evidence signed by", run.Signature is { } by ? $"{E(by.Name)}, on {When(by.At)}" : "not signed yet");
        Fact("Report generated on", DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture));
        h.Append("</table>");

        h.Append("<h2>1. Traceability matrix</h2><div class=scroll><table class=grid><thead><tr><th>Ref.</th><th>Requirement</th><th>Scenario</th><th>Origin</th><th>Risk</th><th>Design</th><th>Code</th><th>Tests</th><th>Status</th></tr></thead><tbody>");
        foreach (var r in rows)
            h.Append($"<tr><td><a href='#{r.Id}'>{r.Id}</a></td><td>{Md(r.Spec.Requirement)}</td><td>{Md(r.Spec.Name)}</td><td>{From(r.Spec)}</td><td>{Risk(r.Spec)}</td><td>{Md(r.Item?.Design)}</td><td>{string.Join("<br>", (r.Item?.Code ?? []).Select(c => $"<code>{E(c)}</code>"))}</td>"
                + $"<td>{string.Join("<br>", r.Cited.Select(c => $"<code>{E(Short(c.Name))}</code>{(c.Runs.Count > 1 ? $" ({c.Runs.Count} cases)" : "")}"))}</td><td>{Badge(r.Status)}</td></tr>");
        h.Append("</tbody></table></div>");

        h.Append("<h2>2. Risk-based test plan</h2>");
        if (plan.Count == 0) h.Append("<p>No plan: this spec was written before this step existed.</p>");
        else
        {
            h.Append("<p>BMAD Test Architect method. Risk = probability (1 to 3) x impact (1 to 3). From 6 up, the risk is high and must be reduced by the tests. The scores are proposed by the agent and approved with the spec.</p>");
            h.Append("<table class='facts cover'><tr><th>Priority</th><th>Scenarios proven</th></tr>" + string.Concat(rows.GroupBy(r => TestPlan.Of(plan, r.Spec)?.Priority ?? "No priority").OrderBy(g => g.Key, StringComparer.Ordinal).Select(g => $"<tr><td>{E(g.Key)}</td><td>{g.Count(r => r.Status == "passed")} out of {g.Count()}</td></tr>")) + "</table>");
            h.Append("<div class=scroll><table class=grid><thead><tr><th>Ref.</th><th>Scenario</th><th>Prob.</th><th>Impact</th><th>Risk</th><th>Level</th><th>What happens if it breaks</th><th>What the tests must cover</th><th>Status</th></tr></thead><tbody>");
            foreach (var r in rows.OrderByDescending(r => TestPlan.Of(plan, r.Spec)?.Score ?? 0))
                if (TestPlan.Of(plan, r.Spec) is { } p)
                    h.Append($"<tr><td><a href='#{r.Id}'>{r.Id}</a></td><td>{Md(r.Spec.Name)}</td><td>{p.Probability}</td><td>{p.Impact}</td><td><b class='{(p.Score >= 6 ? "hot" : "")}'>{p.Score}/9</b> {E(p.Priority)}</td><td>{LevelOf(p)}</td><td>{Md(p.Why)}</td><td>{Md(p.Mitigation)}</td><td>{Badge(r.Status)}</td></tr>");
            h.Append("</tbody></table></div>");
        }

        h.Append("<h2>3. Evidence per requirement (business tests)</h2>");
        foreach (var r in rows)
        {
            h.Append($"<section id='{r.Id}'><h3>{r.Id} {Md(r.Spec.Requirement)}: {Md(r.Spec.Name)} {Badge(r.Status)}</h3><p class=rule>{Md(r.Spec.Rule)}</p><div class=steps>{Steps(r.Spec.Steps)}</div>");
            if (r.Cited.Count == 0) h.Append("<p>No test proves this scenario.</p>");
            else h.Append(Table(r.Cited.SelectMany(c => c.Runs.Count > 0 ? c.Runs : [new TestResult(c.Name, tests.Count == 0 && testsRan ? "unverified" : "missing", 0, "")])));
            h.Append("</section>");
        }

        h.Append("<h2>4. Technical tests</h2><p>They check the code without directly proving a requirement.</p>");
        h.Append(technical.Count == 0 ? "<p>None.</p>" : Table(technical));

        h.Append("<h2>5. Test quality</h2>");
        if (await LoadQuality(store, run) is not { } quality) h.Append("<p>Not checked yet.</p>");
        else if (quality.Files.Count == 0) h.Append("<p>No test file found, neither new nor cited as evidence.</p>");
        else
        {
            h.Append($"<p>A green test proves something only if it can fail. BMAD Test Architect criteria, checked by the factory in {quality.Files.Count} file(s): {string.Join(", ", quality.Files.Select(f => $"<code>{E(f)}</code>"))}.</p>");
            void Weak(string title, List<Finding> f) { if (f.Count > 0) h.Append($"<h3>{title} ({f.Count})</h3><table class=grid><thead><tr><th>Criterion</th><th>Where</th><th>Problem</th></tr></thead><tbody>" + string.Concat(f.Take(200).Select(x => $"<tr><td>{E(x.Rule)}</td><td><code>{E(x.File)}:{x.Line}</code></td><td>{E(x.Message)}</td></tr>")) + "</tbody></table>"); }
            Weak("In tests that are new or cited as evidence: blocking", [.. quality.Findings.Where(f => f.InTicket)]);
            Weak("To be checked, not blocking", [.. quality.Findings.Where(f => !f.InTicket)]);
            if (quality.Findings.Count == 0) h.Append("<p>No test is disabled, focused, without an assertion, unable to fail, swallowing an exception or waiting on a timer.</p>");
        }

        var impact = await Impact.Of(store, pipeline, run);
        h.Append("<h2>6. Impact on the existing software</h2>");
        if (run.Kind == TicketKind.NewSoftware) h.Append("<p>New software: nothing existed before.</p>");
        else
        {
            if (impact.Requirements.Count == 0) h.Append("<p>No existing requirement is modified or removed.</p>");
            else h.Append("<table class=grid><thead><tr><th>Change</th><th>Existing requirement</th><th>Proven by ticket</th><th>Business tests affected</th></tr></thead><tbody>" + string.Concat(impact.Requirements.Select(x =>
                $"<tr><td>{Kinds[x.Kind]}</td><td>{Md(x.Requirement)}</td><td>{E(x.Ticket ?? "no evidence recorded")}</td><td>{string.Join("<br>", x.Items.SelectMany(i => i.Tests).Distinct().Select(t => $"<code>{E(t)}</code>"))}</td></tr>")) + "</tbody></table>");
            void Names(string title, List<string> names) { if (names.Count > 0) h.Append($"<h3>{title}</h3><ul>{string.Concat(names.Select(n => $"<li><code>{E(n)}</code></li>"))}</ul>"); }
            Names("Existing tests modified or deleted (files)", impact.EditedTests);
            Names("Tests that passed before and are gone", impact.Gone);
            Names("Tests that passed before and no longer pass", impact.Broken);
            h.Append(impact.Compared ? $"<p>{impact.Added.Count} test(s) added. {(impact.Gone.Count + impact.Broken.Count == 0 ? "All earlier tests still pass." : "")}</p>" : "<p>Tests before and after cannot be compared: the test tool does not name them, or did not run.</p>");
        }

        h.Append("<h2>7. Security</h2>");
        if (await LoadSecurity(store, run) is not { } sec) h.Append("<p>Not run yet.</p>");
        else
        {
            h.Append("<table class=grid><thead><tr><th>Check</th><th>State</th></tr></thead><tbody>" + string.Concat(sec.Tools.Select(t => $"<tr><td>{E(t.Name)}</td><td>{E(t.State)}</td></tr>")) + "</tbody></table>");
            void Found(string title, List<Finding> f) { if (f.Count > 0) h.Append($"<h3>{title} ({f.Count})</h3><table class=grid><thead><tr><th>Rule</th><th>Where</th><th>Problem</th></tr></thead><tbody>" + string.Concat(f.Take(200).Select(x => $"<tr><td>{E(x.Tool)}<br><code>{E(x.Rule)}</code></td><td><code>{E(x.File)}{(x.Line > 0 ? ":" + x.Line : "")}</code></td><td>{E(x.Message)}</td></tr>")) + "</tbody></table>"); }
            Found("In the files of the ticket: blocking", [.. sec.Findings.Where(f => f.InTicket)]);
            Found("Debt older than the ticket: reported, not blocking", [.. sec.Findings.Where(f => !f.InTicket)]);
            if (sec.Findings.Count == 0) h.Append("<p>No problem found by the checks that ran.</p>");
        }

        h.Append("<h2>8. How it was done</h2><table class=grid><thead><tr><th>Step</th><th>By whom</th><th>Method</th><th>Evidence</th><th>State</th></tr></thead><tbody>");
        foreach (var s in await Method.Steps(store, run))
            h.Append($"<tr><td>{E(s.Name)}</td><td>{E(s.Who)}</td><td>{E(s.How)}</td><td>{E(s.Proof)}</td><td>{(s.State switch { "done" => "✔ done", "now" => "in progress", "red" => "✘ red", "off" => "not used", _ => "to do" })}</td></tr>");
        h.Append("</tbody></table>");
        if (run.SpecReview is { Length: > 0 } goldfish) h.Append($"<h3>Spec review without context (EGM)</h3><pre>{E(goldfish)}</pre>");

        h.Append("<h2>9. Check passes</h2><table class=grid><thead><tr><th>Pass</th><th>Time</th><th>Checks</th></tr></thead><tbody>");
        foreach (var i in run.Iterations)
            h.Append($"<tr><td>{i.Number}</td><td>{i.StartedAt.ToString("MM-dd HH:mm", CultureInfo.InvariantCulture)}</td><td>{string.Join("<br>", i.Checks.Select(c => $"{(c.Ok ? "✔" : "✘")} {E(c.Name)}{(c.Seconds > 0 ? $" <small>{Sec(c.Seconds)}</small>" : "")}{(c.Ok || Pipeline.Cause(c) is "" ? "" : $"<pre>{E(Pipeline.Cause(c))}</pre>")}"))}</td></tr>");
        h.Append("</tbody></table>");
        if (run.Resumes.Count > 0) h.Append("<p>The agent was stuck, and the user let it try again:</p><ul>" + string.Concat(run.Resumes.Select(x => $"<li>{When(x.At)}{(x.Reason == "" ? "" : $" : {E(x.Reason)}")}</li>")) + "</ul>");
        if (last is not null && !last.Green && Pipeline.Red(last) is { } red) h.Append($"<h3>Last failure</h3><pre>{E(red)}</pre>");
        if (run.Stage is Stage.Sign or Stage.Publish && run.ReviewSummary is { Length: > 0 } review)
        {
            if (Pipeline.ToConfirm(review) is { Count: > 0 } open) h.Append("<h3>Left to the user: the spec can be read in two ways</h3><ul>" + string.Concat(open.Select(o => $"<li>{E(o)}</li>")) + "</ul>");
            h.Append($"<h3>Independent review</h3><pre>{E(review)}</pre>");
        }

        h.Append("<h2>10. Test by hand</h2><ol>");
        h.Append($"<li>Get the code: <pre>git switch {E(run.Branch)}</pre></li>");
        if (trace?.Setup is { Count: > 0 } setup) h.Append($"<li>Prepare the software: <pre>{E(string.Join('\n', setup))}</pre></li>");
        if (!string.IsNullOrWhiteSpace(trace?.Start)) h.Append($"<li>Start it: <pre>{E(trace.Start)}</pre></li>");
        h.Append("<li>Go through each case below and write down what you get. The expected result comes from the approved spec.</li><li>A difference? Before signing, send it back with the reference of the case. Afterwards, open a new ticket.</li></ol>");
        h.Append("<div class=scroll><table class='grid hand'><thead><tr><th>Ref.</th><th>To do</th><th>Expected</th><th>Actual</th><th>OK / KO</th></tr></thead><tbody>");
        foreach (var r in rows)
            h.Append($"<tr><td>{r.Id}</td><td>{(string.IsNullOrWhiteSpace(r.Item?.Manual) ? Steps(r.Spec.Steps.TakeWhile(x => Step(x).Word != "THEN")) : $"<code class=cmd>{E(r.Item.Manual)}</code>")}</td><td>{Steps(Expected(r.Spec))}</td><td></td><td></td></tr>");
        h.Append("</tbody></table></div><p class=sign>Tester: ____________________ &nbsp; Date: ______________</p>");

        h.Append("<h2>11. Evidence signature</h2>");
        if (run.Returns.Count > 0) h.Append("<p>Sent back before signing:</p><ul>" + string.Concat(run.Returns.Select(x => $"<li>{When(x.At)} : {E(x.Reason)}</li>")) + "</ul>");
        if (run.Waivers.Count > 0) h.Append("<h3>Conditional acceptance</h3><table class=grid><thead><tr><th>Acceptance test</th><th>Condition or reason</th><th>By</th></tr></thead><tbody>" + string.Concat(run.Waivers.Select(w => $"<tr><td>{E(w.Label)}</td><td>{E(w.Reason)}</td><td>{E(w.By)}, {When(w.At)}</td></tr>")) + "</tbody></table>");
        h.Append(run.Signature is { } sig
            ? $"<div class='verdict ok'><b>Evidence accepted by {E(sig.Name)}</b><span>On {When(sig.At)}, from {E(sig.Via)}. Spec <code>{E(run.SpecCommit[..10])}</code>, code <code>{E(run.GreenTree?[..10])}</code>.</span>{(sig.Condition is { Length: > 0 } co ? $"<div><strong>Condition:</strong> {E(co)}</div>" : "")}</div>"
            : "<p>Not signed yet.</p>");
        h.Append("<h2>What this report proves</h2><ul><li>The test results are collected by the factory from the output of the test tool, not copied by the agent.</li>"
            + "<li>The link between a scenario and its tests is declared by the agent. The factory checks that each cited test exists and passes. Whether it really proves the scenario is for the review, then for you, to judge.</li>"
            + "<li>The origin of each scenario is declared by the agent. A sentence attributed to the ticket was found there by the factory; whether it really justifies the scenario is for the review and for you to judge. What is said to come from the chat is not verified.</li>"
            + "<li>The quality check reads the text of the tests: it spots an empty or disabled test, not a badly designed one. That judgement belongs to the review, then to you.</li>"
            + "<li>The “Design” texts and the manual test commands come from the agent and are not verified.</li>"
            + "<li>The signature is a statement recorded by the factory, then frozen in the commit. It is not a certified electronic signature.</li>"
            + "<li>Only the requirements of this ticket are covered.</li></ul></body></html>");

        var html = h.ToString();
        await File.WriteAllTextAsync(PathOf(store, run), html);
        if (copyTo is not null)
        {
            Directory.CreateDirectory(copyTo);
            await File.WriteAllTextAsync(Path.Combine(copyTo, FileName), html);
            // What was asked, answered and refused before the spec: it exists nowhere else in the repo.
            if (run.Clarified?.StartsWith("done") == true) await File.WriteAllTextAsync(Path.Combine(copyTo, "ticket.md"), run.Description + "\n");
            foreach (var name in new[] { Provenance.FileName, TestPlan.FileName })
                if (pipeline.SpecFolder(run) is { } from && File.Exists(Path.Combine(from, name))) File.Copy(Path.Combine(from, name), Path.Combine(copyTo, name), true);
            var evidence = new Evidence(run.Id, run.Title, DateTimeOffset.Now, run.Signature?.Name, [.. rows.Select(r => new EvidenceItem(r.Spec.Requirement, r.Spec.Name, [.. r.Cited.SelectMany(c => c.Runs.Count > 0 ? c.Runs.Select(t => t.Name) : [c.Name]).Distinct()], Provenance.Of(origins, r.Spec)?.Source, Provenance.Of(origins, r.Spec)?.Quote))], conditions);
            await File.WriteAllTextAsync(Path.Combine(copyTo, Impact.EvidenceFile), JsonSerializer.Serialize(evidence, Json.Options));
        }

        string Count(List<TestResult> t) => tests.Count == 0 ? "" : $"{t.Count(x => x.Outcome == "passed")} green out of {t.Count}";
    }

    static string LevelOf(PlanItem p) => p.Level switch { "unit" => "unit", "integration" => "integration", "e2e" => "end to end", _ => E(p.Level) };

    static string Short(string name) => name.Split('(')[0] is var n && n.Split('.') is { Length: > 2 } p ? string.Join('.', p[^2..]) : name;

    static string Table(IEnumerable<TestResult> tests) => "<table class=grid><thead><tr><th>Test</th><th>Duration</th><th>Result</th></tr></thead><tbody>" + string.Concat(tests.Select(t =>
        $"<tr><td><code>{E(t.Name)}</code>{(t.Message == "" ? "" : $"<pre>{E(t.Message)}</pre>")}</td><td>{(t.Seconds > 0 ? Sec(t.Seconds) : "")}</td><td>{Badge(t.Outcome)}</td></tr>")) + "</tbody></table>";

    const string Css = """
        *{box-sizing:border-box}body{font:14.5px/1.5 "Segoe UI",system-ui,sans-serif;color:#1d1f21;background:#fff;max-width:1180px;margin:0 auto;padding:28px 24px 60px}
        h1{font-size:26px;margin:0}h2{font-size:19px;margin:36px 0 10px}h3{font-size:15.5px;margin:0 0 6px}.sub{font-size:17px;color:#555;margin:2px 0 18px}
        .verdict{border-left:5px solid;padding:12px 16px;margin-bottom:18px}.verdict b{display:block;font-size:17px}.verdict.ok{border-color:#1f7a3d;background:#eaf5ed}.verdict.co{border-color:#b26a00;background:#fff6e5}.b.co{color:#8a5200}.verdict.ko{border-color:#b3261e;background:#fbecea}
        table{border-collapse:collapse;width:100%}.facts{width:auto}.facts th{text-align:left;font-weight:600;padding:3px 22px 3px 0;vertical-align:top;white-space:nowrap}.facts td{padding:3px 0}
        .grid th,.grid td{border:1px solid #cfd3d6;padding:7px 9px;text-align:left;vertical-align:top}.grid th{background:#f1f3f4;font-weight:600}.scroll{overflow-x:auto}
        code,pre{font-family:"Cascadia Code",Consolas,monospace;font-size:12.5px;overflow-wrap:anywhere}pre{background:#f5f6f7;padding:9px 11px;white-space:pre-wrap;margin:6px 0}
        section{border-top:1px solid #cfd3d6;padding:14px 0}.rule{color:#555;margin:0 0 6px}.steps{margin-bottom:10px}.w{color:#8a5a00}
        .hot{color:#b3261e}.cover{margin-bottom:12px}.b{white-space:nowrap;font-weight:600;font-size:13px}.ok.b{color:#1f7a3d}.ko.b{color:#b3261e}.na.b{color:#6b7075}.hand td:nth-child(4){min-width:130px}.hand td:nth-child(5){min-width:70px}.sign{margin-top:22px}
        @media print{@page{size:A4 landscape;margin:12mm}body{padding:0;max-width:none;font-size:11.5px}section,tr{break-inside:avoid}h2{break-after:avoid}*{-webkit-print-color-adjust:exact;print-color-adjust:exact}}
        """;
}
