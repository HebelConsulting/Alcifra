using Alcifra.Infrastructure.Documents;
using Alcifra.Api.Documents;
using Alcifra.Domain.Documents;
using Alcifra.Presentation;

namespace Alcifra.UnitTests;

// The shared filter evaluated against an export's facts (#2633): the matcher is the SERVER's reading of the same
// model the grammar tests pin — per-version conditions test the candidate version, document-level ones agree for
// every version of their document, and the refusals stay refusals (a bad date re-parsed here matches nothing rather
// than everything).
public class DocumentFilterMatcherTests
{
    private static readonly Guid UserId = Guid.NewGuid();

    private static Document Document(
        string name = "Invoice 42",
        Guid? labelId = null,
        DateTimeOffset? createdAt = null) => new()
        {
            Id = Guid.NewGuid(),
            Name = name,
            MaskVersionId = Guid.NewGuid(),
            SensitivityLabelId = labelId,
            CreatedAt = createdAt ?? DateTimeOffset.UtcNow,
        };

    private static DocumentVersion Version(DateOnly? date = null, TimeOnly? time = null, DateTimeOffset? createdAt = null) => new()
    {
        Id = Guid.NewGuid(),
        ObjectKey = "tenants/test/content",
        DocumentDate = date ?? new DateOnly(2024, 6, 1),
        DocumentTime = time,
        CreatedAt = createdAt ?? DateTimeOffset.UtcNow,
        Status = DocumentVersionStatus.Confirmed,
    };

    private static DocumentFilterMatcher.Facts Facts(
        Document? document = null,
        string maskName = "Invoice",
        string? labelName = "Internal",
        int? rank = 2,
        string? state = "Approved",
        Dictionary<string, IReadOnlyList<string>>? index = null,
        int versionCount = 1,
        long? fileSize = null) =>
        new(document ?? Document(labelId: Guid.NewGuid()), maskName, labelName, rank, versionCount, fileSize, state,
            index ?? new Dictionary<string, IReadOnlyList<string>> { ["Customer number"] = ["ACME-1"] });

    private static bool Matches(string text, DocumentFilterMatcher.Facts facts, DocumentVersion? version = null) =>
        DocumentFilterText.TryParse(text, out var tree, out var problem)
            ? DocumentFilterMatcher.Matches(tree, facts, version ?? Version(), (user, service) =>
                user == UserId ? ["Anna Meier", "anna@t.test"] : (IReadOnlyList<string>)[])
            : throw new InvalidOperationException(problem);

    // versionCount (#2674's refinement): the document's CONFIRMED-version count, tested at the boundaries the
    // conversation named — "more than 1 but less than 5" keeps 2..4 and drops 1 and 5.
    [Fact]
    public void Version_count_compares_the_confirmed_versions_at_the_boundaries()
    {
        foreach (var (count, inside) in new[] { (1, false), (2, true), (4, true), (5, false) })
        {
            var facts = Facts(versionCount: count);
            Assert.Equal(inside, Matches("versionCount > 1 and versionCount < 5", facts));
        }

        Assert.True(Matches("versionCount >= 2", Facts(versionCount: 2)));
        Assert.False(Matches("versionCount >= 2", Facts(versionCount: 1)));
    }

    [Fact]
    public void A_non_numeric_version_count_is_a_parse_error()
    {
        Assert.False(DocumentFilterText.TryParse("versionCount > one", out _, out var problem));
        Assert.Contains("versionCount takes a number", problem);
    }

    // versionFileSize (#2706): the CURRENT version's size — the listing row's number — read through the grammar's
    // 1024-based units; a document without a version has no size, and like an absent label only `!=` answers.
    [Fact]
    public void A_file_size_reads_the_grammars_units_at_the_boundaries()
    {
        var facts = Facts(fileSize: 12 * 1024 * 1024);
        Assert.True(Matches("versionFileSize > 10 MB", facts));
        Assert.False(Matches("versionFileSize > 15 MB", facts));
        Assert.True(Matches("versionFileSize <= 12 MB", facts));
        Assert.True(Matches("versionFileSize in (1024, 12 MB)", facts));
        Assert.False(Matches("versionFileSize in (11 MB, 1 GB)", facts));
    }

