using System.Text;
using Xunit;

namespace ScanBridge.Tests.Unit;

/// <summary>
/// The suite's icons are Fluent glyphs from the system icon font, never emoji. Emoji render
/// differently on every Windows build, and in some fonts as a coloured bitmap that ignores the
/// theme. Glyph code points live in the private-use area (U+E000..), outside these ranges.
/// Reads files only, so it runs anywhere.
/// </summary>
public sealed class NoEmojiInUiTest
{
    private static readonly string[] SkippedDirectories = [".git", "bin", "obj", ".superpowers", ".claude"];

    [Fact]
    public void Xaml_and_ui_strings_contain_no_emoji()
    {
        string root = FindRepoRoot();
        var hits = new List<string>();

        foreach (string file in EnumerateFiles(Path.Combine(root, "src")))
        {
            if (!file.EndsWith(".xaml", StringComparison.OrdinalIgnoreCase) &&
                !file.EndsWith(".xaml.cs", StringComparison.OrdinalIgnoreCase))
                continue;

            int lineNo = 1;
            foreach (string line in File.ReadAllText(file, Encoding.UTF8).Split('\n'))
            {
                foreach (Rune r in line.EnumerateRunes())
                {
                    if (IsEmoji(r.Value))
                        hits.Add($"{Path.GetRelativePath(root, file)}:{lineNo} U+{r.Value:X4}");
                }
                lineNo++;
            }
        }

        Assert.True(hits.Count == 0, "Emoji found:" + Environment.NewLine + string.Join(Environment.NewLine, hits));
    }

    private static bool IsEmoji(int cp) =>
        cp is >= 0x1F300 and <= 0x1FAFF
        or >= 0x2600 and <= 0x27BF
        or >= 0x1F000 and <= 0x1F2FF;

    private static IEnumerable<string> EnumerateFiles(string dir)
    {
        if (!Directory.Exists(dir)) yield break;

        foreach (string file in Directory.GetFiles(dir))
            yield return file;

        foreach (string sub in Directory.GetDirectories(dir))
        {
            if (SkippedDirectories.Contains(Path.GetFileName(sub), StringComparer.OrdinalIgnoreCase)) continue;
            foreach (string file in EnumerateFiles(sub))
                yield return file;
        }
    }

    /// <summary>Walks up from the test binary to the folder holding .git (a file in a worktree).</summary>
    private static string FindRepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            string git = Path.Combine(dir.FullName, ".git");
            if (Directory.Exists(git) || File.Exists(git)) return dir.FullName;
        }
        throw new InvalidOperationException("Repository root (.git) not found above " + AppContext.BaseDirectory);
    }
}
