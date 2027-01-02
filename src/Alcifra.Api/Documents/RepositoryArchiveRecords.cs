namespace Alcifra.Api.Documents;

/// <summary>The repository-import archive records (ADR 0527), shared by <see cref="RepositoryImporter"/> and the
/// granular source-exporter migration operations (ADR 1231, slice 3) so one domain implementation serves both.</summary>
// `Roots` (#3155) lists every anchor of a multi-root archive, primary first; older archives carry only `Root`.
internal sealed record ArchiveManifest(int FormatVersion, ManifestSource Source, ManifestRoot Root, IReadOnlyList<ManifestRoot>? Roots = null);
internal sealed record ManifestSource(Guid TenantId, string TenantName);
internal sealed record ManifestRoot(Guid DocumentId, string Name);
internal sealed record ArchiveAcl(Guid DocumentId, Guid? UserId, Guid? GroupId, Guid? ServiceAccountId, bool CanSee, bool CanReadContent, bool CanEditContent, bool CanEditIndexData, bool CanDelete, bool CanCreateSubItems, bool CanMove, bool CanManagePermissions, bool CanAnnotate);
internal sealed record ArchiveDocument(Guid Id, Guid? ParentId, string Name, Guid? MaskVersionId, string? SensitivityLabel, Guid? CreatedByUserId, Guid? CreatedByServiceAccountId, DateTimeOffset CreatedAt, bool BreaksInheritance, Guid? PersonalOfUserId = null, Guid? MaskId = null);
internal sealed record ArchiveVersion(Guid Id, Guid DocumentId, int? VersionNumber, string DocumentDate, DateTimeOffset FiledAt, Guid? CreatedByUserId, Guid? CreatedByServiceAccountId, string? Sha256, string? FileExtension, string? OcrLanguages, string? Comment, string? BlobRef, string? DocumentTime = null);
internal sealed record ArchiveChatMessage(Guid Id, Guid DocumentId, Guid? ParentMessageId, string Body, Guid? CreatedByUserId, Guid? CreatedByServiceAccountId, DateTimeOffset CreatedAt);
internal sealed record ArchiveAnnotation(Guid Id, Guid DocumentId, Guid DocumentVersionId, int PageIndex, int Kind, double PositionX, double PositionY, double? Width, double? Height, string? Points, string Text, string Color, Guid? CreatedByUserId, Guid? CreatedByServiceAccountId, DateTimeOffset CreatedAt);
internal sealed record ArchiveReference(Guid Id, Guid ParentFolderId, Guid TargetDocumentId, Guid? CreatedByUserId, Guid? CreatedByServiceAccountId, DateTimeOffset CreatedAt);
// `Ordinal` is additive like `IsList` above: an archive written before #703 carries none, which
// deserializes to 0 for every value — exactly the "unordered" state those rows were already in.
internal sealed record ArchiveIndexValue(Guid DocumentId, Guid FieldDefinitionId, string Value, int Ordinal);
