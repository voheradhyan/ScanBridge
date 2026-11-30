using System.Text.RegularExpressions;
using Xunit;

namespace ScanBridge.Tests.Unit;

/// <summary>
/// The suite describes itself on its own terms: no other vendor's product or company name
/// appears in code, comments or documentation. Microsoft/Windows technology names and the
/// test host applications are not covered here and stay.
/// </summary>
public class NoThirdPartyNamesTest
{
    private static readonly Regex Banned = new(
        @"tsscan|tsprint|terminal\s*works|thinprint|fabulatech|scanredirector|comparable\s+to|functionally\s+comparable",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // Directories that hold build output, VCS data or local-only agent notes.
    private static readonly HashSet<string> SkippedDirs = new(StringComparer.OrdinalIgnoreCase)
        { ".git", "bin", "obj", ".superpowers", ".claude" };

    [Fact]
    public void Repository_mentions_no_third_party_products()
    {
        string root = FindRepoRoot();
        string self = Path.GetFullPath(
            Path.Combine(root, "tests", "Unit", "NoThirdPartyNamesTest.cs"));
        var hits = new List<string>();

        foreach (string file in EnumerateFiles(root))
        {
            if (string.Equals(Path.GetFullPath(file), self, StringComparison.OrdinalIgnoreCase)) continue;
            if (IsBinary(file)) continue;

            // Whole-text match, so a name wrapped across a line break is still caught.
            string text = File.ReadAllText(file);
            foreach (Match m in Banned.Matches(text))
            {
                int line = 1 + text.AsSpan(0, m.Index).Count('\n');
                hits.Add($"{Path.GetRelativePath(root, file)}:{line}: {m.Value}");
            }
        }

        // File and directory names count too.
        foreach (string path in EnumerateEntries(root))
        {
            string rel = Path.GetRelativePath(root, path);
            if (Banned.IsMatch(rel)) hits.Add($"{rel}: (path name)");
        }

        Assert.True(hits.Count == 0, "Third-party names found:\n" + string.Join("\n", hits));
    }

    /// <summary>The repo root is the directory holding a .git entry (a folder, or a file in a worktree).</summary>
    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            string git = Path.Combine(dir.FullName, ".git");
            if (Directory.Exists(git) || File.Exists(git)) return dir.FullName;
            dir = dir.Parent;
        }
        throw new InvalidOperationException("Repository root (a directory containing .git) not found.");
    }

    private static IEnumerable<string> EnumerateFiles(string dir)
    {
        foreach (string f in Directory.EnumerateFiles(dir)) yield return f;
        foreach (string d in Directory.EnumerateDirectories(dir))
        {
            if (SkippedDirs.Contains(Path.GetFileName(d))) continue;
            foreach (string f in EnumerateFiles(d)) yield return f;
        }
    }

    private static IEnumerable<string> EnumerateEntries(string dir)
    {
        foreach (string f in Directory.EnumerateFiles(dir)) yield return f;
        foreach (string d in Directory.EnumerateDirectories(dir))
        {
            if (SkippedDirs.Contains(Path.GetFileName(d))) continue;
            yield return d;
            foreach (string e in EnumerateEntries(d)) yield return e;
        }
    }

    private static bool IsBinary(string file)
    {
        using var s = File.OpenRead(file);
        var buf = new byte[Math.Min(8192, s.Length)];
        int n = s.Read(buf, 0, buf.Length);
        return Array.IndexOf(buf, (byte)0, 0, n) >= 0;
    }
}
