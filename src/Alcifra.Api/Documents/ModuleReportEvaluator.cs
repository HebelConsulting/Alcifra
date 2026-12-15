using System.Globalization;
using Alcifra.Infrastructure.Modules;
using Alcifra.Infrastructure.Persistence;
using Alcifra.ModuleAbi;

namespace Alcifra.Api.Documents;

/// <summary>The view state a report request carries beyond its filters (ABI 2.7): the page, the sort and the search.</summary>
/// <param name="Page">1-based page number; clamped by the controller.</param>
/// <param name="PageSize">Rows per page; clamped by the controller.</param>
/// <param name="SortKey">The column key asked for, or null for the module's default order.</param>
/// <param name="SortDescending">Whether the requested sort is descending.</param>
/// <param name="Search">The trimmed free-text search, or null.</param>
public sealed record ModuleReportQuery(
    int Page, int PageSize, string? SortKey, bool SortDescending, string? Search);

/// <summary>
/// Answers a report document's live table from the active module that declared its mask as a report (ABI 2.7, ADR 1175;
/// #2826): the same gating as <see cref="ModuleActionEvaluator"/> beside it, and the module runs as ITSELF through the
/// facade, like every other module hook (ADR 0736).
/// </summary>
public sealed class ModuleReportEvaluator(
    AlcifraDbContext dbContext, IServiceProvider services, ModuleIdentityAccessor? identity = null)
{
    /// <summary>Whether an active module declares <paramref name="maskId"/> as a report mask — whether the document
    /// detail should advertise the <c>report</c> rel.</summary>
    public async Task<bool> IsReportAsync(Guid? maskId, DateTimeOffset asOf, CancellationToken cancellationToken)
    {
        if (maskId is not { } mask)
        {
            return false;
        }

        foreach (var loaded in Modules().Where(m => m.Module.DocumentReport is not null && m.Module.ReportMasks.Contains(mask)))
        {
            if (await ModuleActivationCheck.IsActiveAsync(dbContext, loaded.Module.ModuleId, asOf, cancellationToken))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>The report for <paramref name="documentId"/>, or null when no active module answers its mask.</summary>
    public Task<ModuleReport?> GetAsync(
        Guid documentId, Guid maskId, IReadOnlyDictionary<string, string> filters, CultureInfo culture,
        DateTimeOffset asOf, CancellationToken cancellationToken, ModuleReportQuery? query = null) =>
        CallAsync<ModuleReport>(maskId, asOf, cancellationToken,
            loaded => loaded.Module.DocumentReport!(
                new ModuleReportContext(documentId, maskId, TenantId, filters, culture, Archive, services)
                {
                    Page = query?.Page ?? 1,
                    PageSize = query?.PageSize ?? ModuleReportPaging.DefaultPageSize,
                    SortKey = query?.SortKey,
                    SortDescending = query?.SortDescending ?? false,
                    Search = query?.Search,
                }));

    /// <summary>One download the report offers, or null when no active module answers it.</summary>
    public Task<ModuleReportFile?> DownloadAsync(
        Guid documentId, Guid maskId, string format, IReadOnlyDictionary<string, string> filters, CultureInfo culture,
        DateTimeOffset asOf, CancellationToken cancellationToken, ModuleReportQuery? query = null) =>
        CallAsync<ModuleReportFile>(maskId, asOf, cancellationToken,
            loaded => loaded.Module.DocumentReportDownload!(
                new ModuleReportDownloadContext(documentId, maskId, TenantId, format, filters, culture, Archive, services)
                {
                    Search = query?.Search,
                    SortKey = query?.SortKey,
                    SortDescending = query?.SortDescending ?? false,
                }));

    private Guid TenantId => dbContext.CurrentTenantId
        ?? throw new InvalidOperationException("A module report needs a current tenant.");

    private IModuleArchiveFacade Archive =>
        (IModuleArchiveFacade?)services.GetService(typeof(IModuleArchiveFacade))
        ?? throw new InvalidOperationException("The module archive facade is not wired.");

    private IReadOnlyList<ModuleLoader.LoadedModule> Modules() =>
        services.GetService(typeof(IReadOnlyList<ModuleLoader.LoadedModule>)) as IReadOnlyList<ModuleLoader.LoadedModule> ?? [];

    private async Task<T?> CallAsync<T>(
        Guid maskId, DateTimeOffset asOf, CancellationToken cancellationToken, Func<ModuleLoader.LoadedModule, Task<T?>> call)
        where T : class
    {
        var hasHandler = typeof(T) == typeof(ModuleReport)
            ? (Func<ModuleLoader.LoadedModule, bool>)(m => m.Module.DocumentReport is not null)
            : (Func<ModuleLoader.LoadedModule, bool>)(m => m.Module.DocumentReportDownload is not null);
        foreach (var loaded in Modules().Where(m => hasHandler(m) && m.Module.ReportMasks.Contains(maskId)))
        {
            if (!await ModuleActivationCheck.IsActiveAsync(dbContext, loaded.Module.ModuleId, asOf, cancellationToken))
            {
                continue; // an inactive module's reports do not exist (ADR 0543)
            }

            var restore = identity?.ModuleId;
            if (identity is not null)
            {
                identity.ModuleId = loaded.Module.ModuleId;
            }

            try
            {
                if (await call(loaded) is { } result)
                {
                    return result;
                }
            }
            finally
            {
                if (identity is not null)
                {
                    identity.ModuleId = restore;
                }
            }
        }

        return null;
    }
}
