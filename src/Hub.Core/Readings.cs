using System.Globalization;
using System.Text.Json.Serialization;

namespace Hub.Core;

/// <summary>A program using a graphics card for compute. MemGb is null when Windows doesn't say. Ancestors (parent first),
/// Group (process group on a Linux system) and Unit (its systemd unit there) tell which recipe covers it; /state shows
/// none of them.</summary>
public sealed record GpuProc(int Pid, string Name, double? MemGb)
{
    [JsonIgnore] public IReadOnlyList<int> Ancestors { get; init; } = Array.Empty<int>();
    [JsonIgnore] public int? Group { get; init; }
    [JsonIgnore] public string? Unit { get; init; }
}

/// <summary>This PC's processor right now: use % (as Task Manager), package power in watts, temperature (null when Windows
/// gives none).</summary>
public sealed record CpuNow(double? LoadPct, double? Watts, double? TempC, double? RamUsedGb = null, double? RamTotalGb = null)
{
    /// <summary>Every program running now; null when Windows gives no list.</summary>
    public IReadOnlyList<CpuProc>? Programs { get; init; }
}

/// <summary>A program's parents, from one process-list snapshot (pid -> parent pid). A parent counts only while it is
/// listed (running) and started no later than its child - otherwise the pid was reused by another program.</summary>
public static class ProcessTree
{
    public static IReadOnlyList<int> Chain(int pid, IReadOnlyDictionary<int, int> parentOf, Func<int, DateTimeOffset?> started, int max = 20)
    {
        var res = new List<int>();
        var seen = new HashSet<int> { pid };
        var child = pid;
        while (res.Count < max && parentOf.TryGetValue(child, out var parent) && parent > 0 && parentOf.ContainsKey(parent) && seen.Add(parent))
        {
            if (started(child) is not { } c || started(parent) is not { } p || p > c) break;
            res.Add(parent);
            child = parent;
        }
        return res;
    }
}

/// <summary>One look at a machine. Reachable false: the look failed (Why says so) and the numbers are empty.</summary>
public sealed record Reading(DateTimeOffset At, bool Reachable, string? Why, double? GpuWatts, double? GpuTempC,
    double? GpuMemUsedGb, double? GpuMemTotalGb, double? CpuLoadPct, double? CpuTempC, double? CpuWatts, long? EnergyUj,
    IReadOnlyList<GpuProc> Compute)
{
    /// <summary>Memory (RAM) in use and in all, GB, on every machine.</summary>
    public double? RamUsedGb { get; init; }
    public double? RamTotalGb { get; init; }
    /// <summary>Graphics card use in %.</summary>
    public double? GpuLoadPct { get; init; }
    /// <summary>The card's power limit in watts (nvidia-smi enforced.power.limit) and, on Linux, the processor's long-term
    /// power limit (RAPL constraint 0); null when the machine doesn't say. The Visual card's watt gauges fill toward them.</summary>
    public double? GpuPowerLimitW { get; init; }
    public double? CpuPowerLimitW { get; init; }
    /// <summary>This PC has no NVIDIA card (nvidia-smi can't be started): not a problem, the card shows the processor and
    /// memory only. The look still counts as failed (Reachable false): with no program list, nothing is decided from it.</summary>
    public bool NoGpu { get; init; }
    /// <summary>This PC only: what keeps the processor busy (BusyCpu; empty: nothing does), the programs that use the most
    /// memory, and every program (for RamUse.Of; /state shows none of that list).</summary>
    public IReadOnlyList<CpuUser> CpuBusy { get; init; } = Array.Empty<CpuUser>();
    public IReadOnlyList<RamUser> RamTop { get; init; } = Array.Empty<RamUser>();
    public IReadOnlyList<CpuProc>? Programs { get; init; }

    public static Reading Failed(DateTimeOffset at, string why) =>
        new(at, false, why, null, null, null, null, null, null, null, null, Array.Empty<GpuProc>());
}

