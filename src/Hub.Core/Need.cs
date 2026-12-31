using System.Globalization;

namespace Hub.Core;

/// <summary>Which part of a machine a claim uses.</summary>
public enum Uses { All, Gpu, Cpu }

/// <summary>What a claim says it uses (all optional): only the GPU or only the CPU, and at most how much VRAM and RAM.
/// It shares the machine with a claim on the other part only with its numbers stated - a GPU claim needs VramGb and
/// RamGb, a CPU claim RamGb; without them it takes the whole machine (the hub never guesses).</summary>
public sealed record Need(Uses Uses, double? VramGb, double? RamGb)
{
    public const double MaxGb = 1024;
    /// <summary>Kept free when two claims share a machine.</summary>
    public const double RamMarginGb = 2, VramMarginGb = 0.5;
    /// <summary>A reading older than this doesn't decide a shared machine.</summary>
    public static readonly TimeSpan FreshFor = TimeSpan.FromMinutes(2);

    /// <summary>The part this claim really holds: its own when its numbers are stated, else the whole machine.</summary>
    public Uses Shares => Uses switch
    {
        Uses.Gpu when VramGb is not null && RamGb is not null => Uses.Gpu,
        Uses.Cpu when RamGb is not null => Uses.Cpu,
        _ => Uses.All,
    };

    public static Uses SharesOf(Need? n) => n?.Shares ?? Uses.All;

    /// <summary>Do two claims on one machine get in each other's way (as one holder at a time)?</summary>
    public static bool Overlap(Need? a, Need? b)
    {
        var (x, y) = (SharesOf(a), SharesOf(b));
        return x == Uses.All || y == Uses.All || x == y;
    }

    /// <summary>Null within limits, else what is wrong (for a 400).</summary>
    public string? Problem() =>
        VramGb is < 0 or > MaxGb ? $"vramGb must be 0 to {MaxGb}" : RamGb is < 0 or > MaxGb ? $"ramGb must be 0 to {MaxGb}" : null;

    public static string Gb(double x) => Math.Max(0, x).ToString("0.#", CultureInfo.InvariantCulture);

    public static string PartName(Uses u) => u switch { Uses.Gpu => "GPU", Uses.Cpu => "CPU", _ => "machine" };

    /// <summary>A card title's holder part: "free", the app holding the whole machine, or "GPU: X · CPU: Y" when parts are held
    /// separately. The apps alone: who of an app runs the job stands in the card's line about it (Labels).</summary>
    public static string Holders(IEnumerable<Grant> grants)
    {
        var live = grants.Where(g => g.StopAt is null).ToList();
        if (live.Count == 0) return "free";
        if (live.FirstOrDefault(g => SharesOf(g.Need) == Uses.All) is { } whole) return whole.App;
        string Of(Uses u) => live.FirstOrDefault(g => SharesOf(g.Need) == u) is { } g ? g.App : "free";
        return $"GPU: {Of(Uses.Gpu)} · CPU: {Of(Uses.Cpu)}";
    }

    /// <summary>Added to a card's grant line: " (GPU only: 13 GB VRAM, 6 GB RAM)" / " (CPU only: 20 GB RAM)"; "" for the whole machine.</summary>
    public static string Tail(Grant g) => SharesOf(g.Need) switch
    {
        Uses.Gpu => $" (GPU only: {Gb(g.Need!.VramGb!.Value)} GB VRAM, {Gb(g.Need.RamGb!.Value)} GB RAM)",
        Uses.Cpu => $" (CPU only: {Gb(g.Need!.RamGb!.Value)} GB RAM)",
        _ => "",
    };
}
