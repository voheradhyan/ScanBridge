using System.Security.Principal;

namespace PrintBridge.Server;

/// <summary>
/// One print job taken off the spooler and parked in the buffer directory.
///
/// <paramref name="SessionId"/> is null when the spooler did not say which session submitted the
/// job (JOB_INFO_2 has no session id), in which case the router falls back to the owner's most
/// recently active session.
/// </summary>
public sealed record CapturedJob(
    uint SpoolerJobId,
    SecurityIdentifier Owner,
    uint? SessionId,
    string DocumentName,
    int Copies,
    string BufferPath,
    long Length);
