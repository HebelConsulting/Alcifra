using Alcifra.ApiClient;
using Alcifra.Localization;
using Microsoft.JSInterop;
using MudBlazor;

namespace Alcifra.Client.Services;

/// <summary>
/// Fetches the export archive for the ticks the picker committed (#3155): follows the primary document's own
/// <c>export</c> rel and appends the further anchors, the unified filter, the version choice and the permissions
/// toggle as a query (following, not composing — ADR 0557). Unlike Save archive this is the plain importable .zip
/// (ADR 0347), gated by the caller's CanExport.
/// </summary>
public static class RepositoryExportDownload
{
    public static async Task SaveAsync(HttpClient http, ApiRoot apiRoot, IJSRuntime js, ISnackbar snackbar, SaveArchiveSelection selection, CancellationToken cancellationToken = default)
    {
        try
        {
            // The root's templated `export` rel (#3155): an ACL-hidden repository's own resource answers 403,
            // because CanExport lists every repository through scope=export without granting CanSee.
            var template = await apiRoot.RequireAsync("export", cancellationToken);
            var href = template.Replace("{id}", selection.PrimaryId.ToString("D"), StringComparison.Ordinal);
            var query = RepositoryExportQuery.Build(
                selection.ActiveOnly,
                selection.Filter,
                selection.AdditionalIds.Where(id => id != selection.PrimaryId),
                selection.IncludePermissions);
            using var response = await http.GetAsync($"{href}{(href.Contains('?') ? "&" : "?")}{query}", cancellationToken);
            response.EnsureSuccessStatusCode();
            var suggested = response.Content.Headers.ContentDisposition?.FileNameStar
                ?? response.Content.Headers.ContentDisposition?.FileName?.Trim('"')
                ?? $"{selection.PrimaryName}-export-{DateTime.UtcNow:yyyyMMdd-HHmmss}.zip";
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var streamRef = new DotNetStreamReference(stream, leaveOpen: false);
            await js.InvokeVoidAsync("downloadFileFromStream", suggested, streamRef);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            snackbar.Add(string.Format(Strings.Get("StErrExport"), ex.Message), Severity.Error);
        }
    }
}
