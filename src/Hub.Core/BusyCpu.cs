namespace Hub.Core;

/// <summary>One program in a look at this PC's processes: the processor time it has used since it started, its parent, and
/// the memory only it uses (GB, as Task Manager shows it).</summary>
public sealed record CpuProc(int Pid, string Name, DateTimeOffset Started, TimeSpan Used, int Parent = 0, double RamGb = 0);

/// <summary>A program (all its copies together) and the memory (RAM) it uses.</summary>
public sealed record RamUser(string Name, double Gb);

/// <summary>What uses this PC's memory: the biggest programs, and how much of it an app's own programs hold.</summary>
public static class RamUse
{
    /// <summary>The card names the biggest programs from this much of the memory in use on.</summary>
    public const double FullPct = 80, NamedGb = 1;

    /// <summary>The biggest programs, copies together, at most three, each at least NamedGb.</summary>
    public static IReadOnlyList<RamUser> Top(IReadOnlyList<CpuProc>? programs) => (programs ?? Array.Empty<CpuProc>())
        .GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
        .Select(g => new RamUser(BusyCpu.Bare(g.First().Name), Math.Round(g.Sum(p => p.RamGb), 1)))
        .Where(u => u.Gb >= NamedGb).OrderByDescending(u => u.Gb).Take(3).ToList();

    /// <summary>Memory held by these programs and everything they started: an app that asks again must not be refused for
    /// what it has loaded itself. A child counts only when it started after its parent (Windows uses pids again).</summary>
    public static double Of(IReadOnlyList<CpuProc>? programs, IEnumerable<int> pids)
    {
        if (programs is null) return 0;
        var byPid = programs.GroupBy(p => p.Pid).ToDictionary(g => g.Key, g => g.First());
        var children = programs.ToLookup(p => p.Parent);
        var seen = new HashSet<int>();
        var todo = new Stack<int>(pids);
        var gb = 0.0;
        while (todo.Count > 0)
            if (byPid.TryGetValue(todo.Pop(), out var p) && seen.Add(p.Pid))
            {
                gb += p.RamGb;
                foreach (var c in children[p.Pid]) if (c.Started >= p.Started) todo.Push(c.Pid);
            }
        return gb;
    }
}

/// <summary>A program (all its copies together) that keeps this PC's processor busy, in % of the whole processor.
/// The hub hands out graphics cards, so such a program needs no turn: it is named, never called not asked.</summary>
public sealed record CpuUser(string Name, double Pct);

/// <summary>Which programs keep this PC's processor busy. It averages over at least Span, so a short peak names nobody:
/// each look adds its use % and what every program used since the look before (so one that ends meanwhile counts up to the
/// last look that saw it), and once Span has passed it answers. The answer stays until the next one. Not thread-safe: the
/// sampler's looks come one at a time.</summary>
public sealed class BusyCpu
{
    /// <summary>Busy from this much use on; a program is named from this share on, at most this many.</summary>
    public const double BusyPct = 80, NamedPct = 10;
    public const int MostNamed = 3;
    /// <summary>A gap longer than Longest (the PC slept) says nothing about now: measuring starts again.</summary>
    public static readonly TimeSpan Span = TimeSpan.FromSeconds(30), Longest = TimeSpan.FromMinutes(5);
    /// <summary>Said when the programs seen explain less than half of the use: a build starts hundreds that end between looks.</summary>
    public const string ManySmall = "many short-lived programs";

    private readonly int threads;
    private DateTimeOffset from, last;
    private Dictionary<(int, DateTimeOffset), TimeSpan>? before;   // each program's processor time at the last look
    private readonly Dictionary<string, double> used = new(StringComparer.OrdinalIgnoreCase);   // seconds by name since `from`
    private double sum;   // use % times seconds since `from`
    private IReadOnlyList<CpuUser> now = Array.Empty<CpuUser>();

    public BusyCpu(int threads) => this.threads = Math.Max(1, threads);

    /// <summary>Adds a look: loadPct is the use since the previous look. Empty = not busy (or not known yet).</summary>
    public IReadOnlyList<CpuUser> See(DateTimeOffset at, double? loadPct, IReadOnlyList<CpuProc>? programs)
    {
        if (loadPct is not double load || programs is null || before is null || at <= last || at - last > Longest)
        {
            now = Array.Empty<CpuUser>();
            before = null;
            if (programs is null) return now;
            Remember(programs);
            Begin(at);
            return now;
        }
        sum += load * (at - last).TotalSeconds;
        last = at;
        // a program that started meanwhile counts from zero; pid and start time together, as Windows uses pids again
        foreach (var p in programs)
            used[p.Name] = used.GetValueOrDefault(p.Name) + (p.Used - (before.TryGetValue((p.Pid, p.Started), out var had) ? had : TimeSpan.Zero)).TotalSeconds;
        Remember(programs);
        var span = (at - from).TotalSeconds;
        if (span < Span.TotalSeconds) return now;
        now = sum / span >= BusyPct ? Name(span, sum / span) : Array.Empty<CpuUser>();
        Begin(at);
        return now;
    }

    private void Remember(IReadOnlyList<CpuProc> programs)
    {
        before = new();
        foreach (var p in programs) before[(p.Pid, p.Started)] = p.Used;
    }

    private void Begin(DateTimeOffset at)
    {
        (from, last, sum) = (at, at, 0);
        used.Clear();
    }

    private IReadOnlyList<CpuUser> Name(double span, double load)
    {
        var all = used.Select(u => new CpuUser(Bare(u.Key), Math.Min(100, Math.Round(u.Value / span / threads * 100)))).ToList();
        var list = all.Where(u => u.Pct >= NamedPct).OrderByDescending(u => u.Pct).Take(MostNamed).ToList();
        if (list.Count == 0 || used.Values.Sum() / span / threads * 100 < load / 2) list.Add(new CpuUser(ManySmall, 0));
        return list;
    }

    internal static string Bare(string n) => n.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? n[..^4] : n;
}
