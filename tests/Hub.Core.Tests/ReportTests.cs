using Hub.Core;

namespace Hub.Core.Tests;

/// <summary>Apps may report progress, an expected finish and what they run next on the machine; the hub shows only what
/// they report (it never estimates).</summary>
public class ReportTests
{
    private readonly FakeClock clock = new();

    private static string Hm(DateTimeOffset t) => t.ToLocalTime().ToString("HH:mm");

    private static readonly IReadOnlyList<QueuedJob> TwoTimed = new[] { new QueuedJob("render", 1200), new QueuedJob("upscale", 600) };

    [Fact]
    public void Ask_WithReport_StoresIt()
    {
        var h = new HubRules(clock, T.Seeded());
        var r = h.Ask(T.Ask("Echo", M.Bolt) with { Report = new Report("frame 1/120", 1800, TwoTimed) });
        var g = h.Snapshot().Grants.Single(x => x.Id == r.Id);
        Assert.Equal("frame 1/120", g.Progress);
        Assert.Equal(clock.Now.AddSeconds(1800), g.DoneBy);
        Assert.Equal(TwoTimed, g.Next);
    }

    [Fact]
    public void Ask_WithoutReport_HasNone()
    {
        var h = new HubRules(clock, T.Seeded());
        var id = h.Ask(T.Ask("Echo", M.Bolt)).Id;
        var g = h.Snapshot().Grants.Single(x => x.Id == id);
        Assert.Equal((null, null, null), (g.Progress, g.DoneBy, (IReadOnlyList<QueuedJob>?)g.Next));
    }

    [Fact]
    public void CheckIn_OnlyProgress_KeepsTheRest()
    {
        var h = new HubRules(clock, T.Seeded());
        var id = h.Ask(T.Ask("Echo", M.Bolt) with { Report = new Report("frame 1/120", 1800, TwoTimed) }).Id!;
        var due = clock.Now.AddSeconds(1800);
        clock.Advance(TimeSpan.FromMinutes(5));
        Assert.True(h.CheckIn(id, null, new Report("frame 40/120", null, null)).Ok);
        var g = h.Snapshot().Grants.Single(x => x.Id == id);
        Assert.Equal(("frame 40/120", (DateTimeOffset?)due), (g.Progress, g.DoneBy));
        Assert.Equal(TwoTimed, g.Next);
    }

    [Fact]
    public void CheckIn_NewEta_IsFromNow()
    {
        var h = new HubRules(clock, T.Seeded());
        var id = h.Ask(T.Ask("Echo", M.Bolt) with { Report = new Report(null, 1800, null) }).Id!;
        clock.Advance(TimeSpan.FromMinutes(10));
        h.CheckIn(id, null, new Report(null, 600, null));
        Assert.Equal(clock.Now.AddSeconds(600), h.Snapshot().Grants.Single(x => x.Id == id).DoneBy);
    }

    [Fact]
    public void CheckIn_EmptyValues_Clear()
    {
        var h = new HubRules(clock, T.Seeded());
        var id = h.Ask(T.Ask("Echo", M.Bolt) with { Report = new Report("frame 1/120", 1800, TwoTimed) }).Id!;
        h.CheckIn(id, null, new Report("", 0, Array.Empty<QueuedJob>()));
        var g = h.Snapshot().Grants.Single(x => x.Id == id);
        Assert.Equal((null, null, null), (g.Progress, g.DoneBy, (IReadOnlyList<QueuedJob>?)g.Next));
    }

    [Fact]
    public void CheckIn_GroupId_ReportsOnEveryPart()
    {
        var h = new HubRules(clock, T.Seeded());
        var group = h.AskMany(new AskManyRequest("Echo", "split model", new[] { (M.Atlas, T.NoStop), (M.Bolt, T.NoStop) })).Id!;
        Assert.True(h.CheckIn(group, null, new Report("layer 10/40", 900, null)).Ok);
        Assert.All(h.Snapshot().Grants.Where(g => g.Group == group), g => Assert.Equal(("layer 10/40", (DateTimeOffset?)clock.Now.AddSeconds(900)), (g.Progress, g.DoneBy)));
    }

    [Fact]
    public void Busy_HolderReported_AnswerAndWhySayIt()
    {
        var h = new HubRules(clock, T.Seeded());
        h.Ask(T.Ask("Echo", M.Bolt) with { Report = new Report("frame 1/120", 1800, TwoTimed) });
        var r = h.Ask(T.Ask("Zulu", M.Bolt) with { OnlyIfFree = true });
        Assert.False(r.Ok);
        Assert.Equal((clock.Now.AddSeconds(1800), 2, 1800), (r.HolderDoneBy, r.HolderNext, r.HolderNextSec));
        Assert.Equal($"busy - Echo has it (done about {Hm(clock.Now.AddSeconds(1800))} as it says; then 2 more queued, about 30 min)", r.Why);
    }

