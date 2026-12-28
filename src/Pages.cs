namespace DarkFactory;

/// <summary>Les pages de l'interface, vues depuis la commande `factory` qui tourne à côté.</summary>
public static class Pages
{
    public static string Port => Environment.GetEnvironmentVariable("DARK_FACTORY_PORT") ?? "5199";

    /// <summary>L'adresse du ticket, null si l'interface n'est pas ouverte : un lien mort serait pire que pas de lien.</summary>
    public static async Task<string?> Ticket(string id)
    {
        // Sans proxy : celui de l'entreprise n'a rien à faire d'une adresse locale.
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(2) };
        try
        {
            using var r = await http.GetAsync($"http://127.0.0.1:{Port}/api/review/{id}");
            return r.IsSuccessStatusCode ? $"http://127.0.0.1:{Port}/?spec={id}" : null;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException) { return null; }
    }
}
