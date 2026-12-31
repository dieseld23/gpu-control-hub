namespace Hub.Core;

/// <summary>Looks at one machine every 5 s while it is in use, every 60 s while free, and at once when its turns change
/// (checked every second); each look has a 10 s limit and a look still running skips the next. A Linux system's looks
/// go over one ssh kept open (a line in, one look out) when a line runner is given: no login per look.</summary>
public sealed class Sampler : ISampler, IDisposable
{
    public static readonly TimeSpan InUseEvery = TimeSpan.FromSeconds(5), FreeEvery = TimeSpan.FromSeconds(60), Limit = TimeSpan.FromSeconds(10);

    public const string LinuxLook =
        "echo '##gpu'; nvidia-smi --query-gpu=power.draw,temperature.gpu,memory.used,memory.total,utilization.gpu,enforced.power.limit --format=csv,noheader,nounits; " +
        // the card's programs, asked for once and used twice (the list, and the pids for the tree): one nvidia-smi run less
        // per look, and the two can't disagree
        "echo '##apps'; A=$(nvidia-smi --query-compute-apps=pid,process_name,used_memory --format=csv,noheader,nounits 2>/dev/null); echo \"$A\"; " +
        // each graphics-card program's process group, systemd unit and parents (which stop recipe covers it)
        "echo '##tree'; for p in $(echo \"$A\" | cut -d, -f1); do c=\"\"; a=$p; i=0; " +
        "while [ $i -lt 20 ]; do a=$(awk '/^PPid:/{print $2}' /proc/$a/status 2>/dev/null); if [ -z \"$a\" ] || [ \"$a\" -le 1 ]; then break; fi; c=\"$c $a\"; i=$((i+1)); done; " +
        "echo \"$p|$(ps -o pgid= -p $p 2>/dev/null | tr -d ' ')|$(grep -o '[^/]*\\.service' /proc/$p/cgroup 2>/dev/null | tail -1)|$c\"; done; " +
        "echo '##mem'; grep -E '^(MemTotal|MemAvailable):' /proc/meminfo; " +
        "echo '##load'; cat /proc/loadavg; nproc; " +
        "echo '##temp'; for z in /sys/class/thermal/thermal_zone*; do echo \"$(cat $z/type) $(cat $z/temp)\"; done; " +
        "echo '##cpulimit'; cat /sys/class/powercap/intel-rapl:0/constraint_0_power_limit_uw 2>/dev/null; " +
        "echo '##energy'; sudo -n cat /sys/class/powercap/intel-rapl:0/energy_uj 2>/dev/null";

    /// <summary>The kept-open ssh answers each line it reads with one look, then this line.</summary>
    public const string EndMark = "##end";
    public static readonly string LinuxLoop = "while IFS= read -r _; do " + LinuxLook + "; echo '" + EndMark + "'; done";
    /// <summary>How long one look may take (tests shorten it).</summary>
    public TimeSpan LookLimit { get; init; } = Limit;

    private readonly Machine m;
    private readonly IRunner run;
    private readonly IClock clock;
    private readonly Func<bool> inUse;
    private readonly object gate = new();
    private Task? look;
    private (long, DateTimeOffset)? lastEnergy;
    private readonly Func<int[], IReadOnlyDictionary<int, IReadOnlyList<int>>>? pcAncestors;
    private readonly Func<CpuNow?>? pcCpu;
    private readonly Func<IReadOnlyDictionary<int, double>>? pcGpuMem;
    private volatile string name;

    /// <summary>pcAncestors (This PC): the parents of each graphics-card pid (see ProcessTree), so a recipe naming a parent
    /// (cmd, a launcher) covers the program on the card. pcCpu (This PC): processor use, power and temperature. pcGpuMem
    /// (This PC): Windows' graphics memory per pid in GB (Parse.GpuMemByPid), so a heavy desktop program counts.</summary>
    /// <summary>turns: the machine's turns as one string (ids and recipes); a change means look now (a look made in a free
    /// gap between an app's short turns would wait 60 s, and the card would show the app's program as not asked).</summary>
    public Sampler(Machine m, IRunner run, IClock clock, Func<bool> inUse,
        Func<int[], IReadOnlyDictionary<int, IReadOnlyList<int>>>? pcAncestors = null, Func<CpuNow?>? pcCpu = null, string? name = null,
        Func<IReadOnlyDictionary<int, double>>? pcGpuMem = null, Func<string>? turns = null, double? pcCpuMaxW = null,
        ILineRunner? keep = null, Func<string?>? route = null, Action<string>? note = null, int? pcThreads = null)
    {
        busyCpu = new BusyCpu(pcThreads ?? Environment.ProcessorCount);
        this.note = note;
        this.name = name ?? MachineNames.Of(m); this.m = m; this.run = run; this.clock = clock; this.inUse = inUse; this.pcAncestors = pcAncestors; this.pcCpu = pcCpu; this.pcGpuMem = pcGpuMem; this.turns = turns; this.pcCpuMaxW = pcCpuMaxW;
        this.keep = m == Machine.Pc ? null : keep; this.route = route;
    }

