using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace Hub.Core;

/// <summary>A program kept running that answers each line written to it with lines of its own: one ssh per Linux system
/// for its looks, instead of a new ssh (and login) for every look.</summary>
public interface ILineProcess : IDisposable
{
    bool Alive { get; }
    /// <summary>Writes one line to its input. False: it is gone.</summary>
    Task<bool> Send(string line);
    /// <summary>Its next output line; null when it ended. Throws OperationCanceledException when ct ends first.</summary>
    Task<string?> ReadLine(CancellationToken ct);
    /// <summary>What it wrote to its error output so far.</summary>
    string Errors { get; }
    /// <summary>Its exit code once it has ended (waits up to wait for that); null: still running.</summary>
    Task<int?> Ended(TimeSpan wait);
}

public interface ILineRunner
{
    /// <summary>Starts exe (no shell). Null: it couldn't be started.</summary>
    ILineProcess? Start(string exe, string[] args);
}

public sealed class LineRunner : ILineRunner
{
    public ILineProcess? Start(string exe, string[] args)
    {
        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        try { return Process.Start(psi) is { } p ? new LineProcess(p) : null; }
        catch (Win32Exception) { return null; }
    }

    private sealed class LineProcess : ILineProcess
    {
        private const int MaxErrors = 4000;
        private readonly Process p;
        private readonly StringBuilder err = new();
        private Task<string?>? reading;   // a read still waiting for a line (kept: a pipe read can't be cancelled, only waited out)

        public LineProcess(Process p)
        {
            this.p = p;
            p.ErrorDataReceived += (_, e) => { if (e.Data is not null) lock (err) { if (err.Length < MaxErrors) err.AppendLine(e.Data); } };
            p.BeginErrorReadLine();
        }

        public bool Alive { get { try { return !p.HasExited; } catch (InvalidOperationException) { return false; } } }
        public string Errors { get { lock (err) return err.ToString(); } }

        public async Task<bool> Send(string line)
        {
            try
            {
                await p.StandardInput.WriteAsync(line + "\n");   // "\n", never "\r\n": the other end is a Linux shell
                await p.StandardInput.FlushAsync();
                return true;
            }
            catch (Exception e) when (e is IOException or InvalidOperationException or ObjectDisposedException) { return false; }
        }

        public async Task<string?> ReadLine(CancellationToken ct)
        {
            reading ??= p.StandardOutput.ReadLineAsync();
            var gaveUp = new TaskCompletionSource();
            using (ct.Register(() => gaveUp.TrySetResult()))
                if (await Task.WhenAny(reading, gaveUp.Task) != reading) throw new OperationCanceledException(ct);
            var line = await reading;
            reading = null;
            return line;
        }

        public async Task<int?> Ended(TimeSpan wait)
        {
            try
            {
                using var cts = new CancellationTokenSource(wait);
                await p.WaitForExitAsync(cts.Token);   // also waits for the error output to be read to its end
                return p.ExitCode;
            }
            catch (Exception e) when (e is OperationCanceledException or InvalidOperationException) { return null; }
        }

        public void Dispose()
        {
            try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch (Exception e) when (e is InvalidOperationException or Win32Exception) { /* already gone */ }
            p.Dispose();
        }
    }
}
