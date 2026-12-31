using System.Net;
using System.Net.Sockets;
using System.Text;
using Hub.Core;

namespace Hub.Core.Tests;

/// <summary>Without a key, any program on the PC could stop programs, change systems or the API limit. So
/// every write (anything but GET) needs the app key from the data folder's app-key.txt in the X-Hub-Key header. With
/// requireAppKey false (hub-config.json), keyless writes still work and are logged once per path an hour.</summary>
public sealed class AppKeyTests : IDisposable
{
    private readonly string dir = Directory.CreateTempSubdirectory("hub-key-").FullName;
    private readonly FakeClock clock = new();
    private readonly List<string> notes = new();
    public void Dispose() => Directory.Delete(dir, true);

    [Fact]
    public void LoadOrCreate_MakesAKeyOnce_ThenKeepsIt()
    {
        var path = Path.Combine(dir, "sub", "app-key.txt");
        var k1 = AppKey.LoadOrCreate(path);
        Assert.True(k1.Length >= 40);
        Assert.Equal(k1, File.ReadAllText(path).Trim());
        Assert.Equal(k1, AppKey.LoadOrCreate(path));
        Assert.NotEqual(k1, AppKey.LoadOrCreate(Path.Combine(dir, "other.txt")));
    }

    [Fact]
    public void Required_WritesNeedTheRightKey_ReadsDoNot()
    {
        var k = new AppKey("secret-1", require: true, clock, notes.Add);
        Assert.True(k.Allows("GET", "/state", null));
        Assert.False(k.Allows("POST", "/ask", null));
        Assert.False(k.Allows("POST", "/ask", "wrong"));
        Assert.False(k.Allows("DELETE", "/reserve/pc", ""));
        Assert.True(k.Allows("POST", "/ask", "secret-1"));
        Assert.Empty(notes);
    }

    [Fact]
    public void NotRequired_TheNoteSaysWhatKindOfProgramWrote()
    {
        // which app it was can't be known before the body is read; the client it uses often tells
        var k = new AppKey("secret-1", require: false, clock, notes.Add);
        Assert.True(k.Allows("POST", "/done", null, "node"));
        Assert.True(k.Allows("POST", "/done", null, "node"));                          // the same again within the hour: not said twice
        Assert.True(k.Allows("POST", "/done", null, "Python-urllib/3.10\r\nX: y"));     // another client: its own note, no line breaks
        Assert.True(k.Allows("POST", "/done", null, new string('a', 200)));
        Assert.Equal(new[]
        {
            "an app wrote without the app key: POST /done, from node (let through: requireAppKey is false)",
            "an app wrote without the app key: POST /done, from Python-urllib/3.10X: y (let through: requireAppKey is false)",
            $"an app wrote without the app key: POST /done, from {new string('a', 40)} (let through: requireAppKey is false)",
        }, notes);
    }

    [Fact]
    public void NotRequired_KeylessWritesPass_NotedOncePerPathAnHour()
    {
        var k = new AppKey("secret-1", require: false, clock, notes.Add);
        Assert.True(k.Allows("POST", "/ask", null));
        Assert.True(k.Allows("POST", "/ask", "wrong"));
        Assert.Single(notes);
        Assert.Contains("POST /ask", notes[0]);
        Assert.True(k.Allows("POST", "/done", null));
        Assert.Equal(2, notes.Count);
        Assert.True(k.Allows("POST", "/ask", "secret-1"));
        Assert.Equal(2, notes.Count);
        clock.Now += TimeSpan.FromMinutes(61);
        Assert.True(k.Allows("POST", "/ask", null));
        Assert.Equal(3, notes.Count);
    }

    [Fact]
    public void NotRequired_IdsInThePath_NotedOnceForTheRoute()
    {
        // every hold has its own id: one note for DELETE /api/hold/{id}, not one per hold (nor one remembered per hold)
        var k = new AppKey("secret-1", require: false, clock, notes.Add);
        Assert.True(k.Allows("DELETE", "/api/hold/a1b2c3d4e5f6", null));
        Assert.True(k.Allows("DELETE", "/api/hold/0f9e8d7c6b5a", null));
        Assert.Equal("an app wrote without the app key: DELETE /api/hold/{id} (let through: requireAppKey is false)", Assert.Single(notes));
    }

    [Fact]
    public async Task Http_WriteWithoutTheKey_401_WithTheKey_Answers_GetAlwaysAnswers()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        var money = new ApiMoney(Path.Combine(dir, "limit.json"), Path.Combine(dir, "spend.json"), clock, false);
        var http = await HubHttp.Start(new HubRules(clock, T.Seeded()), _ => null, money, port,
            key: new AppKey("secret-1", require: true, clock, notes.Add));
        try
        {
            using var c = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
            const string body = """{"app":"alpha","machine":"pc","what":"x"}""";
            var no = await c.PostAsync("/ask", new StringContent(body, Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.Unauthorized, no.StatusCode);
            Assert.Contains("X-Hub-Key", await no.Content.ReadAsStringAsync());

            var req = new HttpRequestMessage(HttpMethod.Post, "/ask") { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            req.Headers.Add("X-Hub-Key", "secret-1");
            var yes = await c.SendAsync(req);
            Assert.NotEqual(HttpStatusCode.Unauthorized, yes.StatusCode);

            Assert.Equal(HttpStatusCode.OK, (await c.GetAsync("/state")).StatusCode);
        }
        finally { await http.StopAsync(); }
    }
}
