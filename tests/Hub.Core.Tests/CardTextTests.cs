using System.Text.Json;
using Hub.Core;

namespace Hub.Core.Tests;

/// <summary>The card shows graphics card use in %, and the graphics card and processor lines in the same order and format.</summary>
public class CardTextTests
{
    private readonly FakeClock clock = new();

    private static Reading R(double? cpuTemp) => new Reading(DateTimeOffset.Now, true, null, 285.12, 64, 14.2, 24.0, 23.4, cpuTemp, 76.4, null,
        Array.Empty<GpuProc>()) { GpuLoadPct = 87, RamUsedGb = 23.2, RamTotalGb = 31.1 };

    [Fact]
    public void Detail_AppNameRepeatedAtTheStart_Dropped()
    {
        Assert.Equal("Scene build (CPU only)", CardText.WithoutAppName("Echo", "echo: Scene build (CPU only)"));
        Assert.Equal("Scene build", CardText.WithoutAppName("Echo", "Echo - Scene build"));
        Assert.Equal("echoes of the scene", CardText.WithoutAppName("Echo", "echoes of the scene"));   // only a whole word
        Assert.Equal("echo", CardText.WithoutAppName("Echo", "echo"));   // nothing left: keep it
    }

    [Fact]
    public void GpuUse_IsTheFifthField()
    {
        Assert.Equal(87.0, Parse.GpuUse("285.12, 64, 14540, 24564, 87"));
        Assert.Null(Parse.GpuUse("285.12, 64, 14540, 24564"));   // an older look without the field
        Assert.Null(Parse.GpuUse("285.12, 64, 14540, 24564, [N/A]"));
    }

    [Fact]
    public async Task Looks_AskForGpuUse()
    {
        Assert.Contains("--query-gpu=power.draw,temperature.gpu,memory.used,memory.total,utilization.gpu", Sampler.LinuxLook);
        Assert.Equal(87.0, Parse.Linux("##gpu\n15.23, 47.72, 346, 20475, 87\n##apps\n##load\n##temp\n##energy\n", clock.Now, null).GpuLoadPct);
        var run = new FakeRunner { Answer = (_, a) => new RunResult(0, a[0] == "-q" ? "" : "66.15, 37.40, 6161, 24564, 12", "", false) };
        var s = new Sampler(Machine.Pc, run, clock, () => true);
        await s.LookOnce();
        Assert.Contains(run.Calls, c => c.Args[0] == "--query-gpu=power.draw,temperature.gpu,memory.used,memory.total,utilization.gpu,enforced.power.limit");
        Assert.Equal(12.0, s.Latest!.GpuLoadPct);
    }

    [Fact]
    public async Task Looks_AskForPowerLimits()
    {
        Assert.Contains("utilization.gpu,enforced.power.limit", Sampler.LinuxLook);
        Assert.Contains("intel-rapl:0/constraint_0_power_limit_uw", Sampler.LinuxLook);
        var l = Parse.Linux("##gpu\n18.35, 48.69, 346, 20475, 7, 115.00\n##apps\n##load\n##temp\n##cpulimit\n200000000\n##energy\n", clock.Now, null);
        Assert.Equal(115.0, l.GpuPowerLimitW);
        Assert.Equal(200.0, l.CpuPowerLimitW);
        Assert.Null(Parse.Linux("##gpu\n18.35, 48.69, 346, 20475, 7\n##cpulimit\n0\n", clock.Now, null).CpuPowerLimitW);
        Assert.Null(Parse.GpuLimit("18.35, 48.69, 346, 20475, 7, [N/A]"));
        Assert.Null(Parse.GpuLimit("18.35, 48.69, 346, 20475, 7"));
        var run = new FakeRunner { Answer = (_, a) => new RunResult(0, a[0] == "-q" ? "" : "36.53, 37.99, 6161, 24564, 12, 448.00", "", false) };
        var s = new Sampler(Machine.Pc, run, clock, () => true);
        await s.LookOnce();
        Assert.Equal(448.0, s.Latest!.GpuPowerLimitW);
    }

    [Fact]
    public void Card_Fahrenheit_WhenChosen()
    {
        Assert.Equal("GPU 87% - 285 W - 147 F - 14.2/24 GB | CPU 23% - 76 W - 129 F - 23.2/31 GB", CardText.Of(R(54), TempUnit.F));
        Assert.Equal(CardText.Of(R(54)), CardText.Of(R(54), TempUnit.C));
    }

