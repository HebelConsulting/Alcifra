using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Alcifra.Application.Abstractions;
using Alcifra.Domain.Documents;
using Alcifra.Infrastructure.Persistence;
using Alcifra.ModuleAbi;

namespace Alcifra.Infrastructure.Modules;

/// <summary>
/// Shows every active module the documents this save is about to write wearing one of the module's own masks, and lets
/// it refuse (ABI 2.8, ADR 1179).
/// </summary>
/// <remarks>
/// A fresh scope per reviewed document, with the tenant set and the module identified, exactly as the projection
/// dispatcher does — so the module's facade reads the committed state and the write being reviewed is not visible to
/// it. The core's own context is mid-save here and is not reused.
/// </remarks>
public sealed class ModuleDocumentWriteReviewer : IModuleDocumentWriteReviewer
{
    private readonly IReadOnlyList<(string ModuleId, IIndustryModule Module, HashSet<Guid> Masks)> _declared;
    private readonly IServiceScopeFactory _scopes;
    private readonly TimeProvider _clock;
    private readonly ILogger<ModuleDocumentWriteReviewer>? _logger;

    public ModuleDocumentWriteReviewer(
        IReadOnlyList<ModuleLoader.LoadedModule> modules,
        IServiceScopeFactory scopes,
        TimeProvider? clock = null,
        ILogger<ModuleDocumentWriteReviewer>? logger = null)
    {
        _scopes = scopes;
        _clock = clock ?? TimeProvider.System;
        _logger = logger;

        var declared = new List<(string, IIndustryModule, HashSet<Guid>)>();
        var masks = new HashSet<Guid>();
        foreach (var loaded in modules)
        {
            if (loaded.Module.ReviewDocumentWrite is null || loaded.Module.Masks.Count == 0)
            {
                continue;
            }

            var own = loaded.Module.Masks.Select(m => m.MaskId).ToHashSet();
            declared.Add((loaded.Module.ModuleId, loaded.Module, own));
            masks.UnionWith(own);
        }

        _declared = declared;
        ReviewedMasks = masks;
    }

    public IReadOnlyCollection<Guid> ReviewedMasks { get; }

    public async Task ReviewAsync(IReadOnlyList<ModuleDocumentWrite> writes, CancellationToken cancellationToken = default)
    {
        if (writes.Count == 0 || _declared.Count == 0)
        {
            return;
        }

        foreach (var write in writes)
        {
            var interested = _declared.Where(d => d.Masks.Contains(write.MaskId)).ToList();
            if (interested.Count == 0)
            {
                continue;
            }

            using var scope = _scopes.CreateScope();
            ((CurrentTenantAccessor)scope.ServiceProvider
                .GetRequiredService<ICurrentTenantAccessor>()).TenantId = write.TenantId;

            var db = scope.ServiceProvider.GetRequiredService<AlcifraDbContext>();
            var active = await ModuleActivationCheck.ActiveIdsAsync(
                db, [.. interested.Select(i => i.ModuleId)], _clock.GetUtcNow(), cancellationToken);
            if (active.Count == 0)
            {
                continue;
            }

            var facade = scope.ServiceProvider.GetRequiredService<IModuleArchiveFacade>();
            var identity = scope.ServiceProvider.GetService(typeof(ModuleIdentityAccessor)) as ModuleIdentityAccessor;

            foreach (var (moduleId, module, _) in interested.Where(i => active.Contains(i.ModuleId)))
            {
                var restore = identity?.ModuleId;
                if (identity is not null)
                {
                    identity.ModuleId = moduleId;
                }

                try
                {
                    await module.ReviewDocumentWrite!(new ModuleDocumentWriteContext(
                        write.DocumentId,
                        write.MaskId,
                        write.TenantId,
                        write.ParentId,
                        write.IsNew,
                        write.IsTopLevel,
                        write.Values,
                        facade,
                        scope.ServiceProvider)
                    {
                        IsInPersonalSpace = write.IsInPersonalSpace,
                    });
                }
                catch (ModuleApiException)
                {
                    // The module's own refusal: keep its code, status and localized args for the Api handler.
                    throw;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger?.LogError(ex,
                        "Module {ModuleId} failed to review the write of document {DocumentId} (mask {MaskId}); the write is refused. "
                        + "Trace carries the exchange (ADR 0626).",
                        moduleId, write.DocumentId, write.MaskId);
                    throw new DocumentWriteReviewFailedException(moduleId, ex);
                }
                finally
                {
                    if (identity is not null)
                    {
                        identity.ModuleId = restore;
                    }
                }
            }
        }
    }
}
