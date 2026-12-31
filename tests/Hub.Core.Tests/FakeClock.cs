using Hub.Core;

namespace Hub.Core.Tests;

/// <summary>A clock the tests move by hand.</summary>
public sealed class FakeClock : IClock
{
    public FakeClock(DateTimeOffset start) { Now = start; }
    public FakeClock() : this(new DateTimeOffset(2026, 12, 13, 8, 0, 0, TimeSpan.Zero)) { }
    public DateTimeOffset Now { get; set; }
    public void Advance(TimeSpan by) => Now += by;
}

public static class T
{
    public static readonly StopRecipe NoStop = new(Array.Empty<int>(), Array.Empty<string>());

    public static HubData Seeded() => new() { Ranks = new() { "Alpha", "Bravo", "Charlie", "Delta" }, Systems = M.Systems() };

    public static AskRequest Ask(string app, Machine m, string detail = "work", StopRecipe? stop = null) =>
        new(app, detail, m, stop ?? NoStop);
}
