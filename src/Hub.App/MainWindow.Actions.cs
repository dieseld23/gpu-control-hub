using Hub.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Hub.App;

// Dialogs, and what the machine cards ask the window to do: stop, switch, reserve, ignore, mark as yours, let go.
public sealed partial class MainWindow
{
    // ---- dialogs and card actions ----

    /// <summary>A dialog. check (optional) runs on the yes button: a reason keeps the dialog open with the reason shown in
    /// it (what was typed stays), null lets it close.</summary>
    internal async Task<ContentDialogResult> Ask(string title, object content, string yes, string no = "Cancel", Func<string?>? check = null)
    {
        if (dialogOpen) return ContentDialogResult.None;
        dialogOpen = true;
        try
        {
            var dlg = new ContentDialog { Title = title, Content = content, PrimaryButtonText = yes, CloseButtonText = no,
                DefaultButton = ContentDialogButton.Close, XamlRoot = Root.XamlRoot };
            TextBlock? problem = null;
            if (check is not null)
                dlg.PrimaryButtonClick += (_, a) =>
                {
                    if (check() is not { } why) return;
                    a.Cancel = true;
                    if (problem is null && content is Panel p)
                    {
                        problem = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = (Brush)Application.Current.Resources["SystemFillColorCriticalBrush"] };
                        p.Children.Add(problem);
                    }
                    if (problem is not null) problem.Text = why;
                };
            return await dlg.ShowAsync();
        }
        finally
        {
            dialogOpen = false;
            if (tellsWaiting.Count > 0) DispatcherQueue.TryEnqueue(ShowWaitingTell);   // once this box is fully closed
        }
    }

    /// <summary>Messages that arrived while another box was open (only one can show at a time), oldest first.</summary>
    private readonly Queue<(string Title, string Text)> tellsWaiting = new();

    /// <summary>A message with an OK button. One that arrives while another box is open waits and shows when that box
    /// closes (it used to be dropped without a word); the task then ends at once, not when it is read.</summary>
    internal Task Tell(string title, string text)
    {
        if (!dialogOpen) return Ask(title, new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap }, "OK", "");
        tellsWaiting.Enqueue((title, text));
        return Task.CompletedTask;
    }

    private async void ShowWaitingTell()
    {
        if (closing || dialogOpen || tellsWaiting.Count == 0) return;   // another box opened first: its close comes back here
        var (title, text) = tellsWaiting.Dequeue();
        try { await Tell(title, text); }
        catch (Exception e) { host.Log.Line($"{WindowText.NotShown(title, text)} ({e.Message})"); }
    }

    /// <summary>A confirm box's text for stopping the turns on m (WindowText.StopsText), then after. The box opens with it
    /// at once: the services are known, the programs' names are looked up meanwhile (an ssh round trip on a Linux system)
    /// and put in when they arrive. Call Closed when the box closes: names that arrive after that are dropped.</summary>
    private (TextBlock Text, Action Closed) StopsBox(Machine m, string after = "")
    {
        var grants = host.Rules.Snapshot().Grants.Where(g => g.Machine == m).ToList();
        var pids = grants.SelectMany(g => g.Stop.Pids ?? Array.Empty<int>()).Distinct().ToList();
        var units = grants.SelectMany(g => g.Stop.Units ?? Array.Empty<string>()).Distinct().ToList();
        var text = Wrap(WindowText.StopsText(pids.Count == 0 ? "" : null, units) + after);
        var open = true;
        if (pids.Count > 0) _ = Fill();
        return (text, () => open = false);

        async Task Fill()
        {
            var names = await host.NamesFor(m, pids);
            if (open) text.Text = WindowText.StopsText(names, units) + after;
        }
    }

    private static TextBlock Wrap(string s) => new() { Text = s, TextWrapping = TextWrapping.Wrap };

    internal async void ConfirmStop(Machine m, string app)
    {
        var (text, closed) = StopsBox(m);
        ContentDialogResult answer;
        try { answer = await Ask($"Stop {app} on {NameOf(m)}?", text, "Stop"); }
        finally { closed(); }
        if (answer == ContentDialogResult.Primary) host.Rules.UserStop(m);
        Refresh();
    }

    internal async void ConfirmSwitch(Machine m, string? holder, string to)
    {
        var title = holder is null ? $"Give {NameOf(m)} to {to}?" : $"Stop {holder} on {NameOf(m)}?";
        var then = $"{to} then has {NameOf(m)} reserved for {HubRules.SwitchMinutes} min.";
        var (text, closed) = holder is null ? (Wrap(then), () => { }) : StopsBox(m, "\n" + then);
        ContentDialogResult answer;
        try { answer = await Ask(title, text, holder is null ? "Give it" : "Stop and switch"); }
        finally { closed(); }
        if (answer == ContentDialogResult.Primary) host.Rules.UserSwitch(m, to);
        Refresh();
    }

    internal async void ReserveDialog(Machine m)
    {
        var apps = new ComboBox { Header = "App", ItemsSource = host.Rules.Snapshot().Ranks, SelectedIndex = 0, MinWidth = 220 };
        var mins = new ComboBox { Header = "For", ItemsSource = new[] { "15 min", "1 hour", "2 hours", "8 hours" }, SelectedIndex = 1, MinWidth = 220 };
        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(apps);
        panel.Children.Add(mins);
        if (await Ask($"Reserve {NameOf(m)}", panel, "Reserve") != ContentDialogResult.Primary || apps.SelectedItem is not string app) return;
        var minutes = new[] { 15, 60, 120, 480 }[Math.Max(0, mins.SelectedIndex)];
        var r = host.Rules.Reserve(app, m, minutes, byUser: true);
        if (!r.Ok) await Tell("Couldn't reserve it", r.Why ?? "");
        Refresh();
    }

    internal void CancelReserve(Machine m)
    {
        host.Rules.CancelReserve(m, null);
        Refresh();
    }

    /// <summary>Stop on a listed program. busy (the card): told true once the user said yes, false when the stop and the
    /// fresh look after it are done - the card's button says "Stopping..." meanwhile. The look is asked for at once: a
    /// free machine is otherwise read every 60 s, and the card would go on listing the program.</summary>
    internal async Task StopNotAsked(Machine m, GpuProc p, string? app = null, bool yours = false, Action<bool>? busy = null)
    {
        if (await Ask($"Stop {p.Name} on {NameOf(m)}?", Wrap($"This stops: {p.Name}" + (yours ? " (yours)" : app is null ? "" : $" ({app}'s)")), "Stop") != ContentDialogResult.Primary) return;
        (bool Ok, string? Why) r;
        busy?.Invoke(true);
        try
        {
            r = await host.StopNotAsked(m, p, app, yours);
            await host.CheckNow(m);
        }
        finally
        {
            busy?.Invoke(false);
            Refresh();
        }
        if (!r.Ok) await Tell("Couldn't stop it", r.Why ?? "");
    }

    internal void Ignore(Machine m, string name)
    {
        host.Rules.Ignore(m, name);
        Refresh();
    }

    // "That's me": a program you started yourself (an editor or game no app asked for) shows as yours until it closes.
    internal void MarkMine(Machine m, GpuProc p)
    {
        host.Rules.MarkMine(m, p.Pid, p.Name);
        Refresh();
    }

    internal void UnmarkMine(Machine m, GpuProc p)
    {
        host.Rules.UnmarkMine(m, p.Pid);
        Refresh();
    }

    // Let go of turns the hub couldn't stop (a stop that can never succeed would otherwise stay for good).
    internal async void LetGo(Machine m)
    {
        var now = host.Rules.Snapshot();
        var (failed, apps) = (now.Grants.Where(g => g.Machine == m && g.StopFailed is not null).ToList(), now.Apps);
        if (failed.Count == 0) return;
        var text = string.Join("\n", failed.Select(g => $"{g.App}: {Labels.What(g.App, g.By, g.Detail, apps, m.Key, NameOf(m)) switch { "" => "in use", var w => w }} - the stop failed: {g.StopFailed}")) +
            "\n\nLetting go removes the turn from the hub. Anything of it still running shows under Not asked, where you can stop it.";
        if (await Ask($"Let go of the turn on {NameOf(m)}?", Wrap(text), "Let go") != ContentDialogResult.Primary) return;
        host.Rules.ForgetFailedStops(m);
        Refresh();
    }
}
