using Hub.Core;

namespace Hub.Core.Tests;

/// <summary>Settings: add, edit (address, user) and remove systems; a new system gets the command to run on it so the hub
/// can reach it with ssh and set it up.</summary>
public class SystemsTests
{
    private readonly FakeClock clock = new();
    private HubRules New() => new(clock, T.Seeded());
    private static readonly SystemInfo Lab = new("lab3", "Lab 3", "192.0.2.30", "user");

    [Fact]
    public void SaveSystem_Validates()
    {
        var h = New();
        Assert.Equal((true, (string?)null), h.SaveSystem(Lab, isNew: true));
        Assert.Contains(new Machine("lab3"), h.Snapshot().Machines());
        foreach (var bad in new[]
        {
            Lab with { Key = "pc" }, Lab with { Key = "Bad Key" }, Lab with { Key = new string('a', 21) }, Lab with { Key = "" },
            Lab with { Name = "" }, Lab with { Name = new string('n', 31) },
            Lab with { Key = "lab4", Address = "" }, Lab with { Key = "lab4", Address = "192.0.2.1; rm" },
            Lab with { Key = "lab4", User = "User" }, Lab with { Key = "lab4", User = "" },
        })
        {
            var r = h.SaveSystem(bad, isNew: true);
            Assert.False(r.Ok, bad.ToString());
            Assert.False(string.IsNullOrWhiteSpace(r.Why));
        }
        Assert.False(h.SaveSystem(Lab with { Name = "again" }, isNew: true).Ok);           // the key exists
        Assert.False(h.SaveSystem(Lab with { Key = "nope" }, isNew: false).Ok);            // edit of an unknown system
        Assert.True(h.SaveSystem(new SystemInfo("atlas", "Atlas 1", "192.0.2.99", "user"), isNew: false).Ok);
        Assert.Equal(("Atlas 1", "192.0.2.99"), (h.Snapshot().NameOf(M.Atlas), h.Snapshot().Systems.Single(s => s.Key == "atlas").Address));
        Assert.True(h.SaveSystem(new SystemInfo("atlas", "Atlas 1", "fe80::1", "user"), isNew: false).Ok);   // IPv6 is an address too
    }

    [Fact]
    public void RemoveSystem_RefusedWhileHeld_DropsIgnored()
    {
        var h = New();
        h.Ignore(M.Bolt, "python");
        var g = h.Ask(T.Ask("Alpha", M.Bolt));
        var r = h.RemoveSystem("bolt");
        Assert.False(r.Ok);
        Assert.Contains("Alpha", r.Why);
        h.Done(g.Id!);
        h.Reserve("Bravo", M.Bolt, 10, byUser: true);
        Assert.False(h.RemoveSystem("bolt").Ok);
        h.CancelReserve(M.Bolt, null);
        Assert.Equal((true, (string?)null), h.RemoveSystem("bolt"));
        var d = h.Snapshot();
        Assert.DoesNotContain(M.Bolt, d.Machines());
        Assert.False(d.Ignored.ContainsKey(M.Bolt));
        Assert.False(h.RemoveSystem("pc").Ok);
        Assert.False(h.RemoveSystem("mars").Ok);
    }

    // A config with a one-name block, then a several-name block for the same key (a shape real configs have).
    private const string Config =
        "# top comment\r\n" +
        "Host bolt 192.0.2.22\r\n    HostName 192.0.2.22\r\n    User bolt\r\n" +
        "# a comment about atlas\r\n" +
        "Host atlas\r\n    HostName 192.0.2.26\r\n" +
        "Host atlas 192.0.2.25 192.0.2.26\r\n    HostKeyAlias 192.0.2.25\r\n    User user\r\n    # inner comment\r\n    AddressFamily inet\r\n";

    [Fact]
    public void SshConfig_EditsOnlyTheKeysFirstBlock()
    {
        Assert.Equal(Config.Replace("Host atlas\r\n    HostName 192.0.2.26\r\n", "Host atlas\r\n    HostName 192.0.2.29\r\n"),
            SshConfig.Set(Config, "atlas", "192.0.2.29", null));
        Assert.Equal(Config.Replace("Host atlas\r\n    HostName 192.0.2.26\r\n", "Host atlas\r\n    HostName 192.0.2.26\r\n    User root\r\n"),
            SshConfig.Set(Config, "atlas", "192.0.2.26", "root"));
        Assert.Equal(Config.Replace("    User bolt\r\n", "    User ops2\r\n"), SshConfig.Set(Config, "bolt", "192.0.2.22", "ops2"));
        var lf = Config.Replace("\r\n", "\n");
        Assert.Equal(lf.Replace("HostName 192.0.2.22\n", "HostName 192.0.2.80\n"), SshConfig.Set(lf, "bolt", "192.0.2.80", null));
    }

    [Fact]
    public void SshConfig_NewKey_Appends()
    {
        var today = new DateOnly(2026, 12, 13);
        Assert.Equal(Config + "# added by GPU control hub 2026-12-13\r\nHost lab3\r\n    HostName 192.0.2.30\r\n    User user\r\n",
            SshConfig.Set(Config, "lab3", "192.0.2.30", "user", today));
        Assert.Equal("a\n# added by GPU control hub 2026-12-13\nHost lab3\n    HostName 192.0.2.30\n", SshConfig.Set("a", "lab3", "192.0.2.30", null, today));
    }

