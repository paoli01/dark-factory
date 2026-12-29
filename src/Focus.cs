using System.Diagnostics;
using System.Runtime.InteropServices;

namespace ForwardFactory;

/// <summary>
/// The conversation happens on the page: sending a message to the IDE must not put the IDE in front of it.
/// VS Code has no option for that, so the window the user was in gets the focus back. Windows only: elsewhere, nothing is done.
/// </summary>
public static class Focus
{
    [DllImport("user32.dll")] static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(nint window);
    [DllImport("user32.dll")] static extern bool IsWindow(nint window);
    [DllImport("user32.dll")] static extern bool ShowWindowAsync(nint window, int command);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(nint window, out uint process);
    [DllImport("user32.dll")] static extern bool AttachThreadInput(uint from, uint to, bool attach);
    [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
    const int Minimize = 6;

    /// <summary>To call just before the IDE is launched. It watches for a few seconds, then leaves the windows alone.</summary>
    public static void Keep()
    {
        if (!OperatingSystem.IsWindows()) return;
        var page = GetForegroundWindow();
        if (page == 0 || IsIde(page)) return;
        _ = Task.Run(async () =>
        {
            try
            {
                var (end, calm, given) = (DateTime.UtcNow.AddSeconds(25), DateTime.MaxValue, 0);
                while (DateTime.UtcNow < end && IsWindow(page))
                {
                    await Task.Delay(150);
                    var front = GetForegroundWindow();
                    // A new window can take the focus twice, when it opens then when the chat does. After that, it is the user who goes there.
                    if (front == 0 || front == page || !IsIde(front)) { if (DateTime.UtcNow > calm) return; continue; }
                    if (++given > 3) return;
                    GiveBack(page, front);
                    calm = DateTime.UtcNow.AddSeconds(4);
                }
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or InvalidOperationException) { }
        });
    }

    static void GiveBack(nint page, nint ide)
    {
        // Windows refuses the focus to a program in the background, unless it shares the input of the window in front.
        var (mine, theirs) = (GetCurrentThreadId(), GetWindowThreadProcessId(ide, out _));
        var shared = AttachThreadInput(mine, theirs, true);
        SetForegroundWindow(page);
        if (shared) AttachThreadInput(mine, theirs, false);
        // Refused all the same: minimized, the IDE leaves its place to the window behind it.
        if (GetForegroundWindow() == ide) ShowWindowAsync(ide, Minimize);
    }

    static bool IsIde(nint window)
    {
        GetWindowThreadProcessId(window, out var id);
        try { using var p = Process.GetProcessById((int)id); return p.ProcessName is var n && (n.Equals("Code", StringComparison.OrdinalIgnoreCase) || n.StartsWith("Code - ", StringComparison.OrdinalIgnoreCase)); }
        catch (ArgumentException) { return false; }
    }
}
