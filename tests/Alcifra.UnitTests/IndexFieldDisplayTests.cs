using Alcifra.Presentation;

namespace Alcifra.UnitTests;

/// <summary>The shared index-field display rule both detail panes use.</summary>
public sealed class IndexFieldDisplayTests
{
    private static readonly TimeZoneInfo Utc = TimeZoneInfo.Utc;

    [Theory]
    [InlineData("17519747", "16.7 MB")]
    [InlineData("27740355", "26.5 MB")]
    [InlineData("1024", "1 KB")]
    [InlineData("1", "1 Byte")]
    [InlineData("1099511627776", "1 TB")]
    public void A_number_field_named_Size_reads_through_the_file_size_ladder(string stored, string expected) =>
        Assert.Equal(expected, IndexFieldDisplay.Format("Size", "Number", stored, Utc));

    [Fact]
    public void The_size_rule_is_case_insensitive_and_leaves_other_numbers_and_text_alone()
    {
        Assert.Equal("16.7 MB", IndexFieldDisplay.Format("size", "Number", "17519747", Utc));
        Assert.Equal("17519747", IndexFieldDisplay.Format("Count", "Number", "17519747", Utc));
        Assert.Equal("many", IndexFieldDisplay.Format("Size", "Number", "many", Utc));
        Assert.Equal("large", IndexFieldDisplay.Format("Size", "Text", "large", Utc));
    }

    [Fact]
    public void A_date_time_still_shows_the_local_wall_clock()
    {
        var utc = IndexFieldDisplay.Format("Published", "DateTime", "2026-09-04T12:30:00+00:00", Utc);
        Assert.Equal(Alcifra.Presentation.IndexInstant.Display("2026-09-04T12:30:00+00:00", Utc), utc);
        Assert.NotEqual("2026-09-04T12:30:00+00:00", utc);
    }

    [Fact]
    public void A_read_only_size_field_in_an_editor_shows_through_the_ladder_but_echoes_the_stored_value()
    {
        IReadOnlyList<string> stored = ["17519747"];

        var shown = IndexFieldEdit.Load(IndexFieldEditor.ReadOnly, "Number", stored, Utc, "Size");

        Assert.Equal("16.7 MB", shown.Text);
        Assert.Same(stored, IndexFieldEdit.Store(IndexFieldEditor.ReadOnly, shown with { Text = "changed" }, stored, Utc));
    }
}
