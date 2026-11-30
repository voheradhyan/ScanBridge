using PrintBridge.Server;
using Xunit;

namespace ScanBridge.Tests.Unit.PrintBridgeServer;

/// <summary>The rule for who may receive a job from a session pipe (review finding C1). Pure; runs on any OS.</summary>
public sealed class PipeServerPolicyTests
{
    private const string Owner = "S-1-5-21-1-2-3-1001";
    private const string Other = "S-1-5-21-1-2-3-1002";

    private static string? Check(uint pid = 500, int? launched = 500, string? user = Owner, uint? session = 3) =>
        PipeServerPolicy.Refusal(new PipeServerFacts(pid, launched, user, session), Owner, 3);

    [Fact]
    public void The_launched_agent_running_as_the_owner_in_the_session_is_accepted() => Assert.Null(Check());

    [Fact]
    public void Owner_sid_comparison_ignores_case() =>
        Assert.Null(PipeServerPolicy.Refusal(new PipeServerFacts(5, 5, Owner.ToLowerInvariant(), 3), Owner, 3));

    [Fact]
    public void A_process_other_than_the_launched_agent_is_refused() => Assert.NotNull(Check(pid: 501));

    [Fact]
    public void No_launched_agent_for_the_session_is_refused() => Assert.NotNull(Check(launched: null));

    [Fact]
    public void A_server_running_as_another_user_is_refused_even_if_the_pid_matches() => Assert.NotNull(Check(user: Other));

    [Fact]
    public void An_unreadable_token_is_refused() => Assert.NotNull(Check(user: null));

    [Fact]
    public void A_server_in_another_session_is_refused() => Assert.NotNull(Check(session: 4));

    [Fact]
    public void An_unreadable_session_is_refused() => Assert.NotNull(Check(session: null));
}
