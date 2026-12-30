using System.Text.Json;
using ForwardFactory;
using Microsoft.AspNetCore.DataProtection;

// The copy in ~/.forward-factory/bin is the `factory` command: it never starts the interface, not even on a command that does not exist.
var command = Path.GetFullPath(AppContext.BaseDirectory).StartsWith(Path.GetFullPath(Path.Combine(Store.DefaultHome, "bin")), StringComparison.OrdinalIgnoreCase);
if (command && args.Length == 0) args = ["status"];
if (Ide.Handles(args)) return await Ide.Run(args);
if (command || args.Length > 0 && !args[0].StartsWith("--"))
{
    Console.WriteLine($"Unknown command `{string.Join(' ', args)}`. The commands: {string.Join(", ", Ide.Commands)}. Goldfish and Review are agents to call as sub-agents, not commands.\nRun `factory status` to know what to do next.");
    return 1;
}

var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = args, ContentRootPath = AppContext.BaseDirectory });
builder.Logging.SetMinimumLevel(LogLevel.Warning);
var port = Pages.Port;
builder.WebHost.UseUrls($"http://127.0.0.1:{port}");
builder.Services.AddSingleton(_ => new Store()).AddSingleton<Settings>().AddSingleton<Engines>().AddSingleton<Agent>().AddSingleton<Pipeline>().AddSingleton<Setup>();
var secrets = Path.Combine(Store.DefaultHome, "keys", "protection");
Settings.PrivateDirectory(Path.GetDirectoryName(secrets)!);
var protection = builder.Services.AddDataProtection().SetApplicationName("ForwardFactory").PersistKeysToFileSystem(new(secrets));
if (OperatingSystem.IsWindows()) protection.ProtectKeysWithDpapi();
builder.Logging.AddFilter("Microsoft.AspNetCore.DataProtection", LogLevel.Error);
var app = builder.Build();

// The application runs commands: it listens locally only, refuses any other Host (DNS rebinding)
// and requires a header that a third-party page cannot set without CORS.
app.Use(async (ctx, next) =>
{
    if (ctx.Request.Host.Host is not ("127.0.0.1" or "localhost")
        || HttpMethods.IsPost(ctx.Request.Method) && ctx.Request.Headers["X-Forward-Factory"] != "1")
    {
        ctx.Response.StatusCode = 403;
        return;
    }
    try { await next(); }
    catch (FactoryException ex) when (!ctx.Response.HasStarted)
    {
        ctx.Response.StatusCode = 400;
        await ctx.Response.WriteAsJsonAsync(new { error = ex.Message });
    }
});
app.UseDefaultFiles();
// Without this, a browser may show the page of the previous version for hours.
app.UseStaticFiles(new StaticFileOptions { OnPrepareResponse = c => c.Context.Response.Headers.CacheControl = "no-cache" });
var version = typeof(Store).Assembly.GetName().Version!.ToString(3);

var store = app.Services.GetRequiredService<Store>();
var pipeline = app.Services.GetRequiredService<Pipeline>();
var settings = app.Services.GetRequiredService<Settings>();
var engines = app.Services.GetRequiredService<Engines>();
var setup = app.Services.GetRequiredService<Setup>();

IResult With(string id, Func<FactoryRun, object?> f) =>
    store.Get(id) is { } run ? Results.Json(f(run) ?? run, Json.Options) : Results.NotFound();

void Known(string repo) { if (!store.Repos().Contains(repo)) throw new FactoryException("This repo was not prepared by the factory."); }

