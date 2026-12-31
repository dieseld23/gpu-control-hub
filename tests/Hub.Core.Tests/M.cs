using Hub.Core;

namespace Hub.Core.Tests;

/// <summary>The test systems (machines are data: This PC + the systems added in Settings).</summary>
public static class M
{
    public static readonly Machine Atlas = new("atlas");
    public static readonly Machine Bolt = new("bolt");
    public static List<SystemInfo> Systems() => new() { new("atlas", "Atlas", "192.0.2.26", "user"), new("bolt", "Bolt", "192.0.2.22", "bolt") };
}
