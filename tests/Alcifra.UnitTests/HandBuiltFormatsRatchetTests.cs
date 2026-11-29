using System.Text.RegularExpressions;

namespace Alcifra.UnitTests;

// The standing principle "a machine format is GENERATED from a typed model, never concatenated" (ADR 1114), as a
// ratchet.
//
// WHAT IT COUNTS. Every line that glues a machine format into a string literal.
//   - XML and plists: a literal opening with '<' that carries a plist tag (key/dict/array/string/integer/data/
//     true/false), a WebDAV/CalDAV namespace element (D:, C:, P:), or an XML declaration.
//   - JSON: an escaped JSON KEY inside a C# string literal (\"name\":) — the tell of a document built by
//     concatenation instead of JsonSerializer. Comments are skipped, and so are lines that merely COMPARE against
//     such text (StartsWith/Equals).
// Scope is XML, plists and JSON: the HTML builders are separate surfaces with their own encoders
// (HtmlEncode/HtmlEncoder) and are deliberately outside this ratchet. YAML has no program emitter in this repository
// (its YAML is authored compose/chart/workflow files, not generated), and its indentation-based syntax makes a
// line-pattern ratchet inadequate — the principle covers it, the ratchet does not pretend to.
//
// WHAT IS ALLOWED TO STAY. The eight files below, with the reason beside each — a pin may only FALL. A new file, or a
// higher number in a pinned one, is new hand-built XML: generate it from a typed model (the provisioning
// repository's shared value model, ADR 0012, is the worked example), or route every inserted value through the
// surface's ONE escape helper and raise the pin in review deliberately.
public class HandBuiltFormatsRatchetTests
{
    private static readonly Regex XmlLiteral = new(
        @"<\?xml|<(/?)(key|dict|array|string|integer|data|true|false)\b|<(/?)[DCP]:",
        RegexOptions.Compiled);

    // An escaped JSON key inside a C# literal — \"name\": — is how hand-built JSON looks; JsonSerializer output
    // never contains one. No src file matches today (the API and every client serialize through System.Text.Json);
    // the pattern exists so the FIRST one fails the build.
    private static readonly Regex JsonLiteral = new(
        "\\\\\"[A-Za-z@$_.-]+\\\\\"\\s*:",
        RegexOptions.Compiled);

    private static readonly Dictionary<string, int> Remaining = new(StringComparer.Ordinal)
    {
        // The WebDAV/CalDAV emitters (ADR 1114; end state tracked in #2510): one escape helper each, deliberately
        // consistent — and the LOCK response's raw token is the reason this debt is capped rather than trusted.
        ["src/Alcifra.Api/WebDav/WebDavReads.cs"] = 22,
        ["src/Alcifra.Api/WebDav/WebDavXml.cs"] = 9,
        ["src/Alcifra.Api/WebDav/WebDavLockHandling.cs"] = 1,   // the LOCK body; `owner` escaped, `lockInfo.Token` NOT — #2510
        ["src/Alcifra.Api/CalDav/DavPushNotifier.cs"] = 1,      // push message; only a numeric sync token is inserted
        ["src/Alcifra.Api/CalDav/DavEndpoints.cs"] = 1,         // one constant error body

        // The profile envelope (ADR 1114; end state tracked in #2509): raw string skeleton + a private Escape; the
        // embedded payload bodies are ABI strings from modules and stay that way by contract.
        ["src/Alcifra.Presentation/ConfigurationProfile.cs"] = 1,

        // Not generation: a wrapper built only to PARSE a PROPFIND's property names with XElement.
        ["src/Alcifra.Api/WebDav/WebDavPropFind.cs"] = 1,

        // Not XML at all: a command-line argument NAME that happens to be spelled <key>.
        ["src/Alcifra.Cli/Commands/ModuleSettingsCommands.cs"] = 1,
    };

    [Fact]
    public void No_file_hand_builds_more_XML_than_it_did_and_a_clean_file_stays_clean()
    {
        if (PrivateRepositoryGate.RepoRoot() is not { } root)
        {
            return;
        }

        var counts = Count(root);
        var grew = counts
            .Where(count => count.Value > Remaining.GetValueOrDefault(count.Key))
            .Select(count => $"  {count.Key}: {count.Value} (allowed {Remaining.GetValueOrDefault(count.Key)})")
            .ToList();

        Assert.True(grew.Count == 0,
            "Hand-built XML grew (ADR 1114). Generate the document from a typed model (IXmlSerializable over a value "
            + "model, XmlSerializer, XDocument), or route every inserted value through one escape helper and raise "
            + "the pin deliberately:\n" + string.Join("\n", grew));
    }

    [Fact]
    public void A_file_that_paid_its_debt_lowers_its_number()
    {
        if (PrivateRepositoryGate.RepoRoot() is not { } root)
        {
            return;
        }

        var counts = Count(root);
        var stale = Remaining
            .Where(pin => counts.GetValueOrDefault(pin.Key) < pin.Value)
            .Select(pin => $"  {pin.Key}: allowed {pin.Value}, now {counts.GetValueOrDefault(pin.Key)}")
            .ToList();

        Assert.True(stale.Count == 0,
            "These files hand-build less XML than their pin. Lower the number (or delete the entry at zero) in the "
            + "same change, so the debt cannot quietly grow back:\n" + string.Join("\n", stale));
    }

    private static Dictionary<string, int> Count(string root)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var file in Directory.EnumerateFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories)
                     .Where(file => !file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                         && !file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)))
        {
            var n = File.ReadLines(file).Count(line =>
                !line.TrimStart().StartsWith("//", StringComparison.Ordinal)
                && !line.Contains("StartsWith(", StringComparison.Ordinal)
                && !line.Contains(".Equals(", StringComparison.Ordinal)
                && ((line.Contains("\"<", StringComparison.Ordinal) && XmlLiteral.IsMatch(line))
                    || JsonLiteral.IsMatch(line)));
            if (n > 0)
            {
                counts[Path.GetRelativePath(root, file).Replace(Path.DirectorySeparatorChar, '/')] = n;
            }
        }

        return counts;
    }
}
