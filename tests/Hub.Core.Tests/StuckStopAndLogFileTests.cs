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

    private string OldFile => Path.Combine(dir, "hub.old.log");

    [Fact]
    public void Lines30DaysOrOlder_Go_AtTheFirstLineOfADay()
    {
        clock.Now = new DateTimeOffset(new DateTime(2027, 1, 20, 9, 0, 0, DateTimeKind.Local));   // the log's dates have no year
        File.WriteAllLines(OldFile, new[] { "11-02 08:00:00  long ago" });
        File.WriteAllLines(File_, new[] { "12-20 10:00:00  a month and a day", "  more of that line", "12-21 09:00:00  30 days", "12-21 09:00:01  a second less", "  more of this line", "01-19 08:00:00  yesterday" });
        new HubLog(File_, clock).Line("today");
        Assert.Equal(new[] { "12-21 09:00:01  a second less", "  more of this line", "01-19 08:00:00  yesterday", "01-20 09:00:00  today" }, File.ReadAllLines(File_));
        Assert.False(File.Exists(OldFile));   // nothing in it was newer
    }

    [Fact]
    public void ARunningHub_DropsOldLines_EveryNewDay()
    {
        var log = new HubLog(File_, clock);
        log.Line("first");
        clock.Advance(TimeSpan.FromDays(29));
        log.Line("second");
        Assert.Equal(2, log.Tail().Count);
        clock.Advance(TimeSpan.FromDays(1));
        log.Line("third");
        Assert.Equal(new[] { "01-12 16:00:00  second", "01-13 16:00:00  third" }, log.Tail());
    }

    [Fact]
    public void Clear_EmptiesBothFiles_AndSaysSo()
    {
        File.WriteAllLines(OldFile, new[] { "12-13 08:00:00  older" });
        var log = new HubLog(File_, clock);
        log.Line("one");
        Assert.Null(log.Clear());
        Assert.Equal(new[] { "12-14 16:00:00  you cleared the log" }, log.Tail());
        Assert.False(File.Exists(OldFile));
    }

    [Fact]
    public void Clear_AFileInUse_SaysWhy_AndKeepsTheLines()
    {
        var log = new HubLog(File_, clock);
        log.Line("one");
        using (new FileStream(File_, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)) Assert.NotNull(log.Clear());
        Assert.Equal("12-14 16:00:00  one", log.Tail()[0]);
    }
}
