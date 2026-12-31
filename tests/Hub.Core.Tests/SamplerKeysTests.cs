using Hub.Core;

namespace Hub.Core.Tests;

/// <summary>What makes a system's sampler look at once, and when it looks every 5 s.</summary>
public class SamplerKeysTests
{
    private readonly FakeClock clock = new();
    private static readonly Route Cable = new("Cable", "198.51.100.2", true);
    private static readonly Route Wifi = new("Wi-Fi", "192.0.2.27", false);
    private static readonly Route[] Two = { Cable, Wifi };

    private RouteBook Book(double? cable, double? wifi)
    {
        var b = new RouteBook();
        b.Pick(M.Atlas, Two, new Dictionary<Route, double?> { [Cable] = cable, [Wifi] = wifi }, clock.Now);
        return b;
    }

    [Fact]
    public void Turns_ChangesWithTheTurns()
    {
        var h = new HubRules(clock, T.Seeded());
        var free = SamplerKeys.Turns(h.Snapshot(), M.Atlas, null);
        var id = h.Ask(T.Ask("Alpha", M.Atlas)).Id!;
        var held = SamplerKeys.Turns(h.Snapshot(), M.Atlas, null);
        Assert.NotEqual(free, held);
        Assert.Equal(held, SamplerKeys.Turns(h.Snapshot(), M.Atlas, null));          // nothing changed: no new look
        Assert.Equal(free, SamplerKeys.Turns(h.Snapshot(), M.Bolt, null));           // another system's turn is not this one's
        h.CheckIn(id, new StopRecipe(new[] { 77 }, Array.Empty<string>()));
        Assert.NotEqual(held, SamplerKeys.Turns(h.Snapshot(), M.Atlas, null));       // a new stop recipe: look now (whose program is it)
    }

    [Fact]
    public void Turns_ChangesWhenTheRouteChanges_OrStopsAnswering()
    {
        var d = T.Seeded();
        var b = Book(0.2, 3.0);
        var onCable = SamplerKeys.Turns(d, M.Atlas, b);
        Assert.Equal(onCable, SamplerKeys.Turns(d, M.Atlas, b));
        b.Report(M.Atlas, Two, Cable, null, clock.Now.AddSeconds(10));               // the cable stops answering: look now (the card says so)
        var failing = SamplerKeys.Turns(d, M.Atlas, b);
        Assert.NotEqual(onCable, failing);
        b.Report(M.Atlas, Two, Wifi, 3.0, clock.Now.AddSeconds(12));
        b.Report(M.Atlas, Two, Cable, null, clock.Now.AddSeconds(12));               // second fail: over to Wi-Fi
        Assert.Equal(Wifi, b.Current(M.Atlas));
        Assert.NotEqual(failing, SamplerKeys.Turns(d, M.Atlas, b));                  // reachable again another way: look now, not up to 60 s later
    }

    [Fact]
    public void Turns_SystemComesOn_LooksNow()
    {
        var d = T.Seeded();
        var b = Book(null, null);                                                    // off at the start: no route in use
        var off = SamplerKeys.Turns(d, M.Atlas, b);
        b.Report(M.Atlas, Two, Wifi, 3.0, clock.Now.AddSeconds(30));
        Assert.NotEqual(off, SamplerKeys.Turns(d, M.Atlas, b));
    }

    [Fact]
    public void InUse_ATurn_OrAnAppsProgramStillOnTheCard()
    {
        var h = new HubRules(clock, T.Seeded());
        var b = Book(0.2, 3.0);
        Assert.False(SamplerKeys.InUse(h.Snapshot(), M.Atlas, remembers: false, b));
        Assert.True(SamplerKeys.InUse(h.Snapshot(), M.Atlas, remembers: true, b));   // a program from an earlier turn: looked at often until it is gone
        h.Ask(T.Ask("Alpha", M.Atlas));
        Assert.True(SamplerKeys.InUse(h.Snapshot(), M.Atlas, remembers: false, b));
        Assert.False(SamplerKeys.InUse(h.Snapshot(), M.Bolt, remembers: false, b));
    }

    [Fact]
    public void InUse_RememberedProgram_SystemNotAnswering_NotLookedAtEvery5s()
    {
        var d = T.Seeded();
        var b = Book(0.2, null);
        b.Report(M.Atlas, Two, Cable, null, clock.Now.AddSeconds(10));
        Assert.False(SamplerKeys.InUse(d, M.Atlas, remembers: true, b));             // switched off with a model server loaded: no ssh try every few seconds
        b.Report(M.Atlas, Two, Cable, 0.2, clock.Now.AddSeconds(20));
        Assert.True(SamplerKeys.InUse(d, M.Atlas, remembers: true, b));
        Assert.True(SamplerKeys.InUse(d, Machine.Pc, remembers: true, b));           // This PC has no route: always "answers"
    }
}
