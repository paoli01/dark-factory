using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ForwardFactory;

public record ClarifyTurn(string Question, string? Why, List<string>? Options, string? Answer);
/// <summary>Source: "user" (their words, with the quote) or "added" (proposed by the agent, with the reason).</summary>
public record BriefLine(string Section, string Text, string Source, string? Quote = null, string? Why = null);
/// <summary>What the agent answers: one question, or the brief.</summary>
public record ClarifyReply(string? Question, string? Why, List<string>? Options, List<BriefLine>? Brief);
public record ClarifyAnswer(string? Answer, bool Enough = false);
/// <summary>Accepted: the position in the brief of each proposal the user accepts.</summary>
public record ClarifyAccept(List<int>? Accepted);

/// <summary>
/// An idea refined before the ticket exists: the agent asks one question at a time, the user answers on the page, then the agent writes a brief.
/// The factory holds the conversation, the agent never rewrites it: what the user said stays what they said.
/// One at a time per repo, in ~/.forward-factory/clarify.
/// </summary>
public class Clarification
{
    public const int MaxQuestions = 5;
    public const string Area = "clarify";
    public const string Heading = "## Clarification";
    const string Question = "- Question: ", Refused = "- Refused: ";

    public required string Id { get; init; }
    public required string Repo { get; init; }
    public required string Engine { get; init; }
    /// <summary>The ticket as the user typed it, without the acceptance tests: the hidden ones must not lie around.</summary>
    public required TicketRequest Ticket { get; init; }
    /// <summary>What the acceptance tests add at the end of the ticket.</summary>
    public string Tail { get; init; } = "";
    /// <summary>What the ticket says of its context: the agent reads it before asking.</summary>
    public string Context { get; init; } = "";
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.Now;
    public List<ClarifyTurn> Turns { get; set; } = [];
    public List<BriefLine>? Brief { get; set; }
    /// <summary>The user wants no more questions.</summary>
    public bool Enough { get; set; }
    public string? Error { get; set; }
    /// <summary>The IDE chat has called the factory at least once: it is allowed to work in this folder.</summary>
    public bool Seen { get; set; }
    /// <summary>The ticket is written. Prompt: what the IDE chat does next.</summary>
    public bool Done { get; set; }
    public string? Prompt { get; set; }

    public bool AgentTurn => !Done && Brief is null && (Turns.Count == 0 || Turns[^1].Answer is not null);
    /// <summary>Since the last thing said, by the user or the agent.</summary>
    public double Quiet => Math.Max(0, (DateTime.UtcNow - File.GetLastWriteTimeUtc(FileOf(Id))).TotalSeconds);
    public int Left => Enough ? 0 : Math.Max(0, MaxQuestions - Turns.Count);

    // ---------- on disk: shared by the interface and the `factory` command ----------

    static string Dir(string id) => Path.Combine(Store.DefaultHome, Area, id);
    static string FileOf(string id) => Path.Combine(Dir(id), "session.json");
    static string Beat(string id) => Path.Combine(Dir(id), "waiting");
    public static string ReplyFile(string repo) => Path.Combine(repo, ".factory", "clarify-reply.json");

    public static Clarification? Get(string id) =>
        id.Length > 0 && id == Path.GetFileName(id) && id is not (".." or ".") && File.Exists(FileOf(id)) ? JsonSerializer.Deserialize<Clarification>(Shared(() => File.ReadAllText(FileOf(id))), Json.Options) : null;

    /// <summary>On Windows, a file being replaced by the other process refuses to open for an instant.</summary>
    static T Shared<T>(Func<T> f)
    {
        for (var i = 0; ; i++)
            try { return f(); }
            catch (Exception ex) when (i < 20 && ex is IOException or UnauthorizedAccessException) { Thread.Sleep(25); }
    }

    /// <summary>The idea being refined in this repo, null if there is none.</summary>
    public static Clarification? Open(string repo) => Get(Store.KeyOf(repo)) is { Done: false } c ? c : null;

    public static IEnumerable<Clarification> All() => Directory.Exists(Path.Combine(Store.DefaultHome, Area))
        ? Directory.EnumerateDirectories(Path.Combine(Store.DefaultHome, Area)).Select(d => Get(Path.GetFileName(d))).OfType<Clarification>().Where(c => !c.Done && Directory.Exists(c.Repo)) : [];

