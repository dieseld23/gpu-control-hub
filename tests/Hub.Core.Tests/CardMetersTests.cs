using Hub.Core;

namespace Hub.Core.Tests;

/// <summary>The Visual card: a bar per reading (GPU use, its memory, CPU use, memory), amber when nearly full, red when
/// full; GPU and CPU rows also carry round gauges for watts (against the power limit, when known) and temperature
/// (against 100 C). Bars, gauges and colours glide to each new value. The Simple card keeps the one line of text, and
/// the choice is kept in the data folder.</summary>
public sealed class CardMetersTests : IDisposable
{
    private readonly string dir = Directory.CreateTempSubdirectory("hub-prefs-").FullName;
    public void Dispose() => Directory.Delete(dir, true);

    private static Reading R(double? gpuPct = 17, double? gpuW = 58, double? gpuC = 42, double? vramUsed = 2.4, double? vramTotal = 16,
        double? cpuPct = 12, double? cpuC = 55, double? cpuW = 65, double? ramUsed = 16.6, double? ramTotal = 31,
        double? gpuLimit = 116, double? cpuLimit = 200) =>
        new(DateTimeOffset.UnixEpoch, true, null, gpuW, gpuC, vramUsed, vramTotal, cpuPct, cpuC, cpuW, null, Array.Empty<GpuProc>())
        { GpuLoadPct = gpuPct, RamUsedGb = ramUsed, RamTotalGb = ramTotal, GpuPowerLimitW = gpuLimit, CpuPowerLimitW = cpuLimit };

    [Fact]
    public void FourBars_GpuAndCpuCarryPowerAndTemperatureGauges()
    {
        var m = CardMeters.Of(R());
        Assert.Equal(new[] { "GPU", "VRAM", "CPU", "RAM" }, m.Select(x => x.Label));
        Assert.Equal(0.17, m[0].Fraction!.Value, 3);
        Assert.Equal("17%", m[0].Value);
        Assert.Equal("58 W", m[0].Power!.Text);
        Assert.Equal(0.5, m[0].Power!.Fraction!.Value, 3);      // 58 of the card's 116 W limit
        Assert.Equal("42 °C", m[0].Temp!.Text);
        Assert.Equal(0.42, m[0].Temp!.Fraction!.Value, 3);      // against 100 C
        Assert.Equal("2.4 / 16 GB", m[1].Value);
        Assert.Equal(0.15, m[1].Fraction!.Value, 3);
        Assert.Null(m[1].Power);
        Assert.Null(m[1].Temp);
        Assert.Equal("65 W", m[2].Power!.Text);
        Assert.Equal(0.325, m[2].Power!.Fraction!.Value, 3);    // 65 of the processor's 200 W long-term limit
        Assert.Equal("55 °C", m[2].Temp!.Text);
        Assert.Equal("16.6 / 31 GB", m[3].Value);
        Assert.All(m, x => Assert.Equal(Heat.Normal, x.Level));
    }

    [Fact]
    public void NoPowerLimit_WattsShownWithoutAGauge()
    {
        var m = CardMeters.Of(R(gpuLimit: null, cpuLimit: 0));
        Assert.Equal("58 W", m[0].Power!.Text);
        Assert.Null(m[0].Power!.Fraction);
        Assert.Null(m[2].Power!.Fraction);
    }

    [Fact]
    public void NearlyFull_IsWarm_Full_IsHot()
    {
        Assert.Equal(Heat.Warm, CardMeters.Of(R(gpuPct: 75))[0].Level);
        Assert.Equal(Heat.Hot, CardMeters.Of(R(gpuPct: 90))[0].Level);
        Assert.Equal(Heat.Hot, CardMeters.Of(R(vramUsed: 15.0))[1].Level);
        Assert.Equal(Heat.Normal, CardMeters.Of(R(gpuPct: 74))[0].Level);
        Assert.Equal(Heat.Normal, CardMeters.Of(R(gpuW: 116))[0].Power!.Level);   // a card at its limit is working, not in trouble
    }

    [Fact]
    public void Temperature_WarmAt75_HotAt85()
    {
        Assert.Equal(Heat.Normal, CardMeters.Of(R(gpuC: 74))[0].Temp!.Level);
        Assert.Equal(Heat.Warm, CardMeters.Of(R(gpuC: 75))[0].Temp!.Level);
        Assert.Equal(Heat.Hot, CardMeters.Of(R(cpuC: 85))[2].Temp!.Level);
    }

    [Fact]
    public void MissingReadings_LeaveOutTheirBar()
    {
        var m = CardMeters.Of(R(gpuPct: null, gpuW: null, gpuC: null, vramUsed: null, vramTotal: null, cpuPct: null));
        Assert.Equal(new[] { "CPU", "RAM" }, m.Select(x => x.Label));
        Assert.Null(m[0].Fraction);          // no CPU use: no bar, the watts and temperature still shown
        Assert.Equal("", m[0].Value);
        Assert.Equal("65 W", m[0].Power!.Text);
        Assert.Equal("55 °C", m[0].Temp!.Text);
    }

