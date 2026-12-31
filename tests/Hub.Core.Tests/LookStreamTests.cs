using Hub.Core;

namespace Hub.Core.Tests;

/// <summary>A kept-open program for the tests: answers each line sent with the lines queued in Answer (ending with the
/// sampler's end mark), or ends, or says nothing.</summary>
public sealed class FakeLineProcess : ILineProcess
{
    private readonly Queue<string?> lines = new();
    private readonly SemaphoreSlim ready = new(0);
    public readonly List<string> Sent = new();
    public Func<string[]?> Answer = () => Array.Empty<string>();   // null: the program ends instead of answering
    public bool Silent;                                             // never answers (hung)
    public bool Disposed;
    public bool Alive { get; private set; } = true;
    public int? ExitCode { get; set; }
    public string Errors { get; set; } = "";

    public Task<bool> Send(string line)
    {
        if (!Alive) return Task.FromResult(false);
        lock (Sent) Sent.Add(line);
        if (Silent) return Task.FromResult(true);
        var a = Answer();
        lock (lines)
        {
            if (a is null) { Alive = false; lines.Enqueue(null); ready.Release(); }
            else foreach (var l in a.Append(Sampler.EndMark)) { lines.Enqueue(l); ready.Release(); }
        }
        return Task.FromResult(true);
    }

    public async Task<string?> ReadLine(CancellationToken ct)
    {
        await ready.WaitAsync(ct);
        lock (lines) return lines.Dequeue();
    }

    public Task<int?> Ended(TimeSpan wait) => Task.FromResult(ExitCode);
    public void Dispose() { Disposed = true; Alive = false; }
}

public sealed class FakeLineRunner : ILineRunner
{
    public readonly List<(string Exe, string[] Args, FakeLineProcess P)> Started = new();
    public Func<FakeLineProcess?> Make = () => new FakeLineProcess();
    public ILineProcess? Start(string exe, string[] args)
    {
        var p = Make();
        if (p is not null) lock (Started) Started.Add((exe, args, p));
        return p;
    }
}

