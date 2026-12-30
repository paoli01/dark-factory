using System.Diagnostics;

namespace ForwardFactory;

/// <summary>Repo: null = tools only.</summary>
public record SetupRequest(string? Engine, string? Key, string? Repo, string? GitName, string? GitEmail, bool New = false, string? Proxy = null, string? NoProxy = null, string? Template = null, TicketRequest? Ticket = null);

/// <summary>Installation from the interface. All the work is in setup.ps1: a single path to maintain.</summary>
public class Setup(Store store, Settings settings, Engines engines, Pipeline pipeline)
{
    readonly Lock _gate = new();
    readonly List<string> _log = [];
    bool _running;
    bool? _ok;
    string? _engine;
    bool _repo;
    TicketRequest? _asked;
    TicketReady? _ready;
    DateTimeOffset _since;

    public object State { get { lock (_gate) return new { running = _running, ok = _ok, engine = _engine, repo = _repo, asked = _asked, ready = _ready, since = _since, log = string.Join('\n', _log) }; } }

    public void Start(SetupRequest r)
    {
        var key = r.Key?.Trim();
        if (key == "") key = null;
        var ide = r.Engine == Engines.Ide;
        if (ide) key = null;
        var engine = ide ? null : r.Engine is { Length: > 0 } id ? Engines.Get(id)
            : key is null ? throw new FactoryException("Choose an engine or paste an API key.")
            : Engines.FromKey(key) ?? throw new FactoryException("Key not recognized. Choose the engine it belongs to.");
        if (r.Repo is not null && !Path.IsPathFullyQualified(r.Repo)) throw new FactoryException("Give the full path of the folder.");
        // An existing folder is judged by setup.ps1, which resumes an interrupted installation.
        if (r.New && r.Repo is null) throw new FactoryException("Give the folder of the project to create.");
        if (!r.New && r.Repo is not null && !Directory.Exists(r.Repo)) throw new FactoryException($"Folder not found: {r.Repo}");
        var script = Path.Combine(Environment.GetEnvironmentVariable("FORWARD_FACTORY_ROOT") ?? "", "setup.ps1");
        if (!File.Exists(script)) throw new FactoryException("setup.ps1 not found. Start the application with 'Forward Factory.cmd' or start.ps1.");

        r = r with { Proxy = CleanProxy(r.Proxy) };
        lock (_gate)
        {
            if (_running) throw new FactoryException("An installation is already running.");
            _running = true; _since = DateTimeOffset.Now; _ok = null; _engine = engine?.Id ?? Engines.Ide; _repo = r.Repo is not null; _log.Clear();
            _asked = r.Ticket;
            _ready = null;
        }
        _ = Task.Run(async () =>
        {
            var ok = false;
            try
            {
                if (key is not null && engine is not null) settings.SaveKey(engine, key);
                if (r is { GitName.Length: > 0, GitEmail.Length: > 0 })
                {
                    await Shell.GitOk(store.Home, "config", "--global", "user.name", r.GitName);
                    await Shell.GitOk(store.Home, "config", "--global", "user.email", r.GitEmail);
                }
                List<string> args = ["-NoProfile", "-ExecutionPolicy", "Bypass", "-File", script, "-Engine", engine?.Id ?? Engines.Ide];
                args.Add(r.Ticket is null ? "-InstallMissing" : "-RepoOnly");
                if (r.Repo is not null) args.AddRange(["-RepoPath", Path.GetFullPath(r.Repo)]);
                if (r.New) { args.AddRange(["-New", "-Template", r.Template ?? "classlib"]); if (r.Ticket?.Framework is { Length: > 0 } f) args.AddRange(["-Framework", f]); }
                if (r.Ticket?.Build?.Trim() is { Length: > 0 } build) args.AddRange(["-Build", build]);
                if (r.Ticket?.Test?.Trim() is { Length: > 0 } test) args.AddRange(["-Test", test]);
                if (r.Ticket is { Exe: true }) args.Add("-Exe");
                if (r.Ticket is { Docker: true }) args.Add("-Docker");
                if (r.Ticket is { Ci: true }) args.Add("-Ci");
                if (r.Ticket is not null && !r.New) args.Add("-Commit");
                if (r.Proxy is { Length: > 0 }) args.AddRange(["-Proxy", r.Proxy]);
                if (r.Proxy is { Length: > 0 } && r.NoProxy?.Trim() is { Length: > 0 } except) args.AddRange(["-NoProxy", except]);
                var shell = OperatingSystem.IsWindows() ? "powershell.exe" : "pwsh";
                var result = await Shell.Exec(new(shell, []), args, store.Home, Log, CancellationToken.None, engine is null ? null : settings.Environment(engine));
                if (result.Code == 127) Log(result.Output);
                ok = result.Ok;
                if (r.Proxy is not null) UseProxy(r.Proxy, r.NoProxy);
                RefreshPath();
                if (ok && r.Ticket is not null)
                {
                    ok = false;
                    var ready = await Write(r.Ticket, r.Repo!);
                    lock (_gate) _ready = ready;
                    ok = true;
                }
            }
            catch (Exception ex) { Log(ex is FactoryException ? ex.Message : ex.ToString()); }
            finally
            {
                lock (_gate) { _running = false; _ok = ok; }
                store.Publish(new("", "setup-end", ""));
            }
        });
    }

