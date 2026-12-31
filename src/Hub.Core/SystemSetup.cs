namespace Hub.Core;

/// <summary>What Check found on a system. Problems: one line each, saying which part of the setup command fixes it.</summary>
public sealed record SystemCheck(bool Reached, string? Gpu, bool Energy, bool Linger, IReadOnlyList<string> Problems);

/// <summary>Setting up a new Linux system: the one command the user pastes there, and Check (read-only, over ssh). Every
/// fix needs root on that machine, which the hub doesn't have, so the fixes are all in the setup command.</summary>
public static class SystemSetup
{
    public const string EnergyRead = "sudo -n cat /sys/class/powercap/intel-rapl:0/energy_uj";
    public static readonly TimeSpan CheckLimit = TimeSpan.FromSeconds(15);

    /// <summary>ssh server, this PC's key, read-only sudo for the energy counter, user services kept after logout. Safe to run
    /// again: the key line goes in once, and the sudoers line is checked (visudo -c) before it is installed - a bad file in
    /// /etc/sudoers.d would break sudo on that machine.</summary>
    public static string Command(string publicKey)
    {
        var key = (publicKey ?? "").Trim();
        if (key.Length == 0 || key.Contains('\'') || key.Contains('\n') || key.Contains('\r')) throw new ArgumentException("not a public key line", nameof(publicKey));
        return "sudo apt-get update && sudo apt-get install -y openssh-server && mkdir -p ~/.ssh && chmod 700 ~/.ssh && " +
               $"(grep -qxF '{key}' ~/.ssh/authorized_keys 2>/dev/null || echo '{key}' >> ~/.ssh/authorized_keys) && chmod 600 ~/.ssh/authorized_keys && " +
               "t=$(mktemp) && echo \"$USER ALL=(root) NOPASSWD: /usr/bin/cat /sys/class/powercap/intel-rapl\\:0/energy_uj\" > \"$t\" && " +
               "sudo visudo -cf \"$t\" && sudo install -m 440 -o root -g root \"$t\" /etc/sudoers.d/control-hub-energy && rm -f \"$t\" && " +
               "sudo loginctl enable-linger $USER && echo READY";
    }

    public const string CheckCommand =
        "if command -v nvidia-smi >/dev/null 2>&1; then echo \"gpu=$(nvidia-smi --query-gpu=name,memory.total --format=csv,noheader | head -1)\"; else echo gpu=none; fi; " +
        "if " + EnergyRead + " >/dev/null 2>&1; then echo energy=ok; else echo energy=no; fi; " +
        "loginctl show-user \"$(id -un)\" -p Linger";

    private static readonly System.Text.RegularExpressions.Regex KeyChangedRx = new(@"Host key for (\S+) has changed");

    /// <summary>ssh's reason in one line: a changed host key said plainly (not its @@@ banner), else its first line that
    /// isn't part of a banner.</summary>
    public static string SshError(string stdErr)
    {
        var lines = (stdErr ?? "").Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
        if (lines.Any(l => l.Contains("REMOTE HOST IDENTIFICATION HAS CHANGED", StringComparison.Ordinal)))
        {
            var host = lines.Select(l => KeyChangedRx.Match(l)).FirstOrDefault(m => m.Success)?.Groups[1].Value;
            return "this system's ssh key changed since this PC last connected (a reinstall changes it) - if you expect that, run on this PC: ssh-keygen -R "
                + (host ?? "<its address>");
        }
        return lines.FirstOrDefault(l => !l.StartsWith('@')) ?? "ssh failed";
    }

    /// <summary>The card's reason for a look ssh could not make: a system that answers with another ssh key than the one
    /// this PC knows is on, but started in a different OS (user 12-21: its network line said connected while the card
    /// said offline); anything else is offline.</summary>
    public static string LookFailed(string name, string? stdErr) =>
        (stdErr ?? "").Contains("REMOTE HOST IDENTIFICATION HAS CHANGED", StringComparison.Ordinal)
            ? $"{name} is on, but in a different OS" : $"{name} is offline";

    public static SystemCheck ParseCheck(RunResult r)
    {
        if (r.TimedOut) return new(false, null, false, false, new[] { $"can't connect: no answer in {CheckLimit.TotalSeconds:0} s" });
        if (r.ExitCode == 255) return new(false, null, false, false, new[] { "can't connect: " + SshError(r.StdErr) });
        string? Val(string name) => r.StdOut.Split('\n').Select(l => l.Trim())
            .FirstOrDefault(l => l.StartsWith(name + "=", StringComparison.Ordinal))?[(name.Length + 1)..];
        var gpu = Val("gpu");
        if (gpu is "none" or "") gpu = null;
        var energy = Val("energy") == "ok";
        var linger = Val("Linger") == "yes";
        var problems = new List<string>();
        if (gpu is null) problems.Add("no NVIDIA graphics card found (nvidia-smi is missing) - its card shows no GPU numbers");
        if (!energy) problems.Add("can't read the processor's power - run the setup command again (its sudoers part)");
        if (!linger) problems.Add("user services stop when you're logged out there - run the setup command again (its loginctl part)");
        return new(true, gpu, energy, linger, problems);
    }
}
