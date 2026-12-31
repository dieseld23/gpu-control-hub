using System.Text.Json;
using System.Text.Json.Serialization;

namespace Hub.Core;

/// <summary>A machine the hub hands out, by its key: "pc" (This PC, the one Windows machine) or a system the user added
/// in Settings (machines are data). JSON: the key, as a value and as a dictionary key.</summary>
[JsonConverter(typeof(MachineJson))]
public readonly record struct Machine(string Key)
{
    public static Machine Pc => new("pc");
    public bool IsPc => Key == "pc";
    public override string ToString() => Key;
}

public sealed class MachineJson : JsonConverter<Machine>
{
    public override Machine Read(ref Utf8JsonReader r, Type t, JsonSerializerOptions o) => new((r.GetString() ?? "").Trim().ToLowerInvariant());
    public override void Write(Utf8JsonWriter w, Machine m, JsonSerializerOptions o) => w.WriteStringValue(m.Key);
    public override Machine ReadAsPropertyName(ref Utf8JsonReader r, Type t, JsonSerializerOptions o) => Read(ref r, t, o);
    public override void WriteAsPropertyName(Utf8JsonWriter w, Machine m, JsonSerializerOptions o) => w.WritePropertyName(m.Key);
}

/// <summary>One way to reach a system over the home network (say "Ethernet 192.0.2.26").</summary>
public sealed record NetAddress(string Label, string Address);

/// <summary>A remote system (Linux, reached with `ssh <Key>`): added, edited and removed in the window's Settings.
/// Networks: its network addresses in order of preference (null in a state file from before; then Address is the only
/// one). Address is always the first network address.</summary>
public sealed record SystemInfo(string Key, string Name, string Address, string User, IReadOnlyList<NetAddress>? Networks = null)
{
    public static IReadOnlyList<NetAddress> NetworksOf(SystemInfo s) =>
        s.Networks is { Count: > 0 } n ? n : new[] { new NetAddress("Network", s.Address) };
}

/// <summary>A cable between two machines (This PC included), with each end's address on it. Only its two ends can use it.
/// BackupOnly: measured slower than the network addresses, so used only after them.</summary>
public sealed record CableLink(string Id, string Label, Machine A, string AddressA, Machine B, string AddressB, bool BackupOnly = false)
{
    public bool Joins(Machine x, Machine y) => (A == x && B == y) || (A == y && B == x);
    public bool Has(Machine m) => A == m || B == m;
    /// <summary>The address of m's end (null when m isn't an end).</summary>
    public string? AddressOf(Machine m) => A == m ? AddressA : B == m ? AddressB : null;
}

/// <summary>How the hub shuts an app's AI down: process ids (with their child processes) and, on a Linux system, systemd user
/// units.</summary>
public sealed record StopRecipe(int[] Pids, string[] Units)
{
    public static readonly StopRecipe None = new(Array.Empty<int>(), Array.Empty<string>());
}

/// <summary>OnlyIfFree: refused as busy when any other app has a grant on the machine (stopping or not), whatever the
/// ranks or a reservation say - an app's background jobs ask this way.</summary>
/// <summary>Need: only the GPU or only the CPU, with its VRAM / RAM (null: the whole machine, as before).</summary>
public sealed record AskRequest(string App, string Detail, Machine Machine, StopRecipe Stop, bool OnlyIfFree = false, Report? Report = null,
    Need? Need = null, string? By = null);   // By: who of the app runs it (a session or tool), shown with the app

/// <summary>An ask for several systems at once (one model split across them): all are granted under one id, or none.</summary>
public sealed record AskManyRequest(string App, string Detail, IReadOnlyList<(Machine Machine, StopRecipe Stop)> Parts, bool OnlyIfFree = false, Report? Report = null,
    string? By = null);

