using Hub.Core;

namespace Hub.Core.Tests;

public class WaitingLineTests
{
    private readonly FakeClock clock = new();
    private HubRules New(HubData? d = null) => new(clock, d ?? T.Seeded());

    private static AskAnyRequest W(string app, params Machine[] ms) =>
        new(app, "job", ms.Select(m => new WaitPart(m, StopRecipe.None)).ToList(), Wait: true);

    /// <summary>Ticks once a second for sec seconds (a bigger jump looks like a sleeping PC).</summary>
    private static void Run(HubRules h, FakeClock clock, int sec, Action? each = null)
    {
        for (var i = 0; i < sec; i++) { clock.Advance(TimeSpan.FromSeconds(1)); h.Tick(); each?.Invoke(); }
    }

    [Fact]
    public void Busy_WithWait_JoinsLine()
    {
        var h = New();
        h.Ask(T.Ask("Alpha", Machine.Pc));
        var r = h.AskAny(W("Bravo", Machine.Pc));
        Assert.False(r.Ok);
        Assert.True(r.Waiting);
        Assert.Equal(1, r.Place);
        Assert.Equal(12, r.Id!.Length);
        Assert.Equal("waiting - Alpha has it; first in line", r.Why);
        var c = h.AskAny(W("Charlie", Machine.Pc));
        Assert.Equal("waiting - Alpha has it; 1 ahead of you", c.Why);
        Assert.Equal(2, c.Place);
    }

    [Fact]
    public void Busy_WithoutWait_RefusedAsToday()
    {
        var h = New();
        h.Ask(T.Ask("Alpha", Machine.Pc));
        var r = h.AskAny(W("Bravo", Machine.Pc) with { Wait = false });
        Assert.False(r.Ok);
        Assert.False(r.Waiting);
        Assert.Equal("busy - Alpha has it", r.Why);
        Assert.Empty(h.Snapshot().Waiting);
    }

    [Fact]
    public void Free_WithWait_GrantedAtOnce()
    {
        var h = New();
        var r = h.AskAny(W("Bravo", Machine.Pc));
        Assert.True(r.Ok);
        Assert.Equal("pc", r.Machine);
        Assert.Empty(h.Snapshot().Waiting);
    }

    [Fact]
    public void Done_HandsToFirstInLine_SameId()
    {
        var h = New();
        var a = h.Ask(T.Ask("Alpha", Machine.Pc));
        var w = h.AskAny(W("Bravo", Machine.Pc)).Id!;
        Assert.True(h.Done(a.Id!));
        var g = Assert.Single(h.Snapshot().Grants);
        Assert.Equal(w, g.Id);
        Assert.Equal("Bravo", g.App);
        var s = h.Wait(w);
        Assert.True(s.Ok);
        Assert.False(s.Waiting);
        Assert.Equal("pc", s.Machine);
        Assert.Equal(0, s.WaitSec);
    }

    [Fact]
    public void Line_OrderedByRankThenArrival()
    {
        var h = New();
        var a = h.Ask(T.Ask("Alpha", Machine.Pc));
        var d1 = h.AskAny(W("Delta", Machine.Pc));
        clock.Advance(TimeSpan.FromSeconds(1));
        var c = h.AskAny(W("Charlie", Machine.Pc));
        clock.Advance(TimeSpan.FromSeconds(1));
        var d2 = h.AskAny(W("Delta", Machine.Pc) with { Detail = "second" });
        Assert.Equal(1, h.Wait(c.Id!).Place);
        Assert.Equal(2, h.Wait(d1.Id!).Place);
        Assert.Equal(3, h.Wait(d2.Id!).Place);
        h.Done(a.Id!);
        Assert.Equal("Charlie", Assert.Single(h.Snapshot().Grants).App);
    }

    [Fact]
    public void Tick_DropsSilentWaiter()
    {
        var h = New();
        var lines = new List<string>();
        h.Note += lines.Add;
        h.Ask(T.Ask("Alpha", Machine.Pc));
        var w = h.AskAny(W("Bravo", Machine.Pc)).Id!;
        Run(h, clock, 91, () => h.CheckIn(h.Snapshot().Grants[0].Id, null));   // Alpha keeps checking in
        Assert.Empty(h.Snapshot().Waiting);
        var s = h.Wait(w);
        Assert.False(s.Ok);
        Assert.True(s.AskAgain);
        Assert.Contains("Bravo left the line for This PC (no check-in)", lines);
    }

    [Fact]
    public void Wait_CountsAsCheckIn()
    {
        var h = New();
        var a = h.Ask(T.Ask("Alpha", Machine.Pc)).Id!;
        var w = h.AskAny(W("Bravo", Machine.Pc)).Id!;
        Run(h, clock, 60, () => h.CheckIn(a, null));
        h.Wait(w);
        Run(h, clock, 60, () => h.CheckIn(a, null));
        Assert.Single(h.Snapshot().Waiting);
    }

