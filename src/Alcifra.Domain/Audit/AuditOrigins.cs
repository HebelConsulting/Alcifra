namespace Alcifra.Domain.Audit;

/// <summary>Why an audited act happened, when it was not an ordinary online request (ADR 1230).</summary>
public static class AuditOrigins
{
    /// <summary>The act was applied from a signed offline write-back batch; the Sync* fields name its provenance.</summary>
    public const string OfflineSync = "offlineSync";

    /// <summary>The act was applied from a source-exporter migration batch (ADR 1231, slice 3); the Sync* fields name the exporter and batch.</summary>
    public const string SourceExporter = "sourceExporter";
}
