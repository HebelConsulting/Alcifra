using System.Net.Http.Json;
using System.Text;
using Alcifra.Domain.Masks;
using static Alcifra.Domain.Masks.WellKnownMaskIds;

namespace Alcifra.EndToEndTests;

// An e-invoice classifies itself on finalisation and carries its basic metadata as index data (#2810,
// ADR 1168): a bare CII/UBL XML (XRechnung) or a ZUGFeRD/Factur-X PDF is detected, the well-known
// "Electronic invoice" mask is assigned — only while the document is unclassified — and EVERY version
// refreshes the extracted values.
//
// The refresh follows the owner's decision (2026-12-14): a new version REPLACES the extracted values, a
// person's edit included. That silent overwrite is exactly why each value records who wrote it (#2810,
// ADR 1169) and why the panes warn on an edited one — the assertions below pin both halves, so neither the
// policy nor the provenance can drift apart from the badge's promise.
[Collection(E2ECollection.Name)]
[Trait("Area", "e2e-1")]
public class InvoiceClassificationTests
{
    private readonly E2EApiFactory _factory;

    public InvoiceClassificationTests(E2EApiFactory factory) => _factory = factory;

    [Fact]
    public async Task An_xrechnung_classifies_itself_and_carries_its_values()
    {
        using var api = await AdminAsync();
        var repoId = await RepoAsync(api);

        var docId = await FileXmlAsync(api, repoId, parentId: null,
            InvoiceXml("RE-2026-0042", "Muster Handel GmbH", "1190.00", "2026-12-01"));

        Assert.Equal("Electronic invoice", await MaskNameAsync(api, docId));
        Assert.Equal("RE-2026-0042", await FieldAsync(api, docId, InvoiceFields.InvoiceNumber));
        Assert.Equal("Muster Handel GmbH", await FieldAsync(api, docId, InvoiceFields.Seller));
        Assert.Equal("1190.00", await FieldAsync(api, docId, InvoiceFields.GrossTotal));
        Assert.Equal("2026-12-01", await FieldAsync(api, docId, InvoiceFields.IssueDate));

        // Read from the document's own content — a new version will refresh it (ADR 1169).
        Assert.Equal(["extracted"], await OriginsAsync(api, docId, InvoiceFields.InvoiceNumber));
    }

    [Fact]
    public async Task A_new_version_re_extracts_the_values()
    {
        // The assertions are the NEW values, not their presence: asserting that an invoice number exists
        // cannot see the WRONG number, which is the defect the e-mail refresh test (#1466) was written for.
        using var api = await AdminAsync();
        var repoId = await RepoAsync(api);

        var docId = await FileXmlAsync(api, repoId, parentId: null,
            InvoiceXml("RE-FIRST", "Erster Lieferant GmbH", "1190.00", "2026-12-01"));
        Assert.Equal("RE-FIRST", await FieldAsync(api, docId, InvoiceFields.InvoiceNumber));

        await FileXmlAsync(api, repoId, parentId: docId,
            InvoiceXml("RE-SECOND", "Zweiter Lieferant GmbH", "2380.00", "2026-12-02"));

        Assert.Equal("RE-SECOND", await FieldAsync(api, docId, InvoiceFields.InvoiceNumber));
        Assert.Equal("Zweiter Lieferant GmbH", await FieldAsync(api, docId, InvoiceFields.Seller));
        Assert.Equal("2380.00", await FieldAsync(api, docId, InvoiceFields.GrossTotal));
        Assert.Equal("2026-12-02", await FieldAsync(api, docId, InvoiceFields.IssueDate));
    }

