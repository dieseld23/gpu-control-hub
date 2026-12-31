using System.Collections.Concurrent;
using Hub.Core;

namespace Hub.App;

/// <summary>Everything the window drives: the rules (saved on every change), the samplers, the stop runner, the HTTP
/// endpoint and the API money.</summary>
public sealed class HubHost
{
    /// <summary>The log file for a window error before or after the host (set when the host starts).</summary>
    public static string CrashLogFile { get; private set; } = Path.Combine(HubConfig.DefaultDataDir, "hub.log");

    /// <summary>Where the hub keeps its files and how it started (data folder, port, hub-config.json).</summary>
    public HubConfig Config { get; }

    public HubRules Rules { get; }
    /// <summary>Which app's turn covered each program on the cards (an app's own programs show as that app's).</summary>
    public ProgramOwners Owners { get; } = new();
    /// <summary>App programs no turn of their app has used for a while: "left running" on the card.</summary>
    public LeftRunning Left { get; } = new();
    public ApiMoney Money { get; }
    /// <summary>The API credit the user entered (balance + expiry) less what the apps spent since.</summary>
    public ApiCredits Credits { get; }
    public int Port => Config.Port;
    public HubLog Log { get; }
    /// <summary>The key apps send with every write (app-key.txt in the data folder; Settings can copy it).</summary>
    public AppKey Key { get; }
    public string KeyText { get; }

    /// <summary>One sampler per machine; systems added or removed in Settings start or stop theirs.</summary>
    private readonly SamplerSet samplers;
    private readonly IRunner run;
    private readonly ILineRunner lines = new LineRunner();
    private readonly IClock clock;
    /// <summary>This PC's ssh files: the public key for a new system's setup command, the shortcut edit on an address change.</summary>
    public SshFiles Ssh { get; }
    private readonly IProcessNames names;
    private readonly StopRunner stopper;
    private readonly CancellationTokenSource cts = new();
    private readonly object saveGate = new();
    private HubHttp? http;
    private Timer? ticker;
    /// <summary>Keeps each system's ssh shortcut on its best working route (cable, then network addresses).</summary>
    public RouteKeeper Routes { get; }

    private HubHost(HubConfig config)
    {
        Config = config;
        Directory.CreateDirectory(config.DataDir);
        CrashLogFile = config.LogFile;
        var clock = new SystemClock();
        var run = new ProcessRunner();
        this.clock = clock;
        this.run = run;
        Ssh = new SshFiles(config.SshDir ?? SshFiles.DefaultFolder, run, clock);
        names = new ProcessNames(run);
        var own = Environment.ProcessId;
        Log = new HubLog(config.LogFile, clock);
        var data = HubStore.Load(config.StateFile, clock, Log.Line);
        // a system the latest reading says is off: no name lookup over ssh (3 s of waiting per ask; checked again at the stop)
        Rules = new HubRules(clock, data, (m, r) => RecipeCheck.Check(m, r, names, own, offline: Reading(m) is { Reachable: false }));
        Rules.Note += Log.Line;
        Rules.Trouble += Log.Line;
        var rules = Rules;
        stopper = new StopRunner(run, names, own, clock, m => rules.Snapshot().NameOf(m));
        Rules.Changed += Save;
        Money = new ApiMoney(config.ApiLimitFile, config.ApiLedgerFile, clock, limitReadOnly: false, holdsPath: config.ApiHoldsFile);
        Credits = new ApiCredits(config.ApiCreditsFile, Money, clock);
        KeyText = AppKey.LoadOrCreate(config.AppKeyFile);
        Key = new AppKey(KeyText, config.RequireAppKey, clock, Log.Line);
        samplers = new SamplerSet(MakeSampler, cts.Token);
        Rules.ReadingOf = Reading;   // GPU-only and CPU-only claims fit side by side by the latest reading
        Rules.OwnRamOf = OwnRam;     // what an app has loaded itself is not counted against its next ask
        samplers.Sync(Rules.Systems());
        Rules.Changed += () => samplers.Sync(Rules.Systems());
        Routes = new RouteKeeper(Rules.Snapshot, new RouteBook(), new TcpProbe(), Ssh, run, clock, Log.Line);
    }

    /// <summary>notes: what HubConfig.Load said about a bad hub-config.json (logged once the log is open).</summary>
    public static async Task<HubHost> Start(HubConfig config, IEnumerable<string>? notes = null)
    {
        var h = new HubHost(config);
        foreach (var n in notes ?? Array.Empty<string>()) h.Log.Line(n);
        h.http = await HubHttp.Start(h.Rules, h.Reading, h.Money, config.Port, h.Owners.For, m => h.Left.For(m, DateTimeOffset.Now), h.Key,
            h.Routes.Book, () => h.Routes.PairUp, h.Log.Line);   // throws IOException when the port is taken
        h.samplers.Start();
        h.Routes.Start(e => h.Log.Line($"routes: {e.Message}"));
        h.ticker = new Timer(_ => h.Tick(), null, 1000, 1000);
        h.Log.Line($"hub started on port {config.Port}, data in {config.DataDir}{(config.RequireAppKey ? "" : " (app key not required)")}");
        return h;
    }

    public Reading? Reading(Machine m) => samplers.Of(m)?.Latest;

    /// <summary>GB of a machine's memory held by an app's own programs. A Linux system gives no memory per program: with one of
    /// the app's programs still on its card, the memory isn't held against the app at all.</summary>
    private double OwnRam(Machine m, string app, StopRecipe stop)
    {
        if (Reading(m) is not { } r) return 0;
        var ownerOf = Ownership.For(Rules.Snapshot(), m, Owners.For(m));
        var own = r.Compute.Where(p => string.Equals(ownerOf(p), app, StringComparison.OrdinalIgnoreCase)).Select(p => p.Pid).ToList();
        return m.IsPc ? RamUse.Of(r.Programs, own.Concat(stop.Pids)) : own.Count > 0 ? double.PositiveInfinity : 0;
    }

