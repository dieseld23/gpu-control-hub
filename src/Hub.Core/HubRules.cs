using System.Security.Cryptography;

namespace Hub.Core;

/// <summary>
/// The hub's rules: who may use which machine. Pure - no machine access; every public method takes one lock.
/// Ranks are a strict order (index 0 = top); one app holds a machine at a time (several grants of that app are fine).
/// </summary>
public sealed partial class HubRules
{
    public const int GraceSec = 20;
    public static int StopTakesSec(Machine m) => m == Machine.Pc ? 3 : 10;

    private readonly object gate = new();
    private readonly IClock clock;
    private readonly HubData d;
    private readonly Func<Machine, StopRecipe, Task<string?>>? checkRecipe;

    /// <summary>The latest reading of a machine (its RAM and VRAM), for fitting a GPU-only and a CPU-only claim side by side.
    /// Null or not set: no side-by-side grants.</summary>
    public Func<Machine, Reading?>? ReadingOf { get; set; }

    /// <summary>How much of a machine's memory the asking app's own programs hold already (its stop recipe's and those of its
    /// earlier turns): not counted against it. Not set: none.</summary>
    public Func<Machine, string, StopRecipe, double>? OwnRamOf { get; set; }

    /// <summary>When an ask was last held up for lack of memory on a machine, with no turn there.</summary>
    private readonly Dictionary<Machine, DateTimeOffset> shortAt = new();
    public bool ShortOfRam(Machine m) { lock (gate) return shortAt.TryGetValue(m, out var at) && clock.Now - at < TimeSpan.FromMinutes(1); }

    public HubRules(IClock clock, HubData data, Func<Machine, StopRecipe, Task<string?>>? checkRecipe = null)
    {
        this.clock = clock;
        d = data;
        this.checkRecipe = checkRecipe;
    }

    /// <summary>Ask with the stop recipe checked first (protected programs, unit names). The HTTP endpoint uses this.</summary>
    public async Task<AskResult> AskAsync(AskRequest r)
    {
        if (checkRecipe is not null)
        {
            var why = await checkRecipe(r.Machine, r.Stop);
            if (why is not null)
            {
                lock (gate) Say($"refused {d.NameOf(r.Machine)} to {r.App}: {why}");
                Notify();
                return new AskResult(false, null, 0, null, null, null, why);
            }
        }
        return Ask(r);
    }

    /// <summary>Raised after any change (outside the lock).</summary>
    public event Action? Changed;

    /// <summary>One line per decision, for the log (raised outside the lock).</summary>
    public event Action<string>? Note;

    /// <summary>A listener of Changed or Note threw: said here (the rules go on - a stop order is never lost to it).</summary>
    public event Action<string>? Trouble;

    private readonly List<string> pendingNotes = new();
    private bool muted;   // set while the waiting line re-judges its waiters: their refusals are not news
    private void Say(string line) { if (!muted) pendingNotes.Add(line); }

    /// <summary>"Echo (scene build (lab session))" for the log: the app, its job and who runs it, each said once (Labels).</summary>
    private string Shown(string app, string? by, string detail, params Machine[] on) =>
        Labels.What(app, by, detail, d.Apps, on.SelectMany(m => new[] { m.Key, d.NameOf(m) }).ToArray()) is { Length: > 0 } what ? $"{app} ({what})" : app;
    private string Shown(AskRequest r) => Shown(r.App, r.By, r.Detail, r.Machine);
    private string Shown(Grant g) => Shown(g.App, g.By, g.Detail, g.Machine);

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    private static string NewId() => Convert.ToHexString(RandomNumberGenerator.GetBytes(6)).ToLowerInvariant();

    private void Notify()
    {
        string[] lines;
        lock (gate) { lines = pendingNotes.ToArray(); pendingNotes.Clear(); }
        // each listener on its own: one that throws (a full disk, a locked log) must not stop the others, an answer on its
        // way to an app, or a stop order on its way out of Tick
        foreach (var l in lines)
            foreach (var f in Note?.GetInvocationList() ?? Array.Empty<Delegate>()) Raise(() => ((Action<string>)f)(l));
        foreach (var f in Changed?.GetInvocationList() ?? Array.Empty<Delegate>()) Raise((Action)f);
    }

    private void Raise(Action listener)
    {
        try { listener(); }
        catch (Exception e)
        {
            try { Trouble?.Invoke($"a listener failed: {e.GetType().Name}: {e.Message}"); } catch (Exception) { /* nothing left to tell */ }
        }
    }

