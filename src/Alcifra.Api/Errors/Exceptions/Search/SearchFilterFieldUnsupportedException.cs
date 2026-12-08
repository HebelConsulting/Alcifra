using Microsoft.AspNetCore.Http;

namespace Alcifra.Api.Errors.Exceptions.Search;

/// <summary>A filter predicate the SEARCH index cannot answer yet (#2674): refused by name, whichever engine would
/// serve, so a filter means the same thing on every engine — and never silently matches everything.</summary>
public sealed class SearchFilterFieldUnsupportedException(string field, string reason)
    : SearchException(
        "SEARCH_FILTER_FIELD_UNSUPPORTED",
        StatusCodes.Status400BadRequest,
        $"The filter on '{field}' cannot be answered by search: {reason}.");
