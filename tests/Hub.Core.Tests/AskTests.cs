using Hub.Core;

namespace Hub.Core.Tests;

public class AskTests
{
    private readonly FakeClock clock = new();
    private HubRules New(HubData? d = null) => new(clock, d ?? T.Seeded());

    [Fact]
    public void Ask_FreeMachine_Granted()
    {
        var r = New().Ask(T.Ask("Alpha", Machine.Pc));
        Assert.True(r.Ok);
        Assert.Equal(12, r.Id!.Length);
        Assert.Equal(0, r.WaitSec);
    }

    [Fact]
    public void Ask_HigherHolder_RefusedBusy()
    {
        var h = New();
        h.Ask(T.Ask("Alpha", Machine.Pc));
        var r = h.Ask(T.Ask("Delta", Machine.Pc));
        Assert.False(r.Ok);
        Assert.Equal("Alpha", r.Busy);
        Assert.Equal("busy - Alpha has it", r.Why);
    }

    [Fact]
    public void Ask_LowerRankedNewApp_Refused()
    {
        // Ranks are a strict order: two new apps join in the order they first ask, so the later one ranks lower.
        var h = New();
        Assert.True(h.Ask(T.Ask("Foo", M.Atlas)).Ok);   // Foo joins at 5th
        Assert.True(h.Ask(T.Ask("Bar", M.Bolt)).Ok);  // Bar joins at 6th
        var r = h.Ask(T.Ask("Bar", M.Atlas));
        Assert.False(r.Ok);
        Assert.Equal("Foo", r.Busy);
    }

    [Fact]
    public void Ask_LowerHolder_TakesOverWith20sWait()
    {
        var h = New();
        var delta = h.Ask(T.Ask("Delta", Machine.Pc));
        var alpha = h.Ask(T.Ask("Alpha", Machine.Pc));
        Assert.True(alpha.Ok);
        Assert.Equal(23, alpha.WaitSec);   // 20 s grace + 3 s for taskkill
        var g = h.Snapshot().Grants.Single(x => x.Id == delta.Id);
        Assert.Equal(clock.Now.AddSeconds(20), g.StopAt);
        Assert.Equal("Alpha took over", g.StopWhy);
    }

    [Fact]
    public void CheckIn_AfterTakeover_SaysStop()
    {
        var h = New();
        var delta = h.Ask(T.Ask("Delta", Machine.Pc));
        h.Ask(T.Ask("Alpha", Machine.Pc));
        var c = h.CheckIn(delta.Id!, null);
        Assert.False(c.Ok);
        Assert.True(c.Stop);
        Assert.Equal("Alpha took over", c.Why);
    }

    [Fact]
    public void CheckIn_Holder_Ok_AndUpdatesTime()
    {
        var h = New();
        var a = h.Ask(T.Ask("Alpha", Machine.Pc));
        clock.Advance(TimeSpan.FromSeconds(30));
        var c = h.CheckIn(a.Id!, null);
        Assert.True(c.Ok);
        Assert.Equal(clock.Now, h.Snapshot().Grants.Single().LastCheckIn);
    }

    [Fact]
    public void Ask_SameApp_SecondGrant()
    {
        var h = New();
        var a = h.Ask(T.Ask("Alpha", M.Atlas, "photo"));
        var b = h.Ask(T.Ask("Alpha", M.Atlas, "video"));
        Assert.True(b.Ok);
        Assert.NotEqual(a.Id, b.Id);
        Assert.Equal(2, h.Snapshot().Grants.Count(g => g.Machine == M.Atlas));
    }

    [Fact]
    public void Ask_NewApp_JoinsBottom()
    {
        var h = New();
        h.Ask(T.Ask("Foo", M.Bolt));
        Assert.Equal("Foo", h.Snapshot().Ranks.Last());
        Assert.Equal(4, h.RankOf("foo"));   // names compare case-insensitively
    }

    [Fact]
    public void Ask_RemovedAppAsksAgain_ReturnsAtBottom()
    {
        var h = New();
        Assert.True(h.RemoveRank("Bravo"));
        h.Ask(T.Ask("Bravo", M.Atlas));
        Assert.Equal(new[] { "Alpha", "Charlie", "Delta", "Bravo" }, h.Snapshot().Ranks);
    }

    [Fact]
    public void CheckIn_UnknownId_AskAgain()
    {
        var c = New().CheckIn("000000000000", null);
        Assert.False(c.Ok);
        Assert.True(c.AskAgain);
        Assert.False(c.Stop);
    }

    [Fact]
    public void CheckIn_NewStop_ReplacesRecipe()
    {
        var h = New();
        var a = h.Ask(T.Ask("Alpha", Machine.Pc));
        h.CheckIn(a.Id!, new StopRecipe(new[] { 4242 }, Array.Empty<string>()));
        Assert.Equal(new[] { 4242 }, h.Snapshot().Grants.Single().Stop.Pids);
    }

    [Fact]
    public void Done_RemovesGrant()
    {
        var h = New();
        var a = h.Ask(T.Ask("Alpha", Machine.Pc));
        Assert.True(h.Done(a.Id!));
        Assert.Empty(h.Snapshot().Grants);
        Assert.False(h.Done(a.Id!));
    }

    [Fact]
    public void RemoveRank_WhileHolding_False()
    {
        var h = New();
        h.Ask(T.Ask("Bravo", M.Atlas));
        Assert.False(h.RemoveRank("Bravo"));
        Assert.Contains("Bravo", h.Snapshot().Ranks);
    }

    [Fact]
    public void MoveRank_Reorders()
    {
        var h = New();
        h.MoveRank("Delta", 0);
        Assert.Equal(new[] { "Delta", "Alpha", "Bravo", "Charlie" }, h.Snapshot().Ranks);
        Assert.Equal(0, h.RankOf("Delta"));
    }

    // A rank drag must leave a trace in the hub log, or a drag and back can't be checked.
    [Fact]
    public void MoveRank_SaysWhoMovedWhereInTheLog()
    {
        var h = New();
        var lines = new List<string>();
        h.Note += lines.Add;
        h.MoveRank("Delta", 0);
        h.MoveRank("Delta", 3);
        Assert.Equal(new[]
        {
            "you moved Delta from #4 to #1 (now: Delta, Alpha, Bravo, Charlie)",
            "you moved Delta from #1 to #4 (now: Alpha, Bravo, Charlie, Delta)",
        }, lines);
    }

    [Fact]
    public void MoveRank_DroppedWhereItWas_SaysNothing()
    {
        var h = New();
        var lines = new List<string>();
        h.Note += lines.Add;
        h.MoveRank("Bravo", 1);
        Assert.Empty(lines);
    }

    [Fact]
    public void Changed_RaisedOnAsk()
    {
        var h = New();
        var n = 0;
        h.Changed += () => n++;
        h.Ask(T.Ask("Alpha", Machine.Pc));
        Assert.Equal(1, n);
    }

    [Fact]
    public void Ask_Parallel_OneHolderAppAtEnd()
    {
        // However the asks interleave, one app holds the machine afterwards: the highest-ranked asker.
        for (var round = 0; round < 50; round++)
        {
            var h = New();
            var apps = new[] { "Delta", "Charlie", "Bravo", "Alpha" };
            Parallel.ForEach(apps, a => h.Ask(T.Ask(a, Machine.Pc)));
            var holders = h.Snapshot().Grants.Where(g => g.StopAt is null).Select(g => g.App).Distinct().ToList();
            Assert.Equal(new[] { "Alpha" }, holders);
        }
    }
}
