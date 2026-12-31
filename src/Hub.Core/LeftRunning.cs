namespace Hub.Core;

/// <summary>An app's program left running (say, a service started at boot that sits idle while the app isn't open): the
/// time since no turn of that app on the machine has used it. Shown once that is After or longer, so an app's short turns
/// (30 s apart) don't flash it. In memory only: after a hub restart the time starts again.
/// Thread-safe: the hub's tick sees, the window and /state read.</summary>
public sealed class LeftRunning
{
    public static readonly TimeSpan After = TimeSpan.FromMinutes(5);
    private readonly object gate = new();
    private readonly Dictionary<Machine, Dictionary<(int Pid, string Name), DateTimeOffset>> by = new();

    /// <summary>theirs: the machine's app programs no turn covers now (NotAsked.Theirs). A program whose app has a turn on
    /// the machine (not being stopped) is in use; one no longer listed is forgotten.</summary>
    public void See(Machine m, IEnumerable<(GpuProc Proc, string App)> theirs, IEnumerable<Grant> grantsOnMachine, DateTimeOffset now)
    {
        var busy = grantsOnMachine.Where(g => g.StopAt is null).Select(g => g.App).ToHashSet(StringComparer.OrdinalIgnoreCase);
        lock (gate)
        {
            if (!by.TryGetValue(m, out var seen)) by[m] = seen = new();
            var idle = theirs.Where(t => !busy.Contains(t.App)).Select(t => (t.Proc.Pid, t.Proc.Name)).ToHashSet();
            foreach (var k in seen.Keys.Where(k => !idle.Contains(k)).ToList()) seen.Remove(k);
            foreach (var k in idle) seen.TryAdd(k, now);
        }
    }

    /// <summary>When the program's app stopped using it, once that is After or longer ago; else null.</summary>
    public DateTimeOffset? Since(Machine m, GpuProc p, DateTimeOffset now)
    {
        lock (gate)
            return by.TryGetValue(m, out var seen) && seen.TryGetValue((p.Pid, p.Name), out var at) && now - at >= After ? at : null;
    }

    public Func<GpuProc, DateTimeOffset?> For(Machine m, DateTimeOffset now) => p => Since(m, p, now);
}
