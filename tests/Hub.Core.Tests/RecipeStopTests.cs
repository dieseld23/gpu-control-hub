using Hub.Core;

namespace Hub.Core.Tests;

public class RecipeStopTests
{
    private const int OwnPid = 777;
    private readonly FakeNames names = new();
    private readonly FakeRunner run = new();

    private static StopRecipe R(int[]? pids = null, string[]? units = null) => new(pids ?? Array.Empty<int>(), units ?? Array.Empty<string>());
    private Task<string?> Check(Machine m, StopRecipe r) => RecipeCheck.Check(m, r, names, OwnPid);
    private static StopOrder Order(Machine m, StopRecipe r) => new("g1", "Delta", m, r, "stopped by you");

    [Fact]
    public async Task Check_Ok() => Assert.Null(await Check(M.Bolt, R(new[] { 10 }, new[] { "alpha-worker" })));

    [Fact]
    public async Task Check_BadUnitName_Refused() => Assert.Contains("unit", await Check(M.Bolt, R(units: new[] { "a;rm -rf" })));

    [Fact]   // systemctl would read it as an option
    public async Task Check_UnitNameStartingWithADash_Refused() => Assert.Contains("unit", await Check(M.Bolt, R(units: new[] { "-Hx@y" })));

    [Fact]
    public async Task Check_UnitsOnPc_Refused() => Assert.Contains("unit", await Check(Machine.Pc, R(units: new[] { "x" })));

    [Fact]
    public async Task Check_TooManyPids_Refused() => Assert.NotNull(await Check(Machine.Pc, R(Enumerable.Range(100, 21).ToArray())));

    [Fact]
    public async Task Check_TooManyUnits_Refused() => Assert.NotNull(await Check(M.Atlas, R(units: Enumerable.Range(0, 11).Select(i => $"u{i}").ToArray())));

    [Fact]
    public async Task Check_Pid1_Refused() => Assert.NotNull(await Check(M.Bolt, R(new[] { 1 })));

    [Fact]
    public async Task Check_ExplorerOnPc_Refused()
    {
        names.Pc[500] = "explorer.exe";
        Assert.Equal("explorer.exe is protected", await Check(Machine.Pc, R(new[] { 500 })));
    }

    [Fact]
    public async Task Check_SshdOnLinux_Refused()
    {
        names.Linux[900] = "sshd";
        Assert.Equal("sshd is protected", await Check(M.Atlas, R(new[] { 900 })));
    }

    [Fact]
    public async Task Check_OwnPid_Refused() => Assert.Equal("the hub itself is protected", await Check(Machine.Pc, R(new[] { OwnPid })));

    [Fact]
    public async Task Check_LinuxUnreachable_Allowed()
    {
        names.Unreachable = true;
        Assert.Null(await Check(M.Bolt, R(new[] { 10 })));
    }

    [Fact]
    public async Task Ask_ProtectedPid_RefusedWithReason()
    {
        names.Pc[500] = "explorer.exe";
        var h = new HubRules(new FakeClock(), T.Seeded(), (m, r) => RecipeCheck.Check(m, r, names, OwnPid));
        var a = await h.AskAsync(T.Ask("Delta", Machine.Pc, stop: R(new[] { 500 })));
        Assert.False(a.Ok);
        Assert.Equal("explorer.exe is protected", a.Why);
        Assert.Empty(h.Snapshot().Grants);
    }

    [Fact]
    public async Task Check_SystemKnownToBeOff_NoLookupOverSsh()
    {
        // the latest reading says the system doesn't answer: the name lookup would only wait out its 3 s (checked again at the stop)
        names.Linux[10] = "sshd";
        Assert.Null(await RecipeCheck.Check(M.Bolt, R(new[] { 10 }), names, OwnPid, offline: true));
        Assert.Equal(0, names.Asked);
        Assert.Equal("sshd is protected", await RecipeCheck.Check(M.Bolt, R(new[] { 10 }), names, OwnPid));
        Assert.Equal("bad unit name: -x", await RecipeCheck.Check(M.Bolt, R(units: new[] { "-x" }), names, OwnPid, offline: true));   // what needs no lookup is still checked
        names.Pc[500] = "explorer.exe";
        Assert.Equal("explorer.exe is protected", await RecipeCheck.Check(Machine.Pc, R(new[] { 500 }), names, OwnPid, offline: true));   // This PC is never "off"
    }

