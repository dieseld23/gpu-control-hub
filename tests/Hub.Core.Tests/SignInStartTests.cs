using Hub.Core;

namespace Hub.Core.Tests;

/// <summary>Settings has a "Start when I sign in" switch. The sign-in shortcut starts the hub
/// hidden in the tray, with the data folder and port only when they aren't the defaults.</summary>
public sealed class SignInStartTests
{
    private static HubConfig Config(string data, int port = 8070) =>
        new(data, port, Path.Combine(data, "hub.log"), "l", "s", false, true, false);

    [Fact]
    public void DefaultFolderAndPort_JustMinimized()
    {
        Assert.Equal("--minimized", SignInStart.Arguments(Config(HubConfig.DefaultDataDir)));
    }

    [Fact]
    public void OtherFolder_Quoted_OtherPort_Given()
    {
        Assert.Equal("--minimized --data \"D:\\My Hub\\data\"", SignInStart.Arguments(Config(@"D:\My Hub\data")));
        Assert.Equal("--minimized --data \"D:\\x\" --port 9001", SignInStart.Arguments(Config(@"D:\x", 9001)));
    }

    [Fact]
    public void TrailingBackslash_NeverEndsInsideTheQuotes()
    {
        // Windows reads \" as a quote: "D:\hub\" would swallow the rest of the line at the next sign-in.
        Assert.Equal("--minimized --data \"D:\\hub\"", SignInStart.Arguments(Config(@"D:\hub\")));
        Assert.Equal("--minimized --data \"D:\\.\"", SignInStart.Arguments(Config(@"D:\")));
    }

    [Fact]
    public void AShortcutWithTheOldName_IsRenamed_NeverTwo()
    {
        using var dir = new TempDir("hub-start-");
        string now = Path.Combine(dir.Path, "AI Control Hub.lnk"), old = Path.Combine(dir.Path, "GPU control hub.lnk");
        SignInStart.TakeOverOldName(now);
        Assert.False(File.Exists(now));   // none: none is made
        File.WriteAllText(old, "a");
        SignInStart.TakeOverOldName(now);
        Assert.Equal("a", File.ReadAllText(now));
        File.WriteAllText(old, "b");
        SignInStart.TakeOverOldName(now);
        Assert.Equal("a", File.ReadAllText(now));
        Assert.False(File.Exists(old));
    }

    [Fact]
    public void ShortcutPath_InTheStartupFolder()
    {
        Assert.Equal(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Startup), "AI Control Hub.lnk"), SignInStart.ShortcutPath);
    }
}
