namespace Hub.Core;

/// <summary>Carries out a stop: taskkill on the PC, one ssh on a Linux system. Protected programs are skipped here
/// too.</summary>
public sealed class StopRunner
{
    private readonly IRunner run;
    private readonly IProcessNames names;
    private readonly int ownPid;
    private readonly IClock clock;
    /// <summary>Slack for clocks and rounding when comparing a program's start with the recipe time.</summary>
    public const int SlackSec = 2;

    private readonly Func<Machine, string> nameOf;

    public StopRunner(IRunner run, IProcessNames names, int ownPid, IClock? clock = null, Func<Machine, string>? nameOf = null)
    {
        this.nameOf = nameOf ?? MachineNames.Of;
        this.run = run; this.names = names; this.ownPid = ownPid; this.clock = clock ?? new SystemClock();
    }

    public async Task<(bool Ok, string? Why)> Stop(StopOrder o)
    {
        var pids = await Unprotected(o.Machine, o.Stop.Pids ?? Array.Empty<int>());
        var units = o.Stop.Units ?? Array.Empty<string>();
        if (o.Machine == Machine.Pc)
        {
            // A pid whose program started after the recipe was accepted belongs to someone else now: counts as gone.
            if (o.RecipeAt is { } at && pids.Length > 0)
            {
                var started = await names.Started(pids);
                pids = pids.Where(p => started.TryGetValue(p, out var s) && s <= at.AddSeconds(SlackSec)).ToArray();
            }
            return await StopPc(pids);
        }
        int? minAge = o.RecipeAt is { } t ? Math.Max(0, (int)Math.Floor((clock.Now - t).TotalSeconds) - SlackSec) : null;
        return await StopLinux(o.Machine, pids, units, minAge);
    }

    private async Task<int[]> Unprotected(Machine m, int[] pids)
    {
        pids = pids.Where(p => p > 1 && !(m == Machine.Pc && p == ownPid)).ToArray();
        if (pids.Length == 0) return pids;
        try
        {
            var found = await names.Names(m, pids);
            return pids.Where(p => !(found.TryGetValue(p, out var n) && RecipeCheck.IsProtected(m, n))).ToArray();
        }
        catch (Exception) { return pids; }   // system unreachable: the ssh below reports it
    }

    /// <summary>One taskkill /T per program, one after another (never side by side: two of them on a launcher and its child
    /// each list the tree first, and the second to reach the child fails with "no running instance" - a stop that worked,
    /// said as failed). "Not found" is fine. Any other error counts only while the program still runs: one its parent's
    /// taskkill took down first is stopped all the same. Every program is tried; the first real failure is said.</summary>
    private async Task<(bool, string?)> StopPc(int[] pids)
    {
        string? first = null;
        foreach (var pid in pids.Distinct())
        {
            var r = await run.Run("taskkill.exe", new[] { "/PID", pid.ToString(), "/T", "/F" }, TimeSpan.FromSeconds(20));
            var why = r.TimedOut ? $"taskkill of {pid} didn't finish"
                : r.ExitCode != 0 && r.ExitCode != 128 ? Ssh.FirstLine(r.StdErr + "\n" + r.StdOut) : null;
            if (why is not null && await StillRuns(pid)) first ??= why;
        }
        return first is null ? (true, null) : (false, first);
    }

    /// <summary>Does this PC still run pid? Not knowing counts as yes (the failure stands).</summary>
    private async Task<bool> StillRuns(int pid)
    {
        try { return (await names.Names(Machine.Pc, new[] { pid })).ContainsKey(pid); }
        catch (Exception) { return true; }
    }

    private async Task<(bool, string?)> StopLinux(Machine m, int[] pids, string[] units, int? minAge)
    {
        if (pids.Length == 0 && units.Length == 0) return (true, null);
        var parts = new List<string>();
        if (pids.Length > 0)
        {
            var list = string.Join(' ', pids);
            // Each named program ends with its whole tree (children of children: the card's program is often a grandchild
            // of the ssh shell a client's recipe names) and its process group, as taskkill /T does on the PC. The tree is
            // listed before the TERM, so children re-parented by it still get the KILL.
            var tree = "t() { for c in $(pgrep -P $1); do t $c; done; echo $1; }";
            // After the TERM: wait until every one of them is gone, 5 s at most (10 looks half a second apart), then KILL
            // what is left. Programs that end at once no longer cost a flat 5 s.
            const string gone = "i=0; while [ $i -lt 10 ]; do a=0; for p in $all; do kill -0 $p 2>/dev/null && a=1; done; [ $a = 0 ] && break; sleep 0.5; i=$((i+1)); done";
            string Ends(string set) =>
                $"all=\"\"; for p in {set}; do all=\"$all $(t $p)\"; done; " +
                $"for p in {set}; do kill -TERM -- -$p; done 2>/dev/null; kill -TERM $all 2>/dev/null; {gone}; " +
                $"for p in {set}; do kill -KILL -- -$p; done 2>/dev/null; kill -KILL $all 2>/dev/null";
            if (minAge is int age)
            {
                // Checked in the same ssh as the kill: only programs running at least since the recipe was accepted.
                parts.Add($"ok=\"\"; for p in {list}; do e=$(ps -o etimes= -p $p 2>/dev/null | tr -d ' '); if [ -n \"$e\" ] && [ \"$e\" -ge {age} ]; then ok=\"$ok $p\"; fi; done");
                parts.Add(tree);
                parts.Add(Ends("$ok"));
            }
            else
            {
                parts.Add(tree);
                parts.Add(Ends(list));
            }
        }
        parts.Add(units.Length > 0 ? "systemctl --user stop -- " + string.Join(' ', units) : "true");
        var r = await run.Run("ssh.exe", Ssh.Args(m, string.Join("; ", parts)), TimeSpan.FromSeconds(30));
        // a system that is off answers within ssh's own 6 s (exit 255, said below): 30 s means the stop itself hung
        if (r.TimedOut) return (false, $"the stop on {nameOf(m)} didn't finish in 30 s");
        if (r.ExitCode != 0) return (false, Ssh.FirstLine(r.StdErr) is { Length: > 0 } w ? w : $"exit code {r.ExitCode}");
        return (true, null);
    }
}
