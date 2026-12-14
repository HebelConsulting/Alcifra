using System.Text;
using System.Xml;
using System.Xml.Schema;
using Alcifra.Api.Documents;

namespace Alcifra.UnitTests;

// The fixtures the reader is proven on are CONFORMING documents, not shapes that merely resemble one (#2810,
// ADR 1168): each is validated against the official schema published by the dialect's own body (CII D16B from
// UN/CEFACT via the EU's EN 16931 artefacts, UBL 2.1 from OASIS — vendored under `EInvoiceSchemas/`), and the
// SAME bytes are then fed to `EInvoiceExtractor`, so "we read real invoices" is two pinned facts rather than an
// assumption.
//
// This is not a formality: the first draft of the reader looked for `ApplicableTradePaymentTerms` where D16B
// spells `SpecifiedTradePaymentTerms`, and for the payment reference inside the terms where it sits on the
// settlement header. Both paths returned null on every conforming CII file and no hand-written test noticed —
// validating the fixture against the schema is what caught them, which is precisely why this suite exists.
public class EInvoiceSchemaValidationTests
{
    [Fact]
    public void The_CII_fixture_validates_against_the_official_D16B_schema() =>
        Assert.Empty(Validate("cii", "CrossIndustryInvoice_100pD16B.xsd", "cii-comfort.xml"));

    [Fact]
    public void The_UBL_fixture_validates_against_the_official_UBL_2_1_Invoice_schema() =>
        Assert.Empty(Validate("ubl", "maindoc/UBL-Invoice-2.1.xsd", "ubl-xrechnung.xml"));

    [Fact]
    public void The_validator_actually_validates()
    {
        // ANTI-VACUOUS: an XmlSchemaSet that silently failed to compile would report no errors for everything.
        // A document with an element the schema does not know must be REFUSED, or the two tests above prove
        // nothing about the fixtures.
        var broken = Fixture("cii-comfort.xml").Replace(
            "</rsm:ExchangedDocument>", "<ram:NotAnElement>1</ram:NotAnElement></rsm:ExchangedDocument>", StringComparison.Ordinal);

        Assert.NotEmpty(ValidateXml("cii", "CrossIndustryInvoice_100pD16B.xsd", Encoding.UTF8.GetBytes(broken)));
    }

    [Fact]
    public void The_extractor_reads_every_value_of_the_conforming_CII_fixture()
    {
        var invoice = EInvoiceExtractor.ParseXml(Encoding.UTF8.GetBytes(Fixture("cii-comfort.xml")));

        Assert.NotNull(invoice);
        Assert.Equal("RE-2026-0042", invoice.InvoiceNumber);
        Assert.Equal(new DateOnly(2026, 12, 1), invoice.IssueDate);
        // DueDate lives in SpecifiedTradePaymentTerms, the spelling D16B actually uses.
        Assert.Equal(new DateOnly(2026, 12, 31), invoice.DueDate);
        Assert.Equal("Muster Handel GmbH", invoice.Seller);
        Assert.Equal("DE123456789", invoice.SellerVatId);
        Assert.Equal("Beispiel AG", invoice.Buyer);
        Assert.Equal("DE987654321", invoice.BuyerVatId);
        Assert.Equal("EUR", invoice.Currency);
        Assert.Equal(1000.00m, invoice.NetTotal);
        Assert.Equal(190.00m, invoice.TaxTotal);
        Assert.Equal(1190.00m, invoice.GrossTotal);
        // BT-83 sits on ApplicableHeaderTradeSettlement itself, not under the payment terms.
        Assert.Equal("RF18539007547034", invoice.PaymentReference);
    }

    [Fact]
    public void The_extractor_reads_every_value_of_the_conforming_UBL_fixture()
    {
        var invoice = EInvoiceExtractor.ParseXml(Encoding.UTF8.GetBytes(Fixture("ubl-xrechnung.xml")));

        Assert.NotNull(invoice);
        Assert.Equal("UBL-2026-7", invoice.InvoiceNumber);
        Assert.Equal(new DateOnly(2026, 12, 2), invoice.IssueDate);
        Assert.Equal(new DateOnly(2026, 12, 23), invoice.DueDate);
        Assert.Equal("Lieferant AG", invoice.Seller);
        Assert.Equal("DE111222333", invoice.SellerVatId);
        Assert.Equal("Kunde GmbH", invoice.Buyer);
        Assert.Equal("DE444555666", invoice.BuyerVatId);
        Assert.Equal("EUR", invoice.Currency);
        Assert.Equal(100.00m, invoice.NetTotal);
        Assert.Equal(19.00m, invoice.TaxTotal);
        Assert.Equal(119.00m, invoice.GrossTotal);
        Assert.Equal("RF11800000000000001", invoice.PaymentReference);
    }

    /// <summary>Validation errors for the fixture, against the vendored schema at the copied output location.</summary>
    private static List<string> Validate(string dialectFolder, string schemaMain, string fixtureFile) =>
        ValidateXml(dialectFolder, schemaMain, Encoding.UTF8.GetBytes(Fixture(fixtureFile)));

    private static List<string> ValidateXml(string dialectFolder, string schemaMain, byte[] xml)
    {
        var schemas = new XmlSchemaSet { XmlResolver = new XmlUrlResolver() };

        // One vendored file opens with a DOCTYPE (the W3C xmldsig core schema's internal ATTLIST subset, part of
        // the UBL package). The schema loader refuses DTDs by DEFAULT and then SILENTLY skips the document, so
        // ds:Signature is never declared and XAdES fails to compile. Load THAT file ourselves with DTD parsing —
        // safe, because the reader's resolver is null so nothing external is fetched, and the file is vendored
        // test data — then let every other import resolve normally.
        var dialectRoot = SchemasPath(dialectFolder);
        if (Directory.Exists(dialectRoot))
        {
            var selfLoading = Directory.EnumerateFiles(dialectRoot, "*xmldsig*.xsd", SearchOption.AllDirectories).ToList();
            foreach (var file in selfLoading)
            {
                using var selfLoadingReader = XmlReader.Create(file, new XmlReaderSettings { DtdProcessing = DtdProcessing.Parse, XmlResolver = null });
                if (XmlSchema.Read(selfLoadingReader, (_, e) => throw new XmlSchemaException(e.Message)) is { } preloaded)
                {
                    schemas.Add(preloaded);
                }
            }
        }

        schemas.Add(null, Path.Combine(dialectRoot, schemaMain));
        schemas.Compile();

        var errors = new List<string>();
        var settings = new XmlReaderSettings
        {
            ValidationType = ValidationType.Schema,
            Schemas = schemas,
            DtdProcessing = DtdProcessing.Prohibit,
        };
        settings.ValidationFlags |= XmlSchemaValidationFlags.ReportValidationWarnings;
        settings.ValidationEventHandler += (_, e) => errors.Add($"{e.Severity}: {e.Message}");

        using var reader = XmlReader.Create(new MemoryStream(xml), settings);
        while (reader.Read())
        {
        }

        return errors;
    }

    // The schemas and fixtures are Content items, copied beside the test assembly (csproj) — so the suite runs
    // hermetically on any machine, without finding a checkout or downloading anything at test time.
    private static string Fixture(string name) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "EInvoiceSchemas", "fixtures", name));

    private static string SchemasPath(string relative) =>
        Path.Combine(AppContext.BaseDirectory, "EInvoiceSchemas", relative);
}
