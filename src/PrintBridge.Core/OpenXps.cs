namespace PrintBridge.Core;

/// <summary>
/// Telling OpenXPS from Microsoft XPS (review finding I8, ruling R16).
///
/// The v4 "Microsoft XPS Document Writer" can be set to produce OpenXPS (OXPS), a sibling format
/// with different relationship, content-type and markup-namespace names. The PC prints with WPF's
/// XpsDocument, which opens Microsoft XPS only, so an OXPS job would fail with a vague
/// "not a valid XPS file". Recognise it and say what it is instead.
///
/// The rule works on the package's strings so it needs no WPF and is tested on any OS; the printer
/// feeds it the root relationship types and every part's content type.
/// </summary>
public static class OpenXps
{
    public const string UnsupportedMessage = "The server produced OpenXPS, which this version cannot print";

    /// <summary>The start-part relationship OpenXPS uses (Microsoft XPS uses http://schemas.microsoft.com/xps/2005/06/...).</summary>
    public const string RelationshipMarker = "schemas.openxps.org";

    /// <summary>OpenXPS content types are named "...oxps..."; Microsoft XPS ones are "application/vnd.ms-package.xps-...".</summary>
    public const string ContentTypeMarker = "oxps";

    public static bool IsOpenXps(IEnumerable<string> relationshipTypes, IEnumerable<string> contentTypes)
    {
        foreach (string type in relationshipTypes)
            if (type.Contains(RelationshipMarker, StringComparison.OrdinalIgnoreCase)) return true;

        foreach (string type in contentTypes)
            if (type.Contains(ContentTypeMarker, StringComparison.OrdinalIgnoreCase)) return true;

        return false;
    }
}
