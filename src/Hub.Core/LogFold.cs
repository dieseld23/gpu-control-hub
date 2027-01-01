using System.Globalization;
using System.Text.RegularExpressions;

namespace Hub.Core;

/// <summary>One line on the window's Log page: Count log lines from First to Last, as Text.</summary>
public sealed record LogEntry(DateTime First, DateTime Last, int Count, string Text);

/// <summary>How the Log page marks a line: Problem (something failed), Attention (a stop, a refusal, a take-over), Good (a
/// turn, a route, a start), Quiet (routine notes), Plain (the rest).</summary>
public enum LogKind { Plain, Good, Attention, Problem, Quiet }

/// <summary>A Log page row: its time and text, and its kind (the colour mark).</summary>
public sealed record LogLine(string Text, LogKind Kind);

/// <summary>The Log page's folded lines, kept for the log file as it is now, so a letter typed in Find only filters them
/// in memory: reading and folding the file's last 2 MB took 70-130 ms, and ran again for every letter. Safe to call from
/// several threads (the window works the rows out away from its own; a second call waits for the first one's read).</summary>
public sealed class LogView
{
    private readonly object gate = new();
    private string? keptFor;
    private IReadOnlyList<LogEntry> folded = Array.Empty<LogEntry>();

    /// <summary>The page's rows (LogFold.Rows). stamp: the log file's stamp (HubLog.Stamp: another with every line).
    /// tail: reads the file's last lines - called only when the stamp, the machines' names (the folding goes by them) or
    /// the day changed since the lines were last folded; when it throws nothing is kept, and the next call reads again.</summary>
    public IReadOnlyList<LogLine> Rows(string stamp, Func<IEnumerable<string>> tail, IReadOnlyCollection<string> machineNames, DateTime now, string find)
    {
        IReadOnlyList<LogEntry> entries;
        lock (gate)
        {
            var key = $"{stamp}\n{now.Date:yyyyMMdd}\n{string.Join("\n", machineNames)}";
            if (key != keptFor)
            {
                folded = LogFold.Fold(tail(), machineNames, now);
                keptFor = key;
            }
            entries = folded;
        }
        return LogFold.Rows(entries, now, find);
    }
}

/// <summary>The window's Log page, kept readable when one app's short turns (about 30 s apart) make most of a day's lines.
/// Folds a run of one app's turns on one machine into one line ("Echo: 428 turns on Atlas, 09:12-16:20 (last:
/// ...)"), and the same line repeated into one line with a count. Anything else about that machine (a stop, a refusal,
/// another app's turn), a gap over Gap, or a hub start ends the run. Lines about other machines don't. The file keeps
/// every line for HubLog.KeepDays; this is only how the page shows them.</summary>
public static class LogFold
{
    private static readonly string[] ProblemStarts = { "can't ", "couldn't ", "state file damaged", "no NVIDIA", "routes: ", "tick: ", "tick (", "closing: ", "edit system: ",
        "window error", "a listener failed", "api " };   // the hub's own failures
    private static readonly string[] AttentionStarts = { "refused ", "stopped ", "you stopped ", "you let go ", "reservation of " };
    private static readonly string[] GoodStarts = { "granted ", "hub started ", "reserved " };

    /// <summary>The mark for a line of the Log page (a log line's text, or a folded entry's).</summary>
    public static LogKind KindOf(string text)
    {
        bool Starts(string[] list) => list.Any(s => text.StartsWith(s, StringComparison.Ordinal));
        if (Starts(ProblemStarts)) return LogKind.Problem;
        if (Starts(AttentionStarts) || text.Contains(" took over ", StringComparison.Ordinal)
            || text.Contains(" without saying done", StringComparison.Ordinal) || text.Contains(" stops too: ", StringComparison.Ordinal)
            || text.EndsWith(") is down", StringComparison.Ordinal)) return LogKind.Attention;
        if (Starts(GoodStarts) || text.EndsWith(" registered", StringComparison.Ordinal)
            || text.Contains(" now via ", StringComparison.Ordinal) || text.EndsWith(") is up", StringComparison.Ordinal) || Regex.IsMatch(text, @"^\S.*: \d+ turns on ")) return LogKind.Good;
        if (text.StartsWith("an app wrote without the app key", StringComparison.Ordinal)) return LogKind.Quiet;
        return LogKind.Plain;
    }

    public static readonly TimeSpan Gap = TimeSpan.FromMinutes(15);
    private static readonly Regex Stamp = new(@"^(\d\d)-(\d\d) (\d\d):(\d\d):(\d\d)  (.*)$", RegexOptions.CultureInvariant);

    private sealed class Run
    {
        public required DateTime First;
        public required DateTime Last;
        public required string Text;
        public required HashSet<string> On;
        public int Count = 1;
        public long Order;
        public (string Where, string App, string Detail)? Grant;
    }

