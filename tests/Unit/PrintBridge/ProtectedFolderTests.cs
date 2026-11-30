using PrintBridge.Server;
using Xunit;

namespace ScanBridge.Tests.Unit.PrintBridge;

/// <summary>The trust rule for the service's data folder (review finding C2). Pure; runs on any OS.</summary>
public sealed class ProtectedFolderTests
{
    private const string Administrators = "S-1-5-32-544";
    private const string System = "S-1-5-18";
    private const string SomeUser = "S-1-5-21-1-2-3-1001";

    [Fact]
    public void A_folder_that_does_not_exist_is_missing() =>
        Assert.Equal(FolderVerdict.Missing, ProtectedFolder.Judge(false, false, null));

    [Theory]
    [InlineData(Administrators)]
    [InlineData(System)]
    public void A_real_folder_owned_by_administrators_or_system_is_trusted(string owner) =>
        Assert.Equal(FolderVerdict.Trusted, ProtectedFolder.Judge(true, false, owner));

    [Fact]
    public void A_real_folder_owned_by_a_user_is_not_trusted() =>
        Assert.Equal(FolderVerdict.WrongOwner, ProtectedFolder.Judge(true, false, SomeUser));

    [Fact]
    public void A_folder_with_an_unreadable_owner_is_not_trusted() =>
        Assert.Equal(FolderVerdict.WrongOwner, ProtectedFolder.Judge(true, false, null));

    [Theory]
    [InlineData(Administrators)]
    [InlineData(SomeUser)]
    [InlineData(null)]
    public void A_reparse_point_is_never_trusted_whoever_owns_it(string? owner) =>
        Assert.Equal(FolderVerdict.Redirected, ProtectedFolder.Judge(true, true, owner));

    [Fact]
    public void Owner_comparison_ignores_case() => Assert.True(ProtectedFolder.IsTrustedOwner("s-1-5-32-544"));

    [Fact]
    public void An_untrusted_folder_is_set_aside_beside_itself_with_a_random_suffix()
    {
        var id = Guid.Parse("0123456789abcdef0123456789abcdef");

        Assert.Equal(@"C:\ProgramData\PrintBridge\spool.untrusted-0123456789abcdef0123456789abcdef",
            ProtectedFolder.AsideName(@"C:\ProgramData\PrintBridge\spool\", id));
    }
}