    [Fact]
    public void Card_GpuAndCpu_SameOrderAndFormat()
    {
        Assert.Equal("GPU 87% - 285 W - 64 C - 14.2/24 GB | CPU 23% - 76 W - 54 C - 23.2/31 GB", CardText.Of(R(54)));
        Assert.Equal("GPU 87% - 285 W - 64 C - 14.2/24 GB | CPU 23% - 76 W - 23.2/31 GB", CardText.Of(R(null)));   // a number we can't read is left out
    }

    [Fact]
    public void State_HasGpuUse()
    {
        var json = JsonSerializer.Serialize(StateView.Build(new HubData(), m => m == Machine.Pc ? R(null) : null,
            new ApiToday("d", 10m, 0m, 10m, false, null, Array.Empty<ApiCall>(), 0m, Array.Empty<ApiHold>()), clock.Now), HubJson.Options);
        Assert.Equal(87, JsonDocument.Parse(json).RootElement.GetProperty("machines").GetProperty("pc").GetProperty("reading").GetProperty("gpuLoadPct").GetDouble());
    }

    [Fact]
    public void Via_RouteInUse_JustSaysConnected()
    {
        var eth = new Route("Ethernet", "192.0.2.26", false);
        Assert.Equal("Ethernet connected", CardText.Via(eth, new[] { (eth, (bool?)true, (double?)0.43) }));
        Assert.Equal("Ethernet connected", CardText.Via(eth, new[] { (eth, (bool?)null, (double?)null) }));
    }

    [Fact]
    public void Via_OnFallback_OnlyTheOneInUse_NothingAboutTheOthers()
    {
        var tb = new Route("Thunderbolt", "198.51.100.2", true);
        var wifi = new Route("Wi-Fi", "192.0.2.27", false);
        var eth = new Route("Ethernet", "192.0.2.26", false);
        Assert.Equal("Wi-Fi connected", CardText.Via(wifi, new[] { (tb, (bool?)false, (double?)null), (eth, (bool?)false, (double?)null), (wifi, (bool?)true, (double?)3.0) }));
        Assert.Equal("Thunderbolt connected", CardText.Via(tb, new[] { (tb, (bool?)true, (double?)0.4), (eth, (bool?)false, (double?)null), (wifi, (bool?)false, (double?)null) }));
    }

    [Fact]
    public void Via_EveryConnectedLink_Listed()
    {
        var tb = new Route("Thunderbolt", "198.51.100.2", true);
        var eth = new Route("Ethernet", "192.0.2.26", false);
        var wifi = new Route("Wi-Fi", "192.0.2.27", false);
        Assert.Equal("Thunderbolt and Wi-Fi connected", CardText.Via(tb, new[] { (tb, (bool?)true, (double?)0.4), (eth, (bool?)false, (double?)null), (wifi, (bool?)true, (double?)3.0) }));
        Assert.Equal("Thunderbolt, Ethernet and Wi-Fi connected", CardText.Via(tb, new[] { (tb, (bool?)true, (double?)0.4), (eth, (bool?)true, (double?)1.0), (wifi, (bool?)true, (double?)3.0) }));
        Assert.Equal("Wi-Fi connected", CardText.Via(tb, new[] { (tb, (bool?)null, (double?)null), (eth, (bool?)false, (double?)null), (wifi, (bool?)true, (double?)3.0) }));
    }

    [Fact]
    public void Via_TheRouteInUseIsDownToo_NotConnected()
    {
        var eth = new Route("Ethernet", "192.0.2.26", false);
        var wifi = new Route("Wi-Fi", "192.0.2.27", false);
        Assert.Equal("not connected", CardText.Via(eth, new[] { (eth, (bool?)false, (double?)null), (wifi, (bool?)false, (double?)null) }));
    }

    [Fact]
    public void CableBetweenSystems_OnlyWhenConnected()
    {
        Assert.Equal("Cable to Lab 2 connected", CardText.Cable("Lab 2", true));
        Assert.Null(CardText.Cable("Lab 2", false));
    }

