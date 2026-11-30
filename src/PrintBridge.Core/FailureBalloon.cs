namespace PrintBridge.Core;

/// <summary>
/// The tray balloon shown when a job fails on the PC (spec 6.3). Without it the only sign was a small
/// dot on the tray icon. The text names the document and the reason; no document content, and the
/// document name stays on the PC (it is already in the in-memory recent list).
/// </summary>
public static class FailureBalloon
{
    public const string Title = "RemoteBridge: print job failed";
    private const int MaxNameLength = 60;

    /// <returns>The balloon text for a newly finished job, or null when it did not fail (printed, received, cancelled).</returns>
    public static string? TextFor(RecentJob job)
    {
        if (!MainPrintViewModel.IsFailure(job.Status)) return null;

        string name = string.IsNullOrWhiteSpace(job.Document) ? "A document" : $"\"{Shorten(job.Document.Trim())}\"";
        string reason = string.IsNullOrWhiteSpace(job.Message) ? "the printer reported an error" : job.Message.Trim();
        string printer = string.IsNullOrWhiteSpace(job.Printer) ? "" : $" on {job.Printer.Trim()}";
        return $"{name} did not print{printer}: {reason}";
    }

    private static string Shorten(string name) =>
        name.Length <= MaxNameLength ? name : name[..(MaxNameLength - 1)] + "…";
}
