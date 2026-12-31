namespace Hub.Core;

/// <summary>The log line for an error nothing caught (the window's error handler): what it is, its type, its message, the
/// error it came from and the first lines of its stack - on one line, like every log line. Each distinct error is given
/// once while the hub runs: a window refresh that fails does so every second, and would fill the log with one line.</summary>
public sealed class ErrorNotes
{
    /// <summary>StackLines: how many lines of the stack go in the line. MaxKept: how many distinct errors are remembered
    /// (past that the list starts over, and an error seen before is said once more).</summary>
    public const int StackLines = 4, MaxKept = 200;

    private readonly HashSet<string> seen = new();

    public int Kept { get { lock (seen) return seen.Count; } }

    /// <summary>"window error: System.InvalidOperationException: the list changed | at A.B() in ... | at C.D() ..." - or
    /// null when exactly this error was given before. message: the error as the window words it (else the exception's own).</summary>
    public string? Line(string what, Exception? e, string? message = null)
    {
        var text = Text(what, e, message);
        lock (seen)
        {
            if (seen.Count >= MaxKept) seen.Clear();
            return seen.Add(text) ? text : null;
        }
    }

    private static string Text(string what, Exception? e, string? message)
    {
        var said = OneLine(string.IsNullOrWhiteSpace(message) ? e?.Message ?? "" : message);
        if (e is null) return $"{what}: {said}";
        var from = e.InnerException is { } inner ? $" (from {inner.GetType().FullName}: {OneLine(inner.Message)})" : "";
        var stack = (e.StackTrace ?? "").Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).Take(StackLines);
        return string.Join(" | ", stack.Prepend($"{what}: {e.GetType().FullName}: {said}{from}"));
    }

    private static string OneLine(string s) => string.Join(" ", s.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
}
