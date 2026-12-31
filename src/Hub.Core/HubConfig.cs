using System.Text.Json;

namespace Hub.Core;

/// <summary>Where the hub keeps its files and how it starts (no fixed paths). The data folder is
/// --data, else %LOCALAPPDATA%\ControlHub. An optional hub-config.json there may set: port, logFile, apiLimitFile,
/// apiLedgerFile (relative paths are from the data folder), apiPage (show the API budget page, default false),
/// requireAppKey (writes need the app key, default true) and pcCpuMaxWatts (this PC's processor power limit: Windows doesn't
/// say it, and the Visual card's CPU watt ring fills toward it). The data folder: --data, else the CONTROL_HUB_DATA environment
/// variable, else %LOCALAPPDATA%\ControlHub. The port is --port, else the config's, else 8070. --ssh DIR: a test copy's own ssh
/// folder (ssh reads DIR\config; without it, this PC's %USERPROFILE%\.ssh).</summary>
public sealed record HubConfig(string DataDir, int Port, string LogFile, string ApiLimitFile, string ApiLedgerFile,
    bool ApiPage, bool RequireAppKey, bool Minimized, string? SshDir = null, bool Quit = false, double? PcCpuMaxWatts = null,
    bool KeepLooksOpen = true)   // keepLooksOpen (default true): each Linux system's looks over one ssh kept open; false: an ssh per look
{
    public const int DefaultPort = 8070;
    public const string ConfigName = "hub-config.json";

    public static string DefaultDataDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ControlHub");

    public string StateFile => Path.Combine(DataDir, "hub-state.json");
    public string ApiHoldsFile => Path.Combine(DataDir, "api-holds.json");
    public string ApiCreditsFile => Path.Combine(DataDir, "api-credits.json");
    public string AppKeyFile => Path.Combine(DataDir, "app-key.txt");
    public string ConfigFile => Path.Combine(DataDir, ConfigName);

    /// <summary>--quit: this start only asks the copy running on the port to quit (its X only hides it in the tray), through
    /// this named signal, then ends.</summary>
    public string QuitSignal => $"Local\\ControlHub-{Port}-quit";

    private sealed record FileConfig(int? Port, string? LogFile, string? ApiLimitFile, string? ApiLedgerFile, bool? ApiPage, bool? RequireAppKey,
        double? PcCpuMaxWatts = null, bool? KeepLooksOpen = null);

    /// <summary>args: the command line (--data DIR, --port N, --minimized, --ssh DIR, --quit). note: a bad config file is said here and the
    /// defaults are used. defaultDataDir, env: for tests.</summary>
    public static HubConfig Load(IReadOnlyList<string> args, Action<string>? note = null, string? defaultDataDir = null,
        Func<string, string?>? env = null)
    {
        string? Arg(string name)
        {
            for (var i = 0; i < args.Count - 1; i++)
                if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase)) return args[i + 1];
            return null;
        }

        env ??= Environment.GetEnvironmentVariable;
        var fallbackDir = Path.GetFullPath(defaultDataDir ?? DefaultDataDir);
        string? Full(string? p, string what)
        {
            if (string.IsNullOrWhiteSpace(p)) return null;
            try { return Path.GetFullPath(p); }
            catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
            {
                note?.Invoke($"{what} not used ({e.Message})");
                return null;
            }
        }
        var data = Full(Arg("--data"), "--data") ?? Full(env("CONTROL_HUB_DATA"), "CONTROL_HUB_DATA") ?? fallbackDir;
        var file = new FileConfig(null, null, null, null, null, null);
        var path = Path.Combine(data, ConfigName);
        if (File.Exists(path))
        {
            try
            {
                file = JsonSerializer.Deserialize<FileConfig>(File.ReadAllText(path), new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
                    ?? file;
                if (file.Port is int p && !ValidPort(p)) throw new JsonException($"port {p} is not 1-65535");
            }
            catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
            {
                note?.Invoke($"{ConfigName} not used ({e.Message}): defaults instead");
                file = new FileConfig(null, null, null, null, null, null);
            }
        }

        var port = int.TryParse(Arg("--port"), out var ap) && ValidPort(ap) ? ap : file.Port ?? DefaultPort;
        var cpuMax = file.PcCpuMaxWatts;
        if (cpuMax is double w && w is not (> 0 and <= 2000))
        {
            note?.Invoke($"{ConfigName}: pcCpuMaxWatts {w} not used (a processor's power limit in watts, like 162)");
            cpuMax = null;
        }
        string In(string? p, string fallback)
        {
            if (string.IsNullOrWhiteSpace(p)) return Path.Combine(data, fallback);
            try { return Path.GetFullPath(Path.Combine(data, p)); }
            catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
            {
                note?.Invoke($"{ConfigName}: {p.Replace("\0", "")} not used ({e.Message}): {fallback} instead");
                return Path.Combine(data, fallback);
            }
        }
        return new HubConfig(data, port, In(file.LogFile, "hub.log"), In(file.ApiLimitFile, "api-limit.json"),
            In(file.ApiLedgerFile, "api-spend.json"), file.ApiPage ?? false, file.RequireAppKey ?? true,
            args.Any(a => string.Equals(a, "--minimized", StringComparison.OrdinalIgnoreCase)), Full(Arg("--ssh"), "--ssh"),
            args.Any(a => string.Equals(a, "--quit", StringComparison.OrdinalIgnoreCase)), cpuMax, file.KeepLooksOpen ?? true);
    }

    private static bool ValidPort(int p) => p is > 0 and <= 65535;
}
