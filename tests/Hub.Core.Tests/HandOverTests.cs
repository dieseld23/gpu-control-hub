using Hub.Core;

namespace Hub.Core.Tests;

/// <summary>Handing a machine on: check-ins that change nothing, and when the app that took over may start.</summary>
public class HandOverTests
{
    private readonly FakeClock clock = new();
    private HubRules New(HubData? d = null) => new(clock, d ?? T.Seeded());

    private void Run(HubRules h, int sec)
    {
        for (var i = 0; i < sec; i++) { clock.Advance(TimeSpan.FromSeconds(1)); h.Tick(); }
    }

    // ---- a plain check-in changes nothing worth saving ----

    [Fact]
    public void CheckIn_Plain_DoesNotRaiseChanged()
    {
        var h = New();
        var a = h.Ask(T.Ask("Alpha", Machine.Pc)).Id!;
        var changes = 0;
        h.Changed += () => changes++;
        for (var i = 0; i < 3; i++) { clock.Advance(TimeSpan.FromSeconds(10)); Assert.True(h.CheckIn(a, null).Ok); }
        Assert.Equal(0, changes);
    }

    [Fact]
    public void CheckIn_Plain_StillRenewsTheTurn()
    {
        var h = New();
        var a = h.Ask(T.Ask("Alpha", Machine.Pc)).Id!;
        for (var i = 0; i < 20; i++) { Run(h, 10); Assert.True(h.CheckIn(a, null).Ok); }   // 200 s, never silent for 90
        Assert.Single(h.Snapshot().Grants);
    }

    [Fact]
    public void CheckIn_WithRecipeOrNewReport_RaisesChanged()
    {
        var h = New();
        var a = h.Ask(T.Ask("Alpha", Machine.Pc)).Id!;
        var changes = 0;
        h.Changed += () => changes++;
        h.CheckIn(a, new StopRecipe(new[] { 4242 }, Array.Empty<string>()));
        Assert.Equal(1, changes);
        h.CheckIn(a, null, new Report("step 2", null, null));
        Assert.Equal(2, changes);
        h.CheckIn(a, null, new Report("step 2", null, null));   // the same words again: nothing new
        Assert.Equal(2, changes);
        Assert.Equal("step 2", h.Snapshot().Grants.Single().Progress);
    }

    [Fact]
    public void CheckIn_Waiter_Plain_DoesNotRaiseChanged()
    {
        var h = New();
        h.Ask(T.Ask("Alpha", Machine.Pc));
        var w = h.AskAny(new AskAnyRequest("Bravo", "job", new[] { new WaitPart(Machine.Pc, StopRecipe.None) }, Wait: true)).Id!;
        var changes = 0;
        h.Changed += () => changes++;
        Assert.True(h.CheckIn(w, null).Waiting);
        Assert.Equal(0, changes);
        Assert.True(h.CheckIn(w, null, new Report("queued: 3 jobs", null, null)).Waiting);
        Assert.Equal(1, changes);
    }

    [Fact]
    public void CheckIn_GroupId_Plain_DoesNotRaiseChanged()
    {
        var h = New();
        var id = h.AskMany(new AskManyRequest("Alpha", "split", new[] { (M.Atlas, T.NoStop), (M.Bolt, T.NoStop) })).Id!;
        var changes = 0;
        h.Changed += () => changes++;
        Assert.True(h.CheckIn(id, null).Ok);
        Assert.Equal(0, changes);
    }

    // ---- the app that took over starts when the old holder is really gone ----

