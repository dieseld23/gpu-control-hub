using Hub.Core;

namespace Hub.Core.Tests;

/// <summary>
/// A readable log: one app's short turns (a shot each, about 30 s apart) can fill the log with "granted Atlas to [app]
/// (...)" lines - most of a day's lines. The window's Log page folds a run of one app's turns on one machine into one
/// line, and the same line repeated into one line with a count, so stops, refusals and the user's own actions stand out.
/// The log file keeps every line.
/// </summary>
public class LogFoldTests
{
    private static readonly string[] Names = { "This PC", "Atlas", "Bolt" };
    private static readonly DateTime Now = new(2026, 12, 14, 17, 0, 0);
    private static IReadOnlyList<LogEntry> Fold(params string[] lines) => LogFold.Fold(lines, Names, Now);

    [Fact]
    public void OneLine_StaysAsItIs()
    {
        var e = Assert.Single(Fold("12-14 08:00:00  Echo registered"));
        Assert.Equal((1, "Echo registered"), (e.Count, e.Text));
        Assert.Equal(new DateTime(2026, 12, 14, 8, 0, 0), e.First);
        Assert.Equal(e.First, e.Last);
    }

    [Fact]
    public void TurnsOfOneAppOnOneMachine_FoldIntoOneLine()
    {
        var e = Assert.Single(Fold(
            "12-14 08:00:00  granted Atlas to Echo (echo: shot 1)",
            "12-14 08:00:40  granted Atlas to Echo (echo: shot 2)",
            "12-14 08:01:30  granted Atlas to Echo (echo: shot 3)"));
        Assert.Equal(3, e.Count);
        Assert.Equal("Echo: 3 turns on Atlas, 08:00-08:01 (last: echo: shot 3)", e.Text);
        Assert.Equal(new DateTime(2026, 12, 14, 8, 0, 0), e.First);
        Assert.Equal(new DateTime(2026, 12, 14, 8, 1, 30), e.Last);
    }

    [Fact]
    public void TurnsOnAMachineWithASpaceInItsName_Fold()
    {
        var e = Assert.Single(Fold(
            "12-14 08:00:00  granted This PC to Echo (echo: a)",
            "12-14 08:00:10  granted This PC to Echo (echo: b)"));
        Assert.Equal("Echo: 2 turns on This PC, 08:00-08:00 (last: echo: b)", e.Text);
    }

    [Fact]
    public void OtherMachines_DontBreakARun()
    {
        var list = Fold(
            "12-14 08:00:00  granted Atlas to Echo (echo: shot 1)",
            "12-14 08:00:05  granted Bolt to Echo (echo: shot 2)",
            "12-14 08:00:40  granted Atlas to Echo (echo: shot 3)",
            "12-14 08:00:45  granted Bolt to Echo (echo: shot 4)");
        Assert.Equal(new[] { "Echo: 2 turns on Atlas, 08:00-08:00 (last: echo: shot 3)", "Echo: 2 turns on Bolt, 08:00-08:00 (last: echo: shot 4)" },
            list.Select(e => e.Text));
    }

    [Fact]
    public void SomethingElseOnTheMachine_BreaksTheRun()
    {
        var list = Fold(
            "12-14 08:00:00  granted Atlas to Echo (echo: shot 1)",
            "12-14 08:01:00  granted Atlas to Echo (echo: shot 2)",
            "12-14 08:02:00  you stopped Atlas",
            "12-14 08:03:00  granted Atlas to Echo (echo: shot 3)");
        Assert.Equal(new[] { "Echo: 2 turns on Atlas, 08:00-08:01 (last: echo: shot 2)", "you stopped Atlas", "granted Atlas to Echo (echo: shot 3)" },
            list.Select(e => e.Text));
    }

    [Fact]
    public void AnotherAppOnTheMachine_BreaksTheRun()
    {
        var list = Fold(
            "12-14 08:00:00  granted Atlas to Echo (echo: shot 1)",
            "12-14 08:01:00  granted Atlas to Echo (echo: shot 2)",
            "12-14 08:02:00  granted Atlas to Zulu (zulu: photo)",
            "12-14 08:03:00  granted Atlas to Echo (echo: shot 3)");
        Assert.Equal(new[] { "Echo: 2 turns on Atlas, 08:00-08:01 (last: echo: shot 2)", "granted Atlas to Zulu (zulu: photo)", "granted Atlas to Echo (echo: shot 3)" },
            list.Select(e => e.Text));
    }

