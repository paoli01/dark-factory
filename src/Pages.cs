namespace ForwardFactory;

/// <summary>The pages of the interface, seen from the `factory` command that runs alongside.</summary>
public static class Pages
{
    public static string Port => Environment.GetEnvironmentVariable("FORWARD_FACTORY_PORT") ?? "5199";

    /// <summary>
    /// Opens the ticket in the browser when it is the user's turn, once per decision: a chat model may forget to give the link.
    /// </summary>
    public static void Show(FactoryRun run, string decision, string page)
    {
        if (run.Shown.Contains(decision) || Environment.GetEnvironmentVariable("FORWARD_FACTORY_NO_BROWSER") is not null) return;
        run.Shown.Add(decision);
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(page) { UseShellExecute = true })?.Dispose(); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or PlatformNotSupportedException) { }
    }

    /// <summary>The address of the ticket, null if the interface is not open: a dead link would be worse than no link.</summary>
    public static async Task<string?> Ticket(string id)
    {
        // No proxy: the company's has no business with a local address.
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(2) };
        try
        {
            using var r = await http.GetAsync($"http://127.0.0.1:{Port}/api/review/{id}");
            return r.IsSuccessStatusCode ? $"http://127.0.0.1:{Port}/?spec={id}" : null;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException) { return null; }
    }
}
