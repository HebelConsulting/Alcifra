using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

namespace Alcifra.EndToEndTests;

// The persisted OCR verdict + the widened OCR-languages gate (#999), over the wire. This suite runs WITHOUT
// the OCR sidecar (Ocr unset → null queue, no worker), which is exactly what makes it the right place for
// the halves that must not depend on one: the finalizer's TIFF stamp, the rel emission, and the PUT that
// used to refuse every non-TIFF document. The worker's halves — PDF verdicts, successors, force — live in
// the desktop suite, whose stack runs the real sidecar.
[Collection(E2ECollection.Name)]
[Trait("Area", "e2e-2")]
public class OcrVerdictTests
{
    private readonly E2EApiFactory _factory;

    public OcrVerdictTests(E2EApiFactory factory) => _factory = factory;

    private async Task<(HttpClient Api, Guid DocId)> FiledAsync(string extension, byte[] bytes)
    {
        var (clientId, secret, _) = await _factory.SeedServiceAccountAsync(canManageRepositories: true);
        var api = _factory.CreateAuthedClient(await _factory.GetTokenAsync(clientId, secret));
        var repoId = (await TestJson.Post(api, "/api/repositories", new { name = $"Ocr {Guid.NewGuid():N}" })).GetProperty("id").GetGuid();
        var docId = (await TestJson.Post(api, $"/api/documents/{repoId}/children", new { name = $"doc-{Guid.NewGuid():N}" })).GetProperty("id").GetGuid();
        var v = await TestJson.Post(api, $"/api/documents/{docId}/versions", new { fileExtension = extension });
        using (var storage = new HttpClient())
        {
            (await storage.PutAsync(v.GetProperty("uploadUrl").GetString()!, new ByteArrayContent(bytes))).EnsureSuccessStatusCode();
        }
        (await api.PutAsJsonAsync($"/api/documents/{docId}/versions/{v.GetProperty("id").GetGuid()}", new { allowDuplicate = true })).EnsureSuccessStatusCode();
        return (api, docId);
    }

    [Fact]
    public async Task A_tiff_version_is_stamped_convertible_at_finalize_and_offers_make_searchable()
    {
        var (api, docId) = await FiledAsync(".tif", Encoding.UTF8.GetBytes("not-a-real-tiff — the stamp is by extension, the worker never runs here"));

        var version = (await TestJson.Get(api, $"/api/documents/{docId}/versions")).GetProperty("versions").EnumerateArray().Single();
        Assert.Equal("ConvertibleScan", version.GetProperty("ocrVerdict").GetString());
        Assert.Contains(version.GetProperty("links").EnumerateArray(),
            l => l.GetProperty("rel").GetString() == "make-searchable");

        // Following the rel answers 202 — the conversion is the worker's job, off the request path.
        var rel = version.GetProperty("links").EnumerateArray().Single(l => l.GetProperty("rel").GetString() == "make-searchable");
        var forced = await api.PutAsync(rel.GetProperty("href").GetString(), null);
        Assert.Equal(HttpStatusCode.Accepted, forced.StatusCode);

        api.Dispose();
    }

