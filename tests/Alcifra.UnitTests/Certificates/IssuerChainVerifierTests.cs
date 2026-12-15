using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Alcifra.Infrastructure.Certificates.Attestation;

namespace Alcifra.UnitTests.Certificates;

// Rung 2 of the reader-key ladder (#2818, ADR 1172): issuer trust. The token's own chain is verified offline against the
// installation's issuer roots — and a certificate the chain does NOT reach a trusted issuer root for is refused by name,
// or reported as an unknown root so the unattested rung can decide.
public class IssuerChainVerifierTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;

    private static AttestationAnchor Anchor(TestIssuerChain chain) =>
        new(AttestationCatalogue.Thumbprint(chain.Root), chain.Root);

    private static AttestationVerdict Verify(TestIssuerChain presented, TestIssuerChain trusted, X509Certificate2? leaf = null)
    {
        var certificate = leaf ?? presented.Leaf;
        return IssuerChainVerifier.Verify(
            new AttestationEvidence(IssuerChainVerifier.Format, presented.IntermediatePem, presented.RootPem, null),
            certificate, [Anchor(trusted)]);
    }

    [Fact]
    public void A_chain_reaching_a_trusted_issuer_root_verifies_and_carries_that_root()
    {
        using var chain = TestIssuerChain.Create("Ours");
        var verdict = Verify(chain, chain);

        Assert.Equal(AttestationOutcome.Verified, verdict.Outcome);
        Assert.Equal(AttestationCatalogue.Thumbprint(chain.Root), verdict.RootThumbprint);
    }

    [Fact]
    public void A_chain_to_a_root_the_installation_does_not_trust_is_RootUnknown_and_names_it()
    {
        using var trusted = TestIssuerChain.Create("Ours");
        using var other = TestIssuerChain.Create("Theirs");
        var verdict = Verify(other, trusted);

        Assert.Equal(AttestationOutcome.RootUnknown, verdict.Outcome);
        Assert.Null(verdict.RootThumbprint);
        Assert.Contains("Theirs", verdict.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void A_chain_with_no_trusted_anchor_at_all_is_still_RootUnknown_against_its_own_root()
    {
        using var chain = TestIssuerChain.Create("Ours");
        using var leaf = X509Certificate2.CreateFromPem(chain.LeafPem);
        var verdict = IssuerChainVerifier.Verify(
            new AttestationEvidence(IssuerChainVerifier.Format, chain.IntermediatePem, chain.RootPem, null), leaf, []);

        Assert.Equal(AttestationOutcome.RootUnknown, verdict.Outcome);
        Assert.Contains("Ours", verdict.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void No_presented_certificates_is_Malformed()
    {
        using var chain = TestIssuerChain.Create("Ours");
        using var leaf = X509Certificate2.CreateFromPem(chain.LeafPem);
        var verdict = IssuerChainVerifier.Verify(
            new AttestationEvidence(IssuerChainVerifier.Format, string.Empty, string.Empty, null), leaf, [Anchor(chain)]);

        Assert.Equal(AttestationOutcome.Malformed, verdict.Outcome);
    }

    [Fact]
    public void Unreadable_evidence_is_Malformed()
    {
        using var chain = TestIssuerChain.Create("Ours");
        using var leaf = X509Certificate2.CreateFromPem(chain.LeafPem);
        var verdict = IssuerChainVerifier.Verify(
            new AttestationEvidence(IssuerChainVerifier.Format, "-----BEGIN CERTIFICATE-----\nnot-base64\n-----END CERTIFICATE-----", string.Empty, null),
            leaf, [Anchor(chain)]);

        Assert.Equal(AttestationOutcome.Malformed, verdict.Outcome);
    }

    [Fact]
    public void A_leaf_presented_with_another_chains_root_is_SignatureInvalid()
    {
        using var chain = TestIssuerChain.Create("Ours");
        using var other = TestIssuerChain.Create("Theirs");
        using var leaf = X509Certificate2.CreateFromPem(chain.LeafPem);
        var verdict = IssuerChainVerifier.Verify(
            new AttestationEvidence(IssuerChainVerifier.Format, other.IntermediatePem, other.RootPem, null), leaf, [Anchor(other)]);

        Assert.Equal(AttestationOutcome.SignatureInvalid, verdict.Outcome);
    }

    [Fact]
    public void An_expired_leaf_does_not_verify_even_to_a_trusted_root()
    {
        using var chain = TestIssuerChain.Create("Ours", leafNotBefore: Now.AddDays(-30), leafNotAfter: Now.AddDays(-1));
        var verdict = Verify(chain, chain);

        Assert.NotEqual(AttestationOutcome.Verified, verdict.Outcome);
        Assert.Null(verdict.RootThumbprint);
    }

    [Fact]
    public void A_chain_that_omits_its_intermediate_does_not_verify()
    {
        using var chain = TestIssuerChain.Create("Ours");
        using var leaf = X509Certificate2.CreateFromPem(chain.LeafPem);
        var verdict = IssuerChainVerifier.Verify(
            new AttestationEvidence(IssuerChainVerifier.Format, chain.RootPem, string.Empty, null), leaf, [Anchor(chain)]);

        Assert.Equal(AttestationOutcome.SignatureInvalid, verdict.Outcome);
    }

    // ---- the ladder itself (ADR 1172) ---------------------------------------------------------------

    private static AttestationTrust Trust(
        bool issuerTrustedAllowed, bool unattestedAllowed = false, bool issuerEnabled = true) =>
        new(unattestedAllowed, new HashSet<string>(), new Dictionary<string, string>())
        {
            IssuerTrustedAllowed = issuerTrustedAllowed,
            IssuerRoots = issuerEnabled ? new HashSet<string> { "11" } : new HashSet<string>(),
        };

    [Theory]
    [InlineData(true, true, AttestationState.IssuerTrusted)]
    [InlineData(false, false, AttestationState.RootNotTrusted)]
    public void Issuer_trust_is_its_own_rung_never_attested(bool tenantAllows, bool addresses, AttestationState state)
    {
        var trust = Trust(tenantAllows);

        Assert.Equal(state, trust.StateOf("11", IssuerChainVerifier.Format));
        Assert.NotEqual(AttestationState.Attested, trust.StateOf("11", IssuerChainVerifier.Format));
        Assert.Equal(addresses, trust.Addresses("11", IssuerChainVerifier.Format));
    }

    [Fact]
    public void An_issuer_root_switched_off_for_the_installation_or_the_tenant_trusts_nothing()
    {
        var trust = Trust(issuerTrustedAllowed: true, issuerEnabled: false);

        Assert.Equal(AttestationState.RootNotTrusted, trust.StateOf("11", IssuerChainVerifier.Format));
        Assert.False(trust.Addresses("11", IssuerChainVerifier.Format));
    }

    [Fact]
    public void Rung_two_addresses_its_holder_without_the_unattested_switch_and_the_unattested_switch_addresses_it_as_what_it_is()
    {
        Assert.True(Trust(issuerTrustedAllowed: true, unattestedAllowed: false).Addresses("11", IssuerChainVerifier.Format));

        // With only the unattested switch on, the issuer-rooted certificate is admitted as UNATTESTED — missing the
        // evidence is not what happened, so it is not called issuer-trusted either.
        var unattestedOnly = Trust(issuerTrustedAllowed: false, unattestedAllowed: true);
        Assert.Equal(AttestationState.RootNotTrusted, unattestedOnly.StateOf("11", IssuerChainVerifier.Format));
        Assert.True(unattestedOnly.Addresses("11", IssuerChainVerifier.Format));
    }

    [Fact]
    public void An_attested_root_stays_attested_and_software_proofs_are_not_issuer_trusted()
    {
        var trust = new AttestationTrust(false, new HashSet<string> { "AA" }, new Dictionary<string, string>())
        {
            IssuerTrustedAllowed = true,
            IssuerRoots = new HashSet<string> { "BB" },
        };

        Assert.Equal(AttestationState.Attested, trust.StateOf("AA", IssuerChainVerifier.Format));
        Assert.Equal(AttestationState.IssuerTrusted, trust.StateOf("BB", IssuerChainVerifier.Format));
        Assert.Equal(AttestationState.NotAttested, trust.StateOf(null, AppAttestVerifier.Format));
        Assert.False(trust.Addresses(null, AppAttestVerifier.Format));
    }

    private sealed class TestIssuerChain : IDisposable
    {
        private readonly RSA _rootKey;
        private readonly RSA _intermediateKey;
        private readonly RSA _leafKey;

        private TestIssuerChain(
            RSA rootKey,
            RSA intermediateKey,
            RSA leafKey,
            X509Certificate2 root,
            X509Certificate2 intermediate,
            string leafPem)
        {
            _rootKey = rootKey;
            _intermediateKey = intermediateKey;
            _leafKey = leafKey;
            Root = root;
            Intermediate = intermediate;
            RootPem = root.ExportCertificatePem();
            IntermediatePem = intermediate.ExportCertificatePem() + "\n" + RootPem;
            LeafPem = leafPem;
            Leaf = X509Certificate2.CreateFromPem(leafPem);
        }

        public X509Certificate2 Root { get; }
        public X509Certificate2 Intermediate { get; }
        public X509Certificate2 Leaf { get; }
        public string RootPem { get; }
        public string IntermediatePem { get; }
        public string LeafPem { get; }

        public static TestIssuerChain Create(string organisation, DateTimeOffset? leafNotBefore = null, DateTimeOffset? leafNotAfter = null)
        {
            var rootKey = RSA.Create(2048);
            var rootRequest = new CertificateRequest($"CN={organisation} Root CA", rootKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            rootRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
            rootRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
            var root = rootRequest.CreateSelfSigned(Now.AddYears(-5), Now.AddYears(5));

            var intermediateKey = RSA.Create(2048);
            var intermediateRequest = new CertificateRequest($"CN={organisation} Issuing CA 1", intermediateKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            intermediateRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
            intermediateRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
            var intermediatePublic = intermediateRequest.Create(root, Now.AddYears(-2), Now.AddYears(2), Serial());
            var intermediate = intermediatePublic.CopyWithPrivateKey(intermediateKey);

            var leafKey = RSA.Create(2048);
            var leafRequest = new CertificateRequest($"CN={organisation} Card Holder", leafKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            leafRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
            leafRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.NonRepudiation, true));
            var leaf = leafRequest.Create(intermediate, leafNotBefore ?? Now.AddMonths(-1), leafNotAfter ?? Now.AddMonths(11), Serial());

            return new TestIssuerChain(rootKey, intermediateKey, leafKey, root, intermediate, leaf.ExportCertificatePem());
        }

        private static byte[] Serial()
        {
            var serial = new byte[8];
            RandomNumberGenerator.Fill(serial);
            serial[0] &= 0x7F;   // positive
            return serial;
        }

        public void Dispose()
        {
            Leaf.Dispose();
            Intermediate.Dispose();
            Root.Dispose();
            _leafKey.Dispose();
            _intermediateKey.Dispose();
            _rootKey.Dispose();
        }
    }
}
