using Hub.Core;

namespace Hub.Core.Tests;

/// <summary>Settings' address change: the ssh shortcut is edited only when `ssh -G` shows a different value, backed up first.</summary>
public sealed class SshFilesTests : IDisposable
{
    private readonly string dir = Directory.CreateTempSubdirectory("hub-ssh-").FullName;
    private readonly FakeClock clock = new();
    private string Cfg => Path.Combine(dir, "config");
    public void Dispose() => Directory.Delete(dir, true);

    private SshFiles Files(string hostname, string user, int exit = 0) => new(dir, new FakeRunner
    {
        Answer = (exe, a) => (exe == "ssh.exe" && a[0] == "-F" ? a[2] : a[0]) == "-G" ? new RunResult(exit, $"user {user}\nhostname {hostname}\nport 22\n", exit == 0 ? "" : "bad config line 3", false) : new RunResult(1, "", "", false),
    }, clock);

    /// <summary>ssh -G as ssh works it out from the config file: the first value of each keyword wins, from any matching Host
    /// block ("*" or the exact name); none: the name itself and the Windows user.</summary>
    private SshFiles Sim(string winUser = "user") => new(dir, new FakeRunner
    {
        Answer = (exe, a) =>
        {
            if (exe == "ssh.exe" && a[0] == "-F") a = a[2..];   // a folder of its own: ssh -F <folder>\config -G
            // ssh-keygen -F <name> -f <file>: the lines of that file for that name (plain or hashed)
            if (a[0] == "-F")
            {
                var found = (File.Exists(a[3]) ? File.ReadAllLines(a[3]) : Array.Empty<string>()).Where(l => Names(l, a[1])).ToList();
                return found.Count > 0 ? new RunResult(0, $"# Host {a[1]} found: line 1\n{string.Join("\n", found)}\n", "", false) : new RunResult(1, "", "", false);
            }
            if (a[0] != "-G") return new RunResult(1, "", "", false);
            string? host = null, user = null, alias = null, ukh = null, hash = null;
            var match = false;
            foreach (var raw in File.Exists(Cfg) ? File.ReadAllLines(Cfg) : Array.Empty<string>())
            {
                var parts = raw.Trim().Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 2 || parts[0].StartsWith('#')) continue;
                var k = parts[0].ToLowerInvariant();
                if (k == "host") { match = parts[1].Split(' ').Any(x => x == "*" || x == a[1]); continue; }
                if (!match) continue;
                if (k == "hostname") host ??= parts[1].Trim();
                if (k == "user") user ??= parts[1].Trim();
                if (k == "hostkeyalias") alias ??= parts[1].Trim();
                if (k == "userknownhostsfile") ukh ??= parts[1].Trim().Replace("~/.ssh/", dir.Replace('\\', '/') + "/");
                if (k == "hashknownhosts") hash ??= parts[1].Trim();
            }
            // like ssh -G: the host name in lower case, the known hosts files with ~ worked out
            var d = dir.Replace('\\', '/');
            return new RunResult(0, $"user {user ?? winUser}\nhostname {(host ?? a[1]).ToLowerInvariant()}\nport 22\n" + (alias is null ? "" : $"hostkeyalias {alias}\n")
                + $"hashknownhosts {hash ?? "no"}\nuserknownhostsfile {ukh ?? $"{d}/known_hosts {d}/known_hosts2"}\n", "", false);
        },
    }, clock);

    /// <summary>Does a known_hosts line name this host (a plain list of names, or a |1|salt|hash entry)?</summary>
    private static bool Names(string line, string name)
    {
        var first = line.Split(' ', 2)[0];
        if (!first.StartsWith("|1|")) return first.Split(',').Contains(name);
        var p = first.Split('|');
        using var mac = new System.Security.Cryptography.HMACSHA1(Convert.FromBase64String(p[2]));
        return Convert.ToBase64String(mac.ComputeHash(System.Text.Encoding.UTF8.GetBytes(name))) == p[3];
    }

    [Fact]
    public async Task OwnFolder_SshReadsItsConfig()
    {
        var runner = new FakeRunner { Answer = (_, _) => new RunResult(0, "user u\nhostname 192.0.2.22\n", "", false) };
        File.WriteAllText(Cfg, "Host bolt\n    HostName 192.0.2.22\n");
        Assert.Null(await new SshFiles(dir, runner, clock).Point("bolt", "192.0.2.22"));
        Assert.Equal(new[] { "-F", Cfg, "-G", "bolt" }, runner.Calls[0].Args);
    }

    [Fact]
    public async Task Point_StaleLinesUnderAlias_AddsTheCurrentKey()
    {
        File.WriteAllText(Cfg, "Host bolt\n    HostName 192.0.2.22\n");
        File.WriteAllText(Known, "192.0.2.22 ssh-ed25519 NEWKEY\nbolt ssh-ed25519 OLDKEY\n");
        Assert.Null(await Sim().Point("bolt", "198.51.100.2"));
        Assert.Equal("192.0.2.22 ssh-ed25519 NEWKEY\nbolt ssh-ed25519 OLDKEY\nbolt ssh-ed25519 NEWKEY\n", File.ReadAllText(Known));
    }

    [Fact]
    public async Task Point_AliasHasTheKey_AddsNothing()
    {
        File.WriteAllText(Cfg, "Host bolt\n    HostName 192.0.2.22\n");
        const string text = "192.0.2.22 ssh-ed25519 KEY\nbolt ssh-ed25519 KEY\n";
        File.WriteAllText(Known, text);
        Assert.Null(await Sim().Point("bolt", "198.51.100.2"));
        Assert.Equal(text, File.ReadAllText(Known));
    }

    [Fact]
    public async Task Point_UserKnownHostsFile_IsTheOneUsed()
    {
        File.WriteAllText(Cfg, "Host bolt\n    HostName 192.0.2.22\n    UserKnownHostsFile ~/.ssh/other_hosts\n");
        var other = Path.Combine(dir, "other_hosts");
        File.WriteAllText(other, "192.0.2.22 ssh-ed25519 KEY\n");
        Assert.Null(await Sim().Point("bolt", "198.51.100.2"));
        Assert.Equal("192.0.2.22 ssh-ed25519 KEY\nbolt ssh-ed25519 KEY\n", File.ReadAllText(other));
        Assert.False(File.Exists(Known));
    }

    [Fact]
    public async Task Point_HashKnownHosts_WritesAHashedLine()
    {
        File.WriteAllText(Cfg, "Host bolt\n    HostName 192.0.2.22\n    HashKnownHosts yes\n");
        File.WriteAllText(Known, "192.0.2.22 ssh-ed25519 KEY\n");
        Assert.Null(await Sim().Point("bolt", "198.51.100.2"));
        var added = File.ReadAllLines(Known)[1];
        Assert.StartsWith("|1|", added);
        Assert.EndsWith(" ssh-ed25519 KEY", added);
        Assert.True(Names(added, "bolt"));
    }

    [Fact]
    public async Task Write_KeepsTheConfigsOwnFileDetails()
    {
        File.WriteAllText(Cfg, "Host bolt\n    HostName 192.0.2.22\n    HostKeyAlias bolt\n");
        var made = new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        File.SetCreationTimeUtc(Cfg, made);   // a replace keeps the file's own details (its permissions too); a rename doesn't
        Assert.Null(await Sim().Point("bolt", "198.51.100.2"));
        Assert.Equal(made, File.GetCreationTimeUtc(Cfg));
    }

    [Fact]
    public async Task Write_WaitsBrieflyWhileTheConfigIsOpen()
    {
        File.WriteAllText(Cfg, "Host bolt\n    HostName 192.0.2.22\n    HostKeyAlias bolt\n");
        var open = new FileStream(Cfg, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);   // like ssh reading it
        _ = Task.Run(async () => { await Task.Delay(300); open.Dispose(); });
        Assert.Null(await Sim().Point("bolt", "198.51.100.2"));
        Assert.Contains("HostName 198.51.100.2", File.ReadAllText(Cfg));
        Assert.Empty(Directory.GetFiles(dir, "*.tmp"));
    }

    private string Known => Path.Combine(dir, "known_hosts");

    /// <summary>A runner that holds the Nth run until Hold is released (to see whether a second edit waits).</summary>
    private sealed class HoldRunner(IRunner inner, int holdAt) : IRunner
    {
        public int Count;
        public readonly TaskCompletionSource Hold = new(), Reached = new();
        public async Task<RunResult> Run(string exe, string[] args, TimeSpan limit)
        {
            if (Interlocked.Increment(ref Count) == holdAt) { Reached.SetResult(); await Hold.Task; }
            return await inner.Run(exe, args, limit);
        }
    }

    private IRunner SimRunner() => (IRunner)typeof(SshFiles).GetField("run", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(Sim())!;

    [Fact]
    public async Task PointAndApply_RunOneAtATime()
    {
        File.WriteAllText(Cfg, "Host bolt\n    HostName 192.0.2.22\n    User bolt\n    HostKeyAlias bolt\n");
        var runner = new HoldRunner(SimRunner(), holdAt: 2);   // Point's check after its write
        var files = new SshFiles(dir, runner, clock);
        var p = files.Point("bolt", "198.51.100.2");
        await runner.Reached.Task;
        var a = files.Apply("bolt", null, "bolt2");
        await Task.Delay(150);
        Assert.Equal(2, runner.Count);                          // Apply waits for Point to finish
        runner.Hold.SetResult();
        Assert.Null(await p);
        Assert.Null(await a);
        Assert.Equal("Host bolt\n    HostName 198.51.100.2\n    User bolt2\n    HostKeyAlias bolt\n", File.ReadAllText(Cfg));
    }

    [Fact]
    public async Task Apply_NoAddress_KeepsHostName()
    {
        File.WriteAllText(Cfg, "Host bolt\n    HostName 198.51.100.2\n    User bolt\n");
        Assert.Null(await Sim().Apply("bolt", null, "bolt2"));
        Assert.Equal("Host bolt\n    HostName 198.51.100.2\n    User bolt2\n", File.ReadAllText(Cfg));
    }

    [Fact]
    public async Task Point_HostNameWithCapitals_Works()
    {
        File.WriteAllText(Cfg, "Host bolt\n    HostName 192.0.2.22\n    HostKeyAlias bolt\n");
        Assert.Null(await Sim().Point("bolt", "Bolt.LAN"));
        Assert.Contains("HostName Bolt.LAN", File.ReadAllText(Cfg));
        var backups = Directory.GetFiles(dir, "config.hub-backup-*").Length;
        Assert.Null(await Sim().Point("bolt", "Bolt.LAN"));     // already there: nothing written
        Assert.Equal(backups, Directory.GetFiles(dir, "config.hub-backup-*").Length);
    }

    [Fact]
    public async Task FailedEdit_Retried_NoDuplicateBackups()
    {
        const string text = "Host *\n    HostName 192.0.2.22\nHost bolt\n    User bolt\n";
        File.WriteAllText(Cfg, text);
        Assert.NotNull(await Sim().Point("bolt", "198.51.100.2"));
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.NotNull(await Sim().Point("bolt", "198.51.100.2"));
        Assert.Single(Directory.GetFiles(dir, "config.hub-backup-*"));
        Assert.Equal(text, File.ReadAllText(Cfg));
    }

    [Fact]
    public async Task Point_SameAddress_WritesNothing()
    {
        const string text = "Host bolt\n    HostName 192.0.2.22\n    HostKeyAlias bolt\n";
        File.WriteAllText(Cfg, text);
        Assert.Null(await Sim().Point("bolt", "192.0.2.22"));
        Assert.Equal(text, File.ReadAllText(Cfg));
        Assert.Single(Directory.GetFiles(dir));
    }

    [Fact]
    public async Task Point_EditsHostName_KeepsExistingAlias()
    {
        // the alias sits in a second block naming the same system (Review Focus 3)
        const string text = "Host bolt 192.0.2.22\n    HostName 192.0.2.22\n    User bolt\nHost bolt\n    HostKeyAlias 192.0.2.21\n";
        File.WriteAllText(Cfg, text);
        Assert.Null(await Sim().Point("bolt", "198.51.100.2"));
        Assert.Equal(text.Replace("HostName 192.0.2.22", "HostName 198.51.100.2"), File.ReadAllText(Cfg));
        Assert.False(File.Exists(Known));
    }

    [Fact]
    public async Task Point_NoAlias_AddsAlias_CopiesKnownHost()
    {
        File.WriteAllText(Cfg, "Host bolt\n    HostName 192.0.2.22\n    User bolt\n");
        File.WriteAllText(Known, "192.0.2.22 ssh-ed25519 AAAAC3Nza\n");
        Assert.Null(await Sim().Point("bolt", "198.51.100.2"));
        Assert.Equal("Host bolt\n    HostName 198.51.100.2\n    HostKeyAlias bolt\n    User bolt\n", File.ReadAllText(Cfg));
        Assert.Equal("192.0.2.22 ssh-ed25519 AAAAC3Nza\nbolt ssh-ed25519 AAAAC3Nza\n", File.ReadAllText(Known));
    }

    [Fact]
    public async Task Point_FailedLook_WritesNothing()
    {
        const string text = "Host bolt\n    HostName 192.0.2.22\n";
        File.WriteAllText(Cfg, text);
        Assert.Contains("bad config line 3", await Files("x", "y", exit: 255).Point("bolt", "198.51.100.2"));
        Assert.Equal(text, File.ReadAllText(Cfg));
    }

    [Fact]
    public async Task Write_IsAtomic()
    {
        File.WriteAllText(Cfg, "Host bolt\n    HostName 192.0.2.22\n    HostKeyAlias bolt\n");
        Assert.Null(await Sim().Point("bolt", "198.51.100.2"));
        Assert.Null(await Sim().Apply("bolt", "192.0.2.80", "bolt"));
        Assert.Empty(Directory.GetFiles(dir, "*.tmp"));
        Assert.Equal("Host bolt\n    HostName 192.0.2.80\n    User bolt\n    HostKeyAlias bolt\n", File.ReadAllText(Cfg));
    }

    [Fact]
    public async Task SshFiles_Apply_EditSshDoesNotSee_IsPutBackAndSaid()
    {
        // a "Host *" (or an Include) earlier in the file wins, so the edit would change nothing
        const string text = "Host *\n    HostName 192.0.2.22\nHost bolt\n    User bolt\n";
        File.WriteAllText(Cfg, text);
        var err = await Sim().Apply("bolt", "192.0.2.80", "bolt");
        Assert.Equal("ssh still reaches bolt at 192.0.2.22 after the edit - an earlier Host * or Include line in this PC's ssh config wins; the config is left as it was", err);
        Assert.Equal(text, File.ReadAllText(Cfg));
    }

    [Fact]
    public async Task SshFiles_Apply_KeepsTheNewestFiveBackups()
    {
        File.WriteAllText(Cfg, "Host bolt\n    HostName 192.0.2.22\n    User bolt\n");
        for (var i = 1; i <= 6; i++) File.WriteAllText(Path.Combine(dir, $"config.hub-backup-202612{i:00}-080000"), "old " + i);
        File.WriteAllText(Path.Combine(dir, "config.mine-backup"), "the user's own");
        Assert.Null(await Sim().Apply("bolt", "192.0.2.80", "bolt"));
        Assert.Equal(new[] { "config.hub-backup-20261203-080000", "config.hub-backup-20261204-080000", "config.hub-backup-20261205-080000",
            "config.hub-backup-20261206-080000", "config.hub-backup-20261213-080000" },
            Directory.GetFiles(dir, "config.hub-backup-*").Select(Path.GetFileName).Order(StringComparer.Ordinal).ToArray());
        Assert.True(File.Exists(Path.Combine(dir, "config.mine-backup")));
    }

    [Fact]
    public async Task SshFiles_Apply_BacksUpAndEdits()
    {
        const string text = "Host bolt\n    HostName 192.0.2.22\n    User bolt\n";
        File.WriteAllText(Cfg, text);
        Assert.Null(await Sim().Apply("bolt", "192.0.2.22", "bolt"));   // same values: nothing written
        Assert.Equal(text, File.ReadAllText(Cfg));
        Assert.Single(Directory.GetFiles(dir));
        Assert.Null(await Sim().Apply("bolt", "192.0.2.80", "bolt"));
        Assert.Equal(text.Replace("192.0.2.22\n", "192.0.2.80\n"), File.ReadAllText(Cfg));
        Assert.Equal(text, File.ReadAllText(Path.Combine(dir, "config.hub-backup-20261213-080000")));
        var err = await Files("x", "y", exit: 255).Apply("bolt", "192.0.2.81", "bolt");
        Assert.Contains("bad config line 3", err);
        Assert.Contains("192.0.2.80", File.ReadAllText(Cfg));   // left alone
    }

    [Fact]
    public async Task SshFiles_NewKey_NoConfigYet_Appends()
    {
        // ssh -G on an unknown name answers the name itself and the Windows user - which says nothing about the Linux user:
        // it is written all the same (12-17).
        Assert.Null(await Sim().Apply("lab3", "192.0.2.30", "user"));
        Assert.Equal("# added by GPU control hub 2026-12-13\nHost lab3\n    HostName 192.0.2.30\n    User user\n", File.ReadAllText(Cfg));
    }

    [Fact]
    public void SshFiles_PublicKey_PrefersEd25519()
    {
        Assert.Null(Files("a", "b").PublicKey());
        File.WriteAllText(Path.Combine(dir, "id_rsa.pub"), "ssh-rsa BBB x\n");
        File.WriteAllText(Path.Combine(dir, "id_ed25519.pub"), "ssh-ed25519 AAA y\n");
        Assert.Equal("ssh-ed25519 AAA y", Files("a", "b").PublicKey());
    }
    [Fact]
    public async Task Point_ANewSystem_GetsItsLinuxUser()
    {
        // a system added through the API has no shortcut yet: the route keeper's first move writes its user too
        Assert.Null(await Sim(winUser: "winuser").Point("lab3", "192.0.2.30", "lab"));
        var cfg = File.ReadAllText(Cfg);
        Assert.Contains("Host lab3\n", cfg);
        Assert.Contains("    User lab\n", cfg);
    }

    [Fact]
    public async Task Point_ANewSystem_AliasGetsTheKeyTrustedAtItsAddress()
    {
        // a system added through the API: no shortcut yet, but this PC already trusts its key at the address it is moved
        // to (someone ssh'd to the address once). The new HostKeyAlias must carry that key, or `ssh lab3` fails.
        File.WriteAllText(Known, "192.0.2.30 ssh-ed25519 AAAAC3Nzb\n");
        Assert.Null(await Sim(winUser: "winuser").Point("lab3", "192.0.2.30", "lab"));
        Assert.Contains("    HostKeyAlias lab3\n", File.ReadAllText(Cfg));
        Assert.Equal("192.0.2.30 ssh-ed25519 AAAAC3Nzb\nlab3 ssh-ed25519 AAAAC3Nzb\n", File.ReadAllText(Known));
    }

    [Fact]
    public async Task Point_ANewSystem_WritesItsUser_EvenWhenSshShowsTheSameName()
    {
        // Windows ssh -G shows the Windows user in lower case ("lab"), but logs in as "Lab": with no User line in the
        // block the Linux user must still be written, or ssh is refused.
        Assert.Null(await Sim(winUser: "lab").Point("lab3", "192.0.2.30", "lab"));
        Assert.Contains("    User lab\n", File.ReadAllText(Cfg));
    }

    [Fact]
    public async Task Apply_NoUserLine_WritesTheUser_EvenWhenSshShowsTheSameName()
    {
        File.WriteAllText(Cfg, "Host lab4\n    HostName 192.0.2.40\n");
        Assert.Null(await Sim(winUser: "lab").Apply("lab4", "192.0.2.40", "lab"));
        Assert.Contains("    User lab\n", File.ReadAllText(Cfg));
    }

    [Fact]
    public async Task Point_SameUser_LeavesTheUserLine()
    {
        File.WriteAllText(Cfg, "Host bolt\n    HostName 192.0.2.22\n    User bolt\n    HostKeyAlias bolt\n");
        Assert.Null(await Sim().Point("bolt", "198.51.100.2", "bolt"));
        Assert.Equal("Host bolt\n    HostName 198.51.100.2\n    User bolt\n    HostKeyAlias bolt\n", File.ReadAllText(Cfg));
    }

    [Fact]
    public async Task Point_AnEarlierHostStarWins_NoRewriteUntilTheConfigChanges()
    {
        // the route keeper tries again every minute: with the config as it was, the answer is the same - don't write it again
        const string text = "Host *\n    HostName 192.0.2.22\nHost bolt\n    User bolt\n";
        File.WriteAllText(Cfg, text);
        var ssh = Sim();
        var err = await ssh.Point("bolt", "192.0.2.80");
        Assert.Contains("wins", err);
        var at = File.GetLastWriteTimeUtc(Cfg);
        var backups = Directory.GetFiles(dir, "config.hub-backup-*").Length;
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(err, await ssh.Point("bolt", "192.0.2.80"));
        Assert.Equal(at, File.GetLastWriteTimeUtc(Cfg));
        Assert.Equal(backups, Directory.GetFiles(dir, "config.hub-backup-*").Length);
        // the user fixes the config: the next try writes again
        File.WriteAllText(Cfg, "Host bolt\n    HostName 192.0.2.22\n    User bolt\n");
        File.SetLastWriteTimeUtc(Cfg, at.AddMinutes(5));
        Assert.Null(await ssh.Point("bolt", "192.0.2.80"));
    }
}
