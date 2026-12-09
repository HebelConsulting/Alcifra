using Alcifra.Domain.Documents;
using Alcifra.Presentation;

namespace Alcifra.Infrastructure.Documents;

/// <summary>
/// The export walk's and the search fallback's door onto the shared filter (#2633, #2674): the Domain entities are
/// mapped to <see cref="DocumentFilterSubject"/>/<see cref="DocumentFilterVersionSubject"/> and the ONE evaluator in
/// Alcifra.Presentation decides. The semantics live there, so the offline cache — which holds no Domain entities, only
/// the archive's rows — shares them rather than re-expressing them.
/// </summary>
/// <remarks>
/// The tree is evaluated PER VERSION: a version-level condition (a date, an author) tests that version, while a
/// document-level one (mask, name, label, rank, state, an index field) sees the same answer for every version of its
/// document. This is the walk's own shape — it already decides per candidate version — so no second selection rule
/// appears beside it.
/// </remarks>
public static class DocumentFilterMatcher
{
    /// <summary>What the matcher may read about one DOCUMENT (loaded once; the version travels per candidate).</summary>
    public sealed record Facts(
        Document Document,
        string MaskName,
        string? SensitivityLabelName,
        int? SensitivityRank,
        // The CONFIRMED-version count — the Versions dialog's number, never a guess about the versions this walk let
        // through (a filtered export would otherwise answer differently from the server).
        int VersionCount,
        // The CURRENT version's file size (the listing row's rule) — recorded the same way for the same reason.
        long? VersionFileSize,
        string? WorkflowStateName,
        IReadOnlyDictionary<string, IReadOnlyList<string>> IndexValues);

    public static bool Matches(
        DocumentFilterNode node, Facts facts, DocumentVersion version, Func<Guid?, Guid?, IReadOnlyList<string>> creatorNames) =>
        DocumentFilterEvaluator.Matches(node, SubjectOf(facts, creatorNames), VersionOf(version, creatorNames));

    private static DocumentFilterSubject SubjectOf(Facts facts, Func<Guid?, Guid?, IReadOnlyList<string>> creatorNames) => new(
        facts.Document.Name,
        facts.Document.CreatedAt,
        creatorNames(facts.Document.CreatedByUserId, facts.Document.CreatedByServiceAccountId),
        facts.MaskName,
        facts.Document.SensitivityLabelId,
        facts.SensitivityLabelName,
        facts.SensitivityRank,
        facts.VersionCount,
        facts.VersionFileSize,
        facts.WorkflowStateName,
        facts.IndexValues);

    private static DocumentFilterVersionSubject VersionOf(DocumentVersion version, Func<Guid?, Guid?, IReadOnlyList<string>> creatorNames) => new(
        version.CreatedAt,
        version.DocumentDate,
        version.DocumentTime,
        creatorNames(version.CreatedByUserId, version.CreatedByServiceAccountId));
}