    public void Save()
    {
        Directory.CreateDirectory(Dir(Id));
        // Two processes read this file: it is replaced in one go.
        var next = FileOf(Id) + $".{Environment.ProcessId}";
        File.WriteAllText(next, JsonSerializer.Serialize(this, Json.Options));
        Shared(() => { File.Move(next, FileOf(Id), true); return true; });
    }

    public static void Discard(string id)
    {
        if (Get(id) is { } c) File.Delete(ReplyFile(c.Repo));
        if (Directory.Exists(Dir(id))) Directory.Delete(Dir(id), true);
    }

    /// <summary>True while a chat waits for the answer: it takes it by itself, no message has to be sent.</summary>
    public bool ChatWaits => File.Exists(Beat(Id)) && DateTime.UtcNow - File.GetLastWriteTimeUtc(Beat(Id)) < TimeSpan.FromSeconds(4);

    /// <summary>Waits for the user, without a model call. null: they discarded the idea. Still their turn: they need more time.</summary>
    public static async Task<Clarification?> Wait(string id, TimeSpan most)
    {
        var until = DateTime.UtcNow + most;
        try
        {
            while (true)
            {
                if (Get(id) is not { } c) return null;
                if (c.Done || c.AgentTurn || DateTime.UtcNow > until) return c;
                await File.WriteAllTextAsync(Beat(id), "");
                await Task.Delay(700);
            }
        }
        finally { if (Directory.Exists(Dir(id))) File.Delete(Beat(id)); }
    }

    // ---------- what each side brings ----------

    /// <summary>Everything the user wrote, to check a quote.</summary>
    string Words => string.Join('\n', [Ticket.Title, Ticket.Description, Context, Tail, .. Turns.Select(t => t.Answer)]);

    /// <summary>Takes the answer of the agent. Refused with everything that is wrong, for the agent to correct.</summary>
    public void Take(string text)
    {
        if (!AgentTurn) throw new FactoryException("It is the user's turn, not yours.");
        ClarifyReply? r = null;
        var (from, to) = (text.IndexOf('{'), text.LastIndexOf('}'));
        try { if (from >= 0 && to > from) r = JsonSerializer.Deserialize<ClarifyReply>(text[from..(to + 1)], Json.Options); } catch (JsonException) { }
        if (r is null) throw new FactoryException("The answer is not the JSON object that is expected.");
        if (r.Brief is { Count: > 0 } brief)
        {
            var words = Provenance.Norm(Words);
            List<string> bad = [];
            foreach (var l in brief)
            {
                var at = $"\"{l.Text}\"";
                if (string.IsNullOrWhiteSpace(l.Section) || string.IsNullOrWhiteSpace(l.Text)) bad.Add($"{at}: a section and a text are required.");
                else if (l.Source == "user") { if (Provenance.Norm(l.Quote ?? "") is not { Length: >= 2 } q || !words.Contains(q)) bad.Add($"{at}: \"{l.Quote}\" is not what the user wrote. Quote them exactly, or use \"added\"."); }
                else if (l.Source != "added") bad.Add($"{at}: the source is \"user\" or \"added\".");
                else if (string.IsNullOrWhiteSpace(l.Why)) bad.Add($"{at}: say why you propose it.");
            }
            if (bad.Count > 0) throw new FactoryException("The brief does not hold:\n" + string.Join('\n', bad.Take(20)));
            Brief = [.. brief.Select(l => l with { Section = Line(l.Section).TrimStart('#', ' '), Text = Line(l.Text) })];
        }
        else if (string.IsNullOrWhiteSpace(r.Question)) throw new FactoryException("Give a question or a brief.");
        else if (Left == 0) throw new FactoryException("No question left: write the brief. What stays unclear is a proposal, with source \"added\".");
        else Turns.Add(new(Line(r.Question), r.Why is null ? null : Line(r.Why), r.Options?.Where(o => !string.IsNullOrWhiteSpace(o)).Select(Line).Take(4).ToList(), null));
        Error = null;
        Save();
    }