app.MapGet("/api/state", async () => Results.Json(new
{
    version, runs = store.Runs, repos = store.Repos(), ideas = Clarification.All().Select(c => new { c.Id, c.Repo, c.Ticket.Title, c.AgentTurn }),
    engine = engines.IdeMode ? Engines.Ide : engines.Current()?.Id,
    engines = Engines.All.Select(e => new { e.Id, e.Label, installed = e.Find() is not null, takesKey = e.KeyVariable is not null, hasKey = settings.HasKey(e), e.KeyPrefixes }),
    openspec = Shell.OpenSpec() is not null,
    gitIdentity = (await Shell.Git(store.Home, "config", "user.email")).Ok,
    me = (await Shell.Git(store.Home, "config", "user.name")).Output.Trim(),
    setup = setup.State, workspace = setup.Workspace,
    proxy = Environment.GetEnvironmentVariable("HTTPS_PROXY") ?? Environment.GetEnvironmentVariable("HTTP_PROXY") ?? "",
    noProxy = Environment.GetEnvironmentVariable("NO_PROXY") ?? "",
}, Json.Options));
app.MapPost("/api/setup", (SetupRequest r) => { setup.Start(r); return Results.NoContent(); });
app.MapGet("/api/editors", async () => Results.Json((await Editors.Find()).Select(e => new { e.Id, e.Label, e.Note, chat = e.Chat is not null, chosen = e.Id == Editors.Chosen }), Json.Options));
app.MapPost("/api/open", async (OpenRequest r) =>
{
    // Only a repo prepared by the factory: this route launches a program.
    Known(r.Repo);
    var sent = await Editors.Open(r.Editor, r.Repo, r.Prompt, r.Watch);
    Editors.Chosen = r.Editor;
    return Results.Json(new { sent }, Json.Options);
});
app.MapGet("/api/toolchains", async () => Results.Json(await Toolchains.Find(), Json.Options));
app.MapPost("/api/tickets", async (TicketRequest t) => Results.Json(new { ready = await setup.Ask(t) }, Json.Options));
// The idea refined before the ticket. The interface reads it again while the agent, here or in the IDE chat, works on it.
IResult Idea(string id, Func<Clarification, object?> f) => Clarification.Get(id) is { Done: false } c ? Results.Json(f(c), Json.Options) : Results.NotFound(new { error = "This idea is no longer being refined." });
app.MapGet("/api/clarify/{id}", (string id) => Idea(id, c => new
{
    c.Id, c.Repo, c.Ticket.Title, c.Ticket.Description, c.Turns, c.Brief, c.Error, c.AgentTurn, max = Clarification.MaxQuestions, c.Left,
    chat = c.Engine == Engines.Ide, waits = c.ChatWaits, thinking = Clarification.Thinking(c.Id), seconds = c.Quiet, c.Seen,
}));
app.MapPost("/api/clarify/{id}/answer", (string id, ClarifyAnswer a) => Idea(id, c => { var waits = c.ChatWaits; setup.Answer(c, a); return new { waits }; }));
app.MapPost("/api/clarify/{id}/retry", (string id) => Idea(id, c => { setup.Retry(c); return new { }; }));
app.MapPost("/api/clarify/{id}/discard", (string id) => { Clarification.Discard(id); return Results.NoContent(); });
app.MapPost("/api/clarify/{id}/accept", async (string id, ClarifyAccept a) =>
    Clarification.Get(id) is { Done: false } c ? Results.Json(await setup.Accept(c, a.Accepted), Json.Options) : Results.NotFound(new { error = "This idea is no longer being refined." }));
