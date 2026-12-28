using System.Diagnostics;

namespace DarkFactory;

/// <summary>Repo : null = outils seulement. Demo = crée le repo de démo.</summary>
public record SetupRequest(string? Engine, string? Key, string? Repo, bool Demo, string? GitName, string? GitEmail, bool New = false, string? Proxy = null, string? NoProxy = null);

/// <summary>L'installation depuis l'interface. Tout le travail est dans setup.ps1 : un seul chemin à maintenir.</summary>
public class Setup(Store store, Settings settings)
{
    readonly Lock _gate = new();
    readonly List<string> _log = [];
    bool _running;
    bool? _ok;
    string? _engine;
    bool _repo;
    SetupRequest? _last;

    public object State { get { lock (_gate) return new { running = _running, ok = _ok, engine = _engine, repo = _repo, target = _last is null ? null : _last.Demo ? "demo" : _last.New ? "new" : _last.Repo is null ? "none" : "repo", path = _last?.Repo, log = string.Join('\n', _log) }; } }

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
        if (!r.Demo && !r.New && r.Repo is not null && !Directory.Exists(r.Repo)) throw new FactoryException($"Dossier introuvable : {r.Repo}");
        var script = Path.Combine(System.Environment.GetEnvironmentVariable("DARK_FACTORY_ROOT") ?? "", "setup.ps1");
        if (!File.Exists(script)) throw new FactoryException("setup.ps1 introuvable. Lance l'application par « Dark Factory.cmd » ou start.ps1.");

        r = r with { Proxy = CleanProxy(r.Proxy) };
        lock (_gate)
        {
            if (_running) throw new FactoryException("Une installation est déjà en cours.");
            _running = true; _ok = null; _engine = engine?.Id ?? Engines.Ide; _repo = r.Demo || r.Repo is not null; _log.Clear();
            _last = r;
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
                List<string> args = ["-NoProfile", "-ExecutionPolicy", "Bypass", "-File", script, "-Engine", engine?.Id ?? Engines.Ide, "-InstallMissing"];
                if (r.Demo) args.Add("-Demo");
                else if (r.Repo is not null) args.AddRange(["-RepoPath", Path.GetFullPath(r.Repo)]);
                if (r.New) args.Add("-New");
                if (r.Proxy is { Length: > 0 }) args.AddRange(["-Proxy", r.Proxy]);
                if (r.Proxy is { Length: > 0 } && r.NoProxy?.Trim() is { Length: > 0 } except) args.AddRange(["-NoProxy", except]);
                var shell = OperatingSystem.IsWindows() ? "powershell.exe" : "pwsh";
                var result = await Shell.Exec(new(shell, []), args, store.Home, Log, CancellationToken.None, engine is null ? null : settings.Environment(engine));
                if (result.Code == 127) Log(result.Output);
                ok = result.Ok;
                if (r.Proxy is not null) UseProxy(r.Proxy, r.NoProxy);
                RefreshPath();
            }
            catch (Exception ex) { Log(ex is FactoryException ? ex.Message : ex.ToString()); }
            finally
            {
                lock (_gate) { _running = false; _ok = ok; }
                store.Publish(new("", "setup-end", ""));
            }
        });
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
