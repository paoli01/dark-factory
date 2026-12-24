using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;

namespace DarkFactory;

/// <summary>
/// Moteur choisi et clés API. Le moteur est écrit par setup.ps1 dans settings.json.
/// Les clés sont chiffrées ; sous Windows, seul le compte qui les a saisies peut les relire (DPAPI).
/// </summary>
public class Settings(Store store, IDataProtectionProvider protection)
{
    readonly IDataProtector _protector = protection.CreateProtector("api-keys");
    string KeyFile(Engine e) => Path.Combine(store.Home, "keys", e.Id + ".key");

    public string? Engine
    {
        get
        {
            var file = Path.Combine(store.Home, "settings.json");
            if (!File.Exists(file)) return null;
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(file));
                return doc.RootElement.TryGetProperty("engine", out var e) ? e.GetString() : null;
            }
            catch (JsonException) { return null; }
        }
    }

    public bool HasKey(Engine e) => File.Exists(KeyFile(e));

    public void SaveKey(Engine e, string key)
    {
        if (e.KeyVariable is null) throw new FactoryException($"{e.Label} ne prend pas de clé API.");
        PrivateDirectory(Path.Combine(store.Home, "keys"));
        File.WriteAllText(KeyFile(e), _protector.Protect(key));
    }

    public void DeleteKey(Engine e) => File.Delete(KeyFile(e));

    /// <summary>Variables à donner au CLI. La clé ne passe jamais en argument : la liste des processus est lisible par tous.</summary>
    public Dictionary<string, string> Environment(Engine e)
    {
        if (e.KeyVariable is null || !HasKey(e)) return [];
        try { return new() { [e.KeyVariable] = _protector.Unprotect(File.ReadAllText(KeyFile(e))) }; }
        catch (System.Security.Cryptography.CryptographicException)
        {
            throw new FactoryException($"La clé enregistrée pour {e.Label} est illisible. Ressaisis-la dans Installation.");
        }
    }

    public static void PrivateDirectory(string path)
    {
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(path);
        else Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }
}
