using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.EntityFrameworkCore;
using Alcifra.Domain.Certificates;
using Alcifra.Domain.Masks;
using Alcifra.Infrastructure.Certificates;
using Alcifra.Infrastructure.Certificates.Attestation;
using Alcifra.Infrastructure.Persistence;
using Alcifra.TestSupport;

namespace Alcifra.IntegrationTests;

// Rung 2 of the reader-key ladder (#2818, ADR 1172): issuer trust. A platform administrator pins an ISSUER root
// (Kind = issuer); a certificate whose presented chain reaches it is issuer-trusted — where the tenant's policy
// allows issuer-trusted certificates — and NEVER attested, so a tenant requiring attestation still does not count it
// as rung 1.
public partial class CertificateRegistryTests
{
    private static async Task<TrustedAttestationRoot> TrustIssuerAsync(AlcifraDbContext db, TestIssuerChain chain, bool enabled = true)
    {
        var root = new TrustedAttestationRoot
        {
            Id = Guid.NewGuid(),
            Name = "Issuer test root",
            CertificatePem = chain.RootPem,
            Thumbprint = AttestationCatalogue.Thumbprint(chain.Root),
            Kind = TrustedAttestationRoot.IssuerKind,
            Enabled = enabled,
            CreatedAt = DateTimeOffset.UtcNow,
        };
        db.TrustedAttestationRoots.Add(root);
        await db.SaveChangesAsync();
        return root;
    }

    private static async Task<Guid> FileIssuerChainedAsync(Seed seed, AlcifraDbContext db, TestIssuerChain chain)
    {
        var documentId = await FileAsync(seed, db, chain.LeafPem);
        db.CertificateAttestations.Add(new CertificateAttestation
        {
            DocumentId = documentId,
            TenantId = seed.TenantId,
            Format = IssuerChainVerifier.Format,
            AttestationCertificatePem = chain.IntermediatePem,
            IntermediateCertificatePem = string.Empty,
            Slot = string.Empty,
            CreatedAt = DateTimeOffset.UtcNow,
        });
        await db.SaveChangesAsync();
        await ProjectAsync(db, seed, documentId);
        return documentId;
    }

    [Fact]
    public async Task An_issuer_chain_to_a_pinned_issuer_root_addresses_its_holder_only_where_the_tenant_allows_issuer_trust()
    {
        var seed = await SeedAsync(unattestedAllowed: false);
        await using var db = Context(seed.Connection, seed.TenantId);
        using var chain = TestIssuerChain.Create("Ours");
        var root = await TrustIssuerAsync(db, chain);

        await FileIssuerChainedAsync(seed, db, chain);

        Assert.Equal(root.Thumbprint, (await db.EnrolledCertificates.AsNoTracking().SingleAsync()).AttestationRootThumbprint);

        // No policy saved: rung 2 is off by default, the chain is known but not admitted.
        Assert.Empty(await CertificateRegistry.ForReaderAsync(db, seed.UserId, DateTimeOffset.UtcNow, seed.Storage));
        Assert.Equal(AttestationState.RootNotTrusted, (await AttestationTrust.ForTenantAsync(db, seed.TenantId, seed.Storage)).StateOf(root.Thumbprint, IssuerChainVerifier.Format));

        // Policy off explicitly: the same answer.
        await SetPolicyAsync(seed, db, issuerTrustedAllowed: false);
        Assert.Empty(await CertificateRegistry.ForReaderAsync(db, seed.UserId, DateTimeOffset.UtcNow, seed.Storage));

        // Policy on: issuer-trusted — and still NOT attested.
        await SetPolicyAsync(seed, db, issuerTrustedAllowed: true);
        Assert.Single(await CertificateRegistry.ForReaderAsync(db, seed.UserId, DateTimeOffset.UtcNow, seed.Storage));
        var trust = await AttestationTrust.ForTenantAsync(db, seed.TenantId, seed.Storage);
        Assert.Equal(AttestationState.IssuerTrusted, trust.StateOf(root.Thumbprint, IssuerChainVerifier.Format));
        Assert.NotEqual(AttestationState.Attested, trust.StateOf(root.Thumbprint, IssuerChainVerifier.Format));
    }

    [Fact]
    public async Task An_issuer_root_switched_off_by_the_installation_or_the_tenant_trusts_nothing()
    {
        var seed = await SeedAsync(unattestedAllowed: false);
        await using var db = Context(seed.Connection, seed.TenantId);
        using var chain = TestIssuerChain.Create("Ours");
        var root = await TrustIssuerAsync(db, chain);
        await SetPolicyAsync(seed, db, issuerTrustedAllowed: true);
        await FileIssuerChainedAsync(seed, db, chain);
        Assert.Single(await CertificateRegistry.ForReaderAsync(db, seed.UserId, DateTimeOffset.UtcNow, seed.Storage));

        db.TenantDisabledAttestationRoots.Add(new TenantDisabledAttestationRoot { TenantId = seed.TenantId, RootId = root.Id, CreatedAt = DateTimeOffset.UtcNow });
        await db.SaveChangesAsync();
        Assert.Empty(await CertificateRegistry.ForReaderAsync(db, seed.UserId, DateTimeOffset.UtcNow, seed.Storage));

        // Switch the root off for the installation: the same answer.
        db.TenantDisabledAttestationRoots.RemoveRange(await db.TenantDisabledAttestationRoots.ToListAsync());
        root.Enabled = false;
        await db.SaveChangesAsync();
        Assert.Empty(await CertificateRegistry.ForReaderAsync(db, seed.UserId, DateTimeOffset.UtcNow, seed.Storage));
    }

