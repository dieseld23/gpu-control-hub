namespace Hub.Core;

public sealed partial class HubRules
{
    public const int SwitchMinutes = 10;
    public const int MaxReserveMinutes = 480;
    public const int SilentSec = 90;

    /// <summary>A stop that failed is tried again this long after (the programs may still hold the graphics card).</summary>
    public const int RetryStopSec = 60;

    /// <summary>Tick runs every second; a gap over this means the hub was paused (the PC slept), and so were the apps'
    /// check-ins.</summary>
    public const int PausedSec = 30;

    private DateTimeOffset? lastTick;

    private static string Hm(DateTimeOffset t) => t.ToLocalTime().ToString("HH:mm");

    private Reservation? LiveReservation(Machine m) =>
        d.Reservations.FirstOrDefault(x => x.Machine == m && x.Until > clock.Now);

    public const string GameModeApp = "Game mode";
    public const string GameModeWhy = "PC Game mode is on - the PC's graphics card is kept for games";

    /// <summary>PC Game mode on: whoever has the PC is stopped (after the grace, as the user's Stop) and no app is given it
    /// until it is turned off. Only the user turns it on or off (the window).</summary>
    public void SetGameMode(bool on)
    {
        lock (gate)
        {
            if (d.GameMode == on) return;
            d.GameMode = on;
            if (on)
            {
                var now = clock.Now;
                foreach (var g in d.Grants.Where(x => x.Machine == Machine.Pc && x.StopAt is null).ToList())
                    Replace(g, g with { StopAt = now.AddSeconds(GraceSec), StopWhy = "PC Game mode" });
            }
            Say(on ? "PC Game mode on: no AI app gets this PC" : "PC Game mode off");
        }
        Notify();
    }

    private partial AskResult? ReservationRefusal(string app, Machine m)
    {
        if (m == Machine.Pc && d.GameMode)
        {
            Say($"refused {d.NameOf(m)} to {app}: PC Game mode");
            return new AskResult(false, null, 0, null, GameModeApp, null, GameModeWhy);
        }
        var res = LiveReservation(m);
        if (res is null || Same(res.App, app)) return null;
        var why = $"reserved by {res.App} until {Hm(res.Until)}";
        Say($"refused {d.NameOf(m)} to {app}: {why}");
        return new AskResult(false, null, 0, null, res.App, res.Until, why);
    }

    /// <summary>An app may reserve a machine that is free or its own and not reserved by another app; the user (byUser)
    /// may reserve any machine, replacing any reservation and stopping nobody.</summary>
    public (bool Ok, string? Why, DateTimeOffset? Until) Reserve(string app, Machine m, int minutes, bool byUser)
    {
        (bool, string?, DateTimeOffset?) res;
        lock (gate) res = ReserveLocked(app, m, minutes, byUser);
        Notify();
        return res;
    }

    private (bool, string?, DateTimeOffset?) ReserveLocked(string app, Machine m, int minutes, bool byUser)
    {
        if (minutes < 1 || minutes > MaxReserveMinutes) return (false, $"minutes must be 1 to {MaxReserveMinutes}", null);
        if (!byUser && m == Machine.Pc && d.GameMode) return (false, GameModeWhy, null);
        if (!byUser)
        {
            var other = LiveReservation(m);
            if (other is not null && !Same(other.App, app)) return (false, $"reserved by {other.App} until {Hm(other.Until)}", null);
            // any other app on the machine - with split claims two apps can hold a part each: the one that reserved could
            // then take the other's part over as "reserved", whatever the ranks
            if (HolderGrants(m).FirstOrDefault(g => !Same(g.App, app)) is { } holder) return (false, $"busy - {holder.App} has it", null);
        }
        if (RankIndex(app) < 0) d.Ranks.Add(app);
        var until = clock.Now.AddMinutes(minutes);
        d.Reservations.RemoveAll(x => x.Machine == m);
        d.Reservations.Add(new Reservation(m, app, until, byUser));
        Say($"reserved {d.NameOf(m)} for {app} until {Hm(until)}{(byUser ? " (by you)" : "")}");
        return (true, null, until);
    }

