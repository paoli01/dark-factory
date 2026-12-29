using System.Text.RegularExpressions;

namespace ForwardFactory;

/// <summary>A language on this machine. Versions: those that can be targeted, most recent first. Problem: why it is not offered.</summary>
public record Toolchain(string Id, string Found, string[] Versions, string? Problem);

/// <summary>What this machine can build and test. A language is offered only if its tools really answer.</summary>
public static class Toolchains
{
    public static Task<Toolchain[]> Find() => Task.WhenAll(
        DotNet(),
        One("node", "node --version", @"v(\d+\.\d+)", "Node", "22.0"),
        One("python", "python --version", @"Python (\d+\.\d+)", "Python", "3.10"),
        One("java", "mvn --version", @"Java version: (\d+(?:\.\d+)?)", "Maven with a JDK", "17.0"),
        One("go", "go version", @"go(\d+\.\d+)", "Go", "1.22"),
        One("rust", "cargo --version", @"cargo (\d+\.\d+)", "Rust", "1.56"));

    static async Task<Toolchain> DotNet()
    {
        // The SDK builds, the runtime of the same version runs the tests: the SDK brings both.
        var sdks = Regex.Matches(await Output("dotnet --list-sdks"), @"^(\d+)\.\d+\.\S+", RegexOptions.Multiline)
            .Select(m => (Major: int.Parse(m.Groups[1].Value), Full: m.Value)).Where(s => s.Major >= 8).OrderByDescending(s => s.Major).ToList();
        var majors = sdks.Select(s => s.Major).Distinct().Select(m => $"net{m}.0").ToArray();
        return new("dotnet", string.Join(", ", sdks.Select(s => s.Full).Distinct()), majors, majors.Length == 0 ? ".NET SDK 8 or later (missing)" : null);
    }

    static async Task<Toolchain> One(string id, string command, string pattern, string label, string min)
    {
        var m = Regex.Match(await Output(command), pattern);
        if (!m.Success) return new(id, "", [], $"{label} (missing)");
        var found = m.Groups[1].Value;
        return new(id, found, [], Version.Parse(found.Contains('.') ? found : found + ".0") >= Version.Parse(min) ? null : $"{label} {found} (needs {min.Replace(".0", "")} or later)");
    }

    /// <summary>Through the shell, like the sensors: mvn is a .cmd, and the fake python from the Microsoft Store answers with an error.</summary>
    static async Task<string> Output(string command)
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try { return await Shell.Command(command, Path.GetTempPath(), null, stop.Token) is { Ok: true } r ? r.Output : ""; }
        catch (OperationCanceledException) { return ""; }
    }
}
