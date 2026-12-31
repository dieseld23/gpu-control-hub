using Hub.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Hub.App;

// Settings: the systems and the cable links.
public sealed partial class MainWindow
{
    private string systemsKey = "";

    // ---- Settings: systems - add, edit (name, address, user) and remove them; a new one shows what to run on it ----

    private void RefreshSystems(HubData d)
    {
        var key = string.Join("|", d.Systems.Select(s => $"{s.Key},{s.Name},{s.User},{WindowText.NetworksText(SystemInfo.NetworksOf(s))}")) + "#" +
                  string.Join("|", d.CableLinks.Select(l => $"{l.Id},{l.Label},{l.A.Key},{l.AddressA},{l.B.Key},{l.AddressB},{l.BackupOnly}"));
        if (key == systemsKey && SystemsList.Children.Count > 0) return;
        systemsKey = key;
        SystemsList.Children.Clear();
        SystemsList.Children.Add(Wrap("This PC (pc) - this computer, always there"));
        foreach (var s in d.Systems)
        {
            var sys = s;
            var nets = string.Join(", ", SystemInfo.NetworksOf(s).Select(n => $"{n.Label} {n.Address}"));
            SystemsList.Children.Add(Row($"{s.Name} ({s.Key}) - {s.User}: {nets}",
                ("Edit", () => EditSystem(sys)), (WindowText.SetupButton, () => ShowSetup(sys, null)), ("Check", () => RunCheck(sys)), ("Remove", () => RemoveSystem(sys))));
        }
        CableLinksList.Children.Clear();
        if (d.CableLinks.Count == 0) CableLinksList.Children.Add(Wrap("None yet."));
        foreach (var l in d.CableLinks)
        {
            var link = l;
            CableLinksList.Children.Add(Row($"{l.Label}: {d.NameOf(l.A)} {l.AddressA} <-> {d.NameOf(l.B)} {l.AddressB}" + (l.BackupOnly ? " (backup only)" : ""),
                ("Edit", () => EditCableLink(link)), ("Remove", () => RemoveCableLink(link))));
        }
    }

