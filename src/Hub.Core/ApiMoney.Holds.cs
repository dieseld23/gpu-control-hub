using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Hub.Core;

/// <summary>Money set aside before a paid run (POST /api/hold). A live hold counts against today's limit
/// until it is removed or its time runs out; holds are kept in holdsPath so a restart keeps them.</summary>
public sealed record ApiHold(string Id, string App, string What, decimal Usd, DateTimeOffset Until);

public sealed record HoldResult(bool Ok, string? Id, decimal? LeftUsd, DateTimeOffset? Until, string? Why);

public sealed partial class ApiMoney
{
    private readonly List<ApiHold> holds = new();
    private readonly string? holdsPath;

    private List<ApiHold> LiveHolds()
    {
        lock (holds)
        {
            holds.RemoveAll(h => h.Until <= clock.Now);
            return holds.ToList();
        }
    }

    public HoldResult Hold(string app, decimal usd, string what, int ttlSec)
    {
        if (usd <= 0 || usd > 100) return new(false, null, null, null, "usd must be more than 0 and at most 100");
        if (ttlSec is < 60 or > 7200) return new(false, null, null, null, "ttlSec must be 60 to 7200");
        if (string.IsNullOrWhiteSpace(app) || app.Length > 40) return new(false, null, null, null, "app must be 1 to 40 characters");
        if ((what ?? "").Length > 120) return new(false, null, null, null, "what must be at most 120 characters");
        lock (holds)
        {
            var t = Today();
            if (t.LeftUsd is not decimal left) return new(false, null, null, null, "can't read today's spend - no hold");
            if (usd > left) return new(false, null, left, null, $"only ${left.ToString("F2", CultureInfo.InvariantCulture)} left today");
            var h = new ApiHold(Guid.NewGuid().ToString("N")[..12], app.Trim(), what ?? "", usd, clock.Now.AddSeconds(ttlSec));
            holds.Add(h);
            SaveHolds();
            return new(true, h.Id, left - usd, h.Until, null);
        }
    }

    public bool Unhold(string id)
    {
        lock (holds)
        {
            if (holds.RemoveAll(h => h.Id == id) == 0) return false;
            SaveHolds();
            return true;
        }
    }

    private void LoadHolds()
    {
        if (holdsPath is null || !File.Exists(holdsPath)) return;
        try
        {
            var list = JsonSerializer.Deserialize<List<ApiHold>>(File.ReadAllText(holdsPath), HubJson.Options) ?? new();
            holds.AddRange(list.Where(h => h.Until > clock.Now));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { }
    }

    /// <summary>Temp + rename; a failure keeps the holds in memory (they still count) and is not thrown.</summary>
    private void SaveHolds()
    {
        if (holdsPath is null) return;
        var tmp = holdsPath + ".tmp";
        try
        {
            File.WriteAllText(tmp, JsonSerializer.Serialize(holds, HubJson.Options));
            File.Move(tmp, holdsPath, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            try { File.Delete(tmp); } catch (Exception) { }
        }
    }
}
