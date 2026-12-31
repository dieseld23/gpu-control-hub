using Microsoft.UI.Xaml.Media;

namespace Hub.App;

/// <summary>One Log page row for the list's template: the text, its colour mark (none for plain lines) and text colour.</summary>
public sealed class LogRowItem(string text, Brush? mark, Brush fore)
{
    public string Text { get; } = text;
    public Brush? Mark { get; } = mark;
    public Brush Fore { get; } = fore;
}
