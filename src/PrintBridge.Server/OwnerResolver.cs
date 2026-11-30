using System.Security.Principal;

namespace PrintBridge.Server;

/// <summary>
/// Turns the user name the spooler reports (JOB_INFO_2.pUserName) into a SID, using only the
/// users who are logged on to this server right now (controller ruling R11).
///
/// The spooler does not reliably give a job's security descriptor, and resolving a bare name
/// through the account database can reach a different account than the one that printed. Matching
/// against logged-on users is unambiguous for PrintBridge, which only ever delivers to a
/// logged-on session. Anything other than exactly one distinct SID is null, and the caller fails
/// closed.
/// </summary>
public static class OwnerResolver
{
    public static SecurityIdentifier? Resolve(
        string pUserName, IReadOnlyList<(string User, string Domain, SecurityIdentifier Sid)> loggedOn)
    {
        if (string.IsNullOrWhiteSpace(pUserName)) return null;

        string name = pUserName.Trim();
        string? domain = null;

        int slash = name.IndexOf('\\');
        if (slash >= 0)
        {
            domain = name[..slash];
            name = name[(slash + 1)..];
        }

        if (name.Length == 0) return null;

        SecurityIdentifier? found = null;
        foreach (var (user, userDomain, sid) in loggedOn)
        {
            if (!string.Equals(user, name, StringComparison.OrdinalIgnoreCase)) continue;
            if (domain is not null && !string.Equals(userDomain, domain, StringComparison.OrdinalIgnoreCase)) continue;

            if (found is null) found = sid;
            else if (found != sid) return null; // two different accounts: ambiguous
        }

        return found;
    }
}
