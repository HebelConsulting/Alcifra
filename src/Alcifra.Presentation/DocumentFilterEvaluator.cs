using System.Globalization;
using System.IO.Enumeration;

namespace Alcifra.Presentation;

/// <summary>
/// What the shared filter may read about one DOCUMENT, independent of where it was loaded from (#2674): the export walk
/// builds it from Domain entities, the offline responder from the archive's own rows — the same record, so the two
/// cannot disagree about what a filter means.
/// </summary>
public sealed record DocumentFilterSubject(
    string Name,
    DateTimeOffset FiledAt,
    IReadOnlyList<string> CreatedByNames,
    string MaskName,
    Guid? SensitivityLabelId,
    string? SensitivityLabelName,
    int? SensitivityRank,
    // The CONFIRMED-version count — the number the Versions dialog shows (the listing's rule). Deliberately without
    // a default: a host that forgets it would silently turn `versionCount > 1` into a filter matching nothing.
    int VersionCount,
    // The CURRENT version's file size — the listing row's number (the pinned version, else the latest confirmed).
    // Null when the document has no version; deliberately without a default, for the reason above.
    long? VersionFileSize,
    string? WorkflowStateName,
    IReadOnlyDictionary<string, IReadOnlyList<string>> IndexValues);

/// <summary>What the shared filter may read about one VERSION: its own dates and who produced it.</summary>
public sealed record DocumentFilterVersionSubject(
    DateTimeOffset FiledAt,
    DateOnly DocumentDate,
    TimeOnly? DocumentTime,
    IReadOnlyList<string> CreatedByNames);

/// <summary>
/// Evaluates the shared document filter tree (#2633, #2674) over the fact records above — ONE implementation for the
/// export walk, the search fallback and the offline cache. The semantics are this class's: a date-only bound covers its
/// whole day, the name is a case-insensitive GLOB (never a regex), a label matches by name OR id, and an absent label
/// or state answers only `!=`.
/// </summary>
public static class DocumentFilterEvaluator
{
    public static bool Matches(DocumentFilterNode node, DocumentFilterSubject subject, DocumentFilterVersionSubject version) => node switch
    {
        DocumentFilterAll all => all.Children.All(child => Matches(child, subject, version)),
        DocumentFilterAny any => any.Children.Any(child => Matches(child, subject, version)),
        DocumentFilterTest test => Matches(test.Condition, subject, version),
        _ => false,
    };

    private static bool Matches(DocumentFilterCondition condition, DocumentFilterSubject subject, DocumentFilterVersionSubject version) => condition.Field switch
    {
        DocumentFilterField.FilingDate => CompareDate(subject.FiledAt, condition),
        DocumentFilterField.VersionDate => CompareDate(version.FiledAt, condition),
        DocumentFilterField.DocumentDate => CompareDocumentDate(version, condition),
        DocumentFilterField.CreatedBy => CompareNames(subject.CreatedByNames, condition),
        DocumentFilterField.VersionCreatedBy => CompareNames(version.CreatedByNames, condition),
        DocumentFilterField.Mask => CompareText(subject.MaskName, condition),
        DocumentFilterField.Name => CompareGlob(subject.Name, condition),
        DocumentFilterField.SensitivityLabel => CompareLabel(subject, condition),
        DocumentFilterField.SensitivityRank => CompareRank(subject.SensitivityRank, condition),
        DocumentFilterField.VersionCount => CompareNumber(subject.VersionCount, condition),
        DocumentFilterField.VersionFileSize => CompareSize(subject.VersionFileSize, condition),
        DocumentFilterField.WorkflowState => CompareState(subject.WorkflowStateName, condition),
        DocumentFilterField.IndexField => CompareAny(subject.IndexValues.GetValueOrDefault(condition.FieldName ?? string.Empty) ?? [], condition),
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
    private static bool CompareDocumentDate(DocumentFilterVersionSubject version, DocumentFilterCondition condition)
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
    private static bool CompareLabel(DocumentFilterSubject subject, DocumentFilterCondition condition)
    {
        var matches = condition.Values.Any(value =>
            string.Equals(value, subject.SensitivityLabelName, StringComparison.OrdinalIgnoreCase)
            || (Guid.TryParse(value, out var id) && subject.SensitivityLabelId == id));
        return condition.Operator == DocumentFilterOperator.NotEqual ? !matches : matches;
    }

    private static bool CompareRank(int? actual, DocumentFilterCondition condition) =>
        actual is { } rank && CompareNumber(rank, condition);

    // sensitivityRank, versionCount and versionFileSize share the numeric comparison: every bound parses to the one
    // canonical number the field holds (a rank, a count, a byte count).
    private static bool CompareNumber(long actual, DocumentFilterCondition condition) =>
        long.TryParse(condition.Values[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var bound)
        && Compare(actual, bound, condition);

    // The file size reads the filter grammar's unit form (`10 MB`); a document with NO version has no size, and —
    // like an absent label or state — only `!=` answers.
    private static bool CompareSize(long? actual, DocumentFilterCondition condition)
    {
        if (actual is not { } size)
        {
            return condition.Operator == DocumentFilterOperator.NotEqual;
        }

        if (condition.Operator == DocumentFilterOperator.In)
        {
            return condition.Values.Any(value => DocumentSize.TryParse(value, out var listed) && size == listed);
        }

        return DocumentSize.TryParse(condition.Values[0], out var bound) && Compare(size, bound, condition);
    }

    private static bool Compare(long actual, long bound, DocumentFilterCondition condition) => condition.Operator switch
    {
        DocumentFilterOperator.Equal => actual == bound,
        DocumentFilterOperator.NotEqual => actual != bound,
        DocumentFilterOperator.GreaterThan => actual > bound,
        DocumentFilterOperator.GreaterOrEqual => actual >= bound,
        DocumentFilterOperator.LessThan => actual < bound,
        DocumentFilterOperator.LessOrEqual => actual <= bound,
        // `in` lists exact values — the search index has always answered it; the evaluator now agrees.
        DocumentFilterOperator.In => condition.Values.Any(value =>
            long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var listed) && actual == listed),
        _ => false,
    };

    private static bool CompareState(string? actual, DocumentFilterCondition condition)
    {
        if (actual is null)
        {
            return condition.Operator == DocumentFilterOperator.NotEqual;
        }

        return CompareAny([actual], condition);
    }
}
