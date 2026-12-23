using System.Text.Json;
using DarkFactory;

var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = args, ContentRootPath = AppContext.BaseDirectory });
builder.Logging.SetMinimumLevel(LogLevel.Warning);
var port = Environment.GetEnvironmentVariable("DARK_FACTORY_PORT") ?? "5199";
builder.WebHost.UseUrls($"http://127.0.0.1:{port}");
builder.Services.AddSingleton<Store>().AddSingleton<Agent>().AddSingleton<Pipeline>();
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

IResult With(string id, Func<FactoryRun, object?> f) =>
    store.Get(id) is { } run ? Results.Json(f(run) ?? run, Json.Options) : Results.NotFound();

app.MapGet("/api/state", () => Results.Json(new
{
    runs = store.Runs, repos = store.Repos(), simulated = Shell.Simulated,
    tools = new { copilot = Shell.Copilot() is not null, openspec = Shell.OpenSpec() is not null },
}, Json.Options));
app.MapPost("/api/runs", (NewTicket t) => Results.Json(pipeline.Create(t), Json.Options));
app.MapPost("/api/runs/{id}/approve", (string id) => With(id, r => { pipeline.Approve(r); return null; }));
app.MapPost("/api/runs/{id}/revise", (string id, Feedback f) => With(id, r => { pipeline.Revise(r, f.Comment); return null; }));
app.MapPost("/api/runs/{id}/stop", (string id) => With(id, r => { pipeline.Stop(r); return null; }));
app.MapPost("/api/runs/{id}/publish", async (string id) =>
    store.Get(id) is { } run ? Results.Json(await pipeline.Publish(run), Json.Options) : Results.NotFound());
app.MapGet("/api/runs/{id}/spec", async (string id) => store.Get(id) is { } r ? Results.Text(await pipeline.SpecText(r)) : Results.NotFound());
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

Console.WriteLine($"Dark Factory : http://127.0.0.1:{port}{(Shell.Simulated ? "   [SIMULATION, aucun appel à Copilot]" : "")}");
Console.WriteLine($"Données      : {store.Home}");
app.Run();
