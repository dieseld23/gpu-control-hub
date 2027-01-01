using Hub.Core;

namespace Hub.Core.Tests;

/// <summary>GPU-only and CPU-only claims side by side on one machine, fitted by the VRAM and RAM the apps state and the
/// hub's own reading of the machine (no guessing: a claim without numbers takes the whole machine, as before).
/// Ranks (T.Seeded): Alpha > Bravo > Charlie > Delta.</summary>
public class SplitTests
{
    private readonly FakeClock clock = new();
    private Reading? bolt;

    private HubRules Hub(double ramUsed = 20, double ramTotal = 128, double vramUsed = 0, double vramTotal = 16)
    {
        bolt = new Reading(clock.Now, true, null, null, null, vramUsed, vramTotal, null, null, null, null, Array.Empty<GpuProc>())
            { RamUsedGb = ramUsed, RamTotalGb = ramTotal };
        return new HubRules(clock, T.Seeded()) { ReadingOf = m => m == M.Bolt ? bolt : null };
    }

    private static AskRequest Cpu(string app, double ram) => T.Ask(app, M.Bolt, "cpu job") with { Need = new Need(Uses.Cpu, null, ram) };
    private static AskRequest Gpu(string app, double vram, double ram) => T.Ask(app, M.Bolt, "gpu job") with { Need = new Need(Uses.Gpu, vram, ram) };
    private static Grant G(HubRules h, string? id) => h.Snapshot().Grants.Single(g => g.Id == id);

    [Fact]
    public void CpuAndGpu_SideBySide_WhenMemoryFits()
    {
        var h = Hub();
        var cpu = h.Ask(Cpu("Delta", 20));
        var gpu = h.Ask(Gpu("Charlie", 13, 6));
        Assert.True(cpu.Ok && gpu.Ok, gpu.Why);
        Assert.Equal(0, gpu.WaitSec);
        Assert.Null(G(h, cpu.Id).StopAt);
        Assert.Equal(new Need(Uses.Gpu, 13, 6), G(h, gpu.Id).Need);
    }

    [Fact]
    public void LowerRankedGpu_NextToHigherRankedCpu_AlsoFits()
    {
        var h = Hub();
        Assert.True(h.Ask(Cpu("Alpha", 20)).Ok);
        Assert.True(h.Ask(Gpu("Delta", 13, 6)).Ok);
    }

    [Fact]
    public void NoNumbers_TakesTheWholeMachine_AsBefore()
    {
        var h = Hub();
        var cpu = h.Ask(Cpu("Delta", 20));
        var whole = h.Ask(T.Ask("Charlie", M.Bolt) with { Need = new Need(Uses.Gpu, null, null) });   // gpu without numbers
        Assert.True(whole.Ok);
        Assert.NotNull(G(h, cpu.Id).StopAt);   // overlapped: Charlie outranks Delta and took over
        var low = h.Ask(T.Ask("Delta", M.Bolt));   // no need at all = the whole machine
        Assert.Equal("busy - Charlie has it", low.Why);
    }

    [Fact]
    public void SamePart_Overlaps_AsBefore()
    {
        var h = Hub();
        var d = h.Ask(Gpu("Delta", 4, 4));
        Assert.True(h.Ask(Gpu("Bravo", 4, 4)).Ok);
        Assert.NotNull(G(h, d.Id).StopAt);
        Assert.Equal("busy - Bravo has it", h.Ask(Gpu("Delta", 4, 4)).Why);
    }

    [Fact]
    public void NotEnoughRam_LowerRankWaits_WithTheNumbers()
    {
        var h = Hub(ramUsed: 4, ramTotal: 32);
        var cpu = h.Ask(Cpu("Charlie", 25));
        bolt = bolt! with { RamUsedGb = 29 };   // its job has started
        var r = h.Ask(Gpu("Delta", 4, 8));
        Assert.False(r.Ok);
        Assert.Equal("Charlie", r.Busy);
        Assert.Equal("busy - not enough free RAM on Bolt (1 GB free, 8 GB asked; Charlie has the CPU)", r.Why);
        Assert.Null(G(h, cpu.Id).StopAt);
    }

    [Fact]
    public void NotEnoughRam_HigherRankTakesOverTheOtherPart()
    {
        var h = Hub(ramUsed: 4, ramTotal: 32);
        var cpu = h.Ask(Cpu("Charlie", 25));
        bolt = bolt! with { RamUsedGb = 29 };   // its job has started
        var r = h.Ask(Gpu("Alpha", 4, 8));
        Assert.True(r.Ok);
        Assert.True(r.WaitSec > 0);
        Assert.Equal("Alpha took over", G(h, cpu.Id).StopWhy);
    }

    [Fact]
    public void NotEnoughRam_EvenAfterTakingOver_SaysAskForTheWholeMachine()
    {
        var h = Hub(ramUsed: 20, ramTotal: 32);
        var gpu = h.Ask(Gpu("Delta", 4, 2));
        var r = h.Ask(Cpu("Charlie", 30));   // more than the machine can give beside anything: waiting won't help
        Assert.False(r.Ok);
        Assert.Equal("busy - not enough free RAM on Bolt (10 GB free, 30 GB asked; Delta has the GPU)" +
            " - it won't fit even if Delta stops: ask for the whole machine", r.Why);
        Assert.Null(G(h, gpu.Id).StopAt);
    }

