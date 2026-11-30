using System.Security.Principal;
using PrintBridge.Server;
using Xunit;

namespace ScanBridge.Tests.Unit.PrintBridgeServer;

[Trait("Platform", "Windows")]
public sealed class OwnerResolverTests
{
    private static readonly SecurityIdentifier SidA = new("S-1-5-21-1-2-3-1001");
    private static readonly SecurityIdentifier SidB = new("S-1-5-21-1-2-3-1002");

    [Fact]
    public void Unique_match_is_resolved_ignoring_case()
    {
        var on = new[] { ("alice", "CORP", SidA), ("bob", "CORP", SidB) };

        Assert.Equal(SidA, OwnerResolver.Resolve("ALICE", on));
    }

    [Fact]
    public void The_same_user_in_two_sessions_gives_one_sid()
    {
        var on = new[] { ("alice", "CORP", SidA), ("alice", "CORP", SidA) };

        Assert.Equal(SidA, OwnerResolver.Resolve("alice", on));
    }

    [Fact]
    public void The_same_name_in_two_domains_with_an_unqualified_name_gives_null()
    {
        var on = new[] { ("sam", "CORP", SidA), ("sam", "OTHER", SidB) };

        Assert.Null(OwnerResolver.Resolve("sam", on));
    }

    [Fact]
    public void A_qualified_name_picks_the_right_domain()
    {
        var on = new[] { ("sam", "CORP", SidA), ("sam", "OTHER", SidB) };

        Assert.Equal(SidB, OwnerResolver.Resolve(@"other\sam", on));
        Assert.Equal(SidA, OwnerResolver.Resolve(@"CORP\sam", on));
    }

    [Fact]
    public void No_match_gives_null()
    {
        var on = new[] { ("alice", "CORP", SidA) };

        Assert.Null(OwnerResolver.Resolve("carol", on));
        Assert.Null(OwnerResolver.Resolve(@"OTHER\alice", on));
        Assert.Null(OwnerResolver.Resolve("", on));
        Assert.Null(OwnerResolver.Resolve("alice", Array.Empty<(string, string, SecurityIdentifier)>()));
    }
}
