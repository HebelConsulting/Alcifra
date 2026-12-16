using System.Text;
using Alcifra.Api.Documents;

namespace Alcifra.UnitTests;

// Reading an e-invoice's own content (#2810, ADR 1168). The reader is LOCAL-NAME based on purpose: the CII and
// UBL families ship under several namespace revisions, and a URI-exact reader rejects yesterday's file for
// being spelled with today's namespace. Structure identifies a value; the root element identifies the dialect.
//
// The contract is best-effort: anything unreadable answers null and the classifier leaves the document exactly
// as it was — a malformed invoice must never fail a filing. Both halves are pinned here.
public class EInvoiceExtractorTests
{
    // A ZUGFeRD 2.x COMFORT invoice (CII, namespace revision :100): every value the mask carries is present.
    private const string CiiInvoice =
        """
        <?xml version="1.0" encoding="UTF-8"?>
        <rsm:CrossIndustryInvoice
            xmlns:rsm="urn:un:unece:uncefact:data:standard:CrossIndustryInvoice:100"
            xmlns:ram="urn:un:unece:uncefact:data:standard:ReusableAggregateBusinessInformationEntity:100"
            xmlns:udt="urn:un:unece:uncefact:data:standard:UnqualifiedDataType:100">
          <rsm:ExchangedDocument>
            <ram:ID>RE-2026-0042</ram:ID>
            <ram:TypeCode>380</ram:TypeCode>
            <ram:IssueDateTime>
              <udt:DateTimeString format="102">20261201</udt:DateTimeString>
            </ram:IssueDateTime>
          </rsm:ExchangedDocument>
          <rsm:SupplyChainTradeTransaction>
            <ram:ApplicableHeaderTradeAgreement>
              <ram:SellerTradeParty>
                <ram:Name>Muster Handel GmbH</ram:Name>
                <ram:SpecifiedLegalOrganization>
                  <ram:TradingBusinessName>Muster</ram:TradingBusinessName>
                </ram:SpecifiedLegalOrganization>
                <ram:SpecifiedTaxRegistration>
                  <ram:ID schemeID="VA">DE123456789</ram:ID>
                </ram:SpecifiedTaxRegistration>
              </ram:SellerTradeParty>
              <ram:BuyerTradeParty>
                <ram:Name>Beispiel AG</ram:Name>
                <ram:SpecifiedTaxRegistration>
                  <ram:ID schemeID="FC">KUNDE-1</ram:ID>
                </ram:SpecifiedTaxRegistration>
                <ram:SpecifiedTaxRegistration>
                  <ram:ID schemeID="VA">DE987654321</ram:ID>
                </ram:SpecifiedTaxRegistration>
              </ram:BuyerTradeParty>
            </ram:ApplicableHeaderTradeAgreement>
            <ram:ApplicableHeaderTradeSettlement>
              <ram:InvoiceCurrencyCode>EUR</ram:InvoiceCurrencyCode>
              <ram:PaymentReference>RF18539007547034</ram:PaymentReference>
              <ram:ApplicableTradeTax>
                <ram:CalculatedAmount>190.00</ram:CalculatedAmount>
                <ram:TypeCode>VAT</ram:TypeCode>
                <ram:BasisAmount>1000.00</ram:BasisAmount>
                <ram:CategoryCode>S</ram:CategoryCode>
                <ram:RateApplicablePercent>19.00</ram:RateApplicablePercent>
              </ram:ApplicableTradeTax>
              <ram:SpecifiedTradePaymentTerms>
                <ram:DueDateDateTime>
                  <udt:DateTimeString format="102">20261231</udt:DateTimeString>
                </ram:DueDateDateTime>
              </ram:SpecifiedTradePaymentTerms>
              <ram:SpecifiedTradeSettlementHeaderMonetarySummation>
                <ram:TaxBasisTotalAmount>1000.00</ram:TaxBasisTotalAmount>
                <ram:TaxTotalAmount currencyID="EUR">190.00</ram:TaxTotalAmount>
                <ram:GrandTotalAmount>1190.00</ram:GrandTotalAmount>
              </ram:SpecifiedTradeSettlementHeaderMonetarySummation>
            </ram:ApplicableHeaderTradeSettlement>
          </rsm:SupplyChainTradeTransaction>
        </rsm:CrossIndustryInvoice>
        """;

