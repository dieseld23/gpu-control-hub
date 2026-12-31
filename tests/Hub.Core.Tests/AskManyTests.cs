using Hub.Core;

namespace Hub.Core.Tests;

/// <summary>An ask for several systems at once (one model split across two systems): every part is granted under one id,
/// or none is and nothing changes; one part stopping stops them all.</summary>
public class AskManyTests
{
    private readonly FakeClock clock = new();
    private HubRules New() => new(clock, T.Seeded());
    private static AskManyRequest Both(string app) => new(app, "split", new[] { (M.Atlas, T.NoStop), (M.Bolt, T.NoStop) });

    [Fact]
    public void BothFree_BothGranted_OneId()
    {
        var h = New();
        var r = h.AskMany(Both("Bravo"));
        Assert.True(r.Ok, r.Why);
        Assert.Equal(0, r.WaitSec);
        var g = h.Snapshot().Grants;
        Assert.Equal(new[] { M.Atlas, M.Bolt }, g.Select(x => x.Machine));
        Assert.All(g, x => Assert.Equal(r.Id, x.Group));
        Assert.All(g, x => Assert.NotEqual(r.Id, x.Id));
    }

    [Fact]
    public void OneBusyHigherRank_NoneGranted()
    {
        var h = New();
        h.Ask(T.Ask("Delta", M.Atlas));        // lower rank on Atlas: would be taken over
        h.Ask(T.Ask("Alpha", M.Bolt));         // higher rank on Bolt: refuses
        var r = h.AskMany(Both("Bravo"));
        Assert.False(r.Ok);
        Assert.Equal("Bolt: busy - Alpha has it", r.Why);
        Assert.Equal("Alpha", r.Busy);
        var g = h.Snapshot().Grants;
        Assert.Equal(new[] { "Delta", "Alpha" }, g.Select(x => x.App));
        Assert.All(g, x => Assert.Null(x.StopAt));   // no takeover started on Atlas
    }

    [Fact]
    public void OneReservedForOther_NoneGranted()
    {
        var h = New();
        Assert.True(h.Reserve("Alpha", M.Bolt, 30, byUser: false).Ok);
        var r = h.AskMany(Both("Bravo"));
        Assert.False(r.Ok);
        Assert.Equal("Alpha", r.ReservedBy);
        Assert.StartsWith("Bolt: reserved by Alpha", r.Why);
        Assert.Empty(h.Snapshot().Grants);
    }

    [Fact]
    public void GameMode_WithPc_NoneGranted()
    {
        var h = New();
        h.SetGameMode(true);
        var r = h.AskMany(new("Bravo", "split", new[] { (Machine.Pc, T.NoStop), (M.Atlas, T.NoStop) }));
        Assert.False(r.Ok);
        Assert.Equal(HubRules.GameModeApp, r.ReservedBy);
        Assert.Empty(h.Snapshot().Grants);
    }

    [Fact]
    public void SameSystemTwice_OrNone_Refused()
    {
        var h = New();
        Assert.False(h.AskMany(new("Bravo", "split", new[] { (M.Atlas, T.NoStop), (M.Atlas, T.NoStop) })).Ok);
        Assert.False(h.AskMany(new("Bravo", "split", Array.Empty<(Machine, StopRecipe)>())).Ok);
        Assert.Empty(h.Snapshot().Grants);
    }

    [Fact]
    public void TakeoverOnOne_StopsWholeGroupWithinOneTick()
    {
        var h = New();
        h.AskMany(Both("Bravo"));
        Assert.True(h.Ask(T.Ask("Alpha", M.Bolt)).Ok);
        h.Tick();
        var bravo = h.Snapshot().Grants.Where(g => g.App == "Bravo").ToList();
        Assert.All(bravo, g => Assert.NotNull(g.StopAt));
        Assert.Equal("Bolt part stopped: Alpha took over", bravo.Single(g => g.Machine == M.Atlas).StopWhy);
        clock.Advance(TimeSpan.FromSeconds(HubRules.GraceSec + 1));
        Assert.Equal(new[] { M.Atlas, M.Bolt }, h.Tick().Where(o => o.App == "Bravo").Select(o => o.Machine).OrderBy(m => m.Key));
    }

    [Fact]
    public void GroupStopSpreading_IsSaidAndSaved()
    {
        var h = New();
        h.AskMany(Both("Bravo"));
        Assert.True(h.Ask(T.Ask("Alpha", M.Bolt)).Ok);
        var notes = new List<string>();
        var changes = 0;
        h.Note += notes.Add;
        h.Changed += () => changes++;
        h.Tick();
        Assert.Contains("Bravo (split) on Atlas stops too: Bolt part stopped: Alpha took over", notes);
        Assert.Equal(1, changes);
    }

    [Fact]
    public void CheckIn_ByGroup_WithNewStop_SaysWhyItIsIgnored()
    {
        var h = New();
        var r = h.AskMany(Both("Bravo"));
        var c = h.CheckIn(r.Id!, new StopRecipe(new[] { 4242 }, Array.Empty<string>()));
        Assert.True(c.Ok);
        Assert.False(c.Stop);
        Assert.Equal("a check-in by group id renews every part but keeps their stop recipes - check in a part's own id to change its stop", c.Why);
        Assert.All(h.Snapshot().Grants, g => Assert.DoesNotContain(4242, g.Stop.Pids));
    }

    [Fact]
    public void CheckIn_ByGroup_RenewsAll()
    {
        var h = New();
        var r = h.AskMany(Both("Bravo"));
        clock.Advance(TimeSpan.FromSeconds(30));
        var c = h.CheckIn(r.Id!, null);
        Assert.True(c.Ok);
        Assert.False(c.Stop);
        Assert.All(h.Snapshot().Grants, g => Assert.Equal(clock.Now, g.LastCheckIn));
        h.Ask(T.Ask("Alpha", M.Bolt));
        var s = h.CheckIn(r.Id!, null);
        Assert.True(s.Stop);
        Assert.Equal("Alpha took over", s.Why);
    }

    [Fact]
    public void Done_ByGroup_RemovesAll()
    {
        var h = New();
        var r = h.AskMany(Both("Bravo"));
        Assert.True(h.Done(r.Id!));
        Assert.Empty(h.Snapshot().Grants);
    }

    [Fact]
    public void WaitSec_IsTheLongestPart()
    {
        var h = New();
        h.Ask(T.Ask("Delta", M.Atlas));
        var r = h.AskMany(Both("Bravo"));
        Assert.True(r.Ok);
        Assert.Equal(HubRules.GraceSec + HubRules.StopTakesSec(M.Atlas), r.WaitSec);
    }
}
