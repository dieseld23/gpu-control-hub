using System.Text.RegularExpressions;

namespace Hub.Core;

/// <summary>A machine card's status dot: green (Free), amber (InUse), blue (Reserved), red (Problem).</summary>
public enum CardDot { Free, InUse, Reserved, Problem }

/// <summary>A machine card's numbers line: the graphics card and the processor in the same order and format
/// (use %, watts, temperature, memory used/total). A number this machine can't give is left out.</summary>
public static class CardText
{
    public static string Of(Reading r, TempUnit unit = TempUnit.C) =>
        (r.NoGpu ? "" : "GPU " + Part(r.GpuLoadPct, r.GpuWatts, r.GpuTempC, r.GpuMemUsedGb, r.GpuMemTotalGb, unit) + " | ") +
        "CPU " + Part(r.CpuLoadPct, r.CpuWatts, r.CpuTempC, r.RamUsedGb, r.RamTotalGb, unit);

    /// <summary>The card's title: "Atlas - free", "Atlas - Echo", "Atlas - GPU: Echo · CPU: free" (Need.Holders), and
    /// ", reserved: Echo till 10:30" after it. A turn being stopped no longer holds the machine, but the machine isn't free
    /// yet: with no other holder the title says "Atlas - Echo is stopping", or "Atlas - couldn't stop Echo" when its
    /// stop failed. grants: the machine's turns, the stopping ones too.</summary>
    public static string Title(string name, IReadOnlyList<Grant> grants, Reservation? reserved) =>
        $"{name} - {Holding(grants)}" + (reserved is null ? "" : $", reserved: {reserved.App} till {reserved.Until.ToLocalTime():HH:mm}");

    private static string Holding(IReadOnlyList<Grant> grants)
    {
        if (grants.Count == 0 || grants.Any(g => g.StopAt is null)) return Need.Holders(grants);
        var failed = grants.Where(g => g.StopFailed is not null).Select(g => g.App).Distinct().ToList();
        if (failed.Count > 0) return $"couldn't stop {string.Join(", ", failed)}";
        var stopping = grants.Select(g => g.App).Distinct().ToList();
        return stopping.Count == 1 ? $"{stopping[0]} is stopping" : $"{string.Join(", ", stopping)} are stopping";
    }

    /// <summary>The card's dot. problem: the card shows a problem line (offline, a stop that failed). Green only when
    /// nothing is on the machine: a turn being stopped keeps it amber until it is gone, a failed stop is a problem.</summary>
    public static CardDot Dot(bool problem, IReadOnlyList<Grant> grants, bool reserved) =>
        problem || grants.Any(g => g.StopFailed is not null) ? CardDot.Problem
        : grants.Count > 0 ? CardDot.InUse : reserved ? CardDot.Reserved : CardDot.Free;

    /// <summary>An app's job text that starts with the app's own name ("echo: Scene build") loses it: the card and the log
    /// already put the app's name in front. Only a whole word followed by ":" or "-", and never when nothing would be left.</summary>
    public static string WithoutAppName(string app, string detail)
    {
        if (app.Length == 0 || !detail.StartsWith(app, StringComparison.OrdinalIgnoreCase)) return detail;
        var rest = detail[app.Length..].TrimStart();
        if (rest.Length == 0 || (rest[0] != ':' && rest[0] != '-')) return detail;
        rest = rest[1..].Trim();
        return rest.Length == 0 ? detail : rest;
    }

    /// <summary>A turn's line on the card: "Scene build (lab session) - since 10:12", with the part of the machine it uses and what the
    /// app reported. The app's name is in the card's title; it stands here too only when turns of several apps share the machine:
    /// "Echo: scene build - since 10:12". A job text that names the app itself ("Echo (Big)") stands alone: "Echo (Big): since 10:12".
    /// A reported "open since 10:12" takes the place of the hub's own "since". name: the machine's shown name.</summary>
    public static string Turn(Grant g, IReadOnlyList<AppInfo> apps, DateTimeOffset now, string name = "", bool several = false)
    {
        var since = $"since {g.Since.ToLocalTime():HH:mm}";
        if (g.Progress is { } p && Regex.IsMatch(p, @"\bsince \d{1,2}:\d{2}\b")) (since, g) = (p, g with { Progress = null });
        var tail = since + Need.Tail(g) + ReportText.CardTail(g, now);
        var what = Labels.What(g.App, g.By, g.Detail, apps, g.Machine.Key, name) is { Length: > 0 } w ? w : "in use";
        return Labels.NamesApp(g.App, what) ? $"{what}: {tail}" : several ? $"{g.App}: {what} - {tail}" : $"{Labels.Sentence(what)} - {tail}";
    }

    /// <summary>A failed look may still carry the processor and memory numbers (This PC's graphics card failed or isn't NVIDIA).</summary>
    public static bool HasNumbers(Reading? r) => r is { Reachable: true } || r?.CpuLoadPct is not null || r?.RamUsedGb is not null;

    /// <summary>An app's program no turn covers now: "Echo: python (0.2 GB)", and when no turn of that app on the machine
    /// has used it for a while (LeftRunning) " - left running, no Echo turn here since 14:49".</summary>
    public static string Theirs(string app, GpuProc p, DateTimeOffset? leftSince) =>
        $"{app}: {p.Name}" + (p.MemGb is double gb ? $" ({gb:0.0} GB)" : "") +
        (leftSince is { } s ? $" - left running, no {app} turn here since {s.ToLocalTime():HH:mm}" : "");

