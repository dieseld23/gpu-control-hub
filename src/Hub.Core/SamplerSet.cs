namespace Hub.Core;

/// <summary>What SamplerSet runs for each machine (Sampler; a stand-in in tests).</summary>
public interface ISampler
{
    Reading? Latest { get; }
    void Start(CancellationToken ct);
    void Rename(string name);
    /// <summary>Look now (the card's Check again); a look already running is waited for, not doubled.</summary>
    Task CheckNow();
}

/// <summary>One sampler per machine: This PC and each system in Settings. Sync looks at the systems list only and does
/// nothing while it is unchanged; a renamed (or re-addressed) system keeps its sampler, so its energy baseline too; a
/// removed one's sampler is cancelled and its token source disposed (no link left on the hub's).</summary>
public sealed class SamplerSet : IDisposable
{
    private readonly Func<Machine, string, ISampler> make;
    private readonly CancellationToken stop;
    private readonly object gate = new();
    private readonly Dictionary<Machine, (ISampler S, CancellationTokenSource Cts)> by = new();
    private (string Key, string Name)[]? seen;
    private bool started;

    public SamplerSet(Func<Machine, string, ISampler> make, CancellationToken stop) { this.make = make; this.stop = stop; }

    public ISampler? Of(Machine m) { lock (gate) return by.TryGetValue(m, out var e) ? e.S : null; }

    /// <summary>-> false when the systems are the same as last time (nothing done).</summary>
    public bool Sync(IReadOnlyList<SystemInfo> systems)
    {
        lock (gate)
        {
            // keys and names only: a sampler reaches its system by key (`ssh <key>`), so an address edit changes nothing here
            var now = systems.Select(s => (s.Key, s.Name)).ToArray();
            if (seen is not null && seen.SequenceEqual(now)) return false;
            seen = now;
            var want = new Dictionary<Machine, string> { [Machine.Pc] = MachineNames.Of(Machine.Pc) };
            foreach (var s in systems) want[new Machine(s.Key)] = s.Name;
            foreach (var (m, e) in by.ToList())
            {
                if (want.TryGetValue(m, out var name)) { e.S.Rename(name); continue; }
                e.Cts.Cancel();
                e.Cts.Dispose();
                by.Remove(m);
            }
            foreach (var (m, name) in want)
            {
                if (by.ContainsKey(m)) continue;
                var s = make(m, name);
                var c = CancellationTokenSource.CreateLinkedTokenSource(stop);
                by[m] = (s, c);
                if (started) s.Start(c.Token);
            }
            return true;
        }
    }

    public void Start()
    {
        lock (gate)
        {
            if (started) return;
            started = true;
            foreach (var e in by.Values) e.S.Start(e.Cts.Token);
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            foreach (var e in by.Values) { e.Cts.Cancel(); e.Cts.Dispose(); }
            by.Clear();
        }
    }
}