    [Fact]
    public async Task An_edit_by_a_person_is_marked_edited_and_the_next_version_overwrites_it()
    {
        using var api = await AdminAsync();
        var repoId = await RepoAsync(api);

        var docId = await FileXmlAsync(api, repoId, parentId: null,
            InvoiceXml("RE-A", "Muster Handel GmbH", "1190.00", "2026-12-01"));

        var fieldId = await FieldIdAsync(api, InvoiceFields.InvoiceNumber);
        await TestJson.Put(api, $"/api/documents/{docId}/index-data",
            new { fields = new[] { new { fieldDefinitionId = fieldId, values = new[] { "KORRIGIERT-77" } } } });

        Assert.Equal("KORRIGIERT-77", await FieldAsync(api, docId, InvoiceFields.InvoiceNumber));
        Assert.Equal(["edited"], await OriginsAsync(api, docId, InvoiceFields.InvoiceNumber));

        // The accepted policy: the refresh REPLACES the field it owns, the edit included — the badge's
        // warning, made true. Provenance returns to "extracted" with the refreshed value.
        await FileXmlAsync(api, repoId, parentId: docId,
            InvoiceXml("RE-B", "Muster Handel GmbH", "1190.00", "2026-12-01"));

        Assert.Equal("RE-B", await FieldAsync(api, docId, InvoiceFields.InvoiceNumber));
        Assert.Equal(["extracted"], await OriginsAsync(api, docId, InvoiceFields.InvoiceNumber));
    }

    [Fact]
    public async Task A_value_the_new_version_lacks_does_not_linger()
    {
        // The half a plain re-write misses: the refresh REPLACES what the extractor owns, so a due date
        // dropped between versions is gone rather than left behind — two versions' values never accumulate
        // on one document (the e-mail refresh's #1466 lesson).
        using var api = await AdminAsync();
        var repoId = await RepoAsync(api);

        var docId = await FileXmlAsync(api, repoId, parentId: null,
            InvoiceXml("RE-L1", "Muster Handel GmbH", "1190.00", "2026-12-01", dueDate: "2026-12-31"));
        Assert.Equal("2026-12-31", await FieldAsync(api, docId, InvoiceFields.DueDate));

        await FileXmlAsync(api, repoId, parentId: docId,
            InvoiceXml("RE-L2", "Muster Handel GmbH", "1190.00", "2026-12-01"));

        Assert.Null(await FieldAsync(api, docId, InvoiceFields.DueDate));
    }

    [Fact]
    public async Task Editing_one_extracted_field_marks_only_it_edited_and_the_embedded_text_turns_it_extracted_again()
    {
        // #2817: the metadata save replaces every FieldValue row, so the badge must be recomputed rather than reset.
        // Unchanged fields keep their origin; an e-invoice field is "extracted" again exactly when its value equals
        // the extractor's reading of the current version verbatim — a reformatted spelling stays "edited".
        using var api = await AdminAsync();
        var repoId = await RepoAsync(api);

        var docId = await FileXmlAsync(api, repoId, parentId: null,
            InvoiceXml("RE-A", "Muster Handel GmbH", "1190.00", "2026-12-01"));
        Assert.Equal(["extracted"], await OriginsAsync(api, docId, InvoiceFields.InvoiceNumber));
        Assert.Equal(["extracted"], await OriginsAsync(api, docId, InvoiceFields.Seller));
        Assert.Equal(["extracted"], await OriginsAsync(api, docId, InvoiceFields.GrossTotal));

        // ONE field edited: only it turns orange; every untouched field stays green.
        await PutFieldsAsync(api, docId, new Dictionary<string, string?> { [InvoiceFields.InvoiceNumber] = "KORRIGIERT-77" });
        Assert.Equal(["edited"], await OriginsAsync(api, docId, InvoiceFields.InvoiceNumber));
        Assert.Equal(["extracted"], await OriginsAsync(api, docId, InvoiceFields.Seller));
        Assert.Equal(["extracted"], await OriginsAsync(api, docId, InvoiceFields.GrossTotal));
        Assert.Equal(["extracted"], await OriginsAsync(api, docId, InvoiceFields.IssueDate));

        // A second field edited: the first edit is unchanged and KEEPS its orange badge.
        await PutFieldsAsync(api, docId, new Dictionary<string, string?> { [InvoiceFields.Seller] = "Andere GmbH" });
        Assert.Equal(["edited"], await OriginsAsync(api, docId, InvoiceFields.InvoiceNumber));
        Assert.Equal(["edited"], await OriginsAsync(api, docId, InvoiceFields.Seller));

        // Back to the exact embedded text: green again — and the other edited field stays orange.
        await PutFieldsAsync(api, docId, new Dictionary<string, string?>
        {
            [InvoiceFields.InvoiceNumber] = "RE-A",
            [InvoiceFields.Seller] = "Andere GmbH",
        });
        Assert.Equal(["extracted"], await OriginsAsync(api, docId, InvoiceFields.InvoiceNumber));
        Assert.Equal(["edited"], await OriginsAsync(api, docId, InvoiceFields.Seller));

        // A re-formatted decimal is NOT the embedded text: stays orange; the exact spelling turns it green again.
        await PutFieldsAsync(api, docId, new Dictionary<string, string?>
        {
            [InvoiceFields.InvoiceNumber] = "RE-A",
            [InvoiceFields.Seller] = "Muster Handel GmbH",
        });
        Assert.Equal(["extracted"], await OriginsAsync(api, docId, InvoiceFields.Seller));

        await PutFieldsAsync(api, docId, new Dictionary<string, string?> { [InvoiceFields.GrossTotal] = "1190.0" });
        Assert.Equal(["edited"], await OriginsAsync(api, docId, InvoiceFields.GrossTotal));
        Assert.Equal(["extracted"], await OriginsAsync(api, docId, InvoiceFields.InvoiceNumber));

        await PutFieldsAsync(api, docId, new Dictionary<string, string?> { [InvoiceFields.GrossTotal] = "1190.00" });
        Assert.Equal(["extracted"], await OriginsAsync(api, docId, InvoiceFields.GrossTotal));

        // The same holds for a date: another spelling is a divergence; the ISO reading is the embedded one.
        await PutFieldsAsync(api, docId, new Dictionary<string, string?> { [InvoiceFields.IssueDate] = "1.12.2026" });
        Assert.Equal(["edited"], await OriginsAsync(api, docId, InvoiceFields.IssueDate));
        await PutFieldsAsync(api, docId, new Dictionary<string, string?> { [InvoiceFields.IssueDate] = "2026-12-01" });
        Assert.Equal(["extracted"], await OriginsAsync(api, docId, InvoiceFields.IssueDate));
    }

