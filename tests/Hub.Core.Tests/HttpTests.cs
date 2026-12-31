using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using Hub.Core;

namespace Hub.Core.Tests;

public sealed class HttpTests : IAsyncLifetime
{
    private readonly string dir = Directory.CreateTempSubdirectory("hub-http-").FullName;
    private readonly FakeClock clock = new();
    private readonly FakeNames names = new();
    private HubRules rules = null!;
    private HubHttp http = null!;
    private int port;
    private HttpClient client = null!;

    public async Task InitializeAsync()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        File.WriteAllText(Path.Combine(dir, "limit.json"), "{\"apiDayMaxUsd\": 10}");
        rules = new HubRules(clock, T.Seeded(), (m, r) => RecipeCheck.Check(m, r, names, 777));
        var money = new ApiMoney(Path.Combine(dir, "limit.json"), Path.Combine(dir, "spend.json"), clock, true);
        http = await HubHttp.Start(rules, _ => null, money, port);
        client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
    }

    public async Task DisposeAsync()
    {
        client.Dispose();
        await http.StopAsync();
        Directory.Delete(dir, true);
    }

    private async Task<(HttpStatusCode Code, JsonNode? Body)> Post(string path, string json)
    {
        var r = await client.PostAsync(path, new StringContent(json, Encoding.UTF8, "application/json"));
        var text = await r.Content.ReadAsStringAsync();
        return (r.StatusCode, text.Length > 0 ? JsonNode.Parse(text) : null);
    }

    private async Task<(HttpStatusCode Code, JsonNode? Body)> Get(string path)
    {
        var r = await client.GetAsync(path);
        var text = await r.Content.ReadAsStringAsync();
        return (r.StatusCode, text.Length > 0 ? JsonNode.Parse(text) : null);
    }

    [Fact]
    public async Task Systems_Shape()
    {
        Assert.True((bool)(await Post("/cablelinks", "{\"label\":\"Cable\",\"a\":\"pc\",\"addressA\":\"198.51.100.1\",\"b\":\"atlas\",\"addressB\":\"198.51.100.2\",\"isNew\":true}")).Body!["ok"]!);
        var (code, b) = await Get("/systems");
        Assert.Equal(HttpStatusCode.OK, code);
        var atlas = b!["systems"]!.AsArray().Single(s => (string)s!["key"]! == "atlas")!;
        Assert.Equal("192.0.2.26", (string)atlas["address"]!);
        Assert.Equal("Network", (string)atlas["via"]!);
        Assert.Equal("user", (string)atlas["user"]!);
        var net = atlas["networks"]!.AsArray().Single()!;
        Assert.Equal(("Network", "192.0.2.26"), ((string)net["label"]!, (string)net["address"]!));
        Assert.Null(net["up"]);
        var link = b["cableLinks"]!.AsArray().Single()!;
        Assert.Equal(("pc", "198.51.100.1", "atlas", "198.51.100.2"), ((string)link["a"]!["machine"]!, (string)link["a"]!["address"]!, (string)link["b"]!["machine"]!, (string)link["b"]!["address"]!));
        Assert.Matches("^[0-9a-f]{12}$", (string)link["id"]!);
    }

    [Fact]
    public async Task Address_200_And_400()
    {
        var (code, b) = await Get("/address?target=atlas");
        Assert.Equal(HttpStatusCode.OK, code);
        Assert.Equal((true, "192.0.2.26", "Network"), ((bool)b!["ok"]!, (string)b["address"]!, (string)b["via"]!));
        Assert.Equal("192.0.2.22", (string)(await Get("/address?target=bolt&from=atlas")).Body!["address"]!);
        foreach (var bad in new[] { "/address?target=nope", "/address?target=pc", "/address?target=atlas&from=atlas", "/address", "/address?target=atlas&from=nope" })
        {
            var (c, e) = await Get(bad);
            Assert.Equal(HttpStatusCode.BadRequest, c);
            Assert.False((bool)e!["ok"]!);
            Assert.False(string.IsNullOrWhiteSpace((string?)e["why"]));
        }
    }

    [Fact]
    public async Task Systems_PostWithNetworks_And_OldBody()
    {
        var (_, b) = await Post("/systems", "{\"key\":\"atlas\",\"name\":\"Atlas\",\"user\":\"user\",\"networks\":[{\"label\":\"Ethernet\",\"address\":\"192.0.2.26\"},{\"label\":\"Wi-Fi\",\"address\":\"192.0.2.27\"}],\"isNew\":false}");
        Assert.True((bool)b!["ok"]!, b.ToJsonString());
        var nets = rules.Systems().Single(s => s.Key == "atlas").Networks!;
        Assert.Equal(new[] { "Ethernet", "Wi-Fi" }, nets.Select(n => n.Label));
        var (_, old) = await Post("/systems", "{\"key\":\"bolt\",\"name\":\"Bolt\",\"address\":\"192.0.2.23\",\"user\":\"bolt\",\"isNew\":false}");
        Assert.True((bool)old!["ok"]!);
        Assert.Equal("192.0.2.23", rules.Systems().Single(s => s.Key == "bolt").Address);
    }

    [Fact]
    public async Task CableLinks_AddAndRemove()
    {
        var (_, b) = await Post("/cablelinks", "{\"label\":\"Cable 3\",\"a\":\"atlas\",\"addressA\":\"203.0.113.1\",\"b\":\"bolt\",\"addressB\":\"203.0.113.2\",\"isNew\":true}");
        Assert.True((bool)b!["ok"]!);
        var id = rules.CableLinks().Single().Id;
        var (_, dup) = await Post("/cablelinks", "{\"label\":\"Cable 4\",\"a\":\"bolt\",\"addressA\":\"203.0.113.5\",\"b\":\"atlas\",\"addressB\":\"203.0.113.6\",\"isNew\":true}");
        Assert.False((bool)dup!["ok"]!);
        Assert.Equal(HttpStatusCode.BadRequest, (await Post("/cablelinks", "{\"label\":\"X\",\"a\":\"mac\",\"addressA\":\"203.0.113.1\",\"b\":\"bolt\",\"addressB\":\"203.0.113.2\",\"isNew\":true}")).Code);
        Assert.True((bool)(await Post("/cablelinks/remove", "{\"id\":\"" + id + "\"}")).Body!["ok"]!);
        Assert.Empty(rules.CableLinks());
    }

    [Fact]
    public async Task Ask_Machines_AllOrNone()
    {
        var (_, b) = await Post("/ask", "{\"app\":\"Bravo\",\"detail\":\"split\",\"machines\":[\"atlas\",\"bolt\"],\"stops\":{\"atlas\":{\"pids\":[],\"units\":[\"split.service\"]}}}");
        Assert.True((bool)b!["ok"]!, b.ToJsonString());
        var id = (string)b["id"]!;
        var g = rules.Snapshot().Grants;
        Assert.Equal(new[] { "atlas", "bolt" }, g.Select(x => x.Machine.Key));
        Assert.All(g, x => Assert.Equal(id, x.Group));
        Assert.Equal(new[] { "split.service" }, g.Single(x => x.Machine == M.Atlas).Stop.Units);
        var (_, no) = await Post("/ask", "{\"app\":\"Charlie\",\"detail\":\"split\",\"machines\":[\"pc\",\"bolt\"]}");
        Assert.False((bool)no!["ok"]!);
        Assert.Equal("Bolt: busy - Bravo has it", (string)no["why"]!);
        Assert.Equal(2, rules.Snapshot().Grants.Count);
        var (_, one) = await Post("/ask", "{\"app\":\"Charlie\",\"detail\":\"chat\",\"machines\":[\"pc\"]}");
        Assert.True((bool)one!["ok"]!);
        Assert.Null(rules.Snapshot().Grants.Single(x => x.App == "Charlie").Group);
        Assert.True((bool)(await Post("/done", "{\"id\":\"" + id + "\"}")).Body!["ok"]!);
        Assert.Single(rules.Snapshot().Grants);
    }

    private const string AlphaAsk = "{\"app\":\"Alpha\",\"detail\":\"chat\",\"machine\":\"pc\",\"stop\":{\"pids\":[],\"units\":[]}}";

    [Fact]
    public async Task Ask_Granted_200()
    {
        var (code, b) = await Post("/ask", AlphaAsk);
        Assert.Equal(HttpStatusCode.OK, code);
        Assert.True((bool)b!["ok"]!);
        Assert.Equal(12, ((string)b["id"]!).Length);
        Assert.Equal(HubHttp.CheckInSec, (int)b["checkInSec"]!);
    }

    [Fact]
    public async Task Http_Ask_OnlyIfFree()
    {
        await Post("/ask", "{\"app\":\"Bravo\",\"detail\":\"code\",\"machine\":\"bolt\"}");
        var (code, b) = await Post("/ask", "{\"app\":\"Alpha\",\"detail\":\"x\",\"machine\":\"bolt\",\"onlyIfFree\":true}");
        Assert.Equal(HttpStatusCode.OK, code);
        Assert.False((bool)b!["ok"]!);
        Assert.Equal("Bravo", (string)b["busy"]!);
    }

    private static JsonNode? GrantIn(JsonNode? state, string id)
    {
        if (state is JsonObject o)
        {
            if (o["id"] is JsonValue v && v.TryGetValue<string>(out var s) && s == id && o.ContainsKey("app")) return o;
            foreach (var kv in o) if (GrantIn(kv.Value, id) is { } f) return f;
        }
        if (state is JsonArray a) foreach (var x in a) if (GrantIn(x, id) is { } f) return f;
        return null;
    }

    [Fact]
    public async Task Http_Report_AskAndCheckIn_StateShowsIt()
    {
        var (_, a) = await Post("/ask", "{\"app\":\"Bravo\",\"detail\":\"scene build\",\"machine\":\"bolt\",\"progress\":\"frame 1/120\",\"etaSec\":1800,\"next\":[{\"detail\":\"render\",\"sec\":1200},{\"detail\":\"upscale\"}]}");
        var id = (string)a!["id"]!;
        var g = GrantIn((await Get("/state")).Body, id)!;
        Assert.Equal("frame 1/120", (string)g["progress"]!);
        Assert.Equal(clock.Now.AddSeconds(1800), (DateTimeOffset)g["doneBy"]!);
        Assert.Equal(2, g["next"]!.AsArray().Count);
        Assert.Equal("render", (string)g["next"]![0]!["detail"]!);
        Assert.Equal(1200, (int)g["next"]![0]!["sec"]!);
        Assert.Null(g["next"]![1]!["sec"]);
        Assert.True((bool)(await Post("/checkin", $"{{\"id\":\"{id}\",\"progress\":\"frame 40/120\"}}")).Body!["ok"]!);
        g = GrantIn((await Get("/state")).Body, id)!;
        Assert.Equal("frame 40/120", (string)g["progress"]!);
        Assert.Equal(2, g["next"]!.AsArray().Count);
    }

    [Theory]
    [InlineData("\"progress\":\"XXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXX\"")]
    [InlineData("\"etaSec\":-1")]
    [InlineData("\"etaSec\":604801")]
    [InlineData("\"next\":[{\"detail\":\"a\"},{\"detail\":\"b\"},{\"detail\":\"c\"},{\"detail\":\"d\"},{\"detail\":\"e\"},{\"detail\":\"f\"}]")]
    [InlineData("\"next\":[{\"detail\":\"\"}]")]
    [InlineData("\"next\":[{\"detail\":\"a\",\"sec\":-5}]")]
    public async Task Http_Report_BadValues_400(string field)
    {
        Assert.Equal(HttpStatusCode.BadRequest, (await Post("/ask", "{\"app\":\"Bravo\",\"detail\":\"x\",\"machine\":\"bolt\"," + field + "}")).Code);
        var id = (string)(await Post("/ask", "{\"app\":\"Bravo\",\"detail\":\"x\",\"machine\":\"atlas\"}")).Body!["id"]!;
        Assert.Equal(HttpStatusCode.BadRequest, (await Post("/checkin", $"{{\"id\":\"{id}\"," + field + "}")).Code);
    }

    [Fact]
    public async Task Http_Busy_CarriesTheHoldersReport()
    {
        await Post("/ask", "{\"app\":\"Bravo\",\"detail\":\"code\",\"machine\":\"bolt\",\"etaSec\":600,\"next\":[{\"detail\":\"render\",\"sec\":1200}]}");
        var (_, b) = await Post("/ask", "{\"app\":\"Alpha\",\"detail\":\"x\",\"machine\":\"bolt\",\"onlyIfFree\":true}");
        Assert.False((bool)b!["ok"]!);
        Assert.Equal(clock.Now.AddSeconds(600), (DateTimeOffset)b["holderDoneBy"]!);
        Assert.Equal(1, (int)b["holderNext"]!);
        Assert.Equal(1200, (int)b["holderNextSec"]!);
        Assert.StartsWith("busy - Bravo has it (done about ", (string)b["why"]!);
    }

    [Fact]
    public async Task Http_Uses_AskStoresTheNeed_StateShowsIt()
    {
        var id = (string)(await Post("/ask", "{\"app\":\"Bravo\",\"detail\":\"build\",\"machine\":\"bolt\",\"uses\":\"cpu\",\"ramGb\":20}")).Body!["id"]!;
        var g = GrantIn((await Get("/state")).Body, id)!;
        Assert.Equal(("cpu", "cpu", 20.0), ((string)g["uses"]!, (string)g["sharesPart"]!, (double)g["ramGb"]!));
        Assert.Null(g["vramGb"]);
        var whole = (string)(await Post("/ask", "{\"app\":\"Bravo\",\"detail\":\"x\",\"machine\":\"atlas\",\"uses\":\"gpu\",\"vramGb\":4}")).Body!["id"]!;
        Assert.Equal("all", (string)GrantIn((await Get("/state")).Body, whole)!["sharesPart"]!);   // gpu without ramGb: the whole machine
    }

    [Theory]
    [InlineData("\"uses\":\"tpu\"")]
    [InlineData("\"uses\":\"cpu\",\"ramGb\":-1")]
    [InlineData("\"uses\":\"gpu\",\"vramGb\":2000,\"ramGb\":4")]
    public async Task Http_Uses_BadValues_400(string field) =>
        Assert.Equal(HttpStatusCode.BadRequest, (await Post("/ask", "{\"app\":\"Bravo\",\"detail\":\"x\",\"machine\":\"bolt\"," + field + "}")).Code);

    [Fact]
    public async Task Http_By_StateShowsWhoRunsIt()
    {
        var id = (string)(await Post("/ask", "{\"app\":\"Bravo\",\"detail\":\"smoke test\",\"machine\":\"bolt\",\"by\":\"lab session\"}")).Body!["id"]!;
        Assert.Equal("lab session", (string)GrantIn((await Get("/state")).Body, id)!["by"]!);
        Assert.Equal(HttpStatusCode.BadRequest, (await Post("/ask", "{\"app\":\"Bravo\",\"detail\":\"x\",\"machine\":\"atlas\",\"by\":\"" + new string('y', 41) + "\"}")).Code);
    }

    [Fact]
    public async Task Http_Hold_RoundTrip()
    {
        var (code, b) = await Post("/api/hold", "{\"app\":\"Alpha\",\"usd\":3,\"what\":\"batch\",\"ttlSec\":600}");
        Assert.Equal(HttpStatusCode.OK, code);
        Assert.True((bool)b!["ok"]!);
        Assert.Equal(7m, (decimal)b["leftUsd"]!);
        var (_, no) = await Post("/api/hold", "{\"app\":\"Alpha\",\"usd\":9,\"what\":\"big\",\"ttlSec\":600}");
        Assert.False((bool)no!["ok"]!);
        Assert.Equal((0m, 3m, 10m), ((decimal)no["spentUsd"]!, (decimal)no["heldUsd"]!, (decimal)no["limitUsd"]!));
        var del = await client.DeleteAsync($"/api/hold/{(string)b["id"]!}");
        Assert.True((bool)JsonNode.Parse(await del.Content.ReadAsStringAsync())!["ok"]!);
    }

    [Fact]
    public async Task Ask_Busy_200WithWhy()
    {
        await Post("/ask", AlphaAsk);
        var (code, b) = await Post("/ask", AlphaAsk.Replace("Alpha", "Delta"));
        Assert.Equal(HttpStatusCode.OK, code);
        Assert.Equal(("busy - Alpha has it", "Alpha"), ((string)b!["why"]!, (string)b["busy"]!));
    }

    [Fact]
    public async Task Ask_BadMachine_400() => Assert.Equal(HttpStatusCode.BadRequest, (await Post("/ask", AlphaAsk.Replace("\"pc\"", "\"mac\""))).Code);

    [Fact]
    public async Task Ask_LongApp_400() => Assert.Equal(HttpStatusCode.BadRequest, (await Post("/ask", AlphaAsk.Replace("Alpha", new string('x', 41)))).Code);

    [Fact]
    public async Task Ask_ProtectedPid_200Refused()
    {
        names.Pc[500] = "explorer.exe";
        var (_, b) = await Post("/ask", AlphaAsk.Replace("\"pids\":[]", "\"pids\":[500]"));
        Assert.False((bool)b!["ok"]!);
        Assert.Equal("explorer.exe is protected", (string)b["why"]!);
    }

    [Fact]
    public async Task Origin_403()
    {
        var req = new HttpRequestMessage(HttpMethod.Get, "/state");
        req.Headers.Add("Origin", "http://example.com");
        Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(req)).StatusCode);
    }

    [Fact]
    public async Task WrongHost_403()
    {
        var req = new HttpRequestMessage(HttpMethod.Get, "/state");
        req.Headers.Host = $"example.com:{port}";
        Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(req)).StatusCode);
    }

    [Fact]
    public async Task BigBody_413() => Assert.Equal(HttpStatusCode.RequestEntityTooLarge, (await Post("/ask", "{\"app\":\"" + new string('x', 70_000) + "\"}")).Code);

    [Fact]
    public async Task MalformedJson_400() => Assert.Equal(HttpStatusCode.BadRequest, (await Post("/ask", "{ nope")).Code);

    [Fact]
    public async Task CheckIn_UnknownId_AskAgain()
    {
        var (_, b) = await Post("/checkin", "{\"id\":\"000000000000\"}");
        Assert.True((bool)b!["askAgain"]!);
    }

    [Fact]
    public async Task CheckIn_ProtectedNewStop_400()
    {
        names.Pc[500] = "explorer.exe";
        var id = (string)(await Post("/ask", AlphaAsk)).Body!["id"]!;
        var (code, b) = await Post("/checkin", "{\"id\":\"" + id + "\",\"stop\":{\"pids\":[500]}}");
        Assert.Equal(HttpStatusCode.BadRequest, code);
        Assert.Equal("explorer.exe is protected", (string)b!["why"]!);
    }

    [Fact]
    public async Task Done_RemovesGrant()
    {
        var id = (string)(await Post("/ask", AlphaAsk)).Body!["id"]!;
        Assert.True((bool)(await Post("/done", "{\"id\":\"" + id + "\"}")).Body!["ok"]!);
        Assert.Empty(rules.Snapshot().Grants);
    }

    [Fact]
    public async Task Reserve_ThenOtherAsk_Refused()
    {
        Assert.True((bool)(await Post("/reserve", "{\"app\":\"Bravo\",\"machine\":\"atlas\",\"minutes\":60}")).Body!["ok"]!);
        var (_, b) = await Post("/ask", AlphaAsk.Replace("\"pc\"", "\"atlas\""));
        Assert.Equal("Bravo", (string)b!["reservedBy"]!);
        var del = await client.DeleteAsync("/reserve/atlas?app=Bravo");
        Assert.Equal(HttpStatusCode.OK, del.StatusCode);
        Assert.Empty(rules.Snapshot().Reservations);
    }

    [Fact]
    public async Task State_HasThreeMachinesAndRanks()
    {
        await Post("/ask", AlphaAsk);
        var b = JsonNode.Parse(await client.GetStringAsync("/state"))!;
        Assert.Equal(new[] { "pc", "atlas", "bolt" }, b["machines"]!.AsObject().Select(kv => kv.Key));
        Assert.Equal("Alpha", (string)b["machines"]!["pc"]!["app"]!);
        Assert.Equal("Alpha", (string)b["ranks"]![0]!);
        Assert.Equal(10m, (decimal)b["api"]!["limitUsd"]!);
    }

    [Fact]
    public async Task Api_ReturnsToday()
    {
        var b = JsonNode.Parse(await client.GetStringAsync("/api"))!;
        Assert.Equal((10m, 10m), ((decimal)b["limitUsd"]!, (decimal)b["leftUsd"]!));
    }

    [Fact]
    public async Task Spend_Records()
    {
        Assert.True((bool)(await Post("/api/spend", "{\"app\":\"Bravo\",\"usd\":0.5,\"what\":\"chat\"}")).Body!["ok"]!);
        var b = JsonNode.Parse(await client.GetStringAsync("/api"))!;
        Assert.Equal(0.5m, (decimal)b["spentUsd"]!);
    }

    [Fact]
    public async Task Http_RegisterAndApps()
    {
        var (code, body) = await Post("/register", "{\"app\":\"Zulu\",\"about\":\"tests\",\"kinds\":[{\"kind\":\"zulu-bg\",\"background\":true,\"ownOrder\":true}],\"machines\":[\"pc\"]}");
        Assert.Equal(HttpStatusCode.OK, code);
        Assert.Equal((true, 5), ((bool)body!["ok"]!, (int)body["rank"]!));
        var apps = JsonNode.Parse(await client.GetStringAsync("/apps"))!["apps"]!.AsArray();
        var z = apps.Single(a => (string)a!["name"]! == "Zulu")!;
        Assert.Equal(("tests", 5, "zulu-bg", true, true), ((string)z["about"]!, (int)z["rank"]!, (string)z["kinds"]![0]!["kind"]!, (bool)z["kinds"]![0]!["background"]!, (bool)z["kinds"]![0]!["ownOrder"]!));
        var state = JsonNode.Parse(await client.GetStringAsync("/state"))!["apps"]!.AsArray();
        Assert.Contains(state, a => (string)a!["name"]! == "Zulu" && (int)a["rank"]! == 5);
        Assert.Contains(state, a => a!["about"] is null);   // ranked but never registered
        var (bad, why) = await Post("/register", "{\"app\":\"\",\"kinds\":[]}");
        Assert.Equal((HttpStatusCode.OK, false), (bad, (bool)why!["ok"]!));
    }

    [Fact]
    public async Task Http_Register_Services()   // an app's standing services (shown as its programs)
    {
        var (_, body) = await Post("/register", "{\"app\":\"Yankee\",\"kinds\":[],\"machines\":[\"atlas\"],\"services\":[{\"machine\":\"atlas\",\"unit\":\"yankee-render.service\"}]}");
        Assert.True((bool)body!["ok"]!);
        var y = JsonNode.Parse(await client.GetStringAsync("/apps"))!["apps"]!.AsArray().Single(a => (string)a!["name"]! == "Yankee")!;
        Assert.Equal(("atlas", "yankee-render.service"), ((string)y["services"]![0]!["machine"]!, (string)y["services"]![0]!["unit"]!));
        var (_, bad) = await Post("/register", "{\"app\":\"Yankee\",\"services\":[{\"machine\":\"atlas\",\"unit\":\"a b\"}]}");
        Assert.False((bool)bad!["ok"]!);
    }

    [Fact]
    public async Task Http_Systems()
    {
        var (_, add) = await Post("/systems", "{\"key\":\"lab3\",\"name\":\"Lab 3\",\"address\":\"192.0.2.30\",\"user\":\"user\",\"isNew\":true}");
        Assert.True((bool)add!["ok"]!);
        var list = JsonNode.Parse(await client.GetStringAsync("/systems"))!["systems"]!.AsArray();
        Assert.Equal(new[] { "atlas", "bolt", "lab3" }, list.Select(s => (string)s!["key"]!));
        Assert.Equal("192.0.2.30", (string)list[2]!["address"]!);
        var (askCode, _) = await Post("/ask", "{\"app\":\"Alpha\",\"detail\":\"x\",\"machine\":\"lab3\"}");
        Assert.Equal(HttpStatusCode.OK, askCode);
        var (_, held) = await Post("/systems/remove", "{\"key\":\"lab3\"}");
        Assert.False((bool)held!["ok"]!);
        var (mars, why) = await Post("/ask", "{\"app\":\"Alpha\",\"detail\":\"x\",\"machine\":\"mars\"}");
        Assert.Equal((HttpStatusCode.BadRequest, "no such system: mars"), (mars, (string)why!["why"]!));
    }

    // ---- the waiting line ----

    private async Task<string> AskId(string json) => (string)(await Post("/ask", json)).Body!["id"]!;

    [Fact]
    public async Task Ask_WaitTrue_Busy_AnswersWaiting()
    {
        await AskId("{\"app\":\"Alpha\",\"machine\":\"pc\",\"detail\":\"x\"}");
        var (code, b) = await Post("/ask", "{\"app\":\"Bravo\",\"machine\":\"pc\",\"detail\":\"x\",\"wait\":true}");
        Assert.Equal(HttpStatusCode.OK, code);
        Assert.False((bool)b!["ok"]!);
        Assert.True((bool)b["waiting"]!);
        Assert.Equal(1, (int)b["place"]!);
        Assert.Equal(12, ((string)b["id"]!).Length);
        Assert.Equal(HubHttp.CheckInSec, (int)b["checkInSec"]!);
    }

    [Fact]
    public async Task Ask_AnyOf_GrantedNamesMachine()
    {
        await AskId("{\"app\":\"Alpha\",\"machine\":\"atlas\",\"detail\":\"x\"}");
        var (_, b) = await Post("/ask", "{\"app\":\"Bravo\",\"anyOf\":[\"atlas\",\"bolt\"],\"detail\":\"x\",\"stops\":{\"bolt\":{\"pids\":[],\"units\":[\"b.service\"]}}}");
        Assert.True((bool)b!["ok"]!);
        Assert.Equal("bolt", (string)b["machine"]!);
        Assert.Equal(new[] { "b.service" }, rules.Snapshot().Grants.Single(g => g.App == "Bravo").Stop.Units);
    }

    [Fact]
    public async Task Ask_AnyOfAndMachines_400()
    {
        var (code, b) = await Post("/ask", "{\"app\":\"Bravo\",\"anyOf\":[\"atlas\"],\"machines\":[\"atlas\",\"bolt\"],\"detail\":\"x\"}");
        Assert.Equal(HttpStatusCode.BadRequest, code);
        Assert.Equal("use anyOf or machines, not both", (string)b!["why"]!);
        (code, b) = await Post("/ask", "{\"app\":\"Bravo\",\"machines\":[\"atlas\",\"bolt\"],\"detail\":\"x\",\"wait\":true}");
        Assert.Equal(HttpStatusCode.BadRequest, code);
        Assert.Equal("an ask for several machines at once can't wait - use anyOf for any one of them", (string)b!["why"]!);
    }

    [Fact]
    public async Task Wait_ReturnsWhenGranted()
    {
        var a = await AskId("{\"app\":\"Alpha\",\"machine\":\"pc\",\"detail\":\"x\"}");
        var w = await AskId("{\"app\":\"Bravo\",\"machine\":\"pc\",\"detail\":\"x\",\"wait\":true}");
        var t = Post("/wait", $"{{\"id\":\"{w}\"}}");
        await Task.Delay(300);
        Assert.False(t.IsCompleted);
        rules.Done(a);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var (code, b) = await t;
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(1.5));
        Assert.Equal(HttpStatusCode.OK, code);
        Assert.True((bool)b!["ok"]!);
        Assert.False((bool)b["waiting"]!);
        Assert.Equal("pc", (string)b["machine"]!);
        Assert.Equal(HubHttp.CheckInSec, (int)b["checkInSec"]!);
    }

    [Fact]
    public async Task Wait_TimesOut_StillWaiting()
    {
        http.WaitHoldSec = 1;
        await AskId("{\"app\":\"Alpha\",\"machine\":\"pc\",\"detail\":\"x\"}");
        var w = await AskId("{\"app\":\"Bravo\",\"machine\":\"pc\",\"detail\":\"x\",\"wait\":true}");
        var (_, b) = await Post("/wait", $"{{\"id\":\"{w}\"}}");
        Assert.True((bool)b!["waiting"]!);
        Assert.Equal(1, (int)b["place"]!);
    }

    [Fact]
    public async Task Wait_UnknownId_AskAgain()
    {
        var (_, b) = await Post("/wait", "{\"id\":\"nope\"}");
        Assert.False((bool)b!["ok"]!);
        Assert.True((bool)b["askAgain"]!);
    }

    [Fact]
    public async Task Checkin_WaitingId_ShowsWaiting()
    {
        await AskId("{\"app\":\"Alpha\",\"machine\":\"pc\",\"detail\":\"x\"}");
        var w = await AskId("{\"app\":\"Bravo\",\"machine\":\"pc\",\"detail\":\"x\",\"wait\":true}");
        var (_, b) = await Post("/checkin", $"{{\"id\":\"{w}\"}}");
        Assert.True((bool)b!["ok"]!);
        Assert.True((bool)b["waiting"]!);
        Assert.Equal(1, (int)b["place"]!);
    }

    [Fact]
    public async Task State_ListsWaiting()
    {
        await AskId("{\"app\":\"Alpha\",\"machine\":\"pc\",\"detail\":\"x\"}");
        await AskId("{\"app\":\"Bravo\",\"machine\":\"pc\",\"detail\":\"x\",\"wait\":true}");
        var (_, b) = await Get("/state");
        var w = b!["machines"]!["pc"]!["waiting"]!.AsArray().Single()!;
        Assert.Equal("Bravo", (string)w["app"]!);
        Assert.Equal(1, (int)w["place"]!);
        Assert.Equal("x", (string)w["detail"]!);
        Assert.NotNull(w["since"]);
        Assert.Null(w["anyOf"]);
        Assert.Empty(b["machines"]!["atlas"]!["waiting"]!.AsArray());
    }

    [Fact]
    public async Task Guide_ServesAppGuide()
    {
        var r = await client.GetAsync("/guide");
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        Assert.Equal("text/markdown", r.Content.Headers.ContentType!.MediaType);
        var text = await r.Content.ReadAsStringAsync();
        Assert.StartsWith("# Using the GPU control hub", text);
        Assert.Contains("\"wait\": true", text);
        Assert.Contains("/done", text);
    }

    [Fact]
    public async Task Ask_AnyOf_StopWithoutStopsKey_IsNotUsed()
    {
        // pids belong to one machine: an anyOf ask's plain stop is not copied to every machine
        await AskId("{\"app\":\"Alpha\",\"machine\":\"atlas\",\"detail\":\"x\"}");
        var (_, b) = await Post("/ask", "{\"app\":\"Bravo\",\"anyOf\":[\"atlas\",\"bolt\"],\"detail\":\"x\",\"stop\":{\"pids\":[4242],\"units\":[]}}");
        Assert.True((bool)b!["ok"]!);
        Assert.Empty(rules.Snapshot().Grants.Single(g => g.App == "Bravo").Stop.Pids);
    }
}
