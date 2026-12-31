using Hub.Core;

namespace Hub.Core.Tests;

/// <summary>
/// A stop that can never succeed (the program is long gone, the system is gone) would keep its turn on the card for good.
/// The user can let it go: the hub forgets that turn.
/// </summary>
public class StuckStopTests
{
    private readonly FakeClock clock = new(new DateTimeOffset(new DateTime(2026, 12, 14, 16, 0, 0, DateTimeKind.Local)));
    private readonly List<string> notes = new();
    private HubRules New()
    {
        var h = new HubRules(clock, T.Seeded());
        h.Note += notes.Add;
        return h;
    }

    private static void FailStop(HubRules h, FakeClock clock, Machine m)
    {
        h.UserStop(m);
        clock.Advance(TimeSpan.FromSeconds(HubRules.GraceSec));
        foreach (var o in h.Tick()) h.StopResult(o.GrantId, false, "ssh: timed out");
    }

    [Fact]
    public void AFailedStop_CanBeLetGo()
    {
        var h = New();
        h.Ask(T.Ask("Delta", M.Atlas, stop: new StopRecipe(new[] { 41 }, Array.Empty<string>())));
        FailStop(h, clock, M.Atlas);
        Assert.Equal("ssh: timed out", h.Snapshot().Grants.Single().StopFailed);

        Assert.Equal(1, h.ForgetFailedStops(M.Atlas));
        Assert.Empty(h.Snapshot().Grants);
        Assert.Equal("you let go of Delta's turn on Atlas (its stop failed: ssh: timed out)", notes.Last());
    }

    [Fact]
    public void LettingGo_LeavesWorkingTurnsAndOtherMachinesAlone()
    {
        var h = New();
        h.Ask(T.Ask("Delta", M.Bolt, stop: new StopRecipe(new[] { 41 }, Array.Empty<string>())));
        FailStop(h, clock, M.Bolt);
        h.Ask(T.Ask("Alpha", M.Atlas));
        Assert.Equal(0, h.ForgetFailedStops(M.Atlas));
        Assert.Equal(2, h.Snapshot().Grants.Count);
    }
}

/// <summary>The window's Log page reads the end of the log file; the file moves to hub.old.log past its size limit
/// (a busy hub writes a lot of lines a day, and nothing else trims it).</summary>
public sealed class LogFileTests : IDisposable
{
    private readonly string dir = Directory.CreateTempSubdirectory("hub-log-").FullName;
    private readonly FakeClock clock = new(new DateTimeOffset(new DateTime(2026, 12, 14, 16, 0, 0, DateTimeKind.Local)));
    private string File_ => Path.Combine(dir, "hub.log");
    public void Dispose() => Directory.Delete(dir, true);

    [Fact]
    public void Tail_ReturnsTheLines()
    {
        var log = new HubLog(File_, clock);
        log.Line("one");
        log.Line("two");
        Assert.Equal(new[] { "12-14 16:00:00  one", "12-14 16:00:00  two" }, log.Tail());
    }

    [Fact]
    public void Tail_NoFile_IsEmpty() => Assert.Empty(new HubLog(File_, clock).Tail());

    [Fact]
    public void Tail_WithAByteLimit_DropsTheCutFirstLine()
    {
        var log = new HubLog(File_, clock);
        for (var i = 0; i < 10; i++) log.Line($"line {i}");
        var tail = log.Tail(maxBytes: 70);
        Assert.NotEmpty(tail);
        Assert.All(tail, l => Assert.StartsWith("12-14 16:00:00  line ", l));
        Assert.Equal("12-14 16:00:00  line 9", tail[^1]);
        Assert.True(tail.Count < 10);
    }

    [Fact]
    public void ABigLog_MovesToOld_AtTheNextLine()
    {
        var log = new HubLog(File_, clock, maxBytes: 100);
        for (var i = 0; i < 5; i++) log.Line($"line {i}");   // 5 x 24 bytes: over 100 after the 5th
        log.Line("newest");
        Assert.True(File.Exists(Path.Combine(dir, "hub.old.log")));
        Assert.Equal(new[] { "12-14 16:00:00  newest" }, File.ReadAllLines(File_));
    }
}
