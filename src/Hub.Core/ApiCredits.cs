using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Hub.Core;

/// <summary>The credit as the user last entered it, and what is left of it now.</summary>
public sealed record CreditsView(decimal EnteredUsd, DateTimeOffset EnteredAt, DateOnly Expires, decimal UsedUsd, decimal LeftUsd,
    int DaysLeft, decimal PerDayUsd, bool Expired, string? Problem);

public sealed partial class ApiMoney
{
    /// <summary>All Claude API use in the shared spend record at or after <paramref name="since"/> (any money day; a call
    /// without a time is not counted). Null when the record can't be read (problem says why).</summary>
    public decimal? SpentSince(DateTimeOffset since, out string? problem)
    {
        var ledger = ReadLedger(out problem);
        if (ledger is null) return null;
        decimal sum = 0;
        foreach (var (_, day) in (JsonObject)ledger["days"]!)
            foreach (var c in day?["calls"] as JsonArray ?? new JsonArray())
                if (DateTimeOffset.TryParse((string?)(c?["at"] as JsonValue), CultureInfo.InvariantCulture, DateTimeStyles.None, out var at) && at >= since)
                    sum += Cost(c);
        return sum;
    }
}

/// <summary>
/// The Claude API credit the user has left. Nothing on this PC can see the real balance, so the user enters what the
/// console shows and when it expires; the hub takes off what the apps spend from then on (the shared spend record).
/// Saved in the data folder's api-credits.json {usd, expires, enteredAt}. The credit expires at the end of its date.
/// </summary>
public sealed class ApiCredits(string path, ApiMoney money, IClock clock)
{
    public const decimal MaxUsd = 100000;
    private sealed record Saved(decimal Usd, DateOnly Expires, DateTimeOffset EnteredAt);
    private readonly object gate = new();

    private DateOnly Today => DateOnly.FromDateTime(clock.Now.LocalDateTime);
    public DateOnly TodayDate => Today;

    /// <summary>A dollar amount as typed: "$250", "250.75", "$1,234.5". Null when it isn't one (or is negative).</summary>
    public static decimal? ParseUsd(string? text)
    {
        var s = (text ?? "").Trim().Replace("$", "").Replace(",", "").Trim();
        return decimal.TryParse(s, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var v) && v >= 0 ? v : null;
    }

    private static readonly string[] WithYear =
        { "MMM d yyyy", "MMMM d yyyy", "d MMM yyyy", "d MMMM yyyy", "M/d/yyyy", "M/d/yy", "M-d-yyyy", "yyyy-M-d", "yyyy/M/d" };
    private static readonly string[] NoYear = { "MMM d", "MMMM d", "d MMM", "d MMMM", "M/d", "M-d" };

    /// <summary>An expiry date as typed: "Jan 31", "31 Jan", "January 31st", "1/31", "1/31/2027", "Jan 31, 2027",
    /// "2027-01-31". Without a year: this year, or next year when that day has already passed. Null when it isn't a date.</summary>
    public static DateOnly? ParseExpiry(string? text, DateOnly today)
    {
        var s = System.Text.RegularExpressions.Regex.Replace((text ?? "").Trim().Replace(",", " "), @"(\d)(st|nd|rd|th)\b", "$1",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        s = System.Text.RegularExpressions.Regex.Replace(s, @"\s+", " ");
        if (s.Length == 0) return null;
        const DateTimeStyles st = DateTimeStyles.AllowWhiteSpaces;
        if (DateTime.TryParseExact(s, WithYear, CultureInfo.InvariantCulture, st, out var full)) return DateOnly.FromDateTime(full);
        foreach (var f in NoYear)
        {
            var sep = f.Contains('/') ? "/" : f.Contains('-') ? "-" : " ";
            if (!DateTime.TryParseExact(s + sep + today.Year, f + sep + "yyyy", CultureInfo.InvariantCulture, st, out var d)) continue;
            var day = DateOnly.FromDateTime(d);
            return day < today ? day.AddYears(1) : day;
        }
        return null;
    }
    private static decimal Cents(decimal v) => Math.Floor(v * 100) / 100;

    /// <summary>The user entered the balance and its expiry date: counting starts again now.</summary>
    public (bool Ok, string? Why) Set(decimal usd, DateOnly expires)
    {
        if (usd < 0 || usd > MaxUsd) return (false, $"the amount must be $0 to ${MaxUsd:0}");
        if (expires < Today) return (false, "that date has passed");
        lock (gate)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(new Saved(Cents(usd), expires, clock.Now), HubJson.Options));
            File.Move(tmp, path, overwrite: true);
        }
        return (true, null);
    }

    public bool Clear()
    {
        lock (gate)
        {
            if (!File.Exists(path)) return false;
            File.Delete(path);
            return true;
        }
    }

    /// <summary>Null when nothing was entered (or the file can't be read).</summary>
    public CreditsView? View()
    {
        Saved? s;
        lock (gate)
        {
            try { s = File.Exists(path) ? JsonSerializer.Deserialize<Saved>(File.ReadAllText(path), HubJson.Options) : null; }
            catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { s = null; }
        }
        if (s is null) return null;
        var used = money.SpentSince(s.EnteredAt, out var problem);
        var left = Cents(Math.Max(0, s.Usd - (used ?? 0)));
        var expired = Today > s.Expires;
        var days = expired ? 0 : s.Expires.DayNumber - Today.DayNumber + 1;   // today counted
        var perDay = days > 0 ? Cents(left / days) : 0;
        return new CreditsView(s.Usd, s.EnteredAt, s.Expires, used ?? 0, left, days, perDay, expired, problem);
    }
}
