using System.Text.Json;
using Hub.Core;

namespace Hub.Core.Tests;

/// <summary>"Processor busy: java (85%)" on this PC's card: programs that use no graphics card need no turn and are never
/// "not asked", but the user sees what keeps the processor busy.</summary>
public sealed class BusyCpuTests
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
    private static DateTimeOffset At(double sec) => T0.AddSeconds(sec);
    private static CpuProc P(int pid, string name, double usedSec, double startedAt = -100) => new(pid, name, At(startedAt), TimeSpan.FromSeconds(usedSec));
    private static string Say(IEnumerable<CpuUser> l) => string.Join(", ", l.Select(u => $"{u.Name} {u.Pct}"));

    [Fact]
    public void A_program_that_keeps_the_processor_busy_is_named_with_its_share()
    {
        var b = new BusyCpu(10);
        Assert.Empty(b.See(At(0), null, new[] { P(1, "tool.exe", 1000), P(2, "small.exe", 5) }));
        // 60 s on 10 threads = 600 s of processor time
        Assert.Equal("tool 85", Say(b.See(At(60), 96, new[] { P(1, "tool.exe", 1510), P(2, "small.exe", 11) })));
    }

    [Fact]
    public void Copies_of_a_program_count_together_the_biggest_first_and_at_most_three()
    {
        var b = new BusyCpu(10);
        b.See(At(0), null, Array.Empty<CpuProc>());
        var l = b.See(At(60), 100, new[] { P(1, "a.exe", 60, 1), P(2, "b.exe", 90, 1), P(3, "B.EXE", 90, 1), P(4, "c.exe", 120, 1), P(5, "d.exe", 66, 1) });
        Assert.Equal("b 30, c 20, d 11", Say(l));
    }

    [Fact]
    public void A_short_peak_names_nobody_and_the_average_counts()
    {
        var b = new BusyCpu(10);
        b.See(At(0), null, new[] { P(1, "tool.exe", 0) });
        Assert.Empty(b.See(At(5), 100, new[] { P(1, "tool.exe", 50) }));   // 5 s only: not yet
        for (var s = 10; s < 30; s += 5) Assert.Empty(b.See(At(s), 20, new[] { P(1, "tool.exe", 50) }));
        Assert.Empty(b.See(At(30), 20, new[] { P(1, "tool.exe", 50) }));
    }

    [Fact]
    public void The_answer_stays_between_measurements_and_goes_when_the_processor_is_calm()
    {
        var b = new BusyCpu(10);
        b.See(At(0), null, new[] { P(1, "tool.exe", 0) });
        Assert.Equal("tool 90", Say(b.See(At(30), 95, new[] { P(1, "tool.exe", 270) })));
        Assert.Equal("tool 90", Say(b.See(At(35), 10, new[] { P(1, "tool.exe", 271) })));
        Assert.Empty(b.See(At(60), 10, new[] { P(1, "tool.exe", 275) }));
    }

    [Fact]
    public void A_pid_used_again_by_another_program_starts_from_zero()
    {
        var b = new BusyCpu(10);
        b.See(At(0), null, new[] { P(1, "old.exe", 5000) });
        Assert.Equal("new 50", Say(b.See(At(60), 90, new[] { P(1, "new.exe", 300, 10) })));
    }

    [Fact]
    public void Busy_with_nothing_that_stands_out_says_so()
    {
        var b = new BusyCpu(10);
        b.See(At(0), null, Array.Empty<CpuProc>());
        Assert.Equal(BusyCpu.ManySmall + " 0", Say(b.See(At(60), 100, new[] { P(1, "cc.exe", 6, 58) })));
    }

    [Fact]
    public void A_program_that_ended_meanwhile_counts_up_to_the_last_look_that_saw_it()
    {
        var b = new BusyCpu(10);
        b.See(At(0), null, new[] { P(1, "tool.exe", 0) });
        b.See(At(20), 100, new[] { P(1, "tool.exe", 200) });
        Assert.Equal("tool 50, other 15", Say(b.See(At(40), 100, new[] { P(2, "other.exe", 60, 25) })));
    }

    [Fact]
    public void Programs_that_explain_less_than_half_of_the_use_are_not_the_whole_story()
    {
        var b = new BusyCpu(10);
        b.See(At(0), null, Array.Empty<CpuProc>());
        Assert.Equal("tool 17, " + BusyCpu.ManySmall + " 0", Say(b.See(At(60), 100, new[] { P(1, "tool.exe", 102, 1) })));
    }

    [Fact]
    public async Task A_busy_processor_is_looked_at_often_even_on_a_free_PC()
    {
        var load = 95.0;
        var s = new Sampler(Machine.Pc, new FakeRunner(), new FakeClock(), () => false, pcCpu: () => new CpuNow(load, null, null));
        Assert.Equal(Sampler.FreeEvery, s.NextDelay);
        await s.LookOnce();
        Assert.Equal(Sampler.InUseEvery, s.NextDelay);
        load = 20;
        await s.LookOnce();
        Assert.Equal(Sampler.FreeEvery, s.NextDelay);
    }

    [Fact]
    public void After_a_long_gap_or_a_look_without_numbers_it_measures_anew()
    {
        var b = new BusyCpu(10);
        b.See(At(0), null, new[] { P(1, "tool.exe", 0) });
        Assert.NotEmpty(b.See(At(60), 100, new[] { P(1, "tool.exe", 600) }));
        Assert.Empty(b.See(At(4000), 100, new[] { P(1, "tool.exe", 40000) }));   // the PC slept
        Assert.NotEmpty(b.See(At(4060), 100, new[] { P(1, "tool.exe", 40600) }));
        Assert.Empty(b.See(At(4120), null, null));
        Assert.Empty(b.See(At(4180), 100, new[] { P(1, "tool.exe", 41800) }));
        Assert.NotEmpty(b.See(At(4240), 100, new[] { P(1, "tool.exe", 42400) }));
    }

    [Fact]
    public void The_card_line_names_them_and_is_absent_when_calm()
    {
        var r = Reading.Failed(T0, "x");
        Assert.Null(CardText.BusyLine(null));
        Assert.Null(CardText.BusyLine(r));
        Assert.Equal("Processor busy: tool (85%), other (11%)", CardText.BusyLine(r with { CpuBusy = new[] { new CpuUser("tool", 85), new CpuUser("other", 11) } }));
        Assert.Equal("Processor busy: many short-lived programs", CardText.BusyLine(r with { CpuBusy = new[] { new CpuUser(BusyCpu.ManySmall, 0) } }));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]   // no NVIDIA card: the processor numbers still come
    public async Task The_look_at_this_PC_carries_them_and_state_shows_them(int nvidiaExit)
    {
        var clock = new FakeClock { Now = T0 };
        var run = new FakeRunner { Answer = (_, args) => new RunResult(nvidiaExit, nvidiaExit == 0 && !args.Contains("-q") ? "20, 40, 1000, 16000, 3, 300" : "", "", false) };
        var used = 0.0;
        var s = new Sampler(Machine.Pc, run, clock, () => false, pcCpu: () => new CpuNow(100, 90, null) { Programs = new[] { P(1, "tool.exe", used) } }, pcThreads: 10);
        await s.LookOnce();
        Assert.Empty(s.Latest!.CpuBusy);
        clock.Now = At(60);
        used = 540;
        await s.LookOnce();
        Assert.Equal("tool 90", Say(s.Latest!.CpuBusy));
        var state = JsonSerializer.Serialize(StateView.Build(new HubData(), _ => s.Latest, new ApiToday("2026-01-01", 10m, 0m, 10m, false, null, Array.Empty<ApiCall>(), 0m, Array.Empty<ApiHold>()), T0), new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var pc = JsonDocument.Parse(state).RootElement.GetProperty("machines").GetProperty("pc");
        Assert.Equal("""[{"name":"tool","pct":90}]""", pc.GetProperty("reading").GetProperty("cpuBusy").GetRawText());
        Assert.Equal(0, pc.GetProperty("notAsked").GetArrayLength());
    }
}
