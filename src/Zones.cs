using System.IO.Enumeration;

namespace DarkFactory;

/// <summary>Color : « green » (libre), « yellow » (seulement avec un golden master), « red » (interdit à l'agent). La première règle qui correspond l'emporte.</summary>
public record Zone(string Path, string Color, string? Golden = null);

public static class Zones
{
    public static Zone? Of(FactoryConfig cfg, string file) => cfg.Zones.FirstOrDefault(z => FileSystemName.MatchesSimpleExpression(z.Path.Replace("**", "*"), file));

    public static Check? Verify(FactoryConfig cfg, string repo, IEnumerable<string> changed)
    {
        if (cfg.Zones.Count == 0) return null;
        List<string> bad = [];
        foreach (var f in changed.Where(f => !f.StartsWith("openspec/")))
        {
            var zone = Of(cfg, f);
            var color = zone?.Color ?? cfg.DefaultZone;
            if (color == "red") bad.Add($"{f}: red zone, reserved to humans. Undo this change, or stop and tell the user why the ticket needs it.");
            else if (color == "yellow" && !(zone?.Golden is { } g && Directory.Exists(Path.Combine(repo, g)) && Directory.EnumerateFileSystemEntries(Path.Combine(repo, g)).Any()))
                bad.Add($"{f}: yellow zone without a golden master. The current behaviour must be pinned first, in a safety-net ticket.");
        }
        return new("zones", bad.Count == 0, 0, string.Join('\n', bad));
    }
}
