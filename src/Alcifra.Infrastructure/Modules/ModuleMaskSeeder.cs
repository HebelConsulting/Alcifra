using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Alcifra.Domain.Masks;
using Alcifra.Infrastructure.Persistence;
using Alcifra.ModuleAbi;

namespace Alcifra.Infrastructure.Modules;

/// <summary>
/// Seeds a module's masks into one tenant (ADRs 0740/0741) — the declarative half of activation, run at
/// activation and healed on upgrade the way the core's own well-known masks are. Idempotent; the masks are
/// permanent tenant data thereafter (deactivation removes behaviour, never masks).
/// </summary>
public sealed class ModuleMaskSeeder
{
    private readonly AlcifraDbContext _dbContext;
    private readonly ILogger<ModuleMaskSeeder> _logger;

    public ModuleMaskSeeder(AlcifraDbContext dbContext, ILogger<ModuleMaskSeeder> logger)
    {
        _dbContext = dbContext;
        _logger = logger;
    }

    public async Task SeedAsync(IIndustryModule module, Guid tenantId, CancellationToken cancellationToken = default)
    {
        // Masks first, containment second: a declaration may name a SIBLING mask of the same module (an
        // aircraft admitting its logbook), which does not exist until the first pass has run.
        foreach (var seed in module.Masks)
        {
            await EnsureMaskAsync(module.ModuleId, seed, tenantId, cancellationToken);
        }

        foreach (var seed in module.Masks)
        {
            await ReconcileContainmentAsync(module.ModuleId, seed, tenantId, cancellationToken);
            await ReconcileAcceptedMasksAsync(module.ModuleId, seed, tenantId, cancellationToken);
        }
    }

    private async Task EnsureMaskAsync(string moduleId, ModuleMaskSeed seed, Guid tenantId, CancellationToken cancellationToken)
    {
        foreach (var field in seed.Fields)
        {
            ValidatePattern(moduleId, seed.Name, field);
        }

        var mask = await _dbContext.Masks.IgnoreQueryFilters(["TenantFilter"])
            .SingleOrDefaultAsync(m => m.TenantId == tenantId && m.Id == seed.MaskId, cancellationToken);
        if (mask is null)
        {
            _dbContext.Masks.Add(new Mask
            {
                Id = seed.MaskId,
                TenantId = tenantId,
                CreatedAt = DateTimeOffset.UtcNow,
                IsFolderMask = seed.IsFolderMask,
                IsBookable = seed.IsBookable,
                RepresentsPrincipalField = seed.RepresentsPrincipalField,
                AdmitsOnlyDeclaredChildren = seed.AdmitsOnlyDeclaredChildren,
            });

            var version = new MaskVersion
            {
                Id = Guid.NewGuid(),
                TenantId = tenantId,
                MaskId = seed.MaskId,
                Name = seed.Name,
                CreatedAt = DateTimeOffset.UtcNow,
            };
            _dbContext.MaskVersions.Add(version);
            for (var i = 0; i < seed.Fields.Count; i++)
            {
                _dbContext.FieldDefinitions.Add(NewField(version, seed.Fields[i], tenantId, i));
            }

            await _dbContext.SaveChangesAsync(cancellationToken);
            return;
        }

        // The heal half (the #664 lesson: a fact added later reaches only new tenants unless the heal
        // carries it too). Structure facts are assigned unconditionally — the module's seed is the
        // authority for its own masks, exactly as the core's well-known table is for the core's.
        if (mask.IsFolderMask != seed.IsFolderMask || mask.IsBookable != seed.IsBookable
            || mask.AdmitsOnlyDeclaredChildren != seed.AdmitsOnlyDeclaredChildren
            // Healed like the rest (ADR 0757): a module that starts declaring whom its documents represent
            // must take effect on tenants where the mask already exists, or the mapping only ever appears on
            // tenants activated afterwards.
            || mask.RepresentsPrincipalField != seed.RepresentsPrincipalField)
        {
            mask.IsFolderMask = seed.IsFolderMask;
            mask.IsBookable = seed.IsBookable;
            mask.AdmitsOnlyDeclaredChildren = seed.AdmitsOnlyDeclaredChildren;
            mask.RepresentsPrincipalField = seed.RepresentsPrincipalField;
        }

        var current = await _dbContext.MaskVersions.IgnoreQueryFilters(["TenantFilter"])
            .SingleAsync(v => v.TenantId == tenantId && v.MaskId == seed.MaskId && v.IsCurrent, cancellationToken);

        // The mask's NAME heals too (module ADR 0008): a module that renames a mask would otherwise leave
        // every tenant that activated an earlier version showing the old name forever. Renamed in place on the
        // current version like the core's own RenameIfNeededAsync; a name another version already carries is
        // left alone with a warning so the unique (TenantId, Name) index cannot fail the startup backfill.
        if (current.Name != seed.Name)
        {
            var collision = await _dbContext.MaskVersions.IgnoreQueryFilters(["TenantFilter"])
                .AnyAsync(v => v.TenantId == tenantId && v.Id != current.Id && v.Name == seed.Name, cancellationToken);
            if (collision)
            {
                _logger.LogWarning(
                    "Module {ModuleId}: mask {MaskId} in tenant {TenantId} stays named {OldName}: another mask already carries {NewName}",
                    moduleId, seed.MaskId, tenantId, current.Name, seed.Name);
            }
            else
            {
                _logger.LogInformation("Module {ModuleId}: renaming mask {MaskId} in tenant {TenantId} from {OldName} to {NewName}",
                    moduleId, seed.MaskId, tenantId, current.Name, seed.Name);
                current.Name = seed.Name;
            }
        }

        var existingFields = await _dbContext.FieldDefinitions.IgnoreQueryFilters(["TenantFilter"])
            .Where(f => f.TenantId == tenantId && f.MaskVersionId == current.Id)
            .ToListAsync(cancellationToken);

        // The seed list's index IS the display order (ADR 0761) — corrected in place, unconditionally, the
        // same way IsFolderMask/IsBookable are above: the module's seed is the authority for its own masks.
        for (var i = 0; i < seed.Fields.Count; i++)
        {
            if (existingFields.FirstOrDefault(f => string.Equals(f.Name, seed.Fields[i].Name, StringComparison.Ordinal)) is { } defined
                && defined.SortOrder != i)
            {
                defined.SortOrder = i;
            }
        }

        for (var i = 0; i < seed.Fields.Count; i++)
        {
            var field = seed.Fields[i];
            if (existingFields.FirstOrDefault(f => string.Equals(f.Name, field.Name, StringComparison.Ordinal)) is { } existing)
            {
                HealValidationConstraints(existing, field);
                await RetypeAsync(moduleId, existing, field, tenantId, cancellationToken);
                continue;
            }

            if (field.IsRequired)
            {
                // A required field arriving on a worn mask would invalidate every existing document — the
                // same refusal the core's own heal makes, loudly rather than by quiet damage.
                throw new InvalidOperationException(
                    $"Module '{moduleId}' adds REQUIRED field '{field.Name}' to existing mask '{seed.Name}' — "
                    + "a required field cannot be healed onto documents that already exist. Ship it optional, "
                    + "or migrate via a new mask.");
            }

            _logger.LogInformation("Module {ModuleId}: healing field {Field} onto mask {Mask} in tenant {TenantId}.",
                moduleId, field.Name, seed.Name, tenantId);
            _dbContext.FieldDefinitions.Add(NewField(current, field, tenantId, i));
        }

        await _dbContext.SaveChangesAsync(cancellationToken);
    }

