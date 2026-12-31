using Hub.Core;

namespace Hub.Core.Tests;

/// <summary>Uncommon combinations the rules got wrong (review 12-22), and a stop order that must never be lost.
/// Ranks (T.Seeded): Alpha > Bravo > Charlie > Delta.</summary>
public class RuleEdgeTests
{
    private readonly FakeClock clock = new();
    private Reading? bolt;

    private HubRules Hub(Func<Machine, StopRecipe, Task<string?>>? check = null)
    {
        bolt = new Reading(clock.Now, true, null, null, null, 0, 16, null, null, null, null, Array.Empty<GpuProc>()) { RamUsedGb = 20, RamTotalGb = 128 };
        return new HubRules(clock, T.Seeded(), check) { ReadingOf = m => m == M.Bolt ? bolt : null };
    }

    private static AskRequest Cpu(string app, double ram) => T.Ask(app, M.Bolt, "cpu job") with { Need = new Need(Uses.Cpu, null, ram) };
    private static AskRequest Gpu(string app, double vram, double ram) => T.Ask(app, M.Bolt, "gpu job") with { Need = new Need(Uses.Gpu, vram, ram) };

    [Fact]
    public void WholeMachine_OverABackgroundJobAndALowerApp_IsGranted()
    {
        var h = Hub();
        var bg = h.Ask(Gpu("Alpha", 4, 4) with { OnlyIfFree = true });   // Alpha's background job: gives way to any other app
        var cpu = h.Ask(Cpu("Delta", 20));                               // Delta, ranked below Charlie, on the other part
        Assert.True(bg.Ok && cpu.Ok, cpu.Why);
        var whole = h.Ask(T.Ask("Charlie", M.Bolt));
        Assert.True(whole.Ok, whole.Why);                                // was: "busy - Alpha has it"
        Assert.All(h.Snapshot().Grants.Where(g => g.Id != whole.Id), g => Assert.NotNull(g.StopAt));
    }

    [Fact]
    public void WholeMachine_AHigherAppOnOnePart_StillRefused()
    {
        var h = Hub();
        Assert.True(h.Ask(Gpu("Delta", 4, 4) with { OnlyIfFree = true }).Ok);
        Assert.True(h.Ask(Cpu("Alpha", 20)).Ok);
        var whole = h.Ask(T.Ask("Charlie", M.Bolt));
        Assert.False(whole.Ok);
        Assert.Equal("Alpha", whole.Busy);
    }

    [Fact]
    public void Reserve_RefusedWhileAnotherAppHoldsAPart_WhateverTheOrder()
    {
        var h = Hub();
        Assert.True(h.Ask(Gpu("Delta", 4, 4)).Ok);       // Delta's turn is first in the list
        Assert.True(h.Ask(Cpu("Alpha", 20)).Ok);
        var r = h.Reserve("Delta", M.Bolt, 10, byUser: false);
        Assert.False(r.Ok);                              // was: reserved, and Delta could then take the machine from Alpha as "reserved"
        Assert.Equal("busy - Alpha has it", r.Why);
        Assert.Empty(h.Snapshot().Reservations);
    }

    [Fact]
    public void Reserve_ByTheOnlyHolder_StillWorks()
    {
        var h = Hub();
        Assert.True(h.Ask(Gpu("Delta", 4, 4)).Ok);
        Assert.True(h.Ask(Cpu("Delta", 20)).Ok);
        Assert.True(h.Reserve("Delta", M.Bolt, 10, byUser: false).Ok);
    }