    [Fact]
    public void Done_WaitingId_LeavesLine()
    {
        var h = New();
        var lines = new List<string>();
        h.Note += lines.Add;
        h.Ask(T.Ask("Alpha", Machine.Pc));
        var w = h.AskAny(W("Bravo", Machine.Pc)).Id!;
        Assert.True(h.Done(w));
        Assert.Empty(h.Snapshot().Waiting);
        Assert.Contains("Bravo left the line for This PC", lines);
    }

    [Fact]
    public void CheckIn_WaitingId_SaysPlace()
    {
        var h = New();
        h.Ask(T.Ask("Alpha", Machine.Pc));
        var w = h.AskAny(W("Bravo", Machine.Pc)).Id!;
        var c = h.CheckIn(w, null, new Report("prep", null, null));
        Assert.True(c.Ok);
        Assert.True(c.Waiting);
        Assert.Equal(1, c.Place);
        Assert.False(c.Stop);
        Assert.Equal("prep", Assert.Single(h.Snapshot().Waiting).Progress);
    }

    [Fact]
    public void TooMany_Refused()
    {
        var h = New();
        h.Ask(T.Ask("Alpha", Machine.Pc));
        for (var i = 0; i < 5; i++) Assert.True(h.AskAny(W("Bravo", Machine.Pc)).Waiting);
        var r = h.AskAny(W("Bravo", Machine.Pc));
        Assert.False(r.Waiting);
        Assert.Equal("too many waiting (5) - leave the line with /done first", r.Why);
        Assert.Equal(5, h.Snapshot().Waiting.Count);
    }

    [Fact]
    public void GameMode_RefusedNotQueued()
    {
        var h = New();
        h.SetGameMode(true);
        var r = h.AskAny(W("Bravo", Machine.Pc));
        Assert.False(r.Waiting);
        Assert.Equal(HubRules.GameModeApp, r.ReservedBy);
        Assert.Empty(h.Snapshot().Waiting);
    }

    [Fact]
    public void Promoted_CheckInClockStartsAtGrant()
    {
        var h = New();
        var a = h.Ask(T.Ask("Alpha", Machine.Pc)).Id!;
        var w = h.AskAny(W("Bravo", Machine.Pc)).Id!;
        var n = 0;
        Run(h, clock, 50, () => { h.CheckIn(a, null); if (++n % 20 == 0) h.Wait(w); });
        h.Done(a);
        Run(h, clock, 80);
        Assert.Contains(h.Snapshot().Grants, g => g.Id == w);
        Run(h, clock, 11);
        Assert.DoesNotContain(h.Snapshot().Grants, g => g.Id == w);
    }

    [Fact]
    public void Promoted_AfterReservation_TakesOverWithWaitSec()
    {
        var h = New();
        Assert.True(h.Reserve("Delta", Machine.Pc, 1, byUser: false).Ok);
        var dl = h.Ask(T.Ask("Delta", Machine.Pc)).Id!;
        var w = h.AskAny(W("Bravo", Machine.Pc));
        Assert.True(w.Waiting);
        Assert.Equal("Delta", w.ReservedBy);
        var n = 0;
        Run(h, clock, 61, () => { h.CheckIn(dl, null); if (++n % 20 == 0) h.Wait(w.Id!); });
        var d = h.Snapshot();
        Assert.Contains(d.Grants, g => g.Id == w.Id && g.App == "Bravo");
        Assert.NotNull(d.Grants.Single(g => g.Id == dl).StopAt);
        var start = d.Grants.Single(g => g.Id == w.Id).StartAt!.Value;
        var s = h.Wait(w.Id!);
        Assert.True(s.WaitSec > 0);
        Assert.Equal((int)Math.Ceiling((start - clock.Now).TotalSeconds), s.WaitSec);
    }

    [Fact]
    public void Tick_BlockedWaiter_LogsNothing()
    {
        var h = New();
        var a = h.Ask(T.Ask("Alpha", Machine.Pc)).Id!;
        h.AskAny(W("Bravo", Machine.Pc));
        var lines = new List<string>();
        h.Note += lines.Add;
        Run(h, clock, 5, () => h.CheckIn(a, null));
        Assert.Empty(lines);
    }

    [Fact]
    public void Wait_DoesNotRaiseChanged()
    {
        var h = New();
        h.Ask(T.Ask("Alpha", Machine.Pc));
        var w = h.AskAny(W("Bravo", Machine.Pc)).Id!;
        var changes = 0;
        h.Changed += () => changes++;
        for (var i = 0; i < 3; i++) h.Wait(w);
        Assert.Equal(0, changes);
    }

