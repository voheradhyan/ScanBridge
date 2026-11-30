using PrintBridge.Server;
using Xunit;

namespace ScanBridge.Tests.Unit.PrintBridge;

/// <summary>Review finding I3 / ruling R15: only jobs submitted on this server are accepted. Pure; runs on any OS.</summary>
public sealed class JobOriginTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData(@"\\RDS01")]
    [InlineData(@"\\rds01")]
    [InlineData(@"\\Rds01 ")]
    public void Local_submissions_are_accepted(string? machine) => Assert.True(JobOrigin.IsLocal(machine, "RDS01"));

    [Theory]
    [InlineData(@"\\OTHERPC")]
    [InlineData(@"\\RDS01.corp.example")]
    [InlineData(@"\\RDS011")]
    [InlineData("RDS02")]
    public void Other_machines_are_refused(string machine) => Assert.False(JobOrigin.IsLocal(machine, "RDS01"));
}
