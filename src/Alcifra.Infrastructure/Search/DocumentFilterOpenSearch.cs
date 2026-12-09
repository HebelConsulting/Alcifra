using System.Globalization;
using Alcifra.Presentation;

namespace Alcifra.Infrastructure.Search;

/// <summary>
/// Maps the shared document filter (#2674) to OpenSearch `bool` queries: an AND nests its children in <c>must</c>, an OR
/// in <c>should</c> with <c>minimum_should_match: 1</c>, a test becomes its field's clause. Semantics mirror the export
/// matcher exactly (a date-only bound covers the whole day; text is case-insensitive; the name is a glob, never a
/// regex), because the two doors must not disagree about what a filter means.
/// </summary>
/// <remarks>
/// <b><c>workflowState</c> is refused at the DOOR, not here</b>: the search index does not carry it yet (#2674), so
/// the controller raises the named 400 before any engine is reached — the same answer whichever engine would serve.
/// A tree reaching this mapper never contains one.
/// </remarks>
public static class DocumentFilterOpenSearch
{
    /// <summary>The whole tree as one clause, for the search body's base filters.</summary>
    public static object Clause(DocumentFilterNode node) => node switch
    {
        DocumentFilterAll all => new { @bool = new { must = all.Children.Select(Clause).ToArray() } },
        DocumentFilterAny any => new { @bool = new { should = any.Children.Select(Clause).ToArray(), minimum_should_match = 1 } },
        DocumentFilterTest test => Test(test.Condition),
        _ => throw new ArgumentOutOfRangeException(nameof(node), "The shared filter tree holds node kinds this mapper does not know."),
    };

    private static object Test(DocumentFilterCondition condition) => condition.Field switch
    {
        DocumentFilterField.FilingDate => DateRange("createdAt", condition, dayField: true),
        DocumentFilterField.VersionDate => DateRange("versionCreatedAt", condition, dayField: true),
        DocumentFilterField.DocumentDate => condition.Values[0].Contains(':')
            ? DateRange("documentInstant", condition, dayField: false)
            : DateRange("documentDate", condition, dayField: true),
        DocumentFilterField.CreatedBy => TextClause("createdBy", condition),
        DocumentFilterField.VersionCreatedBy => TextClause("versionCreatedBy", condition),
        DocumentFilterField.Mask => TextClause("documentType", condition),
        DocumentFilterField.Name => GlobClause(condition),
        DocumentFilterField.SensitivityLabel => TextClause("sensitivityLabel", condition),
        DocumentFilterField.SensitivityRank => NumericClause("sensitivityRank", condition),
        DocumentFilterField.VersionCount => NumericClause("versionCount", condition),
        DocumentFilterField.VersionFileSize => NumericClause("versionFileSize", condition),
        DocumentFilterField.IndexField => IndexFieldClause(condition),
        _ => throw new InvalidOperationException(
            $"The filter field {condition.Field} has no search mapping; the door must refuse it before an engine runs."),
    };

    // A date bound covers its whole day when no time is given — the matcher's rule, expressed as a half-open range.
    private static object DateRange(string field, DocumentFilterCondition condition, bool dayField)
    {
        var value = condition.Values[0];
        var hasTime = value.Contains(':');
        if (!DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var bound))
        {
            return Never();
        }

        // A day-only bound: [day, next day). A bound with a time compares the instant exactly.
        var lower = bound;
        var upper = hasTime ? bound : bound.AddDays(1);
        Dictionary<string, object> Range(Func<string, object?> from, Func<string, object?> to)
        {
            var range = new Dictionary<string, object>();
            if (from(value) is { } gte)
            {
                range["gte"] = gte;
            }

            if (to(value) is { } lt)
            {
                range["lt"] = lt;
            }

            return range;
        }

