using Hub.Core;

namespace Hub.Core.Tests;

/// <summary>The route keeper checks each system's routes, moves its ssh shortcut when the best working route changes, says
/// so once, keeps quiet while a system is off, checks cables between two systems over ssh, and puts the first network
/// address back when the hub closes.</summary>
public sealed class RouteKeeperTests
{
    private sealed class FakeProbe : ITcpProbe
    {
        public readonly Dictionary<string, double?> Up = new();
        public int Calls;
        public Task<double?> Ms(string address, int port, TimeSpan timeout)
        {
            Interlocked.Increment(ref Calls);
            return Task.FromResult(Up.TryGetValue(address, out var ms) ? ms : null);
        }
    }

    private sealed class FakeShortcut : IShortcut
    {
        public readonly List<(string Key, string Address)> Calls = new();
        public string? Fail;
        public Task<string?> Point(string key, string address, string? user = null) { Calls.Add((key, address)); Users.Add(user); return Task.FromResult(Fail); }
        public List<string?> Users { get; } = new();
    }

    private const string Cable = "198.51.100.2", Eth = "192.0.2.26", Wifi = "192.0.2.27";
    private readonly FakeClock clock = new();
    private readonly FakeProbe probe = new();
    private readonly FakeShortcut ssh = new();
    private readonly FakeRunner run = new();
    private readonly List<string> log = new();
    private readonly HubData d = Data();
    private RouteKeeper New() => new(() => d, new RouteBook(), probe, ssh, run, clock, log.Add);

    private static HubData Data()
    {
        var d = T.Seeded();
        d.Systems = new() { new("atlas", "Atlas", Eth, "user", new[] { new NetAddress("Ethernet", Eth), new NetAddress("Wi-Fi", Wifi) }) };
        d.CableLinks.Add(new CableLink("c1", "Cable", Machine.Pc, "198.51.100.1", M.Atlas, Cable));
        return d;
    }

    private async Task Rounds(RouteKeeper k, int n)
    {
        for (var i = 0; i < n; i++) { clock.Advance(TimeSpan.FromSeconds(10)); await k.StepAsync(); }
    }

    [Fact]
    public async Task Start_MovesStaleCableShortcut_ToWorkingNetwork()
    {
        // the shortcut was left on the cable (the hub didn't close cleanly) and the cable is unplugged now
        probe.Up[Eth] = 0.4;
        probe.Up[Wifi] = 3.0;
        await New().StartAsync();
        Assert.Equal(new[] { ("atlas", Eth) }, ssh.Calls);
        Assert.Equal(new[] { "Atlas now via Ethernet (192.0.2.26)" }, log);
    }

    [Fact]
    public async Task Moves_CarryTheSystemsLinuxUser()
    {
        // so a system added through the API (no shortcut yet) gets its user, not this PC's Windows user
        probe.Up[Eth] = 0.4;
        await New().StartAsync();
        Assert.Equal(new string?[] { d.Systems.Single().User }, ssh.Users);
    }

    [Fact]
    public async Task Switch_PointsAndLogsOnce()
    {
        probe.Up[Cable] = 0.2;
        probe.Up[Eth] = 0.4;
        var k = New();
        await k.StartAsync();
        probe.Up[Cable] = null;                     // the cable is pulled
        await Rounds(k, 5);
        Assert.Equal(new[] { ("atlas", Cable), ("atlas", Eth) }, ssh.Calls);
        Assert.Equal(new[] { "Atlas now via Cable (198.51.100.2)", "Atlas now via Ethernet (192.0.2.26)" }, log);
    }

    [Fact]
    public async Task AllDown_NoPointNoLog_ManyRounds()
    {
        var k = New();
        await k.StartAsync();
        var calls = ssh.Calls.Count;
        Assert.Equal(new[] { "can't reach Atlas on any route" }, log);
        await Rounds(k, 20);
        Assert.Equal(calls, ssh.Calls.Count);
        Assert.Single(log);
    }

    [Fact]
    public async Task Off_Then_On_SaysOnceEach()
    {
        probe.Up[Eth] = 0.4;
        var k = New();
        await k.StartAsync();
        probe.Up[Eth] = null;
        await Rounds(k, 6);
        probe.Up[Eth] = 0.4;
        await Rounds(k, 3);
        Assert.Equal(new[] { "Atlas now via Ethernet (192.0.2.26)", "can't reach Atlas on any route" }, log);
        Assert.Equal(new[] { ("atlas", Eth) }, ssh.Calls);
    }

    [Fact]
    public async Task EditRemovesCurrentAddress_RepointsNextRound()
    {
        probe.Up[Eth] = 0.4;
        probe.Up[Wifi] = 3.0;
        var k = New();
        await k.StartAsync();
        d.Systems[0] = d.Systems[0] with { Networks = new[] { new NetAddress("Wi-Fi", Wifi) } };   // Ethernet removed in Settings
        await k.StepAsync();
        Assert.Equal(new[] { ("atlas", Eth), ("atlas", Wifi) }, ssh.Calls);
        Assert.Equal("Atlas now via Wi-Fi (192.0.2.27)", log[^1]);
    }

    [Fact]
    public async Task AllDown_EditRemovesPointedAddress_MovesToNewFirst()
    {
        var k = New();
        await k.StartAsync();                                              // off: the shortcut stays on Ethernet (first)
        d.Systems[0] = d.Systems[0] with { Networks = new[] { new NetAddress("Wi-Fi", Wifi) } };
        await k.StepAsync();
        Assert.Equal(("atlas", Wifi), ssh.Calls[^1]);
        Assert.Equal(new[] { "can't reach Atlas on any route" }, log);    // a quiet move
    }

