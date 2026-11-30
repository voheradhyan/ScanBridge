namespace PrintBridge.Server;

/// <summary>
/// Whether a spooler job was submitted on this server (review finding I3, ruling R15).
///
/// A job's owner is recovered from <c>pUserName</c>, which is a bare account name. A job that
/// arrived over the network (a client printing to a share, or a remote spooler) carries the same
/// kind of name for a different person, so the capture refuses anything not submitted locally and
/// fails closed. The printer is also not shared, so this is the second lock on the same door.
/// </summary>
public static class JobOrigin
{
    /// <summary>
    /// True when <paramref name="pMachineName"/> is empty (a local submission) or is
    /// <c>\\&lt;this machine&gt;</c>, ignoring case. Anything else, including a fully qualified or
    /// differently named host, is not local.
    /// </summary>
    public static bool IsLocal(string? pMachineName, string thisMachine)
    {
        if (string.IsNullOrWhiteSpace(pMachineName)) return true;
        return string.Equals(pMachineName.Trim(), @"\\" + thisMachine, StringComparison.OrdinalIgnoreCase);
    }
}
