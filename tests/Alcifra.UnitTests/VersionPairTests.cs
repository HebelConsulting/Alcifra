using Alcifra.Presentation;

namespace Alcifra.UnitTests;

// Issue #2556 (owner decisions 2026-12-02): a client shows the server's version beside its own and the pair is marked
// when they differ — ANY difference, worded older/newer where both sides are released versions, highlighted only.
public class VersionPairTests
{
    [Theory]
    [InlineData("0.64.1", "0.64.1", VersionPair.Standing.Match)]
    [InlineData("0.64.0", "0.64.1", VersionPair.Standing.ClientOlder)]
    [InlineData("0.65.0", "0.64.1", VersionPair.Standing.ClientNewer)]
    [InlineData("0.0.0-dev", "0.64.1", VersionPair.Standing.Mismatch)]
    [InlineData("0.64.1", "0.0.0-dev", VersionPair.Standing.Mismatch)]
    [InlineData("1.0.0", "0.64.1", VersionPair.Standing.ClientNewer)]
    [InlineData(null, "0.64.1", VersionPair.Standing.Unknown)]
    [InlineData("0.64.1", null, VersionPair.Standing.Unknown)]
    [InlineData("", "0.64.1", VersionPair.Standing.Unknown)]
    [InlineData("  ", null, VersionPair.Standing.Unknown)]
    public void The_pair_is_classified(string? client, string? server, VersionPair.Standing expected) =>
        Assert.Equal(expected, VersionPair.Compare(client, server));

    // The informational version carries the commit as build metadata; the release the person compares is without it,
    // on BOTH sides (the server's stamp and the client's come from the same packaging convention).
    [Fact]
    public void Build_metadata_never_makes_two_numbers_differ() =>
        Assert.Equal(VersionPair.Standing.Match, VersionPair.Compare("0.64.1+abc123", " 0.64.1 "));

    [Fact]
    public void Only_a_difference_flags()
    {
        Assert.False(VersionPair.Differs(VersionPair.Standing.Match));
        Assert.False(VersionPair.Differs(VersionPair.Standing.Unknown));
        Assert.True(VersionPair.Differs(VersionPair.Standing.ClientOlder));
        Assert.True(VersionPair.Differs(VersionPair.Standing.ClientNewer));
        Assert.True(VersionPair.Differs(VersionPair.Standing.Mismatch));
    }

    [Fact]
    public void The_running_version_is_the_informational_version_without_its_metadata()
    {
        var version = VersionPair.Running(typeof(VersionPairTests).Assembly);

        Assert.DoesNotContain('+', version);
        Assert.False(string.IsNullOrWhiteSpace(version));
    }
}
