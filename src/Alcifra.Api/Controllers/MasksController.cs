using System.Globalization;
using Asp.Versioning;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Alcifra.Api.Hypermedia;
using Alcifra.Application.Abstractions;
using Alcifra.Domain.Masks;
using Alcifra.Infrastructure.Masks;
using Alcifra.Infrastructure.Persistence;

namespace Alcifra.Api.Controllers;

/// <summary>
/// Implements ADR "Metadata / index-field model"'s "admins define document types (masks)" behavior — see
/// ADR "Mask creation endpoint". POST creates a Mask plus its first MaskVersion and FieldDefinitions in
/// one request; GET/HEAD read back the current version. No "list all masks" endpoint yet — deferred to
/// the mask-assignment follow-up, which is what actually needs to enumerate available masks. Gated on the
/// dedicated CanManageMasks right — either a ServiceAccount or a logged-in User (see ADR "User support for
/// ServiceAccount/User/Group/Mask management endpoints").
/// </summary>
[ApiController]
[ApiVersion("1.0")]
[Route("api/masks")]
[Authorize]
public class MasksController : ControllerBase
{
    private readonly AlcifraDbContext _dbContext;
    private readonly ICurrentServiceAccountAccessor _currentServiceAccountAccessor;
    private readonly ICurrentUserAccessor _currentUserAccessor;
    private readonly ICurrentTenantAccessor _currentTenantAccessor;
    private readonly IUserSystemRightsResolver _userSystemRights;
    private readonly IEffectiveRightsCalculator _effectiveRights;
    private readonly IReadOnlyList<Alcifra.Infrastructure.Modules.ModuleLoader.LoadedModule> _modules;
    private readonly ILogger<MasksController> _logger;

    public MasksController(
        AlcifraDbContext dbContext,
        ICurrentServiceAccountAccessor currentServiceAccountAccessor,
        ICurrentUserAccessor currentUserAccessor,
        ICurrentTenantAccessor currentTenantAccessor,
        IUserSystemRightsResolver userSystemRights,
        IEffectiveRightsCalculator effectiveRights,
        IReadOnlyList<Alcifra.Infrastructure.Modules.ModuleLoader.LoadedModule> modules,
        ILogger<MasksController> logger)
    {
        _dbContext = dbContext;
        _currentServiceAccountAccessor = currentServiceAccountAccessor;
        _currentUserAccessor = currentUserAccessor;
        _currentTenantAccessor = currentTenantAccessor;
        _userSystemRights = userSystemRights;
        _effectiveRights = effectiveRights;
        _modules = modules;
        _logger = logger;
    }

    // Plain mutable classes, not records — System.Xml.Serialization.XmlSerializer (ADR "JSON/XML content
    // negotiation") needs a parameterless constructor and settable properties.
    /// <summary>The field types whose values are worth completing — anything a person TYPES from a vocabulary.</summary>
    /// <remarks>
    /// SingleSelect and MultiSelect are here because core has no stored option list for them: their choices
    /// ARE the values in use, which is the same thing search facets on. Text and the two constrained text
    /// types are here because a tenant's vocabulary lives there too — an aerodrome, a cost centre, a project
    /// code — and retyping one from memory is the hunt the typed-value principle exists to prevent.
    /// </remarks>
    private static readonly HashSet<FieldDataType> SuggestibleTypes =
    [
        FieldDataType.Text,
        FieldDataType.SingleSelect,
        FieldDataType.MultiSelect,
        FieldDataType.EmailAddress,
        FieldDataType.Url,
    ];

