using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Hub.Core;

namespace Hub.Core.Tests;

/// <summary>An app's settings page sets the day limit through the hub (POST /api/limit), and /state says whether a
/// grant can be force-stopped (its recipe lists something).</summary>
public sealed class LimitAndStateTests : IAsyncLifetime
{
    private readonly string dir = Directory.CreateTempSubdirectory("hub-limit-").FullName;
    private readonly FakeClock clock = new();
    private HubHttp ro = null!, rw = null!;
    private HttpClient roClient = null!, rwClient = null!;
    private string Limit => Path.Combine(dir, "limit.json");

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
        File.WriteAllText(Limit, "{\"apiDayMaxUsd\": 10}");
        int p1 = FreePort(), p2 = FreePort();
        ro = await HubHttp.Start(new HubRules(clock, T.Seeded()), _ => null, new ApiMoney(Limit, Path.Combine(dir, "s.json"), clock, true), p1);
        rw = await HubHttp.Start(new HubRules(clock, T.Seeded()), _ => null, new ApiMoney(Limit, Path.Combine(dir, "s.json"), clock, false), p2);
        roClient = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{p1}") };
        rwClient = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{p2}") };
    }

    public async Task DisposeAsync()
    {
        roClient.Dispose(); rwClient.Dispose();
        await ro.StopAsync(); await rw.StopAsync();
        Directory.Delete(dir, true);
    }

    private static async Task<(HttpStatusCode, JsonNode?)> Post(HttpClient c, string path, string json)
    {
        var r = await c.PostAsync(path, new StringContent(json, Encoding.UTF8, "application/json"));
        var t = await r.Content.ReadAsStringAsync();
        return (r.StatusCode, t.Length > 0 ? JsonNode.Parse(t) : null);
    }

    [Fact]
    public async Task Http_Limit_ReadOnly_400()
    {
        var (code, b) = await Post(roClient, "/api/limit", "{\"usd\":9,\"by\":\"a settings page\"}");
        Assert.Equal(HttpStatusCode.BadRequest, code);
        Assert.Equal("the limit is read-only here", (string)b!["why"]!);
    }

    [Fact]
    public async Task Http_Limit_Writable_Saves()
    {
        var (code, b) = await Post(rwClient, "/api/limit", "{\"usd\":9,\"by\":\"a settings page\"}");
        Assert.Equal(HttpStatusCode.OK, code);
        Assert.True((bool)b!["ok"]!);
        Assert.Equal(9m, (decimal)JsonNode.Parse(File.ReadAllText(Limit))!["apiDayMaxUsd"]!);
    }

    [Fact]
    public async Task Http_Limit_Bad_400()
    {
        var (code, _) = await Post(rwClient, "/api/limit", "{\"usd\":-1,\"by\":\"x\"}");
        Assert.Equal(HttpStatusCode.BadRequest, code);
    }

    [Fact]
    public void State_CanForceStop()
    {
        var h = new HubRules(clock, T.Seeded());
        h.Ask(T.Ask("Alpha", Machine.Pc, stop: new StopRecipe(new[] { 42 }, Array.Empty<string>())));
        h.Ask(T.Ask("Alpha", M.Bolt));
        var money = new ApiMoney(Limit, Path.Combine(dir, "s.json"), clock, true);
        var json = JsonNode.Parse(JsonSerializer.Serialize(StateView.Build(h.Snapshot(), _ => null, money.Today(), clock.Now), HubJson.Options))!;
        Assert.True((bool)json["machines"]!["pc"]!["grants"]![0]!["canForceStop"]!);
        Assert.False((bool)json["machines"]!["bolt"]!["grants"]![0]!["canForceStop"]!);
    }
}
