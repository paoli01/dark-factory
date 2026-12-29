using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace ForwardFactory;

public record ExecResult(int Code, string Output)
{
    public bool Ok => Code == 0;
}

/// <summary>A resolved executable, with its leading arguments (e.g. node + script).</summary>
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

    /// <summary>Command written by the user in factory.json: goes through the system shell.</summary>
    public static Task<ExecResult> Command(string command, string cwd, Action<string>? log, CancellationToken ct, string? stdin = null,
        IReadOnlyDictionary<string, string>? env = null)
    {
        var psi = new ProcessStartInfo { WorkingDirectory = cwd };
        foreach (var (k, v) in env ?? new Dictionary<string, string>()) psi.Environment[k] = v;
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
        // Without this, MSBuild nodes survive and keep worktree DLLs locked on Windows.
        psi.Environment["MSBUILDDISABLENODEREUSE"] = "1";

        var sb = new StringBuilder();
        using var p = new Process { StartInfo = psi };
        void OnLine(object _, DataReceivedEventArgs e)
        {
            if (e.Data is null) return;
            // Not AppendLine: on Windows it leaves a \r at the end of every file name that git lists.
            lock (sb) sb.Append(e.Data).Append('\n');
            log?.Invoke(e.Data);
        }
        p.OutputDataReceived += OnLine;
        p.ErrorDataReceived += OnLine;
        try { p.Start(); }
        catch (System.ComponentModel.Win32Exception ex) { return new(127, $"{psi.FileName}: {ex.Message}"); }
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();
        try
        {
            if (stdin is not null) await p.StandardInput.WriteAsync(stdin);
            p.StandardInput.Close();
        }
        catch (IOException) { /* the process ended without reading its input */ }

        try { await p.WaitForExitAsync(ct); }
        catch (OperationCanceledException)
        {
            try { p.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            throw;
        }
        lock (sb) return new(p.ExitCode, sb.ToString());
    }

    /// <summary>
    /// Finds a CLI installed through npm or winget. npm's .cmd shims are bypassed (node + script):
    /// passing arbitrary arguments to a .cmd breaks quoting on Windows.
    /// </summary>
    public static Tool? FindNpmTool(string name, string package)
    {
        var dirs = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
        foreach (var dir in dirs)
        {
            // VS Code puts a fake "copilot" there that only offers to install the real one.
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
            // Claude Code publishes a native binary, the others a node script.
            return target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? new(target, []) : new("node", [target]);
        }
        return null;
    }



    public static Tool? OpenSpec() => FindNpmTool("openspec", "@fission-ai/openspec");
}

public class FactoryException(string message) : Exception(message);
