using Hub.Core;

namespace Hub.Core.Tests;

public class ReserveStopTests
{
    // Local 08:00, so "until HH:mm" reads in local time.
    private readonly FakeClock clock = new(new DateTimeOffset(new DateTime(2026, 12, 13, 8, 0, 0, DateTimeKind.Local)));
    private readonly List<string> notes = new();
    private HubRules New()
    {
        var h = new HubRules(clock, T.Seeded());
        h.Note += notes.Add;
        return h;
    }
    private void Sec(double s) => clock.Advance(TimeSpan.FromSeconds(s));

    [Fact]
    public void Reserve_BlocksHigherRank()
    {
        var h = New();
        var r = h.Reserve("Bravo", M.Atlas, 480, byUser: false);
        Assert.True(r.Ok);
        var a = h.Ask(T.Ask("Alpha", M.Atlas));
        Assert.False(a.Ok);
        Assert.Equal("Bravo", a.ReservedBy);
        Assert.Equal(clock.Now.AddMinutes(480), a.Until);
        Assert.Equal("reserved by Bravo until 16:00", a.Why);
    }

    [Fact]
    public void Reserve_OwnerAskGranted()
    {
        var h = New();
        h.Reserve("Bravo", M.Atlas, 60, false);
        Assert.True(h.Ask(T.Ask("Bravo", M.Atlas)).Ok);
    }

    [Fact]
    public void Reserve_HeldByOther_Refused()
    {
        var h = New();
        h.Ask(T.Ask("Alpha", M.Atlas));
        var r = h.Reserve("Bravo", M.Atlas, 60, false);
        Assert.False(r.Ok);
        Assert.Equal("busy - Alpha has it", r.Why);
    }

    [Fact]
    public void Reserve_ReservedByOther_Refused()
    {
        var h = New();
        h.Reserve("Bravo", M.Atlas, 60, false);
        var r = h.Reserve("Charlie", M.Atlas, 60, false);
        Assert.False(r.Ok);
        Assert.Equal("reserved by Bravo until 09:00", r.Why);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(481)]
    public void Reserve_MinutesOutOfRange_Refused(int minutes)
    {
        Assert.False(New().Reserve("Bravo", M.Atlas, minutes, false).Ok);
    }

    [Fact]
    public void UserReserve_ReplacesAndStopsNobody()
    {
        var h = New();
        h.Ask(T.Ask("Delta", M.Bolt));
        h.Reserve("Delta", M.Bolt, 60, false);
        Assert.True(h.Reserve("Alpha", M.Bolt, 15, byUser: true).Ok);
        var s = h.Snapshot();
        var res = Assert.Single(s.Reservations);
        Assert.Equal("Alpha", res.App);
        Assert.True(res.ByUser);
        Assert.Null(s.Grants.Single().StopAt);
    }

    [Fact]
    public void CancelReserve_OnlyOwnerOrUser()
    {
        var h = New();
        h.Reserve("Bravo", M.Atlas, 60, false);
        Assert.False(h.CancelReserve(M.Atlas, "Alpha"));
        Assert.True(h.CancelReserve(M.Atlas, "bravo"));
        h.Reserve("Bravo", M.Atlas, 60, false);
        Assert.True(h.CancelReserve(M.Atlas, null));
        Assert.Empty(h.Snapshot().Reservations);
    }

    [Fact]
    public void Reservation_Lapses()
    {
        var h = New();
        h.Reserve("Bravo", M.Atlas, 1, false);
        Sec(61);
        h.Tick();
        Assert.Empty(h.Snapshot().Reservations);
    }

    [Fact]
    public void UserStop_StopsAfter20s()
    {
        var h = New();
        var a = h.Ask(T.Ask("Delta", Machine.Pc));
        h.UserStop(Machine.Pc);
        Assert.Equal("stopped by you", h.Snapshot().Grants.Single().StopWhy);
        Sec(19);
        Assert.Empty(h.Tick());
        Sec(1);
        var o = Assert.Single(h.Tick());
        Assert.Equal(a.Id, o.GrantId);
        Assert.Equal("stopped by you", o.Why);
        Assert.Empty(h.Tick());   // ordered once
    }