    [Fact]
    public void StatedRamCounts_BeforeTheJobHasLoaded()
    {
        var h = Hub(ramUsed: 4, ramTotal: 32);   // the CPU job hasn't loaded yet: only 4 GB in use now
        Assert.True(h.Ask(Cpu("Charlie", 25)).Ok);
        var r = h.Ask(Gpu("Delta", 4, 8));   // 32 - max(4, 25) - 2 = 5 < 8
        Assert.Equal("busy - not enough free RAM on Bolt (5 GB free, 8 GB asked; Charlie has the CPU)", r.Why);
    }

    [Fact]
    public void NotEnoughVram_Busy()
    {
        var h = Hub(vramUsed: 15, vramTotal: 16);   // a program nobody claimed holds the card
        Assert.True(h.Ask(Cpu("Charlie", 4)).Ok);
        var r = h.Ask(Gpu("Delta", 4, 4));
        Assert.Equal("busy - not enough free VRAM on Bolt (0.5 GB free, 4 GB asked; Charlie has the CPU)", r.Why);
    }

    [Fact]
    public void NoReading_NoSideBySide()
    {
        var h = Hub();
        h.ReadingOf = _ => null;
        Assert.True(h.Ask(Cpu("Charlie", 4)).Ok);
        Assert.Equal("busy - no fresh reading of Bolt to fit a second job (Charlie has the CPU)", h.Ask(Gpu("Delta", 4, 4)).Why);
    }

    [Fact]
    public void UnreachableReading_NoSideBySide()
    {
        var h = Hub();
        Assert.True(h.Ask(Cpu("Charlie", 4)).Ok);
        bolt = Reading.Failed(clock.Now, "ssh failed");
        Assert.StartsWith("busy - no fresh reading of Bolt", h.Ask(Gpu("Delta", 4, 4)).Why);
    }

    [Fact]
    public void OnlyIfFree_IgnoresTheOtherPart()
    {
        var h = Hub();
        Assert.True(h.Ask(Cpu("Alpha", 20)).Ok);
        Assert.True(h.Ask(Gpu("Delta", 4, 4) with { OnlyIfFree = true }).Ok);
    }

    [Fact]
    public void WholeMachineAsk_SeesEveryPart()
    {
        var h = Hub();
        var cpu = h.Ask(Cpu("Delta", 20));
        var gpu = h.Ask(Gpu("Charlie", 4, 4));
        Assert.Equal("busy - Charlie has it", h.Ask(T.Ask("Delta", M.Bolt)).Why);
        var all = h.Ask(T.Ask("Alpha", M.Bolt));
        Assert.True(all.Ok);
        Assert.NotNull(G(h, cpu.Id).StopAt);
        Assert.NotNull(G(h, gpu.Id).StopAt);
    }

    [Fact]
    public void Need_SharesOnlyWithItsNumbers()
    {
        Assert.Equal(Uses.Gpu, new Need(Uses.Gpu, 4, 4).Shares);
        Assert.Equal(Uses.All, new Need(Uses.Gpu, 4, null).Shares);
        Assert.Equal(Uses.Cpu, new Need(Uses.Cpu, null, 4).Shares);
        Assert.Equal(Uses.All, new Need(Uses.Cpu, null, null).Shares);
        Assert.Equal(Uses.All, new Need(Uses.All, 4, 4).Shares);
    }

    [Fact]
    public void Need_SurvivesSaveAndLoad()
    {
        var h = Hub();
        var id = h.Ask(Gpu("Charlie", 13, 6)).Id!;
        using var dir = new TempDir("hub-split-");
        var file = Path.Combine(dir.Path, "hub-state.json");
        HubStore.Save(file, h.Snapshot());
        Assert.Equal(new Need(Uses.Gpu, 13, 6), HubStore.Load(file, clock, _ => { }).Grants.Single(g => g.Id == id).Need);
    }

    [Fact]
    public void CardWords_ShowTheParts()
    {
        var h = Hub();
        Assert.Equal("free", Need.Holders(h.Snapshot().Grants));
        var cpu = h.Ask(Cpu("Delta", 20)).Id;
        Assert.Equal("GPU: free · CPU: Delta", Need.Holders(h.Snapshot().Grants));
        var gpu = h.Ask(Gpu("Charlie", 13, 6)).Id;
        Assert.Equal("GPU: Charlie · CPU: Delta", Need.Holders(h.Snapshot().Grants));
        Assert.Equal(" (GPU only: 13 GB VRAM, 6 GB RAM)", Need.Tail(G(h, gpu)));
        Assert.Equal(" (CPU only: 20 GB RAM)", Need.Tail(G(h, cpu)));
        var whole = new HubRules(clock, T.Seeded());
        var w = whole.Ask(T.Ask("Delta", M.Bolt)).Id;
        Assert.Equal("Delta", Need.Holders(whole.Snapshot().Grants));
        Assert.Equal("", Need.Tail(whole.Snapshot().Grants.Single(g => g.Id == w)));
    }
}
