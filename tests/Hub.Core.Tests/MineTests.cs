using System.Text.Json;
using System.Text.Json.Nodes;
using Hub.Core;

namespace Hub.Core.Tests;

/// <summary>
/// A program the user started themselves (an editor opened from its launcher, a game) shows as "Not asked" on This PC.
/// "That's me" on a Not asked line marks that program (pid and name) as the user's: it shows as "You", not "Not
/// asked", until it closes.
/// Shown only: the hub doesn't hold the machine for it (PC Game mode does that).
/// </summary>
public sealed class MineTests : IDisposable
{
    private readonly FakeClock clock = new(new DateTimeOffset(new DateTime(2026, 12, 14, 16, 0, 0, DateTimeKind.Local)));
    private readonly List<string> notes = new();
    private readonly string dir = Directory.CreateTempSubdirectory("hub-mine-").FullName;
    private static readonly string[] None = Array.Empty<string>();
    private static readonly Grant[] NoTurns = Array.Empty<Grant>();
    public void Dispose() => Directory.Delete(dir, true);

    private HubRules New(HubData? d = null)
    {
        var h = new HubRules(clock, d ?? T.Seeded());
        h.Note += notes.Add;
        return h;
    }
    private Reading Look(params GpuProc[] p) => new(clock.Now, true, null, null, null, null, null, null, null, null, null, p);
    private static GpuProc Prog(int pid, string name) => new(pid, name, 2.4);
    private static List<MineProc> MineOn(HubRules h, Machine m) => h.Snapshot().Mine.TryGetValue(m, out var l) ? l : new();

    [Fact]
    public void Marked_LeavesNotAsked_AndIsListedAsYours()
    {
        var h = New();
        h.MarkMine(Machine.Pc, 14868, "SceneEditor.exe");
        var r = Look(Prog(14868, "SceneEditor.exe"), Prog(77, "python.exe"));
        var mine = MineOn(h, Machine.Pc);
        Assert.Equal(new[] { 77 }, NotAsked.Of(r, NoTurns, None, null, mine).Select(p => p.Pid));
        Assert.Equal(new[] { 14868 }, NotAsked.Yours(r, NoTurns, mine).Select(p => p.Pid));
        Assert.Equal("you marked SceneEditor.exe on This PC as yours", notes.Last());
    }

    [Fact]
    public void Marked_IsThatProgramOnly_NotAnotherWithItsPid()
    {
        var h = New();
        h.MarkMine(Machine.Pc, 500, "SceneEditor.exe");
        var r = Look(Prog(500, "python.exe"));
        var mine = MineOn(h, Machine.Pc);
        Assert.Single(NotAsked.Of(r, NoTurns, None, null, mine));
        Assert.Empty(NotAsked.Yours(r, NoTurns, mine));
    }

    [Fact]
    public void Marked_BeatsAnAppsClaimToIt()
    {
        var h = New();
        h.MarkMine(M.Atlas, 2404, "python");
        var r = Look(Prog(2404, "python"));
        Assert.Empty(NotAsked.Theirs(r, NoTurns, None, _ => "Echo", MineOn(h, M.Atlas)));
        Assert.Single(NotAsked.Yours(r, NoTurns, MineOn(h, M.Atlas)));
    }

    [Fact]
    public void MarkedTwice_KeptOnce()
    {
        var h = New();
        h.MarkMine(Machine.Pc, 500, "SceneEditor.exe");
        h.MarkMine(Machine.Pc, 500, "SceneEditor.exe");
        Assert.Single(MineOn(h, Machine.Pc));
    }

    [Fact]
    public void ClosedProgram_IsForgotten()
    {
        var h = New();
        h.MarkMine(Machine.Pc, 500, "SceneEditor.exe");
        h.ForgetGoneMine(Machine.Pc, Look(Prog(77, "python.exe")));
        Assert.Empty(MineOn(h, Machine.Pc));
        Assert.Equal("your SceneEditor.exe on This PC closed", notes.Last());
    }

    [Fact]
    public void StillRunning_IsKept_WithoutALogLine()
    {
        var h = New();
        h.MarkMine(Machine.Pc, 500, "SceneEditor.exe");
        var before = notes.Count;
        h.ForgetGoneMine(Machine.Pc, Look(Prog(500, "SceneEditor.exe")));
        Assert.Single(MineOn(h, Machine.Pc));
        Assert.Equal(before, notes.Count);
    }

    [Fact]
    public void AnOfflineOrMissingLook_ForgetsNothing()
    {
        var h = New();
        h.MarkMine(M.Atlas, 500, "python");
        h.ForgetGoneMine(M.Atlas, Reading.Failed(clock.Now, "Atlas is offline"));
        h.ForgetGoneMine(M.Atlas, null);
        Assert.Single(MineOn(h, M.Atlas));
    }

    [Fact]
    public void Unmarked_IsBackUnderNotAsked()
    {
        var h = New();
        h.MarkMine(Machine.Pc, 500, "SceneEditor.exe");
        h.UnmarkMine(Machine.Pc, 500);
        Assert.Empty(MineOn(h, Machine.Pc));
        Assert.Single(NotAsked.Of(Look(Prog(500, "SceneEditor.exe")), NoTurns, None, null, MineOn(h, Machine.Pc)));
        Assert.Equal("SceneEditor.exe on This PC is no longer marked as yours", notes.Last());
    }

    [Fact]
    public void Store_KeepsMine_AndLoadsAFileFromBefore()
    {
        var path = Path.Combine(dir, "hub-state.json");
        var h = New();
        h.MarkMine(Machine.Pc, 500, "SceneEditor.exe");
        HubStore.Save(path, h.Snapshot());
        var back = HubStore.Load(path, clock, _ => { });
        Assert.Equal(new MineProc(500, "SceneEditor.exe"), Assert.Single(back.Mine[Machine.Pc]));

        var old = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        old.Remove("mine");
        File.WriteAllText(path, old.ToJsonString());
        Assert.Empty(HubStore.Load(path, clock, _ => { }).Mine);
    }

    [Fact]
    public void Copy_DoesNotShareTheList()
    {
        var h = New();
        h.MarkMine(Machine.Pc, 500, "SceneEditor.exe");
        var snap = h.Snapshot();
        h.UnmarkMine(Machine.Pc, 500);
        Assert.Single(snap.Mine[Machine.Pc]);
    }

    [Fact]
    public void State_ListsYours()
    {
        var h = New();
        h.MarkMine(Machine.Pc, 500, "SceneEditor.exe");
        var r = Look(Prog(500, "SceneEditor.exe"));
        var json = JsonNode.Parse(JsonSerializer.Serialize(StateView.Build(h.Snapshot(), m => m == Machine.Pc ? r : null,
            new ApiToday("2026-12-14", 10m, 0m, 10m, false, null, Array.Empty<ApiCall>(), 0m, Array.Empty<ApiHold>()), clock.Now), HubJson.Options))!;
        var pc = json["machines"]!["pc"]!;
        Assert.Equal("SceneEditor.exe", pc["yours"]![0]!["name"]!.GetValue<string>());
        Assert.Empty(pc["notAsked"]!.AsArray());
    }
}
