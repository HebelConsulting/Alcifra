using System.Diagnostics;

namespace Alcifra.UnitTests;

/// <summary>
/// The benchmark sampler's fake-ssh rehearsal (#2990): CSV header/row shape, deadline cadence, connection
/// multiplexing, burst capture and prompt TERM cleanup, run without Docker or a kiosk.
/// </summary>
public sealed class BenchmarkSamplerTests
{
    [Fact]
    public void The_fake_ssh_rehearsal_passes()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var start = new ProcessStartInfo("bash", ["--noprofile", "--norc", "-eo", "pipefail", Path.Combine("scripts", "benchmark-sampler.test.sh")])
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
            Assert.Fail("scripts/benchmark-sampler.test.sh timed out");
        }

        Assert.True(bash.ExitCode == 0, $"scripts/benchmark-sampler.test.sh failed (exit {bash.ExitCode}):\n{output}\n{error}");
        Assert.Contains("benchmark-sampler.test: PASS", output, StringComparison.Ordinal);
    }
}
