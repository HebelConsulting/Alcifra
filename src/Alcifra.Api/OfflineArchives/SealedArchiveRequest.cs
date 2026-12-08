namespace Alcifra.Api.OfflineArchives;

/// <summary>Somebody outside the tenant an archive is sealed to, by an uploaded certificate (ADR 0961).</summary>
public sealed record ExternalArchiveRecipient(string Label, string CertificatePem);

/// <summary>
/// What a road copy holds and whom it is for (ADR 0961). The export job (#1696) fills it from the dialog; the archive
/// is always for the exporter too, and always sealed to the tenant's recovery certificate (ADR 0960).
/// </summary>
/// <param name="AnchorId">The chosen folder or document; everything below it the exporter may read travels.</param>
/// <param name="Name">The cover's name; null names it after the anchor.</param>
/// <param name="IncludePreviews">Whether renditions travel too (rendered where missing).</param>
/// <param name="MemberUserIds">Tenant members it is also for, sealed to each one's certificate set (ADR 0842).</param>
/// <param name="ExternalRecipients">People outside the tenant, by uploaded certificate.</param>
/// <param name="ApiRoot">The API root a later write-back goes to (the source's identity, with the tenant).</param>
/// <param name="AdditionalAnchorIds">Further roots saved into the SAME archive (#2633, owner decision 2026-12-06):
/// repositories and/or folders, one file, one seal; an anchor inside another's subtree adds nothing new.</param>
public sealed record SealedArchiveRequest(
    Guid AnchorId,
    string? Name,
    bool IncludePreviews,
    IReadOnlyList<Guid> MemberUserIds,
    IReadOnlyList<ExternalArchiveRecipient> ExternalRecipients,
    string ApiRoot,
    IReadOnlyList<Guid>? AdditionalAnchorIds = null)
{
    /// <summary>The archive's roots, the anchor first, each once.</summary>
    public IReadOnlyList<Guid> RootIds =>
        [AnchorId, .. (AdditionalAnchorIds ?? []).Where(id => id != AnchorId).Distinct()];

    /// <summary>
    /// The shared filter TREE (#2633): refines which documents inside the chosen subtrees travel — the folders always
    /// do. Null carries everything; the cover records its RENDERED description, never the tree.
    /// </summary>
    public Alcifra.Presentation.DocumentFilterNode? Filter { get; init; }
}

/// <summary>What was written: the cover, and the counts the job's audit line names (#1696).</summary>
public sealed record SealedArchiveWritten(Alcifra.SealedArchive.ArchiveCover Cover, int Documents, int Versions, int Previews);