/// <summary>HolderDoneBy / HolderNext / HolderNextSec: on a busy answer, what the holder reported (its expected finish, how
/// many jobs it queued, their total time when each has one) - null when it reported nothing.
/// Waiting / Place: the ask joined the machine's waiting line (Id is the turn's id to be); Machine: the key granted (an
/// ask naming several machines it could use).</summary>
public sealed record AskResult(bool Ok, string? Id, int WaitSec, string? Busy, string? ReservedBy, DateTimeOffset? Until, string? Why,
    DateTimeOffset? HolderDoneBy = null, int? HolderNext = null, int? HolderNextSec = null,
    bool Waiting = false, int? Place = null, string? Machine = null)
{
    /// <summary>Refused for lack of memory with no turn on the machine: can be waited for, though no app is in the way.</summary>
    public bool ShortOfRam { get; init; }
}

/// <summary>Waiting / Place: the id is still in a waiting line, at that place.</summary>
public sealed record CheckInResult(bool Ok, bool Stop, bool AskAgain, string? Why, bool Waiting = false, int? Place = null,
    string? Machine = null, int WaitSec = 0);

/// <summary>One machine a waiting ask could use, with the stop recipe for it.</summary>
public sealed record WaitPart(Machine Machine, StopRecipe Stop);

/// <summary>An ask that may wait in the line: Parts are the machines it could use, in the app's order (granted on one).</summary>
public sealed record AskAnyRequest(string App, string Detail, IReadOnlyList<WaitPart> Parts, bool Wait, bool OnlyIfFree = false,
    Report? Report = null, Need? Need = null, string? By = null);

/// <summary>An ask waiting in the line of each machine in Parts. Its Id becomes the turn's id when it is granted.</summary>
public sealed record Waiter(string Id, string App, string Detail, IReadOnlyList<WaitPart> Parts, bool OnlyIfFree, Need? Need, string? By,
    DateTimeOffset Since, DateTimeOffset LastSeen, string? Progress = null, IReadOnlyList<QueuedJob>? Next = null);

/// <summary>A /wait answer: still Waiting (at Place), or the turn started on Machine (start after WaitSec), or AskAgain.
/// Stop: the turn is itself being stopped (taken over, or the user's Stop) - said at once, never held: it has 20 s to wrap up.</summary>
public sealed record WaitResult(bool Ok, bool Waiting, int? Place, string? Machine, int WaitSec, bool AskAgain, string? Why, bool Stop = false);

/// <summary>One approved use of a machine. StopAt set = it is being stopped (no longer counts as the holder).</summary>
public sealed record Grant(string Id, string App, string Detail, Machine Machine, StopRecipe Stop,
    DateTimeOffset Since, DateTimeOffset LastCheckIn, DateTimeOffset? StopAt, string? StopWhy, bool StopOrdered, string? StopFailed,
    DateTimeOffset? RecipeAt = null,   // when the stop recipe was accepted: a pid whose program started later was reused
    bool OnlyIfFree = false,           // asked "only if free": gives the machine up when another app asks
    string? Group = null,              // part of an ask for several systems: the id the app got (one part stopping stops all)
    DateTimeOffset? StopFailedAt = null,    // when the stop last failed: tried again RetryStopSec later
    string? Progress = null,                // what the app reported (Report): a short progress line
    DateTimeOffset? DoneBy = null,          // ... when it expects this job to be done
    IReadOnlyList<QueuedJob>? Next = null,  // ... what it runs next on this machine
    Need? Need = null,                      // only the GPU or only the CPU, with its VRAM / RAM (null: the whole machine)
    string? By = null,                      // who of the app runs it (a session or tool): "App (by)" on cards and in answers
    DateTimeOffset? StartAt = null,         // took over (or came from the line): when its work may start at the latest estimate
    IReadOnlyList<string>? Blockers = null);    // ... the turns being stopped that it waits for (their ids): gone = start now

/// <summary>One kind of job an app asks with (helpers map a kind to its app). Background: asks "only if free". OwnOrder: the
/// helpers first pass the app's own order check (its own queue or status service) for this kind.</summary>
public sealed record AppKind(string Kind, bool Background, bool OwnOrder = false);

