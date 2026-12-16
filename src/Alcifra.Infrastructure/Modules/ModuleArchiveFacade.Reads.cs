using Microsoft.EntityFrameworkCore;
using Alcifra.Application.Abstractions;
using Alcifra.Domain.Documents;
using Alcifra.Infrastructure.Persistence;
using Alcifra.ModuleAbi;

namespace Alcifra.Infrastructure.Modules;

/// <summary>The facade's reads: a document, a folder's children, documents by mask and the module's own settings.</summary>
public sealed partial class ModuleArchiveFacade
{
    /// <summary>
    /// The reads' gate (ADR 0736): when MODULE code is running (the identity accessor names it — set at
    /// the controller gate, the engine, the rebuild endpoint), a document is visible exactly when the
    /// module's own principal holds CanSee on it. An ungranted module honestly reads NOTHING — the
    /// licensing act is a consent act, and the grants are the consent. A null module id is core-internal
    /// use (license stamping), which stays ungated: the core is not a tenant of its own consent machinery.
    /// Writes deliberately keep the CALLER's attribution — a filed return is the pilot's record; the
    /// module is only the how (owner-decided 2026-09-04).
    /// </summary>
    private async Task<IReadOnlyDictionary<Guid, EffectiveRights>?> ModuleVisibilityAsync(
        IReadOnlyCollection<Guid> documentIds, CancellationToken cancellationToken)
    {
        if (_identity?.ModuleId is not { } moduleId || _rights is null)
        {
            return null; // core-internal: ungated
        }

        var key = (_dbContext.CurrentTenantId, moduleId);
        if (!_principals.TryGetValue(key, out var resolved))
        {
            resolved = (await ModulePrincipal.FindAsync(_dbContext, moduleId, cancellationToken))?.Id;
            _principals[key] = resolved;
        }

        if (resolved is not { } principalId)
        {
            // No principal means never activated here — nothing was consented, nothing is visible.
            return new Dictionary<Guid, EffectiveRights>();
        }

        // Its grants, a folder of its own that a person made in their space (#2132, ADR 1045), and every document
        // wearing a mask it declared as projected (ABI 2.7, ADR 1175 — a core mask included).
        var declarations = _services?.GetService(typeof(IModuleMaskDeclarations)) as IModuleMaskDeclarations;
        var masks = declarations?.MasksOf(moduleId) ?? new HashSet<Guid>();
        return await ModuleReach.ForPrincipalAsync(_dbContext, _rights, masks, principalId, documentIds, cancellationToken,
            declarations?.ProjectedMasksOf(moduleId));
    }

    private async Task<bool> ModuleMaySeeAsync(Guid documentId, CancellationToken cancellationToken)
    {
        var visibility = await ModuleVisibilityAsync([documentId], cancellationToken);
        return visibility is null || (visibility.TryGetValue(documentId, out var r) && r.CanSee);
    }

    public async Task<Guid?> GetStandardRepositoryAsync(CancellationToken cancellationToken = default)
    {
        var tenantId = _dbContext.CurrentTenantId;
        return tenantId is null
            ? null
            : await _dbContext.Tenants
                .Where(t => t.Id == tenantId)
                .Select(t => t.StandardRepositoryId)
                .FirstOrDefaultAsync(cancellationToken);
    }

    public async Task<ModuleDocument?> GetDocumentAsync(Guid documentId, CancellationToken cancellationToken = default)
    {
        var document = await _dbContext.Documents
            .Where(d => d.Id == documentId)
            .Select(d => new { d.Id, d.ParentId, d.Name, d.MaskVersionId, d.CreatedAt, d.PersonalRootOwnerId })
            .SingleOrDefaultAsync(cancellationToken);
        if (document is null || !await ModuleMaySeeAsync(documentId, cancellationToken))
        {
            // Ungranted reads exactly like nonexistent (ADR 0543's absence semantics, for module eyes).
            return null;
        }

        var fields = await FieldsOfAsync(document.Id, cancellationToken);
        return new ModuleDocument(
            document.Id,
            document.ParentId,
            document.Name,
            await MaskIdOfAsync(document.MaskVersionId, cancellationToken),
            fields.Joined)
        {
            FieldLists = fields.Lists,
            RepresentsUserId = await RepresentsUserIdAsync(document.Id, cancellationToken),
            CreatedAt = document.CreatedAt,
            IsInPersonalSpace = document.PersonalRootOwnerId is not null,
        };
    }