    [Fact]
    public void Glide_EasesTowardTheNewValue_AndSettlesOnIt()
    {
        var first = Glide.Step(0, 1, 1.0 / 60);
        Assert.InRange(first, 0.01, 0.2);                       // a small first move, not a jump
        double v = 0;
        for (var i = 0; i < 120; i++) v = Glide.Step(v, 1, 1.0 / 60);   // two seconds at 60 frames a second
        Assert.Equal(1.0, v);                                    // exactly on it, so it can stop
        Assert.Equal(0.4, Glide.Step(0.4, 0.4, 1.0 / 60));
        Assert.Equal(0.3, Glide.Step(0.3, 0.9, 0));
        Assert.InRange(Glide.Step(0.9, 0.1, 0.5), 0.1, 0.9);    // never past the new value
    }

    [Fact]
    public void Fahrenheit_ChangesTheNumbersOnly()
    {
        var m = CardMeters.Of(R(gpuC: 42), TempUnit.F);
        Assert.Equal("108 °F", m[0].Temp!.Text);
        Assert.Equal(0.42, m[0].Temp!.Fraction!.Value, 3);      // the gauge and colours still go by Celsius
        var warm = CardMeters.Of(R(gpuC: 75), TempUnit.F)[0].Temp!;
        Assert.Equal("167 °F", warm.Text);
        Assert.Equal(Heat.Warm, warm.Level);
    }

    [Fact]
    public void Prefs_CelsiusByDefault_FahrenheitKept()
    {
        var file = Path.Combine(dir, "window.json");
        File.WriteAllText(file, "{ \"Cards\": \"Simple\" }");    // a file from before the switch
        Assert.Equal(new WindowPrefs(CardStyle.Simple, TempUnit.C), WindowPrefs.Load(file));
        WindowPrefs.Save(file, new WindowPrefs(CardStyle.Visual, TempUnit.F));
        Assert.Equal(TempUnit.F, WindowPrefs.Load(file).Temp);
    }

    [Fact]
    public void Prefs_WindowPlace_KeptAcrossRestarts()
    {
        var file = Path.Combine(dir, "window.json");
        Assert.Null(WindowPrefs.Load(file).Place);               // never saved: the window opens where Windows puts it
        var place = new WindowPlace(X: -1800, Y: 120, Width: 1200, Height: 1450, UserSized: true);
        WindowPrefs.Save(file, new WindowPrefs(CardStyle.Simple, TempUnit.F, place));
        Assert.Equal(new WindowPrefs(CardStyle.Simple, TempUnit.F, place), WindowPrefs.Load(file));
        WindowPrefs.Save(file, WindowPrefs.Load(file) with { Place = place with { UserSized = false } });
        Assert.False(WindowPrefs.Load(file).Place!.UserSized);
        Assert.Equal(TempUnit.F, WindowPrefs.Load(file).Temp);   // the other choices stay
    }

    [Fact]
    public void Prefs_FileFromBeforeThePlaceWasKept_NoPlace()
    {
        var file = Path.Combine(dir, "window.json");
        File.WriteAllText(file, "{ \"Cards\": \"Simple\", \"Temp\": \"F\" }");
        Assert.Equal(new WindowPrefs(CardStyle.Simple, TempUnit.F, null), WindowPrefs.Load(file));
    }

    [Fact]
    public void Prefs_VisualByDefault_SimpleKept()
    {
        var file = Path.Combine(dir, "window.json");
        Assert.Equal(CardStyle.Visual, WindowPrefs.Load(file).Cards);
        WindowPrefs.Save(file, new WindowPrefs(CardStyle.Simple));
        Assert.Equal(CardStyle.Simple, WindowPrefs.Load(file).Cards);
        File.WriteAllText(file, "{ not json");
        Assert.Equal(CardStyle.Visual, WindowPrefs.Load(file).Cards);
    }

    [Fact]
    public void Glide_IsDrawnAt20FramesASecond_AndStillLandsOnItsValue()
    {
        // user 12-22: "make the bars use fewer frames" - the glide was drawn at the screen's own rate (60 to 144 a second)
        Assert.Equal(20, Glide.FramesPerSecond);
        Assert.Equal(50, Glide.FrameMs);
        double shown = 0;
        var frames = 0;
        while (shown != 1.0 && frames < 1000) { shown = Glide.Step(shown, 1.0, Glide.FrameMs / 1000.0); frames++; }
        Assert.Equal(1.0, shown);            // lands exactly, so the drawing can stop
        Assert.InRange(frames, 24, 30);      // about 1.4 s of gliding: under 30 drawings, where 60 a second took over 110
    }

    [Fact]
    public void Glide_AChangeNobodyCanSee_IsNotAnimated()
    {
        // readings jitter by a fraction of a percent at every look: under 1 % of the bar the value is simply set
        Assert.Equal(0.505, Glide.Step(0.5, 0.505, Glide.FrameMs / 1000.0));
        Assert.Equal(0.30, Glide.Step(0.309, 0.30, Glide.FrameMs / 1000.0));
        Assert.NotEqual(0.52, Glide.Step(0.5, 0.52, Glide.FrameMs / 1000.0));   // 2 %: still glides
    }
}
