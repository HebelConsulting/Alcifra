using Microsoft.EntityFrameworkCore;
using Alcifra.Domain.Documents;
using Alcifra.Domain.Groups;
using Alcifra.Domain.ServiceAccounts;
using Alcifra.Domain.Users;
using Alcifra.Domain.Masks;
using Alcifra.Domain.Tenants;
using Alcifra.Infrastructure.Persistence;

namespace Alcifra.Api.Documents;

internal readonly record struct PrincipalRef(Guid? UserId, Guid? ServiceAccountId);

internal sealed record ArchiveMask(Guid MaskId, bool WellKnown, ArchiveMaskVersion Version, List<ArchiveField> Fields);
internal sealed record ArchiveMaskVersion(Guid MaskVersionId, string Name, int VersionNumber, int? ReviewSlaDays, int? RetentionYears, string? DefaultSensitivityLabel);
// `IsList` is ADDITIVE and FormatVersion deliberately stays 2 — the same call issue #383's "mentions" made.
// An archive written before #703 simply has no `isList` property, which deserializes to false: exactly
// what every field in it was. Bumping the version would refuse those archives to gain nothing (#703).
internal sealed record ArchiveField(Guid FieldDefinitionId, string Name, int DataType, bool IsRequired, bool IsList, string? FormatPattern, int? MaxTextLength, string? MinValue, string? MaxValue);
internal sealed record ArchivePrincipals(List<ArchiveUser> Users, List<ArchiveServiceAccount> ServiceAccounts, List<ArchiveGroup> Groups, List<ArchiveMembership>? Memberships)
{
    public List<ArchiveMembership> Memberships { get; init; } = Memberships ?? [];
}
internal sealed record ArchiveUser(Guid Id, string Email, string DisplayName, bool IsActive, int? ClearanceRank);
internal sealed record ArchiveServiceAccount(Guid Id, string Name, bool IsActive, int? ClearanceRank);
internal sealed record ArchiveGroup(Guid Id, string Name, int? ClearanceRank);
internal sealed record ArchiveLabel(string Name, int Rank, string? Color, bool Watermark);
internal sealed record ArchiveMembership(Guid GroupId, Guid UserId);

internal sealed record MaskMapping(Guid MaskId, Guid MaskVersionId, Dictionary<Guid, Guid> Fields, bool Created = false);

/// <summary>
/// Answers "who, or what, is this archive's principal / mask / label in THIS tenant?" for an import.
/// </summary>
/// <remarks>
/// <para>
/// Split out of <see cref="RepositoryImporter"/>, which was on the 1000-line debt list. Resolving identities
/// across two tenants is a different job from walking a zip and writing documents: every method here answers a
/// question about the DESTINATION tenant, and none of them knows about archive entries, blobs, the four import
/// phases, or the single transaction the importer runs them inside.
/// </para>
/// <para>
/// Every mapping is match-or-placeholder, and the placeholder is always DEACTIVATED. An ACL naming a group the
/// target tenant does not have must survive the import — otherwise a permission silently disappears — but a
/// principal nobody has vouched for must not be able to sign in, so the row exists and cannot be used until an
/// administrator says otherwise (ADR "ACL in export/import").
/// </para>
/// <para>
/// The per-entity methods (Ensure*) are the one implementation: the bulk import methods and the granular
/// source-exporter migration operations (ADR 1231, slice 3) both call them, so a mapping rule cannot drift
/// between the archive path and the batch-sync path.
/// </para>
/// </remarks>
internal sealed class ArchiveIdentityMapper(AlcifraDbContext dbContext)
{
    private readonly AlcifraDbContext _dbContext = dbContext;

    // Matches each archived group by name, creating a deactivated (empty) placeholder if absent — so an ACL grant
    // to a group survives the import even when the target tenant doesn't have that group yet.
    internal async Task<Guid> EnsureGroupAsync(ArchiveGroup group, Guid tenantId, CancellationToken cancellationToken) =>
        (await EnsureGroupWithStateAsync(group, tenantId, cancellationToken)).Id;

