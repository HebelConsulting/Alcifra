using System.Globalization;
using System.Reflection;
using Alcifra.Domain.Masks;
using Alcifra.Localization;

namespace Alcifra.UnitTests;

// The manuals masks' names are stored in English and translated where they are read (ADR 0891). Every field the
// Manual mask declares must be one the reader sees in their language — a field added to ManualFields without an entry
// in WellKnownLabels would silently read English to everyone, which is what this pins.
public class WellKnownLabelsTests
{
    private static IEnumerable<string> ManualFieldNames() =>
        typeof(WellKnownMaskIds.ManualFields).GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(f => f.IsLiteral)
            .Select(f => (string)f.GetRawConstantValue()!);

    [Fact]
    public void Every_manual_field_and_both_mask_names_read_in_german()
    {
        var names = ManualFieldNames().Concat(["Manual", global::Alcifra.Localization.CoreOwnedNames.DocumentationMask]).ToList();
        Assert.Equal(10, names.Count); // eight fields, two masks — the scan found them all

        var previous = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = new CultureInfo("de");
            foreach (var name in names)
            {
                Assert.NotEqual(name, WellKnownLabels.For(name));
            }
        }
        finally
        {
            CultureInfo.CurrentUICulture = previous;
        }
    }

    [Fact]
    public void The_TaxGermany_masks_and_field_read_in_german_while_stored_names_stay_identities()
    {
        var names = new[]
        {
            "LegalEntity-DE",
            "Tax Report Combined",
            "Tax Report Outgoing",
            "Tax Report Incoming",
            "Tax Report Own",       // pre-rename stored identity, still an alias through the rollout
            "Tax Report Foreign",   // pre-rename stored identity, still an alias through the rollout
            "Own VAT ids",
            "Legal entity name",
            "Tax number",
            "DATEV advisor number",
            "DATEV client number",
            "DATEV chart",
            "DATEV fiscal year start month",
            "DATEV own account",
            "DATEV own counter account",
            "DATEV foreign account",
            "DATEV foreign counter account",
            "DATEV tax keys",
        };
        var previous = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = new CultureInfo("de");
            foreach (var name in names)
            {
                Assert.NotEqual(name, WellKnownLabels.For(name));
            }
        }
        finally
        {
            CultureInfo.CurrentUICulture = previous;
        }
    }

    [Fact]
    public void Any_other_name_is_shown_exactly_as_stored()
    {
        Assert.Equal("Invoice number", WellKnownLabels.For("Invoice number"));
        Assert.Equal(string.Empty, WellKnownLabels.For(null));
    }
}