    private ISampler MakeSampler(Machine m, string name)
    {
        // in use (looked at every 5 s) and what makes a look due at once: SamplerKeys. Routes is set before the samplers start.
        bool InUse() => SamplerKeys.InUse(Rules.Snapshot(), m, Owners.Remembers(m), Routes?.Book, Rules.ShortOfRam(m));
        string Turns() => SamplerKeys.Turns(Rules.Snapshot(), m, Routes?.Book);
        if (m.IsPc) return new Sampler(m, run, clock, InUse, PcInfo.Ancestors, PcInfo.Cpu, name, PcInfo.GpuMem, Turns, Config.PcCpuMaxWatts, note: Log.Line);
        // a Linux system's looks go over one ssh kept open, opened again when the hub reaches it another way
        return new Sampler(m, run, clock, InUse, name: name, turns: Turns,
            keep: Config.KeepLooksOpen ? lines : null, route: () => Routes?.Book.Current(m)?.Address);
    }

    /// <summary>Settings' Check: read-only, over ssh; accepts a new system's host key on first contact.</summary>
    public async Task<SystemCheck> Check(string key) => SystemSetup.ParseCheck(await run.Run("ssh.exe",
        new[] { "-o", "BatchMode=yes", "-o", "ConnectTimeout=6", "-o", "StrictHostKeyChecking=accept-new", key, SystemSetup.CheckCommand }, SystemSetup.CheckLimit));

    private void Save()
    {
        lock (saveGate)
        {
            HubStore.TrySave(Config.StateFile, Rules.Snapshot(), Log.Line);
        }
    }

    // Runs on a timer thread: nothing may escape (it would end the hub).
    private void Tick()
    {
        // Three steps, each with its own guard: trouble in the bookkeeping must not skip the stops and the waiting line.
        try
        {
            var d = Rules.Snapshot();
            foreach (var m in d.Machines())
            {
                var r = Reading(m);
                var on = d.Grants.Where(g => g.Machine == m).ToList();
                Owners.See(m, r, on);
                Rules.ForgetGoneMine(m, r);   // the user's marked programs that closed
                if (r is { Reachable: true })
                    Left.See(m, NotAsked.Theirs(r, on, d.Ignored.TryGetValue(m, out var ig) ? ig : new List<string>(),
                        Ownership.For(d, m, Owners.For(m)), d.Mine.TryGetValue(m, out var mine) ? mine : null), on, clock.Now);
            }
        }
        catch (Exception e) { Log.Line($"tick (programs): {e.GetType().Name}: {e.Message}"); }
        try
        {
            foreach (var o in Rules.Tick())
            {
                var order = o;
                _ = Task.Run(async () =>
                {
                    try
                    {
                        var (ok, why) = await stopper.Stop(order);
                        Rules.StopResult(order.GrantId, ok, why);
                    }
                    catch (Exception e) { Rules.StopResult(order.GrantId, false, e.Message); }
                });
            }
        }
        catch (Exception e) { Log.Line($"tick: {e.GetType().Name}: {e.Message}"); }
        if (!cts.IsCancellationRequested) Routes.Tick(e => Log.Line($"routes: {e.Message}"));
    }

    /// <summary>"llama-server.exe, python.exe" for a confirm dialog (pids that aren't running are left out).</summary>
    public async Task<string> NamesFor(Machine m, IEnumerable<int> pids)
    {
        var list = pids.Distinct().ToArray();
        if (list.Length == 0) return "";
        try { return string.Join(", ", (await names.Names(m, list)).Values.Distinct()); }
        catch (Exception) { return $"pids {string.Join(", ", list)}"; }
    }

    /// <summary>The card's Check again: recheck an offline system now.</summary>
    public Task CheckNow(Machine m) => Task.Run(() => samplers.Of(m)?.CheckNow() ?? Task.CompletedTask);   // off the window's thread: a look starts programs and reads counters

    /// <summary>The user's Stop on a "Not asked" program, or on one from an app's turn (app).</summary>
    public async Task<(bool Ok, string? Why)> StopNotAsked(Machine m, GpuProc p, string? app = null, bool yours = false)
    {
        var r = await stopper.Stop(new StopOrder("", "Not asked", m, new StopRecipe(new[] { p.Pid }, Array.Empty<string>()), "stopped by you",
            Reading(m)?.At ?? DateTimeOffset.Now));   // a program that started after this reading reused the pid
        Log.Line(r.Ok ? $"you stopped {p.Name} ({(yours ? "yours" : app is null ? "not asked" : app + "'s")}) on {Rules.Snapshot().NameOf(m)}" : $"couldn't stop {p.Name} on {Rules.Snapshot().NameOf(m)}: {r.Why}");
        return r;
    }

    public async Task Shutdown()
    {
        ticker?.Dispose();
        cts.Cancel();
        samplers.Dispose();
        Save();
        if (http is not null) await http.StopAsync();
        // every ssh shortcut back on its system's first network address (5 s at most; a step still running finishes first)
        var back = Task.Run(async () =>
        {
            await Routes.StepDone(TimeSpan.FromSeconds(4));
            await Routes.WriteBackAsync();
        });
        try { await back.WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (Exception e) { Log.Line($"routes: couldn't put the ssh shortcuts back: {e.Message}"); }
        Log.Line("hub closed");
    }
}
