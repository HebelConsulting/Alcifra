using Alcifra.Domain.Certificates;
using Alcifra.Domain.Masks;
using Alcifra.Infrastructure.Certificates;
using Microsoft.EntityFrameworkCore;

namespace Alcifra.IntegrationTests;

// The certificate registry keeps reader and offline-signing purposes apart (ADR 1230): the same Certificate document
// shape carries a purpose and a signing certificate's device; only reader rows address envelopes, and one active
// signing certificate per user and device is enforced.
public partial class CertificateRegistryTests
{
    [Fact]
    public async Task A_signing_certificate_is_registered_with_its_device_and_is_not_a_reader()
    {
        var seed = await SeedAsync();
        await using var db = Context(seed.Connection, seed.TenantId);
        var readerPem = Valid("reader");
        var signingPem = Valid("signer");
        var readerId = await FileAsync(seed, db, readerPem);
        var signingId = await FileAsync(seed, db, signingPem);
        var deviceId = Guid.NewGuid();

        await ProjectAsync(db, seed, readerId);
        await SetFieldAsync(db, seed, signingId, WellKnownMaskIds.CertificateFields.Purpose, CertificatePurposes.OfflineSigning);
        await SetFieldAsync(db, seed, signingId, WellKnownMaskIds.CertificateFields.DeviceId, deviceId.ToString());
        await SetFieldAsync(db, seed, signingId, WellKnownMaskIds.CertificateFields.DeviceName, "Work laptop");
        await ProjectAsync(db, seed, signingId);

        var signing = await db.EnrolledCertificates.SingleAsync(c => c.DocumentId == signingId);
        Assert.Equal(CertificatePurpose.OfflineSigning, signing.Purpose);
        Assert.Equal(deviceId, signing.DeviceId);
        Assert.Equal("Work laptop", signing.DeviceName);
        var reader = Assert.Single(await CertificateRegistry.ForReaderAsync(db, seed.UserId, DateTimeOffset.UtcNow));
        Assert.Equal(readerPem.Trim(), reader.CertificatePem.Trim());
    }

    [Fact]
    public async Task One_active_signing_certificate_per_device_is_enforced_and_bad_purpose_fields_are_not_registered()
    {
        var seed = await SeedAsync();
        await using var db = Context(seed.Connection, seed.TenantId);
        var deviceId = Guid.NewGuid();
        var firstId = await FileAsync(seed, db, Valid("signer-one"));
        var secondId = await FileAsync(seed, db, Valid("signer-two"));
        foreach (var id in new[] { firstId, secondId })
        {
            await SetFieldAsync(db, seed, id, WellKnownMaskIds.CertificateFields.Purpose, CertificatePurposes.OfflineSigning);
            await SetFieldAsync(db, seed, id, WellKnownMaskIds.CertificateFields.DeviceId, deviceId.ToString());
            await SetFieldAsync(db, seed, id, WellKnownMaskIds.CertificateFields.DeviceName, "Device");
        }

        await ProjectAsync(db, seed, firstId);
        await ProjectAsync(db, seed, secondId);

        // The second document stays filed but does not become the active signing certificate.
        Assert.Equal(firstId, Assert.Single(await db.EnrolledCertificates.Where(c => c.Purpose == CertificatePurpose.OfflineSigning).ToListAsync()).DocumentId);

        var unknownPurpose = await FileAsync(seed, db, Valid("unknown"));
        await SetFieldAsync(db, seed, unknownPurpose, WellKnownMaskIds.CertificateFields.Purpose, "somethingElse");
        await ProjectAsync(db, seed, unknownPurpose);
        var noDevice = await FileAsync(seed, db, Valid("nodevice"));
        await SetFieldAsync(db, seed, noDevice, WellKnownMaskIds.CertificateFields.Purpose, CertificatePurposes.OfflineSigning);
        await ProjectAsync(db, seed, noDevice);

        Assert.Equal(1, await db.EnrolledCertificates.CountAsync());
    }
}
