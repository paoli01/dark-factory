using System.Text.Json;
using System.Text.RegularExpressions;

namespace ForwardFactory;

/// <summary>InTicket: in a file that the ticket touched. The others are earlier debt, shown without blocking.</summary>
public record Finding(string Tool, string Rule, string File, int Line, string Message, bool InTicket);
public record SecurityTool(string Name, string State);
public record SecurityReport(List<SecurityTool> Tools, List<Finding> Findings);

/// <summary>
/// The security audit, in the loop on the same footing as a test. It runs on this machine, with what is there:
/// SonarQube stays in CI/CD, the goal is to discover nothing new there. A missing tool is reported, never passed off as green.
/// </summary>
public static class Security
{
    /// <summary>A file with a secret in it is not given to the agent as context.</summary>
    public static bool HasSecret(string text) => Secrets.Any(s => s.Pattern.IsMatch(text));

    static readonly (string Rule, string What, Regex Pattern)[] Secrets =
    [
        ("private-key", "private key", new(@"-----BEGIN (RSA |EC |OPENSSH |DSA |PGP )?PRIVATE KEY")),
        ("aws-key", "AWS key", new(@"\b(AKIA|ASIA)[0-9A-Z]{16}\b")),
        ("github-token", "GitHub token", new(@"\b(gh[pousr]_[A-Za-z0-9]{36,}|github_pat_[A-Za-z0-9_]{50,})")),
        ("llm-key", "model API key", new(@"\b(sk-(ant-|proj-)?[A-Za-z0-9_\-]{32,}|AIza[0-9A-Za-z_\-]{35})")),
        ("azure-key", "Azure storage key", new(@"AccountKey=[A-Za-z0-9+/]{60,}={0,2}")),
        ("password", "password in clear text", new(@"(?i)\b(password|passwd|pwd|secret|api_?key|client_?secret)\b[""']?\s*[:=]\s*[""'](?![<{$%])[^""'\s]{8,}[""']")),
    ];

    /// <summary>Roslyn security rules, and Sonar's if the project references SonarAnalyzer.CSharp.</summary>
    static readonly Regex Roslyn = new(@"^\s*(?<file>[^(\r\n]+)\((?<line>\d+),\d+\): (warning|error) (?<rule>CA2100|CA2119|CA2153|CA23\d\d|CA3\d{3}|CA5\d{3}|S\d{3,5}): (?<msg>.+?)(?: \(https?://\S+\))?(?: \[[^\]]+\])?\s*$", RegexOptions.Multiline);

    public static async Task<SecurityReport> Audit(string repo, FactoryConfig cfg, string[] changed, Action<string>? log, CancellationToken ct)
    {
        List<SecurityTool> tools = [];
        List<Finding> found = [];
        var mine = changed.ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var f in changed)
        {
            var full = Path.Combine(repo, f);
            if (!File.Exists(full) || new FileInfo(full).Length > 1_000_000) continue;
            var n = 0;
            foreach (var line in File.ReadLines(full))
            {
                n++;
                foreach (var (rule, what, pattern) in Secrets)
                    if (pattern.IsMatch(line)) found.Add(new("Secrets", rule, f, n, $"{what} in the code", true));
            }
        }
        tools.Add(new("Secrets in the files of the ticket", "done"));

