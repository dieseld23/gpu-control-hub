namespace Hub.Core;

public sealed partial class HubRules
{
    /// <summary>The user's Ignore on a "Not asked" line: remembered by program name for that machine.</summary>
    public void Ignore(Machine m, string name)
    {
        lock (gate)
        {
            if (!d.Ignored.TryGetValue(m, out var list)) d.Ignored[m] = list = new();
            if (!list.Any(x => Same(x, name))) list.Add(name);
            Say($"ignoring {name} on {d.NameOf(m)}");
        }
        Notify();
    }

    public void Unignore(Machine m, string name)
    {
        lock (gate)
        {
            if (d.Ignored.TryGetValue(m, out var list)) list.RemoveAll(x => Same(x, name));
            Say($"no longer ignoring {name} on {d.NameOf(m)}");
        }
        Notify();
    }
}
