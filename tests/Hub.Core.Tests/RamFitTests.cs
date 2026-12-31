using Hub.Core;

namespace Hub.Core.Tests;

/// <summary>The hub gives out no more memory than a machine has free, also when no app has a turn there: the user's own
/// programs count. An app's own loaded programs don't count against it, and a waiter short of memory blocks nobody.</summary>
public sealed class RamFitTests
{
    private readonly FakeClock clock = new();
    private double used = 18;
    private double own;
    private DateTimeOffset? at;
    private IReadOnlyList<RamUser> top = Array.Empty<RamUser>();

    private HubRules Hub() => new(clock, T.Seeded())
    {
        ReadingOf = _ => new Reading(at ?? clock.Now, true, null, null, null, 0, 16, null, null, null, null, Array.Empty<GpuProc>()) { RamUsedGb = used, RamTotalGb = 32, RamTop = top },
        OwnRamOf = (_, _, _) => own,
    };

    private static AskRequest Cpu(string app, double ram) => T.Ask(app, Machine.Pc, "job") with { Need = new Need(Uses.Cpu, null, ram) };

    [Fact]
    public void A_free_machine_whose_memory_is_taken_is_refused_with_the_numbers()
    {
        var h = Hub();
        top = new[] { new RamUser("browser", 9.5), new RamUser("tool", 4) };
        var r = h.Ask(Cpu("Bravo", 20));
        Assert.False(r.Ok);
        Assert.Null(r.Busy);
        Assert.Equal("busy - not enough free RAM on This PC (12 GB free, 20 GB asked; in use by browser (9.5 GB), tool (4 GB))", r.Why);
        Assert.True(h.ShortOfRam(Machine.Pc));
        clock.Now += TimeSpan.FromMinutes(2);
        Assert.False(h.ShortOfRam(Machine.Pc));
        Assert.True(h.Ask(Cpu("Bravo", 12)).Ok);
    }

    [Fact]
    public void A_whole_machine_ask_with_stated_RAM_counts_too_and_one_without_is_not_guessed()
    {
        var h = Hub();
        Assert.False(h.Ask(T.Ask("Bravo", Machine.Pc) with { Need = new Need(Uses.All, null, 20) }).Ok);
        Assert.True(h.Ask(T.Ask("Bravo", Machine.Pc)).Ok);
    }

    [Fact]
    public void What_the_app_has_loaded_itself_is_not_held_against_it()
    {
        var h = Hub();
        own = 9;
        Assert.True(h.Ask(Cpu("Bravo", 20)).Ok);
        own = double.PositiveInfinity;   // unknown how much: not held against it either, but never more than the machine has
        Assert.True(Hub().Ask(Cpu("Bravo", 30)).Ok);
        Assert.Contains("it never has more than 30 GB to give", Hub().Ask(Cpu("Bravo", 31)).Why);
    }

    [Fact]
    public void An_old_reading_refuses_nobody()
    {
        at = clock.Now - TimeSpan.FromMinutes(3);
        Assert.True(Hub().Ask(Cpu("Bravo", 20)).Ok);
    }

    [Fact]
    public void A_higher_app_still_takes_over_from_a_lower_one()
    {
        var h = Hub();
        used = 5;
        Assert.True(h.Ask(Cpu("Delta", 20)).Ok);
        used = 25;
        Assert.True(h.Ask(Cpu("Alpha", 20)).Ok);
    }

    [Fact]
    public void Waiting_for_memory_starts_when_there_is_enough_and_blocks_no_other_app_meanwhile()
    {
        var h = Hub();
        AskAnyRequest Any(string app, double ram) => new(app, "job", new[] { new WaitPart(Machine.Pc, StopRecipe.None) }, Need: new Need(Uses.Cpu, null, ram), Wait: true);
        var w = h.AskAny(Any("Alpha", 20));
        Assert.True(w.Waiting, w.Why);
        Assert.StartsWith("waiting - not enough free RAM on This PC (12 GB free", w.Why);
        var small = h.Ask(Cpu("Charlie", 4));
        Assert.True(small.Ok, small.Why);                    // Alpha ranks higher but could not start now
        h.Done(small.Id!);
        Assert.True(h.Wait(w.Id!).Waiting);
        used = 6;
        h.Tick();
        Assert.False(h.Wait(w.Id!).Waiting);
        Assert.Equal("Alpha", h.Snapshot().Grants.Single().App);
    }

    [Fact]
    public void Memory_of_a_program_counts_everything_it_started_and_no_reused_parent_pid()
    {
        var t = DateTimeOffset.UnixEpoch;
        CpuProc P(int pid, int parent, double gb, int sec) => new(pid, "p" + pid + ".exe", t.AddSeconds(sec), TimeSpan.Zero, parent, gb);
        var all = new[] { P(1, 0, 1, 10), P(2, 1, 2, 20), P(3, 2, 4, 30), P(4, 1, 8, 5), P(5, 9, 16, 40) };
        Assert.Equal(7, RamUse.Of(all, new[] { 1, 2, 77 }));   // 4 started before 1: its parent was another program
        Assert.Equal(0, RamUse.Of(null, new[] { 1 }));
    }

    [Fact]
    public void The_card_names_the_biggest_when_the_memory_is_nearly_full()
    {
        CpuProc P(int pid, string n, double gb) => new(pid, n, default, default, 0, gb);
        var r = Reading.Failed(clock.Now, "x") with { RamTotalGb = 32, RamUsedGb = 26, RamTop = RamUse.Top(new[] { P(1, "b.exe", 2), P(2, "b.exe", 3.2), P(3, "a.exe", 4), P(4, "c.exe", 0.9) }) };
        Assert.Equal("RAM nearly full: b (5.2 GB), a (4 GB)", CardText.RamLine(r));
        Assert.Null(CardText.RamLine(r with { RamUsedGb = 20 }));
        Assert.Null(CardText.RamLine(null));
    }

    [Fact]
    public void A_machine_short_of_memory_is_looked_at_often()
    {
        Assert.False(SamplerKeys.InUse(T.Seeded(), Machine.Pc, false, null));
        Assert.True(SamplerKeys.InUse(T.Seeded(), Machine.Pc, false, null, shortOfRam: true));
    }
}
