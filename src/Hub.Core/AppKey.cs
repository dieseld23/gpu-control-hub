using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace Hub.Core;

/// <summary>The app key: every write to the hub (anything but GET/HEAD) must carry the key from
/// the data folder's app-key.txt in the X-Hub-Key header, so a program can't stop other programs or change the systems
/// without it. require false (hub-config.json requireAppKey): keyless writes still pass and are noted once per path an
/// hour, to find apps that don't send it yet.</summary>
public sealed partial class AppKey(string key, bool require, IClock clock, Action<string>? note = null)
{
    public const string Header = "X-Hub-Key";
    private static readonly TimeSpan NoteEvery = TimeSpan.FromHours(1);
    private readonly byte[] want = Encoding.UTF8.GetBytes(key);
    private readonly ConcurrentDictionary<string, DateTimeOffset> noted = new();

    public bool Required => require;

    /// <summary>The key in path, made (32 random bytes, base64url) when the file is missing or empty.</summary>
    public static string LoadOrCreate(string path)
    {
        if (File.Exists(path) && File.ReadAllText(path).Trim() is { Length: > 0 } k) return k;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var made = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        File.WriteAllText(path, made);
        return made;
    }

    /// <summary>agent: the request's User-Agent (which client wrote: "node", "Python-urllib/3.x"...), for the note.</summary>
    public bool Allows(string method, string path, string? sent, string? agent = null)
    {
        if (HttpMethods.IsGet(method) || HttpMethods.IsHead(method)) return true;
        if (sent is not null && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(sent), want)) return true;
        if (require) return false;
        var what = $"{method.ToUpperInvariant()} {IdInPath().Replace(path, "/{id}")}";   // one note per route, not per hold id
        var who = new string((agent ?? "").Where(c => !char.IsControl(c)).Take(40).ToArray()).Trim();
        if (who.Length > 0) what += $", from {who}";   // and per kind of client
        var now = clock.Now;
        if (!noted.TryGetValue(what, out var last) || now - last >= NoteEvery)
        {
            noted[what] = now;
            note?.Invoke($"an app wrote without the app key: {what} (let through: requireAppKey is false)");
        }
        return true;
    }

    [System.Text.RegularExpressions.GeneratedRegex("/[0-9A-Fa-f]{8,}(?=/|$)")]
    private static partial System.Text.RegularExpressions.Regex IdInPath();

    private static class HttpMethods
    {
        public static bool IsGet(string m) => string.Equals(m, "GET", StringComparison.OrdinalIgnoreCase);
        public static bool IsHead(string m) => string.Equals(m, "HEAD", StringComparison.OrdinalIgnoreCase);
    }
}