    public AskResult Ask(AskRequest r)
    {
        AskResult res;
        lock (gate) res = AskLocked(r);
        Notify();
        return res;
    }

    /// <summary>AskMany with each part's stop recipe checked first (the HTTP endpoint uses this).</summary>
    public async Task<AskResult> AskManyAsync(AskManyRequest r)
    {
        if (await FirstBadRecipe(r.Parts) is var (m, why))
        {
            lock (gate) Say($"refused {d.NameOf(m)} to {r.App}: {why}");
            Notify();
            return new AskResult(false, null, 0, null, null, null, $"{d.NameOf(m)}: {why}");
        }
        return AskMany(r);
    }

    /// <summary>Every part's stop recipe checked, all at the same time (each check of a Linux system is an ssh, and 3 s when
    /// the system is off): the first part in the app's order whose recipe is refused, with why; null: all fine.</summary>
    private async Task<(Machine Machine, string Why)?> FirstBadRecipe(IEnumerable<(Machine Machine, StopRecipe Stop)> parts)
    {
        if (checkRecipe is null) return null;
        var list = parts.ToList();
        var whys = await Task.WhenAll(list.Select(p => checkRecipe(p.Machine, p.Stop)));
        for (var i = 0; i < list.Count; i++) if (whys[i] is { } why) return (list[i].Machine, why);
        return null;
    }

    /// <summary>Several systems at once: every part is judged first and nothing changes unless all would be granted; then
    /// each part is a grant of its own, all under one group id (the id returned). WaitSec is the longest part's.</summary>
    public AskResult AskMany(AskManyRequest r)
    {
        AskResult res;
        lock (gate)
        {
            if (r.Parts.Count == 0) res = new AskResult(false, null, 0, null, null, null, "no systems asked for");
            else if (r.Parts.Select(p => p.Machine).Distinct().Count() != r.Parts.Count) res = new AskResult(false, null, 0, null, null, null, "the same system is asked for twice");
            else
            {
                Seen(r.App);
                if (RankIndex(r.App) < 0) d.Ranks.Add(r.App);
                var asks = r.Parts.Select(p => new AskRequest(r.App, r.Detail, p.Machine, p.Stop, r.OnlyIfFree, r.Report, null, r.By)).ToList();
                var no = asks.Select(a => (a, why: Judge(a, out _))).FirstOrDefault(x => x.why is not null);
                if (no.why is { } refused) res = refused with { Why = $"{d.NameOf(no.a.Machine)}: {refused.Why}" };
                else
                {
                    var group = NewId();
                    var wait = asks.Select(a => Commit(a, group, new List<Grant>()).WaitSec).Max();
                    var names = asks.Select(a => d.NameOf(a.Machine)).ToList();
                    Say($"granted {string.Join(", ", names.Take(names.Count - 1))} and {names[^1]} to {Shown(r.App, r.By, r.Detail, asks.Select(a => a.Machine).ToArray())}");
                    res = new AskResult(true, group, wait, null, null, null, null);
                }
            }
        }
        Notify();
        return res;
    }

    private AskResult AskLocked(AskRequest r)
    {
        Seen(r.App);
        if (RankIndex(r.App) < 0) d.Ranks.Add(r.App);
        return Judge(r, out var squeeze) is { } no ? WithLine(no, r.Machine) : Commit(r, null, squeeze);
    }