    /// <summary>The answer to the question, or a correction of the brief.</summary>
    public void Reply(ClarifyAnswer a)
    {
        if (Done || AgentTurn) throw new FactoryException("The agent is still thinking.");
        var said = a.Answer?.Trim() ?? "";
        if (said == "" && !a.Enough) throw new FactoryException("Write your answer first.");
        if (Brief is not null)
        {
            if (said == "") throw new FactoryException("Say what must be corrected in the brief.");
            Turns.Add(new("What must be corrected in the brief?", null, null, said));
            Brief = null;
            Enough = true;
        }
        else Turns[^1] = Turns[^1] with { Answer = said };
        Enough |= a.Enough;
        Save();
    }

    /// <summary>The ticket that comes out: the idea word for word, the answers, then the brief. Without a brief: the idea and the answers.</summary>
    public string Compose(List<int>? accepted)
    {
        var said = Turns.Where(t => t.Answer is { Length: > 0 }).ToList();
        var lines = (Brief ?? []).Select((l, i) => (l, ok: l.Source == "user" || accepted?.Contains(i) == true)).ToList();
        var (yes, no) = (lines.Count(x => x.ok && x.l.Source == "added"), lines.Where(x => !x.ok).ToList());
        var text = Ticket.Description!.Trim();
        if (said.Count > 0) text += $"\n\n{Heading}\n\n" + string.Join('\n', said.Select(t => $"{Question}{t.Question}\n  Answer: {t.Answer!.ReplaceLineEndings("\n  ")}"));
        foreach (var g in lines.Where(x => x.ok).GroupBy(x => x.l.Section))
            text += $"\n\n### {g.Key}\n\n" + string.Join('\n', g.Select(x => $"- {x.l.Text}{(x.l.Source == "added" ? " (proposed by the agent, accepted by the user)" : "")}"));
        if (no.Count > 0) text += "\n\n### Refused by the user, not to be added\n\n" + string.Join('\n', no.Select(x => Refused + x.l.Text));
        return text + "\n\nClarification: " + (Brief is null && said.Count == 0 ? "ignored" : $"done, {Count(said.Count, "answer")}"
            + (Brief is null ? ", without a brief" : $", {Count(yes, "proposal")} accepted, {no.Count} refused"));
    }

    static string Count(int n, string what) => $"{n} {what}{(n == 1 ? "" : "s")}";

    /// <summary>The words of a ticket that count as the user's: not the questions of the agent, nor the proposals they refused.</summary>
    public static string UserWords(string ticket) => Regex.Replace(ticket, $"^({Regex.Escape(Question)}|{Regex.Escape(Refused)}).*$", "", RegexOptions.Multiline);

    static string Line(string s) => Regex.Replace(s, @"\s+", " ").Trim();

    // ---------- without an IDE: the factory calls the agent itself ----------

    static readonly ConcurrentDictionary<string, bool> _thinking = new();
    public static bool Thinking(string id) => _thinking.ContainsKey(id);

    /// <summary>One read-only session of the CLI per question, in the background.</summary>
    public static void Think(string id, Settings settings)
    {
        if (!_thinking.TryAdd(id, true)) return;
        _ = Task.Run(async () =>
        {
            try
            {
                var c = Get(id)!;
                var store = new Store(Area);
                var run = store.Get(id) ?? new FactoryRun { Id = id, Repo = c.Repo, Title = c.Ticket.Title!, Description = c.Ticket.Description!, Engine = c.Engine, Status = RunStatus.Running };
                var cfg = FactoryConfig.Load(c.Repo);
                string? problem = null;
                for (var tries = 0; ; tries++)
                {
                    var answer = await new Agent(store, settings).Ask(run, cfg, "clarify", Prompts.Clarify(c, false, problem), cfg.Models.Spec, true, default);
                    // Discarded in the meantime.
                    if (Get(id) is not { AgentTurn: true } now) return;
                    try { now.Take(answer); return; }
                    catch (FactoryException ex) when (tries == 0) { problem = ex.Message; }
                }
            }
            catch (Exception ex) { if (Get(id) is { } c) { c.Error = ex is FactoryException ? ex.Message : ex.ToString(); c.Save(); } }
            finally { _thinking.TryRemove(id, out _); }
        });
    }
}
