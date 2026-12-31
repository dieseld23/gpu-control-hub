namespace Hub.Core;

/// <summary>One way to reach a system from This PC: a cable to the PC, or one of its network addresses.</summary>
public sealed record Route(string Label, string Address, bool Cable);

/// <summary>The routes to a system from This PC, best first, and the timing the route keeper uses.</summary>
public static class Routes
{
    public const int Port = 22;
    public static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(1);
    /// <summary>The route in use is checked every 10 s; better routes every 30 s while on a fallback (every 10 s once one
    /// answers, so it can pass 3 checks soon), lower routes every 30 s too; cables between two systems every 60 s.</summary>
    public const int CheckEverySec = 10, BetterEverySec = 30, PairEverySec = 60;
    /// <summary>After a failed check of the route in use, the next check (and the lower routes) this soon - a pulled cable is
    /// left after about 14 s instead of 22. From the third failed check in a row it is every 10 s again: the system is off.</summary>
    public const int RecheckFailingSec = 2, FastRechecks = 2;
    /// <summary>A failed ssh shortcut move is tried again after this long (or at once when the route changes).</summary>
    public const int RetryMoveSec = 60;
    /// <summary>Down after 2 failed checks in a row (when a lower route answers); up after 3 passed checks in a row.</summary>
    public const int DownAfterFails = 2, UpAfterPasses = 3;

    /// <summary>This PC's cable to m first (last when it's backup only), then m's network addresses in order.</summary>
    public static IReadOnlyList<Route> FromPc(HubData d, Machine m)
    {
        var sys = d.Systems.FirstOrDefault(s => s.Key == m.Key);
        if (sys is null) return Array.Empty<Route>();
        var list = SystemInfo.NetworksOf(sys).Select(n => new Route(n.Label, n.Address, false)).ToList();
        if (d.CableLinks.FirstOrDefault(l => l.Joins(Machine.Pc, m)) is { } c)
        {
            var r = new Route(c.Label, c.AddressOf(m)!, true);
            if (c.BackupOnly) list.Add(r); else list.Insert(0, r);
        }
        return list;
    }
}

/// <summary>What the hub knows about each system's routes (in memory only): the route in use, and per route the last check
/// and its pass / fail streaks. Thread-safe. Decides when to switch; the route keeper does the checks and the ssh edit.</summary>
public sealed class RouteBook
{
    private sealed class Seen
    {
        public bool? Up;
        public double? Ms;
        public DateTimeOffset? At;
        public int Fails, Passes;
    }

    private sealed class Track
    {
        public Route? Current;
        public List<Route> Order = new();
        public Dictionary<Route, Seen> By = new();
    }

    private readonly object gate = new();
    private readonly Dictionary<Machine, Track> tracks = new();

    public Route? Current(Machine m) { lock (gate) return tracks.TryGetValue(m, out var t) ? t.Current : null; }

    /// <summary>Each route in the order last given, with its last check (Up null = not checked yet).</summary>
    public IReadOnlyList<(Route Route, bool? Up, double? Ms)> Status(Machine m)
    {
        lock (gate)
        {
            if (!tracks.TryGetValue(m, out var t)) return Array.Empty<(Route, bool?, double?)>();
            return t.Order.Select(r => t.By.TryGetValue(r, out var s) ? (r, s.Up, s.Ms) : (r, (bool?)null, (double?)null)).ToList();
        }
    }

