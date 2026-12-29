using System.Security.Cryptography;
using System.Text;

namespace DarkFactory;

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

    /// <summary>Writes the correction, has OpenSpec judge it, and puts the old text back if it breaks the spec.</summary>
    /// <summary>Every agent addition must have been accepted: approving in bulk what nobody asked for is what this avoids.</summary>
    public static void Accept(Store store, Pipeline pipeline, FactoryRun run, List<string>? accepted)
    {
        var added = Provenance.Added(pipeline.SpecFolder(run));
        var left = added.Where(a => accepted?.Contains(Provenance.Key(a.Scenario)) != true).ToList();
        if (left.Count > 0) throw new FactoryException($"There are still {left.Count} agent addition(s) to accept: {string.Join(", ", left.Select(a => $"'{a.Scenario.Name}'"))}. Tick them, or ask for their removal in the comments.");
        run.AcceptedAdditions = [.. added.Select(a => Provenance.Key(a.Scenario))];
        store.Save(run);
    }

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
