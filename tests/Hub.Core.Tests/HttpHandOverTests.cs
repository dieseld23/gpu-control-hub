using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using Hub.Core;

namespace Hub.Core.Tests;

/// <summary>Over HTTP: when the app that took a machine over may start, how often to check in, and stopping the hub while
/// an app waits.</summary>
public sealed class HttpHandOverTests : IAsyncLifetime
{
    private readonly string dir = Directory.CreateTempSubdirectory("hub-handover-").FullName;
    private readonly FakeClock clock = new();
    private HubRules rules = null!;
    private HubHttp http = null!;
    private HttpClient client = null!;
    private bool stopped;

    private static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var p = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return p;
    }

    public async Task InitializeAsync()
    {
        var port = FreePort();
        File.WriteAllText(Path.Combine(dir, "limit.json"), "{\"apiDayMaxUsd\": 10}");
        rules = new HubRules(clock, T.Seeded());
        var money = new ApiMoney(Path.Combine(dir, "limit.json"), Path.Combine(dir, "spend.json"), clock, true);
        http = await HubHttp.Start(rules, _ => null, money, port);
        client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
    }

    public async Task DisposeAsync()
    {
        client.Dispose();
        if (!stopped) await http.StopAsync();
        Directory.Delete(dir, true);
    }

    private async Task<JsonNode> Post(string path, string json)
    {
        var r = await client.PostAsync(path, new StringContent(json, Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        return JsonNode.Parse(await r.Content.ReadAsStringAsync())!;
    }

    private static string Ask(string app, bool wait = false) => $"{{\"app\":\"{app}\",\"machine\":\"pc\",\"detail\":\"x\"{(wait ? ",\"wait\":true" : "")}}}";

    [Fact]
    public async Task Ask_TakeOver_SaysTheWaitIsLive_AndToCheckInEvery10s()
    {
        await Post("/ask", Ask("Delta"));
        var b = await Post("/ask", Ask("Alpha"));
        Assert.True((bool)b["ok"]!);
        Assert.Equal(23, (int)b["waitSec"]!);
        Assert.True((bool)b["liveWait"]!);      // POST /wait with the id answers the moment the work may start
        Assert.Equal(10, (int)b["checkInSec"]!);
    }

    [Fact]
    public async Task Wait_AfterTakeOver_AnswersWhenTheOldHolderIsGone()
    {
        var delta = (string)(await Post("/ask", Ask("Delta")))["id"]!;
        var alpha = (string)(await Post("/ask", Ask("Alpha")))["id"]!;
        var t = Post("/wait", $"{{\"id\":\"{alpha}\"}}");
        await Task.Delay(300);
        Assert.False(t.IsCompleted);            // Delta has 20 s to wrap up: not yet
        rules.Done(delta);                      // it wrapped up at once
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var b = await t;
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(1.5));
        Assert.True((bool)b["ok"]!);
        Assert.False((bool)b["waiting"]!);
        Assert.Equal(0, (int)b["waitSec"]!);
        Assert.Equal("pc", (string)b["machine"]!);
    }

    [Fact]
    public async Task Wait_AfterTakeOver_HoldRunsOut_SaysTheTimeLeft()
    {
        http.WaitHoldSec = 1;
        await Post("/ask", Ask("Delta"));
        var alpha = (string)(await Post("/ask", Ask("Alpha")))["id"]!;
        var b = await Post("/wait", $"{{\"id\":\"{alpha}\"}}");
        Assert.True((bool)b["ok"]!);
        Assert.Equal(23, (int)b["waitSec"]!);   // the test clock stands still: the whole estimate is left
    }

    [Fact]
    public async Task Stop_WhileAnAppWaits_EndsWithinSeconds()
    {
        await Post("/ask", Ask("Alpha"));
        var w = (string)(await Post("/ask", Ask("Bravo", wait: true)))["id"]!;
        var t = client.PostAsync("/wait", new StringContent($"{{\"id\":\"{w}\"}}", Encoding.UTF8, "application/json"));
        await Task.Delay(300);
        Assert.False(t.IsCompleted);            // held for up to 25 s
        var sw = System.Diagnostics.Stopwatch.StartNew();
        stopped = true;
        await http.StopAsync();
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(3), $"stopping took {sw.Elapsed.TotalSeconds:0.0} s");
        // the waiting app got its answer (still waiting) instead of a cut connection
        var r = await t;
        var b = JsonNode.Parse(await r.Content.ReadAsStringAsync())!;
        Assert.True((bool)b["waiting"]!);
    }

    [Fact]
    public async Task Wait_ATurnBeingStopped_AnswersAtOnce_WithStop()
    {
        await Post("/ask", Ask("Delta"));
        var bravo = (string)(await Post("/ask", Ask("Bravo")))["id"]!;
        await Post("/ask", Ask("Alpha"));
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var b = await Post("/wait", $"{{\"id\":\"{bravo}\"}}");
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(1.5));    // not held: it must hear this now
        Assert.True((bool)b["stop"]!);
        Assert.Equal("Alpha took over", (string)b["why"]!);
    }

    [Fact]
    public async Task Checkin_SaysHowOftenToCheckIn_LikeEveryAnswer()
    {
        var id = (string)(await Post("/ask", Ask("Alpha")))["id"]!;
        var b = await Post("/checkin", $"{{\"id\":\"{id}\"}}");
        Assert.Equal(HubHttp.CheckInSec, (int)b["checkInSec"]!);
    }
}
