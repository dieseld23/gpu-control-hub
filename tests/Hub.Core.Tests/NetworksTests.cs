using Hub.Core;

namespace Hub.Core.Tests;

/// <summary>A system can have several network addresses (say a cable and a radio), in order of preference; a system saved
/// with one address (an old state file, an old client) has one.</summary>
public sealed class NetworksTests : IDisposable
{
    private readonly FakeClock clock = new();
    private readonly string dir = Directory.CreateTempSubdirectory("hub-net-").FullName;
    public void Dispose() => Directory.Delete(dir, true);
    private HubRules New() => new(clock, T.Seeded());

    private static readonly SystemInfo Atlas = new("atlas", "Atlas", "192.0.2.26", "user");

    [Fact]
    public void OldSystem_HasOneNetwork()
    {
        var n = SystemInfo.NetworksOf(Atlas);
        Assert.Equal(new[] { new NetAddress("Network", "192.0.2.26") }, n);
    }

    [Fact]
    public void OldBody_KeepsTheOtherNetworks()
    {
        var h = New();
        var nets = new[] { new NetAddress("Ethernet", "192.0.2.26"), new NetAddress("Wi-Fi", "192.0.2.27") };
        Assert.True(h.SaveSystem(Atlas with { Networks = nets }, isNew: false).Ok);
        // an old client's body: one address, no networks
        Assert.True(h.SaveSystem(Atlas with { Name = "Atlas 2" }, isNew: false).Ok);
        Assert.Equal(nets, SystemInfo.NetworksOf(h.Snapshot().Systems.Single(x => x.Key == "atlas")));
        Assert.True(h.SaveSystem(Atlas with { Address = "192.0.2.40" }, isNew: false).Ok);
        Assert.Equal(new[] { new NetAddress("Ethernet", "192.0.2.40"), nets[1] }, SystemInfo.NetworksOf(h.Snapshot().Systems.Single(x => x.Key == "atlas")));
        Assert.True(h.SaveSystem(Atlas with { Address = "192.0.2.27" }, isNew: false).Ok);   // the Wi-Fi address: it goes first
        Assert.Equal(new[] { nets[1], new NetAddress("Ethernet", "192.0.2.40") }, SystemInfo.NetworksOf(h.Snapshot().Systems.Single(x => x.Key == "atlas")));
    }

    [Fact]
    public void Save_WithNetworks_KeepsOrder_AddressIsFirst()
    {
        var h = New();
        var nets = new[] { new NetAddress("Ethernet", "192.0.2.26"), new NetAddress("Wi-Fi", "192.0.2.27") };
        var r = h.SaveSystem(Atlas with { Address = "", Networks = nets }, isNew: false);
        Assert.True(r.Ok, r.Why);
        var s = h.Snapshot().Systems.Single(x => x.Key == "atlas");
        Assert.Equal(nets, SystemInfo.NetworksOf(s));
        Assert.Equal("192.0.2.26", s.Address);
    }

    [Fact]
    public void Save_RejectsBadNetworks()
    {
        var h = New();
        NetAddress N(string label, string address) => new(label, address);
        foreach (var bad in new[]
        {
            new NetAddress[0],
            Enumerable.Range(1, 5).Select(i => N($"Net {i}", $"192.0.2.{i}")).ToArray(),
            new[] { N("", "192.0.2.26") },
            new[] { N(new string('l', 21), "192.0.2.26") },
            new[] { N("Ethernet", "192.0.2.1; rm") },
            new[] { N("Ethernet", "192.0.2.26"), N("Wi-Fi", "192.0.2.26") },
        })
        {
            var r = h.SaveSystem(Atlas with { Networks = bad }, isNew: false);
            Assert.False(r.Ok, string.Join(",", bad.Select(b => b.ToString())));
            Assert.False(string.IsNullOrWhiteSpace(r.Why));
        }
    }

    [Fact]
    public void OldStateFile_Loads()
    {
        var path = Path.Combine(dir, "state.json");
        File.WriteAllText(path, """{"ranks":["Alpha"],"systems":[{"key":"atlas","name":"Atlas","address":"192.0.2.26","user":"user"}]}""");
        var d = HubStore.Load(path, clock, _ => { });
        Assert.Equal(new[] { new NetAddress("Network", "192.0.2.26") }, SystemInfo.NetworksOf(d.Systems.Single()));
    }

    [Fact]
    public void SamplerSync_IgnoresNetworkEdits()
    {
        var set = new SamplerSet((m, name) => new NullSampler(), default);
        Assert.True(set.Sync(new[] { Atlas }));
        Assert.False(set.Sync(new[] { Atlas with { Networks = new[] { new NetAddress("Ethernet", "192.0.2.26"), new NetAddress("Wi-Fi", "192.0.2.27") } } }));
    }

    private sealed class NullSampler : ISampler
    {
        public Reading? Latest => null;
        public void Start(CancellationToken ct) { }
        public void Rename(string name) { }
        public Task CheckNow() => Task.CompletedTask;
    }
}