/// <summary>A Linux system's looks over one ssh kept open (a line in, one look out), instead of a new ssh for every look.</summary>
public class LookStreamTests
{
    private static string[] Look() => File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "samples", "bolt-look.txt"));
    private readonly FakeClock clock = new();
    private readonly FakeRunner once = new() { Answer = (_, _) => new RunResult(0, string.Join('\n', Look()), "", false) };
    private readonly FakeLineRunner keep = new();

    private Sampler New(Func<string?>? route = null, string? name = "Bolt") =>
        new(M.Bolt, once, clock, () => true, name: name, keep: keep, route: route) { LookLimit = TimeSpan.FromMilliseconds(300) };

    [Fact]
    public async Task KeptOpen_EveryLookIsALineOnTheSameSsh()
    {
        keep.Make = () => new FakeLineProcess { Answer = Look };
        var s = New();
        await s.LookOnce();
        Assert.True(s.Latest!.Reachable);
        Assert.Equal(80.0, s.Latest.CpuTempC);
        await s.CheckNow();
        await s.CheckNow();
        var (exe, args, p) = Assert.Single(keep.Started);   // one ssh for three looks
        Assert.Equal("ssh.exe", exe);
        Assert.Equal("bolt", args[^2]);
        Assert.Equal(Sampler.LinuxLoop, args[^1]);
        Assert.Contains("ServerAliveInterval=5", args);
        Assert.Equal(3, p.Sent.Count);
        Assert.Empty(once.Calls);                           // no ssh of its own for any of them
    }

    [Fact]
    public void TheLoop_AnswersEachLineWithOneLookAndTheEndMark()
    {
        Assert.Equal("while IFS= read -r _; do " + Sampler.LinuxLook + "; echo '" + Sampler.EndMark + "'; done", Sampler.LinuxLoop);
        Assert.Equal("##end", Sampler.EndMark);
    }

    [Fact]
    public void TheLook_AsksForTheCardsProgramsOnce()
    {
        // was twice: once for the list, once more for the tree - two lists that could disagree for one look
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(Sampler.LinuxLook, "--query-compute-apps"));
        Assert.Contains("echo '##apps'; A=$(nvidia-smi --query-compute-apps=pid,process_name,used_memory --format=csv,noheader,nounits 2>/dev/null); echo \"$A\"; ", Sampler.LinuxLook);
        Assert.Contains("echo '##tree'; for p in $(echo \"$A\" | cut -d, -f1); do ", Sampler.LinuxLook);
    }

    [Fact]
    public async Task KeptOpen_Ended_SaysWhyFromItsOwnError_WithoutASecondTry()
    {
        keep.Make = () => new FakeLineProcess { Answer = () => null, ExitCode = 255, Errors = "ssh: connect to host 192.0.2.9 port 22: Connection timed out\n" };
        var s = New();
        await s.LookOnce();
        Assert.False(s.Latest!.Reachable);
        Assert.Equal("Bolt is offline", s.Latest.Why);
        Assert.Empty(once.Calls);                           // an offline system is tried once per look, not twice
        Assert.True(keep.Started[0].P.Disposed);
        await s.CheckNow();
        Assert.Equal(2, keep.Started.Count);                // the next look opens it again
    }

    [Fact]
    public async Task KeptOpen_AnotherSshKey_IsOnInADifferentOs()
    {
        keep.Make = () => new FakeLineProcess { Answer = () => null, ExitCode = 255,
            Errors = "@    WARNING: REMOTE HOST IDENTIFICATION HAS CHANGED!     @\nHost key verification failed.\n" };
        var s = New();
        await s.LookOnce();
        Assert.Equal("Bolt is on, but in a different OS", s.Latest!.Why);
    }

    [Fact]
    public async Task KeptOpen_NoAnswerInTime_IsOffline_AndClosed()
    {
        keep.Make = () => new FakeLineProcess { Silent = true };
        var s = New();
        await s.LookOnce();
        Assert.False(s.Latest!.Reachable);
        Assert.Equal("Bolt is offline", s.Latest.Why);
        Assert.True(keep.Started[0].P.Disposed);            // a hung ssh is ended, not kept
        Assert.Empty(once.Calls);
    }

    [Fact]
    public async Task KeptOpen_BackAfterAFailure_ReadsAgain()
    {
        var up = false;
        keep.Make = () => up ? new FakeLineProcess { Answer = Look } : new FakeLineProcess { Answer = () => null, ExitCode = 255, Errors = "no route" };
        var s = New();
        await s.LookOnce();
        Assert.False(s.Latest!.Reachable);
        up = true;
        await s.CheckNow();
        Assert.True(s.Latest!.Reachable);
    }

    [Fact]
    public async Task KeptOpen_RouteChanged_OpensAgainThatWay()
    {
        var route = "198.51.100.2";
        keep.Make = () => new FakeLineProcess { Answer = Look };
        var s = New(() => route);
        await s.LookOnce();
        await s.CheckNow();
        Assert.Single(keep.Started);
        route = "192.0.2.27";                               // the hub reaches it another way now (ssh reads the address when it connects)
        await s.CheckNow();
        Assert.Equal(2, keep.Started.Count);
        Assert.True(keep.Started[0].P.Disposed);
        Assert.True(s.Latest!.Reachable);
    }

    [Fact]
    public async Task KeptOpen_EndedForAnotherReason_OneLookOfItsOwnThisTime()
    {
        keep.Make = () => new FakeLineProcess { Answer = () => null, ExitCode = 1, Errors = "" };   // not an ssh failure: the loop itself ended
        var s = New();
        await s.LookOnce();
        Assert.True(s.Latest!.Reachable);
        Assert.Single(once.Calls);
    }

    [Fact]
    public async Task KeptOpen_CantStart_OneLookOfItsOwn()
    {
        keep.Make = () => null;
        var s = New();
        await s.LookOnce();
        Assert.True(s.Latest!.Reachable);
        Assert.Single(once.Calls);
    }

    [Fact]
    public async Task WithoutKeep_EveryLookIsItsOwnSsh_AsBefore()
    {
        var s = new Sampler(M.Bolt, once, clock, () => true, name: "Bolt");
        await s.LookOnce();
        await s.CheckNow();
        Assert.Equal(2, once.Calls.Count);
        Assert.Empty(keep.Started);
    }

    [Fact]
    public async Task ThisPc_IsNeverKeptOpen()
    {
        var pc = new FakeRunner { Answer = (_, a) => new RunResult(0, a[0].StartsWith("--query-gpu") ? "12.4, 31.5, 1500, 16303, 1, 360.00" : "", "", false) };
        var s = new Sampler(Machine.Pc, pc, clock, () => true, keep: keep);
        await s.LookOnce();
        Assert.Empty(keep.Started);
    }

    [Fact]
    public async Task Stopped_ClosesTheSsh()
    {
        var p = new FakeLineProcess { Answer = Look };
        keep.Make = () => p;
        var s = New();
        using var cts = new CancellationTokenSource();
        s.Start(cts.Token);
        for (var i = 0; i < 100 && s.Latest is null; i++) await Task.Delay(20);
        Assert.NotNull(s.Latest);
        cts.Cancel();
        for (var i = 0; i < 150 && !p.Disposed; i++) await Task.Delay(20);
        Assert.True(p.Disposed);                            // no ssh left behind when the hub closes or the system is removed
    }

    [Fact]
    public async Task SecondLook_ComesSoon_ThenTheUsualRate()
    {
        // the first look has no processor use (This PC) or watts (Linux): both need two looks. Not 60 s later on a free system.
        keep.Make = () => new FakeLineProcess { Answer = Look };
        var s = new Sampler(M.Bolt, once, clock, () => false, name: "Bolt", keep: keep);
        Assert.True(s.Due());
        await s.LookOnce();
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.False(s.Due());
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.True(s.Due());                               // 2 s after the first
        await s.LookOnce();
        clock.Advance(TimeSpan.FromSeconds(59));
        Assert.False(s.Due());                              // then every 60 s while free
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.True(s.Due());
    }

    [Fact]
    public async Task KeptOpen_ConnectsToTheAddressTheHubUsesNow()
    {
        // the ssh shortcut is moved a moment after the hub picks another route: the kept-open ssh must not open on the old address
        keep.Make = () => new FakeLineProcess { Answer = Look };
        var s = New(() => "198.51.100.2");
        await s.LookOnce();
        var args = keep.Started[0].Args;
        Assert.Equal("HostName=198.51.100.2", args[Array.IndexOf(args, "bolt") - 1]);
        Assert.Equal("-o", args[Array.IndexOf(args, "bolt") - 2]);
        var none = new Sampler(M.Bolt, once, clock, () => true, name: "Bolt", keep: keep);   // no route known: the shortcut as it is
        await none.LookOnce();
        Assert.DoesNotContain(keep.Started[1].Args, a => a.StartsWith("HostName="));
    }

    [Fact]
    public async Task Disposed_ALookAskedAfterwards_StartsNothing()
    {
        keep.Make = () => new FakeLineProcess { Answer = Look };
        var s = New();
        await s.LookOnce();
        s.Dispose();
        await s.CheckNow();                                 // the card's "Check again" in the second its system is removed
        Assert.Single(keep.Started);                        // no new ssh that nobody would end
        Assert.Empty(once.Calls);
    }

    [Fact]
    public async Task ThisPc_ACounterThatFails_IsSaidOnce_NotEveryLook()
    {
        // processor numbers, graphics memory per program, the programs' parents: each was dropped without a word when it failed
        var pc = new FakeRunner { Answer = (_, a) => new RunResult(0, a[0].StartsWith("--query-gpu") ? "12.4, 31.5, 1500, 16303, 1, 360.00" : "", "", false) };
        var said = new List<string>();
        var s = new Sampler(Machine.Pc, pc, clock, () => true, pcCpu: () => throw new InvalidOperationException("the counter is gone"),
            pcGpuMem: () => throw new IOException("no such counter set"), note: said.Add);
        await s.LookOnce();
        await s.CheckNow();
        await s.CheckNow();
        Assert.True(s.Latest!.Reachable);                 // the look itself still works
        Assert.Equal(2, said.Count);                      // each failure once, not once per look
        Assert.Contains(said, l => l.StartsWith("This PC's processor numbers: System.InvalidOperationException: the counter is gone"));
        Assert.Contains(said, l => l.StartsWith("This PC's graphics memory per program: System.IO.IOException: no such counter set"));
    }

    /// <summary>Against a real system, only when HUB_LIVE_LOOK names its ssh shortcut: the real ssh.exe kept open, five looks,
    /// then the same five as an ssh each. Writes the times to HUB_LIVE_LOOK_OUT when set.</summary>
    [Fact]
    public async Task Live_RealSsh_KeptOpen_AgainstAnSshPerLook()
    {
        if (Environment.GetEnvironmentVariable("HUB_LIVE_LOOK") is not { Length: > 0 } key) return;
        async Task<List<double>> Five(Sampler s)
        {
            var ms = new List<double>();
            for (var i = 0; i < 5; i++)
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                await s.CheckNow();
                ms.Add(Math.Round(sw.Elapsed.TotalMilliseconds));
                Assert.True(s.Latest!.Reachable, s.Latest.Why);
                Assert.NotNull(s.Latest.RamTotalGb);
                Assert.NotNull(s.Latest.GpuMemTotalGb);
            }
            return ms;
        }
        using var kept = new Sampler(new Machine(key), new ProcessRunner(), new SystemClock(), () => true, name: key, keep: new LineRunner());
        using var each = new Sampler(new Machine(key), new ProcessRunner(), new SystemClock(), () => true, name: key);
        var a = await Five(kept);
        var b = await Five(each);
        var text = $"kept open: {string.Join(" / ", a)} ms; an ssh per look: {string.Join(" / ", b)} ms; programs on the card: {kept.Latest!.Compute.Count}";
        if (Environment.GetEnvironmentVariable("HUB_LIVE_LOOK_OUT") is { Length: > 0 } f) File.AppendAllText(f, key + ": " + text + "\n");
        Assert.True(a.Skip(1).Average() < b.Average(), text);   // after the first (which opens it), a kept-open look is the faster one
    }
}
