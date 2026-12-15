using System.Security.Cryptography.X509Certificates;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Alcifra.Domain.Certificates;
using Alcifra.Domain.Documents;
using Alcifra.Domain.Masks;
using Alcifra.Infrastructure.Certificates;
using Alcifra.Infrastructure.Certificates.Attestation;
using Alcifra.Infrastructure.Certificates.Policy;
using Alcifra.Infrastructure.Persistence;
using Alcifra.TestSupport;

namespace Alcifra.IntegrationTests;

// Attested enrolment in the registry (#1790, ADR 0963), on a tenant that requires attestation: the projection derives the
// root from the stored evidence, and the reader answer leaves out what is not attested to a root trusted here NOW, so
// switching a root or the tenant's setting takes effect without touching a certificate. Plus the schema's own rules.
public partial class CertificateRegistryTests
{
    private static async Task<TrustedAttestationRoot> TrustAsync(AlcifraDbContext db, TestAttestationHierarchy hierarchy, bool enabled = true)
    {
        var root = new TrustedAttestationRoot
        {
            Id = Guid.NewGuid(),
            Name = "Test root",
            CertificatePem = hierarchy.RootPem,
            Thumbprint = AttestationCatalogue.Thumbprint(hierarchy.Root),
            Enabled = enabled,
            CreatedAt = DateTimeOffset.UtcNow,
        };
        db.TrustedAttestationRoots.Add(root);
        await db.SaveChangesAsync();
        return root;
    }

    private static async Task<Guid> FileAttestedAsync(Seed seed, AlcifraDbContext db, TestKey key, string? attestationPem = null)
    {
        var documentId = await FileAsync(seed, db, key.CertificatePem);
        db.CertificateAttestations.Add(new CertificateAttestation
        {
            DocumentId = documentId,
            TenantId = seed.TenantId,
            Format = "piv",
            AttestationCertificatePem = attestationPem ?? key.AttestationPem,
            IntermediateCertificatePem = key.IntermediatePem,
            Slot = "9d",
            CreatedAt = DateTimeOffset.UtcNow,
        });
        await db.SaveChangesAsync();
        await ProjectAsync(db, seed, documentId);
        return documentId;
    }

    // A SOFTWARE enrolment's row, as the enrolment writes it (#2739, ADR 1154): the format names the App Attest verdict,
    // and the chain columns are empty — the proof attested the app instance, not a token.
    private static async Task<Guid> FileSoftwareAttestedAsync(Seed seed, AlcifraDbContext db, string pem)
    {
        var documentId = await FileAsync(seed, db, pem);
        db.CertificateAttestations.Add(new CertificateAttestation
        {
            DocumentId = documentId,
            TenantId = seed.TenantId,
            Format = AppAttestVerifier.Format,
            AttestationCertificatePem = string.Empty,
            IntermediateCertificatePem = string.Empty,
            DeviceSerial = string.Empty,
            FirmwareVersion = string.Empty,
            Slot = string.Empty,
            CreatedAt = DateTimeOffset.UtcNow,
        });
        await db.SaveChangesAsync();
        await ProjectAsync(db, seed, documentId);
        return documentId;
    }

    // The tenant's certificate policy is a DOCUMENT (ADR 1128), and its software allowances are read live at every
    // reader answer (ADRs 1154, 1158): the tests write the same document the policy controller writes.
    private static Task SetSoftwareAllowedAsync(Seed seed, AlcifraDbContext db, bool allowed) =>
        SetPolicyAsync(seed, db, softwareAllowed: allowed);