    [Fact]
    public async Task A_manually_entered_issue_date_where_the_invoice_has_none_carries_no_badge()
    {
        // #2826, ADR 1176: the extractor read NOTHING for Issue date, so the value a person types overwrites nothing
        // and carries NO green/orange badge (neutral); the extracted fields beside it keep theirs.
        using var api = await AdminAsync();
        var repoId = await RepoAsync(api);

        var docId = await FileXmlAsync(api, repoId, parentId: null,
            InvoiceXml("RE-NODATE", "Muster Handel GmbH", "1190.00", issueDate: null));
        Assert.Null(await FieldAsync(api, docId, InvoiceFields.IssueDate));

        await PutFieldsAsync(api, docId, new Dictionary<string, string?> { [InvoiceFields.IssueDate] = "2026-12-01" });

        Assert.Equal("2026-12-01", await FieldAsync(api, docId, InvoiceFields.IssueDate));
        Assert.Equal(new List<string?> { null }, await OriginsAsync(api, docId, InvoiceFields.IssueDate));
        Assert.Equal(["extracted"], await OriginsAsync(api, docId, InvoiceFields.InvoiceNumber));
    }

    [Fact]
    public async Task An_edited_value_keeps_the_embedded_reading_beside_it_for_the_tooltip()
    {
        // ADR 1183: the orange badge's tooltip names what a new version will overwrite the edit with. Only an EDITED
        // e-invoice value carries the reading; an extracted one carries none (it IS the reading).
        using var api = await AdminAsync();
        var repoId = await RepoAsync(api);

        var docId = await FileXmlAsync(api, repoId, parentId: null,
            InvoiceXml("RE-EMBED", "Muster Handel GmbH", "1190.00", "2026-12-01"));
        Assert.Equal(new List<string?> { null }, await MachineValuesAsync(api, docId, InvoiceFields.InvoiceNumber));

        await PutFieldsAsync(api, docId, new Dictionary<string, string?> { [InvoiceFields.InvoiceNumber] = "KORRIGIERT-77" });
        Assert.Equal(["edited"], await OriginsAsync(api, docId, InvoiceFields.InvoiceNumber));
        Assert.Equal(["RE-EMBED"], await MachineValuesAsync(api, docId, InvoiceFields.InvoiceNumber));
        Assert.Equal(new List<string?> { null }, await MachineValuesAsync(api, docId, InvoiceFields.Seller));

        // An unchanged edited field keeps its reading on the next save.
        await PutFieldsAsync(api, docId, new Dictionary<string, string?> { [InvoiceFields.Seller] = "Andere GmbH" });
        Assert.Equal(["RE-EMBED"], await MachineValuesAsync(api, docId, InvoiceFields.InvoiceNumber));
        Assert.Equal(["Muster Handel GmbH"], await MachineValuesAsync(api, docId, InvoiceFields.Seller));

        // Back to the embedded text: extracted again, and nothing is left to overwrite.
        await PutFieldsAsync(api, docId, new Dictionary<string, string?>
        {
            [InvoiceFields.InvoiceNumber] = "RE-EMBED",
            [InvoiceFields.Seller] = "Muster Handel GmbH",
        });
        Assert.Equal(new List<string?> { null }, await MachineValuesAsync(api, docId, InvoiceFields.InvoiceNumber));
        Assert.Equal(new List<string?> { null }, await MachineValuesAsync(api, docId, InvoiceFields.Seller));

        // A re-formatted spelling keeps the reading it diverged from.
        await PutFieldsAsync(api, docId, new Dictionary<string, string?> { [InvoiceFields.GrossTotal] = "1190.0" });
        Assert.Equal(["edited"], await OriginsAsync(api, docId, InvoiceFields.GrossTotal));
        Assert.Equal(["1190.00"], await MachineValuesAsync(api, docId, InvoiceFields.GrossTotal));

        // A new version refreshes the field (extracted, no reading beside it).
        await FileXmlAsync(api, repoId, parentId: docId,
            InvoiceXml("RE-NEW", "Muster Handel GmbH", "2380.00", "2026-12-02"));
        Assert.Equal(new List<string?> { null }, await MachineValuesAsync(api, docId, InvoiceFields.GrossTotal));
        Assert.Equal(new List<string?> { null }, await MachineValuesAsync(api, docId, InvoiceFields.InvoiceNumber));
    }

