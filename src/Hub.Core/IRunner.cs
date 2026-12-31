using System.ComponentModel;
using System.Diagnostics;

namespace Hub.Core;

public sealed record RunResult(int ExitCode, string StdOut, string StdErr, bool TimedOut);

/// <summary>Runs one program (no shell) with a time limit. The only way the hub touches a machine.</summary>
public interface IRunner { Task<RunResult> Run(string exe, string[] args, TimeSpan limit); }

/// <summary>Process names by pid on a machine. A pid that isn't running is left out; a Linux system that doesn't answer
/// throws.</summary>
public interface IProcessNames
{
    Task<IReadOnlyDictionary<int, string>> Names(Machine m, int[] pids);
    /// <summary>This PC only: when each running pid started (pids not running or not readable are left out).</summary>
    Task<IReadOnlyDictionary<int, DateTimeOffset>> Started(int[] pids);
}

public static class Ssh
{
    public static string Host(Machine m) => m.Key;   // the ssh shortcut (Host <key> in the ssh config)
    public static string[] Args(Machine m, string command) => new[] { "-o", "BatchMode=yes", "-o", "ConnectTimeout=6", Host(m), command };
    /// <summary>For an ssh that is kept open: as Args, and it notices within about 10 s when the system stops answering
    /// (ServerAlive: a question every 5 s, gone after 2 without an answer) and exits with 255.</summary>
    /// address: the address the hub reaches the system at now. Given, the ssh connects there whatever its shortcut says
    /// at this moment (the shortcut is moved a moment after the hub picks another route); the shortcut's other settings
    /// (user, key, host key name) still apply.
    public static string[] KeepArgs(Machine m, string command, string? address = null)
    {
        var args = new List<string> { "-o", "BatchMode=yes", "-o", "ConnectTimeout=6", "-o", "ServerAliveInterval=5", "-o", "ServerAliveCountMax=2", "-T" };
        if (address is { Length: > 0 } && address.All(c => char.IsLetterOrDigit(c) || c is '.' or ':' or '-')) { args.Add("-o"); args.Add("HostName=" + address); }
        args.Add(Host(m));
        args.Add(command);
        return args.ToArray();
    }
    /// <summary>The first line of stderr, at most 120 characters, no control characters.</summary>
    public static string FirstLine(string text)
    {
        var line = (text ?? "").Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0) ?? "";
        line = new string(line.Where(c => !char.IsControl(c)).ToArray());
        return line.Length > 120 ? line[..120] : line;
    }
}

public sealed class ProcessRunner : IRunner
{
    public async Task<RunResult> Run(string exe, string[] args, TimeSpan limit)
    {
        var psi = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        Process p;
        try { p = Process.Start(psi)!; }
        catch (Win32Exception e) { return new RunResult(-1, "", e.Message, false); }
        using (p)
        {
            var outTask = p.StandardOutput.ReadToEndAsync();
            var errTask = p.StandardError.ReadToEndAsync();
            using var cts = new CancellationTokenSource(limit);
            try { await p.WaitForExitAsync(cts.Token); }
            catch (OperationCanceledException)
            {
                try { p.Kill(entireProcessTree: true); } catch { /* already gone */ }
                return new RunResult(-1, "", "", true);
            }
            return new RunResult(p.ExitCode, await outTask, await errTask, false);
        }
    }
}

public sealed class ProcessNames : IProcessNames
{
    private static readonly HashSet<string> Bare = new(StringComparer.OrdinalIgnoreCase) { "System", "Idle", "Registry", "Memory Compression", "Secure System" };
    private readonly IRunner run;
    public ProcessNames(IRunner run) { this.run = run; }

    public Task<IReadOnlyDictionary<int, DateTimeOffset>> Started(int[] pids)
    {
        var res = new Dictionary<int, DateTimeOffset>();
        foreach (var pid in pids)
        {
            try { using var p = Process.GetProcessById(pid); res[pid] = new DateTimeOffset(p.StartTime); }
            catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { }
        }
        return Task.FromResult<IReadOnlyDictionary<int, DateTimeOffset>>(res);
    }

    public async Task<IReadOnlyDictionary<int, string>> Names(Machine m, int[] pids)
    {
        var res = new Dictionary<int, string>();
        if (pids.Length == 0) return res;
        if (m == Machine.Pc)
        {
            foreach (var pid in pids)
            {
                try
                {
                    using var p = Process.GetProcessById(pid);
                    res[pid] = Bare.Contains(p.ProcessName) ? p.ProcessName : p.ProcessName + ".exe";
                }
                catch (ArgumentException) { /* not running */ }
                catch (InvalidOperationException) { /* just exited */ }
            }
            return res;
        }
        var r = await run.Run("ssh.exe", Ssh.Args(m, "ps -o pid=,comm= -p " + string.Join(',', pids)), TimeSpan.FromSeconds(3));
        if (r.TimedOut || r.ExitCode == 255) throw new IOException($"{MachineNames.Of(m)} is offline");
        foreach (var line in r.StdOut.Split('\n'))
        {
            var parts = line.Trim().Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 2 && int.TryParse(parts[0], out var pid)) res[pid] = parts[1].Trim();
        }
        return res;
    }
}
