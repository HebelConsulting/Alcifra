using Microsoft.EntityFrameworkCore;
using Alcifra.Infrastructure.Certificates;
using Alcifra.TestSupport;

namespace Alcifra.IntegrationTests;

// Stage 3 of the post-quantum reader retirement (#2738, ADR 1253): a tenant that switches
// CertificateSoftwareCompositeOnly stops addressing SOFTWARE reader certificates that carry no ML-KEM half, while
// hardware-token readers, unattested certificates (the hardware-token class) and composite software certificates keep
// addressing their holders. Read at every reader answer, like the other certificate switches.
public partial class CertificateRegistryTests
{
    [Fact]
    public async Task The_composite_only_switch_drops_a_classical_software_key_and_keeps_hardware_and_composite_software_keys()
    {
        var seed = await SeedAsync(unattestedAllowed: false);
        await using var db = Context(seed.Connection, seed.TenantId);
        await SetSoftwareAllowedAsync(seed, db, allowed: true);
        using var hierarchy = TestAttestationHierarchy.Direct();
        await TrustAsync(db, hierarchy);

        var classicalSoftware = Valid("classical-software");
        var compositeSoftware = TestCompositeCertificate.Pem("composite-software");
        await FileSoftwareAttestedAsync(seed, db, classicalSoftware);
        await FileSoftwareAttestedAsync(seed, db, compositeSoftware);
        await FileAttestedAsync(seed, db, hierarchy.NewKey("hardware"));

        // Off (the default): every addressed key is answered.
        Assert.Equal(3, (await CertificateRegistry.ForReaderAsync(db, seed.UserId, DateTimeOffset.UtcNow, seed.Storage)).Count);

        var tenant = await db.Tenants.SingleAsync();
        tenant.CertificateSoftwareCompositeOnly = true;
        await db.SaveChangesAsync();

        var addressed = await CertificateRegistry.ForReaderAsync(db, seed.UserId, DateTimeOffset.UtcNow, seed.Storage);
        Assert.Equal(2, addressed.Count);
        Assert.DoesNotContain(addressed, c => c.CertificatePem.Trim() == classicalSoftware.Trim());
        Assert.Contains(addressed, c => c.CertificatePem.Trim() == compositeSoftware.Trim());
    }

    [Fact]
    public async Task The_composite_only_switch_leaves_an_unattested_certificate_addressable()
    {
        // The unattested rung is the hardware-token class (ADR 1158) and the switch binds SOFTWARE (App Attest) keys
        // only; hardware-token readers stay addressable indefinitely (owner decision 2026-12-11, ADR 1253).
        var seed = await SeedAsync(unattestedAllowed: true);
        await using var db = Context(seed.Connection, seed.TenantId);
        var tenant = await db.Tenants.SingleAsync();
        tenant.CertificateSoftwareCompositeOnly = true;
        await db.SaveChangesAsync();

        var documentId = await FileAsync(seed, db, Valid("hardware-token"));
        await ProjectAsync(db, seed, documentId);

        Assert.Single(await CertificateRegistry.ForReaderAsync(db, seed.UserId, DateTimeOffset.UtcNow, seed.Storage));
        Assert.False(EnvelopeKeys.CarriesMlKem(Valid("classical")));
    }
}
