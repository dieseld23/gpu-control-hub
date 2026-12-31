using Hub.Core;

namespace Hub.Core.Tests;

/// <summary>What an app said when it registered, shown on the Apps page: the line under each app's name.</summary>
public class AppsViewTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 13, 18, 0, 0, TimeSpan.Zero);

    [Fact]
    public void AppsView_Line()
    {
        var a = new AppInfo("Bravo", "Makes clips", new[] { new AppKind("bravo", false), new AppKind("bravo-bg", true) }, new[] { "pc", "bolt" }, Now.AddMinutes(-3));
        Assert.Equal("Makes clips | kinds: bravo, bravo-bg (background) | machines: pc, bolt | seen 3 min ago", AppsView.Line(a, Now));
        Assert.Equal("not registered", AppsView.Line(null, Now));
        var own = a with { Kinds = new[] { new AppKind("bravo", false, OwnOrder: true), new AppKind("bravo-bg", true, OwnOrder: true) } };
        Assert.Equal("Makes clips | kinds: bravo (own order), bravo-bg (background, own order) | machines: pc, bolt | seen 3 min ago", AppsView.Line(own, Now));
        var bare = new AppInfo("Delta", "", Array.Empty<AppKind>(), Array.Empty<string>(), Now.AddSeconds(-20));
        Assert.Equal("seen just now", AppsView.Line(bare, Now));
        Assert.Equal("Sessions | seen 5 h ago", AppsView.Line(bare with { About = "Sessions", LastSeen = Now.AddHours(-5) }, Now));
        Assert.Equal("seen 10 Dec", AppsView.Line(bare with { LastSeen = Now.AddDays(-3) }, Now));
    }

    [Fact]
    public void AppsView_Line_MarksMachineThatIsNotASystem()
    {
        var a = new AppInfo("Bravo", "", Array.Empty<AppKind>(), new[] { "pc", "atlas", "bolt" }, Now);
        Assert.Equal("machines: pc, atlas, bolt (not a system) | seen just now", AppsView.Line(a, Now, new[] { "pc", "atlas" }));
    }

    [Fact]
    public void AppsView_Line_SaysWhatTheAppIsUsingNow()
    {
        var a = new AppInfo("Bravo", "Makes clips", Array.Empty<AppKind>(), new[] { "pc" }, Now);
        Assert.Equal("now on This PC (clip 3), Atlas (warm-up) | Makes clips | machines: pc | seen just now",
            AppsView.Line(a, Now, usingNow: new[] { "This PC (clip 3)", "Atlas (warm-up)" }));
        Assert.Equal("Makes clips | machines: pc | seen just now", AppsView.Line(a, Now, usingNow: Array.Empty<string>()));
    }
}
