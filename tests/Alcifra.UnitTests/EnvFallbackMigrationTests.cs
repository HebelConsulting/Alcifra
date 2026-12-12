using System.Text.RegularExpressions;

namespace Alcifra.UnitTests;

// The `.env` migration and the compose fallbacks move together (#2249, ADR 1145 point 4): docker-compose.yaml still
// reads four pre-rename `SA_*` spellings as fallbacks, and each host's own update migrates an old `.env` to the
// current names — tools/kiosk/migrate-env.sh for the kiosk, the same block in tools/vendor/install.sh for the vendor
// stack. A migration list that drifts from the fallbacks fails here: a fallback nobody migrates keeps the old
// spelling alive forever (ADR 1145's retirement trigger can never fire), and a pair nothing reads is dead code a
// test would otherwise keep alive. When the last fallback retires, the lists empty together and this guard passes
// vacuously — the scripts leave in the same change.
public partial class EnvFallbackMigrationTests
{
    [Fact]
    public void Every_compose_fallback_is_migrated_by_both_hosts_and_nothing_more()
    {
        // A root exists in the public mirror too; only the private repository HAS tools/ (ADR 0484).
        if (PrivateRepositoryGate.RepoRoot() is not { } root || !PrivateRepositoryGate.IsPrivateRepository(root))
        {
            return;
        }

        var compose = File.ReadAllText(Path.Combine(root, "docker-compose.yaml"));
        var fallbacks = Fallback().Matches(compose)
            .Select(m => (Old: m.Groups["old"].Value, New: m.Groups["new"].Value))
            .ToHashSet();
        Assert.NotEmpty(fallbacks);

        foreach (var (name, path) in new[]
        {
            ("tools/kiosk/migrate-env.sh", Path.Combine(root, "tools", "kiosk", "migrate-env.sh")),
            ("tools/vendor/install.sh", Path.Combine(root, "tools", "vendor", "install.sh")),
        })
        {
            var migrated = Migration().Matches(File.ReadAllText(path))
                .Select(m => (Old: m.Groups["old"].Value, New: m.Groups["new"].Value))
                .ToHashSet();
            Assert.True(fallbacks.SetEquals(migrated),
                $"{name}'s migration list and docker-compose.yaml's fallbacks disagree:"
                + $"\n  in compose, not migrated: {Pairs(fallbacks.Except(migrated))}"
                + $"\n  migrated, no longer read: {Pairs(migrated.Except(fallbacks))}");
        }
    }

    private static string Pairs(IEnumerable<(string Old, string New)> pairs) =>
        string.Join(", ", pairs.OrderBy(p => p.Old, StringComparer.Ordinal).Select(p => $"{p.Old} → {p.New}"));

    /// <summary>The shipped transition read, <c>${ALCIFRA_X:-${SA_X:-…}}</c>.</summary>
    [GeneratedRegex(@"\$\{(?<new>ALCIFRA_[A-Z0-9_]+):-\$\{(?<old>SA_[A-Z0-9_]+):-")]
    private static partial Regex Fallback();

    /// <summary><c>migrate SA_OLD ALCIFRA_NEW</c> (kiosk) or <c>migrate_env_key SA_OLD ALCIFRA_NEW</c> (vendor).</summary>
    [GeneratedRegex(@"migrate(?:_env_key)? (?<old>SA_[A-Z0-9_]+) (?<new>ALCIFRA_[A-Z0-9_]+)")]
    private static partial Regex Migration();
}
