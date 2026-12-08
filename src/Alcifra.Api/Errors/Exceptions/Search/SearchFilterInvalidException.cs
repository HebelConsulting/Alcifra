using Microsoft.AspNetCore.Http;

namespace Alcifra.Api.Errors.Exceptions.Search;

/// <summary>The <c>filter</c> query parameter does not parse (#2674): the shared grammar's own problem text travels,
/// so the caller can show what is wrong rather than receiving results for a filter that was silently dropped.</summary>
public sealed class SearchFilterInvalidException(string problem)
    : SearchException("SEARCH_FILTER_INVALID", StatusCodes.Status400BadRequest, $"The filter does not parse: {problem}.");
