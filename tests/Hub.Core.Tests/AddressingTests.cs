using Hub.Core;

namespace Hub.Core.Tests;

/// <summary>Which address an app should use to reach a system: from This PC the route the hub is using; between two systems
/// their cable when it's up (not a backup-only one), else the system's working network address.</summary>
public class AddressingTests
{
    private readonly FakeClock clock = new();
    private const string Eth = "192.0.2.26", Wifi = "192.0.2.27";
    private static readonly Route PcCable = new("Cable", "198.51.100.2", true), EthR = new("Ethernet", Eth, false), WifiR = new("Wi-Fi", Wifi, false);
    private static readonly Dictionary<string, bool?> NoPairs = new();

    private static HubData Data(bool backupOnly = false)
    {
        var d = T.Seeded();
        d.Systems[0] = d.Systems[0] with { Networks = new[] { new NetAddress("Ethernet", Eth), new NetAddress("Wi-Fi", Wifi) } };
        d.CableLinks.Add(new CableLink("c1", "Cable", Machine.Pc, "198.51.100.1", M.Atlas, "198.51.100.2"));
        d.CableLinks.Add(new CableLink("c3", "Cable 3", M.Bolt, "203.0.113.2", M.Atlas, "203.0.113.1", backupOnly));
        return d;
    }

    private RouteBook Book(params (Route R, double? Ms)[] a)
    {
        var b = new RouteBook();
        var d = Data();
        b.Pick(M.Atlas, Routes.FromPc(d, M.Atlas), a.ToDictionary(x => x.R, x => x.Ms), clock.Now);
        return b;
    }

    [Fact]
    public void FromPc_CableUp() =>
        Assert.Equal(("198.51.100.2", "Cable"), Addressing.Of(Data(), Book((PcCable, 0.2), (EthR, 0.4)), NoPairs, M.Atlas, Machine.Pc));

    [Fact]
    public void FromPc_OnFallback() =>
        Assert.Equal((Wifi, "Wi-Fi"), Addressing.Of(Data(), Book((PcCable, null), (EthR, null), (WifiR, 3.0)), NoPairs, M.Atlas, Machine.Pc));

    [Fact]
    public void FromPc_NotCheckedYet_FirstNetwork() =>
        Assert.Equal((Eth, "Ethernet"), Addressing.Of(Data(), new RouteBook(), NoPairs, M.Atlas, Machine.Pc));

    [Fact]
    public void BetweenSystems_PairCableUp() =>
        Assert.Equal(("203.0.113.1", "Cable 3"), Addressing.Of(Data(), new RouteBook(), new Dictionary<string, bool?> { ["c3"] = true }, M.Atlas, M.Bolt));

    [Fact]
    public void BetweenSystems_PairCableDown_WorkingNetwork()
    {
        var pairs = new Dictionary<string, bool?> { ["c3"] = false };
        Assert.Equal((Eth, "Ethernet"), Addressing.Of(Data(), new RouteBook(), pairs, M.Atlas, M.Bolt));
        // Ethernet unplugged: the network address the hub sees working (not the PC's own cable)
        Assert.Equal((Wifi, "Wi-Fi"), Addressing.Of(Data(), Book((PcCable, 0.2), (EthR, null), (WifiR, 3.0)), pairs, M.Atlas, M.Bolt));
    }

    [Fact]
    public void BetweenSystems_BackupOnlyCable_NotUsed() =>
        Assert.Equal((Eth, "Ethernet"), Addressing.Of(Data(backupOnly: true), new RouteBook(), new Dictionary<string, bool?> { ["c3"] = true }, M.Atlas, M.Bolt));

    [Fact]
    public void NoAnswer_UnknownTarget_SameMachine_OrPcTarget()
    {
        Assert.Null(Addressing.Of(Data(), new RouteBook(), NoPairs, new Machine("nope"), Machine.Pc));
        Assert.Null(Addressing.Of(Data(), new RouteBook(), NoPairs, M.Atlas, M.Atlas));
        Assert.Null(Addressing.Of(Data(), new RouteBook(), NoPairs, Machine.Pc, M.Atlas));
        Assert.Null(Addressing.Of(Data(), new RouteBook(), NoPairs, M.Atlas, new Machine("nope")));
    }
}
