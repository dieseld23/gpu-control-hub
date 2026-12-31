using Hub.Core;

namespace Hub.Core.Tests;

/// <summary>Which way the hub reaches a system from This PC: a cable to the PC first, then the network addresses in order;
/// down to a lower route after 2 failed checks when it answers, back up after 3 passed checks.</summary>
public class RoutesTests
{
    private readonly FakeClock clock = new();
    private static readonly Route Cable = new("Cable", "198.51.100.2", true);
    private static readonly Route Eth = new("Ethernet", "192.0.2.26", false);
    private static readonly Route Wifi = new("Wi-Fi", "192.0.2.27", false);
    private static readonly Route[] Three = { Cable, Eth, Wifi };

    private static HubData Data(bool backupOnly = false)
    {
        var d = T.Seeded();
        d.Systems[0] = d.Systems[0] with { Networks = new[] { new NetAddress("Ethernet", "192.0.2.26"), new NetAddress("Wi-Fi", "192.0.2.27") } };
        d.CableLinks.Add(new CableLink("c1", "Cable", Machine.Pc, "198.51.100.1", M.Atlas, "198.51.100.2", backupOnly));
        return d;
    }

    private static Dictionary<Route, double?> Answers(params (Route R, double? Ms)[] a) => a.ToDictionary(x => x.R, x => x.Ms);

    [Fact]
    public void FromPc_CableFirst_ThenNetworks() => Assert.Equal(Three, Routes.FromPc(Data(), M.Atlas));

    [Fact]
    public void FromPc_BackupOnlyCable_Last() => Assert.Equal(new[] { Eth, Wifi, Cable }, Routes.FromPc(Data(backupOnly: true), M.Atlas));

    [Fact]
    public void FromPc_NoCable_OldSystem_OneNetwork() =>
        Assert.Equal(new[] { new Route("Network", "192.0.2.22", false) }, Routes.FromPc(T.Seeded(), M.Bolt));

    [Fact]
    public void Pick_FirstThatAnswers()
    {
        var b = new RouteBook();
        Assert.Equal(Eth, b.Pick(M.Atlas, Three, Answers((Cable, null), (Eth, 0.4), (Wifi, 3.0)), clock.Now));
        Assert.Equal(Eth, b.Current(M.Atlas));
        Assert.Equal(new (Route, bool?, double?)[] { (Cable, false, null), (Eth, true, 0.4), (Wifi, true, 3.0) }, b.Status(M.Atlas));
    }

    [Fact]
    public void Pick_NothingAnswers_LeavesCurrent()
    {
        var b = new RouteBook();
        b.Pick(M.Atlas, Three, Answers((Cable, null), (Eth, 0.4), (Wifi, null)), clock.Now);
        Assert.Null(b.Pick(M.Atlas, Three, Answers((Cable, null), (Eth, null), (Wifi, null)), clock.Now));
        Assert.Equal(Eth, b.Current(M.Atlas));
    }

    [Fact]
    public void Down_AfterTwoFails_WhenLowerAnswers()
    {
        var b = new RouteBook();
        b.Pick(M.Atlas, Three, Answers((Cable, 0.2), (Eth, 0.4), (Wifi, 3.0)), clock.Now);
        Assert.Null(b.Report(M.Atlas, Three, Cable, null, clock.Now));          // one fail: stays
        Assert.Null(b.Report(M.Atlas, Three, Eth, 0.5, clock.Now));
        Assert.Equal(Eth, b.Report(M.Atlas, Three, Cable, null, clock.Now));     // second fail, Ethernet answers
        Assert.Equal(Eth, b.Current(M.Atlas));
    }

    [Fact]
    public void NoSwitch_WhenNothingAnswers()
    {
        var b = new RouteBook();
        b.Pick(M.Atlas, Three, Answers((Cable, 0.2), (Eth, null), (Wifi, null)), clock.Now);
        for (var i = 0; i < 10; i++)
            foreach (var r in Three) Assert.Null(b.Report(M.Atlas, Three, r, null, clock.Now));
        Assert.Equal(Cable, b.Current(M.Atlas));
    }

    [Fact]
    public void Up_AfterThreePasses()
    {
        var b = new RouteBook();
        b.Pick(M.Atlas, Three, Answers((Cable, null), (Eth, null), (Wifi, 3.0)), clock.Now);
        Assert.Null(b.Report(M.Atlas, Three, Eth, 0.4, clock.Now));
        Assert.Null(b.Report(M.Atlas, Three, Eth, 0.4, clock.Now));
        Assert.Equal(Eth, b.Report(M.Atlas, Three, Eth, 0.4, clock.Now));
    }

    [Fact]
    public void Up_StreakBroken_StartsOver()
    {
        var b = new RouteBook();
        b.Pick(M.Atlas, Three, Answers((Cable, null), (Eth, null), (Wifi, 3.0)), clock.Now);
        b.Report(M.Atlas, Three, Eth, 0.4, clock.Now);
        b.Report(M.Atlas, Three, Eth, 0.4, clock.Now);
        b.Report(M.Atlas, Three, Eth, null, clock.Now);
        Assert.Null(b.Report(M.Atlas, Three, Eth, 0.4, clock.Now));
        Assert.Equal(Wifi, b.Current(M.Atlas));
    }

