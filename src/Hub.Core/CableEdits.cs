namespace Hub.Core;

/// <summary>A cable row in the Edit system box: the system's own end first (Mine), then the machine at the other end
/// and its address. Id is null for a row added in the box.</summary>
public sealed record CableRow(string? Id, string Label, Machine Other, string Mine, string Theirs);

/// <summary>The cables section of the Edit system box (user 12-19: "add thunderbolt to the systems edit options and
/// config there"): the system's cable links as rows, and the rows back into links to save and links to remove.</summary>
public static class CableEdits
{
    public const string DefaultLabel = "Thunderbolt";

    public static IReadOnlyList<CableRow> RowsFor(Machine m, IEnumerable<CableLink> links) =>
        links.Where(l => l.Has(m))
             .Select(l => l.A == m ? new CableRow(l.Id, l.Label, l.B, l.AddressA, l.AddressB)
                                   : new CableRow(l.Id, l.Label, l.A, l.AddressB, l.AddressA))
             .ToList();

    /// <summary>Links to save (isNew for rows added in the box; edited links keep their id and backup-only setting,
    /// unchanged ones are left out) and ids of m's links whose rows were removed.</summary>
    public static (IReadOnlyList<(CableLink Link, bool IsNew)> Save, IReadOnlyList<string> Remove) Plan(
        Machine m, IEnumerable<CableLink> links, IEnumerable<CableRow> rows)
    {
        var mine = links.Where(l => l.Has(m)).ToList();
        var before = RowsFor(m, mine);
        var save = new List<(CableLink, bool)>();
        var kept = new HashSet<string>();
        foreach (var r in rows)
        {
            var label = string.IsNullOrWhiteSpace(r.Label) ? DefaultLabel : r.Label.Trim();
            var row = r with { Label = label, Mine = r.Mine.Trim(), Theirs = r.Theirs.Trim() };
            var old = row.Id is null ? null : mine.FirstOrDefault(l => l.Id == row.Id);
            if (old is null) { save.Add((new CableLink("", label, m, row.Mine, row.Other, row.Theirs), true)); continue; }
            kept.Add(old.Id);
            if (before.Contains(row)) continue;
            save.Add((new CableLink(old.Id, label, m, row.Mine, row.Other, row.Theirs, old.BackupOnly), false));
        }
        return (save, mine.Where(l => !kept.Contains(l.Id)).Select(l => l.Id).ToList());
    }
}