    internal async Task<(Guid Id, bool Created)> EnsureGroupWithStateAsync(ArchiveGroup group, Guid tenantId, CancellationToken cancellationToken)
    {
        var existing = await _dbContext.Groups.FirstOrDefaultAsync(g => g.Name == group.Name && g.ParentGroupId == null, cancellationToken);
        var created = existing is null;
        if (existing is null)
        {
            existing = new Group { Id = Guid.NewGuid(), TenantId = tenantId, Name = group.Name, CreatedAt = DateTimeOffset.UtcNow };
            _dbContext.Groups.Add(existing);
        }

        // Clearance travels with permissions, applied max-never-lower (ADR "Classification in export/import").
        if (group.ClearanceRank is { } rank)
        {
            existing.ClearanceRank = Math.Max(existing.ClearanceRank, rank);
        }

        return (existing.Id, created);
    }

    internal async Task<Dictionary<Guid, Guid>> MapGroupsAsync(List<ArchiveGroup> groups, Guid tenantId, CancellationToken cancellationToken)
    {
        var map = new Dictionary<Guid, Guid>();
        foreach (var group in groups)
        {
            map[group.Id] = await EnsureGroupAsync(group, tenantId, cancellationToken);
        }

        await _dbContext.SaveChangesAsync(cancellationToken);
        return map;
    }

    internal async Task<Guid> EnsureLabelAsync(ArchiveLabel label, Guid tenantId, CancellationToken cancellationToken) =>
        (await EnsureLabelWithStateAsync(label, tenantId, cancellationToken)).Id;

    internal async Task<(Guid Id, bool Created)> EnsureLabelWithStateAsync(ArchiveLabel label, Guid tenantId, CancellationToken cancellationToken)
    {
        var existing = _dbContext.SensitivityLabelDefinitions.Local.FirstOrDefault(l => l.Name == label.Name)
            ?? await _dbContext.SensitivityLabelDefinitions.FirstOrDefaultAsync(l => l.Name == label.Name, cancellationToken);
        var created = existing is null;
        if (existing is null)
        {
            existing = new SensitivityLabelDefinition
            {
                Id = Guid.NewGuid(),
                TenantId = tenantId,
                Name = label.Name,
                Rank = label.Rank,
                Color = label.Color,
                Watermark = label.Watermark,
                CreatedAt = DateTimeOffset.UtcNow,
            };
            _dbContext.SensitivityLabelDefinitions.Add(existing);
        }

        return (existing.Id, created);
    }

    // Ensures each archived sensitivity label exists in the destination tenant (created by name if absent, with
    // the archived rank/colour/watermark; an existing label's config is left untouched), returning a name → id map
    // — see ADR "Classification in export/import". Committed here so documents + mask defaults can reference the ids.
    internal async Task<Dictionary<string, Guid>> EnsureLabelsAsync(List<ArchiveLabel> labels, Guid tenantId, CancellationToken cancellationToken)
    {
        var map = new Dictionary<string, Guid>(StringComparer.Ordinal);
        if (labels.Count == 0)
        {
            return map;
        }

        foreach (var label in labels)
        {
            map[label.Name] = await EnsureLabelAsync(label, tenantId, cancellationToken);
        }

        await _dbContext.SaveChangesAsync(cancellationToken);
        return map;
    }

    internal async Task<Guid> EnsureUserAsync(ArchiveUser user, Guid tenantId, bool includePermissions, CancellationToken cancellationToken) =>
        (await EnsureUserWithStateAsync(user, tenantId, includePermissions, cancellationToken)).Id;

