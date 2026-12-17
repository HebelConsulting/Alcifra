namespace Alcifra.UnitTests;

// The preview toolbar's [ Pastel | Strong ] selectors choose which swatch row is shown, so they must appear
// exactly when the palette itself is shown (#2469). In the desktop markup they were unconditional, which left
// two dead chips beside every preview that had no palette; the web keeps all three inside one guard.
public class PreviewPaletteSelectorVisibilityTests
{
    [Theory]
    [InlineData("ShowPastelPaletteCommand")]
    [InlineData("ShowStrongPaletteCommand")]
    public void The_desktop_palette_selectors_are_bound_to_the_palette_visibility(string command)
    {
        var axaml = File.ReadAllText(Path.Combine(RepoPaths.Root(), "src", "Alcifra.DesktopClient", "Views", "PreviewPane.axaml"));
        var binding = $"Command=\"{{Binding {command}}}\"";
        var index = axaml.IndexOf(binding, StringComparison.Ordinal);
        Assert.True(index >= 0, $"PreviewPane.axaml no longer binds {command}.");

        var start = axaml.LastIndexOf("<Button", index, StringComparison.Ordinal);
        var end = axaml.IndexOf('>', index);
        var tag = axaml[start..end];

        Assert.Contains("IsVisible=\"{Binding ShowAnnotationColorPalette}\"", tag, StringComparison.Ordinal);
    }
}
