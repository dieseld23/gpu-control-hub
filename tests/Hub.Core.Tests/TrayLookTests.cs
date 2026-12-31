using Hub.Core;
using Xunit;

namespace Hub.Core.Tests;

public class TrayLookTests
{
    [Fact]
    public void Tray_PlainWhenFree_AmberDotInUse_RedDotInGameMode()
    {
        Assert.Equal(TrayLook.Free, TrayLooks.Of(inUse: 0, gameMode: false));
        Assert.Equal(TrayLook.InUse, TrayLooks.Of(inUse: 2, gameMode: false));
        Assert.Equal(TrayLook.GameMode, TrayLooks.Of(inUse: 0, gameMode: true));
        Assert.Equal(TrayLook.GameMode, TrayLooks.Of(inUse: 1, gameMode: true));   // Game mode is the thing to notice
    }
}