    private static string Part(double? pct, double? watts, double? tempC, double? usedGb, double? totalGb, TempUnit unit)
    {
        var bits = new List<string>();
        if (pct is double p) bits.Add($"{p:0}%");
        if (watts is double w) bits.Add($"{w:0} W");
        if (tempC is double t) bits.Add(Temps.Text(t, unit, " "));
        if (usedGb is double u && totalGb is double g) bits.Add($"{u:0.0}/{g:0} GB");
        return bits.Count > 0 ? string.Join(" - ", bits) : "?";
    }

    /// <summary>The card's route line: every connection that is up, "Thunderbolt and Wi-Fi connected" - the down ones
    /// are left out (user 12-16, 12-19); "not connected" only when none is up; "" before the first check.</summary>
    public static string Via(Route? current, IReadOnlyList<(Route Route, bool? Up, double? Ms)> status)
    {
        var up = status.Where(s => s.Up == true).Select(s => s.Route.Label).Distinct().ToList();
        if (up.Count > 0)
            return (up.Count == 1 ? up[0] : string.Join(", ", up.Take(up.Count - 1)) + " and " + up[^1]) + " connected";
        if (current is null) return "";
        var i = status.ToList().FindIndex(s => s.Route == current);
        return i >= 0 && status[i].Up == false ? "not connected" : $"{current.Label} connected";
    }

    /// <summary>A cable between two systems on the card: shown only while it's connected.</summary>
    /// <summary>"Next: Echo - scene build (lab session), waiting since 10:12 (or Bolt) +2 more" for a machine's waiting line
    /// (in order); null when nobody waits.</summary>
    /// <summary>"Not asked: llama-server (model-x, 22.6 GB)": the program, the systemd service it runs under (on a Linux
    /// system - its name tells what it is, and an app lists it in its stop recipe to have it counted as its own) and its memory.</summary>
    public static string NotAskedLine(GpuProc p)
    {
        var unit = p.Unit is { Length: > 0 } u ? (u.EndsWith(".service", StringComparison.Ordinal) ? u[..^8] : u) : null;
        var bits = new[] { unit, p.MemGb is double gb ? $"{gb:0.0} GB" : null }.OfType<string>().ToList();
        return $"Not asked: {p.Name}" + (bits.Count > 0 ? $" ({string.Join(", ", bits)})" : "");
    }

    public static string? NextLine(IReadOnlyList<Waiter> line, Func<Machine, string> nameOf, Machine here, IReadOnlyList<AppInfo>? apps = null)
    {
        if (line.Count == 0) return null;
        var w = line[0];
        var what = Labels.What(w.App, w.By, w.Detail, apps ?? Array.Empty<AppInfo>(), here.Key, nameOf(here));
        var others = w.Parts.Where(p => p.Machine != here).Select(p => nameOf(p.Machine)).ToList();
        return $"Next: {w.App}{(what.Length > 0 ? " - " + what : "")}, waiting since {w.Since.ToLocalTime():HH:mm}" +
            (others.Count > 0 ? $" (or {string.Join(", ", others)})" : "") +
            (line.Count > 1 ? $" +{line.Count - 1} more" : "");
    }

    /// <summary>"Processor busy: java (85%), node (11%)" for This PC; null when it isn't.</summary>
    public static string? BusyLine(Reading? r) => r is null || r.CpuBusy.Count == 0 ? null
        : "Processor busy: " + string.Join(", ", r.CpuBusy.Select(u => u.Pct > 0 ? $"{u.Name} ({u.Pct:0}%)" : u.Name));

    /// <summary>"RAM nearly full: chrome (6.2 GB), java (4.1 GB)" for This PC from RamUse.FullPct on; null below it.</summary>
    public static string? RamLine(Reading? r) => r is { RamUsedGb: double used, RamTotalGb: > 0 and double all, RamTop.Count: > 0 } && used / all * 100 >= RamUse.FullPct
        ? "RAM nearly full: " + RamList(r.RamTop) : null;

    public static string RamList(IEnumerable<RamUser> top) => string.Join(", ", top.Select(u => $"{u.Name} ({Need.Gb(u.Gb)} GB)"));

    public static string? Cable(string otherEnd, bool up) => up ? $"Cable to {otherEnd} connected" : null;

    /// <summary>A reading older than this has stopped coming (a free machine is read every 60 s, a look takes 10 s at most).</summary>
    public static readonly TimeSpan StaleAfter = TimeSpan.FromSeconds(150);

    /// <summary>"reading is 4 min old" for a reading that stopped coming, so the card's numbers don't pass for what the
    /// machine does now; null while it is fresh (or there is none yet).</summary>
    public static string? Stale(Reading? r, DateTimeOffset now) =>
        r is not null && now - r.At >= StaleAfter ? $"reading is {(int)(now - r.At).TotalMinutes} min old" : null;

    /// <summary>The Stop button beside a listed program: while its stop runs (and the fresh look after it) it says so and
    /// can't be pressed again.</summary>
    public static string StopButton(bool stopping) => stopping ? "Stopping..." : "Stop";
}
