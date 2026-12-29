using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace ForwardFactory;

/// <summary>Outcome: "passed", "failed" or "skipped".</summary>
public record TestResult(string Name, string Outcome, double Seconds, string Message);

/// <summary>
/// Results test by test, collected by the factory and not by the agent. The tools write them as TRX or JUnit when an
/// environment variable is enough to ask for it: the commands in factory.json do not change. Otherwise their output is read.
/// </summary>
public static class TestResults
{
    public static Dictionary<string, string> Environment(string dir)
    {
        var slash = dir.Replace('\\', '/');
        var pytest = System.Environment.GetEnvironmentVariable("PYTEST_ADDOPTS");
        var go = System.Environment.GetEnvironmentVariable("GOFLAGS");
        return new()
        {
            // MSBuild reads its properties from the environment: this is "dotnet test --logger trx --results-directory".
            ["VSTestLogger"] = "trx", ["VSTestResultsDirectory"] = dir,
            ["PYTEST_ADDOPTS"] = $"{pytest} \"--junitxml={slash}/pytest.xml\"".Trim(),
            ["GOFLAGS"] = $"{go} -v".Trim(),
        };
    }

    public static List<TestResult> Read(string dir, string repo, DateTime since, string output)
    {
        var files = Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).Where(f => Path.GetExtension(f) is ".trx" or ".xml")
            // Maven and Gradle always write to the same place, in the project.
            .Concat(Directory.EnumerateFiles(repo, "TEST-*.xml", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true })
                .Where(f => File.GetLastWriteTimeUtc(f) >= since));
        var found = files.SelectMany(Parse).ToList();
        if (found.Count == 0) found = FromOutput(output);
        return [.. found.DistinctBy(t => t.Name).OrderBy(t => t.Name, StringComparer.Ordinal)];
    }

    static IEnumerable<TestResult> Parse(string file)
    {
        XElement root;
        try { root = XDocument.Load(file).Root!; }
        catch (System.Xml.XmlException) { return []; }
        return root.Name.LocalName == "TestRun" ? Trx(root) : JUnit(root);
    }

    static IEnumerable<TestResult> Trx(XElement root)
    {
        XNamespace ns = root.Name.Namespace;
        var methods = root.Descendants(ns + "UnitTest").Where(u => u.Element(ns + "TestMethod") is not null)
            .DistinctBy(u => (string?)u.Attribute("id")).ToDictionary(u => (string)u.Attribute("id")!, u => u.Element(ns + "TestMethod")!);
        foreach (var r in root.Descendants(ns + "UnitTestResult"))
        {
            var shown = (string?)r.Attribute("testName") ?? "";
            // A test can carry a free display name: the class and method, which traceability cites, are kept too.
            var full = methods.GetValueOrDefault((string?)r.Attribute("testId") ?? "") is { } m ? $"{((string?)m.Attribute("className"))?.Split(',')[0]}.{(string?)m.Attribute("name")}" : shown;
            var name = shown.StartsWith(full) || full.EndsWith("." + shown) ? (shown.Length > full.Length ? shown : full) : $"{full} [{shown}]";
            var outcome = (string?)r.Attribute("outcome") switch { "Passed" => "passed", "NotExecuted" => "skipped", _ => "failed" };
            _ = TimeSpan.TryParse((string?)r.Attribute("duration"), CultureInfo.InvariantCulture, out var time);
            yield return new(name, outcome, time.TotalSeconds, Cut(string.Join('\n', r.Descendants(ns + "ErrorInfo").Elements().Select(e => e.Value))));
        }
    }

    static IEnumerable<TestResult> JUnit(XElement root) => root.DescendantsAndSelf().Where(e => e.Name.LocalName == "testcase").Select(c =>
    {
        var bad = c.Elements().FirstOrDefault(e => e.Name.LocalName is "failure" or "error");
        var skipped = c.Elements().Any(e => e.Name.LocalName == "skipped");
        _ = double.TryParse((string?)c.Attribute("time"), CultureInfo.InvariantCulture, out var time);
        return new TestResult($"{(string?)c.Attribute("classname")}.{(string?)c.Attribute("name")}".Trim('.'), bad is not null ? "failed" : skipped ? "skipped" : "passed", time,
            bad is null ? "" : Cut($"{(string?)bad.Attribute("message")}\n{bad.Value}".Trim()));
    });

    static List<TestResult> FromOutput(string output)
    {
        List<TestResult> found = [];
        foreach (var line in output.Split('\n').Select(l => l.TrimEnd()))
        {
            void Add(string name, string word, string time = "", double unit = 1) => found.Add(new(name,
                word.ToLowerInvariant() switch { "pass" or "ok" or "✔" => "passed", "skip" or "ignored" or "skipped" or "﹣" => "skipped", _ => "failed" },
                double.TryParse(time, CultureInfo.InvariantCulture, out var t) ? t * unit : 0, ""));
            if (Regex.Match(line, @"^\s*--- (PASS|FAIL|SKIP): (\S+) \(([\d.]+)s\)") is { Success: true } go) Add(go.Groups[2].Value, go.Groups[1].Value, go.Groups[3].Value);
            else if (Regex.Match(line, @"^test (\S+)(?: - should panic)? \.\.\. (ok|FAILED|ignored)") is { Success: true } rust) Add(rust.Groups[1].Value, rust.Groups[2].Value);
            else if (Regex.Match(line, @"^(test\w*) \(([\w.]+)\) \.\.\. (ok|FAIL|ERROR|skipped)") is { Success: true } py)
                Add(py.Groups[2].Value.EndsWith("." + py.Groups[1].Value) ? py.Groups[2].Value : $"{py.Groups[2].Value}.{py.Groups[1].Value}", py.Groups[3].Value);
            // Node 22 speaks TAP as soon as its output is not a terminal.
            else if (Regex.Match(line, @"^\s*(ok|not ok) \d+ - (.+?)( # SKIP.*)?$") is { Success: true } tap) Add(tap.Groups[2].Value, tap.Groups[3].Success ? "skip" : tap.Groups[1].Value);
            else if (Regex.Match(line, @"^\s*(✔|✖|﹣) (.+?) \(([\d.]+)ms\)") is { Success: true } node) Add(node.Groups[2].Value, node.Groups[1].Value, node.Groups[3].Value, 0.001);
        }
        return found;
    }

    static string Cut(string s) => s.Length > 4000 ? s[..4000] + "…" : s;
}
