using System.Text.RegularExpressions;

namespace Hub.Core;

/// <summary>Edits the ssh config's shortcut for one system (Host &lt;key&gt;), so every app's `ssh key` follows an address
/// change. Only the first block naming the key changes; comments, other blocks and line endings stay.</summary>
public static class SshConfig
{
    private static readonly Regex HostLine = new(@"^\s*host[\s=]+(.*)$", RegexOptions.IgnoreCase);
    private static readonly Regex MatchLine = new(@"^\s*match[\s=]", RegexOptions.IgnoreCase);
    private static readonly Regex HostNameLine = new(@"^(\s*)hostname[\s=]", RegexOptions.IgnoreCase);
    private static readonly Regex UserLine = new(@"^(\s*)user[\s=]", RegexOptions.IgnoreCase);
    private static readonly Regex AliasLine = new(@"^\s*hostkeyalias[\s=]", RegexOptions.IgnoreCase);

    /// <summary>user null: the User line is left as it is. hostKeyAlias: added after HostName when the block has none.</summary>
    /// <summary>Does key's own Host block name a User? (ssh -G shows a user either way - the Windows one, in lower case,
    /// when there is none - so only the file tells whether the Linux user is really written.)</summary>
    public static bool HasUser(string text, string key)
    {
        var lines = text.Replace("\r\n", "\n").Split('\n').ToList();
        var start = lines.FindIndex(l => HostLine.Match(l) is { Success: true } h &&
            h.Groups[1].Value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Any(n => string.Equals(n.Trim('"'), key, StringComparison.OrdinalIgnoreCase)));
        if (start < 0) return false;
        var end = lines.FindIndex(start + 1, l => HostLine.IsMatch(l) || MatchLine.IsMatch(l));
        if (end < 0) end = lines.Count;
        return lines.Skip(start + 1).Take(end - start - 1).Any(l => UserLine.IsMatch(l));
    }

    public static string Set(string text, string key, string address, string? user, DateOnly? today = null, string? hostKeyAlias = null)
    {
        var nl = text.Contains("\r\n") ? "\r\n" : "\n";
        var lines = text.Split(nl).ToList();
        var start = lines.FindIndex(l => HostLine.Match(l) is { Success: true } h &&
            h.Groups[1].Value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Any(n => string.Equals(n.Trim('"'), key, StringComparison.OrdinalIgnoreCase)));
        if (start < 0)
        {
            var add = $"# added by GPU control hub {(today ?? DateOnly.FromDateTime(DateTime.Today)):yyyy-MM-dd}{nl}Host {key}{nl}    HostName {address}{nl}" +
                      (hostKeyAlias is null ? "" : $"    HostKeyAlias {hostKeyAlias}{nl}") +
                      (user is null ? "" : $"    User {user}{nl}");
            return text + (text.Length > 0 && !text.EndsWith(nl) ? nl : "") + add;
        }
        var end = lines.FindIndex(start + 1, l => HostLine.IsMatch(l) || MatchLine.IsMatch(l));
        if (end < 0) end = lines.Count;
        var hn = lines.FindIndex(start + 1, end - start - 1, l => HostNameLine.IsMatch(l));
        if (hn >= 0) lines[hn] = HostNameLine.Match(lines[hn]).Groups[1].Value + "HostName " + address;
        else { hn = start + 1; lines.Insert(hn, "    HostName " + address); end++; }
        if (hostKeyAlias is not null && lines.FindIndex(start + 1, end - start - 1, l => AliasLine.IsMatch(l)) < 0)
        {
            lines.Insert(hn + 1, HostNameLine.Match(lines[hn]).Groups[1].Value + "HostKeyAlias " + hostKeyAlias);
            end++;
        }
        if (user is not null)
        {
            var u = lines.FindIndex(start + 1, end - start - 1, l => UserLine.IsMatch(l));
            if (u >= 0) lines[u] = UserLine.Match(lines[u]).Groups[1].Value + "User " + user;
            else lines.Insert(hn + 1, "    User " + user);
        }
        return string.Join(nl, lines);
    }
}
