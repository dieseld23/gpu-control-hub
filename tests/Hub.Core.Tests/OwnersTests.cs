using System.Text.Json;
using Hub.Core;

namespace Hub.Core.Tests;

/// <summary>
/// Programs an app starts (an editor, python scripts) show as that app's, not "not asked". An app's short turns come one
/// after another (a shot each); a look made as one turn ended, or before the next turn's recipe, would list the app's own
/// program as not asked. A program a turn covered stays that app's while every look since still lists it.
/// </summary>
public class OwnersTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 14, 15, 0, 0, TimeSpan.Zero);
    private static readonly string[] None = Array.Empty<string>();
    private static readonly Grant[] NoTurns = Array.Empty<Grant>();
    private readonly ProgramOwners owners = new();

    private static Reading Look(int sec, params GpuProc[] p) => new(T0.AddSeconds(sec), true, null, null, null, null, null, null, null, null, null, p);
    private static GpuProc Prog(int pid, string name, params int[] ancestors) => new(pid, name, 0.1) { Ancestors = ancestors };
    private static Grant Turn(string app, params int[] pids) =>
        new("g" + string.Join("-", pids), app, "x", M.Bolt, new StopRecipe(pids, Array.Empty<string>()), default, default, null, null, false, null);

    [Fact]
    public void ProgramFromAnEndedTurn_ShowsAsThatApp()
    {
        var r = Look(0, Prog(500, "SceneEditor", 401, 400));
        owners.See(M.Bolt, r, new[] { Turn("Echo", 400) });
        Assert.Empty(NotAsked.Of(r, NoTurns, None, owners.For(M.Bolt)));
        var t = Assert.Single(NotAsked.Theirs(r, NoTurns, None, owners.For(M.Bolt)));
        Assert.Equal((500, "Echo"), (t.Proc.Pid, t.App));
    }

    [Fact]
    public void ProgramFromTheLastTurn_DuringTheNextTurn_StillThatApps()
    {
        owners.See(M.Bolt, Look(0, Prog(500, "SceneEditor", 400)), new[] { Turn("Echo", 400) });
        var r = Look(5, Prog(500, "SceneEditor", 400), Prog(600, "SceneEditor", 599));
        var next = new[] { Turn("Echo", 599) };
        owners.See(M.Bolt, r, next);
        Assert.Empty(NotAsked.Of(r, next, None, owners.For(M.Bolt)));
        // 600 is covered by the turn now: it is on the turn's own line, not listed again
        Assert.Equal(new[] { 500 }, NotAsked.Theirs(r, next, None, owners.For(M.Bolt)).Select(t => t.Proc.Pid));
    }

    [Fact]
    public void Forgotten_WhenALookNoLongerListsIt()
    {
        owners.See(M.Bolt, Look(0, Prog(500, "SceneEditor", 400)), new[] { Turn("Echo", 400) });
        owners.See(M.Bolt, Look(5), NoTurns);
        var back = Look(10, Prog(500, "SceneEditor", 1));   // the pid used again later
        owners.See(M.Bolt, back, NoTurns);
        Assert.Single(NotAsked.Of(back, NoTurns, None, owners.For(M.Bolt)));
        Assert.False(owners.Remembers(M.Bolt));
    }

    [Fact]
    public void PidTakenByAnotherProgram_IsNotTheirs()
    {
        owners.See(M.Bolt, Look(0, Prog(500, "SceneEditor", 400)), new[] { Turn("Echo", 400) });
        var r = Look(5, Prog(500, "python", 1));
        owners.See(M.Bolt, r, NoTurns);
        Assert.Single(NotAsked.Of(r, NoTurns, None, owners.For(M.Bolt)));
        Assert.Empty(NotAsked.Theirs(r, NoTurns, None, owners.For(M.Bolt)));
    }

    [Fact]
    public void NeverInATurn_StaysNotAsked()   // a shared service no turn names
    {
        var r = Look(0, Prog(2404, "python", 2242), Prog(500, "SceneEditor", 400));
        owners.See(M.Bolt, r, new[] { Turn("Echo", 400) });
        Assert.Equal(new[] { 2404 }, NotAsked.Of(r, NoTurns, None, owners.For(M.Bolt)).Select(p => p.Pid));
    }

    [Fact]
    public void OtherMachine_NotMixedUp()
    {
        owners.See(M.Bolt, Look(0, Prog(500, "SceneEditor", 400)), new[] { Turn("Echo", 400) });
        Assert.Single(NotAsked.Of(Look(0, Prog(500, "SceneEditor", 400)), NoTurns, None, owners.For(M.Atlas)));
    }

    [Fact]
    public void Remembers_WhileAProgramFromATurnIsListed()
    {
        Assert.False(owners.Remembers(M.Bolt));
        owners.See(M.Bolt, Look(0, Prog(500, "SceneEditor", 400)), new[] { Turn("Echo", 400) });
        Assert.True(owners.Remembers(M.Bolt));
    }

    [Fact]
    public void OfflineLook_KeepsWhatItKnew()
    {
        owners.See(M.Bolt, Look(0, Prog(500, "SceneEditor", 400)), new[] { Turn("Echo", 400) });
        owners.See(M.Bolt, Reading.Failed(T0.AddSeconds(5), "Bolt is offline"), NoTurns);
        Assert.True(owners.Remembers(M.Bolt));
    }

    [Fact]
    public void Ignored_HidesTheirsToo()
    {
        var r = Look(0, Prog(500, "SceneEditor", 400));
        owners.See(M.Bolt, r, new[] { Turn("Echo", 400) });
        Assert.Empty(NotAsked.Theirs(r, NoTurns, new[] { "sceneeditor" }, owners.For(M.Bolt)));
    }

    [Fact]
    public void State_ListsTheirsWithTheApp_NotAsNotAsked()
    {
        var r = Look(0, Prog(500, "SceneEditor", 400), Prog(2404, "python", 2242));
        owners.See(M.Atlas, r, new[] { Turn("Echo", 400) });
        var json = JsonSerializer.Serialize(StateView.Build(new HubData { Systems = M.Systems() }, m => m == M.Atlas ? r : null,
            new ApiToday("d", 10m, 0m, 10m, false, null, Array.Empty<ApiCall>(), 0m, Array.Empty<ApiHold>()), T0, owners.For), HubJson.Options);
        var atlas = JsonDocument.Parse(json).RootElement.GetProperty("machines").GetProperty("atlas");
        Assert.Equal(new[] { 2404 }, atlas.GetProperty("notAsked").EnumerateArray().Select(p => p.GetProperty("pid").GetInt32()));
        var t = Assert.Single(atlas.GetProperty("theirs").EnumerateArray());
        Assert.Equal((500, "SceneEditor", "Echo"), (t.GetProperty("pid").GetInt32(), t.GetProperty("name").GetString(), t.GetProperty("app").GetString()));
    }
}

