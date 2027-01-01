using System.Text.Json;

namespace Hub.Core;

public static class HubJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web) { WriteIndented = true };
}

/// <summary>The hub's state file: saved whole after every change (temp file flushed to disk, then swapped in; the save
/// before is kept as .bak), loaded at start - from the .bak when a crash left the file empty or damaged.</summary>
public static class HubStore
{
    /// <summary>A fresh hub knows no apps: they register themselves.</summary>
    private static HubData Seed() => new();

    public static HubData Load(string path, IClock clock, Action<string> log)
    {
        if (!File.Exists(path)) return Seed();
        var d = Read(path);
        if (d is null)
        {
            var bad = $"{Path.GetFileName(path)}.bad-{clock.Now.ToLocalTime():yyyyMMdd-HHmmss}";
            File.Move(path, Path.Combine(Path.GetDirectoryName(path)!, bad), overwrite: true);
            var bak = path + ".bak";
            if (File.Exists(bak) && Read(bak) is { } before)
            {
                File.Copy(bak, path, overwrite: true);
                log($"state file damaged, kept as {bad}; using the save before it ({Path.GetFileName(bak)})");
                d = before;
            }
            else
            {
                log($"state file damaged, kept as {bad}, starting fresh");
                return Seed();
            }
        }
        d.Ranks ??= new();
        d.CableLinks ??= new();
        d.Grants ??= new();
        d.Waiting ??= new();
        d.Reservations ??= new();
        d.Ignored ??= new();
        d.Mine ??= new();
        // The hub was closed: every app gets a fresh 90 s to check in again.
        // A stop that was running when the hub closed never reported back: show it as failed so Stop retries it.
        d.Grants = d.Grants.Select(g => g with
        {
            LastCheckIn = clock.Now,
            StopFailed = g.StopOrdered && g.StopFailed is null ? StopInFlight : g.StopFailed,
            StopFailedAt = g.StopOrdered || g.StopFailed is not null ? g.StopFailedAt ?? clock.Now : null,   // tried again a minute after the start
        }).ToList();
        d.Waiting = d.Waiting.Select(w => w with { LastSeen = clock.Now }).ToList();   // waiters, too, get a fresh 90 s
        return d;
    }

    private static HubData? Read(string path)
    {
        try { return JsonSerializer.Deserialize<HubData>(File.ReadAllText(path), HubJson.Options); }
        catch (Exception e) when (e is JsonException or NotSupportedException) { return null; }
    }

    public const string StopInFlight = "the hub closed during the stop - press Stop to retry";

    /// <summary>Save, but report a failure (locked or unwritable file) instead of throwing.</summary>
    public static bool TrySave(string path, HubData data, Action<string> log)
    {
        try { Save(path, data); return true; }
        catch (Exception e) { log($"couldn't save the state file: {e.Message}"); return false; }
    }

    public static void Save(string path, HubData data)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        using (var f = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(f, data, HubJson.Options);
            f.Flush(flushToDisk: true);   // on disk before the swap: a crash right after can't leave an empty file
        }
        if (File.Exists(path)) File.Replace(tmp, path, path + ".bak", ignoreMetadataErrors: true);
        else File.Move(tmp, path);
    }
}

/// <summary>One line per decision: "MM-dd HH:mm:ss  text". Lines KeepDays old or older go at the first line of each day.
/// Past maxBytes the file moves to NAME.old.log at the next line (a busy hub writes many lines a day). Tail: its last
/// lines, for the window's Log page.</summary>
public sealed class HubLog
{
    private readonly string path;
    private readonly IClock clock;
    private readonly long maxBytes;
    private readonly object gate = new();
    private DateTime trimmedOn;

    public const int KeepDays = 30;

    public HubLog(string path, IClock clock, long maxBytes = 10_000_000) { this.path = path; this.clock = clock; this.maxBytes = maxBytes; }

    public string FilePath => path;
    private string OldPath => Path.Combine(Path.GetDirectoryName(path)!, Path.GetFileNameWithoutExtension(path) + ".old" + Path.GetExtension(path));

    /// <summary>Empties the log. -> null, or why it couldn't (the lines are still there).</summary>
    public string? Clear()
    {
        lock (gate)
        {
            try { File.Delete(path); File.Delete(OldPath); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return e.Message; }
        }
        Line("you cleared the log");
        return null;
    }

    /// <summary>Drops a file's lines from KeepDays ago or longer (they are in order, so all before the first newer one); a
    /// file with nothing newer goes. A file that can't be changed now is tried again the next day.</summary>
    private static void DropOld(string file, DateTime now)
    {
        try
        {
            if (!File.Exists(file)) return;
            var lines = File.ReadAllLines(file);
            var old = false;
            var keep = 0;
            for (; keep < lines.Length; keep++)
            {
                if (LogFold.Parse(lines[keep], now) is not var (at, _)) continue;   // the rest of the line before it
                if (at > now.AddDays(-KeepDays)) break;
                old = true;
            }
            if (!old) return;
            if (keep == lines.Length) { File.Delete(file); return; }
            File.WriteAllLines(file + ".tmp", lines[keep..]);
            File.Move(file + ".tmp", file, overwrite: true);
        }
        catch (Exception) { /* never worth stopping the hub */ }
    }

    public void Line(string text)
    {
        lock (gate)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                var now = clock.Now.ToLocalTime().DateTime;
                if (now.Date != trimmedOn)
                {
                    trimmedOn = now.Date;
                    DropOld(path, now);
                    DropOld(OldPath, now);
                }
                if (File.Exists(path) && new FileInfo(path).Length >= maxBytes) File.Move(path, OldPath, overwrite: true);
                File.AppendAllText(path, $"{now:MM-dd HH:mm:ss}  {text}{Environment.NewLine}");
            }
            catch (Exception) { /* a log line is never worth stopping the hub */ }
        }
    }

    /// <summary>The file's last lines, oldest first, from its last maxBytes bytes (a line cut there is left out). Only the
    /// read holds the lock (a line being written waits for it); the split is done after.</summary>
    public IReadOnlyList<string> Tail(int maxBytes = 2_000_000)
    {
        byte[] buf;
        long start;
        lock (gate)
        {
            try
            {
                if (!File.Exists(path)) return Array.Empty<string>();
                using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                start = Math.Max(0, f.Length - maxBytes);
                f.Seek(start, SeekOrigin.Begin);
                buf = new byte[f.Length - start];
                f.ReadExactly(buf);
            }
            catch (IOException) { return Array.Empty<string>(); }
        }
        var text = System.Text.Encoding.UTF8.GetString(buf);
        if (start > 0) text = text[(text.IndexOf('\n') + 1)..];
        return text.Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Length > 0).ToList();
    }

    /// <summary>The file's size and last write time: changes with every line (and when the file moves to .old).</summary>
    public string Stamp()
    {
        var f = new FileInfo(path);
        return f.Exists ? $"{f.Length}/{f.LastWriteTimeUtc.Ticks}" : "none";
    }
}
