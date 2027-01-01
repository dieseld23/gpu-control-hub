using System.Collections.ObjectModel;
using Hub.Core;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;

namespace Hub.App;

public sealed record RankRow(string Name, string Position, bool CanRemove, string? RemoveTip, string Info);

public sealed partial class MainWindow : Window
{
    private readonly HubHost host;
    private readonly Dictionary<Machine, MachineCard> cards = new();
    private readonly ObservableCollection<RankRow> ranks = new();
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer timer;
    private bool dragging, closing, dialogOpen, fitted, fitting, userSized;
    private SizeInt32 lastSet;   // the client size the hub last gave the window (any other: the user resized it)
    private int ticks;
    private readonly DateTimeOffset opened = DateTimeOffset.Now;
    private readonly RedrawGate ignoredDrawn = new(), callsDrawn = new();
    private bool ready;   // the window is built (a tab change while it is being built must not refresh yet)

    public MainWindow(HubHost host)
    {
        this.host = host;
        InitializeComponent();
        SystemBackdrop = new MicaBackdrop();
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
        RankList.ItemsSource = ranks;
        foreach (var m in host.Rules.Snapshot().Machines()) Cards.Children.Add(cards[m] = new MachineCard(m, this));
        // The API budget page shows when the data folder's hub-config.json says apiPage: true (off for a new install).
        ApiTab.Visibility = host.Config.ApiPage ? Visibility.Visible : Visibility.Collapsed;
        settingUp = true;
        if (host.Config.Port == HubConfig.DefaultPort) SignInStart.TakeOverOldName();   // not for a test copy on another port
        SignInSwitch.IsOn = File.Exists(SignInStart.ShortcutPath);
        prefs = WindowPrefs.Load(PrefsFile);
        CardsSwitch.IsOn = CardsVisual;
        TempSwitch.IsOn = prefs.Temp == TempUnit.F;
        settingUp = false;
        DataFolderText.Text = $"Data folder: {host.Config.DataDir}" + (host.Config.RequireAppKey ? "" : " (the app key is not required yet: hub-config.json requireAppKey is false)");
        AboutText.Text = $"AI Control Hub, version {typeof(MainWindow).Assembly.GetName().Version!.ToString(3)}";
        AppWindow.SetIcon(IconPath);

        if (prefs.Place is { } place && WindowFit.OnAScreen(place, Screens()))
        {
            // where it was when the hub last ran: first the place (its screen may have another scale), then the size
            AppWindow.Move(new PointInt32(place.X, place.Y));
            AppWindow.Resize(new SizeInt32(place.Width, place.Height));
            userSized = place.UserSized;
        }
        else
        {
            var scale = Native.Scale(this);
            AppWindow.Resize(new SizeInt32((int)(600 * scale), (int)(420 * scale)));   // then fitted to the content
        }
        lastSet = AppWindow.ClientSize;
        AppWindow.Changed += OnWindowChanged;
        AppWindow.Closing += OnClosing;
        tray = new Tray(WinRT.Interop.WindowNative.GetWindowHandle(this), IconPath, "AI Control Hub", ShowFromTray, HideToTray,
            () => _ = Quit());

        timer = DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromSeconds(1);
        timer.Tick += (_, _) => Refresh();
        timer.Start();
        ready = true;
        Refresh();
    }

    public HubHost Host => host;

    private static string IconPath => Path.Combine(AppContext.BaseDirectory, "Assets", "hub.ico");
    private readonly Tray tray;
    private bool syncingGameMode;

    // Minimize and the X hide the window to its icon in the notification area, so the hub keeps running out of the way; a
    // click on the icon brings it back. Quit hub (in the window, or on the icon) ends it.
    public void HideToTray()
    {
        KeepPlace();
        AppWindow.Hide();
    }

