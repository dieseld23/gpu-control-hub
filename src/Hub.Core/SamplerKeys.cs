namespace Hub.Core;

/// <summary>What makes a system's sampler look at once, and when it looks often (every 5 s instead of every 60 s).</summary>
public static class SamplerKeys
{
    /// <summary>A text that changes when a look is due now: the machine's turns (ids, stop recipes, being stopped), and the
    /// route to it with whether it answers - a cable pulled, another route taken, a system switched on: the card follows
    /// within a second or two instead of at the next look (up to 60 s on a free system).</summary>
    public static string Turns(HubData d, Machine m, RouteBook? routes)
    {
        var (cur, up) = RouteNow(routes, m);
        return string.Join("|", d.Grants.Where(g => g.Machine == m)
            .Select(g => $"{g.Id}:{string.Join(',', g.Stop.Pids)}:{string.Join(',', g.Stop.Units)}:{g.StopAt is null}")) + $"@{cur?.Address}:{up}";
    }

    /// <summary>The route in use to m and its last check (This PC, or nothing checked yet: none).</summary>
    private static (Route? Cur, bool? Up) RouteNow(RouteBook? routes, Machine m)
    {
        if (routes?.Current(m) is not { } cur) return (null, null);
        return (cur, routes.Status(m).FirstOrDefault(s => s.Route == cur).Up);
    }

    /// <summary>In use: a turn that isn't being stopped, or a program from an app's turn still on the card (looked at often
    /// until it is gone) - that one only while the system answers: one switched off with a model server loaded is not tried
    /// over ssh every few seconds.</summary>
    /// <summary>shortOfRam: an app was refused or waits for lack of memory: looked at often, so it hears soon when there is enough.</summary>
    public static bool InUse(HubData d, Machine m, bool remembers, RouteBook? routes, bool shortOfRam = false) =>
        d.Grants.Any(g => g.Machine == m && g.StopAt is null) || ((remembers || shortOfRam) && RouteNow(routes, m).Up != false);
}