    [Fact]
    public async Task An_electronic_invoice_pdf_is_ocr_exempt_on_every_affordance()
    {
        const string xml =
            """
            <?xml version="1.0" encoding="UTF-8"?>
            <rsm:CrossIndustryInvoice
                xmlns:rsm="urn:un:unece:uncefact:data:standard:CrossIndustryInvoice:100"
                xmlns:ram="urn:un:unece:uncefact:data:standard:ReusableAggregateBusinessInformationEntity:100">
              <rsm:ExchangedDocument><ram:ID>RE-OCR-1</ram:ID><ram:TypeCode>380</ram:TypeCode></rsm:ExchangedDocument>
              <rsm:SupplyChainTradeTransaction>
                <ram:ApplicableHeaderTradeSettlement>
                  <ram:InvoiceCurrencyCode>EUR</ram:InvoiceCurrencyCode>
                  <ram:SpecifiedTradeSettlementHeaderMonetarySummation>
                    <ram:GrandTotalAmount>119.00</ram:GrandTotalAmount>
                  </ram:SpecifiedTradeSettlementHeaderMonetarySummation>
                </ram:ApplicableHeaderTradeSettlement>
              </rsm:SupplyChainTradeTransaction>
            </rsm:CrossIndustryInvoice>
            """;
        var (api, docId) = await FiledAsync(".pdf", PdfWithEmbeddedFile("factur-x.xml", xml));

        // The invoice classified itself, and the OCR exemption follows its mask (ADR 1180).
        Assert.Equal("Electronic invoice", (await TestJson.Get(api, $"/api/documents/{docId}/detail")).GetProperty("maskName").GetString());
        var document = await TestJson.Get(api, $"/api/documents/{docId}");
        Assert.DoesNotContain(document.GetProperty("links").EnumerateArray(),
            l => l.GetProperty("rel").GetString() == "ocr-languages");

        var version = (await TestJson.Get(api, $"/api/documents/{docId}/versions")).GetProperty("versions").EnumerateArray().Single();
        Assert.True(version.GetProperty("ocrExempt").GetBoolean());
        Assert.DoesNotContain(version.GetProperty("links").EnumerateArray(),
            l => l.GetProperty("rel").GetString() == "make-searchable");

        // A non-conforming caller is refused by the enforcers too, with the specific code.
        var versionId = version.GetProperty("id").GetGuid();
        var forced = await api.PutAsync($"/api/documents/{docId}/versions/{versionId}/searchable", null);
        Assert.Equal(HttpStatusCode.Conflict, forced.StatusCode);
        Assert.Equal("OCR_EXEMPT_DOCUMENT", (await forced.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("errorCode").GetString());

        var languages = await api.PutAsJsonAsync($"/api/documents/{docId}/ocr-languages", new { languages = new[] { "deu" } });
        Assert.Equal(HttpStatusCode.BadRequest, languages.StatusCode);
        Assert.Equal("NO_OCR_SOURCE_VERSION", (await languages.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("errorCode").GetString());

        api.Dispose();
    }

    [Fact]
    public async Task A_pdf_document_accepts_ocr_languages_where_it_used_to_answer_NO_TIFF_VERSION()
    {
        var (api, docId) = await FiledAsync(".pdf", SelfHosting.ImagePdf.ImageOnly());

        // The regression #999 names: the PUT targeted "the latest confirmed TIFF version" and refused every
        // PDF-sourced document — the server half of the selector never working for the very documents OCR
        // exists for.
        var response = await api.PutAsJsonAsync($"/api/documents/{docId}/ocr-languages", new { languages = new[] { "deu", "eng" } });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var version = (await TestJson.Get(api, $"/api/documents/{docId}/versions")).GetProperty("versions").EnumerateArray().Single();
        Assert.Equal("deu+eng", version.GetProperty("ocrLanguages").GetString());
        // No sidecar in this suite → no worker → the PDF stays unjudged; null renders as no verdict line.
        Assert.Equal(JsonValueKind.Null, version.GetProperty("ocrVerdict").ValueKind);

        api.Dispose();
    }

    /// <summary>A minimal PDF whose catalog names ONE embedded file — enough for PdfPig to read the Factur-X XML.</summary>
    private static byte[] PdfWithEmbeddedFile(string fileName, string xml)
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
        Object(1, $"<</Type /Catalog /Pages 2 0 R /Names << /EmbeddedFiles << /Names [({fileName}) 4 0 R] >> >> >>");
        Object(2, "<</Type /Pages /Kids [3 0 R] /Count 1>>");
        Object(3, "<</Type /Page /Parent 2 0 R /MediaBox [0 0 595 842]>>");
        Object(4, $"<</Type /Filespec /F ({fileName}) /UF ({fileName}) /EF << /F 5 0 R /UF 5 0 R >> >>");
        var data = Encoding.UTF8.GetBytes(xml);
        offsets.Add(stream.Position);
        Write($"5 0 obj\n<</Type /EmbeddedFile /Subtype /text#2Fxml /Length {data.Length}>>\nstream\n");
        stream.Write(data);
        Write("\nendstream\nendobj\n");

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
