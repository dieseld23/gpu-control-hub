using Hub.Core;

namespace Hub.Core.Tests;

/// <summary>Records every run; answers from a script (by exe and first argument match), else exit 0.</summary>
public sealed class FakeRunner : IRunner
{
    public readonly List<(string Exe, string[] Args, TimeSpan Limit)> Calls = new();
    public Func<string, string[], RunResult>? Answer;
    /// <summary>When set, every run waits for it (to hold a look open).</summary>
    public TaskCompletionSource? Gate;

    public async Task<RunResult> Run(string exe, string[] args, TimeSpan limit)
    {
        lock (Calls) Calls.Add((exe, args, limit));
        if (Gate is not null) await Gate.Task;
        return Answer?.Invoke(exe, args) ?? new RunResult(0, "", "", false);
    }
}

/// <summary>Process names by pid; Unreachable makes lookups on a Linux system throw.</summary>
public sealed class FakeNames : IProcessNames
{
    public readonly Dictionary<int, string> Pc = new();
    public readonly Dictionary<int, string> Linux = new();
    public readonly Dictionary<int, DateTimeOffset> PcStarted = new();
    public bool Unreachable;
    public int Asked;   // how many times names were looked up

    public Task<IReadOnlyDictionary<int, DateTimeOffset>> Started(int[] pids)
    {
        IReadOnlyDictionary<int, DateTimeOffset> r = pids.Where(PcStarted.ContainsKey).ToDictionary(p => p, p => PcStarted[p]);
        return Task.FromResult(r);
    }

    public Task<IReadOnlyDictionary<int, string>> Names(Machine m, int[] pids)
    {
        Asked++;
        if (m != Machine.Pc && Unreachable) throw new IOException("can't reach");
        var src = m == Machine.Pc ? Pc : Linux;
        IReadOnlyDictionary<int, string> r = pids.Where(src.ContainsKey).ToDictionary(p => p, p => src[p]);
        return Task.FromResult(r);
    }
}
