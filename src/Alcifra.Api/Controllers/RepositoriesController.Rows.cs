using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Alcifra.Api.Documents;
using Alcifra.Application.Abstractions;
using Alcifra.Domain.Acl;
using Alcifra.Domain.Documents;
using Alcifra.Domain.Masks;
using Alcifra.Infrastructure.Masks;
using Alcifra.Infrastructure.Persistence;

namespace Alcifra.Api.Controllers;

/// <summary>
/// The repository listings' ROW TYPES, split from <see cref="RepositoriesController"/> when the file met the
/// 1000-line ceiling (CLAUDE.md): what the repositories listing and its documents listing answer per row — their
/// hypermedia and their capability flags (<see cref="Hypermedia.ICarriesRowCapabilities"/>) — beside the endpoints
/// that stamp them.
/// </summary>
public partial class RepositoriesController
{
    public class RepositoryResource : HypermediaResource, Hypermedia.ICarriesRowCapabilities
    {
        /// <summary>May the caller DELETE this repository? (#858)</summary>
        /// <remarks>
        /// A tree ROOT is where the destructive gap was most visible: both clients offered Delete, Rename and
        /// Move on a repository's context menu with no gate at all. Flags rather than rels for ADR 0719's
        /// reason — DELETE and PUT are at the item's own address.
        /// </remarks>
        public bool CanDelete { get; set; }

        /// <summary>May the caller rename this repository or change its index data / contents order? (#858)</summary>
        public bool CanEditIndexData { get; set; }

        /// <summary>May this repository be moved (i.e. DEMOTED under a folder)? (#858)</summary>
        /// <remarks>
        /// For a root this is the demotion case, which needs the CanManageRepositories system right on top of
        /// CanMove — so it is emphatically not "has a parent". The row reports CanMove alone; the system right
        /// is already in the client's hands from whoami, and the server enforces both.
        /// </remarks>
        public bool CanMove { get; set; }

        /// <summary>May the caller manage this row's permissions? (#858)</summary>
        public bool CanManagePermissions { get; set; }

        /// <summary>May the caller file a NEW VERSION of this row — the content right the versions POST enforces?</summary>
        public bool CanEditContent { get; set; }

        /// <summary>May the caller create a plain child inside this row? (#854)</summary>
        /// <remarks>Policy AND right — see <c>ICarriesRowCapabilities.CanCreateChildren</c>.</remarks>
        public bool CanCreateChildren { get; set; }


        public Guid Id { get; set; }

        public string Name { get; set; } = string.Empty;

        // Presentation metadata for the browse tree (ADR "Blazor repository/document browsing"):
        // HasChildren governs whether the contents list can drill in; HasVersions picks the icon;
        // HasSubfolders (a child that is itself a folder — no versions) governs the folder tree's expand
        // caret, since the tree shows only folders (ADR "Workbench pane content fixes"). Computed, never
        // stored.
        public bool HasChildren { get; set; }

        public bool HasVersions { get; set; }

        // A repository is always a container (#1708): every row says isFolder from the server, never from "has no file".
        public bool IsFolder { get; set; } = true;

        public bool HasSubfolders { get; set; }

        /// <summary>What a client may create in this repository, with the address for each (#673).</summary>
        /// <remarks>
        /// On the ROW for the same reason `create-child` is, and stated one paragraph below: a tree's top-level
        /// nodes get their whole menu from this listing and nothing re-fetches a node to fill one in. Carried
        /// here and on the children listing — the two places a folder is ever LISTED — so every folder in the
        /// tree answers the question, not just the ones somebody drilled into.
        /// </remarks>
        public List<Documents.CreatableChild> Admits { get; set; } = [];

        /// <summary>What to draw for this repository — a token from its mask (see the children listing).</summary>
        public string? Icon { get; set; }
    }

    private record RepositoryRow(Guid Id, string Name, DateTimeOffset CreatedAt, bool HasChildren, bool HasVersions, bool HasSubfolders, Guid? MaskId);

    public class RepositoryListResource : HypermediaResource
    {
        public List<RepositoryResource> Repositories { get; set; } = [];
    }

