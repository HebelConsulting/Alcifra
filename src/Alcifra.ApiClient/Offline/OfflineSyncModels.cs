namespace Alcifra.ApiClient.Offline;

/// <summary>
/// The current server item state returned with a conflicted sync entry (ADR 1230 slice 3). Mutable so it can cross
/// JSON and XML surfaces; serialized from this typed model, never glued together by hand.
/// </summary>
public sealed class OfflineSyncConflict
{
    public string Kind { get; set; } = string.Empty;

    public string? DocumentEtag { get; set; }

    public List<string>? Values { get; set; }

    public Guid? FieldDefinitionId { get; set; }

    public string? Text { get; set; }

    public string? Color { get; set; }

    public string? Name { get; set; }

    public Guid? ParentId { get; set; }

    public Guid? TargetDocumentId { get; set; }

    public Guid? EntityId { get; set; }

    public Guid? AnnotationId { get; set; }

    public int? MarkupKind { get; set; }

    public int? PageIndex { get; set; }

    public double? PositionX { get; set; }

    public double? PositionY { get; set; }

    public double? Width { get; set; }

    public double? Height { get; set; }

    public string? Points { get; set; }

    public AnnotationTextStylePayload? TextStyle { get; set; }

    public string? Body { get; set; }

    public Guid? ParentMessageId { get; set; }

    public string? Tag { get; set; }

    public bool? Present { get; set; }

    public Guid? ReferenceId { get; set; }

    public string? Etag { get; set; }

    /// <summary>The current server-state fingerprint for a structural/ACL conflict (ADR 1242, slice 4).</summary>
    public string? CurrentFingerprint { get; set; }

    public DateTimeOffset? UpdatedAt { get; set; }

    /// <summary>The server's current version for a NewVersion base-version conflict.</summary>
    public Guid? VersionId { get; set; }

    public int? VersionNumber { get; set; }

    public string? Sha256 { get; set; }

    /// <summary>The existing documents duplicating arriving content for a duplicate-content conflict.</summary>
    public List<OfflineSyncDuplicateCandidate>? Duplicates { get; set; }
}

/// <summary>One existing document that duplicates arriving offline content (ADR 1230 slice 4).</summary>
public sealed class OfflineSyncDuplicateCandidate
{
    public Guid Id { get; set; }

    public string Name { get; set; } = string.Empty;

    /// <summary>The candidate document's advertised <c>self</c> address, so a merge follows rels instead of composing a URL (ADR 0543).</summary>
    public string? Href { get; set; }
}