    /// <summary>The screens' work areas now, for the place kept from the last run (WindowFit.OnAScreen).</summary>
    private static List<ScreenArea> Screens()
    {
        var list = new List<ScreenArea>();
        try
        {
            var all = DisplayArea.FindAll();
            for (var i = 0; i < all.Count; i++)   // by index: walking this list with foreach fails in some Windows App SDK versions
            {
                var a = all[i].WorkArea;
                list.Add(new ScreenArea(a.X, a.Y, a.Width, a.Height));
            }
        }
        catch (Exception) { list.Clear(); }   // no list of screens: the kept place isn't used
        return list;
    }

    /// <summary>Keeps the window's place and size, and whether the user sized it, for the next start (window.json) - when
    /// they changed, as the window is hidden in the tray or the hub quits. Only for a normal window on a screen: a
    /// maximized or minimized one leaves the place kept before.</summary>
    private void KeepPlace()
    {
        try
        {
            if (!AppWindow.IsVisible || AppWindow.Presenter is not OverlappedPresenter { State: OverlappedPresenterState.Restored }) return;
            var place = new WindowPlace(AppWindow.Position.X, AppWindow.Position.Y, AppWindow.Size.Width, AppWindow.Size.Height, userSized);
            if (place == prefs.Place || !WindowFit.OnAScreen(place, Screens())) return;
            prefs = prefs with { Place = place };
            WindowPrefs.Save(PrefsFile, prefs);
        }
        catch (Exception x) { host.Log.Line($"couldn't keep the window's place: {x.Message}"); }
    }

