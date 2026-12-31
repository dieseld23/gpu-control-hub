using System.Text.Json.Nodes;
using Hub.Core;

namespace Hub.Core.Tests;

public sealed class ApiMoneyTests : IDisposable
{
    private readonly string dir = Directory.CreateTempSubdirectory("hub-money-").FullName;
    private readonly FakeClock clock = new(new DateTimeOffset(new DateTime(2026, 12, 13, 12, 0, 0, DateTimeKind.Local)));
    private string Limit => Path.Combine(dir, "hub-settings.json");
    private string Ledger => Path.Combine(dir, "api-spend.json");
    public void Dispose() => Directory.Delete(dir, true);
    private ApiMoney Money(bool readOnly = true) => new(Limit, Ledger, clock, readOnly);

    private void WriteLedger(string json) => File.WriteAllText(Ledger, json);

    [Fact]
    public void MoneyDay_Before23_IsYesterday() => Assert.Equal("2026-12-12", ApiMoney.MoneyDay(new DateTime(2026, 12, 13, 22, 59, 0)));

    [Fact]
    public void MoneyDay_At23_IsToday() => Assert.Equal("2026-12-13", ApiMoney.MoneyDay(new DateTime(2026, 12, 13, 23, 0, 0)));

    [Fact]
    public void Today_SumsAllKindsIgnoresNegatives()
    {
        File.WriteAllText(Limit, "{\"apiDayMaxUsd\": 10}");
        WriteLedger("{\"days\":{\"2026-12-12\":{\"calls\":[{\"id\":\"a\",\"kind\":\"echo-bg\",\"costUsd\":1.25},{\"id\":\"b\",\"kind\":\"bravo\",\"costUsd\":2},{\"id\":\"c\",\"costUsd\":-5},{\"id\":\"d\",\"costUsd\":\"x\"}]},\"2026-12-11\":{\"calls\":[{\"id\":\"e\",\"costUsd\":9}]}}}");
        var t = Money().Today();
        Assert.Equal(("2026-12-12", 10m, 3.25m, 6.75m), (t.Day, t.LimitUsd, t.SpentUsd, t.LeftUsd));
    }

    [Fact]
    public void Today_LimitCutToCents()
    {
        File.WriteAllText(Limit, "{\"apiDayMaxUsd\": 12.345}");
        Assert.Equal(12.34m, Money().Today().LimitUsd);
    }

    [Fact]
    public void Today_BadLimitFile_Zero()
    {
        File.WriteAllText(Limit, "{\"apiDayMaxUsd\": 500}");
        var t = Money().Today();
        Assert.Equal(0m, t.LimitUsd);
        Assert.NotNull(t.Problem);
    }

    [Fact]
    public void Today_DamagedLedger_SpentNull()
    {
        File.WriteAllText(Limit, "{\"apiDayMaxUsd\": 10}");
        WriteLedger("{ nope");
        var t = Money().Today();
        Assert.Null(t.SpentUsd);
        Assert.Null(t.LeftUsd);
        Assert.Contains("damaged", t.Problem);
    }

    [Fact]
    public void Record_AppendsUnderLock()
    {
        var r = Money().Record("Bravo", 0.42m, "a chat", "id-1");
        Assert.True(r.Ok);
        Assert.False(File.Exists(Ledger + ".lock"));
        var call = JsonNode.Parse(File.ReadAllText(Ledger))!["days"]!["2026-12-12"]!["calls"]![0]!;
        Assert.Equal(("id-1", "hub2", "Bravo", "a chat", 0.42m), ((string)call["id"]!, (string)call["kind"]!, (string)call["app"]!, (string)call["what"]!, (decimal)call["costUsd"]!));
        Assert.Equal(0.42m, Money().Today().SpentUsd);
    }

    [Fact]
    public void Record_StaleLockRemoved()
    {
        File.WriteAllText(Ledger + ".lock", "");
        File.SetLastWriteTime(Ledger + ".lock", DateTime.Now.AddMinutes(-3));
        Assert.True(Money().Record("Delta", 1m, "x", null).Ok);
    }

    [Fact]
    public void Record_BusyLock_FailsAfter3s()
    {
        File.WriteAllText(Ledger + ".lock", "");
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var r = Money().Record("Delta", 1m, "x", null);
        Assert.False(r.Ok);
        Assert.InRange(sw.Elapsed.TotalSeconds, 2.5, 6);
        Assert.Contains("busy", r.Why);
    }

    [Fact]
    public void Record_DamagedLedger_NeverWritten()
    {
        WriteLedger("{ nope");
        var r = Money().Record("Delta", 1m, "x", null);
        Assert.False(r.Ok);
        Assert.Equal("{ nope", File.ReadAllText(Ledger));
    }

    [Fact]
    public void Record_Keeps62Days()
    {
        var days = new JsonObject();
        for (var i = 0; i < 70; i++) days[new DateTime(2026, 9, 1).AddDays(i).ToString("yyyy-MM-dd")] = new JsonObject { ["calls"] = new JsonArray() };
        WriteLedger(new JsonObject { ["days"] = days }.ToJsonString());
        Money().Record("Delta", 1m, "x", null);
        var kept = JsonNode.Parse(File.ReadAllText(Ledger))!["days"]!.AsObject().Select(kv => kv.Key).OrderBy(k => k).ToList();
        Assert.Equal(62, kept.Count);
        Assert.Equal("2026-12-12", kept.Last());
    }

    [Fact]
    public void Record_BadAmount_Refused()
    {
        Assert.False(Money().Record("Delta", -1m, "x", null).Ok);
        Assert.False(Money().Record("Delta", 101m, "x", null).Ok);
    }

    [Fact]
    public void SetLimit_ReadOnly_Refused()
    {
        File.WriteAllText(Limit, "{\"apiDayMaxUsd\": 10}");
        var r = Money(readOnly: true).SetLimit(12m, "hub app");
        Assert.False(r.Ok);
        Assert.Equal("{\"apiDayMaxUsd\": 10}", File.ReadAllText(Limit));
    }

    [Fact]
    public void SetLimit_Writable_Saves()
    {
        Assert.True(Money(readOnly: false).SetLimit(12.345m, "hub app").Ok);
        Assert.Equal(12.34m, Money().Today().LimitUsd);
    }
}
