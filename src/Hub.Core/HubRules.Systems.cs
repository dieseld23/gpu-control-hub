using System.Text.RegularExpressions;

namespace Hub.Core;

/// <summary>Remote systems: added, edited and removed by the user (Settings). This PC is always there.</summary>
public sealed partial class HubRules
{
    // never a leading dash: ssh would read the key or the address as an option
    private static readonly Regex KeyRx = new("^[a-z0-9][a-z0-9-]{0,19}$"), UserRx = new("^[a-z_][a-z0-9_-]{0,31}$"),
        AddressRx = new("^[A-Za-z0-9.:][A-Za-z0-9.:-]{0,252}$");

    /// <summary>What is wrong with a system's fields, or null.</summary>
    public static string? SystemProblem(SystemInfo s)
    {
        if (s.Key == "pc") return "pc is This PC - pick another key";
        if (!KeyRx.IsMatch(s.Key)) return "key: 1 to 20 small letters, digits or dashes (not a dash first)";
        if (s.Name.Length is < 1 or > 30) return "name: 1 to 30 characters";
        if (!AddressRx.IsMatch(s.Address)) return "address: a host name or IP address (not a dash first)";
        if (!UserRx.IsMatch(s.User)) return "user: the Linux user name (small letters, digits, _ or -)";
        return null;
    }

    public (bool Ok, string? Why) SaveSystem(SystemInfo s, bool isNew)
    {
        (bool, string?) res;
        lock (gate) res = SaveSystemLocked(s, isNew);
        Notify();
        return res;
    }

    private (bool, string?) SaveSystemLocked(SystemInfo s, bool isNew)
    {
        IReadOnlyList<NetAddress>? nets = s.Networks?.Select(n => new NetAddress((n.Label ?? "").Trim(), (n.Address ?? "").Trim())).ToList();
        // an old body (one address, no networks) on a system with several: the others are kept - the address is its
        // first network address (a listed one moves to the front, else it replaces the first)
        if (nets is null && !isNew && d.Systems.FirstOrDefault(x => x.Key == (s.Key ?? "").Trim()) is { Networks.Count: > 1 } old)
        {
            var a = (s.Address ?? "").Trim();
            var have = old.Networks!.ToList();
            nets = have.FirstOrDefault(n => n.Address == a) is { } listed
                ? have.Where(n => n != listed).Prepend(listed).ToList()
                : have.Skip(1).Prepend(have[0] with { Address = a }).ToList();
        }
        if (nets is not null && NetworksProblem(nets) is { } bad) return (false, bad);
        var t = new SystemInfo((s.Key ?? "").Trim(), (s.Name ?? "").Trim(), nets is null ? (s.Address ?? "").Trim() : nets[0].Address,
            (s.User ?? "").Trim(), nets);
        if (SystemProblem(t) is { } why) return (false, why);
        var i = d.Systems.FindIndex(x => x.Key == t.Key);
        if (isNew && i >= 0) return (false, $"a system with key {t.Key} already exists");
        if (!isNew && i < 0) return (false, $"no such system: {t.Key}");
        if (isNew) d.Systems.Add(t); else d.Systems[i] = t;
        Say($"{(isNew ? "added" : "changed")} system {t.Name} ({t.Key}: {t.User}@{string.Join(", ", SystemInfo.NetworksOf(t).Select(n => $"{n.Label} {n.Address}"))})");
        return (true, null);
    }

    public const int MaxNetworks = 4;

    /// <summary>What is wrong with a system's network addresses (1 to 4, label 1-20 characters, valid and different
    /// addresses), or null.</summary>
    public static string? NetworksProblem(IReadOnlyList<NetAddress> nets)
    {
        if (nets.Count is < 1 or > MaxNetworks) return $"network addresses: 1 to {MaxNetworks}";
        foreach (var n in nets)
        {
            if (n.Label.Length is < 1 or > 20) return "network address label: 1 to 20 characters";
            if (!AddressRx.IsMatch(n.Address)) return $"{n.Label}: a host name or IP address (not a dash first)";
        }
        if (nets.Select(n => n.Address.ToLowerInvariant()).Distinct().Count() != nets.Count) return "the same address is listed twice";
        return null;
    }

    /// <summary>Refused while an app holds or has reserved it; its ignored programs go with it.</summary>
    public (bool Ok, string? Why) RemoveSystem(string key)
    {
        (bool, string?) res;
        lock (gate)
        {
            var m = new Machine((key ?? "").Trim().ToLowerInvariant());
            var s = d.Systems.FirstOrDefault(x => x.Key == m.Key);
            if (m.IsPc) res = (false, "This PC can't be removed");
            else if (s is null) res = (false, $"no such system: {m.Key}");
            else if (d.Grants.FirstOrDefault(g => g.Machine == m) is { } g) res = (false, $"{g.App} is using {s.Name}");
            else if (d.Reservations.FirstOrDefault(r => r.Machine == m && r.Until > clock.Now) is { } r) res = (false, $"{s.Name} is reserved for {r.App}");
            else
            {
                d.Systems.Remove(s);
                d.Ignored.Remove(m);
                d.Reservations.RemoveAll(x => x.Machine == m);
                d.CableLinks.RemoveAll(x => x.Has(m));
                ForgetSystemInLineLocked(m);
                Say($"removed system {s.Name} ({s.Key})");
                res = (true, null);
            }
        }
        Notify();
        return res;
    }
}
