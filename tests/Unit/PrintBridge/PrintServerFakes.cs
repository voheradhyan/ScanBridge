using System.Security.Principal;
using PrintBridge.Server;
using ScanBridge.Protocol;

namespace ScanBridge.Tests.Unit.PrintBridgeServer;

internal static class Sids
{
    public static readonly SecurityIdentifier Alice = new("S-1-5-21-1-2-3-1001");
    public static readonly SecurityIdentifier Bob = new("S-1-5-21-1-2-3-1002");
}

internal sealed class FakeDirectory : ISessionDirectory
{
    public List<(uint SessionId, SecurityIdentifier User, bool Connected, DateTime LastActivityUtc)> List { get; } = new();

    public IReadOnlyList<(uint SessionId, SecurityIdentifier User, bool Connected, DateTime LastActivityUtc)> Sessions() =>
        List.ToArray();
}

internal sealed class FakeSpooler : ISpoolerJobControl
{
    public List<(uint Id, string Text)> Failed { get; } = new();
    public List<uint> Completed { get; } = new();

    public void Fail(uint jobId, string statusText) { lock (Failed) Failed.Add((jobId, statusText)); }
    public void Complete(uint jobId) { lock (Completed) Completed.Add(jobId); }
}

internal sealed class FakeEvents : IEventSink
{
    public List<(uint Id, string Reason)> Entries { get; } = new();
    public void CaptureFailed(uint? jobId, string reason) { }
    public void JobFailed(CapturedJob job, string reason) { lock (Entries) Entries.Add((job.SpoolerJobId, reason)); }
}

internal sealed class FakeDelivery : IJobDelivery
{
    public Func<CapturedJob, uint, Task<PrintResultMessage>>? Handler { get; set; }

    /// <summary>When set, takes precedence over <see cref="Handler"/> and can answer "not connected".</summary>
    public Func<CapturedJob, uint, Task<DeliveryOutcome>>? OutcomeHandler { get; set; }
    public List<(uint JobId, uint Session)> Calls { get; } = new();

    public async Task<DeliveryOutcome> DeliverAsync(CapturedJob job, uint sessionId, CancellationToken ct)
    {
        lock (Calls) Calls.Add((job.SpoolerJobId, sessionId));
        if (OutcomeHandler is not null) return await OutcomeHandler(job, sessionId);
        return Handler is null
            ? new PrintResultMessage(job.SpoolerJobId, PrintStatus.Received, 0, "")
            : await Handler(job, sessionId);
    }
}

internal static class Jobs
{
    public static CapturedJob Make(uint id, SecurityIdentifier owner, uint? session = null, string path = "") =>
        new(id, owner, session, "doc", 1, path, 10);
}

/// <summary>Accepts every pipe server, or refuses with a fixed reason.</summary>
internal sealed class FakeVerifier : IPipeServerVerifier
{
    public string? Refusal { get; set; }
    public int Calls { get; private set; }

    public string? Verify(Stream pipe, string ownerSid, uint sessionId)
    {
        Calls++;
        return Refusal;
    }
}