    [Fact]
    public void AnyOf_Wait_FirstIsThisPcInGameMode_WaitsForTheOther()
    {
        var h = Hub();
        h.SetGameMode(true);
        var a = h.Ask(T.Ask("Alpha", M.Atlas)).Id!;
        var parts = new[] { new WaitPart(Machine.Pc, StopRecipe.None), new WaitPart(M.Atlas, StopRecipe.None) };
        var w = h.AskAny(new AskAnyRequest("Bravo", "job", parts, Wait: true));
        Assert.True(w.Waiting, w.Why);                   // was: refused outright (only the first machine's answer counted)
        Assert.Equal("Alpha", w.Busy);
        Assert.Equal("waiting - Atlas: Alpha has it; first in line", w.Why);   // it names the machine it can wait for, not This PC
        Assert.Equal("waiting - Atlas: Alpha has it; first in line", h.Wait(w.Id!).Why);   // later answers say the same, not "PC Game mode is on"
        Assert.Equal("waiting - Atlas: Alpha has it; first in line", h.CheckIn(w.Id!, null).Why);
        Assert.True(h.Done(a));
        var s = h.Wait(w.Id!);
        Assert.Equal((false, "atlas"), (s.Waiting, s.Machine));
    }

    [Fact]
    public void AnyOf_Wait_OnlyGameMode_StillRefused()
    {
        var h = Hub();
        h.SetGameMode(true);
        var w = h.AskAny(new AskAnyRequest("Bravo", "job", new[] { new WaitPart(Machine.Pc, StopRecipe.None) }, Wait: true));
        Assert.False(w.Waiting);
        Assert.Equal(HubRules.GameModeWhy, w.Why);
        Assert.Empty(h.Snapshot().Waiting);
    }

    // ---- a stop order must come out, whatever a listener does ----

    [Fact]
    public void Tick_AListenerThrows_TheStopOrderStillComesOut_AndTheTroubleIsSaid()
    {
        var h = Hub();
        var delta = h.Ask(T.Ask("Delta", Machine.Pc)).Id!;
        h.Ask(T.Ask("Alpha", Machine.Pc));
        var trouble = new List<string>();
        var saved = 0;
        h.Trouble += trouble.Add;
        h.Changed += () => throw new InvalidOperationException("the disk is full");
        h.Changed += () => saved++;                      // a second listener still runs
        clock.Advance(TimeSpan.FromSeconds(HubRules.GraceSec));
        var orders = h.Tick();
        Assert.Equal(delta, Assert.Single(orders).GrantId);
        Assert.Equal(1, saved);
        Assert.Contains(trouble, t => t.Contains("the disk is full"));
        Assert.Empty(h.Tick());                          // ordered once
    }

    [Fact]
    public void ANoteListenerThrows_TheAskStillAnswers()
    {
        var h = Hub();
        h.Note += _ => throw new IOException("the log is locked");
        var trouble = new List<string>();
        h.Trouble += trouble.Add;
        Assert.True(h.Ask(T.Ask("Alpha", Machine.Pc)).Ok);
        Assert.Contains(trouble, t => t.Contains("the log is locked"));
    }

    // ---- stop recipes of several machines are checked side by side ----

    [Fact]
    public async Task AnyOf_RecipesCheckedSideBySide()
    {
        var gate = new TaskCompletionSource();
        var started = 0;
        var h = Hub(async (_, _) => { Interlocked.Increment(ref started); await gate.Task; return null; });
        var parts = new[] { new WaitPart(M.Atlas, new StopRecipe(new[] { 10 }, Array.Empty<string>())), new WaitPart(M.Bolt, new StopRecipe(new[] { 11 }, Array.Empty<string>())) };
        var ask = h.AskAnyAsync(new AskAnyRequest("Bravo", "job", parts, Wait: false));
        for (var i = 0; i < 100 && started < 2; i++) await Task.Delay(10);
        Assert.Equal(2, started);                        // one after another, each is an ssh login (and 3 s for a system that is off)
        gate.SetResult();
        Assert.True((await ask).Ok);
    }

    [Fact]
    public async Task Machines_RecipesCheckedSideBySide_FirstRefusalInOrderIsSaid()
    {
        var h = Hub((m, _) => Task.FromResult<string?>(m == M.Atlas ? "sshd is protected" : m == M.Bolt ? "systemd is protected" : null));
        var r = await h.AskManyAsync(new AskManyRequest("Bravo", "split", new[] { (M.Atlas, new StopRecipe(new[] { 10 }, Array.Empty<string>())), (M.Bolt, new StopRecipe(new[] { 11 }, Array.Empty<string>())) }));
        Assert.False(r.Ok);
        Assert.Equal("Atlas: sshd is protected", r.Why);
    }
}