    // The full listing row (ADR 1280, issue #3085): one builder shared by the repository listing and by the
    // create/import answers, so both say the same thing about a repository.
    private RepositoryResource BuildRepositoryRow(
        RepositoryRow candidate, EffectiveRights rights, MaskContainmentRules rules,
        IReadOnlyDictionary<Guid, ModuleVocabularies.Vocabulary>? nameVocabularies)
    {
        var rowLinks = new List<Link>
        {
            new("self", Url.Action(nameof(Get), new { repositoryId = candidate.Id })!, "GET"),
            new("document", $"/api/documents/{candidate.Id}", "GET"),
            new("children", $"/api/documents/{candidate.Id}/children", "GET"),
            new("references", $"/api/documents/{candidate.Id}/references", "GET"),
            new("recycle-bin", $"/api/repositories/{candidate.Id}/recycle-bin", "GET"),
            new("index-data", $"/api/documents/{candidate.Id}/index-data", "GET"),
            new("mask", $"/api/documents/{candidate.Id}/mask", "GET"),
        };
        var offered = Hypermedia.RowCapabilities.OfferedOn(candidate.MaskId, rights);
        return new RepositoryResource
        {
            Id = candidate.Id,
            Name = candidate.Name,
            CanDelete = offered.CanDelete,
            CanEditIndexData = offered.CanEditIndexData,
            CanMove = offered.CanMove,
            CanManagePermissions = offered.CanManagePermissions,
            CanCreateChildren = ChildCreationPolicy.AdmitsPlainChild(candidate.MaskId, parentIsPersonalRoot: false)
                && rights.CanCreateSubItems,
            HasChildren = candidate.HasChildren,
            HasVersions = candidate.HasVersions,
            HasSubfolders = candidate.HasSubfolders,
            Links = rowLinks,
            Admits = Documents.CreatableChildren.For(rules, candidate.Id, candidate.MaskId, isPersonalRoot: false, nameVocabularies),
            Icon = rules.IconOf(candidate.MaskId),
        };
    }

    private async Task<RepositoryResource?> BuildRepositoryRowAsync(Guid repositoryId, CancellationToken cancellationToken)
    {
        if (_currentTenantAccessor.TenantId is not { } tenantId)
        {
            return null;
        }

        var candidate = await _dbContext.Documents
            .Where(d => d.Id == repositoryId && d.ParentId == null && d.PersonalOfUserId == null)
            .Select(d => new RepositoryRow(
                d.Id,
                d.Name,
                d.CreatedAt,
                _dbContext.Documents.Any(c => c.ParentId == d.Id)
                    || _dbContext.DocumentReferences.Any(x => x.ParentFolderId == d.Id),
                _dbContext.DocumentVersions.Any(v => v.DocumentId == d.Id),
                _dbContext.Documents.Any(c => c.ParentId == d.Id && !_dbContext.DocumentVersions.Any(v => v.DocumentId == c.Id))
                    || _dbContext.DocumentReferences.Any(x => x.ParentFolderId == d.Id && !_dbContext.DocumentVersions.Any(v => v.DocumentId == x.TargetDocumentId)),
                _dbContext.MaskVersions.Where(mv => mv.Id == d.MaskVersionId).Select(mv => (Guid?)mv.MaskId).FirstOrDefault()))
            .SingleOrDefaultAsync(cancellationToken);
        if (candidate is null)
        {
            return null;
        }

        var rightsByRow = await _access.GetCallerRightsForManyAsync([repositoryId], cancellationToken);
        if (!rightsByRow.TryGetValue(repositoryId, out var rights) || !rights.CanSee)
        {
            return null;
        }

        var rules = await _containment.ForAsync(_dbContext, tenantId, cancellationToken);
        var vocabularies = await Documents.ModuleVocabularies.NamesForTenantAsync(
            _modules, _dbContext, _logger, DateTimeOffset.UtcNow, cancellationToken);
        return BuildRepositoryRow(candidate, rights, rules, vocabularies);
    }

    private async Task<object> DocumentRowOrStubAsync(Guid documentId, string name, CancellationToken cancellationToken) =>
        await _summaryRows.BuildSingleAsync(documentId, cancellationToken) is { } row
            ? row
            : new DocumentSummaryResource
            {
                Id = documentId,
                Name = name,
                Links = [new Link("self", $"/api/documents/{documentId}", "GET")],
            };
}