    /// <summary>Would r be refused? -> the refusal (said), or null. Changes nothing. squeeze: grants on the other part of the
    /// machine r takes over so the stated memory fits (a higher rank's ask; empty otherwise).</summary>
    private AskResult? Judge(AskRequest r, out List<Grant> squeeze)
    {
        squeeze = new();
        var refused = ReservationRefusal(r.App, r.Machine);
        if (refused is not null) return refused;
        var where = d.NameOf(r.Machine);
        // grants on the part of the machine r needs (a GPU-only and a CPU-only claim with their numbers don't overlap)
        bool Overlaps(Grant g) => g.Machine == r.Machine && Need.Overlap(g.Need, r.Need);
        // a stop that failed: its programs may still hold the graphics card - not handed on until it stops (or the user lets go)
        if (d.Grants.FirstOrDefault(g => Overlaps(g) && g.StopFailed is not null && !Same(g.App, r.App)) is { } stuck)
        {
            Say($"refused {where} to {Shown(r)}: {stuck.App}'s programs didn't stop");
            return new AskResult(false, null, 0, stuck.App, null, null,
                $"busy - {stuck.App}'s programs didn't stop ({stuck.StopFailed}); the hub tries again every minute");
        }
        if (r.OnlyIfFree && d.Grants.FirstOrDefault(g => Overlaps(g) && !Same(g.App, r.App)) is { } other)
        {
            Say($"refused {where} to {Shown(r)}: busy - {other.App} has it (only if free)");
            return BusyAnswer(other);
        }
        // The app the machine is reserved for gets it as on a free machine: it takes over whatever rank the holder has.
        var reserved = LiveReservation(r.Machine) is { } rv && Same(rv.App, r.App);
        var others = d.Grants.Where(g => Overlaps(g) && g.StopAt is null && !Same(g.App, r.App)).ToList();
        if (others.Count > 0)
        {
            // "Only if free" grants (an app's background jobs) give way to any other app, as with the old levels: only the
            // holders that don't can refuse the ask - the highest-ranked of those, not of all (a background job of a higher
            // app on one part must not shield a lower app on the other).
            var firm = others.Where(g => !g.OnlyIfFree).ToList();
            var givesWay = firm.Count == 0;
            var top = (givesWay ? others : firm).OrderBy(g => RankIndex(g.App)).First();
            if (!reserved && !givesWay && RankIndex(top.App) <= RankIndex(r.App))
            {
                Say($"refused {where} to {Shown(r)}: busy - {top.App} has it");
                return BusyAnswer(top);
            }
        }
        // the waiting line: nobody goes ahead of another app ranked above it that waits for this machine - except the
        // app the machine is reserved for (the waiter can't have it until the reservation ends anyway)
        if (!reserved && LineRefusal(r) is { } next) return next;
        // nobody has a turn here, but other programs (the user's own) may have filled the memory
        if (RamRefusal(r) is { } full) return full;
        // The other part of the machine: shared when the stated memory fits by the hub's reading (no guessing); else a
        // higher-ranked ask (or the one the machine is reserved for) takes over lower-ranked or only-if-free jobs there.
        var side = d.Grants.Where(g => g.Machine == r.Machine && g.StopAt is null && !Need.Overlap(g.Need, r.Need)).ToList();
        if (side.Count == 0 || r.Need is null) return null;
        var problem = FitProblem(r.Machine, r.Need, side, Array.Empty<Grant>());
        if (problem is null) return null;
        var hopeless = "";
        if (!r.OnlyIfFree)
        {
            var can = side.Where(g => !Same(g.App, r.App) && (reserved || g.OnlyIfFree || RankIndex(g.App) > RankIndex(r.App)))
                .OrderByDescending(g => g.OnlyIfFree).ThenByDescending(g => RankIndex(g.App)).ToList();
            var taken = new List<Grant>();
            foreach (var g in can)
            {
                taken.Add(g);
                if (FitProblem(r.Machine, r.Need, side, taken) is null) { squeeze = taken; return null; }
            }
            // every other app's job there could be taken over and it still doesn't fit: waiting won't help
            if (can.Count > 0 && can.Count == side.Count(g => !Same(g.App, r.App)) && problem.Value.Numbers is not null)
            {
                var names = can.Select(g => g.App).Distinct().ToList();
                var list = names.Count == 1 ? names[0] : string.Join(", ", names.Take(names.Count - 1)) + " and " + names[^1];
                hopeless = $" - it won't fit even if {list} {(names.Count == 1 ? "stops" : "stop")}: ask for the whole machine";
            }
        }
        var who = string.Join(", ", side.Select(g => $"{g.App} has the {Need.PartName(Need.SharesOf(g.Need))}").Distinct());
        var why = (problem.Value.Numbers is null ? $"busy - {problem.Value.What} ({who})" : $"busy - {problem.Value.What} ({problem.Value.Numbers}; {who})") + hopeless;
        Say($"refused {where} to {Shown(r)}: {why[7..]}");
        return new AskResult(false, null, 0, (side.FirstOrDefault(g => !Same(g.App, r.App)) ?? side[0]).App, null, null, why);
    }

