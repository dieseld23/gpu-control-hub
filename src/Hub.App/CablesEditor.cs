using Hub.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Hub.App;

/// <summary>The cables section of the Edit system box: one row per cable this system has (the machine at the other end
/// picked from a drop-down, this end's address, the other end's address); "Add a Thunderbolt cable" adds a row, the
/// cross removes one. Saved through CableEdits.Plan.</summary>
internal sealed class CablesEditor
{
    private readonly StackPanel rows = new() { Spacing = 6 };
    private readonly List<Machine> others;
    private readonly HubData d;

    public StackPanel View { get; }

    public CablesEditor(HubData d, Machine me)
    {
        this.d = d;
        others = d.Machines().Where(m => m != me).ToList();
        var add = new Button { Content = "Add a Thunderbolt cable" };
        add.Click += (_, _) => AddRow(null, CableEdits.DefaultLabel, Machine.Pc, "", "");
        View = new StackPanel
        {
            Spacing = 6,
            Children = { new TextBlock { Text = "Cables (Thunderbolt): this end's address, then the other end and its address", TextWrapping = TextWrapping.Wrap }, rows, add },
        };
        foreach (var r in CableEdits.RowsFor(me, d.CableLinks)) AddRow(r.Id, r.Label, r.Other, r.Mine, r.Theirs);
    }

    private void AddRow(string? id, string label, Machine other, string mine, string theirs)
    {
        var my = new TextBox { Text = mine, PlaceholderText = "this end", Width = 130 };
        var pick = new ComboBox { Width = 130, VerticalAlignment = VerticalAlignment.Center };
        foreach (var m in others) pick.Items.Add(d.NameOf(m));
        pick.SelectedIndex = Math.Max(0, others.IndexOf(other));
        var their = new TextBox { Text = theirs, PlaceholderText = "other end", Width = 130 };
        var remove = new Button { Content = "✕", VerticalAlignment = VerticalAlignment.Center };
        ToolTipService.SetToolTip(remove, "Remove this cable");
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { my, pick, their, remove }, Tag = (id, label) };
        remove.Click += (_, _) => rows.Children.Remove(row);
        rows.Children.Add(row);
    }

    public IReadOnlyList<CableRow> Read() =>
        rows.Children.OfType<StackPanel>().Select(r =>
        {
            var (id, label) = ((string?, string))r.Tag;
            var pick = (ComboBox)r.Children[1];
            return new CableRow(id, label, others[Math.Max(0, pick.SelectedIndex)], ((TextBox)r.Children[0]).Text, ((TextBox)r.Children[2]).Text);
        }).ToList();
}
