using System.Text.RegularExpressions;
using Alcifra.Application.Abstractions;
using Alcifra.ModuleAbi;

namespace Alcifra.Infrastructure.Modules;

/// <summary>
/// The core's view of what loaded modules declare on their masks (ABI 1.18, ADR 0937), built once from the modules.
/// </summary>
/// <remarks>
/// <b>A content segment is validated here, at startup,</b> because a bad one fails silently later: a segment spelled
/// like a year (<c>2026</c>) would mix a module's content into the archive's year folders, and one named like a core area
/// (<c>users</c>, <c>audit-worm</c>) would mix it into that. A module declaring one is refused loudly instead.
/// </remarks>
public sealed partial class ModuleMaskDeclarations : IModuleMaskDeclarations
{
    /// <summary>The first path segments under <c>tenants/{tenant}/</c> the core itself uses (ObjectKeyPrefixes).</summary>
    private static readonly HashSet<string> Reserved = new(StringComparer.Ordinal)
    {
        "users", "groups", "mailboxes", "fs", "module-uploads", "audit-worm", "passwords", "cicd",
    };

    /// <summary>No module declares anything: what a host without modules, and a test constructing a service, gets.</summary>
    public static ModuleMaskDeclarations None { get; } = new([]);

    private readonly Dictionary<Guid, string> _segments = [];
    private readonly Dictionary<Guid, AcceptedContent> _acceptedContent = [];
    private readonly HashSet<Guid> _referencesObeyAdmission = [];
    private readonly HashSet<string> _unrenderedSegments = new(StringComparer.Ordinal);
    private readonly HashSet<string> _sealedSegments = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<Guid>> _masksOf = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<Guid>> _projectedOf = new(StringComparer.Ordinal);

    public ModuleMaskDeclarations(IReadOnlyList<ModuleLoader.LoadedModule> modules)
    {
        var notSearched = new HashSet<Guid>();
        var notRetained = new HashSet<Guid>();
        var notHeld = new HashSet<Guid>();
        var notRendered = new HashSet<Guid>();
        var provisioned = new List<ProvisionedFolder>();
        var sealedMasks = new HashSet<Guid>();
        var unsealedSegments = new HashSet<string>(StringComparer.Ordinal);

        foreach (var loaded in modules)
        {
            _masksOf[loaded.Module.ModuleId] = [.. loaded.Module.Masks.Select(m => m.MaskId)];
            _projectedOf[loaded.Module.ModuleId] = [.. loaded.Module.ProjectedMasks];
            foreach (var mask in loaded.Module.Masks)
            {
                if (mask.ContentSegment is { } segment)
                {
                    if (!Segment().IsMatch(segment) || Reserved.Contains(segment))
                    {
                        throw new InvalidOperationException(
                            $"Module '{loaded.Module.ModuleId}' declares the content segment '{segment}' for mask '{mask.Name}'. "
                            + "A segment is lowercase letters, digits and hyphens, starts with a letter (never a year), and is "
                            + $"none of the core's own areas ({string.Join(", ", Reserved.Order(StringComparer.Ordinal))}).");
                    }

                    _segments[mask.MaskId] = segment;
                    if (mask.Exemptions.HasFlag(ModuleMaskExemptions.Renditions))
                    {
                        _unrenderedSegments.Add(segment);
                    }

                    (mask.ContentIsSealed ? _sealedSegments : unsealedSegments).Add(segment);
                }

                if (mask.ReferencesObeyAdmission)
                {
                    _referencesObeyAdmission.Add(mask.MaskId);
                }

                if (mask.AcceptedExtensions is { } accepted)
                {
                    _acceptedContent[mask.MaskId] = AcceptedOf(loaded.Module.ModuleId, mask.Name, accepted);
                }

                if (mask.ContentIsSealed)
                {
                    if (mask.ContentSegment is null)
                    {
                        throw new InvalidOperationException(
                            $"Module '{loaded.Module.ModuleId}' declares the content of mask '{mask.Name}' sealed without a content "
                            + "segment of its own; the storage door knows an object only by its key.");
                    }

                    sealedMasks.Add(mask.MaskId);
                }

                Add(mask, ModuleMaskExemptions.Search, notSearched);
                Add(mask, ModuleMaskExemptions.Retention, notRetained);
                Add(mask, ModuleMaskExemptions.LegalHold, notHeld);
                Add(mask, ModuleMaskExemptions.Renditions, notRendered);

                if (mask.PersonalSpaceFolderName is { Length: > 0 } folderName)
                {
                    if (!mask.IsFolderMask)
                    {
                        throw new InvalidOperationException(
                            $"Module '{loaded.Module.ModuleId}' asks for '{mask.Name}' in every personal space, but it is not a folder mask.");
                    }

                    provisioned.Add(new ProvisionedFolder(loaded.Module.ModuleId, mask.MaskId, folderName));
                }
            }
        }

        // The CORE's sealed masks (ADR 0964), declared exactly as a module's would be: a segment of their own, sealed,
        // rendered and recognised never. Here rather than beside the modules' so every service that honours a module's
        // declaration (the storage door, renditions, OCR, the search content) honours the core's with no second path.
        foreach (var (maskId, segment) in Domain.Masks.WellKnownMaskIds.SealedContentMasks)
        {
            _segments[maskId] = segment;
            _sealedSegments.Add(segment);
            _unrenderedSegments.Add(segment);
            sealedMasks.Add(maskId);
            notRendered.Add(maskId);
        }

        // A bookmark file holds one file type, and nobody searches or previews one (ADR 1062). Declared as a module's would be.
        _acceptedContent[Domain.Masks.WellKnownMaskIds.Bookmarks] = AcceptedOf("core", "Bookmarks", ["html"]);
        notSearched.Add(Domain.Masks.WellKnownMaskIds.Bookmarks);
        notRendered.Add(Domain.Masks.WellKnownMaskIds.Bookmarks);

        // ...and the password store's masks are kept out of retention and legal hold (ADR 0964): a superseded secret
        // lives for its undo window and no longer, which a retention schedule or a hold would defeat.
        foreach (var maskId in Domain.Masks.WellKnownMaskIds.SealedStoreMasks)
        {
            notRetained.Add(maskId);
            notHeld.Add(maskId);
        }

        // A segment is sealed only if EVERY mask storing there is: the door lets a sealed segment's bytes past the strict
        // tier, so one unsealed mask sharing it would put its plaintext behind a door that only checks the shape.
        if (_sealedSegments.Intersect(unsealedSegments).FirstOrDefault() is { } shared)
        {
            throw new InvalidOperationException(
                $"The content segment '{shared}' is declared by a mask whose content is sealed and by one whose content is not; "
                + "a sealed mask needs a segment of its own.");
        }

        (NotSearched, NotRetained, NotHeld, NotRendered, SealedContent, ProvisionedInPersonalSpace) =
            (notSearched, notRetained, notHeld, notRendered, sealedMasks, provisioned);
    }

