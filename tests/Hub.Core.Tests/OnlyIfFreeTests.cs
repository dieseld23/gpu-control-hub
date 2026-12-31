using Hub.Core;

namespace Hub.Core.Tests;

/// <summary>"Only free machines": Alpha's background jobs ask with onlyIfFree and never take a
/// machine another app has - whatever the ranks or a reservation say - and give it up when another app asks.</summary>
public class OnlyIfFreeTests
{
    private readonly FakeClock clock = new();

    private static AskRequest Free(string app, Machine m) => T.Ask(app, m) with { OnlyIfFree = true };

    [Fact]
    public void OnlyIfFree_OtherAppHolds_Busy()
    {
        var h = new HubRules(clock, T.Seeded());
        var cloud = h.Ask(T.Ask("Bravo", M.Bolt));
        var r = h.Ask(Free("Alpha", M.Bolt));
        Assert.Equal((false, "Bravo", "busy - Bravo has it"), (r.Ok, r.Busy, r.Why));
        Assert.Null(h.Snapshot().Grants.Single(g => g.Id == cloud.Id).StopAt);
    }

    [Fact]
    public void OnlyIfFree_HolderStopping_Busy()
    {
        var h = new HubRules(clock, T.Seeded());
        h.Ask(T.Ask("Delta", M.Bolt));
        var cloud = h.Ask(T.Ask("Bravo", M.Bolt));
        Assert.True(h.Done(cloud.Id!));
        var r = h.Ask(Free("Alpha", M.Bolt));
        Assert.Equal((false, "Delta"), (r.Ok, r.Busy));
    }

    [Fact]
    public void OnlyIfFree_ReservedForAsker_StillBusy()
    {
        var h = new HubRules(clock, T.Seeded());
        var cloud = h.Ask(T.Ask("Bravo", M.Bolt));
        Assert.True(h.Reserve("Alpha", M.Bolt, 60, byUser: true).Ok);
        var r = h.Ask(Free("Alpha", M.Bolt));
        Assert.Equal((false, "Bravo"), (r.Ok, r.Busy));
        Assert.Null(h.Snapshot().Grants.Single(g => g.Id == cloud.Id).StopAt);
    }

    [Fact]
    public void OnlyIfFree_ReservedForOther_Refused()
    {
        var h = new HubRules(clock, T.Seeded());
        Assert.True(h.Reserve("Bravo", M.Bolt, 60, byUser: true).Ok);
        var r = h.Ask(Free("Alpha", M.Bolt));
        Assert.Equal((false, "Bravo"), (r.Ok, r.ReservedBy));
    }

    [Fact]
    public void OnlyIfFree_SameAppHolds_Granted()
    {
        var h = new HubRules(clock, T.Seeded());
        h.Ask(T.Ask("Alpha", M.Bolt));
        var r = h.Ask(Free("Alpha", M.Bolt));
        Assert.Equal((true, 0), (r.Ok, r.WaitSec));
    }

    // "Only free machines" works both ways: a machine held only by onlyIfFree grants is free to any other app's ask, whatever
    // its rank (background work always gives way to an app that is asking now).
    [Fact]
    public void OnlyIfFree_Holder_GivesWayToLowerRankedApp()
    {
        var h = new HubRules(clock, T.Seeded());
        var bg = h.Ask(Free("Alpha", M.Atlas));
        var r = h.Ask(T.Ask("Bravo", M.Atlas));
        Assert.True(r.Ok, r.Why);
        Assert.Equal(HubRules.GraceSec + HubRules.StopTakesSec(M.Atlas), r.WaitSec);   // as any takeover
        var g = h.Snapshot().Grants.Single(x => x.Id == bg.Id);
        Assert.Equal((clock.Now.AddSeconds(HubRules.GraceSec), "Bravo took over (only if free)"), (g.StopAt, g.StopWhy));
        var c = h.CheckIn(bg.Id!, null);
        Assert.Equal((false, true), (c.Ok, c.Stop));
    }

    [Fact]
    public void OnlyIfFree_Holder_WithANormalAlphaGrantToo_KeepsTheMachine()
    {
        var h = new HubRules(clock, T.Seeded());
        h.Ask(Free("Alpha", M.Atlas));
        h.Ask(T.Ask("Alpha", M.Atlas));   // a normal ask: ranked as usual
        var r = h.Ask(T.Ask("Bravo", M.Atlas));
        Assert.Equal((false, "Alpha"), (r.Ok, r.Busy));
        Assert.All(h.Snapshot().Grants, g => Assert.Null(g.StopAt));
    }

    [Fact]
    public void OnlyIfFree_Holder_AnOnlyIfFreeAskStillWaits()
    {
        var h = new HubRules(clock, T.Seeded());
        h.Ask(Free("Alpha", M.Atlas));
        var r = h.Ask(Free("Charlie", M.Atlas));
        Assert.Equal((false, "Alpha"), (r.Ok, r.Busy));
        Assert.All(h.Snapshot().Grants, g => Assert.Null(g.StopAt));
    }

    [Fact]
    public void OnlyIfFree_IsKept_AcrossARestart()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hub-oif-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var h = new HubRules(clock, T.Seeded());
            h.Ask(Free("Alpha", M.Atlas));
            var f = Path.Combine(dir, "state.json");
            HubStore.Save(f, h.Snapshot());
            var again = new HubRules(clock, HubStore.Load(f, clock, _ => { }));
            Assert.True(again.Ask(T.Ask("Bravo", M.Atlas)).Ok);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void OnlyIfFree_Free_Granted()
    {
        var r = new HubRules(clock, T.Seeded()).Ask(Free("Alpha", M.Bolt));
        Assert.Equal((true, 0), (r.Ok, r.WaitSec));
    }
}