    /// <summary>On a machine without turns: the stated RAM must fit in what is free now, less Need.RamMarginGb. The app's own
    /// programs don't count against it. Null when it fits, when no RAM was stated or when there is no fresh reading - the hub
    /// never guesses, and a machine nobody has isn't refused for a number it doesn't know. With turns on the machine the
    /// rules below decide: what those hold comes free.</summary>
    private AskResult? RamRefusal(AskRequest r)
    {
        if (r.Need?.RamGb is not (> 0 and double asked) || d.Grants.Any(g => g.Machine == r.Machine)) return null;
        var rd = ReadingOf?.Invoke(r.Machine);
        if (rd?.RamTotalGb is not double all || rd.RamUsedGb is not double used || clock.Now - rd.At > Need.FreshFor) return null;
        var free = Math.Min(all, all - used + (OwnRamOf?.Invoke(r.Machine, r.App, r.Stop) ?? 0)) - Need.RamMarginGb;
        if (asked <= free) return null;
        shortAt[r.Machine] = clock.Now;
        var where = d.NameOf(r.Machine);
        var never = asked > all - Need.RamMarginGb ? $"; it never has more than {Need.Gb(all - Need.RamMarginGb)} GB to give" : "";
        var most = rd.RamTop.Count > 0 ? $"; in use by {CardText.RamList(rd.RamTop)}" : "";
        var why = $"not enough free RAM on {where} ({Need.Gb(free)} GB free, {Need.Gb(asked)} GB asked{never}{most})";
        Say($"refused {where} to {Shown(r)}: {why}");
        return new AskResult(false, null, 0, null, null, null, $"busy - {why}") { ShortOfRam = true };
    }

    /// <summary>Null when need fits beside side (minus removed) by the machine's latest reading: RAM total - max(RAM in use now,
    /// the stated RAM of the jobs that stay) - margin; for a GPU job VRAM the same way. Else what doesn't fit.</summary>
    private (string What, string? Numbers)? FitProblem(Machine m, Need need, List<Grant> side, IReadOnlyCollection<Grant> removed)
    {
        var where = d.NameOf(m);
        var rd = ReadingOf?.Invoke(m);
        if (rd is null || !rd.Reachable || rd.RamTotalGb is null || rd.RamUsedGb is null || clock.Now - rd.At > Need.FreshFor)
            return ($"no fresh reading of {where} to fit a second job", null);
        var stay = side.Where(g => !removed.Any(x => x.Id == g.Id)).ToList();
        var usedRam = Math.Max(rd.RamUsedGb.Value - removed.Sum(g => g.Need?.RamGb ?? 0), stay.Sum(g => g.Need?.RamGb ?? 0));
        var freeRam = rd.RamTotalGb.Value - usedRam - Need.RamMarginGb;
        if ((need.RamGb ?? 0) > freeRam) return ($"not enough free RAM on {where}", $"{Need.Gb(freeRam)} GB free, {Need.Gb(need.RamGb ?? 0)} GB asked");
        if (need.Shares != Uses.Gpu) return null;
        if (rd.GpuMemTotalGb is null || rd.GpuMemUsedGb is null) return ($"no fresh reading of {where}'s graphics card to fit a second job", null);
        static double Vram(IEnumerable<Grant> gs) => gs.Where(g => Need.SharesOf(g.Need) == Uses.Gpu).Sum(g => g.Need?.VramGb ?? 0);
        var usedVram = Math.Max(rd.GpuMemUsedGb.Value - Vram(removed), Vram(stay));
        var freeVram = rd.GpuMemTotalGb.Value - usedVram - Need.VramMarginGb;
        return (need.VramGb ?? 0) > freeVram ? ($"not enough free VRAM on {where}", $"{Need.Gb(freeVram)} GB free, {Need.Gb(need.VramGb ?? 0)} GB asked") : null;
    }

    /// <summary>"busy - X has it", with what X reported (its expected finish, its queued jobs) - nothing added when it reported
    /// nothing.</summary>
    private AskResult BusyAnswer(Grant holder) => new(false, null, 0, holder.App, null, null,
        $"busy - {Labels.AppAndWho(holder.App, holder.By, holder.Detail, d.Apps, holder.Machine.Key, d.NameOf(holder.Machine))} has it" + ReportText.BusyTail(holder, clock.Now),
        holder.DoneBy, holder.Next is { Count: > 0 } n ? n.Count : null, ReportText.NextSec(holder));

