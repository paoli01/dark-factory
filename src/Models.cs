using System.Text.Json;
using System.Text.Json.Serialization;

namespace ForwardFactory;

[JsonConverter(typeof(JsonStringEnumConverter<RunStatus>))]
public enum RunStatus { Queued, Running, AwaitingSpec, AwaitingProof, Ready, Published, Failed, Stopped }

[JsonConverter(typeof(JsonStringEnumConverter<Stage>))]
public enum Stage { Prepare, Spec, SpecReview, Approve, Code, Sensors, Holdout, Review, Sign, Publish }

[JsonConverter(typeof(JsonStringEnumConverter<TicketKind>))]
public enum TicketKind { Feature, SafetyNet, NewSoftware }

/// <summary>Requires "docker": the sensor is skipped, and says so, when Docker is not running on this machine.</summary>
public record Sensor(string Name, string Command, string? Requires = null);
public record HoldoutConfig(string Command, string Cases);
/// <summary>Rule: "accepted" (exit code 0) or "rejected" (any other), whatever the output. Without it, the output is compared, and the exit code when there is one.</summary>
public record HoldoutCase(string Name, string Args, string? Stdin, string Expected, int? Exit = null, string? Rule = null);
public record ModelConfig(string? Spec, string? Code, string? Review);

/// <summary>factory.json, at the root of the target repo. Read outside the worktree: the agent cannot change it.</summary>
public record FactoryConfig
{
    public required List<Sensor> Sensors { get; init; }
    public HoldoutConfig? Holdout { get; init; }
    public List<string> Locked { get; init; } = [];
    /// <summary>What the agent may change. Empty: no zoning.</summary>
    public List<Zone> Zones { get; init; } = [];
    /// <summary>The color of a file that no zone mentions. Red: a forgotten module is protected, not exposed.</summary>
    public string DefaultZone { get; init; } = "red";
    /// <summary>Security exceptions accepted by a human, as "rule:file".</summary>
    public List<string> SecurityAccepted { get; init; } = [];
    /// <summary>Test quality criteria waived by the user, "H1:path/to/file".</summary>
    public List<string> TestQualityAccepted { get; init; } = [];
    public int MaxIterations { get; init; } = 5;
    public int MaxCreditsPerSession { get; init; } = 100;
    public int MaxCreditsPerRun { get; init; } = 500;
    /// <summary>Claude Code: dollars estimated by the CLI.</summary>
    public double MaxUsdPerSession { get; init; } = 3;
    public double MaxUsdPerRun { get; init; } = 10;
    /// <summary>Codex and Gemini do not report prices: tokens excluding cache, checked between two sessions.</summary>
    public long MaxTokensPerRun { get; init; } = 2_000_000;
    public int AgentTimeoutMinutes { get; init; } = 30;
    public bool Sandbox { get; init; }
    public ModelConfig Models { get; init; } = new(null, null, null);
    public List<string> AllowTools { get; init; } = ["write", "shell(dotnet:*)", "shell(openspec:*)"];

    public static FactoryConfig Load(string repo)
    {
        var path = Path.Combine(repo, "factory.json");
        if (!File.Exists(path)) throw new FactoryException($"factory.json is missing from {repo}. Run setup.ps1 -RepoPath on this repo.");
        return Parse(File.ReadAllText(path));
    }

