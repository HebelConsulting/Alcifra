using System.Globalization;
using System.Xml.Linq;
using UglyToad.PdfPig;

namespace Alcifra.Api.Documents;

/// <summary>One tax-rate group of an e-invoice's header tax breakdown (EN 16931 BG-23): category, rate, basis and
/// tax amount. The DATEV export books one row per group (#2828).</summary>
public sealed record ExtractedTaxGroup(
    string? CategoryCode,
    decimal? Rate,
    decimal? BasisAmount,
    decimal? TaxAmount);

/// <summary>The invoice values the core reads from an e-invoice's own content (#2810, ADR 1168). Every member is
/// nullable: the MINIMUM profile carries far less than COMFORT, and a missing value means "leave the field".</summary>
public sealed record ExtractedEInvoice(
    string? InvoiceNumber,
    DateOnly? IssueDate,
    DateOnly? DueDate,
    string? Seller,
    string? SellerVatId,
    string? Buyer,
    string? BuyerVatId,
    string? Currency,
    decimal? NetTotal,
    decimal? TaxTotal,
    decimal? GrossTotal,
    string? PaymentReference,
    string? DocumentTypeCode = null,
    string? PrecedingInvoice = null,
    string? SellerTaxNumber = null,
    string? BuyerTaxNumber = null,
    IReadOnlyList<ExtractedTaxGroup>? TaxGroups = null);

/// <summary>
/// Reads the basic invoice metadata out of a ZUGFeRD/Factur-X PDF-A-3 (CII embedded), or a bare XRechnung XML
/// (CII or UBL) — the extractor behind <see cref="InvoiceClassifier"/>.
/// </summary>
/// <remarks>
/// <para>
/// <b>Local names, not namespace URIs.</b> The same dialect family ships under several namespace revisions
/// (CII :100 across ZUGFeRD 2.x, the UBL families in XRechnung), and a URI-exact reader rejects yesterday's
/// file for being spelled with today's namespace. Structure is what identifies a value here; the root element
/// identifies the dialect.
/// </para>
/// <para>
/// <b>Best-effort by contract</b> (#2810): anything unreadable returns null and the caller leaves the document
/// exactly as it was. A malformed invoice must never fail a filing.
/// </para>
/// </remarks>
public static class EInvoiceExtractor
{
    /// <summary>The standard attachment names of an embedded invoice, any case (ZUGFeRD 2.x, Factur-X).</summary>
    private static readonly string[] EmbeddedInvoiceNames =
    [
        "factur-x.xml", "zugferd-invoice.xml", "xrechnung.xml", "cii.xml", "ubl.xml",
    ];

    // The embedded XML is an invoice's own content: small by nature (kilobytes), bounded here anyway so a
    // crafted PDF cannot make classification read a giant part.
    private const int MaxEmbeddedBytes = 8 * 1024 * 1024;

    /// <summary>The extracted values from <paramref name="content"/>, or null when it holds no readable invoice.</summary>
    /// <param name="content">The version's bytes. A PDF is opened with PdfPig; a bare XML is read directly.</param>
    /// <param name="extension">The version's extension (<c>.pdf</c> or <c>.xml</c>); anything else is not ours.</param>
    public static async Task<ExtractedEInvoice?> ExtractAsync(Stream content, string extension, CancellationToken cancellationToken)
    {
        try
        {
            switch (extension.ToLowerInvariant())
            {
                case ".xml":
                    return await ReadBoundedAsync(content, cancellationToken).ConfigureAwait(false) is { } xml
                        ? ParseXml(xml)
                        : null;
                case ".pdf":
                    var bytes = await ReadBoundedAsync(content, cancellationToken);
                    if (bytes is null)
                    {
                        return null;
                    }

                    return ExtractFromPdf(bytes);
                default:
                    return null;
            }
        }
        catch (Exception)
        {
            // An unreadable file is the caller's ordinary "not an invoice": the classifier logs the document.
            return null;
        }
    }

