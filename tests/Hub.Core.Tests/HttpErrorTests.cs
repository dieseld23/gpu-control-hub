using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using Hub.Core;

namespace Hub.Core.Tests;

public sealed class HttpErrorTests : IDisposable
{
    private readonly string dir = Directory.CreateTempSubdirectory("hub-httperr-").FullName;
    public void Dispose() => Directory.Delete(dir, true);

    [Fact]
    public async Task UnexpectedError_IsLogged_AndAnswered500WithWhy()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        var clock = new FakeClock();
        var money = new ApiMoney(Path.Combine(dir, "limit.json"), Path.Combine(dir, "spend.json"), clock, true);
        var log = new List<string>();
        var http = await HubHttp.Start(new HubRules(clock, T.Seeded()), _ => throw new InvalidOperationException("sensor gone"), money, port,
            log: line => { lock (log) log.Add(line); });
        try
        {
            using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
            var r = await client.GetAsync("/state");
            Assert.Equal(HttpStatusCode.InternalServerError, r.StatusCode);
            var body = JsonNode.Parse(await r.Content.ReadAsStringAsync())!;
            Assert.False((bool)body["ok"]!);
            Assert.Contains("sensor gone", (string)body["why"]!);
            lock (log) Assert.Contains(log, x => x.Contains("GET /state") && x.Contains("sensor gone"));
        }
        finally { await http.StopAsync(); }
    }
}
