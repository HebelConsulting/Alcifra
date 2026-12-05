using System.Text.RegularExpressions;
using System.Xml.Linq;
using Alcifra.Localization;

namespace Alcifra.UnitTests;

/// <summary>
/// The guarantee #2600 decided (ADR 1131): every certificate-enrolment refusal carries a sentence. A code literal in
/// the Certificates exceptions must have an entry in the one table (<see cref="ApiErrorKeys"/>), and that entry must
/// exist in all four languages' resources — so a bare-code refusal fails the build here rather than reaching a person
/// as a code.
/// </summary>
public partial class CertificateRefusalTextTests
{
    [GeneratedRegex("\"(CERTIFICATE_[A-Z0-9_]+)\"")]
    private static partial Regex CodeLiteral();

    private static readonly (string Culture, string File)[] Resources =
    [
        ("default", "Strings.resx"),
        ("de", "Strings.de.resx"),
        ("it", "Strings.it.resx"),
        ("es", "Strings.es.resx"),
    ];

    [Fact]
    public void Every_certificate_refusal_code_has_a_sentence_in_every_language()
    {
        var root = RepoPaths.Root();
        var exceptions = Path.Combine(root, "src", "Alcifra.Api", "Errors", "Exceptions", "Certificates");
        var codes = Directory.EnumerateFiles(exceptions, "*.cs", SearchOption.TopDirectoryOnly)
            .SelectMany(File.ReadLines)
            .SelectMany(line => CodeLiteral().Matches(line).Select(m => m.Groups[1].Value))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToList();

        Assert.True(codes.Count >= 20,
            $"Expected the certificate refusals' codes in {exceptions}, found {codes.Count} — has the scan gone blind?");

        var missing = codes.Where(code => ApiErrorKeys.For(code) is null).ToList();
        Assert.True(missing.Count == 0,
            "These certificate refusal codes have no sentence in ApiErrorKeys — every refusal must say why "
            + "(#2600, ADR 1131); add the code to the table and its sentence to the four resources:\n  "
            + string.Join("\n  ", missing));

        var untranslated = new List<string>();
        foreach (var (culture, file) in Resources)
        {
            var values = XDocument.Load(Path.Combine(root, "src", "Alcifra.Localization", file))
                .Root!.Elements("data")
                .Where(data => data.Attribute("name") is not null)
                .ToDictionary(
                    data => data.Attribute("name")!.Value,
                    data => data.Element("value")?.Value ?? string.Empty,
                    StringComparer.Ordinal);

            foreach (var code in codes)
            {
                var key = ApiErrorKeys.For(code)!;
                values.TryGetValue(key, out var text);
                if (string.IsNullOrWhiteSpace(text))
                {
                    untranslated.Add($"{code} -> {key} ({culture})");
                }
            }
        }

        Assert.True(untranslated.Count == 0,
            "These refusal sentences are missing from a language's resources (#2600, ADR 1131):\n  "
            + string.Join("\n  ", untranslated));
    }
}