    private static ExtractedEInvoice? ExtractFromPdf(byte[] pdfBytes)
    {
        using var pdf = PdfDocument.Open(pdfBytes);
        // The embedded-file reader hangs off PdfDocument.Advanced (PdfPig 0.1.16) — it is the /Names tree walk,
        // not the page content API, hence its own door.
        if (!pdf.Advanced.TryGetEmbeddedFiles(out var files) || files is null)
        {
            return null;
        }

        // The standard name first — what every conforming producer writes — then any other XML, so a re-named
        // attachment (some exporters do) still classifies. Bounded: the first parse that yields an invoice wins.
        var candidates = files
            .Where(f => (f.Name ?? string.Empty).EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
            .OrderBy(f => Array.FindIndex(EmbeddedInvoiceNames, n => string.Equals(n, f.Name, StringComparison.OrdinalIgnoreCase)))
            .Take(4);
        foreach (var file in candidates)
        {
            var data = file.Memory;
            if (data is { Length: > 0 and <= MaxEmbeddedBytes } && ParseXml(data.ToArray()) is { } extracted)
            {
                return extracted;
            }
        }

        return null;
    }

    private static async Task<byte[]?> ReadBoundedAsync(Stream stream, CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[64 * 1024];
        int read;
        while ((read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > MaxEmbeddedBytes)
            {
                return null; // not an invoice; do not read unbounded content in a classifier
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    /// <summary>The invoice values of one XML document (CII or UBL), or null when the root is neither.</summary>
    public static ExtractedEInvoice? ParseXml(byte[] xml)
    {
        // Untrusted, external content: parsed through SafeXml, which refuses DTDs and external entities
        // EXPLICITLY rather than by framework default (#847, A03) — and answers null for malformed XML.
        if (Alcifra.Application.Security.SafeXml.ParseDocument(xml)?.Root is not { } root)
        {
            return null;
        }

        return root.Name.LocalName switch
        {
            "CrossIndustryInvoice" => ParseCii(root),
            // UBL spells a credit note as a CreditNote root with the same EN 16931 structure.
            "Invoice" or "CreditNote" => ParseUbl(root),
            _ => null,
        };
    }

    // ZUGFeRD/Factur-X CII. The structural paths are the EN 16931 mappings every profile shares; a profile's
    // absent parts simply yield nulls.
    private static ExtractedEInvoice ParseCii(XElement root)
    {
        var exchanged = Descendant(root, "ExchangedDocument");
        var settlement = Descendant(root, "ApplicableHeaderTradeSettlement");
        var summation = settlement is null ? null : Descendant(settlement, "SpecifiedTradeSettlementHeaderMonetarySummation");
        var agreement = Descendant(root, "ApplicableHeaderTradeAgreement");
        var seller = agreement is null ? null : Descendant(agreement, "SellerTradeParty");
        var buyer = agreement is null ? null : Descendant(agreement, "BuyerTradeParty");

        return new ExtractedEInvoice(
            InvoiceNumber: Text(exchanged, "ID"),
            IssueDate: Date(Descendant(exchanged, "IssueDateTime")),
            // D16B spells the payment terms "SpecifiedTradePaymentTerms" (HeaderTradeSettlementType) — the
            // schema-validation fixture caught the first draft's "Applicable…", which no conforming file carries.
            DueDate: Date(Descendant(Descendant(settlement, "SpecifiedTradePaymentTerms"), "DueDateDateTime")),
            Seller: PartyName(seller),
            SellerVatId: VatId(seller),
            SellerTaxNumber: TaxNumber(seller),
            Buyer: PartyName(buyer),
            BuyerVatId: VatId(buyer),
            BuyerTaxNumber: TaxNumber(buyer),
            Currency: Text(settlement, "InvoiceCurrencyCode"),
            NetTotal: Number(summation, "TaxBasisTotalAmount"),
            TaxTotal: Number(summation, "TaxTotalAmount"),
            GrossTotal: Number(summation, "GrandTotalAmount"),
            // BT-83 sits on the settlement itself (HeaderTradeSettlementType), BEFORE InvoiceCurrencyCode.
            PaymentReference: Text(settlement, "PaymentReference"),
            // UNCL1001 document type (380 invoice, 381 credit note, 384 corrected invoice …).
            DocumentTypeCode: Text(exchanged, "TypeCode"),
            PrecedingInvoice: ReferencedInvoice(
                Descendant(settlement, "InvoiceReferencedDocument") ?? Descendant(root, "InvoiceReferencedDocument")),
            TaxGroups: ParseCiiTaxGroups(settlement));
    }

    // EN 16931 BG-23: the header tax breakdown, one ApplicableTradeTax per rate group. Only VAT groups are kept;
    // a group without any amount/rate is ignored rather than stored as an empty shell.
    private static IReadOnlyList<ExtractedTaxGroup>? ParseCiiTaxGroups(XElement? settlement)
    {
        if (settlement is null)
        {
            return null;
        }

        var groups = new List<ExtractedTaxGroup>();
        foreach (var tax in settlement.Descendants().Where(e => e.Name.LocalName == "ApplicableTradeTax"))
        {
            var typeCode = Text(tax, "TypeCode");
            if (typeCode is not null && !string.Equals(typeCode, "VAT", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var group = new ExtractedTaxGroup(
                Text(tax, "CategoryCode"),
                Number(tax, "RateApplicablePercent"),
                Number(tax, "BasisAmount"),
                Number(tax, "CalculatedAmount"));
            if (group.Rate is not null || group.BasisAmount is not null || group.TaxAmount is not null)
            {
                groups.Add(group);
            }
        }

        return groups.Count > 0 ? groups : null;
    }

    // UBL (XRechnung and the UBL family of Factur-X 1.x-era producers).
    private static ExtractedEInvoice ParseUbl(XElement root)
    {
        var supplier = Descendant(Descendant(root, "AccountingSupplierParty"), "Party");
        var customer = Descendant(Descendant(root, "AccountingCustomerParty"), "Party");
        var totals = Descendant(root, "LegalMonetaryTotal");

        return new ExtractedEInvoice(
            InvoiceNumber: Text(root, "ID"),
            IssueDate: DateOnlyText(root, "IssueDate"),
            DueDate: DateOnlyText(root, "DueDate"),
            Seller: UblPartyName(supplier),
            SellerVatId: UblVatId(supplier),
            SellerTaxNumber: UblTaxNumber(supplier),
            Buyer: UblPartyName(customer),
            BuyerVatId: UblVatId(customer),
            BuyerTaxNumber: UblTaxNumber(customer),
            Currency: Text(root, "DocumentCurrencyCode"),
            NetTotal: Number(totals, "TaxExclusiveAmount"),
            TaxTotal: Number(Descendant(root, "TaxTotal"), "TaxAmount"),
            GrossTotal: Number(totals, "TaxInclusiveAmount"),
            PaymentReference: Text(Descendant(root, "PaymentMeans"), "PaymentID"),
            DocumentTypeCode: Text(root, "InvoiceTypeCode") ?? Text(root, "CreditNoteTypeCode") ?? Text(root, "TypeCode"),
            PrecedingInvoice: UblPrecedingInvoice(root),
            TaxGroups: ParseUblTaxGroups(root));
    }

    // UBL's BG-23: TaxTotal/TaxSubtotal carries the basis and tax; the category (with Percent) is under
    // TaxCategory. Some producers put Percent directly on TaxSubtotal, so that is accepted as the fallback.
    private static IReadOnlyList<ExtractedTaxGroup>? ParseUblTaxGroups(XElement root)
    {
        var groups = new List<ExtractedTaxGroup>();
        foreach (var subtotal in root.Descendants().Where(e => e.Name.LocalName == "TaxSubtotal"))
        {
            var category = Descendant(subtotal, "TaxCategory");
            var group = new ExtractedTaxGroup(
                Text(category, "ID"),
                Number(category, "Percent") ?? Number(subtotal, "Percent"),
                Number(subtotal, "TaxableAmount"),
                Number(subtotal, "TaxAmount"));
            if (group.Rate is not null || group.BasisAmount is not null || group.TaxAmount is not null)
            {
                groups.Add(group);
            }
        }

        return groups.Count > 0 ? groups : null;
    }

    // The preceding invoice number of a CII reference (BT-25) — IssuerAssignedID, with ID as the fallback some
    // producers spell it.
    private static string? ReferencedInvoice(XElement? reference) =>
        Text(reference, "IssuerAssignedID") ?? Text(reference, "ID");

    // UBL carries the preceding invoice under BillingReference/InvoiceDocumentReference/ID (a corrected credit note
    // may name a CreditNoteDocumentReference instead).
    private static string? UblPrecedingInvoice(XElement root)
    {
        if (Descendant(root, "BillingReference") is not { } reference)
        {
            return null;
        }

        return Text(Descendant(reference, "InvoiceDocumentReference"), "ID")
            ?? Text(Descendant(reference, "CreditNoteDocumentReference"), "ID")
            ?? Text(Descendant(reference, "DocumentReference"), "ID")
            ?? Text(reference, "ID");
    }

    // ---- small readers, all local-name based ---------------------------------------------------------------

    private static XElement? Descendant(XElement? parent, string localName) =>
        parent?.Descendants().FirstOrDefault(e => e.Name.LocalName == localName);

    private static string? Text(XElement? parent, string localName) =>
        Descendant(parent, localName)?.Value.Trim() is { Length: > 0 } value ? value : null;

    private static DateOnly? DateOnlyText(XElement? parent, string localName)
    {
        var text = Text(parent, localName);
        return DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var iso) ? iso : null;
    }

    // CII dates live in a DateTimeString whose @format says how to read it: 102 = yyyyMMdd (the EN 16931 norm),
    // otherwise ISO-8601 is tried so a producer writing 20261214T000000 passes too.
    private static DateOnly? Date(XElement? dateNode)
    {
        var value = Descendant(dateNode, "DateTimeString");
        if (value?.Value.Trim() is not { Length: > 0 } text)
        {
            return null;
        }

        var format = value.Attribute("format")?.Value;
        if (format == "102" && DateOnly.TryParseExact(text, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var compact))
        {
            return compact;
        }

        return DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var iso)
            ? iso
            : DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var any)
                ? DateOnly.FromDateTime(any)
                : null;
    }

    private static decimal? Number(XElement? parent, string localName) =>
        Text(parent, localName) is { } text
        && decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out var value)
            ? value
            : null;

    private static string? PartyName(XElement? party) =>
        Text(party, "Name")
        ?? Text(Descendant(party, "SpecifiedLegalOrganization"), "TradingBusinessName");

    // The VAT id is the tax registration whose scheme says VA (VAT); other registrations (tax numbers, IDs) are
    // not written into the VAT field.
    private static string? VatId(XElement? party) =>
        Descendant(party, "SpecifiedTaxRegistration") is null
            ? null
            : party!.Descendants().Where(e => e.Name.LocalName == "SpecifiedTaxRegistration")
                .Select(registration => Descendant(registration, "ID"))
                .FirstOrDefault(id => id is not null && string.Equals(id.Attribute("schemeID")?.Value, "VA", StringComparison.OrdinalIgnoreCase))
                ?.Value.Trim() is { Length: > 0 } value
                ? value
                : null;

    // CII's non-VAT tax registration (Steuernummer): schemeID FC, kept apart from the VAT id.
    private static string? TaxNumber(XElement? party) =>
        Descendant(party, "SpecifiedTaxRegistration") is null
            ? null
            : party!.Descendants().Where(e => e.Name.LocalName == "SpecifiedTaxRegistration")
                .Select(registration => Descendant(registration, "ID"))
                .FirstOrDefault(id => id is not null && string.Equals(id.Attribute("schemeID")?.Value, "FC", StringComparison.OrdinalIgnoreCase))
                ?.Value.Trim() is { Length: > 0 } value
                ? value
                : null;

    private static string? UblPartyName(XElement? party) =>
        Text(Descendant(party, "PartyName"), "Name") ?? Text(party, "Name");

    private static string? UblVatId(XElement? party) =>
        UblTaxSchemeCompanyId(party, "VAT", "VA")
        ?? UblPartyTaxSchemes(party).Select(scheme => Text(scheme, "CompanyID")).FirstOrDefault(v => v is not null);

    // UBL carries the scheme in cac:TaxScheme/cbc:ID ("VAT", "FC"); a party with no TaxScheme keeps the old first-id read.
    private static string? UblTaxNumber(XElement? party) => UblTaxSchemeCompanyId(party, "FC");

    private static IEnumerable<XElement> UblPartyTaxSchemes(XElement? party) =>
        party?.Descendants().Where(e => e.Name.LocalName == "PartyTaxScheme") ?? [];

    private static string? UblTaxSchemeCompanyId(XElement? party, params string[] schemeIds) =>
        UblPartyTaxSchemes(party)
            .Where(scheme => schemeIds.Any(id => string.Equals(
                Text(Descendant(scheme, "TaxScheme"), "ID"), id, StringComparison.OrdinalIgnoreCase)))
            .Select(scheme => Text(scheme, "CompanyID"))
            .FirstOrDefault(value => value is not null);
}