    /// <summary>lines: the log file's lines, oldest first ("MM-dd HH:mm:ss  text"; others skipped). machineNames: the
    /// machines' shown names. now: to tell the year (the log has none). -> oldest first, by each entry's last line.</summary>
    /// <summary>The Log page's rows, newest first: folded, those containing find (any case), the time alone for today's.
    /// Plain work (no window objects), so the window runs it away from its own thread.</summary>
    public static IReadOnlyList<LogLine> View(IEnumerable<string> lines, IReadOnlyCollection<string> machineNames, DateTime now, string find) =>
        Rows(Fold(lines, machineNames, now), now, find);

    /// <summary>The Log page's rows from lines folded before (Fold), newest first: those containing find (any case), the
    /// time alone for today's. Typing in Find only runs this (LogView keeps the folded lines).</summary>
    public static IReadOnlyList<LogLine> Rows(IEnumerable<LogEntry> folded, DateTime now, string find) =>
        folded
            .Where(e => find.Length == 0 || e.Text.Contains(find, StringComparison.OrdinalIgnoreCase))
            .Reverse()
            .Select(e => new LogLine((e.Last.Date == now.Date ? e.Last.ToString("HH:mm") : e.Last.ToString("MM-dd HH:mm")) + "   " + e.Text, KindOf(e.Text)))
            .ToList();

    public static IReadOnlyList<LogEntry> Fold(IEnumerable<string> lines, IReadOnlyCollection<string> machineNames, DateTime now)
    {
        var names = machineNames.Where(n => n.Length > 0).Distinct().OrderByDescending(n => n.Length).ToList();
        var mention = names.Select(n => (Name: n, Re: new Regex($@"(?<!\w){Regex.Escape(n)}(?!\w)", RegexOptions.CultureInvariant))).ToList();
        var runs = new List<Run>();
        var open = new Dictionary<string, Run>();
        long seq = 0;
        foreach (var line in lines)
        {
            if (Parse(line, now) is not var (at, text)) continue;
            if (text.StartsWith("hub started", StringComparison.Ordinal) || text.StartsWith("hub closed", StringComparison.Ordinal)) open.Clear();
            var grant = GrantOf(text, names);
            var key = grant is { } g ? $"grant\n{g.Where}\n{g.App}" : "same\n" + text;
            var on = grant is { } g2 ? new HashSet<string> { g2.Where } : mention.Where(x => x.Re.IsMatch(text)).Select(x => x.Name).ToHashSet();
            if (open.TryGetValue(key, out var run) && at - run.Last <= Gap)
            {
                run.Count++;
                run.Last = at;
                run.Grant = grant;
            }
            else
            {
                run = new Run { First = at, Last = at, Text = text, On = on, Grant = grant };
                runs.Add(run);
            }
            run.Order = seq++;
            foreach (var (k, r) in open.ToList())
                if (k != key && r.On.Overlaps(on)) open.Remove(k);
            open[key] = run;
        }
        return runs.OrderBy(r => r.Order).Select(r => new LogEntry(r.First, r.Last, r.Count, TextOf(r))).ToList();
    }

    private static string TextOf(Run r)
    {
        if (r.Count == 1) return r.Text;
        var span = $"{r.First.ToString("HH:mm", CultureInfo.InvariantCulture)}-{r.Last.ToString("HH:mm", CultureInfo.InvariantCulture)}";
        return r.Grant is { } g ? $"{g.App}: {r.Count} turns on {g.Where}, {span} (last: {g.Detail})" : $"{r.Text} ({r.Count} times, {span})";
    }

    /// <summary>"granted Atlas to Echo (echo: shot 3)" -> (Atlas, Echo, "echo: shot 3"); null for any other line.</summary>
    private static (string Where, string App, string Detail)? GrantOf(string text, IReadOnlyList<string> names)
    {
        foreach (var n in names)
        {
            var head = $"granted {n} to ";
            if (!text.StartsWith(head, StringComparison.Ordinal)) continue;
            var rest = text[head.Length..];
            var i = rest.IndexOf(" (", StringComparison.Ordinal);
            return i > 0 && rest.EndsWith(')') ? (n, rest[..i], rest[(i + 2)..^1]) : (n, rest, "");
        }
        return null;
    }

    /// <summary>A log line's time and text; null for anything else. now: to tell the year.</summary>
    internal static (DateTime At, string Text)? Parse(string line, DateTime now)
    {
        var m = Stamp.Match(line);
        if (!m.Success) return null;
        int I(int g) => int.Parse(m.Groups[g].Value, CultureInfo.InvariantCulture);
        try
        {
            var at = new DateTime(now.Year, I(1), I(2), I(3), I(4), I(5));
            if (at > now.AddDays(1)) at = at.AddYears(-1);
            return (at, m.Groups[6].Value);
        }
        catch (ArgumentOutOfRangeException) { return null; }
    }
}