    [Fact]
    public void Via_NothingKnown_Empty() => Assert.Equal("", CardText.Via(null, Array.Empty<(Route, bool?, double?)>()));

    [Fact]
    public void Of_NoNvidiaCard_ProcessorAndMemoryOnly()
    {
        var r = Reading.Failed(DateTimeOffset.Now, "no NVIDIA graphics card") with { NoGpu = true, CpuLoadPct = 23, CpuWatts = 76, CpuTempC = 54, RamUsedGb = 23.2, RamTotalGb = 31 };
        Assert.Equal("CPU 23% - 76 W - 54 C - 23.2/31 GB", CardText.Of(r));
        Assert.Equal(new[] { "CPU", "RAM" }, CardMeters.Of(r).Select(m => m.Label));
    }

    [Fact]
    public void NextLine_FirstWaiterAndMore()
    {
        var since = new DateTimeOffset(new DateTime(2026, 12, 20, 10, 12, 0, DateTimeKind.Local));
        Waiter Echo(params Machine[] ms) => new("w1", "Echo", "scene build", ms.Select(m => new WaitPart(m, StopRecipe.None)).ToList(), false, null, "lab session", since, since);
        string Name(Machine m) => m == M.Bolt ? "Bolt" : "Atlas";
        Assert.Null(CardText.NextLine(Array.Empty<Waiter>(), Name, M.Atlas));
        Assert.Equal("Next: Echo - scene build (lab session), waiting since 10:12", CardText.NextLine(new[] { Echo(M.Atlas) }, Name, M.Atlas));
        Assert.Equal("Next: Echo - scene build (lab session), waiting since 10:12 (or Bolt)", CardText.NextLine(new[] { Echo(M.Atlas, M.Bolt) }, Name, M.Atlas));
        var three = new[] { Echo(M.Atlas), Echo(M.Atlas) with { Id = "w2" }, Echo(M.Atlas) with { Id = "w3" } };
        Assert.EndsWith(", waiting since 10:12 +2 more", CardText.NextLine(three, Name, M.Atlas));
    }

    [Fact]
    public void Stale_AReadingThatStoppedComing_SaysHowOldItIs()
    {
        // a free machine is read every 60 s: well past that, the card's numbers no longer show what the machine does now
        var at = new DateTimeOffset(2026, 12, 20, 10, 0, 0, TimeSpan.Zero);
        var r = R(54) with { At = at };
        Assert.Null(CardText.Stale(r, at));
        Assert.Null(CardText.Stale(r, at.AddSeconds(70)));
        Assert.Null(CardText.Stale(r, at.AddSeconds(149)));
        Assert.Equal("reading is 2 min old", CardText.Stale(r, at.AddSeconds(150)));
        Assert.Equal("reading is 2 min old", CardText.Stale(r, at.AddSeconds(179)));
        Assert.Equal("reading is 3 min old", CardText.Stale(r, at.AddSeconds(180)));
        Assert.Equal("reading is 95 min old", CardText.Stale(r, at.AddMinutes(95.5)));
        Assert.Equal("reading is 2 min old", CardText.Stale(Reading.Failed(at, "Atlas is offline"), at.AddSeconds(150)));   // a failed look that stopped coming, too
        Assert.Null(CardText.Stale(null, at));                 // no reading yet: the card says "reading..."
        Assert.Null(CardText.Stale(r, at.AddMinutes(-5)));     // the clock was set back
    }

    [Fact]
    public void StopButton_SaysStopping_WhileItsStopRuns()
    {
        Assert.Equal("Stop", CardText.StopButton(stopping: false));
        Assert.Equal("Stopping...", CardText.StopButton(stopping: true));
    }

    [Fact]
    public void NotAskedLine_NamesTheServiceItRunsUnder()
    {
        Assert.Equal("Not asked: llama-server (model-x, 22.6 GB)", CardText.NotAskedLine(new GpuProc(5, "llama-server", 22.6) { Unit = "model-x.service" }));
        Assert.Equal("Not asked: llama-server (22.6 GB)", CardText.NotAskedLine(new GpuProc(5, "llama-server", 22.6)));
        Assert.Equal("Not asked: tool (model-x)", CardText.NotAskedLine(new GpuProc(6, "tool", null) { Unit = "model-x.service" }));
    }
}