        return condition.Operator switch
        {
            DocumentFilterOperator.Equal => new { range = new Dictionary<string, object> { [field] = Range(_ => Format(lower), _ => hasTime ? null : Format(upper)) } },
            DocumentFilterOperator.NotEqual => new { @bool = new { must_not = new[] { (object)new { range = new Dictionary<string, object> { [field] = Range(_ => Format(lower), _ => hasTime ? null : Format(upper)) } } } } },
            DocumentFilterOperator.GreaterThan => new { range = new Dictionary<string, object> { [field] = Range(_ => Format(hasTime ? upper : lower), _ => hasTime ? null : Format(upper)) } },
            DocumentFilterOperator.GreaterOrEqual => new { range = new Dictionary<string, object> { [field] = Range(_ => Format(lower), _ => hasTime ? null : Format(upper)) } },
            DocumentFilterOperator.LessThan => new { range = new Dictionary<string, object> { [field] = Range(_ => Format(lower), _ => hasTime ? null : Format(lower)) } },
            DocumentFilterOperator.LessOrEqual => new { range = new Dictionary<string, object> { [field] = Range(_ => Format(lower), _ => Format(upper)) } },
            _ => Never(),
        };
    }

    private static string Format(DateTimeOffset value) => value.UtcDateTime.ToString("o", CultureInfo.InvariantCulture);

    // Keyword fields: eq → term, in → terms, != → must_not term, ~ → a case-insensitive wildcard (substring, as the
    // matcher's Contains; never a regex).
    private static object TextClause(string field, DocumentFilterCondition condition) => condition.Operator switch
    {
        DocumentFilterOperator.Equal => new Dictionary<string, object> { ["term"] = new Dictionary<string, object> { [field] = condition.Values[0] } },
        DocumentFilterOperator.In => new Dictionary<string, object> { ["terms"] = new Dictionary<string, object> { [field] = condition.Values.ToArray() } },
        DocumentFilterOperator.NotEqual => new { @bool = new { must_not = new[] { (object)new Dictionary<string, object> { ["term"] = new Dictionary<string, object> { [field] = condition.Values[0] } } } } },
        DocumentFilterOperator.Contains => new
        {
            wildcard = new Dictionary<string, object>
            {
                [field] = new { value = $"*{Escape(condition.Values[0])}*", case_insensitive = true },
            },
        },
        _ => Never(),
    };

    // The document name: a case-insensitive GLOB (`*`, `?`), as the matcher reads it — so the wildcard metacharacters
    // survive and the regex ones (which the grammar refuses anyway) cannot be smuggled in.
    private static object GlobClause(DocumentFilterCondition condition) => condition.Operator switch
    {
        DocumentFilterOperator.Equal => new
        {
            wildcard = new Dictionary<string, object>
            {
                ["nameKeyword"] = new { value = Escape(condition.Values[0]), case_insensitive = true },
            },
        },
        DocumentFilterOperator.NotEqual => new
        {
            @bool = new
            {
                must_not = new object[]
                {
                    new { wildcard = new Dictionary<string, object> { ["nameKeyword"] = new { value = Escape(condition.Values[0]), case_insensitive = true } } },
                },
            },
        },
        DocumentFilterOperator.Contains => new
        {
            wildcard = new Dictionary<string, object>
            {
                ["nameKeyword"] = new { value = $"*{Escape(condition.Values[0])}*", case_insensitive = true },
            },
        },
        _ => Never(),
    };

    // sensitivityRank, versionCount and versionFileSize share one numeric clause (#2674, ADR 0877): the same
    // term/range shape over a numeric field, the field name the only difference. A size's bound reads the grammar's
    // unit form (`10 MB`) through the same parser the evaluator uses, so the two engines cannot disagree.
    private static object NumericClause(string field, DocumentFilterCondition condition)
    {
        static long? Bound(string value) =>
            long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) ? number
            : DocumentSize.TryParse(value, out var size) ? size
            : null;

        if (condition.Operator == DocumentFilterOperator.In)
        {
            return new Dictionary<string, object>
            {
                ["terms"] = new Dictionary<string, object> { [field] = condition.Values.Select(Bound).OfType<long>().ToArray() },
            };
        }

        if (Bound(condition.Values[0]) is not { } rank)
        {
            return Never();
        }

        object Term() => new Dictionary<string, object> { ["term"] = new Dictionary<string, object> { [field] = rank } };
        object Range(string op) => new
        {
            range = new Dictionary<string, object>
            {
                [field] = op switch
                {
                    ">" => (object)new { gt = rank },
                    ">=" => new { gte = rank },
                    "<" => new { lt = rank },
                    "<=" => new { lte = rank },
                    _ => new { gte = rank, lte = rank },
                }
            }
        };

        return condition.Operator switch
        {
            DocumentFilterOperator.Equal => Term(),
            DocumentFilterOperator.NotEqual => new { @bool = new { must_not = new[] { Term() } } },
            DocumentFilterOperator.GreaterThan => Range(">"),
            DocumentFilterOperator.GreaterOrEqual => Range(">="),
            DocumentFilterOperator.LessThan => Range("<"),
            DocumentFilterOperator.LessOrEqual => Range("<="),
            _ => Never(),
        };
    }

    private static string Operator(DocumentFilterOperator op) => op switch
    {
        DocumentFilterOperator.GreaterThan => ">",
        DocumentFilterOperator.GreaterOrEqual => ">=",
        DocumentFilterOperator.LessThan => "<",
        DocumentFilterOperator.LessOrEqual => "<=",
        _ => "=",
    };

    // An EAV index field: one nested `fields` entry whose NAME matches and whose text/number/date/bool value passes.
    private static object IndexFieldClause(DocumentFilterCondition condition)
    {
        var name = condition.FieldName ?? string.Empty;
        object Value(string op, string value) => op switch
        {
            "~" => new { wildcard = new Dictionary<string, object> { ["fields.text"] = new { value = $"*{Escape(value)}*", case_insensitive = true } } },
            "!=" => new { @bool = new { must_not = new[] { (object)new Dictionary<string, object> { ["term"] = new Dictionary<string, object> { ["fields.text"] = value } } } } },
            "in" => new Dictionary<string, object> { ["terms"] = new Dictionary<string, object> { ["fields.text"] = condition.Values.ToArray() } },
            _ => new Dictionary<string, object> { ["term"] = new Dictionary<string, object> { ["fields.text"] = value } },
        };

        return new
        {
            nested = new
            {
                path = "fields",
                query = new
                {
                    @bool = new
                    {
                        must = new[] { new Dictionary<string, object> { ["term"] = new Dictionary<string, object> { ["fields.name"] = name } } },
                        should = new[] { Value(Operator(condition.Operator), condition.Values[0]) },
                        minimum_should_match = 1,
                    },
                },
            },
        };
    }

    // A comparison that cannot match anything it was asked about is a query with an impossible range, never a filter
    // silently dropped.
    private static object Never() => new { @bool = new { must_not = new[] { (object)new { match_all = new { } } } } };

    // The wildcard metacharacters stay (`*`, `?` are the glob); backslash-escape what ES would otherwise read.
    private static string Escape(string value) =>
        value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal);
}
