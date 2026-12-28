using System.Diagnostics;

namespace DarkFactory;

/// <summary>Repo : null = outils seulement.</summary>
public record SetupRequest(string? Engine, string? Key, string? Repo, string? GitName, string? GitEmail, bool New = false, string? Proxy = null, string? NoProxy = null, string? Template = null, TicketRequest? Ticket = null);

/// <summary>L'installation depuis l'interface. Tout le travail est dans setup.ps1 : un seul chemin à maintenir.</summary>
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

    public object State { get { lock (_gate) return new { running = _running, ok = _ok, engine = _engine, repo = _repo, asked = _asked, ready = _ready, log = string.Join('\n', _log) }; } }

    public void Start(SetupRequest r)
    {
        var key = r.Key?.Trim();
        if (key == "") key = null;
        var ide = r.Engine == Engines.Ide;
        if (ide) key = null;
        var engine = ide ? null : r.Engine is { Length: > 0 } id ? Engines.Get(id)
            : key is null ? throw new FactoryException("Choisis un moteur ou colle une clé API.")
            : Engines.FromKey(key) ?? throw new FactoryException("Clé non reconnue. Choisis le moteur auquel elle correspond.");
        if (r.Repo is not null && !Path.IsPathFullyQualified(r.Repo)) throw new FactoryException("Donne le chemin complet du dossier.");
        // Un dossier existant est jugé par setup.ps1, qui reprend une installation interrompue.
        if (r.New && r.Repo is null) throw new FactoryException("Donne le dossier du projet à créer.");
        if (!r.New && r.Repo is not null && !Directory.Exists(r.Repo)) throw new FactoryException($"Dossier introuvable : {r.Repo}");
        var script = Path.Combine(Environment.GetEnvironmentVariable("DARK_FACTORY_ROOT") ?? "", "setup.ps1");
        if (!File.Exists(script)) throw new FactoryException("setup.ps1 introuvable. Lance l'application par « Dark Factory.cmd » ou start.ps1.");

        r = r with { Proxy = CleanProxy(r.Proxy) };
        lock (_gate)
        {
            if (_running) throw new FactoryException("Une installation est déjà en cours.");
            _running = true; _ok = null; _engine = engine?.Id ?? Engines.Ide; _repo = r.Repo is not null; _log.Clear();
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

    // ---------- un ticket, et le projet qui va avec ----------

    static string Profile => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    /// <summary>Où créer un nouveau logiciel : à côté du dernier repo préparé.</summary>
    public string Workspace => store.Repos().FirstOrDefault() is { } last
        ? Path.GetDirectoryName(Path.GetFullPath(last))! : Path.Combine(Profile, "source", "repos");

    /// <summary>Repo prêt : le ticket est posé tout de suite. Sinon le projet est créé ou équipé d'abord, et null est renvoyé : la suite est dans State.</summary>
    public async Task<TicketReady?> Ask(TicketRequest t)
    {
        if (!engines.IdeMode && engines.Current() is null) throw new FactoryException("Aucun agent installé. Ouvre Installation.");
        if (t.Intent == "new" && string.IsNullOrWhiteSpace(t.Title)) t = t with { Title = $"Première version de {t.Name?.Trim()}" };
        if (string.IsNullOrWhiteSpace(t.Title) || string.IsNullOrWhiteSpace(t.Description)) throw new FactoryException("Il faut un titre et une description.");
        var repo = t.Intent switch { "new" => NewRepo(t), "change" or "safety" => Existing(t.Repo), _ => throw new FactoryException("Choisis ce que tu veux faire.") };

        if (Directory.Exists(repo)) await Pipeline.LeaveSetupBranch(repo);
        if (await Prepared(repo))
        {
            if (t.Intent == "new") throw new FactoryException($"{repo} existe déjà. Change le nom, ou choisis « Logiciel existant ».");
            var (exe, docker, ci) = await Outputs(repo);
            if ((exe || !t.Exe) && (docker || !t.Docker) && (ci || !t.Ci)) return await Write(t, repo);
            // Les sorties demandées s'ajoutent sur la branche de départ, pas sur celle d'un ticket fini.
            if (engines.IdeMode) await Ide.Free(repo, t.SetAside);
        }
        if (t.Intent == "new") Directory.CreateDirectory(Path.GetDirectoryName(repo)!);
        Start(new(engines.IdeMode ? Engines.Ide : engines.Current()!.Id, null, repo, null, null, t.Intent == "new", Template: t.Template, Ticket: t));
        return null;
    }

    async Task<TicketReady> Write(TicketRequest t, string repo)
    {
        var kind = t.Intent switch { "new" => TicketKind.NewSoftware, "safety" => TicketKind.SafetyNet, _ => TicketKind.Feature };
        if (t.Exe) t = t with { Description = t.Description!.Trim() + "\n\nLivraison : un exécutable autonome, produit dans dist/, qui marche sans rien installer à côté." };
        if (t.Docker) t = t with { Description = t.Description!.Trim() + "\n\nLivraison : un Dockerfile. Placé à la racine, il construit et démarre le logiciel, avec ses dépendances et sans aucun secret. Une application web écoute sur le port 8080." };
        var done = t.Merge ? await Finished(repo) : null;
        if (engines.IdeMode)
        {
            // WriteTicket remet le repo sur sa branche de départ : la fusion vient après.
            var prompt = await Ide.WriteTicket(new(repo, t.Title!, t.Description!, kind, t.AllowTestChanges, t.SetAside));
            if (done is not null) await Pipeline.Merge(done, repo);
            return new(repo, t.Title!, prompt, null);
        }
        if (done is not null) await Pipeline.Merge(done, repo);
        return new(repo, t.Title!, null, pipeline.Create(new(repo, t.Title!, t.Description!, kind, t.AllowTestChanges)).Id);
    }

    /// <summary>Les sorties que ce repo produit déjà.</summary>
    public async Task<(bool Exe, bool Docker, bool Ci)> Outputs(string repo)
    {
        var config = (await Shell.Git(repo, "show", "HEAD:factory.json")).Output.Replace(" ", "");
        return (config.Contains("\"name\":\"executable\""), config.Contains("\"requires\":\"docker\""), (await Shell.Git(repo, "cat-file", "-e", "HEAD:.github/workflows/dark-factory.yml")).Ok);
    }

    /// <summary>Regardé une fois : sans Docker, le Dockerfile est livré mais pas vérifié ici.</summary>
    public Task<bool> DockerRuns { get; } = Task.Run(async () => { try { return (await Shell.Exec(new("docker", []), ["info"], Path.GetTempPath(), null, new CancellationTokenSource(8000).Token)).Ok; } catch (OperationCanceledException) { return false; } });

    /// <summary>Un ticket fini dont le travail manquerait au suivant.</summary>
    public Task<FactoryRun?> Finished(string repo) => Pipeline.Unmerged(engines.IdeMode ? new Store("ide").Runs : store.Runs, repo);

    /// <summary>Tout ce dont l'usine a besoin est commité. Elle part du dernier commit, pas des fichiers du disque.</summary>
    public async Task<bool> Prepared(string repo)
    {
        if (!Directory.Exists(repo)) return false;
        string[] needed = ["factory.json", "openspec/config.yaml", .. engines.IdeMode ? new[] { ".github/agents/dark-factory.agent.md", ".github/agents/dark-factory-goldfish.agent.md", ".github/prompts/dark-factory.prompt.md" } : []];
        foreach (var f in needed)
            if (!(await Shell.Git(repo, "cat-file", "-e", "HEAD:" + f)).Ok) return false;
        return true;
    }

    static string NewRepo(TicketRequest t)
    {
        var name = t.Name?.Trim() ?? "";
        if (!System.Text.RegularExpressions.Regex.IsMatch(name, @"^[A-Za-z][A-Za-z0-9_.-]*$") || name.EndsWith('.')) throw new FactoryException("Nom du logiciel : des lettres sans accent, des chiffres, « . », « - » ou « _ », sans espace, en commençant par une lettre.");
        if (!Path.IsPathFullyQualified(t.Parent?.Trim() ?? "")) throw new FactoryException("Donne le chemin complet du dossier où créer le logiciel.");
        return Path.GetFullPath(Path.Combine(t.Parent!.Trim(), name));
    }

    static string Existing(string? repo)
    {
        repo = repo?.Trim().Trim('"') ?? "";
        if (!Path.IsPathFullyQualified(repo)) throw new FactoryException("Donne le chemin complet du dossier du logiciel.");
        return Directory.Exists(repo) ? Path.TrimEndingDirectorySeparator(Path.GetFullPath(repo)) : throw new FactoryException($"Dossier introuvable : {repo}");
    }

    /// <summary>null : ne rien changer. « none » : retirer le proxy.</summary>
    static string? CleanProxy(string? proxy)
    {
        proxy = proxy?.Trim();
        if (proxy is null or "none") return proxy;
        if (proxy == "") return "none";
        if (!proxy.Contains("://")) proxy = "http://" + proxy;
        return Uri.TryCreate(proxy, UriKind.Absolute, out var u) && u.Scheme is "http" or "https" && u.Host != "" ? proxy
            : throw new FactoryException("Proxy illisible. Forme attendue : http://hote:port");
    }

    /// <summary>setup.ps1 pose les variables de l'utilisateur. Ce processus, lancé avant, les prend pour les agents qu'il démarre.</summary>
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

    /// <summary>Un outil fraîchement installé n'est pas dans le PATH de ce processus, lancé avant lui.</summary>
    static void RefreshPath()
    {
        if (!OperatingSystem.IsWindows()) return;
        string? Read(EnvironmentVariableTarget t) => Environment.GetEnvironmentVariable("Path", t);
        Environment.SetEnvironmentVariable("Path", string.Join(';',
            new[] { Read(EnvironmentVariableTarget.Machine), Read(EnvironmentVariableTarget.User), Environment.GetEnvironmentVariable("Path") }
                .SelectMany(p => (p ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries)).Distinct(StringComparer.OrdinalIgnoreCase)));
    }

    /// <summary>La connexion par compte a besoin d'une vraie console : on en ouvre une, elle se ferme à la fin.</summary>
    public static void Login(Engine engine)
    {
        var tool = engine.Find() ?? throw new FactoryException($"{engine.Label} n'est pas encore installé. Lance l'installation d'abord.");
        if (!OperatingSystem.IsWindows())
            throw new FactoryException($"Ouvre un terminal et lance : {string.Join(' ', [engine.Id, .. engine.LoginArgs])}");
        var psi = new ProcessStartInfo { FileName = tool.File, UseShellExecute = true, WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) };
        foreach (var a in tool.Head.Concat(engine.LoginArgs)) psi.ArgumentList.Add(a);
        Process.Start(psi);
    }
}
