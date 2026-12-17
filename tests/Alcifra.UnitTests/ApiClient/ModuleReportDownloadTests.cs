using System.Net;
using System.Net.Http;
using Alcifra.ApiClient;
using Alcifra.Localization;

namespace Alcifra.UnitTests.ApiClient;

// A module report's download (#2866, ABI 2.7, ADR 1175): a refusal is an RFC 7807 problem whose detail the module's
// own catalog composed for the request culture — the shared client must carry that sentence rather than return null
// and leave the client silently doing nothing (found with the DATEV EXTF download's 422 configuration refusal).
public sealed class ModuleReportDownloadTests
{
    private const string Problem = "application/problem+json";

    private static DocumentsClient Client(FakeHandler handler) =>
        new(ApiCore.Over(new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") }),
            () => throw new InvalidOperationException("no reminders in this test"));

    [Fact]
    public async Task A_report_lists_a_download_as_disabled_with_its_localized_reason()
    {
        const string reason = "DATEV export is not configured for 'Acme': DATEV advisor number.";
        var handler = new FakeHandler(_ => FakeHandler.Json(
            $$"""
            {"columns":[],"rows":[],"sumRows":[],"sections":[],"filters":[],
             "downloads":[{"key":"datev-extf","label":"DATEV EXTF","href":"/api/documents/x/report/download?format=datev-extf","disabledReason":"{{reason}}"},
                          {"key":"csv-iso","label":"ISO CSV","href":"/api/documents/x/report/download?format=csv-iso"}]}
            """));

        var report = await Client(handler).GetModuleReportAsync("/api/documents/x/report");

        Assert.NotNull(report);
        var disabled = report!.Downloads[0];
        Assert.False(disabled.IsEnabled);
        Assert.Equal(reason, disabled.DisabledReason);
        Assert.True(report.Downloads[1].IsEnabled);
        Assert.Null(report.Downloads[1].DisabledReason);
    }

    [Fact]
    public async Task A_refused_report_download_carries_the_modules_localized_detail()
    {
        const string sentence = "DATEV export is not configured for 'Acme': DATEV advisor number.";
        var handler = new FakeHandler(_ => FakeHandler.Json(
            $$"""{"errorCode":"TAX_DATEV_CONFIG_MISSING","module":"tax-germany","detail":"{{sentence}}"}""",
            HttpStatusCode.UnprocessableEntity, Problem));

        var refused = await Assert.ThrowsAsync<ApiActionException>(() =>
            Client(handler).OpenModuleReportDownloadAsync("/api/documents/x/report/download?format=datev-extf"));

        Assert.Equal(sentence, refused.Message);
    }

    [Fact]
    public async Task A_refused_report_download_without_a_problem_body_says_the_download_cannot_be_prepared()
    {
        var handler = new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.BadGateway)
        {
            Content = new StringContent("<html>bad gateway</html>"),
        });

        var refused = await Assert.ThrowsAsync<ApiActionException>(() =>
            Client(handler).OpenModuleReportDownloadAsync("/api/documents/x/report/download?format=csv-iso"));

        Assert.Equal(Strings.Get("ReportDownloadFailed"), refused.Message);
    }

    [Fact]
    public async Task A_core_refusal_with_a_localized_marker_carries_its_detail_too()
    {
        const string sentence = "The report document no longer exists.";
        var handler = new FakeHandler(_ => FakeHandler.Json(
            $$"""{"errorCode":"SOMETHING_NEW","localized":"core","detail":"{{sentence}}"}""",
            HttpStatusCode.NotFound, Problem));

        var refused = await Assert.ThrowsAsync<ApiActionException>(() =>
            Client(handler).OpenModuleReportDownloadAsync("/api/documents/x/report/download?format=csv-german"));

        Assert.Equal(sentence, refused.Message);
    }
}
