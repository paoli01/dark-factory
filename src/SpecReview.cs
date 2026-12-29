using System.Text.RegularExpressions;
using System.Security.Cryptography;
using System.Text;

namespace ForwardFactory;

/// <summary>A file of the spec. Hash: what the user had in front of them, so as not to overwrite a newer version.</summary>
public record SpecFile(string Path, string Text, string Hash, bool Editable);
public record SpecEdit(string Path, string Text, string Hash);

/// <summary>
/// The spec as the interface shows and corrects it. The Markdown stays the only source: the page displays it as cards
/// and rewrites the same files, so the chat and the page always work on the same version.
/// </summary>
public static class SpecReview
{
    static string Folder(Store store, FactoryRun run) => Path.Combine(store.Worktree(run), "openspec", "changes", run.Id);

    static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..16];

    public static string? Print(Pipeline pipeline, FactoryRun run) => pipeline.SpecFolder(run) is { } dir
        ? Hash(string.Join('\n', Pipeline.SpecFiles(dir).Order(StringComparer.Ordinal).Select(f => f + "\n" + File.ReadAllText(f)))) : null;

    static bool Editable(FactoryRun run, string path) => run.Status == RunStatus.AwaitingSpec && path.StartsWith("specs/");

    public static async Task<List<SpecFile>> Read(Store store, Pipeline pipeline, FactoryRun run)
    {
        var dir = pipeline.SpecFolder(run);
        if (dir is null) return [];
        var files = new List<SpecFile>();
        foreach (var f in Pipeline.SpecFiles(dir))
        {
            var path = Path.GetRelativePath(dir, f).Replace('\\', '/');
            var text = await File.ReadAllTextAsync(f);
            files.Add(new(path, text, Hash(text), Editable(run, path)));
        }
        return files;
    }

    /// <summary>
    /// The user decides on every addition of the agent, one by one: approving in bulk what nobody asked for is what this avoids.
    /// The refused ones leave the spec right here, without another round with the agent.
    /// </summary>
    public static async Task Decide(Store store, Pipeline pipeline, FactoryRun run, Approval a)
    {
        if (a.Accepted?.Intersect(a.Refused ?? []).Any() == true) throw new FactoryException("The same addition is both accepted and refused. Choose one.");
        var added = Provenance.Added(pipeline.SpecFolder(run));
        var refused = added.Where(x => a.Refused?.Contains(Provenance.Key(x.Scenario)) == true).Select(x => x.Scenario).ToList();
        var accepted = added.Where(x => a.Accepted?.Contains(Provenance.Key(x.Scenario)) == true).Select(x => x.Scenario).Except(refused).ToList();
        var left = added.Select(x => x.Scenario).Except(refused).Except(accepted).ToList();
        if (left.Count > 0) throw new FactoryException($"There are still {left.Count} agent addition(s) to decide: {string.Join(", ", left.Select(s => $"'{s.Name}'"))}. Accept or refuse each one.");
        if (refused.Count > 0) await Remove(store, pipeline, run, refused);
        run.AcceptedAdditions = [.. accepted.Select(Provenance.Key)];
        run.RefusedAdditions.AddRange(refused.Select(s => $"{s.Requirement}: {s.Name}"));
        store.Save(run);
    }

    static async Task Remove(Store store, Pipeline pipeline, FactoryRun run, List<SpecScenario> refused)
    {
        var dir = pipeline.SpecFolder(run)!;
        // A modified requirement repeats its existing examples: taking one out would drop a behaviour that is in force.
        var inForce = Trace.Scenarios(Path.Combine(store.Worktree(run), "openspec")).Select(Provenance.Key).ToHashSet();
        if (refused.FirstOrDefault(s => inForce.Contains(Provenance.Key(s))) is { } old) throw new FactoryException($"'{old.Name}' already exists in the software: it cannot be refused here. Write what you want in the comments.");
        var keys = refused.Select(Provenance.Key).ToHashSet();
        var before = Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).ToDictionary(f => f, File.ReadAllText);
        try
        {
            foreach (var f in Pipeline.SpecFiles(Path.Combine(dir, "specs")).ToList())
            {
                var text = Without(before[f], keys);
                if (!Regex.IsMatch(text, @"^###\s+Requirement:|^## (REMOVED|RENAMED)", RegexOptions.Multiline | RegexOptions.IgnoreCase)) File.Delete(f);
                else if (text != before[f]) await File.WriteAllTextAsync(f, text);
            }
            if (Trace.Scenarios(dir).Count == 0) throw new FactoryException("Nothing would be left to build: every example is refused. Write what you want in the comments instead.");
            Provenance.Remove(dir, keys);
            TestPlan.Remove(dir, keys);
            // Read by whoever codes and whoever reviews, and committed with the spec.
            await File.AppendAllTextAsync(Path.Combine(dir, "tasks.md"), "\n\n## Refused by the user\n\nThe user refused these examples when approving the spec. Do not build or test them, whatever the tasks above or the other files say, and skip the tasks that only serve them:\n\n"
                + string.Join('\n', refused.Select(s => $"* {s.Requirement}: {s.Name}")) + "\n");
            var v = await Shell.Exec(Shell.OpenSpec() ?? throw new FactoryException("OpenSpec is not installed."), ["validate", run.Id, "--type", "change", "--strict", "--no-interactive"], store.Worktree(run), null, default);
            if (!v.Ok) throw new FactoryException($"The spec does not hold without what you refused, so nothing was approved. Ask for the removal in the comments: the agent rewrites the spec.\n{Agent.Tail(v.Output, 1200)}");
            run.SpecShown = Print(pipeline, run);
        }
        catch
        {
            foreach (var (f, text) in before) await File.WriteAllTextAsync(f, text);
            throw;
        }
    }

    /// <summary>The spec without these examples. A new requirement that has none left goes with them.</summary>
    static string Without(string text, HashSet<string> keys)
    {
        List<string> kept = [], block = [];
        string req = "", section = ""; var (skip, fence, had, lost) = (false, false, false, false);
        void Close()
        {
            if (!lost || had) kept.AddRange(block);
            else if (!section.Contains("ADDED", StringComparison.OrdinalIgnoreCase)) throw new FactoryException($"'{req}' already exists and would have no example left. Write what you want in the comments.");
            block = []; (skip, had, lost) = (false, false, false);
        }
        foreach (var line in text.Split('\n'))
        {
            if (line.TrimStart().StartsWith("```")) fence = !fence;
            else if (!fence && Regex.Match(line, @"^####\s+Scenario:\s*(.+)$", RegexOptions.IgnoreCase) is { Success: true } s)
            {
                skip = keys.Contains(Provenance.Key(new(req, "", s.Groups[1].Value.Trim(), [])));
                if (skip) lost = true; else had = true;
            }
            else if (!fence && Regex.IsMatch(line, @"^#{1,3}\s"))
            {
                Close();
                req = Regex.Match(line, @"^###\s+Requirement:\s*(.+)$", RegexOptions.IgnoreCase) is { Success: true } r ? r.Groups[1].Value.Trim() : "";
                if (Regex.IsMatch(line, @"^##\s")) section = line;
            }
            if (!skip) block.Add(line);
        }
        Close();
        return Regex.Replace(string.Join('\n', kept), @"^## ADDED Requirements\s*(?=^## |\z)", "", RegexOptions.Multiline | RegexOptions.IgnoreCase);
    }

    /// <summary>Writes the correction, has OpenSpec judge it, and puts the old text back if it breaks the spec.</summary>
    public static async Task Save(Store store, FactoryRun run, SpecEdit edit)
    {
        if (run.Status != RunStatus.AwaitingSpec) throw new FactoryException("This spec can no longer be edited: it is approved, or the agent is rewriting it.");
        var dir = Folder(store, run);
        // The path comes from the browser: only a file that the page listed.
        var file = Directory.Exists(dir) ? Pipeline.SpecFiles(dir).FirstOrDefault(f => Path.GetRelativePath(dir, f).Replace('\\', '/') == edit.Path) : null;
        if (file is null || !Editable(run, edit.Path)) throw new FactoryException("This file cannot be edited here.");
        var before = await File.ReadAllTextAsync(file);
        if (Hash(before) != edit.Hash) throw new FactoryException("The spec changed in the meantime, probably from the chat. Reload the page, then make your correction again.");
        var scenarios = Trace.Scenarios(dir);
        await File.WriteAllTextAsync(file, edit.Text);
        var v = await Shell.Exec(Shell.OpenSpec() ?? throw new FactoryException("OpenSpec is not installed."),
            ["validate", run.Id, "--type", "change", "--strict", "--no-interactive"], store.Worktree(run), null, default);
        if (v.Ok)
        {
            Provenance.MarkEdited(run, dir, scenarios);
            TestPlan.Rename(dir, scenarios);
            run.SpecShown = Print(new Pipeline(store, null!, null!), run);
            store.Save(run);
            return;
        }
        await File.WriteAllTextAsync(file, before);
        throw new FactoryException($"OpenSpec rejects this correction, the old text is back.{(v.Output.Contains("SHALL or MUST") ? " The rule must keep the word SHALL or MUST." : "")}\n{Agent.Tail(v.Output, 1200)}");
    }
}