app.MapPost("/api/repo", async (RepoPath r) =>
{
    var ide = r.Engine is { Length: > 0 } chosen ? chosen == Engines.Ide : engines.IdeMode;
    var prepared = Path.IsPathFullyQualified(r.Repo) && await setup.Prepared(r.Repo, ide);
    var (exe, docker, ci) = prepared ? await setup.Outputs(r.Repo) : default;
    var git = !Path.IsPathFullyQualified(r.Repo) || !Directory.Exists(r.Repo) || (await Shell.Git(r.Repo, "rev-parse", "--show-toplevel")).Ok;
    var blocked = Path.IsPathFullyQualified(r.Repo) && Directory.Exists(r.Repo) ? await Setup.Blocked(r.Repo, prepared, ide) : null;
    return Results.Json(new { prepared, blocked, git, exe, docker, ci, dockerRuns = await setup.DockerRuns, agent = setup.AgentOf(r.Repo), open = prepared && ide ? await Ide.OpenTicket(r.Repo) : null, done = prepared && await setup.Finished(r.Repo, ide) is { } d ? new { d.Title, d.BaseBranch } : null }, Json.Options);
});
app.MapPost("/api/repo/save", async (SaveWorkRequest r) => { await Setup.SaveWork(r); return Results.NoContent(); });
app.MapPost("/api/engines/{id}/login", (string id) => { Setup.Login(Engines.Get(id)); return Results.NoContent(); });
app.MapPost("/api/engines/{id}/forget-key", (string id) => { settings.DeleteKey(Engines.Get(id)); return Results.NoContent(); });
app.MapPost("/api/runs", (NewTicket t) => Results.Json(pipeline.Create(t), Json.Options));
app.MapPost("/api/runs/{id}/approve", (string id, Approval a) => With(id, r => { if (r.Status == RunStatus.AwaitingSpec) SpecReview.Decide(store, pipeline, r, a).GetAwaiter().GetResult(); pipeline.Approve(r); return null; }));
app.MapPost("/api/runs/{id}/revise", (string id, Feedback f) => With(id, r => { pipeline.Revise(r, f.Comment); return null; }));
app.MapPost("/api/runs/{id}/stop", (string id) => With(id, r => { pipeline.Stop(r); return null; }));
app.MapPost("/api/runs/{id}/publish", async (string id) =>
    store.Get(id) is { } run ? Results.Json(await pipeline.Publish(run), Json.Options) : Results.NotFound());
app.MapGet("/api/runs/{id}/spec", async (string id) => store.Get(id) is { } r ? Results.Text(await pipeline.SpecText(r)) : Results.NotFound());
static async Task<object> Cases(Store s, FactoryRun run)
{
    var scenarios = Trace.Scenarios(new Pipeline(s, null!, null!).SpecFolder(run)).Select(x => x.Name).Where(n => run.WaiverOf(n) is null).ToList();
    HiddenCases? hidden = null; string? problem = null; FactoryConfig? cfg = null;
    try { cfg = FactoryConfig.Load(run.Repo); hidden = await TestCases.Load(run.Repo, cfg); } catch (FactoryException ex) { problem = ex.Message; }
    return new { exists = run.Kind != TicketKind.NewSoftware, covered = TestCases.Covered(run), problem, command = hidden?.Command ?? TestCases.Suggest(null, null, run.Repo), locked = cfg?.Holdout is not null,
        hidden = hidden?.Cases.Select(c => new { c.Name, c.Expected, c.Exit, c.Rule }) ?? [], failed = (await TestCases.Results(s, run)).Where(r => !r.Ok && run.WaiverOf(r.Name) is null), scenarios, waivers = run.Waivers };
}
// The spec to review, for a ticket from the interface or from the chat. Chat tickets are written by another process: the disk is read again.
(Store Store, FactoryRun Run)? Find(string id) =>
    store.Get(id) is { } r ? (store, r) : new Store("ide") is var chat && chat.Get(id) is { } c ? (chat, c) : null;
IEnumerable<object> Origins(Store s, FactoryRun r)
{
    var folder = new Pipeline(s, null!, null!).SpecFolder(r);
    var all = Provenance.Read(folder);
    return Trace.Scenarios(folder).Select(x => (x, o: Provenance.Of(all, x))).Where(x => x.o is not null)
        .Select(x => new { key = Provenance.Key(x.x), x.x.Requirement, scenario = x.x.Name, x.o!.Source, x.o.Quote, x.o.Why });
}
IEnumerable<object> Plans(Store s, FactoryRun r)
{
    var folder = new Pipeline(s, null!, null!).SpecFolder(r);
    var all = TestPlan.Read(folder);
    return Trace.Scenarios(folder).Select(x => (x, p: TestPlan.Of(all, x))).Where(x => x.p is not null)
        .Select(x => new { x.x.Requirement, scenario = x.x.Name, x.p!.Score, x.p.Priority, x.p.Level, x.p.Why });
}
// What is happening right now. The page asks while it waits.
app.MapGet("/api/now/{id}", async (string id) =>
    Find(id) is { } f ? Results.Json(new { list = await Activity.Latest(f.Store.Dir(f.Run), f.Store.Worktree(f.Run), f.Run.CreatedAt), silent = f.Run.Engine == "ide" && !Activity.Hooked(f.Store.Dir(f.Run)) && DateTimeOffset.Now - f.Run.CreatedAt > TimeSpan.FromSeconds(45) }, Json.Options)
    : Clarification.Get(id) is { } c ? Results.Json(new { list = await Activity.Latest(Path.Combine(Store.DefaultHome, Clarification.Area, id), c.Repo, c.CreatedAt), silent = false }, Json.Options) : Results.Json(new { list = Array.Empty<Act>(), silent = false }));