    /// <summary>
    /// The distinct values already filed under this field, for an editor's type-ahead (#1127).
    /// </summary>
    /// <remarks>
    /// Matched by field NAME rather than by the definition's id: a mask version mints a NEW FieldDefinition
    /// for every field, so scoping to one id would offer only what has been written since the last mask
    /// change — which on an actively edited mask is nothing at all.
    /// <para>
    /// Tenant-scoped by the query filter, and capped: a vocabulary is short by nature, and an editor that
    /// downloads every value ever filed is a different feature with a different cost.
    /// </para>
    /// </remarks>
    [HttpGet("{maskId:guid}/fields/{fieldId:guid}/values")]
    public async Task<IActionResult> FieldValues(
        Guid maskId, Guid fieldId, [FromQuery] string? q, [FromQuery] int? limit, CancellationToken cancellationToken)
    {
        if (await _dbContext.FieldDefinitions.FirstOrDefaultAsync(f => f.Id == fieldId, cancellationToken) is not { } definition)
        {
            return NotFound();
        }

        var take = Math.Clamp(limit ?? 20, 1, 100);
        var names = _dbContext.FieldDefinitions.Where(f => f.Name == definition.Name).Select(f => f.Id);
        var query = _dbContext.FieldValues.Where(v => names.Contains(v.FieldDefinitionId) && v.Value != null && v.Value != string.Empty);

        if (q is { Length: > 0 })
        {
            query = query.Where(v => EF.Functions.Like(v.Value!, $"%{q}%"));
        }

        var values = await query
            .Select(v => v.Value!)
            .Distinct()
            .OrderBy(v => v)
            .Take(take)
            .ToListAsync(cancellationToken);

        return Ok(new FieldValuesResource
        {
            Values = values,
            Links = [new Link("self", $"/api/masks/{maskId}/fields/{fieldId}/values", "GET")],
        });
    }

    [HttpHead("{maskId:guid}/fields/{fieldId:guid}/values")]
    public IActionResult HeadFieldValues(Guid maskId, Guid fieldId) => NoContent();

    /// <summary>What a reference field naming accepted masks may point at, for its picker (#2214, ADR 1068): only what the caller may see.</summary>
    [HttpGet("{maskId:guid}/fields/{fieldId:guid}/targets")]
    public async Task<IActionResult> FieldTargets(Guid maskId, Guid fieldId, [FromQuery] string? q, [FromQuery] int? limit, CancellationToken cancellationToken)
    {
        if (!await _dbContext.FieldDefinitionAcceptedMasks.AnyAsync(a => a.FieldDefinitionId == fieldId, cancellationToken))
        {
            return NotFound();
        }

        var targets = await Documents.ReferenceFieldTargetList.ForAsync(_dbContext, fieldId, q, Math.Clamp(limit ?? 20, 1, 100), CanSeeAsync, cancellationToken);
        return Ok(new FieldTargetsResource
        {
            // Each row links its document and its versions, so a picker follows them to show the item (a thumbnail's own
            // picture) through the preview every client already reads; the list itself presigns nothing.
            Targets = [.. targets.Select(t => new FieldTargetResource
            {
                Id = t.Id,
                Name = t.Name,
                Links =
                [
                    new Link("self", $"/api/documents/{t.Id}", "GET"),
                    new Link("versions", $"/api/documents/{t.Id}/versions", "GET"),
                ],
            })],
            Links = [new Link("self", $"/api/masks/{maskId}/fields/{fieldId}/targets", "GET")],
        });
    }

    [HttpHead("{maskId:guid}/fields/{fieldId:guid}/targets")]
    public async Task<IActionResult> HeadFieldTargets(Guid maskId, Guid fieldId, CancellationToken cancellationToken) =>
        await _dbContext.FieldDefinitionAcceptedMasks.AnyAsync(a => a.FieldDefinitionId == fieldId, cancellationToken) ? NoContent() : NotFound();

    private async Task<bool> CanSeeAsync(Guid documentId, CancellationToken cancellationToken) =>
        _currentServiceAccountAccessor.ServiceAccountId is { } serviceAccountId
            ? (await _effectiveRights.GetEffectiveRightsForServiceAccountAsync(serviceAccountId, documentId, cancellationToken)).CanSee
            : _currentUserAccessor.UserId is { } userId && (await _effectiveRights.GetEffectiveRightsAsync(userId, documentId, cancellationToken)).CanSee;