    // An XRechnung in UBL: the same facts under different names, at different depths. Its buyer sits under
    // AccountingCustomerParty — the element the first draft read as CustomerParty, when the Buyer field was
    // silently always null in UBL files and every CII test still passed.
    private const string UblInvoice =
        """
        <?xml version="1.0" encoding="UTF-8"?>
        <Invoice xmlns="urn:oasis:names:specification:ubl:schema:xsd:Invoice-2"
                 xmlns:cac="urn:oasis:names:specification:ubl:schema:xsd:CommonAggregateComponents-2"
                 xmlns:cbc="urn:oasis:names:specification:ubl:schema:xsd:CommonBasicComponents-2">
          <cbc:CustomizationID>urn:cen.eu:en16931:2017</cbc:CustomizationID>
          <cbc:ID>UBL-2026-7</cbc:ID>
          <cbc:InvoiceTypeCode>380</cbc:InvoiceTypeCode>
          <cbc:IssueDate>2026-12-02</cbc:IssueDate>
          <cbc:DueDate>2026-12-23</cbc:DueDate>
          <cbc:DocumentCurrencyCode>EUR</cbc:DocumentCurrencyCode>
          <cac:AccountingSupplierParty>
            <cac:Party>
              <cac:PartyName><cbc:Name>Lieferant AG</cbc:Name></cac:PartyName>
              <cac:PartyTaxScheme><cbc:CompanyID>DE111222333</cbc:CompanyID></cac:PartyTaxScheme>
            </cac:Party>
          </cac:AccountingSupplierParty>
          <cac:AccountingCustomerParty>
            <cac:Party>
              <cac:PartyName><cbc:Name>Kunde GmbH</cbc:Name></cac:PartyName>
              <cac:PartyTaxScheme>
                <cbc:CompanyID>ST-123</cbc:CompanyID>
                <cac:TaxScheme><cbc:ID>FC</cbc:ID></cac:TaxScheme>
              </cac:PartyTaxScheme>
              <cac:PartyTaxScheme>
                <cbc:CompanyID>DE444555666</cbc:CompanyID>
                <cac:TaxScheme><cbc:ID>VAT</cbc:ID></cac:TaxScheme>
              </cac:PartyTaxScheme>
            </cac:Party>
          </cac:AccountingCustomerParty>
          <cac:PaymentMeans><cbc:PaymentID>RF11800000000000001</cbc:PaymentID></cac:PaymentMeans>
          <cac:TaxTotal>
            <cbc:TaxAmount currencyID="EUR">19.00</cbc:TaxAmount>
            <cac:TaxSubtotal>
              <cbc:TaxableAmount currencyID="EUR">100.00</cbc:TaxableAmount>
              <cbc:TaxAmount currencyID="EUR">19.00</cbc:TaxAmount>
              <cac:TaxCategory><cbc:ID>S</cbc:ID><cbc:Percent>19</cbc:Percent></cac:TaxCategory>
            </cac:TaxSubtotal>
          </cac:TaxTotal>
          <cac:LegalMonetaryTotal>
            <cbc:TaxExclusiveAmount>100.00</cbc:TaxExclusiveAmount>
            <cbc:TaxInclusiveAmount>119.00</cbc:TaxInclusiveAmount>
          </cac:LegalMonetaryTotal>
        </Invoice>
        """;

