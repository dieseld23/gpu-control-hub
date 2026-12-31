using System.Text.Json;
using Hub.Core;

namespace Hub.Core.Tests;

/// <summary>
/// A recipe often names the job's parent (the ssh shell's process group on a Linux system, cmd on the PC), not
/// the program on the graphics card - so the card's program must count as asked when an ancestor, its process group or its
/// unit is in the recipe; and a stop must end the whole tree, not only direct children.
/// </summary>
public class ProcessTreeTests
{
    private static string Sample(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "samples", name));
    private readonly FakeClock clock = new();

    private static Grant G(int[] pids, string[]? units = null) =>
        new("g", "Charlie", "x", M.Atlas, new StopRecipe(pids, units ?? Array.Empty<string>()), default, default, null, null, false, null);

    private static Reading Look() => Parse.Linux(
        "##gpu\n##apps\n525052, python, 7065\n4242, python3, 2000\n##tree\n525052|524943||524944 524943 524900\n4242|4000|charlie-imagegen.service|4001\n##load\n##temp\n##energy\n",
        DateTimeOffset.Now, null);

    [Fact]
    public void LinuxLook_ReadsEachGpuProgramsTree()
    {
        Assert.Contains("echo '##tree'", Sampler.LinuxLook);
        var r = Look();
        var paint = r.Compute.Single(p => p.Pid == 525052);
        Assert.Equal(new[] { 524944, 524943, 524900 }, paint.Ancestors);
        Assert.Equal(524943, paint.Group);
        Assert.Null(paint.Unit);
        var svc = r.Compute.Single(p => p.Pid == 4242);
        Assert.Equal((4000, "charlie-imagegen.service"), (svc.Group!.Value, svc.Unit));
    }

    [Fact]
    public void LinuxLook_WithoutTree_StillReadsPrograms()
    {
        var r = Parse.Linux("##gpu\n##apps\n77, python, 100\n##load\n##temp\n##energy\n", DateTimeOffset.Now, null);
        var p = Assert.Single(r.Compute);
        Assert.Empty(p.Ancestors);
        Assert.Null(p.Group);
    }

    [Theory]
    [InlineData(524943)]   // the remote shell's process group (what a client's recipe names)
    [InlineData(524944)]   // a parent
    [InlineData(525052)]   // the program itself
    public void NotAsked_CoveredByGroupAncestorOrSelf(int recipePid)
    {
        var left = NotAsked.Of(Look(), new[] { G(new[] { recipePid }) }, Array.Empty<string>());
        Assert.DoesNotContain(left, p => p.Pid == 525052);
    }

    [Theory]
    [InlineData("charlie-imagegen.service")]
    [InlineData("charlie-imagegen")]
    public void NotAsked_CoveredByUnit(string unit)
    {
        var left = NotAsked.Of(Look(), new[] { G(Array.Empty<int>(), new[] { unit }) }, Array.Empty<string>());
        Assert.Equal(new[] { 525052 }, left.Select(p => p.Pid));
    }

    [Fact]
    public void NotAsked_UnrelatedRecipe_StillShowsBoth()
    {
        var left = NotAsked.Of(Look(), new[] { G(new[] { 999 }, new[] { "alpha-worker.service" }) }, Array.Empty<string>());
        Assert.Equal(new[] { 525052, 4242 }, left.Select(p => p.Pid));
    }

    [Fact]
    public void State_ShowsOnlyPidNameMemory()
    {
        var json = JsonSerializer.Serialize(Look().Compute[0], HubJson.Options);
        var names = JsonDocument.Parse(json).RootElement.EnumerateObject().Select(p => p.Name).ToArray();
        Assert.Equal(new[] { "pid", "name", "memGb" }, names);
    }

    // ---- the PC: parents from one process-list snapshot; a parent must have started before its child (pid reuse) ----

    private static readonly DateTimeOffset T0 = new(2026, 12, 13, 15, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Chain_WalksParentsWhileRunningAndOlder()
    {
        var parent = new Dictionary<int, int> { [30] = 20, [20] = 10, [10] = 4 };
        var started = new Dictionary<int, DateTimeOffset> { [30] = T0.AddMinutes(3), [20] = T0.AddMinutes(2), [10] = T0.AddMinutes(1) };
        Assert.Equal(new[] { 20, 10 }, ProcessTree.Chain(30, parent, p => started.TryGetValue(p, out var t) ? t : null));   // 4 not listed
    }

    [Fact]
    public void Chain_StopsAtAReusedOrUnreadableParent_AndCycles()
    {
        var parent = new Dictionary<int, int> { [30] = 20, [20] = 10, [10] = 30 };
        var newer = new Dictionary<int, DateTimeOffset> { [30] = T0, [20] = T0.AddMinutes(5) };
        Assert.Empty(ProcessTree.Chain(30, parent, p => newer.TryGetValue(p, out var t) ? t : null));    // 20 started after 30: reused pid
        Assert.Empty(ProcessTree.Chain(30, parent, _ => null));                                         // can't tell: stop
        var loop = new Dictionary<int, DateTimeOffset> { [30] = T0, [20] = T0, [10] = T0 };
        Assert.Equal(new[] { 20, 10 }, ProcessTree.Chain(30, parent, p => loop[p]));                     // 10 -> 30 again: stops
    }

    [Fact]
    public async Task Sampler_PcLook_AddsAncestors()
    {
        var run = new FakeRunner { Answer = (_, a) => new RunResult(0, a[0] == "-q" ? Sample("pc-pids.txt") : Sample("pc-gpu.csv"), "", false) };
        int[]? asked = null;
        var s = new Sampler(Machine.Pc, run, clock, () => true,
            pids => { asked = pids; return pids.ToDictionary(p => p, p => (IReadOnlyList<int>)new[] { 7000 + p % 100 }); });
        await s.LookOnce();
        Assert.Equal(s.Latest!.Compute.Select(p => p.Pid), asked);
        Assert.All(s.Latest.Compute, p => Assert.Equal(new[] { 7000 + p.Pid % 100 }, p.Ancestors));
    }

    // ---- the PC's processor: use, power, temperature ----

    [Fact]
    public async Task Sampler_PcLook_CpuLoadPowerTemp()
    {
        // Windows' counters give use and power on this PC; temperature may be missing
        var run = new FakeRunner { Answer = (_, a) => new RunResult(0, a[0] == "-q" ? Sample("pc-pids.txt") : Sample("pc-gpu.csv"), "", false) };
        var s = new Sampler(Machine.Pc, run, clock, () => true, pcCpu: () => new CpuNow(23.4, 91.0, null));
        await s.LookOnce();
        Assert.Equal((23.4, 91.0, (double?)null), (s.Latest!.CpuLoadPct!.Value, s.Latest.CpuWatts!.Value, s.Latest.CpuTempC));
        var none = new Sampler(Machine.Pc, run, clock, () => true, pcCpu: () => throw new InvalidOperationException("x"));
        await none.LookOnce();
        Assert.True(none.Latest!.Reachable);   // a failed processor read leaves the GPU numbers
        Assert.Null(none.Latest.CpuLoadPct);
    }

    // ---- a desktop program holding a lot of the card's memory (an editor started by an app) ----

    [Fact]
    public async Task Sampler_PcLook_HeavyDesktopProgram_IsNotAsked_UnlessAGrantCoversIt()
    {
        var run = new FakeRunner { Answer = (_, a) => new RunResult(0, a[0] == "-q" ? File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "samples", "pc-pids-desktop-only.txt")) : "66.15, 37, 6100, 24564, 35", "", false) };
        var s = new Sampler(Machine.Pc, run, clock, () => true, pids => pids.ToDictionary(p => p, p => (IReadOnlyList<int>)new[] { 4242 }),
            pcGpuMem: () => new Dictionary<int, double> { [8812] = 5.4 });
        await s.LookOnce();
        var editor = Assert.Single(NotAsked.Of(s.Latest, Array.Empty<Grant>(), Array.Empty<string>()));
        Assert.Equal("SceneEditor.exe", editor.Name);
        var grant = new Grant("g1", "Delta", "render", Machine.Pc, new StopRecipe(new[] { 4242 }, Array.Empty<string>()), clock.Now, clock.Now, null, null, false, null);
        Assert.Empty(NotAsked.Of(s.Latest, new[] { grant }, Array.Empty<string>()));   // its launcher is the grant's program

        var broken = new Sampler(Machine.Pc, run, clock, () => true, pcGpuMem: () => throw new InvalidOperationException("x"));
        await broken.LookOnce();
        Assert.True(broken.Latest!.Reachable);   // no Windows numbers this time: only compute programs, as before
        Assert.Empty(broken.Latest.Compute);
    }

    // ---- memory (RAM) in use, on every machine ----

    [Fact]
    public void LinuxLook_ReadsMemory()
    {
        Assert.Contains("echo '##mem'", Sampler.LinuxLook);
        var r = Parse.Linux("##gpu\n##apps\n##mem\nMemTotal:       65536000 kB\nMemAvailable:   62914560 kB\n##load\n##temp\n##energy\n", DateTimeOffset.Now, null);
        Assert.Equal((2.5, 62.5), (r.RamUsedGb!.Value, r.RamTotalGb!.Value));
        var none = Parse.Linux("##gpu\n##apps\n##load\n##temp\n##energy\n", DateTimeOffset.Now, null);
        Assert.Null(none.RamUsedGb);
    }

    [Fact]
    public async Task Sampler_PcLook_Memory_AndStateShowsIt()
    {
        var run = new FakeRunner { Answer = (_, a) => new RunResult(0, a[0] == "-q" ? Sample("pc-pids.txt") : Sample("pc-gpu.csv"), "", false) };
        var s = new Sampler(Machine.Pc, run, clock, () => true, pcCpu: () => new CpuNow(10, 50, null, 20.1, 63.6));
        await s.LookOnce();
        Assert.Equal((20.1, 63.6), (s.Latest!.RamUsedGb!.Value, s.Latest.RamTotalGb!.Value));
        var json = JsonSerializer.Serialize(StateView.Build(new HubData(), m => m == Machine.Pc ? s.Latest : null,
            new ApiToday("d", 10m, 0m, 10m, false, null, Array.Empty<ApiCall>(), 0m, Array.Empty<ApiHold>()), clock.Now), HubJson.Options);
        var rd = JsonDocument.Parse(json).RootElement.GetProperty("machines").GetProperty("pc").GetProperty("reading");
        Assert.Equal(20.1, rd.GetProperty("ramUsedGb").GetDouble());
        Assert.Equal(63.6, rd.GetProperty("ramTotalGb").GetDouble());
    }

    // ---- a stop on a Linux system ends the recipe program's whole tree and process group ----

    [Fact]
    public async Task Linux_Stop_EndsTheWholeTreeAndGroup()
    {
        var run = new FakeRunner();
        await new StopRunner(run, new FakeNames(), 777).Stop(
            new StopOrder("g", "Charlie", M.Atlas, new StopRecipe(new[] { 524943 }, Array.Empty<string>()), "x", null));
        var cmd = Assert.Single(run.Calls).Args[^1];
        Assert.Contains("t() { for c in $(pgrep -P $1); do t $c; done; echo $1; }", cmd);   // children of children too
        Assert.Contains("kill -TERM -- -$p", cmd);                                           // the process group
        Assert.Contains("kill -KILL -- -$p", cmd);
        Assert.Contains("kill -TERM $all", cmd);
        Assert.Contains("kill -KILL $all", cmd);
        Assert.DoesNotContain("pkill -TERM -P", cmd);
    }
}
