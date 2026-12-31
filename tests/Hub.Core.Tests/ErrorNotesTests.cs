using Hub.Core;

namespace Hub.Core.Tests;

/// <summary>An error nothing caught goes to the log with its type and the first lines of its stack (the message alone
/// rarely says where), on one line like every log line - and each distinct error once: a window refresh that fails
/// does so every second.</summary>
public class ErrorNotesTests
{
    private static Exception Thrown(string message, int deep = 0)
    {
        try { Throw(message, deep); return null!; }
        catch (Exception e) { return e; }
    }

    private static void Throw(string message, int deep)
    {
        if (deep > 0) Throw(message, deep - 1);
        else throw new InvalidOperationException(message);
    }

    [Fact]
    public void Line_HasTheTypeTheMessageAndWhereItWasThrown_OnOneLine()
    {
        var line = new ErrorNotes().Line("window error", Thrown("the list changed"));
        Assert.NotNull(line);
        Assert.StartsWith("window error: System.InvalidOperationException: the list changed | at Hub.Core.Tests.ErrorNotesTests.Throw(", line);
        Assert.DoesNotContain('\n', line);
        Assert.DoesNotContain('\r', line);
    }

    [Fact]
    public void Line_OnlyTheFirstStackLines()
    {
        var line = new ErrorNotes().Line("window error", Thrown("deep", deep: 30))!;
        Assert.Equal(ErrorNotes.StackLines, line.Split(" | ").Length - 1);
    }

    [Fact]
    public void SameError_IsGivenOnce_AnotherOneIsGiven()
    {
        var notes = new ErrorNotes();
        Assert.NotNull(notes.Line("window error", Thrown("the list changed")));
        Assert.Null(notes.Line("window error", Thrown("the list changed")));    // the next second: the same failure
        Assert.Null(notes.Line("window error", Thrown("the list changed")));
        Assert.NotNull(notes.Line("window error", Thrown("no such row")));      // another message
        Assert.NotNull(notes.Line("window error", Thrown("the list changed", deep: 1)));   // thrown from another place
        Assert.NotNull(new ErrorNotes().Line("window error", Thrown("the list changed")));   // after a restart: said again
    }

    [Fact]
    public void NoStack_OrNoException_StillALine()
    {
        Assert.Equal("window error: System.ArgumentException: bad value", new ErrorNotes().Line("window error", new ArgumentException("bad value")));
        Assert.Equal("window error: the layout failed", new ErrorNotes().Line("window error", null, "the layout failed"));
        // the window's handler also has the message as Windows words it: that one is used
        Assert.StartsWith("window error: System.ArgumentException: as the window says it", new ErrorNotes().Line("window error", new ArgumentException("bad value"), "as the window says it"));
    }

    [Fact]
    public void InnerError_IsNamedToo()
    {
        var line = new ErrorNotes().Line("window error", new InvalidOperationException("couldn't draw", new FormatException("not a number")))!;
        Assert.Equal("window error: System.InvalidOperationException: couldn't draw (from System.FormatException: not a number)", line);
    }

    [Fact]
    public void ManyDistinctErrors_DoNotPileUp()
    {
        var notes = new ErrorNotes();
        for (var i = 0; i < ErrorNotes.MaxKept * 3; i++) Assert.NotNull(notes.Line("window error", null, $"error {i}"));
        Assert.True(notes.Kept <= ErrorNotes.MaxKept);
    }
}
