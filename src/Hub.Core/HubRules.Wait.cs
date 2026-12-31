namespace Hub.Core;

/// <summary>The waiting line: an ask that may wait joins the line of each machine it could use, ordered by rank, then by
/// arrival. Whenever a turn ends (Done, Tick) the line is walked in order and every waiter that would now be granted is
/// granted, under the id it got while waiting.</summary>
public sealed partial class HubRules
{
    public const int MaxWaitingPerApp = 5;
    public const string TooManyWaiting = "too many waiting (5) - leave the line with /done first";

    /// <summary>AskAny with each part's stop recipe checked first (the HTTP endpoint uses this).</summary>
    public async Task<AskResult> AskAnyAsync(AskAnyRequest r)
    {
        if (await FirstBadRecipe(r.Parts.Select(p => (p.Machine, p.Stop))) is var (m, why))
        {
            lock (gate) Say($"refused {d.NameOf(m)} to {r.App}: {why}");
            Notify();
            return new AskResult(false, null, 0, null, null, null, r.Parts.Count > 1 ? $"{d.NameOf(m)}: {why}" : why);
        }
        return AskAny(r);
    }

    /// <summary>Granted on the first part (in the app's order) that is free for it now; else, with Wait, the ask joins the
    /// line of every part (busy, reserved, a stop that failed, memory that doesn't fit); else the first part's refusal.</summary>
    public AskResult AskAny(AskAnyRequest r)
    {
        AskResult res;
        lock (gate) res = AskAnyLocked(r);
        Notify();
        return res;
    }

    private AskResult AskAnyLocked(AskAnyRequest r)
    {
        if (r.Parts.Count == 0) return new AskResult(false, null, 0, null, null, null, "no systems asked for");
        if (r.Parts.Select(p => p.Machine).Distinct().Count() != r.Parts.Count) return new AskResult(false, null, 0, null, null, null, "the same system is asked for twice");
        Seen(r.App);
        if (RankIndex(r.App) < 0) d.Ranks.Add(r.App);
        AskResult? first = null;
        (AskResult No, Machine Machine)? canWait = null;   // the first part whose refusal can be waited out (busy, reserved, memory)
        foreach (var p in r.Parts)
        {
            var ask = AskOf(r.App, r.Detail, p, r.OnlyIfFree, r.Report, r.Need, r.By);
            var no = Judge(ask, out var squeeze);
            if (no is null) return Commit(ask, null, squeeze) with { Machine = p.Machine.Key };
            first ??= no;
            if (canWait is null && CanWaitFor(no)) canWait = (no, p.Machine);
        }
        var firstName = d.NameOf(r.Parts[0].Machine);
        if (!r.Wait || canWait is null)
        {
            var told = WithLine(first!, r.Parts[0].Machine);
            return r.Parts.Count > 1 ? told with { Why = $"{firstName}: {told.Why}" } : told;
        }
        // waits in every part's line (This PC in Game mode included: it is judged again when its turn could start); the
        // answer speaks of the part that can be waited for
        first = canWait.Value.No;
        firstName = d.NameOf(canWait.Value.Machine);
        if (d.Waiting.Count(w => Same(w.App, r.App)) >= MaxWaitingPerApp)
        {
            Say($"refused {NamesOf(r.Parts)} to {Shown(r.App, r.By, r.Detail, r.Parts.Select(p => p.Machine).ToArray())}: {TooManyWaiting}");
            return new AskResult(false, null, 0, null, null, null, TooManyWaiting);
        }
        var now = clock.Now;
        var waiter = new Waiter(NewId(), r.App, r.Detail, r.Parts, r.OnlyIfFree, r.Need, r.By, now, now,
            r.Report?.Progress is { Length: > 0 } pr ? pr : null, r.Report?.Next is { Count: > 0 } nx ? nx : null);
        d.Waiting.Add(waiter);
        var place = PlaceOf(waiter);
        Say($"{Shown(r.App, r.By, r.Detail, r.Parts.Select(p => p.Machine).ToArray())} waits for {NamesOf(r.Parts)} ({Ordinal(place)})");
        return new AskResult(false, waiter.Id, 0, first.Busy, first.ReservedBy, first.Until,
            WaitingWhy(first, r.Parts.Count > 1 ? firstName : null) + PlaceText(place),
            first.HolderDoneBy, first.HolderNext, first.HolderNextSec, Waiting: true, Place: place);
    }