    /// <summary>Where a part of a look that failed is said (the log): each distinct failure once - a counter that is gone
    /// fails at every look. The look goes on without that part, as before.</summary>
    private readonly Action<string>? note;
    private readonly ErrorNotes failures = new();
    private void Say(string what, Exception e) { if (note is not null && failures.Line(what, e) is { } line) note(line); }

    /// <summary>keep: starts the kept-open ssh (null: every look is an ssh of its own, as before). route: the address the
    /// hub reaches the system at now; when it changes the ssh is opened again (ssh reads the address when it connects).</summary>
    private readonly ILineRunner? keep;
    private readonly Func<string?>? route;
    private ILineProcess? open;
    private string? openRoute;
    private readonly BusyCpu busyCpu;   // This PC: which programs keep its processor busy
    /// <summary>The processor and memory numbers of this look put on a reading of This PC.</summary>
    private Reading WithPrograms(Reading r, CpuNow? c) =>
        r with { CpuBusy = busyCpu.See(clock.Now, c?.LoadPct, c?.Programs), RamTop = RamUse.Top(c?.Programs), Programs = c?.Programs };

    private int looks;   // looks made so far (the second one comes soon)

    /// <summary>The second look comes this soon after the first: processor use (This PC) and watts (Linux) need two.</summary>
    public static readonly TimeSpan SecondLookAfter = TimeSpan.FromSeconds(2);

    /// <summary>This PC's processor power limit from the config (Windows doesn't say it): the CPU watt ring fills toward it.</summary>
    private readonly double? pcCpuMaxW;

    private readonly Func<string>? turns;
    private DateTimeOffset? lastAt;
    private string? lastTurns;

    /// <summary>A look is due: never looked, the turns changed since the last look, or its interval (5 s in use, 60 s free)
    /// has passed.</summary>
    public bool Due()
    {
        lock (gate)
            return lastAt is not { } at || (turns?.Invoke() ?? "") != lastTurns || clock.Now - at >= (looks < 2 ? SecondLookAfter : NextDelay);
    }

    public Machine Machine => m;
    /// <summary>A system renamed in Settings: the same sampler goes on (its energy baseline kept), under the new name.</summary>
    public void Rename(string newName) => name = newName;
    public Reading? Latest { get; private set; }
    /// <summary>A busy processor is looked at often too: its programs may be gone by the next slow look.</summary>
    public TimeSpan NextDelay => inUse() || (m == Machine.Pc && Latest?.CpuLoadPct >= BusyCpu.BusyPct) ? InUseEvery : FreeEvery;

    /// <summary>One look; a look still running is skipped (the timer's next look comes soon anyway).</summary>
    public Task LookOnce() { lock (gate) return closed || look is { IsCompleted: false } ? Task.CompletedTask : look = Look(); }

    /// <summary>One look now (the card's Check again): a look still running is waited for, not doubled.</summary>
    public Task CheckNow() { lock (gate) return look is { IsCompleted: false } ? look : closed ? Task.CompletedTask : look = Look(); }

    private async Task Look()
    {
        lastAt = clock.Now;   // under the gate: Look starts only from LookOnce or CheckNow
        lastTurns = turns?.Invoke() ?? "";
        looks++;
        try { Latest = m == Machine.Pc ? await LookPc() : await LookLinux(); }
        catch (Exception e) { Latest = Reading.Failed(clock.Now, $"can't read {name}: {e.Message}"); }
    }

