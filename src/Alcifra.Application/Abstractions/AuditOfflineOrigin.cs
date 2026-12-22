namespace Alcifra.Application.Abstractions;

/// <summary>
/// The structured offline write-back provenance recorded on an audited action (ADR 1230 slice 3): the signed batch,
/// the bound device or source exporter and the signing certificate. Null on every ordinary online act. For a
/// source-exporter migration batch (ADR 1231 slice 3) <paramref name="OriginKind"/> is
/// <c>AuditOrigins.SourceExporter</c>, DeviceId is the exporter registration id, and DeviceName carries the exporter
/// name and source system.
/// </summary>
public sealed record AuditOfflineOrigin(
    Guid BatchId, Guid DeviceId, string? DeviceName, string CertificateThumbprint, string? OriginKind = null);
