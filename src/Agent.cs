namespace ForwardFactory;

/// <summary>One call = a fresh session of the chosen CLI. Context does not pile up from one iteration to the next.</summary>
public class Agent(Store store, Settings settings)
{
    public async Task<string> Ask(FactoryRun run, FactoryConfig cfg, string role, string prompt, string? model, bool readOnly, CancellationToken ct)
    {
        CheckBudget(run, cfg);
        var engine = Engines.Get(run.Engine);
        var tool = engine.Find() ?? throw new FactoryException($"{engine.Label} not found in the PATH. Run the installation.");

        var wt = store.Worktree(run);
        run.AgentCalls++;
        var call = new AgentCall(wt, store.Dir(run), $"{run.AgentCalls:00}-{role}", string.IsNullOrWhiteSpace(model) ? null : model, readOnly, cfg, cfg.MaxUsdPerRun - run.Usd);
        // The prompt goes through a file: no limit on the command line length, and it stays auditable.
        Directory.CreateDirectory(Path.Combine(wt, ".factory"));
        await File.WriteAllTextAsync(Path.Combine(wt, ".factory", "prompt.md"), prompt, ct);
        await File.WriteAllTextAsync(call.File(".prompt.md"), prompt, ct);

        store.Log(run, $"▶ agent {role}: {engine.Label}{(call.Model is null ? "" : $" ({call.Model})")}");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(cfg.AgentTimeoutMinutes));
        var lines = new List<string>();
        void OnLine(string line)
        {
            lock (lines) lines.Add(line);
            if (engine.Render(line) is { } text) foreach (var l in text.Split('\n')) store.Log(run, "  " + l.TrimEnd('\r'));
        }
        AgentResult Parse() { lock (lines) return engine.Parse(call, string.Join('\n', lines)); }

        ExecResult result;
        AgentResult answer;
        try { result = await Shell.Exec(tool, engine.Args(call), wt, OnLine, timeout.Token, new Dictionary<string, string>([.. engine.Environment(call), .. settings.Environment(engine)]), engine.Stdin(call)); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new FactoryException($"The agent {role} exceeded {cfg.AgentTimeoutMinutes} minutes.");
        }
        finally
        {
            answer = Parse();
            run.Credits += answer.Usage.Credits;
            run.PremiumRequests += answer.Usage.PremiumRequests;
            run.Usd += answer.Usage.Usd;
            run.Tokens += answer.Usage.Tokens;
            store.Save(run);
        }

        if (!result.Ok || answer.Error is not null)
            throw new FactoryException($"{engine.Label} failed ({role}, code {result.Code}) : {Tail(answer.Error ?? result.Output, 600)}");
        return answer.Text;
    }

    static void CheckBudget(FactoryRun run, FactoryConfig cfg)
    {
        string? over = run.Credits >= cfg.MaxCreditsPerRun ? $"{run.Credits:0.#} credits out of {cfg.MaxCreditsPerRun}"
            : run.Usd >= cfg.MaxUsdPerRun ? $"{run.Usd:0.00} USD out of {cfg.MaxUsdPerRun:0.00}"
            : run.Tokens >= cfg.MaxTokensPerRun ? $"{run.Tokens} tokens out of {cfg.MaxTokensPerRun}" : null;
        if (over is not null) throw new FactoryException($"Ticket budget reached: {over}.");
    }

    public static string Tail(string s, int max) => s.Trim() is var t && t.Length <= max ? t : "…" + t[^max..];
}