    /// <summary>app null = the user (cancels any reservation); otherwise only the reserving app's own.</summary>
    public bool CancelReserve(Machine m, string? app)
    {
        bool ok;
        lock (gate)
        {
            var res = d.Reservations.FirstOrDefault(x => x.Machine == m);
            ok = res is not null && (app is null || Same(res.App, app));
            if (ok)
            {
                d.Reservations.Remove(res!);
                Say($"reservation of {d.NameOf(m)} for {res!.App} cancelled{(app is null ? " by you" : "")}");
            }
        }
        if (ok) Notify();
        return ok;
    }

    /// <summary>The user's Stop: the holder's grants stop after the grace; a failed stop is retried at once.</summary>
    public void UserStop(Machine m)
    {
        lock (gate) UserStopLocked(m);
        Notify();
    }

    private void UserStopLocked(Machine m)
    {
        var now = clock.Now;
        foreach (var g in d.Grants.Where(x => x.Machine == m).ToList())
        {
            if (g.StopFailed is not null) Replace(g, g with { StopFailed = null, StopOrdered = false, StopAt = now });
            else if (g.StopAt is null) Replace(g, g with { StopAt = now.AddSeconds(GraceSec), StopWhy = "stopped by you" });
        }
        Say($"you stopped {d.NameOf(m)}");
    }

    /// <summary>The user's Switch: stop whoever has the machine and reserve it for the picked app.</summary>
    public void UserSwitch(Machine m, string app)
    {
        lock (gate)
        {
            UserStopLocked(m);
            ReserveLocked(app, m, SwitchMinutes, byUser: true);
        }
        Notify();
    }

    private static string Gap(TimeSpan t) => t.TotalMinutes < 2 ? $"{(int)t.TotalSeconds} s" : t.TotalHours < 2 ? $"{(int)t.TotalMinutes} min" : $"{t.TotalHours:0.#} h";

    /// <summary>Call every second: drops silent grants (no stop), lapsed reservations, and returns the stops due now.</summary>
    public IReadOnlyList<StopOrder> Tick()
    {
        var orders = new List<StopOrder>();
        bool changed;
        lock (gate)
        {
            var now = clock.Now;
            var woke = lastTick is { } prev && (now - prev).TotalSeconds > PausedSec;
            if (woke)
            {
                // like a hub start: every app gets a fresh SilentSec to check in again
                d.Grants = d.Grants.Select(g => g with { LastCheckIn = now }).ToList();
                d.Waiting = d.Waiting.Select(w => w with { LastSeen = now }).ToList();
                Say($"the hub was paused {Gap(now - lastTick!.Value)} (the PC slept?) - every app gets {SilentSec} s to check in again");
            }
            lastTick = now;
            var before = d.Grants.Count + d.Reservations.Count + d.Waiting.Count;
            var spread = 0;
            foreach (var g in d.Grants.Where(g => g.StopAt is null && (now - g.LastCheckIn).TotalSeconds > SilentSec).ToList())
            {
                d.Grants.Remove(g);
                Say($"{Shown(g)} left {d.NameOf(g.Machine)} without saying done");
            }
            foreach (var r in d.Reservations.Where(r => r.Until <= now).ToList())
            {
                d.Reservations.Remove(r);
                Say($"reservation of {d.NameOf(r.Machine)} for {r.App} ended");
            }
            // a part of an ask for several systems that is being stopped stops the other parts with it
            foreach (var s in d.Grants.Where(g => g.Group is not null && g.StopAt is not null).ToList())
                foreach (var p in d.Grants.Where(g => g.Group == s.Group && g.StopAt is null).ToList())
                {
                    var why = $"{d.NameOf(s.Machine)} part stopped: {s.StopWhy ?? "stopped"}";
                    Replace(p, p with { StopAt = s.StopAt, StopWhy = why });
                    Say($"{Shown(p)} on {d.NameOf(p.Machine)} stops too: {why}");
                    spread++;
                }
            DropSilentWaitersLocked(now);
            var promoted = PromoteLocked();   // a turn ended, a reservation lapsed, memory freed: hand on to the line
            // The stops due now, marked as ordered last: nothing after this can throw before they are returned (a stop
            // marked but never handed over would keep its turn until the app said done).
            foreach (var g in d.Grants.Where(g => g.StopAt <= now && !g.StopOrdered && g.StopFailed is null).ToList())
            {
                Replace(g, g with { StopOrdered = true });
                orders.Add(new StopOrder(g.Id, g.App, g.Machine, g.Stop, g.StopWhy ?? "stopped", g.RecipeAt ?? g.Since));
            }
            foreach (var g in d.Grants.Where(g => g.StopFailed is not null && g.StopFailedAt is { } at && (now - at).TotalSeconds >= RetryStopSec).ToList())
            {
                Replace(g, g with { StopOrdered = true, StopFailedAt = now });   // the next try a minute on, whatever this one answers
                orders.Add(new StopOrder(g.Id, g.App, g.Machine, g.Stop, g.StopWhy ?? "stopped", g.RecipeAt ?? g.Since));
            }
            changed = woke || promoted || orders.Count > 0 || spread > 0 || before != d.Grants.Count + d.Reservations.Count + d.Waiting.Count;
        }
        if (changed) Notify();
        return orders;
    }

