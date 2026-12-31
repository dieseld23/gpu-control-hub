using System.Diagnostics;
using System.Net.Sockets;

namespace Hub.Core;

/// <summary>Can this PC open a TCP connection to address:port? -> how long it took (ms), or null.</summary>
public interface ITcpProbe
{
    Task<double?> Ms(string address, int port, TimeSpan timeout);
}

public sealed class TcpProbe : ITcpProbe
{
    public async Task<double?> Ms(string address, int port, TimeSpan timeout)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            using var c = new TcpClient();
            using var cts = new CancellationTokenSource(timeout);
            await c.ConnectAsync(address, port, cts.Token);
            return sw.Elapsed.TotalMilliseconds;
        }
        catch (Exception e) when (e is SocketException or OperationCanceledException or IOException or ArgumentException) { return null; }
    }
}

/// <summary>Keeps each system's ssh shortcut on its best working route from This PC (a cable, then its network addresses):
/// checks the routes the RouteBook says are due, moves the shortcut when the route in use changes, says so once, and keeps
/// quiet while a system is off. Checks cables between two systems over ssh from one end. On a clean exit it puts every
/// shortcut back on the system's first network address. Route steps run one at a time (<see cref="Tick"/>); the cable check
/// between systems runs beside them and keeps to its own state.</summary>
public sealed class RouteKeeper
{
    private readonly Func<HubData> data;
    private readonly RouteBook book;
    private readonly ITcpProbe probe;
    private readonly IShortcut ssh;
    private readonly IRunner run;
    private readonly IClock clock;
    private readonly Action<string> log;
    /// <summary>Where each system's shortcut points (as far as the keeper moved it).</summary>
    private readonly Dictionary<string, string> pointed = new();
    /// <summary>The last failed move per system (said once).</summary>
    private readonly Dictionary<string, (string Address, string Why, DateTimeOffset At)> failed = new();
    /// <summary>Systems already said to be unreachable (until a route answers again).</summary>
    private readonly HashSet<string> saidDown = new();
    private readonly Dictionary<string, bool?> pairs = new();
    private readonly Dictionary<string, bool> pairKnown = new();

    public RouteKeeper(Func<HubData> data, RouteBook book, ITcpProbe probe, IShortcut ssh, IRunner run, IClock clock, Action<string> log)
    {
        this.data = data; this.book = book; this.probe = probe; this.ssh = ssh; this.run = run; this.clock = clock; this.log = log;
    }

    public RouteBook Book => book;

    private int stepping, pairing;
    private Task stepTask = Task.CompletedTask;
    private DateTimeOffset nextPairs = DateTimeOffset.MinValue;

    /// <summary>The start check (<see cref="StartAsync"/>) in the background; route steps wait for it.</summary>
    public void Start(Action<Exception> onError)
    {
        Volatile.Write(ref stepping, 1);
        stepTask = Background(StartAsync, onError, () => Volatile.Write(ref stepping, 0));
    }

    /// <summary>The host's 1 s timer: a route step unless one is running; every 60 s the cable check between systems, on
    /// its own (a slow ssh there never holds up route switching, nor the write-back when the hub closes).</summary>
    public void Tick(Action<Exception> onError)
    {
        if (Interlocked.CompareExchange(ref stepping, 1, 0) == 0)
            stepTask = Background(StepAsync, onError, () => Volatile.Write(ref stepping, 0));
        if (clock.Now >= nextPairs && Interlocked.CompareExchange(ref pairing, 1, 0) == 0)
        {
            nextPairs = clock.Now.AddSeconds(Routes.PairEverySec);
            _ = Background(PairStepAsync, onError, () => Volatile.Write(ref pairing, 0));
        }
    }

    /// <summary>Waits (at most max) for a route step that is running - not for a cable check between systems.</summary>
    public async Task StepDone(TimeSpan max)
    {
        try { await stepTask.WaitAsync(max); }
        catch (TimeoutException) { }
    }

    private static Task Background(Func<Task> work, Action<Exception> onError, Action done) => Task.Run(async () =>
    {
        try { await work(); }
        catch (Exception e) { onError(e); }
        finally { done(); }
    });

    /// <summary>Cable links between two systems, by link id: true up, false down, null not known (the near end is off).</summary>
    public IReadOnlyDictionary<string, bool?> PairUp { get { lock (pairs) return new Dictionary<string, bool?>(pairs); } }

    /// <summary>At start: every route of every system checked at once; the first that answers is used. A system that
    /// answers on none goes back to its first network address (a shortcut left on a cable by a crash is moved off it).</summary>
    public async Task StartAsync()
    {
        var d = data();
        await Task.WhenAll(d.Systems.Select(async s =>
        {
            var m = new Machine(s.Key);
            var cands = Routes.FromPc(d, m);
            var ms = await Task.WhenAll(cands.Select(r => probe.Ms(r.Address, Routes.Port, Routes.ProbeTimeout)));
            book.Pick(m, cands, cands.Select((r, i) => (r, ms[i])).ToDictionary(x => x.r, x => x.Item2), clock.Now);
        }));
        foreach (var s in d.Systems) await Settle(d, s);
    }

