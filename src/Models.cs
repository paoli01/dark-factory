using System.Text.Json;
using System.Text.Json.Serialization;

namespace DarkFactory;

[JsonConverter(typeof(JsonStringEnumConverter<RunStatus>))]
public enum RunStatus { Queued, Running, AwaitingSpec, AwaitingProof, Ready, Published, Failed, Stopped }

[JsonConverter(typeof(JsonStringEnumConverter<Stage>))]
public enum Stage { Prepare, Spec, SpecReview, Approve, Code, Sensors, Holdout, Review, Sign, Publish }

[JsonConverter(typeof(JsonStringEnumConverter<TicketKind>))]
public enum TicketKind { Feature, SafetyNet, NewSoftware }

/// <summary>Requires « docker » : le capteur est sauté, et le dit, quand Docker ne tourne pas sur ce poste.</summary>
public record Sensor(string Name, string Command, string? Requires = null);
public record HoldoutConfig(string Command, string Cases);
public record HoldoutCase(string Name, string Args, string? Stdin, string Expected);
public record ModelConfig(string? Spec, string? Code, string? Review);

/// <summary>factory.json, à la racine du repo cible. Lu hors du worktree : l'agent ne peut pas le modifier.</summary>
public record FactoryConfig
{
    public required List<Sensor> Sensors { get; init; }
    public HoldoutConfig? Holdout { get; init; }
    public List<string> Locked { get; init; } = [];
    /// <summary>Ce que l'agent a le droit de modifier. Vide : pas de zonage.</summary>
    public List<Zone> Zones { get; init; } = [];
    /// <summary>La couleur d'un fichier qu'aucune zone ne cite. Rouge : un module oublié est protégé, pas exposé.</summary>
    public string DefaultZone { get; init; } = "red";
    /// <summary>Exceptions de sécurité acceptées par un humain, au format « règle:fichier ».</summary>
    public List<string> SecurityAccepted { get; init; } = [];
    /// <summary>Critères de qualité des tests acceptés par l'utilisateur, « H1:chemin/du/fichier ».</summary>
    public List<string> TestQualityAccepted { get; init; } = [];
    public int MaxIterations { get; init; } = 5;
    public int MaxCreditsPerSession { get; init; } = 100;
    public int MaxCreditsPerRun { get; init; } = 500;
    /// <summary>Claude Code : dollars estimés par le CLI.</summary>
    public double MaxUsdPerSession { get; init; } = 3;
    public double MaxUsdPerRun { get; init; } = 10;
    /// <summary>Codex et Gemini n'annoncent pas de prix : tokens hors cache, vérifiés entre deux sessions.</summary>
    public long MaxTokensPerRun { get; init; } = 2_000_000;
    public int AgentTimeoutMinutes { get; init; } = 30;
    public bool Sandbox { get; init; }
    public ModelConfig Models { get; init; } = new(null, null, null);
    public List<string> AllowTools { get; init; } = ["write", "shell(dotnet:*)", "shell(openspec:*)"];

    public static FactoryConfig Load(string repo)
    {
        var path = Path.Combine(repo, "factory.json");
        if (!File.Exists(path)) throw new FactoryException($"factory.json absent de {repo}. Lance setup.ps1 -RepoPath sur ce repo.");
        return Parse(File.ReadAllText(path));
    }

    public static FactoryConfig Parse(string json)
    {
        try
        {
            var c = JsonSerializer.Deserialize<FactoryConfig>(json, Json.Options)!;
            if (c.Sensors.Count == 0) throw new FactoryException("factory.json : il faut au moins un capteur (sensors).");
            return c;
        }
        catch (JsonException ex) { throw new FactoryException($"factory.json invalide : {ex.Message}"); }
    }
}

public record Check(string Name, bool Ok, double Seconds, string Detail);

public class Iteration
{
    public int Number { get; set; }
    public DateTimeOffset StartedAt { get; set; } = DateTimeOffset.Now;
    public List<Check> Checks { get; set; } = [];
    public bool Green { get; set; }
}

