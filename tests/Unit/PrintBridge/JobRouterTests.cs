using PrintBridge.Server;
using Xunit;

namespace ScanBridge.Tests.Unit.PrintBridgeServer;

[Trait("Platform", "Windows")]
public sealed class JobRouterTests
{
    private static readonly DateTime Now = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Route_never_returns_another_users_session()
    {
        var dir = new FakeDirectory();
        dir.List.Add((1, Sids.Bob, true, Now));
        dir.List.Add((2, Sids.Bob, true, Now.AddMinutes(5)));

        // Alice has no session at all; Bob's are connected and more active. Still null.
        Assert.Null(JobRouter.Route(Jobs.Make(1, Sids.Alice), dir));
        // Even when the job names Bob's session as its own.
        Assert.Null(JobRouter.Route(Jobs.Make(2, Sids.Alice, session: 1), dir));
    }

    [Fact]
    public void Route_prefers_job_session_when_owned()
    {
        var dir = new FakeDirectory();
        dir.List.Add((1, Sids.Alice, true, Now));
        dir.List.Add((2, Sids.Alice, true, Now.AddMinutes(5)));

        Assert.Equal(1u, JobRouter.Route(Jobs.Make(1, Sids.Alice, session: 1), dir));
    }

    [Fact]
    public void Route_ignores_job_session_owned_by_someone_else()
    {
        var dir = new FakeDirectory();
        dir.List.Add((1, Sids.Bob, true, Now.AddMinutes(9)));
        dir.List.Add((2, Sids.Alice, true, Now));

        Assert.Equal(2u, JobRouter.Route(Jobs.Make(1, Sids.Alice, session: 1), dir));
    }

    [Fact]
    public void Route_picks_most_recently_active_connected_session()
    {
        var dir = new FakeDirectory();
        dir.List.Add((1, Sids.Alice, true, Now));
        dir.List.Add((2, Sids.Alice, true, Now.AddMinutes(3)));
        dir.List.Add((3, Sids.Alice, false, Now.AddMinutes(10))); // newest but disconnected
        dir.List.Add((4, Sids.Bob, true, Now.AddMinutes(20)));

        Assert.Equal(2u, JobRouter.Route(Jobs.Make(1, Sids.Alice), dir));
    }
}