    /// <summary>
    /// A Text field the seed now declares a Toggle or a DocumentReference becomes one, its stored values with it (ADR
    /// 1047, #2168): the only retypings a seed may ask for, since the seed is the authority for its own masks and these
    /// have a safe reading of what is stored. A toggle reads every value: whatever does not say yes is disabled, as it read
    /// before. A reference reads only document ids, so one value that is not an id leaves the field Text, with a warning.
    /// </summary>
    private async Task RetypeAsync(string moduleId, FieldDefinition existing, ModuleFieldSeed field, Guid tenantId, CancellationToken cancellationToken)
    {
        var wanted = ParseDataType(field.DataType);
        if (existing.DataType != FieldDataType.Text || wanted is not (FieldDataType.Toggle or FieldDataType.DocumentReference))
        {
            return;
        }

        var values = await _dbContext.FieldValues.IgnoreQueryFilters(["TenantFilter"])
            .Where(v => v.TenantId == tenantId && v.FieldDefinitionId == existing.Id)
            .ToListAsync(cancellationToken);
        if (wanted == FieldDataType.DocumentReference && values.Any(v => !Guid.TryParse(v.Value, out _)))
        {
            _logger.LogWarning(
                "Module {ModuleId}: field {Field} stays Text in tenant {TenantId}: the seed declares a document reference, and a stored value is not a document id.",
                moduleId, field.Name, tenantId);
            return;
        }

        _logger.LogInformation("Module {ModuleId}: field {Field} becomes {DataType} in tenant {TenantId}.", moduleId, field.Name, wanted, tenantId);
        existing.DataType = wanted;
        if (wanted == FieldDataType.Toggle)
        {
            foreach (var value in values)
            {
                value.Value = value.Value.Trim().ToLowerInvariant() is "yes" or "true" or "on" or "1" ? "true" : "false";
            }
        }
    }

