using System.Text.Json;
using System.Text.Json.Serialization;

namespace Hub.Core;

public enum Heat { Normal, Warm, Hot }

/// <summary>A round gauge beside a bar: its text ("58 W", "42 °C"), how full (0-1; null: the number alone) and its
/// level (temperature only: a card at its power limit is working, not in trouble).</summary>
public sealed record Gauge(string Text, double? Fraction, Heat Level);

/// <summary>One bar on a Visual card: its label, how full (0-1, null: no bar), the value beside it, its level, and for the
/// GPU and CPU rows a watt gauge (against the power limit) and a temperature gauge (against 100 C).</summary>
public sealed record Meter(string Label, double? Fraction, string Value, Heat Level, Gauge? Power, Gauge? Temp);

/// <summary>The bars of a Visual machine card, from a reading: GPU use, its memory (VRAM), CPU use and memory (RAM). A
/// reading that isn't there leaves out its bar. Amber at 75% full, red at 90%; temperatures amber at 75 C, red at 85 C.
/// The window fades a bar to its new colour (Glide) rather than switching at once.</summary>
public static class CardMeters
{
    public const double WarmFull = 0.75, HotFull = 0.90, WarmC = 75, HotC = 85;

    /// <summary>unit: how temperatures are written (°C or °F); the gauge and its colours always go by Celsius.</summary>
    public static IReadOnlyList<Meter> Of(Reading r, TempUnit unit = TempUnit.C)
    {
        var list = new List<Meter>();
        Use("GPU", r.GpuLoadPct, r.GpuWatts, r.GpuPowerLimitW, r.GpuTempC, unit, list);
        Memory("VRAM", r.GpuMemUsedGb, r.GpuMemTotalGb, list);
        Use("CPU", r.CpuLoadPct, r.CpuWatts, r.CpuPowerLimitW, r.CpuTempC, unit, list);
        Memory("RAM", r.RamUsedGb, r.RamTotalGb, list);
        return list;
    }

    private static void Use(string label, double? pct, double? watts, double? limit, double? tempC, TempUnit unit, List<Meter> list)
    {
        if (pct is null && watts is null && tempC is null) return;
        var f = pct is double p ? Math.Clamp(p / 100, 0, 1) : (double?)null;
        var power = watts is double w ? new Gauge($"{w:0} W", limit is > 0 ? Math.Clamp(w / limit.Value, 0, 1) : null, Heat.Normal) : null;
        var temp = tempC is double c ? new Gauge(Temps.Text(c, unit, " °"), Math.Clamp(c / 100, 0, 1), c >= HotC ? Heat.Hot : c >= WarmC ? Heat.Warm : Heat.Normal) : null;
        list.Add(new Meter(label, f, pct is double q ? $"{q:0}%" : "", Level(f), power, temp));
    }

    private static void Memory(string label, double? used, double? total, List<Meter> list)
    {
        if (used is not double u || total is not double t || t <= 0) return;
        var f = Math.Clamp(u / t, 0, 1);
        list.Add(new Meter(label, f, $"{u:0.0} / {t:0} GB", Level(f), null, null));
    }

    private static Heat Level(double? f) => f >= HotFull ? Heat.Hot : f >= WarmFull ? Heat.Warm : Heat.Normal;
}

/// <summary>Bars and gauges glide to a new value instead of jumping: each frame moves a share of the way there (an
/// ease-out of about 1.5 s) and lands exactly on it at the end, so the window can stop drawing. The glide is drawn
/// FramesPerSecond times a second, not at the screen's own rate: at 120 Hz every glide was 200 drawings of every bar
/// and ring, and with several machines in use that was most of what the shown window cost.</summary>
public static class Glide
{
    /// <summary>Close: within 1 % of the bar the value is set outright - the end of a glide, and a change too small to see
    /// (readings jitter a little at every look) is not animated at all. It was 0.2 %: half a second more per glide.</summary>
    public const double Tau = 0.3, Close = 0.01;
    public const int FramesPerSecond = 20, FrameMs = 1000 / FramesPerSecond;

    public static double Step(double shown, double target, double dtSec, double tau = Tau)
    {
        if (dtSec <= 0 || shown == target) return shown;
        if (Math.Abs(target - shown) < Close) return target;
        var next = shown + (target - shown) * (1 - Math.Exp(-dtSec / tau));
        return Math.Abs(target - next) < Close ? target : next;
    }
}

public enum CardStyle { Visual, Simple }

public enum TempUnit { C, F }

/// <summary>Temperatures as the window writes them: Celsius, or Fahrenheit when Settings says so.</summary>
public static class Temps
{
    public static double In(double celsius, TempUnit unit) => unit == TempUnit.F ? celsius * 9 / 5 + 32 : celsius;

    /// <summary>"42 °C" / "108 °F" (sep " °"), or "42 C" / "108 F" (sep " ").</summary>
    public static string Text(double celsius, TempUnit unit, string sep) => $"{In(celsius, unit):0}{sep}{unit}";
}

/// <summary>Where the window was and how big when the hub last ran (its outer edge, in physical pixels), and whether the
/// user had sized it: then it keeps that size, else the hub goes on fitting its height to the cards.</summary>
public sealed record WindowPlace(int X, int Y, int Width, int Height, bool UserSized);

/// <summary>The window's own choices, kept in the data folder's window.json: the machine cards as bars (Visual, the
/// default) or one line of text (Simple), temperatures in Celsius (the default) or Fahrenheit, and the window's place
/// and size for the next start (null until it was first kept: the window opens where Windows puts it).</summary>
public sealed record WindowPrefs(CardStyle Cards, TempUnit Temp = TempUnit.C, WindowPlace? Place = null)
{
    public const string FileName = "window.json";
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };

    public static WindowPrefs Load(string path)
    {
        try { return File.Exists(path) ? JsonSerializer.Deserialize<WindowPrefs>(File.ReadAllText(path), Json) ?? new(CardStyle.Visual) : new(CardStyle.Visual); }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException or NotSupportedException) { return new(CardStyle.Visual); }
    }

    public static void Save(string path, WindowPrefs p) => File.WriteAllText(path, JsonSerializer.Serialize(p, Json));
}
