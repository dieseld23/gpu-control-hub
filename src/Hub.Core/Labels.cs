using System.Text.RegularExpressions;

namespace Hub.Core;

/// <summary>What a turn is, in words, each thing said once. Apps name themselves, the machine and the job's kind in what they send
/// ("echo-tests: Echo: scene build", by "Echo session on atlas"), but the card's title and the log line say those already. The one
/// rule for the cards, the waiting line, the log and busy answers. GET /state keeps the texts as the app sent them.</summary>
public static class Labels
{
    private const RegexOptions Opts = RegexOptions.CultureInvariant | RegexOptions.IgnoreCase;
    private static readonly Regex Word = new(@"[\p{L}\p{N}_.]+", Opts), Cuts = new(@"[():,]|\s-\s", Opts), Spaces = new(@"\s+", Opts),
        LongNumber = new(@"(?<![\p{L}\p{N}_])\d{5,}(?![\p{L}\p{N}_])", Opts),   // a program's id, a moment: tells the reader nothing
        SeatPid = new(@"^seat\.js pid$", Opts);   // seat.js names itself so when its caller gave no name

    /// <summary>The job, and who of the app runs it where that adds something: "scene build (lab session)"; "" when neither says
    /// anything. here: the machine's key and shown name.</summary>
    public static string What(string app, string? by, string detail, IReadOnlyList<AppInfo> apps, params string[] here)
    {
        var job = Job(app, detail, apps, here);
        var who = Who(app, by, job, apps, here);
        return job.Length == 0 ? who : who.Length == 0 ? job : $"{job} ({who})";
    }

    /// <summary>"App", or "App (who)" where who runs it adds something to the job - for a text that doesn't show the job.</summary>
    public static string AppAndWho(string app, string? by, string detail, IReadOnlyList<AppInfo> apps, params string[] here) =>
        Who(app, by, Job(app, detail, apps, here), apps, here) is { Length: > 0 } who ? $"{app} ({who})" : app;

    /// <summary>The job without its kind and the app's name in front ("echo-tests: Echo: "), and without this machine at its end.</summary>
    public static string Job(string app, string detail, IReadOnlyList<AppInfo> apps, params string[] here)
    {
        var s = detail.Trim();
        var fronts = KindsOf(app, apps).Concat(NamesOf(app)).ToList();
        for (var i = 0; i < fronts.Count; i++)
            if (AfterFront(s, fronts[i]) is { } rest) { s = rest; i = -1; }   // from the start again: they come in any order
        foreach (var h in here.Where(h => h.Length > 0))
            foreach (var end in new[] { $" ({h})", $" on {h}" })
                if (s.Length > end.Length && s.EndsWith(end, StringComparison.OrdinalIgnoreCase)) s = s[..^end.Length].TrimEnd();
        return s;
    }

    /// <summary>Does the job text name its app itself ("Echo (Big)")? Then it stands alone, with no name in front.</summary>
    public static bool NamesApp(string app, string job) =>
        NamesOf(app).Any(n => job.StartsWith(n + " (", StringComparison.OrdinalIgnoreCase));

    /// <summary>First letter large, for a line that starts with the job - only when its first word is a plain small word (not
    /// "story.py", not "x264").</summary>
    public static string Sentence(string s) =>
        Regex.IsMatch(s, @"^\p{Ll}[\p{Ll}'-]*(\s|$)", RegexOptions.CultureInvariant) ? char.ToUpperInvariant(s[0]) + s[1..] : s;

    private static string Who(string app, string? by, string job, IReadOnlyList<AppInfo> apps, string[] here)
    {
        if (string.IsNullOrWhiteSpace(by)) return "";
        foreach (var h in here.Where(h => h.Length > 0)) by = Regex.Replace(by, $@"\s+on {Regex.Escape(h)}(?![\p{{L}}\p{{N}}])", " ", Opts);
        var said = Word.Matches(job).Select(m => m.Value).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var kinds = KindsOf(app, apps).ToList();
        var parts = new List<string>();
        foreach (var piece in Cuts.Split(by))
        {
            var p = piece.Trim();
            if (kinds.Contains(p, StringComparer.OrdinalIgnoreCase)) continue;
            foreach (var n in NamesOf(app))   // a whole word: "Echo session", not "echo-tests"
                if (p.StartsWith(n, StringComparison.OrdinalIgnoreCase) && (p.Length == n.Length || p[n.Length] == ' ')) p = p[n.Length..].Trim();
            p = Spaces.Replace(LongNumber.Replace(p, ""), " ").Trim();
            // "r73_x P2_01" for the job "Render P2_01": a mark the job has goes from either end; a name ("chat watcher") stays whole
            bool Mark(string w) => said.Contains(w) && w.Any(char.IsDigit) && w.Any(c => char.IsLetter(c) || c == '_');
            var words = p.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
            while (words.Count > 0 && Mark(words[^1])) words.RemoveAt(words.Count - 1);
            while (words.Count > 0 && Mark(words[0])) words.RemoveAt(0);
            p = string.Join(' ', words);
            if (p.Length == 0 || SeatPid.IsMatch(p) || string.Equals(p, "session", StringComparison.OrdinalIgnoreCase)
                || parts.Contains(p, StringComparer.OrdinalIgnoreCase)
                || (Word.Matches(p) is { Count: > 0 } ws && ws.All(w => said.Contains(w.Value)))) continue;
            parts.Add(p);
        }
        return string.Join(", ", parts);
    }

    /// <summary>The app's name, and the part before its colon ("Echo: speed tests": "Echo").</summary>
    private static IEnumerable<string> NamesOf(string app) => new[] { app, app.Split(':')[0].Trim() }.Where(n => n.Length > 0).Distinct();

    private static IEnumerable<string> KindsOf(string app, IReadOnlyList<AppInfo> apps) =>
        apps.FirstOrDefault(a => string.Equals(a.Name, app, StringComparison.OrdinalIgnoreCase))?.Kinds?.Select(k => k.Kind) ?? Enumerable.Empty<string>();

    /// <summary>What comes after "front:" or "front - "; null when s doesn't start so, or nothing would be left.</summary>
    private static string? AfterFront(string s, string front)
    {
        if (!s.StartsWith(front, StringComparison.OrdinalIgnoreCase)) return null;
        var rest = s[front.Length..];
        rest = rest.TrimStart() is { Length: > 0 } r && r[0] == ':' ? r[1..].Trim() : rest.StartsWith(" - ", StringComparison.Ordinal) ? rest[3..].Trim() : "";
        return rest.Length == 0 ? null : rest;
    }
}
