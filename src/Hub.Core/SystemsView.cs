namespace Hub.Core;

/// <summary>Which address an app should use to reach a system (design 6.4). Traffic starts from This PC or between two
/// systems, so This PC is never a target.</summary>
public static class Addressing
{
    /// <summary>Why there is no answer for target/from, or null when there is one.</summary>
    public static string? Problem(HubData d, Machine target, Machine from)
    {
        if (target.IsPc) return "This PC isn't a target: traffic starts from This PC or between two systems";
        if (d.Systems.All(s => s.Key != target.Key)) return $"no such system: {target.Key}";
        if (!from.IsPc && d.Systems.All(s => s.Key != from.Key)) return $"no such system: {from.Key}";
        if (target == from) return "target and from are the same system";
        return null;
    }

    /// <summary>From This PC: the route the hub is using (the first network address before the first check). Between two
    /// systems: their cable when the last check found it up (a backup-only cable is not used), else the target's first
    /// network address the hub sees working, else its first network address. Null when Problem says why.</summary>
    public static (string Address, string Via)? Of(HubData d, RouteBook b, IReadOnlyDictionary<string, bool?> pairUp, Machine target, Machine from)
    {
        if (Problem(d, target, from) is not null) return null;
        var sys = d.Systems.First(s => s.Key == target.Key);
        var first = SystemInfo.NetworksOf(sys)[0];
        if (from.IsPc) return b.Current(target) is { } cur ? (cur.Address, cur.Label) : (first.Address, first.Label);
        if (d.CableLinks.FirstOrDefault(l => l.Joins(from, target)) is { BackupOnly: false } link && pairUp.GetValueOrDefault(link.Id) == true)
            return (link.AddressOf(target)!, link.Label);
        if (b.Status(target).FirstOrDefault(x => !x.Route.Cable && x.Up == true) is { Route: { } up }) return (up.Address, up.Label);
        return (first.Address, first.Label);
    }
}

/// <summary>GET /systems: each system with the address apps should use from This PC, the route's label, its network
/// addresses with their last check, and the cable links with theirs.</summary>
public static class SystemsView
{
    public static object Build(HubData d, RouteBook b, IReadOnlyDictionary<string, bool?> pairUp) => new
    {
        systems = d.Systems.Select(s =>
        {
            var m = new Machine(s.Key);
            var status = b.Status(m);
            var at = Addressing.Of(d, b, pairUp, m, Machine.Pc)!.Value;
            return new
            {
                key = s.Key,
                name = s.Name,
                user = s.User,
                address = at.Address,
                via = at.Via,
                networks = SystemInfo.NetworksOf(s).Select(n =>
                {
                    var st = status.FirstOrDefault(x => !x.Route.Cable && x.Route.Address == n.Address);
                    return new { label = n.Label, address = n.Address, up = st.Route is null ? null : st.Up, ms = st.Route is null ? null : st.Ms };
                }).ToList(),
            };
        }).ToList(),
        cableLinks = d.CableLinks.Select(l =>
        {
            bool? up;
            double? ms = null;
            if (l.A.IsPc || l.B.IsPc)
            {
                var far = l.A.IsPc ? l.B : l.A;
                var st = b.Status(far).FirstOrDefault(x => x.Route.Cable);
                up = st.Route is null ? null : st.Up;
                ms = st.Route is null ? null : st.Ms;
            }
            else up = pairUp.GetValueOrDefault(l.Id);
            return new
            {
                id = l.Id,
                label = l.Label,
                a = new { machine = l.A.Key, address = l.AddressA },
                b = new { machine = l.B.Key, address = l.AddressB },
                backupOnly = l.BackupOnly,
                up,
                ms,
            };
        }).ToList(),
    };
}
