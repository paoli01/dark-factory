using System.Text.RegularExpressions;

namespace DarkFactory;

/// <summary>Un langage sur ce poste. Versions : celles qu'on peut cibler, la plus récente d'abord. Problem : pourquoi il n'est pas proposé.</summary>
public record Toolchain(string Id, string Found, string[] Versions, string? Problem);

/// <summary>Ce que ce poste sait compiler et tester. On ne propose un langage que si ses outils répondent vraiment.</summary>
public static class Toolchains
{
    public static Task<Toolchain[]> Find() => Task.WhenAll(
        DotNet(),
        One("node", "node --version", @"v(\d+\.\d+)", "Node", "22.0"),
        One("python", "python --version", @"Python (\d+\.\d+)", "Python", "3.10"),
        One("java", "mvn --version", @"Java version: (\d+(?:\.\d+)?)", "Maven avec un JDK", "17.0"),
        One("go", "go version", @"go(\d+\.\d+)", "Go", "1.22"),
        One("rust", "cargo --version", @"cargo (\d+\.\d+)", "Rust", "1.56"));

    static async Task<Toolchain> DotNet()
    {
        // Le SDK compile, le runtime de la même version fait tourner les tests : le SDK apporte les deux.
        var sdks = Regex.Matches(await Output("dotnet --list-sdks"), @"^(\d+)\.\d+\.\S+", RegexOptions.Multiline)
            .Select(m => (Major: int.Parse(m.Groups[1].Value), Full: m.Value)).Where(s => s.Major >= 8).OrderByDescending(s => s.Major).ToList();
        var majors = sdks.Select(s => s.Major).Distinct().Select(m => $"net{m}.0").ToArray();
        return new("dotnet", string.Join(", ", sdks.Select(s => s.Full).Distinct()), majors, majors.Length == 0 ? "SDK .NET 8 ou plus (absent)" : null);
    }

    static async Task<Toolchain> One(string id, string command, string pattern, string label, string min)
    {
        var m = Regex.Match(await Output(command), pattern);
        if (!m.Success) return new(id, "", [], $"{label} (absent)");
        var found = m.Groups[1].Value;
        return new(id, found, [], Version.Parse(found.Contains('.') ? found : found + ".0") >= Version.Parse(min) ? null : $"{label} {found} (il faut {min.Replace(".0", "")} ou plus)");
    }

    /// <summary>Par le shell, comme les capteurs : mvn est un .cmd, et le faux python du Microsoft Store répond par une erreur.</summary>
    static async Task<string> Output(string command)
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try { return await Shell.Command(command, Path.GetTempPath(), null, stop.Token) is { Ok: true } r ? r.Output : ""; }
        catch (OperationCanceledException) { return ""; }
    }
}
