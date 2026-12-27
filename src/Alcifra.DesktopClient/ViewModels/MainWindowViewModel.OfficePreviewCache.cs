using Alcifra.ApiClient.Offline;
using Alcifra.DesktopClient.Services;
using Alcifra.Presentation;

namespace Alcifra.DesktopClient.ViewModels;

// ADR 1270: a preview generated on this device (the installed suite's PDF or the quick-look page model) joins the
// offline copy that holds the version. One path for the opened offline copy (already unsealed, so its store is
// written directly and the live model remembers the row) and the online session (the kept lazy caches holding
// that version are updated in the background, sealed where the copy is sealed).
public sealed partial class MainWindowViewModel
{
    // The desktop's preview order (ADR 1269 §1, ADR 1270 §3): the installed suite first when it is usable here,
    // then the server's rendition, then quick look — the same order the live ladder walks.
    private static IReadOnlyList<OfficePreviewSource> OfflinePreviewPreference() =>
        LocalOfficePreviewSettings.UseInstalledSuite() && LocalOfficeSuite.Discover() is not null
            ? [OfficePreviewSource.InstalledSuite, OfficePreviewSource.Server, OfficePreviewSource.QuickLook]
            : [OfficePreviewSource.Server, OfficePreviewSource.QuickLook];

    private async Task StoreGeneratedPreviewAsync(PreviewGeneration generation)
    {
        if (_archiveOpened is { LazyCache: { } cache })
        {
            var stored = await cache.StoreGeneratedPreviewAsync(
                generation.VersionId, generation.Source, generation.Content,
                generation.FileExtension, generation.ContentType);
            if (stored is not null)
            {
                // The live archive model picks the row up at once, so selecting the document again in this session
                // reads the cached preview rather than converting or parsing a second time.
                Archive?.RememberPreview(stored.VersionId, new OfflineArchive.ArchivedPreview(
                    0, stored.Sha256, stored.FileExtension, stored.ContentType, stored.Source));
            }

            return;
        }

        // An opened .alcifra archive has no offline cache (the signed container is never modified; its working
        // store is the editor's own). An online session writes to the profile's kept copies when it is enabled.
        if (_api is null || IsArchive || ProfileId == Guid.Empty)
        {
            return;
        }

        var effective = DesktopOfflineCache.Effective(ProfileId, await UserOfflineCachePolicyAsync());
        if (!effective.Enabled)
        {
            return;
        }

        await DesktopOfflineCache.StoreGeneratedPreviewAsync(_api, UserEmail, generation);
    }
}
