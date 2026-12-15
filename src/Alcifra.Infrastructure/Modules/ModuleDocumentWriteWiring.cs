using Microsoft.Extensions.DependencyInjection;
using Alcifra.Application.Abstractions;

namespace Alcifra.Infrastructure.Modules;

/// <summary>Registers the pre-save document-write review dispatch a module's rules hook into (ABI 2.8, ADR 1179).</summary>
public static class ModuleDocumentWriteWiring
{
    public static void AddDocumentWriteReviews(
        IServiceCollection services, IReadOnlyList<ModuleLoader.LoadedModule> modules) =>
        services.AddSingleton<IModuleDocumentWriteReviewer>(sp =>
            new ModuleDocumentWriteReviewer(
                modules,
                sp.GetRequiredService<IServiceScopeFactory>(),
                sp.GetService<TimeProvider>(),
                sp.GetService<Microsoft.Extensions.Logging.ILogger<ModuleDocumentWriteReviewer>>()));
}
