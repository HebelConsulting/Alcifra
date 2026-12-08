using Alcifra.Presentation;

namespace Alcifra.UnitTests;

// The saved-filter convention (#2633 slice 3): a saved SEARCH whose query string carries the canonical filter text as
// `filter=…`. These pins hold the round trip and the honesty of a plain saved search (no filter → null, never a guess).
public class SavedFilterQueryTests
{
    [Fact]
    public void A_filter_round_trips_through_the_query_string()
    {
        const string filter = "filingDate >= 2024-01-01 AND (mask = Invoice OR name ~ \"inv *\")";

        var queryString = SavedFilterQuery.QueryFor(filter);

        Assert.Equal(filter, SavedFilterQuery.FilterOf(queryString));
    }

    [Fact]
    public void A_plain_saved_search_carries_no_filter()
    {
        Assert.Null(SavedFilterQuery.FilterOf("q=invoice"));
        Assert.Null(SavedFilterQuery.FilterOf("q=invoice&system[documentType][eq]=Invoice"));
        Assert.Null(SavedFilterQuery.FilterOf(""));
        Assert.Null(SavedFilterQuery.FilterOf(null));
    }

    [Fact]
    public void A_filter_survives_beside_other_parameters()
    {
        var queryString = "q=foo&" + SavedFilterQuery.QueryFor("mask = Invoice") + "&system[documentType][eq]=Invoice";

        Assert.Equal("mask = Invoice", SavedFilterQuery.FilterOf(queryString));
    }
}
