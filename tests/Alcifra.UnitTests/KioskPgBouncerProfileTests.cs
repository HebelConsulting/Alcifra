using System.Text.RegularExpressions;

namespace Alcifra.UnitTests;

// The kiosk's optional PgBouncer profile (ADR 1260, Tranche 1), switched on from the host's .env
// (`COMPOSE_PROFILES=pgbouncer` + the two connection templates). Two traps are pinned here:
//
// 1. Migrations must stay on the DIRECT Postgres endpoint. EF's migration lock is a session-level lock, which
//    PgBouncer's transaction pooling cannot hold; the secrets reader composes ConnectionStrings:Migration from
//    the same template as Default, so the migration one-shot has to take the direct template explicitly while
//    the api instances take the pooled anchor value.
// 2. The pooler sits on the stack's private network only, and its client ceiling must fit both instances plus a
//    rolling replacement (three pools of Database__MaxPoolSize).
public class KioskPgBouncerProfileTests
{
    [Fact]
    public void The_migration_one_shot_takes_the_direct_template_not_the_pooled_one()
    {
        if (Withheld())
        {
            return;
        }

        var migration = ServiceBlock(Read(), "db-migrate");

        Assert.Contains(
            "OpenBao__DatabaseConnectionTemplate: \"${ALCIFRA_DATABASE_DIRECT_TEMPLATE:-",
            migration,
            StringComparison.Ordinal);
    }

    [Fact]
    public void The_api_anchor_defaults_to_direct_and_is_overridable_for_the_pooler()
    {
        if (Withheld())
        {
            return;
        }

        var text = Read();
        var anchor = Between(text, "x-kiosk-api-env: &kiosk-api-env", "\nservices:");

        Assert.Contains(
            "OpenBao__DatabaseConnectionTemplate: \"${ALCIFRA_DATABASE_TEMPLATE:-Host=db;Port=5432;Database=alcifra",
            anchor,
            StringComparison.Ordinal);
        Assert.Contains(
            "OpenBao__DatabaseDirectConnectionTemplate: \"${ALCIFRA_DATABASE_DIRECT_TEMPLATE:-}\"",
            anchor,
            StringComparison.Ordinal);
    }

    [Fact]
    public void The_pooler_is_off_by_default_and_pools_in_transaction_mode()
    {
        if (Withheld())
        {
            return;
        }

        var text = Read();
        var pooler = ServiceBlock(text, "pgbouncer");

        Assert.Contains("profiles: [\"pgbouncer\"]", pooler, StringComparison.Ordinal);
        Assert.Contains("PGBOUNCER_POOL_MODE: transaction", pooler, StringComparison.Ordinal);

        // Both api instances plus a rolling replacement's pool must fit the client ceiling.
        var perInstance = int.Parse(Regex.Match(text, @"Database__MaxPoolSize: ""(\d+)""").Groups[1].Value);
        var ceiling = int.Parse(Regex.Match(pooler, @"PGBOUNCER_MAX_CLIENT_CONN: ""(\d+)""").Groups[1].Value);
        Assert.True(
            perInstance * 3 <= ceiling,
            $"{perInstance} per instance × 3 pools = {perInstance * 3} must fit PGBOUNCER_MAX_CLIENT_CONN={ceiling}.");

        // ADR 1281: the server pool stands from boot, but never above the pool PgBouncer may open.
        var defaultPool = int.Parse(Regex.Match(pooler, @"PGBOUNCER_DEFAULT_POOL_SIZE: ""(\d+)""").Groups[1].Value);
        var minPool = int.Parse(Regex.Match(pooler, @"PGBOUNCER_MIN_POOL_SIZE: ""(\d+)""").Groups[1].Value);
        Assert.InRange(minPool, 1, defaultPool);
    }

    [Fact]
    public void The_pooler_stays_on_the_stacks_private_network()
    {
        if (Withheld())
        {
            return;
        }

        var slice = Read();
        // PgBouncer listens for the database only; exposing it on the shared edge network would make the
        // database reachable from every other stack on that network.
        foreach (var name in new[] { "pgbouncer", "pgbouncer-auth" })
        {
            var block = ServiceBlock(slice, name);
            Assert.DoesNotContain("edge", block, StringComparison.Ordinal);
        }
    }

    private static string ServiceBlock(string text, string name)
    {
        // Scope to the services section: `pgbouncer` is also a dependency key under x-kiosk-api-deps, and the
        // first match would be that two-line entry rather than the service.
        var services = text[text.IndexOf("\nservices:", StringComparison.Ordinal)..];
        var marker = $"\n  {name}:\n";
        var from = services.IndexOf(marker, StringComparison.Ordinal);
        Assert.True(from >= 0, $"no `{name}:` service found — it was renamed or removed.");
        from += marker.Length;

        var lines = services[from..].Split('\n');
        var block = new List<string>();
        foreach (var line in lines)
        {
            if (line.Length > 2 && line[0] == ' ' && line[1] == ' ' && line[2] != ' ')
            {
                break;
            }

            block.Add(line);
        }

        return string.Join('\n', block);
    }

    private static string Between(string text, string start, string end)
    {
        var from = text.IndexOf(start, StringComparison.Ordinal);
        Assert.True(from >= 0, $"anchor '{start}' not found");
        var to = text.IndexOf(end, from + start.Length, StringComparison.Ordinal);
        return to < 0 ? text[from..] : text[from..to];
    }

    private static string Read() => File.ReadAllText(Path.Combine(RepoRoot(), "tools", "kiosk", "docker-compose.yml"));

    private static bool Withheld() =>
        PrivateRepositoryGate.RepoRoot() is not { } root || !PrivateRepositoryGate.IsPrivateRepository(root);

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "docker-compose.yaml")))
        {
            dir = dir.Parent;
        }

        Assert.NotNull(dir);
        return dir!.FullName;
    }
}