app.MapGet("/api/chat", () => Results.Json(new Store("ide").Runs.Where(r => Directory.Exists(r.Repo)).Take(8).Select(r => new { r.Id, r.Title, r.Repo, r.Status }), Json.Options));
app.MapGet("/api/overview", (int? days, string? repo) => Results.Json(Overview.Read([.. store.Runs.Select(r => (r, false)), .. new Store("ide").Runs.Select(r => (r, true))], days ?? 30, repo), Json.Options));
app.MapGet("/api/project", async (string repo) => { Known(repo); return Results.Json(await Project.Read(repo, store, new Store("ide")), Json.Options); });
app.MapGet("/api/project/report", async (HttpContext ctx, string repo, string ticket) =>
{
    Known(repo);
    if (Project.ReportOf(repo, ticket) is not { } file) return Results.NotFound(new { error = "No report for this ticket." });
    ctx.Response.Headers.ContentSecurityPolicy = "sandbox; default-src 'none'; style-src 'unsafe-inline'";
    return Results.Text(await File.ReadAllTextAsync(file), "text/html; charset=utf-8");
});
app.MapGet("/api/method/{id}", async (string id) => Find(id) is { } f ? Results.Json(await Method.Steps(f.Store, f.Run), Json.Options) : Results.NotFound(new { error = "Ticket not found." }));
app.MapGet("/api/review/{id}", async (string id) => Find(id) is { } f
    ? Results.Json(new { f.Run.Id, f.Run.Title, f.Run.Reference, f.Run.Clarified, f.Run.StepSince, f.Run.Timeline, f.Run.Repo, f.Run.Status, f.Run.Stage, f.Run.Iterations, toConfirm = Pipeline.ToConfirm(f.Run.ReviewSummary), f.Run.SpecReview, tests = await Cases(f.Store, f.Run), f.Run.Branch, f.Run.Target, report = File.Exists(Report.PathOf(f.Store, f.Run)), chat = f.Store != store, origins = Origins(f.Store, f.Run), plans = Plans(f.Store, f.Run), files = await SpecReview.Read(f.Store, new Pipeline(f.Store, null!, null!), f.Run) }, Json.Options)
    : Results.NotFound(new { error = "Ticket not found." }));
