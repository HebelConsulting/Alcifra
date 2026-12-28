using Alcifra.DesktopClient.Services;
using Alcifra.Presentation;

namespace Alcifra.DesktopClient.ViewModels;

// The office-preview ladder (ADR 1269 §1) and its offline-cache half (ADR 1270): desktop order is the installed
// suite (when found and the content is not sealed) → the server rendition → the quick-look library; a step that
// cannot or does not answer falls to the next, and only the last state is "No preview". A preview generated on
// this machine is handed to <see cref="GeneratedPreviewStore"/> so an offline copy keeps it, tagged with its source.
public sealed partial class PreviewViewModel
{
    /// <summary>
    /// Stores a preview this pane generated on the device (ADR 1270 §1): the shell adds it to the offline copy when
    /// one is enabled and holds the version. Null in hosts that keep no copy (tests, cards).
    /// </summary>
    public Func<PreviewGeneration, Task>? GeneratedPreviewStore { get; set; }

    private async Task RenderOfficeAsync(AlcifraApiClient api, Preview preview)
    {
        // A cached preview the offline responder picked (ADR 1270 §3): an installed-suite PDF or a quick-look model
        // is already the rendered artefact, so an offline open repeats neither the conversion nor the parse.
        // A cached server row keeps going through the ladder: the installed suite keeps its first place when present.
        if (preview.PreviewSource == OfficePreviewSource.InstalledSuite
            && await TryCachedOfficePdfAsync(preview, OfficePreviewSource.InstalledSuite))
        {
            return;
        }

        if (preview.PreviewSource == OfficePreviewSource.QuickLook && await TryCachedQuickLookAsync(preview))
        {
            return;
        }

        var cachedQuickLook = preview.PreviewSource == OfficePreviewSource.QuickLook;
        foreach (var step in OfficePreviewLadder.Order(desktop: true, installedSuiteFound: LocalOfficeSuite.Discover() is not null))
        {
            switch (step)
            {
                case OfficePreviewSource.InstalledSuite when await TryInstalledSuiteAsync(preview):
                    return;
                // When the only preview offered is a cached quick-look model, the preview link points at that model —
                // not a server PDF — so the Server step is skipped (the model path is the quick-look step below).
                case OfficePreviewSource.Server when !cachedQuickLook && await TryServerOfficeRenditionAsync(api, preview):
                    return;
                case OfficePreviewSource.QuickLook when await TryQuickLookAsync(preview):
                    return;
            }
        }

        Reset("Preview not supported — use Open to view in the native application.");
    }

    private async Task<bool> TryInstalledSuiteAsync(Preview preview)
    {
        if (!LocalOfficePreviewSettings.UseInstalledSuite()
            || LocalOfficeSuite.Discover() is not { } suite
            || !OfficePreviewLadder.InstalledSuiteSupports(preview.FileExtension)
            || preview.DownloadUrl is null)
        {
            return false;
        }

        // The original's bytes come through the one content funnel (ADR 0830): an envelope is opened with the
        // reader's key there, and the read says whether it arrived sealed.
        var (originalBytes, _, enveloped) = await AlcifraApiClient.DownloadDetailedAsync(preview.DownloadUrl, preview.DoorHref);
        if (!OfficePreviewLadder.AllowsInstalledSuite(enveloped))
        {
            // Sealed content never goes to the installed suite — conversion needs a plaintext file on disk, and
            // sealed content stays in memory, per read (ADRs 0931, 1269).
            DesktopLog.Debug("Sealed content stays out of the installed office suite; using the next preview renderer");
            return false;
        }

        var conversion = await suite.ConvertToPdfAsync(originalBytes, preview.FileExtension);
        if (conversion.Pdf is not { } pdf)
        {
            DesktopLog.Debug("The installed office suite produced no preview ({Reason}); falling back", conversion.Failure ?? "no reason");
            return false;
        }

        PreviewConverted = true;
        PreviewSource = OfficePreviewSource.InstalledSuite;
        // Local conversion: the server's text layout belongs to the server's rendition, so find reads the PDF just
        // produced (WordLayoutSource's local source).
        var shown = await ShowBytesAsync(pdf, "application/pdf", textLayoutUrl: null);
        if (shown)
        {
            await NotifyGeneratedPreviewAsync(preview, OfficePreviewSource.InstalledSuite, pdf, ".pdf", "application/pdf");
        }

        return shown;
    }

    // The last renderer of the ladder (ADR 1269 §3): the shared quick-look library's page model, drawn here with
    // Skia. The original's bytes come through the content funnel and stay in memory — sealed content is safe here,
    // where the installed suite was not. Find searches the quick look's own words; no existing annotations are
    // placed over pages that do not share the server rendition's geometry (ADR 1268).
    private async Task<bool> TryQuickLookAsync(Preview preview)
    {
        if (!Alcifra.OfficePreview.QuickLookEngine.Supports(preview.FileExtension) || preview.DownloadUrl is null)
        {
            return false;
        }

        var (originalBytes, _, enveloped) = await AlcifraApiClient.DownloadDetailedAsync(preview.DownloadUrl, preview.DoorHref);
        var measurer = Alcifra.OfficePreview.EstimatedTextMeasurer.Instance;
        var document = await Task.Run(() => Alcifra.OfficePreview.QuickLookEngine.Render(originalBytes, preview.FileExtension, measurer));
        if (document is null)
        {
            DesktopLog.Debug("Quick look could not render {Extension}; no preview available", preview.FileExtension);
            return false;
        }

        var shown = await ShowQuickLookDocumentAsync(document, enveloped);
        if (shown)
        {
            var model = await Task.Run(() => Alcifra.OfficePreview.QuickLookSerializer.ToJsonBytes(document));
            await NotifyGeneratedPreviewAsync(preview, OfficePreviewSource.QuickLook, model,
                Alcifra.OfficePreview.QuickLookSerializer.FileExtension, Alcifra.OfficePreview.QuickLookSerializer.ContentType);
        }

        return shown;
    }

