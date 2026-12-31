namespace Hub.Core;

/// <summary>This PC's ssh files (%USERPROFILE%\.ssh): its public key for the setup command, and the shortcut edit when
/// a system's address changes in Settings. Writes only when `ssh -G key` shows a different value; backs up first (the newest
/// five backups are kept); asks `ssh -G` again after and puts the file back when ssh doesn't see the edit. Point: the route
/// keeper moves a shortcut to another of the system's addresses (cable, Ethernet, Wi-Fi).</summary>
public sealed class SshFiles : IShortcut
{
    private readonly string folder;
    private readonly IRunner run;
    private readonly IClock clock;

    public SshFiles(string folder, IRunner run, IClock clock)
    {
        this.folder = folder; this.run = run; this.clock = clock;
        own = !string.Equals(Path.GetFullPath(folder).TrimEnd('\\', '/'), Path.GetFullPath(DefaultFolder).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>A folder other than this PC's .ssh (a test copy's): ssh is told to read its config (-F).</summary>
    private readonly bool own;

    public static string DefaultFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh");

    public string? PublicKey()
    {
        foreach (var f in new[] { "id_ed25519.pub", "id_ecdsa.pub", "id_rsa.pub" })
        {
            var p = Path.Combine(folder, f);
            if (File.Exists(p) && File.ReadLines(p).FirstOrDefault()?.Trim() is { Length: > 0 } line) return line;
        }
        return null;
    }

    /// <summary>Null when done (or nothing to do), else what went wrong.</summary>
    public const int BackupsKept = 5;

    /// <summary>One edit at a time: the window (Apply) and the route keeper (Point) both edit the config.</summary>
    private readonly SemaphoreSlim one = new(1, 1);

    /// <summary>ssh -G gives host names in lower case.</summary>
    private static bool SameHost(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    /// <summary>address null: the HostName stays where it is (only the user changes).</summary>
    public async Task<string?> Apply(string key, string? address, string user)
    {
        await one.WaitAsync();
        try
        {
            var before = await Look(key);
            if (before.Error is not null) return before.Error;
            address ??= before.Host ?? key;
            if (SameHost(before.Host, address) && before.User == user && UserWritten(key)) return null;
            return await Write(key, address, user, before.User == user && UserWritten(key) ? null : user, null);
        }
        finally { one.Release(); }
    }

    /// <summary>Moves the shortcut's HostName to address (the User stays). With no HostKeyAlias yet, one named after the
    /// key is added and the known_hosts lines of the old address and of the new one are copied under the key, so ssh keeps
    /// trusting the system at its new address (a system added through the API: only the new address has any). Null when
    /// done (or nothing to do), else what went wrong.</summary>
    public async Task<string?> Point(string key, string address, string? user = null)
    {
        await one.WaitAsync();
        try
        {
            // the same move refused because an earlier Host * or Include wins: refused again until the config changes
            // (the route keeper tries every minute; each try would write the config and put it back)
            var stamp = ConfigStamp();
            if (refused.TryGetValue(key, out var r) && r.Address == address && r.User == user && r.Stamp == stamp) return r.Why;
            var before = await Look(key);
            if (before.Error is not null) return before.Error;
            var newUser = string.IsNullOrWhiteSpace(user) || (before.User == user && UserWritten(key)) ? null : user;
            if (SameHost(before.Host, address) && newUser is null) return null;
            string? alias = null;
            if (before.Alias is null && !SameHost(before.Host, address))
            {
                alias = key;
                if (await CopyKnownHost(before.Host!, key, before.Known, before.Hash) is { } bad) return bad;
                // A system with no shortcut yet has no old address (ssh -G answers its key name): the key this PC already
                // trusts at the new address goes under the alias too, or `ssh key` fails at once.
                if (await CopyKnownHost(address, key, before.Known, before.Hash) is { } bad2) return bad2;
            }
            var why = await Write(key, address, newUser ?? before.User ?? "", newUser, alias);
            if (why is not null && why.Contains(WinsText, StringComparison.Ordinal)) refused[key] = (address, user, ConfigStamp(), why);
            else refused.Remove(key);
            return why;
        }
        finally { one.Release(); }
    }

    private const string WinsText = "an earlier Host * or Include line";
    private readonly Dictionary<string, (string Address, string? User, string Stamp, string Why)> refused = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The config file's last write time and length: changes when anyone edits it.</summary>
    private string ConfigStamp()
    {
        var f = new FileInfo(Path.Combine(folder, "config"));
        return f.Exists ? $"{f.LastWriteTimeUtc.Ticks}/{f.Length}" : "none";
    }

    private async Task<string?> Write(string key, string address, string user, string? newUser, string? alias)
    {
        var cfg = Path.Combine(folder, "config");
        bool had;
        string text;
        try
        {
            had = File.Exists(cfg);
            text = had ? File.ReadAllText(cfg) : "";
            if (had) Backup(cfg, text);
            Directory.CreateDirectory(folder);
            await WriteAtomic(cfg, SshConfig.Set(text, key, address, newUser, DateOnly.FromDateTime(clock.Now.DateTime), alias));
            PruneBackups();
        }
        catch (Exception e) { return "couldn't write the ssh config: " + e.Message; }
        var after = await Look(key);
        if (after.Error is null && SameHost(after.Host, address) && after.User == user) return null;
        try { if (had) await WriteAtomic(cfg, text); else File.Delete(cfg); }   // the edit changed nothing ssh uses: put it back
        catch (Exception e) { return "couldn't put the ssh config back: " + e.Message; }
        return after.Error is not null ? after.Error + " - the config is left as it was"
            : $"ssh still reaches {key} at {after.Host} after the edit - {WinsText} in this PC's ssh config wins; the config is left as it was";
    }

    /// <summary>A backup before an edit, unless the newest backup already holds this text (a retried edit keeps older ones).</summary>
    private void Backup(string cfg, string text)
    {
        var newest = Directory.GetFiles(folder, "config.hub-backup-*").OrderByDescending(Path.GetFileName, StringComparer.Ordinal).FirstOrDefault();
        if (newest is not null && File.ReadAllText(newest) == text) return;
        File.Copy(cfg, cfg + ".hub-backup-" + clock.Now.ToString("yyyyMMdd-HHmmss"), overwrite: true);
    }

    /// <summary>Is key's Linux user really in the config? ssh -G shows the Windows user in lower case when no User line is
    /// written (12-17: the shortcut looked right, ssh logged in with the Windows name's capitals and was refused).</summary>
    private bool UserWritten(string key)
    {
        var cfg = Path.Combine(folder, "config");
        try { return File.Exists(cfg) && SshConfig.HasUser(File.ReadAllText(cfg), key); } catch (IOException) { return false; }
    }

    /// <summary>A temp file of its own, then a replace, so ssh never reads a half-written config. A replace keeps the
    /// config's own permissions (Windows OpenSSH refuses a config others may write); while ssh has the file open, tried
    /// again for up to 2 s.</summary>
    private static async Task WriteAtomic(string path, string text)
    {
        var tmp = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            await File.WriteAllTextAsync(tmp, text);
            for (var i = 0; ; i++)
            {
                try
                {
                    if (File.Exists(path)) File.Replace(tmp, path, null, ignoreMetadataErrors: true);
                    else File.Move(tmp, path);
                    return;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException && i < 20) { await Task.Delay(100); }
            }
        }
        finally { if (File.Exists(tmp)) try { File.Delete(tmp); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
    }

    /// <summary>name's known_hosts keys (from `ssh-keygen -F`, in every known hosts file ssh reads) copied under alias,
    /// except keys alias already has; added to ssh's first known hosts file, hashed when ssh hashes them.</summary>
    private async Task<string?> CopyKnownHost(string name, string alias, IReadOnlyList<string> known, bool hash)
    {
        async Task<List<string>> Find(string n)
        {
            var all = new List<string>();
            foreach (var f in known.Where(File.Exists))
            {
                var r = await run.Run("ssh-keygen.exe", new[] { "-F", n, "-f", f }, TimeSpan.FromSeconds(5));
                if (r.TimedOut || r.ExitCode != 0) continue;
                all.AddRange(r.StdOut.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith('#') && !l.StartsWith('@')));
            }
            return all;
        }
        // "ssh-ed25519 AAAA... comment" -> "ssh-ed25519 AAAA..." (the key, whatever the name field)
        static string Key(string rest) => string.Join(' ', rest.Split(' ', StringSplitOptions.RemoveEmptyEntries).Take(2));
        var mine = (await Find(alias)).Select(l => l.Split(' ', 2)).Where(p => p.Length == 2).Select(p => Key(p[1])).ToHashSet();
        var add = (await Find(name)).Select(l => l.Split(' ', 2)).Where(p => p.Length == 2).Select(p => p[1])
            .Where(rest => !mine.Contains(Key(rest))).DistinctBy(Key).ToList();
        if (add.Count == 0) return null;
        var file = known[0];
        try
        {
            var lead = File.Exists(file) && new FileInfo(file).Length > 0 && !File.ReadAllText(file).EndsWith('\n') ? "\n" : "";
            File.AppendAllText(file, lead + string.Join("\n", add.Select(rest => (hash ? Hashed(alias) : alias) + " " + rest)) + "\n");
            return null;
        }
        catch (Exception e) { return "couldn't add the host key under " + alias + ": " + e.Message; }
    }

    /// <summary>A hashed known_hosts name, as ssh writes it with HashKnownHosts yes: |1|salt|HMAC-SHA1(salt, name).</summary>
    private static string Hashed(string name)
    {
        var salt = System.Security.Cryptography.RandomNumberGenerator.GetBytes(20);
        using var mac = new System.Security.Cryptography.HMACSHA1(salt);
        return $"|1|{Convert.ToBase64String(salt)}|{Convert.ToBase64String(mac.ComputeHash(System.Text.Encoding.UTF8.GetBytes(name)))}";
    }

    private sealed record Seen(string? Host, string? User, string? Alias, IReadOnlyList<string> Known, bool Hash, string? Error);

    /// <summary>ssh -G's hostname, user, host key alias and known hosts files for a name, or what went wrong.</summary>
    private async Task<Seen> Look(string key)
    {
        var g = await run.Run("ssh.exe", own ? new[] { "-F", Path.Combine(folder, "config"), "-G", key } : new[] { "-G", key }, TimeSpan.FromSeconds(5));
        if (g.TimedOut || g.ExitCode != 0)
            return new(null, null, null, Array.Empty<string>(), false,
                "ssh -G failed: " + (g.StdErr.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0) ?? $"exit {g.ExitCode}"));
        string? Val(string name) => g.StdOut.Split('\n').Select(l => l.Trim())
            .FirstOrDefault(l => l.StartsWith(name + " ", StringComparison.Ordinal))?[(name.Length + 1)..].Trim();
        var known = (Val("userknownhostsfile") ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(LocalPath).ToList();
        if (known.Count == 0) known.Add(Path.Combine(folder, "known_hosts"));
        return new(Val("hostname"), Val("user"), Val("hostkeyalias"), known, Val("hashknownhosts") == "yes", null);
    }

    /// <summary>A path as ssh -G prints it: "~/x" (home), "/c/x" (Git's ssh) or "C:\x".</summary>
    private string LocalPath(string p) =>
        p.StartsWith("~/") ? Path.Combine(Path.GetDirectoryName(folder) ?? folder, p[2..])
        : p.Length > 2 && p[0] == '/' && char.IsLetter(p[1]) && p[2] == '/' ? $"{char.ToUpperInvariant(p[1])}:{p[2..]}"
        : p;

    /// <summary>Only the hub's own backups (config.hub-backup-yyyyMMdd-HHmmss), newest five kept; the names sort by time.</summary>
    private void PruneBackups()
    {
        foreach (var old in Directory.GetFiles(folder, "config.hub-backup-*").OrderByDescending(Path.GetFileName, StringComparer.Ordinal).Skip(BackupsKept))
            try { File.Delete(old); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}
