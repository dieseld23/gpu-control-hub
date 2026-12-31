using Hub.Core;

namespace Hub.Core.Tests;

public class ReadingsTests
{
    private static string Sample(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "samples", name));
    private readonly FakeClock clock = new();

    [Fact]
    public void GpuCsv_Parses()
    {
        Assert.Equal((285.12, 64.0, 14.2, 24.0), Parse.GpuCsv("285.12, 64, 14540, 24564"));
        Assert.Equal((66.15, 37.4, 6.0, 24.0), Parse.GpuCsv(Sample("pc-gpu.csv")));
    }

    [Fact]
    public void GpuCsv_NotAvailable_Null()
    {
        var r = Parse.GpuCsv("[N/A], 40, 100, 20475");
        Assert.Null(r.W);
        Assert.Equal(40.0, r.T);
    }

    [Fact]
    public void PcPids_OnlyTypeC()
    {
        var p = Parse.PcPids(Sample("pc-pids.txt"));
        Assert.Equal(new[] { 41872, 41990 }, p.Select(x => x.Pid));
        Assert.Equal(new[] { "python.exe", "llama-server.exe" }, p.Select(x => x.Name));
        Assert.Equal(3.1, p[0].MemGb);
        Assert.Null(p[1].MemGb);   // Windows doesn't say
    }

    [Fact]
    public void PcPids_DesktopOnly_Empty() => Assert.Empty(Parse.PcPids(Sample("pc-pids-desktop-only.txt")));

    // ---- a desktop program (C+G) holding a lot of the card's memory counts (an editor or game uses the card too) ----

    [Fact]
    public void PcPids_HeavyDesktopProgram_Counts()
    {
        // Windows' per-program graphics memory: SceneEditor 5.4 GB counts, the browser's 0.9 GB doesn't (not a GPU job)
        var p = Parse.PcPids(Sample("pc-pids-desktop-only.txt"), new Dictionary<int, double> { [8812] = 5.4, [24140] = 0.9 });
        var only = Assert.Single(p);
        Assert.Equal((8812, "SceneEditor.exe", (double?)5.4), (only.Pid, only.Name, only.MemGb));
    }

    [Fact]
    public void PcPids_DesktopProgram_AtTheLine_Counts_BelowDoesNot()
    {
        Assert.Equal(2.0, Parse.DesktopHeavyGb);
        Assert.Single(Parse.PcPids(Sample("pc-pids-desktop-only.txt"), new Dictionary<int, double> { [8812] = 2.0 }));
        Assert.Empty(Parse.PcPids(Sample("pc-pids-desktop-only.txt"), new Dictionary<int, double> { [8812] = 1.9 }));
    }

    [Fact]
    public void PcPids_ComputeProgram_MemoryFromWindows_WhenNvidiaSmiHasNone()
    {
        var p = Parse.PcPids(Sample("pc-pids.txt"), new Dictionary<int, double> { [41872] = 9.9, [41990] = 7.2 });
        Assert.Equal(new[] { 41872, 41990 }, p.Select(x => x.Pid));
        Assert.Equal(3.1, p[0].MemGb);   // nvidia-smi's own number stays
        Assert.Equal(7.2, p[1].MemGb);   // "Not available in WDDM" -> Windows' number
    }

    [Fact]
    public void GpuMemByPid_FromCounterInstances_MostOnOneCard()
    {
        const double G = 1024.0 * 1024 * 1024;
        var m = Parse.GpuMemByPid(new (string, double)[]
        {
            ("pid_8812_luid_0x00000000_0x00012A8C_phys_0", 5.43 * G),   // the graphics card
            ("pid_8812_luid_0x00000000_0x00015D74_phys_0", 0.2 * G),    // the processor's own graphics
            ("pid_24140_luid_0x00000000_0x00012A8C_phys_0", 0.9 * G),
            ("pid_77_luid_0x00000000_0x00012A8C_phys_0", 0),
            ("_Total", 99 * G),
            ("pid_x_luid", 1 * G),
        });
        Assert.Equal(new Dictionary<int, double> { [8812] = 5.4, [24140] = 0.9 }, m);
    }

    [Fact]
    public void Linux_ParsesAll()
    {
        var r = Parse.Linux(Sample("bolt-look.txt"), clock.Now, null);
        Assert.True(r.Reachable);
        Assert.Equal((15.23, 47.72, 0.3, 20.0), (r.GpuWatts, r.GpuTempC, r.GpuMemUsedGb, r.GpuMemTotalGb));
        Assert.Equal(32.0, r.CpuLoadPct);       // 5.12 / 16 cores
        Assert.Equal(80.0, r.CpuTempC);         // x86_pkg_temp
        Assert.Equal(85172705968, r.EnergyUj);
        Assert.Null(r.CpuWatts);                // no earlier look yet
        var app = Assert.Single(r.Compute);
        Assert.Equal((409573, "SceneEditor", 0.3), (app.Pid, app.Name, app.MemGb));
    }

    [Fact]
    public void Linux_NoEnergy_CpuWattsNull()
    {
        var r = Parse.Linux(Sample("atlas-look-noenergy.txt"), clock.Now, (1, clock.Now.AddSeconds(-5)));
        Assert.Null(r.EnergyUj);
        Assert.Null(r.CpuWatts);
        Assert.Equal(89.1, r.CpuTempC);         // no x86_pkg_temp: the highest zone (cpu_zone 89050)
        Assert.Empty(r.Compute);
    }

    [Fact]
    public void Linux_EnergyDelta_Watts()
    {
        var text = "##gpu\n##apps\n##load\n##temp\n##energy\n3000000\n";
        var r = Parse.Linux(text, clock.Now, (2000000, clock.Now.AddSeconds(-2)));
        Assert.Equal(0.5, r.CpuWatts);
        var back = Parse.Linux(text, clock.Now, (9000000, clock.Now.AddSeconds(-2)));   // counter wrapped
        Assert.Null(back.CpuWatts);
    }

    private static Reading WithCompute(params GpuProc[] p) =>
        new(DateTimeOffset.Now, true, null, null, null, null, null, null, null, null, null, p);

    private static Grant GrantWith(params int[] pids) =>
        new("g", "Alpha", "x", Machine.Pc, new StopRecipe(pids, Array.Empty<string>()), default, default, null, null, false, null);

    [Fact]
    public void NotAsked_HidesGrantedPids()
    {
        var r = WithCompute(new GpuProc(10, "python.exe", 3.1), new GpuProc(11, "llama-server.exe", null));
        Assert.Equal(new[] { 11 }, NotAsked.Of(r, new[] { GrantWith(10) }, Array.Empty<string>()).Select(x => x.Pid));
    }

    [Fact]
    public void NotAsked_HidesIgnoredNames()
    {
        var r = WithCompute(new GpuProc(10, "Python.exe", 3.1));
        Assert.Empty(NotAsked.Of(r, Array.Empty<Grant>(), new[] { "python.exe" }));
    }

    [Fact]
    public void NotAsked_Unreachable_Empty()
    {
        var r = WithCompute(new GpuProc(10, "python.exe", 3.1)) with { Reachable = false };
        Assert.Empty(NotAsked.Of(r, Array.Empty<Grant>(), Array.Empty<string>()));
    }

    [Fact]
    public void NotAsked_AfterGrantExpires_ShowsLeftover()
    {
        var h = new HubRules(clock, T.Seeded());
        h.Ask(T.Ask("Delta", Machine.Pc, stop: new StopRecipe(new[] { 41872 }, Array.Empty<string>())));
        var r = WithCompute(new GpuProc(41872, "python.exe", 3.1));
        Assert.Empty(NotAsked.Of(r, h.Snapshot().Grants, Array.Empty<string>()));
        clock.Advance(TimeSpan.FromSeconds(91));
        h.Tick();
        Assert.Single(NotAsked.Of(r, h.Snapshot().Grants, Array.Empty<string>()));
    }

    [Fact]
    public void Ignore_ThenUnignore_ChangesDataAndRaisesChanged()
    {
        var h = new HubRules(clock, T.Seeded());
        var n = 0;
        h.Changed += () => n++;
        h.Ignore(Machine.Pc, "recorder.exe");
        h.Ignore(Machine.Pc, "RECORDER.exe");   // no duplicate
        Assert.Equal(new[] { "recorder.exe" }, h.Snapshot().Ignored[Machine.Pc]);
        h.Unignore(Machine.Pc, "recorder.exe");
        Assert.Empty(h.Snapshot().Ignored[Machine.Pc]);
        Assert.Equal(3, n);
    }

    [Fact]
    public async Task Sampler_PcLook_UsesBothCalls()
    {
        var run = new FakeRunner { Answer = (_, a) => new RunResult(0, a[0] == "-q" ? Sample("pc-pids.txt") : Sample("pc-gpu.csv"), "", false) };
        var s = new Sampler(Machine.Pc, run, clock, () => true);
        await s.LookOnce();
        Assert.Equal(66.15, s.Latest!.GpuWatts);
        Assert.Equal(2, s.Latest.Compute.Count);
        Assert.All(run.Calls, c => Assert.Equal("nvidia-smi.exe", c.Exe));
        Assert.All(run.Calls, c => Assert.Equal(TimeSpan.FromSeconds(10), c.Limit));
    }

    [Fact]
    public async Task Sampler_LinuxLook_OneSsh()
    {
        var run = new FakeRunner { Answer = (_, _) => new RunResult(0, Sample("bolt-look.txt"), "", false) };
        var s = new Sampler(M.Bolt, run, clock, () => true);
        await s.LookOnce();
        var c = Assert.Single(run.Calls);
        Assert.Equal(("ssh.exe", "bolt"), (c.Exe, c.Args[4]));
        Assert.Equal(80.0, s.Latest!.CpuTempC);
    }

    [Fact]
    public async Task Sampler_TimeoutMarksUnreachable()
    {
        var run = new FakeRunner { Answer = (_, _) => new RunResult(-1, "", "", true) };
        var s = new Sampler(M.Bolt, run, clock, () => true, name: "Bolt");
        await s.LookOnce();
        Assert.False(s.Latest!.Reachable);
        Assert.Equal("Bolt is offline", s.Latest.Why);
    }

    [Fact]
    public async Task Sampler_AnswersWithAnotherSshKey_IsOnInADifferentOs()
    {
        var err = "@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@\n@    WARNING: REMOTE HOST IDENTIFICATION HAS CHANGED!     @\n" +
                  "@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@\nHost key for 192.0.2.9 has changed and you have requested strict checking.\n" +
                  "Host key verification failed.\n";
        var run = new FakeRunner { Answer = (_, _) => new RunResult(255, "", err, false) };
        var s = new Sampler(M.Bolt, run, clock, () => true, name: "Bolt");
        await s.LookOnce();
        Assert.False(s.Latest!.Reachable);
        Assert.Equal("Bolt is on, but in a different OS", s.Latest.Why);
    }

    [Fact]
    public async Task Sampler_SshCantConnect_IsOffline()
    {
        var run = new FakeRunner { Answer = (_, _) => new RunResult(255, "", "ssh: connect to host 192.0.2.9 port 22: Connection timed out\n", false) };
        var s = new Sampler(M.Bolt, run, clock, () => true, name: "Bolt");
        await s.LookOnce();
        Assert.Equal("Bolt is offline", s.Latest!.Why);
    }

    [Fact]
    public async Task Sampler_SkipsWhileLookRunning()
    {
        var run = new FakeRunner { Gate = new TaskCompletionSource(), Answer = (_, _) => new RunResult(0, Sample("bolt-look.txt"), "", false) };
        var s = new Sampler(M.Bolt, run, clock, () => true);
        var first = s.LookOnce();
        await s.LookOnce();   // returns at once: a look is still running
        Assert.Single(run.Calls);
        run.Gate.SetResult();
        await first;
        Assert.NotNull(s.Latest);
    }

    [Fact]
    public async Task Sampler_CheckNow_LooksAgainAtOnce()   // the card's Check again: recheck an offline system now
    {
        var up = false;
        var run = new FakeRunner { Answer = (_, _) => up ? new RunResult(0, Sample("bolt-look.txt"), "", false) : new RunResult(255, "", "no route", false) };
        var s = new Sampler(M.Bolt, run, clock, () => false, name: "Bolt");
        await s.LookOnce();
        Assert.False(s.Latest!.Reachable);
        up = true;
        await s.CheckNow();
        Assert.True(s.Latest!.Reachable);
        Assert.Equal(2, run.Calls.Count);
    }

    [Fact]
    public async Task Sampler_CheckNow_WhileLookRunning_WaitsForIt()
    {
        var run = new FakeRunner { Gate = new TaskCompletionSource(), Answer = (_, _) => new RunResult(0, Sample("bolt-look.txt"), "", false) };
        var s = new Sampler(M.Bolt, run, clock, () => true);
        var first = s.LookOnce();
        var check = s.CheckNow();
        Assert.False(check.IsCompleted);   // not done until the running look is
        Assert.Single(run.Calls);
        run.Gate.SetResult();
        await check;
        Assert.NotNull(s.Latest);
        Assert.Single(run.Calls);
        await first;
    }

    [Fact]
    public async Task Sampler_Due_FollowsInUse_AndLooksAtOnceWhenTurnsChange()   // a look made in a free gap between an
    {                                                                              // app's short turns would otherwise wait 60 s
        var inUse = false;
        var turns = "";
        var s = new Sampler(M.Bolt, new FakeRunner(), clock, () => inUse, turns: () => turns);
        Assert.True(s.Due());   // never looked
        await s.LookOnce();
        Assert.False(s.Due());
        clock.Advance(Sampler.SecondLookAfter);
        Assert.True(s.Due());    // the second look comes soon (use and watts need two looks)
        await s.LookOnce();
        clock.Advance(TimeSpan.FromSeconds(30));
        Assert.False(s.Due());   // free: every 60 s
        turns = "g1";
        inUse = true;
        Assert.True(s.Due());   // a turn began: look now
        await s.LookOnce();
        clock.Advance(TimeSpan.FromSeconds(4));
        Assert.False(s.Due());
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.True(s.Due());   // in use: every 5 s
        await s.LookOnce();
        turns = "";
        inUse = false;
        Assert.True(s.Due());   // the turn ended: look now
    }

    [Fact]
    public void Sampler_IntervalFollowsInUse()
    {
        var inUse = true;
        var s = new Sampler(M.Atlas, new FakeRunner(), clock, () => inUse);
        Assert.Equal(TimeSpan.FromSeconds(5), s.NextDelay);
        inUse = false;
        Assert.Equal(TimeSpan.FromSeconds(60), s.NextDelay);
    }

    [Fact]
    public async Task Sampler_NoName_SaysTheKey()
    {
        var run = new FakeRunner { Answer = (_, _) => new RunResult(-1, "", "", true) };
        var s = new Sampler(new Machine("lab3"), run, clock, () => true);
        await s.LookOnce();
        Assert.Equal("lab3 is offline", s.Latest!.Why);
    }

    [Fact]
    public async Task Sampler_PcWithoutNvidiaSmi_KeepsProcessorAndMemory_NotAProblem()
    {
        // nvidia-smi isn't there (the runner can't start it): no graphics numbers, but the processor and memory are shown
        var run = new FakeRunner { Answer = (_, _) => new RunResult(-1, "", "The system cannot find the file specified.", false) };
        var s = new Sampler(Machine.Pc, run, clock, () => true, pcCpu: () => new CpuNow(23, 76, 54, 23.2, 31));
        await s.LookOnce();
        var r = s.Latest!;
        Assert.False(r.Reachable);   // the program list is unknown: nothing is decided from it
        Assert.True(r.NoGpu);
        Assert.Equal((23.0, 23.2, 31.0), (r.CpuLoadPct!.Value, r.RamUsedGb!.Value, r.RamTotalGb!.Value));
        Assert.Null(r.GpuWatts);
    }

    [Fact]
    public async Task Sampler_PcGraphicsCardFails_IsAProblem_ButKeepsProcessorAndMemory()
    {
        // nvidia-smi runs but fails (a driver reset): still a problem on the card, with the processor numbers beside it
        var run = new FakeRunner { Answer = (_, _) => new RunResult(9, "", "Unable to determine the device handle", false) };
        var s = new Sampler(Machine.Pc, run, clock, () => true, pcCpu: () => new CpuNow(23, 76, 54, 23.2, 31));
        await s.LookOnce();
        var r = s.Latest!;
        Assert.False(r.Reachable);
        Assert.False(r.NoGpu);
        Assert.Equal("can't read This PC's graphics card", r.Why);
        Assert.Equal(23.0, r.CpuLoadPct);
        Assert.Equal(31.0, r.RamTotalGb);
    }

    [Fact]
    public async Task Sampler_PcCpuMaxWatts_IsThePowerLimit_TheWattRingFillsTowardIt()
    {
        var run = new FakeRunner { Answer = (_, a) => new RunResult(0, a[0] == "-q" ? Sample("pc-pids.txt") : Sample("pc-gpu.csv"), "", false) };
        var s = new Sampler(Machine.Pc, run, clock, () => true, pcCpu: () => new CpuNow(23, 81, null, 23.2, 31), pcCpuMaxW: 162);
        await s.LookOnce();
        Assert.Equal(162, s.Latest!.CpuPowerLimitW);
        var cpu = CardMeters.Of(s.Latest).Single(m => m.Label == "CPU");
        Assert.Equal(0.5, cpu.Power!.Fraction);
    }
}