    [Fact]
    public void TakeOver_HolderDoneEarly_StartsAtOnce()
    {
        var h = New();
        var delta = h.Ask(T.Ask("Delta", Machine.Pc)).Id!;
        var alpha = h.Ask(T.Ask("Alpha", Machine.Pc));
        Assert.Equal(23, alpha.WaitSec);                       // the estimate, as before: 20 s grace + 3 s for the stop
        Assert.Equal(23, h.Wait(alpha.Id!).WaitSec);
        clock.Advance(TimeSpan.FromSeconds(3));
        Assert.Equal(20, h.CheckIn(alpha.Id!, null).WaitSec);
        Assert.True(h.Done(delta));                            // the old holder wrapped up after 3 s
        var w = h.Wait(alpha.Id!);
        Assert.Equal((true, false, 0, "pc"), (w.Ok, w.Waiting, w.WaitSec, w.Machine));
        Assert.Equal(0, h.CheckIn(alpha.Id!, null).WaitSec);
    }

    [Fact]
    public void TakeOver_StopSucceeded_StartsAtOnce()
    {
        var h = New();
        h.Ask(T.Ask("Delta", M.Bolt));
        var alpha = h.Ask(T.Ask("Alpha", M.Bolt)).Id!;
        clock.Advance(TimeSpan.FromSeconds(20));
        var o = h.Tick().Single();
        Assert.True(h.Wait(alpha).WaitSec > 0);                // the stop is running
        clock.Advance(TimeSpan.FromSeconds(2));
        h.StopResult(o.GrantId, true, null);                   // it took 2 s, not the 10 s allowed for
        Assert.Equal(0, h.Wait(alpha).WaitSec);
    }

    [Fact]
    public void TakeOver_StopStillRunning_WaitsPastTheEstimate()
    {
        var h = New();
        h.Ask(T.Ask("Delta", Machine.Pc));
        var alpha = h.Ask(T.Ask("Alpha", Machine.Pc)).Id!;
        Run(h, 30);                                            // ordered at 20 s, no answer yet at 30 s
        Assert.Equal(1, h.Wait(alpha).WaitSec);                // not yet: the old programs may still be on the card
        Assert.Equal(1, h.CheckIn(alpha, null).WaitSec);
    }

    [Fact]
    public void TakeOver_StopFailed_StartsWithTheReason()
    {
        var h = New();
        h.Ask(T.Ask("Delta", Machine.Pc));
        var alpha = h.Ask(T.Ask("Alpha", Machine.Pc)).Id!;
        clock.Advance(TimeSpan.FromSeconds(20));
        var o = h.Tick().Single();
        h.StopResult(o.GrantId, false, "taskkill of 4242 didn't finish");
        var w = h.Wait(alpha);
        Assert.Equal(0, w.WaitSec);
        Assert.Equal("Delta's programs didn't stop (taskkill of 4242 didn't finish) - the hub tries again every minute", w.Why);
    }

    [Fact]
    public void NoTakeOver_NothingToWaitFor()
    {
        var h = New();
        var a = h.Ask(T.Ask("Alpha", Machine.Pc));
        Assert.Equal(0, a.WaitSec);
        var g = h.Snapshot().Grants.Single();
        Assert.Null(g.Blockers);
        Assert.Null(g.StartAt);
        Assert.Equal(0, h.Wait(a.Id!).WaitSec);
    }

    [Fact]
    public void FromTheLine_HolderDoneEarly_StartsAtOnce()
    {
        var h = New();
        Assert.True(h.Reserve("Delta", Machine.Pc, 1, byUser: false).Ok);
        var dl = h.Ask(T.Ask("Delta", Machine.Pc)).Id!;
        var w = h.AskAny(new AskAnyRequest("Bravo", "job", new[] { new WaitPart(Machine.Pc, StopRecipe.None) }, Wait: true)).Id!;
        var n = 0;
        for (var i = 0; i < 61; i++) { clock.Advance(TimeSpan.FromSeconds(1)); h.Tick(); h.CheckIn(dl, null); if (++n % 20 == 0) h.Wait(w); }
        Assert.True(h.Wait(w).WaitSec > 0);                    // Bravo's turn started; Delta is being stopped
        Assert.True(h.Done(dl));
        Assert.Equal(0, h.Wait(w).WaitSec);
    }

