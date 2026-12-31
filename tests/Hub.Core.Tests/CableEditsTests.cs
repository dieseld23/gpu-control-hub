using Hub.Core;
using Xunit;

namespace Hub.Core.Tests;

public class CableEditsTests
{
    private static readonly Machine Lab1 = new("lab1"), Lab2 = new("lab2");

    [Fact]
    public void Rows_OfASystem_ItsEndFirst()
    {
        var links = new[] { new CableLink("x", "Thunderbolt", Lab2, "198.51.100.2", Lab1, "198.51.100.1", true),
                            new CableLink("y", "Thunderbolt", Machine.Pc, "198.51.100.9", Lab2, "198.51.100.10") };
        var rows = CableEdits.RowsFor(Lab1, links);
        var r = Assert.Single(rows);
        Assert.Equal(("x", "Thunderbolt", Lab2, "198.51.100.1", "198.51.100.2"), (r.Id, r.Label, r.Other, r.Mine, r.Theirs));
    }

    [Fact]
    public void Plan_EditsKeepIdAndBackup_NewRowsAdded_MissingRowsRemoved()
    {
        var links = new[] { new CableLink("x", "Thunderbolt", Lab2, "198.51.100.2", Lab1, "198.51.100.1", true),
                            new CableLink("z", "Thunderbolt", Machine.Pc, "198.51.100.5", Lab1, "198.51.100.6"),
                            new CableLink("y", "Thunderbolt", Machine.Pc, "198.51.100.9", Lab2, "198.51.100.10") };
        var rows = new[] { new CableRow("x", "Thunderbolt", Lab2, " 198.51.100.7 ", "198.51.100.2"),
                           new CableRow(null, "", Machine.Pc, "198.51.100.20", "198.51.100.21") };
        var (save, remove) = CableEdits.Plan(Lab1, links, rows);
        Assert.Equal(new[] { "z" }, remove);
        Assert.Equal(2, save.Count);
        Assert.Equal((new CableLink("x", "Thunderbolt", Lab1, "198.51.100.7", Lab2, "198.51.100.2", true), false), save[0]);
        Assert.Equal((new CableLink("", "Thunderbolt", Lab1, "198.51.100.20", Machine.Pc, "198.51.100.21"), true), save[1]);
    }

    [Fact]
    public void Plan_UnchangedRow_NotSavedAgain()
    {
        var links = new[] { new CableLink("x", "Thunderbolt", Lab1, "198.51.100.1", Lab2, "198.51.100.2") };
        var (save, remove) = CableEdits.Plan(Lab1, links, CableEdits.RowsFor(Lab1, links));
        Assert.Empty(save);
        Assert.Empty(remove);
    }
}
