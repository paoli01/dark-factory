using System.Text.Json;
using DarkFactory;
using Microsoft.AspNetCore.DataProtection;

if (Ide.Handles(args)) return await Ide.Run(args);

var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = args, ContentRootPath = AppContext.BaseDirectory });
builder.Logging.SetMinimumLevel(LogLevel.Warning);
var port = Pages.Port;
builder.WebHost.UseUrls($"http://127.0.0.1:{port}");
builder.Services.AddSingleton(_ => new Store()).AddSingleton<Settings>().AddSingleton<Engines>().AddSingleton<Agent>().AddSingleton<Pipeline>().AddSingleton<Setup>();
var secrets = Path.Combine(Store.DefaultHome, "keys", "protection");
Settings.PrivateDirectory(Path.GetDirectoryName(secrets)!);
var protection = builder.Services.AddDataProtection().SetApplicationName("DarkFactory").PersistKeysToFileSystem(new(secrets));
if (OperatingSystem.IsWindows()) protection.ProtectKeysWithDpapi();
builder.Logging.AddFilter("Microsoft.AspNetCore.DataProtection", LogLevel.Error);
var app = builder.Build();

// L'application lance des commandes : elle n'écoute qu'en local, refuse les autres Host (DNS rebinding)
// et exige un en-tête qu'une page tierce ne peut pas poser sans CORS.
app.Use(async (ctx, next) =>
{
    if (ctx.Request.Host.Host is not ("127.0.0.1" or "localhost")
        || HttpMethods.IsPost(ctx.Request.Method) && ctx.Request.Headers["X-Dark-Factory"] != "1")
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
app.UseStaticFiles();

var store = app.Services.GetRequiredService<Store>();
var pipeline = app.Services.GetRequiredService<Pipeline>();
var settings = app.Services.GetRequiredService<Settings>();
var engines = app.Services.GetRequiredService<Engines>();
var setup = app.Services.GetRequiredService<Setup>();

IResult With(string id, Func<FactoryRun, object?> f) =>
    store.Get(id) is { } run ? Results.Json(f(run) ?? run, Json.Options) : Results.NotFound();

void Known(string repo) { if (!store.Repos().Contains(repo)) throw new FactoryException("Ce repo n'a pas été préparé par l'usine."); }

app.MapGet("/api/state", async () => Results.Json(new
{
    runs = store.Runs, repos = store.Repos(),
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
app.MapGet("/api/editors", async () => Results.Json((await Editors.Find()).Select(e => new { e.Id, e.Label, e.Note, chat = e.Chat is not null }), Json.Options));
app.MapPost("/api/open", async (OpenRequest r) =>
{
    // Seulement un repo préparé par l'usine : cette route lance un programme.
    Known(r.Repo);
    return Results.Json(new { sent = await Editors.Open(r.Editor, r.Repo, r.Prompt) }, Json.Options);
});
app.MapGet("/api/toolchains", async () => Results.Json(await Toolchains.Find(), Json.Options));
app.MapPost("/api/tickets", async (TicketRequest t) => Results.Json(new { ready = await setup.Ask(t) }, Json.Options));
app.MapPost("/api/repo", async (RepoPath r) =>
{
    var prepared = Path.IsPathFullyQualified(r.Repo) && await setup.Prepared(r.Repo);
    var (exe, docker, ci) = prepared ? await setup.Outputs(r.Repo) : default;
    var git = !Path.IsPathFullyQualified(r.Repo) || !Directory.Exists(r.Repo) || (await Shell.Git(r.Repo, "rev-parse", "--show-toplevel")).Ok;
    return Results.Json(new { prepared, git, exe, docker, ci, dockerRuns = await setup.DockerRuns, open = prepared && engines.IdeMode ? await Ide.OpenTicket(r.Repo) : null, done = prepared && await setup.Finished(r.Repo) is { } d ? new { d.Title, d.BaseBranch } : null }, Json.Options);
});
app.MapPost("/api/engines/{id}/login", (string id) => { Setup.Login(Engines.Get(id)); return Results.NoContent(); });
app.MapPost("/api/engines/{id}/forget-key", (string id) => { settings.DeleteKey(Engines.Get(id)); return Results.NoContent(); });
app.MapPost("/api/runs", (NewTicket t) => Results.Json(pipeline.Create(t), Json.Options));
app.MapPost("/api/runs/{id}/approve", (string id, Approval a) => With(id, r => { if (r.Status == RunStatus.AwaitingSpec) SpecReview.Accept(store, pipeline, r, a.Accepted); pipeline.Approve(r); return null; }));
app.MapPost("/api/runs/{id}/revise", (string id, Feedback f) => With(id, r => { pipeline.Revise(r, f.Comment); return null; }));
app.MapPost("/api/runs/{id}/stop", (string id) => With(id, r => { pipeline.Stop(r); return null; }));
app.MapPost("/api/runs/{id}/publish", async (string id) =>
    store.Get(id) is { } run ? Results.Json(await pipeline.Publish(run), Json.Options) : Results.NotFound());
app.MapGet("/api/runs/{id}/spec", async (string id) => store.Get(id) is { } r ? Results.Text(await pipeline.SpecText(r)) : Results.NotFound());
// La spec à relire, ticket de l'interface ou du chat. Ceux du chat sont écrits par un autre processus : on relit le disque.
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
app.MapGet("/api/chat", () => Results.Json(new Store("ide").Runs.Where(r => Directory.Exists(r.Repo)).Take(8).Select(r => new { r.Id, r.Title, r.Repo, r.Status }), Json.Options));
app.MapGet("/api/project", async (string repo) => { Known(repo); return Results.Json(await Project.Read(repo, store, new Store("ide")), Json.Options); });
app.MapGet("/api/project/report", async (HttpContext ctx, string repo, string ticket) =>
{
    Known(repo);
    if (Project.ReportOf(repo, ticket) is not { } file) return Results.NotFound(new { error = "Pas de rapport pour ce ticket." });
    ctx.Response.Headers.ContentSecurityPolicy = "sandbox; default-src 'none'; style-src 'unsafe-inline'";
    return Results.Text(await File.ReadAllTextAsync(file), "text/html; charset=utf-8");
});
app.MapGet("/api/method/{id}", async (string id) => Find(id) is { } f ? Results.Json(await Method.Steps(f.Store, f.Run), Json.Options) : Results.NotFound(new { error = "Ticket introuvable." }));
app.MapGet("/api/review/{id}", async (string id) => Find(id) is { } f
    ? Results.Json(new { f.Run.Id, f.Run.Title, f.Run.Repo, f.Run.Status, f.Run.Stage, f.Run.Iterations, f.Run.Branch, f.Run.Target, report = File.Exists(Report.PathOf(f.Store, f.Run)), chat = f.Store != store, origins = Origins(f.Store, f.Run), plans = Plans(f.Store, f.Run), files = await SpecReview.Read(f.Store, new Pipeline(f.Store, null!, null!), f.Run) }, Json.Options)
    : Results.NotFound(new { error = "Ticket introuvable." }));
app.MapPost("/api/review/{id}", async (string id, SpecEdit e) =>
{
    if (Find(id) is not { } f) return Results.NotFound(new { error = "Ticket introuvable." });
    await SpecReview.Save(f.Store, f.Run, e);
    return Results.NoContent();
});
app.MapGet("/api/report/{id}", async (HttpContext ctx, string id) =>
{
    if (Find(id) is not { } f || !File.Exists(Report.PathOf(f.Store, f.Run))) return Results.NotFound(new { error = "Pas encore de rapport." });
    // Du texte écrit par l'agent s'y affiche : aucune page de cette origine, qui sait lancer des commandes, ne doit l'exécuter.
    ctx.Response.Headers.ContentSecurityPolicy = "sandbox; default-src 'none'; style-src 'unsafe-inline'";
    return Results.Text(await File.ReadAllTextAsync(Report.PathOf(f.Store, f.Run)), "text/html; charset=utf-8");
});
app.MapPost("/api/review/{id}/approve", async (string id, Approval a) => { await Ide.ApproveFromPage(id, a.Accepted); return Results.NoContent(); });
app.MapPost("/api/review/{id}/sign", async (string id, SignRequest s) =>
{
    if (store.Get(id) is { } run) await pipeline.Sign(run, s.Name); else await Ide.SignFromPage(id, s.Name);
    return Results.NoContent();
});
app.MapPost("/api/review/{id}/return", async (string id, Feedback c) =>
{
    if (store.Get(id) is { } run) pipeline.Return(run, c.Comment); else await Ide.ReturnFromPage(id, c.Comment);
    return Results.NoContent();
});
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

Console.WriteLine($"Dark Factory : http://127.0.0.1:{port}");
Console.WriteLine($"Données      : {store.Home}");
app.Run();
return 0;