    [Fact]
    public void Tick_RunsStopAfterGraceEvenWithoutCheckIn()
    {
        var h = New();
        h.Ask(T.Ask("Delta", Machine.Pc));
        h.Ask(T.Ask("Alpha", Machine.Pc));
        Sec(20);
        var o = Assert.Single(h.Tick());
        Assert.Equal("Delta", o.App);
        Assert.Equal("Alpha took over", o.Why);
    }

    [Fact]
    public void Tick_ExpiresSilentGrantWithoutOrder()
    {
        var h = New();
        h.Ask(T.Ask("Delta", Machine.Pc));
        Sec(89);
        Assert.Empty(h.Tick());
        Assert.Single(h.Snapshot().Grants);
        Sec(2);
        Assert.Empty(h.Tick());
        Assert.Empty(h.Snapshot().Grants);
        Assert.Contains("Delta (work) left This PC without saying done", notes);
    }

    [Fact]
    public void Tick_AfterTheHubSlept_EveryAppGetsAFresh90s()
    {
        // the PC slept an hour: the apps couldn't check in either, so their turns aren't over
        var h = New();
        h.Ask(T.Ask("Delta", Machine.Pc));
        Sec(1);
        h.Tick();
        Sec(3600);
        Assert.Empty(h.Tick());
        Assert.Single(h.Snapshot().Grants);
        Assert.Contains(notes, n => n.Contains("60 min"));
        for (var i = 0; i < 89; i++) { Sec(1); h.Tick(); }   // the hub ticks every second
        Assert.Single(h.Snapshot().Grants);
        Sec(1); h.Tick();
        Sec(1); h.Tick();
        Assert.Empty(h.Snapshot().Grants);
    }

    [Fact]
    public void Tick_StoppingGrantDoesNotExpire()
    {
        var h = New();
        h.Ask(T.Ask("Delta", Machine.Pc));
        Sec(80);
        h.UserStop(Machine.Pc);
        Sec(11);   // 91 s without a check-in, 11 s into the grace
        Assert.Empty(h.Tick());
        Assert.Single(h.Snapshot().Grants);
        Sec(9);
        Assert.Single(h.Tick());
    }

    [Fact]
    public void FailedStop_OtherAppsAreToldBusy_UntilItStops()
    {
        // the programs may still hold the graphics card: don't hand the machine on (it used to be granted at once)
        var h = New();
        h.Ask(T.Ask("Delta", M.Bolt, stop: new StopRecipe(new[] { 700 }, Array.Empty<string>())));
        h.UserStop(M.Bolt);
        Sec(20);
        var o = h.Tick().Single();
        h.StopResult(o.GrantId, false, "ssh: timed out");
        var r = h.Ask(T.Ask("Bravo", M.Bolt));
        Assert.False(r.Ok);
        Assert.Equal("Delta", r.Busy);
        Assert.Contains("didn't stop", r.Why);
        Assert.Contains("ssh: timed out", r.Why);
        h.StopResult(o.GrantId, true, null);
        Assert.True(h.Ask(T.Ask("Bravo", M.Bolt)).Ok);
    }

    [Fact]
    public void FailedStop_TriedAgainEveryMinute_LoggedOnlyWhenTheReasonChanges()
    {
        var h = New();
        h.Ask(T.Ask("Delta", M.Bolt, stop: new StopRecipe(new[] { 700 }, Array.Empty<string>())));
        h.UserStop(M.Bolt);
        Sec(20);
        var o = h.Tick().Single();
        h.StopResult(o.GrantId, false, "ssh: timed out");
        var said = notes.Count;
        for (var i = 0; i < 59; i++) { Sec(1); Assert.Empty(h.Tick()); }
        Sec(1);
        var again = Assert.Single(h.Tick());
        Assert.Equal(o.GrantId, again.GrantId);
        h.StopResult(again.GrantId, false, "ssh: timed out");
        Assert.Equal(said, notes.Count);   // the same reason: not said again
        Assert.Contains("ssh: timed out", h.Snapshot().Grants.Single().StopFailed);
        for (var i = 0; i < 60; i++) { Sec(1); h.Tick(); }
        h.StopResult(again.GrantId, true, null);
        Assert.Empty(h.Snapshot().Grants);
        Assert.StartsWith("stopped Delta", notes.Last());
    }