    [Fact]
    public async Task Pc_StopsEachPidWithTaskkillTree()
    {
        var ok = await new StopRunner(run, names, OwnPid).Stop(Order(Machine.Pc, R(new[] { 10, 11 })));
        Assert.True(ok.Ok);
        Assert.Equal(new[] { "/PID 10 /T /F", "/PID 11 /T /F" }, run.Calls.Select(c => string.Join(' ', c.Args)));
        Assert.All(run.Calls, c => Assert.Equal("taskkill.exe", c.Exe));
    }

    [Fact]
    public async Task Pc_PidNotFound_IsSuccess()
    {
        run.Answer = (_, _) => new RunResult(128, "", "ERROR: The process \"10\" not found.", false);
        Assert.True((await new StopRunner(run, names, OwnPid).Stop(Order(Machine.Pc, R(new[] { 10 })))).Ok);
    }

    [Fact]
    public async Task Pc_TaskkillFails_ReportsFirstLine()
    {
        names.Pc[10] = "python.exe";   // it still runs
        run.Answer = (_, _) => new RunResult(1, "", "ERROR: Access is denied.\r\nmore", false);
        var r = await new StopRunner(run, names, OwnPid).Stop(Order(Machine.Pc, R(new[] { 10 })));
        Assert.False(r.Ok);
        Assert.Equal("ERROR: Access is denied.", r.Why);
    }

    [Fact]
    public async Task Pc_ProtectedAtStopTime_Skipped()
    {
        names.Pc[11] = "csrss.exe";
        await new StopRunner(run, names, OwnPid).Stop(Order(Machine.Pc, R(new[] { 10, 11 })));
        Assert.Equal(new[] { "/PID 10 /T /F" }, run.Calls.Select(c => string.Join(' ', c.Args)));
    }

    [Fact]
    public async Task Linux_StopCommand_Exact()
    {
        await new StopRunner(run, names, OwnPid).Stop(Order(M.Bolt, R(new[] { 10, 11 }, new[] { "alpha-worker" })));
        var c = Assert.Single(run.Calls);
        Assert.Equal("ssh.exe", c.Exe);
        Assert.Equal(new[] { "-o", "BatchMode=yes", "-o", "ConnectTimeout=6", "bolt",
            "t() { for c in $(pgrep -P $1); do t $c; done; echo $1; }; all=\"\"; for p in 10 11; do all=\"$all $(t $p)\"; done; " +
            "for p in 10 11; do kill -TERM -- -$p; done 2>/dev/null; kill -TERM $all 2>/dev/null; " +
            // gone before the 5 s are over: on to the units at once (was a flat sleep 5)
            "i=0; while [ $i -lt 10 ]; do a=0; for p in $all; do kill -0 $p 2>/dev/null && a=1; done; [ $a = 0 ] && break; sleep 0.5; i=$((i+1)); done; " +
            "for p in 10 11; do kill -KILL -- -$p; done 2>/dev/null; kill -KILL $all 2>/dev/null; systemctl --user stop -- alpha-worker" }, c.Args);
        Assert.Equal(TimeSpan.FromSeconds(30), c.Limit);
    }

    [Fact]
    public async Task Linux_UnitsOnly_Exact()
    {
        await new StopRunner(run, names, OwnPid).Stop(Order(M.Atlas, R(units: new[] { "a", "b" })));
        Assert.Equal("systemctl --user stop -- a b", run.Calls.Single().Args[^1]);
        Assert.Equal("atlas", run.Calls.Single().Args[^2]);
    }

