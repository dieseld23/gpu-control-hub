using Hub.Core;

namespace Hub.Core.Tests;

/// <summary>A machine card's title and status dot. A turn that is being stopped, or whose stop failed, no longer counts
/// as the holder - but the machine is not free yet, and the card must not say so.</summary>
public class CardTitleTests
{
    private static readonly DateTimeOffset T = new(new DateTime(2026, 12, 20, 10, 0, 0, DateTimeKind.Local));

    private static Grant Live(string app, string? by = null, Need? need = null) =>
        new("g-" + app, app, "job", M.Atlas, StopRecipe.None, T, T, null, null, false, null, Need: need, By: by);

    private static Grant Stopping(string app, string? by = null) => Live(app, by) with { StopAt = T, StopWhy = "stopped by you", StopOrdered = true };

    private static Grant StopFailed(string app) => Stopping(app) with { StopFailed = "atlas is offline", StopFailedAt = T };

    private static readonly AppInfo[] Apps = { new("Alpha", "", new[] { new AppKind("alpha-chat", false), new AppKind("alpha-check", true) }, Array.Empty<string>(), T) };

    [Fact]
    public void Turn_JobTextNamesTheApp_NameKindAndStartSaidOnce()
    {
        var g = Live("Alpha", need: new Need(Uses.Gpu, 23, 32)) with { Detail = "alpha-chat: Alpha (Big)", Progress = "open since 10:00" };
        Assert.Equal("Alpha (Big): open since 10:00" + Need.Tail(g), CardText.Turn(g, Apps, T));
        Assert.Equal("Alpha (Big): since 10:00" + Need.Tail(g) + " - starting", CardText.Turn(g with { Progress = "starting" }, Apps, T));
        Assert.Equal("Alpha (Big) chat: since 10:00", CardText.Turn(Live("Alpha") with { Detail = "alpha-chat: Alpha (Big) chat" }, Apps, T));
    }

    [Fact]
    public void Turn_OtherJobTexts_LoseTheirKind_TheTitleHasTheApp()
    {
        Assert.Equal("Short tests - since 10:00 - step 2", CardText.Turn(Live("Alpha") with { Detail = "alpha-check: short tests", Progress = "step 2" }, Apps, T));
        Assert.Equal("Alphabet list - since 10:00", CardText.Turn(Live("Alpha") with { Detail = "Alphabet list" }, Apps, T));   // only a whole word
        Assert.Equal("Alpha (Big) (lab): since 10:00", CardText.Turn(Live("Alpha", "lab") with { Detail = "alpha-chat: Alpha (Big)" }, Apps, T));   // who runs it stays
        Assert.Equal("other: Alpha (Big) - since 10:00", CardText.Turn(Live("Alpha") with { Detail = "other: Alpha (Big)" }, Apps, T));   // not a kind of its own
        Assert.Equal("In use - since 10:00", CardText.Turn(Live("Alpha") with { Detail = "" }, Apps, T));
    }

    [Fact]
    public void Title_FreeOrHeld_AsBefore()
    {
        Assert.Equal("Atlas - free", CardText.Title("Atlas", Array.Empty<Grant>(), null));
        Assert.Equal("Atlas - Alpha", CardText.Title("Atlas", new[] { Live("Alpha") }, null));
        Assert.Equal("Atlas - Alpha", CardText.Title("Atlas", new[] { Live("Alpha", "lab session") }, null));   // who: in the line about the job
        Assert.Equal("Atlas - GPU: Alpha · CPU: free", CardText.Title("Atlas", new[] { Live("Alpha", need: new Need(Uses.Gpu, 8, 4)) }, null));
    }

    [Fact]
    public void Title_Reserved_NamesTheAppAndTheTime()
    {
        var res = new Reservation(M.Atlas, "Bravo", T.AddMinutes(30), true);
        Assert.Equal("Atlas - free, reserved: Bravo till 10:30", CardText.Title("Atlas", Array.Empty<Grant>(), res));
        Assert.Equal("Atlas - Alpha, reserved: Bravo till 10:30", CardText.Title("Atlas", new[] { Live("Alpha") }, res));
    }

    [Fact]
    public void Title_WhileATurnIsStopping_NotFree()
    {
        Assert.Equal("Atlas - Alpha is stopping", CardText.Title("Atlas", new[] { Stopping("Alpha") }, null));
        Assert.Equal("Atlas - Alpha is stopping", CardText.Title("Atlas", new[] { Stopping("Alpha", "lab session") }, null));
        Assert.Equal("Atlas - Alpha, Bravo are stopping", CardText.Title("Atlas", new[] { Stopping("Alpha"), Stopping("Bravo") }, null));
        // Switch to: the old holder is stopping, the machine is already reserved for the next app
        Assert.Equal("Atlas - Alpha is stopping, reserved: Bravo till 10:30",
            CardText.Title("Atlas", new[] { Stopping("Alpha") }, new Reservation(M.Atlas, "Bravo", T.AddMinutes(30), true)));
    }

    [Fact]
    public void Title_StopFailed_SaysSo()
    {
        Assert.Equal("Atlas - couldn't stop Alpha", CardText.Title("Atlas", new[] { StopFailed("Alpha") }, null));
        Assert.Equal("Atlas - couldn't stop Alpha", CardText.Title("Atlas", new[] { StopFailed("Alpha"), Stopping("Bravo") }, null));   // the failure is the thing to notice
    }

    [Fact]
    public void Title_TakenOver_TheNewHolderIsNamed()
    {
        // Bravo took the machine over: Alpha's turn is still stopping, Bravo holds it
        Assert.Equal("Atlas - Bravo", CardText.Title("Atlas", new[] { Stopping("Alpha"), Live("Bravo") }, null));
    }

    [Fact]
    public void Dot_GreenOnlyWhenNothingIsOnTheMachine()
    {
        Assert.Equal(CardDot.Free, CardText.Dot(problem: false, Array.Empty<Grant>(), reserved: false));
        Assert.Equal(CardDot.Reserved, CardText.Dot(problem: false, Array.Empty<Grant>(), reserved: true));
        Assert.Equal(CardDot.InUse, CardText.Dot(problem: false, new[] { Live("Alpha") }, reserved: true));
        Assert.Equal(CardDot.InUse, CardText.Dot(problem: false, new[] { Stopping("Alpha") }, reserved: false));   // still there until the stop is done
        Assert.Equal(CardDot.InUse, CardText.Dot(problem: false, new[] { Stopping("Alpha") }, reserved: true));
        Assert.Equal(CardDot.Problem, CardText.Dot(problem: false, new[] { StopFailed("Alpha") }, reserved: false));
        Assert.Equal(CardDot.Problem, CardText.Dot(problem: true, Array.Empty<Grant>(), reserved: false));         // offline
        Assert.Equal(CardDot.Problem, CardText.Dot(problem: true, new[] { Live("Alpha") }, reserved: true));
    }
}
