using Hub.Core;

namespace Hub.Core.Tests;

/// <summary>12-31: a turn's words, each thing said once. Apps name themselves, the machine and the job's kind in what they send; the
/// card's title and the log line say those already.</summary>
public class LabelsTests
{
    private static readonly DateTimeOffset At = new(new DateTime(2026, 12, 31, 10, 0, 0, DateTimeKind.Local));

    private static readonly AppInfo[] Apps =
    {
        new("Alpha", "", new[] { new AppKind("alpha-chat", false), new AppKind("alpha-check", true), new AppKind("alpha-night", true) }, Array.Empty<string>(), At),
        new("Echo: speed tests", "", new[] { new AppKind("echo-tests", true) }, Array.Empty<string>(), At),
    };

    private static string What(string app, string? by, string detail) => Labels.What(app, by, detail, Apps, "atlas", "Atlas");

    [Theory]
    // the app's own name (whole, or before its colon) and the job's kind, however often they come
    [InlineData("Echo: speed tests", "Echo session", "echo-tests: Echo: self-check on 12 real jobs", "self-check on 12 real jobs")]
    [InlineData("Echo: speed tests", "Echo session: long texts", "echo-tests: Echo - how fast it reads", "how fast it reads (long texts)")]
    [InlineData("Alpha", "Alpha: page", "alpha-chat: Alpha: the page server", "the page server")]
    // who: the machine, what the job says already, numbers of a program or a moment
    [InlineData("Bravo", "GW on atlas (Robot)", "Film shots P1_08: mask GW", "Film shots P1_08: mask GW (Robot)")]
    [InlineData("Bravo", "r73_x P2_01 on Atlas (Robot)", "Render P2_01", "Render P2_01 (r73_x, Robot)")]
    [InlineData("Alpha", "improve kit (16832)", "alpha-check: Thinking up new tries", "Thinking up new tries (improve kit)")]
    [InlineData("Bravo", "pass kit (Robot 201742)", "pass: the whole film", "pass: the whole film (pass kit, Robot)")]
    [InlineData("Alpha", "alpha-check: edit test", "alpha-check: edit test with two pictures", "edit test with two pictures")]
    [InlineData("Bravo", "r86n4_23221947 test (Robot)", "Render P4_01 r86n4_23221947 test", "Render P4_01 r86n4_23221947 test (Robot)")]
    [InlineData("Delta", "ssh (seat.js pid 27992)", "a short look", "a short look (ssh)")]
    [InlineData("Alpha", "chat watcher", "checks the notes against the chat", "checks the notes against the chat (chat watcher)")]   // a name stays whole
    // the machine at the end of the job
    [InlineData("Bravo", null, "small helper (Atlas)", "small helper")]
    [InlineData("Bravo", null, "copying models on atlas", "copying models")]
    [InlineData("Bravo", null, "small helper (Bolt)", "small helper (Bolt)")]
    // nothing to take away, nothing said, only one of the two
    [InlineData("Alpha", "lab session", "scene build", "scene build (lab session)")]
    [InlineData("Alpha", null, "alphabet list", "alphabet list")]
    [InlineData("Alpha", null, "Alpha (Big)", "Alpha (Big)")]
    [InlineData("Alpha", null, "alpha", "alpha")]
    [InlineData("Alpha", "alpha-night", "", "")]
    [InlineData("Alpha", "lab session", "", "lab session")]
    [InlineData("Alpha", null, "", "")]
    [InlineData("Alpha", " ", "atlas-high towers", "atlas-high towers")]
    public void What_EachThingOnce(string app, string? by, string detail, string expected) => Assert.Equal(expected, What(app, by, detail));

    [Fact]
    public void Who_AloneForABusyAnswer()
    {
        Assert.Equal("Bravo (Robot)", Labels.AppAndWho("Bravo", "GW on atlas (Robot)", "mask GW", Apps, "atlas", "Atlas"));
        Assert.Equal("Echo: speed tests", Labels.AppAndWho("Echo: speed tests", "Echo session", "echo-tests: Echo: x", Apps, "atlas"));
        Assert.Equal("Alpha (lab session)", Labels.AppAndWho("Alpha", "lab session", "scene build", Apps));
    }

    private static Grant Turn(string app, string? by, string detail) =>
        new("g-" + app, app, detail, M.Atlas, StopRecipe.None, At, At, null, null, false, null, By: by);

    [Fact]
    public void Card_TheTitleHasTheApp_TheLineTheJob()
    {
        var g = Turn("Echo: speed tests", "Echo session", "echo-tests: Echo: self-check on 12 real jobs");
        Assert.Equal("Atlas - Echo: speed tests", CardText.Title("Atlas", new[] { g }, null));
        Assert.Equal("Self-check on 12 real jobs - since 10:00", CardText.Turn(g, Apps, At, "Atlas"));
        Assert.Equal("GW mask - since 10:00", CardText.Turn(Turn("Bravo", null, "GW mask"), Apps, At, "Atlas"));   // capitals stay as they are
        Assert.Equal("story.py part 2 - since 10:00", CardText.Turn(Turn("Bravo", null, "story.py part 2"), Apps, At, "Atlas"));   // a file's name too
    }

    [Fact]
    public void Card_TurnsOfTwoApps_EachLineSaysWhose()
    {
        Assert.Equal("Bravo: mask GW (Robot) - since 10:00", CardText.Turn(Turn("Bravo", "GW on atlas (Robot)", "mask GW"), Apps, At, "Atlas", several: true));
        Assert.Equal("Alpha (Big): since 10:00", CardText.Turn(Turn("Alpha", null, "alpha-chat: Alpha (Big)"), Apps, At, "Atlas", several: true));   // it names itself
    }

    [Fact]
    public void Log_SaysTheJobAndWho_Once()
    {
        var h = new HubRules(new FakeClock(), T.Seeded());
        var notes = new List<string>();
        h.Note += notes.Add;
        h.Register(new RegisterRequest("Echo: speed tests", "", new[] { new AppKind("echo-tests", true) }, Array.Empty<string>()));
        h.Ask(T.Ask("Echo: speed tests", M.Bolt, "echo-tests: Echo: self-check") with { By = "Echo session" });
        Assert.Contains("granted Bolt to Echo: speed tests (self-check)", notes);
        h.Ask(T.Ask("Alpha", M.Atlas, "scene build") with { By = "lab session" });
        Assert.Contains("granted Atlas to Alpha (scene build (lab session))", notes);
        h.Ask(T.Ask("Alpha", Machine.Pc, ""));
        Assert.Contains("granted This PC to Alpha", notes);
    }
}
