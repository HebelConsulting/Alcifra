using System.Diagnostics;

namespace Alcifra.UnitTests;

/// <summary>
/// The merge-batch simulation's fake-repository rehearsal (#3014, ADR 1252): a clean batch, pairwise
/// and three-PR conflicts, the union-driver false positive GitHub would see as a conflict, a PR that
/// conflicts with main itself, deterministic grouping and usage errors — run without GitHub or network.
/// </summary>
public sealed class MergeBatchTests
{
    [Fact]
    public void The_fake_repository_rehearsal_passes()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var start = new ProcessStartInfo("bash", ["--noprofile", "--norc", "-eo", "pipefail", Path.Combine("scripts", "merge-batch.test.sh")])
        {
            WorkingDirectory = RepoPaths.Root(),
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        using var bash = Process.Start(start)!;
        var output = bash.StandardOutput.ReadToEnd();
        var error = bash.StandardError.ReadToEnd();
        if (!bash.WaitForExit(120_000))
        {
            bash.Kill(entireProcessTree: true);
            Assert.Fail("scripts/merge-batch.test.sh timed out");
        }

        Assert.True(bash.ExitCode == 0, $"scripts/merge-batch.test.sh failed (exit {bash.ExitCode}):\n{output}\n{error}");
        Assert.Contains("merge-batch.test: PASS", output, StringComparison.Ordinal);
    }
}
