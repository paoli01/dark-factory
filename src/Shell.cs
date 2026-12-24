using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace DarkFactory;

public record ExecResult(int Code, string Output)
{
    public bool Ok => Code == 0;
}

/// <summary>Un exécutable résolu, avec ses arguments de tête (ex. node + script).</summary>
public record Tool(string File, string[] Head);

public static class Shell
{
    static readonly bool Win = OperatingSystem.IsWindows();

    public static Task<ExecResult> Git(string cwd, params string[] args) =>
        Exec(new Tool("git", []), args, cwd, null, CancellationToken.None);

    public static async Task<string> GitOk(string cwd, params string[] args)
    {
        var r = await Git(cwd, args);
        return r.Ok ? r.Output.Trim() : throw new FactoryException($"git {string.Join(' ', args)} : {r.Output.Trim()}");
    }

    /// <summary>Commande écrite par l'utilisateur dans factory.json : passe par le shell du système.</summary>
    public static Task<ExecResult> Command(string command, string cwd, Action<string>? log, CancellationToken ct, string? stdin = null)
    {
        var psi = new ProcessStartInfo { WorkingDirectory = cwd };
        if (Win) { psi.FileName = "cmd.exe"; psi.Arguments = $"/d /s /c \"{command}\""; }
        else { psi.FileName = "/bin/sh"; psi.ArgumentList.Add("-c"); psi.ArgumentList.Add(command); }
        return Run(psi, log, ct, stdin);
    }

    public static Task<ExecResult> Exec(Tool tool, IEnumerable<string> args, string cwd, Action<string>? log, CancellationToken ct,
        IReadOnlyDictionary<string, string>? env = null, string? stdin = null)
    {
        var psi = new ProcessStartInfo { FileName = tool.File, WorkingDirectory = cwd };
        foreach (var a in tool.Head.Concat(args)) psi.ArgumentList.Add(a);
        foreach (var (k, v) in env ?? new Dictionary<string, string>()) psi.Environment[k] = v;
        return Run(psi, log, ct, stdin);
    }

    static async Task<ExecResult> Run(ProcessStartInfo psi, Action<string>? log, CancellationToken ct, string? stdin)
    {
        psi.RedirectStandardOutput = psi.RedirectStandardError = psi.RedirectStandardInput = true;
        psi.StandardOutputEncoding = psi.StandardErrorEncoding = Encoding.UTF8;
        psi.StandardInputEncoding = new UTF8Encoding(false);
        psi.UseShellExecute = false;
        psi.CreateNoWindow = true;
        psi.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        psi.Environment["DOTNET_NOLOGO"] = "1";
        psi.Environment["OPENSPEC_TELEMETRY"] = "0";
        // Sans cela, des nœuds MSBuild survivent et gardent des DLL du worktree verrouillées sous Windows.
        psi.Environment["MSBUILDDISABLENODEREUSE"] = "1";

        var sb = new StringBuilder();
        using var p = new Process { StartInfo = psi };
        void OnLine(object _, DataReceivedEventArgs e)
        {
            if (e.Data is null) return;
            lock (sb) sb.AppendLine(e.Data);
            log?.Invoke(e.Data);
        }
        p.OutputDataReceived += OnLine;
        p.ErrorDataReceived += OnLine;
        try { p.Start(); }
        catch (System.ComponentModel.Win32Exception ex) { return new(127, $"{psi.FileName} : {ex.Message}"); }
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();
        try
        {
            if (stdin is not null) await p.StandardInput.WriteAsync(stdin);
            p.StandardInput.Close();
        }
        catch (IOException) { /* le process s'est terminé sans lire son entrée */ }

        try { await p.WaitForExitAsync(ct); }
        catch (OperationCanceledException)
        {
            try { p.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            throw;
        }
        lock (sb) return new(p.ExitCode, sb.ToString());
    }

    /// <summary>
    /// Trouve un CLI installé via npm ou winget. Les shims .cmd de npm sont contournés (node + script) :
    /// passer des arguments arbitraires à un .cmd casse le quoting sous Windows.
    /// </summary>
    public static Tool? FindNpmTool(string name, string package)
    {
        var dirs = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
        foreach (var dir in dirs)
        {
            // VS Code y pose un faux « copilot » qui propose seulement d'installer le vrai.
            if (dir.Contains("globalStorage", StringComparison.OrdinalIgnoreCase)) continue;
            if (!Win)
            {
                if (File.Exists(Path.Combine(dir, name))) return new(Path.Combine(dir, name), []);
                continue;
            }
            if (File.Exists(Path.Combine(dir, name + ".exe"))) return new(Path.Combine(dir, name + ".exe"), []);
            if (!File.Exists(Path.Combine(dir, name + ".cmd"))) continue;
            var root = Path.Combine([dir, "node_modules", .. package.Split('/')]);
            var manifest = Path.Combine(root, "package.json");
            if (!File.Exists(manifest)) continue;
            using var doc = JsonDocument.Parse(File.ReadAllText(manifest));
            var bin = doc.RootElement.GetProperty("bin");
            var script = bin.ValueKind == JsonValueKind.String ? bin.GetString() : bin.GetProperty(name).GetString();
            var target = Path.GetFullPath(Path.Combine(root, script!));
            // Claude Code publie un binaire natif, les autres un script node.
            return target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? new(target, []) : new("node", [target]);
        }
        return null;
    }

    /// <summary>Mode simulation : DARK_FACTORY_AGENT pointe vers un script node qui imite Copilot CLI.</summary>
    public static Tool? FakeAgent() => Simulated ? new("node", [Environment.GetEnvironmentVariable("DARK_FACTORY_AGENT")!]) : null;

    public static bool Simulated => !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DARK_FACTORY_AGENT"));

    public static Tool? OpenSpec() => FindNpmTool("openspec", "@fission-ai/openspec");
}

public class FactoryException(string message) : Exception(message);