    /// <summary>A Settings row: text, then buttons.</summary>
    private static Grid Row(string text, params (string Label, Func<Task> Act)[] buttons)
    {
        var row = new Grid { ColumnSpacing = 6 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var t = Wrap(text);
        t.VerticalAlignment = VerticalAlignment.Center;
        row.Children.Add(t);
        for (var i = 0; i < buttons.Length; i++)
        {
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var (label, act) = buttons[i];
            var b = new Button { Content = label, Padding = new Thickness(8, 2, 8, 2) };
            b.Click += async (_, _) => await act();
            Grid.SetColumn(b, i + 1);
            row.Children.Add(b);
        }
        return row;
    }

    private static TextBox Field(string header, string text = "", bool readOnly = false) =>
        new() { Header = header, Text = text, IsReadOnly = readOnly, MinWidth = 320 };

    private async void AddSystem_Click(object sender, RoutedEventArgs e)
    {
        var key = Field("Key (what apps ask for, e.g. lab3)");
        var name = Field("Name (shown)");
        var nets = new NetworksEditor(Array.Empty<NetAddress>());
        var user = Field("Linux user on it");
        var panel = new StackPanel { Spacing = 8, Children = { key, name, nets.View, user } };
        SystemInfo? s = null;
        string? Save()
        {
            if (nets.Read(out var bad) is not { } list) return bad ?? "check the network addresses";
            var next = new SystemInfo(key.Text.Trim(), name.Text.Trim(), list[0].Address, user.Text.Trim(), list);
            var r = host.Rules.SaveSystem(next, isNew: true);
            if (!r.Ok) return r.Why ?? "refused";
            s = next;
            return null;
        }
        if (await Ask("Add a system", panel, "Add", check: Save) != ContentDialogResult.Primary || s is null) return;
        var sshErr = await host.Ssh.Apply(s.Key, s.Address, s.User);   // makes the ssh shortcut; the hub moves it to the best route after
        await ShowSetup(s, sshErr);
    }

    private async Task ShowSetup(SystemInfo s, string? sshErr)
    {
        var pub = host.Ssh.PublicKey();
        var panel = new StackPanel { Spacing = 8 };
        if (sshErr is not null) panel.Children.Add(Wrap("The ssh shortcut wasn't changed: " + sshErr));
        if (pub is null)
        {
            panel.Children.Add(Wrap(WindowText.NoKeyYet));
            panel.Children.Add(Field("Run on this PC", "ssh-keygen -t ed25519", readOnly: true));
            await Ask($"Set up {s.Name}", panel, "OK", "");
            return;
        }
        var cmd = SystemSetup.Command(pub);
        panel.Children.Add(Wrap($"Run this in {s.Name}'s terminal (Ubuntu; it asks for that machine's password once), then press Check."));
        var box = new TextBox { Text = cmd, IsReadOnly = true, TextWrapping = TextWrapping.Wrap, AcceptsReturn = true, MinWidth = 420 };
        var copy = new Button { Content = "Copy" };
        copy.Click += (_, _) =>
        {
            var p = new Windows.ApplicationModel.DataTransfer.DataPackage();
            p.SetText(cmd);
            Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(p);
        };
        panel.Children.Add(box);
        panel.Children.Add(copy);
        if (await Ask($"Set up {s.Name}", panel, "Check", "Later") == ContentDialogResult.Primary) await RunCheck(s);
    }

    private async Task RunCheck(SystemInfo s)
    {
        var c = await host.Check(s.Key);
        var text = !c.Reached ? string.Join("\n", c.Problems)
            : $"Reached {s.Name}.\nGraphics card: {c.Gpu ?? "none found"}\nProcessor power readable: {(c.Energy ? "yes" : "no")}\n" +
              $"User services kept after logout: {(c.Linger ? "yes" : "no")}" + (c.Problems.Count > 0 ? "\n\n" + string.Join("\n", c.Problems) : "\n\nAll set.");
        if (WindowText.OfferSetup(c))
        {
            var panel = new StackPanel { Spacing = 8, Children = { Wrap(text) } };
            if (await Ask($"Check {s.Name}", panel, "Show setup command", "Close") == ContentDialogResult.Primary) await ShowSetup(s, null);
        }
        else await Tell($"Check {s.Name}", text);
    }

    /// <summary>Edit system... in a laptop card's menu: the same box as Settings, then the card shows the change.</summary>
    internal async void EditSystemFromCard(SystemInfo s)
    {
        try { await EditSystem(s); }
        catch (Exception e) { host.Log.Line($"edit system: {e.Message}"); }
        Refresh();
    }

    private async Task EditSystem(SystemInfo s)
    {
        var name = Field("Name (shown)", s.Name);
        var nets = new NetworksEditor(SystemInfo.NetworksOf(s));
        var user = Field("Linux user on it", s.User);
        var me = new Machine(s.Key);
        var cables = new CablesEditor(host.Rules.Snapshot(), me);
        var panel = new StackPanel { Spacing = 8, Children = { Wrap($"Key: {s.Key}"), name, nets.View, cables.View, user,
            Wrap($"Apps that use ssh {s.Key} follow the hub: a cable to this PC first, then these addresses in order. An app with its own copy of an address needs changing there.") } };
        SystemInfo? next = null;
        string? Save()
        {
            if (nets.Read(out var bad) is not { } list) return bad ?? "check the network addresses";
            var edited = s with { Name = name.Text.Trim(), Address = list[0].Address, User = user.Text.Trim(), Networks = list };
            var r = host.Rules.SaveSystem(edited, isNew: false);
            if (!r.Ok) return r.Why ?? "refused";
            var (save, remove) = CableEdits.Plan(me, host.Rules.Snapshot().CableLinks, cables.Read());
            foreach (var (link, isNew) in save)
                if (host.Rules.SaveCableLink(link, isNew) is { Ok: false } c) return $"cable: {c.Why ?? "refused"}";
            foreach (var id in remove)
                if (host.Rules.RemoveCableLink(id) is { Ok: false } c) return $"cable: {c.Why ?? "refused"}";
            next = edited;
            return null;
        }
        var answer = await Ask($"Edit {s.Name}", panel, "Save", check: Save);
        Refresh();
        if (answer != ContentDialogResult.Primary || next is null) return;
        // the route keeper moves the shortcut to the best address on its next round; a new user is written now, at the
        // address the shortcut already has (the keeper owns HostName)
        if (next.User != s.User)
        {
            if (await host.Ssh.Apply(next.Key, null, next.User) is { } err) await Tell("The ssh shortcut wasn't changed", err);
        }
    }

    private async Task RemoveSystem(SystemInfo s)
    {
        if (await Ask($"Remove {s.Name}?", Wrap($"The hub stops handing out {s.Name}. Its ssh shortcut stays."), "Remove") != ContentDialogResult.Primary) return;
        var r = host.Rules.RemoveSystem(s.Key);
        if (!r.Ok) await Tell("Can't remove it", r.Why ?? "refused");
        Refresh();
    }

    private async void AddCableLink_Click(object sender, RoutedEventArgs e) => await CableLinkDialog(null);
    private Task EditCableLink(CableLink l) => CableLinkDialog(l);

    /// <summary>Add (l null) or edit a cable link: a label, the two machines (This PC included) and each end's address.</summary>
    private async Task CableLinkDialog(CableLink? l)
    {
        var d = host.Rules.Snapshot();
        var machines = d.Machines().ToList();
        ComboBox Pick(string header, Machine? sel)
        {
            var c = new ComboBox { Header = header, MinWidth = 320 };
            foreach (var m in machines) c.Items.Add(d.NameOf(m));
            c.SelectedIndex = sel is { } s ? machines.IndexOf(s) : -1;
            return c;
        }
        var label = Field("Label (e.g. Thunderbolt)", l?.Label ?? "Thunderbolt");
        var a = Pick("One end", l?.A ?? Machine.Pc);
        var addrA = Field("Its address on the cable", l?.AddressA ?? "");
        var b = Pick("Other end", l?.B);
        var addrB = Field("Its address on the cable", l?.AddressB ?? "");
        var backup = new CheckBox { Content = "Backup only (measured slower than the network: used last)", IsChecked = l?.BackupOnly ?? false };
        var panel = new StackPanel { Spacing = 8, Children = { label, a, addrA, b, addrB, backup,
            Wrap("Only the two ends use a cable. The hub checks it and falls back to the network addresses while it's down.") } };
        string? Save()
        {
            if (a.SelectedIndex < 0 || b.SelectedIndex < 0) return "pick both ends";
            var next = new CableLink(l?.Id ?? "", label.Text.Trim(), machines[a.SelectedIndex], addrA.Text.Trim(), machines[b.SelectedIndex], addrB.Text.Trim(), backup.IsChecked == true);
            var r = host.Rules.SaveCableLink(next, isNew: l is null);
            return r.Ok ? null : r.Why ?? "refused";
        }
        await Ask(l is null ? "Add a cable link" : $"Edit {l.Label}", panel, l is null ? "Add" : "Save", check: Save);
        Refresh();
    }

    private async Task RemoveCableLink(CableLink l)
    {
        if (await Ask($"Remove {l.Label}?", Wrap("The hub stops using this cable; its ends' setup stays."), "Remove") != ContentDialogResult.Primary) return;
        var r = host.Rules.RemoveCableLink(l.Id);
        if (!r.Ok) await Tell("Can't remove it", r.Why ?? "refused");
        Refresh();
    }
}
