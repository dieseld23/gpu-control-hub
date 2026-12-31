using Hub.Core;

namespace Hub.Core.Tests;

/// <summary>A claim may say who runs it ("by": a session or tool of the app), so tests are told apart on the cards, in the
/// log and in busy answers. Without it, everything reads as before.</summary>
public class ByTests
{
    private readonly FakeClock clock = new();

    [Fact]
    public void Ask_WithBy_StoredAndLabelled()
    {
        var h = new HubRules(clock, T.Seeded());
        var notes = new List<string>();
        h.Note += notes.Add;
        var id = h.Ask(T.Ask("Echo", M.Bolt, "voice smoke test") with { By = "lab session" }).Id;
        var g = h.Snapshot().Grants.Single(x => x.Id == id);
        Assert.Equal("lab session", g.By);
        Assert.Contains("granted Bolt to Echo (voice smoke test (lab session))", notes);
    }

    [Fact]
    public void Busy_SaysWhoRunsIt()
    {
        var h = new HubRules(clock, T.Seeded());
        h.Ask(T.Ask("Alpha", M.Bolt) with { By = "lab session" });
        var r = h.Ask(T.Ask("Delta", M.Bolt));
        Assert.Equal(("Alpha", "busy - Alpha (lab session) has it"), (r.Busy, r.Why));
    }

    [Fact]
    public void NoBy_AsBefore()
    {
        var h = new HubRules(clock, T.Seeded());
        h.Ask(T.Ask("Alpha", M.Bolt));
        Assert.Equal("busy - Alpha has it", h.Ask(T.Ask("Delta", M.Bolt)).Why);
    }

    [Fact]
    public void CardTitle_NamesTheAppAlone_WhoStandsInTheLineAboutTheJob()
    {
        var h = new HubRules(clock, T.Seeded());
        h.Ask(T.Ask("Alpha", M.Bolt) with { By = "lab session" });
        Assert.Equal("Alpha", Need.Holders(h.Snapshot().Grants));
        Assert.StartsWith("Work (lab session) - since ", CardText.Turn(h.Snapshot().Grants.Single(), Array.Empty<AppInfo>(), clock.Now));
    }
}
