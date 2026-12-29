using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace ForwardFactory;

public record Event(string RunId, string Type, string Data);

/// <summary>State on disk (~/.forward-factory): no database, everything can be read and deleted by hand.</summary>
public class Store
{
    readonly ConcurrentDictionary<string, FactoryRun> _runs = new();
    readonly ConcurrentDictionary<Guid, Channel<Event>> _listeners = new();
    readonly Lock _io = new();

    public string Home { get; } = DefaultHome;
    public static string DefaultHome { get; } = Environment.GetEnvironmentVariable("FORWARD_FACTORY_HOME")
        ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".forward-factory");

    readonly string _area;

    /// <summary>area: "runs" for tickets from the interface, "ide" for those from the chat and "clarify" for an idea being refined, which live in the open repo.</summary>
    public Store(string area = "runs")
    {
        _area = area;
        Directory.CreateDirectory(Path.Combine(Home, area));
        foreach (var file in Directory.EnumerateFiles(Path.Combine(Home, area), "run.json", SearchOption.AllDirectories))
        {
            var run = JsonSerializer.Deserialize<FactoryRun>(File.ReadAllText(file), Json.Options)!;
            if (run.BaseBranch == Pipeline.OldSetupBranch) run.BaseBranch = Pipeline.SetupBranch;
            _runs[run.Id] = run;
            if (area == "runs" && run.Status is (RunStatus.Running or RunStatus.Queued))
            {
                run.Status = RunStatus.Stopped;
                run.Error = "Interrupted when the application stopped.";
                Save(run);
            }
        }
    }

    public IEnumerable<FactoryRun> Runs => _runs.Values.OrderByDescending(r => r.CreatedAt);
    public FactoryRun? Get(string id) => _runs.GetValueOrDefault(id);
    public string Dir(FactoryRun r) => Path.Combine(Home, _area, r.Id);
    public string Worktree(FactoryRun r) => _area != "runs" ? r.Repo : Path.Combine(Home, "wt", r.Id);
    public string LogFile(FactoryRun r) => Path.Combine(Dir(r), "journal.log");

    /// <summary>A name for what is kept about a repo outside of it.</summary>
    public static string KeyOf(string repo)
    {
        var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(repo)).Replace('\\', '/');
        if (OperatingSystem.IsWindows()) path = path.ToLowerInvariant();
        return $"{Path.GetFileName(path)}-{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path)))[..8].ToLowerInvariant()}";
    }

    public string[] Repos()
    {
        var file = Path.Combine(Home, "repos.txt");
        return File.Exists(file) ? [.. File.ReadAllLines(file).Select(l => l.Trim()).Where(Directory.Exists).Distinct()] : [];
    }

    public void Save(FactoryRun run)
    {
        run.Clock();
        _runs[run.Id] = run;
        string json;
        lock (_io)
        {
            json = JsonSerializer.Serialize(run, Json.Options);
            Directory.CreateDirectory(Dir(run));
            File.WriteAllText(Path.Combine(Dir(run), "run.json"), json);
        }
        Publish(new(run.Id, "run", json));
    }

    public void Log(FactoryRun run, string line)
    {
        lock (_io) File.AppendAllText(LogFile(run), line + "\n");
        // The steps of a check, for the page: not the output of each tool.
        if (line.Length > 0 && "▶✔✘⚠".Contains(line[0])) Activity.Add(Dir(run), line);
        Publish(new(run.Id, "log", line));
    }

    public void Publish(Event e) { foreach (var c in _listeners.Values) c.Writer.TryWrite(e); }

    public (Guid, ChannelReader<Event>) Subscribe()
    {
        var channel = Channel.CreateBounded<Event>(new BoundedChannelOptions(5000) { FullMode = BoundedChannelFullMode.DropOldest });
        var id = Guid.NewGuid();
        _listeners[id] = channel;
        return (id, channel.Reader);
    }

    public void Unsubscribe(Guid id) => _listeners.TryRemove(id, out _);
}