    [Fact]
    public void A_document_without_a_version_answers_only_not_equal_on_size()
    {
        var facts = Facts(fileSize: null);
        Assert.True(Matches("versionFileSize != 1 MB", facts));
        Assert.False(Matches("versionFileSize > 0 B", facts));
        Assert.False(Matches("versionFileSize = 0 B", facts));
    }

    [Fact]
    public void Document_level_conditions_agree_across_versions()
    {
        var facts = Facts();
        Assert.True(Matches("mask = Invoice", facts, Version()));
        Assert.True(Matches("mask = Invoice", facts, Version(date: new DateOnly(2020, 1, 1))));
        Assert.False(Matches("mask = Contract", facts));
    }

    [Fact]
    public void Version_level_conditions_test_the_candidate_version()
    {
        var facts = Facts();
        Assert.True(Matches("versionDate >= \"2000-01-01\"", facts, Version(createdAt: DateTimeOffset.UtcNow)));
        Assert.False(Matches("documentDate < 2020-01-01", facts, Version(date: new DateOnly(2024, 6, 1))));
    }

    [Fact]
    public void A_date_only_documentDate_bound_covers_the_whole_day()
    {
        var facts = Facts();
        Assert.True(Matches("documentDate <= 2024-06-01", facts, Version(date: new DateOnly(2024, 6, 1), time: new TimeOnly(23, 59))));
        Assert.False(Matches("documentDate < 2024-06-01", facts, Version(date: new DateOnly(2024, 6, 1))));
    }

    [Fact]
    public void The_name_is_a_case_insensitive_glob_and_a_pattern_is_never_a_regex()
    {
        var facts = Facts(Document(name: "Invoice 42 – ACME"));
        Assert.True(Matches("name ~ \"inv*\"", facts));
        Assert.True(Matches("name = \"Invoice 42 – ACME\"", facts));
        Assert.False(Matches("name ~ \".*\"", facts));   // '*' stripped for containment: '.' is literal
        Assert.True(Matches("name ~ \"*ACME*\"", facts));
    }

    [Fact]
    public void Authors_match_by_any_of_the_creators_names()
    {
        var document = Document();
        document.CreatedByUserId = UserId;
        var version = Version();
        version.CreatedByUserId = UserId;
        var facts = Facts(document);
        Assert.True(Matches("createdBy ~ anna", facts, version));
        Assert.True(Matches("versionCreatedBy = \"anna@t.test\"", facts, version));
        Assert.False(Matches("createdBy = \"someone else\"", facts, version));
    }

    [Fact]
    public void The_label_matches_by_name_or_id_and_the_rank_compares()
    {
        var labelId = Guid.NewGuid();
        var facts = Facts(Document(labelId: labelId));
        Assert.True(Matches("sensitivityLabel = internal", facts));
        Assert.True(Matches($"sensitivityLabel = \"{labelId}\"", facts));
        Assert.True(Matches("sensitivityRank >= 2", facts));
        Assert.False(Matches("sensitivityRank > 2", facts));
    }

    [Fact]
    public void The_workflow_state_matches_by_name_and_a_missing_state_is_not_equal()
    {
        Assert.True(Matches("workflowState = Approved", Facts()));
        Assert.True(Matches("workflowState != Approved", Facts(state: null)));
        Assert.False(Matches("workflowState = Approved", Facts(state: null)));
    }

    [Fact]
    public void Index_values_match_by_their_field_name()
    {
        var facts = Facts();
        Assert.True(Matches("index.\"Customer number\" ~ acme", facts));
        Assert.False(Matches("index.\"Customer number\" ~ globex", facts));
        Assert.False(Matches("index.\"Other field\" ~ acme", facts));
    }

    [Fact]
    public void The_tree_composes_and_and_or_with_priority()
    {
        var facts = Facts();
        Assert.True(Matches("mask = Invoice OR (mask = Contract AND name ~ nothing*)", facts));
        Assert.False(Matches("(mask = Invoice OR mask = Contract) AND name ~ nothing*", facts));
        Assert.False(Matches("mask = Contract AND name ~ \"Invoice*\"", facts));
    }
}
