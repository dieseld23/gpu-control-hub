namespace Hub.Core;

/// <summary>What GET /state answers (and what the window shows).</summary>
public static class StateView
{
    /// <summary>Every ranked app in rank order (rank from 1) with what it registered; about null = never registered.</summary>
    public static object[] Apps(HubData d) => d.Ranks.Select((name, i) =>
    {
        var a = d.Apps.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
        return (object)new
        {
            name,
            about = a?.About,
            kinds = (a?.Kinds ?? Array.Empty<AppKind>()).Select(k => new { k.Kind, k.Background, k.OwnOrder }).ToArray(),
            machines = a?.Machines ?? Array.Empty<string>(),
            services = (a?.Services ?? Array.Empty<AppService>()).Select(s => new { s.Machine, s.Unit }).ToArray(),
            lastSeen = a?.LastSeen,
            rank = i + 1,
        };
    }).ToArray();

    /// <summary>owners: which app's turn covered each program (ProgramOwners.For); those, and programs of a service an app
    /// registered, are listed under theirs with the app, not under notAsked.</summary>
    public static object Build(HubData d, Func<Machine, Reading?> reading, ApiToday api, DateTimeOffset at,
        Func<Machine, Func<GpuProc, string?>>? owners = null, Func<Machine, Func<GpuProc, DateTimeOffset?>>? leftSince = null) => new
    {
        at,
        machines = d.Machines().ToDictionary(m => m.Key, m =>
        {
            var grants = d.Grants.Where(g => g.Machine == m).ToList();
            var res = d.Reservations.FirstOrDefault(r => r.Machine == m && r.Until > at);
            var rd = reading(m);
            var ownerOf = Ownership.For(d, m, owners?.Invoke(m));
            var left = leftSince?.Invoke(m);
            var mine = d.Mine.TryGetValue(m, out var mn) ? mn : null;
            return (object)new
            {
                name = d.NameOf(m),
                app = grants.FirstOrDefault(g => g.StopAt is null)?.App,
                grants = grants.Select(g => new { g.Id, g.App, g.Detail, g.Since, g.Group, stopping = g.StopAt is not null, g.StopFailed, pids = g.Stop.Pids, canForceStop = g.Stop.Pids.Length > 0 || g.Stop.Units.Length > 0,
                    g.Progress, g.DoneBy, next = g.Next?.Select(j => new { j.Detail, j.Sec }),
                    uses = (g.Need?.Uses ?? Uses.All).ToString().ToLowerInvariant(), sharesPart = Need.SharesOf(g.Need).ToString().ToLowerInvariant(),
                    vramGb = g.Need?.VramGb, ramGb = g.Need?.RamGb, g.By }),
                reservation = res is null ? null : new { res.App, res.Until, res.ByUser },
                waiting = WaitLine.Of(d, m).Select((w, i) => new { w.Id, w.App, w.By, w.Detail, w.Since, place = i + 1,
                    anyOf = w.Parts.Count > 1 ? w.Parts.Where(p => p.Machine != m).Select(p => p.Machine.Key).ToArray() : null,
                    w.Progress, next = w.Next?.Select(j => new { j.Detail, j.Sec }) }).ToArray(),
                reading = rd is null ? null : new { rd.At, rd.Reachable, rd.Why, rd.GpuLoadPct, rd.GpuWatts, rd.GpuTempC, rd.GpuMemUsedGb, rd.GpuMemTotalGb, rd.CpuLoadPct, rd.CpuTempC, rd.CpuWatts, rd.RamUsedGb, rd.RamTotalGb, rd.CpuBusy, rd.RamTop },
                notAsked = NotAsked.Of(rd, grants, d.Ignored.TryGetValue(m, out var ig) ? ig : new List<string>(), ownerOf, mine),
                theirs = NotAsked.Theirs(rd, grants, ig ?? new List<string>(), ownerOf, mine)
                    .Select(t => new { t.Proc.Pid, t.Proc.Name, t.Proc.MemGb, t.App, leftSince = left?.Invoke(t.Proc) }).ToArray(),
                yours = NotAsked.Yours(rd, grants, mine).Select(p => new { p.Pid, p.Name, p.MemGb }).ToArray(),
            };
        }),
        ranks = d.Ranks,
        apps = Apps(d),
        gameMode = d.GameMode,
        ignored = d.Ignored.ToDictionary(kv => kv.Key.Key, kv => kv.Value),
        api,
    };
}