    // ---------- a ticket, and the project that goes with it ----------

    static string Profile => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    /// <summary>Where to create new software: next to the last prepared repo.</summary>
    public string Workspace => store.Repos().FirstOrDefault() is { } last
        ? Path.GetDirectoryName(Path.GetFullPath(last))! : Path.Combine(Profile, "source", "repos");

    /// <summary>Repo ready: the ticket is written right away. Otherwise the project is created or equipped first, and null is returned: the rest is in State.</summary>
    public async Task<TicketReady?> Ask(TicketRequest t)
    {
        if (t.Engine is { Length: > 0 }) Choose(t.Engine);
        if (!engines.IdeMode && engines.Current() is null) throw new FactoryException("No agent chosen. Open Installation.");
        if (t.Intent == "new" && string.IsNullOrWhiteSpace(t.Title)) t = t with { Title = $"First version of {t.Name?.Trim()}" };
        if (string.IsNullOrWhiteSpace(t.Title) || string.IsNullOrWhiteSpace(t.Description)) throw new FactoryException("A title and a description are required.");
        var repo = t.Intent switch { "new" => NewRepo(t), "change" or "safety" => Existing(t.Repo), _ => throw new FactoryException("Choose what you want to do.") };

        if (Clarification.Open(repo) is { } idea) throw new FactoryException($"An idea is still being refined in this software: '{idea.Ticket.Title}'. Open it in the menu, then finish or discard it.");
        if (Directory.Exists(repo)) await Pipeline.LeaveSetupBranch(repo);
        var prepared = await Prepared(repo);
        if (t.Intent != "new" && await Blocked(repo, prepared, engines.IdeMode) is { } b)
            throw new FactoryException(string.Join(' ', new[] { b.Files.Length > 0 ? $"{b.Files.Length} file(s) not committed in this software: {string.Join(", ", b.Files.Take(5))}. Commit or stash them." : "", b.Branch is null ? "" : $"It is on the branch of a ticket, {b.Branch}. Switch to the main branch." }.Where(x => x != "")));
        // Read before anything starts: a page that needs a sign-in is said now, not after the project is prepared.
        await Context.Save(repo, t.Context);
        if (t.Cases is not null && !(prepared && t.Intent == "new"))
        {
            // A result is recorded from the software as it is today, not from the work of an open ticket.
            if (prepared && engines.IdeMode && TestCases.Read(t.Cases).Hidden.Count > 0) await Ide.Free(repo, t.SetAside);
            await TestCases.Save(repo, t.Cases, t.Intent == "new");
        }
        if (prepared)
        {
            if (t.Intent == "new") throw new FactoryException($"{repo} already exists. Change the name, or choose 'Existing software'.");
            var (exe, docker, ci) = await Outputs(repo);
            if ((exe || !t.Exe) && (docker || !t.Docker) && (ci || !t.Ci) && (!engines.IdeMode || HasCommand)) return await Write(t, repo);
            // The requested outputs are added on the starting branch, not on the branch of a finished ticket.
            if (engines.IdeMode) await Ide.Free(repo, t.SetAside);
        }
        if (t.Intent == "new") Directory.CreateDirectory(Path.GetDirectoryName(repo)!);
        Start(new(engines.IdeMode ? Engines.Ide : engines.Current()!.Id, null, repo, null, null, t.Intent == "new", Template: t.Template, Ticket: t));
        return null;
    }

