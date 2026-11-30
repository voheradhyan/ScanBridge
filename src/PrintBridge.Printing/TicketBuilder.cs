using System.Printing;
using System.Runtime.Versioning;
using PrintBridge.Core;

namespace PrintBridge.Printing;

/// <summary>
/// Turns the user's <see cref="PrintSettings"/> into a <see cref="PrintTicket"/> that only
/// contains overrides. Anything the printer cannot do is left unset, so the printer's own
/// default applies and a validated merge cannot fail on an unsupported value.
/// </summary>
[SupportedOSPlatform("windows")]
public static class TicketBuilder
{
    public static PrintTicket Build(PrintSettings s, PrintCapabilities caps, int serverCopies)
    {
        var ticket = new PrintTicket();

        // Settings copies multiply the copies the server-side application asked for.
        long copies = (long)Math.Max(s.Copies, 1) * Math.Max(serverCopies, 1);
        int max = caps.MaxCopyCount is int m && m > 0 ? m : int.MaxValue;
        ticket.CopyCount = (int)Math.Min(copies, max);

        var duplexing = s.Duplex switch
        {
            Duplex.OneSided => (Duplexing?)Duplexing.OneSided,
            Duplex.LongEdge => Duplexing.TwoSidedLongEdge,
            Duplex.ShortEdge => Duplexing.TwoSidedShortEdge,
            _ => null,
        };
        if (duplexing is { } d && caps.DuplexingCapability.Contains(d))
            ticket.Duplexing = d;

        var color = s.Color switch
        {
            ColorMode.Color => (OutputColor?)OutputColor.Color,
            ColorMode.Monochrome => OutputColor.Monochrome,
            _ => null,
        };
        if (color is { } c && caps.OutputColorCapability.Contains(c))
            ticket.OutputColor = c;

        // AsDocument deliberately leaves PageOrientation unset.
        var orientation = s.Orientation switch
        {
            OrientationOverride.Portrait => (PageOrientation?)PageOrientation.Portrait,
            OrientationOverride.Landscape => PageOrientation.Landscape,
            _ => null,
        };
        if (orientation is { } o && caps.PageOrientationCapability.Contains(o))
            ticket.PageOrientation = o;

        if (s.PaperSize is { Length: > 0 } paper
            && !int.TryParse(paper, out _) // numeric strings parse as enum values; reject them
            && Enum.TryParse<PageMediaSizeName>(paper, out var sizeName)
            && Enum.IsDefined(sizeName))
        {
            var size = caps.PageMediaSizeCapability
                .FirstOrDefault(p => p.PageMediaSizeName == sizeName);
            if (size?.Width is double w && size.Height is double h)
                ticket.PageMediaSize = new PageMediaSize(sizeName, w, h);
        }

        // The input bin is not set here: vendor bins have no enum value. MergeValidated applies it
        // as a ticket XML fragment built from the printer's own capabilities (see InputBins).

        return ticket;
    }

    /// <summary>
    /// Merges the overrides onto the queue's own user defaults through the driver, so the driver
    /// fixes up anything inconsistent and the result is a ticket it will accept. The input bin,
    /// if any, is merged as a second step from an XML fragment naming the printer's own option.
    /// </summary>
    public static PrintTicket MergeValidated(PrintQueue queue, PrintTicket overrides, string? inputBin = null)
    {
        var merged = queue.MergeAndValidatePrintTicket(queue.UserPrintTicket, overrides).ValidatedPrintTicket;
        if (string.IsNullOrEmpty(inputBin)) return merged;

        string? fragment;
        using (var caps = queue.GetPrintCapabilitiesAsXml())
            fragment = InputBins.BuildTicketFragment(caps, inputBin);
        if (fragment is null) return merged; // The printer has no such bin any more: leave it automatic.

        using var binTicket = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(fragment));
        return queue.MergeAndValidatePrintTicket(merged, new PrintTicket(binTicket)).ValidatedPrintTicket;
    }
}