    public void ShowFromTray()
    {
        if (closing) return;   // the hub is quitting: its window stays away (the icon goes when it has closed)
        AppWindow.Show();
        if (AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } p) p.Restore();
        Activate();
        Native.Front(WinRT.Interop.WindowNative.GetWindowHandle(this));   // in front even when it was open behind others
        Refresh();   // up to date at once (hidden, it only kept the tray icon current)
    }

    // The X hides the window in the tray, like minimize (the hub keeps running).
    private void OnClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (closing) return;
        args.Cancel = true;
        HideToTray();
    }

    private async void Quit_Click(object sender, RoutedEventArgs e)
    {
        if (await Ask("Quit the hub?", Wrap(WindowText.QuitConfirm), "Quit") == ContentDialogResult.Primary) await Quit();
    }

    // Quit (the button, or Quit on the icon): stop answering apps, put the ssh shortcuts back, save, take the icon away, exit.

    /// <summary>A --quit start asked this copy to quit.</summary>
    internal Task QuitNow() => Quit();

    private async Task Quit()
    {
        if (closing) return;
        closing = true;
        timer.Stop();
        KeepPlace();
        AppWindow.Hide();   // off the screen at once: closing the hub can take many seconds, and the window no longer answers
        foreach (var (title, text) in tellsWaiting) host.Log.Line(WindowText.NotShown(title, text));   // never shown: kept in the log
        tellsWaiting.Clear();
        try { await host.Shutdown(); } catch (Exception e) { host.Log.Line($"closing: {e.Message}"); }
        tray.Dispose();
        Application.Current.Exit();
    }

    private void GameMode_Toggled(object sender, RoutedEventArgs e)
    {
        if (syncingGameMode) return;
        host.Rules.SetGameMode(GameModeSwitch.IsOn);
        Refresh();
    }

    private void Tabs_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        var sel = sender.SelectedItem;
        MachinesPage.Visibility = sel == MachinesTab ? Visibility.Visible : Visibility.Collapsed;
        RanksPage.Visibility = sel == RanksTab ? Visibility.Visible : Visibility.Collapsed;
        ApiPage.Visibility = sel == ApiTab ? Visibility.Visible : Visibility.Collapsed;
        SettingsPage.Visibility = sel == SettingsTab ? Visibility.Visible : Visibility.Collapsed;
        LogPage.Visibility = sel == LogTab ? Visibility.Visible : Visibility.Collapsed;
        if (sel == LogTab) RefreshLog(force: true);
        if (sel == ApiTab && ready) RefreshApi();   // the spend and the credit left, read only while this page shows
        Refresh();   // the page that shows now is up to date at once (the cards are left alone while another tab shows)
    }

    private string NameOf(Machine m) => host.Rules.Snapshot().NameOf(m);

    private void Refresh()
    {
        if (closing || !ready) return;
        var d = host.Rules.Snapshot();
        var now = DateTimeOffset.Now;
        var inUse = d.Machines().Count(m => d.Grants.Any(g => g.Machine == m && g.StopAt is null));
        var status = WindowText.Status(inUse, d.GameMode);
        var title = WindowText.TitleWith(status);
        // set only when they differ from what the window shows now (asked each time: as the window first shows, its title
        // goes back to the plain "AI Control Hub" by itself)
        if (AppWindow.Title != title) Title = title;   // taskbar and Alt+Tab
        if (AppTitleBar.Subtitle != status) AppTitleBar.Subtitle = status;
        tray.SetTip(title);
        tray.SetLook(TrayLooks.Of(inUse, d.GameMode));
        if (GameModeSwitch.IsOn != d.GameMode) { syncingGameMode = true; GameModeSwitch.IsOn = d.GameMode; syncingGameMode = false; }
        if (!AppWindow.IsVisible) return;   // hidden in the tray (most of the time): only the icon and its words

        if (MachinesPage.Visibility == Visibility.Visible)   // the cards only while their tab shows (a tab change refreshes at once)
        {
            SyncCards(d);
            foreach (var (m, card) in cards) card.Update(d, host.Reading(m), now);
        }
        RefreshSystems(d);
        RefreshRanks(d, now);
        if (ticks++ % 5 == 0 && host.Config.ApiPage) RefreshApi();   // the money files are shared with other programs: look every 5 s (never with the API page off)
        if (ticks % 3 == 0 && LogPage.Visibility == Visibility.Visible) RefreshLog(force: false);
        Fit();
    }

    // The window keeps the height the Machines page needs (from the first readings, or 4 s, on), never taller than most of the
    // screen, and stays on it as it grows - until the user resizes or maximizes it: from then on it keeps their size (until
    // the hub restarts). Other tabs keep the size it has (they scroll).
    private void Fit()
    {
        if (userSized || Root.XamlRoot is null || MachinesPage.Visibility != Visibility.Visible || MachinesPage.ViewportHeight <= 0) return;
        if (!fitted)
        {
            if (cards.Keys.Any(m => host.Reading(m) is null) && DateTimeOffset.Now - opened < TimeSpan.FromSeconds(4)) return;
            fitted = true;
        }
        if (AppWindow.Presenter is OverlappedPresenter { State: not OverlappedPresenterState.Restored }) return;
        var scale = Root.XamlRoot.RasterizationScale;
        var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Nearest).WorkArea;
        var h = WindowFit.ClientHeightForPage(AppWindow.ClientSize.Height, MachinesContentHeight(), MachinesPage.ViewportHeight, scale, area.Height);
        if (!WindowFit.NeedsResize(AppWindow.ClientSize.Height, h)) return;
        fitting = true;
        try
        {
            AppWindow.Resize(new SizeInt32(AppWindow.Size.Width, WindowFit.OuterHeight(AppWindow.Size.Height, AppWindow.ClientSize.Height, h)));
            lastSet = AppWindow.ClientSize;
            var top = WindowFit.TopToStayOnScreen(AppWindow.Position.Y, AppWindow.Size.Height, area.Y, area.Height);
            if (top != AppWindow.Position.Y) AppWindow.Move(new PointInt32(AppWindow.Position.X, top));
        }
        finally { fitting = false; }
    }

    // How tall the Machines page's content really is: down to the last card's bottom edge (the page's extent is never less
    // than its view, and the panel's own wish runs taller than what it shows).
    private double MachinesContentHeight()
    {
        if (Cards.Children.LastOrDefault(c => c.Visibility == Visibility.Visible) is not FrameworkElement last || last.ActualHeight <= 0)
            return MachinesContent.DesiredSize.Height;
        return last.TransformToVisual(MachinesContent).TransformPoint(new Windows.Foundation.Point(0, last.ActualHeight)).Y;
    }

    // The title a bit larger than the title bar's caption size.
    private void AppTitleBar_Loaded(object sender, RoutedEventArgs e)
    {
        foreach (var t in Descendants(AppTitleBar).OfType<TextBlock>())
            if (t.Name == "PART_TitleText") t.FontSize = 15;
            else if (t.Name == "PART_SubtitleText") t.FontSize = 13;
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject o)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(o); i++)
        {
            var c = VisualTreeHelper.GetChild(o, i);
            yield return c;
            foreach (var d in Descendants(c)) yield return d;
        }
    }

    // A size the hub didn't set, while the mouse button is down (the user dragging an edge), or Maximize: the user's size from
    // now on. Windows' own changes (the first show, a new screen's scale) come without the button and don't count.
    private void OnWindowChanged(AppWindow w, AppWindowChangedEventArgs e)
    {
        if (fitting || userSized) return;
        if (w.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Maximized }) { userSized = true; return; }
        if (e.DidSizeChange && w.IsVisible && Native.MouseDown() && w.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Restored }
            && WindowFit.UserResized(lastSet.Width, lastSet.Height, w.ClientSize.Width, w.ClientSize.Height)) userSized = true;
    }

    private void RefreshRanks(HubData d, DateTimeOffset now)
    {
        if (dragging) return;
        var busy = d.Grants.Select(g => g.App).Concat(d.Reservations.Where(r => r.Until > now).Select(r => r.App))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var systemKeys = d.Machines().Select(m => m.Key).ToList();
        var want = d.Ranks.Select((a, i) =>
        {
            var usingNow = d.Grants.Where(g => g.StopAt is null && string.Equals(g.App, a, StringComparison.OrdinalIgnoreCase))
                .Select(g => Labels.What(g.App, g.By, g.Detail, d.Apps, g.Machine.Key, d.NameOf(g.Machine)) is { Length: > 0 } w ? $"{d.NameOf(g.Machine)} ({w})" : d.NameOf(g.Machine)).ToList();
            var info = AppsView.Line(d.Apps.FirstOrDefault(x => string.Equals(x.Name, a, StringComparison.OrdinalIgnoreCase)), now, systemKeys, usingNow);
            return busy.Contains(a)
                ? new RankRow(a, $"{i + 1}.", false, "In use - stop it first", info)
                : new RankRow(a, $"{i + 1}.", true, "Remove this app", info);
        }).ToList();
        if (want.Count != ranks.Count) { ranks.Clear(); foreach (var r in want) ranks.Add(r); }
        else for (var i = 0; i < want.Count; i++) if (ranks[i] != want[i]) ranks[i] = want[i];

        var key = string.Join("|", d.Ignored.SelectMany(kv => kv.Value.Select(n => $"{kv.Key}:{n}")));
        if (!ignoredDrawn.Changed(key)) return;
        IgnoredList.Children.Clear();
        foreach (var (m, names) in d.Ignored)
            foreach (var n in names)
            {
                var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
                row.Children.Add(new TextBlock { Text = $"{n} on {NameOf(m)}", VerticalAlignment = VerticalAlignment.Center });
                var b = new Button { Content = "Un-ignore", Padding = new Thickness(8, 2, 8, 2) };
                var (mm, nn) = (m, n);
                b.Click += (_, _) => host.Rules.Unignore(mm, nn);
                row.Children.Add(b);
                IgnoredList.Children.Add(row);
            }
        if (IgnoredList.Children.Count == 0)
            IgnoredList.Children.Add(new TextBlock { Text = "None", Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"] });
    }

    private void RankList_DragItemsStarting(object sender, DragItemsStartingEventArgs e) => dragging = true;

    private void RankList_DragItemsCompleted(ListViewBase sender, DragItemsCompletedEventArgs args)
    {
        dragging = false;
        if (args.Items.FirstOrDefault() is RankRow row) host.Rules.MoveRank(row.Name, ranks.IndexOf(row));
        Refresh();
    }

    private async void RemoveRank_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not string app) return;
        if (await Ask($"Remove {app}?", Wrap(WindowText.RemoveAppConfirm(app)), "Remove") != ContentDialogResult.Primary) return;
        if (host.Rules.RemoveApp(app) is { Ok: false } r)
            _ = Tell("Can't remove it", r.Why ?? $"{app} is in use - stop it first.");
        Refresh();
    }

    private bool settingUp;

    /// <summary>Start when I sign in: the Startup folder shortcut to this exe, hidden in the tray.</summary>
    private async void SignIn_Toggled(object sender, RoutedEventArgs e)
    {
        if (settingUp) return;
        try
        {
            if (SignInSwitch.IsOn)
            {
                var shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell")!)!;
                dynamic link = ((dynamic)shell).CreateShortcut(SignInStart.ShortcutPath);
                link.TargetPath = Environment.ProcessPath!;
                link.Arguments = SignInStart.Arguments(host.Config);
                link.WorkingDirectory = AppContext.BaseDirectory;
                link.Save();
                host.Log.Line("the hub will start when you sign in");
            }
            else if (File.Exists(SignInStart.ShortcutPath))
            {
                File.Delete(SignInStart.ShortcutPath);
                host.Log.Line("the hub won't start when you sign in");
            }
        }
        catch (Exception x)
        {
            await Tell("Couldn't change it", x.Message);
            settingUp = true;
            SignInSwitch.IsOn = File.Exists(SignInStart.ShortcutPath);
            settingUp = false;
        }
    }

    private void CopyKey_Click(object sender, RoutedEventArgs e)
    {
        var p = new Windows.ApplicationModel.DataTransfer.DataPackage();
        p.SetText(host.KeyText);
        Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(p);
    }

    private void OpenData_Click(object sender, RoutedEventArgs e)
    {
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(host.Config.DataDir) { UseShellExecute = true }); }
        catch (Exception x) { _ = Tell("Couldn't open the data folder", x.Message); }
    }

    internal Task CheckNow(Machine m) => host.CheckNow(m);

    internal void RefreshNow() => Refresh();

    private WindowPrefs prefs = new(CardStyle.Visual);
    private string PrefsFile => Path.Combine(host.Config.DataDir, WindowPrefs.FileName);

    /// <summary>Machine cards as bars (Visual) or one line of text (Simple): Settings, kept in the data folder.</summary>
    public bool CardsVisual => prefs.Cards == CardStyle.Visual;

    /// <summary>Temperatures in °C or °F on the cards: Settings, kept with the card style.</summary>
    public TempUnit TempUnit => prefs.Temp;

    private void Temp_Toggled(object sender, RoutedEventArgs e)
    {
        if (settingUp) return;
        prefs = prefs with { Temp = TempSwitch.IsOn ? TempUnit.F : TempUnit.C };
        try { WindowPrefs.Save(PrefsFile, prefs); }
        catch (Exception x) { host.Log.Line($"couldn't keep the temperature unit: {x.Message}"); }
        Refresh();
    }

    private void Cards_Toggled(object sender, RoutedEventArgs e)
    {
        if (settingUp) return;
        prefs = prefs with { Cards = CardsSwitch.IsOn ? CardStyle.Visual : CardStyle.Simple };
        try { WindowPrefs.Save(PrefsFile, prefs); }
        catch (Exception x) { host.Log.Line($"couldn't keep the card style: {x.Message}"); }
        Refresh();
    }

    /// <summary>The machine cards follow the hub's machines (This PC + systems).</summary>
    private void SyncCards(HubData d)
    {
        var want = d.Machines();
        if (want.SequenceEqual(Cards.Children.OfType<MachineCard>().Select(c => cards.First(kv => kv.Value == c).Key))) return;
        foreach (var m in cards.Keys.Where(m => !want.Contains(m)).ToList()) cards.Remove(m);
        Cards.Children.Clear();
        foreach (var m in want) Cards.Children.Add(cards.TryGetValue(m, out var c) ? c : cards[m] = new MachineCard(m, this));
    }
}