    /// <summary>For /wait: a waiter is marked seen and told its place; a granted id says where its turn is and how long until
    /// its work may start (0: now - the turns it took over from are gone); anything else is unknown (ask again). Raises no
    /// Changed (called several times a second while an app waits).</summary>
    public WaitResult Wait(string id)
    {
        lock (gate)
        {
            var now = clock.Now;
            var i = d.Waiting.FindIndex(x => x.Id == id);
            if (i >= 0)
            {
                var w = d.Waiting[i] = d.Waiting[i] with { LastSeen = now };
                var place = PlaceOf(w);
                return new WaitResult(true, true, place, null, 0, false, WhyNow(w) + PlaceText(place));
            }
            if (d.Grants.FirstOrDefault(x => x.Id == id) is { } g)
            {
                // itself being stopped while it waits to start: said at once (never held open until the turn before it is gone)
                if (g.StopAt is not null) return new WaitResult(true, false, null, g.Machine.Key, 0, false, g.StopWhy, Stop: true);
                var (sec, why) = StartIn(g);
                return new WaitResult(true, false, null, g.Machine.Key, sec, false, why);
            }
            // an ask for several systems (its group id): ready when its slowest part is
            var group = d.Grants.Where(x => x.Group == id).ToList();
            if (group.FirstOrDefault(x => x.StopAt is not null) is { } stopped) return new WaitResult(true, false, null, null, 0, false, stopped.StopWhy, Stop: true);
            var parts = group.Select(StartIn).ToList();
            if (parts.Count > 0)
                return new WaitResult(true, false, null, null, parts.Max(p => p.Sec), false, parts.FirstOrDefault(p => p.Why is not null).Why);
            return new WaitResult(false, false, null, null, 0, true, "the hub doesn't know this id - ask again");
        }
    }

    /// <summary>A check-in with a waiting id (under the lock): marks it seen, takes its report, says its place. Null when id
    /// is not waiting.</summary>
    private CheckInResult? CheckInWaiterLocked(string id, Report? report)
    {
        var i = d.Waiting.FindIndex(x => x.Id == id);
        if (i < 0) return null;
        var w = d.Waiting[i];
        w = d.Waiting[i] = w with
        {
            LastSeen = clock.Now,
            Progress = report?.Progress is { } p ? (p.Length > 0 ? p : null) : w.Progress,
            Next = report?.Next is { } n ? (n.Count > 0 ? n : null) : w.Next,
        };
        Seen(w.App);
        var place = PlaceOf(w);
        return new CheckInResult(true, false, false, WhyNow(w) + PlaceText(place), Waiting: true, Place: place);
    }

    /// <summary>Removes a waiter by id (under the lock); false when there is none.</summary>
    private bool LeaveLineLocked(string id)
    {
        var w = d.Waiting.FirstOrDefault(x => x.Id == id);
        if (w is null) return false;
        d.Waiting.Remove(w);
        Say($"{w.App} left the line for {NamesOf(w.Parts)}");
        return true;
    }

    /// <summary>Drops waiters with no /wait or check-in for SilentSec (under the lock). -> how many.</summary>
    private int DropSilentWaitersLocked(DateTimeOffset now)
    {
        var gone = d.Waiting.Where(w => (now - w.LastSeen).TotalSeconds > SilentSec).ToList();
        foreach (var w in gone)
        {
            d.Waiting.Remove(w);
            Say($"{w.App} left the line for {NamesOf(w.Parts)} (no check-in)");
        }
        return gone.Count;
    }