app.MapPost("/api/review/{id}", async (string id, SpecEdit e) =>
{
    if (Find(id) is not { } f) return Results.NotFound(new { error = "Ticket not found." });
    await SpecReview.Save(f.Store, f.Run, e);
    return Results.NoContent();
});
app.MapGet("/api/report/{id}", async (HttpContext ctx, string id) =>
{
    if (Find(id) is not { } f || !File.Exists(Report.PathOf(f.Store, f.Run))) return Results.NotFound(new { error = "No report yet." });
    // Text written by the agent is displayed there: no page of this origin, which can run commands, may execute it.
    ctx.Response.Headers.ContentSecurityPolicy = "sandbox; default-src 'none'; style-src 'unsafe-inline'";
    return Results.Text(await File.ReadAllTextAsync(Report.PathOf(f.Store, f.Run)), "text/html; charset=utf-8");
});
app.MapPost("/api/review/{id}/approve", async (string id, Approval a) => { await Ide.ApproveFromPage(id, a); return Results.NoContent(); });
app.MapPost("/api/review/{id}/sign", async (string id, SignRequest s) =>
{
    if (store.Get(id) is { } run) await pipeline.Sign(run, s.Name, s.Condition); else await Ide.SignFromPage(id, s.Name, s.Condition);
    return Results.NoContent();
});
app.MapPost("/api/review/{id}/return", async (string id, Feedback c) =>
{
    if (store.Get(id) is { } run) pipeline.Return(run, c.Comment); else await Ide.ReturnFromPage(id, c.Comment);
    return Results.NoContent();
});
// The customer acceptance tests: what the user typed is read back to them before anything starts.
app.MapPost("/api/cases/check", (CasesRequest r) =>
{
    // The page gives no repo for software that does not exist yet.
    var set = TestCases.Read(r, r.Repo is null);
    return Results.Json(new { cover = set.Cover.Select(c => c.Name), hidden = set.Hidden.Select(c => new { c.Name, c.Expected, c.Exit, c.Rule }), set.Problems, set.Ignored, set.Skipped }, Json.Options);
});
// The context of a ticket: what the agent will really get, before anything starts.
app.MapPost("/api/context/check", async (ContextRequest r) => Results.Json(await Context.Check(r), Json.Options));
app.MapGet("/api/cases", async (string? template, string? name, string? repo) =>
{
    var there = Path.IsPathFullyQualified(repo ?? "") && Directory.Exists(repo) ? await TestCases.Load(repo!, null) : null;
    return Results.Json(new { command = there?.Command ?? TestCases.Suggest(template, name, string.IsNullOrWhiteSpace(repo) ? null : repo), count = there?.Cases.Count ?? 0 }, Json.Options);
});
app.MapPost("/api/review/{id}/cases", async (string id, CasesRequest r) =>
{
    if (Find(id) is not { } f || f.Run.Status != RunStatus.AwaitingSpec) throw new FactoryException("The hidden tests are given before the approval of the spec.");
    // Software that does not exist yet has no result to record.
    if (f.Run.Kind == TicketKind.NewSoftware && TestCases.Read(r with { Repo = f.Run.Repo }).Hidden.Any(c => c.Expected is null)) throw new FactoryException("The software does not exist yet: give the expected result of every hidden test.");
    await TestCases.Save(f.Run.Repo, r, false);
    return Results.NoContent();
});
app.MapPost("/api/review/{id}/waive", async (string id, WaiverRequest w) => { await Ide.WaiveFromPage(id, w); return Results.NoContent(); });
app.MapPost("/api/review/{id}/resume", async (string id, Feedback c) => { await Ide.ResumeFromPage(id, c.Comment ?? ""); return Results.NoContent(); });
app.MapPost("/api/review/{id}/comment", async (string id, Feedback c) => { await Ide.CommentFromPage(id, c.Comment); return Results.NoContent(); });
app.MapGet("/api/runs/{id}/diff", async (string id) => store.Get(id) is { } r ? Results.Text(await pipeline.Diff(r)) : Results.NotFound());
app.MapGet("/api/runs/{id}/log", (string id) =>
    store.Get(id) is { } r && File.Exists(store.LogFile(r)) ? Results.Text(File.ReadAllText(store.LogFile(r))) : Results.Text(""));

app.MapGet("/api/events", async (HttpContext ctx) =>
{
    ctx.Response.ContentType = "text/event-stream";
    ctx.Response.Headers.CacheControl = "no-cache";
    var (key, reader) = store.Subscribe();
    try
    {
        await ctx.Response.WriteAsync(": ok\n\n", ctx.RequestAborted);
        await ctx.Response.Body.FlushAsync(ctx.RequestAborted);
        await foreach (var e in reader.ReadAllAsync(ctx.RequestAborted))
        {
            await ctx.Response.WriteAsync($"data: {JsonSerializer.Serialize(e, JsonSerializerOptions.Web)}\n\n", ctx.RequestAborted);
            await ctx.Response.Body.FlushAsync(ctx.RequestAborted);
        }
    }
    catch (OperationCanceledException) { }
    finally { store.Unsubscribe(key); }
});

Console.WriteLine($"Forward Factory: http://127.0.0.1:{port}");
Console.WriteLine($"Data:         {store.Home}");
app.Run();
return 0;
