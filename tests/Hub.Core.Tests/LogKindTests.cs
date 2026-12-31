using Hub.Core;
using Xunit;

namespace Hub.Core.Tests;

public class LogKindTests
{
    [Theory]
    [InlineData("can't reach Atlas on any route", LogKind.Problem)]
    [InlineData("couldn't stop Alpha on Atlas (it didn't answer)", LogKind.Problem)]
    [InlineData("couldn't save the state file: disk full", LogKind.Problem)]
    [InlineData("state file damaged, kept as state.bad, starting fresh", LogKind.Problem)]
    [InlineData("routes: timed out", LogKind.Problem)]
    [InlineData("tick: object reference", LogKind.Problem)]
    [InlineData("refused Atlas to Bravo (chat): busy - Alpha has it", LogKind.Attention)]
    [InlineData("stopped Alpha (picture 3) on This PC", LogKind.Attention)]
    [InlineData("you stopped Atlas", LogKind.Attention)]
    [InlineData("Alpha took over Atlas from Bravo: Bravo stops in 20 s", LogKind.Attention)]
    [InlineData("Bravo (chat) left Atlas without saying done", LogKind.Attention)]
    [InlineData("Bravo (chat) on Atlas stops too: same work", LogKind.Attention)]
    [InlineData("Cable (This PC - Atlas) is down", LogKind.Attention)]
    [InlineData("Cable (This PC - Atlas) is up", LogKind.Good)]
    [InlineData("granted This PC to Alpha (picture 3)", LogKind.Good)]
    [InlineData("Alpha: 428 turns on Atlas, 09:12-16:20 (last: picture 9)", LogKind.Good)]
    [InlineData("Atlas now via Ethernet (192.0.2.26)", LogKind.Good)]
    [InlineData("Alpha registered", LogKind.Good)]
    [InlineData("hub started on port 8070, data in D:\\hub (app key not required)", LogKind.Good)]
    [InlineData("an app wrote without the app key: POST /ask (let through: requireAppKey is false)", LogKind.Quiet)]
    [InlineData("added system Atlas (atlas: lab@Ethernet 192.0.2.26)", LogKind.Plain)]
    [InlineData("hub closed", LogKind.Plain)]
    public void KindOf_SortsLinesForTheLogPage(string text, LogKind want) => Assert.Equal(want, LogFold.KindOf(text));
}
