using System.Xml.Linq;

namespace Alcifra.UnitTests;

/// <summary>
/// The macOS entitlements files are XML a tool has to parse, not prose: a double hyphen inside an XML comment is
/// invalid XML, and codesign refuses the file with AMFIUnserializeXML: syntax error (the v0.80.0 Distribution
/// packages failure). Parse every file here rather than discovering it on a release.
/// </summary>
public class EntitlementsFilesTests
{
    [Fact]
    public void Every_entitlements_file_is_well_formed_xml()
    {
        if (PrivateRepositoryGate.RepoRoot() is not { } root)
        {
            return;
        }

        var directory = Path.Combine(root, "scripts", "macos");
        var files = Directory.Exists(directory)
            ? Directory.EnumerateFiles(directory, "*.entitlements").Order(StringComparer.Ordinal).ToList()
            : [];
        Assert.NotEmpty(files);
        foreach (var file in files)
        {
            var exception = Record.Exception(() => XDocument.Load(file));
            Assert.True(exception is null, $"{Path.GetFileName(file)} is not well-formed XML: {exception?.Message}");
        }
    }
}
