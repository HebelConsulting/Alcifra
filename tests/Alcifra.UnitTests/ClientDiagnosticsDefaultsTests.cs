using Alcifra.Infrastructure.Diagnostics;
using Alcifra.Presentation;

namespace Alcifra.UnitTests;

// The server's options and the clients' shared limits state the same promise (#2684, ADR 1146): what the clients are
// TOLD they may send is what the server ACCEPTS. A retention advertised as 14 days while the sweep keeps 30 is a
// privacy claim that is quietly false, so the defaults are compared rather than trusted.
public sealed class ClientDiagnosticsDefaultsTests
{
    [Fact]
    public void The_server_defaults_match_the_limits_the_clients_are_told()
    {
        var options = new ClientDiagnosticsOptions();

        Assert.Equal(ClientDiagnosticsLimits.RetentionDays, options.RetentionDays);
        Assert.Equal(ClientDiagnosticLevel.Off, Enum.Parse<ClientDiagnosticLevel>(options.DefaultLevel));
    }

    // The level order is a SEVERITY order: "at or above" comparisons read the numbers, so reordering the enum would
    // silently change every filter.
    [Fact]
    public void The_levels_are_ordered_from_off_to_error()
    {
        Assert.Equal([0, 1, 2, 3, 4],
        [
            (int)ClientDiagnosticLevel.Off,
            (int)ClientDiagnosticLevel.Debug,
            (int)ClientDiagnosticLevel.Information,
            (int)ClientDiagnosticLevel.Warning,
            (int)ClientDiagnosticLevel.Error,
        ]);
    }
}
