namespace Hub.Core;

/// <summary>Says when a window list must be drawn again: its key changed, or it was never drawn.</summary>
public sealed class RedrawGate
{
    private string? last;   // null until the first draw, so an empty list still gets its "None" line

    public bool Changed(string key)
    {
        if (key == last) return false;
        last = key;
        return true;
    }
}

/// <summary>The same check for any value the window shows (a bar's fill, a colour, the reading a card's bars were drawn
/// from): true when it differs from the one last given, or none was given yet. The window then sets a property only
/// when its value changed, instead of every second or every frame.</summary>
public sealed class RedrawGate<T>
{
    private bool drawn;
    private T? last;

    public bool Changed(T value)
    {
        if (drawn && EqualityComparer<T>.Default.Equals(last, value)) return false;
        drawn = true;
        last = value;
        return true;
    }

    /// <summary>The next value counts as new, whatever it is (what was drawn from the last one is gone).</summary>
    public void Forget() => drawn = false;
}
