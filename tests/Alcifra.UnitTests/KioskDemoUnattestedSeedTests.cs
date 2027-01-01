namespace Alcifra.UnitTests;

// The kiosk's Demo tenant admits unattested certificates (ADR 1290), so a visitor's phone signing key can enrol: the
// iPhone's enclave key carries no attestation (ADR 1129). The seed wore the retired spelling --unattested-hardware
// for a month after the option became --unattested; the CLI ignored the unknown option silently and the live Demo
// tenant kept refusing the key until 2026-12-31.
public class KioskDemoUnattestedSeedTests
{
    [Fact]
    public void The_kiosk_seed_admits_unattested_certificates_for_the_demo_tenant()
    {
        if (PrivateRepositoryGate.RepoRoot() is not { } root || !PrivateRepositoryGate.IsPrivateRepository(root))
        {
            return; // tools/ and docs/ are withheld from the public mirror (ADR 0484)
        }

        var compose = File.ReadAllText(Path.Combine(root, "tools", "kiosk", "docker-compose.yml"));
        var overlay = File.ReadAllText(Path.Combine(root, "charts", "alcifra", "values-kiosk.yaml"));
        var seed = File.ReadAllText(Path.Combine(root, "tools", "kiosk", "messenger-seed.sh"));
        var deployGuide = File.ReadAllText(Path.Combine(root, "docs", "deploy", "README.md"));

        Assert.Contains("Demo__Certificates__UnattestedAllowed: \"true\"", compose, StringComparison.Ordinal);
        Assert.Contains("- name: Demo__Certificates__UnattestedAllowed", overlay, StringComparison.Ordinal);
        Assert.Contains("certificates settings set --unattested allowed", seed, StringComparison.Ordinal);
        // Comments may name the retired spelling; a command line may not.
        Assert.DoesNotContain(
            seed.Split('\n').Where(line => !line.TrimStart().StartsWith('#')),
            line => line.Contains("--unattested-hardware", StringComparison.Ordinal));
        Assert.DoesNotContain("--unattested-hardware", deployGuide, StringComparison.Ordinal);
    }
}