public static class Parse
{
    private static double? Num(string? s) =>
        double.TryParse(s?.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : null;
    private static double? Gb(double? mib) => mib is null ? null : Math.Round(mib.Value / 1024, 1);

    /// <summary>"power, temperature, memory used MiB, memory total MiB" -> watts, degrees, GB, GB.</summary>
    public static (double? W, double? T, double? Used, double? Total) GpuCsv(string line)
    {
        var p = (line ?? "").Split('\n')[0].Split(',');
        string? At(int i) => i < p.Length ? p[i] : null;
        return (Num(At(0)), Num(At(1)), Gb(Num(At(2))), Gb(Num(At(3))));
    }

    /// <summary>The fifth field of the --query-gpu line: utilization.gpu in %; null when missing or [N/A].</summary>
    public static double? GpuUse(string? line)
    {
        var p = (line ?? "").Split('\n')[0].Split(',');
        return p.Length > 4 ? Num(p[4]) : null;
    }

    /// <summary>The sixth field of the --query-gpu line: enforced.power.limit in watts; null when missing, [N/A] or 0.</summary>
    public static double? GpuLimit(string? line)
    {
        var p = (line ?? "").Split('\n')[0].Split(',');
        return p.Length > 5 && Num(p[5]) is > 0 and var w ? w : null;
    }

    /// <summary>A desktop program (C+G or G) holding at least this much of the card's memory counts as using the card
    /// (a 3D editor or a game shows as C+G, as a browser does; a browser holds about 1 GB).</summary>
    public const double DesktopHeavyGb = 2.0;

    private static readonly System.Text.RegularExpressions.Regex PidInstance = new(@"^pid_(\d+)_luid_");

    /// <summary>Windows' "GPU Process Memory(pid_N_luid_..._phys_0)\Dedicated Usage" samples (bytes) -> GB per pid, the most
    /// on any one card (the processor's own graphics is a second card). Pids with nothing, and other names, are left out.</summary>
    public static IReadOnlyDictionary<int, double> GpuMemByPid(IEnumerable<(string Instance, double Bytes)> samples)
    {
        var res = new Dictionary<int, double>();
        foreach (var (inst, bytes) in samples ?? Array.Empty<(string, double)>())
        {
            var m = PidInstance.Match(inst ?? "");
            if (!m.Success || !int.TryParse(m.Groups[1].Value, out var pid) || bytes <= 0) continue;
            var gb = Math.Round(bytes / (1024.0 * 1024 * 1024), 1);
            if (gb > 0 && (!res.TryGetValue(pid, out var had) || gb > had)) res[pid] = gb;
        }
        return res;
    }

    /// <summary>`nvidia-smi -q -d PIDS`: compute programs ("Type : C"), plus desktop programs (C+G, G) holding at least
    /// DesktopHeavyGb of the card's memory by Windows' count (gpuMemGb, GB per pid; none given = compute only). Windows'
    /// number also fills in a compute program's memory when nvidia-smi says "Not available".</summary>
    public static IReadOnlyList<GpuProc> PcPids(string text, IReadOnlyDictionary<int, double>? gpuMemGb = null)
    {
        var res = new List<GpuProc>();
        int? pid = null; string? type = null, name = null; double? mem = null;
        void Flush()
        {
            double? win = pid is int p0 && gpuMemGb is not null && gpuMemGb.TryGetValue(p0, out var w) ? w : null;
            var heavyDesktop = type is "C+G" or "G" && win >= DesktopHeavyGb;
            if (pid is not null && (type == "C" || heavyDesktop)) res.Add(new GpuProc(pid.Value, Path.GetFileName(name ?? "?"), mem ?? win));
            pid = null; type = null; name = null; mem = null;
        }
        foreach (var raw in (text ?? "").Split('\n'))
        {
            var i = raw.IndexOf(':');
            if (i < 0) continue;
            var key = raw[..i].Trim();
            var val = raw[(i + 1)..].Trim();
            switch (key)
            {
                case "Process ID": Flush(); pid = int.TryParse(val, out var p) ? p : null; break;
                case "Type": type = val; break;
                case "Name": name = val; break;
                case "Used GPU Memory": mem = val.EndsWith("MiB") ? Gb(Num(val[..^3])) : null; break;
            }
        }
        Flush();
        return res;
    }

    /// <summary>One look at a Linux system (sections ##gpu ##apps ##tree ##mem ##load ##temp ##cpulimit ##energy). lastEnergy: the
    /// previous look's processor energy counter, for watts.</summary>
    public static Reading Linux(string text, DateTimeOffset at, (long uj, DateTimeOffset at)? lastEnergy)
    {
        var sec = new Dictionary<string, List<string>>();
        List<string>? cur = null;
        foreach (var raw in (text ?? "").Split('\n'))
        {
            var l = raw.TrimEnd('\r');
            if (l.StartsWith("##")) { cur = sec[l[2..].Trim()] = new(); continue; }
            if (cur is not null && l.Trim().Length > 0) cur.Add(l.Trim());
        }
        List<string> S(string k) => sec.TryGetValue(k, out var v) ? v : new();

        var gpu = GpuCsv(S("gpu").FirstOrDefault() ?? "");
        // ##tree: "pid|pgid|unit|parent grandparent ..." for each graphics-card program
        var tree = new Dictionary<int, (int? Group, string? Unit, int[] Up)>();
        foreach (var t in S("tree"))
        {
            var f = t.Split('|');
            if (f.Length < 4 || !int.TryParse(f[0].Trim(), out var tp)) continue;
            tree[tp] = (int.TryParse(f[1].Trim(), out var g) ? g : null, f[2].Trim() is { Length: > 0 } u ? u : null,
                f[3].Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(x => int.TryParse(x, out var v) ? v : 0).Where(v => v > 0).ToArray());
        }
        var apps = S("apps").Select(a => a.Split(',')).Where(a => a.Length >= 3 && int.TryParse(a[0].Trim(), out _))
            .Select(a =>
            {
                var pid = int.Parse(a[0].Trim());
                var gp = new GpuProc(pid, Path.GetFileName(a[1].Trim()), Gb(Num(a[2])));
                return tree.TryGetValue(pid, out var tr) ? gp with { Ancestors = tr.Up, Group = tr.Group, Unit = tr.Unit } : gp;
            }).ToList();

        double? load = null;
        var ld = S("load");
        if (ld.Count >= 2 && Num(ld[0].Split(' ')[0]) is double l1 && Num(ld[1]) is double n && n > 0)
            load = Math.Min(100, Math.Round(l1 / n * 100, 1));

        double? temp = null;
        var zones = S("temp").Select(z => { var i = z.LastIndexOf(' '); return (Type: i > 0 ? z[..i] : "", Milli: i > 0 ? Num(z[(i + 1)..]) : null); })
            .Where(z => z.Milli is not null).ToList();
        var pick = zones.FirstOrDefault(z => z.Type == "x86_pkg_temp");
        double? milli = pick.Milli ?? (zones.Count > 0 ? zones.Max(z => z.Milli) : null);
        if (milli is not null) temp = Math.Round(milli.Value / 100, MidpointRounding.AwayFromZero) / 10;

        // ##mem: /proc/meminfo lines (kB); in use = total - available
        double? Kb(string key) => S("mem").Select(l => l.Split(':')).Where(f => f.Length == 2 && f[0].Trim() == key)
            .Select(f => Num(f[1].Replace("kB", ""))).FirstOrDefault();
        double? ramTotal = Kb("MemTotal"), ramAvail = Kb("MemAvailable");
        long? energy = long.TryParse(S("energy").FirstOrDefault(), out var e) ? e : null;
        double? watts = null;
        if (energy is not null && lastEnergy is { } last && (at - last.at).TotalSeconds > 0 && energy.Value >= last.uj)
            watts = Math.Round((energy.Value - last.uj) / 1e6 / (at - last.at).TotalSeconds, 1);

        return new Reading(at, true, null, gpu.W, gpu.T, gpu.Used, gpu.Total, load, temp, watts, energy, apps)
        {
            RamTotalGb = ramTotal is double tk ? Math.Round(tk / 1048576, 1) : null,
            GpuLoadPct = GpuUse(S("gpu").FirstOrDefault()),
            GpuPowerLimitW = GpuLimit(S("gpu").FirstOrDefault()),
            CpuPowerLimitW = long.TryParse(S("cpulimit").FirstOrDefault(), out var uw) && uw > 0 ? Math.Round(uw / 1e6, 1) : null,
            RamUsedGb = ramTotal is double tk2 && ramAvail is double ak ? Math.Round((tk2 - ak) / 1048576, 1) : null,
        };
    }
}

public static class NotAsked
{
    /// <summary>Compute programs no grant on the machine covers, whose name isn't ignored and that no app's earlier turn
    /// covered (ownerOf, see ProgramOwners: those are listed as that app's, Theirs).</summary>
    public static IReadOnlyList<GpuProc> Of(Reading? r, IEnumerable<Grant> grantsOnMachine, IEnumerable<string> ignored,
        Func<GpuProc, string?>? ownerOf = null, IEnumerable<MineProc>? mine = null) =>
        Left(r, grantsOnMachine, ignored, mine).Where(p => ownerOf?.Invoke(p) is null).ToList();

