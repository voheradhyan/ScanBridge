using System.Text;
using System.Xml.Linq;

namespace PrintBridge.Printing;

/// <summary>
/// The printer's own input bins, read from its capabilities XML. The standard System.Printing
/// InputBin enum cannot name vendor trays (options in a driver's own namespace), so bins are
/// identified by the option's qualified name exactly as the XML spells it, e.g. "ns0000:Tray3".
/// Pure functions over XML so they can be tested without a printer.
/// </summary>
public static class InputBins
{
    private static readonly XNamespace Psf = "http://schemas.microsoft.com/windows/2003/08/printing/printschemaframework";
    private static readonly XNamespace Psk = "http://schemas.microsoft.com/windows/2003/08/printing/printschemakeywords";
    private const string Feature = "JobInputBin";

    /// <summary>Lists (Id, Display) for each option of the JobInputBin feature.</summary>
    public static IReadOnlyList<(string Id, string Display)> Parse(Stream capabilitiesXml)
    {
        var result = new List<(string, string)>();
        foreach (var option in BinOptions(XDocument.Load(capabilitiesXml)))
        {
            var id = (string?)option.Attribute("name");
            if (string.IsNullOrEmpty(id)) continue;
            result.Add((id, DisplayName(option) ?? LocalName(id)));
        }
        return result;
    }

    /// <summary>
    /// A small PrintTicket document selecting one bin, declaring the same namespaces the
    /// capabilities used so a vendor prefix resolves. Null when the capabilities have no such bin.
    /// </summary>
    public static string? BuildTicketFragment(Stream capabilitiesXml, string binId)
    {
        var option = BinOptions(XDocument.Load(capabilitiesXml))
            .FirstOrDefault(o => (string?)o.Attribute("name") == binId);
        if (option is null) return null;

        var prefix = binId.Contains(':') ? binId[..binId.IndexOf(':')] : "";
        var uri = option.GetNamespaceOfPrefix(prefix)?.NamespaceName;
        if (uri is null) return null;

        var sb = new StringBuilder();
        sb.Append("<psf:PrintTicket version=\"1\" xmlns:psf=\"").Append(Psf.NamespaceName)
          .Append("\" xmlns:psk=\"").Append(Psk.NamespaceName).Append('"');
        if (prefix is not ("psf" or "psk"))
            sb.Append(" xmlns:").Append(prefix).Append("=\"").Append(System.Security.SecurityElement.Escape(uri)).Append('"');
        sb.Append("><psf:Feature name=\"psk:").Append(Feature).Append("\"><psf:Option name=\"")
          .Append(System.Security.SecurityElement.Escape(binId)).Append("\"/></psf:Feature></psf:PrintTicket>");
        return sb.ToString();
    }

    private static IEnumerable<XElement> BinOptions(XDocument doc)
        => doc.Descendants(Psf + "Feature")
              .Where(f => IsKeyword(f, (string?)f.Attribute("name"), Feature))
              .SelectMany(f => f.Elements(Psf + "Option"));

    /// <summary>True when a QName attribute value resolves to the standard keyword namespace and local name.</summary>
    private static bool IsKeyword(XElement scope, string? qname, string local)
    {
        if (qname is null) return false;
        var i = qname.IndexOf(':');
        if (i < 0) return false;
        return scope.GetNamespaceOfPrefix(qname[..i]) == Psk && qname[(i + 1)..] == local;
    }

    private static string? DisplayName(XElement option)
    {
        var text = option.Elements(Psf + "Property")
            .Where(p => (string?)p.Attribute("name") == "psf:DisplayName")
            .Select(p => (string?)p.Element(Psf + "Value"))
            .FirstOrDefault();
        return string.IsNullOrWhiteSpace(text) ? null : text;
    }

    private static string LocalName(string qname) => qname[(qname.IndexOf(':') + 1)..];
}