    /// <summary>One document a reference field's picker offers.</summary>
    public class FieldTargetResource : HypermediaResource
    {
        public Guid Id { get; set; }

        public string Name { get; set; } = string.Empty;
    }

    public class FieldTargetsResource : HypermediaResource
    {
        public List<FieldTargetResource> Targets { get; set; } = [];
    }

    public class FieldValuesResource : HypermediaResource
    {
        public List<string> Values { get; set; } = [];
    }

    public class FieldDefinitionRequest
    {
        public string Name { get; set; } = string.Empty;

        public FieldDataType DataType { get; set; }

        public bool IsRequired { get; set; }

        /// <summary>Whether the field holds many values of its type rather than one (#703).</summary>
        public bool IsList { get; set; }

        public string? FormatPattern { get; set; }

        public int? MaxTextLength { get; set; }

        public string? MinValue { get; set; }

        public string? MaxValue { get; set; }
    }

    public class CreateMaskRequest
    {
        public string Name { get; set; } = string.Empty;

        // The approval-review SLA (days) for documents of this mask type (ADR "Workflow escalation / SLA
        // reminders"). Null = no SLA / no deadline tracking.
        public int? ReviewSlaDays { get; set; }

        // The records-retention period (years) for documents of this mask type (ADR "Retention policies
        // (auto-disposition)"). Null = no retention → never auto-disposed.
        public int? RetentionYears { get; set; }

        // The upload-time default sensitivity label (ADR "Configurable sensitivity labels + upload defaults") —
        // applied to a document auto-classified as this type if it has no label yet. Null = no default.
        public Guid? DefaultSensitivityLabelId { get; set; }

        public List<FieldDefinitionRequest> Fields { get; set; } = [];
    }

    public class FieldDefinitionResource : HypermediaResource
    {
        public Guid Id { get; set; }

        public string Name { get; set; } = string.Empty;

        public string DataType { get; set; } = string.Empty;

        public bool IsRequired { get; set; }

        /// <summary>Whether the field holds many values of its type rather than one (#703) — what tells a
        /// client to draw a list editor instead of a single-value one.</summary>
        public bool IsList { get; set; }

        /// <summary>Whether writing this field needs the manage-mail-routing right (#703).</summary>
        /// <remarks>Sent by the server rather than derived per client — combined with whoami's
        /// <c>canManageMailRouting</c>, it is what makes the address list read-only for a caller the PUT
        /// would refuse, instead of offering an edit that dies on save. The clients deriving "which field is
        /// the gated one" from the mask id and name is exactly the both-clients-infer-it-differently shape
        /// #671 exists to forbid.</remarks>
        public bool RequiresMailRouting { get; set; }

        /// <summary>Whether the CLASSIFIER owns this field's value (ADRs 0743/0744) — the lockstep
        /// projection of the stored .ics/.vcf, read-only on the metadata surface.</summary>
        /// <remarks>Server-sent for the same reason as the flag above: the PUT refuses a change here, so a
        /// client must not offer the edit — and two clients deriving "which fields are the projection" from
        /// mask ids is the #671 shape again.</remarks>
        public bool ClassifierOwned { get; set; }

        public string? FormatPattern { get; set; }

        public int? MaxTextLength { get; set; }

        public string? MinValue { get; set; }

        public string? MaxValue { get; set; }

        /// <summary>
        /// What a valid value looks like, localized for the request's culture (ABI 2.10, core ADR 1199) — the module's
        /// own hint text while it is active here (e.g. "4 to 7 digits"). Null when no hint is declared.
        /// </summary>
        public string? ValidationHint { get; set; }

        /// <summary>The masks a reference field accepts (#2214, ADR 1068); empty where any document will do.</summary>
        public List<AcceptedMaskResource> AcceptedMasks { get; set; } = [];
    }

