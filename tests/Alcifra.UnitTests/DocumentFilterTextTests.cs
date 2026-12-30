using Alcifra.Presentation;

namespace Alcifra.UnitTests;

// The ONE document-filter grammar (#2633, #2674): the archive's selection, the CLI argument, a saved filter's field
// and the wire parameter all parse with this parser and render with this formatter. These pins hold the properties a
// second parser would quietly break — round-tripping, AND binding tighter than OR, grouping as priority, quoting, and
// the refusals (unknown field, wrong operator for a kind, bad date/rank, depth).
public class DocumentFilterTextTests
{
    private static DocumentFilterNode Parse(string text)
    {
        Assert.True(DocumentFilterText.TryParse(text, out var filter, out var problem), problem);
        return filter;
    }

    [Fact]
    public void A_single_condition_round_trips()
    {
        var filter = Parse("createdBy = anna");
        var condition = Assert.IsType<DocumentFilterTest>(filter).Condition;
        Assert.Equal(DocumentFilterField.CreatedBy, condition.Field);
        Assert.Equal(DocumentFilterOperator.Equal, condition.Operator);
        Assert.Equal(["anna"], condition.Values);
        Assert.Null(condition.FieldName);
        Assert.Equal("createdBy = anna", DocumentFilterText.Format(filter));
    }

    [Fact]
    public void And_binds_tighter_than_or_and_grouping_is_priority()
    {
        // a OR b AND c  ==  a OR (b AND c)
        var filter = Parse("mask = Invoice OR createdBy = anna AND name ~ \"inv*\"");
        var any = Assert.IsType<DocumentFilterAny>(filter);
        Assert.Equal(2, any.Children.Count);
        var all = Assert.IsType<DocumentFilterAll>(any.Children[1]);
        Assert.Equal(2, all.Children.Count);

        // Parentheses override: (a OR b) AND c
        var grouped = Parse("(mask = Invoice OR createdBy = anna) AND name ~ \"inv*\"");
        var groupedAll = Assert.IsType<DocumentFilterAll>(grouped);
        Assert.IsType<DocumentFilterAny>(groupedAll.Children[0]);
    }

    [Fact]
    public void Rendering_reproduces_the_parse_and_the_round_trip_is_stable()
    {
        foreach (var text in new[]
        {
            "filingDate >= 2024-01-01 AND documentDate < \"2024-12-31 23:59\"",
            "name ~ \"inv*\" OR (mask = Invoice AND sensitivityRank >= 2)",
            "workflowState in (Approved, \"Pending signature\")",
            "index.\"Customer number\" ~ ACME",
        })
        {
            var formatted = DocumentFilterText.Format(Parse(text));
            Assert.Equal(formatted, DocumentFilterText.Format(Parse(formatted)));
        }
    }

    [Fact]
    public void A_value_with_spaces_or_keywords_is_quoted_and_escaped()
    {
        var condition = new DocumentFilterCondition(DocumentFilterField.Name, DocumentFilterOperator.Equal, ["a \"quoted\" AND value"]);
        var text = DocumentFilterText.Format(new DocumentFilterTest(condition));
        Assert.Contains("\\\"", text);
        var parsed = Parse(text);
        Assert.Equal(["a \"quoted\" AND value"], Assert.IsType<DocumentFilterTest>(parsed).Condition.Values);
    }

    [Fact]
    public void The_conditions_come_back_in_source_order()
    {
        Assert.True(DocumentFilterText.TryParse(
            "mask = Invoice AND createdBy = anna OR workflowState = Approved", out _, out _, out var conditions));
        Assert.Equal(
            [DocumentFilterField.Mask, DocumentFilterField.CreatedBy, DocumentFilterField.WorkflowState],
            conditions.Select(c => c.Field));
    }

    [Theory]
    [InlineData("frobnicator = x", "Unknown filter field")]
    [InlineData("index = x", "index needs a field name")]
    [InlineData("mask.name = x", "takes no field name")]
    [InlineData("createdBy > anna", "applies to dates and numeric fields")]
    [InlineData("filingDate ~ 2024", "'~' applies to text fields")]
    [InlineData("workflowState ~ Approved", "'~' applies to text fields")]
    [InlineData("filingDate >= \"last week\"", "takes a date")]
    [InlineData("sensitivityRank = high", "takes a number")]
    [InlineData("mask = a b", "Unexpected 'b'")]
    [InlineData("(mask = Invoice", "Expected ')'")]
    [InlineData("mask = \"unterminated", "Unterminated quoted value")]
    public void A_bad_filter_is_refused_with_its_reason(string text, string reason)
    {
        Assert.False(DocumentFilterText.TryParse(text, out _, out var problem), $"'{text}' should be refused");
        Assert.Contains(reason, problem);
    }

    [Fact]
    public void Nesting_deeper_than_the_cap_is_refused()
    {
        var text = string.Concat(Enumerable.Repeat("(", DocumentFilterText.MaxDepth)) + "mask = Invoice"
            + new string(')', DocumentFilterText.MaxDepth);
        Assert.False(DocumentFilterText.TryParse(text, out _, out var problem));
        Assert.Contains("nests deeper", problem);
    }

    [Fact]
    public void In_lists_parse_each_value_and_round_trip()
    {
        var filter = Parse("workflowState in (Approved, Rejected)");
        var condition = Assert.IsType<DocumentFilterTest>(filter).Condition;
        Assert.Equal(DocumentFilterOperator.In, condition.Operator);
        Assert.Equal(["Approved", "Rejected"], condition.Values);
        Assert.Equal("workflowState in (Approved, Rejected)", DocumentFilterText.Format(filter));
    }

    // versionFileSize (#2706): a size value is a number and an optional unit, glued back together as its own token and
    // kept AS TYPED — the evaluator and the search clause parse it through the one DocumentSize parser, so a saved or
    // round-tripped filter keeps the readable form.
    [Fact]
    public void A_file_size_keeps_its_unit_and_round_trips()
    {
        var condition = Assert.IsType<DocumentFilterTest>(Parse("versionFileSize > 10 MB")).Condition;
        Assert.Equal(DocumentFilterField.VersionFileSize, condition.Field);
        Assert.Equal(DocumentFilterOperator.GreaterThan, condition.Operator);
        Assert.Equal(["10 MB"], condition.Values);
        Assert.Equal("versionFileSize > \"10 MB\"", DocumentFilterText.Format(new DocumentFilterTest(condition)));

        var listed = Assert.IsType<DocumentFilterTest>(Parse("versionFileSize in (900 KB, 1.5 GB, 2048)")).Condition;
        Assert.Equal(["900 KB", "1.5 GB", "2048"], listed.Values);
    }

    [Theory]
    [InlineData("versionFileSize = huge", "takes a size (B, KB, MB, GB or TB)")]
    [InlineData("versionFileSize > 10 parsecs", "takes a size (B, KB, MB, GB or TB)")]
    [InlineData("versionFileSize ~ 1 MB", "'~' applies to text fields")]
    public void A_bad_file_size_is_refused_with_its_reason(string text, string reason)
    {
        Assert.False(DocumentFilterText.TryParse(text, out _, out var problem), $"'{text}' should be refused");
        Assert.Contains(reason, problem);
    }
}
