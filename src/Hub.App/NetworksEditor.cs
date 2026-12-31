using Hub.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Hub.App;

/// <summary>The network addresses in the Add and Edit system boxes: one row per address, best first - a label picked from
/// a drop-down (WindowText.LabelsFor) and the address typed in. "Add an address" adds a row; the cross removes one.</summary>
internal sealed class NetworksEditor
{
    private readonly StackPanel rows = new() { Spacing = 6 };

    public StackPanel View { get; }

    public NetworksEditor(IReadOnlyList<NetAddress> start)
    {
        var add = new Button { Content = "Add an address" };
        add.Click += (_, _) => AddRow(WindowText.NetworkLabels[rows.Children.Count == 0 ? 0 : 1], "");
        View = new StackPanel
        {
            Spacing = 6,
            Children = { new TextBlock { Text = "Network addresses, best first", TextWrapping = TextWrapping.Wrap }, rows, add },
        };
        foreach (var n in start) AddRow(n.Label, n.Address);
        if (start.Count == 0) AddRow(WindowText.NetworkLabels[0], "");
    }

    private void AddRow(string label, string address)
    {
        var labels = WindowText.LabelsFor(label);
        var pick = new ComboBox { ItemsSource = labels, Width = 120, VerticalAlignment = VerticalAlignment.Center };
        pick.SelectedIndex = Math.Max(0, labels.ToList().IndexOf(label));
        var ip = new TextBox { Text = address, PlaceholderText = "192.0.2.20", Width = 210 };
        var remove = new Button { Content = "✕", VerticalAlignment = VerticalAlignment.Center };
        ToolTipService.SetToolTip(remove, "Remove this address");
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { pick, ip, remove } };
        remove.Click += (_, _) => rows.Children.Remove(row);
        rows.Children.Add(row);
    }

    /// <summary>The rows as network addresses; null and why when a row is wrong or none has an address.</summary>
    public IReadOnlyList<NetAddress>? Read(out string? why) =>
        WindowText.FromRows(rows.Children.OfType<StackPanel>()
            .Select(r => (((ComboBox)r.Children[0]).SelectedItem as string ?? "", ((TextBox)r.Children[1]).Text)), out why);
}