    [Fact]
    public async Task A_value_entered_where_the_invoice_reads_nothing_has_no_machine_reading()
    {
        // ADR 1176 + 1183: nothing was overwritten, so there is neither a badge nor a reading to name.
        using var api = await AdminAsync();
        var repoId = await RepoAsync(api);

        var docId = await FileXmlAsync(api, repoId, parentId: null,
            InvoiceXml("RE-NOREAD", "Muster Handel GmbH", "1190.00", issueDate: null));
        await PutFieldsAsync(api, docId, new Dictionary<string, string?> { [InvoiceFields.IssueDate] = "2026-12-01" });

        Assert.Equal(new List<string?> { null }, await MachineValuesAsync(api, docId, InvoiceFields.IssueDate));
    }

    [Fact]
    public async Task A_credit_note_records_its_type_and_preceding_invoice_and_a_new_version_replaces_them()
    {
        using var api = await AdminAsync();
        var repoId = await RepoAsync(api);

        var docId = await FileXmlAsync(api, repoId, parentId: null,
            InvoiceXml("CN-1", "Muster Handel GmbH", "-119.00", "2026-12-03", typeCode: "381", precedingInvoice: "RE-2026-0042"));

        Assert.Equal("Electronic invoice", await MaskNameAsync(api, docId));
        Assert.Equal("381", await FieldAsync(api, docId, InvoiceFields.DocumentType));
        Assert.Equal("RE-2026-0042", await FieldAsync(api, docId, InvoiceFields.PrecedingInvoice));
        Assert.Equal(["extracted"], await OriginsAsync(api, docId, InvoiceFields.DocumentType));

        // The next version is an ordinary invoice without a reference: both refresh, and the absent reference
        // does not linger (the refresh REPLACES what the extractor owns).
        await FileXmlAsync(api, repoId, parentId: docId,
            InvoiceXml("RE-NEXT", "Muster Handel GmbH", "1190.00", "2026-12-04"));

        Assert.Equal("380", await FieldAsync(api, docId, InvoiceFields.DocumentType));
        Assert.Null(await FieldAsync(api, docId, InvoiceFields.PrecedingInvoice));
    }