    [Fact]
    public void A_CII_comfort_invoice_reads_every_value()
    {
        var invoice = EInvoiceExtractor.ParseXml(Encoding.UTF8.GetBytes(CiiInvoice));

        Assert.NotNull(invoice);
        Assert.Equal("RE-2026-0042", invoice.InvoiceNumber);
        Assert.Equal(new DateOnly(2026, 12, 1), invoice.IssueDate);
        Assert.Equal(new DateOnly(2026, 12, 31), invoice.DueDate);
        Assert.Equal("Muster Handel GmbH", invoice.Seller);
        Assert.Equal("DE123456789", invoice.SellerVatId);
        Assert.Equal("Beispiel AG", invoice.Buyer);
        // The VA scheme wins over the FC registration beside it: a customer number is not a VAT id.
        Assert.Equal("DE987654321", invoice.BuyerVatId);
        Assert.Equal("KUNDE-1", invoice.BuyerTaxNumber);
        Assert.Null(invoice.SellerTaxNumber);
        Assert.Equal("EUR", invoice.Currency);
        Assert.Equal(1000.00m, invoice.NetTotal);
        Assert.Equal(190.00m, invoice.TaxTotal);
        Assert.Equal(1190.00m, invoice.GrossTotal);
        Assert.Equal("RF18539007547034", invoice.PaymentReference);
        Assert.Equal("380", invoice.DocumentTypeCode);
        Assert.Null(invoice.PrecedingInvoice);
        var taxGroup = Assert.Single(invoice.TaxGroups!);
        Assert.Equal(new ExtractedTaxGroup("S", 19.00m, 1000.00m, 190.00m), taxGroup);
    }

    [Fact]
    public void A_UBL_invoice_reads_every_value()
    {
        var invoice = EInvoiceExtractor.ParseXml(Encoding.UTF8.GetBytes(UblInvoice));

        Assert.NotNull(invoice);
        Assert.Equal("UBL-2026-7", invoice.InvoiceNumber);
        Assert.Equal(new DateOnly(2026, 12, 2), invoice.IssueDate);
        Assert.Equal(new DateOnly(2026, 12, 23), invoice.DueDate);
        Assert.Equal("Lieferant AG", invoice.Seller);
        Assert.Equal("DE111222333", invoice.SellerVatId);
        Assert.Equal("Kunde GmbH", invoice.Buyer);
        Assert.Equal("DE444555666", invoice.BuyerVatId);
        Assert.Equal("ST-123", invoice.BuyerTaxNumber);
        Assert.Equal("EUR", invoice.Currency);
        Assert.Equal(100.00m, invoice.NetTotal);
        Assert.Equal(19.00m, invoice.TaxTotal);
        Assert.Equal(119.00m, invoice.GrossTotal);
        Assert.Equal("RF11800000000000001", invoice.PaymentReference);
        Assert.Equal("380", invoice.DocumentTypeCode);
        Assert.Null(invoice.PrecedingInvoice);
        var taxGroup = Assert.Single(invoice.TaxGroups!);
        Assert.Equal(new ExtractedTaxGroup("S", 19m, 100.00m, 19.00m), taxGroup);
    }