    [Fact]
    public void Group_WaitsForItsSlowestPart()
    {
        var h = New();
        var a = h.Ask(T.Ask("Delta", M.Atlas)).Id!;
        var b = h.Ask(T.Ask("Delta", M.Bolt)).Id!;
        var both = h.AskMany(new AskManyRequest("Alpha", "split", new[] { (M.Atlas, T.NoStop), (M.Bolt, T.NoStop) }));
        Assert.Equal(30, both.WaitSec);
        h.Done(a);
        Assert.True(h.CheckIn(both.Id!, null).WaitSec > 0);     // Bolt's old turn is still being stopped
        h.Done(b);
        Assert.Equal(0, h.CheckIn(both.Id!, null).WaitSec);
    }

    [Fact]
    public void OlderTurn_WithStartTimeOnly_CountsDownAsBefore()
    {
        // a state file written before turns named what they wait for: only the start time is known
        var d = T.Seeded();
        d.Grants.Add(new Grant("aaaaaaaaaaaa", "Alpha", "work", Machine.Pc, T.NoStop, clock.Now, clock.Now, null, null, false, null) { StartAt = clock.Now.AddSeconds(12) });
        var h = New(d);
        Assert.Equal(12, h.Wait("aaaaaaaaaaaa").WaitSec);
        clock.Advance(TimeSpan.FromSeconds(12));
        Assert.Equal(0, h.Wait("aaaaaaaaaaaa").WaitSec);
    }

    [Fact]
    public void Wait_ATurnThatIsItselfBeingStopped_AnswersStopAtOnce()
    {
        var h = New();
        h.Ask(T.Ask("Delta", Machine.Pc));
        var bravo = h.Ask(T.Ask("Bravo", Machine.Pc)).Id!;       // took over from Delta: waiting for Delta to go
        Assert.True(h.Wait(bravo).WaitSec > 0);
        h.Ask(T.Ask("Alpha", Machine.Pc));                       // and is taken over itself
        var w = h.Wait(bravo);
        Assert.True(w.Stop);                                     // not held open until Delta is gone: it has 20 s to wrap up
        Assert.Equal(0, w.WaitSec);
        Assert.Equal("Alpha took over", w.Why);
        Assert.False(h.Wait(h.Snapshot().Grants.Single(g => g.App == "Alpha").Id).Stop);
    }

    [Fact]
    public void CheckIn_SameQueueOfNextJobsAgain_DoesNotRaiseChanged()
    {
        var h = New();
        var a = h.Ask(T.Ask("Alpha", Machine.Pc)).Id!;
        var changes = 0;
        h.Changed += () => changes++;
        h.CheckIn(a, null, new Report(null, null, new[] { new QueuedJob("render", 900) }));
        Assert.Equal(1, changes);
        h.CheckIn(a, null, new Report(null, null, new[] { new QueuedJob("render", 900) }));   // the same list, sent again
        Assert.Equal(1, changes);
        h.CheckIn(a, null, new Report(null, null, new[] { new QueuedJob("render", 600) }));
        Assert.Equal(2, changes);
    }

    [Fact]
    public void Saved_AndLoadedAgain_ATurnStillKnowsWhatItWaitsFor()
    {
        using var dir = new TempDir("hub-handover-");
        var file = Path.Combine(dir.Path, "hub-state.json");
        var d = T.Seeded();
        var h = New(d);
        var delta = h.Ask(T.Ask("Delta", Machine.Pc)).Id!;
        var alpha = h.Ask(T.Ask("Alpha", Machine.Pc)).Id!;
        Assert.True(HubStore.TrySave(file, h.Snapshot(), _ => { }));
        var again = new HubRules(clock, HubStore.Load(file, clock, _ => { }));   // the hub restarted in mid take-over
        Assert.Equal(new[] { delta }, again.Snapshot().Grants.Single(g => g.Id == alpha).Blockers);
        Assert.True(again.Wait(alpha).WaitSec > 0);              // Delta is still there
        Assert.True(again.Done(delta));
        Assert.Equal(0, again.Wait(alpha).WaitSec);
    }
}
