using Hub.Core;

namespace Hub.Core.Tests;

/// <summary>The Log page keeps the folded lines for the log file as it is now: a letter typed in Find only filters them,
/// instead of reading and folding the file's last 2 MB again for every letter.</summary>
public class LogViewTests
{
    private static readonly string[] Names = { "This PC", "Atlas", "Bolt" };
    private static readonly DateTime Now = new(2026, 12, 14, 17, 0, 0);

    private static readonly string[] Lines =
    {
        "12-13 22:10:00  hub started on port 8070",
        "12-14 08:00:00  Echo registered",
        "12-14 08:10:00  granted Atlas to Echo (echo: shot 1)",
        "12-14 08:10:40  granted Atlas to Echo (echo: shot 2)",
        "12-14 09:30:00  couldn't stop Echo on Atlas: ssh: timed out",
    };

    [Fact]
    public void Rows_FromFoldedEntries_AreWhatViewGives()
    {
        var folded = LogFold.Fold(Lines, Names, Now);
        Assert.Equal(LogFold.View(Lines, Names, Now, ""), LogFold.Rows(folded, Now, ""));
        Assert.Equal(LogFold.View(Lines, Names, Now, "atlas"), LogFold.Rows(folded, Now, "atlas"));
        Assert.Equal(new[] { "09:30   couldn't stop Echo on Atlas: ssh: timed out", "08:10   Echo: 2 turns on Atlas, 08:10-08:10 (last: echo: shot 2)" },
            LogFold.Rows(folded, Now, "ATLAS").Select(l => l.Text));
        Assert.Empty(LogFold.Rows(folded, Now, "no such word"));
    }

    [Fact]
    public void TypingInFind_ReadsTheFileOnce()
    {
        var reads = 0;
        IEnumerable<string> Tail() { reads++; return Lines; }
        var view = new LogView();
        Assert.Equal(4, view.Rows("510/1", Tail, Names, Now, "").Count);
        Assert.Equal(4, view.Rows("510/1", Tail, Names, Now, "e").Count);        // each letter typed: the same file
        Assert.Equal(3, view.Rows("510/1", Tail, Names, Now, "ec").Count);
        Assert.Equal(3, view.Rows("510/1", Tail, Names, Now, "ech").Count);
        Assert.Single(view.Rows("510/1", Tail, Names, Now, "regis"));
        Assert.Equal(4, view.Rows("510/1", Tail, Names, Now, "").Count);         // Find cleared
        Assert.Equal(1, reads);
    }

    [Fact]
    public void ANewLine_ARenamedSystem_OrANewDay_ReadsAgain()
    {
        var reads = 0;
        var lines = Lines.ToList();
        IEnumerable<string> Tail() { reads++; return lines.ToList(); }
        var view = new LogView();
        view.Rows("510/1", Tail, Names, Now, "");
        lines.Add("12-14 16:59:00  Echo: done on Atlas");
        Assert.Equal(4, view.Rows("510/1", Tail, Names, Now, "").Count);         // the stamp is the old one: the kept lines
        Assert.Equal(5, view.Rows("548/2", Tail, Names, Now, "").Count);         // the file changed
        Assert.Equal(2, reads);
        view.Rows("548/2", Tail, new[] { "This PC", "Lab one", "Bolt" }, Now, "");   // a system renamed: the folding goes by the names
        Assert.Equal(3, reads);
        var rows = view.Rows("548/2", Tail, new[] { "This PC", "Lab one", "Bolt" }, Now.AddDays(1), "registered");   // midnight passed: yesterday's lines get their date
        Assert.Equal(4, reads);
        Assert.Equal("12-14 08:00   Echo registered", Assert.Single(rows).Text);
    }

    [Fact]
    public void AReadThatFails_IsTriedAgainAtTheNextRefresh()
    {
        var reads = 0;
        IEnumerable<string> Tail() => ++reads == 1 ? throw new IOException("the file is locked") : Lines;
        var view = new LogView();
        Assert.Throws<IOException>(() => view.Rows("510/1", Tail, Names, Now, ""));
        Assert.Equal(4, view.Rows("510/1", Tail, Names, Now, "").Count);
        Assert.Equal(2, reads);
    }
}
