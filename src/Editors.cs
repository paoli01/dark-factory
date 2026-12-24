using System.Diagnostics;

namespace DarkFactory;

public record Editor(string Id, string Label, string Path, string Note = "");
public record OpenRequest(string Editor, string Repo);

/// <summary>Les IDE présents sur le poste, proposés une fois le repo prêt.</summary>
public static class Editors
{
    const string Folder = "folder";

    public static async Task<List<Editor>> Find()
    {
        List<Editor> found = [];
        void Add(string id, string label, string? path, string note = "") { if (path is not null) found.Add(new(id, label, path, note)); }

        Add("vscode", "VS Code", Exe(@"Microsoft VS Code\Code.exe", "code"));
        Add("vscode-insiders", "VS Code Insiders", Exe(@"Microsoft VS Code Insiders\Code - Insiders.exe", "code-insiders"));
        Add("vs", "Visual Studio 2026", await VisualStudio(), "agents pris en charge, garde-fous automatiques non garantis");
        Add("rider", "Rider", Rider(), "agents et garde-fous non vérifiés");
        // Pour tout autre IDE : le dossier, à ouvrir soi-même.
        if (OperatingSystem.IsWindows()) Add(Folder, "Un autre IDE", "explorer.exe", "ouvre le dossier dans l'Explorateur");
        return found;
    }

    public static async Task Open(string id, string repo)
    {
        var editor = (await Find()).FirstOrDefault(e => e.Id == id) ?? throw new FactoryException("Cet IDE est introuvable sur ce poste.");
        // Visual Studio et Rider travaillent sur une solution quand il y en a une.
        var target = id is "vs" or "rider"
            ? Directory.EnumerateFiles(repo).FirstOrDefault(f => Path.GetExtension(f).ToLowerInvariant() is ".slnx" or ".sln") ?? repo
            : repo;
        // UseShellExecute : l'IDE vit sa vie, il ne dépend pas de l'usine.
        var psi = new ProcessStartInfo { FileName = editor.Path, UseShellExecute = true, WorkingDirectory = repo };
        psi.ArgumentList.Add(target);
        try { Process.Start(psi); }
        catch (System.ComponentModel.Win32Exception ex) { throw new FactoryException($"{editor.Label} ne s'est pas ouvert : {ex.Message}"); }
    }

    static string Special(Environment.SpecialFolder f) => Environment.GetFolderPath(f);

    static string? Exe(string windowsPath, string command)
    {
        if (OperatingSystem.IsWindows())
        {
            string[] roots = [Path.Combine(Special(Environment.SpecialFolder.LocalApplicationData), "Programs"), Special(Environment.SpecialFolder.ProgramFiles)];
            if (roots.Select(r => Path.Combine(r, windowsPath)).FirstOrDefault(File.Exists) is { } exe) return exe;
        }
        // Installation ailleurs : la commande posée dans le PATH.
        var name = OperatingSystem.IsWindows() ? command + ".cmd" : command;
        return (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(d => Path.Combine(d, name)).FirstOrDefault(File.Exists);
    }

    /// <summary>18 = Visual Studio 2026. Les versions d'avant ne lisent pas les agents du repo.</summary>
    static async Task<string?> VisualStudio()
    {
        var vswhere = Path.Combine(Special(Environment.SpecialFolder.ProgramFilesX86), "Microsoft Visual Studio", "Installer", "vswhere.exe");
        if (!OperatingSystem.IsWindows() || !File.Exists(vswhere)) return null;
        var r = await Shell.Exec(new(vswhere, []), ["-latest", "-prerelease", "-version", "[18.0,", "-property", "productPath"], Path.GetTempPath(), null, default);
        return r.Output.Split('\n').Select(l => l.Trim()).FirstOrDefault(File.Exists);
    }

    static string? Rider()
    {
        if (!OperatingSystem.IsWindows()) return Exe("", "rider");
        var toolbox = Path.Combine(Special(Environment.SpecialFolder.LocalApplicationData), "Programs");
        var classic = Path.Combine(Special(Environment.SpecialFolder.ProgramFiles), "JetBrains");
        return new[] { toolbox, classic }.Where(Directory.Exists)
            .SelectMany(d => Directory.EnumerateDirectories(d, "*Rider*")).OrderDescending()
            .Select(d => Path.Combine(d, "bin", "rider64.exe")).FirstOrDefault(File.Exists);
    }
}
