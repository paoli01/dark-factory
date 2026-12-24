using System.Text.Json;

namespace DarkFactory;

public record AgentCall(string Worktree, string Dir, string Name, string? Model, bool ReadOnly, FactoryConfig Config, double UsdLeft)
{
    public string File(string suffix) => Path.Combine(Dir, Name + suffix);
}

/// <summary>Chaque moteur compte dans son unité : crédits (Copilot), dollars estimés (Claude), tokens hors cache (Codex, Gemini).</summary>
public record Usage(double Credits = 0, double PremiumRequests = 0, double Usd = 0, long Tokens = 0);

/// <summary>Text = réponse finale de l'agent. Error est renseigné quand le CLI signale un échec.</summary>
public record AgentResult(string Text, Usage Usage, string? Error = null);

/// <summary>
/// Un CLI d'agent. Ajouter un moteur = une classe ici, une ligne dans Engines.All, une entrée dans setup.ps1.
/// </summary>
public abstract class Engine
{
    protected const string Instruction = "Read the file .factory/prompt.md and carry out exactly what it asks.";
    protected static readonly string[] DeniedCommands =
        ["git push", "git commit", "git reset", "git checkout", "git worktree", "gh", "npm publish", "dotnet nuget"];

    public abstract string Id { get; }
    public abstract string Label { get; }
    public abstract string Package { get; }
    /// <summary>Variable d'environnement qui porte la clé API. null : pas de clé, connexion par compte uniquement.</summary>
    public virtual string? KeyVariable => null;
    /// <summary>Début des clés de ce fournisseur, pour reconnaître une clé collée.</summary>
    public virtual string[] KeyPrefixes => [];
    /// <summary>Arguments qui ouvrent la connexion par compte.</summary>
    public virtual string[] LoginArgs => ["login"];

    public Tool? Find() => Shell.FindNpmTool(Id, Package);

    public abstract IEnumerable<string> Args(AgentCall call);
    public virtual Dictionary<string, string> Environment(AgentCall call) => [];
    public virtual string? Stdin(AgentCall call) => null;
    /// <summary>Traduit une ligne de sortie pour le journal. null = ne rien afficher.</summary>
    public virtual string? Render(string line) => line;
    public abstract AgentResult Parse(AgentCall call, string output);

    /// <summary>allowTools s'écrit « shell(dotnet:*) » : on en extrait « dotnet ».</summary>
    protected static IEnumerable<string> AllowedCommands(FactoryConfig cfg) =>
        cfg.AllowTools.Where(t => t.StartsWith("shell(") && t.EndsWith(')')).Select(t => t[6..^1].Replace(":*", "").Trim());
    protected static bool CanWrite(FactoryConfig cfg) => cfg.AllowTools.Contains("write");

    protected static IEnumerable<JsonElement> Events(string output) =>
        output.Split('\n').Select(Event).Where(e => e is not null).Select(e => e!.Value);

    protected static JsonElement? Event(string line)
    {
        if (!line.StartsWith('{')) return null;
        try { using var doc = JsonDocument.Parse(line); return doc.RootElement.Clone(); }
        catch (JsonException) { return null; }
    }

    protected static JsonElement? Get(JsonElement? e, params string[] path)
    {
        foreach (var p in path)
        {
            if (e is not { ValueKind: JsonValueKind.Object } o || !o.TryGetProperty(p, out var next)) return null;
            e = next;
        }
        return e;
    }
    protected static string? Str(JsonElement? e, params string[] path) =>
        Get(e, path) is { ValueKind: JsonValueKind.String } s ? s.GetString() : null;
    protected static double Num(JsonElement? e, params string[] path) =>
        Get(e, path) is { ValueKind: JsonValueKind.Number } n ? n.GetDouble() : 0;

    protected static string Short(string? s)
    {
        s = (s ?? "").ReplaceLineEndings(" ").Trim();
        return s.Length > 200 ? s[..200] + "…" : s;
    }
}

public class CopilotEngine : Engine
{
    public override string Id => "copilot";
    public override string Label => "GitHub Copilot CLI";
    public override string Package => "@github/copilot";

