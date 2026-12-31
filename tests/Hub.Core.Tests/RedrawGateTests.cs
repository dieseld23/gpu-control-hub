using Hub.Core;

namespace Hub.Core.Tests;

/// <summary>"Ignored programs" must show "None", not a blank, when the list starts empty - a "nothing changed" check
/// that starts at the empty list's own key would make the first refresh draw nothing.</summary>
public class RedrawGateTests
{
    [Fact]
    public void FirstRefresh_Draws_EvenForAnEmptyList()
    {
        var g = new RedrawGate();
        Assert.True(g.Changed(""));
    }

    [Fact]
    public void SameKey_SkipsTheRedraw_NewKey_Draws()
    {
        var g = new RedrawGate();
        g.Changed("a|b");
        Assert.False(g.Changed("a|b"));
        Assert.True(g.Changed("a"));
        Assert.True(g.Changed(""));
        Assert.False(g.Changed(""));
    }

    // ---- the same check for any value: a bar's fill, a colour, the reading a card's bars were drawn from ----

    [Fact]
    public void Value_FirstOneDraws_EvenWhenItIsZero_SameOneSkips()
    {
        var g = new RedrawGate<double>();
        Assert.True(g.Changed(0));      // never drawn yet
        Assert.False(g.Changed(0));
        Assert.True(g.Changed(0.25));
        Assert.False(g.Changed(0.25));
        Assert.True(g.Changed(0));
    }

    [Fact]
    public void Value_Null_IsAValueToo()
    {
        var g = new RedrawGate<string?>();
        Assert.True(g.Changed(null));
        Assert.False(g.Changed(null));
        Assert.True(g.Changed("free"));
    }

    [Fact]
    public void Bars_DrawnAgain_OnlyForANewReading_OrAnotherUnit()
    {
        // what a Visual card's bars are drawn from: the reading (the same object every second until the next look) and
        // how temperatures are written
        var first = Reading.Failed(DateTimeOffset.UnixEpoch, "x") with { Reachable = true, CpuLoadPct = 12 };
        var next = first with { At = DateTimeOffset.UnixEpoch.AddSeconds(5) };
        var g = new RedrawGate<(Reading?, TempUnit)>();
        Assert.True(g.Changed((first, TempUnit.C)));
        Assert.False(g.Changed((first, TempUnit.C)));    // the next second: nothing new, nothing drawn
        Assert.False(g.Changed((first, TempUnit.C)));
        Assert.True(g.Changed((first, TempUnit.F)));     // Settings: Fahrenheit
        Assert.True(g.Changed((next, TempUnit.F)));      // the next look
        Assert.False(g.Changed((next, TempUnit.F)));
    }

    [Fact]
    public void Forget_DrawsTheSameValueAgain()
    {
        var g = new RedrawGate<int>();
        g.Changed(3);
        g.Forget();
        Assert.True(g.Changed(3));
    }
}
