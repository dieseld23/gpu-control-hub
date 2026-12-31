namespace Hub.Core;

/// <summary>A job an app will run next on the machine, after the current one; Sec only when the app knows how long it takes.</summary>
public sealed record QueuedJob(string Detail, int? Sec);

/// <summary>What an app reports about its grant (all optional; the hub never estimates any of it). Null: unchanged.
/// Progress "" clears it; EtaSec 0 clears the expected finish (else seconds from now); Next empty clears the queue.</summary>
public sealed record Report(string? Progress, int? EtaSec, IReadOnlyList<QueuedJob>? Next)
{
    public const int MaxText = 80;
    public const int MaxSec = 7 * 24 * 3600;
    public const int MaxNext = 5;

    /// <summary>Null when the values are within limits, else what is wrong (for a 400).</summary>
    public string? Problem()
    {
        if (Progress is { Length: > MaxText }) return $"progress must be at most {MaxText} characters";
        if (EtaSec is < 0 or > MaxSec) return $"etaSec must be 0 to {MaxSec}";
        if (Next is { Count: > MaxNext }) return $"next may list at most {MaxNext} jobs";
        foreach (var j in Next ?? Array.Empty<QueuedJob>())
        {
            if (string.IsNullOrWhiteSpace(j.Detail) || j.Detail.Length > MaxText) return $"each next job needs a detail of 1 to {MaxText} characters";
            if (j.Sec is < 0 or > MaxSec) return $"a next job's sec must be 0 to {MaxSec}";
        }
        return null;
    }

    /// <summary>g with this report applied at now.</summary>
    public Grant ApplyTo(Grant g, DateTimeOffset now) => g with
    {
        Progress = Progress is null ? g.Progress : Progress.Length == 0 ? null : Progress,
        DoneBy = EtaSec is null ? g.DoneBy : EtaSec == 0 ? null : now.AddSeconds(EtaSec.Value),
        // the same jobs sent again keep the list the turn has (so "nothing changed" can be told: no save for a repeat)
        Next = Next is null ? g.Next : Next.Count == 0 ? null : g.Next is not null && g.Next.SequenceEqual(Next) ? g.Next : Next.ToList(),
    };
}

/// <summary>Words for what an app reported - only what it reported (a time that has passed is "was due", never a new guess).</summary>
public static class ReportText
{
    private static string Hm(DateTimeOffset t) => t.ToLocalTime().ToString("HH:mm");

    /// <summary>"about 10 min" under 90 minutes, else "about 2 h" / "about 2 h 30 min" (minutes rounded).</summary>
    public static string Span(int sec)
    {
        var min = Math.Max(1, (int)Math.Round(sec / 60.0, MidpointRounding.AwayFromZero));
        if (min < 90) return $"about {min} min";
        var (h, m) = (min / 60, min % 60);
        return m == 0 ? $"about {h} h" : $"about {h} h {m} min";
    }

    /// <summary>The sum of the queued jobs' times when every one has a time, else null.</summary>
    public static int? NextSec(Grant g) => g.Next is { Count: > 0 } n && n.All(j => j.Sec is not null) ? n.Sum(j => j.Sec!.Value) : null;

    private static string? Due(Grant g, DateTimeOffset now, string doneWords) =>
        g.DoneBy is not { } t ? null : t > now ? $"{doneWords} {Hm(t)}" : $"was due {Hm(t)}";

    /// <summary>Added to "busy - X has it": " (done about 17:20 as it says; then 2 more queued, about 30 min)"; "" when nothing
    /// was reported.</summary>
    public static string BusyTail(Grant g, DateTimeOffset now)
    {
        var parts = new List<string>();
        if (g.DoneBy is not null) parts.Add(g.DoneBy > now ? $"done about {Hm(g.DoneBy.Value)} as it says" : $"was due {Hm(g.DoneBy.Value)}");
        if (g.Next is { Count: > 0 } n) parts.Add($"then {n.Count} more queued" + (NextSec(g) is { } s ? $", {Span(s)}" : ""));
        return parts.Count == 0 ? "" : $" ({string.Join("; ", parts)})";
    }

    /// <summary>Added to a card's grant line: " - frame 40/120 - done about 17:20 - then 2 queued (about 30 min)"; "" when
    /// nothing was reported.</summary>
    public static string CardTail(Grant g, DateTimeOffset now)
    {
        var s = "";
        if (g.Progress is { Length: > 0 } p) s += " - " + p;
        if (Due(g, now, "done about") is { } due) s += " - " + due;
        if (g.Next is { Count: > 0 } n) s += $" - then {n.Count} queued" + (NextSec(g) is { } sec ? $" ({Span(sec)})" : "");
        return s;
    }
}