    public IReadOnlyDictionary<Guid, AcceptedContent> AcceptedContentOf => _acceptedContent;

    public IReadOnlySet<Guid> ReferencesObeyAdmission => _referencesObeyAdmission;

    // A declaration that cannot mean anything stops the module loading, rather than refuse every file later with no reason.
    private static AcceptedContent AcceptedOf(string moduleId, string maskName, IReadOnlyList<string> extensions)
    {
        var normalized = extensions.Select(e => e.Trim().TrimStart('.').ToLowerInvariant()).ToHashSet(StringComparer.Ordinal);
        if (normalized.Count == 0 || normalized.Any(e => !Extension().IsMatch(e)))
        {
            throw new InvalidOperationException(
                $"Module '{moduleId}' declares the accepted extensions of mask '{maskName}' as [{string.Join(", ", extensions)}]. "
                + "At least one is needed, each letters and digits.");
        }

        return new AcceptedContent(maskName, normalized);
    }

    public IReadOnlySet<Guid> NotSearched { get; }

    public IReadOnlySet<Guid> NotRetained { get; }

    public IReadOnlySet<Guid> NotHeld { get; }

    public IReadOnlySet<Guid> NotRendered { get; }

    public IReadOnlySet<Guid> SealedContent { get; }

    public IReadOnlyList<ProvisionedFolder> ProvisionedInPersonalSpace { get; }

    public string? ContentSegmentFor(Guid? maskId) =>
        maskId is { } id && _segments.TryGetValue(id, out var segment) ? segment : null;

    public IReadOnlyDictionary<Guid, string> ContentSegments => _segments;

    public bool IsUnrenderedContent(string objectKey) => InSegment(objectKey, _unrenderedSegments);

    public bool IsSealedContent(string objectKey) => InSegment(objectKey, _sealedSegments);

    private static bool InSegment(string objectKey, HashSet<string> segments)
    {
        // tenants/{tenantId}/{segment}/…: the third segment is the one a module declared.
        var parts = objectKey.Split('/', 4);
        return parts.Length == 4 && parts[0] == "tenants" && segments.Contains(parts[2]);
    }

    private static void Add(ModuleMaskSeed mask, ModuleMaskExemptions flag, HashSet<Guid> into)
    {
        if (mask.Exemptions.HasFlag(flag))
        {
            into.Add(mask.MaskId);
        }
    }

    [GeneratedRegex("^[a-z][a-z0-9-]{1,39}$")]
    private static partial Regex Segment();

    [GeneratedRegex("^[a-z0-9]+$")]
    private static partial Regex Extension();

    public IReadOnlySet<Guid> MasksOf(string moduleId) =>
        _masksOf.TryGetValue(moduleId, out var masks) ? masks : new HashSet<Guid>();

    public IReadOnlySet<Guid> ProjectedMasksOf(string moduleId) =>
        _projectedOf.TryGetValue(moduleId, out var masks) ? masks : new HashSet<Guid>();
}
