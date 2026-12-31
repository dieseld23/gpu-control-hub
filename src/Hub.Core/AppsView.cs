namespace Hub.Core;

/// <summary>The Apps page's line under an app's name: what it is using now (usingNow: "This PC (detail)" per turn), then
/// what the app said about itself when it registered.</summary>
public static class AppsView
{
    public static string Line(AppInfo? a, DateTimeOffset now, IReadOnlyCollection<string>? systems = null, IReadOnlyList<string>? usingNow = null)
    {
        if (a is null) return "not registered";
        var bits = new List<string>();
        if (usingNow is { Count: > 0 }) bits.Add("now on " + string.Join(", ", usingNow));
        if (a.About.Length > 0) bits.Add(a.About);
        if (a.Kinds.Count > 0) bits.Add("kinds: " + string.Join(", ", a.Kinds.Select(Kind)));
        if (a.Machines.Count > 0) bits.Add("machines: " + string.Join(", ", a.Machines.Select(m => systems is null || systems.Contains(m, StringComparer.OrdinalIgnoreCase) ? m : m + " (not a system)")));
        if (a.Services is { Count: > 0 } sv) bits.Add("services: " + string.Join(", ", sv.Select(s => $"{s.Unit} on {s.Machine}")));
        bits.Add("seen " + Ago(now - a.LastSeen, a.LastSeen));
        return string.Join(" | ", bits);
    }

    private static string Kind(AppKind k)
    {
        var notes = new[] { k.Background ? "background" : null, k.OwnOrder ? "own order" : null }.OfType<string>().ToList();
        return notes.Count == 0 ? k.Kind : $"{k.Kind} ({string.Join(", ", notes)})";
    }

    private static string Ago(TimeSpan t, DateTimeOffset at) =>
        t.TotalMinutes < 1 ? "just now"
        : t.TotalHours < 1 ? $"{(int)t.TotalMinutes} min ago"
        : t.TotalHours < 48 ? $"{(int)t.TotalHours} h ago"
        : at.ToString("d MMM", System.Globalization.CultureInfo.InvariantCulture);
}
