namespace Hub.Core;

/// <summary>Cable links: added, edited and removed by the user (Settings); one per pair of machines.</summary>
public sealed partial class HubRules
{
    public IReadOnlyList<CableLink> CableLinks() { lock (gate) return d.CableLinks.ToList(); }

    public (bool Ok, string? Why) SaveCableLink(CableLink l, bool isNew)
    {
        (bool, string?) res;
        lock (gate) res = SaveCableLinkLocked(l, isNew);
        Notify();
        return res;
    }

    private (bool, string?) SaveCableLinkLocked(CableLink l, bool isNew)
    {
        var t = l with { Label = (l.Label ?? "").Trim(), AddressA = (l.AddressA ?? "").Trim(), AddressB = (l.AddressB ?? "").Trim() };
        if (t.Label.Length is < 1 or > 20) return (false, "label: 1 to 20 characters");
        if (t.A == t.B) return (false, "a cable joins two different machines");
        foreach (var (m, addr) in new[] { (t.A, t.AddressA), (t.B, t.AddressB) })
        {
            if (!HasMachineLocked(m)) return (false, $"no such system: {m.Key}");
            if (!AddressRx.IsMatch(addr)) return (false, $"{d.NameOf(m)}'s end: a host name or IP address (not a dash first)");
            var sys = d.Systems.FirstOrDefault(s => s.Key == m.Key);
            if (sys is not null && SystemInfo.NetworksOf(sys).Any(n => string.Equals(n.Address, addr, StringComparison.OrdinalIgnoreCase)))
                return (false, $"{addr} is one of {sys.Name}'s network addresses - a cable end needs its own address");
        }
        if (string.Equals(t.AddressA, t.AddressB, StringComparison.OrdinalIgnoreCase)) return (false, "the two ends need different addresses");
        var i = isNew ? -1 : d.CableLinks.FindIndex(x => x.Id == t.Id);
        if (!isNew && i < 0) return (false, "no such cable link");
        if (d.CableLinks.Where((x, j) => j != i).FirstOrDefault(x => x.Joins(t.A, t.B)) is { } other)
            return (false, $"{d.NameOf(t.A)} and {d.NameOf(t.B)} already have a cable link ({other.Label})");
        if (isNew) { t = t with { Id = NewId() }; d.CableLinks.Add(t); } else d.CableLinks[i] = t;
        Say($"{(isNew ? "added" : "changed")} cable link {t.Label}: {d.NameOf(t.A)} {t.AddressA} <-> {d.NameOf(t.B)} {t.AddressB}{(t.BackupOnly ? " (backup only)" : "")}");
        return (true, null);
    }

    public (bool Ok, string? Why) RemoveCableLink(string id)
    {
        (bool, string?) res;
        lock (gate)
        {
            var l = d.CableLinks.FirstOrDefault(x => x.Id == id);
            if (l is null) res = (false, "no such cable link");
            else
            {
                d.CableLinks.Remove(l);
                Say($"removed cable link {l.Label}: {d.NameOf(l.A)} <-> {d.NameOf(l.B)}");
                res = (true, null);
            }
        }
        Notify();
        return res;
    }

    private bool HasMachineLocked(Machine m) => m.IsPc || d.Systems.Any(s => s.Key == m.Key);
}
