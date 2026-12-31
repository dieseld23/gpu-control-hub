using System.Text.Json;
using System.Text.Json.Nodes;
using Hub.Core;

namespace Hub.Core.Tests;

/// <summary>
/// An app's service can start at boot and sit idle while the app itself isn't open, yet the card names the app. An app's
/// program that no turn of that app on the machine has used for 5 minutes shows "left running, no [app] turn here since
/// HH:mm" on the card (and leftSince in /state). The 5 minutes keep an app's short turns (30 s apart) from flashing it.
/// </summary>
public class LeftRunningTests
{
    private static readonly DateTimeOffset T0 = new(new DateTime(2026, 12, 14, 14, 49, 0, DateTimeKind.Local));
    private static readonly Grant[] NoTurns = Array.Empty<Grant>();
    private static readonly GpuProc P = new(2404, "python", 0.2);
    private readonly LeftRunning left = new();

    private static Grant Turn(string app, DateTimeOffset? stopAt = null) =>
        new("g-" + app, app, "x", M.Atlas, new StopRecipe(new[] { 999 }, Array.Empty<string>()), T0, T0, stopAt, null, false, null);
    private void See(double min, IEnumerable<Grant> turns, params GpuProc[] theirs) =>
        left.See(M.Atlas, theirs.Select(p => (p, "Echo")).ToList(), turns, T0.AddMinutes(min));
    private DateTimeOffset? Since(double min) => left.Since(M.Atlas, P, T0.AddMinutes(min));

    [Fact]
    public void NoTurnOfItsApp_LeftRunningAfter5Minutes()
    {
        See(0, NoTurns, P);
        See(4, NoTurns, P);
        Assert.Null(Since(4));
        See(5, NoTurns, P);
        Assert.Equal(T0, Since(5));
    }

    [Fact]
    public void WhileItsAppHasATurnHere_NotLeftRunning_AndTheTimeStartsWhenItEnds()
    {
        See(0, new[] { Turn("Echo") }, P);
        See(10, new[] { Turn("Echo") }, P);
        Assert.Null(Since(10));
        See(11, NoTurns, P);
        Assert.Null(Since(15));
        See(16, NoTurns, P);
        Assert.Equal(T0.AddMinutes(11), Since(16));
    }

    [Fact]
    public void AnotherAppsTurn_DoesNotCount()
    {
        See(0, new[] { Turn("Zulu") }, P);
        See(5, new[] { Turn("Zulu") }, P);
        Assert.Equal(T0, Since(5));
    }

    [Fact]
    public void ItsAppsTurnBeingStopped_DoesNotCount()
    {
        See(0, new[] { Turn("Echo", stopAt: T0) }, P);
        See(5, new[] { Turn("Echo", stopAt: T0) }, P);
        Assert.Equal(T0, Since(5));
    }

    [Fact]
    public void GoneAndBack_StartsOver()
    {
        See(0, NoTurns, P);
        See(1, NoTurns);
        See(2, NoTurns, P);
        Assert.Null(Since(6));
        See(7, NoTurns, P);
        Assert.Equal(T0.AddMinutes(2), Since(7));
    }

    [Fact]
    public void AnotherProgramWithItsPid_IsNotIt()
    {
        See(0, NoTurns, P);
        See(5, NoTurns, P);
        Assert.Null(left.Since(M.Atlas, P with { Name = "SceneEditor" }, T0.AddMinutes(5)));
    }

    [Fact]
    public void CardText_ForAnAppsProgram()
    {
        Assert.Equal("Echo: python (0.2 GB)", CardText.Theirs("Echo", P, null));
        Assert.Equal($"Echo: python (0.2 GB) - left running, no Echo turn here since {T0:HH:mm}", CardText.Theirs("Echo", P, T0));
        Assert.Equal("Echo: python", CardText.Theirs("Echo", P with { MemGb = null }, null));
    }

    [Fact]
    public void State_ShowsLeftSince()
    {
        var d = T.Seeded();
        var r = new Reading(T0, true, null, null, null, null, null, null, null, null, null, new[] { P });
        var json = JsonNode.Parse(JsonSerializer.Serialize(StateView.Build(d, m => m == M.Atlas ? r : null,
            new ApiToday("2026-12-14", 10m, 0m, 10m, false, null, Array.Empty<ApiCall>(), 0m, Array.Empty<ApiHold>()), T0,
            owners: _ => _ => "Echo", leftSince: _ => _ => T0), HubJson.Options))!;
        var t = json["machines"]!["atlas"]!["theirs"]![0]!;
        Assert.Equal("Echo", t["app"]!.GetValue<string>());
        Assert.Equal(T0, t["leftSince"]!.GetValue<DateTimeOffset>());
    }
}