    [Fact]
    public void Busy_ByRank_AlsoSaysIt()
    {
        var h = new HubRules(clock, T.Seeded());
        h.Ask(T.Ask("Alpha", M.Bolt) with { Report = new Report(null, 600, null) });
        var r = h.Ask(T.Ask("Delta", M.Bolt));
        Assert.Equal($"busy - Alpha has it (done about {Hm(clock.Now.AddSeconds(600))} as it says)", r.Why);
        Assert.Equal((null, (int?)null), (r.HolderNext, r.HolderNextSec));
    }

    [Fact]
    public void Busy_HolderReportedNothing_AnswerAsBefore()
    {
        var h = new HubRules(clock, T.Seeded());
        h.Ask(T.Ask("Echo", M.Bolt));
        var r = h.Ask(T.Ask("Zulu", M.Bolt) with { OnlyIfFree = true });
        Assert.Equal("busy - Echo has it", r.Why);
        Assert.Equal((null, null, null), (r.HolderDoneBy, r.HolderNext, r.HolderNextSec));
    }

    [Fact]
    public void Busy_QueuedWithoutTimes_CountOnly()
    {
        var h = new HubRules(clock, T.Seeded());
        h.Ask(T.Ask("Echo", M.Bolt) with { Report = new Report(null, null, new[] { new QueuedJob("render", 1200), new QueuedJob("upscale", null) }) });
        var r = h.Ask(T.Ask("Zulu", M.Bolt) with { OnlyIfFree = true });
        Assert.Equal((2, (int?)null), (r.HolderNext, r.HolderNextSec));
        Assert.Equal("busy - Echo has it (then 2 more queued)", r.Why);
    }

    [Fact]
    public void Busy_ReportedTimePassed_SaysWasDue_NoNewEstimate()
    {
        var h = new HubRules(clock, T.Seeded());
        h.Ask(T.Ask("Echo", M.Bolt) with { Report = new Report(null, 600, null) });
        var due = clock.Now.AddSeconds(600);
        clock.Advance(TimeSpan.FromMinutes(25));
        var r = h.Ask(T.Ask("Zulu", M.Bolt) with { OnlyIfFree = true });
        Assert.Equal($"busy - Echo has it (was due {Hm(due)})", r.Why);
    }

    [Fact]
    public void Report_SurvivesSaveAndLoad()
    {
        var h = new HubRules(clock, T.Seeded());
        var id = h.Ask(T.Ask("Echo", M.Bolt) with { Report = new Report("frame 1/120", 1800, TwoTimed) }).Id!;
        using var dir = new TempDir("hub-report-");
        var file = Path.Combine(dir.Path, "hub-state.json");
        HubStore.Save(file, h.Snapshot());
        var g = HubStore.Load(file, clock, _ => { }).Grants.Single(x => x.Id == id);
        Assert.Equal(("frame 1/120", (DateTimeOffset?)clock.Now.AddSeconds(1800)), (g.Progress, g.DoneBy));
        Assert.Equal(TwoTimed, g.Next);
    }

    [Fact]
    public void OldStateFile_LoadsWithoutReports()
    {
        using var dir = new TempDir("hub-report-");
        var file = Path.Combine(dir.Path, "hub-state.json");
        var h = new HubRules(clock, T.Seeded());
        var id = h.Ask(T.Ask("Echo", M.Bolt)).Id!;
        HubStore.Save(file, h.Snapshot());
        // a file written before reports existed has no progress/doneBy/next keys at all
        var text = System.Text.RegularExpressions.Regex.Replace(File.ReadAllText(file), ",\\s*\"(progress|doneBy|next)\":\\s*null", "");
        File.WriteAllText(file, text);
        var g = HubStore.Load(file, clock, _ => { }).Grants.Single(x => x.Id == id);
        Assert.Equal((null, null, null), (g.Progress, g.DoneBy, (IReadOnlyList<QueuedJob>?)g.Next));
    }

    [Theory]
    [InlineData(30, "about 1 min")]
    [InlineData(600, "about 10 min")]
    [InlineData(5340, "about 89 min")]
    [InlineData(7200, "about 2 h")]
    [InlineData(9000, "about 2 h 30 min")]
    public void Span_Words(int sec, string words) => Assert.Equal(words, ReportText.Span(sec));

    [Fact]
    public void CardTail_SaysWhatWasReported()
    {
        var h = new HubRules(clock, T.Seeded());
        var id = h.Ask(T.Ask("Echo", M.Bolt) with { Report = new Report("frame 40/120", 1800, TwoTimed) }).Id!;
        var g = h.Snapshot().Grants.Single(x => x.Id == id);
        Assert.Equal($" - frame 40/120 - done about {Hm(clock.Now.AddSeconds(1800))} - then 2 queued (about 30 min)", ReportText.CardTail(g, clock.Now));
        clock.Advance(TimeSpan.FromHours(1));
        Assert.Equal($" - frame 40/120 - was due {Hm(g.DoneBy!.Value)} - then 2 queued (about 30 min)", ReportText.CardTail(g, clock.Now));
    }

    [Fact]
    public void CardTail_NothingReported_Empty()
    {
        var h = new HubRules(clock, T.Seeded());
        var id = h.Ask(T.Ask("Echo", M.Bolt)).Id;
        var g = h.Snapshot().Grants.Single(x => x.Id == id);
        Assert.Equal("", ReportText.CardTail(g, clock.Now));
    }
}
