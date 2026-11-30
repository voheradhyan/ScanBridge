using PrintBridge.Server;
using Xunit;

namespace ScanBridge.Tests.Unit.PrintBridgeServer;

/// <summary>Controller ruling R10: only exactly one printing job is a match; everything else fails closed.</summary>
public sealed class SpoolJobPickerTests
{
    private const uint Printing = 0x10;
    private const uint Spooling = 0x08;

    private static PickOutcome Choose(IEnumerable<(uint, uint)> jobs, out uint id, params uint[] captured) =>
        SpoolJobPicker.Choose(jobs, new HashSet<uint>(captured), out id, out _);

    [Fact]
    public void Exactly_one_printing_job_is_chosen()
    {
        var outcome = Choose(new[] { (3u, Spooling), (4u, Printing) }, out uint id);

        Assert.Equal(PickOutcome.One, outcome);
        Assert.Equal(4u, id);
    }

    [Fact]
    public void No_printing_job_is_not_a_match()
    {
        Assert.Equal(PickOutcome.None, Choose(new[] { (3u, Spooling) }, out _));
        Assert.Equal(PickOutcome.None, Choose(Array.Empty<(uint, uint)>(), out _));
    }

    [Fact]
    public void Two_printing_jobs_are_ambiguous_and_nothing_is_guessed()
    {
        var outcome = SpoolJobPicker.Choose(
            new[] { (4u, Printing), (9u, Printing) }, new HashSet<uint>(), out uint id, out var candidates);

        Assert.Equal(PickOutcome.Ambiguous, outcome);
        Assert.Equal(0u, id); // not "the largest"
        Assert.Equal(new uint[] { 4, 9 }, candidates);
    }

    [Fact]
    public void An_already_captured_job_that_still_reads_as_printing_is_ignored()
    {
        var outcome = Choose(new[] { (4u, Printing), (9u, Printing) }, out uint id, captured: 4);

        Assert.Equal(PickOutcome.One, outcome);
        Assert.Equal(9u, id);
    }

    [Fact]
    public void Printing_is_judged_by_the_flag_not_equality()
    {
        // JOB_STATUS_PRINTING combined with other flags is still printing.
        Assert.Equal(PickOutcome.One, Choose(new[] { (5u, Printing | Spooling) }, out _));
    }
}