    /// <summary>
    /// Whom a document represents (ABI 1.2, ADR 0851) — READ from the mapping the core maintains, never
    /// resolved here.
    /// </summary>
    /// <remarks>
    /// <c>SyncResourcePrincipalsAsync</c> keeps <c>ResourcePrincipals</c> current from the field a mask
    /// declares, at the one save point every write path goes through. Resolving the address here instead would
    /// be a second answer to a question the core already answers — and the two would drift, because that one
    /// follows an address being corrected later and a fresh lookup would not know it had been.
    /// </remarks>
    private async Task<Guid?> RepresentsUserIdAsync(Guid documentId, CancellationToken cancellationToken) =>
        await _dbContext.ResourcePrincipals
            .Where(p => p.ResourceDocumentId == documentId)
            .Select(p => (Guid?)p.UserId)
            .FirstOrDefaultAsync(cancellationToken);

    /// <summary>The same answer for a page of documents, in ONE query rather than one per row.</summary>
    /// <remarks>
    /// The listing reads are already a field query per row; adding a principal query per row would make a
    /// rebuild over a tenant's certificates two round trips per document. A rebuild enumerates everything, so
    /// this is the read where an N+1 is actually felt.
    /// </remarks>
    private async Task<Dictionary<Guid, Guid>> RepresentsUserIdsAsync(
        IReadOnlyCollection<Guid> documentIds, CancellationToken cancellationToken)
    {
        if (documentIds.Count == 0)
        {
            return [];
        }

        // PROJECTED, then grouped IN MEMORY — never `GroupBy(...).Min(p => p.UserId)` in SQL.
        //
        // PostgreSQL has no `min(uuid)` aggregate, so that translation fails at RUN TIME with
        // `42883: function min(uuid) does not exist`, taking the whole request to a 500. It compiles, and it
        // passes the unit and integration suites, because those run on SQLite — which aggregates a GUID
        // happily. This is the provider-parity trap the model rules warn about, met on a facade read rather
        // than in an entity configuration: PostgreSQL in production, SQLite in tests, and only one of them
        // objected.
        //
        // The grouping is defensive anyway: the mapping holds at most one row per document, so this collapses
        // nothing in practice and exists so a duplicate cannot throw.
        var rows = await _dbContext.ResourcePrincipals
            .Where(p => documentIds.Contains(p.ResourceDocumentId))
            .Select(p => new { p.ResourceDocumentId, p.UserId })
            .ToListAsync(cancellationToken);

        return rows
            .GroupBy(r => r.ResourceDocumentId)
            .ToDictionary(g => g.Key, g => g.First().UserId);
    }

    public async Task<string?> GetSettingAsync(string key, CancellationToken cancellationToken = default)
    {
        // Scoped to the CALLING module (ADR 0772). This is the property that makes one settings table safe
        // for many modules: the key is resolved within this module's own rows, so a module cannot read a
        // neighbour's credential even knowing its key. A core-internal caller has no module identity and so
        // reaches nothing — there is no "all modules" read by design.
        if (_identity?.ModuleId is not { } moduleId)
        {
            return null;
        }

        // The tenant half needs no predicate: ModuleSettingValue is ITenantScoped, so the query filter is the
        // sole tenant boundary (never filter TenantId by hand — TenantIsolationTests pins that).
        var stored = await _dbContext.ModuleSettingValues
            .Where(v => v.ModuleId == moduleId && v.Key == key)
            .Select(v => new { v.Value, v.IsSecret })
            .SingleOrDefaultAsync(cancellationToken);

        if (stored is null)
        {
            return null; // not configured is a normal state, not an error
        }

        if (!stored.IsSecret)
        {
            return stored.Value;
        }

        if (_transit is null)
        {
            throw new InvalidOperationException(
                "Reading a secret setting needs a transit encryptor; the host wires one — a test facade that "
                + "reads secrets must supply it.");
        }

        // The ONLY path that returns a secret in the clear; the admin surface reports whether one is set and
        // never its value.
        return await _transit.DecryptAsync(stored.Value, cancellationToken);
    }

