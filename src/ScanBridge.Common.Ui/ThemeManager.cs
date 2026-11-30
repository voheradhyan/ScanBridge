using System.Windows;
using Microsoft.Win32;

namespace ScanBridge.Common.Ui;

/// <summary>
/// Makes the shared theme follow the Windows app theme.
///
/// XAML cannot read the registry, so the light tokens live in Tokens.Light.xaml (merged by
/// Theme.xaml) and this copies the dark ones over them when Windows is set to dark apps.
/// Values are written into the scope's own dictionary, which wins over merged ones, and every
/// style uses DynamicResource, so nothing has to be re-created.
/// </summary>
public static class ThemeManager
{
    private const string DarkTokens = "pack://application:,,,/ScanBridge.Common.Ui;component/Tokens.Dark.xaml";

    /// <summary>True when the Windows app mode is Dark. Light if it cannot be read.</summary>
    public static bool IsDark()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("AppsUseLightTheme") is int light && light == 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Applies the dark tokens to <paramref name="scope"/> if Windows is in dark mode.</summary>
    public static void Apply(ResourceDictionary scope)
    {
        if (!IsDark()) return;

        var dark = new ResourceDictionary { Source = new Uri(DarkTokens, UriKind.Absolute) };
        foreach (object key in dark.Keys)
            scope[key] = dark[key];
    }
}
