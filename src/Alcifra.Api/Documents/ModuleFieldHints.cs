using System.Globalization;
using Alcifra.Infrastructure.Modules;
using Alcifra.Infrastructure.Persistence;
using Alcifra.ModuleAbi;

namespace Alcifra.Api.Documents;

/// <summary>
/// (Mask id, field name) → the localized sentence telling a person what a valid value looks like (ABI 2.10, core
/// ADR 1199). A module declares <see cref="ModuleFieldSeed.ValidationHintKey"/>; the text lives in the module's own
/// <see cref="IIndustryModule.LocalizedTexts"/> catalog, so the core never stores or translates module wording.
/// </summary>
/// <remarks>
/// Resolved per tenant and only while the module is ACTIVE, like <see cref="ModuleVocabularies"/>: the mask survives
/// deactivation (ADR 0740), but an inactive module's hint would be an affordance whose owner answers 404. A key the
/// catalog does not carry is a Warning naming both halves — the field still works, it just shows no hint.
/// </remarks>
public static class ModuleFieldHints
{
    public static async Task<IReadOnlyDictionary<(Guid MaskId, string FieldName), string>> ForTenantAsync(
        IReadOnlyList<ModuleLoader.LoadedModule> modules,
        AlcifraDbContext dbContext,
        ILogger logger,
        DateTimeOffset now,
        CultureInfo culture,
        CancellationToken cancellationToken)
    {
        var declaring = modules
            .Where(m => m.Module.Masks.Any(mask => mask.Fields.Any(f => !string.IsNullOrWhiteSpace(f.ValidationHintKey))))
            .ToList();
        if (declaring.Count == 0)
        {
            return new Dictionary<(Guid, string), string>();
        }

        var active = await ModuleActivationCheck.ActiveIdsAsync(
            dbContext, declaring.Select(m => m.Module.ModuleId).ToList(), now, cancellationToken);

        var map = new Dictionary<(Guid, string), string>();
        foreach (var loaded in declaring.Where(m => active.Contains(m.Module.ModuleId)))
        {
            foreach (var mask in loaded.Module.Masks)
            {
                foreach (var field in mask.Fields.Where(f => !string.IsNullOrWhiteSpace(f.ValidationHintKey)))
                {
                    if (Resolve(loaded.Module, field.ValidationHintKey!, culture) is { } text)
                    {
                        map[(mask.MaskId, field.Name)] = text;
                        continue;
                    }

                    logger.LogWarning(
                        "Module {ModuleId} declares validation hint key {HintKey} for field {Mask}.{Field}, but its LocalizedTexts carries no such text for {Culture} or en — the field editor will show NO hint.",
                        loaded.Module.ModuleId, field.ValidationHintKey, mask.Name, field.Name, culture.TwoLetterISOLanguageName);
                }
            }
        }

        return map;
    }

    private static string? Resolve(IIndustryModule module, string key, CultureInfo culture)
    {
        var catalog = module.LocalizedTexts;
        var language = culture.TwoLetterISOLanguageName;
        foreach (var candidate in new[] { language, "en" }.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (catalog.TryGetValue(candidate, out var texts)
                && texts.TryGetValue(key, out var text)
                && !string.IsNullOrWhiteSpace(text))
            {
                return text;
            }
        }

        return null;
    }
}
