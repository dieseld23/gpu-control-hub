namespace Hub.Core;

/// <summary>The "Start when I sign in" switch: a shortcut in the user's Startup folder that starts the hub hidden
/// in the tray, with the data folder and port only when they aren't the defaults.</summary>
public static class SignInStart
{
    public static string ShortcutPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Startup), "AI Control Hub.lnk");

    /// <summary>The shortcut's name before the hub was called AI Control Hub (2027-01): renamed, so the switch still finds it
    /// and the hub isn't started twice.</summary>
    public static void TakeOverOldName(string? shortcut = null)
    {
        var now = shortcut ?? ShortcutPath;
        var old = Path.Combine(Path.GetDirectoryName(now)!, "GPU control hub.lnk");
        try
        {
            if (!File.Exists(old)) return;
            if (File.Exists(now)) File.Delete(old); else File.Move(old, now);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* it still starts the hub; tried again at the next start */ }
    }

    public static string Arguments(HubConfig c)
    {
        var a = "--minimized";
        if (!string.Equals(Path.GetFullPath(c.DataDir).TrimEnd('\\'), Path.GetFullPath(HubConfig.DefaultDataDir).TrimEnd('\\'),
                StringComparison.OrdinalIgnoreCase))
            a += $" --data \"{(c.DataDir.EndsWith('\\') ? c.DataDir.TrimEnd('\\') is { Length: > 2 } t ? t : c.DataDir + "." : c.DataDir)}\"";   // never \\" (Windows reads it as a quote)
        if (c.Port != HubConfig.DefaultPort) a += $" --port {c.Port}";
        return a;
    }
}
