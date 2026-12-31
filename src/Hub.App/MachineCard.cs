using Hub.Core;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.UI;

namespace Hub.App;

/// <summary>One machine on the Machines tab: dot, holder or "free", grants, readings, problems, not-asked programs, and a ... menu.</summary>
public sealed class MachineCard : UserControl
{
    private static readonly Color InUse = Color.FromArgb(255, 0xF0, 0xA0, 0x30), Free = Color.FromArgb(255, 0x4C, 0xAF, 0x50),
        Reserved = Color.FromArgb(255, 0x5B, 0x9B, 0xD5), Problem = Color.FromArgb(255, 0xE0, 0x50, 0x50);

    private readonly Machine m;
    private readonly MainWindow w;
    private readonly Ellipse dot = new() { Width = 12, Height = 12, Margin = new Thickness(0, 5, 0, 0), VerticalAlignment = VerticalAlignment.Top };
    private readonly TextBlock title = new() { FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock details = new() { TextWrapping = TextWrapping.Wrap };
    /// <summary>The route the hub uses to reach this system, and its cables to other systems.</summary>
    private readonly TextBlock route = new() { TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
    private readonly TextBlock readings = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock problem = new() { TextWrapping = TextWrapping.Wrap, Foreground = new SolidColorBrush(Problem) };
    /// <summary>What keeps This PC's processor busy or fills its memory. Only told: no turn is needed for that, so no Stop.</summary>
    private readonly TextBlock busy = new() { TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
    private readonly StackPanel notAsked = new() { Spacing = 4 };
    private readonly MenuFlyout menu = new() { Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.BottomEdgeAlignedRight };
    private string notAskedKey = "";
    private readonly Button recheck = new() { Content = "Check again", Padding = new Thickness(8, 1, 8, 2), Visibility = Visibility.Collapsed };
    private readonly Button letGo = new() { Content = "Let go", Padding = new Thickness(8, 1, 8, 2), Visibility = Visibility.Collapsed };
    private bool checking;

    /// <summary>The Visual card's rows (GPU, VRAM, CPU, RAM): a bar and its value, and on the GPU and CPU rows a round watt
    /// gauge (against the power limit; the number alone when the machine gives none) and a round temperature gauge
    /// (against 100 C). Each new reading glides in (Glide, about 1.5 s); a bar or temperature that crosses into amber
    /// or red fades to its new colour the same way instead of switching at once. A row whose reading isn't there is
    /// hidden.</summary>
    private readonly Grid meters = new() { ColumnSpacing = 8, RowSpacing = 4, Visibility = Visibility.Collapsed, Margin = new Thickness(0, 2, 0, 0) };
    private readonly Dictionary<string, MeterRow> meterRows = new();
    private static readonly Color Warm = Color.FromArgb(255, 0xE0, 0xA0, 0x30);
    private const double RingSize = 18, RingThick = 3;
    private readonly System.Diagnostics.Stopwatch frameClock = new();
    private bool gliding;
    /// <summary>Draws the glide Glide.FramesPerSecond times a second while a bar or ring is on its way (stopped otherwise).</summary>
    private DispatcherTimer? glideTimer;

    private sealed class MeterRow
    {
        public TextBlock Label = null!, Value = null!, PowerText = null!, TempText = null!;
        public ProgressBar Bar = null!;
        public StackPanel PowerPanel = null!, TempPanel = null!;
        public Grid PowerRing = null!, TempRing = null!;
        public Microsoft.UI.Xaml.Shapes.Path PowerArc = null!, TempArc = null!;
        public readonly SolidColorBrush BarBrush = new(), PowerBrush = new(), TempBrush = new(), TempTextBrush = new();
        // shown and wanted: how full the bar and gauges are, and how far each has turned amber (Warm) and red (Hot)
        public readonly Glider Fill = new(), Power = new(), Temp = new(), BarWarm = new(), BarHot = new(), TempWarm = new(), TempHot = new();
        private readonly Glider[] all;
        public MeterRow() => all = new[] { Fill, Power, Temp, BarWarm, BarHot, TempWarm, TempHot };
        public bool Moving { get { foreach (var g in all) if (g.Now != g.To) return true; return false; } }
        public bool Step(double dt) { foreach (var g in all) g.Now = Glide.Step(g.Now, g.To, dt); return Moving; }

        // which parts of the row show now (set with each reading): a hidden part isn't drawn
        public bool Shown, BarShown, PowerRingShown, TempShown;
        // what each part was last drawn with: a frame sets a property only when its value changed
        public readonly RedrawGate<double> FillDrawn = new(), PowerDrawn = new(), TempDrawn = new();
        public readonly RedrawGate<uint> BarColour = new(), PowerColour = new(), TempColour = new(), TempTextColour = new();
    }

    private sealed class Glider
    {
        public double Now, To;
    }

    private void BuildMeters()
    {
        foreach (var w in new[] { GridLength.Auto, new GridLength(170), GridLength.Auto, GridLength.Auto, GridLength.Auto, new GridLength(1, GridUnitType.Star) })
            meters.ColumnDefinitions.Add(new ColumnDefinition { Width = w });
        var secondary = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"];
        var track = (Brush)Application.Current.Resources["ControlStrongFillColorDisabledBrush"];
        var labels = new[] { "GPU", "VRAM", "CPU", "RAM" };
        for (var i = 0; i < labels.Length; i++)
        {
            meters.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var row = new MeterRow
            {
                Label = new TextBlock { Text = labels[i], Foreground = secondary, VerticalAlignment = VerticalAlignment.Center },
                Bar = new ProgressBar { Minimum = 0, Maximum = 1, Height = 8, MinHeight = 8, CornerRadius = new CornerRadius(4), VerticalAlignment = VerticalAlignment.Center },
                Value = new TextBlock { VerticalAlignment = VerticalAlignment.Center },
                PowerText = new TextBlock { Foreground = secondary, VerticalAlignment = VerticalAlignment.Center },
                TempText = new TextBlock { VerticalAlignment = VerticalAlignment.Center },
            };
            row.Bar.Foreground = row.BarBrush;
            row.TempText.Foreground = row.TempTextBrush;
            (row.PowerRing, row.PowerArc) = Ring(track, row.PowerBrush);
            (row.TempRing, row.TempArc) = Ring(track, row.TempBrush);
            row.PowerPanel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, Margin = new Thickness(6, 0, 0, 0), Children = { row.PowerRing, row.PowerText } };
            row.TempPanel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, Margin = new Thickness(4, 0, 0, 0), Children = { row.TempRing, row.TempText } };
            FrameworkElement[] parts = { row.Label, row.Bar, row.Value, row.PowerPanel, row.TempPanel };
            for (var c = 0; c < parts.Length; c++)
            {
                Grid.SetRow(parts[c], i);
                Grid.SetColumn(parts[c], c);
                meters.Children.Add(parts[c]);
            }
            meterRows[labels[i]] = row;
        }
    }

    /// <summary>A round gauge: a grey track and an arc that fills clockwise from the top.</summary>
    private static (Grid Box, Microsoft.UI.Xaml.Shapes.Path Arc) Ring(Brush track, Brush fill)
    {
        var box = new Grid { Width = RingSize, Height = RingSize, VerticalAlignment = VerticalAlignment.Center };
        box.Children.Add(new Ellipse { Stroke = track, StrokeThickness = RingThick });
        var arc = new Microsoft.UI.Xaml.Shapes.Path { Stroke = fill, StrokeThickness = RingThick, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round };
        box.Children.Add(arc);
        return (box, arc);
    }

    private static Geometry ArcOf(double f)
    {
        var g = new PathGeometry();
        f = Math.Clamp(f, 0, 0.9999);
        if (f < 0.005) return g;
        double r = (RingSize - RingThick) / 2, c = RingSize / 2, a = f * 2 * Math.PI;
        var fig = new PathFigure { StartPoint = new Windows.Foundation.Point(c, c - r), IsClosed = false };
        fig.Segments.Add(new ArcSegment
        {
            Point = new Windows.Foundation.Point(c + r * Math.Sin(a), c - r * Math.Cos(a)), Size = new Windows.Foundation.Size(r, r),
            IsLargeArc = f > 0.5, SweepDirection = SweepDirection.Clockwise,
        });
        g.Figures.Add(fig);
        return g;
    }

    /// <summary>The two theme colours the bars and gauges are drawn in (the accent, and the secondary text colour).</summary>
    private (Color Accent, Color Secondary) theme;

    /// <summary>What the bars were last drawn from: the reading (the same object every second until the next look), how
    /// temperatures are written and the theme colours. Asked only while the card is Visual; nothing is drawn again
    /// until one of them changes.</summary>
    private readonly RedrawGate<(Reading?, TempUnit, uint, uint)> metersDrawn = new();

    private static (Color Accent, Color Secondary) ThemeColours()
    {
        var res = Application.Current.Resources;
        return ((res["AccentFillColorDefaultBrush"] as SolidColorBrush)?.Color ?? Color.FromArgb(255, 0x4C, 0xC2, 0xFF),
            (res["TextFillColorSecondaryBrush"] as SolidColorBrush)?.Color ?? Color.FromArgb(200, 255, 255, 255));
    }

    /// <summary>A colour as one number, for the "did it change" checks (comparing the structs themselves boxes them).</summary>
    private static uint Rgba(Color c) => (uint)(c.A << 24 | c.R << 16 | c.G << 8 | c.B);

    private void ShowMeters(IReadOnlyList<Meter> list, (Color Accent, Color Secondary) colours)
    {
        theme = colours;
        foreach (var (label, row) in meterRows)
        {
            var mt = list.FirstOrDefault(x => x.Label == label);
            var show = mt is null ? Visibility.Collapsed : Visibility.Visible;
            row.Label.Visibility = row.Value.Visibility = show;
            row.Bar.Visibility = mt?.Fraction is null ? Visibility.Collapsed : Visibility.Visible;
            row.PowerPanel.Visibility = mt?.Power is null ? Visibility.Collapsed : Visibility.Visible;
            row.TempPanel.Visibility = mt?.Temp is null ? Visibility.Collapsed : Visibility.Visible;
            row.Shown = mt is not null;
            row.BarShown = mt?.Fraction is not null;
            row.PowerRingShown = mt?.Power?.Fraction is not null;
            row.TempShown = mt?.Temp is not null;
            if (mt is null) continue;
            row.Value.Text = mt.Value;
            row.PowerText.Text = mt.Power?.Text ?? "";
            row.PowerRing.Visibility = mt.Power?.Fraction is null ? Visibility.Collapsed : Visibility.Visible;
            row.TempText.Text = mt.Temp?.Text ?? "";
            row.Fill.To = mt.Fraction ?? 0;
            row.Power.To = mt.Power?.Fraction ?? 0;
            row.Temp.To = mt.Temp?.Fraction ?? 0;
            row.BarWarm.To = mt.Level >= Heat.Warm ? 1 : 0;
            row.BarHot.To = mt.Level == Heat.Hot ? 1 : 0;
            var heat = mt.Temp?.Level ?? Heat.Normal;
            row.TempWarm.To = heat >= Heat.Warm ? 1 : 0;
            row.TempHot.To = heat == Heat.Hot ? 1 : 0;
        }
        DrawMeters();
        if (!gliding && meterRows.Values.Any(x => x.Moving))
        {
            gliding = true;
            frameClock.Restart();
            if (glideTimer is null)
            {
                glideTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(Glide.FrameMs) };
                glideTimer.Tick += OnFrame;
            }
            glideTimer.Start();
        }
    }

