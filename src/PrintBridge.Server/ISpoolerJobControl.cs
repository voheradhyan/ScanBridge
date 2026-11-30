namespace PrintBridge.Server;

/// <summary>What the pipeline needs to tell the spooler about a job. The real one is <see cref="SpoolerJobControl"/>.</summary>
public interface ISpoolerJobControl
{
    /// <summary>Show <paramref name="statusText"/> on the job and remove it from the spooler.</summary>
    void Fail(uint jobId, string statusText);

    /// <summary>The PC has the job; remove it from the spooler.</summary>
    void Complete(uint jobId);
}
