using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ForwardFactory;

/// <summary>The real test cases of the user, as typed in the page: text to cover, hidden cases, a folder that holds both, and the command that runs the software.</summary>
public record CasesRequest(string? Repo, string? Cover, string? Hidden, string? Folder, string? Command, bool Clear = false, List<CaseFile>? Files = null);
/// <summary>An attached message. Shown: given to the agent, otherwise hidden. Expect: "accepted", "rejected", "answer" (exactly Answer) or "today" (recorded from the current software).</summary>
public record CaseFile(string Name, string Content, bool Shown, string Expect, string? Answer);
/// <summary>Cover: scenarios given to the agent, name and text. Hidden: kept for the final check. Ignored: files of the folder that are neither. Skipped: lines typed among the hidden tests that are not tests.</summary>
public record CaseSet(List<(string Name, string Text)> Cover, List<HoldoutCase> Hidden, List<string> Problems, int Ignored, List<string> Skipped);
/// <summary>The hidden cases of a repo, stored outside it.</summary>
public record HiddenCases(string Command, List<HoldoutCase> Cases);
public record CaseResult(string Name, string Args, bool Ok, string Expected, string Actual);

/// <summary>
/// The customer acceptance tests that the user or their business analyst already has. Two uses, never mixed: the cases to cover go into the ticket,
/// and the factory checks that each one becomes a scenario; the hidden cases (Golden Master) stay outside the repo and are replayed at the end.
/// </summary>
public static class TestCases
{
    public const string Heading = "## Customer acceptance tests";
    const string Tag = "@golden";
    const RegexOptions I = RegexOptions.IgnoreCase;
    // Business analysts also write Gherkin in French.
    static readonly Regex Scenario = new(@"^\s*(?:Scenario Outline|Scenario Template|Scenario|Example|Plan du sc[ée]nario|Sc[ée]nario|Exemple)\s*:\s*(.+?)\s*$", I);
    static readonly Regex Examples = new(@"^\s*(?:Examples|Scenarios|Exemples)\s*:", I);
    static readonly Regex Feature = new(@"^\s*(?:Feature|Rule|Background|Fonctionnalit[ée]|R[èe]gle|Contexte)\s*:", I);
    static readonly Regex Exit = new(@"\s*\(exit (-?\d+)\)\s*$", I);
    static readonly Regex In = new(@"^(?<name>.+)\.in(?<ext>\.[^.]+)?$", I);

    static readonly Regex InputLine = new(@"^\W*(?:Test )?(?:Inputs?|Entr[ée]es?)(?: data| value)?\W*?:\**\s*(?<v>.*)$", I);
    static readonly Regex ExpectedLine = new(@"^\W*(?:Expected|Attendu|R[ée]sultat attendu)(?: results?| outputs?)?\W*?:\**\s*(?<v>.*)$", I);

    // ---------- reading ----------

    /// <summary>
    /// The way test sheets are often written: a name, then "Input: …" and "Expected: …", each on its line. Others: the lines that belong to no test,
    /// an input without its expected result included.
    /// </summary>
    static (List<(string Name, string Input, string Expected)> Tests, List<string> Others) Sheet(string text)
    {
        List<(string Name, string Input, string Expected)> tests = [];
        List<string> rest = [];
        string? input = null, inputLine = null, title = null;
        void Drop() { if (inputLine is not null) rest.Add(inputLine); input = inputLine = null; }
        foreach (var line in text.Split('\n').Select(l => l.Trim()).Where(l => l != ""))
        {
            if (InputLine.Match(line) is { Success: true } i) { Drop(); (input, inputLine) = (i.Groups["v"].Value.Trim(), line); }
            else if (input is not null && ExpectedLine.Match(line) is { Success: true } e)
            {
                // The line just above the input names the test.
                if (title is not null) rest.RemoveAt(rest.LastIndexOf(title));
                var name = (title ?? input).Trim('#', '*', '-', ':', ' ');
                if (name == "") name = "empty input";
                var same = tests.Count(t => t.Name == name || t.Name.StartsWith(name + " (")) + 1;
                tests.Add((same == 1 ? name : $"{name} ({same})", input, e.Groups["v"].Value.Trim()));
                input = inputLine = title = null;
            }
            else { Drop(); rest.Add(title = line); }
        }
        Drop();
        return (tests, rest);
    }

