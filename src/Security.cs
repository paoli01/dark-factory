using System.Text.Json;
using System.Text.RegularExpressions;

namespace DarkFactory;

/// <summary>InTicket : dans un fichier que le ticket a touché. Les autres sont la dette d'avant, montrée sans bloquer.</summary>
public record Finding(string Tool, string Rule, string File, int Line, string Message, bool InTicket);
public record SecurityTool(string Name, string State);
public record SecurityReport(List<SecurityTool> Tools, List<Finding> Findings);

/// <summary>
/// L'audit de sécurité, dans la boucle au même titre qu'un test. Il tourne sur le poste, avec ce qui s'y trouve :
/// SonarQube reste en CI/CD, le but est de ne plus rien y découvrir. Un outil absent est dit, jamais passé pour vert.
/// </summary>
public static class Security
{
    static readonly (string Rule, string What, Regex Pattern)[] Secrets =
    [
        ("private-key", "clé privée", new(@"-----BEGIN (RSA |EC |OPENSSH |DSA |PGP )?PRIVATE KEY")),
        ("aws-key", "clé AWS", new(@"\b(AKIA|ASIA)[0-9A-Z]{16}\b")),
        ("github-token", "jeton GitHub", new(@"\b(gh[pousr]_[A-Za-z0-9]{36,}|github_pat_[A-Za-z0-9_]{50,})")),
        ("llm-key", "clé d'API de modèle", new(@"\b(sk-(ant-|proj-)?[A-Za-z0-9_\-]{32,}|AIza[0-9A-Za-z_\-]{35})")),
        ("azure-key", "clé de stockage Azure", new(@"AccountKey=[A-Za-z0-9+/]{60,}={0,2}")),
        ("password", "mot de passe en clair", new(@"(?i)\b(password|passwd|pwd|secret|api_?key|client_?secret)\b[""']?\s*[:=]\s*[""'](?![<{$%])[^""'\s]{8,}[""']")),
    ];