    [Fact]
    public async Task AllDown_StartMoveFailed_SaidAndRetried()
    {
        ssh.Fail = "bad config";
        var k = New();
        await k.StartAsync();
        Assert.Contains("couldn't move Atlas's ssh shortcut: bad config", log);
        ssh.Fail = null;
        await Rounds(k, 6);
        Assert.Equal(("atlas", Eth), ssh.Calls[^1]);
        var n = ssh.Calls.Count;
        await Rounds(k, 6);
        Assert.Equal(n, ssh.Calls.Count);
    }

    [Fact]
    public async Task Tick_SlowCableCheck_DoesNotHoldRouteSteps()
    {
        d.Systems.Add(new("bolt", "Bolt", "192.0.2.22", "bolt"));
        d.CableLinks.Add(new CableLink("c2", "Cable 2", M.Atlas, "203.0.113.1", M.Bolt, "203.0.113.2"));
        probe.Up[Eth] = 0.4;
        run.Gate = new();                                                  // the cable check's ssh hangs
        var k = New();
        var errors = new List<Exception>();
        k.Start(errors.Add);
        await k.StepDone(TimeSpan.FromSeconds(5));
        k.Tick(errors.Add);                                                // a route step, and the cable check (due at once)
        await k.StepDone(TimeSpan.FromSeconds(5));
        for (var i = 0; i < 300 && run.Calls.Count == 0; i++) await Task.Delay(10);   // the cable check starts in the background
        Assert.Single(run.Calls);
        var before = probe.Calls;
        clock.Advance(TimeSpan.FromSeconds(70));
        k.Tick(errors.Add);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        await k.StepDone(TimeSpan.FromSeconds(5));
        Assert.True(sw.ElapsedMilliseconds < 2000);                       // the hanging cable check isn't waited for
        Assert.True(probe.Calls > before);                                 // routes are still checked meanwhile
        Assert.Single(run.Calls);                                          // and the cable check isn't started twice
        run.Gate.SetResult();
        Assert.Empty(errors);
    }

    [Fact]
    public async Task FailedPoint_SaidOnce_RetriedLater()
    {
        probe.Up[Eth] = 0.4;
        ssh.Fail = "bad config";
        var k = New();
        await k.StartAsync();
        await Rounds(k, 3);
        Assert.Equal(new[] { "couldn't move Atlas's ssh shortcut: bad config" }, log);
        ssh.Fail = null;
        await Rounds(k, 3);                         // retried 60 s after the failure
        Assert.Equal("Atlas now via Ethernet (192.0.2.26)", log[^1]);
        var n = ssh.Calls.Count;
        await Rounds(k, 3);
        Assert.Equal(n, ssh.Calls.Count);
    }

    [Fact]
    public async Task FailedPoint_NotRetriedEverySecond()
    {
        probe.Up[Eth] = 0.4;
        ssh.Fail = "bad config";
        var k = New();
        await k.StartAsync();
        for (var i = 0; i < 59; i++) { clock.Advance(TimeSpan.FromSeconds(1)); await k.StepAsync(); }
        Assert.Single(ssh.Calls);
        clock.Advance(TimeSpan.FromSeconds(1));
        await k.StepAsync();
        Assert.Equal(2, ssh.Calls.Count);
        Assert.Single(log);
    }

    [Fact]
    public async Task FailedPoint_RouteChanges_TriedAtOnce()
    {
        probe.Up[Eth] = 0.4;
        probe.Up[Wifi] = 3.0;
        ssh.Fail = "bad config";
        var k = New();
        await k.StartAsync();
        probe.Up[Eth] = null;
        for (var i = 0; i < 20 && ssh.Calls.Count < 2; i++) { clock.Advance(TimeSpan.FromSeconds(1)); await k.StepAsync(); }
        Assert.Equal(("atlas", Wifi), ssh.Calls[^1]);
        Assert.True(clock.Now - new FakeClock().Now < TimeSpan.FromSeconds(60));
    }

    [Fact]
    public async Task PairStep_UsesSshFromOneEnd_RecordsUpDown()
    {
        d.Systems.Add(new("bolt", "Bolt", "192.0.2.22", "bolt"));
        d.CableLinks.Add(new CableLink("c2", "Cable 2", M.Atlas, "203.0.113.1", M.Bolt, "203.0.113.2"));
        var k = New();
        Assert.Null(k.PairUp.GetValueOrDefault("c2"));
        run.Answer = (_, _) => new RunResult(0, "", "", false);
        await k.PairStepAsync();
        Assert.True(k.PairUp["c2"]);
        var (exe, args, _) = run.Calls.Single();
        Assert.Equal("ssh.exe", exe);
        Assert.Equal(new[] { "-o", "BatchMode=yes", "-o", "ConnectTimeout=6", "atlas", "timeout 1 bash -c '</dev/tcp/203.0.113.2/22'" }, args);
        Assert.False(k.PairUp.ContainsKey("c1"));                         // the PC's own cable is checked from here, not over ssh
        run.Answer = (_, _) => new RunResult(1, "", "", false);
        await k.PairStepAsync();
        Assert.False(k.PairUp["c2"]);
        Assert.Equal("Cable 2 (Atlas - Bolt) is down", log[^1]);
        run.Answer = (_, _) => new RunResult(255, "", "ssh: connect to host atlas port 22: Connection timed out", false);
        await k.PairStepAsync();
        Assert.Null(k.PairUp["c2"]);                                       // Atlas itself is off: can't tell
    }

    [Fact]
    public async Task WriteBack_PointsEverySystemToFirstNetwork()
    {
        probe.Up[Cable] = 0.2;
        var k = New();
        await k.StartAsync();
        await k.WriteBackAsync();
        Assert.Equal(("atlas", Eth), ssh.Calls[^1]);
    }
}