    /// <summary>
    /// What would stop a ticket on existing software, all at once and before it starts: the files not committed, and the branch when it is the one of a ticket.
    /// Main: the branch to go back to, null when there is none. null: nothing in the way.
    /// </summary>
    public static async Task<Blockage?> Blocked(string repo, bool prepared, bool ide)
    {
        if (!(await Shell.Git(repo, "rev-parse", "--git-dir")).Ok) return null;
        var branch = (await Shell.Git(repo, "symbolic-ref", "--short", "-q", "HEAD")).Output.Trim();
        var ticket = branch.StartsWith("factory/");
        if (prepared)
        {
            // A CLI works in a copy taken from the last commit. In the IDE, an open ticket is set aside with its files, and a finished one leaves its branch by itself.
            if (!ide || await Ide.OpenTicket(repo) is not null) return null;
            ticket = ticket && new Store("ide").Get(branch["factory/".Length..]) is null;
        }
        var files = await Uncommitted(repo);
        return files.Length == 0 && !ticket ? null : new(files, ticket ? branch : null, await MainOf(repo));
    }

    static async Task<string[]> Uncommitted(string repo) =>
        [.. (await Shell.GitOk(repo, "-c", "core.quotePath=false", "status", "--porcelain", "--no-renames", "-uall", "-z")).Split('\0', StringSplitOptions.RemoveEmptyEntries).Select(l => l.TrimStart()).Select(l => l[(l.IndexOf(' ') + 1)..].Trim())];

    /// <summary>The same rule as setup.ps1.</summary>
    static async Task<string?> MainOf(string repo)
    {
        var origin = (await Shell.Git(repo, "symbolic-ref", "--short", "-q", "refs/remotes/origin/HEAD")).Output.Trim();
        foreach (var b in new[] { origin.StartsWith("origin/") ? origin["origin/".Length..] : "", "main", "master" })
            if (b != "" && (await Shell.Git(repo, "rev-parse", "-q", "--verify", "refs/heads/" + b)).Ok) return b;
        return null;
    }

    /// <summary>The work in progress of the user goes on a new branch, that they name. Nothing is pushed, and the branch they were on does not move.</summary>
    public static async Task SaveWork(SaveWorkRequest r)
    {
        var repo = Existing(r.Repo);
        var branch = r.Branch?.Trim() ?? "";
        if (branch == "" || branch.StartsWith('-') || !(await Shell.Git(repo, "check-ref-format", "--branch", branch)).Ok) throw new FactoryException("This branch name is not valid: no spaces, for example work/payment.");
        if (branch.StartsWith("factory/") || branch.StartsWith("forward-factory/")) throw new FactoryException("Names in factory/ and forward-factory/ are kept for the factory. Choose another one.");
        if ((await Shell.Git(repo, "rev-parse", "-q", "--verify", "refs/heads/" + branch)).Ok) throw new FactoryException($"The branch {branch} already exists. Choose another name.");
        var files = await Uncommitted(repo);
        if (files.Length > 0 && string.IsNullOrWhiteSpace(r.Message)) throw new FactoryException("Write the message of the commit.");
        if (files.Where(f => Context.HoldsSecret(Path.Combine(repo, f))).ToList() is { Count: > 0 } secrets)
            throw new FactoryException($"Not committed, a secret would enter the Git history: {string.Join(", ", secrets.Take(5))}. Add it to .gitignore, or commit it yourself if it is not one.");
        var main = r.FromMain ? await MainOf(repo) ?? throw new FactoryException("The main branch was not found.") : null;

        var from = (await Shell.Git(repo, "symbolic-ref", "--short", "-q", "HEAD")).Output.Trim();
        await Shell.GitOk(repo, "switch", "-q", "-c", branch);
        if (files.Length > 0)
        {
            var done = await Shell.Git(repo, "-c", "core.safecrlf=false", "add", "-A");
            if (done.Ok) done = await Shell.Git(repo, "commit", "-q", "-m", r.Message!.Trim());
            if (!done.Ok)
            {
                // A hook or a missing identity: everything goes back to where it was.
                await Shell.Git(repo, "reset", "-q");
                if (from != "" && (await Shell.Git(repo, "switch", "-q", from)).Ok) await Shell.Git(repo, "branch", "-q", "-D", branch);
                throw new FactoryException($"Git refused the commit, nothing was changed:\n{done.Output.Trim()}");
            }
        }
        if (main is not null) await Shell.GitOk(repo, "switch", "-q", main);
        // Read by setup.ps1: the ticket starts from this branch, and not from the main one.
        else await Shell.GitOk(repo, "config", "forward-factory.start", branch);
    }

