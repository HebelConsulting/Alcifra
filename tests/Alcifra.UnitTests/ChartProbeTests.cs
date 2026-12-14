using System.Text.RegularExpressions;

namespace Alcifra.UnitTests;

// The kubelet's probes split BOOT from ROTATION, as the edge does (ADR 1167; the chart: ADR 1170).
//
// Readiness on /health/ready was the amplifier #2787 measured at the edge: readiness opens a NEW unpooled
// database connection (ADR 0807 — its job for boot and rollout), under load THAT probe times out while the
// process still serves, and Kubernetes readiness is also ENDPOINT MEMBERSHIP — so every pod left the Service
// together. The chart therefore asks /health/live for rotation and /health/ready for boot only (startupProbe).
public class ChartProbeTests
{
    [Fact]
    public void Rotation_asks_liveness_and_the_boot_gate_asks_readiness()
    {
        if (PrivateRepositoryGate.RepoRoot() is not { } root)
        {
            return;
        }

        var values = File.ReadAllText(Path.Combine(root, "charts", "alcifra", "values.yaml"));

        var startup = Block(values, "startupProbe");
        var liveness = Block(values, "livenessProbe");
        var readiness = Block(values, "readinessProbe");

        // ANTI-VACUOUS: a renamed block would otherwise pass with empty dictionaries.
        Assert.Equal("/health/ready", startup.GetValueOrDefault("path"));
        Assert.Equal("/health/live", liveness.GetValueOrDefault("path"));
        Assert.Equal("/health/live", readiness.GetValueOrDefault("path"));
    }

    [Fact]
    public void The_boot_gate_allows_a_slow_first_boot()
    {
        if (PrivateRepositoryGate.RepoRoot() is not { } root)
        {
            return;
        }

        var startup = Block(File.ReadAllText(Path.Combine(root, "charts", "alcifra", "values.yaml")), "startupProbe");

        // A first install seeds the tenant while the app starts; the migration Job runs beside it. Two minutes
        // is the floor this pins — the shipped allowance is 18 × 10 s = 3 minutes, and a change below the floor
        // would restart every fresh pod mid-boot.
        var period = int.Parse(startup["periodSeconds"], System.Globalization.CultureInfo.InvariantCulture);
        var threshold = int.Parse(startup["failureThreshold"], System.Globalization.CultureInfo.InvariantCulture);
        Assert.True(period * threshold >= 120, $"the boot allowance is {period * threshold} s, below two minutes");
    }

    [Fact]
    public void The_template_renders_all_three_probes_from_values()
    {
        if (PrivateRepositoryGate.RepoRoot() is not { } root)
        {
            return;
        }

        var template = File.ReadAllText(Path.Combine(root, "charts", "alcifra", "templates", "deployment.yaml"));

        foreach (var probe in new[] { "startupProbe", "livenessProbe", "readinessProbe" })
        {
            Assert.Contains($"{probe}:", template);
            Assert.Contains($"toYaml .Values.{probe}", template);
        }
    }

    /// <summary>The leaf <c>key: value</c> pairs of a top-level block in the values file.</summary>
    private static Dictionary<string, string> Block(string yaml, string name)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        var lines = yaml.Split('\n');
        var start = Array.FindIndex(lines, l => l.StartsWith(name + ":", StringComparison.Ordinal));
        if (start < 0)
        {
            return result;
        }

        for (var i = start + 1; i < lines.Length; i++)
        {
            var line = lines[i];
            if (line.Length > 0 && !char.IsWhiteSpace(line[0]) && !line.StartsWith('#'))
            {
                break; // the next top-level key ends the block
            }

            var match = Regex.Match(line, @"^\s+(\w+):\s*(\S+)\s*$");
            if (match.Success)
            {
                result[match.Groups[1].Value] = match.Groups[2].Value;
            }
        }

        return result;
    }
}