    [Fact]
    public async Task Linux_PidsOnly_EndsTrue()
    {
        await new StopRunner(run, names, OwnPid).Stop(Order(M.Atlas, R(new[] { 10 })));
        Assert.EndsWith("kill -KILL $all 2>/dev/null; true", run.Calls.Single().Args[^1]);   // no units: ends with true (exit 0)
    }

    [Fact]
    public async Task Linux_SshFails_ReportsFailure()
    {
        run.Answer = (_, _) => new RunResult(255, "", "ssh: connect to host bolt: timed out\n", false);
        var r = await new StopRunner(run, names, OwnPid).Stop(Order(M.Bolt, R(new[] { 10 })));
        Assert.False(r.Ok);
        Assert.Equal("ssh: connect to host bolt: timed out", r.Why);
    }

    [Fact]
    public async Task Linux_Timeout_ReportsFailure()
    {
        run.Answer = (_, _) => new RunResult(-1, "", "", true);
        var r = await new StopRunner(run, names, OwnPid, nameOf: _ => "Atlas").Stop(Order(M.Atlas, R(new[] { 10 })));
        Assert.False(r.Ok);
        Assert.Equal("the stop on Atlas didn't finish in 30 s", r.Why);   // offline answers sooner (ssh gives up after 6 s) and says so itself
    }

    [Fact]
    public async Task Pc_SeveralPids_OneAfterAnother()
    {
        // not side by side: two taskkill /T on a launcher and its child at once each list the tree first, and the one that
        // reaches the child second fails with "no running instance of the task" - a stop that worked, reported as failed
        run.Gate = new TaskCompletionSource();
        var stop = new StopRunner(run, names, OwnPid).Stop(Order(Machine.Pc, R(new[] { 10, 11, 12 })));
        await Task.Delay(150);
        Assert.Single(run.Calls);            // the second starts when the first is done
        run.Gate.SetResult();
        Assert.True((await stop).Ok);
        Assert.Equal(3, run.Calls.Count);
    }

    [Fact]
    public async Task Pc_APidNamedTwice_IsStoppedOnce()
    {
        Assert.True((await new StopRunner(run, names, OwnPid).Stop(Order(Machine.Pc, R(new[] { 10, 10, 11 })))).Ok);
        Assert.Equal(new[] { "/PID 10 /T /F", "/PID 11 /T /F" }, run.Calls.Select(c => string.Join(' ', c.Args)));
    }

    [Fact]
    public async Task Pc_TaskkillFails_ButTheProgramIsGone_CountsAsStopped()
    {
        // its parent's taskkill /T took it down first: taskkill says so with an error and an exit code that is not "not found"
        names.Pc[10] = "launcher.exe";
        run.Answer = (_, a) => a[1] == "11" ? new RunResult(1, "", "ERROR: The process with PID 11 (child process of PID 10) could not be terminated.\r\nReason: There is no running instance of the task.", false) : new RunResult(0, "", "", false);
        var r = await new StopRunner(run, names, OwnPid).Stop(Order(Machine.Pc, R(new[] { 10, 11 })));
        Assert.True(r.Ok, r.Why);
    }

    [Fact]
    public async Task Pc_SeveralPids_OneFails_ReportsIt()
    {
        names.Pc[11] = "python.exe";   // still running after its taskkill failed
        run.Answer = (_, a) => a[1] == "11" ? new RunResult(1, "", "ERROR: Access is denied.", false) : new RunResult(0, "", "", false);
        var r = await new StopRunner(run, names, OwnPid).Stop(Order(Machine.Pc, R(new[] { 10, 11, 12 })));
        Assert.False(r.Ok);
        Assert.Equal("ERROR: Access is denied.", r.Why);
        Assert.Equal(3, run.Calls.Count);   // the others were still ended
    }

    [Fact]
    public async Task EmptyRecipe_NothingRunOk()
    {
        Assert.True((await new StopRunner(run, names, OwnPid).Stop(Order(Machine.Pc, R()))).Ok);
        Assert.Empty(run.Calls);
    }
}