    /// <summary>The outcome of a <see cref="StopOrder"/>: ok removes the grant, a failure keeps it with the reason.</summary>
    /// <summary>"pids 41872, 41873; units imagegen.service" (what a stop recipe ends), or null when it has none.</summary>
    private static string? RecipeText(StopRecipe? s)
    {
        var parts = new List<string>();
        if (s?.Pids is { Length: > 0 } p) parts.Add((p.Length == 1 ? "pid " : "pids ") + string.Join(", ", p));
        if (s?.Units is { Length: > 0 } u) parts.Add((u.Length == 1 ? "unit " : "units ") + string.Join(", ", u));
        return parts.Count > 0 ? string.Join("; ", parts) : null;
    }

    /// <summary>The user lets go of turns whose stop failed on this machine (a stop that can never succeed would keep its
    /// turn for good). The hub forgets them; their programs, if still there, show as Not asked. -> how many.</summary>
    public int ForgetFailedStops(Machine m)
    {
        int n;
        lock (gate)
        {
            var failed = d.Grants.Where(g => g.Machine == m && g.StopFailed is not null).ToList();
            foreach (var g in failed)
            {
                d.Grants.Remove(g);
                Say($"you let go of {g.App}'s turn on {d.NameOf(m)} (its stop failed: {g.StopFailed})");
            }
            n = failed.Count;
        }
        if (n > 0) Notify();
        return n;
    }

    public void StopResult(string grantId, bool ok, string? why)
    {
        lock (gate)
        {
            var g = d.Grants.FirstOrDefault(x => x.Id == grantId);
            if (g is null) return;
            if (ok)
            {
                d.Grants.Remove(g);
                Say($"stopped {Shown(g)} on {d.NameOf(g.Machine)}{(RecipeText(g.Stop) is { } what ? " - " + what : "")}");
            }
            else
            {
                var reason = why ?? "the stop failed";
                var again = g.StopFailed == reason;   // a retry that failed the same way: not said again
                Replace(g, g with { StopFailed = reason, StopFailedAt = clock.Now });
                if (!again) Say($"couldn't stop {g.App} on {d.NameOf(g.Machine)}{(RecipeText(g.Stop) is { } what ? $" ({what})" : "")}: {why} - tried again every minute");
            }
        }
        Notify();
    }
}