        var tracked = (await Shell.GitOk(repo, "-c", "core.quotePath=false", "ls-files", "--cached", "--others", "--exclude-standard")).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        string? Nearest(params string[] ends) => tracked.Where(f => ends.Any(e => f.EndsWith(e, StringComparison.OrdinalIgnoreCase))).OrderBy(f => f.Count(c => c == '/')).ThenBy(f => f).FirstOrDefault();
        // The answer of the package source changes with the dependencies or with the day, not with the code.
        var declared = tracked.Where(f => Regex.IsMatch(f, @"(\.csproj|\.props|\.targets|\.slnx?|package(-lock)?\.json|packages\.lock\.json|nuget\.config|global\.json|\.npmrc)$", RegexOptions.IgnoreCase) && File.Exists(Path.Combine(repo, f))).Order(StringComparer.Ordinal);
        var day = $"{DateTime.UtcNow:yyyyMMdd}-{Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(repo + string.Concat(declared.Select(f => f + File.ReadAllText(Path.Combine(repo, f)))))))[..16]}";
        async Task<ExecResult> OnceADay(string name, string command)
        {
            var file = Path.Combine(Directory.CreateDirectory(Path.Combine(Store.DefaultHome, "cache")).FullName, $"{name}-{day}.json");
            if (File.Exists(file)) { log?.Invoke($"✔ security: {name}, dependencies unchanged since the audit of today"); return new(0, await File.ReadAllTextAsync(file, ct)); }
            var r = await Run(command);
            // npm answers with an error code when it finds a flaw. An answer that cannot be read is asked again.
            try { using var _ = JsonDocument.Parse(r.Output[Math.Max(0, r.Output.IndexOf('{'))..]); if (r.Output.Contains("\"projects\"") || r.Output.Contains("\"vulnerabilities\"")) await File.WriteAllTextAsync(file, r.Output, ct); }
            catch (Exception ex) when (ex is JsonException or ArgumentOutOfRangeException) { }
            return r;
        }
        async Task<ExecResult> Run(string command) { log?.Invoke("▶ security: " + command); return await Shell.Command(command, repo, null, ct); }

        if (Nearest(".slnx", ".sln") is { } sln || (sln = Nearest(".csproj")) is not null)
        {
            var build = await Run($"dotnet build \"{sln}\" --no-incremental -p:AnalysisModeSecurity=All -p:RunAnalyzersDuringBuild=true -p:TreatWarningsAsErrors=false");
            tools.Add(new(".NET code: Roslyn security rules" + (build.Output.Contains("SonarAnalyzer") || Roslyn.Matches(build.Output).Any(m => m.Groups["rule"].Value[0] == 'S') ? " and Sonar" : ""), build.Ok ? "done" : "not verified, the analysis build failed"));
            foreach (var m in Roslyn.Matches(build.Output).DistinctBy(m => m.Value.Trim()))
            {
                var file = Path.GetRelativePath(repo, m.Groups["file"].Value.Trim()).Replace('\\', '/');
                found.Add(new(".NET code", m.Groups["rule"].Value, file, int.Parse(m.Groups["line"].Value), m.Groups["msg"].Value, mine.Contains(file)));
            }
            var deps = await OnceADay("nuget", $"dotnet list \"{sln}\" package --vulnerable --include-transitive --format json");
            Dependencies("NuGet dependencies", deps, changed.Any(f => f.EndsWith(".csproj") || f.EndsWith(".props")), root =>
                from p in Items(root, "projects") from f in Items(p, "frameworks") from kind in new[] { "topLevelPackages", "transitivePackages" }
                from k in Items(f, kind) from v in Items(k, "vulnerabilities")
                select (Text(k, "id") + " " + Text(k, "resolvedVersion"), Text(v, "severity"), Text(v, "advisoryurl"), Path.GetRelativePath(repo, Text(p, "path")).Replace('\\', '/')));
        }
        if (Nearest("package-lock.json") is "package-lock.json")
            Dependencies("npm dependencies", await OnceADay("npm", "npm audit --json"), changed.Any(f => f.EndsWith("package.json") || f.EndsWith("package-lock.json")), root =>
                root.TryGetProperty("vulnerabilities", out var v) && v.ValueKind == JsonValueKind.Object ? v.EnumerateObject().Select(x => (x.Name, Text(x.Value, "severity"), "npm audit", "package-lock.json")) : throw new JsonException());