    /// <summary>One value, one argument: "FR14 2004" must not become two.</summary>
    static string Argument(string value) => value == "" || Regex.IsMatch(value, @"^[(<\[]?(empty|vide|empty string|blank)[)>\]]?$", I) ? "\"\""
        : Regex.IsMatch(value, "^\"[^\"]*\"$") || Regex.IsMatch(value, @"^[\w./:,+=@-]+$") ? value : $"\"{(OperatingSystem.IsWindows() ? value.Replace("\"", "\\\"") : Regex.Replace(value, @"[\\""$`]", @"\$&"))}\"";

    /// <summary>Gherkin. A scenario tagged @golden is hidden: its Examples table gives the arguments and the expected output.</summary>
    static void Gherkin(string text, string from, CaseSet set)
    {
        List<string> tags = [], block = [];
        string? name = null; var hidden = false; var feature = false;
        void Close()
        {
            if (name is null) return;
            var body = string.Join('\n', block).Trim('\n');
            if (!hidden) set.Cover.Add((name, body));
            else Table(name, block, from, set);
            name = null;
        }
        foreach (var line in text.Replace("\r\n", "\n").Split('\n'))
        {
            if (Regex.IsMatch(line, @"^\s*@\S")) { Close(); tags.AddRange(line.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)); continue; }
            if (Feature.IsMatch(line)) { Close(); feature = tags.Contains(Tag, StringComparer.OrdinalIgnoreCase); tags.Clear(); continue; }
            // "Exemples:" opens a table, "Exemple: name" opens a scenario.
            if (!Examples.IsMatch(line) && Scenario.Match(line) is { Success: true } s)
            {
                Close();
                name = s.Groups[1].Value; hidden = feature || tags.Contains(Tag, StringComparer.OrdinalIgnoreCase);
                tags.Clear(); block = [line.Trim()];
                continue;
            }
            if (name is not null && !line.TrimStart().StartsWith('#')) block.Add(line.TrimEnd());
        }
        Close();
    }

    static void Table(string name, List<string> block, string from, CaseSet set)
    {
        var rows = block.Where(l => l.TrimStart().StartsWith('|')).Select(l => Regex.Split(l.Trim().Trim('|'), @"(?<!\\)\|").Select(c => c.Trim().Replace("\\|", "|").Replace("\\n", "\n")).ToList()).ToList();
        int Column(params string[] names) => rows.Count == 0 ? -1 : rows[0].FindIndex(h => names.Contains(h.ToLowerInvariant()));
        int args = Column("arguments", "args"), input = Column("input", "stdin"), expected = Column("expected", "attendu"), exit = Column("exit", "code");
        if (rows.Count < 2 || expected < 0 || args < 0 && input < 0)
        {
            set.Problems.Add($"{from}, \"{name}\": a hidden scenario needs an Examples table with a column `arguments` or `input`, and a column `expected`.");
            return;
        }
        string Cell(List<string> row, int at) => at >= 0 && at < row.Count ? row[at] : "";
        for (var i = 1; i < rows.Count; i++)
            set.Hidden.Add(new($"{name} {i}", Cell(rows[i], args), input < 0 ? null : Cell(rows[i], input), Cell(rows[i], expected), int.TryParse(Cell(rows[i], exit), out var code) ? code : null));
    }

    /// <summary>
    /// One case per line: arguments => expected output (exit 1). Without "=>", the output is recorded from the current software.
    /// fresh: there is no software to record, so such a line is a title or an explanation pasted with the tests. It is left out, and said.
    /// </summary>
    static void Lines(string text, CaseSet set, bool fresh, bool byFile)
    {
        if (text.Split('\n').Any(l => !Examples.IsMatch(l) && Scenario.IsMatch(l)))
        {
            set.Problems.Add("The hidden tests are written as scenarios (Given, When, Then): the factory cannot run a sentence. Move them to \"Tests the agent must cover\", or write them with their values, " + Format);
            return;
        }
        var before = set.Hidden.Count;
        var (sheet, rest) = Sheet(text);
        foreach (var t in sheet)
        {
            int? exit = Exit.Match(t.Expected) is { Success: true } x ? int.Parse(x.Groups[1].Value) : null;
            var output = Exit.Replace(t.Expected, "").Replace("\\n", "\n");
            set.Hidden.Add(byFile ? new(t.Name, "", t.Input, output, exit) : new(t.Name, Argument(t.Input), null, output, exit));
        }
        // A sheet has titles and explanations: only what is written as a test counts, on existing software too.
        foreach (var alone in rest.Where(l => InputLine.IsMatch(l))) set.Problems.Add($"\"{alone}\": the expected result is missing. Write \"Expected: …\" on the next line.");
        if (sheet.Count > 0) { fresh = true; text = string.Join('\n', rest); }
        foreach (var line in text.Replace("\r\n", "\n").Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith('#')))
        {
            var cut = Regex.Match(line, @"^(?<args>.*?)\s*=>\s*(?<out>.*)$");
            if (fresh && !cut.Success) { set.Skipped.Add(line); continue; }
            var args = cut.Success ? cut.Groups["args"].Value : line;
            var output = cut.Success ? cut.Groups["out"].Value : null;
            int? code = output is not null && Exit.Match(output) is { Success: true } e ? int.Parse(e.Groups[1].Value) : null;
            set.Hidden.Add(new(args == "" ? "no argument" : args, args, null, output is null ? null! : Exit.Replace(output, "").Replace("\\n", "\n"), code));
        }
        if (set.Hidden.Count == before && set.Skipped.Count > 0) set.Problems.Add("No hidden test could be read in this text. Write them with their values, " + Format);
    }

    const string Format = "one per line: \"FR00 1234\" => INVALID, or on two lines: Input: FR00 1234, then Expected: INVALID. Hidden tests are optional.";

    /// <summary>A folder of test preparation: .feature files, and pairs such as payment.in.xml / payment.out.xml.</summary>
    static void Folder(string folder, string? repo, CaseSet set, ref int ignored)
    {
        if (!Path.IsPathFullyQualified(folder)) { set.Problems.Add("Give the full path of the folder of acceptance tests."); return; }
        if (!Directory.Exists(folder) && !File.Exists(folder)) { set.Problems.Add($"Folder not found: {folder}. A repository must be cloned on this machine first."); return; }
        var files = (File.Exists(folder) ? [folder] : Directory.EnumerateFiles(folder, "*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true })
            .Where(f => !Regex.IsMatch(Path.GetRelativePath(folder, f), @"(^|[\\/])(\.git|bin|obj|node_modules)[\\/]")).Take(5000)).Order(StringComparer.OrdinalIgnoreCase).ToList();
        var before = set.Hidden.Count;
        foreach (var f in files)
        {
            var name = Path.GetFileName(f);
            if (new FileInfo(f).Length > 2_000_000) { ignored++; continue; }
            if (name.EndsWith(".feature", StringComparison.OrdinalIgnoreCase)) Gherkin(File.ReadAllText(f), name, set);
            else if (In.Match(name) is { Success: true } m)
            {
                var expected = Path.Combine(Path.GetDirectoryName(f)!, m.Groups["name"].Value + ".out");
                expected = files.FirstOrDefault(x => x.Equals(expected + m.Groups["ext"].Value, StringComparison.OrdinalIgnoreCase)) ?? files.FirstOrDefault(x => x.Equals(expected, StringComparison.OrdinalIgnoreCase)) ?? files.FirstOrDefault(x => x.StartsWith(expected + ".", StringComparison.OrdinalIgnoreCase));
                set.Hidden.Add(new(Path.GetRelativePath(File.Exists(folder) ? Path.GetDirectoryName(folder)! : folder, Path.Combine(Path.GetDirectoryName(f)!, m.Groups["name"].Value)).Replace('\\', '/'), "", File.ReadAllText(f), expected is null ? null! : File.ReadAllText(expected)));
            }
            // accepted/ and rejected/: whole messages, with the verdict as the only expectation.
            else if (Path.GetFileName(Path.GetDirectoryName(f))?.ToLowerInvariant() is "accepted" or "rejected")
                set.Hidden.Add(new(Path.GetRelativePath(folder, f).Replace('\\', '/'), "", File.ReadAllText(f), "", null, Path.GetFileName(Path.GetDirectoryName(f))!.ToLowerInvariant()));
            else if (!Regex.IsMatch(name, @"\.out(\.[^.]+)?$", I)) ignored++;
        }
        if (set.Hidden.Count > before && repo is not null && Inside(folder, repo))
            set.Problems.Add("This folder is inside the software: the agent would read the hidden tests. Put them elsewhere.");
    }

    /// <summary>Attached messages. One shown to the agent becomes a test to cover, with its file in the repo.</summary>
    static void Attached(List<CaseFile> files, CaseSet set)
    {
        foreach (var f in files)
        {
            if (f.Name != Path.GetFileName(f.Name) || f.Name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || f.Name is "" or "." or "..") { set.Problems.Add($"File name refused: {f.Name}"); continue; }
            if (f.Expect == "answer" && string.IsNullOrWhiteSpace(f.Answer)) { set.Problems.Add($"{f.Name}: give the exact answer expected."); continue; }
            if (!f.Shown) set.Hidden.Add(new(f.Name, "", f.Content, f.Expect switch { "answer" => f.Answer!, "today" => null!, _ => "" }, null, f.Expect is "accepted" or "rejected" ? f.Expect : null));
            else if (f.Expect == "today") set.Problems.Add($"{f.Name}: say what is expected, the agent cannot guess it.");
            else set.Cover.Add(($"{f.Name} is {(f.Expect == "answer" ? "answered" : f.Expect)}", $"Scenario: {f.Name} is {(f.Expect == "answer" ? "answered" : f.Expect)}\n  Given the file `{Folders}/{f.Name}`, to copy into the test data\n  When the software processes it\n  Then "
                + (f.Expect == "answer" ? $"it answers exactly:\n```\n{f.Answer!.Trim()}\n```" : $"it is {f.Expect}")));
        }
    }

    const string Folders = ".factory/attachments";
    static string AttachmentsOf(string repo) => Path.ChangeExtension(FileOf(repo), null).Replace("holdouts", "attachments");

    /// <summary>The ticket mentions attached messages.</summary>
    public static bool HasAttachments(string description) => description.Contains(Folders + "/");

    /// <summary>Puts the messages shown to the agent where it works. The folder is outside Git: the agent copies what its tests need.</summary>
    public static void Attach(string repo, string worktree, string description)
    {
        var to = Path.Combine(worktree, ".factory", "attachments");
        if (Directory.Exists(to)) Directory.Delete(to, true);
        if (!HasAttachments(description) || !Directory.Exists(AttachmentsOf(repo))) return;
        Directory.CreateDirectory(to);
        foreach (var f in Directory.EnumerateFiles(AttachmentsOf(repo))) File.Copy(f, Path.Combine(to, Path.GetFileName(f)));
    }

    static bool Inside(string path, string repo) => (Path.GetFullPath(path) + Path.DirectorySeparatorChar).StartsWith(Path.TrimEndingDirectorySeparator(Path.GetFullPath(repo)) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    public static CaseSet Read(CasesRequest r, bool fresh = false)
    {
        var set = new CaseSet([], [], [], 0, []);
        var ignored = 0;
        if (!string.IsNullOrWhiteSpace(r.Cover)) 
        {
            Gherkin(r.Cover, "the tests to cover", set);
            // A test sheet without Gherkin: each test becomes a scenario, which the factory can follow.
            if (set.Cover.Count == 0)
                set.Cover.AddRange(Sheet(r.Cover).Tests.Select(t => (t.Name, $"Scenario: {t.Name}\n  When the software receives `{t.Input}`\n  Then it answers `{t.Expected}`")));
        }
        if (!string.IsNullOrWhiteSpace(r.Hidden)) Lines(r.Hidden, set, fresh, r.Command?.Contains("{file}") == true);
        if (r.Files is { Count: > 0 }) Attached(r.Files, set);
        if (r.Folder?.Trim().Trim('"') is { Length: > 0 } folder) Folder(folder, r.Repo, set, ref ignored);
        foreach (var twice in set.Cover.GroupBy(c => Key(c.Name)).Where(g => g.Count() > 1)) set.Problems.Add($"Two tests to cover have the same name: \"{twice.First().Name}\".");
        return set with { Ignored = ignored };
    }

    // ---------- cases to cover: in the ticket ----------

    static string Key(string s) => Regex.Replace(s.Replace("`", "").Trim(), @"\s+", " ").ToLowerInvariant();

    /// <summary>The ticket, with the cases to cover word for word. Text without any scenario is kept as it is: it cannot be followed case by case.</summary>
    public static string Describe(string description, CasesRequest? r)
    {
        if (r is null) return description;
        var set = Read(r);
        var free = !string.IsNullOrWhiteSpace(r.Cover) && !r.Cover.Split('\n').Any(l => Scenario.IsMatch(l)) ? Sheet(r.Cover) is { Tests.Count: > 0 } sheet ? string.Join('\n', sheet.Others) : r.Cover.Trim() : "";
        var all = string.Join("\n\n", new[] { free }.Concat(set.Cover.Select(c => c.Text)).Where(t => t != ""));
        // The hidden tests are secret, the way they start the software is not: without it the agent could build another interface.
        var run = set.Hidden.Count == 0 || string.IsNullOrWhiteSpace(r.Command) ? "" : $"\n\n## How the software is run\n\n`{r.Command.Trim()}`, from the root of the repository. "
            + (r.Command.Contains("{file}") ? "`{file}` is the path of an input file. " : set.Hidden.Any(c => c.Stdin is not null) ? "The input comes on standard input. " : "") + (r.Command.Contains("{args}") ? "`{args}` are the arguments. " : "")
            + (set.Hidden.Any(c => c.Rule is not null) ? "An accepted input ends with exit code 0, a rejected one with another code." : "");
        return description.Trim() + run + (all == "" ? "" : $"\n\n{Heading}\n\n{all}");
    }

    static List<string> Asked(FactoryRun run)
    {
        var at = run.Description.IndexOf(Heading, StringComparison.OrdinalIgnoreCase);
        return at < 0 ? [] : [.. run.Description[(at + Heading.Length)..].Split('\n').Where(l => !Examples.IsMatch(l)).Select(l => Scenario.Match(l.Trim().TrimStart('#', '-', '*', ' '))).Where(m => m.Success).Select(m => m.Groups[1].Value)];
    }

    /// <summary>The cases of the user that the spec forgot, null if they are all there.</summary>
    public static string? Problem(FactoryRun run, string folder)
    {
        var asked = Asked(run);
        if (asked.Count == 0) return null;
        var spec = Trace.Scenarios(folder).Select(s => Key(s.Name)).ToHashSet();
        if (spec.Count == 0) return null;
        // A comment on the page that names the case can drop it.
        var missing = asked.Where(n => !spec.Contains(Key(n)) && !Key(run.UserRemarks).Contains(Key(n))).ToList();
        return missing.Count == 0 ? null : $"The user gave these acceptance tests in the ticket, under \"{Heading[3..]}\". Each one must be a scenario of the spec with exactly the same name and the same values, source \"ticket\". Missing:\n"
            + string.Join('\n', missing.Select(n => $"- {n}"));
    }

    public static string Guide(FactoryRun run) => Asked(run).Count is > 0 and var n
        ? $"The ticket gives {n} acceptance test(s) of the customer. Each one becomes a scenario with exactly the same name and the same values, source \"ticket\". They win over your own ideas: if two of them contradict each other, ask the user.\n" : "";

    public static int Covered(FactoryRun run) => Asked(run).Count;

    // ---------- hidden cases: outside the repo ----------

    internal static string FileOf(string repo) => Path.Combine(Store.DefaultHome, "holdouts", Store.KeyOf(repo) + ".json");

    /// <summary>factory.json wins: it is versioned with the project. Otherwise, what was given on the page.</summary>
    public static async Task<HiddenCases?> Load(string repo, FactoryConfig? cfg)
    {
        if (cfg?.Holdout is not { } h) return File.Exists(FileOf(repo)) ? JsonSerializer.Deserialize<HiddenCases>(await File.ReadAllTextAsync(FileOf(repo)), Json.Options) : null;
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var file = Path.GetFullPath(h.Cases.StartsWith("~/") ? Path.Combine(home, h.Cases[2..]) : h.Cases, repo);
        if (Inside(file, repo)) throw new FactoryException("The hidden cases must be stored outside the repo, otherwise the agent can read them.");
        if (!File.Exists(file)) throw new FactoryException($"Hidden cases not found: {file}");
        var cases = JsonSerializer.Deserialize<List<HoldoutCase>>(await File.ReadAllTextAsync(file), Json.Options)!;
        return cases.Count == 0 ? throw new FactoryException("The file of hidden cases is empty.") : new(h.Command, cases);
    }

    /// <summary>Checks what was typed, records what the current software answers where no result is given, and stores the cases. fresh: the software does not exist yet.</summary>
    public static async Task Save(string repo, CasesRequest r, bool fresh)
    {
        var set = Read(r with { Repo = repo }, fresh);
        if (set.Problems.Count > 0) throw new FactoryException(string.Join('\n', set.Problems));
        var file = FileOf(repo);
        // The messages shown to the agent belong to one ticket.
        var shown = r.Files?.Where(f => f.Shown).ToList() ?? [];
        if (Directory.Exists(AttachmentsOf(repo))) Directory.Delete(AttachmentsOf(repo), true);
        if (shown.Count > 0) Directory.CreateDirectory(AttachmentsOf(repo));
        foreach (var f in shown) await File.WriteAllTextAsync(Path.Combine(AttachmentsOf(repo), f.Name), f.Content);
        // A folder of the same name may have existed before: its cases are not those of the new software.
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        if (r.Clear || fresh) File.Delete(file);
        var old = r.Clear || fresh ? null : await Load(repo, null);
        var command = r.Command?.Trim() is { Length: > 0 } c ? c : old?.Command ?? "";
        if (set.Hidden.Count == 0 && (old is null || command == old.Command)) return;
        if (command == "") throw new FactoryException("Give the command that runs the software on a hidden test.");
        var cases = set.Hidden.ToList();
        var blank = cases.Where(x => x.Expected is null).ToList();
        if (blank.Count > 0 && fresh) throw new FactoryException($"The software does not exist yet, so its results cannot be recorded. Give the expected result of: {string.Join(", ", blank.Take(5).Select(x => x.Name))}");
        if (blank.Count > 0)
        {
            // The first run may build, and print it.
            await Run(command, blank[0], repo, default);
            for (var i = 0; i < cases.Count; i++)
                if (cases[i].Expected is null)
                {
                    var now = await Run(command, cases[i], repo, default);
                    if (now.Code is 126 or 127 or 9009) throw new FactoryException($"The command does not start: {now.Output.Trim()}");
                    cases[i] = cases[i] with { Expected = now.Output, Exit = now.Code };
                }
        }
        var names = cases.Select(x => x.Name).ToHashSet();
        await File.WriteAllTextAsync(file, JsonSerializer.Serialize(new HiddenCases(command, [.. (old?.Cases ?? []).Where(x => !names.Contains(x.Name)), .. cases]), Json.Options));
    }

    static async Task<ExecResult> Run(string command, HoldoutCase c, string folder, CancellationToken ct)
    {
        string? input = null;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        stop.CancelAfter(TimeSpan.FromSeconds(60));
        try
        {
            if (command.Contains("{file}")) await File.WriteAllTextAsync(input = Path.Combine(Path.GetTempPath(), $"case-{Guid.NewGuid():N}"), c.Stdin ?? "", ct);
            var line = command.Contains("{args}") || c.Args == "" ? command.Replace("{args}", c.Args) : $"{command} {c.Args}";
            return await Shell.Command(line.Replace("{file}", $"\"{input}\""), folder, null, stop.Token, input is null ? c.Stdin : null);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return new(-1, "No answer after 60 seconds."); }
        finally { if (input is not null) File.Delete(input); }
    }

    /// <summary>
    /// `dotnet run` looks at the whole project before each start: over a second per test. Built once, the program starts in a few hundredths.
    /// null: another command, or a project whose launch settings `dotnet run` would apply.
    /// </summary>
    static async Task<string?> Built(string command, string folder, CancellationToken ct)
    {
        var m = Regex.Match(command.Trim(), @"^dotnet run(?<quiet> --no-launch-profile)? --project (?<p>""[^""]+""|[^\s""]+)(?<quiet> --no-launch-profile)? -- ?(?<args>.*)$");
        if (!m.Success) return null;
        var project = Path.Combine(folder, m.Groups["p"].Value.Trim('"'));
        var root = Directory.Exists(project) ? project : Path.GetDirectoryName(project)!;
        if (!m.Groups["quiet"].Success && File.Exists(Path.Combine(root, "Properties", "launchSettings.json"))) return null;
        if (!(await Shell.Command($"dotnet build {m.Groups["p"].Value} -v quiet --nologo", folder, null, ct)).Ok) return null;
        var target = await Shell.Command($"dotnet msbuild {m.Groups["p"].Value} -getProperty:TargetPath", folder, null, ct);
        var dll = target.Output.Trim();
        return target.Ok && dll.EndsWith(".dll") && File.Exists(dll) && File.Exists(Path.ChangeExtension(dll, ".runtimeconfig.json")) ? $"dotnet \"{dll}\" {m.Groups["args"].Value}".TrimEnd() : null;
    }

    static string Normalize(string s) => s.Replace("\r\n", "\n").Trim();
    static string ResultsOf(Store store, FactoryRun run) => Path.Combine(store.Dir(run), "hidden-results.json");

    public static async Task<List<CaseResult>> Results(Store store, FactoryRun run) =>
        File.Exists(ResultsOf(store, run)) ? JsonSerializer.Deserialize<List<CaseResult>>(await File.ReadAllTextAsync(ResultsOf(store, run)), Json.Options)! : [];

    /// <summary>Replays every hidden case. The agent learns only how many fail; the page shows the detail to the user.</summary>
    public static async Task<Check> Replay(Store store, FactoryRun run, HiddenCases h, CancellationToken ct)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        List<CaseResult> all = [];
        var command = await Built(h.Command, store.Worktree(run), ct) ?? h.Command;
        foreach (var c in h.Cases)
        {
            var one = await Judged(command, c);
            // The shortcut must never be the cause of a failure: the command of the user has the last word, for this test and the next ones.
            if (!one.Ok && command != h.Command && await Judged(h.Command, c) is { Ok: true } real) (one, command) = (real, h.Command);
            all.Add(one);
        }
        async Task<CaseResult> Judged(string with, HoldoutCase c)
        {
            var r = await Run(with, c, store.Worktree(run), ct);
            string Shown(string s, int? code) => Normalize(s) + (c.Exit is null ? "" : $" (exit {code})");
            return c.Rule is null
                ? new(c.Name, c.Args, Normalize(r.Output) == Normalize(c.Expected) && (c.Exit is null || c.Exit == r.Code), Shown(c.Expected, c.Exit), Shown(r.Output, r.Code))
                // A command that does not start, never answers or crashes is not a rejection.
                : new(c.Name, c.Args, c.Rule == "accepted" ? r.Code == 0 : r.Code is not (0 or -1 or 126 or 127 or 9009 or 134 or 139 or -532462766), c.Rule, $"{(r.Code == 0 ? "accepted" : "rejected")} (exit {r.Code}) {Normalize(r.Output)}");
        }
        await File.WriteAllTextAsync(ResultsOf(store, run), JsonSerializer.Serialize(all, Json.Options), ct);
        var conditional = all.Count(x => !x.Ok && run.WaiverOf(x.Name) is not null);
        var failed = all.Count(x => !x.Ok) - conditional;
        var passed = all.Count - failed - conditional;
        store.Log(run, $"{(failed == 0 ? "✔" : "✘")} hidden acceptance tests: {passed}/{all.Count}");
        return new($"hidden acceptance tests {passed}/{all.Count}{(conditional == 0 ? "" : $" ({conditional} accepted with a condition)")}", failed == 0, sw.Elapsed.TotalSeconds, failed == 0 ? "" :
            $"{failed} of {all.Count} hidden acceptance tests of the customer fail. They are hidden on purpose: do not look for them. Re-read the spec and look for boundaries, rounding and invalid input you missed. If the code already follows the spec, say so to the user: they see the detail on the page.");
    }

    /// <summary>The user accepts a test that is not met, with their reason. It no longer blocks, and it stays in the evidence.</summary>
    public static async Task Waive(Store store, FactoryRun run, List<string> scenarios, WaiverRequest w, string by)
    {
        if (string.IsNullOrWhiteSpace(w.Reason)) throw new FactoryException("Write the condition or the reason: it stays in the test report.");
        var hidden = (await Results(store, run)).FindIndex(r => r.Name == w.Test);
        if (hidden < 0 && !scenarios.Contains(w.Test)) throw new FactoryException("This test does not exist in this ticket.");
        run.Waivers.RemoveAll(x => x.Test == w.Test);
        // The report goes into the repo: it must not reveal a hidden test to the next agent.
        run.Waivers.Add(new(w.Test, hidden < 0 ? w.Test : $"Hidden acceptance test {hidden + 1}", w.Reason.Trim(), by, DateTimeOffset.Now));
        store.Save(run);
    }

    /// <summary>What the agent must know of the tests accepted as they are.</summary>
    public static string Waived(FactoryRun run, List<string> scenarios) => run.Waivers.Where(w => scenarios.Contains(w.Test)).ToList() is { Count: > 0 } list
        ? "The user accepted these scenarios with a condition, although they are not met. Do not work on them any more, and remove your test if it fails:\n" + string.Join('\n', list.Select(w => $"- \"{w.Test}\": {w.Reason}")) + "\n\n" : "";

    /// <summary>The command that runs the software, when it can be guessed. Empty: the user writes it.</summary>
    public static string Suggest(string? template, string? name, string? repo)
    {
        const string Net = "dotnet run --no-launch-profile --project {0} -- {{args}}";
        if (repo is null)
        {
            var pkg = Regex.Replace((name ?? "").ToLowerInvariant(), "[^a-z0-9]+", "_").Trim('_');
            return template switch { "console" => string.Format(Net, $"src/{name}"), "python" => $"python -m {pkg} {{args}}", "node" => "node --no-warnings --experimental-strip-types src/index.ts {args}", "go" => "go run . {args}", "rust" => "cargo run -q -- {args}", _ => "" };
        }
        if (!Directory.Exists(repo)) return "";
        if (File.Exists(Path.Combine(repo, "go.mod"))) return "go run . {args}";
        if (File.Exists(Path.Combine(repo, "Cargo.toml"))) return "cargo run -q -- {args}";
        var apps = Directory.EnumerateFiles(repo, "*.csproj", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, MaxRecursionDepth = 5 })
            .Where(f => File.ReadAllText(f) is var x && x.Contains("<OutputType>Exe", StringComparison.OrdinalIgnoreCase) && !x.Contains("Microsoft.NET.Test.Sdk") && !x.Contains("Sdk.Web")).ToList();
        return apps.Count == 1 ? string.Format(Net, Path.GetRelativePath(repo, Path.GetDirectoryName(apps[0])!).Replace('\\', '/') is var p && p.Contains(' ') ? $"\"{p}\"" : p) : "";
    }
}