    private async Task<bool> TryServerOfficeRenditionAsync(AlcifraApiClient api, Preview preview)
    {
        if (preview.PreviewUrl is null)
        {
            return false;
        }

        if (!OfficePreviewLadder.IsUsableServerRendition(preview.PreviewConverted, preview.FileExtension))
        {
            // The server answered with the original bytes (its conversion is unavailable or failed): never
            // rasterised; the ladder continues to the next step.
            DesktopLog.Debug("The server offered no converted preview for {Extension}; continuing down the ladder", preview.FileExtension);
            return false;
        }

        PreviewConverted = true;
        PreviewSource = OfficePreviewSource.Server;
        var (bytes, contentType, enveloped) = await AlcifraApiClient.DownloadDetailedAsync(preview.PreviewUrl, preview.DoorHref, inline: true);
        var shown = await ShowBytesAsync(bytes, contentType, preview.TextLayoutUrl);
        // AFTER the render, because every branch calls Reset() — a reset means nothing enveloped is on display.
        ContentWasEnveloped = enveloped;
        return shown;
    }

    // A cached installed-suite PDF from the offline copy (ADR 1270 §2/§3): drawn as the server rendition would be,
    // attributed to the installed suite. The PDF is local; find reads its own text (no server layout).
    private async Task<bool> TryCachedOfficePdfAsync(Preview preview, OfficePreviewSource source)
    {
        if (preview.PreviewUrl is null)
        {
            return false;
        }

        var (bytes, contentType, enveloped) = await AlcifraApiClient.DownloadDetailedAsync(preview.PreviewUrl, preview.DoorHref, inline: true);
        PreviewConverted = true;
        PreviewSource = source;
        var shown = await ShowBytesAsync(bytes, contentType, textLayoutUrl: null);
        ContentWasEnveloped = enveloped;
        return shown;
    }

    // A cached quick-look page model from the offline copy (ADR 1270 §2/§3): the JSON blob is read back and drawn —
    // the original is not parsed again. On a sealed cache the content funnel has already opened the envelope.
    private async Task<bool> TryCachedQuickLookAsync(Preview preview)
    {
        if (preview.PreviewUrl is null)
        {
            return false;
        }

        var (bytes, _, enveloped) = await AlcifraApiClient.DownloadDetailedAsync(preview.PreviewUrl, preview.DoorHref, inline: true);
        var document = await Task.Run(() => Alcifra.OfficePreview.QuickLookSerializer.FromJsonBytes(bytes));
        if (document is null)
        {
            DesktopLog.Debug("The cached quick-look preview could not be read; regenerating from the original");
            return false;
        }

        var shown = await ShowQuickLookDocumentAsync(document, enveloped);
        if (shown)
        {
            PreviewSource = OfficePreviewSource.QuickLook;
        }

        return shown;
    }

    private Task<bool> ShowQuickLookDocumentAsync(Alcifra.OfficePreview.QuickLookDocument document, bool enveloped)
    {
        // ON THE UI THREAD, not in Task.Run: the renderer builds Avalonia brushes, pens and a RenderTargetBitmap,
        // which enforce UI-thread affinity — off a worker every live open failed with "Call from invalid thread"
        // (the PDF path off-loads only its Bitmap construction). The parse and the serialisation stay on workers.
        var pages = QuickLookRenderer.RenderPages(document);
        if (pages.Count == 0)
        {
            return Task.FromResult(false);
        }

        PreviewConverted = true;
        PreviewSource = OfficePreviewSource.QuickLook;
        Reset(null);
        foreach (var page in pages)
        {
            PreviewPages.Add(new PreviewPageViewModel(page));
        }

        HasPreviewPages = PreviewPages.Count > 0;
        ContentWasEnveloped = enveloped;

        var wordsByPage = document.Words(Alcifra.OfficePreview.EstimatedTextMeasurer.Instance);
        var anyWords = false;
        for (var i = 0; i < PreviewPages.Count && i < wordsByPage.Count; i++)
        {
            PreviewPages[i].PageIndex = i;
            var boxes = wordsByPage[i]
                .Select(w => new VersionsClient.TextLayoutBox(w.Text, w.X, w.Y, w.Width, w.Height))
                .ToList();
            if (boxes.Count > 0)
            {
                anyWords = true;
            }

            PreviewPages[i].SetWords(boxes);
        }

        CanFindInDocument = anyWords;
        if (anyWords)
        {
            ApplyFindToPages();
        }

        return Task.FromResult(true);
    }

    private async Task NotifyGeneratedPreviewAsync(Preview preview, OfficePreviewSource source, byte[] content,
        string fileExtension, string contentType)
    {
        if (GeneratedPreviewStore is not { } store || preview.VersionId is not { } versionId)
        {
            return;
        }

        try
        {
            await store(new PreviewGeneration(versionId, source, content, fileExtension, contentType));
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            // Keeping a generated preview is best effort: failing to store it must not fail the preview on screen.
            DesktopLog.Debug("Could not store the generated preview in the offline copy: {Reason}", e.Message);
        }
    }
}