    /// <summary>A mask a reference field accepts (#2214, ADR 1068), named for the picker.</summary>
    public class AcceptedMaskResource
    {
        public Guid Id { get; set; }

        public string Name { get; set; } = string.Empty;
    }

    public class MaskResource : HypermediaResource
    {
        public Guid Id { get; set; }

        public string Name { get; set; } = string.Empty;

        public int VersionNumber { get; set; }

        public int? ReviewSlaDays { get; set; }

        public int? RetentionYears { get; set; }

        public Guid? DefaultSensitivityLabelId { get; set; }

        public List<FieldDefinitionResource> Fields { get; set; } = [];

        // The list-row fields (MaskSummaryResource) travel on the create response too (ADR 1280, issue #3085),
        // so a newly created mask can be inserted into the catalog without re-listing.
        public bool IsFolderMask { get; set; }

        public List<string> FileExtensions { get; set; } = [];

        public bool IsFreelyAssignable { get; set; }
    }

    [HttpPost]
    public async Task<IActionResult> Create([FromBody] CreateMaskRequest request, CancellationToken cancellationToken)
    {
        if (!await CanManageMasksAsync(cancellationToken))
        {
            return Forbid();
        }

        var tenantId = _currentTenantAccessor.TenantId!.Value;

        var mask = new Mask { Id = Guid.NewGuid(), TenantId = tenantId, CreatedAt = DateTimeOffset.UtcNow };
        _dbContext.Masks.Add(mask);

        // VersionNumber/IsCurrent are left unset — AlcifraDbContext.SaveChanges assigns them
        // automatically (ADR "Mask name uniqueness across versions"). Never set manually.
        var maskVersion = new MaskVersion { Id = Guid.NewGuid(), TenantId = tenantId, MaskId = mask.Id, Name = request.Name, ReviewSlaDays = request.ReviewSlaDays, RetentionYears = request.RetentionYears, DefaultSensitivityLabelId = request.DefaultSensitivityLabelId, CreatedAt = DateTimeOffset.UtcNow };
        _dbContext.MaskVersions.Add(maskVersion);

        var fieldDefinitions = request.Fields.Select(f => new FieldDefinition
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            MaskVersionId = maskVersion.Id,
            Name = f.Name,
            DataType = f.DataType,
            IsRequired = f.IsRequired,
            IsList = f.IsList,
            FormatPattern = f.FormatPattern,
            MaxTextLength = f.MaxTextLength,
            MinValue = f.MinValue,
            MaxValue = f.MaxValue,
            CreatedAt = DateTimeOffset.UtcNow,
        }).ToList();

        _dbContext.FieldDefinitions.AddRange(fieldDefinitions);

        await _dbContext.SaveChangesAsync(cancellationToken);

        var resource = BuildResource(mask.Id, maskVersion.Name, maskVersion.VersionNumber, maskVersion.ReviewSlaDays, maskVersion.RetentionYears, maskVersion.DefaultSensitivityLabelId, fieldDefinitions);
        resource.IsFolderMask = false;
        resource.FileExtensions = [];
        resource.IsFreelyAssignable = Documents.MaskChoiceList.IsFreelyAssignable(mask.Id, isFolderMask: false, claimedByExtension: false);
        resource.Links = [new Link("self", $"/api/masks/{mask.Id}", "GET")];

