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

    [Fact]
    public void A_machine_reading_is_read_index_aligned() =>
        Assert.Equal("RE-1", IndexOrigins.MachineValueAt([null, "RE-1"], 1));

    [Fact]
    public void A_missing_or_empty_machine_reading_is_null()
    {
        Assert.Null(IndexOrigins.MachineValueAt([null, ""], 1));
        Assert.Null(IndexOrigins.MachineValueAt([null], 3));
        Assert.Null(IndexOrigins.MachineValueAt([], 0));
    }

    [Fact]
    public void The_fields_one_machine_reading_is_named() =>
        Assert.Equal("RE-1", IndexOrigins.FieldMachineValue([null, "RE-1", null]));

    [Fact]
    public void No_or_several_machine_readings_name_none()
    {
        Assert.Null(IndexOrigins.FieldMachineValue([]));
        Assert.Null(IndexOrigins.FieldMachineValue([null, null]));
        Assert.Null(IndexOrigins.FieldMachineValue(["RE-1", "RE-2"]));
    }
}