    [Fact]
    public async Task An_attestation_root_does_not_anchor_an_issuer_chain_and_an_issuer_root_does_not_anchor_attestation_evidence()
    {
        var seed = await SeedAsync(unattestedAllowed: false);
        await using var db = Context(seed.Connection, seed.TenantId);
        using var chain = TestIssuerChain.Create("Ours");
        using var hierarchy = TestAttestationHierarchy.Direct();

        // The same root certificate pinned as an ATTESTATION root anchors no issuer chain: the issuer-chain evidence
        // ends at RootUnknown, so the projection records no root.
        var wrongKind = new TrustedAttestationRoot
        {
            Id = Guid.NewGuid(),
            Name = "Wrong kind",
            CertificatePem = chain.RootPem,
            Thumbprint = AttestationCatalogue.Thumbprint(chain.Root),
            CreatedAt = DateTimeOffset.UtcNow,
        };
        db.TrustedAttestationRoots.Add(wrongKind);
        using var otherChain = TestIssuerChain.Create("Other");
        await TrustIssuerAsync(db, otherChain);
        await FileIssuerChainedAsync(seed, db, chain);
        Assert.Null((await db.EnrolledCertificates.AsNoTracking().SingleAsync()).AttestationRootThumbprint);

        // A PIV attestation's anchors come only from attestation roots: the issuer kinds are ignored.
        var key = hierarchy.NewKey("alice");
        using var leaf = X509Certificate2.CreateFromPem(key.CertificatePem);
        var verdict = await AttestationTrust.VerifyAsync(db,
            new AttestationEvidence(PivAttestationVerifier.Format, key.AttestationPem, key.IntermediatePem, "9d"), leaf);
        Assert.Equal(AttestationOutcome.RootUnknown, verdict.Outcome);
    }

    [Fact]
    public async Task An_issuer_root_uploaded_later_makes_stored_issuer_chain_evidence_trusted_on_reverification()
    {
        var seed = await SeedAsync(unattestedAllowed: false);
        await using var db = Context(seed.Connection, seed.TenantId);
        using var chain = TestIssuerChain.Create("Ours");
        await FileIssuerChainedAsync(seed, db, chain);
        Assert.Null((await db.EnrolledCertificates.AsNoTracking().SingleAsync()).AttestationRootThumbprint);

        var root = await TrustIssuerAsync(db, chain);
        Assert.Equal(1, await AttestationReverification.RunAsync(db, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance));

        Assert.Equal(root.Thumbprint, (await db.EnrolledCertificates.AsNoTracking().SingleAsync()).AttestationRootThumbprint);
    }

    [Fact]
    public async Task ForTenantAsync_keeps_attestation_roots_and_issuer_roots_apart()
    {
        var seed = await SeedAsync(unattestedAllowed: false);
        await using var db = Context(seed.Connection, seed.TenantId);
        using var hierarchy = TestAttestationHierarchy.Direct();
        var attestationRoot = await TrustAsync(db, hierarchy);
        using var chain = TestIssuerChain.Create("Ours");
        var issuerRoot = await TrustIssuerAsync(db, chain);

        var trust = await AttestationTrust.ForTenantAsync(db, seed.TenantId, seed.Storage);

        Assert.Contains(attestationRoot.Thumbprint, trust.TrustedRoots);
        Assert.DoesNotContain(issuerRoot.Thumbprint, trust.TrustedRoots);
        Assert.Contains(issuerRoot.Thumbprint, trust.IssuerRoots);
        Assert.DoesNotContain(attestationRoot.Thumbprint, trust.IssuerRoots);
    }

    private sealed class TestIssuerChain : IDisposable
    {
        private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;
        private readonly RSA _rootKey;
        private readonly RSA _intermediateKey;
        private readonly RSA _leafKey;

        private TestIssuerChain(
            RSA rootKey,
            RSA intermediateKey,
            RSA leafKey,
            X509Certificate2 root,
            string rootPem,
            string intermediatePem,
            string leafPem)
        {
            _rootKey = rootKey;
            _intermediateKey = intermediateKey;
            _leafKey = leafKey;
            Root = root;
            RootPem = rootPem;
            IntermediatePem = intermediatePem;
            LeafPem = leafPem;
        }

        public X509Certificate2 Root { get; }
        public string RootPem { get; }
        public string IntermediatePem { get; }
        public string LeafPem { get; }

        public static TestIssuerChain Create(string organisation)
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
            var intermediate = intermediateRequest.Create(root, Now.AddYears(-2), Now.AddYears(2), Serial()).CopyWithPrivateKey(intermediateKey);

            var leafKey = RSA.Create(2048);
            var leafRequest = new CertificateRequest($"CN={organisation} Card Holder", leafKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            leafRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
            leafRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.NonRepudiation, true));
            var leaf = leafRequest.Create(intermediate, Now.AddMonths(-1), Now.AddMonths(11), Serial());

            var rootPem = root.ExportCertificatePem();
            return new TestIssuerChain(rootKey, intermediateKey, leafKey, root, rootPem,
                intermediate.ExportCertificatePem() + "\n" + rootPem, leaf.ExportCertificatePem());
        }

        private static byte[] Serial()
        {
            var serial = new byte[8];
            RandomNumberGenerator.Fill(serial);
            serial[0] &= 0x7F;
            return serial;
        }

        public void Dispose()
        {
            Root.Dispose();
            _leafKey.Dispose();
            _intermediateKey.Dispose();
            _rootKey.Dispose();
        }
    }
}