    [Fact]
    public void Restart_KeepsLine()
    {
        using var dir = new TempDir("hub-wait-");
        var file = Path.Combine(dir.Path, "hub-state.json");
        var d = T.Seeded();
        var h = New(d);
        h.Ask(T.Ask("Alpha", Machine.Pc));
        var w = h.AskAny(W("Bravo", Machine.Pc)).Id!;
        HubStore.Save(file, h.Snapshot());
        clock.Advance(TimeSpan.FromMinutes(5));
        var back = HubStore.Load(file, clock, _ => { });
        var x = Assert.Single(back.Waiting);
        Assert.Equal(w, x.Id);
        Assert.Equal(clock.Now, x.LastSeen);
    }

    [Fact]
    public void SameApp_SecondWaiterWaitsForItsOwnFirstTurn()
    {
        var h = New();
        var a = h.Ask(T.Ask("Alpha", Machine.Pc)).Id!;
        var w1 = h.AskAny(W("Bravo", Machine.Pc)).Id!;
        var w2 = h.AskAny(W("Bravo", Machine.Pc) with { Detail = "second" }).Id!;
        h.Done(a);
        Assert.Equal(w1, Assert.Single(h.Snapshot().Grants).Id);
        Run(h, clock, 2, () => { h.CheckIn(w1, null); h.Wait(w2); });
        Assert.Single(h.Snapshot().Grants);
        h.Done(w1);
        Assert.Equal(w2, Assert.Single(h.Snapshot().Grants).Id);
    }

    // ---- several machines, no jumping, the line in busy answers ----

    private Reading? bolt;
    private void SetBolt(double ramUsed, double ramTotal = 32, double vramUsed = 0, double vramTotal = 16) =>
        bolt = new Reading(clock.Now, true, null, null, null, vramUsed, vramTotal, null, null, null, null, Array.Empty<GpuProc>())
            { RamUsedGb = ramUsed, RamTotalGb = ramTotal };
    private HubRules WithReading() { var h = New(); h.ReadingOf = m => m == M.Bolt ? bolt : null; return h; }
    private static AskRequest On(string app, Machine m, Uses u, double? vram, double ram) =>
        T.Ask(app, m, "part job") with { Need = new Need(u, vram, ram) };

    [Fact]
    public void AnyOf_FirstFreeGranted()
    {
        var h = New();
        h.Ask(T.Ask("Alpha", M.Atlas));
        var r = h.AskAny(W("Bravo", M.Atlas, M.Bolt));
        Assert.True(r.Ok);
        Assert.Equal("bolt", r.Machine);
    }

    [Fact]
    public void AnyOf_WaitsInBothLines_TakesFirstFreed()
    {
        var h = New();
        var a1 = h.Ask(T.Ask("Alpha", M.Atlas)).Id!;
        var a2 = h.Ask(T.Ask("Alpha", M.Bolt)).Id!;
        var w = h.AskAny(W("Bravo", M.Atlas, M.Bolt));
        Assert.True(w.Waiting);
        Assert.StartsWith("waiting - Atlas: Alpha has it", w.Why);
        h.Done(a2);
        var g = Assert.Single(h.Snapshot().Grants, x => x.App == "Bravo");
        Assert.Equal(M.Bolt, g.Machine);
        Assert.Equal(w.Id, g.Id);
        Assert.Empty(h.Snapshot().Waiting);
        h.Done(a1);
        Assert.Single(h.Snapshot().Grants);
    }

    [Fact]
    public void NoJumping_LowerRankRefusedWhileHigherWaits()
    {
        SetBolt(10);
        var h = WithReading();
        Assert.True(h.Ask(On("Alpha", M.Bolt, Uses.Cpu, null, 4)).Ok);
        Assert.True(h.AskAny(W("Bravo", M.Bolt)).Waiting);
        var c = h.Ask(On("Charlie", M.Bolt, Uses.Gpu, 4, 2));
        Assert.False(c.Ok);
        Assert.Equal("busy - Bravo is next", c.Why);
    }

    [Fact]
    public void HolderNamedBeforeLine_AndHowManyWait()
    {
        var h = New();
        h.Ask(T.Ask("Alpha", Machine.Pc));
        h.AskAny(W("Bravo", Machine.Pc));
        Assert.Equal("busy - Alpha has it; 1 waiting", h.Ask(T.Ask("Charlie", Machine.Pc)).Why);
        h.AskAny(W("Charlie", Machine.Pc));
        Assert.Equal("busy - Alpha has it; 2 waiting", h.Ask(T.Ask("Delta", Machine.Pc)).Why);
    }