    /// <summary>Walks the line in order and grants every waiter that would now be granted (under the lock). A waiter is not
    /// handed a part of a machine its own app still holds: an app's queued jobs run one after another. -> granted any.</summary>
    private bool PromoteLocked()
    {
        var any = false;
        foreach (var w in Line().ToList())
            foreach (var p in w.Parts)
            {
                if (d.Grants.Any(g => g.Machine == p.Machine && Same(g.App, w.App) && Need.Overlap(g.Need, w.Need))) continue;
                if (RankIndex(w.App) < 0) d.Ranks.Add(w.App);   // as an ask does: an unranked app never counts as top
                var ask = AskOf(w.App, w.Detail, p, w.OnlyIfFree, null, w.Need, w.By);
                AskResult? no;
                List<Grant> squeeze;
                muted = true;
                try { no = Judge(ask, out squeeze); } finally { muted = false; }
                if (no is not null) continue;
                d.Waiting.Remove(w);
                var res = Commit(ask, null, squeeze, w.Id, $" from the line (waited {Gap(clock.Now - w.Since)})");
                var g = d.Grants.First(x => x.Id == w.Id);
                Replace(g, g with { StartAt = clock.Now.AddSeconds(res.WaitSec), Progress = w.Progress, Next = w.Next });
                any = true;
                break;
            }
        return any;
    }

    // ---- helpers (call under the lock) ----

    /// <summary>Another app ranked above r's that waits for r's machine: r may not go ahead of it ("Bravo is next"), even
    /// when r would fit now. Null when nobody like that waits.</summary>
    private AskResult? LineRefusal(AskRequest r)
    {
        var rank = RankIndex(r.App) is var i && i >= 0 ? i : int.MaxValue;
        // an only-if-free waiter (background job) holds back only other only-if-free asks, as an only-if-free holder would
        var ahead = Line().FirstOrDefault(w => !Same(w.App, r.App) && (!w.OnlyIfFree || r.OnlyIfFree)
            && w.Parts.Any(p => p.Machine == r.Machine) && LineKey(w).Rank < rank && !WaitsForRam(w, r.Machine));
        if (ahead is null) return null;
        var label = Labels.AppAndWho(ahead.App, ahead.By, ahead.Detail, d.Apps, r.Machine.Key, d.NameOf(r.Machine));
        Say($"refused {d.NameOf(r.Machine)} to {Shown(r)}: {label} is next");
        return new AskResult(false, null, 0, ahead.App, null, null, $"busy - {label} is next");
    }

    /// <summary>A waiter that only memory keeps from a machine nobody has: it holds back no other app there.</summary>
    private bool WaitsForRam(Waiter w, Machine m)
    {
        var before = muted;
        muted = true;
        try { return RamRefusal(AskOf(w.App, w.Detail, w.Parts.First(p => p.Machine == m), w.OnlyIfFree, null, w.Need, w.By)) is not null; }
        finally { muted = before; }
    }

    /// <summary>Whole seconds from now until a turn may start (0: now or already).</summary>
    private int SecondsUntil(DateTimeOffset? at) => at is { } s ? Math.Max(0, (int)Math.Ceiling((s - clock.Now).TotalSeconds)) : 0;

    /// <summary>A busy refusal says how many wait for the machine ("; 2 waiting").</summary>
    private AskResult WithLine(AskResult refusal, Machine m)
    {
        var n = d.Waiting.Count(w => w.Parts.Any(p => p.Machine == m));
        return n == 0 || refusal.Busy is null || refusal.Why is null || refusal.Why.EndsWith(" is next", StringComparison.Ordinal)
            ? refusal : refusal with { Why = $"{refusal.Why}; {n} waiting" };
    }

    /// <summary>A removed system leaves every line; a waiter with no machine left drops out (under the lock).</summary>
    private void ForgetSystemInLineLocked(Machine m)
    {
        foreach (var w in d.Waiting.Where(w => w.Parts.Any(p => p.Machine == m)).ToList())
        {
            var left = w.Parts.Where(p => p.Machine != m).ToList();
            var i = d.Waiting.IndexOf(w);
            if (left.Count == 0) d.Waiting.RemoveAt(i);
            else d.Waiting[i] = w with { Parts = left };
        }
    }