    /// <summary>One frame of the glide; stops drawing once every bar and gauge is on its value.</summary>
    private void OnFrame(object? sender, object e)
    {
        var dt = Math.Min(frameClock.Elapsed.TotalSeconds, 0.2);   // a late frame catches up, a long stall does not jump
        frameClock.Restart();
        var moving = false;
        foreach (var row in meterRows.Values) moving |= row.Step(dt);
        DrawMeters();
        if (moving) return;
        glideTimer?.Stop();
        gliding = false;
    }

    /// <summary>Puts the bars and gauges on their shown values. Runs every frame of a glide, so it sets a property only
    /// when its value changed (a ring's arc is a new drawing object each time) and leaves out rows and parts that
    /// aren't shown - those are drawn when they come back, as their last drawn value is then the older one.</summary>
    private void DrawMeters()
    {
        var (accent, secondary) = theme;
        foreach (var row in meterRows.Values)
        {
            if (!row.Shown) continue;
            if (row.BarShown)
            {
                if (row.FillDrawn.Changed(row.Fill.Now)) row.Bar.Value = row.Fill.Now;
                var bar = HeatColor(accent, row.BarWarm.Now, row.BarHot.Now);
                if (row.BarColour.Changed(Rgba(bar))) row.BarBrush.Color = bar;
            }
            if (row.PowerRingShown)
            {
                if (row.PowerDrawn.Changed(row.Power.Now)) row.PowerArc.Data = ArcOf(row.Power.Now);
                if (row.PowerColour.Changed(Rgba(accent))) row.PowerBrush.Color = accent;
            }
            if (row.TempShown)
            {
                if (row.TempDrawn.Changed(row.Temp.Now)) row.TempArc.Data = ArcOf(row.Temp.Now);
                var ring = HeatColor(accent, row.TempWarm.Now, row.TempHot.Now);
                if (row.TempColour.Changed(Rgba(ring))) row.TempBrush.Color = ring;
                var text = HeatColor(secondary, row.TempWarm.Now, row.TempHot.Now);
                if (row.TempTextColour.Changed(Rgba(text))) row.TempTextBrush.Color = text;
            }
        }
    }

