using Hub.Core;

namespace Hub.Core.Tests;

/// <summary>The Claude API credit the user has left: the user enters the balance and its expiry date, and the hub takes off
/// what the apps spend from then on - nothing on this PC can see the real balance.</summary>
public sealed class ApiCreditsTests : IDisposable
{
    private readonly string dir = Directory.CreateTempSubdirectory("hub-credits-").FullName;
    private readonly FakeClock clock = new(new DateTimeOffset(new DateTime(2026, 12, 13, 12, 0, 0, DateTimeKind.Local)));
    private string Ledger => Path.Combine(dir, "api-spend.json");
    private string File1 => Path.Combine(dir, "api-credits.json");
    public void Dispose() => Directory.Delete(dir, true);
    private ApiCredits Credits() => new(File1, new ApiMoney(Path.Combine(dir, "hub-settings.json"), Ledger, clock, true), clock);
    private static string At(DateTimeOffset t) => t.ToString("o");

    [Fact]
    public void NotEntered_NoView() => Assert.Null(Credits().View());

    [Fact]
    public void Left_IsTheEnteredAmountLessWhatWasSpentSince()
    {
        var c = Credits();
        Assert.Equal((true, (string?)null), c.Set(250m, new DateOnly(2027, 1, 31)));
        var before = At(clock.Now.AddHours(-1));
        var after1 = At(clock.Now.AddMinutes(10));
        var after2 = At(clock.Now.AddHours(12));   // the next money day (after 23:00)
        File.WriteAllText(Ledger, """
            {"days":{"2026-12-12":{"calls":[{"at":"BEFORE","costUsd":5},{"at":"AFTER1","costUsd":2.5}]},
                     "2026-12-13":{"calls":[{"at":"AFTER2","costUsd":1.25},{"costUsd":9}]}}}
            """.Replace("BEFORE", before).Replace("AFTER1", after1).Replace("AFTER2", after2));
        clock.Advance(TimeSpan.FromHours(13));   // 01:00 on 12-14
        var v = Credits().View()!;   // read back from the file
        Assert.Equal(250m, v.EnteredUsd);
        Assert.Equal(3.75m, v.UsedUsd);    // only calls at or after the entry (a call without a time is not counted)
        Assert.Equal(246.25m, v.LeftUsd);
        Assert.Equal(new DateOnly(2027, 1, 31), v.Expires);
        Assert.Equal(49, v.DaysLeft);      // Dec 14 .. Jan 31, today counted
        Assert.Equal(5.02m, v.PerDayUsd);  // 246.25 / 49, cut to cents
        Assert.False(v.Expired);
        Assert.Null(v.Problem);
    }

    [Fact]
    public void Expired_AfterTheDate()
    {
        var c = Credits();
        c.Set(50m, new DateOnly(2026, 12, 13));
        Assert.Equal(1, c.View()!.DaysLeft);
        clock.Advance(TimeSpan.FromDays(1));
        var v = c.View()!;
        Assert.True(v.Expired);
        Assert.Equal((0, 0m), (v.DaysLeft, v.PerDayUsd));
    }

    [Fact]
    public void Set_Checks_AndEnteringAgainStartsOver()
    {
        var c = Credits();
        Assert.Equal((false, "the amount must be $0 to $100000"), c.Set(-1m, new DateOnly(2027, 1, 31)));
        Assert.Equal((false, "that date has passed"), c.Set(10m, new DateOnly(2026, 12, 12)));
        c.Set(250m, new DateOnly(2027, 1, 31));
        File.WriteAllText(Ledger, """{"days":{"2026-12-13":{"calls":[{"at":"AT","costUsd":4}]}}}""".Replace("AT", At(clock.Now.AddMinutes(5))));
        clock.Advance(TimeSpan.FromMinutes(10));
        Assert.Equal(246m, c.View()!.LeftUsd);
        c.Set(90m, new DateOnly(2026, 12, 30));   // the user read the console again
        var v = c.View()!;
        Assert.Equal((90m, 0m, 90m, new DateOnly(2026, 12, 30)), (v.EnteredUsd, v.UsedUsd, v.LeftUsd, v.Expires));
        Assert.True(c.Clear());
        Assert.Null(c.View());
    }

    [Fact]
    public void UnreadableSpendRecord_SaysSo_AndShowsTheEnteredAmount()
    {
        var c = Credits();
        c.Set(20m, new DateOnly(2027, 1, 31));
        File.WriteAllText(Ledger, "{not json");
        var v = c.View()!;
        Assert.Equal(20m, v.LeftUsd);
        Assert.NotNull(v.Problem);
    }
    // ---- what the user types in the Enter credit dialog (plain text: dates and amounts typed as people write them) ----

    [Theory]
    [InlineData("$250", 250)]
    [InlineData("250.75", 250.75)]
    [InlineData(" $1,234.5 ", 1234.5)]
    [InlineData("0", 0)]
    public void ParseUsd_Accepts(string text, double want) => Assert.Equal((decimal)want, ApiCredits.ParseUsd(text));

    [Theory]
    [InlineData("")]
    [InlineData("abc")]
    [InlineData("-5")]
    [InlineData("$")]
    public void ParseUsd_Refuses(string text) => Assert.Null(ApiCredits.ParseUsd(text));

    [Theory]
    [InlineData("Jan 31")]
    [InlineData("jan 31")]
    [InlineData("January 31")]
    [InlineData("Jan 31st")]
    [InlineData("31 Jan")]
    [InlineData("1/31")]
    [InlineData("1/31/2027")]
    [InlineData("1/31/27")]
    [InlineData("Jan 31, 2027")]
    [InlineData("2027-01-31")]
    public void ParseExpiry_Jan31(string text) =>
        Assert.Equal(new DateOnly(2027, 1, 31), ApiCredits.ParseExpiry(text, new DateOnly(2026, 12, 13)));

    [Fact]
    public void ParseExpiry_NoYear_PassedDateMeansNextYear_TodayStaysToday()
    {
        var today = new DateOnly(2026, 12, 13);
        Assert.Equal(new DateOnly(2027, 1, 5), ApiCredits.ParseExpiry("Jan 5", today));
        Assert.Equal(new DateOnly(2027, 1, 5), ApiCredits.ParseExpiry("1/5", today));
        Assert.Equal(today, ApiCredits.ParseExpiry("Dec 13", today));
    }

    [Theory]
    [InlineData("")]
    [InlineData("soon")]
    [InlineData("13/45")]
    [InlineData("Dec 32")]
    public void ParseExpiry_Refuses(string text) => Assert.Null(ApiCredits.ParseExpiry(text, new DateOnly(2026, 12, 13)));
}

