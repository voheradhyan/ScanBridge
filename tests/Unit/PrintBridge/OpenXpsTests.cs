using PrintBridge.Core;
using Xunit;

namespace ScanBridge.Tests.Unit.PrintBridge;

/// <summary>Review finding I8 / ruling R16: recognise OpenXPS by its package strings. Pure; runs on any OS.</summary>
public sealed class OpenXpsTests
{
    private static readonly string[] MsRelationships = { "http://schemas.microsoft.com/xps/2005/06/fixedrepresentation" };
    private static readonly string[] MsContentTypes =
    {
        "application/vnd.ms-package.xps-fixeddocumentsequence+xml",
        "application/vnd.ms-package.xps-fixedpage+xml",
        "application/vnd.ms-package.xps-resourcedictionary+xml",
    };

    [Fact]
    public void Microsoft_xps_is_not_openxps() => Assert.False(OpenXps.IsOpenXps(MsRelationships, MsContentTypes));

    [Fact]
    public void The_openxps_start_part_relationship_is_recognised() =>
        Assert.True(OpenXps.IsOpenXps(new[] { "http://schemas.openxps.org/oxps/v1.0/fixedrepresentation" }, MsContentTypes));

    [Fact]
    public void An_oxps_content_type_is_recognised() =>
        Assert.True(OpenXps.IsOpenXps(MsRelationships, new[] { "application/oxps-fixeddocumentsequence+xml" }));

    [Fact]
    public void An_empty_package_is_not_openxps() => Assert.False(OpenXps.IsOpenXps(Array.Empty<string>(), Array.Empty<string>()));

    [Fact]
    public void The_message_is_the_one_users_are_told() =>
        Assert.Equal("The server produced OpenXPS, which this version cannot print", OpenXps.UnsupportedMessage);
}