    [Fact]
    public void A_CII_credit_note_reads_its_type_and_preceding_invoice()
    {
        const string creditNote =
            """
            <?xml version="1.0" encoding="UTF-8"?>
            <rsm:CrossIndustryInvoice
                xmlns:rsm="urn:un:unece:uncefact:data:standard:CrossIndustryInvoice:100"
                xmlns:ram="urn:un:unece:uncefact:data:standard:ReusableAggregateBusinessInformationEntity:100"
                xmlns:udt="urn:un:unece:uncefact:data:standard:UnqualifiedDataType:100">
              <rsm:ExchangedDocument>
                <ram:ID>CN-2026-1</ram:ID>
                <ram:TypeCode>381</ram:TypeCode>
                <ram:IssueDateTime>
                  <udt:DateTimeString format="102">20261203</udt:DateTimeString>
                </ram:IssueDateTime>
              </rsm:ExchangedDocument>
              <rsm:SupplyChainTradeTransaction>
                <ram:ApplicableHeaderTradeAgreement>
                  <ram:SellerTradeParty><ram:Name>Lieferant AG</ram:Name></ram:SellerTradeParty>
                  <ram:BuyerTradeParty><ram:Name>Kunde GmbH</ram:Name></ram:BuyerTradeParty>
                </ram:ApplicableHeaderTradeAgreement>
                <ram:ApplicableHeaderTradeSettlement>
                  <ram:InvoiceCurrencyCode>EUR</ram:InvoiceCurrencyCode>
                  <ram:InvoiceReferencedDocument>
                    <ram:IssuerAssignedID>RE-2026-0042</ram:IssuerAssignedID>
                  </ram:InvoiceReferencedDocument>
                  <ram:SpecifiedTradeSettlementHeaderMonetarySummation>
                    <ram:GrandTotalAmount>-119.00</ram:GrandTotalAmount>
                  </ram:SpecifiedTradeSettlementHeaderMonetarySummation>
                </ram:ApplicableHeaderTradeSettlement>
              </rsm:SupplyChainTradeTransaction>
            </rsm:CrossIndustryInvoice>
            """;

        var invoice = EInvoiceExtractor.ParseXml(Encoding.UTF8.GetBytes(creditNote));

        Assert.NotNull(invoice);
        Assert.Equal("CN-2026-1", invoice.InvoiceNumber);
        Assert.Equal("381", invoice.DocumentTypeCode);
        Assert.Equal("RE-2026-0042", invoice.PrecedingInvoice);
        Assert.Equal(new DateOnly(2026, 12, 3), invoice.IssueDate);
        Assert.Equal(-119.00m, invoice.GrossTotal);
    }

    [Fact]
    public void A_UBL_credit_note_reads_its_type_and_preceding_invoice()
    {
        const string creditNote =
            """
            <?xml version="1.0" encoding="UTF-8"?>
            <CreditNote xmlns="urn:oasis:names:specification:ubl:schema:xsd:CreditNote-2"
                        xmlns:cac="urn:oasis:names:specification:ubl:schema:xsd:CommonAggregateComponents-2"
                        xmlns:cbc="urn:oasis:names:specification:ubl:schema:xsd:CommonBasicComponents-2">
              <cbc:ID>CN-UBL-1</cbc:ID>
              <cbc:CreditNoteTypeCode>381</cbc:CreditNoteTypeCode>
              <cbc:IssueDate>2026-12-04</cbc:IssueDate>
              <cbc:DocumentCurrencyCode>EUR</cbc:DocumentCurrencyCode>
              <cac:BillingReference>
                <cac:InvoiceDocumentReference>
                  <cbc:ID>UBL-2026-7</cbc:ID>
                </cac:InvoiceDocumentReference>
              </cac:BillingReference>
              <cac:AccountingSupplierParty>
                <cac:Party><cac:PartyName><cbc:Name>Lieferant AG</cbc:Name></cac:PartyName></cac:Party>
              </cac:AccountingSupplierParty>
              <cac:AccountingCustomerParty>
                <cac:Party><cac:PartyName><cbc:Name>Kunde GmbH</cbc:Name></cac:PartyName></cac:Party>
              </cac:AccountingCustomerParty>
              <cac:LegalMonetaryTotal>
                <cbc:TaxExclusiveAmount>-100.00</cbc:TaxExclusiveAmount>
                <cbc:TaxInclusiveAmount>-119.00</cbc:TaxInclusiveAmount>
              </cac:LegalMonetaryTotal>
            </CreditNote>
            """;

        var invoice = EInvoiceExtractor.ParseXml(Encoding.UTF8.GetBytes(creditNote));

        Assert.NotNull(invoice);
        Assert.Equal("CN-UBL-1", invoice.InvoiceNumber);
        Assert.Equal("381", invoice.DocumentTypeCode);
        Assert.Equal("UBL-2026-7", invoice.PrecedingInvoice);
        Assert.Equal("Lieferant AG", invoice.Seller);
        Assert.Equal("Kunde GmbH", invoice.Buyer);
        Assert.Equal(-119.00m, invoice.GrossTotal);
    }

