namespace PrintBridge.Server;

/// <summary>Where captured jobs come from. The real one is <see cref="SpoolCapture"/>; tests use a fake.</summary>
public interface ISpoolSource
{
    IAsyncEnumerable<CapturedJob> JobsAsync(CancellationToken ct);
}
