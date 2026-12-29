using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;

namespace ForwardFactory;

/// <summary>
/// Chosen engine and API keys. The engine is written by setup.ps1 in settings.json.
/// The keys are encrypted; on Windows, only the account that entered them can read them back (DPAPI).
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
        if (e.KeyVariable is null) throw new FactoryException($"{e.Label} does not take an API key.");
        PrivateDirectory(Path.Combine(store.Home, "keys"));
        File.WriteAllText(KeyFile(e), _protector.Protect(key));
    }

    public void DeleteKey(Engine e) => File.Delete(KeyFile(e));

    /// <summary>Variables to give to the CLI. The key never goes through an argument: everyone can read the process list.</summary>
    public Dictionary<string, string> Environment(Engine e)
    {
        if (e.KeyVariable is null || !HasKey(e)) return [];
        try { return new() { [e.KeyVariable] = _protector.Unprotect(File.ReadAllText(KeyFile(e))) }; }
        catch (System.Security.Cryptography.CryptographicException)
        {
            throw new FactoryException($"The key saved for {e.Label} cannot be read. Enter it again in Installation.");
        }
    }

    public static void PrivateDirectory(string path)
    {
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(path);
        else Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }
}