    /// <summary>
    /// The mask's containment rows, reconciled to the seed (ABI 0.8, ADR 0762): the module is the authority
    /// for its OWN mask's two row families — the children its folder admits, and the parents it may live
    /// under — so missing rows are added and stale ones removed, both scoped strictly to this mask id. The
    /// core's own reconcile cannot fight this: it deletes only rows whose BOTH endpoints are well-known.
    /// A bookable mask's Schedule is derived from IsBookable at rule-load, never written as a row here.
    /// </summary>
    private async Task ReconcileContainmentAsync(string moduleId, ModuleMaskSeed seed, Guid tenantId, CancellationToken cancellationToken)
    {
        // A row may only be written once BOTH masks exist for the tenant (the FK demands it — the core's own
        // containment pass makes the same guard). A declared id with no mask is a module bug worth a Warning
        // rather than a silent skip: the folder would quietly admit less than the module believes.
        var present = await PresentMasksAsync(tenantId, cancellationToken);
        var wantedChildren = Present(moduleId, seed, present, seed.AdmittedChildren, "admitted child");
        var existingChildren = await _dbContext.MaskAdmittedChildren.IgnoreQueryFilters(["TenantFilter"])
            .Where(c => c.TenantId == tenantId && c.FolderMaskId == seed.MaskId)
            .ToListAsync(cancellationToken);
        foreach (var childId in wantedChildren.Where(id => existingChildren.All(e => e.ChildMaskId != id)))
        {
            _dbContext.MaskAdmittedChildren.Add(new Domain.Masks.MaskAdmittedChild
            {
                Id = Guid.NewGuid(),
                TenantId = tenantId,
                FolderMaskId = seed.MaskId,
                ChildMaskId = childId,
            });
        }

        _dbContext.MaskAdmittedChildren.RemoveRange(existingChildren.Where(e => !wantedChildren.Contains(e.ChildMaskId)));

        var wantedParents = Present(moduleId, seed, present, seed.AllowedParents, "allowed parent");
        var existingParents = await _dbContext.MaskAllowedParents.IgnoreQueryFilters(["TenantFilter"])
            .Where(p => p.TenantId == tenantId && p.MaskId == seed.MaskId)
            .ToListAsync(cancellationToken);
        foreach (var parentId in wantedParents.Where(id => existingParents.All(e => e.ParentMaskId != id)))
        {
            _dbContext.MaskAllowedParents.Add(new Domain.Masks.MaskAllowedParent
            {
                Id = Guid.NewGuid(),
                TenantId = tenantId,
                MaskId = seed.MaskId,
                ParentMaskId = parentId,
            });
        }

        _dbContext.MaskAllowedParents.RemoveRange(existingParents.Where(e => !wantedParents.Contains(e.ParentMaskId)));
        await _dbContext.SaveChangesAsync(cancellationToken);
    }

    /// <summary>
    /// The accepted-mask rows of the fields on the mask's current version, reconciled to the seed (ABI 2.1, ADR 1068): after
    /// the first pass, because a field may name a sibling mask. The module is the authority for its own fields, so missing
    /// rows are added and stale ones removed. Values already stored are not touched (ADR 1068: only a write is checked).
    /// </summary>
    private async Task ReconcileAcceptedMasksAsync(string moduleId, ModuleMaskSeed seed, Guid tenantId, CancellationToken cancellationToken)
    {
        var current = await _dbContext.MaskVersions.IgnoreQueryFilters(["TenantFilter"])
            .SingleAsync(v => v.TenantId == tenantId && v.MaskId == seed.MaskId && v.IsCurrent, cancellationToken);
        var fields = await _dbContext.FieldDefinitions.IgnoreQueryFilters(["TenantFilter"])
            .Where(f => f.TenantId == tenantId && f.MaskVersionId == current.Id)
            .ToListAsync(cancellationToken);
        var fieldIds = fields.Select(f => f.Id).ToList();
        var existing = await _dbContext.FieldDefinitionAcceptedMasks.IgnoreQueryFilters(["TenantFilter"])
            .Where(a => a.TenantId == tenantId && fieldIds.Contains(a.FieldDefinitionId))
            .ToListAsync(cancellationToken);
        var present = await PresentMasksAsync(tenantId, cancellationToken);

        foreach (var field in fields)
        {
            var declared = seed.Fields.FirstOrDefault(f => string.Equals(f.Name, field.Name, StringComparison.Ordinal))?.AcceptedMasks;
            if (declared is { Count: > 0 } && field.DataType != FieldDataType.DocumentReference)
            {
                _logger.LogWarning(
                    "Module {ModuleId}: field {Field} of mask {Mask} names accepted masks but is {DataType}, not a document reference — skipped.",
                    moduleId, field.Name, seed.Name, field.DataType);
                declared = null;
            }

            var wanted = Present(moduleId, seed, present, declared, "accepted mask");
            var rows = existing.Where(a => a.FieldDefinitionId == field.Id).ToList();
            foreach (var maskId in wanted.Where(id => rows.All(r => r.MaskId != id)))
            {
                _dbContext.FieldDefinitionAcceptedMasks.Add(new FieldDefinitionAcceptedMask
                {
                    Id = Guid.NewGuid(),
                    TenantId = tenantId,
                    FieldDefinitionId = field.Id,
                    MaskId = maskId,
                });
            }

            _dbContext.FieldDefinitionAcceptedMasks.RemoveRange(rows.Where(r => !wanted.Contains(r.MaskId)));
        }

        await _dbContext.SaveChangesAsync(cancellationToken);
    }