    public async Task<IReadOnlyList<ModuleDocument>> GetChildrenAsync(Guid parentDocumentId, Guid maskId, CancellationToken cancellationToken = default)
    {
        // The mask filter walks version → identity, because documents wear a VERSION while a module owns
        // an identity — every version of the module's mask counts (the module may have healed fields in).
        // Ordered in memory: SQLite cannot ORDER BY a DateTimeOffset (provider parity — the model runs on
        // both), and a dossier's children are a bounded set.
        var rows = (await _dbContext.Documents
            .Where(d => d.ParentId == parentDocumentId)
            .Join(_dbContext.MaskVersions, d => d.MaskVersionId, v => v.Id, (d, v) => new { d, v.MaskId })
            .Where(x => x.MaskId == maskId)
            .Select(x => new { x.d.Id, x.d.ParentId, x.d.Name, x.d.CreatedAt, x.d.PersonalRootOwnerId })
            .ToListAsync(cancellationToken))
            .OrderBy(x => x.CreatedAt).ThenBy(x => x.Id)
            .ToList();

        var visibility = await ModuleVisibilityAsync(rows.Select(r => r.Id).ToList(), cancellationToken);
        var principals = await RepresentsUserIdsAsync(rows.Select(r => r.Id).ToList(), cancellationToken);
        var children = new List<ModuleDocument>(rows.Count);
        foreach (var row in rows)
        {
            if (visibility is not null && !(visibility.TryGetValue(row.Id, out var r) && r.CanSee))
            {
                continue;
            }

            var childFields = await FieldsOfAsync(row.Id, cancellationToken);
            children.Add(new ModuleDocument(row.Id, row.ParentId, row.Name, maskId, childFields.Joined)
            {
                FieldLists = childFields.Lists,
                RepresentsUserId = principals.TryGetValue(row.Id, out var childPrincipal) ? childPrincipal : null,
                CreatedAt = row.CreatedAt,
                IsInPersonalSpace = row.PersonalRootOwnerId is not null,
            });
        }

        return children;
    }

    public async Task<IReadOnlyList<ModuleDocument>> GetByMaskAsync(Guid maskId, CancellationToken cancellationToken = default)
    {
        // The rebuild's subject enumeration (ADR 0738) — same version → identity walk and same in-memory
        // ordering as the children read, for the same provider-parity reason.
        var rows = (await _dbContext.Documents
            .Join(_dbContext.MaskVersions, d => d.MaskVersionId, v => v.Id, (d, v) => new { d, v.MaskId })
            .Where(x => x.MaskId == maskId)
            .Select(x => new { x.d.Id, x.d.ParentId, x.d.Name, x.d.CreatedAt, x.d.PersonalRootOwnerId })
            .ToListAsync(cancellationToken))
            .OrderBy(x => x.CreatedAt).ThenBy(x => x.Id)
            .ToList();

        var visibility = await ModuleVisibilityAsync(rows.Select(r => r.Id).ToList(), cancellationToken);
        var principals = await RepresentsUserIdsAsync(rows.Select(r => r.Id).ToList(), cancellationToken);
        var documents = new List<ModuleDocument>(rows.Count);
        foreach (var row in rows)
        {
            if (visibility is not null && !(visibility.TryGetValue(row.Id, out var r) && r.CanSee))
            {
                continue;
            }

            var documentFields = await FieldsOfAsync(row.Id, cancellationToken);
            documents.Add(new ModuleDocument(row.Id, row.ParentId, row.Name, maskId, documentFields.Joined)
            {
                FieldLists = documentFields.Lists,
                RepresentsUserId = principals.TryGetValue(row.Id, out var principal) ? principal : null,
                CreatedAt = row.CreatedAt,
                IsInPersonalSpace = row.PersonalRootOwnerId is not null,
            });
        }

        return documents;
    }

    private async Task<Guid?> MaskIdOfAsync(Guid? maskVersionId, CancellationToken cancellationToken) =>
        maskVersionId is null
            ? null
            : await _dbContext.MaskVersions.Where(v => v.Id == maskVersionId).Select(v => (Guid?)v.MaskId).SingleOrDefaultAsync(cancellationToken);

    private async Task<(IReadOnlyDictionary<string, string> Joined, IReadOnlyDictionary<string, IReadOnlyList<string>> Lists)> FieldsOfAsync(Guid documentId, CancellationToken cancellationToken)
    {
        var rows = await _dbContext.FieldValues
            .Where(v => v.DocumentId == documentId)
            .Join(_dbContext.FieldDefinitions, v => v.FieldDefinitionId, f => f.Id, (v, f) => new { f.Name, v.Value, v.Ordinal })
            .OrderBy(x => x.Name).ThenBy(x => x.Ordinal)
            .ToListAsync(cancellationToken);

        var groups = rows.GroupBy(r => r.Name, StringComparer.Ordinal).ToList();

        // Both wire shapes from one query (ABI 0.2, #1014): FieldLists is the faithful one (ordinal
        // order); the "+"-joined Fields stays for 0.1 readers.
        return (
            groups.ToDictionary(g => g.Key, g => string.Join("+", g.Select(r => r.Value)), StringComparer.Ordinal),
            groups.ToDictionary(g => g.Key, g => (IReadOnlyList<string>)g.Select(r => r.Value).ToList(), StringComparer.Ordinal));
    }
}