    /// <summary>Grants r (after Judge passed): takes over from lower holders on the part it needs, and the squeezed jobs on the
    /// other part. group: the id of an ask for several systems (then the caller says what was granted).</summary>
    private AskResult Commit(AskRequest r, string? group, List<Grant> squeeze, string? id = null, string fromLine = "")
    {
        var now = clock.Now;
        var where = d.NameOf(r.Machine);
        var reserved = LiveReservation(r.Machine) is { } rv && Same(rv.App, r.App);
        var holders = d.Grants.Where(g => g.Machine == r.Machine && g.StopAt is null && Need.Overlap(g.Need, r.Need) && !Same(g.App, r.App)).ToList();
        var givesWay = holders.Count > 0 && holders.All(g => g.OnlyIfFree);
        foreach (var g in holders)
            Replace(g, g with { StopAt = now.AddSeconds(GraceSec), StopWhy = $"{r.App} took over" + (reserved ? " (reserved)" : givesWay ? " (only if free)" : "") });
        foreach (var app in holders.Select(g => g.App).Distinct(StringComparer.OrdinalIgnoreCase))
            Say($"{r.App} took over {where} from {app}: {app} stops in {GraceSec} s");
        foreach (var s in squeeze)
        {
            var g = d.Grants.First(x => x.Id == s.Id);
            Replace(g, g with { StopAt = now.AddSeconds(GraceSec), StopWhy = $"{r.App} took over" + (reserved ? " (reserved)" : g.OnlyIfFree ? " (only if free)" : "") });
            Say($"{r.App} took over {where}'s {Need.PartName(Need.SharesOf(g.Need))} from {g.App} (not enough memory to share): {g.App} stops in {GraceSec} s");
        }
        // Wait until every grant still being stopped in r's way has been shut down ...
        bool InWay(Grant g) => g.Machine == r.Machine && g.StopAt is not null && (Need.Overlap(g.Need, r.Need) || squeeze.Any(s => s.Id == g.Id));
        var inWay = d.Grants.Where(InWay).ToList();
        var until = inWay.Select(g => g.StopAt!.Value).DefaultIfEmpty(now).Max();
        // ... plus the time the stop itself takes (taskkill; or ssh with TERM, up to 5 s, KILL on a Linux system). This is
        // the estimate the ask answers; the turn names what it waits for, so it starts as soon as those are really gone
        // (StartIn) - earlier when the old holder says done, later when the stop takes longer.
        var stopping = inWay.Count > 0;
        var wait = (int)Math.Ceiling(Math.Max(0, (until - now).TotalSeconds)) + (stopping ? StopTakesSec(r.Machine) : 0);
        id ??= NewId();
        var grant = new Grant(id, r.App, r.Detail, r.Machine, r.Stop, now, now, null, null, false, null, now, r.OnlyIfFree, group)
        {
            Need = r.Need, By = r.By,
            StartAt = stopping ? now.AddSeconds(wait) : null,
            Blockers = stopping ? inWay.Select(g => g.Id).ToList() : null,
        };
        d.Grants.Add(r.Report is null ? grant : r.Report.ApplyTo(grant, now));
        if (group is null) Say($"granted {where} to {Shown(r)}" + (Need.SharesOf(r.Need) is var u && u != Uses.All ? $" - its {Need.PartName(u)} only" : "") + fromLine);
        return new AskResult(true, id, wait, null, null, null, null);
    }

    public const string GroupStopIgnored = "a check-in by group id renews every part but keeps their stop recipes - check in a part's own id to change its stop";

    /// <summary>Renews a turn (or a place in the line). Raises Changed only when something other than "last heard from"
    /// changed - a new stop recipe, a new report: a plain check-in is not worth a save of the state file.</summary>
    public CheckInResult CheckIn(string id, StopRecipe? newStop, Report? report = null)
    {
        CheckInResult res;
        var changed = false;
        lock (gate)
        {
            var at = clock.Now;
            var g = d.Grants.FirstOrDefault(x => x.Id == id);
            var parts = g is null ? d.Grants.Where(x => x.Group == id).ToList() : null;
            if (parts is { Count: > 0 })
            {
                // a group id: every part renewed (a new stop recipe goes with a part's own id - pids are per machine)
                var live = new List<Grant>();
                foreach (var p in parts)
                {
                    var now = (report?.ApplyTo(p, at) ?? p) with { LastCheckIn = at };
                    changed |= now != p with { LastCheckIn = at };
                    Replace(p, now);
                    live.Add(now);
                }
                Seen(parts[0].App);
                res = live.FirstOrDefault(p => p.StopAt is not null) is { } s ? new CheckInResult(false, true, false, s.StopWhy)
                    : new CheckInResult(true, false, false, newStop is null ? null : GroupStopIgnored, WaitSec: live.Max(p => StartIn(p).Sec));
            }
            else if (g is null)
            {
                var before = d.Waiting.FirstOrDefault(x => x.Id == id);
                res = CheckInWaiterLocked(id, report) ?? new CheckInResult(false, false, true, "the hub doesn't know this id - ask again");
                changed = before is not null && d.Waiting.FirstOrDefault(x => x.Id == id) is { } after && after != before with { LastSeen = after.LastSeen };
            }
            else
            {
                var now = (report?.ApplyTo(g, at) ?? g) with { LastCheckIn = at, Stop = newStop ?? g.Stop, RecipeAt = newStop is null ? g.RecipeAt : at };
                changed = now != g with { LastCheckIn = at };
                Replace(g, now);
                Seen(g.App);
                // which machine, and when to start (a lower holder may still be stopping)
                res = g.StopAt is null ? new CheckInResult(true, false, false, null, Machine: g.Machine.Key, WaitSec: StartIn(now).Sec)
                    : new CheckInResult(false, true, false, g.StopWhy);
            }
        }
        if (changed) Notify();
        return res;
    }

