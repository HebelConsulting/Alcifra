using Microsoft.Extensions.Logging;
using Alcifra.Infrastructure.Persistence;
using Alcifra.ModuleAbi;

namespace Alcifra.Infrastructure.Modules;

/// <summary>
/// Collects the sections the active modules contribute to one caller's OFFLINE export (ABI 2.6, #2646): each module
/// that declares <see cref="IIndustryModule.OfflineExportSections"/> is asked, as itself, for the sections its
/// material for THIS caller travels in.
/// </summary>
/// <remarks>
/// <para>
/// A module that THROWS while declaring is not silent: its failure is returned as a contribution with
/// <see cref="Contribution.Failure"/> set, so the archive records it (the core contract for a refusal — "will anyone
/// find out without reading our logs?").
/// </para>
/// <para>
/// Run <b>as the module</b>, like <see cref="ModuleOfflineExportPolicy"/>: which conversations the caller may read is
/// the module's own membership fact, decided inside each section.
/// </para>
/// </remarks>
public sealed class ModuleOfflineSectionSource(
    AlcifraDbContext dbContext,
    IServiceProvider services,
    ILogger<ModuleOfflineSectionSource> logger)
{
    /// <summary>One module's answer: the sections to write, or the failure that stopped it.</summary>
    public sealed record Contribution(string ModuleId, IReadOnlyList<ModuleOfflineSection> Sections, string? Failure);

    public async Task<IReadOnlyList<Contribution>> ForCallerAsync(Guid callerUserId, CancellationToken cancellationToken = default)
    {
        var modules = (services.GetService(typeof(IReadOnlyList<ModuleLoader.LoadedModule>))
            as IReadOnlyList<ModuleLoader.LoadedModule> ?? [])
            .Where(m => m.Module.OfflineExportSections is not null)
            .ToList();
        var identity = services.GetService(typeof(ModuleIdentityAccessor)) as ModuleIdentityAccessor;
        var now = DateTimeOffset.UtcNow;
        var answers = new List<Contribution>();

        foreach (var loaded in modules)
        {
            if (!await ModuleActivationCheck.IsActiveAsync(dbContext, loaded.Module.ModuleId, now, cancellationToken))
            {
                continue;
            }

            var restore = identity?.ModuleId;
            if (identity is not null)
            {
                identity.ModuleId = loaded.Module.ModuleId;
            }

            try
            {
                var sections = await loaded.Module.OfflineExportSections!(new OfflineExportSectionContext(services, callerUserId));
                logger.LogDebug("Module {ModuleId} contributes {Sections} offline section(s) for the caller.",
                    loaded.Module.ModuleId, sections.Count);
                answers.Add(new Contribution(loaded.Module.ModuleId, sections, null));
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                logger.LogWarning(exception,
                    "Module {ModuleId} failed to declare its offline sections; the archive records the failure and the export continues.",
                    loaded.Module.ModuleId);
                answers.Add(new Contribution(loaded.Module.ModuleId, [], exception.GetType().Name));
            }
            finally
            {
                if (identity is not null)
                {
                    identity.ModuleId = restore;
                }
            }
        }

        return answers;
    }
}