public class FactoryRun
{
    public required string Id { get; init; }
    public required string Repo { get; init; }
    public required string Title { get; init; }
    public required string Description { get; init; }
    public TicketKind Kind { get; init; }
    public bool AllowTestChanges { get; init; }
    public string? Engine { get; init; }
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.Now;
    public DateTimeOffset? FinishedAt { get; set; }
    public RunStatus Status { get; set; }
    public Stage Stage { get; set; }
    public string BaseBranch { get; set; } = "";
    /// <summary>La branche principale, que la PR vise. Vide : la branche de départ.</summary>
    public string TargetBranch { get; set; } = "";
    public string Target => TargetBranch == "" ? BaseBranch : TargetBranch;
    public string BaseCommit { get; set; } = "";
    public string SpecCommit { get; set; } = "";
    public string? Error { get; set; }
    public string? PrUrl { get; set; }
    public string? ReviewSummary { get; set; }
    /// <summary>Relecture de la spec par un agent sans contexte (EGM), et nombre de passages.</summary>
    public string? SpecReview { get; set; }
    public int SpecReviews { get; set; }
    public double Credits { get; set; }
    public double PremiumRequests { get; set; }
    public double Usd { get; set; }
    public long Tokens { get; set; }
    public int AgentCalls { get; set; }
    /// <summary>Mode IDE : arbre git du dernier contrôle vert, et refus de rendre la main depuis ce contrôle.</summary>
    public string? GreenTree { get; set; }
    public int StopBlocks { get; set; }
    public List<Iteration> Iterations { get; set; } = [];
    /// <summary>Qui a signé les preuves, quand, et par où : la page, ou la commande autorisée dans le chat.</summary>
    public Signature? Signature { get; set; }
    /// <summary>Remarques écrites sur la page : elles comptent comme le ticket pour l'origine d'un scénario.</summary>
    public string UserRemarks { get; set; } = "";
    /// <summary>Scénarios que l'utilisateur a réécrits lui-même.</summary>
    public List<string> UserEdits { get; set; } = [];
    /// <summary>Ajouts de l'agent acceptés un par un sur la page.</summary>
    public List<string> AcceptedAdditions { get; set; } = [];
    /// <summary>Les fois où l'humain a refusé les preuves et renvoyé la copie.</summary>
    public List<Return> Returns { get; set; } = [];
    /// <summary>Un renvoi redonne à l'agent toutes ses itérations.</summary>
    public int RedsSinceReturn => Iterations.Count(i => !i.Green && i.StartedAt > (Returns.LastOrDefault()?.At ?? DateTimeOffset.MinValue));
    public string Branch => $"factory/{Id}";
}

public record NewTicket(string Repo, string Title, string Description, TicketKind Kind, bool AllowTestChanges);
/// <summary>Ticket écrit dans l'interface pour le chat de l'IDE. SetAside : mettre de côté le ticket ouvert dans ce repo.</summary>
public record IdeTicket(string Repo, string Title, string Description, TicketKind Kind, bool AllowTestChanges, bool SetAside);
/// <summary>Ce que demande l'utilisateur. Intent : « new » (Name, Parent, Template), « change » ou « safety » (Repo).</summary>
public record TicketRequest(string Intent, string? Repo, string? Name, string? Parent, string? Template, string? Title, string? Description, bool AllowTestChanges, bool SetAside, string? Build = null, string? Test = null, bool Merge = false, string? Framework = null, bool Exe = false, bool Docker = false, bool Ci = false);
/// <summary>Le ticket est posé. Prompt : à coller dans le chat de l'IDE. RunId : ticket lancé par l'interface.</summary>
public record TicketReady(string Repo, string Title, string? Prompt, string? RunId);
public record Signature(string Name, DateTimeOffset At, string Via);
public record Return(string Reason, DateTimeOffset At);
public record SignRequest(string Name);
public record RepoPath(string Repo);
public record Feedback(string Comment);
public record Approval(List<string>? Accepted);

public static class Json
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };
}