    /// <summary>When a turn's work may start (under the lock): 0 once every turn it waits for is gone - its app said done or
    /// the hub stopped it - also when that is before the estimate; at least 1 while one is still being stopped, however
    /// long that takes; 0 with the reason when a stop failed (the hub can't free the machine: the app decides). A turn that
    /// names none (a state file from before) counts its start time down.</summary>
    private (int Sec, string? Why) StartIn(Grant g)
    {
        if (g.Blockers is not { Count: > 0 } ids) return (SecondsUntil(g.StartAt), null);
        var left = d.Grants.Where(x => ids.Contains(x.Id)).ToList();
        if (left.Count == 0) return (0, null);
        if (left.FirstOrDefault(x => x.StopFailed is not null) is { } f)
            return (0, $"{f.App}'s programs didn't stop ({f.StopFailed}) - the hub tries again every minute");
        return (Math.Max(1, SecondsUntil(g.StartAt)), null);
    }

    public bool Done(string id)
    {
        bool removed;
        lock (gate)
        {
            removed = d.Grants.RemoveAll(x => x.Id == id || x.Group == id) > 0 || LeaveLineLocked(id);
            if (removed) PromoteLocked();
        }
        if (removed) Notify();
        return removed;
    }

    /// <summary>0 = top; an app not in the list -> int.MaxValue.</summary>
    public int RankOf(string app)
    {
        lock (gate) { var i = RankIndex(app); return i < 0 ? int.MaxValue : i; }
    }

    public void MoveRank(string app, int newIndex)
    {
        lock (gate)
        {
            var i = RankIndex(app);
            if (i < 0) return;
            var name = d.Ranks[i];
            d.Ranks.RemoveAt(i);
            var j = Math.Clamp(newIndex, 0, d.Ranks.Count);
            d.Ranks.Insert(j, name);
            if (j != i) Say($"you moved {name} from #{i + 1} to #{j + 1} (now: {string.Join(", ", d.Ranks)})");
        }
        Notify();
    }

    /// <summary>False while the app holds or reserves a machine.</summary>
    public bool RemoveRank(string app) => RemoveApp(app).Ok;

    public HubData Snapshot() { lock (gate) return d.Copy(); }
    /// <summary>Only the systems (cheap; the samplers look at this on every change).</summary>
    public IReadOnlyList<SystemInfo> Systems() { lock (gate) return d.Systems.ToArray(); }

    /// <summary>"pc" or a system's key.</summary>
    public bool HasMachine(string key) { lock (gate) return IsMachineKey(key); }

    // ---- helpers (call under the lock) ----

    private int RankIndex(string app) => d.Ranks.FindIndex(x => Same(x, app));

    /// <summary>The grants that hold a machine now (not being stopped): one app's, or - with GPU-only and CPU-only claims -
    /// two apps' with a part each.</summary>
    private List<Grant> HolderGrants(Machine m) => d.Grants.Where(g => g.Machine == m && g.StopAt is null).ToList();

    private void Replace(Grant old, Grant now)
    {
        var i = d.Grants.FindIndex(x => x.Id == old.Id);
        if (i >= 0) d.Grants[i] = now;
    }

    /// <summary>Filled in by the reservation rules (task 2); null = no reservation in the way.</summary>
    private partial AskResult? ReservationRefusal(string app, Machine m);
}