    private static async Task SetPolicyAsync(Seed seed, AlcifraDbContext db, bool softwareAllowed = false, bool issuerTrustedAllowed = false)
    {
        // A save is a NEW VERSION of the one policy document, as the controller writes it (#2738): a second document with
        // the same name would break sibling uniqueness, and the reader answer follows CurrentVersionId.
        var document = await db.Documents.FirstOrDefaultAsync(d =>
            db.MaskVersions.Any(v => v.Id == d.MaskVersionId && v.MaskId == WellKnownMaskIds.CertificatePolicy));
        var documentId = document?.Id ?? Guid.NewGuid();
        var objectKey = $"k/policy-{Guid.NewGuid()}.json";
        seed.Storage.Objects[objectKey] = Encoding.UTF8.GetBytes(
            new CertificatePolicy { PhoneKeySoftwareAllowed = softwareAllowed, IssuerTrustedAllowed = issuerTrustedAllowed }.ToJson());
        if (document is null)
        {
            db.Documents.Add(new Document
            {
                Id = documentId,
                TenantId = seed.TenantId,
                ParentId = await ReaderFolderAsync(seed, db),
                Name = "Certificate policy",
                MaskVersionId = await MaskVersionAsync(db, WellKnownMaskIds.CertificatePolicy),
                CreatedByUserId = seed.UserId,
                CreatedAt = DateTimeOffset.UtcNow,
            });
        }

        var version = new DocumentVersion
        {
            Id = Guid.NewGuid(),
            TenantId = seed.TenantId,
            DocumentId = documentId,
            Status = DocumentVersionStatus.Confirmed,
            VersionNumber = document is null ? 1 : await DocumentVersionNumbers.NextAsync(db, documentId, CancellationToken.None),
            Sha256Hash = new string('a', 64),
            ObjectKey = objectKey,
            CreatedByUserId = seed.UserId,
            CreatedAt = DateTimeOffset.UtcNow,
        };
        db.DocumentVersions.Add(version);
        if (document is not null)
        {
            document.CurrentVersionId = version.Id;
        }

        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task An_attested_certificate_records_its_root_and_addresses_its_holder_while_the_root_is_trusted()
    {
        var seed = await SeedAsync(unattestedAllowed: false);
        await using var db = Context(seed.Connection, seed.TenantId);
        using var hierarchy = TestAttestationHierarchy.WithIntermediates();
        var root = await TrustAsync(db, hierarchy);

        await FileAttestedAsync(seed, db, hierarchy.NewKey("alice"));

        Assert.Equal(root.Thumbprint, (await db.EnrolledCertificates.SingleAsync()).AttestationRootThumbprint);
        Assert.Single(await CertificateRegistry.ForReaderAsync(db, seed.UserId, DateTimeOffset.UtcNow));

        // Switched off for the installation: out at once, the certificate row untouched.
        root.Enabled = false;
        await db.SaveChangesAsync();
        Assert.Empty(await CertificateRegistry.ForReaderAsync(db, seed.UserId, DateTimeOffset.UtcNow));
        Assert.Equal(root.Thumbprint, (await db.EnrolledCertificates.AsNoTracking().SingleAsync()).AttestationRootThumbprint);
    }

    [Fact]
    public async Task A_root_the_TENANT_switched_off_leaves_the_certificate_out_for_that_tenant()
    {
        var seed = await SeedAsync(unattestedAllowed: false);
        await using var db = Context(seed.Connection, seed.TenantId);
        using var hierarchy = TestAttestationHierarchy.Direct();
        var root = await TrustAsync(db, hierarchy);
        await FileAttestedAsync(seed, db, hierarchy.NewKey("alice"));

        db.TenantDisabledAttestationRoots.Add(new TenantDisabledAttestationRoot { TenantId = seed.TenantId, RootId = root.Id, CreatedAt = DateTimeOffset.UtcNow });
        await db.SaveChangesAsync();

        Assert.Empty(await CertificateRegistry.ForReaderAsync(db, seed.UserId, DateTimeOffset.UtcNow));
    }

    [Fact]
    public async Task An_unattested_certificate_drops_out_unless_the_tenant_allows_hardware_without_attestation()
    {
        var seed = await SeedAsync(unattestedAllowed: false);
        await using var db = Context(seed.Connection, seed.TenantId);
        var documentId = await FileAsync(seed, db, Valid("alice"));
        await ProjectAsync(db, seed, documentId);

        Assert.Null((await db.EnrolledCertificates.SingleAsync()).AttestationRootThumbprint);
        Assert.Empty(await CertificateRegistry.ForReaderAsync(db, seed.UserId, DateTimeOffset.UtcNow));

        var tenant = await db.Tenants.SingleAsync();
        tenant.CertificateUnattestedAllowed = true;
        await db.SaveChangesAsync();
        Assert.Single(await CertificateRegistry.ForReaderAsync(db, seed.UserId, DateTimeOffset.UtcNow));
    }

    [Fact]
    public async Task Evidence_that_does_not_verify_is_read_as_not_attested_and_the_save_does_not_fail()
    {
        var seed = await SeedAsync(unattestedAllowed: false);
        await using var db = Context(seed.Connection, seed.TenantId);
        using var hierarchy = TestAttestationHierarchy.Direct();
        await TrustAsync(db, hierarchy);
        var key = hierarchy.NewKey("alice");

        await FileAttestedAsync(seed, db, key, attestationPem: hierarchy.NewKey("other").AttestationPem);   // another key's

        Assert.Null((await db.EnrolledCertificates.SingleAsync()).AttestationRootThumbprint);
        Assert.Empty(await CertificateRegistry.ForReaderAsync(db, seed.UserId, DateTimeOffset.UtcNow));
    }

    [Fact]
    public async Task A_root_uploaded_LATER_makes_stored_evidence_attested_on_reverification()
    {
        var seed = await SeedAsync(unattestedAllowed: false);
        await using var db = Context(seed.Connection, seed.TenantId);
        using var hierarchy = TestAttestationHierarchy.Direct();
        await FileAttestedAsync(seed, db, hierarchy.NewKey("alice"));
        Assert.Null((await db.EnrolledCertificates.SingleAsync()).AttestationRootThumbprint);

        var root = await TrustAsync(db, hierarchy);
        Assert.Equal(1, await AttestationReverification.RunAsync(db, NullLogger.Instance));

        Assert.Equal(root.Thumbprint, (await db.EnrolledCertificates.AsNoTracking().SingleAsync()).AttestationRootThumbprint);
        Assert.Single(await CertificateRegistry.ForReaderAsync(db, seed.UserId, DateTimeOffset.UtcNow));
    }

    [Fact]
    public async Task Schema_one_root_per_thumbprint_one_per_catalogue_key_and_any_number_uploaded()
    {
        var seed = await SeedAsync();
        await using var db = Context(seed.Connection, seed.TenantId);
        TrustedAttestationRoot Row(string thumbprint, string? key) => new()
        {
            Id = Guid.NewGuid(),
            Name = "R",
            CertificatePem = "pem",
            Thumbprint = thumbprint,
            CatalogueKey = key,
            CreatedAt = DateTimeOffset.UtcNow,
        };

        db.TrustedAttestationRoots.AddRange(Row(new string('A', 64), null), Row(new string('B', 64), null), Row(new string('C', 64), "one"));
        await db.SaveChangesAsync();

        db.TrustedAttestationRoots.Add(Row(new string('A', 64), null));
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        db.ChangeTracker.Clear();

        db.TrustedAttestationRoots.Add(Row(new string('D', 64), "one"));
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
    }

    [Fact]
    public async Task Schema_evidence_goes_with_its_document_and_a_tenant_switch_goes_with_its_root()
    {
        var seed = await SeedAsync();
        await using var db = Context(seed.Connection, seed.TenantId);
        using var hierarchy = TestAttestationHierarchy.Direct();
        var root = await TrustAsync(db, hierarchy);
        var documentId = await FileAttestedAsync(seed, db, hierarchy.NewKey("alice"));
        db.TenantDisabledAttestationRoots.Add(new TenantDisabledAttestationRoot { TenantId = seed.TenantId, RootId = root.Id, CreatedAt = DateTimeOffset.UtcNow });
        await db.SaveChangesAsync();

        await db.Database.ExecuteSqlRawAsync("PRAGMA foreign_keys = ON");
        await db.EnrolledCertificates.Where(c => c.DocumentId == documentId).ExecuteDeleteAsync();
        await db.DocumentVersions.Where(v => v.DocumentId == documentId).ExecuteDeleteAsync();
        await db.FieldValues.Where(v => v.DocumentId == documentId).ExecuteDeleteAsync();
        await db.ResourcePrincipals.Where(p => p.ResourceDocumentId == documentId).ExecuteDeleteAsync();
        await db.Documents.IgnoreQueryFilters().Where(d => d.Id == documentId).ExecuteDeleteAsync();
        Assert.Empty(await db.CertificateAttestations.ToListAsync());

        await db.TrustedAttestationRoots.Where(r => r.Id == root.Id).ExecuteDeleteAsync();
        Assert.Empty(await db.TenantDisabledAttestationRoots.ToListAsync());
    }

    [Fact]
    public async Task A_software_attested_reader_is_addressed_where_the_tenant_allows_software_keys()
    {
        // The walk's finding (#2739): with hardware attestation required, a software key whose App Attest proof passed
        // still has to ADDRESS its holder — otherwise the tenant's allowance is meaningless and the phone key never
        // appears among an envelope's recipients.
        var seed = await SeedAsync(unattestedAllowed: false);
        await using var db = Context(seed.Connection, seed.TenantId);
        await SetSoftwareAllowedAsync(seed, db, allowed: true);
        await FileSoftwareAttestedAsync(seed, db, Valid("alice"));

        Assert.Null((await db.EnrolledCertificates.SingleAsync()).AttestationRootThumbprint);   // no hardware root — by design
        Assert.Single(await CertificateRegistry.ForReaderAsync(db, seed.UserId, DateTimeOffset.UtcNow, seed.Storage));
    }

    [Fact]
    public async Task The_same_software_attested_reader_is_not_addressed_while_the_tenant_does_not_allow_software_keys()
    {
        // Switches are read at every answer: the same rows, the same certificate, and the allowance decides. Off means
        // out — including a tenant that never saved a policy at all (the switch's own default).
        var seed = await SeedAsync(unattestedAllowed: false);
        await using var db = Context(seed.Connection, seed.TenantId);
        await SetSoftwareAllowedAsync(seed, db, allowed: false);
        await FileSoftwareAttestedAsync(seed, db, Valid("alice"));

        Assert.Empty(await CertificateRegistry.ForReaderAsync(db, seed.UserId, DateTimeOffset.UtcNow, seed.Storage));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Hardware_attested_readers_are_unaffected_by_the_software_allowance(bool softwareAllowed)
    {
        // The hardware rule (ADR 0963) does not know the software switch exists: same root, same answer, either way.
        var seed = await SeedAsync(unattestedAllowed: false);
        await using var db = Context(seed.Connection, seed.TenantId);
        await SetSoftwareAllowedAsync(seed, db, softwareAllowed);
        using var hierarchy = TestAttestationHierarchy.Direct();
        await TrustAsync(db, hierarchy);
        await FileAttestedAsync(seed, db, hierarchy.NewKey("alice"));

        Assert.Single(await CertificateRegistry.ForReaderAsync(db, seed.UserId, DateTimeOffset.UtcNow, seed.Storage));
    }

    [Fact]
    public async Task The_unattested_switch_does_not_admit_an_App_Attest_software_key()
    {
        // #2738 decision 2026-12-11, ADR 1158: the unattested switch admits a certificate with NO evidence — an
        // un-attestable token, an unknown root, the post-quantum software certificate. An App Attest verdict IS
        // evidence, so a software key answers only to its own rung, and this switch no longer lends it admission.
        var seed = await SeedAsync(unattestedAllowed: true);
        await using var db = Context(seed.Connection, seed.TenantId);
        await FileSoftwareAttestedAsync(seed, db, Valid("bob"));

        Assert.Empty(await CertificateRegistry.ForReaderAsync(db, seed.UserId, DateTimeOffset.UtcNow, seed.Storage));

        // The switch still does its own job: a certificate with no evidence at all is admitted by it.
        var documentId = await FileAsync(seed, db, Valid("alice"));
        await ProjectAsync(db, seed, documentId);
        Assert.Single(await CertificateRegistry.ForReaderAsync(db, seed.UserId, DateTimeOffset.UtcNow, seed.Storage));
    }
}
