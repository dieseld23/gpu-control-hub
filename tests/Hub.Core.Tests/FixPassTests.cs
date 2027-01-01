using System.Text.Json.Nodes;
using Hub.Core;

namespace Hub.Core.Tests;

/// <summary>Fixes from the final whole-branch review (C1, I1, I2, I4, I5, I6).</summary>
public sealed class FixPassTests : IDisposable
{
    private readonly FakeClock clock = new();
    private readonly string dir = Directory.CreateTempSubdirectory("hub-fix-").FullName;
    public void Dispose()
    {
        foreach (var f in Directory.GetFiles(dir)) File.SetAttributes(f, FileAttributes.Normal);
        Directory.Delete(dir, true);
        File.Delete(dir + ".tmp");   // TrySave to a folder writes this beside it
    }

    private static StopRecipe Pids(params int[] p) => new(p, Array.Empty<string>());

    // ---- C1: a reused pid is never killed ----

    [Fact]
    public void Ask_RecordsRecipeTime_CheckInWithNewStopUpdatesIt()
    {
        var h = new HubRules(clock, T.Seeded());
        var a = h.Ask(T.Ask("Delta", Machine.Pc, stop: Pids(500)));
        Assert.Equal(clock.Now, h.Snapshot().Grants.Single().RecipeAt);
        clock.Advance(TimeSpan.FromSeconds(30));
        h.CheckIn(a.Id!, null);
        Assert.Equal(clock.Now.AddSeconds(-30), h.Snapshot().Grants.Single().RecipeAt);
        h.CheckIn(a.Id!, Pids(500, 501));
        Assert.Equal(clock.Now, h.Snapshot().Grants.Single().RecipeAt);
    }

    [Fact]
    public void Tick_StopOrderCarriesRecipeTime()
    {
        var h = new HubRules(clock, T.Seeded());
        h.Ask(T.Ask("Delta", Machine.Pc, stop: Pids(500)));
        var at = clock.Now;
        h.UserStop(Machine.Pc);
        clock.Advance(TimeSpan.FromSeconds(21));
        Assert.Equal(at, Assert.Single(h.Tick()).RecipeAt);
    }

    [Fact]
    public async Task Pc_PidStartedAfterRecipe_NotKilled()
    {
        var run = new FakeRunner();
        var names = new FakeNames();
        names.Pc[500] = "python.exe";
        names.PcStarted[500] = clock.Now.AddSeconds(10);   // a new program got the old pid
        var r = await new StopRunner(run, names, 777).Stop(new StopOrder("g", "Delta", Machine.Pc, Pids(500), "x", clock.Now));
        Assert.True(r.Ok);
        Assert.Empty(run.Calls);
    }

    [Fact]
    public async Task Pc_PidStartedBeforeRecipe_Killed()
    {
        var run = new FakeRunner();
        var names = new FakeNames();
        names.Pc[500] = "python.exe";
        names.PcStarted[500] = clock.Now.AddMinutes(-5);
        await new StopRunner(run, names, 777).Stop(new StopOrder("g", "Delta", Machine.Pc, Pids(500), "x", clock.Now));
        Assert.Equal("taskkill.exe", Assert.Single(run.Calls).Exe);
    }

    [Fact]
    public async Task Linux_StopChecksAgeInTheSameSsh()
    {
        var run = new FakeRunner();
        var names = new FakeNames();
        names.Linux[600] = "python3";
        await new StopRunner(run, names, 777, clock).Stop(new StopOrder("g", "Alpha", M.Bolt, Pids(600), "x", clock.Now.AddSeconds(-100)));
        var cmd = Assert.Single(run.Calls).Args[^1];
        Assert.Contains("etimes=", cmd);
        Assert.Contains("-ge 98", cmd);         // started at least 98 s ago (2 s slack) = the program the app named
        Assert.Contains("for p in $ok", cmd);   // only checked pids are killed
    }

    // ---- I1: an unwritable log or state file never throws ----

    [Fact]
    public void Log_UnwritablePath_DoesNotThrow() => new HubLog(dir, clock).Line("x");   // a folder, not a file

    [Fact]
    public void TrySave_UnwritablePath_ReportsInsteadOfThrowing()
    {
        string? said = null;
        Assert.False(HubStore.TrySave(dir, T.Seeded(), s => said = s));
        Assert.NotNull(said);
    }

    // ---- I2: a stop running when the hub closed is retryable after a restart ----

    [Fact]
    public void Load_StopInFlight_BecomesFailedForRetry()
    {
        var d = T.Seeded();
        d.Grants.Add(new Grant("g", "Delta", "x", M.Bolt, Pids(600), clock.Now, clock.Now, clock.Now, "stopped by you", true, null));
        var f = Path.Combine(dir, "state.json");
        HubStore.Save(f, d);
        var g = HubStore.Load(f, clock, _ => { }).Grants.Single();
        Assert.Equal("the hub closed during the stop - press Stop to retry", g.StopFailed);
        var h = new HubRules(clock, HubStore.Load(f, clock, _ => { }));
        h.UserStop(M.Bolt);
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Single(h.Tick());
    }

    // ---- I4, I5: the spend record ----

    private ApiMoney Money() => new(Path.Combine(dir, "limit.json"), Path.Combine(dir, "spend.json"), clock, true);

    [Fact]
    public void Today_RereadsOnlyWhenTheFileChanged()
    {
        // Windows refuses another program's rename onto a file the hub has open, so the hub opens it as rarely as it can.
        var ledger = Path.Combine(dir, "spend.json");
        File.WriteAllText(Path.Combine(dir, "limit.json"), "{\"apiDayMaxUsd\": 10}");
        File.WriteAllText(ledger, "{\"days\":{}}");
        var m = Money();
        m.Today();
        m.Today();
        Assert.Equal(2, m.Reads);   // the limit and the record, once each
        File.WriteAllText(ledger, "{\"days\":{ }}");
        File.SetLastWriteTimeUtc(ledger, DateTime.UtcNow.AddSeconds(5));
        m.Today();
        Assert.Equal(3, m.Reads);
    }

    [Fact]
    public void Record_LedgerCantBeReplaced_ReportsAndCleansUp()
    {
        var ledger = Path.Combine(dir, "spend.json");
        File.WriteAllText(ledger, "{\"days\":{}}");
        File.SetAttributes(ledger, FileAttributes.ReadOnly);
        var r = Money().Record("Delta", 1m, "x", null);
        Assert.False(r.Ok);
        Assert.False(File.Exists(ledger + ".tmp"));
        Assert.False(File.Exists(ledger + ".lock"));
    }

    [Fact]
    public void Record_SameId_ReplacesNotAdds()
    {
        var m = Money();
        m.Record("Delta", 1m, "x", "call-1");
        m.Record("Delta", 1.5m, "x", "call-1");
        var calls = JsonNode.Parse(File.ReadAllText(Path.Combine(dir, "spend.json")))!["days"]!.AsObject().Single().Value!["calls"]!.AsArray();
        Assert.Equal(1.5m, (decimal)Assert.Single(calls)!["costUsd"]!);
    }

    // ---- I6: waitSec covers the stop itself ----

    [Fact]
    public void Ask_TakeoverOnLinux_WaitIncludesStopTime()
    {
        var h = new HubRules(clock, T.Seeded());
        h.Ask(T.Ask("Delta", M.Bolt));
        Assert.Equal(30, h.Ask(T.Ask("Alpha", M.Bolt)).WaitSec);   // 20 s grace + ~10 s for the ssh stop
    }
}