    internal async Task<(Guid Id, bool Created)> EnsureUserWithStateAsync(ArchiveUser user, Guid tenantId, bool includePermissions, CancellationToken cancellationToken)
    {
        var normalized = user.Email.ToUpperInvariant();
        var existing = await _dbContext.Users.FirstOrDefaultAsync(u => u.NormalizedEmail == normalized, cancellationToken);
        var created = existing is null;
        if (existing is null)
        {
            existing = new User
            {
                Id = Guid.NewGuid(),
                TenantId = tenantId,
                Email = user.Email,
                DisplayName = user.DisplayName,
                IsActive = false,
                CreatedAt = DateTimeOffset.UtcNow,
                ImapShowAllDocuments = await _dbContext.Tenants.Where(t => t.Id == tenantId).Select(t => t.ImapShowAllDocumentsDefault).SingleAsync(cancellationToken),
            };
            _dbContext.Users.Add(existing);
        }

        // Clearance travels with permissions, applied max-never-lower (ADR "Classification in export/import").
        if (includePermissions && user.ClearanceRank is { } rank)
        {
            existing.ClearanceRank = Math.Max(existing.ClearanceRank, rank);
        }

        return (existing.Id, created);
    }

    internal async Task<Guid> EnsureServiceAccountAsync(ArchiveServiceAccount svc, Guid tenantId, bool includePermissions, CancellationToken cancellationToken) =>
        (await EnsureServiceAccountWithStateAsync(svc, tenantId, includePermissions, cancellationToken)).Id;

    internal async Task<(Guid Id, bool Created)> EnsureServiceAccountWithStateAsync(ArchiveServiceAccount svc, Guid tenantId, bool includePermissions, CancellationToken cancellationToken)
    {
        var existing = await _dbContext.ServiceAccounts.FirstOrDefaultAsync(s => s.Name == svc.Name, cancellationToken);
        var created = existing is null;
        if (existing is null)
        {
            existing = new ServiceAccount
            {
                Id = Guid.NewGuid(),
                TenantId = tenantId,
                Name = svc.Name,
                OpenIddictApplicationClientId = $"imported:{Guid.NewGuid():N}",
                IsActive = false,
                CreatedAt = DateTimeOffset.UtcNow,
            };
            _dbContext.ServiceAccounts.Add(existing);
        }

        if (includePermissions && svc.ClearanceRank is { } rank)
        {
            existing.ClearanceRank = Math.Max(existing.ClearanceRank, rank);
        }

        return (existing.Id, created);
    }

    // Matches each archived user by email (else a deactivated placeholder) and each service account by name (else
    // a deactivated placeholder with an inert client id). Returns archive-principal-id → target-id, keyed for
    // both principal kinds (ids are Guids, so one map is unambiguous).
    internal async Task<Dictionary<Guid, PrincipalRef>> MapPrincipalsAsync(ArchivePrincipals principals, Guid tenantId, bool includePermissions, CancellationToken cancellationToken)
    {
        var map = new Dictionary<Guid, PrincipalRef>();

        foreach (var user in principals.Users)
        {
            map[user.Id] = new PrincipalRef(await EnsureUserAsync(user, tenantId, includePermissions, cancellationToken), null);
        }

        foreach (var svc in principals.ServiceAccounts)
        {
            map[svc.Id] = new PrincipalRef(null, await EnsureServiceAccountAsync(svc, tenantId, includePermissions, cancellationToken));
        }

        return map;
    }

