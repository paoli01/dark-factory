using System.Text.RegularExpressions;

namespace DarkFactory;

public record QualityReport(List<string> Files, List<Finding> Findings);

/// <summary>
/// Un test vert ne vaut que s'il peut devenir rouge. Critères et identifiants de BMAD Test Architect (bmad-tea-test-review,
/// criteria-registry). L'usine contrôle ceux qui se lisent dans le texte ; les autres sont dans le prompt du relecteur.
/// </summary>
public static class TestQuality
{
    /// <summary>Donné à l'agent avant qu'il n'écrive les tests.</summary>
    public const string Rules = """
        Test quality (BMAD Test Architect). Read `test-plan.json` in the change folder: write each test at its level, and exercise its mitigation, highest risk first.
        The factory refuses in new test files: a skipped or focused test, an assertion that cannot fail, a test without a visible assertion, a swallowed exception, a wait on a timer (Thread.Sleep, Task.Delay), a file over 1000 lines.
        Also: assert exact values, not only types or presence; inject the clock and seed randomness; no state shared between tests; one subject per test.
        """;

    const RegexOptions M = RegexOptions.Multiline;
    static readonly (string Rule, string What, Regex Pattern)[] Bad =
    [
        ("C1", "test désactivé", new(@"\[(Fact|Theory)\([^)\n]*\bSkip\s*=|\[Ignore\b|\bAssert\.(Ignore|Inconclusive)\(|@(Ignore|Disabled)\b|\bmark\.(skip|xfail)\b|@(unittest\.)?skip\b|\b(it|test|describe)\.(skip|todo)\b|\b(xit|xdescribe)\(|\bt\.Skip(Now)?\(")),
        ("C2", "test isolé : les autres du fichier ne tournent plus", new(@"\b(it|test|describe)\.only\b|\bfdescribe\(|(?<![.\w])fit\(\s*['""`]")),
        ("C3", "assertion qui ne peut pas échouer", new(@"\bAssert\.(True|IsTrue)\(\s*true\s*[,)]|\bAssert\.(False|IsFalse)\(\s*false\s*[,)]|\bassert\s+True\b|\bassert(True|That)\(\s*[Tt]rue\s*[,)]|\bexpect\((?<v>true|false|\d+)\)\.(toBe|toEqual)\(\k<v>\)|\b(AreEqual|Equal|assertEquals?)\(\s*(?<x>[^,()\s][^,()]*?)\s*,\s*\k<x>\s*\)")),
        ("H1", "attente sur un minuteur", new(@"(\bThread\.[Ss]leep|\bawait\s+Task\.Delay|\btime\.[Ss]leep|\basyncio\.sleep|\bwaitForTimeout)\s*\(|\bcy\.wait\(\s*\d")),
        ("H3", "exception avalée", new(@"\bcatch\s*(\([^)]*\))?\s*\{\s*\}|\bexcept[^:\n]*:\s*pass\b")),
    ];
    static readonly Regex Live = new(@"\bDateTime(Offset)?\.(Utc)?(Now|Today)\b|\bnew Random\(\s*\)|\bRandom\.Shared\b|\bMath\.random\(|\bDate\.now\(|\bnew Date\(\s*\)|\bdatetime\.(utc)?now\(|\brandom\.(random|randint|choice)\(");

    static readonly Regex Code = new(@"\.(cs|fs|vb|py|js|jsx|ts|tsx|mjs|java|kt|go|rb|php|rs)$", RegexOptions.IgnoreCase);
    static readonly Regex TestPath = new(@"(^|[/._-])(tests?|specs?|__tests__)([/._-]|$)|Tests?\.[a-z]+$", RegexOptions.IgnoreCase);
    static readonly Regex Marker = new(@"^[ \t]*(?:\[(?:Fact|Theory|Test|TestCase|TestMethod|DataTestMethod)\b|@(?:Test|ParameterizedTest)\b|(?:async[ \t]+)?def[ \t]+test|(?:it|test)(?:\.each\b.*?)?\(|func[ \t]+Test)", M);
    static readonly Regex Asserts = new(@"assert|should|expect|verify|throw|raises|fail|warns|\bt\.(Err|Fat)", RegexOptions.IgnoreCase);

