namespace Hub.Core.Tests;

/// <summary>A folder of its own for one test, gone when the test ends.</summary>
internal sealed class TempDir(string prefix) : IDisposable
{
    public string Path { get; } = Directory.CreateTempSubdirectory(prefix).FullName;
    public void Dispose() => Directory.Delete(Path, true);
}
