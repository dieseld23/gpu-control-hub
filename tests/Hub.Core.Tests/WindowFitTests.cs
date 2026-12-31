using Hub.Core;

namespace Hub.Core.Tests;

public class WindowFitTests
{
    [Fact]
    public void Height_IsContentPlusMargin_InPixels()
        => Assert.Equal(1215, WindowFit.ClientHeight(desiredDip: 806, scale: 1.5, workAreaHeight: 2000));

    [Fact]
    public void Height_NeverTallerThanMostOfTheScreen()
        => Assert.Equal(900, WindowFit.ClientHeight(desiredDip: 5000, scale: 1, workAreaHeight: 1000));

    [Theory]
    [InlineData(800, 801, false)]
    [InlineData(800, 802, false)]
    [InlineData(800, 803, true)]
    [InlineData(800, 760, true)]
    public void Resize_OnlyForARealDifference(int now, int want, bool resize)
        => Assert.Equal(resize, WindowFit.NeedsResize(now, want));

    [Fact]
    public void UserResized_WhenTheSizeIsNotTheOneWeSet()
    {
        Assert.False(WindowFit.UserResized(setW: 900, setH: 1200, nowW: 900, nowH: 1201));   // ours (rounding)
        Assert.True(WindowFit.UserResized(setW: 900, setH: 1200, nowW: 1100, nowH: 1200));   // dragged wider
        Assert.True(WindowFit.UserResized(setW: 900, setH: 1200, nowW: 900, nowH: 900));     // dragged shorter
    }

    [Fact]
    public void PageFit_AddsWhatThePageLacks_DropsWhatItHasSpare()
    {
        // 1000 px client at scale 2 (500 dip); content 300 dip in a 260 dip view: 40 dip more, plus the 4 dip margin
        Assert.Equal(1088, WindowFit.ClientHeightForPage(clientPx: 1000, contentDip: 300, viewportDip: 260, scale: 2, workAreaHeight: 3000));
        Assert.Equal(948, WindowFit.ClientHeightForPage(clientPx: 1000, contentDip: 230, viewportDip: 260, scale: 2, workAreaHeight: 3000));
        Assert.Equal(1000, WindowFit.ClientHeightForPage(clientPx: 1000, contentDip: 256, viewportDip: 260, scale: 2, workAreaHeight: 3000));   // fitted: stays
        Assert.Equal(900, WindowFit.ClientHeightForPage(clientPx: 800, contentDip: 2000, viewportDip: 300, scale: 1, workAreaHeight: 1000));   // screen cap
    }

    [Fact]
    public void OuterHeight_MovesByTheClientDifference()
    {
        // client 1706 inside a 1719 window; the client should be 1648: the window drops the same 58
        Assert.Equal(1661, WindowFit.OuterHeight(outerNow: 1719, clientNow: 1706, clientWant: 1648));
        Assert.Equal(1800, WindowFit.OuterHeight(outerNow: 1719, clientNow: 1706, clientWant: 1787));
    }

    // ---- the window's place from the last run is used only where it can be seen and moved now ----

    private static readonly ScreenArea Main = new(0, 0, 2560, 1392), Left = new(-1920, 0, 1920, 1040);

    private static WindowPlace At(int x, int y, int w = 1200, int h = 900) => new(x, y, w, h, UserSized: false);

    [Fact]
    public void SavedPlace_OnAScreen_IsUsed()
    {
        Assert.True(WindowFit.OnAScreen(At(300, 200), new[] { Main }));
        Assert.True(WindowFit.OnAScreen(At(-1800, 100), new[] { Main, Left }));    // on the second screen
        Assert.True(WindowFit.OnAScreen(At(2000, 0), new[] { Main }));             // hangs over the right edge: 560 px of it show
        Assert.True(WindowFit.OnAScreen(At(300, 900), new[] { Main }));            // hangs over the bottom: its title bar shows
    }

    [Fact]
    public void SavedPlace_OffEveryScreen_IsIgnored()
    {
        Assert.False(WindowFit.OnAScreen(At(-1800, 100), new[] { Main }));         // the second screen is gone
        Assert.False(WindowFit.OnAScreen(At(-32000, -32000), new[] { Main, Left }));   // saved while minimized
        Assert.False(WindowFit.OnAScreen(At(2500, 200), new[] { Main }));          // only 60 px left to grab
        Assert.False(WindowFit.OnAScreen(At(300, 1380), new[] { Main }));          // its title bar is under the screen's end
        Assert.False(WindowFit.OnAScreen(At(300, -400), new[] { Main }));          // its title bar is above the screen
        Assert.False(WindowFit.OnAScreen(At(300, 200), Array.Empty<ScreenArea>()));
    }

    [Fact]
    public void SavedPlace_WithNoRealSize_IsIgnored()
    {
        Assert.False(WindowFit.OnAScreen(At(300, 200, w: 0, h: 0), new[] { Main }));
        Assert.False(WindowFit.OnAScreen(At(300, 200, w: 1200, h: -5), new[] { Main }));
        Assert.False(WindowFit.OnAScreen(At(300, 200, w: 40, h: 900), new[] { Main }));
    }

    [Fact]
    public void Grown_PastTheBottom_MovesUpIntoTheWorkArea()
    {
        Assert.Equal(400, WindowFit.TopToStayOnScreen(top: 600, height: 600, areaTop: 0, areaHeight: 1000));
        Assert.Equal(100, WindowFit.TopToStayOnScreen(top: 100, height: 600, areaTop: 0, areaHeight: 1000));   // fits: stays
        Assert.Equal(40, WindowFit.TopToStayOnScreen(top: 900, height: 1200, areaTop: 40, areaHeight: 1000));  // too tall: top edge
    }
}
