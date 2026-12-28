using System.Security.Cryptography;
using System.Text;

namespace DarkFactory;

/// <summary>Un fichier de la spec. Hash : ce que l'utilisateur avait sous les yeux, pour ne pas écraser une version plus récente.</summary>
public record SpecFile(string Path, string Text, string Hash, bool Editable);
public record SpecEdit(string Path, string Text, string Hash);

/// <summary>
/// La spec telle que l'interface la montre et la corrige. Le Markdown reste la seule source : la page l'affiche en cartes
/// et réécrit les mêmes fichiers, donc le chat et la page travaillent toujours sur la même version.
/// </summary>
public static class SpecReview
{
    static string Folder(Store store, FactoryRun run) => Path.Combine(store.Worktree(run), "openspec", "changes", run.Id);

    static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..16];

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

    /// <summary>Écrit la correction, la fait juger par OpenSpec, et remet l'ancien texte si elle casse la spec.</summary>
    /// <summary>Chaque ajout de l'agent doit avoir été accepté : valider en bloc ce que personne n'a demandé, c'est ce qu'on veut éviter.</summary>
    public static void Accept(Store store, Pipeline pipeline, FactoryRun run, List<string>? accepted)
    {
        var added = Provenance.Added(pipeline.SpecFolder(run));
        var left = added.Where(a => accepted?.Contains(Provenance.Key(a.Scenario)) != true).ToList();
        if (left.Count > 0) throw new FactoryException($"Il reste {left.Count} ajout(s) de l'agent à accepter : {string.Join(", ", left.Select(a => $"« {a.Scenario.Name} »"))}. Coche-les, ou demande leur retrait dans les remarques.");
        run.AcceptedAdditions = [.. added.Select(a => Provenance.Key(a.Scenario))];
        store.Save(run);
    }

    public static async Task Save(Store store, FactoryRun run, SpecEdit edit)
    {
        if (run.Status != RunStatus.AwaitingSpec) throw new FactoryException("Cette spec n'est plus modifiable : elle est validée, ou l'agent la réécrit.");
        var dir = Folder(store, run);
        // Le chemin vient du navigateur : seulement un fichier que la page a listé.
        var file = Directory.Exists(dir) ? Pipeline.SpecFiles(dir).FirstOrDefault(f => Path.GetRelativePath(dir, f).Replace('\\', '/') == edit.Path) : null;
        if (file is null || !Editable(run, edit.Path)) throw new FactoryException("Ce fichier ne se modifie pas ici.");
        var before = await File.ReadAllTextAsync(file);
        if (Hash(before) != edit.Hash) throw new FactoryException("La spec a changé entre-temps, sans doute depuis le chat. Recharge la page, puis refais ta correction.");
        var scenarios = Trace.Scenarios(dir);
        await File.WriteAllTextAsync(file, edit.Text);
        var v = await Shell.Exec(Shell.OpenSpec() ?? throw new FactoryException("OpenSpec n'est pas installé."),
            ["validate", run.Id, "--type", "change", "--strict", "--no-interactive"], store.Worktree(run), null, default);
        if (v.Ok)
        {
            Provenance.MarkEdited(run, dir, scenarios);
            TestPlan.Rename(dir, scenarios);
            store.Save(run);
            return;
        }
        await File.WriteAllTextAsync(file, before);
        throw new FactoryException($"OpenSpec refuse cette correction, l'ancien texte est remis.{(v.Output.Contains("SHALL or MUST") ? " La règle doit garder le mot SHALL ou MUST." : "")}\n{Agent.Tail(v.Output, 1200)}");
    }
}
