using System.Text.RegularExpressions;

namespace Hub.Core.Tests;

/// <summary>The hub names no app (it works with any app that registers) and carries nothing personal. The words are kept
/// outside the repo - a file named by HUB_PRIVATE_WORDS, one case-insensitive regex per line (# comments) - so the public
/// copy doesn't list them: .private-words.txt in the repo folder (never committed) or the file HUB_PRIVATE_WORDS names.
/// No file: nothing to check (a public build).</summary>
public class PrivateWordsTests
{

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Hub.slnx"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("Hub.slnx not found above the test folder");
    }

    private static readonly string[] Skip = { "bin", "obj", ".git", ".vs", ".superpowers", "data", "TestResults" };
    private static readonly string[] Kinds = { ".cs", ".xaml", ".txt", ".csv", ".csproj", ".slnx", ".md", ".ps1", ".vbs", ".yml", ".yaml", ".json", ".js", ".py", ".psm1", ".gitignore", ".gitattributes", ".manifest" };

    /// <summary>The files git tracks (and new ones it doesn't ignore); every file when git isn't there.</summary>
    private static IEnumerable<string> RepoFiles(string root)
    {
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo("git", "ls-files -z --cached --others --exclude-standard")
                { WorkingDirectory = root, RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true };
            using var p = System.Diagnostics.Process.Start(psi)!;
            var text = p.StandardOutput.ReadToEnd();
            p.WaitForExit();
            if (p.ExitCode == 0)
                return text.Split('\0', StringSplitOptions.RemoveEmptyEntries).Select(r => Path.Combine(root, r.Replace('/', Path.DirectorySeparatorChar))).Where(File.Exists).ToList();
        }
        catch (System.ComponentModel.Win32Exception) { }
        return Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories);
    }

    [Fact]
    public void NoPrivateWords_InTheRepo()
    {
        var root = RepoRoot();
        var list = Environment.GetEnvironmentVariable("HUB_PRIVATE_WORDS") is { Length: > 0 } e ? e : Path.Combine(root, ".private-words.txt");
        if (!File.Exists(list)) return;
        var words = File.ReadAllLines(list).Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith('#'))
            .Select(l => new Regex(l, RegexOptions.IgnoreCase)).ToList();
        var hits = new List<string>();
        foreach (var f in RepoFiles(root))
        {
            var rel = Path.GetRelativePath(root, f);
            if (rel == ".private-words.txt" || rel.Split(Path.DirectorySeparatorChar).Any(p => Skip.Contains(p) || p.StartsWith("bin-"))) continue;
            if (!Kinds.Any(k => f.EndsWith(k, StringComparison.OrdinalIgnoreCase))) continue;
            var lines = File.ReadAllLines(f);
            for (var i = 0; i < lines.Length; i++)
                if (words.FirstOrDefault(w => w.IsMatch(lines[i])) is { } w)
                    hits.Add($"{rel}:{i + 1} [{w}]: {lines[i].Trim()[..Math.Min(140, lines[i].Trim().Length)]}");
        }
        Assert.True(hits.Count == 0, $"{hits.Count} lines carry a private word:\n" + string.Join("\n", hits.Take(80)));
    }
}
