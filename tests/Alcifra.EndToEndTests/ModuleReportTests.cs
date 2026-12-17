using System.Net;
using System.Security.Cryptography;
using System.Text.Json;

namespace Alcifra.EndToEndTests;

// A live module report (ABI 2.7, ADR 1175; #2826) over the real wire: the report document advertises its `report` rel,
// the endpoint answers the module's columns/rows/filters/sums/sections/downloads, the caller's right on each row's
// target document gates Go-to, and the download streams the module's file.
[Collection(E2ECollection.Name)]
[Trait("Area", "e2e-3")]
public class ModuleReportTests
{
    private readonly E2EApiFactory _factory;

    public ModuleReportTests(E2EApiFactory factory) => _factory = factory;

    [Fact]
    public async Task A_report_document_serves_its_table_filters_downloads_and_gated_go_to()
    {
        var rig = await TestModuleRig.CreateAsync(_factory);
        using var vendorKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Environment.SetEnvironmentVariable("ALCIFRA_TESTMODULE_VERIFY_KEY", vendorKey.ExportSubjectPublicKeyInfoPem());
        try
        {
            await TestModuleRig.ActivateAsync(rig, vendorKey);

            // A report document: created plain, then wearing the module's report mask (an item mask, not a folder one).
            var reportId = (await TestJson.Post(rig.Owner, $"/api/documents/{rig.RepoId}/children",
                new { name = $"Report {Guid.NewGuid():N}" })).GetProperty("id").GetGuid();
            await TestJson.Put(rig.Owner, $"/api/documents/{reportId}/mask",
                new { maskId = Alcifra.TestModule.TestModule.ReportMaskId });

            // The document resource advertises the report rel.
            var document = await TestJson.Get(rig.Owner, $"/api/documents/{reportId}");
            var reportHref = document.GetProperty("links").EnumerateArray()
                .Single(l => l.GetProperty("rel").GetString() == "report").GetProperty("href").GetString()!;
            Assert.Equal($"/api/documents/{reportId}/report", reportHref);

            var report = await TestJson.Get(rig.Owner, reportHref);
            var columns = report.GetProperty("columns");
            Assert.Equal(2, columns.GetArrayLength());
            Assert.True(columns[0].GetProperty("isRowTarget").GetBoolean());
            Assert.Equal("decimal", columns[1].GetProperty("kind").GetString());

            var rows = report.GetProperty("rows");
            Assert.Equal(2, rows.GetArrayLength());
            Assert.True(rows[0].GetProperty("canOpenTarget").GetBoolean());
            Assert.Equal(reportId, rows[0].GetProperty("targetDocumentId").GetGuid());
            Assert.False(rows[1].GetProperty("canOpenTarget").GetBoolean());
            Assert.Equal("Sum", Assert.Single(report.GetProperty("sumRows").EnumerateArray()).GetProperty("cells")[0].GetString());
            Assert.Equal("all", report.GetProperty("filters")[0].GetProperty("selectedValue").GetString());
            Assert.Equal("Without date", report.GetProperty("sections")[0].GetProperty("title").GetString());
            Assert.Equal(2, report.GetProperty("totalRows").GetInt32());
            Assert.Equal(1, report.GetProperty("page").GetInt32());
            Assert.Equal(100, report.GetProperty("pageSize").GetInt32());
            Assert.Equal("Search", report.GetProperty("searchLabel").GetString());
            Assert.True(columns[1].GetProperty("isSortable").GetBoolean());

            // A filter value reloads through the report's own address (appending a query, ADR 0557).
            var filtered = await TestJson.Get(rig.Owner, $"{reportHref}?period=first");
            Assert.Equal(1, filtered.GetProperty("rows").GetArrayLength());
            Assert.Equal("first", filtered.GetProperty("filters")[0].GetProperty("selectedValue").GetString());

            // ABI 2.10 (ADR 1200): a download unavailable in the current filter state carries its localized reason, and
            // the server still refuses it authoritatively if a client calls the download anyway.
            var enabled = report.GetProperty("downloads")[0];
            Assert.False(enabled.TryGetProperty("disabledReason", out var noReason)
                && noReason.ValueKind == JsonValueKind.String
                && noReason.GetString() is { Length: > 0 });
            var disabled = filtered.GetProperty("downloads")[0];
            Assert.Equal("The first half is not available as a download.", disabled.GetProperty("disabledReason").GetString());
            using var refusedFiltered = await rig.Owner.GetAsync(disabled.GetProperty("href").GetString()!);
            Assert.Equal(HttpStatusCode.UnprocessableEntity, refusedFiltered.StatusCode);
            Assert.Contains("first half is not available", await refusedFiltered.Content.ReadAsStringAsync());

            // Paging, sorting and search are query parameters on the report's own address too (ABI 2.7): the module
            // answers one page plus the total, and reports the order it actually applied.
            var paged = await TestJson.Get(rig.Owner, $"{reportHref}?pageSize=1&page=2");
            Assert.Equal(2, paged.GetProperty("totalRows").GetInt32());
            Assert.Equal(2, paged.GetProperty("page").GetInt32());
            Assert.Equal(1, paged.GetProperty("pageSize").GetInt32());
            Assert.Equal("Missing document", paged.GetProperty("rows")[0].GetProperty("cells")[0].GetString());

            var sorted = await TestJson.Get(rig.Owner, $"{reportHref}?sort=amount&order=desc");
            Assert.Equal("amount", sorted.GetProperty("sortKey").GetString());
            Assert.True(sorted.GetProperty("sortDescending").GetBoolean());
            Assert.Equal("Missing document", sorted.GetProperty("rows")[0].GetProperty("cells")[0].GetString());
            Assert.Contains("sort=amount", sorted.GetProperty("downloads")[0].GetProperty("href").GetString());

            var searched = await TestJson.Get(rig.Owner, $"{reportHref}?q=target");
            Assert.Equal(1, searched.GetProperty("totalRows").GetInt32());
            Assert.Equal("target", searched.GetProperty("search").GetString());
            Assert.Equal("Target document", searched.GetProperty("rows")[0].GetProperty("cells")[0].GetString());
            Assert.Contains("q=target", searched.GetProperty("downloads")[0].GetProperty("href").GetString());

            // The module's declared download streams its file.
            var downloadHref = report.GetProperty("downloads")[0].GetProperty("href").GetString()!;
            using var download = await rig.Owner.GetAsync(downloadHref);
            Assert.Equal(HttpStatusCode.OK, download.StatusCode);
            Assert.Equal("text/csv", download.Content.Headers.ContentType?.MediaType);
            Assert.Equal("test-report.csv",
                download.Content.Headers.ContentDisposition?.FileNameStar
                ?? download.Content.Headers.ContentDisposition?.FileName?.Trim('"'));
            Assert.Contains("Target document;10.00", await download.Content.ReadAsStringAsync());
        }
        finally
        {
            Environment.SetEnvironmentVariable("ALCIFRA_TESTMODULE_VERIFY_KEY", null);
        }
    }
}
