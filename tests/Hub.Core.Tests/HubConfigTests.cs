using Hub.Core;

namespace Hub.Core.Tests;

/// <summary>
/// No fixed paths: the hub keeps its files in a data folder (default
/// %LOCALAPPDATA%\ControlHub, or --data), an optional hub-config.json in it, and port 8070 unless --port or the config
/// says otherwise.
/// </summary>
public sealed class HubConfigTests : IDisposable
{
    private readonly string dir = Directory.CreateTempSubdirectory("hub-config-").FullName;
    private readonly List<string> notes = new();
    public void Dispose() => Directory.Delete(dir, true);

    private readonly Dictionary<string, string> env = new();
    private HubConfig Load(params string[] args) => HubConfig.Load(args, notes.Add, defaultDataDir: dir, env: k => env.GetValueOrDefault(k));
    private void Config(string json) => File.WriteAllText(Path.Combine(dir, "hub-config.json"), json);

    [Fact]
    public void Quit_AsksTheRunningCopyOnThatPort()
    {
        Assert.False(Load().Quit);
        var c = Load("--port", "8079", "--quit");
        Assert.True(c.Quit);
        Assert.Equal("Local\\ControlHub-8079-quit", c.QuitSignal);
    }

    [Fact]
    public void SshFolder_OnlyFromTheCommandLine()
    {
        Assert.Null(Load().SshDir);
        var ssh = Path.Combine(dir, "test-ssh");
        Assert.Equal(ssh, Load("--ssh", ssh).SshDir);
    }

    [Fact]
    public void NoArgsNoFile_Defaults()
    {
        var c = Load();
        Assert.Equal(dir, c.DataDir);
        Assert.Equal(8070, c.Port);
        Assert.Equal(Path.Combine(dir, "hub.log"), c.LogFile);
        Assert.Equal(Path.Combine(dir, "hub-state.json"), c.StateFile);
        Assert.Equal(Path.Combine(dir, "api-limit.json"), c.ApiLimitFile);
        Assert.Equal(Path.Combine(dir, "api-spend.json"), c.ApiLedgerFile);
        Assert.Equal(Path.Combine(dir, "api-holds.json"), c.ApiHoldsFile);
        Assert.Equal(Path.Combine(dir, "api-credits.json"), c.ApiCreditsFile);
        Assert.Equal(Path.Combine(dir, "app-key.txt"), c.AppKeyFile);
        Assert.False(c.ApiPage);
        Assert.True(c.RequireAppKey);
        Assert.False(c.Minimized);
        Assert.Empty(notes);
    }

    [Fact]
    public void DefaultDataFolder_IsInLocalAppData()
    {
        Assert.Equal(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ControlHub"), HubConfig.DefaultDataDir);
    }

    [Fact]
    public void Args_DataPortMinimized()
    {
        var other = Path.Combine(dir, "other");
        var c = Load("--data", other, "--port", "9001", "--minimized");
        Assert.Equal(other, c.DataDir);
        Assert.Equal(9001, c.Port);
        Assert.True(c.Minimized);
        Assert.Equal(Path.Combine(other, "hub.log"), c.LogFile);
    }

    [Fact]
    public void DataFolderFromTheEnvironment_UnlessTheArgSaysOtherwise()
    {
        var fromEnv = Path.Combine(dir, "env");
        env["CONTROL_HUB_DATA"] = fromEnv;
        Assert.Equal(fromEnv, Load().DataDir);
        Assert.Equal(Path.Combine(dir, "arg"), Load("--data", Path.Combine(dir, "arg")).DataDir);
    }

    [Fact]
    public void ConfigFile_SetsFilesPortAndSwitches_RelativePathsFromTheDataFolder()
    {
        Config("""{ "port": 8090, "logFile": "logs\\x.log", "apiLimitFile": "C:\\elsewhere\\limit.json", "apiLedgerFile": "spend.json", "apiPage": true, "requireAppKey": false }""");
        var c = Load();
        Assert.Equal(8090, c.Port);
        Assert.Equal(Path.Combine(dir, "logs", "x.log"), c.LogFile);
        Assert.Equal(@"C:\elsewhere\limit.json", c.ApiLimitFile);
        Assert.Equal(Path.Combine(dir, "spend.json"), c.ApiLedgerFile);
        Assert.True(c.ApiPage);
        Assert.False(c.RequireAppKey);
    }

    [Fact]
    public void PortArg_BeatsTheConfigFile()
    {
        Config("""{ "port": 8090 }""");
        Assert.Equal(9001, Load("--port", "9001").Port);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("""{ "port": "eighty" }""")]
    [InlineData("""{ "port": 0 }""")]
    [InlineData("""{ "port": 70000 }""")]
    public void BadConfigFile_DefaultsAndANote(string json)
    {
        Config(json);
        var c = Load();
        Assert.Equal(8070, c.Port);
        Assert.Contains(notes, n => n.StartsWith("hub-config.json"));
    }

    [Fact]
    public void BadPaths_DefaultsAndANote_NoCrash()
    {
        Assert.Equal(dir, Load("--data", "bad\0folder").DataDir);
        Assert.Contains(notes, n => n.Contains("--data"));
        Config("""{ "logFile": "x\u0000y.log" }""");
        Assert.Equal(Path.Combine(dir, "hub.log"), Load().LogFile);
        Assert.Contains(notes, n => n.StartsWith("hub-config.json"));
    }

    [Fact]
    public void BadPortArg_Ignored()
    {
        Assert.Equal(8070, Load("--port", "x").Port);
        Assert.Equal(8070, Load("--port").Port);
    }

    [Fact]
    public void ConfigFile_PcCpuMaxWatts_AnythingOddIsLeftOut()
    {
        // Windows doesn't say the processor's power limit: the config may (the Visual card's CPU watt ring fills toward it)
        Assert.Null(Load().PcCpuMaxWatts);
        Config("{ \"pcCpuMaxWatts\": 162 }");
        Assert.Equal(162, Load().PcCpuMaxWatts);
        Config("{ \"pcCpuMaxWatts\": -5 }");
        Assert.Null(Load().PcCpuMaxWatts);
        Assert.Contains(notes, n => n.Contains("pcCpuMaxWatts"));
    }

    [Fact]
    public void ConfigFile_KeepLooksOpen_OnUnlessSwitchedOff()
    {
        // each Linux system's looks over one ssh kept open; "keepLooksOpen": false goes back to an ssh per look
        Assert.True(Load().KeepLooksOpen);
        Config("{ \"keepLooksOpen\": false }");
        Assert.False(Load().KeepLooksOpen);
        Config("{ \"keepLooksOpen\": true }");
        Assert.True(Load().KeepLooksOpen);
    }
}
