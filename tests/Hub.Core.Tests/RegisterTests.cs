using Hub.Core;

namespace Hub.Core.Tests;

/// <summary>Apps register themselves with the hub (the hub names no app), and what they say is shown in the window.</summary>
public class RegisterTests
{
    private readonly FakeClock clock = new();
    private HubRules Rules(params string[] ranks) => new(clock, new HubData { Ranks = ranks.ToList(), Systems = M.Systems() });

    private static RegisterRequest Req(string app, string about = "does things", string[]? kinds = null, string[]? machines = null, bool bg = false) =>
        new(app, about, (kinds ?? new[] { app.ToLowerInvariant() }).Select(k => new AppKind(k, bg)).ToList(), machines ?? new[] { "pc" });

    [Fact]
    public void Register_NewApp_JoinsAtTheBottom()
    {
        var h = Rules("Alpha");
        Assert.Equal((true, 2, (string?)null), h.Register(Req("Bravo", "makes clips", new[] { "bravo", "bravo-bg" }, new[] { "pc", "bolt" })));
        var a = Assert.Single(h.Snapshot().Apps);
        Assert.Equal(("Bravo", "makes clips", "pc,bolt", clock.Now), (a.Name, a.About, string.Join(",", a.Machines), a.LastSeen));
        Assert.Equal(new[] { "bravo", "bravo-bg" }, a.Kinds.Select(k => k.Kind));
        Assert.Equal(new[] { "Alpha", "Bravo" }, h.Snapshot().Ranks);
    }

    [Fact]
    public void Register_Again_UpdatesNotRank()
    {
        var h = Rules("Alpha");
        h.Register(Req("Bravo"));
        h.MoveRank("Bravo", 0);
        clock.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal((true, 1, (string?)null), h.Register(Req("Bravo", "new about")));
        var a = Assert.Single(h.Snapshot().Apps);
        Assert.Equal(("new about", clock.Now), (a.About, a.LastSeen));
        Assert.Equal(new[] { "Bravo", "Alpha" }, h.Snapshot().Ranks);
    }

    // The Apps tab must not say "seen 3 h ago" for an app that was asking for machines minutes before.
    [Fact]
    public void LastSeen_FollowsAsksAndCheckIns_NotJustRegister()
    {
        var h = Rules("Alpha");
        h.Register(Req("Bravo"));
        clock.Advance(TimeSpan.FromHours(3));
        var r = h.Ask(new AskRequest("Bravo", "clip", Machine.Pc, StopRecipe.None));
        Assert.True(r.Ok);
        Assert.Equal(clock.Now, Assert.Single(h.Snapshot().Apps).LastSeen);
        clock.Advance(TimeSpan.FromMinutes(2));
        h.CheckIn(r.Id!, null);
        Assert.Equal(clock.Now, Assert.Single(h.Snapshot().Apps).LastSeen);
    }

    [Fact]
    public void LastSeen_AnAskByAnUnregisteredApp_AddsNoRegistration()
    {
        var h = Rules("Alpha");
        Assert.True(h.Ask(new AskRequest("Alpha", "x", Machine.Pc, StopRecipe.None)).Ok);
        Assert.Empty(h.Snapshot().Apps);
    }

    [Fact]
    public void Register_KindOfAnotherApp_Refused()
    {
        var h = Rules();
        h.Register(Req("Alpha", kinds: new[] { "alpha", "alpha-bg" }));
        var r = h.Register(Req("Bravo", kinds: new[] { "bravo", "ALPHA-BG" }));
        Assert.False(r.Ok);
        Assert.Contains("Alpha", r.Why);
        Assert.Single(h.Snapshot().Apps);
    }

    [Fact]
    public void Register_DroppedKind_IsFreeForAnother()
    {
        var h = Rules();
        h.Register(Req("Alpha", kinds: new[] { "alpha", "alpha-bg" }));
        h.Register(Req("Alpha", kinds: new[] { "alpha" }));
        Assert.True(h.Register(Req("Bravo", kinds: new[] { "alpha-bg" })).Ok);
    }

    [Theory]
    [InlineData("", "ok", "k", "pc")]
    [InlineData("12345678901234567890123456789012345678901", "ok", "k", "pc")]
    [InlineData("Alpha", "201", "k", "pc")]
    [InlineData("Alpha", "ok", "", "pc")]
    [InlineData("Alpha", "ok", "123456789012345678901", "pc")]
    public void Register_Limits(string app, string about, string kind, string machine)
    {
        if (about == "201") about = new string('a', 201);
        var r = Rules().Register(new RegisterRequest(app, about, new[] { new AppKind(kind, false) }, new[] { machine }));
        Assert.False(r.Ok);
        Assert.False(string.IsNullOrWhiteSpace(r.Why));
    }

