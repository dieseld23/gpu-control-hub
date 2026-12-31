namespace Hub.Core;

/// <summary>The "Start when I sign in" switch: a shortcut in the user's Startup folder that starts the hub hidden
/// in the tray, with the data folder and port only when they aren't the defaults.</summary>
public static class SignInStart
{
    public static string ShortcutPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Startup), "GPU control hub.lnk");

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
