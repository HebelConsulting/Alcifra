using Alcifra.Api.Intray;
using Alcifra.Application.Abstractions;

namespace Alcifra.IntegrationTests;

// Cutting a batch at its separator pages keeps the source under a _to_be_deleted name (ADR 0575). The outcome
// names both the new parts and that kept item, so the API can answer with every listing row a cut affected
// (ADR 1280) — a client applying only the parts would leave the renamed source until the next listing.
public class IntrayPageServiceCutTests
{
    private const string Prefix = "tenants/t/users/u/inbox/";

    private sealed class FixedSeparators(IReadOnlyList<int> separators) : IPatchCodeDetector
    {
        public Task<IReadOnlyList<int>?> DetectSeparatorPagesAsync(
            byte[] bytes, SearchablePdfSourceKind kind, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<int>?>(separators);
    }

    private sealed class UnusedConverter : ISearchablePdfConverter
    {
        public Task<byte[]?> ConvertToSearchablePdfAsync(
            byte[] sourceBytes, SearchablePdfSourceKind kind, string languages, bool deskew = false, bool rotate = false,
            bool force = false, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Cutting must not invoke the OCR converter.");
    }

    [Fact]
    public async Task Cutting_reports_the_parts_and_keeps_the_renamed_source()
    {
        var storage = new InMemoryObjectStorage();
        var builder = new UglyToad.PdfPig.Writer.PdfDocumentBuilder();
        for (var i = 0; i < 3; i++)
        {
            builder.AddPage(595, 842);
        }

        storage.Objects[Prefix + "batch.pdf"] = builder.Build();
        var service = new IntrayPageService(storage, new UnusedConverter(), new FixedSeparators([2]));

        var cut = await service.CutAtPatchCodesAsync(Prefix, "batch.pdf", CancellationToken.None);

        Assert.NotNull(cut);
        Assert.Equal(["batch (1).pdf", "batch (2).pdf"], cut.Parts);
        Assert.Equal("batch_to_be_deleted.pdf", cut.Kept);
        Assert.False(await storage.ExistsAsync(Prefix + "batch.pdf"));
        Assert.True(await storage.ExistsAsync(Prefix + cut.Kept));
        Assert.All(cut.Parts, part => Assert.True(storage.ExistsAsync(Prefix + part).GetAwaiter().GetResult()));
    }
}
