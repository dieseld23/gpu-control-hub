using Hub.Core;

namespace Hub.Core.Tests;

/// <summary>The window's Settings and Apps-page texts (WinUI can't be unit-tested, so the words live here).</summary>
public class WindowTextTests
{
    [Fact]
    public void WindowText_NoKey_PointsAtSetupCommandButton()
    {
        Assert.Equal("Setup command", WindowText.SetupButton);
        Assert.Contains("press Setup command on this system", WindowText.NoKeyYet);
        Assert.DoesNotContain("Edit, Save", WindowText.NoKeyYet);
    }

    [Fact]
    public void WindowText_OfferSetup_AlsoWhenCheckCouldNotConnect()
    {
        Assert.True(WindowText.OfferSetup(new SystemCheck(false, null, false, false, new[] { "can't connect: timed out" })));
        Assert.True(WindowText.OfferSetup(new SystemCheck(true, "RTX", false, true, new[] { "can't read the processor's power - run the setup command again (its sudoers part)" })));
        Assert.False(WindowText.OfferSetup(new SystemCheck(true, "RTX", true, true, Array.Empty<string>())));
    }

    [Fact]
    public void WindowText_RemoveApp_SaysItComesBackAtTheBottom()
    {
        // /ask puts an app it doesn't know at the bottom of the list, so a removed app is not refused
        Assert.Equal("Bravo is removed from the hub. If it registers or asks for a machine again (normally at its next start), it comes back at the bottom of the list.",
            WindowText.RemoveAppConfirm("Bravo"));
    }

    [Fact]
    public void NetworkRows_BlankRowsSkipped_ValuesTrimmed()
    {
        var n = WindowText.FromRows(new[] { ("Ethernet", "192.0.2.26"), ("Wi-Fi", " 192.0.2.27 "), ("Wi-Fi", "  ") }, out var why);
        Assert.Null(why);
        Assert.Equal(new[] { new NetAddress("Ethernet", "192.0.2.26"), new NetAddress("Wi-Fi", "192.0.2.27") }, n);
    }

    [Fact]
    public void NetworkRows_NoLabel_TwoAddresses_OrNone_AreRefused()
    {
        Assert.Null(WindowText.FromRows(new[] { ("", "192.0.2.27") }, out var why));
        Assert.Contains("192.0.2.27", why);
        Assert.Null(WindowText.FromRows(new[] { ("Ethernet", "192.0.2.26 192.0.2.27") }, out var two));
        Assert.Contains("one address", two);
        Assert.Null(WindowText.FromRows(Array.Empty<(string, string)>(), out var none));
        Assert.False(string.IsNullOrWhiteSpace(none));
    }

    [Fact]
    public void NetworkLabels_TheListPlusARowsOwnOldLabel()
    {
        Assert.Equal(new[] { "Ethernet", "Wi-Fi", "VPN", "Other" }, WindowText.NetworkLabels);
        Assert.Equal(WindowText.NetworkLabels, WindowText.LabelsFor("Wi-Fi"));
        Assert.Equal(new[] { "Ethernet", "Wi-Fi", "VPN", "Other", "Network" }, WindowText.LabelsFor("Network"));   // a system from before the list
    }

    [Fact]
    public void NetworksText_OneLinePerAddress()
    {
        var n = new[] { new NetAddress("Ethernet", "192.0.2.26"), new NetAddress("Home Wi-Fi", "192.0.2.27") };
        Assert.Equal("Ethernet 192.0.2.26\rHome Wi-Fi 192.0.2.27", WindowText.NetworksText(n));
    }

    [Fact]
    public void Status_HowManyMachinesAreInUse_AndGameMode()
    {
        // the window's title bar, its taskbar title and the tray icon's words
        Assert.Equal("nothing in use", WindowText.Status(inUse: 0, gameMode: false));
        Assert.Equal("2 in use", WindowText.Status(inUse: 2, gameMode: false));
        Assert.Equal("nothing in use - PC Game mode", WindowText.Status(inUse: 0, gameMode: true));
        Assert.Equal("1 in use - PC Game mode", WindowText.Status(inUse: 1, gameMode: true));
        Assert.Equal("AI Control Hub - 2 in use", WindowText.TitleWith("2 in use"));
    }

    [Fact]
    public void NotShown_AMessageThatCouldNotBeShown_GoesToTheLogOnOneLine()
    {
        Assert.Equal("couldn't show the message \"Couldn't stop it\": python is still running", WindowText.NotShown("Couldn't stop it", "python is still running"));
        Assert.Equal("couldn't show the message \"Check Atlas\": Reached Atlas. All set.", WindowText.NotShown("Check Atlas", "Reached Atlas.\r\n\nAll set."));
        Assert.Equal("couldn't show the message \"Not saved\"", WindowText.NotShown("Not saved", ""));
        Assert.Equal(LogKind.Problem, LogFold.KindOf(WindowText.NotShown("Not saved", "")));   // marked as a problem on the Log page
    }

    [Fact]
    public void StopsText_NamesKnown_ProgramsThenServices()
    {
        Assert.Equal("This stops: llama-server, python, alpha-worker", WindowText.StopsText("llama-server, python", new[] { "alpha-worker" }));
        Assert.Equal("This stops: alpha-worker", WindowText.StopsText("", new[] { "alpha-worker" }));   // none of its programs runs
        Assert.Equal("This tells the app to stop (it gave no programs to end).", WindowText.StopsText("", Array.Empty<string>()));
    }

    [Fact]
    public void StopsText_NamesStillLookedUp_SaysWhatIsKnownAndThatItIsLooking()
    {
        // the box opens at once; the names (an ssh round trip on a Linux system) are filled in when they arrive
        Assert.Equal("This stops: alpha-worker, looking up program names...", WindowText.StopsText(null, new[] { "alpha-worker" }));
        Assert.Equal("This stops: looking up program names...", WindowText.StopsText(null, Array.Empty<string>()));
    }
}