    /// <summary>The `factory` command that the IDE chat calls. Missing when only a CLI was installed: the preparation adds it.</summary>
    static bool HasCommand => File.Exists(Path.Combine(Store.DefaultHome, "bin", "ForwardFactory.dll"));

    /// <summary>The agent of the last ticket of this software. One that failed before writing a spec proves nothing: its agent may be blocked.</summary>
    public string? AgentOf(string repo) => Path.IsPathFullyQualified(repo)
        ? store.Runs.Concat(new Store("ide").Runs).Where(r => Store.KeyOf(r.Repo) == Store.KeyOf(repo) && !(r.SpecCommit == "" && r.Status is RunStatus.Failed or RunStatus.Stopped))
            .MaxBy(r => r.CreatedAt)?.Engine
        : null;

    void Choose(string id)
    {
        if (id == settings.Engine) return;
        if (id != Engines.Ide && Engines.Get(id).Find() is null) throw new FactoryException($"{Engines.LabelOf(id)} is not installed. Open Installation, or choose another agent.");
        lock (_gate)
        {
            if (_running) throw new FactoryException("An installation is already running.");
            settings.Choose(id);
        }
    }

    /// <summary>The repo is ready, the ticket is not: the agent questions the user first.</summary>
    async Task<TicketReady> Refine(TicketRequest t, string repo)
    {
        // The agent reads the code the ticket will start from.
        var done = t.Merge ? await Finished(repo) : null;
        if (engines.IdeMode) await Ide.Free(repo, t.SetAside); else await Pipeline.ExcludeFactoryDir(repo);
        if (done is not null) await Pipeline.Merge(done, repo);
        var id = Store.KeyOf(repo);
        Clarification.Discard(id);
        // A finished ticket would pass for this one.
        File.Delete(Path.Combine(Directory.CreateDirectory(Path.Combine(repo, ".factory")).FullName, "ticket.md"));
        new Clarification
        {
            Id = id, Repo = repo, Engine = engines.IdeMode ? Engines.Ide : engines.Current()!.Id, Tail = TestCases.Describe("", t.Cases), Context = Context.Describe(repo, t.Context),
            Ticket = t with { Cases = null, Refine = null, Merge = false, SetAside = false },
        }.Save();
        Context.AttachTo(repo, Context.Describe(repo, t.Context));
        if (!engines.IdeMode) Clarification.Think(id, settings);
        return new(repo, t.Title!, engines.IdeMode ? Prompts.ClarifyChat : null, null, id);
    }

    public void Answer(Clarification c, ClarifyAnswer a) { c.Reply(a); if (c.Engine != Engines.Ide) Clarification.Think(c.Id, settings); }
    public void Retry(Clarification c) { c.Error = null; c.Save(); if (c.AgentTurn && c.Engine != Engines.Ide) Clarification.Think(c.Id, settings); }

