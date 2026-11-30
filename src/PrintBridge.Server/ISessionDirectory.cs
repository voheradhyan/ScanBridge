using System.Security.Principal;

namespace PrintBridge.Server;

/// <summary>
/// The sessions on this machine. The real one is backed by WTS; tests use a fake.
/// </summary>
public interface ISessionDirectory
{
    IReadOnlyList<(uint SessionId, SecurityIdentifier User, bool Connected, DateTime LastActivityUtc)> Sessions();
}