    [Fact]
    public async Task A_file_that_is_not_an_invoice_stays_unclassified()
    {
        using var api = await AdminAsync();
        var repoId = await RepoAsync(api);

        var docId = await FileXmlAsync(api, repoId, parentId: null, "<note>just a note</note>");

        Assert.NotEqual("Electronic invoice", await MaskNameAsync(api, docId));
        Assert.Null(await FieldAsync(api, docId, InvoiceFields.InvoiceNumber));
    }

    /// <summary>A tenant admin with a fresh tenant — classification runs in the finalizer, under the filer's rights.</summary>
    private async Task<HttpClient> AdminAsync()
    {
        var (_, _, tenantId) = await _factory.SeedServiceAccountAsync(canManageRepositories: false);
        var email = $"invoice-{Guid.NewGuid():N}@e2e.local";
        const string password = "invoice-1234";
        await _factory.SeedUserAsync(tenantId, email, password, "Invoice", canManageRepositories: true, isTenantAdmin: true);
        return _factory.CreateAuthedClient(await _factory.GetUserTokenAsync(email, password));
    }

    private static async Task<Guid> RepoAsync(HttpClient api) =>
        (await TestJson.Post(api, "/api/repositories", new { name = $"invoices-{Guid.NewGuid():N}" })).GetProperty("id").GetGuid();

    /// <summary>A CII invoice carrying the facts the assertions read, per version.</summary>
    private static string InvoiceXml(
        string number, string seller, string grossTotal, string? issueDate, string? dueDate = null,
        string typeCode = "380", string? precedingInvoice = null) =>
        $"""
        <?xml version="1.0" encoding="UTF-8"?>
        <rsm:CrossIndustryInvoice
            xmlns:rsm="urn:un:unece:uncefact:data:standard:CrossIndustryInvoice:100"
            xmlns:ram="urn:un:unece:uncefact:data:standard:ReusableAggregateBusinessInformationEntity:100"
            xmlns:udt="urn:un:unece:uncefact:data:standard:UnqualifiedDataType:100">
          <rsm:ExchangedDocument>
            <ram:ID>{number}</ram:ID>
            <ram:TypeCode>{typeCode}</ram:TypeCode>
            {(issueDate is null ? string.Empty : $"<ram:IssueDateTime><udt:DateTimeString format=\"102\">{issueDate.Replace("-", "", StringComparison.Ordinal)}</udt:DateTimeString></ram:IssueDateTime>")}
          </rsm:ExchangedDocument>
          <rsm:SupplyChainTradeTransaction>
            <ram:ApplicableHeaderTradeAgreement>
              <ram:SellerTradeParty><ram:Name>{seller}</ram:Name></ram:SellerTradeParty>
            </ram:ApplicableHeaderTradeAgreement>
            <ram:ApplicableHeaderTradeSettlement>
              <ram:InvoiceCurrencyCode>EUR</ram:InvoiceCurrencyCode>
              {(precedingInvoice is null ? string.Empty : $"<ram:InvoiceReferencedDocument><ram:IssuerAssignedID>{precedingInvoice}</ram:IssuerAssignedID></ram:InvoiceReferencedDocument>")}
              {(dueDate is null ? string.Empty : $"<ram:SpecifiedTradePaymentTerms><ram:DueDateDateTime><udt:DateTimeString format=\"102\">{dueDate.Replace("-", "", StringComparison.Ordinal)}</udt:DateTimeString></ram:DueDateDateTime></ram:SpecifiedTradePaymentTerms>")}
              <ram:SpecifiedTradeSettlementHeaderMonetarySummation>
                <ram:GrandTotalAmount>{grossTotal}</ram:GrandTotalAmount>
              </ram:SpecifiedTradeSettlementHeaderMonetarySummation>
            </ram:ApplicableHeaderTradeSettlement>
          </rsm:SupplyChainTradeTransaction>
        </rsm:CrossIndustryInvoice>
        """;