    /// <summary>Programs no grant covers now that an app's earlier turn covered (an app's own programs show as that app's,
    /// not as not asked), with that app.</summary>
    public static IReadOnlyList<(GpuProc Proc, string App)> Theirs(Reading? r, IEnumerable<Grant> grantsOnMachine, IEnumerable<string> ignored,
        Func<GpuProc, string?> ownerOf, IEnumerable<MineProc>? mine = null) =>
        Left(r, grantsOnMachine, ignored, mine).Select(p => (p, ownerOf(p))).Where(x => x.Item2 is not null).Select(x => (x.p, x.Item2!)).ToList();

    /// <summary>The grant whose recipe names the program, one of its parents, its process group or its unit (recipes
    /// often name the ssh shell's group or cmd; the card's program is further down); null when none does.</summary>
    public static Grant? CoveredBy(GpuProc p, IEnumerable<Grant> grantsOnMachine) => grantsOnMachine.FirstOrDefault(g =>
    {
        var pids = g.Stop.Pids ?? Array.Empty<int>();
        var units = g.Stop.Units ?? Array.Empty<string>();
        return pids.Contains(p.Pid) || p.Ancestors.Any(pids.Contains) || (p.Group is int grp && pids.Contains(grp))
            || (p.Unit is string u && units.Any(x => U(x) == U(u)));
    });

