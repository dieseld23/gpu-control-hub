namespace Hub.Core;

/// <summary>Words the window shows in Settings and on the Apps page; here so tests can check them (WinUI can't be unit-tested).</summary>
public static class WindowText
{
    /// <summary>The title bar's subtitle: how many machines are in use now, and PC Game mode while it is on.</summary>
    public static string Status(int inUse, bool gameMode) =>
        (inUse == 0 ? "nothing in use" : $"{inUse} in use") + (gameMode ? " - PC Game mode" : "");

    /// <summary>The window's title on the taskbar and in Alt+Tab, and the tray icon's words.</summary>
    public static string TitleWith(string status) => "AI Control Hub - " + status;

    public const string SetupButton = "Setup command";

    public const string NoKeyYet = "This PC has no ssh key yet. Make one in PowerShell (press Enter at each question), then press Setup command on this system to see its setup command:";

    /// <summary>Check offers "Show setup command" when it couldn't connect (not set up yet) or a problem names the command.</summary>
    public static bool OfferSetup(SystemCheck c) => !c.Reached || c.Problems.Any(p => p.Contains("setup command"));

    public const string QuitConfirm = "Apps can't ask for this PC or your systems until the hub starts again, and each ssh shortcut goes back to its "
        + "system's first network address. (The X and minimize only hide this window in the tray.)";

    public static string RemoveAppConfirm(string app) =>
        $"{app} is removed from the hub. If it registers or asks for a machine again (normally at its next start), it comes back at the bottom of the list.";

    /// <summary>The log line for a message box the window couldn't show (it was waiting behind another box when the hub
    /// quit, or showing it failed), so what it said isn't lost.</summary>
    public static string NotShown(string title, string text)
    {
        var said = string.Join(" ", text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        return $"couldn't show the message \"{title}\"" + (said.Length > 0 ? $": {said}" : "");
    }

    /// <summary>What a Stop box says will end: the names of the turn's programs (names: "" when none of its process ids
    /// runs) and its services (units). names null: still being looked up (an ssh round trip on a Linux system, up to 3 s
    /// when it is off) - the box opens at once with the services and says so; the names follow when they arrive.</summary>
    public static string StopsText(string? names, IEnumerable<string> units)
    {
        var parts = names is null ? units.Append("looking up program names...") : units.Prepend(names);
        var all = string.Join(", ", parts.Where(x => x.Length > 0));
        return all.Length > 0 ? $"This stops: {all}" : "This tells the app to stop (it gave no programs to end).";
    }

    /// <summary>The labels in the address rows' drop-down, best-known first.</summary>
    public static readonly IReadOnlyList<string> NetworkLabels = new[] { "Ethernet", "Wi-Fi", "VPN", "Other" };

    /// <summary>A row's drop-down: the list, plus the row's own label when it isn't in it (a system saved before the
    /// list, like "Network").</summary>
    public static IReadOnlyList<string> LabelsFor(string? label) =>
        string.IsNullOrWhiteSpace(label) || NetworkLabels.Contains(label.Trim()) ? NetworkLabels : NetworkLabels.Append(label.Trim()).ToList();

    /// <summary>The address rows of the Add and Edit boxes (a label picked, an address typed), best first, into network
    /// addresses. A row with no address is skipped; null and why when a row has no label or more than one address, or
    /// no row has an address.</summary>
    public static IReadOnlyList<NetAddress>? FromRows(IEnumerable<(string Label, string Address)> rows, out string? why)
    {
        var list = new List<NetAddress>();
        foreach (var (label, address) in rows)
        {
            var a = (address ?? "").Trim();
            if (a.Length == 0) continue;
            if (a.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length > 1) { why = $"\"{a}\": one address per row"; return null; }
            if (string.IsNullOrWhiteSpace(label)) { why = $"{a}: pick a label for it (Ethernet, Wi-Fi...)"; return null; }
            list.Add(new NetAddress(label.Trim(), a));
        }
        if (list.Count == 0) { why = "add at least one network address, like Ethernet 192.0.2.20"; return null; }
        why = null;
        return list;
    }

    public static string NetworksText(IReadOnlyList<NetAddress> nets) => string.Join("\r", nets.Select(n => $"{n.Label} {n.Address}"));   // the text box's own line break
}
