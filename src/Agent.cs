using System.Text.Json;

namespace DarkFactory;

/// <summary>Un appel = une session Copilot CLI neuve. Le contexte ne s'accumule pas d'une itération à l'autre.</summary>
public class Agent(Store store)
{
    static readonly string[] AlwaysDenied =
        ["shell(git push)", "shell(git commit)", "shell(git reset)", "shell(git checkout)", "shell(git worktree)", "shell(gh:*)", "shell(npm publish)", "shell(dotnet nuget)"];

    public async Task<string> Ask(FactoryRun run, FactoryConfig cfg, string role, string prompt, string? model, bool readOnly, CancellationToken ct)
    {
        if (run.Credits >= cfg.MaxCreditsPerRun)
            throw new FactoryException($"Budget du ticket atteint : {run.Credits:0.#} crédits sur {cfg.MaxCreditsPerRun}.");
        var tool = Shell.Copilot() ?? throw new FactoryException("Copilot CLI introuvable dans le PATH. Lance setup.ps1.");

        var wt = store.Worktree(run);
        run.AgentCalls++;
        var name = $"{run.AgentCalls:00}-{role}";
        // Le prompt passe par un fichier : pas de limite de longueur de ligne de commande, et il reste auditable.
        Directory.CreateDirectory(Path.Combine(wt, ".factory"));
        await File.WriteAllTextAsync(Path.Combine(wt, ".factory", "prompt.md"), prompt, ct);
        await File.WriteAllTextAsync(Path.Combine(store.Dir(run), name + ".prompt.md"), prompt, ct);
        var usage = Path.Combine(store.Dir(run), name + ".usage.json");

        List<string> args =
        [
            "-p", "Read the file .factory/prompt.md and carry out exactly what it asks.",
            "--no-ask-user", "--no-color", "--no-auto-update",
            "--max-ai-credits", Math.Max(30, cfg.MaxCreditsPerSession).ToString(),
            "--usage-output-file", usage,
        ];
        if (!string.IsNullOrWhiteSpace(model)) { args.Add("--model"); args.Add(model); }
        if (cfg.Sandbox) args.Add("--sandbox");
        if (readOnly) args.Add("--deny-tool=write");
        else args.AddRange(cfg.AllowTools.Select(t => $"--allow-tool={t}"));
        args.AddRange(AlwaysDenied.Select(t => $"--deny-tool={t}"));

        store.Log(run, $"▶ agent {role}{(model is null ? "" : $" ({model})")}");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(cfg.AgentTimeoutMinutes));
        ExecResult result;
        try { result = await Shell.Exec(tool, args, wt, l => store.Log(run, "  " + l), timeout.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new FactoryException($"L'agent {role} a dépassé {cfg.AgentTimeoutMinutes} minutes.");
        }
        finally { ReadUsage(run, usage); }

        if (!result.Ok) throw new FactoryException($"Copilot CLI a échoué ({role}, code {result.Code}) : {Tail(result.Output, 600)}");
        return result.Output;
    }

    void ReadUsage(FactoryRun run, string file)
    {
        if (File.Exists(file))
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(file));
            if (doc.RootElement.TryGetProperty("totalNanoAiu", out var nano)) run.Credits += nano.GetDouble() / 1e9;
            if (doc.RootElement.TryGetProperty("totalPremiumRequestCost", out var prem)) run.PremiumRequests += prem.GetDouble();
        }
        store.Save(run);
    }

    public static string Tail(string s, int max) => s.Trim() is var t && t.Length <= max ? t : "…" + t[^max..];
}
