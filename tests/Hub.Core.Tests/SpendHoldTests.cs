using Hub.Core;

namespace Hub.Core.Tests;

/// <summary>Money set aside before a paid run (POST /api/hold): counts against today's limit until it is
/// removed or runs out.</summary>
public sealed class SpendHoldTests : IDisposable
{
    private readonly string dir = Directory.CreateTempSubdirectory("hub-holds-").FullName;
    private readonly FakeClock clock = new(new DateTimeOffset(new DateTime(2026, 12, 13, 12, 0, 0, DateTimeKind.Local)));
    private string Limit => Path.Combine(dir, "hub-settings.json");
    private string Ledger => Path.Combine(dir, "api-spend.json");
    private string Holds => Path.Combine(dir, "api-holds.json");
    public void Dispose() => Directory.Delete(dir, true);

    public SpendHoldTests()
    {
        File.WriteAllText(Limit, "{\"apiDayMaxUsd\": 10}");
        File.WriteAllText(Ledger, "{\"days\":{\"2026-12-12\":{\"calls\":[{\"id\":\"a\",\"costUsd\":2}]}}}");
    }

    private ApiMoney Money() => new(Limit, Ledger, clock, true, Holds);

    [Fact]
    public void Hold_WithinLeft_Granted()
    {
        var m = Money();
        var h = m.Hold("Alpha", 3, "batch job", 600);
        Assert.True(h.Ok);
        Assert.False(string.IsNullOrEmpty(h.Id));
        Assert.Equal(5m, h.LeftUsd);
        Assert.Equal(clock.Now.AddSeconds(600), h.Until);
        var t = m.Today();
        Assert.Equal((3m, 5m), (t.HeldUsd, t.LeftUsd));
        Assert.Equal(("Alpha", "batch job", 3m), (t.Holds[0].App, t.Holds[0].What, t.Holds[0].Usd));
    }

    [Fact]
    public void Hold_OverLeft_Refused()
    {
        var h = Money().Hold("Alpha", 8.5m, "big", 600);
        Assert.Equal((false, "only $8.00 left today"), (h.Ok, h.Why));
    }

    [Fact]
    public void Hold_Expired_NotCounted()
    {
        var m = Money();
        Assert.True(m.Hold("Alpha", 3, "x", 60).Ok);
        clock.Advance(TimeSpan.FromSeconds(61));
        Assert.Equal((0m, 8m), (m.Today().HeldUsd, m.Today().LeftUsd));
        Assert.Empty(m.Today().Holds);
    }

    [Fact]
    public void Unhold_Removes()
    {
        var m = Money();
        var h = m.Hold("Alpha", 3, "x", 600);
        Assert.True(m.Unhold(h.Id!));
        Assert.Equal(0m, m.Today().HeldUsd);
        Assert.False(m.Unhold("nope"));
    }

    [Fact]
    public void Hold_SpendUnreadable_Refused()
    {
        File.WriteAllText(Ledger, "{ nope");
        Assert.Equal("can't read today's spend - no hold", Money().Hold("Alpha", 1, "x", 600).Why);
    }

    [Fact]
    public void Hold_BadInput_Refused()
    {
        var m = Money();
        Assert.Equal("usd must be more than 0 and at most 100", m.Hold("Alpha", 0, "x", 600).Why);
        Assert.Equal("usd must be more than 0 and at most 100", m.Hold("Alpha", 101, "x", 600).Why);
        Assert.Equal("ttlSec must be 60 to 7200", m.Hold("Alpha", 1, "x", 59).Why);
        Assert.Equal("ttlSec must be 60 to 7200", m.Hold("Alpha", 1, "x", 7201).Why);
    }

    [Fact]
    public void Holds_SurviveRestart()
    {
        var m = Money();
        Assert.True(m.Hold("Alpha", 1, "short", 60).Ok);
        Assert.True(m.Hold("Bravo", 2, "long", 3600).Ok);
        clock.Advance(TimeSpan.FromSeconds(120));
        var again = Money();
        Assert.Equal(2m, again.Today().HeldUsd);
        Assert.Equal("Bravo", again.Today().Holds.Single().App);
    }

    [Fact]
    public void Spend_WithTheHoldId_SettlesTheHold()
    {
        // API.md: POST /api/spend's id is the hold id - the money then counts once, as spent, not also as held
        var m = Money();
        var h = m.Hold("Alpha", 3, "batch job", 600);
        Assert.True(m.Record("Alpha", 1.25m, "model", h.Id).Ok);
        var t = m.Today();
        Assert.Equal((3.25m, 0m, 6.75m), (t.SpentUsd, t.HeldUsd, t.LeftUsd));   // $2 spent earlier today (the fixture) + 1.25
        Assert.Empty(t.Holds);
    }
}