    public override IEnumerable<string> Args(AgentCall c)
    {
        List<string> args =
        [
            "-p", Instruction, "--no-ask-user", "--no-color", "--no-auto-update",
            "--max-ai-credits", Math.Max(30, c.Config.MaxCreditsPerSession).ToString(),
            "--usage-output-file", c.File(".usage.json"),
        ];
        if (c.Model is not null) args.AddRange(["--model", c.Model]);
        if (c.Config.Sandbox) args.Add("--sandbox");
        if (c.ReadOnly) args.Add("--deny-tool=write");
        else args.AddRange(c.Config.AllowTools.Select(t => $"--allow-tool={t}"));
        args.AddRange(DeniedCommands.Select(d => d == "gh" ? "--deny-tool=shell(gh:*)" : $"--deny-tool=shell({d})"));
        return args;
    }

    public override AgentResult Parse(AgentCall c, string output)
    {
        var file = c.File(".usage.json");
        var e = File.Exists(file) ? Event(File.ReadAllText(file).ReplaceLineEndings(" ").Trim()) : null;
        return new(output, new(Credits: Num(e, "totalNanoAiu") / 1e9, PremiumRequests: Num(e, "totalPremiumRequestCost")));
    }
}

public class ClaudeEngine : Engine
{
    public override string Id => "claude";
    public override string Label => "Claude Code";
    public override string Package => "@anthropic-ai/claude-code";
    public override string? KeyVariable => "ANTHROPIC_API_KEY";
    public override string[] KeyPrefixes => ["sk-ant-"];
    public override string[] LoginArgs => ["auth", "login"];

    public override IEnumerable<string> Args(AgentCall c)
    {
        var budget = Math.Min(c.Config.MaxUsdPerSession, c.UsdLeft);
        List<string> args =
        [
            "-p", Instruction, "--output-format", "stream-json", "--verbose", "--no-session-persistence",
            "--permission-mode", "dontAsk", "--strict-mcp-config",
            "--max-budget-usd", budget.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture),
        ];
        if (c.Model is not null) args.AddRange(["--model", c.Model]);
        if (c.Config.Sandbox) args.AddRange(["--settings", """{"sandbox":{"enabled":true}}"""]);
        if (c.ReadOnly)
        {
            args.AddRange(["--tools", "Read,Grep,Glob"]);
            return args;
        }
        List<string> allow = ["Read", "Grep", "Glob", "Skill"];
        if (CanWrite(c.Config)) allow.AddRange(["Edit", "Write"]);
        // Sous Windows, Claude Code passe par Bash (Git Bash) ou PowerShell selon le poste.
        allow.AddRange(AllowedCommands(c.Config).SelectMany(Rules));
        args.Add("--allowedTools"); args.AddRange(allow);
        args.Add("--disallowedTools"); args.AddRange(DeniedCommands.SelectMany(Rules));
        return args;
    }

    static string[] Rules(string command) => [$"Bash({command} *)", $"PowerShell({command} *)"];

    public override string? Render(string line)
    {
        if (Event(line) is not { } e) return line;
        if (Str(e, "type") == "system" && Str(e, "subtype") == "api_retry") return $"nouvel essai après une erreur API ({Str(e, "error")})";
        if (Str(e, "type") != "assistant" || Get(e, "message", "content") is not { ValueKind: JsonValueKind.Array } blocks) return null;
        var lines = blocks.EnumerateArray().Select(b => Str(b, "type") switch
        {
            "text" => Str(b, "text"),
            "tool_use" => $"→ {Str(b, "name")} {Short(Str(b, "input", "command") ?? Str(b, "input", "file_path") ?? Str(b, "input", "skill") ?? Str(b, "input", "pattern"))}",
            _ => null,
        }).Where(l => !string.IsNullOrWhiteSpace(l));
        return string.Join('\n', lines) is { Length: > 0 } text ? text : null;
    }

    public override AgentResult Parse(AgentCall c, string output)
    {
        // Un travail en arrière-plan peut ouvrir un second tour : le dernier résultat porte le coût cumulé.
        var results = Events(output).Where(e => Str(e, "type") == "result").ToList();
        if (results.Count == 0) return new("", new(), "aucun résultat rendu");
        var last = results[^1];
        var text = string.Join('\n', results.Select(r => Str(r, "result")).Where(t => t is not null));
        var error = Get(last, "is_error") is { ValueKind: JsonValueKind.True } ? $"{Str(last, "subtype")} {Str(last, "result")}".Trim() : null;
        return new(text, new(Usd: Num(last, "total_cost_usd")), error);
    }
}

public partial class CodexEngine : Engine
{
    public override string Id => "codex";
    public override string Label => "Codex CLI";
    public override string Package => "@openai/codex";
    public override string? KeyVariable => "CODEX_API_KEY";
    public override string[] KeyPrefixes => ["sk-"];

