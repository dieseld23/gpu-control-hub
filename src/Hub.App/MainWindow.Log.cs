using Hub.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Hub.App;

// The Log page.
public sealed partial class MainWindow
{
    // ---- Log: the log file's end, repeats folded (LogFold) so it stays readable, newest first ----

    private string logKey = "";
    private int logRun;

    /// <summary>The log's folded lines for the file as it is now: Find filters them in memory.</summary>
    private readonly LogView logView = new();

    /// <summary>Works the rows out away from the window's thread: the log is read and folded (up to 2 MB: ~70-130 ms) only
    /// when the file changed, a letter typed in Find filters the folded lines kept for it. Skipped while the file, the
    /// Find text and the day are unchanged. A newer refresh (another letter typed in Find) drops an older one's rows.</summary>
    private async void RefreshLog(bool force)
    {
        var scroll = FindScroll(LogList);
        if (!force && scroll is { VerticalOffset: > 1 }) return;   // reading further down: don't move the list under them
        var find = LogFind.Text.Trim();
        var now = DateTime.Now;
        var stamp = host.Log.Stamp();
        var key = $"{stamp}|{find}|{now.Date:yyyyMMdd}";
        if (!force && key == logKey) return;
        logKey = key;
        var run = ++logRun;
        var d = host.Rules.Snapshot();
        var names = d.Machines().Select(d.NameOf).ToList();
        IReadOnlyList<LogLine> rows;
        try { rows = await Task.Run(() => logView.Rows(stamp, () => host.Log.Tail(), names, now, find)); }
        catch (Exception) { logKey = ""; return; }   // tried again at the next refresh
        if (run != logRun) return;
        var brushes = new LogBrushes(Application.Current.Resources);   // looked up once for all the rows
        LogList.ItemsSource = rows.Select(l => LogItem(l, brushes)).ToList();
    }

    /// <summary>The Log page's brushes: the marks for problems (red), stops and refusals (amber) and turns, routes and
    /// starts (green), and the text colours (routine notes dimmed).</summary>
    private sealed class LogBrushes(ResourceDictionary res)
    {
        public readonly Brush Problem = (Brush)res["SystemFillColorCriticalBrush"], Attention = (Brush)res["SystemFillColorCautionBrush"],
            Good = (Brush)res["SystemFillColorSuccessBrush"], Quiet = (Brush)res["TextFillColorTertiaryBrush"], Text = (Brush)res["TextFillColorPrimaryBrush"];
    }

    /// <summary>A Log page row: a coloured mark for problems (red), stops and refusals (amber) and turns, routes and
    /// starts (green); routine notes dimmed.</summary>
    private static LogRowItem LogItem(LogLine l, LogBrushes b) => new(l.Text,
        l.Kind switch { LogKind.Problem => b.Problem, LogKind.Attention => b.Attention, LogKind.Good => b.Good, _ => null },
        l.Kind == LogKind.Quiet ? b.Quiet : b.Text);

    private static ScrollViewer? FindScroll(DependencyObject o)
    {
        if (o is ScrollViewer s) return s;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(o); i++)
            if (FindScroll(VisualTreeHelper.GetChild(o, i)) is { } found) return found;
        return null;
    }

    private void LogFind_TextChanged(object sender, TextChangedEventArgs e) => RefreshLog(force: true);

    private async void ClearLog_Click(object sender, RoutedEventArgs e)
    {
        if (await Ask("Clear the log?", Wrap("This deletes every line, from the older log file too. It can't be undone."), "Clear log") != ContentDialogResult.Primary) return;
        if (host.Log.Clear() is { } why) await Tell("Couldn't clear the log", why);
        RefreshLog(force: true);
    }

    private void OpenLog_Click(object sender, RoutedEventArgs e)
    {
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(host.Log.FilePath) { UseShellExecute = true }); }
        catch (Exception x) { _ = Tell("Couldn't open the log", x.Message); }
    }
}
