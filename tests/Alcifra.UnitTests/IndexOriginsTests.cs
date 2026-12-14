using Alcifra.Presentation;

namespace Alcifra.UnitTests;

// The one summary rule both clients ask for a field's LABEL (ADR 1169). A field whose values disagree still
// deserves one honest badge, and the one it must show is the warning: an edited value is overwritten by the
// next version, while an extracted one is only refreshed.
public class IndexOriginsTests
{
    [Fact]
    public void An_edited_value_beats_an_extracted_one() =>
        Assert.Equal(IndexOrigins.Edited, IndexOrigins.Summary([IndexOrigins.Extracted, IndexOrigins.Edited, null]));

    [Fact]
    public void Extracted_alone_is_extracted() =>
        Assert.Equal(IndexOrigins.Extracted, IndexOrigins.Summary([null, IndexOrigins.Extracted]));

    [Fact]
    public void No_values_is_no_badge() =>
        Assert.Null(IndexOrigins.Summary([]));

    [Fact]
    public void Unknown_values_are_no_badge() =>
        Assert.Null(IndexOrigins.Summary([null, null]));
}
