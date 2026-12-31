using Hub.Core;

namespace Hub.Core.Tests;

/// <summary>A cable link joins two machines (This PC included) with an address at each end; only those two ends use it.</summary>
public sealed class CableLinksTests : IDisposable
{
    private readonly FakeClock clock = new();
    private readonly string dir = Directory.CreateTempSubdirectory("hub-cable-").FullName;
    public void Dispose() => Directory.Delete(dir, true);
    private HubRules New() => new(clock, T.Seeded());

    private static CableLink PcAtlas => new("", "Cable", Machine.Pc, "198.51.100.1", M.Atlas, "198.51.100.2");
    private static CableLink AtlasBolt => new("", "Cable", M.Atlas, "203.0.113.1", M.Bolt, "203.0.113.2");

    [Fact]
    public void Save_PcToSystem_And_SystemToSystem()
    {
        var h = New();
        Assert.True(h.SaveCableLink(PcAtlas, isNew: true).Ok);
        Assert.True(h.SaveCableLink(AtlasBolt, isNew: true).Ok);
        var links = h.CableLinks();
        Assert.Equal(2, links.Count);
        Assert.All(links, l => Assert.Matches("^[0-9a-f]{12}$", l.Id));
        Assert.Equal(2, h.Snapshot().CableLinks.Count);
    }

    [Fact]
    public void Save_Rejects()
    {
        var h = New();
        Assert.True(h.SaveCableLink(PcAtlas, isNew: true).Ok);
        foreach (var bad in new[]
        {
            AtlasBolt with { B = M.Atlas },                       // the same machine at both ends
            AtlasBolt with { B = new Machine("nope") },           // unknown machine
            AtlasBolt with { AddressA = "203.0.113.1; rm" },      // bad address
            AtlasBolt with { AddressB = "192.0.2.22" },           // Bolt's network address
            PcAtlas with { AddressB = "198.51.100.9" },           // a second link for the PC-Atlas pair
            PcAtlas with { A = M.Atlas, AddressA = "198.51.100.9", B = Machine.Pc, AddressB = "198.51.100.8" },   // same pair, ends swapped
            AtlasBolt with { Label = "" },
        })
        {
            var r = h.SaveCableLink(bad, isNew: true);
            Assert.False(r.Ok, bad.ToString());
            Assert.False(string.IsNullOrWhiteSpace(r.Why));
        }
    }

    [Fact]
    public void Edit_And_Remove()
    {
        var h = New();
        h.SaveCableLink(PcAtlas, isNew: true);
        var l = h.CableLinks().Single();
        Assert.True(h.SaveCableLink(l with { AddressB = "198.51.100.3", BackupOnly = true }, isNew: false).Ok);
        Assert.Equal(("198.51.100.3", true), (h.CableLinks().Single().AddressB, h.CableLinks().Single().BackupOnly));
        Assert.False(h.SaveCableLink(l with { Id = "000000000000" }, isNew: false).Ok);
        Assert.True(h.RemoveCableLink(l.Id).Ok);
        Assert.Empty(h.CableLinks());
        Assert.False(h.RemoveCableLink(l.Id).Ok);
    }

    [Fact]
    public void RemoveSystem_DropsItsLinks()
    {
        var h = New();
        h.SaveCableLink(PcAtlas, isNew: true);
        h.SaveCableLink(AtlasBolt, isNew: true);
        Assert.True(h.RemoveSystem("bolt").Ok);
        var left = h.CableLinks().Single();
        Assert.Equal((Machine.Pc, M.Atlas), (left.A, left.B));
    }

    [Fact]
    public void OldStateFile_NoCableLinks_LoadsEmpty()
    {
        var path = Path.Combine(dir, "state.json");
        File.WriteAllText(path, """{"ranks":["Alpha"],"systems":[{"key":"atlas","name":"Atlas","address":"192.0.2.26","user":"user"}]}""");
        Assert.Empty(HubStore.Load(path, clock, _ => { }).CableLinks);
    }

    [Fact]
    public void SavedLinks_LoadBack()
    {
        var path = Path.Combine(dir, "state.json");
        var h = New();
        h.SaveCableLink(PcAtlas, isNew: true);
        HubStore.Save(path, h.Snapshot());
        var l = HubStore.Load(path, clock, _ => { }).CableLinks.Single();
        Assert.Equal((Machine.Pc, "198.51.100.1", M.Atlas, "198.51.100.2"), (l.A, l.AddressA, l.B, l.AddressB));
    }
}
