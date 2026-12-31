using Hub.Core;

namespace Hub.Core.Tests;

/// <summary>The app a machine is reserved for gets it when it asks, even from a higher-ranked holder.</summary>
public class ReservedTakeoverTests
{
    private readonly FakeClock clock = new();

    [Fact]
    public void ReservedApp_TakesOverFromHigherRankedHolder()
    {
        var h = new HubRules(clock, T.Seeded());
        var alpha = h.Ask(T.Ask("Alpha", M.Bolt));
        Assert.True(h.Reserve("Charlie", M.Bolt, 60, byUser: true).Ok);
        var v = h.Ask(T.Ask("Charlie", M.Bolt));
        Assert.True(v.Ok);
        Assert.Equal(30, v.WaitSec);   // Alpha's 20 s grace + the stop over ssh
        var g = h.Snapshot().Grants.Single(x => x.Id == alpha.Id);
        Assert.Equal((clock.Now.AddSeconds(20), "Charlie took over (reserved)"), (g.StopAt, g.StopWhy));
        Assert.True(h.CheckIn(alpha.Id!, null).Stop);
    }

    [Fact]
    public void WithoutReservation_LowerAppStillRefused()
    {
        var h = new HubRules(clock, T.Seeded());
        h.Ask(T.Ask("Alpha", M.Bolt));
        Assert.Equal("busy - Alpha has it", h.Ask(T.Ask("Charlie", M.Bolt)).Why);
    }
}