    internal async Task<MaskMapping?> EnsureMaskAsync(
        ArchiveMask mask, Guid tenantId, IReadOnlyDictionary<string, Guid>? labelMap,
        HashSet<string>? takenNames, CancellationToken cancellationToken)
    {
        if (mask.WellKnown)
        {
            var current = await _dbContext.MaskVersions.FirstOrDefaultAsync(m => m.MaskId == mask.MaskId && m.IsCurrent, cancellationToken);
            if (current is null)
            {
                return null; // the well-known mask isn't present (shouldn't happen after seeding) — drop the mapping
            }

            var targetFields = await _dbContext.FieldDefinitions.Where(f => f.MaskVersionId == current.Id).ToListAsync(cancellationToken);
            var fields = new Dictionary<Guid, Guid>();
            foreach (var field in mask.Fields)
            {
                if (targetFields.FirstOrDefault(t => t.Name == field.Name) is { } match)
                {
                    fields[field.FieldDefinitionId] = match.Id;
                }
            }

            return new MaskMapping(current.MaskId, current.Id, fields, Created: false);
        }

        takenNames ??= (await _dbContext.MaskVersions.Where(m => m.IsCurrent).Select(m => m.Name).ToListAsync(cancellationToken)).ToHashSet(StringComparer.Ordinal);
        var newMask = new Mask { Id = Guid.NewGuid(), TenantId = tenantId, CreatedAt = DateTimeOffset.UtcNow };
        var name = RepositoryImportWriter.UniqueName(mask.Version.Name, takenNames);
        takenNames.Add(name);
        // A custom mask's default sensitivity label (ADR "Classification in export/import") resolves by name;
        // a well-known mask (merged above) keeps the destination's own default rather than being overwritten.
        Guid? defaultLabelId = null;
        if (mask.Version.DefaultSensitivityLabel is { } dl)
        {
            if (labelMap is not null)
            {
                defaultLabelId = labelMap.TryGetValue(dl, out var lid) ? lid : null;
            }
            else
            {
                defaultLabelId = await _dbContext.SensitivityLabelDefinitions
                    .Where(l => l.Name == dl).Select(l => (Guid?)l.Id).FirstOrDefaultAsync(cancellationToken);
            }
        }

        var newVersion = new MaskVersion
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            MaskId = newMask.Id,
            Name = name,
            ReviewSlaDays = mask.Version.ReviewSlaDays,
            RetentionYears = mask.Version.RetentionYears,
            DefaultSensitivityLabelId = defaultLabelId,
            CreatedAt = DateTimeOffset.UtcNow,
        };
        _dbContext.Masks.Add(newMask);
        _dbContext.MaskVersions.Add(newVersion);

        var fieldMap = new Dictionary<Guid, Guid>();
        foreach (var field in mask.Fields)
        {
            var newField = new FieldDefinition
            {
                Id = Guid.NewGuid(),
                TenantId = tenantId,
                MaskVersionId = newVersion.Id,
                Name = field.Name,
                DataType = (FieldDataType)field.DataType,
                IsRequired = field.IsRequired,
                IsList = field.IsList,
                FormatPattern = field.FormatPattern,
                MaxTextLength = field.MaxTextLength,
                MinValue = field.MinValue,
                MaxValue = field.MaxValue,
                CreatedAt = DateTimeOffset.UtcNow,
            };
            _dbContext.FieldDefinitions.Add(newField);
            fieldMap[field.FieldDefinitionId] = newField.Id;
        }

        return new MaskMapping(newMask.Id, newVersion.Id, fieldMap, Created: true);
    }

    // Well-known masks merge into the target's current version (fields matched by name); custom masks are created
    // fresh. Returns archive-MaskVersionId → target-MaskVersionId and archive-FieldDefinitionId → target-FieldDefinitionId.
    internal async Task<(Dictionary<Guid, Guid> MaskVersions, Dictionary<Guid, Guid> Fields)> MapMasksAsync(List<ArchiveMask> masks, Guid tenantId, IReadOnlyDictionary<string, Guid> labelMap, CancellationToken cancellationToken)
    {
        var maskVersionMap = new Dictionary<Guid, Guid>();
        var fieldMap = new Dictionary<Guid, Guid>();
        var takenNames = (await _dbContext.MaskVersions.Where(m => m.IsCurrent).Select(m => m.Name).ToListAsync(cancellationToken)).ToHashSet(StringComparer.Ordinal);

        foreach (var mask in masks)
        {
            if (await EnsureMaskAsync(mask, tenantId, labelMap, takenNames, cancellationToken) is not { } mapping)
            {
                continue;
            }

            maskVersionMap[mask.Version.MaskVersionId] = mapping.MaskVersionId;
            foreach (var (sourceFieldId, targetFieldId) in mapping.Fields)
            {
                fieldMap[sourceFieldId] = targetFieldId;
            }
        }

        return (maskVersionMap, fieldMap);
    }
}