    [Fact]
    public void ALongGap_BreaksTheRun()
    {
        var list = Fold(
            "12-14 08:00:00  granted Atlas to Echo (echo: shot 1)",
            "12-14 08:01:00  granted Atlas to Echo (echo: shot 2)",
            "12-14 08:30:00  granted Atlas to Echo (echo: shot 3)");
        Assert.Equal(new[] { 2, 1 }, list.Select(e => e.Count));
    }

    [Fact]
    public void TheSameLineRepeated_FoldsWithACount()
    {
        var e = Assert.Single(Fold(
            "12-14 08:00:00  refused Atlas to Echo: reserved by Zulu until 09:27",
            "12-14 08:00:30  refused Atlas to Echo: reserved by Zulu until 09:27",
            "12-14 08:02:00  refused Atlas to Echo: reserved by Zulu until 09:27"));
        Assert.Equal("refused Atlas to Echo: reserved by Zulu until 09:27 (3 times, 08:00-08:02)", e.Text);
    }

    [Fact]
    public void Entries_AreInTheOrderOfTheirLastLine()
    {
        var list = Fold(
            "12-14 08:00:00  granted Atlas to Echo (echo: shot 1)",
            "12-14 08:01:00  Zulu registered",
            "12-14 08:02:00  granted Atlas to Echo (echo: shot 2)");
        Assert.Equal(new[] { "Zulu registered", "Echo: 2 turns on Atlas, 08:00-08:02 (last: echo: shot 2)" }, list.Select(e => e.Text));
    }

    [Fact]
    public void HubStarted_EndsEveryRun()
    {
        var list = Fold(
            "12-14 08:00:00  granted Atlas to Echo (echo: shot 1)",
            "12-14 08:01:00  hub started on port 8070",
            "12-14 08:02:00  granted Atlas to Echo (echo: shot 2)");
        Assert.Equal(3, list.Count);
    }

    [Fact]
    public void LinesWithoutATime_AreSkipped()
    {
        var e = Assert.Single(Fold("   at Some.Method()", "12-14 08:00:00  Echo registered", ""));
        Assert.Equal("Echo registered", e.Text);
    }

    [Fact]
    public void ALineFromLastYear_IsLastYears()
    {
        var list = LogFold.Fold(new[] { "12-31 23:59:00  Echo registered", "01-01 00:05:00  Zulu registered" }, Names,
            new DateTime(2027, 1, 1, 0, 10, 0));
        Assert.Equal(new[] { new DateTime(2026, 12, 31, 23, 59, 0), new DateTime(2027, 1, 1, 0, 5, 0) }, list.Select(e => e.First));
    }

    [Fact]
    public void View_NewestFirst_TimeOnlyToday_FindFilters_KindMarked()
    {
        // what the Log page shows, worked out away from the window's thread
        var lines = new[]
        {
            "12-13 22:10:00  hub started on port 8070",
            "12-14 08:00:00  Echo registered",
            "12-14 09:30:00  couldn't stop Echo on Atlas: ssh: timed out",
        };
        var all = LogFold.View(lines, Names, Now, "");
        Assert.Equal(new[]
        {
            new LogLine("09:30   couldn't stop Echo on Atlas: ssh: timed out", LogKind.Problem),
            new LogLine("08:00   Echo registered", LogKind.Good),
            new LogLine("12-13 22:10   hub started on port 8070", LogKind.Good),
        }, all);
        Assert.Equal(new[] { "09:30   couldn't stop Echo on Atlas: ssh: timed out" }, LogFold.View(lines, Names, Now, "ATLAS").Select(l => l.Text));
    }

    [Theory]
    [InlineData("window error: System.InvalidOperationException: the list changed | at A.B()")]
    [InlineData("a listener failed: IOException: the disk is full")]
    [InlineData("tick (programs): NullReferenceException: x")]
    [InlineData("api POST /ask: InvalidOperationException: x")]
    public void TheHubsOwnFailures_AreMarkedAsProblems(string line) => Assert.Equal(LogKind.Problem, LogFold.KindOf(line));
}