    /// <summary>The routes to check now: everything while there is no route in use; else the one in use every 10 s, better
    /// ones every 30 s (every 10 s while one is passing), and lower ones every 30 s. While the one in use is failing, it and
    /// the lower ones are checked again after 2 s (its first two failed checks), then every 10 s.</summary>
    public IReadOnlyList<Route> Due(Machine m, IReadOnlyList<Route> candidates, DateTimeOffset now)
    {
        lock (gate)
        {
            var t = Sync(m, candidates);
            bool Older(Route r, int sec) => !t.By.TryGetValue(r, out var s) || s.At is null || (now - s.At.Value).TotalSeconds >= sec;
            if (t.Current is null) return candidates.Where(r => Older(r, Routes.CheckEverySec)).ToList();
            var cur = candidates.ToList().IndexOf(t.Current);
            var fails = t.By.TryGetValue(t.Current, out var cs) ? cs.Fails : 0;
            var soon = fails > 0 && fails <= Routes.FastRechecks ? Routes.RecheckFailingSec : Routes.CheckEverySec;
            return candidates.Where((r, i) =>
                i == cur ? Older(r, soon)
                : i < cur ? Older(r, t.By.TryGetValue(r, out var s) && s.Passes > 0 ? Routes.CheckEverySec : Routes.BetterEverySec)
                : Older(r, fails > 0 ? soon : Routes.BetterEverySec)).ToList();   // lower ones too, so the card knows they're connected
        }
    }

    /// <summary>One check's result (ms null = no answer). -> the new route in use when it changes, else null.</summary>
    public Route? Report(Machine m, IReadOnlyList<Route> candidates, Route probed, double? ms, DateTimeOffset at)
    {
        lock (gate)
        {
            var t = Sync(m, candidates);
            if (!candidates.Contains(probed)) return null;
            Record(t, probed, ms, at);
            var before = t.Current;
            if (t.Current is null)
            {
                if (ms is not null) t.Current = probed;
            }
            else
            {
                var cur = candidates.ToList().IndexOf(t.Current);
                var s = t.By[t.Current];
                if (s.Fails >= Routes.DownAfterFails &&
                    candidates.Where(r => r != t.Current).FirstOrDefault(r => t.By.TryGetValue(r, out var o) && o.Up == true) is { } other)
                    t.Current = other;
                else if (candidates.ToList().IndexOf(probed) < cur && t.By[probed].Passes >= Routes.UpAfterPasses)
                    t.Current = probed;
            }
            return t.Current != before ? t.Current : null;
        }
    }

    /// <summary>The start pick: every route checked at once; the first one that answered is in use. Null when none did (the
    /// route in use, if any, stays).</summary>
    public Route? Pick(Machine m, IReadOnlyList<Route> candidates, IReadOnlyDictionary<Route, double?> all, DateTimeOffset at)
    {
        lock (gate)
        {
            var t = Sync(m, candidates);
            foreach (var r in candidates) if (all.TryGetValue(r, out var ms)) Record(t, r, ms, at);
            var pick = candidates.FirstOrDefault(r => all.TryGetValue(r, out var ms) && ms is not null);
            if (pick is not null) t.Current = pick;
            return pick;
        }
    }

    private static void Record(Track t, Route r, double? ms, DateTimeOffset at)
    {
        if (!t.By.TryGetValue(r, out var s)) t.By[r] = s = new Seen();
        var up = ms is not null;
        s.Up = up;
        s.Ms = ms;
        s.At = at;
        s.Fails = up ? 0 : s.Fails + 1;
        s.Passes = up ? s.Passes + 1 : 0;
    }

    /// <summary>Forget routes no longer listed; the route in use goes too when it isn't listed any more.</summary>
    private Track Sync(Machine m, IReadOnlyList<Route> candidates)
    {
        if (!tracks.TryGetValue(m, out var t)) tracks[m] = t = new Track();
        if (!t.Order.SequenceEqual(candidates))
        {
            t.Order = candidates.ToList();
            foreach (var r in t.By.Keys.Where(r => !candidates.Contains(r)).ToList()) t.By.Remove(r);
            if (t.Current is not null && !candidates.Contains(t.Current)) t.Current = null;
            foreach (var s in t.By.Values) s.At = null;   // the list changed: look at every route again now
        }
        return t;
    }

    /// <summary>A system that was removed.</summary>
    public void Forget(Machine m) { lock (gate) tracks.Remove(m); }
}