    [Fact]
    public void CandidatesChanged_CurrentGone_RepicksBest()
    {
        var b = new RouteBook();
        b.Pick(M.Atlas, Three, Answers((Cable, null), (Eth, 0.4), (Wifi, 3.0)), clock.Now);
        var wifi2 = new Route("Wi-Fi 2", "192.0.2.28", false);
        var now = new[] { wifi2, Wifi };                          // the user removed Ethernet (and the cable)
        Assert.Equal(now, b.Due(M.Atlas, now, clock.Now));       // no current: everything is due at once
        Assert.Null(b.Current(M.Atlas));
        Assert.Equal(wifi2, b.Report(M.Atlas, now, wifi2, 1.0, clock.Now));
    }

    [Fact]
    public void Due_CurrentEvery10s_BetterEvery30s_OnlyWhileOnFallback()
    {
        var b = new RouteBook();
        var t0 = clock.Now;
        b.Pick(M.Atlas, Three, Answers((Cable, 0.2), (Eth, 0.4), (Wifi, 3.0)), t0);
        Assert.Empty(b.Due(M.Atlas, Three, t0.AddSeconds(5)));
        Assert.Equal(new[] { Cable }, b.Due(M.Atlas, Three, t0.AddSeconds(10)));     // on the best route: nothing better to look at
        b.Report(M.Atlas, Three, Cable, 0.2, t0.AddSeconds(10));
        b.Report(M.Atlas, Three, Cable, 0.2, t0.AddSeconds(20));
        Assert.Equal(new[] { Cable, Eth, Wifi }, b.Due(M.Atlas, Three, t0.AddSeconds(30)));   // lower ones every 30 s, so the card knows they're connected

        var c = new RouteBook();
        c.Pick(M.Atlas, Three, Answers((Cable, null), (Eth, null), (Wifi, 3.0)), t0);
        Assert.Equal(new[] { Wifi }, c.Due(M.Atlas, Three, t0.AddSeconds(10)));
        c.Report(M.Atlas, Three, Wifi, 3.0, t0.AddSeconds(10));
        Assert.Equal(new[] { Wifi }, c.Due(M.Atlas, Three, t0.AddSeconds(20)));        // better ones: not yet (20 s)
        c.Report(M.Atlas, Three, Wifi, 3.0, t0.AddSeconds(25));
        Assert.Equal(new[] { Cable, Eth }, c.Due(M.Atlas, Three, t0.AddSeconds(30)));
    }

    [Fact]
    public void Due_BetterRouteAnswering_CheckedEvery10s()
    {
        var c = new RouteBook();
        var t0 = clock.Now;
        c.Pick(M.Atlas, Three, Answers((Cable, null), (Eth, null), (Wifi, 3.0)), t0);
        c.Report(M.Atlas, Three, Cable, null, t0.AddSeconds(30));
        c.Report(M.Atlas, Three, Eth, 0.4, t0.AddSeconds(30));                        // Ethernet is back: one pass
        c.Report(M.Atlas, Three, Wifi, 3.0, t0.AddSeconds(30));
        Assert.Equal(new[] { Eth, Wifi }, c.Due(M.Atlas, Three, t0.AddSeconds(40)));    // so it's looked at every 10 s
    }

    [Fact]
    public void Due_CurrentFailing_LowerRoutesLookedAt()
    {
        var b = new RouteBook();
        var t0 = clock.Now;
        b.Pick(M.Atlas, Three, Answers((Cable, 0.2), (Eth, 0.4), (Wifi, 3.0)), t0);
        b.Report(M.Atlas, Three, Cable, null, t0.AddSeconds(10));
        Assert.Equal(Three, b.Due(M.Atlas, Three, t0.AddSeconds(20)));
    }

    [Fact]
    public void Due_RouteInUseFailing_CheckedAgainAfter2s_WithTheLowerOnes()
    {
        var b = new RouteBook();
        var t0 = clock.Now;
        b.Pick(M.Atlas, Three, Answers((Cable, 0.2), (Eth, 0.4), (Wifi, 3.0)), t0);
        b.Report(M.Atlas, Three, Cable, null, t0.AddSeconds(10));                    // the cable was pulled: first failed check
        Assert.DoesNotContain(Cable, b.Due(M.Atlas, Three, t0.AddSeconds(11)));       // not hammered
        Assert.Equal(Three, b.Due(M.Atlas, Three, t0.AddSeconds(12)));               // the second check 2 s on, not 10 - with the lower routes, to have somewhere to go
    }

    [Fact]
    public void Due_SystemOff_BackToEvery10s()
    {
        var b = new RouteBook();
        var t0 = clock.Now;
        b.Pick(M.Atlas, Three, Answers((Cable, 0.2), (Eth, null), (Wifi, null)), t0);
        foreach (var sec in new[] { 10, 12, 14 }) b.Report(M.Atlas, Three, Cable, null, t0.AddSeconds(sec));   // three in a row: off, not a blip
        Assert.DoesNotContain(Cable, b.Due(M.Atlas, Three, t0.AddSeconds(16)));
        Assert.Contains(Cable, b.Due(M.Atlas, Three, t0.AddSeconds(24)));
    }
}
