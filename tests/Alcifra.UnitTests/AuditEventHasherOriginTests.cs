using System.Security.Cryptography;
using System.Text;
using Alcifra.Domain.Audit;
using Alcifra.Infrastructure.Audit;

namespace Alcifra.UnitTests;

// Audit hash chain compatibility with structured offline write-back provenance (ADR 1230 slice 3): an event without
// an origin must hash exactly as it did before the columns existed, while an offline event's hash covers its
// provenance fields too.
public class AuditEventHasherOriginTests
{
    [Fact]
    public void Events_without_an_origin_keep_the_original_canonical_hash()
    {
        var timestamp = new DateTimeOffset(2026, 12, 21, 10, 0, 0, TimeSpan.Zero);
        var auditEvent = new AuditEvent
        {
            Id = Guid.Parse("11111111-1111-1111-1111-111111111111"),
            TenantId = Guid.Parse("22222222-2222-2222-2222-222222222222"),
            Timestamp = timestamp,
            ActorType = AuditActorType.User,
            ActorId = Guid.Parse("33333333-3333-3333-3333-333333333333"),
            ActorName = "Alice",
            Action = "Document.TagsUpdated",
            TargetType = "Document",
            TargetId = Guid.Parse("44444444-4444-4444-4444-444444444444"),
            TargetName = "Doc",
            Details = "Tags: one",
            Hash = string.Empty,
        };
        var canonical = string.Join('\u001f',
            auditEvent.Id.ToString("N"), auditEvent.TenantId.ToString("N"),
            auditEvent.Timestamp.UtcDateTime.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
            ((int)auditEvent.ActorType).ToString(System.Globalization.CultureInfo.InvariantCulture),
            auditEvent.ActorId.ToString("N"), auditEvent.ActorName, auditEvent.Action,
            auditEvent.TargetType ?? "", auditEvent.TargetId?.ToString("N") ?? "", auditEvent.TargetName ?? "",
            auditEvent.Details ?? string.Empty);
        var expected = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
            AuditEventHasher.Genesis + "\u001e" + canonical)));

        Assert.Equal(expected, AuditEventHasher.ComputeHash(AuditEventHasher.Genesis, auditEvent));
    }

    [Fact]
    public void An_offline_origin_is_part_of_the_hash()
    {
        var baseEvent = new AuditEvent
        {
            Id = Guid.NewGuid(),
            TenantId = Guid.NewGuid(),
            Timestamp = new DateTimeOffset(2026, 12, 21, 10, 0, 0, TimeSpan.Zero),
            ActorType = AuditActorType.User,
            ActorId = Guid.NewGuid(),
            ActorName = "Alice",
            Action = "Document.TagsUpdated",
            TargetType = "Document",
            TargetId = Guid.NewGuid(),
            TargetName = "Doc",
            Details = "Tags: one",
            Hash = string.Empty,
        };
        var offline = new AuditEvent
        {
            Id = baseEvent.Id,
            TenantId = baseEvent.TenantId,
            Timestamp = baseEvent.Timestamp,
            ActorType = baseEvent.ActorType,
            ActorId = baseEvent.ActorId,
            ActorName = baseEvent.ActorName,
            Action = baseEvent.Action,
            TargetType = baseEvent.TargetType,
            TargetId = baseEvent.TargetId,
            TargetName = baseEvent.TargetName,
            Details = baseEvent.Details,
            Origin = AuditOrigins.OfflineSync,
            SyncBatchId = Guid.NewGuid(),
            SyncDeviceId = Guid.NewGuid(),
            SyncDeviceName = "Laptop",
            SyncCertificateThumbprint = new string('A', 64),
            Hash = string.Empty,
        };

        var plainHash = AuditEventHasher.ComputeHash(AuditEventHasher.Genesis, baseEvent);
        var offlineHash = AuditEventHasher.ComputeHash(AuditEventHasher.Genesis, offline);
        Assert.NotEqual(plainHash, offlineHash);
        Assert.Equal(offlineHash, AuditEventHasher.ComputeHash(AuditEventHasher.Genesis, offline));
        offline.SyncDeviceName = "Other device";
        Assert.NotEqual(offlineHash, AuditEventHasher.ComputeHash(AuditEventHasher.Genesis, offline));
    }
}
