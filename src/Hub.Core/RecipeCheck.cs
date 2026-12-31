using System.Text.RegularExpressions;

namespace Hub.Core;

/// <summary>Stop recipes are only pids and (on a Linux system) user units, and never name a protected program.</summary>
public static partial class RecipeCheck
{
    public const int MaxPids = 20, MaxUnits = 10;

    private static readonly HashSet<string> PcProtected = new(StringComparer.OrdinalIgnoreCase)
    {
        "system", "idle", "registry", "smss", "csrss", "wininit", "winlogon", "services", "lsass", "svchost",
        "explorer", "dwm", "sihost", "fontdrvhost",
    };
    private static readonly HashSet<string> LinuxProtected = new(StringComparer.OrdinalIgnoreCase)
    {
        "systemd", "init", "sshd", "sshd-session", "dbus-daemon", "Xorg", "gnome-shell",
    };

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9@._-]{0,79}$")]   // not a leading dash: systemctl would read it as an option
    private static partial Regex UnitName();

    public static bool IsProtected(Machine m, string name)
    {
        var n = name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name;
        return m == Machine.Pc ? PcProtected.Contains(n) : LinuxProtected.Contains(n);
    }

    /// <summary>null = the recipe is fine; otherwise why it is refused. offline: the latest reading says the Linux system
    /// doesn't answer - its program names are not looked up (an ssh that would only wait out its limit); they are checked
    /// again when the stop is carried out.</summary>
    public static async Task<string?> Check(Machine m, StopRecipe? r, IProcessNames names, int ownPid, bool offline = false)
    {
        if (r is null) return null;
        var pids = r.Pids ?? Array.Empty<int>();
        var units = r.Units ?? Array.Empty<string>();
        if (pids.Length > MaxPids) return $"a stop recipe takes at most {MaxPids} pids";
        if (pids.Any(p => p <= 1)) return "pid 0 and 1 are protected";
        if (units.Length > 0 && m == Machine.Pc) return "units only work on a Linux system";
        if (units.Length > MaxUnits) return $"a stop recipe takes at most {MaxUnits} units";
        var bad = units.FirstOrDefault(u => u is null || !UnitName().IsMatch(u));
        if (units.Length > 0 && bad is not null || units.Any(u => u is null)) return $"bad unit name: {bad}";
        if (m == Machine.Pc && pids.Contains(ownPid)) return "the hub itself is protected";
        if (pids.Length == 0 || (offline && m != Machine.Pc)) return null;
        IReadOnlyDictionary<int, string> found;
        try { found = await names.Names(m, pids); }
        catch (Exception) when (m != Machine.Pc) { return null; }   // checked again when it is stopped
        var prot = found.Values.FirstOrDefault(n => IsProtected(m, n));
        return prot is null ? null : $"{prot} is protected";
    }
}
