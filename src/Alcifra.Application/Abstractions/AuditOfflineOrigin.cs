namespace Alcifra.Application.Abstractions;

/// <summary>
/// The structured offline write-back provenance recorded on an audited action (ADR 1230 slice 3): the signed batch,
/// the bound device and the signing certificate. Null on every ordinary online act.
/// </summary>
public sealed record AuditOfflineOrigin(Guid BatchId, Guid DeviceId, string? DeviceName, string CertificateThumbprint);