/// <summary>A shared service on a system that no turn names would always be "not asked";
/// an app may register the standing services it keeps running, and those show as that app's.</summary>
public class ServiceOwnersTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 14, 15, 0, 0, TimeSpan.Zero);
    private static readonly string[] None = Array.Empty<string>();
    private static readonly Grant[] NoTurns = Array.Empty<Grant>();

    private static HubData Data() => new()
    {
        Ranks = new() { "Bravo" }, Systems = M.Systems(),
        Apps = new() { new AppInfo("Bravo", "x", Array.Empty<AppKind>(), new[] { "atlas" }, T0, new[] { new AppService("atlas", "bravo-imagegen.service") }) },
    };
    private static Reading Look(params GpuProc[] p) => new(T0, true, null, null, null, null, null, null, null, null, null, p);
    private static GpuProc Svc(string unit = "bravo-imagegen.service") => new(2404, "python", 0.2) { Ancestors = new[] { 2242 }, Group = 2404, Unit = unit };

    [Fact]
    public void RegisteredService_ShowsAsItsApp_NotAsNotAsked()
    {
        var r = Look(Svc());
        var of = Ownership.For(Data(), M.Atlas, null);
        Assert.Empty(NotAsked.Of(r, NoTurns, None, of));
        Assert.Equal((2404, "Bravo"), NotAsked.Theirs(r, NoTurns, None, of).Select(t => (t.Proc.Pid, t.App)).Single());
    }

    [Fact]
    public void RegisteredService_WithoutTheSuffix_StillMatches() =>
        Assert.Equal("Bravo", Ownership.For(Data(), M.Atlas, null)(Svc("bravo-imagegen")));

    [Fact]
    public void SameUnitOnAnotherMachine_IsNotTheirs() =>
        Assert.Single(NotAsked.Of(Look(Svc()), NoTurns, None, Ownership.For(Data(), M.Bolt, null)));

    [Fact]
    public void OtherUnit_StaysNotAsked() =>
        Assert.Single(NotAsked.Of(Look(Svc("other-imagegen.service")), NoTurns, None, Ownership.For(Data(), M.Atlas, null)));

    [Fact]
    public void ATurnsProgram_StillShowsAsThatTurnsApp()
    {
        var owners = new ProgramOwners();
        var p = Svc();
        var turn = new Grant("g1", "Alpha", "x", M.Atlas, new StopRecipe(new[] { 2242 }, Array.Empty<string>()), default, default, null, null, false, null);
        owners.See(M.Atlas, Look(p), new[] { turn });
        Assert.Equal("Alpha", Ownership.For(Data(), M.Atlas, owners.For(M.Atlas))(p));
    }

    [Fact]
    public void State_ListsARegisteredServiceUnderTheirs_WithoutLearnedOwners()
    {
        var r = Look(Svc());
        var json = JsonSerializer.Serialize(StateView.Build(Data(), m => m == M.Atlas ? r : null,
            new ApiToday("d", 10m, 0m, 10m, false, null, Array.Empty<ApiCall>(), 0m, Array.Empty<ApiHold>()), T0), HubJson.Options);
        var atlas = JsonDocument.Parse(json).RootElement.GetProperty("machines").GetProperty("atlas");
        Assert.Empty(atlas.GetProperty("notAsked").EnumerateArray());
        Assert.Equal("Bravo", atlas.GetProperty("theirs")[0].GetProperty("app").GetString());
    }

    [Fact]
    public void AppsPage_LineListsServices()
    {
        var a = Data().Apps[0];
        Assert.Equal("x | machines: atlas | services: bravo-imagegen.service on atlas | seen just now", AppsView.Line(a, T0));
    }

    [Fact]
    public void Store_OldFileWithoutServices_Loads()
    {
        var dir = Directory.CreateTempSubdirectory("hub-svc-").FullName;
        try
        {
            var f = Path.Combine(dir, "hub-state.json");
            var d = Data();
            d.Apps[0] = d.Apps[0] with { Services = null };
            HubStore.Save(f, d);
            var text = File.ReadAllText(f);
            Assert.DoesNotContain("bravo-imagegen", text);
            var back = HubStore.Load(f, new FakeClock(T0), _ => { });
            Assert.Empty(back.Apps[0].Services ?? Array.Empty<AppService>());
            HubStore.Save(f, Data());
            Assert.Equal("bravo-imagegen.service", HubStore.Load(f, new FakeClock(T0), _ => { }).Apps[0].Services!.Single().Unit);
        }
        finally { Directory.Delete(dir, true); }
    }
}