    [Fact]
    public void Register_RemovedSystem_IsKeptAndKindsWork()
    {
        var h = Rules();
        Assert.True(h.RemoveSystem("bolt").Ok);
        var r = h.Register(Req("Bravo", "makes clips", new[] { "bravo", "bravo-bg" }, new[] { "pc", "Bolt", "mars" }));
        Assert.Equal((true, 1, (string?)null), r);
        var a = Assert.Single(h.Snapshot().Apps);
        Assert.Equal("pc,bolt,mars", string.Join(",", a.Machines));
        Assert.Equal(new[] { "bravo", "bravo-bg" }, a.Kinds.Select(k => k.Kind));
        Assert.True(h.Ask(T.Ask("Bravo", Machine.Pc)).Ok);
    }

    [Fact]
    public void Register_NoKinds_IsFine()
    {
        var r = Rules().Register(new RegisterRequest("Delta", "sessions", Array.Empty<AppKind>(), Array.Empty<string>()));
        Assert.True(r.Ok);
    }

    [Fact]
    public void RemoveApp_RefusedWhileHoldingOrReserved()
    {
        var h = Rules("Alpha", "Bravo");
        h.Register(Req("Alpha"));
        var g = h.Ask(T.Ask("Alpha", Machine.Pc));
        Assert.False(h.RemoveApp("Alpha").Ok);
        h.Done(g.Id!);
        h.Reserve("Alpha", Machine.Pc, 10, byUser: true);
        var r = h.RemoveApp("Alpha");
        Assert.False(r.Ok);
        Assert.False(string.IsNullOrWhiteSpace(r.Why));
        h.CancelReserve(Machine.Pc, "Alpha");
        Assert.Equal((true, (string?)null), h.RemoveApp("Alpha"));
        Assert.Equal(new[] { "Bravo" }, h.Snapshot().Ranks);
        Assert.Empty(h.Snapshot().Apps);
    }

    [Fact]
    public void Register_OwnOrder_IsKept()
    {
        var h = Rules();
        h.Register(new RegisterRequest("Alpha", "x", new[] { new AppKind("alpha", false, OwnOrder: true), new AppKind("alpha-bg", true) }, Array.Empty<string>()));
        var k = h.Snapshot().Apps.Single().Kinds;
        Assert.Equal((true, false), (k[0].OwnOrder, k[1].OwnOrder));
    }

    // ---- a standing service an app keeps running (a systemd unit on a system) shows as that app's ----

    private static RegisterRequest WithServices(string app, params (string Machine, string Unit)[] s) =>
        new(app, "x", new[] { new AppKind(app.ToLowerInvariant(), false) }, new[] { "atlas" }, s.Select(x => new AppService(x.Machine, x.Unit)).ToList());

    [Fact]
    public void Register_Services_AreKept()
    {
        var h = Rules();
        Assert.True(h.Register(WithServices("Bravo", ("Atlas", " bravo-imagegen.service "), ("atlas", "bravo-imagegen.service"))).Ok);
        var s = Assert.Single(h.Snapshot().Apps.Single().Services!);
        Assert.Equal(("atlas", "bravo-imagegen.service"), (s.Machine, s.Unit));
    }

    [Fact]
    public void Register_ServiceOfAnotherApp_Refused()
    {
        var h = Rules();
        h.Register(WithServices("Alpha", ("atlas", "shared-imagegen.service")));
        var r = h.Register(WithServices("Bravo", ("atlas", "shared-imagegen")));
        Assert.False(r.Ok);
        Assert.Contains("Alpha", r.Why);
        Assert.True(h.Register(WithServices("Bravo", ("bolt", "shared-imagegen.service"))).Ok);   // another machine: its own
    }

    [Theory]
    [InlineData("atlas", "")]
    [InlineData("", "x.service")]
    [InlineData("atlas", "two words.service")]
    [InlineData("atlas", "x;reboot")]
    public void Register_BadService_Refused(string machine, string unit)
    {
        var r = Rules().Register(WithServices("Bravo", (machine, unit)));
        Assert.False(r.Ok);
        Assert.Contains("service", r.Why);
    }

    [Fact]
    public void Register_AgainWithoutServices_DropsThem()
    {
        var h = Rules();
        h.Register(WithServices("Bravo", ("atlas", "bravo-imagegen.service")));
        h.Register(WithServices("Bravo"));
        Assert.Empty(h.Snapshot().Apps.Single().Services!);
    }
}
