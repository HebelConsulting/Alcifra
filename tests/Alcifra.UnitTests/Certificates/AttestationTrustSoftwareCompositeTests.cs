using Alcifra.Infrastructure.Certificates.Attestation;

namespace Alcifra.UnitTests.Certificates;

// Stage 3 of the post-quantum reader retirement (#2738, ADR 1253): the composite-only switch filters SOFTWARE
// (App Attest) reader keys without an ML-KEM half; hardware-token readers and the unattested rung are untouched.
public sealed class AttestationTrustSoftwareCompositeTests
{
    private static AttestationTrust Trust(bool softwareCompositeOnly) => new(
        UnattestedAllowed: true,
        TrustedRoots: new HashSet<string>(StringComparer.Ordinal) { "root" },
        RootNames: new Dictionary<string, string>(StringComparer.Ordinal) { ["root"] = "Root" })
    {
        SoftwareAllowed = true,
        SoftwareCompositeOnly = softwareCompositeOnly,
    };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_classical_software_key_is_addressed_only_while_composite_only_is_off(bool softwareCompositeOnly)
    {
        Assert.Equal(!softwareCompositeOnly, Trust(softwareCompositeOnly).Addresses(rootThumbprint: null, AppAttestVerifier.Format, carriesMlKem: false));
    }

    [Fact]
    public void A_composite_software_key_stays_addressed_under_composite_only()
    {
        Assert.True(Trust(softwareCompositeOnly: true).Addresses(rootThumbprint: null, AppAttestVerifier.Format, carriesMlKem: true));
    }

    [Fact]
    public void Hardware_attested_and_unattested_keys_are_not_filtered_by_composite_only()
    {
        var trust = Trust(softwareCompositeOnly: true);
        Assert.True(trust.Addresses("root", "piv", carriesMlKem: false));
        Assert.True(trust.Addresses(null, format: null, carriesMlKem: false));
    }
}
