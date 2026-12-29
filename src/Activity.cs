using System.Text.Json;
using System.Text.RegularExpressions;

namespace ForwardFactory;

/// <summary>What the agent is doing right now, for a page that would otherwise look stopped. Two sources: the hook of the chat, and the files that change.</summary>
public record Act(DateTimeOffset At, string Text);

public static class Activity
{
    const string FileName = "activity.log";
    const int Longest = 160;

    public static void Add(string folder, string text)
    {
        // Shown on a page, never worth failing for.
        try { if (Directory.Exists(folder)) File.AppendAllText(Path.Combine(folder, FileName), $"{DateTimeOffset.Now:O}|{Short(text)}\n"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    static string Short(string s) => Regex.Replace(s, @"\s+", " ").Trim() is var t && t.Length > Longest ? t[..Longest] + "…" : t;

    /// <summary>The tools have a different name in each version of the IDE: their arguments say more.</summary>
    public static string Describe(string tool, JsonElement args, string repo)
    {
        string? Get(params string[] names) => args.ValueKind == JsonValueKind.Object ? names.Select(n => args.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null).FirstOrDefault(v => v is { Length: > 0 }) : null;
        if (Get("command") is { } command) return "Runs " + command;
        if (Regex.IsMatch(tool, "agent", RegexOptions.IgnoreCase)) return "Calls " + (Get("agentName", "agent", "subagent_type", "description") ?? "a sub-agent");
        if (Get("filePath", "file_path", "path", "uri") is { } path)
        {
            try { if (Path.IsPathRooted(path) && Path.GetRelativePath(repo, path) is var r && !r.StartsWith("..")) path = r; } catch (ArgumentException) { }
            return (Regex.IsMatch(tool, "edit|create|write|replace|insert|patch", RegexOptions.IgnoreCase) ? "Writes " : "Reads ") + path.Replace('\\', '/');
        }
        return Get("query", "pattern", "includePattern") is { } q ? "Searches " + q : tool == "" ? "Works" : "Uses " + tool;
    }

    /// <summary>The hook of the project has run at least once on this ticket. Otherwise the IDE ignores it, and asks before every command.</summary>
    public static bool Hooked(string folder) => File.Exists(Path.Combine(folder, "hook.seen"));
    public static void Seen(string folder)
    {
        try { if (Directory.Exists(folder) && !Hooked(folder)) File.WriteAllText(Path.Combine(folder, "hook.seen"), ""); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>How many lines of one kind since the last line that starts with `mark`.</summary>
    public static int Count(string folder, string start, Regex kind, string mark)
    {
        try { return File.ReadLines(Path.Combine(folder, FileName)).Select(l => l[(l.IndexOf('|') + 1)..]).Aggregate(0, (n, t) => t.StartsWith(mark) ? 0 : t.StartsWith(start) && kind.IsMatch(t[start.Length..]) ? n + 1 : n); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return 0; }
    }

    /// <summary>The latest first. since: the start of the ticket, so that older files do not count.</summary>
    public static async Task<List<Act>> Latest(string folder, string repo, DateTimeOffset since, int most = 6)
    {
        List<Act> all = [];
        var file = Path.Combine(folder, FileName);
        if (File.Exists(file))
        {
            try
            {
                using var reader = new StreamReader(new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
                if (reader.BaseStream.Length > 8000) { reader.BaseStream.Seek(-8000, SeekOrigin.End); await reader.ReadLineAsync(); }
                while (await reader.ReadLineAsync() is { } line)
                    if (line.Split('|', 2) is [var at, var text] && DateTimeOffset.TryParse(at, out var when)) all.Add(new(when, text));
            }
            catch (IOException) { }
        }
        // Without a hook, or when a tool writes several files: Git knows what changed, whatever changed it.
        var changed = await Shell.Git(repo, "-c", "core.quotePath=false", "ls-files", "--modified", "--others", "--exclude-standard");
        if (changed.Ok)
            foreach (var f in changed.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Take(500))
                if (File.Exists(Path.Combine(repo, f)) && new DateTimeOffset(File.GetLastWriteTimeUtc(Path.Combine(repo, f))) is var at && at > since && !all.Any(a => a.Text == "Writes " + f && at - a.At < TimeSpan.FromSeconds(20)))
                    all.Add(new(at.ToLocalTime(), "Wrote " + f));
        return [.. all.OrderByDescending(a => a.At).Take(most)];
    }
}
