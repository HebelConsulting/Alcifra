using System.Net;
using System.Text;
using Alcifra.Infrastructure.Storage;
using Alcifra.UnitTests.OfficePreview;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using PdfPig = UglyToad.PdfPig;

namespace Alcifra.UnitTests;

// ADR 1275: Gotenberg when configured (failures propagate, never replaced by an approximate preview); without
// Gotenberg the quick-look library renders the OOXML/ODF/CSV families to PDF and refuses the rest as before.
public sealed class ConfiguredOfficeConverterTests
{
    private static ConfiguredOfficeConverter Converter(string url, HttpMessageHandler? handler = null)
    {
        var http = new HttpClient(handler ?? new StubHandler(_ => throw new InvalidOperationException("Gotenberg must not be called")))
        {
            BaseAddress = string.IsNullOrWhiteSpace(url) ? null : new Uri(url),
        };
        return new ConfiguredOfficeConverter(
            new GotenbergOfficeConverter(http),
            Options.Create(new GotenbergOptions { Url = url }),
            NullLogger<ConfiguredOfficeConverter>.Instance);
    }

    private static byte[] SimpleDocx() => QuickLookFixtures.Docx(
        "<p><r><t>Rendered without Gotenberg</t></r></p>");

    [Fact]
    public async Task Without_Gotenberg_a_supported_format_is_rendered_by_quick_look_to_a_pdf()
    {
        var pdf = await Converter(string.Empty).ConvertToPdfAsync(SimpleDocx(), "source.docx");

        Assert.StartsWith("%PDF", Encoding.ASCII.GetString(pdf, 0, 4));
        using var read = PdfPig.PdfDocument.Open(pdf, new PdfPig.ParsingOptions());
        Assert.Contains("Rendered without Gotenberg", read.GetPage(1).Text);
    }

    [Theory]
    [InlineData("source.doc")]
    [InlineData("source.xls")]
    [InlineData("source.ppt")]
    [InlineData("source.rtf")]
    public async Task Without_Gotenberg_a_format_quick_look_does_not_cover_is_refused(string fileName)
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Converter(string.Empty).ConvertToPdfAsync([1, 2, 3], fileName));
    }

    [Fact]
    public async Task Without_Gotenberg_malformed_input_is_refused()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Converter(string.Empty).ConvertToPdfAsync(Encoding.UTF8.GetBytes("not a zip"), "source.docx"));
    }

    [Fact]
    public async Task With_Gotenberg_configured_the_gotenberg_converter_answers()
    {
        var pdf = Encoding.ASCII.GetBytes("%PDF-1.4 from Gotenberg");
        Uri? requested = null;
        var handler = new StubHandler(request =>
        {
            requested = request.RequestUri;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(pdf) };
        });

        var result = await Converter("http://gotenberg.test", handler).ConvertToPdfAsync(SimpleDocx(), "source.docx");

        Assert.Equal(pdf, result);
        Assert.Equal("/forms/libreoffice/convert", requested?.AbsolutePath);
    }

    [Fact]
    public async Task A_configured_Gotenberg_failure_propagates_and_does_not_fall_back()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));

        await Assert.ThrowsAsync<HttpRequestException>(() =>
            Converter("http://gotenberg.test", handler).ConvertToPdfAsync(SimpleDocx(), "source.docx"));
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(answer(request));
    }
}
