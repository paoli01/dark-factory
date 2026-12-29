using System.Diagnostics;

namespace ForwardFactory;

/// <summary>Chat: the command that can send a first message to the chat ("code chat").</summary>
public record Editor(string Id, string Label, string Path, string Note = "", string? Chat = null);
/// <summary>Watch: the user must follow the IDE, which then comes to the front. Otherwise the page stays there.</summary>
public record OpenRequest(string Editor, string Repo, string? Prompt = null, bool Watch = false);

/// <summary>The IDEs found on this machine, offered once the repo is ready.</summary>
public static class Editors
{
    const string Folder = "folder";
    static string ChosenFile => Path.Combine(Store.DefaultHome, "editor.txt");

    /// <summary>The IDE used last: asked once on this machine. Not kept in the browser, which a company may clear every day.</summary>
    public static string? Chosen
    {
        get => File.Exists(ChosenFile) ? File.ReadAllText(ChosenFile).Trim() : null;
        set { if (value != Folder) File.WriteAllText(ChosenFile, value); }
    }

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
        Add("vs", "Visual Studio 2026", await VisualStudio(), "agents supported, automatic guardrails not guaranteed");
        Add("rider", "Rider", Rider(), "agents and guardrails not verified");
        // For any other IDE: the folder, to open yourself.
        if (OperatingSystem.IsWindows()) Add(Folder, "Another IDE", "explorer.exe", "opens the folder in Explorer");
        return found;
    }

    /// <summary>true: the first message went to the chat. false: the IDE is open, the message still has to be pasted.</summary>
    public static async Task<bool> Open(string id, string repo, string? prompt, bool watch = false)
    {
        var editor = (await Find()).FirstOrDefault(e => e.Id == id) ?? throw new FactoryException("This IDE was not found on this machine.");
        if (prompt is not null && editor.Chat is not null)
        {
            // The message goes through code.cmd, so cmd.exe: nothing that has a meaning there.
            if (prompt.IndexOfAny(['"', '%', '&', '|', '<', '>', '^', '!', '\r', '\n']) >= 0) throw new FactoryException("Message rejected.");
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            if (!watch) Focus.Keep();
            try
            {
                // --mode alone is not enough: in a new window, VS Code sends before it has loaded the agents of the repo,
                // and the message goes to the default agent. The prompt file imposes its own agent when the message is sent.
                if (File.Exists(Path.Combine(repo, ".github", "prompts", "forward-factory.prompt.md"))) prompt = "/forward-factory " + prompt;
                var sent = await Shell.Exec(new(editor.Chat, []), ["chat", "--mode", "Forward Factory", prompt], repo, null, stop.Token);
                if (sent.Ok) return true;
            }
            catch (OperationCanceledException) { return true; } // the command sometimes stays attached to the window it opened
        }
        // Visual Studio and Rider work on a solution when there is one.
        var target = id is "vs" or "rider"
            ? Directory.EnumerateFiles(repo).FirstOrDefault(f => Path.GetExtension(f).ToLowerInvariant() is ".slnx" or ".sln") ?? repo
            : repo;
        // UseShellExecute: the IDE lives its own life, it does not depend on the factory.
        var psi = new ProcessStartInfo { FileName = editor.Path, UseShellExecute = true, WorkingDirectory = repo };
        psi.ArgumentList.Add(target);
        try { Process.Start(psi); return false; }
        catch (System.ComponentModel.Win32Exception ex) { throw new FactoryException($"{editor.Label} did not open: {ex.Message}"); }
    }

    static string Special(Environment.SpecialFolder f) => Environment.GetFolderPath(f);

    static string? Exe(string windowsPath, string command)
    {
        if (OperatingSystem.IsWindows())
        {
            string[] roots = [Path.Combine(Special(Environment.SpecialFolder.LocalApplicationData), "Programs"), Special(Environment.SpecialFolder.ProgramFiles)];
            if (roots.Select(r => Path.Combine(r, windowsPath)).FirstOrDefault(File.Exists) is { } exe) return exe;
        }
        // Installed elsewhere: the command placed in the PATH.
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

    /// <summary>18 = Visual Studio 2026. Earlier versions do not read the agents of the repo.</summary>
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
