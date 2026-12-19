using System.Text.RegularExpressions;

namespace Alcifra.UnitTests;

// OpenBao 2.7 removed the file storage backend (#1732), so the image pins in images.env and the chart name a
// version that cannot open a `storage "file"` config at all. The version locks in PinnedImageLockstepTests cannot
// see that: the compose, chart, kiosk, vendor and entrypoint configs are the other half of the same upgrade and
// have to move together. These are the four copies of the server config and the entrypoint that migrates a 2.6
// volume on first start.
public sealed partial class OpenBaoStorageBackendTests
{
    private static readonly (string Dir, string LegacyStateDir)[] Copies =
    [
        ("scripts", "/openbao-state"),
        ("tools/kiosk/config", "/openbao-state"),
        ("tools/vendor/config", "/openbao-state"),
        ("charts/alcifra/files", "/openbao"),
    ];

    [GeneratedRegex(@"openbao-plugin-kms-aws:v[^""]+@sha256:[a-f0-9]{64}")]
    private static partial Regex PinnedKmsPlugin();

    [Fact]
    public void Every_openbao_copy_uses_pebbledb_and_its_entrypoint_migrates_a_file_volume_once()
    {
        if (PrivateRepositoryGate.RepoRoot() is not { } root)
        {
            return;
        }

        var privateRepository = PrivateRepositoryGate.IsPrivateRepository(root);
        var copies = Copies.Where(c => privateRepository || !c.Dir.StartsWith("tools/", StringComparison.Ordinal)).ToList();
        Assert.True(copies.Count >= 2, "Not enough OpenBao copies found to make this guard meaningful.");

        foreach (var (dir, state) in copies)
        {
            var config = File.ReadAllText(Path.Combine(root, dir, "openbao.hcl"));
            Assert.DoesNotContain("storage \"file\"", config, StringComparison.Ordinal);
            Assert.Contains("storage \"pebbledb\"", config, StringComparison.Ordinal);
            Assert.Contains($"path = \"{state}/pebbledb\"", config, StringComparison.Ordinal);

            var entrypoint = File.ReadAllText(Path.Combine(root, dir, "openbao-entrypoint.sh"));
            Assert.Contains("bao operator migrate -config=/tmp/openbao-migrate.hcl", entrypoint, StringComparison.Ordinal);
            Assert.Contains("storage_source \"file\"", entrypoint, StringComparison.Ordinal);
            Assert.Contains("storage_destination \"pebbledb\"", entrypoint, StringComparison.Ordinal);
            Assert.Contains($"path = \"{state}/file\"", entrypoint, StringComparison.Ordinal);
            Assert.Contains($"path = \"{state}/pebbledb.tmp\"", entrypoint, StringComparison.Ordinal);
            Assert.Contains(".pebbledb-migrated", entrypoint, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void The_chart_awskms_seal_declares_the_external_kms_plugin_pinned_by_digest()
    {
        if (PrivateRepositoryGate.RepoRoot() is not { } root)
        {
            return;
        }

        // OpenBao 2.7 also removed the built-in KMS seals (#1732); a chart with only `seal "awskms"` fails to
        // configure the seal. The plugin image is pinned by digest, not a floating tag.
        var template = File.ReadAllText(
            Path.Combine(root, "charts", "alcifra", "templates", "deps", "openbao.yaml"));
        Assert.Contains("plugin \"kms\" \"awskms\"", template, StringComparison.Ordinal);
        Assert.Matches(PinnedKmsPlugin(), template);

        var config = File.ReadAllText(Path.Combine(root, "charts", "alcifra", "files", "openbao.hcl"));
        Assert.Contains("plugin_directory = \"/openbao/plugins\"", config, StringComparison.Ordinal);
        Assert.Contains("plugin_auto_download = true", config, StringComparison.Ordinal);
    }
}
