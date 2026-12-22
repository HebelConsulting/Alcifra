using System.Text.Json;
using System.Text.Json.Serialization;

namespace Alcifra.ApiClient.Offline;

// Granular initial-migration payloads (ADR 1231, slice 3). They mirror the repository-import archive records
// (ADR 0527) one entity operation at a time so the server can apply each through the existing importer domain
// logic, stage each content blob through ADR 1230's resumable upload path, and report a per-entry result.
// Every operation is accepted only from a registered source-exporter-signed batch in a migration-enabled tenant.

public sealed record MigrationLabelPayload(string Name, int Rank, string? Color, bool Watermark);

public sealed record MigrationMaskVersionPayload(
    Guid MaskVersionId,
    string Name,
    int VersionNumber,
    int? ReviewSlaDays,
    int? RetentionYears,
    string? DefaultSensitivityLabel);

public sealed record MigrationFieldPayload(
    Guid FieldDefinitionId,
    string Name,
    int DataType,
    bool IsRequired,
    bool IsList,
    string? FormatPattern,
    int? MaxTextLength,
    string? MinValue,
    string? MaxValue);

public sealed record MigrationMaskPayload(
    Guid MaskId,
    bool WellKnown,
    MigrationMaskVersionPayload Version,
    IReadOnlyList<MigrationFieldPayload> Fields);

public sealed record MigrationUserPayload(Guid Id, string Email, string DisplayName, bool IsActive, int? ClearanceRank);

public sealed record MigrationServiceAccountPayload(Guid Id, string Name, bool IsActive, int? ClearanceRank);

public sealed record MigrationGroupPayload(Guid Id, string Name, int? ClearanceRank);

public sealed record MigrationGroupMembershipPayload(Guid GroupId, Guid UserId);

public sealed record MigrationIndexValuePayload(Guid FieldDefinitionId, string Value, int Ordinal);

public sealed record MigrationDocumentPayload(
    Guid Id,
    Guid? ParentId,
    string Name,
    Guid? MaskVersionId,
    string? SensitivityLabel,
    Guid? CreatedByUserId,
    Guid? CreatedByServiceAccountId,
    DateTimeOffset CreatedAt,
    bool BreaksInheritance,
    Guid? PersonalOfUserId,
    Guid OriginTenantId,
    IReadOnlyList<MigrationIndexValuePayload>? IndexValues = null,
    Guid? MaskId = null);

public sealed record MigrationVersionPayload(
    Guid Id,
    Guid DocumentId,
    int? VersionNumber,
    DateOnly DocumentDate,
    DateTimeOffset FiledAt,
    Guid? CreatedByUserId,
    Guid? CreatedByServiceAccountId,
    string Sha256,
    string? FileExtension,
    string? OcrLanguages,
    string? Comment,
    TimeOnly? DocumentTime = null);

public sealed record MigrationCommentPayload(
    Guid Id,
    Guid DocumentId,
    Guid? ParentMessageId,
    string Body,
    Guid? CreatedByUserId,
    Guid? CreatedByServiceAccountId,
    DateTimeOffset CreatedAt);

public sealed record MigrationAnnotationPayload(
    Guid Id,
    Guid DocumentId,
    Guid DocumentVersionId,
    int PageIndex,
    int Kind,
    double PositionX,
    double PositionY,
    double? Width,
    double? Height,
    string? Points,
    string Text,
    string Color,
    Guid? CreatedByUserId,
    Guid? CreatedByServiceAccountId,
    DateTimeOffset CreatedAt);

public sealed record MigrationReferencePayload(
    Guid Id,
    Guid ParentFolderId,
    Guid TargetDocumentId,
    Guid? CreatedByUserId,
    Guid? CreatedByServiceAccountId,
    DateTimeOffset CreatedAt);

public sealed record MigrationAclPayload(
    Guid DocumentId,
    Guid? UserId,
    Guid? GroupId,
    Guid? ServiceAccountId,
    bool CanSee,
    bool CanReadContent,
    bool CanEditContent,
    bool CanEditIndexData,
    bool CanDelete,
    bool CanCreateSubItems,
    bool CanMove,
    bool CanManagePermissions,
    bool CanAnnotate);

/// <summary>
/// The mapping one applied migration entry produced: the server id(s) a later operation may refer to by its
/// source id. Stored in <c>ResultJson</c> on the batch entry and the idempotency ledger row, so a resumed apply
/// rebuilds the same map without re-running anything.
/// </summary>
public sealed record MigrationResultMap(
    Guid? DocumentId = null,
    Guid? EntityId = null,
    IReadOnlyDictionary<Guid, Guid>? Ids = null);

public static class MigrationOperations
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static bool IsMigration(SyncOperationKind operation) => operation switch
    {
        SyncOperationKind.MigrationLabel or SyncOperationKind.MigrationMask
            or SyncOperationKind.MigrationUser or SyncOperationKind.MigrationServiceAccount
            or SyncOperationKind.MigrationGroup or SyncOperationKind.MigrationGroupMembership
            or SyncOperationKind.MigrationDocument or SyncOperationKind.MigrationVersion
            or SyncOperationKind.MigrationComment or SyncOperationKind.MigrationAnnotation
            or SyncOperationKind.MigrationReference or SyncOperationKind.MigrationAcl => true,
        _ => false,
    };

    public static string SerializeResult(MigrationResultMap result) => JsonSerializer.Serialize(result, Json);

    public static MigrationResultMap? ParseResult(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<MigrationResultMap>(json, Json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Deterministic idempotency key for a source entity: a retried or rebuilt batch sends the same key for the
    /// same operation and source id, so the server's ledger returns the already-applied mapping.
    /// </summary>
    public static Guid IdempotencyKey(SyncOperationKind operation, params Guid[] sourceIds)
    {
        var parts = new List<byte> { (byte)operation };
        foreach (var id in sourceIds)
        {
            parts.AddRange(id.ToByteArray());
        }

        return new Guid(System.Security.Cryptography.SHA256.HashData([.. parts])[..16]);
    }

    /// <summary>Deterministic key for an operation whose source identity is a name rather than a Guid (a label, an ACL row).</summary>
    public static Guid IdempotencyKey(SyncOperationKind operation, string sourceKey)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes($"{(byte)operation}:{sourceKey}");
        return new Guid(System.Security.Cryptography.SHA256.HashData(bytes)[..16]);
    }
}