/// <summary>A standing service an app keeps running on a system (a systemd unit); its programs show as that app's on the
/// cards, never stopped by the hub for it.</summary>
public sealed record AppService(string Machine, string Unit);

/// <summary>What an app said about itself when it registered (POST /register). Services: null in a state file written before
/// apps could register services.</summary>
public sealed record AppInfo(string Name, string About, IReadOnlyList<AppKind> Kinds, IReadOnlyList<string> Machines, DateTimeOffset LastSeen,
    IReadOnlyList<AppService>? Services = null);

public sealed record RegisterRequest(string App, string About, IReadOnlyList<AppKind> Kinds, IReadOnlyList<string> Machines,
    IReadOnlyList<AppService>? Services = null);

public sealed record Reservation(Machine Machine, string App, DateTimeOffset Until, bool ByUser);

/// <summary>A program the user marked as their own: that pid with that name (a pid used again later is another program).</summary>
public sealed record MineProc(int Pid, string Name);

/// <summary>Everything the hub remembers (saved to its state file).</summary>
public sealed class HubData
{
    public List<string> Ranks { get; set; } = new();
    /// <summary>The remote systems, in the order the user added them (This PC is always there and not listed).</summary>
    public List<SystemInfo> Systems { get; set; } = new();
    /// <summary>Cables between two machines (Settings).</summary>
    public List<CableLink> CableLinks { get; set; } = new();
    /// <summary>Apps' registrations: each app registers itself with the hub (the hub names no app).</summary>
    public List<AppInfo> Apps { get; set; } = new();
    public List<Grant> Grants { get; set; } = new();
    public List<Reservation> Reservations { get; set; } = new();
    /// <summary>Asks waiting for a machine, in arrival order (the line order is rank, then arrival).</summary>
    public List<Waiter> Waiting { get; set; } = new();
    public Dictionary<Machine, List<string>> Ignored { get; set; } = new();
    /// <summary>Programs the user marked as their own ("That's me" on a Not asked line), until each closes.</summary>
    public Dictionary<Machine, List<MineProc>> Mine { get; set; } = new();
    /// <summary>PC Game mode: no app is given this PC (its graphics card is kept for games); the other systems go on as
    /// usual. Stays on until turned off.</summary>
    public bool GameMode { get; set; }

    public HubData Copy() => new()
    {
        GameMode = GameMode,
        Ranks = new(Ranks),
        Systems = new(Systems),
        CableLinks = new(CableLinks),
        Apps = new(Apps),
        Grants = new(Grants),
        Reservations = new(Reservations),
        Waiting = new(Waiting),
        Ignored = Ignored.ToDictionary(kv => kv.Key, kv => new List<string>(kv.Value)),
        Mine = Mine.ToDictionary(kv => kv.Key, kv => new List<MineProc>(kv.Value)),
    };

    /// <summary>This PC first, then the systems.</summary>
    public IReadOnlyList<Machine> Machines() => Systems.Select(s => new Machine(s.Key)).Prepend(Machine.Pc).ToList();

    public string NameOf(Machine m) => m.IsPc ? "This PC" : Systems.FirstOrDefault(s => s.Key == m.Key)?.Name ?? m.Key;
}

public interface IClock { DateTimeOffset Now { get; } }

public sealed class SystemClock : IClock { public DateTimeOffset Now => DateTimeOffset.Now; }

/// <summary>A stop the hub must carry out now (from <see cref="HubRules.Tick"/>).</summary>
public sealed record StopOrder(string GrantId, string App, Machine Machine, StopRecipe Stop, string Why, DateTimeOffset? RecipeAt = null);

public static class MachineNames
{
    /// <summary>Without the hub's data (low-level messages): "This PC" or the system's key.</summary>
    public static string Of(Machine m) => m.IsPc ? "This PC" : m.Key;
}