    // Codex ne filtre pas par commande : c'est son bac à sable qui protège. Le dossier .git du worktree est hors
    // de la zone inscriptible, donc commit et reset échouent. Push et gh n'écrivent rien en local et le réseau est
    // ouvert : on leur retire l'adresse et l'authentification.
    public override Dictionary<string, string> Environment(AgentCall c)
    {
        var gh = Path.Combine(c.Dir, "gh-empty");
        Directory.CreateDirectory(gh);
        return new() { ["GIT_CONFIG_PARAMETERS"] = "'remote.origin.pushurl=blocked-by-dark-factory'", ["GH_CONFIG_DIR"] = gh };
    }

    public override IEnumerable<string> Args(AgentCall c)
    {
        List<string> args = ["exec", Instruction, "--json", "--ephemeral", "--color", "never", "--output-last-message", c.File(".answer.md"),
            "--sandbox", c.ReadOnly ? "read-only" : "workspace-write", "-c", "approval_policy=\"never\""];
        if (c.Model is not null) args.AddRange(["--model", c.Model]);
        if (!c.ReadOnly && !c.Config.Sandbox)
        {
            // Sans réseau ni cache NuGet inscriptible, dotnet restore échoue. "sandbox": true les referme.
            args.AddRange(["-c", "sandbox_workspace_write.network_access=true"]);
            var home = System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile);
            foreach (var dir in new[] { ".nuget", ".dotnet" }.Select(d => Path.Combine(home, d)).Where(Directory.Exists)) args.AddRange(["--add-dir", dir]);
        }
        return args;
    }

    public override string? Render(string line)
    {
        if (Event(line) is not { } e) return InternalLog().IsMatch(line) ? null : line;
        return (Str(e, "type"), Str(e, "item", "type")) switch
        {
            ("item.completed", "agent_message") => Str(e, "item", "text"),
            ("item.started", "command_execution") => $"→ {Short(Str(e, "item", "command"))}",
            ("item.completed", "file_change") => "→ " + Short(Get(e, "item", "changes") is { ValueKind: JsonValueKind.Array } ch
                ? string.Join(", ", ch.EnumerateArray().Select(x => Str(x, "path"))) : "fichiers modifiés"),
            ("error", _) => Str(e, "message"),
            _ => null,
        };
    }

    public override AgentResult Parse(AgentCall c, string output)
    {
        var events = Events(output).ToList();
        var tokens = events.Where(e => Str(e, "type") == "turn.completed")
            .Sum(e => Num(e, "usage", "input_tokens") - Num(e, "usage", "cached_input_tokens") + Num(e, "usage", "output_tokens"));
        var failed = events.LastOrDefault(e => Str(e, "type") == "turn.failed");
        var error = failed.ValueKind == JsonValueKind.Object ? Str(failed, "error", "message") ?? "tour en échec" : null;
        var answer = c.File(".answer.md");
        return new(File.Exists(answer) ? File.ReadAllText(answer) : "", new(Tokens: (long)tokens), error);
    }

    /// <summary>Journaux internes de Codex sur stderr, sans intérêt pour l'utilisateur.</summary>
    [System.Text.RegularExpressions.GeneratedRegex(@"^\d{4}-\d\d-\d\dT\S+\s+(ERROR|WARN|INFO)\s")]
    private static partial System.Text.RegularExpressions.Regex InternalLog();
}

public class GeminiEngine : Engine
{
    public override string Id => "gemini";
    public override string Label => "Gemini CLI";
    public override string Package => "@google/gemini-cli";
    public override string? KeyVariable => "GEMINI_API_KEY";
    public override string[] KeyPrefixes => ["AIza", "AQ."];
    // Pas de sous-commande : la connexion se fait au premier lancement interactif.
    public override string[] LoginArgs => [];

    public override IEnumerable<string> Args(AgentCall c)
    {
        var policy = c.File(".policy.toml");
        File.WriteAllText(policy, Policy(c));
        List<string> args = ["-p", "Carry out exactly what is asked above.", "--output-format", "stream-json", "--skip-trust", "--approval-mode", "default", "--policy", policy];
        if (c.Model is not null) args.AddRange(["--model", c.Model]);
        if (c.Config.Sandbox) args.Add("--sandbox");
        return args;
    }

