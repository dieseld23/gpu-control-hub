using Hub.Core;

namespace Hub.Core.Tests;

public sealed class StoreTests : IDisposable
{
    private readonly string dir = Directory.CreateTempSubdirectory("hub-store-").FullName;
    private readonly FakeClock clock = new(new DateTimeOffset(new DateTime(2026, 12, 13, 8, 0, 0, DateTimeKind.Local)));
    private readonly List<string> log = new();
    private string File_ => Path.Combine(dir, "hub-state.json");
    public void Dispose() => Directory.Delete(dir, true);

    [Fact]
    public void Load_NoFile_StartsEmpty()
    {
        var d = HubStore.Load(File_, clock, log.Add);
        Assert.Empty(d.Ranks);   // no seed list: apps register themselves
        Assert.Empty(d.Apps);
        Assert.Empty(d.Grants);
    }

    [Fact]
    public void SaveLoad_RoundTrip()
    {
        var d = T.Seeded();
        d.Grants.Add(new Grant("abc123abc123", "Alpha", "chat model", M.Bolt, new StopRecipe(new[] { 10 }, new[] { "alpha-worker" }),
            clock.Now, clock.Now, clock.Now.AddSeconds(20), "stopped by you", true, "oops"));
        d.Reservations.Add(new Reservation(M.Atlas, "Bravo", clock.Now.AddHours(1), true));
        d.Ignored[Machine.Pc] = new() { "recorder.exe" };
        HubStore.Save(File_, d);
        var back = HubStore.Load(File_, clock, log.Add);
        Assert.Equal(d.Ranks, back.Ranks);
        var g = Assert.Single(back.Grants);
        Assert.Equal(("Alpha", M.Bolt, "alpha-worker", 10, "oops"), (g.App, g.Machine, g.Stop.Units[0], g.Stop.Pids[0], g.StopFailed));
        Assert.Equal(d.Reservations, back.Reservations);
        Assert.Equal(new[] { "recorder.exe" }, back.Ignored[Machine.Pc]);
        Assert.Contains("\"bolt\"", File.ReadAllText(File_));
    }

    [Fact]
    public void Load_GivesRestoredGrantsFresh90s()
    {
        var d = T.Seeded();
        d.Grants.Add(new Grant("abc123abc123", "Alpha", "chat model", Machine.Pc, StopRecipe.None,
            clock.Now.AddHours(-3), clock.Now.AddHours(-2), null, null, false, null));
        HubStore.Save(File_, d);
        var h = new HubRules(clock, HubStore.Load(File_, clock, log.Add));
        clock.Advance(TimeSpan.FromSeconds(89));
        h.Tick();
        Assert.Single(h.Snapshot().Grants);
        clock.Advance(TimeSpan.FromSeconds(2));
        h.Tick();
        Assert.Empty(h.Snapshot().Grants);
    }

    [Fact]
    public void Load_Damaged_KeepsBadCopyAndSeeds()
    {
        File.WriteAllText(File_, "{ not json");
        var d = HubStore.Load(File_, clock, log.Add);
        Assert.Empty(d.Ranks);
        var bad = Assert.Single(Directory.GetFiles(dir, "hub-state.json.bad-*"));
        Assert.EndsWith("hub-state.json.bad-20261213-080000", bad);
        Assert.Contains(log, l => l.StartsWith("state file damaged, kept as hub-state.json.bad-20261213-080000"));
    }

    [Fact]
    public void Save_IsAtomic()
    {
        HubStore.Save(File_, T.Seeded());
        HubStore.Save(File_, T.Seeded());
        Assert.Equal(new[] { "hub-state.json", "hub-state.json.bak" }, Directory.GetFiles(dir).Select(Path.GetFileName).Order());   // no temp file left; the save before kept
    }

    [Fact]
    public void Log_LineFormat()
    {
        var path = Path.Combine(dir, "logs", "hub.log");
        var l = new HubLog(path, clock);
        l.Line("granted This PC to Alpha (chat model)");
        Assert.Equal("12-13 08:00:00  granted This PC to Alpha (chat model)" + Environment.NewLine, File.ReadAllText(path));
    }

    [Fact]
    public void Load_EmptyFileAfterACrash_UsesTheCopyFromTheSaveBefore()
    {
        // a blue screen or power cut can leave the state file empty: the save before is kept as .bak
        var d = T.Seeded();
        HubStore.Save(File_, d);
        d.Ranks.Add("Echo");
        HubStore.Save(File_, d);
        Assert.True(File.Exists(File_ + ".bak"));
        File.WriteAllText(File_, "");
        var back = HubStore.Load(File_, clock, log.Add);
        Assert.Equal(T.Seeded().Ranks, back.Ranks);   // the save before the last
        Assert.Contains(log, l => l.Contains("damaged") && l.Contains(".bak"));
        Assert.Equal(T.Seeded().Ranks, HubStore.Load(File_, clock, log.Add).Ranks);   // and it is the state file again
    }
}