    [Fact]
    public void NoJumping_HigherRankGoesAhead()
    {
        var h = New();
        h.Ask(T.Ask("Bravo", Machine.Pc));
        Assert.True(h.AskAny(W("Charlie", Machine.Pc)).Waiting);
        Assert.True(h.Ask(T.Ask("Alpha", Machine.Pc)).Ok);
    }

    [Fact]
    public void NoJumping_OwnWaiterDoesNotBlockSameApp()
    {
        var h = New();
        h.Ask(T.Ask("Alpha", Machine.Pc));
        h.AskAny(W("Bravo", Machine.Pc));
        Assert.StartsWith("busy - Alpha has it", h.Ask(T.Ask("Bravo", Machine.Pc)).Why);
    }

    [Fact]
    public void MemoryWait_StartsWhenReadingFrees()
    {
        SetBolt(30);
        var h = WithReading();
        var a = h.Ask(On("Alpha", M.Bolt, Uses.Gpu, 4, 2)).Id!;
        var w = h.AskAny(new AskAnyRequest("Bravo", "cpu job", new[] { new WaitPart(M.Bolt, StopRecipe.None) }, Wait: true, Need: new Need(Uses.Cpu, null, 20)));
        Assert.True(w.Waiting);
        Run(h, clock, 1, () => h.CheckIn(a, null));
        Assert.Single(h.Snapshot().Waiting);
        SetBolt(5);
        Run(h, clock, 1);
        Assert.Contains(h.Snapshot().Grants, g => g.Id == w.Id && g.Machine == M.Bolt);
    }

    [Fact]
    public void RemoveSystem_DropsItsWaiters()
    {
        var d = T.Seeded();
        var now = clock.Now;
        d.Waiting.Add(new Waiter("w-bolt", "Bravo", "job", new[] { new WaitPart(M.Bolt, StopRecipe.None) }, false, null, null, now, now));
        d.Waiting.Add(new Waiter("w-both", "Charlie", "job", new[] { new WaitPart(M.Atlas, StopRecipe.None), new WaitPart(M.Bolt, StopRecipe.None) }, false, null, null, now, now));
        var h = New(d);
        Assert.True(h.RemoveSystem("bolt").Ok);
        Assert.True(h.Wait("w-bolt").AskAgain);
        var left = Assert.Single(h.Snapshot().Waiting);
        Assert.Equal("w-both", left.Id);
        Assert.Equal(M.Atlas, Assert.Single(left.Parts).Machine);
    }

    // ---- final review fixes ----

    [Fact]
    public void Reserved_App_NotHeldBackByHigherWaiter()
    {
        var h = New();
        Assert.True(h.Reserve("Delta", Machine.Pc, 30, byUser: false).Ok);
        Assert.True(h.AskAny(W("Bravo", Machine.Pc)).Waiting);
        var r = h.Ask(T.Ask("Delta", Machine.Pc));
        Assert.True(r.Ok, r.Why);
    }

    [Fact]
    public void RemoveApp_DropsItsWaiters_NoTakeOver()
    {
        var h = New();
        var a = h.Ask(T.Ask("Alpha", Machine.Pc)).Id!;
        var w = h.AskAny(W("Delta", Machine.Pc)).Id!;
        Assert.True(h.RemoveApp("Delta").Ok);
        Run(h, clock, 2);
        var d = h.Snapshot();
        Assert.Empty(d.Waiting);
        Assert.Null(d.Grants.Single(g => g.Id == a).StopAt);
        Assert.True(h.Wait(w).AskAgain);
    }

    [Fact]
    public void CheckIn_PromotedId_SaysMachineAndWaitSec()
    {
        var h = New();
        Assert.True(h.Reserve("Delta", Machine.Pc, 1, byUser: false).Ok);
        var dl = h.Ask(T.Ask("Delta", Machine.Pc)).Id!;
        var w = h.AskAny(W("Bravo", Machine.Pc)).Id!;
        Run(h, clock, 61, () => { h.CheckIn(dl, null); h.CheckIn(w, null); });
        var c = h.CheckIn(w, null);
        Assert.True(c.Ok);
        Assert.False(c.Waiting);
        Assert.Equal("pc", c.Machine);
        Assert.True(c.WaitSec > 0);
    }

    [Fact]
    public void OnlyIfFreeWaiter_DoesNotBlockTakeOver()
    {
        var h = New();
        h.Ask(T.Ask("Charlie", Machine.Pc));
        Assert.True(h.AskAny(W("Alpha", Machine.Pc) with { OnlyIfFree = true }).Waiting);
        var b = h.Ask(T.Ask("Bravo", Machine.Pc));
        Assert.True(b.Ok, b.Why);
    }
}
