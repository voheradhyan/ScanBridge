using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;

namespace ScanBridge.Common.Ui;

/// <summary>
/// Makes the shared theme follow Windows: the app theme (light or dark), live, and high contrast.
///
/// XAML cannot read the registry, so the light tokens live in Tokens.Light.xaml (merged by
/// Theme.xaml) and this writes the right set into the scope's own dictionary, which wins over
/// merged ones. Every style uses DynamicResource, so replacing a token repaints the window
/// without re-creating anything.
///
/// High contrast: when Windows is in a high-contrast theme the person has chosen their own
/// colours, and custom brand colours would override that choice (and often fail it). Every token
/// is then replaced by the matching system brush instead.
/// </summary>
public static class ThemeManager
{
    private const string LightTokens = "pack://application:,,,/ScanBridge.Common.Ui;component/Tokens.Light.xaml";
    private const string DarkTokens = "pack://application:,,,/ScanBridge.Common.Ui;component/Tokens.Dark.xaml";

    /// <summary>
    /// When set, <see cref="IsDark"/> returns this instead of reading Windows. For tools that
    /// render the windows in a chosen theme (the CI screenshot run); the app never sets it.
    /// </summary>
    internal static bool? ForcedDark { get; set; }

    /// <summary>True when the Windows app mode is Dark. Light if it cannot be read.</summary>
    public static bool IsDark()
    {
        if (ForcedDark is { } forced) return forced;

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

    /// <summary>
    /// Writes the tokens that match Windows right now into <paramref name="scope"/>: system
    /// colours in high contrast, otherwise the dark or light set. Safe to call repeatedly.
    /// </summary>
    public static void Apply(ResourceDictionary scope)
    {
        if (SystemParameters.HighContrast)
        {
            var light = new ResourceDictionary { Source = new Uri(LightTokens, UriKind.Absolute) };
            foreach (object key in light.Keys)
                scope[key] = SystemBrushFor(key as string ?? string.Empty);
            return;
        }

        var tokens = new ResourceDictionary
        {
            Source = new Uri(IsDark() ? DarkTokens : LightTokens, UriKind.Absolute),
        };
        foreach (object key in tokens.Keys)
            scope[key] = tokens[key];
    }

    /// <summary>
    /// Applies the theme to <paramref name="window"/> (and any <paramref name="extraScopes"/>,
    /// such as a user control that merges the theme into its own resources), keeps it in step with
    /// Windows while the window is open, and stops listening when the window closes.
    /// </summary>
    public static void Attach(Window window, params ResourceDictionary[] extraScopes)
    {
        void ApplyAll()
        {
            Apply(window.Resources);
            foreach (ResourceDictionary scope in extraScopes) Apply(scope);
        }

        ApplyAll();

        // SystemEvents raises on its own thread; hop to the window's dispatcher. A theme switch
        // arrives as General, a high-contrast switch as Accessibility or Color.
        void OnChanged(object? sender, UserPreferenceChangedEventArgs e)
        {
            if (e.Category is not (UserPreferenceCategory.General or UserPreferenceCategory.Color
                or UserPreferenceCategory.Accessibility)) return;

            window.Dispatcher.BeginInvoke(new Action(ApplyAll));
        }

        SystemEvents.UserPreferenceChanged += OnChanged;
        window.Closed += (_, _) => SystemEvents.UserPreferenceChanged -= OnChanged;
    }

    /// <summary>The system brush that stands in for a token in high contrast.</summary>
    private static Brush SystemBrushFor(string key) => key switch
    {
        "Rb.Bg" or "Rb.Surface" or "Rb.Header" => SystemColors.WindowBrush,
        "Rb.SurfaceAlt" or "Rb.Hover" or "Rb.HeaderTile" or "Rb.HeaderTileDim" => SystemColors.ControlBrush,
        "Rb.Accent" => SystemColors.HotTrackBrush,
        "Rb.AccentHover" => SystemColors.WindowTextBrush,
        "Rb.OnAccent" => SystemColors.WindowBrush,
        "Rb.Teal" or "Rb.Focus" => SystemColors.HighlightBrush,
        "Rb.HeaderAmber" => SystemColors.HighlightBrush,
        // Everything else is text, outlines or a status colour. Status stays legible because
        // every status is also carried by a glyph and a word, never by colour alone.
        _ => SystemColors.WindowTextBrush,
    };
}
