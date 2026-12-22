using System.Text.Json;
using Alcifra.Cli.Commands;

namespace Alcifra.UnitTests;

// The tenant migration-policy CLI (ADR 1231, slice 3): its human description states the opt-in plainly.
public class MigrationCommandTests
{
    [Theory]
    [InlineData("true", "source-exporter migration is enabled")]
    [InlineData("false", "source-exporter migration is disabled")]
    public void Migration_policy_describe_reports_the_switch(string enabled, string expected)
    {
        using var policy = JsonDocument.Parse($$"""{"enabled":{{enabled}}}""");
        Assert.Equal(expected, MigrationPolicySurface.Describe(policy.RootElement));
    }
}
