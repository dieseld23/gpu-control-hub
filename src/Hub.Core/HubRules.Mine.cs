namespace Hub.Core;

public sealed partial class HubRules
{
    /// <summary>"That's me" on a Not asked line (a program the user started themselves, such as an editor or a game): that
    /// program, by pid and name, shows as the user's until it closes. Shown only: the machine isn't held for it.</summary>
    public void MarkMine(Machine m, int pid, string name)
    {
        lock (gate)
        {
            if (!d.Mine.TryGetValue(m, out var list)) d.Mine[m] = list = new();
            var p = new MineProc(pid, name);
            if (!list.Contains(p)) list.Add(p);
            Say($"you marked {name} on {d.NameOf(m)} as yours");
        }
        Notify();
    }

    public void UnmarkMine(Machine m, int pid)
    {
        lock (gate)
        {
            if (!d.Mine.TryGetValue(m, out var list)) return;
            foreach (var p in list.Where(x => x.Pid == pid).ToList())
            {
                list.Remove(p);
                Say($"{p.Name} on {d.NameOf(m)} is no longer marked as yours");
            }
            if (list.Count == 0) d.Mine.Remove(m);
        }
        Notify();
    }

    /// <summary>Forgets the user's programs a look no longer lists (closed; the pid may be used again). An offline or
    /// missing look changes nothing.</summary>
    public void ForgetGoneMine(Machine m, Reading? r)
    {
        if (r is null || !r.Reachable) return;
        var changed = false;
        lock (gate)
        {
            if (!d.Mine.TryGetValue(m, out var list)) return;
            var listed = r.Compute.Select(p => new MineProc(p.Pid, p.Name)).ToHashSet();
            foreach (var p in list.Where(x => !listed.Contains(x)).ToList())
            {
                list.Remove(p);
                Say($"your {p.Name} on {d.NameOf(m)} closed");
                changed = true;
            }
            if (list.Count == 0) d.Mine.Remove(m);
        }
        if (changed) Notify();
    }
}