    private async Task<HashSet<Guid>> PresentMasksAsync(Guid tenantId, CancellationToken cancellationToken) =>
        (await _dbContext.Masks.IgnoreQueryFilters(["TenantFilter"])
            .Where(m => m.TenantId == tenantId)
            .Select(m => m.Id)
            .ToListAsync(cancellationToken)).ToHashSet();

    private HashSet<Guid> Present(string moduleId, ModuleMaskSeed seed, HashSet<Guid> present, IReadOnlyList<Guid>? declared, string family)
    {
        var wanted = (declared ?? []).ToHashSet();
        foreach (var absent in wanted.Where(id => !present.Contains(id)))
        {
            _logger.LogWarning(
                "Module {ModuleId}: mask {Mask} declares {Family} {Declared}, which this tenant has no mask for — skipped.",
                moduleId, seed.Name, family, absent);
        }

        wanted.IntersectWith(present);
        return wanted;
    }

    private static FieldDefinition NewField(MaskVersion version, ModuleFieldSeed field, Guid tenantId, int sortOrder) => new()
    {
        Id = Guid.NewGuid(),
        TenantId = tenantId,
        MaskVersionId = version.Id,
        SortOrder = sortOrder,
        Name = field.Name,
        DataType = ParseDataType(field.DataType),
        IsRequired = field.IsRequired,
        IsList = field.IsList,
        FormatPattern = field.FormatPattern,
        MaxTextLength = field.MaxTextLength,
        MinValue = field.MinValue,
        MaxValue = field.MaxValue,
        CreatedAt = DateTimeOffset.UtcNow,
    };

    // The seed is the authority for its own masks' validation facts too (ABI 2.10, core ADR 1199): constraints added
    // or changed after activation reach existing tenants on the next startup heal, exactly as SortOrder does. Clearing
    // a constraint in the seed clears it here. A malformed pattern is a module bug, refused loudly rather than left to
    // throw inside SaveChanges on the first value ever written.
    private static void ValidatePattern(string moduleId, string maskName, ModuleFieldSeed field)
    {
        if (field.FormatPattern is not { Length: > 0 } pattern)
        {
            return;
        }

        try
        {
            _ = new System.Text.RegularExpressions.Regex(pattern);
        }
        catch (ArgumentException exception)
        {
            throw new InvalidOperationException(
                $"Module '{moduleId}' declares an invalid format pattern for field '{field.Name}' of mask '{maskName}'.", exception);
        }
    }

    private static void HealValidationConstraints(FieldDefinition existing, ModuleFieldSeed field)
    {
        if (existing.FormatPattern != field.FormatPattern)
        {
            existing.FormatPattern = field.FormatPattern;
        }

        if (existing.MaxTextLength != field.MaxTextLength)
        {
            existing.MaxTextLength = field.MaxTextLength;
        }

        if (existing.MinValue != field.MinValue)
        {
            existing.MinValue = field.MinValue;
        }

        if (existing.MaxValue != field.MaxValue)
        {
            existing.MaxValue = field.MaxValue;
        }
    }

    // By NAME across the boundary (the ABI's deliberate choice): a pinned enum ordinal compiled into a
    // module would re-type stored fields the day the core appends a value. Unknown names are refused
    // loudly — a module written against a newer minor knows types this host does not.
    private static FieldDataType ParseDataType(string name) =>
        Enum.TryParse<FieldDataType>(name, ignoreCase: false, out var type)
            ? type
            : throw new InvalidOperationException($"Unknown field data type '{name}' — this host's ABI knows: {string.Join(", ", Enum.GetNames<FieldDataType>())}.");
}