    /// <summary>One round: the routes that are due are checked; a changed route moves the shortcut.</summary>
    public async Task StepAsync()
    {
        var d = data();
        var now = clock.Now;
        foreach (var gone in pointed.Keys.Where(k => d.Systems.All(s => s.Key != k)).ToList())
        {
            pointed.Remove(gone); failed.Remove(gone); saidDown.Remove(gone);
            book.Forget(new Machine(gone));
        }
        await Task.WhenAll(d.Systems.Select(async s =>
        {
            var m = new Machine(s.Key);
            var cands = Routes.FromPc(d, m);
            var due = book.Due(m, cands, now);
            if (due.Count == 0) return;
            var ms = await Task.WhenAll(due.Select(r => probe.Ms(r.Address, Routes.Port, Routes.ProbeTimeout)));
            for (var i = 0; i < due.Count; i++) book.Report(m, cands, due[i], ms[i], now);
        }));
        foreach (var s in d.Systems) await Settle(d, s);
    }

    /// <summary>Moves the shortcut when the route in use isn't where it points; says a system is unreachable once.</summary>
    private async Task Settle(HubData d, SystemInfo s)
    {
        var m = new Machine(s.Key);
        var status = book.Status(m);
        if (status.Count > 0 && status.All(x => x.Up == false))
        {
            if (saidDown.Add(s.Key)) log($"can't reach {s.Name} on any route");
        }
        else if (status.Any(x => x.Up == true)) saidDown.Remove(s.Key);

        // the route in use; with none answering, the first network address when the shortcut isn't on a listed one (an
        // address removed in Settings, or a move that failed at start) - that move is quiet, the system is off anyway
        var cur = book.Current(m);
        var listed = Routes.FromPc(d, m);
        var fallback = cur is null && (!pointed.TryGetValue(s.Key, out var at) || listed.All(r => r.Address != at));
        if (fallback) cur = new Route(SystemInfo.NetworksOf(s)[0].Label, SystemInfo.NetworksOf(s)[0].Address, false);
        if (cur is null || pointed.GetValueOrDefault(s.Key) == cur.Address) return;
        // a move that failed is tried again when the route changes, else after a minute (not on every 1 s step)
        if (failed.TryGetValue(s.Key, out var f) && f.Address == cur.Address && (clock.Now - f.At).TotalSeconds < Routes.RetryMoveSec) return;
        if (await ssh.Point(s.Key, cur.Address, s.User) is { } why)
        {
            if (failed.GetValueOrDefault(s.Key).Why != why) log($"couldn't move {s.Name}'s ssh shortcut: {why}");
            failed[s.Key] = (cur.Address, why, clock.Now);
            return;
        }
        failed.Remove(s.Key);
        pointed[s.Key] = cur.Address;
        if (!fallback) log($"{s.Name} now via {cur.Label} ({cur.Address})");
    }

    /// <summary>Cable links between two systems: from the first end, can it reach the other end's cable address on port 22?
    /// ssh's own failure (exit 255) means the first end is off: not known.</summary>
    public async Task PairStepAsync()
    {
        var d = data();
        var links = d.CableLinks.Where(l => !l.A.IsPc && !l.B.IsPc).ToList();
        lock (pairs)
            foreach (var gone in pairs.Keys.Where(id => links.All(l => l.Id != id)).ToList()) { pairs.Remove(gone); pairKnown.Remove(gone); }
        foreach (var l in links)
        {
            var r = await run.Run("ssh.exe", new[] { "-o", "BatchMode=yes", "-o", "ConnectTimeout=6", l.A.Key, $"timeout 1 bash -c '</dev/tcp/{l.AddressB}/22'" },
                TimeSpan.FromSeconds(10));
            bool? up = r.TimedOut || r.ExitCode == 255 ? null : r.ExitCode == 0;
            lock (pairs) pairs[l.Id] = up;
            if (up is not bool u) continue;
            var had = pairKnown.TryGetValue(l.Id, out var before);
            if ((had && before != u) || (!had && !u)) log($"{l.Label} ({d.NameOf(l.A)} - {d.NameOf(l.B)}) is {(u ? "up" : "down")}");
            pairKnown[l.Id] = u;
        }
    }

    /// <summary>On a clean exit: every shortcut back on its system's first network address.</summary>
    public async Task WriteBackAsync()
    {
        foreach (var s in data().Systems)
        {
            var first = SystemInfo.NetworksOf(s)[0].Address;
            if (await ssh.Point(s.Key, first, s.User) is { } why) log($"couldn't move {s.Name}'s ssh shortcut back: {why}");
        }
    }
}