    private static AskRequest AskOf(string app, string detail, WaitPart p, bool onlyIfFree, Report? report, Need? need, string? by) =>
        new(app, detail, p.Machine, p.Stop, onlyIfFree, report, need, by);

    private (int Rank, DateTimeOffset Since, int Joined) LineKey(Waiter w) => WaitLine.Key(d, w);

    /// <summary>All waiters in line order: rank, then arrival.</summary>
    private IEnumerable<Waiter> Line() => WaitLine.All(d);

    /// <summary>1 + the waiters ahead of w in the line of any of its machines (the best of its places).</summary>
    private int PlaceOf(Waiter w)
    {
        var key = LineKey(w);
        return w.Parts.Min(p => 1 + d.Waiting.Count(o => o.Id != w.Id && o.Parts.Any(q => q.Machine == p.Machine) && LineKey(o).CompareTo(key) < 0));
    }

    /// <summary>"waiting - …" from what Judge says now about the waiter's first machine.</summary>
    private string WhyNow(Waiter w)
    {
        // as the ask answered: the first machine whose refusal can be waited out (not This PC in Game mode when another one is only busy)
        AskResult? pick = null;
        var at = w.Parts[0].Machine;
        muted = true;
        try
        {
            foreach (var p in w.Parts)
            {
                var no = Judge(AskOf(w.App, w.Detail, p, w.OnlyIfFree, null, w.Need, w.By), out _);
                if (no is null) return "waiting - your turn starts now";
                if (pick is null || (!CanWaitFor(pick) && CanWaitFor(no))) { pick = no; at = p.Machine; }
            }
        }
        finally { muted = false; }
        return WaitingWhy(pick!, w.Parts.Count > 1 ? d.NameOf(at) : null);
    }

    /// <summary>A refusal that ends by itself (busy, reserved, memory): worth waiting in the line for. Game mode is not.</summary>
    private static bool CanWaitFor(AskResult no) => no.Busy is not null || no.ShortOfRam || (no.ReservedBy is not null && no.ReservedBy != GameModeApp);

    private static string WaitingWhy(AskResult refusal, string? where)
    {
        var why = refusal.Why ?? "busy";
        var rest = why.StartsWith("busy - ", StringComparison.Ordinal) ? why["busy - ".Length..] : why;
        return "waiting - " + (where is null ? "" : $"{where}: ") + rest;
    }

    private static string PlaceText(int place) => place == 1 ? "; first in line" : $"; {place - 1} ahead of you";

    private static string Ordinal(int n) => n + (n % 100 is 11 or 12 or 13 ? "th" : (n % 10) switch { 1 => "st", 2 => "nd", 3 => "rd", _ => "th" });

    private string NamesOf(IReadOnlyList<WaitPart> parts) => string.Join(" or ", parts.Select(p => d.NameOf(p.Machine)));
}

/// <summary>The line order, shared by the rules, /state and the cards: rank, then arrival (ties: the order they joined in).</summary>
public static class WaitLine
{
    public static (int Rank, DateTimeOffset Since, int Joined) Key(HubData d, Waiter w) =>
        (d.Ranks.FindIndex(x => string.Equals(x, w.App, StringComparison.OrdinalIgnoreCase)) is var i && i >= 0 ? i : int.MaxValue,
         w.Since, d.Waiting.FindIndex(x => x.Id == w.Id));

    /// <summary>Every waiter, in line order.</summary>
    public static IReadOnlyList<Waiter> All(HubData d) => d.Waiting.OrderBy(w => Key(d, w)).ToList();

    /// <summary>The line of one machine, in order (place = index + 1).</summary>
    public static IReadOnlyList<Waiter> Of(HubData d, Machine m) => All(d).Where(w => w.Parts.Any(p => p.Machine == m)).ToList();
}