    private async Task<Reading> LookPc()
    {
        var gpu = await run.Run("nvidia-smi.exe", new[] { "--query-gpu=power.draw,temperature.gpu,memory.used,memory.total,utilization.gpu,enforced.power.limit", "--format=csv,noheader,nounits" }, Limit);
        if (gpu.TimedOut || gpu.ExitCode != 0)
        {
            // the processor and memory numbers either way; -1 = the runner couldn't start nvidia-smi (no NVIDIA card here)
            var noGpu = !gpu.TimedOut && gpu.ExitCode == -1;
            CpuNow? c = null;
            try { c = pcCpu?.Invoke(); } catch (Exception e) { Say("This PC's processor numbers", e); }
            return WithPrograms(Reading.Failed(clock.Now, noGpu ? "no NVIDIA graphics card found (nvidia-smi is missing)" : "can't read This PC's graphics card")
                with { NoGpu = noGpu, CpuLoadPct = c?.LoadPct, CpuTempC = c?.TempC, CpuWatts = c?.Watts, RamUsedGb = c?.RamUsedGb, RamTotalGb = c?.RamTotalGb, CpuPowerLimitW = pcCpuMaxW }, c);
        }
        var pids = await run.Run("nvidia-smi.exe", new[] { "-q", "-d", "PIDS" }, Limit);
        var g = Parse.GpuCsv(gpu.StdOut);
        IReadOnlyDictionary<int, double>? mem = null;
        try { mem = pcGpuMem?.Invoke(); } catch (Exception e) { Say("This PC's graphics memory per program", e); }   // compute programs only this time
        IReadOnlyList<GpuProc> compute = pids.TimedOut || pids.ExitCode != 0 ? Array.Empty<GpuProc>() : Parse.PcPids(pids.StdOut, mem);
        if (pcAncestors is not null && compute.Count > 0)
        {
            try
            {
                var up = pcAncestors(compute.Select(p => p.Pid).ToArray());
                compute = compute.Select(p => up.TryGetValue(p.Pid, out var a) ? p with { Ancestors = a } : p).ToList();
            }
            catch (Exception e) { Say("This PC's program parents", e); }   // shown as not asked this time
        }
        CpuNow? cpu = null;
        try { cpu = pcCpu?.Invoke(); } catch (Exception e) { Say("This PC's processor numbers", e); }
        return WithPrograms(new Reading(clock.Now, true, null, g.W, g.T, g.Used, g.Total, cpu?.LoadPct, cpu?.TempC, cpu?.Watts, null, compute)
            { RamUsedGb = cpu?.RamUsedGb, RamTotalGb = cpu?.RamTotalGb, GpuLoadPct = Parse.GpuUse(gpu.StdOut), GpuPowerLimitW = Parse.GpuLimit(gpu.StdOut), CpuPowerLimitW = pcCpuMaxW }, cpu);
    }

    private async Task<Reading> LookLinux()
    {
        if (keep is not null && await LookOpen() is { } kept) return kept;
        var r = await run.Run("ssh.exe", Ssh.Args(m, LinuxLook), LookLimit);
        if (r.TimedOut || r.ExitCode == 255) return Reading.Failed(clock.Now, r.TimedOut ? $"{name} is offline" : SystemSetup.LookFailed(name, r.StdErr));
        return Read(r.StdOut);
    }

    private Reading Read(string text)
    {
        var reading = Parse.Linux(text, clock.Now, lastEnergy);
        if (reading.EnergyUj is long uj) lastEnergy = (uj, reading.At);
        return reading;
    }

    /// <summary>One look over the kept-open ssh (opened first when there is none, or when the route changed). When that ssh
    /// can't connect or goes away, the reading says so from its own error - the system is not tried a second time for the
    /// same look. Null: no kept-open ssh this time (it couldn't start, or its loop ended for another reason): the caller
    /// makes one look of its own, and the next look opens it again.</summary>
    private async Task<Reading?> LookOpen()
    {
        var at = route?.Invoke();
        if (open is not null && (!open.Alive || at != openRoute)) Close();
        if (open is null)
        {
            open = keep!.Start("ssh.exe", Ssh.KeepArgs(m, LinuxLoop, at));
            openRoute = at;
            if (open is null) return null;
        }
        using var limit = new CancellationTokenSource(LookLimit);
        try
        {
            if (await open.Send("look"))
            {
                var text = new System.Text.StringBuilder();
                while (await open.ReadLine(limit.Token) is { } line)
                {
                    if (line.TrimEnd('\r') == EndMark) return Read(text.ToString());
                    text.Append(line).Append('\n');
                }
            }
            // it ended: an ssh that couldn't connect or lost its system exits with 255 and says why
            var code = await open.Ended(TimeSpan.FromSeconds(2));
            var errors = open.Errors;
            Close();
            return code == 255 ? Reading.Failed(clock.Now, SystemSetup.LookFailed(name, errors)) : null;
        }
        catch (OperationCanceledException)
        {
            Close();   // no answer within the limit: a hung ssh is not kept
            return Reading.Failed(clock.Now, $"{name} is offline");
        }
    }

    /// <summary>Ends the kept-open ssh, if any (a sampler that was started ends it itself when it is stopped).</summary>
    public void Dispose() { closed = true; Close(); }

    /// <summary>Stopped (the hub closes, or the system was removed): no further look starts - it would open an ssh nobody ends.</summary>
    private volatile bool closed;

    private void Close()
    {
        try { open?.Dispose(); } catch (Exception) { /* ending it failed: nothing more to do */ }
        open = null;
    }

    public void Start(CancellationToken ct) => _ = Task.Run(async () =>
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                // nothing may end this loop: the machine's numbers would freeze and still look live
                try { if (Due()) await LookOnce(); }
                catch (Exception e) { Latest = Reading.Failed(clock.Now, $"can't read {name}: {e.Message}"); }
                try { await Task.Delay(TimeSpan.FromSeconds(1), ct); } catch (OperationCanceledException) { break; }
            }
        }
        finally
        {
            // the hub closes or the system was removed: no ssh left behind (after a look still running, which uses it)
            Task? last;
            lock (gate) last = look;
            closed = true;
            if (last is not null) { try { await last; } catch (Exception) { /* its own business */ } }
            Close();
        }
    }, ct);
}