    [Fact]
    public void StopResult_Ok_RemovesGrant()
    {
        var h = New();
        h.Ask(T.Ask("Delta", Machine.Pc));
        h.UserStop(Machine.Pc);
        Sec(20);
        var o = h.Tick().Single();
        h.StopResult(o.GrantId, true, null);
        Assert.Empty(h.Snapshot().Grants);
    }

    [Fact]
    public void StopResult_LogLines_NameWhatTheRecipeStops()
    {
        // "stopped Delta" alone doesn't say which programs the hub ended: the log line names them
        var h = New();
        h.Ask(T.Ask("Delta", M.Bolt, stop: new StopRecipe(new[] { 41872, 41873 }, new[] { "imagegen.service" })));
        h.UserStop(M.Bolt);
        Sec(20);
        var o = h.Tick().Single();
        h.StopResult(o.GrantId, false, "ssh: timed out");
        Assert.EndsWith(" (pids 41872, 41873; unit imagegen.service): ssh: timed out - tried again every minute", notes.Last());
        h.StopResult(o.GrantId, true, null);
        Assert.EndsWith(" - pids 41872, 41873; unit imagegen.service", notes.Last());
        h.Ask(T.Ask("Delta", Machine.Pc, stop: new StopRecipe(new[] { 512 }, Array.Empty<string>())));
        h.UserStop(Machine.Pc);
        Sec(20);
        h.StopResult(h.Tick().Single().GrantId, true, null);
        Assert.EndsWith(" on This PC - pid 512", notes.Last());
    }

    [Fact]
    public void StopFailed_KeepsGrantAndRetries()
    {
        var h = New();
        h.Ask(T.Ask("Delta", M.Bolt));
        h.UserStop(M.Bolt);
        Sec(20);
        var o = h.Tick().Single();
        h.StopResult(o.GrantId, false, "ssh: connect to host bolt: timed out");
        var g = h.Snapshot().Grants.Single();
        Assert.Equal("ssh: connect to host bolt: timed out", g.StopFailed);
        Sec(5);
        Assert.Empty(h.Tick());
        h.UserStop(M.Bolt);   // the user presses Stop again
        Assert.Null(h.Snapshot().Grants.Single().StopFailed);
        Assert.Single(h.Tick());     // retried at once
    }

    [Fact]
    public void Done_DuringGrace_NoOrder()
    {
        var h = New();
        var a = h.Ask(T.Ask("Delta", Machine.Pc));
        h.UserStop(Machine.Pc);
        Sec(5);
        h.Done(a.Id!);
        Sec(20);
        Assert.Empty(h.Tick());
    }

    [Fact]
    public void Ask_WhileStopping_WaitsForStop()
    {
        var h = New();
        h.Ask(T.Ask("Delta", Machine.Pc));
        h.UserStop(Machine.Pc);
        Sec(5);
        var a = h.Ask(T.Ask("Charlie", Machine.Pc));
        Assert.True(a.Ok);
        Assert.Equal(18, a.WaitSec);
    }

    [Fact]
    public void UserSwitch_StopsHolderAndReserves10Min()
    {
        var h = New();
        h.Ask(T.Ask("Delta", Machine.Pc));
        h.UserSwitch(Machine.Pc, "Bravo");
        var s = h.Snapshot();
        Assert.Equal(clock.Now.AddSeconds(20), s.Grants.Single().StopAt);
        var res = Assert.Single(s.Reservations);
        Assert.Equal(("Bravo", clock.Now.AddMinutes(10), true), (res.App, res.Until, res.ByUser));
        Assert.False(h.Ask(T.Ask("Alpha", Machine.Pc)).Ok);
        var c = h.Ask(T.Ask("Bravo", Machine.Pc));
        Assert.True(c.Ok);
        Assert.Equal(23, c.WaitSec);
    }

    [Fact]
    public void Switch_ReservationUnused_Lapses()
    {
        var h = New();
        h.UserSwitch(M.Atlas, "Bravo");
        Sec(10 * 60);
        h.Tick();
        Assert.Empty(h.Snapshot().Reservations);
        Assert.True(h.Ask(T.Ask("Alpha", M.Atlas)).Ok);
    }
}