    // Gemini CLI refuse de lire .factory/, exclu de git : le prompt et le diff passent par l'entrée standard.
    public override string? Stdin(AgentCall c)
    {
        var factory = Path.Combine(c.Worktree, ".factory");
        var prompt = File.ReadAllText(Path.Combine(factory, "prompt.md"));
        var diff = Path.Combine(factory, "diff.patch");
        return c.ReadOnly && File.Exists(diff) ? $"{prompt}\n\nContent of .factory/diff.patch:\n<diff>\n{File.ReadAllText(diff)}\n</diff>\n" : prompt;
    }

    /// <summary>En mode non interactif, ce qui n'est pas autorisé explicitement est refusé.</summary>
    static string Policy(AgentCall c)
    {
        static string Rule(string body, string decision, int priority) => $"[[rule]]\n{body}\ndecision = \"{decision}\"\npriority = {priority}\n\n";
        static string Quote(string s) => JsonSerializer.Serialize(s);
        if (c.ReadOnly) return Rule("toolName = [\"run_shell_command\", \"write_file\", \"replace\"]", "deny", 900);
        var rules = string.Concat(DeniedCommands.Select(d => Rule($"toolName = \"run_shell_command\"\ncommandPrefix = {Quote(d)}", "deny", 900)))
            + string.Concat(AllowedCommands(c.Config).Select(a => Rule($"toolName = \"run_shell_command\"\ncommandPrefix = {Quote(a)}", "allow", 500)))
            + Rule("toolName = \"activate_skill\"", "allow", 500);
        return CanWrite(c.Config) ? rules + Rule("toolName = [\"write_file\", \"replace\"]", "allow", 500) : rules;
    }

    public override string? Render(string line)
    {
        if (Event(line) is not { } e) return line;
        return Str(e, "type") switch
        {
            "message" when Str(e, "role") == "assistant" => Str(e, "content")?.Trim() is { Length: > 0 } t ? t : null,
            "tool_use" => $"→ {Str(e, "tool_name")} {Short(Str(e, "parameters", "command") ?? Str(e, "parameters", "file_path") ?? Str(e, "parameters", "name"))}",
            "error" => Str(e, "message"),
            _ => null,
        };
    }

    public override AgentResult Parse(AgentCall c, string output)
    {
        var events = Events(output).ToList();
        // Les messages arrivent par fragments : on les recolle tels quels.
        var text = string.Concat(events.Where(e => Str(e, "type") == "message" && Str(e, "role") == "assistant").Select(e => Str(e, "content")));
        var last = events.LastOrDefault(e => Str(e, "type") == "result");
        if (last.ValueKind != JsonValueKind.Object) return new(text, new(), "aucun résultat rendu");
        var tokens = Num(last, "stats", "total_tokens") - Num(last, "stats", "cached");
        return new(text, new(Tokens: (long)tokens), Str(last, "status") == "error" ? Str(last, "error", "message") ?? "échec" : null);
    }
}

public class Engines(Settings settings)
{
    public static readonly Engine[] All = [new CopilotEngine(), new ClaudeEngine(), new CodexEngine(), new GeminiEngine()];

    /// <summary>Les tickets créés avant le choix du moteur tournaient sous Copilot.</summary>
    public static Engine Get(string? id) => All.FirstOrDefault(e => e.Id == (id ?? "copilot")) ?? throw new FactoryException($"Moteur inconnu : {id}");

    /// <summary>Pas un moteur que l'usine lance : le chat de l'IDE vient la consulter (voir Ide.cs).</summary>
    public const string Ide = "ide";
    public const string IdeLabel = "Copilot dans l'IDE";
    public static string LabelOf(string? id) => id == Ide ? IdeLabel : Get(id).Label;
    public bool IdeMode => !Shell.Simulated && settings.Engine == Ide;

    /// <summary>Le moteur choisi à l'installation, sinon le premier CLI présent. La simulation imite Copilot.</summary>
    public Engine? Current() => Shell.Simulated ? Get("copilot")
        : settings.Engine is { } id && id != Ide ? Get(id)
        : IdeMode ? null
        : All.FirstOrDefault(e => e.Find() is not null);

    public static Engine? FromKey(string key) => All.SelectMany(e => e.KeyPrefixes.Select(p => (e, p)))
        .Where(x => key.StartsWith(x.p, StringComparison.Ordinal)).OrderByDescending(x => x.p.Length).Select(x => x.e).FirstOrDefault();
}