    private static string U(string u) => u.EndsWith(".service", StringComparison.Ordinal) ? u[..^8] : u;

    /// <summary>Programs no grant covers that the user marked as their own ("That's me"): shown as You.</summary>
    public static IReadOnlyList<GpuProc> Yours(Reading? r, IEnumerable<Grant> grantsOnMachine, IEnumerable<MineProc>? mine)
    {
        if (r is null || !r.Reachable || mine is null) return Array.Empty<GpuProc>();
        var grants = grantsOnMachine.ToList();
        var marked = mine.ToHashSet();
        return r.Compute.Where(p => CoveredBy(p, grants) is null && marked.Contains(new MineProc(p.Pid, p.Name))).ToList();
    }

    private static IEnumerable<GpuProc> Left(Reading? r, IEnumerable<Grant> grantsOnMachine, IEnumerable<string> ignored,
        IEnumerable<MineProc>? mine = null)
    {
        if (r is null || !r.Reachable) return Array.Empty<GpuProc>();
        var grants = grantsOnMachine.ToList();
        var skip = new HashSet<string>(ignored, StringComparer.OrdinalIgnoreCase);
        var marked = (mine ?? Array.Empty<MineProc>()).ToHashSet();
        return r.Compute.Where(p => CoveredBy(p, grants) is null && !skip.Contains(p.Name) && !marked.Contains(new MineProc(p.Pid, p.Name)));
    }
}

/// <summary>Whose a program is when no turn covers it now: the app whose earlier turn covered it (learned, see
/// ProgramOwners) or else the app that registered its service (its systemd unit) on this machine; null = not asked.</summary>
public static class Ownership
{
    public static Func<GpuProc, string?> For(HubData d, Machine m, Func<GpuProc, string?>? learned)
    {
        var services = d.Apps.SelectMany(a => (a.Services ?? Array.Empty<AppService>())
            .Where(s => string.Equals(s.Machine, m.Key, StringComparison.OrdinalIgnoreCase)).Select(s => (a.Name, s.Unit))).ToList();
        return p => learned?.Invoke(p)
            ?? (p.Unit is string u ? services.FirstOrDefault(s => SameUnit(s.Unit, u)).Name : null);
    }

