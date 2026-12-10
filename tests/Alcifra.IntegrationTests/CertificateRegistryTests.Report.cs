using Microsoft.EntityFrameworkCore;
using Alcifra.Api.Certificates;
using Alcifra.Infrastructure.Certificates.Attestation;
using Alcifra.Infrastructure.Persistence;
using Alcifra.TestSupport;

namespace Alcifra.IntegrationTests;

// The certificate's attestation report (#2620): the same evidence, re-verified NOW by the same trust engine the reader
// answers use, said in one sentence a person can act on.
public partial class CertificateRegistryTests
{
    private static CertificateAttestationReport Reporter(Seed seed, AlcifraDbContext db) =>
        new(db, new CurrentTenantAccessor { TenantId = seed.TenantId }, seed.Storage);

    [Fact]
    public async Task An_attested_certificates_report_names_its_root_and_calls_it_a_reader_key()
    {
        var seed = await SeedAsync(unattestedAllowed: false);
        await using var db = Context(seed.Connection, seed.TenantId);
        using var hierarchy = TestAttestationHierarchy.WithIntermediates();
        var root = await TrustAsync(db, hierarchy);
        var documentId = await FileAttestedAsync(seed, db, hierarchy.NewKey("alice"));

        var report = (await Reporter(seed, db).DescribeAsync(documentId, default))!;

        Assert.True(report.Declared);
        Assert.True(report.Attested);
        Assert.Equal("piv", report.Format);
        Assert.Equal("Verified", report.Outcome);
        Assert.Equal(root.Thumbprint, report.RootThumbprint);
        Assert.Equal("Test root", report.RootName);
        Assert.Equal("attested", report.RootState);
        Assert.StartsWith("A reader key", report.Verdict, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_certificate_without_evidence_says_exactly_that()
    {
        var seed = await SeedAsync(unattestedAllowed: false);
        await using var db = Context(seed.Connection, seed.TenantId);
        var documentId = await FileAsync(seed, db, Valid("alice"));
        await ProjectAsync(db, seed, documentId);

        var report = (await Reporter(seed, db).DescribeAsync(documentId, default))!;

        Assert.False(report.Declared);
        Assert.False(report.Attested);
        Assert.Equal("noEvidence", report.Outcome);
        Assert.Equal("Not a reader key: the key sent no attestation.", report.Verdict);
    }

    [Fact]
    public async Task A_root_switched_off_since_enrolment_is_said_in_the_verdict_now()
    {
        var seed = await SeedAsync(unattestedAllowed: false);
        await using var db = Context(seed.Connection, seed.TenantId);
        using var hierarchy = TestAttestationHierarchy.Direct();
        var root = await TrustAsync(db, hierarchy);
        var documentId = await FileAttestedAsync(seed, db, hierarchy.NewKey("alice"));

        root.Enabled = false;
        await db.SaveChangesAsync();

        var report = (await Reporter(seed, db).DescribeAsync(documentId, default))!;

        Assert.True(report.Declared);
        Assert.False(report.Attested);   // attested once, switched off now — the report says NOW
        Assert.Equal("rootNotTrusted", report.RootState);
        Assert.StartsWith("Not a reader key", report.Verdict, StringComparison.Ordinal);
    }

    // #2739: a software key has no root to name — what decides it NOW is the tenant's software allowance, read live.
    // The report must say that, not "malformed": its format is one the reader answer understands even though no
    // hardware verifier walks it.
    [Fact]
    public async Task A_software_attested_key_is_reported_as_a_reader_key_while_the_tenant_allows_it()
    {
        var seed = await SeedAsync(unattestedAllowed: false);
        await using var db = Context(seed.Connection, seed.TenantId);
        await SetSoftwareAllowedAsync(seed, db, allowed: true);
        var documentId = await FileSoftwareAttestedAsync(seed, db, Valid("alice"));

        var report = (await Reporter(seed, db).DescribeAsync(documentId, default))!;

        Assert.True(report.Declared);
        Assert.True(report.Attested);
        Assert.Equal(AppAttestVerifier.Format, report.Format);
        Assert.Equal("Verified", report.Outcome);
        Assert.Null(report.RootThumbprint);
        Assert.StartsWith("A reader key", report.Verdict, StringComparison.Ordinal);
    }
}
