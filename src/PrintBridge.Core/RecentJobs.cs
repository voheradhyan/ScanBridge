using ScanBridge.Protocol;

namespace PrintBridge.Core;

/// <summary>One finished job as the PC's job list shows it. Never holds document content.</summary>
public sealed record RecentJob(
    DateTime When, string Document, string Printer, int Pages, PrintStatus Status, string Message);

/// <summary>
/// The last <see cref="Capacity"/> jobs, newest first, kept in memory only (nothing about what a
/// person printed is written to disk). Safe to add to from the print thread while the UI reads.
/// </summary>
public sealed class RecentJobs
{
    public const int Capacity = 20;

    private readonly object _gate = new();
    private IReadOnlyList<RecentJob> _items = Array.Empty<RecentJob>();

    public event Action? Changed;

    /// <summary>A snapshot, newest first.</summary>
    public IReadOnlyList<RecentJob> Items
    {
        get { lock (_gate) return _items; }
    }

    public void Add(RecentJob job)
    {
        ArgumentNullException.ThrowIfNull(job);
        lock (_gate)
        {
            var next = new List<RecentJob>(Capacity) { job };
            next.AddRange(_items.Take(Capacity - 1));
            _items = next;
        }
        Changed?.Invoke();
    }
}
