using System.Diagnostics;

namespace DarkFactory;

/// <summary>Chat : la commande qui sait envoyer un premier message au chat (« code chat »).</summary>
public record Editor(string Id, string Label, string Path, string Note = "", string? Chat = null);
public record OpenRequest(string Editor, string Repo, string? Prompt = null);

/// <summary>Les IDE présents sur le poste, proposés une fois le repo prêt.</summary>
public static class Editors
{
    const string Folder = "folder";

    public static async Task<List<Editor>> Find()
    {
        List<Editor> found = [];
        void Add(string id, string label, string? path, string note = "", string? chat = null) { if (path is not null) found.Add(new(id, label, path, note, chat)); }
        void Code(string id, string label, string folder, string exe, string command)
        {
            if (Exe(Path.Combine(folder, exe), command) is { } path) Add(id, label, path, "", ChatCommand(path, command));
        }

        Code("vscode", "VS Code", "Microsoft VS Code", "Code.exe", "code");
        Code("vscode-insiders", "VS Code Insiders", "Microsoft VS Code Insiders", "Code - Insiders.exe", "code-insiders");
        Add("vs", "Visual Studio 2026", await VisualStudio(), "agents pris en charge, garde-fous automatiques non garantis");
        Add("rider", "Rider", Rider(), "agents et garde-fous non vérifiés");
        // Pour tout autre IDE : le dossier, à ouvrir soi-même.
        if (OperatingSystem.IsWindows()) Add(Folder, "Un autre IDE", "explorer.exe", "ouvre le dossier dans l'Explorateur");
        return found;
    }

    /// <summary>true : le premier message est parti dans le chat. false : l'IDE est ouvert, le message reste à coller.</summary>
    public static async Task<bool> Open(string id, string repo, string? prompt)
    {
        var editor = (await Find()).FirstOrDefault(e => e.Id == id) ?? throw new FactoryException("Cet IDE est introuvable sur ce poste.");
        if (prompt is not null && editor.Chat is not null)
        {
            // Le message traverse code.cmd, donc cmd.exe : rien qui y ait un sens.
            if (prompt.IndexOfAny(['"', '%', '&', '|', '<', '>', '^', '!', '\r', '\n']) >= 0) throw new FactoryException("Message refusé.");
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            try
            {
                // --mode seul ne suffit pas : dans une fenêtre neuve, VS Code envoie avant d'avoir chargé les agents du repo,
                // et le message part à l'agent par défaut. Le fichier de prompt, lui, impose le sien au moment de l'envoi.
                if (File.Exists(Path.Combine(repo, ".github", "prompts", "dark-factory.prompt.md"))) prompt = "/dark-factory " + prompt;
                var sent = await Shell.Exec(new(editor.Chat, []), ["chat", "--mode", "Dark Factory", prompt], repo, null, stop.Token);
                if (sent.Ok) return true;
            }
            catch (OperationCanceledException) { return true; } // la commande reste parfois attachée à la fenêtre qu'elle a ouverte
        }
        // Visual Studio et Rider travaillent sur une solution quand il y en a une.
        var target = id is "vs" or "rider"
            ? Directory.EnumerateFiles(repo).FirstOrDefault(f => Path.GetExtension(f).ToLowerInvariant() is ".slnx" or ".sln") ?? repo
            : repo;
        // UseShellExecute : l'IDE vit sa vie, il ne dépend pas de l'usine.
        var psi = new ProcessStartInfo { FileName = editor.Path, UseShellExecute = true, WorkingDirectory = repo };
        psi.ArgumentList.Add(target);
        try { Process.Start(psi); return false; }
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

    static string? ChatCommand(string path, string command)
    {
        if (!path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return path;
        var cmd = Path.Combine(Path.GetDirectoryName(path)!, "bin", command + ".cmd");
        return File.Exists(cmd) ? cmd : null;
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
