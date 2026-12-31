namespace Hub.Core;

/// <summary>Apps introduce themselves: name, what they do, their job kinds and machines. The hub names no app itself.</summary>
public sealed partial class HubRules
{
    public const int AppNameMax = 40, AboutMax = 200, KindMax = 20, ServicesMax = 20;
    private static readonly System.Text.RegularExpressions.Regex UnitName = new(@"^[A-Za-z0-9@._:-]{1,100}$");

    /// <summary>Saves (or updates) an app's registration. A new app joins the ranks at the bottom. Rank counts from 1.</summary>
    public (bool Ok, int Rank, string? Why) Register(RegisterRequest r)
    {
        (bool, int, string?) res;
        lock (gate) res = RegisterLocked(r);
        Notify();
        return res;
    }

    private (bool Ok, int Rank, string? Why) RegisterLocked(RegisterRequest r)
    {
        var name = (r.App ?? "").Trim();
        if (name.Length is < 1 or > AppNameMax) return (false, 0, $"app must be 1 to {AppNameMax} characters");
        var about = (r.About ?? "").Trim();
        if (about.Length > AboutMax) return (false, 0, $"about must be at most {AboutMax} characters");
        var kinds = new List<AppKind>();
        foreach (var k in r.Kinds ?? Array.Empty<AppKind>())
        {
            var kind = (k.Kind ?? "").Trim().ToLowerInvariant();
            if (kind.Length is < 1 or > KindMax) return (false, 0, $"each kind must be 1 to {KindMax} characters");
            if (kinds.Any(x => x.Kind == kind)) continue;
            var owner = d.Apps.FirstOrDefault(a => !Same(a.Name, name) && a.Kinds.Any(x => Same(x.Kind, kind)));
            if (owner is not null) return (false, 0, $"kind {kind} belongs to {owner.Name}");
            kinds.Add(new AppKind(kind, k.Background, k.OwnOrder));
        }
        var machines = new List<string>();
        foreach (var m in r.Machines ?? Array.Empty<string>())
        {
            var key = (m ?? "").Trim().ToLowerInvariant();
            if (key.Length == 0) continue;
            if (!IsMachineKey(key)) Say($"{name} lists {key}, which is not a system (kept)");
            if (!machines.Contains(key)) machines.Add(key);
        }
        var services = new List<AppService>();
        foreach (var s in r.Services ?? Array.Empty<AppService>())
        {
            var key = (s.Machine ?? "").Trim().ToLowerInvariant();
            var unit = (s.Unit ?? "").Trim();
            if (key.Length == 0 || !UnitName.IsMatch(unit)) return (false, 0, "each service needs a machine and a unit name (letters, digits, @ . _ : -)");
            if (services.Any(x => x.Machine == key && Ownership.SameUnit(x.Unit, unit))) continue;
            var owner = d.Apps.FirstOrDefault(a => !Same(a.Name, name) && (a.Services ?? Array.Empty<AppService>()).Any(x => x.Machine == key && Ownership.SameUnit(x.Unit, unit)));
            if (owner is not null) return (false, 0, $"service {unit} on {key} belongs to {owner.Name}");
            if (!IsMachineKey(key)) Say($"{name} lists a service on {key}, which is not a system (kept)");
            services.Add(new AppService(key, unit));
        }
        if (services.Count > ServicesMax) return (false, 0, $"at most {ServicesMax} services");
        var info = new AppInfo(name, about, kinds, machines, clock.Now, services);
        var i = d.Apps.FindIndex(a => Same(a.Name, name));
        if (i >= 0) d.Apps[i] = info; else d.Apps.Add(info);
        if (RankIndex(name) < 0) d.Ranks.Add(name);
        Say($"{name} registered" + (kinds.Count > 0 ? $" (kinds: {string.Join(", ", kinds.Select(k => k.Kind))})" : ""));
        return (true, RankIndex(name) + 1, null);
    }

    /// <summary>A registered app talked to the hub (an ask or a check-in): its "seen" time on the Apps page. Under the gate.</summary>
    private void Seen(string app)
    {
        var i = d.Apps.FindIndex(a => Same(a.Name, app));
        if (i >= 0) d.Apps[i] = d.Apps[i] with { LastSeen = clock.Now };
    }

    /// <summary>Takes an app off the ranks and drops its registration; refused while it holds or has reserved a machine.</summary>
    public (bool Ok, string? Why) RemoveApp(string app)
    {
        (bool, string?) res;
        lock (gate)
        {
            if (d.Grants.Any(g => Same(g.App, app))) res = (false, $"{app} is using a machine");
            else if (d.Reservations.Any(x => Same(x.App, app))) res = (false, $"{app} has a reservation");
            else if (RankIndex(app) < 0 && !d.Apps.Any(a => Same(a.Name, app))) res = (false, $"no app named {app}");
            else
            {
                var i = RankIndex(app);
                if (i >= 0) d.Ranks.RemoveAt(i);
                d.Apps.RemoveAll(a => Same(a.Name, app));
                d.Waiting.RemoveAll(w => Same(w.App, app));   // a removed app's place in any line goes with it
                Say($"{app} removed");
                res = (true, null);
            }
        }
        Notify();
        return res;
    }

    private bool IsMachineKey(string key) => d.Machines().Any(m => m.Key == key);
}