    /// <summary>Règles de sécurité de Roslyn, et celles de Sonar si le projet référence SonarAnalyzer.CSharp.</summary>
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
                    if (pattern.IsMatch(line)) found.Add(new("Secrets", rule, f, n, $"{what} dans le code", true));
            }
        }
        tools.Add(new("Secrets dans les fichiers du ticket", "fait"));

        var tracked = (await Shell.GitOk(repo, "-c", "core.quotePath=false", "ls-files", "--cached", "--others", "--exclude-standard")).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        string? Nearest(params string[] ends) => tracked.Where(f => ends.Any(e => f.EndsWith(e, StringComparison.OrdinalIgnoreCase))).OrderBy(f => f.Count(c => c == '/')).ThenBy(f => f).FirstOrDefault();
        async Task<ExecResult> Run(string command) { log?.Invoke("▶ sécurité : " + command); return await Shell.Command(command, repo, null, ct); }

        if (Nearest(".slnx", ".sln") is { } sln || (sln = Nearest(".csproj")) is not null)
        {
            var build = await Run($"dotnet build \"{sln}\" --no-incremental -p:AnalysisModeSecurity=All -p:RunAnalyzersDuringBuild=true -p:TreatWarningsAsErrors=false");
            tools.Add(new("Code .NET : règles de sécurité Roslyn" + (build.Output.Contains("SonarAnalyzer") || Roslyn.Matches(build.Output).Any(m => m.Groups["rule"].Value[0] == 'S') ? " et Sonar" : ""), build.Ok ? "fait" : "non vérifié, la compilation d'analyse a échoué"));
            foreach (var m in Roslyn.Matches(build.Output).DistinctBy(m => m.Value.Trim()))
            {
                var file = Path.GetRelativePath(repo, m.Groups["file"].Value.Trim()).Replace('\\', '/');
                found.Add(new("Code .NET", m.Groups["rule"].Value, file, int.Parse(m.Groups["line"].Value), m.Groups["msg"].Value, mine.Contains(file)));
            }
            var deps = await Run($"dotnet list \"{sln}\" package --vulnerable --include-transitive --format json");
            Dependencies("Dépendances NuGet", deps, changed.Any(f => f.EndsWith(".csproj") || f.EndsWith(".props")), root =>
                from p in Items(root, "projects") from f in Items(p, "frameworks") from kind in new[] { "topLevelPackages", "transitivePackages" }
                from k in Items(f, kind) from v in Items(k, "vulnerabilities")
                select (Text(k, "id") + " " + Text(k, "resolvedVersion"), Text(v, "severity"), Text(v, "advisoryurl"), Path.GetRelativePath(repo, Text(p, "path")).Replace('\\', '/')));
        }
        if (Nearest("package-lock.json") is "package-lock.json")
            Dependencies("Dépendances npm", await Run("npm audit --json"), changed.Any(f => f.EndsWith("package.json") || f.EndsWith("package-lock.json")), root =>
                root.TryGetProperty("vulnerabilities", out var v) && v.ValueKind == JsonValueKind.Object ? v.EnumerateObject().Select(x => (x.Name, Text(x.Value, "severity"), "npm audit", "package-lock.json")) : throw new JsonException());

        // Semgrep connaît tous les langages, mais il faut l'avoir installé et choisi ses règles.
        if (File.Exists(Path.Combine(repo, ".semgrep.yml")) && (await Shell.Command("semgrep --version", repo, null, ct)).Ok)
        {
            var r = await Run("semgrep scan --config .semgrep.yml --json --quiet");
            try
            {
                using var doc = JsonDocument.Parse(r.Output[Math.Max(0, r.Output.IndexOf('{'))..]);
                foreach (var x in Items(doc.RootElement, "results"))
                    found.Add(new("Semgrep", Text(x, "check_id").Split('.')[^1], Text(x, "path").Replace('\\', '/'), x.GetProperty("start").GetProperty("line").GetInt32(), Text(x.GetProperty("extra"), "message"), mine.Contains(Text(x, "path").Replace('\\', '/'))));
                tools.Add(new("Code : Semgrep", "fait"));
            }
            catch (JsonException) { tools.Add(new("Code : Semgrep", "non vérifié, réponse illisible")); }
        }
        else if (sln is null) tools.Add(new("Code", "non vérifié : aucun analyseur pour ce langage. Ajoute Semgrep et un .semgrep.yml"));

        found = [.. found.Where(f => !cfg.SecurityAccepted.Contains($"{f.Rule}:{f.File}"))];
        if (cfg.SecurityAccepted.Count > 0) tools.Add(new("Exceptions acceptées dans factory.json", string.Join(", ", cfg.SecurityAccepted)));
        return new(tools, found);

        void Dependencies(string name, ExecResult r, bool touched, Func<JsonElement, IEnumerable<(string Package, string Severity, string Advisory, string File)>> read)
        {
            try
            {
                using var doc = JsonDocument.Parse(r.Output[Math.Max(0, r.Output.IndexOf('{'))..]);
                foreach (var (package, severity, advisory, file) in read(doc.RootElement).Distinct())
                    // Une faille grave dans une dépendance que le ticket touche bloque ; le reste est la dette du projet.
                    found.Add(new(name, severity.ToLowerInvariant(), file, 0, $"{package} : {advisory}", touched && severity.ToLowerInvariant() is "high" or "critical" && touched));
                // Une source qui ne publie pas les failles répond « aucune faille » : un Artifactory d'entreprise, par exemple.
                var sources = Items(doc.RootElement, "sources").Select(s => s.GetString() ?? "").ToList();
                var blind = sources.Count > 0 && !sources.Any(s => PublishesFlaws(s).GetAwaiter().GetResult());
                tools.Add(new(name, blind ? "non vérifié : la source de paquets ne publie pas les failles connues, ou n'a pas répondu" : "fait"));
            }
            catch (Exception ex) when (ex is JsonException or ArgumentOutOfRangeException) { tools.Add(new(name, "non vérifié, la source de paquets n'a pas répondu")); }
        }
    }

    static async Task<bool> PublishesFlaws(string source)
    {
        if (!source.StartsWith("http")) return false;
        using var http = new HttpClient(new HttpClientHandler { UseDefaultCredentials = true }) { Timeout = TimeSpan.FromSeconds(15) };
        try { return (await http.GetStringAsync(source)).Contains("VulnerabilityInfo/"); }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or UriFormatException) { return false; }
    }

    static IEnumerable<JsonElement> Items(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var a) && a.ValueKind == JsonValueKind.Array ? a.EnumerateArray() : [];
    static string Text(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";

    public static Check Judge(SecurityReport r)
    {
        var bad = r.Findings.Where(f => f.InTicket).ToList();
        var skipped = r.Tools.Count(t => t.State.StartsWith("non vérifié"));
        return new("security" + (skipped > 0 ? $" ({skipped} part(s) not verified)" : ""), bad.Count == 0, 0, bad.Count == 0 ? "" :
            string.Join('\n', bad.Take(30).Select(f => $"{f.File}{(f.Line > 0 ? ":" + f.Line : "")}: {f.Rule}: {f.Message}"))
            + "\n\nFix the cause. Do not suppress the rule, do not move the secret elsewhere in the repository. Only the user can accept an exception, in factory.json.");
    }
}