    private static Color HeatColor(Color normal, double warm, double hot) => Blend(Blend(normal, Warm, warm), Problem, hot);

    private static Color Blend(Color a, Color b, double t)
    {
        byte L(byte x, byte y) => (byte)Math.Round(x + (y - x) * t);
        return Color.FromArgb(L(a.A, b.A), L(a.R, b.R), L(a.G, b.G), L(a.B, b.B));
    }


    public MachineCard(Machine m, MainWindow w)
    {
        this.m = m;
        this.w = w;
        var more = new Button { Content = "...", Padding = new Thickness(10, 2, 10, 4), VerticalAlignment = VerticalAlignment.Top, Flyout = menu };
        ToolTipService.SetToolTip(more, "Stop, switch or reserve");
        menu.Opening += (_, _) => BuildMenu();
        readings.Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"];
        route.Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"];

        busy.Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"];
        ToolTipService.SetToolTip(busy, "Shown so you know. The hub gives out graphics cards: these programs don't have to ask it.");

        var text = new StackPanel { Spacing = 2 };
        ToolTipService.SetToolTip(recheck, "Look again now instead of waiting for the next look");
        recheck.Click += async (_, _) =>
        {
            checking = true;
            recheck.IsEnabled = false;
            recheck.Content = "Checking...";
            try { await w.CheckNow(m); }
            finally
            {
                checking = false;
                recheck.IsEnabled = true;
                recheck.Content = "Check again";
                w.RefreshNow();
            }
        };
        ToolTipService.SetToolTip(letGo, "The hub couldn't stop this turn: stop tracking it");
        letGo.Click += (_, _) => w.LetGo(m);
        var fixes = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        fixes.Children.Add(recheck);
        fixes.Children.Add(letGo);
        BuildMeters();
        foreach (var e in new UIElement[] { title, route, details, readings, meters, busy, problem, fixes, notAsked }) text.Children.Add(e);
        var grid = new Grid { ColumnSpacing = 10 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.Children.Add(dot);
        Grid.SetColumn(text, 1);
        grid.Children.Add(text);
        Grid.SetColumn(more, 2);
        grid.Children.Add(more);
        Content = new Border
        {
            Child = grid,
            Padding = new Thickness(12),
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            Background = (Brush)Application.Current.Resources["CardBackgroundFillColorDefaultBrush"],
            BorderBrush = (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"],
        };
    }

    private static string Hm(DateTimeOffset t) => t.ToLocalTime().ToString("HH:mm");

    /// <summary>The dot's four brushes, shared by every card and made once (on the window's thread, at the first card).</summary>
    private static SolidColorBrush? freeDot, inUseDot, reservedDot, problemDot;
    private readonly RedrawGate<CardDot> dotDrawn = new();

    private static Brush DotBrush(CardDot look) => look switch
    {
        CardDot.Problem => problemDot ??= new SolidColorBrush(Problem),
        CardDot.InUse => inUseDot ??= new SolidColorBrush(InUse),
        CardDot.Reserved => reservedDot ??= new SolidColorBrush(Reserved),
        _ => freeDot ??= new SolidColorBrush(Free),
    };

    public void Update(HubData d, Reading? r, DateTimeOffset now)
    {
        var name = d.NameOf(m);
        var grants = d.Grants.Where(g => g.Machine == m).ToList();
        var res = d.Reservations.FirstOrDefault(x => x.Machine == m && x.Until > now);

        title.Text = CardText.Title(name, grants, res);
        var several = grants.Select(g => g.App).Distinct(StringComparer.OrdinalIgnoreCase).Count() > 1;   // the title says one app; with more, each line says whose it is
        details.Text = string.Join("\n", grants.Select(g =>
            CardText.Turn(g, d.Apps, now, name, several) +   // what, who, since when, which part, what the app reported (never a hub guess)
            (g.Group is { } grp && d.Grants.Where(o => o.Group == grp && o.Machine != m).Select(o => d.NameOf(o.Machine)).ToList() is { Count: > 0 } with
                ? $" (with {string.Join(", ", with)})" : "") +
            (g.Stop.Pids.Length == 0 && g.Stop.Units.Length == 0 ? " (can't force-stop)" : "") +
            (g.StopAt is { } at ? (g.StopFailed is null ? $" - stopping ({g.StopWhy})" : "") : ""))
            .Append(CardText.NextLine(WaitLine.Of(d, m), d.NameOf, m, d.Apps)).OfType<string>());   // who waits next for this machine
        details.Visibility = details.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

        if (!m.IsPc)
        {
            var keeper = w.Host.Routes;
            var pairs = keeper.PairUp;
            var lines = new List<string>();
            if (CardText.Via(keeper.Book.Current(m), keeper.Book.Status(m)) is { Length: > 0 } via) lines.Add(via);
            foreach (var l in d.CableLinks.Where(l => l.Has(m) && !l.A.IsPc && !l.B.IsPc))
                if (pairs.GetValueOrDefault(l.Id) is bool up && CardText.Cable(d.NameOf(l.A == m ? l.B : l.A), up) is { } cable) lines.Add(cable);
            route.Text = string.Join("\n", lines);
            route.Visibility = lines.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        // Visual: a bar per reading; Simple: one line of text (Settings, Machine cards)
        var numbers = CardText.HasNumbers(r);
        var bars = numbers && w.CardsVisual;
        if (r is null) readings.Text = "reading...";
        else if (!numbers || bars) readings.Text = r.NoGpu ? "no NVIDIA graphics card - processor and memory only" : "";
        else readings.Text = CardText.Of(r, w.TempUnit);
        readings.Visibility = readings.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (bars)
        {
            var colours = ThemeColours();
            if (metersDrawn.Changed((r, w.TempUnit, Rgba(colours.Accent), Rgba(colours.Secondary)))) ShowMeters(CardMeters.Of(r!, w.TempUnit), colours);
        }
        meters.Visibility = bars ? Visibility.Visible : Visibility.Collapsed;

        busy.Text = string.Join("\n", new[] { CardText.BusyLine(r), CardText.RamLine(r) }.OfType<string>());
        busy.Visibility = busy.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

        var problems = new List<string>();
        if (r is { Reachable: false, NoGpu: false }) problems.Add(r.Why ?? $"{name} is offline");
        problems.AddRange(grants.Where(g => g.StopFailed is not null).Select(g => $"couldn't stop: {g.StopFailed}"));
        if (CardText.Stale(r, now) is { } old) problems.Add(old);   // the readings stopped coming: the numbers above are not now's
        problem.Text = string.Join("\n", problems);
        problem.Visibility = problems.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        recheck.Visibility = r is { Reachable: false, NoGpu: false } || checking ? Visibility.Visible : Visibility.Collapsed;
        letGo.Visibility = grants.Any(g => g.StopFailed is not null) ? Visibility.Visible : Visibility.Collapsed;

        var look = CardText.Dot(problems.Count > 0, grants, res is not null);
        if (dotDrawn.Changed(look)) dot.Fill = DotBrush(look);

        var ignored = d.Ignored.TryGetValue(m, out var ig) ? ig : new List<string>();
        var learned = w.Host.Owners.For(m);
        var ownerOf = Ownership.For(d, m, learned);
        var mine = d.Mine.TryGetValue(m, out var mn) ? mn : null;
        var list = NotAsked.Of(r, grants, ignored, ownerOf, mine);
        // a program from an app's turn (its turn just ended, or the next has begun) shows as that app's
        var theirs = NotAsked.Theirs(r, grants, ignored, ownerOf, mine);
        var yours = NotAsked.Yours(r, grants, mine);
        var left = w.Host.Left.For(m, now);
        var key = string.Join("|", list.Select(p => $"{p.Pid}:{p.Name}:{p.MemGb}")) + "#" + string.Join("|", theirs.Select(t => $"{t.Proc.Pid}:{t.Proc.Name}:{t.Proc.MemGb}:{t.App}:{left(t.Proc)}"))
            + "#" + string.Join("|", yours.Select(p => $"{p.Pid}:{p.Name}:{p.MemGb}")) + "#" + string.Join(",", stopping);
        if (key != notAskedKey)
        {
            notAskedKey = key;
            notAsked.Children.Clear();
            foreach (var (p, app) in theirs)
            {
                var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                var since = left(p);
                var text = new TextBlock { Text = CardText.Theirs(app, p, since), VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
                if (since is not null) text.Foreground = new SolidColorBrush(InUse);   // left running: stands out
                ToolTipService.SetToolTip(text, (learned(p) is null && p.Unit is string unit ? $"{app}'s service {unit} on {name}" : $"Started during {app}'s turn on {name}")
                    + (since is null ? "" : $". No {app} turn on {name} has used it since {since.Value.ToLocalTime():HH:mm}: it may have been left running."));
                var stop = StopButton(p, app);
                row.Children.Add(text);
                row.Children.Add(stop);
                notAsked.Children.Add(row);
            }
            foreach (var p in yours)
            {
                var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                var text = new TextBlock { Text = $"You: {p.Name}" + (p.MemGb is double gb ? $" ({gb:0.0} GB)" : ""), VerticalAlignment = VerticalAlignment.Center };
                ToolTipService.SetToolTip(text, $"You marked it as yours; shown until it closes");
                var stop = StopButton(p, yours: true);
                var notMine = new Button { Content = "Not mine", Padding = new Thickness(8, 1, 8, 2) };
                ToolTipService.SetToolTip(notMine, "Show it under Not asked again");
                var pp = p;
                notMine.Click += (_, _) => w.UnmarkMine(m, pp);
                row.Children.Add(text);
                row.Children.Add(stop);
                row.Children.Add(notMine);
                notAsked.Children.Add(row);
            }
            foreach (var p in list)
            {
                var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                row.Children.Add(new TextBlock { Text = CardText.NotAskedLine(p), VerticalAlignment = VerticalAlignment.Center });
                var stop = StopButton(p);
                var ignore = new Button { Content = "Ignore", Padding = new Thickness(8, 1, 8, 2) };
                ToolTipService.SetToolTip(ignore, $"Don't list {p.Name} on {name} again");
                var me = new Button { Content = "That's me", Padding = new Thickness(8, 1, 8, 2) };
                ToolTipService.SetToolTip(me, $"You started it: show it as yours, not Not asked, until it closes");
                var pp = p;
                ignore.Click += (_, _) => w.Ignore(m, pp.Name);
                me.Click += (_, _) => w.MarkMine(m, pp);
                row.Children.Add(stop);
                row.Children.Add(me);
                row.Children.Add(ignore);
                notAsked.Children.Add(row);
            }
        }
    }

    /// <summary>Programs whose Stop is running now (by pid): their button says "Stopping..." and can't be pressed again,
    /// also when the rows are drawn again meanwhile.</summary>
    private readonly HashSet<int> stopping = new();

    /// <summary>The Stop button beside a listed program (app: the app it belongs to; yours: the user marked it).</summary>
    private Button StopButton(GpuProc p, string? app = null, bool yours = false)
    {
        var busy = stopping.Contains(p.Pid);
        var b = new Button { Content = CardText.StopButton(busy), IsEnabled = !busy, Padding = new Thickness(8, 1, 8, 2) };
        b.Click += async (_, _) => await w.StopNotAsked(m, p, app, yours, on =>
        {
            if (on) stopping.Add(p.Pid); else stopping.Remove(p.Pid);
            b.IsEnabled = !on;   // this button at once; rows drawn again later read the list
            b.Content = CardText.StopButton(on);
        });
        return b;
    }

    private void BuildMenu()
    {
        menu.Items.Clear();
        var d = w.Host.Rules.Snapshot();   // fresh: the card may be a second old
        var now = DateTimeOffset.Now;
        var holder = d.Grants.FirstOrDefault(g => g.Machine == m && g.StopAt is null)?.App;
        var anyGrant = d.Grants.Any(g => g.Machine == m);
        var res = d.Reservations.FirstOrDefault(x => x.Machine == m && x.Until > now);

        var stop = new MenuFlyoutItem { Text = "Stop", IsEnabled = anyGrant };
        stop.Click += (_, _) => w.ConfirmStop(m, holder ?? d.Grants.First(g => g.Machine == m).App);
        menu.Items.Add(stop);

        var sw = new MenuFlyoutSubItem { Text = "Switch to" };
        foreach (var app in d.Ranks.Where(a => !string.Equals(a, holder, StringComparison.OrdinalIgnoreCase)))
        {
            var item = new MenuFlyoutItem { Text = app };
            var to = app;
            item.Click += (_, _) => w.ConfirmSwitch(m, holder, to);
            sw.Items.Add(item);
        }
        sw.IsEnabled = sw.Items.Count > 0;
        menu.Items.Add(sw);

        var reserve = new MenuFlyoutItem { Text = "Reserve..." };
        reserve.Click += (_, _) => w.ReserveDialog(m);
        menu.Items.Add(reserve);

        var cancel = new MenuFlyoutItem { Text = res is null ? "Cancel reserve" : $"Cancel reserve ({res.App})", IsEnabled = res is not null };
        cancel.Click += (_, _) => w.CancelReserve(m);
        menu.Items.Add(cancel);

        // the system itself (name, Linux user, network addresses): the same box as Settings, Systems, Edit
        if (d.Systems.FirstOrDefault(s => s.Key == m.Key) is { } sys)
        {
            menu.Items.Add(new MenuFlyoutSeparator());
            var edit = new MenuFlyoutItem { Text = "Edit system..." };
            edit.Click += (_, _) => w.EditSystemFromCard(sys);
            menu.Items.Add(edit);
        }
    }
}