    /// <summary>The user is done refining: the ticket is written with what they said and accepted, and starts.</summary>
    public async Task<TicketReady> Accept(Clarification c, List<int>? accepted)
    {
        // Another ticket may have chosen another agent since: the idea ends with the one that refined it.
        Choose(c.Engine);
        var ready = await Write(c.Ticket with { Description = c.Compose(accepted) }, c.Repo, c.Tail);
        // The page shows it again if it is reloaded before the chat has started.
        lock (_gate) if (_ready?.ClarifyId == c.Id) _ready = ready;
        var taken = c.ChatWaits;
        c.Done = true;
        c.Prompt = ready.Prompt;
        c.Save();
        return ready with { Taken = taken };
    }

    async Task<TicketReady> Write(TicketRequest t, string repo, string tail = "")
    {
        if (t.Refine == true) return await Refine(t, repo);
        if (t.Refine == false) t = t with { Description = t.Description!.Trim() + "\n\nClarification: ignored" };
        var kind = t.Intent switch { "new" => TicketKind.NewSoftware, "safety" => TicketKind.SafetyNet, _ => TicketKind.Feature };
        if (!string.IsNullOrWhiteSpace(t.Reference)) t = t with { Description = t.Description!.Trim() + "\n\nReference: " + t.Reference.Trim().ReplaceLineEndings(" ") };
        if (t.Exe) t = t with { Description = t.Description!.Trim() + "\n\nDelivery: a self-contained executable, produced in dist/, that runs without installing anything alongside." };
        if (t.Docker) t = t with { Description = t.Description!.Trim() + "\n\nDelivery: a Dockerfile. Placed at the root, it builds and starts the software, with its dependencies and without any secret. A web application listens on port 8080." };
        // Before the acceptance tests, which run to the end of the ticket.
        t = t with { Description = TestCases.Describe(t.Description!.Trim() + Context.Describe(repo, t.Context), t.Cases) + tail };
        var done = t.Merge ? await Finished(repo) : null;
        if (engines.IdeMode)
        {
            // WriteTicket puts the repo back on its starting branch: the merge comes after.
            var prompt = await Ide.WriteTicket(new(repo, t.Title!, t.Description!, kind, t.AllowTestChanges, t.SetAside));
            if (done is not null) await Pipeline.Merge(done, repo);
            TestCases.Attach(repo, repo, t.Description!);
            Context.AttachTo(repo, t.Description!);
            return new(repo, t.Title!, prompt, null);
        }
        if (done is not null) await Pipeline.Merge(done, repo);
        return new(repo, t.Title!, null, pipeline.Create(new(repo, t.Title!, t.Description!, kind, t.AllowTestChanges)).Id);
    }

    /// <summary>The outputs this repo already produces.</summary>
    public async Task<(bool Exe, bool Docker, bool Ci)> Outputs(string repo)
    {
        var config = (await Shell.Git(repo, "show", "HEAD:factory.json")).Output.Replace(" ", "");
        return (config.Contains("\"name\":\"executable\""), config.Contains("\"requires\":\"docker\""), (await Shell.Git(repo, "cat-file", "-e", "HEAD:.github/workflows/forward-factory.yml")).Ok);
    }

    /// <summary>Checked once: without Docker, the Dockerfile is delivered but not verified here.</summary>
    public Task<bool> DockerRuns { get; } = Task.Run(async () => { try { return (await Shell.Exec(new("docker", []), ["info"], Path.GetTempPath(), null, new CancellationTokenSource(8000).Token)).Ok; } catch (OperationCanceledException) { return false; } });

    /// <summary>A finished ticket whose work would be missing from the next one.</summary>
    public Task<FactoryRun?> Finished(string repo, bool? ide = null) => Pipeline.Unmerged(ide ?? engines.IdeMode ? new Store("ide").Runs : store.Runs, repo);