    /// <summary>"x.service" and "x" name the same unit.</summary>
    public static bool SameUnit(string a, string b) => string.Equals(Bare(a), Bare(b), StringComparison.Ordinal);

    private static string Bare(string u) => u.EndsWith(".service", StringComparison.Ordinal) ? u[..^8] : u;
}

/// <summary>Which app's turn covered each program on a machine, so programs an app starts (an editor, python scripts) show
/// as that app's, not "not asked". An app's short turns come one after another; a look made as a turn ended, or as the
/// next began, would list its program as not asked. A program stays the app's while every look since still lists it
/// (same pid and name); a look without it forgets it (its pid may be used again). Kept in memory only: after a hub restart
/// the next turn teaches it again. Thread-safe: the hub's tick learns, the window and /state read.</summary>
public sealed class ProgramOwners
{
    private readonly object gate = new();
    private readonly Dictionary<Machine, (DateTimeOffset At, Dictionary<int, (string Name, string App)> ByPid)> by = new();

    /// <summary>Learns from a machine's latest look and the turns on it now; an offline look changes nothing.</summary>
    public void See(Machine m, Reading? r, IEnumerable<Grant> grantsOnMachine)
    {
        if (r is null || !r.Reachable) return;
        var grants = grantsOnMachine.ToList();
        lock (gate)
        {
            if (!by.TryGetValue(m, out var e)) by[m] = e = (r.At, new Dictionary<int, (string, string)>());
            else if (e.At != r.At)
            {
                var listed = r.Compute.Select(p => (p.Pid, p.Name)).ToHashSet();
                foreach (var pid in e.ByPid.Where(kv => !listed.Contains((kv.Key, kv.Value.Name))).Select(kv => kv.Key).ToList()) e.ByPid.Remove(pid);
                by[m] = e = (r.At, e.ByPid);
            }
            foreach (var p in r.Compute)
                if (NotAsked.CoveredBy(p, grants) is { } g) e.ByPid[p.Pid] = (p.Name, g.App);
        }
    }

    /// <summary>The app whose turn covered the program on this machine; null when none did.</summary>
    public string? Of(Machine m, GpuProc p)
    {
        lock (gate) return by.TryGetValue(m, out var e) && e.ByPid.TryGetValue(p.Pid, out var o) && o.Name == p.Name ? o.App : null;
    }

    public Func<GpuProc, string?> For(Machine m) => p => Of(m, p);

    /// <summary>True while the machine's latest look lists a program an app's turn covered: looked at as often as in use.</summary>
    public bool Remembers(Machine m)
    {
        lock (gate) return by.TryGetValue(m, out var e) && e.ByPid.Count > 0;
    }
}