    public static async Task<QualityReport> Audit(string repo, FactoryRun run, FactoryConfig cfg, string[] changed)
    {
        List<string> files = [];
        List<Finding> found = [];
        // Un test d'avant le ticket compte aussi dès qu'il est cité comme preuve : vide, il ne prouve rien.
        var (trace, _) = await Trace.Load(Path.Combine(repo, ".factory", "trace.json"));
        var cited = (trace?.Scenarios ?? []).SelectMany(x => x.Tests ?? []).Select(t => Regex.Match(t.Split('(')[0].Split('[')[0].Trim(), @"\w+$").Value).Where(n => n != "").Distinct().ToList();
        var proof = cited.Count == 0 ? null : new Regex($@"\b({string.Join('|', cited)})\b");
        var old = proof is null ? [] : (await Shell.GitOk(repo, "-c", "core.quotePath=false", "ls-files")).Split('\n', StringSplitOptions.RemoveEmptyEntries).Except(changed);
        foreach (var f in changed.Concat(old).Where(f => Code.IsMatch(f) && !f.StartsWith("openspec/")))
        {
            var full = Path.Combine(repo, f);
            if (!File.Exists(full) || new FileInfo(full).Length > 1_000_000) continue;
            var raw = (await File.ReadAllTextAsync(full)).Replace("\r\n", "\n");
            if (!TestPath.IsMatch(f) && !Marker.IsMatch(raw)) continue;
            if (!changed.Contains(f) && !proof!.IsMatch(raw)) continue;
            files.Add(f);
            // Ce qui était déjà dans un fichier d'avant est la dette du projet, pas celle du ticket.
            var mine = !(await Shell.Git(repo, "cat-file", "-e", $"{run.BaseCommit}:{f}")).Ok;
            // Les commentaires sont blanchis, sans décaler les lignes.
            var text = Regex.Replace(raw, @"^[ \t]*(//|#(?!\[)|\*|/\*).*$", "", M);
            var marks = Marker.Matches(text).Select(m => m.Index).ToList();
            bool Proves(int at)
            {
                var i = marks.FindLastIndex(m => m <= at + 1);
                return i >= 0 && proof?.IsMatch(text[marks[i]..(i + 1 < marks.Count ? marks[i + 1] : text.Length)]) == true;
            }
            void Add(string rule, int at, string what, bool blocks = true) => found.Add(new("Tests", rule, f, text.AsSpan(0, at).Count('\n') + 1, what, blocks && (mine || Proves(at))));

            foreach (var (rule, what, pattern) in Bad)
                foreach (Match m in pattern.Matches(text)) Add(rule, m.Index, what);
            foreach (Match m in Live.Matches(text)) Add("H2", m.Index, "horloge ou hasard réels : à vérifier, le résultat peut changer d'un jour à l'autre", false);
            foreach (var at in WithoutAssertion(f, text)) Add("C4", at, "test sans assertion visible");
            if (raw.AsSpan().Count('\n') > 1000) Add("H5", 0, "fichier de plus de 1000 lignes");
        }
        return new(files, [.. found.Where(x => !cfg.TestQualityAccepted.Contains($"{x.Rule}:{x.File}"))]);
    }

    /// <summary>La position des tests dont le corps ne vérifie rien. Dans le doute (aide appelée, code qui suit), le test passe : le relecteur tranche.</summary>
    static IEnumerable<int> WithoutAssertion(string file, string text)
    {
        var marks = Marker.Matches(text).ToList();
        for (var i = 0; i < marks.Count; i++)
        {
            var start = marks[i].Index;
            var end = i + 1 < marks.Count ? marks[i + 1].Index : text.Length;
            // Plusieurs attributs pour un même test : [TestCase(1)] [TestCase(2)].
            if (file.EndsWith(".cs") && !Regex.IsMatch(text[start..end], @"\b(void|Task|ValueTask)\b")) continue;
            if (!Asserts.IsMatch(text[start..end])) yield return start + text[start..end].TakeWhile(char.IsWhiteSpace).Count();
        }
    }

    public static Check Judge(QualityReport r)
    {
        var bad = r.Findings.Where(f => f.InTicket).ToList();
        return new("test quality" + (r.Files.Count == 0 ? " (no test file found)" : ""), bad.Count == 0, 0, bad.Count == 0 ? "" :
            string.Join('\n', bad.Take(30).Select(f => $"{f.File}:{f.Line}: {f.Rule}: {f.Message}"))
            + "\n\n" + Rules + "\nFix the test so that it can fail for the right reason. If it is an existing, locked test, write a new one and cite it in trace.json instead. Only the user can accept an exception, in factory.json (testQualityAccepted).");
    }
}
