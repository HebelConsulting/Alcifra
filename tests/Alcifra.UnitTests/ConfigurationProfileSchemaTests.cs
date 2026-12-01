using System.Xml;
using System.Xml.Schema;
using Alcifra.Presentation;

namespace Alcifra.UnitTests;

// Schema validation of the GENERATED configuration profile (core #2516; survey 2026-12-01; owner-approved).
//
// ADR 1114's ratchet proves the file is BUILT from a typed model; neither proves the result is a plist its own
// declared grammar accepts. Both emitters declare Apple's PropertyList-1.0.dtd in their DOCTYPE, so this test
// serves the PINNED copy of that DTD (Resources/PropertyList-1.0.dtd, retrieval 2026-12-01, SHA-256 beside it)
// and validates the document against it. This constrains plist STRUCTURE only — the payload dictionaries have no
// machine-readable schema, which the survey records as the answer rather than a gap.
//
// The DTD parse here is deliberately confined to TEST side: it reads OUR OWN output against a file we ship.
// Production's DtdProcessing.Prohibit (SafeXml, the module fragment copier) guards reading FOREIGN input and is
// untouched.
public class ConfigurationProfileSchemaTests
{
    // The system id the writers emit — exactly the URL Apple publishes the DTD at.
    private static readonly Uri DtdSystemId = new("http://www.apple.com/DTDs/PropertyList-1.0.dtd");

    /// <summary>Serves exactly the pinned Apple DTD; any other external reference is a bug in OUR output.</summary>
    private sealed class PinnedDtdResolver(string dtd) : XmlResolver
    {
        public override object GetEntity(Uri absoluteUri, string? role, Type? ofObjectToReturn) =>
            absoluteUri == DtdSystemId
                ? new MemoryStream(System.Text.Encoding.UTF8.GetBytes(dtd))
                : throw new XmlException($"The profile references an unexpected external resource: {absoluteUri}");
    }

    /// <summary>Runs the document through a DTD-validating reader and answers the validation errors.</summary>
    private static List<string> ValidationErrors(string profileXml)
    {
        var dtdPath = Path.Combine(RepoPaths.Root(), "tests", "Alcifra.UnitTests", "Resources", "PropertyList-1.0.dtd");
        Assert.True(File.Exists(dtdPath), $"the pinned DTD is missing: {dtdPath}");

        // A resolver that serves the DTD for the Apple system id from the pinned file — and refuses anything else,
        // so no validator run can reach a network. Entity expansion stays bounded.
        var resolver = new PinnedDtdResolver(File.ReadAllText(dtdPath));

        var errors = new List<string>();
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Parse,
            ValidationType = ValidationType.DTD,
            XmlResolver = resolver,
            MaxCharactersFromEntities = 65536,   // bounded; the DTD itself is counted while it is read
        };
        settings.ValidationEventHandler += (_, e) => errors.Add(e.Message);
        using var reader = XmlReader.Create(new StringReader(profileXml), settings);
        while (reader.Read())
        {
        }

        return errors;
    }

    private static string BuildProfile() =>
        ConfigurationProfile.Build(
            deviceId: Guid.Parse("7E57AB1E-0000-0000-0000-0000000DE71C"),
            deviceName: "Testgerät",
            productName: "Alcifra",
            email: "anna@example.test",
            password: "not-a-real-password",
            mail: true,
            calendars: true,
            contacts: true,
            servers: new ProfileServers(
                ImapHost: "imap.example.test", ImapPort: 993, ImapTls: true,
                OutgoingHost: "smtp.example.test",
                WebHost: "web.example.test", WebPort: 443, WebTls: true),
            // A module payload (ABI 1.27): a raw fragment copied node by node, so the array/string grammar the
            // DTD constrains is exercised through the fragment path too.
            extra: [new ExtraPayload("test.payload", "com.example.test", "Test payload",
                "<key>Mode</key><array><string>strict</string><string>verbose</string></array>")]);

    [Fact]
    public void The_generated_profile_declares_the_Apple_DTD_and_validates_against_the_pinned_copy()
    {
        var profile = BuildProfile();

        Assert.Contains("-//Apple//DTD PLIST 1.0//EN", profile, StringComparison.Ordinal);
        Assert.Contains("http://www.apple.com/DTDs/PropertyList-1.0.dtd", profile, StringComparison.Ordinal);

        var errors = ValidationErrors(profile);
        Assert.True(errors.Count == 0, "the generated profile violates its declared DTD:\n" + string.Join("\n", errors));
    }

    [Fact]
    public void The_validator_bites_a_document_that_breaks_the_grammar()
    {
        // Without this half, a resolver that served nothing would make the first test pass vacuously (the reader
        // would not have validated anything). Sabotaging one element name proves the DTD is actually applied.
        // Rename BOTH tags, so the document stays well-formed and only the DTD grammar is broken — a
        // well-formedness failure would prove only that the reader parses, not that the DTD is applied.
        var sabotaged = BuildProfile()
            .Replace("<string>", "<strong>", StringComparison.Ordinal)
            .Replace("</string>", "</strong>", StringComparison.Ordinal);
        Assert.NotEqual(BuildProfile(), sabotaged);

        Assert.NotEmpty(ValidationErrors(sabotaged));
    }
}
