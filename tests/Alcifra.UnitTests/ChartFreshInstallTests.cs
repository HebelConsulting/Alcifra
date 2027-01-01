using System.Text.RegularExpressions;

namespace Alcifra.UnitTests;

// Two ways the full in-cluster Helm install (the kiosk overlay and the benchmark cell's values-bench.yaml) failed
// on a FRESH cluster, found installing the chart on the NUC benchmark VM (2026-12-31). Neither is visible to
// `helm lint` / `helm template`: one is an empty image that only Kubernetes rejects, the other a directory the
// server refuses to start without on a brand-new volume.
public sealed partial class ChartFreshInstallTests
{
    [Fact]
    public void The_reset_CronJob_carries_its_kubectl_image_and_schedule_in_deps_reset()
    {
        if (PrivateRepositoryGate.RepoRoot() is not { } root)
        {
            return;
        }

        var values = File.ReadAllText(Path.Combine(root, "charts", "alcifra", "values.yaml"));
        var reset = ResetBlock().Match(values);
        Assert.True(reset.Success, "deps.reset not found in charts/alcifra/values.yaml");
        var body = reset.Groups["body"].Value;

        Assert.Matches(@"(?m)^\s+kubectlImage:\s*\S+", body);
        Assert.Matches(@"(?m)^\s+schedule:\s*""[^""]+""", body);
    }

    [Fact]
    public void The_benchmark_cell_suspends_the_daily_reset_cronjob()
    {
        if (PrivateRepositoryGate.RepoRoot() is not { } root)
        {
            return;
        }

        // The bench overlay keeps the reset CronJob for `kubectl create job --from=cronjob/alcifra-reset`, but it
        // must not fire on the clock: a rehearsal crossing the kiosk's old 22:45 schedule had its database wiped in
        // the middle of steady40 (2026-12-31).
        var values = File.ReadAllText(Path.Combine(root, "charts", "alcifra", "values-bench.yaml"));
        var reset = ResetBlock().Match(values);
        Assert.True(reset.Success, "deps.reset not found in charts/alcifra/values-bench.yaml");
        var body = reset.Groups["body"].Value;

        Assert.Matches(@"(?m)^\s+suspend:\s*true\b", body);
    }

    [Fact]
    public void The_reset_CronJob_runs_kubectl_directly_because_its_image_has_no_shell()
    {
        if (PrivateRepositoryGate.RepoRoot() is not { } root)
        {
            return;
        }

        var template = File.ReadAllText(
            Path.Combine(root, "charts", "alcifra", "templates", "reset-cronjob.yaml"));
        var restart = RestartAppBlock().Match(template);
        Assert.True(restart.Success, "restart-app container not found in reset-cronjob.yaml");
        var body = restart.Groups["body"].Value;

        Assert.Contains("command: [\"/bin/kubectl\"]", body, StringComparison.Ordinal);
        Assert.DoesNotContain("command: [\"/bin/sh\"", body, StringComparison.Ordinal);
        Assert.Contains("\"rollout\"", body, StringComparison.Ordinal);

        // The schema has to be back before the rollout: a reset on a migrationJob-enabled install crashed
        // with "relation Tenants does not exist" without the migrate init container.
        Assert.Contains("- name: migrate", template, StringComparison.Ordinal);
        Assert.Contains("args: [\"--migrate\"]", template, StringComparison.Ordinal);
        Assert.True(template.IndexOf("- name: migrate", StringComparison.Ordinal)
            < template.IndexOf("- name: restart-app", StringComparison.Ordinal),
            "migrate must run as an init container before restart-app");
    }

    [Fact]
    public void The_chart_openbao_entrypoint_creates_the_plugin_directory_before_the_server_starts()
    {
        if (PrivateRepositoryGate.RepoRoot() is not { } root)
        {
            return;
        }

        var entrypoint = File.ReadAllText(
            Path.Combine(root, "charts", "alcifra", "files", "openbao-entrypoint.sh"));
        var mkdir = entrypoint.IndexOf("mkdir -p \"$STORAGE/plugins\"", StringComparison.Ordinal);
        var server = entrypoint.IndexOf("bao server -config=", StringComparison.Ordinal);

        Assert.True(mkdir >= 0, "openbao-entrypoint.sh does not create $STORAGE/plugins");
        Assert.True(server > mkdir, "the plugin directory must be created before the server starts");
    }

    [Fact]
    public void The_chart_db_init_and_the_openbao_entrypoint_agree_on_the_alcifra_vault_bootstrap_password()
    {
        if (PrivateRepositoryGate.RepoRoot() is not { } root)
        {
            return;
        }

        // The OpenBao entrypoint reconnects as alcifra_vault with this literal on every start after db-init has
        // reset the role to it. If either side changes alone, the provisioning loop retries 28P01 forever and
        // the static roles are never re-rotated (#3140).
        var sql = File.ReadAllText(Path.Combine(root, "scripts", "db-init.sql"));
        var entrypoint = File.ReadAllText(
            Path.Combine(root, "charts", "alcifra", "files", "openbao-entrypoint.sh"));

        Assert.Contains("ALTER ROLE alcifra_vault PASSWORD 'alcifra_vault_bootstrap';", sql, StringComparison.Ordinal);
        Assert.Contains(
            "username=alcifra_vault password=alcifra_vault_bootstrap", entrypoint, StringComparison.Ordinal);

        // And the fallback that keeps a valid rotated root (#3140): a verify-only write of the existing config
        // must stay beside the bootstrap write, or the entrypoint loops 28P01 after an upgrade.
        Assert.Contains("verify_connection=true", entrypoint, StringComparison.Ordinal);
    }

    // The deps.reset mapping in values.yaml: its body is the lines indented deeper than `reset:`.
    [GeneratedRegex(@"(?m)^  reset:\r?\n(?<body>(?:^ {4,}.*\r?\n)+)")]
    private static partial Regex ResetBlock();

    // The restart-app container's block in reset-cronjob.yaml (up to the template's closing {{- end }}).
    [GeneratedRegex(@"(?ms)- name: restart-app\r?\n(?<body>.*?)\{\{- end \}\}")]
    private static partial Regex RestartAppBlock();
}
