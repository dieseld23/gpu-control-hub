using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Hub.Core;

public sealed record ApiCall(DateTimeOffset? At, string App, string What, decimal Usd);

public sealed record ApiToday(string Day, decimal LimitUsd, decimal? SpentUsd, decimal? LeftUsd, bool LimitReadOnly, string? Problem,
    IReadOnlyList<ApiCall> Recent, decimal HeldUsd, IReadOnlyList<ApiHold> Holds);

/// <summary>
/// The API day limit for all apps (hub-config.json apiLimitFile) and the spend record apps share (apiLedgerFile; apps that
/// write it directly follow the same rules: money day 23:00 to 23:00 named by its start date; lock file created exclusively, stale after 2 min, wait at most 3 s; temp + rename; newest 62 days kept;
/// a damaged record is never written over).
/// </summary>
public sealed partial class ApiMoney
{
    public const int KeepDays = 62;
    private static readonly TimeSpan StaleLock = TimeSpan.FromMinutes(2), LockWait = TimeSpan.FromSeconds(3);

    private readonly string limitFile, ledgerFile;
    private readonly IClock clock;
    private readonly bool limitReadOnly;

    public ApiMoney(string limitFile, string ledgerFile, IClock clock, bool limitReadOnly, string? holdsPath = null)
    {
        this.limitFile = limitFile; this.ledgerFile = ledgerFile; this.clock = clock; this.limitReadOnly = limitReadOnly;
        this.holdsPath = holdsPath;
        LoadHolds();
    }