    /// <summary>Everything the factory needs is committed. It starts from the last commit, not from the files on disk.</summary>
    public async Task<bool> Prepared(string repo, bool? ide = null)
    {
        if (!Directory.Exists(repo)) return false;
        string[] needed = ["factory.json", "openspec/config.yaml", .. ide ?? engines.IdeMode ? new[] { ".github/agents/forward-factory.agent.md", ".github/agents/forward-factory-goldfish.agent.md", ".github/prompts/forward-factory.prompt.md" } : []];
        foreach (var f in needed)
            if (!(await Shell.Git(repo, "cat-file", "-e", "HEAD:" + f)).Ok) return false;
        return true;
    }

    static string NewRepo(TicketRequest t)
    {
        var name = t.Name?.Trim() ?? "";
        if (!System.Text.RegularExpressions.Regex.IsMatch(name, @"^[A-Za-z][A-Za-z0-9_.-]*$") || name.EndsWith('.')) throw new FactoryException("Software name: unaccented letters, digits, '.', '-' or '_', no spaces, starting with a letter.");
        if (!Path.IsPathFullyQualified(t.Parent?.Trim() ?? "")) throw new FactoryException("Give the full path of the folder where the software will be created.");
        return Path.GetFullPath(Path.Combine(t.Parent!.Trim(), name));
    }

    static string Existing(string? repo)
    {
        repo = repo?.Trim().Trim('"') ?? "";
        if (!Path.IsPathFullyQualified(repo)) throw new FactoryException("Give the full path of the software's folder.");
        return Directory.Exists(repo) ? Path.TrimEndingDirectorySeparator(Path.GetFullPath(repo)) : throw new FactoryException($"Folder not found: {repo}");
    }

    /// <summary>null: change nothing. "none": remove the proxy.</summary>
    static string? CleanProxy(string? proxy)
    {
        proxy = proxy?.Trim();
        if (proxy is null or "none") return proxy;
        if (proxy == "") return "none";
        if (!proxy.Contains("://")) proxy = "http://" + proxy;
        return Uri.TryCreate(proxy, UriKind.Absolute, out var u) && u.Scheme is "http" or "https" && u.Host != "" ? proxy
            : throw new FactoryException("Unreadable proxy. Expected form: http://host:port");
    }

    /// <summary>setup.ps1 sets the user's variables. This process, started before, takes them for the agents it starts.</summary>
    static void UseProxy(string proxy, string? except)
    {
        var on = proxy != "none";
        foreach (var v in new[] { "HTTP_PROXY", "HTTPS_PROXY" }) Environment.SetEnvironmentVariable(v, on ? proxy : null);
        string[] local = ["localhost", "127.0.0.1"];
        Environment.SetEnvironmentVariable("NO_PROXY", on
            ? string.Join(',', local.Concat((except ?? "").Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)).Distinct()) : null);
    }

    void Log(string line)
    {
        lock (_gate) _log.Add(line);
        store.Publish(new("", "setup", line));
    }

    /// <summary>A freshly installed tool is not in the PATH of this process, which started before it.</summary>
    static void RefreshPath()
    {
        if (!OperatingSystem.IsWindows()) return;
        string? Read(EnvironmentVariableTarget t) => Environment.GetEnvironmentVariable("Path", t);
        Environment.SetEnvironmentVariable("Path", string.Join(';',
            new[] { Read(EnvironmentVariableTarget.Machine), Read(EnvironmentVariableTarget.User), Environment.GetEnvironmentVariable("Path") }
                .SelectMany(p => (p ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries)).Distinct(StringComparer.OrdinalIgnoreCase)));
    }

    /// <summary>Account sign-in needs a real console: one is opened, it closes at the end.</summary>
    public static void Login(Engine engine)
    {
        var tool = engine.Find() ?? throw new FactoryException($"{engine.Label} is not installed yet. Run the installation first.");
        if (!OperatingSystem.IsWindows())
            throw new FactoryException($"Open a terminal and run: {string.Join(' ', [engine.Id, .. engine.LoginArgs])}");
        var psi = new ProcessStartInfo { FileName = tool.File, UseShellExecute = true, WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) };
        foreach (var a in tool.Head.Concat(engine.LoginArgs)) psi.ArgumentList.Add(a);
        Process.Start(psi);
    }
}
