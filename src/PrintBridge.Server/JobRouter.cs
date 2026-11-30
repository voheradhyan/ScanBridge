namespace PrintBridge.Server;

/// <summary>
/// Picks the session a job is delivered to.
///
/// The one rule that cannot bend: the result is always a session of the job's owner. A wrong
/// answer here prints one user's document on another user's PC.
/// </summary>
public static class JobRouter
{
    public static uint? Route(CapturedJob job, ISessionDirectory directory)
    {
        var sessions = directory.Sessions();

        if (job.SessionId is uint hinted)
        {
            foreach (var s in sessions)
            {
                if (s.SessionId == hinted && s.Connected && s.User == job.Owner)
                    return hinted;
            }
        }

        // No usable hint (the spooler gave none, or it names someone else's session, or that
        // session is gone): the owner's most recently active connected session.
        uint? best = null;
        DateTime bestActivity = DateTime.MinValue;
        foreach (var s in sessions)
        {
            if (!s.Connected || s.User != job.Owner) continue;
            if (best is null || s.LastActivityUtc > bestActivity)
            {
                best = s.SessionId;
                bestActivity = s.LastActivityUtc;
            }
        }

        return best;
    }
}
