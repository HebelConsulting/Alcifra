using System.Globalization;
using Alcifra.ApiClient;
using Alcifra.DesktopClient.ViewModels;

namespace Alcifra.UiEndToEndTests;

// The desktop's half of ADR 1183: the orange badge's tooltip names the extractor's reading kept beside an edited
// e-invoice value — the same sentence the web client shows (ADR 0650/0651). An extracted value carries no
// reading and keeps the green tooltip; an edited value without one keeps the plain orange wording.
public class DesktopProvenanceTooltipTests
{
    [Fact]
    public void An_edited_value_names_the_embedded_reading_in_its_tooltip()
    {
        var original = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en");
            var field = new DocumentsClient.IndexField("Invoice number", ["KORRIGIERT-77"], "Text")
            {
                Origins = ["edited"],
                MachineValues = ["RE-EMBED"],
            };

            var row = IndexFieldViewModel.From(field, openDocument: null);
            var value = Assert.Single(row.ValueOrigins);

            Assert.True(value.IsEdited);
            Assert.Equal(
                "Edited by hand — the document reads “RE-EMBED”; a new version of the document will overwrite this value.",
                value.Tooltip);
        }
        finally
        {
            CultureInfo.CurrentUICulture = original;
        }
    }

    [Fact]
    public void An_edited_value_without_a_reading_keeps_the_plain_tooltip()
    {
        var original = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en");
            var field = new DocumentsClient.IndexField("Invoice number", ["KORRIGIERT-77"], "Text")
            {
                Origins = ["edited"],
                MachineValues = [null],
            };

            var value = Assert.Single(IndexFieldViewModel.From(field, openDocument: null).ValueOrigins);

            Assert.Equal("Edited by hand — a new version of the document will overwrite this value.", value.Tooltip);
        }
        finally
        {
            CultureInfo.CurrentUICulture = original;
        }
    }

    [Fact]
    public void The_editors_label_badge_names_the_reading_too()
    {
        var original = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en");
            var editor = MaskFieldEditViewModel.Create(
                new MasksClient.MaskFieldInfo(Guid.NewGuid(), "Invoice number", "Text", IsRequired: false, IsList: false),
                ["KORRIGIERT-77"]);
            editor.Origin = Alcifra.Presentation.IndexOrigins.Edited;
            editor.OriginMachineValue = "RE-EMBED";

            Assert.Equal(
                "Edited by hand — the document reads “RE-EMBED”; a new version of the document will overwrite this value.",
                editor.OriginTooltip);

            editor.OriginMachineValue = null;
            Assert.Equal("Edited by hand — a new version of the document will overwrite this value.", editor.OriginTooltip);
        }
        finally
        {
            CultureInfo.CurrentUICulture = original;
        }
    }

    [Fact]
    public void An_extracted_value_never_names_a_reading()
    {
        var original = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en");
            var field = new DocumentsClient.IndexField("Invoice number", ["RE-EMBED"], "Text")
            {
                Origins = ["extracted"],
                MachineValues = [null],
            };

            var value = Assert.Single(IndexFieldViewModel.From(field, openDocument: null).ValueOrigins);

            Assert.True(value.IsExtracted);
            Assert.Equal("Read from the document — a new version refreshes this value.", value.Tooltip);
        }
        finally
        {
            CultureInfo.CurrentUICulture = original;
        }
    }
}