    [Fact]
    public void A_MINIMUM_profile_invoice_reads_its_number_and_leaves_the_rest_null()
    {
        // MINIMUM carries BT-1 and little else; every absent part is null (which the classifier reads as
        // "leave the field"), never an exception.
        const string minimum =
            """
            <rsm:CrossIndustryInvoice
                xmlns:rsm="urn:un:unece:uncefact:data:standard:CrossIndustryInvoice:100"
                xmlns:ram="urn:un:unece:uncefact:data:standard:ReusableAggregateBusinessInformationEntity:100">
              <rsm:ExchangedDocument><ram:ID>MIN-1</ram:ID></rsm:ExchangedDocument>
            </rsm:CrossIndustryInvoice>
            """;

        var invoice = EInvoiceExtractor.ParseXml(Encoding.UTF8.GetBytes(minimum));

        Assert.NotNull(invoice);
        Assert.Equal("MIN-1", invoice.InvoiceNumber);
        Assert.Null(invoice.IssueDate);
        Assert.Null(invoice.DueDate);
        Assert.Null(invoice.Seller);
        Assert.Null(invoice.Currency);
        Assert.Null(invoice.GrossTotal);
        Assert.Null(invoice.PaymentReference);
        Assert.Null(invoice.TaxGroups);
    }

    [Fact]
    public void Tax_groups_are_serialized_from_the_typed_list_into_the_invoice_field()
    {
        var invoice = EInvoiceExtractor.ParseXml(Encoding.UTF8.GetBytes(CiiInvoice));
        Assert.NotNull(invoice);

        var values = InvoiceClassifier.ValuesOf(invoice);
        var json = values[Alcifra.Domain.Masks.WellKnownMaskIds.InvoiceFields.TaxGroups];
        Assert.NotNull(json);
        using var parsed = System.Text.Json.JsonDocument.Parse(json);
        var group = Assert.Single(parsed.RootElement.EnumerateArray());
        Assert.Equal("S", group.GetProperty("categoryCode").GetString());
        Assert.Equal(19.00m, group.GetProperty("rate").GetDecimal());
        Assert.Equal(1000.00m, group.GetProperty("basisAmount").GetDecimal());
        Assert.Equal(190.00m, group.GetProperty("taxAmount").GetDecimal());
    }

    [Fact]
    public void An_ISO_dated_CII_issue_date_reads_too()
    {
        // A producer writing the ISO spelling rather than format 102 still classifies — the reader tries the
        // format the attribute declares, then ISO, then anything parseable.
        const string iso =
            """
            <CrossIndustryInvoice xmlns:ram="urn:x">
              <ram:ExchangedDocument>
                <ram:IssueDateTime><ram:DateTimeString format="102">2026-12-05</ram:DateTimeString></ram:IssueDateTime>
              </ram:ExchangedDocument>
            </CrossIndustryInvoice>
            """;

        Assert.Equal(new DateOnly(2026, 12, 5), EInvoiceExtractor.ParseXml(Encoding.UTF8.GetBytes(iso))?.IssueDate);
    }

    [Theory]
    [InlineData("<rsm:CrossIndustryInvoice")] // truncated: not well-formed
    [InlineData("<note>just a note</note>")] // well-formed, but not an invoice dialect
    [InlineData("")] // empty
    public void Anything_that_is_not_a_readable_invoice_is_null(string xml) =>
        Assert.Null(EInvoiceExtractor.ParseXml(Encoding.UTF8.GetBytes(xml)));

    [Fact]
    public async Task A_non_invoice_extension_is_not_read_at_all()
    {
        using var content = new MemoryStream(Encoding.UTF8.GetBytes(CiiInvoice));
        Assert.Null(await EInvoiceExtractor.ExtractAsync(content, ".txt", CancellationToken.None));
    }

