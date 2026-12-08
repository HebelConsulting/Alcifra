using Alcifra.Theming;

namespace Alcifra.UnitTests;

// The client-diagnostics evidence must be exported BEFORE the reset wipes it (#2684): the nightly `down -v` deletes
// the database, and the whole point of collecting the clients' logs is the recurring analysis that finds their bugs.
// `reset.sh` is the only thing that destroys them, so its start is the one place that always runs in time — a later
// rewrite of the reset that drops the hook, or reorders it after the wipe, would lose a night silently.
public class KioskDiagnosticsExportBeforeWipeTests
{
    [Fact]
    public void The_reset_exports_the_diagnostics_before_wiping()
    {
        if (PrivateRepositoryGate.RepoRoot() is not { } root || !PrivateRepositoryGate.IsPrivateRepository(root))
        {
            return; // tools/ is withheld from the public mirror (ADR 0484)
        }

        var script = Path.Combine(root, "tools", "kiosk", "save-diagnostics.sh");
        Assert.True(File.Exists(script), $"tools/kiosk/save-diagnostics.sh is missing — the export the analysis depends on.");

        var reset = Path.Combine(root, "tools", "kiosk", "reset.sh");
        Assert.True(File.Exists(reset), $"{reset} is missing — this guard has nothing to read.");
        var lines = File.ReadAllLines(reset);

        var exportAt = Array.FindIndex(lines, l => l.Contains("save-diagnostics.sh", StringComparison.Ordinal));
        var wipeAt = Array.FindIndex(lines, l => l.Contains("down -v", StringComparison.Ordinal));

        Assert.True(exportAt >= 0,
            "reset.sh no longer runs save-diagnostics.sh: the client-diagnostics evidence dies with the database "
            + "at every wipe (#2684). Re-add it beside save-container-logs.sh.");
        Assert.True(wipeAt >= 0,
            "reset.sh no longer contains 'down -v'. If the reset changed shape, re-point this guard at its wipe.");
        Assert.True(exportAt < wipeAt,
            "save-diagnostics.sh runs AFTER 'down -v' in reset.sh — the database it reads is already gone by then.");
    }
}
