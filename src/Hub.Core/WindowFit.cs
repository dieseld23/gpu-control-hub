namespace Hub.Core;

/// <summary>A screen's work area (the screen without the taskbar), in physical pixels.</summary>
public readonly record struct ScreenArea(int X, int Y, int Width, int Height);

/// <summary>The window keeps its height fitted to its content until the user resizes it (pixels are physical).</summary>
public static class WindowFit
{
    /// <summary>How much of the window's title bar must lie on a screen for the window to count as there: enough to see
    /// it and drag it.</summary>
    public const int Reach = 100;

    /// <summary>A window's top edge may sit this far above a screen's work area (a window pushed against the top).</summary>
    public const int TopSlack = 8;

    /// <summary>May the window open at the place kept from the last run? Only when its title bar can be reached on one of
    /// the screens there are now: its top edge inside that screen's work area and at least Reach pixels of its width too.
    /// A place on a screen that is gone since, one kept while the window was minimized (far off every screen) or one
    /// with no real size is not used: the window then opens where Windows puts it.</summary>
    public static bool OnAScreen(WindowPlace place, IEnumerable<ScreenArea> screens)
    {
        if (place.Width < Reach || place.Height < Reach) return false;
        foreach (var s in screens)
        {
            var across = Math.Min((long)place.X + place.Width, (long)s.X + s.Width) - Math.Max(place.X, s.X);
            var topInside = place.Y >= (long)s.Y - TopSlack && place.Y <= (long)s.Y + s.Height - Reach;
            if (across >= Reach && topInside) return true;
        }
        return false;
    }

    /// <summary>The client height for content that wants desiredDip: a small margin, never more than 90% of the work area.</summary>
    public static int ClientHeight(double desiredDip, double scale, int workAreaHeight) =>
        (int)Math.Min(Math.Ceiling(desiredDip + 4) * scale, workAreaHeight * 0.9);

    /// <summary>The client height that fits a scrolling page exactly: the client grows by what the page's content lacks (its
    /// height beyond the view) or drops what the view has spare - from the page's real layout, not a guess at it.</summary>
    public static int ClientHeightForPage(int clientPx, double contentDip, double viewportDip, double scale, int workAreaHeight) =>
        ClientHeight(clientPx / scale + contentDip - viewportDip, scale, workAreaHeight);

    /// <summary>The window height that gives the wanted client height: the window moves by the client's difference. (Sizing the
    /// client directly counts a standard caption the window doesn't have - it draws its own title bar - and overshoots by it.)</summary>
    public static int OuterHeight(int outerNow, int clientNow, int clientWant) => outerNow + clientWant - clientNow;

    /// <summary>Resize only for a real difference (rounding moves a pixel or two).</summary>
    public static bool NeedsResize(int now, int want) => Math.Abs(now - want) > 2;

    /// <summary>A size other than the one the hub last set (beyond rounding): the user dragged the window's edge.</summary>
    public static bool UserResized(int setW, int setH, int nowW, int nowH) => NeedsResize(setW, nowW) || NeedsResize(setH, nowH);

    /// <summary>The top edge that keeps a window grown downward inside the work area (moved up as needed, never above it).</summary>
    public static int TopToStayOnScreen(int top, int height, int areaTop, int areaHeight) =>
        Math.Max(areaTop, Math.Min(top, areaTop + areaHeight - height));
}
