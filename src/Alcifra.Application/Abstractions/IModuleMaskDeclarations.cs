namespace Alcifra.Application.Abstractions;

/// <summary>
/// What loaded modules declare about their masks (ABI 1.18, ADR 0937), for the core services that must honour it: where
/// such a document's content is stored, what it is left out of, and which folders the core provisions for every user.
/// </summary>
/// <remarks>
/// Read from the loaded modules at runtime rather than stored on the mask row, so declaring it needs no schema change and
/// a module's new release changes it on the next start. Process-wide, like the module's masks themselves: a declaration
/// holds wherever such a document exists, whether or not the module is active for that tenant today.
/// </remarks>
public interface IModuleMaskDeclarations
{
    /// <summary>The content segment documents of <paramref name="maskId"/> store their bytes under; null for the archive layout.</summary>
    string? ContentSegmentFor(Guid? maskId);

    /// <summary>The whole map, mask id → segment — what a storage audit counts against (#2304).</summary>
    IReadOnlyDictionary<Guid, string> ContentSegments { get; }

    /// <summary>Masks left out of full-text search.</summary>
    IReadOnlySet<Guid> NotSearched { get; }

    /// <summary>Masks left out of retention schedules and disposition review.</summary>
    IReadOnlySet<Guid> NotRetained { get; }

    /// <summary>Masks that cannot be held, and which a hold above them does not freeze.</summary>
    IReadOnlySet<Guid> NotHeld { get; }

    /// <summary>Masks that get no preview rendition and no text recognition.</summary>
    IReadOnlySet<Guid> NotRendered { get; }

    /// <summary>Whether an object key lies in a content segment whose masks get no renditions: what a preview, keyed by
    /// object only, can ask.</summary>
    bool IsUnrenderedContent(string objectKey);

    /// <summary>What a mask accepts as content (ABI 1.29, ADR 1046), for the masks that say; every other mask takes anything.</summary>
    IReadOnlyDictionary<Guid, AcceptedContent> AcceptedContentOf { get; }

    /// <summary>Folder masks whose admission also binds the references placed in them (ABI 1.29, ADR 1046).</summary>
    IReadOnlySet<Guid> ReferencesObeyAdmission { get; }

    /// <summary>Masks whose content arrives sealed to its readers (ABI 1.20, ADR 0940): checked at filing.</summary>
    IReadOnlySet<Guid> SealedContent { get; }

    /// <summary>Whether an object key lies in a content segment whose masks declare their content sealed: what the storage
    /// door, keyed by object only, can ask before it lets bytes past the strict tier.</summary>
    bool IsSealedContent(string objectKey);

    /// <summary>The folder masks provisioned in every user's personal space, with the module that declared each.</summary>
    IReadOnlyList<ProvisionedFolder> ProvisionedInPersonalSpace { get; }

    /// <summary>The masks <paramref name="moduleId"/> declares; empty for a module that is not loaded (#2132).</summary>
    IReadOnlySet<Guid> MasksOf(string moduleId);

    /// <summary>
    /// The masks <paramref name="moduleId"/> declares in <c>ProjectedMasks</c> (ABI 2.7, ADR 1175): documents wearing one
    /// are visible to the module principal for the tenant, whatever their own masks — how a module projects a CORE
    /// mask such as the e-invoice mask. Empty for a module that projects nothing.
    /// </summary>
    IReadOnlySet<Guid> ProjectedMasksOf(string moduleId);
}

/// <summary>A folder a module asks the core to provision in each user's personal space (ABI 1.18).</summary>
public sealed record ProvisionedFolder(string ModuleId, Guid MaskId, string Name);

/// <summary>The file extensions one mask accepts (ABI 1.29, ADR 1046): lower case, without the dot.</summary>
public sealed record AcceptedContent(string MaskName, IReadOnlySet<string> Extensions)
{
    /// <summary>Whether an object key, or a file name, ends in an accepted extension.</summary>
    public bool Accepts(string key) => Extensions.Contains(Path.GetExtension(key).TrimStart('.').ToLowerInvariant());
}
