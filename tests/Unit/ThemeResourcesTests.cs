using System.Text.RegularExpressions;
using System.Xml.Linq;
using Xunit;

namespace ScanBridge.Tests.Unit;

/// <summary>
/// Guards the shared theme without WPF: the XAML is parsed as plain XML, so these run on Linux.
/// A missing resource key is a runtime XamlParseException on the first window that uses it, and
/// WPF cannot be built here, so this is the cheapest place to catch a typo.
/// </summary>
public sealed class ThemeResourcesTests
{
    private static readonly XNamespace X = "http://schemas.microsoft.com/winfx/2006/xaml";

    // {DynamicResource Key} / {StaticResource Key}; skips {x:Type ...} and {x:Static ...} forms,
    // which are implicit-style and system keys rather than keys defined in our dictionaries.
    private static readonly Regex Reference =
        new(@"\{\s*(?:DynamicResource|StaticResource)\s+([^\s{}]+)\s*\}", RegexOptions.Compiled);

    [Fact]
    public void Light_and_dark_tokens_define_the_same_keys()
    {
        string ui = Path.Combine(FindRepoRoot(), "src", "ScanBridge.Common.Ui");
        var light = KeysOf(Path.Combine(ui, "Tokens.Light.xaml"));
        var dark = KeysOf(Path.Combine(ui, "Tokens.Dark.xaml"));

        Assert.NotEmpty(light);
        Assert.Empty(light.Except(dark));
        Assert.Empty(dark.Except(light));
    }

    [Fact]
    public void Every_referenced_resource_key_is_defined()
    {
        string root = FindRepoRoot();
        string ui = Path.Combine(root, "src", "ScanBridge.Common.Ui");

        // Everything the shared dictionaries define; any window that merges Theme.xaml sees it.
        var shared = Directory.GetFiles(ui, "*.xaml").SelectMany(KeysOf).ToHashSet();

        var missing = new List<string>();
        string[] dirs =
        [
            ui,
            Path.Combine(root, "src", "ScanBridge.Client"),
            Path.Combine(root, "src", "ScanBridge.Setup"),
        ];

        foreach (string file in dirs.SelectMany(d => Directory.GetFiles(d, "*.xaml")))
        {
            var local = KeysOf(file);
            foreach (string key in ReferencesIn(file))
            {
                if (!shared.Contains(key) && !local.Contains(key))
                    missing.Add($"{Path.GetFileName(file)}: {key}");
            }
        }

        Assert.True(missing.Count == 0, "Undefined resource keys:" + Environment.NewLine +
                                        string.Join(Environment.NewLine, missing));
    }

    private static HashSet<string> KeysOf(string file) =>
        XDocument.Load(file).Descendants()
            .Select(e => (string?)e.Attribute(X + "Key"))
            .Where(k => k is not null)
            .Select(k => k!)
            .ToHashSet();

    private static IEnumerable<string> ReferencesIn(string file) =>
        XDocument.Load(file).Descendants()
            .SelectMany(e => e.Attributes())
            .SelectMany(a => Reference.Matches(a.Value).Select(m => m.Groups[1].Value));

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