    [Fact]
    public void SetupCommand_Exact()
    {
        // re-run safe: the key line only once, apt lists fresh, the sudoers line checked before it is installed
        Assert.Equal("sudo apt-get update && sudo apt-get install -y openssh-server && mkdir -p ~/.ssh && chmod 700 ~/.ssh && (grep -qxF 'ssh-ed25519 AAAA test' ~/.ssh/authorized_keys 2>/dev/null || echo 'ssh-ed25519 AAAA test' >> ~/.ssh/authorized_keys) && chmod 600 ~/.ssh/authorized_keys && t=$(mktemp) && echo \"$USER ALL=(root) NOPASSWD: /usr/bin/cat /sys/class/powercap/intel-rapl\\:0/energy_uj\" > \"$t\" && sudo visudo -cf \"$t\" && sudo install -m 440 -o root -g root \"$t\" /etc/sudoers.d/control-hub-energy && rm -f \"$t\" && sudo loginctl enable-linger $USER && echo READY",
            SystemSetup.Command("ssh-ed25519 AAAA test"));
        Assert.Throws<ArgumentException>(() => SystemSetup.Command("ssh-ed25519 AAAA 'x"));
    }

    [Fact]
    public void ParseCheck_ChangedHostKey_SaysSoNotTheBanner()
    {
        const string err = "@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@\n@    WARNING: REMOTE HOST IDENTIFICATION HAS CHANGED!     @\n" +
            "@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@\nIT IS POSSIBLE THAT SOMEONE IS DOING SOMETHING NASTY!\n" +
            "Offending ED25519 key in C:\\\\Users\\\\x/.ssh/known_hosts:3\n  remove with:\n  ssh-keygen -f \"C:\\\\Users\\\\x/.ssh/known_hosts\" -R \"192.0.2.30\"\n" +
            "Host key for 192.0.2.30 has changed and you have requested strict checking.\nHost key verification failed.\n";
        var c = SystemSetup.ParseCheck(new RunResult(255, "", err, false));
        Assert.False(c.Reached);
        Assert.Equal("can't connect: this system's ssh key changed since this PC last connected (a reinstall changes it) - if you expect that, run on this PC: ssh-keygen -R 192.0.2.30",
            Assert.Single(c.Problems));
    }

    [Fact]
    public void ParseCheck_OtherSshBanner_ShowsTheFirstPlainLine()
    {
        const string err = "@@@@@@@@@@@@@@@@@@@@\n@ WARNING: UNPROTECTED PRIVATE KEY FILE! @\n@@@@@@@@@@@@@@@@@@@@\nPermissions 0644 for 'id_ed25519' are too open.\n";
        Assert.Equal("can't connect: Permissions 0644 for 'id_ed25519' are too open.", Assert.Single(SystemSetup.ParseCheck(new RunResult(255, "", err, false)).Problems));
    }

    [Fact]
    public void SaveSystem_RefusesALeadingDash()
    {
        // ssh would read a leading dash as an option
        var h = New();
        foreach (var bad in new[] { Lab with { Key = "-lab" }, Lab with { Address = "-lab3.local" }, Lab with { Address = "-v" } })
            Assert.False(h.SaveSystem(bad, isNew: true).Ok, bad.ToString());
        Assert.True(h.SaveSystem(Lab with { Key = "lab-3", Address = "lab-3.local" }, isNew: true).Ok);
    }

    [Fact]
    public void ParseCheck_ReportsWhatIsMissing()
    {
        Assert.Contains("sudo -n cat /sys/class/powercap/intel-rapl:0/energy_uj", SystemSetup.CheckCommand);   // what the look reads
        Assert.Contains("sudo -n cat /sys/class/powercap/intel-rapl:0/energy_uj", Sampler.LinuxLook);
        var missing = SystemSetup.ParseCheck(new RunResult(0, "gpu=NVIDIA RTX 4000 Ada, 20475 MiB\nenergy=no\nLinger=no\n", "", false));
        Assert.Equal((true, "NVIDIA RTX 4000 Ada, 20475 MiB", false, false), (missing.Reached, missing.Gpu, missing.Energy, missing.Linger));
        Assert.Equal(2, missing.Problems.Count);
        Assert.Contains(missing.Problems, p => p.Contains("power") && p.Contains("setup command"));
        Assert.Contains(missing.Problems, p => p.Contains("logged out") && p.Contains("setup command"));
        var fine = SystemSetup.ParseCheck(new RunResult(0, "gpu=NVIDIA RTX 4000 Ada, 20475 MiB\nenergy=ok\nLinger=yes\n", "", false));
        Assert.Empty(fine.Problems);
        var noGpu = SystemSetup.ParseCheck(new RunResult(0, "gpu=none\nenergy=ok\nLinger=yes\n", "", false));
        Assert.Null(noGpu.Gpu);
        Assert.Single(noGpu.Problems, p => p.Contains("graphics card"));
        var down = SystemSetup.ParseCheck(new RunResult(255, "", "ssh: connect to host 192.0.2.30 port 22: Connection timed out\n", false));
        Assert.False(down.Reached);
        Assert.Equal("can't connect: ssh: connect to host 192.0.2.30 port 22: Connection timed out", Assert.Single(down.Problems));
        Assert.Equal("can't connect: no answer in 15 s", Assert.Single(SystemSetup.ParseCheck(new RunResult(-1, "", "", true)).Problems));
    }
}