    /// <summary>
    /// Sends the document's WHOLE current index-data set (the endpoint is a replacement), with <paramref name="changes"/>
    /// applied by field name — what the clients do when one field is edited.
    /// </summary>
    private static async Task PutFieldsAsync(HttpClient api, Guid documentId, IReadOnlyDictionary<string, string?> changes)
    {
        var data = await TestJson.Get(api, $"/api/documents/{documentId}/index-data");
        var present = data.GetProperty("fields").EnumerateArray().ToList();
        var fields = present
            .Select(field =>
            {
                var name = field.GetProperty("fieldName").GetString()!;
                var values = changes.TryGetValue(name, out var changed)
                    ? [changed!]
                    : field.GetProperty("values").EnumerateArray().Select(v => v.GetString()!).ToArray();
                return new { fieldDefinitionId = field.GetProperty("fieldDefinitionId").GetGuid(), values };
            })
            .ToList();
        // A field the invoice did not carry can still be ADDED by a person: resolve its definition id from the mask.
        foreach (var added in changes.Keys.Except(present.Select(f => f.GetProperty("fieldName").GetString()!)))
        {
            fields.Add(new { fieldDefinitionId = await FieldIdAsync(api, added), values = new[] { changes[added]! } });
        }

        await TestJson.Put(api, $"/api/documents/{documentId}/index-data", new { fields = fields.ToArray() });
    }

    /// <summary>The document's mask as the detail endpoint names it.</summary>
    private static async Task<string?> MaskNameAsync(HttpClient api, Guid documentId) =>
        (await TestJson.Get(api, $"/api/documents/{documentId}/detail")).GetProperty("maskName").GetString();

    /// <summary>One index field's first value, or null when the field carries none.</summary>
    private static async Task<string?> FieldAsync(HttpClient api, Guid documentId, string field)
    {
        var data = await TestJson.Get(api, $"/api/documents/{documentId}/index-data");
        foreach (var entry in data.GetProperty("fields").EnumerateArray())
        {
            if (entry.GetProperty("fieldName").GetString() != field)
            {
                continue;
            }

            foreach (var value in entry.GetProperty("values").EnumerateArray())
            {
                var text = value.GetString();
                return string.IsNullOrEmpty(text) ? null : text;
            }

            return null;
        }

        return null;
    }

    /// <summary>One field's per-value provenance, index-aligned with its values (ADR 1169).</summary>
    private static async Task<List<string?>> OriginsAsync(HttpClient api, Guid documentId, string field) =>
        await IndexArrayAsync(api, documentId, field, "origins");

    /// <summary>One field's extractor readings beside edited values (ADR 1183).</summary>
    private static async Task<List<string?>> MachineValuesAsync(HttpClient api, Guid documentId, string field) =>
        await IndexArrayAsync(api, documentId, field, "machineValues");

    private static async Task<List<string?>> IndexArrayAsync(HttpClient api, Guid documentId, string field, string member) =>
        [.. (await TestJson.Get(api, $"/api/documents/{documentId}/index-data"))
            .GetProperty("fields").EnumerateArray()
            .Single(f => f.GetProperty("fieldName").GetString() == field)
            .GetProperty(member).EnumerateArray()
            .Select(o => o.ValueKind == System.Text.Json.JsonValueKind.String ? o.GetString() : null)];

    /// <summary>The well-known mask's field id, by its stored name.</summary>
    private static async Task<Guid> FieldIdAsync(HttpClient api, string fieldName) =>
        (await TestJson.Get(api, $"/api/masks/{WellKnownMaskIds.EInvoice}"))
            .GetProperty("fields").EnumerateArray()
            .Single(f => f.GetProperty("name").GetString() == fieldName)
            .GetProperty("id").GetGuid();

    /// <summary>Files an invoice XML — a new document when <paramref name="parentId"/> is null, else a new VERSION of it.</summary>
    private static async Task<Guid> FileXmlAsync(HttpClient api, Guid repoId, Guid? parentId, string xml)
    {
        var docId = parentId ?? (await TestJson.Post(api, $"/api/documents/{repoId}/children",
            new { name = $"invoice-{Guid.NewGuid():N}" })).GetProperty("id").GetGuid();

        var created = await TestJson.Post(api, $"/api/documents/{docId}/versions", new { fileExtension = ".xml" });
        var versionId = created.GetProperty("id").GetGuid();
        using (var storage = new HttpClient())
        {
            (await storage.PutAsync(created.GetProperty("uploadUrl").GetString()!,
                new ByteArrayContent(Encoding.UTF8.GetBytes(xml)))).EnsureSuccessStatusCode();
        }

        await TestJson.Put(api, $"/api/documents/{docId}/versions/{versionId}", new { allowDuplicate = true });
        return docId;
    }
}
