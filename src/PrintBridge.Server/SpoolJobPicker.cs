namespace PrintBridge.Server;

/// <summary>How <see cref="SpoolJobPicker.Choose"/> decided.</summary>
public enum PickOutcome
{
    /// <summary>Exactly one job is printing and not yet captured: it is the one.</summary>
    One,

    /// <summary>Nothing is printing. The connection cannot be tied to a job.</summary>
    None,

    /// <summary>Several jobs are printing. Guessing could hand one user's document to another, so nobody gets it.</summary>
    Ambiguous,
}

/// <summary>
/// The "which job is this pipe connection?" decision, separated from the spooler calls so it can
/// be tested. Fails closed (controller ruling R10): anything other than exactly one candidate is
/// not a match.
/// </summary>
public static class SpoolJobPicker
{
    public const uint JobStatusPrinting = 0x00000010;

    /// <param name="jobs">Every job on the printer with its JOB_STATUS_* flags.</param>
    /// <param name="captured">Ids already taken; a finished capture can still read as printing for a moment.</param>
    public static PickOutcome Choose(
        IEnumerable<(uint Id, uint Status)> jobs, ISet<uint> captured, out uint jobId, out IReadOnlyList<uint> candidates)
    {
        var printing = jobs
            .Where(j => (j.Status & JobStatusPrinting) != 0 && !captured.Contains(j.Id))
            .Select(j => j.Id)
            .ToList();

        candidates = printing;
        jobId = printing.Count == 1 ? printing[0] : 0;
        return printing.Count switch
        {
            1 => PickOutcome.One,
            0 => PickOutcome.None,
            _ => PickOutcome.Ambiguous,
        };
    }
}