    public static FactoryConfig Parse(string json)
    {
        try
        {
            var c = JsonSerializer.Deserialize<FactoryConfig>(json, Json.Options)!;
            if (c.Sensors.Count == 0) throw new FactoryException("factory.json: at least one sensor is required (sensors).");
            return c;
        }
        catch (JsonException ex) { throw new FactoryException($"factory.json is not valid: {ex.Message}"); }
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
    public bool AllowTestChanges { get; set; }
    public string? Engine { get; init; }
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.Now;
    public DateTimeOffset? FinishedAt { get; set; }
    public RunStatus Status { get; set; }
    public Stage Stage { get; set; }
    public string BaseBranch { get; set; } = "";
    /// <summary>The main branch, which the PR targets. Empty: the starting branch.</summary>
    public string TargetBranch { get; set; } = "";
    public string Target => TargetBranch == "" ? BaseBranch : TargetBranch;
    public string BaseCommit { get; set; } = "";
    public string SpecCommit { get; set; } = "";
    public string? Error { get; set; }
    public string? PrUrl { get; set; }
    public string? ReviewSummary { get; set; }
    /// <summary>Spec review by an agent without context (EGM), and number of passes.</summary>
    public string? SpecReview { get; set; }
    public int SpecReviews { get; set; }
    /// <summary>The spec as it was given to the user. What they approve is what they read.</summary>
    public string? SpecShown { get; set; }
    public double Credits { get; set; }
    public double PremiumRequests { get; set; }
    public double Usd { get; set; }
    public long Tokens { get; set; }
    public int AgentCalls { get; set; }
    /// <summary>IDE mode: git tree of the last green check, and refusals to hand back since that check.</summary>
    public string? GreenTree { get; set; }
    /// <summary>The code given to the reviewer, then the code of the last review: the next one looks at the difference.</summary>
    public string? ToReview { get; set; }
    public string? ReviewedTree { get; set; }
    public int StopBlocks { get; set; }
    /// <summary>IDE mode: the decisions for which the page was already opened in front of the user.</summary>
    public List<string> Shown { get; set; } = [];
    public List<Iteration> Iterations { get; set; } = [];
    /// <summary>Where the request comes from: a Jira key, an Azure DevOps work item, a link. Read from the "Reference:" line of the ticket.</summary>
    public string? Reference => System.Text.RegularExpressions.Regex.Match(Description, @"^\s*Reference:[ \t]*(\S.*?)\s*$", System.Text.RegularExpressions.RegexOptions.Multiline | System.Text.RegularExpressions.RegexOptions.IgnoreCase) is { Success: true } m ? m.Groups[1].Value : null;
    /// <summary>"done, …" or "ignored": whether the idea was refined before the ticket. null: it was not offered.</summary>
    public string? Clarified => System.Text.RegularExpressions.Regex.Match(Description, @"^Clarification:[ \t]*(\S.*?)\s*$", System.Text.RegularExpressions.RegexOptions.Multiline) is { Success: true } m ? m.Groups[1].Value : null;
    /// <summary>The decisions left to the user, with their start and end: how long the ticket waited for a person.</summary>
    public List<Wait> Waits { get; set; } = [];
    /// <summary>True for a ticket whose waits were recorded from its first minute. Older tickets have no such record.</summary>
    public bool Timed { get; set; }
    /// <summary>What the ticket is doing, and since when: the page shows how long the current step has been running.</summary>
    public string Step { get; set; } = "";
    public DateTimeOffset? StepSince { get; set; }
    /// <summary>Every step entered, with its time: where the time of the ticket went.</summary>
    public List<StepStart> Timeline { get; set; } = [];
    /// <summary>The scenarios of the spec, and those proven, as of the last test report.</summary>
    public int Scenarios { get; set; }
    public int Proven { get; set; }
    /// <summary>Opens a wait when the ticket stops for a person, closes it when it starts again. Called on every save.</summary>
    public void Clock()
    {
        if ($"{Status} {Stage} {Iterations.Count}" is var step && step != Step)
        {
            (Step, StepSince) = (step, DateTimeOffset.Now);
            Timeline.Add(new(Stage, Status, DateTimeOffset.Now));
        }
        var kind = Status switch { RunStatus.AwaitingSpec => "spec", RunStatus.AwaitingProof => "proof", RunStatus.Failed when SpecCommit != "" && Signature is null => "stuck", _ => null };
        var open = Waits.FindIndex(w => w.To is null);
        if (open >= 0 && Waits[open].Kind != kind) { Waits[open] = Waits[open] with { To = DateTimeOffset.Now }; open = -1; }
        if (open < 0 && kind is not null) Waits.Add(new(kind, DateTimeOffset.Now, null));
    }
    /// <summary>Who signed the evidence, when, and from where: the page, or the command authorized in the chat.</summary>
    public Signature? Signature { get; set; }
    /// <summary>Conditional acceptance: written by the user on the page only, never by the agent.</summary>
    public List<Waiver> Waivers { get; set; } = [];
    public Waiver? WaiverOf(string test) => Waivers.FirstOrDefault(w => w.Test == test);
    /// <summary>Everything accepted with a condition, for the report and the history.</summary>
    public List<string> Conditions => [.. Waivers.Select(w => $"{w.Label}: {w.Reason}"), .. Signature?.Condition is { Length: > 0 } c ? new[] { c } : []];
    /// <summary>Comments written on the page: they count like the ticket for the origin of a scenario.</summary>
    public string UserRemarks { get; set; } = "";
    /// <summary>Scenarios the user rewrote themselves.</summary>
    public List<string> UserEdits { get; set; } = [];
    /// <summary>Agent additions accepted one by one on the page.</summary>
    public List<string> AcceptedAdditions { get; set; } = [];
    /// <summary>Additions the user refused: taken out of the spec, kept here for the report.</summary>
    public List<string> RefusedAdditions { get; set; } = [];
    /// <summary>The times the human refused the evidence and sent it back.</summary>
    public List<Return> Returns { get; set; } = [];
    /// <summary>IDE mode: the times the user let a stuck agent try again, with their hint, possibly empty.</summary>
    public List<Return> Resumes { get; set; } = [];
    /// <summary>Sending it back, or resuming, gives the agent all its iterations again. The earlier ones stay in the report.</summary>
    public int RedsSinceReturn => Iterations.Count(i => !i.Green && i.StartedAt > (Returns.LastOrDefault()?.At ?? DateTimeOffset.MinValue) && i.StartedAt > (Resumes.LastOrDefault()?.At ?? DateTimeOffset.MinValue));
    public string Branch => $"factory/{Id}";
}

public record NewTicket(string Repo, string Title, string Description, TicketKind Kind, bool AllowTestChanges);
/// <summary>Ticket written in the interface for the IDE chat. SetAside: set aside the ticket open in this repo.</summary>
public record IdeTicket(string Repo, string Title, string Description, TicketKind Kind, bool AllowTestChanges, bool SetAside);
/// <summary>What the user asks for. Refine: true to refine the idea first, false when the user ignored the offer. Intent: "new" (Name, Parent, Template), "change" or "safety" (Repo).</summary>
public record TicketRequest(string Intent, string? Repo, string? Name, string? Parent, string? Template, string? Title, string? Description, bool AllowTestChanges, bool SetAside, string? Build = null, string? Test = null, bool Merge = false, string? Framework = null, bool Exe = false, bool Docker = false, bool Ci = false, CasesRequest? Cases = null, string? Reference = null, bool? Refine = null, List<ContextItem>? Context = null, string? Engine = null);
/// <summary>The ticket is in place. Prompt: to paste in the IDE chat. RunId: ticket started from the interface. ClarifyId: the idea is refined first. Taken: the chat already has the message.</summary>
public record TicketReady(string Repo, string Title, string? Prompt, string? RunId, string? ClarifyId = null, bool Taken = false);
public record Signature(string Name, DateTimeOffset At, string Via, string? Condition = null);
/// <summary>An acceptance test the user accepts although it is not met, and why. Label: what the report says, without revealing a hidden test.</summary>
public record Waiver(string Test, string Label, string Reason, string By, DateTimeOffset At);
public record WaiverRequest(string Test, string Reason);
public record Return(string Reason, DateTimeOffset At);
public record SignRequest(string Name, string? Condition = null);
/// <summary>What stops a ticket on existing software. Branch: the one of a ticket, where nothing can start.</summary>
public record Blockage(string[] Files, string? Branch, string? Main);
/// <summary>FromMain: the ticket starts from the main branch, without this work. Otherwise from the new branch.</summary>
public record SaveWorkRequest(string? Repo, string? Branch, string? Message, bool FromMain = false);
/// <summary>Engine: the agent selected in the form, null for the one in use.</summary>
public record RepoPath(string Repo, string? Engine = null);
public record Feedback(string Comment);
public record StepStart(Stage Stage, RunStatus Status, DateTimeOffset At);
/// <summary>Each addition of the agent is in one list or the other.</summary>
public record Approval(List<string>? Accepted, List<string>? Refused = null);

public static class Json
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };
}
