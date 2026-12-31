using System.Text.Json;
using Hub.Core;

namespace Hub.Core.Tests;

/// <summary>Machines are data: This PC plus the systems the user adds.</summary>
public sealed class MachinesTests : IDisposable
{
    private readonly string dir = Directory.CreateTempSubdirectory("hub-machines-").FullName;
    private readonly FakeClock clock = new();
    public void Dispose() => Directory.Delete(dir, true);

    [Fact]
    public void OldStateFile_LoadsWithItsMachines()
    {
        // The shape the enum-era hub wrote: machines as "pc"/"atlas"/"bolt", no "systems".
        var path = Path.Combine(dir, "hub-state.json");
        File.WriteAllText(path, """
        { "ranks": ["Alpha"],
          "grants": [ { "id": "a1", "app": "Alpha", "detail": "x", "machine": "atlas", "stop": { "pids": [], "units": [] },
                        "since": "2026-12-13T08:00:00+00:00", "lastCheckIn": "2026-12-13T08:00:00+00:00" } ],
          "reservations": [ { "machine": "bolt", "app": "Alpha", "until": "2026-12-13T09:00:00+00:00", "byUser": true } ],
          "ignored": { "atlas": ["python"] }, "gameMode": false }
        """);
        var log = new List<string>();
        var d = HubStore.Load(path, clock, log.Add);
        Assert.Empty(log);
        Assert.Equal((M.Atlas, M.Bolt), (d.Grants.Single().Machine, d.Reservations.Single().Machine));
        Assert.Equal(new[] { "python" }, d.Ignored[M.Atlas]);
        Assert.Empty(d.Systems);
        HubStore.Save(path, d);
        var back = JsonDocument.Parse(File.ReadAllText(path)).RootElement;
        Assert.Equal("atlas", back.GetProperty("grants")[0].GetProperty("machine").GetString());
        Assert.Equal("python", back.GetProperty("ignored").GetProperty("atlas")[0].GetString());
        Assert.Equal("bolt", back.GetProperty("reservations")[0].GetProperty("machine").GetString());
    }

    [Fact]
    public void NewSystem_CanBeAskedFor()
    {
        var lab = new Machine("lab3");
        var d = new HubData { Ranks = new() { "Alpha" }, Systems = new() { new("lab3", "Lab 3", "192.0.2.30", "user") } };
        var h = new HubRules(clock, d);
        Assert.True(h.HasMachine("lab3"));
        Assert.True(h.Ask(T.Ask("Alpha", lab)).Ok);
        var json = JsonSerializer.Serialize(StateView.Build(h.Snapshot(), _ => null,
            new ApiToday("d", 10m, 0m, 10m, false, null, Array.Empty<ApiCall>(), 0m, Array.Empty<ApiHold>()), clock.Now), HubJson.Options);
        var m = JsonDocument.Parse(json).RootElement.GetProperty("machines").GetProperty("lab3");
        Assert.Equal(("Lab 3", "Alpha"), (m.GetProperty("name").GetString(), m.GetProperty("app").GetString()));
    }

    [Fact]
    public void UnknownMachine_Refused()
    {
        var h = new HubRules(clock, T.Seeded());
        Assert.False(h.HasMachine("mars"));
        Assert.True(h.HasMachine("pc"));
        Assert.True(h.HasMachine("bolt"));
    }

    [Fact]
    public void Machines_PcFirst()
    {
        var d = new HubData { Systems = new() { new("bolt", "Bolt", "a", "u"), new("atlas", "Atlas", "b", "u") } };
        Assert.Equal(new[] { "pc", "bolt", "atlas" }, d.Machines().Select(m => m.Key));
        Assert.Equal(("This PC", "Bolt", "zz"), (d.NameOf(Machine.Pc), d.NameOf(M.Bolt), d.NameOf(new Machine("zz"))));
        Assert.True(Machine.Pc.IsPc);
        Assert.False(M.Atlas.IsPc);
    }
}