    [Fact]
    public async Task A_pdf_whose_embedded_Factur_X_reads_is_classified()
    {
        var pdf = PdfWithEmbeddedFile("factur-x.xml", CiiInvoice);
        using var content = new MemoryStream(pdf);

        var invoice = await EInvoiceExtractor.ExtractAsync(content, ".pdf", CancellationToken.None);

        Assert.NotNull(invoice);
        Assert.Equal("RE-2026-0042", invoice.InvoiceNumber);
        Assert.Equal(1190.00m, invoice.GrossTotal);
    }

    [Fact]
    public async Task A_re_named_attachment_still_classifies()
    {
        // Some exporters write a name of their own; the standard name is tried first, any other XML after it.
        var pdf = PdfWithEmbeddedFile("invoice-data.xml", UblInvoice);
        using var content = new MemoryStream(pdf);

        Assert.Equal("UBL-2026-7", (await EInvoiceExtractor.ExtractAsync(content, ".pdf", CancellationToken.None))?.InvoiceNumber);
    }

    [Fact]
    public async Task A_pdf_without_an_attachment_is_null()
    {
        using var content = new MemoryStream(PdfWithEmbeddedFile(fileName: null, xml: string.Empty));
        Assert.Null(await EInvoiceExtractor.ExtractAsync(content, ".pdf", CancellationToken.None));
    }

    [Fact]
    public async Task Bytes_that_are_not_a_pdf_are_null_rather_than_an_error()
    {
        using var content = new MemoryStream(Encoding.UTF8.GetBytes("this is not a pdf"));
        Assert.Null(await EInvoiceExtractor.ExtractAsync(content, ".pdf", CancellationToken.None));
    }

    /// <summary>
    /// A minimal PDF whose catalog names ONE embedded file — assembled by hand because PdfPig reads embedded
    /// files but cannot write them (ADR 1168). Offsets are recorded as the objects are written, which is what
    /// keeps the xref honest; the file has no page content, and none is needed.
    /// </summary>
    private static byte[] PdfWithEmbeddedFile(string? fileName, string xml)
    {
        using var stream = new MemoryStream();
        var offsets = new List<long>();

        void Write(string text) => stream.Write(Encoding.ASCII.GetBytes(text));

        void Object(int number, string body)
        {
            offsets.Add(stream.Position);
            Write($"{number} 0 obj\n{body}\nendobj\n");
        }

        Write("%PDF-1.7\n");
        Object(1, fileName is null
            ? "<</Type /Catalog /Pages 2 0 R>>"
            : $"<</Type /Catalog /Pages 2 0 R /Names << /EmbeddedFiles << /Names [({fileName}) 4 0 R] >> >> >>");
        Object(2, "<</Type /Pages /Kids [3 0 R] /Count 1>>");
        Object(3, "<</Type /Page /Parent 2 0 R /MediaBox [0 0 595 842]>>");
        if (fileName is not null)
        {
            Object(4, $"<</Type /Filespec /F ({fileName}) /UF ({fileName}) /EF << /F 5 0 R /UF 5 0 R >> >>");

            var data = Encoding.UTF8.GetBytes(xml);
            offsets.Add(stream.Position);
            Write($"5 0 obj\n<</Type /EmbeddedFile /Subtype /text#2Fxml /Length {data.Length}>>\nstream\n");
            stream.Write(data);
            Write("\nendstream\nendobj\n");
        }

        var xref = stream.Position;
        Write($"xref\n0 {offsets.Count + 1}\n0000000000 65535 f \n");
        foreach (var offset in offsets)
        {
            Write($"{offset:D10} 00000 n \n");
        }

        Write($"trailer\n<</Size {offsets.Count + 1} /Root 1 0 R>>\nstartxref\n{xref}\n%%EOF\n");
        return stream.ToArray();
    }
}
