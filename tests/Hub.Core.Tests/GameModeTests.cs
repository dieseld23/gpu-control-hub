using System.Net;
using System.Text.Json;
using Hub.Core;

namespace Hub.Core.Tests;

/// <summary>PC Game mode: the PC's graphics card is kept for games, while the other systems go on as usual.</summary>
public class GameModeTests
{
    private readonly FakeClock clock = new();
    private HubRules New(HubData? d = null) => new(clock, d ?? T.Seeded());

    [Fact]
    public void GameMode_On_StopsThePcHolders_AndKeepsAppsOffThePc()
    {
        var h = New();
        var pc = h.Ask(T.Ask("Alpha", Machine.Pc));
        var atlas = h.Ask(T.Ask("Bravo", M.Atlas));
        h.SetGameMode(true);
        var s = h.Snapshot();
        Assert.True(s.GameMode);
        var g = s.Grants.Single(x => x.Id == pc.Id);
        Assert.Equal(clock.Now.AddSeconds(HubRules.GraceSec), g.StopAt);
        Assert.Equal("PC Game mode", g.StopWhy);
        Assert.Null(s.Grants.Single(x => x.Id == atlas.Id).StopAt);   // the other systems go on
        var r = h.Ask(T.Ask("Alpha", Machine.Pc));
        Assert.False(r.Ok);
        Assert.Equal("Game mode", r.ReservedBy);
        Assert.Equal("PC Game mode is on - the PC's graphics card is kept for games", r.Why);
        Assert.True(h.Ask(T.Ask("Alpha", M.Bolt)).Ok);
        Assert.False(h.Reserve("Bravo", Machine.Pc, 60, byUser: false).Ok);
    }

    [Fact]
    public void GameMode_Off_LetsAppsAskForThePcAgain()
    {
        var h = New();
        h.SetGameMode(true);
        h.SetGameMode(false);
        Assert.False(h.Snapshot().GameMode);
        Assert.True(h.Ask(T.Ask("Alpha", Machine.Pc)).Ok);
    }

    [Fact]
    public void GameMode_IsSavedAndShownInState()
    {
        var dir = Directory.CreateTempSubdirectory("hub-game-");
        try
        {
            var path = Path.Combine(dir.FullName, "state.json");
            var h = New();
            h.SetGameMode(true);
            HubStore.Save(path, h.Snapshot());
            Assert.True(HubStore.Load(path, clock, _ => { }).GameMode);
            var json = JsonSerializer.Serialize(StateView.Build(h.Snapshot(), _ => null, new ApiToday("2026-12-13", 10m, 0m, 10m, false, null, Array.Empty<ApiCall>(), 0m, Array.Empty<ApiHold>()), clock.Now), HubJson.Options);
            Assert.True(JsonDocument.Parse(json).RootElement.GetProperty("gameMode").GetBoolean());
        }
        finally { dir.Delete(true); }
    }
}
