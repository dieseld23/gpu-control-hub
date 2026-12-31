using Hub.Core;

namespace Hub.Core.Tests;

/// <summary>A renamed system keeps its look history (rebuilding the sampler would lose the energy baseline), a removed
/// system's token source is disposed, and a Rules change that touches no system doesn't rebuild the set.</summary>
public class SamplerSetTests
{
    private sealed class FakeSampler : ISampler
    {
        public string Name;
        public CancellationToken Token;
        public int Starts;
        public FakeSampler(string name) => Name = name;
        public Reading? Latest => null;
        public void Start(CancellationToken ct) { Token = ct; Starts++; }
        public void Rename(string name) => Name = name;
        public Task CheckNow() => Task.CompletedTask;
    }

    private static readonly SystemInfo Lab = new("lab3", "Lab 3", "192.0.2.30", "user");
    private readonly List<(Machine M, string Name)> made = new();

    private SamplerSet New(CancellationToken stop = default) => new((m, name) => { made.Add((m, name)); return new FakeSampler(name); }, stop);

    [Fact]
    public void SamplerSet_SameSystems_DoesNothing()
    {
        var set = New();
        Assert.True(set.Sync(new[] { Lab }));
        Assert.Equal(new[] { (new Machine("lab3"), "Lab 3"), (Machine.Pc, "This PC") }, made.OrderBy(x => x.M.Key).ToArray());
        Assert.False(set.Sync(new[] { Lab }));
        Assert.Equal(2, made.Count);
    }

    [Fact]
    public void SamplerSet_Rename_KeepsTheSampler()
    {
        var set = New();
        set.Sync(new[] { Lab });
        var before = set.Of(new Machine("lab3"));
        Assert.True(set.Sync(new[] { Lab with { Name = "Lab three", Address = "192.0.2.31" } }));
        Assert.Same(before, set.Of(new Machine("lab3")));
        Assert.Equal("Lab three", ((FakeSampler)before!).Name);
        Assert.Equal(2, made.Count);
    }

    [Fact]
    public void SamplerSet_Remove_CancelsAndDisposes()
    {
        var set = New();
        set.Sync(new[] { Lab });
        set.Start();
        var s = (FakeSampler)set.Of(new Machine("lab3"))!;
        Assert.Equal(1, s.Starts);
        Assert.True(set.Sync(Array.Empty<SystemInfo>()));
        Assert.Null(set.Of(new Machine("lab3")));
        Assert.True(s.Token.IsCancellationRequested);
        Assert.Throws<ObjectDisposedException>(() => s.Token.WaitHandle);   // its source is disposed (no leftover link to the hub's)
        Assert.NotNull(set.Of(Machine.Pc));
    }

    [Fact]
    public void SamplerSet_StartsNewOnesOnlyOnceStarted()
    {
        var set = New();
        set.Sync(new[] { Lab });
        var early = (FakeSampler)set.Of(new Machine("lab3"))!;
        Assert.Equal(0, early.Starts);
        set.Start();
        Assert.Equal(1, early.Starts);
        set.Sync(new[] { Lab, Lab with { Key = "lab4", Name = "Lab 4" } });
        Assert.Equal(1, ((FakeSampler)set.Of(new Machine("lab4"))!).Starts);
        Assert.Equal(1, early.Starts);
    }

    [Fact]
    public void SamplerSet_HubStop_CancelsEvery()
    {
        using var hub = new CancellationTokenSource();
        var set = New(hub.Token);
        set.Sync(new[] { Lab });
        set.Start();
        hub.Cancel();
        Assert.True(((FakeSampler)set.Of(new Machine("lab3"))!).Token.IsCancellationRequested);
        Assert.True(((FakeSampler)set.Of(Machine.Pc)!).Token.IsCancellationRequested);
    }

    [Fact]
    public async Task Sampler_Rename_ShowsTheNewName()
    {
        var s = new Sampler(new Machine("lab3"), new FakeRunner { Answer = (_, _) => new RunResult(255, "", "no route", false) }, new FakeClock(), () => false, name: "Lab 3");
        s.Rename("Lab three");
        await s.LookOnce();
        Assert.Equal("Lab three is offline", s.Latest!.Why);
    }
}
