using System.Globalization;
using System.IO.Enumeration;
using Alcifra.Domain.Documents;
using Alcifra.Domain.Masks;
using Alcifra.Presentation;

namespace Alcifra.Infrastructure.Documents;

/// <summary>
/// Evaluates the shared document filter (#2633) inside the export walk — one function over the facts an export already
/// holds. The filter REFINES what inside the ticked subtrees travels; the folder skeleton is kept by the caller's own
/// ancestor walk, never by this matcher.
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
        string? WorkflowStateName,
        IReadOnlyDictionary<string, IReadOnlyList<string>> IndexValues);

    public static bool Matches(
        DocumentFilterNode node, Facts facts, DocumentVersion version, Func<Guid?, Guid?, IReadOnlyList<string>> creatorNames) => node switch
        {
            DocumentFilterAll all => all.Children.All(child => Matches(child, facts, version, creatorNames)),
            DocumentFilterAny any => any.Children.Any(child => Matches(child, facts, version, creatorNames)),
            DocumentFilterTest test => Matches(test.Condition, facts, version, creatorNames),
            _ => false,
        };

    private static bool Matches(
        DocumentFilterCondition condition, Facts facts, DocumentVersion version, Func<Guid?, Guid?, IReadOnlyList<string>> creatorNames) => condition.Field switch
        {
            DocumentFilterField.FilingDate => CompareDate(facts.Document.CreatedAt, condition),
            DocumentFilterField.VersionDate => CompareDate(version.CreatedAt, condition),
            DocumentFilterField.DocumentDate => CompareDocumentDate(facts.Document, version, condition),
            DocumentFilterField.CreatedBy => CompareNames(
                creatorNames(facts.Document.CreatedByUserId, facts.Document.CreatedByServiceAccountId), condition),
            DocumentFilterField.VersionCreatedBy => CompareNames(
                creatorNames(version.CreatedByUserId, version.CreatedByServiceAccountId), condition),
            DocumentFilterField.Mask => CompareText(facts.MaskName, condition),
            DocumentFilterField.Name => CompareGlob(facts.Document.Name, condition),
            DocumentFilterField.SensitivityLabel => CompareLabel(facts, condition),
            DocumentFilterField.SensitivityRank => CompareRank(facts.SensitivityRank, condition),
            DocumentFilterField.WorkflowState => CompareState(facts.WorkflowStateName, condition),
            DocumentFilterField.IndexField => CompareIndex(facts.IndexValues.GetValueOrDefault(condition.FieldName ?? string.Empty) ?? [], condition),
            _ => false,
        };

    // Dates: the value parses as a date or a date-and-time (the parser guaranteed it); a date-only bound covers the
    // whole day, so `documentDate <= 2024-12-31` includes the 31st rather than excluding everything after midnight.
    private static bool CompareDate(DateTimeOffset actual, DocumentFilterCondition condition)
    {
        var value = condition.Values[0];
        if (!DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var bound))
        {
            return false;
        }

        if (bound.TimeOfDay == TimeSpan.Zero && !value.Contains(':'))
        {
            var end = bound.AddDays(1).AddTicks(-1);
            return condition.Operator switch
            {
                DocumentFilterOperator.Equal => actual >= bound && actual <= end,
                DocumentFilterOperator.NotEqual => !(actual >= bound && actual <= end),
                DocumentFilterOperator.GreaterThan => actual > end,
                DocumentFilterOperator.GreaterOrEqual => actual >= bound,
                DocumentFilterOperator.LessThan => actual < bound,
                DocumentFilterOperator.LessOrEqual => actual <= end,
                _ => false,
            };
        }

        return condition.Operator switch
        {
            DocumentFilterOperator.Equal => actual == bound,
            DocumentFilterOperator.NotEqual => actual != bound,
            DocumentFilterOperator.GreaterThan => actual > bound,
            DocumentFilterOperator.GreaterOrEqual => actual >= bound,
            DocumentFilterOperator.LessThan => actual < bound,
            DocumentFilterOperator.LessOrEqual => actual <= bound,
            _ => false,
        };
    }

    // The document date is a DAY (and an optional TIME), not a timestamp: compare the pair against the bound's parts.
    private static bool CompareDocumentDate(Document document, DocumentVersion version, DocumentFilterCondition condition)
    {
        var value = condition.Values[0];
        DateOnly day;
        TimeOnly time = default;
        var hasTime = value.Contains(':');
        if (hasTime)
        {
            if (!DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var both))
            {
                return false;
            }

            day = DateOnly.FromDateTime(both.DateTime);
            time = TimeOnly.FromDateTime(both.DateTime);
        }
        else if (!DateOnly.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out day))
        {
            return false;
        }

        var documentTime = version.DocumentTime ?? TimeOnly.MinValue;
        var comparison = version.DocumentDate.CompareTo(day) is var byDay and not 0
            ? byDay
            : hasTime ? documentTime.CompareTo(time) : 0;

        return condition.Operator switch
        {
            DocumentFilterOperator.Equal => comparison == 0,
            DocumentFilterOperator.NotEqual => comparison != 0,
            DocumentFilterOperator.GreaterThan => comparison > 0,
            DocumentFilterOperator.GreaterOrEqual => comparison >= 0,
            DocumentFilterOperator.LessThan => comparison < 0,
            DocumentFilterOperator.LessOrEqual => comparison <= 0,
            _ => false,
        };
    }

    // Author names: any of the creator's names matches (the legacy filter's rule), case-insensitively.
    private static bool CompareNames(IReadOnlyList<string> names, DocumentFilterCondition condition) =>
        condition.Operator == DocumentFilterOperator.In
            ? names.Any(name => condition.Values.Any(value => string.Equals(value, name, StringComparison.OrdinalIgnoreCase)))
            : CompareAny(names, condition);

    private static bool CompareText(string actual, DocumentFilterCondition condition) => CompareAny([actual], condition);

    private static bool CompareAny(IReadOnlyList<string> actual, DocumentFilterCondition condition) => condition.Operator switch
    {
        DocumentFilterOperator.Equal => actual.Any(a => string.Equals(a, condition.Values[0], StringComparison.OrdinalIgnoreCase)),
        DocumentFilterOperator.NotEqual => actual.All(a => !string.Equals(a, condition.Values[0], StringComparison.OrdinalIgnoreCase)),
        DocumentFilterOperator.Contains => actual.Any(a => a.Contains(condition.Values[0], StringComparison.OrdinalIgnoreCase)),
        DocumentFilterOperator.In => actual.Any(a => condition.Values.Any(v => string.Equals(v, a, StringComparison.OrdinalIgnoreCase))),
        _ => false,
    };

    // The name: a case-insensitive GLOB (`*`, `?`) — never a regex (a crafted pattern must not reach a backtracker).
    private static bool CompareGlob(string name, DocumentFilterCondition condition) => condition.Operator switch
    {
        DocumentFilterOperator.Equal => FileSystemName.MatchesSimpleExpression(condition.Values[0], name, ignoreCase: true),
        DocumentFilterOperator.NotEqual => !FileSystemName.MatchesSimpleExpression(condition.Values[0], name, ignoreCase: true),
        DocumentFilterOperator.Contains => name.Contains(condition.Values[0].Trim('*'), StringComparison.OrdinalIgnoreCase),
        DocumentFilterOperator.In => condition.Values.Any(v => FileSystemName.MatchesSimpleExpression(v, name, ignoreCase: true)),
        _ => false,
    };

    // A label value may be its NAME (what the facets publish) or its id — both compare case-insensitively.
    private static bool CompareLabel(Facts facts, DocumentFilterCondition condition)
    {
        var actual = facts.SensitivityLabelName;
        var matches = condition.Values.Any(value =>
            string.Equals(value, actual, StringComparison.OrdinalIgnoreCase)
            || (Guid.TryParse(value, out var id) && facts.Document.SensitivityLabelId == id));
        return condition.Operator == DocumentFilterOperator.NotEqual ? !matches : matches;
    }

    private static bool CompareRank(int? actual, DocumentFilterCondition condition)
    {
        if (actual is not { } rank || !int.TryParse(condition.Values[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var bound))
        {
            return false;
        }

        return condition.Operator switch
        {
            DocumentFilterOperator.Equal => rank == bound,
            DocumentFilterOperator.NotEqual => rank != bound,
            DocumentFilterOperator.GreaterThan => rank > bound,
            DocumentFilterOperator.GreaterOrEqual => rank >= bound,
            DocumentFilterOperator.LessThan => rank < bound,
            DocumentFilterOperator.LessOrEqual => rank <= bound,
            _ => false,
        };
    }

    private static bool CompareState(string? actual, DocumentFilterCondition condition)
    {
        if (actual is null)
        {
            return condition.Operator == DocumentFilterOperator.NotEqual;
        }

        return CompareAny([actual], condition);
    }

    private static bool CompareIndex(IReadOnlyList<string> values, DocumentFilterCondition condition) => CompareAny(values, condition);
}