    /// <summary>Opens for reading without blocking other programs' writes (their temp + rename onto the file).</summary>
    public static FileStream OpenRead(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    private sealed class Cache { public (DateTime, long)? Key; public string? Text; }
    private readonly Cache limitCache = new(), ledgerCache = new();
    /// <summary>How many times a file was actually opened (tests).</summary>
    internal int Reads;

    /// <summary>The file's text; opened again only when its write time or size changed (fresh: always).</summary>
    private string ReadText(string path, Cache c, bool fresh = false)
    {
        lock (c)
        {
            var fi = new FileInfo(path);
            if (!fi.Exists) throw new FileNotFoundException("missing", path);
            var key = (fi.LastWriteTimeUtc, fi.Length);
            if (!fresh && c.Key == key && c.Text is not null) return c.Text;
            Interlocked.Increment(ref Reads);
            using var s = OpenRead(path);
            using var r = new StreamReader(s);
            c.Text = r.ReadToEnd();
            c.Key = key;
            return c.Text;
        }
    }

    public static string MoneyDay(DateTime local)
    {
        var from = local.Date.AddHours(23);
        if (local < from) from = from.AddDays(-1);
        return from.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    }

    private static decimal Cents(decimal v) => Math.Floor(v * 100) / 100;

    private (decimal Limit, string? Problem) ReadLimit()
    {
        try
        {
            var n = JsonNode.Parse(ReadText(limitFile, limitCache).TrimStart('\uFEFF'))?["apiDayMaxUsd"];
            if (n is JsonValue v && v.TryGetValue<decimal>(out var d) && d >= 0 && d <= 100) return (Cents(d), null);
            return (0, "the API limit file has no limit from 0 to 100 - no paid calls");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            return (0, "the API limit file can't be read - no paid calls");
        }
    }

    private JsonObject? ReadLedger(out string? problem, bool fresh = false)
    {
        problem = null;
        if (!File.Exists(ledgerFile)) return new JsonObject { ["days"] = new JsonObject() };
        try
        {
            var o = JsonNode.Parse(ReadText(ledgerFile, ledgerCache, fresh)) as JsonObject;
            if (o?["days"] is JsonObject) return o;
            problem = "the spend record is not in the expected form";
        }
        catch (JsonException) { problem = "the spend record is damaged"; }
        catch (IOException e) { problem = $"the spend record couldn't be read ({e.Message})"; }
        return null;
    }

    private static decimal Cost(JsonNode? c) =>
        c?["costUsd"] is JsonValue v && v.TryGetValue<decimal>(out var d) ? Math.Max(0, d) : 0;

    public ApiToday Today()
    {
        var day = MoneyDay(clock.Now.LocalDateTime);
        var (limit, problem) = ReadLimit();
        var ledger = ReadLedger(out var ledgerProblem);
        decimal? spent = null;
        var recent = new List<ApiCall>();
        if (ledger is not null)
        {
            var calls = ledger["days"]?[day]?["calls"] as JsonArray ?? new JsonArray();
            spent = calls.Sum(Cost);
            recent = calls.Reverse().Take(10).Select(c => new ApiCall(
                DateTimeOffset.TryParse((string?)(c?["at"] as JsonValue), CultureInfo.InvariantCulture, DateTimeStyles.None, out var at) ? at : null,
                (string?)(c?["app"] as JsonValue) ?? (string?)(c?["kind"] as JsonValue) ?? "?",
                (string?)(c?["what"] as JsonValue) ?? (string?)(c?["model"] as JsonValue) ?? "",
                Cost(c))).ToList();
        }
        var live = LiveHolds();
        var held = live.Sum(h => h.Usd);
        decimal? left = spent is null ? null : Math.Max(0, limit - spent.Value - held);
        return new ApiToday(day, limit, spent, left, limitReadOnly, problem ?? ledgerProblem, recent, held, live);
    }

    public (bool Ok, string? Why) Record(string app, decimal usd, string what, string? id)
    {
        if (usd < 0 || usd > 100) return (false, "usd must be 0 to 100");
        if (string.IsNullOrWhiteSpace(app) || app.Length > 40) return (false, "app must be 1 to 40 characters");
        if ((what ?? "").Length > 120) return (false, "what must be at most 120 characters");
        var lockFile = ledgerFile + ".lock";
        var until = DateTime.UtcNow + LockWait;
        FileStream? held = null;
        while (held is null)
        {
            try { held = new FileStream(lockFile, FileMode.CreateNew, FileAccess.Write, FileShare.None); }
            catch (IOException) when (File.Exists(lockFile))
            {
                if (DateTime.Now - File.GetLastWriteTime(lockFile) > StaleLock) { try { File.Delete(lockFile); } catch (IOException) { } continue; }
                if (DateTime.UtcNow >= until) return (false, "the spend record is busy (another app is using it)");
                Thread.Sleep(25);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return (false, $"the spend record couldn't be locked ({e.Message})"); }
        }
        try
        {
            using (held) { }
            var ledger = ReadLedger(out var problem, fresh: true);
            if (ledger is null) return (false, problem);
            var days = (JsonObject)ledger["days"]!;
            var day = MoneyDay(clock.Now.LocalDateTime);
            if (days[day] is not JsonObject today) days[day] = today = new JsonObject();
            if (today["calls"] is not JsonArray calls) today["calls"] = calls = new JsonArray();
            // The same id again (a retry) replaces the earlier entry instead of counting twice.
            if (id is not null)
                foreach (var old in calls.Where(c => (string?)(c?["id"] as JsonValue) == id).ToList()) calls.Remove(old);
            // kind "hub2": the label other readers of the shared record already use for calls recorded through the hub.
            calls.Add(new JsonObject
            {
                ["id"] = id ?? "hub2-" + Guid.NewGuid().ToString("N"),
                ["kind"] = "hub2",
                ["app"] = app.Trim(),
                ["what"] = what ?? "",
                ["at"] = clock.Now.ToString("o", CultureInfo.InvariantCulture),
                ["costUsd"] = usd,
            });
            foreach (var old in days.Select(kv => kv.Key).OrderBy(k => k, StringComparer.Ordinal).SkipLast(KeepDays).ToList()) days.Remove(old);
            var tmp = ledgerFile + ".tmp";
            try
            {
                File.WriteAllText(tmp, ledger.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
                File.Move(tmp, ledgerFile, overwrite: true);
                if (id is not null) Unhold(id);   // the spend settles its hold (API.md: the id is the hold id)
                return (true, null);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                try { File.Delete(tmp); } catch (Exception) { }
                return (false, $"the spend record couldn't be written ({e.Message})");
            }
        }
        finally { try { File.Delete(lockFile); } catch (IOException) { } }
    }

    public (bool Ok, string? Why) SetLimit(decimal usd, string by)
    {
        if (limitReadOnly) return (false, "the limit is read-only here");
        if (usd < 0 || usd > 100) return (false, "the limit must be 0 to 100");
        var o = new JsonObject { ["apiDayMaxUsd"] = Cents(usd), ["at"] = clock.Now.ToString("o", CultureInfo.InvariantCulture), ["by"] = by };
        var tmp = limitFile + ".tmp";
        File.WriteAllText(tmp, o.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        File.Move(tmp, limitFile, overwrite: true);
        return (true, null);
    }
}
