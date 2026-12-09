using System.Text.Json;
using Alcifra.Infrastructure.Search;
using Alcifra.Presentation;

namespace Alcifra.UnitTests;

// The shared filter mapped to OpenSearch clauses (#2674): and → must, or → should with a minimum, a date-only bound
// covering its whole day, the name as a case-insensitive glob, an index field as a nested query. The shapes are
// asserted on the SERIALIZED JSON, because that is what the engine receives.
public sealed class DocumentFilterOpenSearchTests
{
    private static JsonElement Sent(string text)
    {
        Assert.True(DocumentFilterText.TryParse(text, out var tree, out var problem), problem);
        return JsonSerializer.SerializeToElement(DocumentFilterOpenSearch.Clause(tree!));
    }

    [Fact]
    public void An_and_nests_its_children_in_must_and_an_or_in_should()
    {
        var and = Sent("mask = \"Invoice\" and name ~ \"inv\"");
        Assert.Equal(2, and.GetProperty("bool").GetProperty("must").GetArrayLength());
        Assert.Equal("Invoice", and.GetProperty("bool").GetProperty("must")[0].GetProperty("term").GetProperty("documentType").GetString());

        var or = Sent("mask = \"A\" or mask = \"B\"");
        Assert.Equal(2, or.GetProperty("bool").GetProperty("should").GetArrayLength());
        Assert.Equal(1, or.GetProperty("bool").GetProperty("minimum_should_match").GetInt32());
    }

    // versionCount (#2674's refinement): the numeric clause over the indexed integer — "more than 1, less than 5" is
    // two half-open bounds, exactly as the listing's confirmed-version count answers them.
    [Fact]
    public void Version_count_is_a_numeric_range_over_the_indexed_field()
    {
        var more = Sent("versionCount > 1");
        Assert.Equal(1, more.GetProperty("range").GetProperty("versionCount").GetProperty("gt").GetInt32());

        var fewer = Sent("versionCount < 5");
        Assert.Equal(5, fewer.GetProperty("range").GetProperty("versionCount").GetProperty("lt").GetInt32());

        var both = Sent("versionCount > 1 and versionCount < 5");
        Assert.Equal(2, both.GetProperty("bool").GetProperty("must").GetArrayLength());

        var anyOf = Sent("versionCount in (2, 3)");
        Assert.Equal(2, anyOf.GetProperty("terms").GetProperty("versionCount").GetArrayLength());
    }

    // versionFileSize (#2706): the same numeric clause, its bound read through the shared size parser — the units are
    // 1024-based (the display's), so `10 MB` is 10·1024·1024 bytes on the wire, exactly what the evaluator compares.
    [Fact]
    public void A_file_size_is_a_numeric_range_in_bytes()
    {
        var more = Sent("versionFileSize > 10 MB");
        Assert.Equal(10L * 1024 * 1024, more.GetProperty("range").GetProperty("versionFileSize").GetProperty("gt").GetInt64());

        var fewer = Sent("versionFileSize <= 900 KB");
        Assert.Equal(900L * 1024, fewer.GetProperty("range").GetProperty("versionFileSize").GetProperty("lte").GetInt64());
    }

    [Fact]
    public void A_date_only_bound_covers_the_whole_day()
    {
        var clause = Sent("filingDate = 2026-12-01");
        var range = clause.GetProperty("range").GetProperty("createdAt");
        Assert.Equal("2026-12-01T00:00:00.0000000Z", range.GetProperty("gte").GetString());
        Assert.Equal("2026-12-02T00:00:00.0000000Z", range.GetProperty("lt").GetString());

        var notEqual = Sent("filingDate != 2026-12-01");
        Assert.Equal(1, notEqual.GetProperty("bool").GetProperty("must_not").GetArrayLength());
    }

    [Fact]
    public void The_name_is_a_case_insensitive_glob_never_a_regex()
    {
        var clause = Sent("name ~ \"inv*\"").GetProperty("wildcard").GetProperty("nameKeyword");
        Assert.Equal("*inv**", clause.GetProperty("value").GetString());
        Assert.True(clause.GetProperty("case_insensitive").GetBoolean());
    }

    [Fact]
    public void An_index_field_is_one_nested_query_naming_its_field()
    {
        var nested = Sent("index.number = \"42\" and mask = \"Invoice\"").GetProperty("bool").GetProperty("must")[0].GetProperty("nested");
        Assert.Equal("fields", nested.GetProperty("path").GetString());
        var must = nested.GetProperty("query").GetProperty("bool").GetProperty("must");
        Assert.Equal("number", must[0].GetProperty("term").GetProperty("fields.name").GetString());
    }

    [Fact]
    public void A_rank_comparison_is_a_numeric_range()
    {
        var range = Sent("sensitivityRank >= 3").GetProperty("range").GetProperty("sensitivityRank");
        Assert.Equal(3, range.GetProperty("gte").GetInt32());
    }
}