        return CreatedAtAction(nameof(Get), new { maskId = mask.Id }, resource);
    }

    public class MaskSummaryResource : HypermediaResource
    {
        public Guid Id { get; set; }

        public string Name { get; set; } = string.Empty;

        public int VersionNumber { get; set; }

        /// <summary>
        /// True when this mask types a FOLDER — so it must never be offered for a filed document.
        /// </summary>
        /// <remarks>
        /// Named for the MASK, not the document: <c>IsFolder</c> already means "a document with no versions"
        /// throughout the clients, and conflating the two is how a picker ends up asking the wrong question.
        /// </remarks>
        public bool IsFolderMask { get; set; }

        /// <summary>
        /// The extensions that make this mask automatic. Non-empty means the user gets NO choice: the
        /// classifier assigns it on upload and containment then requires the matching collection.
        /// </summary>
        public List<string> FileExtensions { get; set; } = [];

        /// <summary>
        /// Whether a user may choose this mask for an ordinary filed document.
        /// </summary>
        /// <remarks>
        /// <para>
        /// Decided by the SERVER and sent, not derived by each client — which is the whole point of #671. Both
        /// clients were inferring it, differently, and offering masks the containment invariant then refused,
        /// so the user learned about it from a failed save (#580).
        /// </para>
        /// <para>
        /// <b>Three reasons a mask is not choosable</b>, and it took a test to find the third. A folder mask
        /// types a folder. An extension-claimed mask is assigned by the classifier on upload. And a mask whose
        /// primary location is CONSTRAINED — <c>Note</c> lives only in a Notebook or a Section — is not
        /// choosable either, though it is neither of the first two. Deriving this from the two projected fields
        /// would have quietly offered Note, which is exactly the bug being fixed.
        /// </para>
        /// <para>
        /// The containment part still comes from static app knowledge (<c>WellKnownMaskIds.AdmittingFolders</c>),
        /// so it cannot yet describe a tenant-authored mask. #673 moves that into the model; when it lands, this
        /// property's third input changes source and nothing else here does.
        /// </para>
        /// </remarks>
        public bool IsFreelyAssignable { get; set; }
    }

    public class MaskListResource : HypermediaResource
    {
        public List<MaskSummaryResource> Masks { get; set; } = [];
    }

    // Lists the tenant's masks (current version of each) — for a picker to assign/change a document's mask.
    // Read-only, so any authenticated caller in the tenant (assigning a mask needs CanEditIndexData on the
    // document, not CanManageMasks). A small bounded catalog, so not paginated.
    [HttpGet]
    public async Task<IActionResult> List(CancellationToken cancellationToken)
    {
        var masks = await _dbContext.MaskVersions
            .Where(v => v.IsCurrent)
            .OrderBy(v => v.Name)
            .Select(v => new MaskSummaryResource { Id = v.MaskId, Name = v.Name, VersionNumber = v.VersionNumber })
            .ToListAsync(cancellationToken);

        // Assignability comes from the MASK, not the version: whether it types a folder and which extensions
        // claim it are identity-level facts (#671). Read for the whole page in two queries rather than per row.
        var ids = masks.Select(m => m.Id).ToList();
        var folderMasks = await _dbContext.Masks
            .Where(m => ids.Contains(m.Id) && m.IsFolderMask)
            .Select(m => m.Id)
            .ToListAsync(cancellationToken);
        var extensions = await _dbContext.MaskFileExtensions
            .Where(e => ids.Contains(e.MaskId))
            .Select(e => new { e.MaskId, e.Extension })
            .ToListAsync(cancellationToken);

        // Each summary addresses the full mask — its field definitions — so a client holding a row follows the
        // rel instead of rebuilding /masks/{id} (issue #416).
        foreach (var mask in masks)
        {
            mask.IsFolderMask = folderMasks.Contains(mask.Id);
            mask.FileExtensions = [.. extensions.Where(e => e.MaskId == mask.Id).Select(e => e.Extension).Order()];
            // A mask no person may create is not one a picker offers either: the certificate policy is filed only by
            // enrolment (ADR 0936). Every other member of that set is already excluded above.
            //
            // A SEALED mask is never offered either (ADR 0975): the picker assigns a mask to a document whose
            // content ALREADY EXISTS, and it cannot produce sealed content — switching a plaintext document to
            // "Sealed document" would leave its confirmed plaintext version under a mask that declares the content
            // sealed, and every door would then serve it typed as an S/MIME envelope that it is not. Password Entry
            // was already excluded through its typed-folder rule; this makes the reason true of the class.
            mask.IsFreelyAssignable = Documents.MaskChoiceList.IsFreelyAssignable(mask.Id, mask.IsFolderMask, mask.FileExtensions.Count > 0);
            mask.Links = [new Link("self", $"/api/masks/{mask.Id}", "GET")];

            // NO create rel here, deliberately. Creating a typed folder needs a PARENT, which this resource does
            // not know — an href carrying a {parentId} placeholder would be a template the client substitutes
            // into, which is composing a URL wearing a rel's clothes (ADR 0543). The affordance belongs on the
            // document that would hold the new folder, beside the `create-child` rel that already gates
            // "New subfolder", because what may be created somewhere is a fact about that somewhere.
        }

        return Ok(new MaskListResource { Masks = masks, Links = [new Link("self", "/api/masks", "GET")] });
    }

    [HttpHead]
    public IActionResult HeadList() => NoContent();

    [HttpGet("{maskId:guid}")]
    public async Task<IActionResult> Get(Guid maskId, CancellationToken cancellationToken)
    {
        var version = await _dbContext.MaskVersions
            .Where(v => v.MaskId == maskId && v.IsCurrent)
            .SingleOrDefaultAsync(cancellationToken);

        if (version is null)
        {
            return NotFound();
        }

        // Display order (ADR 0761): SortOrder first; CreatedAt+Id keep pre-column rows (all 0) stable.
        var fields = await _dbContext.FieldDefinitions
            .Where(f => f.MaskVersionId == version.Id)
            .OrderBy(f => f.SortOrder).ThenBy(f => f.CreatedAt).ThenBy(f => f.Id)
            .ToListAsync(cancellationToken);

        // The fields that name accepted masks advertise their picker's address (#2214, ADR 1068): the rel's presence says so.
        var fieldIds = fields.Select(f => f.Id).ToList();
        // The masks are named too: a picker offers to file a new item only where the field accepts exactly one kind (#2214).
        var restricted = (await _dbContext.FieldDefinitionAcceptedMasks
                .Where(a => fieldIds.Contains(a.FieldDefinitionId))
                .Select(a => new
                {
                    a.FieldDefinitionId,
                    a.MaskId,
                    Name = _dbContext.MaskVersions.Where(v => v.MaskId == a.MaskId && v.IsCurrent).Select(v => v.Name).FirstOrDefault(),
                })
                .ToListAsync(cancellationToken))
            .GroupBy(a => a.FieldDefinitionId)
            .ToDictionary(g => g.Key, g => g.OrderBy(a => a.Name).Select(a => new AcceptedMaskResource { Id = a.MaskId, Name = a.Name ?? string.Empty }).ToList());
        // A field a module fills from its own vocabulary (ABI 2.2, core #2288), while that module is active here.
        var vocabularies = await Documents.ModuleVocabularies.FieldsForTenantAsync(_modules, _dbContext, _logger, DateTimeOffset.UtcNow, cancellationToken);
        // What a valid value looks like for a module's field (ABI 2.10, core ADR 1199), in the request's culture.
        var hints = await Documents.ModuleFieldHints.ForTenantAsync(
            _modules, _dbContext, _logger, DateTimeOffset.UtcNow, CultureInfo.CurrentUICulture, cancellationToken);
        return Ok(BuildResource(maskId, version.Name, version.VersionNumber, version.ReviewSlaDays, version.RetentionYears, version.DefaultSensitivityLabelId, fields, restricted, vocabularies, hints));
    }

    // Standing convention: every GET action gets a companion HEAD action — a separate action, not
    // relying on ASP.NET Core to strip GET's body automatically.
    [HttpHead("{maskId:guid}")]
    public async Task<IActionResult> Head(Guid maskId, CancellationToken cancellationToken)
    {
        var exists = await _dbContext.MaskVersions.AnyAsync(v => v.MaskId == maskId && v.IsCurrent, cancellationToken);

        return exists ? NoContent() : NotFound();
    }

    private static MaskResource BuildResource(Guid maskId, string name, int versionNumber, int? reviewSlaDays, int? retentionYears, Guid? defaultSensitivityLabelId, List<FieldDefinition> fields, IReadOnlyDictionary<Guid, List<AcceptedMaskResource>>? restricted = null,
        IReadOnlyDictionary<(Guid MaskId, string FieldName), string>? vocabularies = null,
        IReadOnlyDictionary<(Guid MaskId, string FieldName), string>? validationHints = null)
    {
        return new MaskResource
        {
            Id = maskId,
            Name = name,
            VersionNumber = versionNumber,
            ReviewSlaDays = reviewSlaDays,
            RetentionYears = retentionYears,
            DefaultSensitivityLabelId = defaultSensitivityLabelId,
            Fields = fields.Select(f => new FieldDefinitionResource
            {
                Id = f.Id,
                Name = f.Name,
                DataType = f.DataType.ToString(),
                IsRequired = f.IsRequired,
                IsList = f.IsList,
                RequiresMailRouting = maskId == WellKnownMaskIds.Mailbox && f.Name == WellKnownMaskSeeder.MailboxAddressesFieldName,
                ClassifierOwned = WellKnownMaskIds.ClassifierOwnedFields.TryGetValue(maskId, out var owned) && owned.Contains(f.Name),
                FormatPattern = f.FormatPattern,
                MaxTextLength = f.MaxTextLength,
                MinValue = f.MinValue,
                MaxValue = f.MaxValue,
                ValidationHint = validationHints?.GetValueOrDefault((maskId, f.Name)),
                // Suggestions for a TEXTUAL field (#1127): the values already filed under this field's name,
                // so an editor can complete rather than make the user remember. Withheld from the types where
                // completion means nothing — a date has a picker, a boolean two states, a number no vocabulary.
                //
                // A rel, so the client follows an address instead of composing one (ADR 0543); its absence
                // simply means "no suggestions here", which is what an editor gates the autocomplete on.
                AcceptedMasks = restricted?.GetValueOrDefault(f.Id) ?? [],
                Links = restricted?.ContainsKey(f.Id) == true
                    ? [new Link("targets", $"/api/masks/{maskId}/fields/{f.Id}/targets", "GET")]
                    : SuggestibleTypes.Contains(f.DataType)
                        ? [
                            new Link("values", $"/api/masks/{maskId}/fields/{f.Id}/values", "GET"),
                            // A module's vocabulary for this field (ABI 2.2, core #2288): items with a label, completing the
                            // value and naming it beside a stored one. Beside `values`, so a client that does not know
                            // this rel still completes from the values already filed, as before.
                            .. vocabularies?.GetValueOrDefault((maskId, f.Name)) is { } vocabulary
                                ? [new Link("vocabulary", vocabulary, "GET")]
                                : Array.Empty<Link>(),
                        ]
                        : [],
            }).ToList(),
            Links = [new Link("self", $"/api/masks/{maskId}", "GET")],
        };
    }

    // Checks ServiceAccount.CanManageMasks first, then User.CanManageMasks — see ADR "User support for
    // ServiceAccount/User/Group/Mask management endpoints".
    private async Task<bool> CanManageMasksAsync(CancellationToken cancellationToken)
    {
        if (_currentServiceAccountAccessor.ServiceAccountId is { } serviceAccountId)
        {
            return await _dbContext.ServiceAccounts
                .Where(s => s.Id == serviceAccountId)
                .Select(s => s.CanManageMasks)
                .SingleAsync(cancellationToken);
        }

        if (_currentUserAccessor.UserId is { } userId)
        {
            // Effective rights (own ∪ groups) — ADR "Enforce group system rights for members".
            return (await _userSystemRights.GetEffectiveSystemRightsAsync(userId, cancellationToken)).CanManageMasks;
        }

        return false;
    }
}