        // Semgrep knows every language, but it must be installed and its rules chosen.
        if (File.Exists(Path.Combine(repo, ".semgrep.yml")) && (await Shell.Command("semgrep --version", repo, null, ct)).Ok)
        {
            var r = await Run("semgrep scan --config .semgrep.yml --json --quiet");
            try
            {
                using var doc = JsonDocument.Parse(r.Output[Math.Max(0, r.Output.IndexOf('{'))..]);
                foreach (var x in Items(doc.RootElement, "results"))
                    found.Add(new("Semgrep", Text(x, "check_id").Split('.')[^1], Text(x, "path").Replace('\\', '/'), x.GetProperty("start").GetProperty("line").GetInt32(), Text(x.GetProperty("extra"), "message"), mine.Contains(Text(x, "path").Replace('\\', '/'))));
                tools.Add(new("Code: Semgrep", "done"));
            }
            catch (JsonException) { tools.Add(new("Code: Semgrep", "not verified, unreadable answer")); }
        }
        else if (sln is null) tools.Add(new("Code", "not verified: no analyzer for this language. Add Semgrep and a .semgrep.yml"));

        found = [.. found.Where(f => !cfg.SecurityAccepted.Contains($"{f.Rule}:{f.File}"))];
        if (cfg.SecurityAccepted.Count > 0) tools.Add(new("Exceptions accepted in factory.json", string.Join(", ", cfg.SecurityAccepted)));
        return new(tools, found);

        void Dependencies(string name, ExecResult r, bool touched, Func<JsonElement, IEnumerable<(string Package, string Severity, string Advisory, string File)>> read)
        {
            try
            {
                using var doc = JsonDocument.Parse(r.Output[Math.Max(0, r.Output.IndexOf('{'))..]);
                foreach (var (package, severity, advisory, file) in read(doc.RootElement).Distinct())
                    // A severe flaw in a dependency that the ticket touches blocks; the rest is project debt.
                    found.Add(new(name, severity.ToLowerInvariant(), file, 0, $"{package}: {advisory}", touched && severity.ToLowerInvariant() is "high" or "critical" && touched));
                // A source that does not publish vulnerabilities answers "no vulnerability": a corporate Artifactory, for example.
                var sources = Items(doc.RootElement, "sources").Select(s => s.GetString() ?? "").ToList();
                var blind = sources.Count > 0 && !sources.Any(s => PublishesFlaws(s).GetAwaiter().GetResult());
                tools.Add(new(name, blind ? "not verified: the package source does not publish known vulnerabilities, or did not answer" : "done"));
            }
            catch (Exception ex) when (ex is JsonException or ArgumentOutOfRangeException) { tools.Add(new(name, "not verified, the package source did not answer")); }
        }
    }

    static async Task<bool> PublishesFlaws(string source)
    {
        if (!source.StartsWith("http")) return false;
        // A source that does not answer costs fifteen seconds: asked again after an hour, or the next day if it did answer.
        var file = Path.Combine(Directory.CreateDirectory(Path.Combine(Store.DefaultHome, "cache")).FullName, $"source-{Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(source)))[..16]}.txt");
        if (File.Exists(file) && File.ReadAllText(file) is var known && DateTime.UtcNow - File.GetLastWriteTimeUtc(file) < (known == "silent" ? TimeSpan.FromHours(1) : TimeSpan.FromDays(1))) return known == "yes";
        using var http = new HttpClient(new HttpClientHandler { UseDefaultCredentials = true }) { Timeout = TimeSpan.FromSeconds(15) };
        try { var yes = (await http.GetStringAsync(source)).Contains("VulnerabilityInfo/"); File.WriteAllText(file, yes ? "yes" : "no"); return yes; }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or UriFormatException) { File.WriteAllText(file, "silent"); return false; }
    }

    static IEnumerable<JsonElement> Items(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var a) && a.ValueKind == JsonValueKind.Array ? a.EnumerateArray() : [];
    static string Text(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";

    public static Check Judge(SecurityReport r)
    {
        var bad = r.Findings.Where(f => f.InTicket).ToList();
        var skipped = r.Tools.Count(t => t.State.StartsWith("not verified"));
        return new("security" + (skipped > 0 ? $" ({skipped} part(s) not verified)" : ""), bad.Count == 0, 0, bad.Count == 0 ? "" :
            string.Join('\n', bad.Take(30).Select(f => $"{f.File}{(f.Line > 0 ? ":" + f.Line : "")}: {f.Rule}: {f.Message}"))
            + "\n\nFix the cause. Do not suppress the rule, do not move the secret elsewhere in the repository. Only the user can accept an exception, in factory.json.");
    }
}
