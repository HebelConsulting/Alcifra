using System.Text;
using System.Text.Json;
using Alcifra.Presentation;

namespace Alcifra.ApiClient.Offline;

/// <summary>
/// An archive in the export layout (core ADR 0347), read once into what the offline responder answers from: the
/// tree, each document's confirmed versions, its index values with their field names and types, and who made what.
/// </summary>
/// <remarks>
/// A document with versions is a document; one without is a folder (the layout carries no flag). Field types travel as
/// the domain enum's NUMBER and the API answers its NAME; the order is pinned by a unit test against the enum, since
/// this library may not reference the domain.
/// </remarks>
public sealed class OfflineArchive
{
    private static string[] FieldTypeNames => OfflineArchiveFieldTypes.Names;

    public sealed record ArchivedDocument(Guid Id, Guid? ParentId, string Name, Guid? MaskVersionId, string CreatedBy, DateTimeOffset CreatedAt, string? SensitivityLabel = null,
    // The CONFIRMED-version count at export time (the versionCount filter reads it): a filtered export may hold only
    // some of a document's versions, so counting the archived rows would answer differently from the server. Null on
    // an archive written before the field existed — the reader then counts what it holds.
    int? VersionCount = null,
    // The CURRENT version's file size at export time (the versionFileSize filter reads it), recorded for the reason
    // above. Null on an archive written before the field existed — no size is known, so no size condition matches.
    long? FileSize = null);

    public sealed record ArchivedVersion(Guid Id, Guid DocumentId, int Number, string? DocumentDate, DateTimeOffset FiledAt, string CreatedBy, string Sha256, string FileExtension,
        string? ContentType = null);

    public sealed record ArchivedField(string Name, string DataType, IReadOnlyList<string> Values, Guid? FieldDefinitionId = null);

    /// <summary>The mask a document wears in the copy (ADR 1230): identity, name and field definitions.</summary>
    public sealed record ArchivedMask(Guid? MaskId, Guid MaskVersionId, string Name, int? VersionNumber,
        IReadOnlyList<(Guid Id, string Name, string DataType)> Fields);

    /// <summary>One preview page of a version (a converted kind's rendition; the exporter writes them only where
    /// the displayed pages differ from the content itself). <paramref name="ContentType"/> is the type the blob is
    /// served as where the archive recorded one — a strict tenant's envelope — else null.
    /// <paramref name="Source"/> names the renderer (ADR 1269 §1, ADR 1270 §3): an exported server sidecar (the
    /// default; a row written before the field existed), the installed office suite, or the quick-look library.</summary>
    public sealed record ArchivedPreview(int Page, string Sha256, string FileExtension, string? ContentType = null,
        OfficePreviewSource Source = OfficePreviewSource.Server);

    /// <summary>A notification a cache kept (exports carry none): what the notifications page lists offline. The system
    /// tokens and arguments of #2472 travel with it where the cache kept them, so an offline row resolves in the
    /// reader's language too; older copies carry none and show the stored English title/body.</summary>
    public sealed record ArchivedNotification(Guid Id, string Type, string Title, string Body, Guid? DocumentId, DateTimeOffset CreatedAt, bool IsRead,
        string? SystemTitleToken = null, string? SystemBodyToken = null, IReadOnlyDictionary<string, string>? SystemArguments = null);

    /// <summary>
    /// A reference filed in a folder (core ADR 0959). An offline export carries the target's name and folder flag, so a
    /// reference whose target the copy does not hold is still listed; a repository export carries neither (null), and
    /// holds the target anyway. A reference whose target the user may not see is never carried (ADR 0765).
    /// </summary>
    public sealed record ArchivedReference(Guid Id, Guid ParentFolderId, Guid TargetId, DateTimeOffset CreatedAt, string? TargetName, bool? TargetIsFolder);

    public sealed record ArchivedMessage(Guid Id, Guid DocumentId, Guid? ParentMessageId, string Body, string Author, DateTimeOffset CreatedAt,
        IReadOnlyList<(Guid UserId, string DisplayName)> Mentions, int Kind = 0, Guid? CreatedByUserId = null,
        Guid? CreatedByServiceAccountId = null, DateTimeOffset? EditedAt = null);

    /// <summary>One sticky note or markup shape pinned to a version's page, as the export carries it (#2785). Read-only
    /// here: offline there is no address to write to, and the responder offers no create/edit rel.</summary>
    /// <summary>One field of a mask an offline folder admits, for its New form (mobile #532).</summary>
    public sealed record ArchivedCreateKindField(Guid Id, string Name, string DataType, bool IsRequired, bool IsList,
        bool RequiresMailRouting, bool ClassifierOwned, string? FormatPattern = null, int? MaxTextLength = null,
        string? MinValue = null, string? MaxValue = null);

    /// <summary>One kind of child an offline folder admits: mask, prompt and the fields its form asks for.</summary>
    public sealed record ArchivedCreateKind(Guid MaskId, Guid? MaskVersionId, string Name, bool Folder, string Prompt,
        string? FolderMask, string? Icon, IReadOnlyList<string> RequiredFields, IReadOnlyList<ArchivedCreateKindField> Fields);

    public sealed record ArchivedAnnotation(Guid Id, Guid DocumentId, Guid VersionId, int PageIndex, int Kind,
        double PositionX, double PositionY, double? Width, double? Height, string? Points, string Text, string Color,
        string Author, DateTimeOffset CreatedAt);

    private readonly Dictionary<Guid, ArchivedDocument> _documents;
    private readonly ILookup<Guid?, ArchivedDocument> _children;
    private readonly ILookup<Guid, ArchivedVersion> _versions;
    private readonly Dictionary<Guid, IReadOnlyList<ArchivedField>> _fields;
    private readonly Dictionary<Guid, string> _maskNames;
    private readonly Dictionary<Guid, ArchivedMask> _masksByVersion;
    private readonly ILookup<Guid, ArchivedMessage> _chat;
    private readonly ILookup<Guid, ArchivedAnnotation> _annotations;
    private readonly ILookup<Guid, ArchivedReference> _references;
    private readonly ILookup<Guid, string> _tags;
    private readonly Dictionary<Guid, SyncCapability> _capabilities;
    private readonly IReadOnlyList<ArchivedNotification>? _notifications;
    private readonly Dictionary<Guid, List<ArchivedPreview>> _previews;
    private readonly Dictionary<Guid, IReadOnlyList<ArchivedCreateKind>> _createKinds;
    private readonly Dictionary<string, int> _labelRanks = new(StringComparer.OrdinalIgnoreCase);
    private readonly IReadOnlyList<Guid> _rootIds;

    private OfflineArchive(IArchiveStorage storage, IReadOnlyDictionary<string, byte[]?> files)
    {
        Storage = storage;
        JsonElement? Json(string path) => files[path] is { } bytes ? JsonDocument.Parse(bytes).RootElement.Clone() : null;
        IEnumerable<JsonElement> Lines(string path) => LinesOf(files[path]);
        var manifest = Json("manifest.json") ?? throw new OfflineArchiveException("The archive has no manifest.json.");
        if (Json("sync/source.json") is { ValueKind: JsonValueKind.Object } sourceRow)
        {
            try
            {
                Source = JsonSerializer.Deserialize<SyncSource>(sourceRow.GetRawText(), SyncJson.Options);
            }
            catch (JsonException)
            {
                Source = null;
            }
        }
        // An export names its root — and every anchor when several roots travelled in one archive (ADR 1136); a
        // cache (AlcifraMobile #5) spans repositories and names none.
        var hasRoot = manifest.TryGetProperty("root", out var root) && root.ValueKind == JsonValueKind.Object;
        Name = (hasRoot && root.TryGetProperty("name", out var n) ? n.GetString() : null)
            ?? (manifest.TryGetProperty("name", out var cacheName) ? cacheName.GetString() : null) ?? string.Empty;
        RootId = hasRoot ? root.GetProperty("documentId").GetGuid() : null;
        var anchors = manifest.TryGetProperty("roots", out var roots) && roots.ValueKind == JsonValueKind.Array
            ? roots.EnumerateArray()
                .Where(r => r.ValueKind == JsonValueKind.Object && r.TryGetProperty("documentId", out var id) && id.TryGetGuid(out _))
                .Select(r => r.GetProperty("documentId").GetGuid())
                .Distinct()
                .ToList()
            : [];
        if (anchors.Count == 0 && RootId is { } single)
        {
            anchors.Add(single);
        }

        _rootIds = anchors;
        ExportedAt = manifest.TryGetProperty("exportedAt", out var at) && at.TryGetDateTimeOffset(out var when) ? when : null;
        PersonalRoot = manifest.TryGetProperty("personalRepositoryId", out var personal) && personal.ValueKind == JsonValueKind.String ? personal.GetGuid() : null;

        var people = People(Json("principals/principals.json"));
        string Who(JsonElement row) =>
            (row.TryGetProperty("createdByUserId", out var u) && u.ValueKind == JsonValueKind.String && people.TryGetValue(u.GetGuid(), out var user) ? user : null)
            ?? (row.TryGetProperty("createdByServiceAccountId", out var s) && s.ValueKind == JsonValueKind.String && people.TryGetValue(s.GetGuid(), out var account) ? account : null)
            ?? string.Empty;

        // The label RANKS the shared filter compares (ADR "Data classification"): the archive carries the definitions
        // with their ranks, and each document row carries its label's NAME — the rank joins on the name (#2674).
        if (Json("labels/labels.json") is { ValueKind: JsonValueKind.Array } labels)
        {
            foreach (var label in labels.EnumerateArray())
            {
                if (label.TryGetProperty("name", out var labelName) && label.TryGetProperty("rank", out var rank) && rank.TryGetInt32(out var labelRank))
                {
                    _labelRanks[labelName.GetString() ?? string.Empty] = labelRank;
                }
            }
        }

        var masks = Json("masks/masks.json");
        _maskNames = [];
        _masksByVersion = [];
        var fieldDefinitions = new Dictionary<Guid, (string Name, string Type, int Order)>();
        if (masks is { ValueKind: JsonValueKind.Array } maskList)
        {
            foreach (var mask in maskList.EnumerateArray())
            {
                var version = mask.GetProperty("version");
                var maskVersionId = version.GetProperty("maskVersionId").GetGuid();
                var maskName = version.GetProperty("name").GetString() ?? string.Empty;
                _maskNames[maskVersionId] = maskName;
                var maskId = mask.TryGetProperty("maskId", out var mid) && mid.ValueKind == JsonValueKind.String && mid.TryGetGuid(out var parsedMask) ? parsedMask : (Guid?)null;
                int? versionNumber = version.TryGetProperty("versionNumber", out var vn) && vn.TryGetInt32(out var number) ? number : null;
                var maskFields = new List<(Guid Id, string Name, string DataType)>();
                var order = 0;
                if (mask.TryGetProperty("fields", out var fieldsElement) && fieldsElement.ValueKind == JsonValueKind.Array)
                {
                    foreach (var field in fieldsElement.EnumerateArray())
                    {
                        var typeIndex = field.TryGetProperty("dataType", out var dt) && dt.TryGetInt32(out var dtValue)
                            ? dtValue
                            : field.TryGetProperty("dataType", out var dtText) && dtText.ValueKind == JsonValueKind.String
                                ? Array.IndexOf(FieldTypeNames, dtText.GetString())
                                : 0;
                        var fieldName = field.GetProperty("name").GetString() ?? string.Empty;
                        var fieldId = field.GetProperty("fieldDefinitionId").GetGuid();
                        var typeName = typeIndex >= 0 && typeIndex < FieldTypeNames.Length ? FieldTypeNames[typeIndex] : "Text";
                        fieldDefinitions[fieldId] = (fieldName, typeName, order++);
                        maskFields.Add((fieldId, fieldName, typeName));
                    }
                }

                _masksByVersion[maskVersionId] = new ArchivedMask(maskId, maskVersionId, maskName, versionNumber, maskFields);
            }
        }

        _documents = Lines("tree/documents.jsonl").Select(d => new ArchivedDocument(
            d.GetProperty("id").GetGuid(),
            d.TryGetProperty("parentId", out var p) && p.ValueKind == JsonValueKind.String ? p.GetGuid() : null,
            d.GetProperty("name").GetString() ?? string.Empty,
            d.TryGetProperty("maskVersionId", out var mv) && mv.ValueKind == JsonValueKind.String ? mv.GetGuid() : null,
            Who(d),
            d.TryGetProperty("createdAt", out var c) && c.TryGetDateTimeOffset(out var created) ? created : default,
            d.TryGetProperty("sensitivityLabel", out var label) && label.ValueKind == JsonValueKind.String ? label.GetString() : null,
            d.TryGetProperty("versionCount", out var vc) && vc.TryGetInt32(out var count) ? count : null,
            d.TryGetProperty("fileSize", out var fs) && fs.ValueKind == JsonValueKind.Number
                && fs.TryGetInt64(out var size)
                ? size
                : null))
            .ToDictionary(d => d.Id);
        _children = _documents.Values.ToLookup(d => d.ParentId);

        _versions = Lines("tree/versions.jsonl").Select(v => new ArchivedVersion(
            v.GetProperty("id").GetGuid(),
            v.GetProperty("documentId").GetGuid(),
            v.GetProperty("versionNumber").GetInt32(),
            v.TryGetProperty("documentDate", out var dd) ? dd.GetString() : null,
            v.TryGetProperty("filedAt", out var f) && f.TryGetDateTimeOffset(out var filed) ? filed : default,
            Who(v),
            (v.TryGetProperty("blobRef", out var b) ? b.GetString() : null) ?? v.GetProperty("sha256").GetString() ?? string.Empty,
            v.TryGetProperty("fileExtension", out var e) ? e.GetString() ?? string.Empty : string.Empty,
            v.TryGetProperty("contentType", out var ct) && ct.ValueKind == JsonValueKind.String ? ct.GetString() : null)).ToLookup(v => v.DocumentId);

        _fields = Lines("tree/index-data.jsonl")
            .Select(x => (Document: x.GetProperty("documentId").GetGuid(), Field: x.GetProperty("fieldDefinitionId").GetGuid(),
                Value: x.TryGetProperty("value", out var value) ? value.GetString() ?? string.Empty : string.Empty,
                Ordinal: x.TryGetProperty("ordinal", out var o) && o.ValueKind == JsonValueKind.Number ? o.GetInt32() : 0))
            .Where(x => fieldDefinitions.ContainsKey(x.Field))
            .GroupBy(x => x.Document)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<ArchivedField>)[.. g.GroupBy(x => x.Field)
                .OrderBy(fg => fieldDefinitions[fg.Key].Order)
                .Select(fg => new ArchivedField(fieldDefinitions[fg.Key].Name, fieldDefinitions[fg.Key].Type,
                    [.. fg.OrderBy(x => x.Ordinal).Select(x => x.Value)], fg.Key))]);

        _tags = Lines("tree/document-tags.jsonl")
            .Select(x => (DocumentId: x.GetProperty("documentId").GetGuid(),
                Tag: x.TryGetProperty("tag", out var tag) && tag.ValueKind == JsonValueKind.String ? tag.GetString() ?? string.Empty : string.Empty))
            .Where(x => x.Tag.Length > 0)
            .ToLookup(x => x.DocumentId, x => x.Tag);

        _createKinds = [];
        foreach (var row in Lines("sync/create-kinds.jsonl"))
        {
            if (!row.TryGetProperty("documentId", out var documentElement) || !documentElement.TryGetGuid(out var documentId)
                || !row.TryGetProperty("kinds", out var kindsElement) || kindsElement.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            var kinds = new List<ArchivedCreateKind>();
            foreach (var kind in kindsElement.EnumerateArray())
            {
                var fields = new List<ArchivedCreateKindField>();
                if (kind.TryGetProperty("fields", out var fieldsElement) && fieldsElement.ValueKind == JsonValueKind.Array)
                {
                    foreach (var field in fieldsElement.EnumerateArray())
                    {
                        if (!field.TryGetProperty("id", out var idElement) || !idElement.TryGetGuid(out var fieldId))
                        {
                            continue;
                        }

                        fields.Add(new ArchivedCreateKindField(
                            fieldId,
                            field.TryGetProperty("name", out var fn) && fn.ValueKind == JsonValueKind.String ? fn.GetString() ?? string.Empty : string.Empty,
                            field.TryGetProperty("dataType", out var dt) && dt.ValueKind == JsonValueKind.String ? dt.GetString() ?? "Text" : "Text",
                            field.TryGetProperty("isRequired", out var req) && req.ValueKind == JsonValueKind.True,
                            field.TryGetProperty("isList", out var list) && list.ValueKind == JsonValueKind.True,
                            field.TryGetProperty("requiresMailRouting", out var mail) && mail.ValueKind == JsonValueKind.True,
                            field.TryGetProperty("classifierOwned", out var owned) && owned.ValueKind == JsonValueKind.True,
                            field.TryGetProperty("formatPattern", out var fp) && fp.ValueKind == JsonValueKind.String ? fp.GetString() : null,
                            field.TryGetProperty("maxTextLength", out var maxLen) && maxLen.ValueKind == JsonValueKind.Number && maxLen.TryGetInt32(out var maxLenValue) ? maxLenValue : null,
                            field.TryGetProperty("minValue", out var min) && min.ValueKind == JsonValueKind.String ? min.GetString() : null,
                            field.TryGetProperty("maxValue", out var max) && max.ValueKind == JsonValueKind.String ? max.GetString() : null));
                    }
                }

                if (!kind.TryGetProperty("maskId", out var maskElement) || !maskElement.TryGetGuid(out var maskId))
                {
                    continue;
                }

                kinds.Add(new ArchivedCreateKind(
                    maskId,
                    kind.TryGetProperty("maskVersionId", out var mv) && mv.ValueKind == JsonValueKind.String && mv.TryGetGuid(out var mvId) ? mvId : null,
                    kind.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String ? name.GetString() ?? string.Empty : string.Empty,
                    kind.TryGetProperty("folder", out var folder) && folder.ValueKind == JsonValueKind.True,
                    kind.TryGetProperty("prompt", out var prompt) && prompt.ValueKind == JsonValueKind.String ? prompt.GetString() ?? "name" : "name",
                    kind.TryGetProperty("folderMask", out var fm) && fm.ValueKind == JsonValueKind.String ? fm.GetString() : null,
                    kind.TryGetProperty("icon", out var icon) && icon.ValueKind == JsonValueKind.String ? icon.GetString() : null,
                    kind.TryGetProperty("requiredFields", out var reqFields) && reqFields.ValueKind == JsonValueKind.Array
                        ? [.. reqFields.EnumerateArray().Where(f => f.ValueKind == JsonValueKind.String).Select(f => f.GetString() ?? string.Empty)]
                        : [],
                    fields));
            }

            if (kinds.Count > 0)
            {
                _createKinds[documentId] = kinds;
            }
        }

        _capabilities = [];
        var capabilityJson = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        foreach (var row in Lines("sync/capabilities.jsonl"))
        {
            if (JsonSerializer.Deserialize<SyncCapability>(row.GetRawText(), capabilityJson) is { } capability && capability.DocumentId != Guid.Empty)
            {
                _capabilities[capability.DocumentId] = capability;
            }
        }

        // Cache-only (AlcifraMobile #5): absent from an export, and then no notifications link is offered at all.
        _notifications = files["tree/notifications.jsonl"] is null ? null : [.. Lines("tree/notifications.jsonl").Select(x => new ArchivedNotification(
            x.GetProperty("id").GetGuid(),
            x.TryGetProperty("type", out var t) ? t.GetString() ?? string.Empty : string.Empty,
            x.TryGetProperty("title", out var title) ? title.GetString() ?? string.Empty : string.Empty,
            x.TryGetProperty("body", out var nb) ? nb.GetString() ?? string.Empty : string.Empty,
            x.TryGetProperty("documentId", out var nd) && nd.ValueKind == JsonValueKind.String ? nd.GetGuid() : null,
            x.TryGetProperty("createdAt", out var nc) && nc.TryGetDateTimeOffset(out var noted) ? noted : default,
            x.TryGetProperty("isRead", out var r) && r.ValueKind == JsonValueKind.True,
            x.TryGetProperty("systemTitleToken", out var st) && st.ValueKind == JsonValueKind.String ? st.GetString() : null,
            x.TryGetProperty("systemBodyToken", out var sb) && sb.ValueKind == JsonValueKind.String ? sb.GetString() : null,
            SystemArgumentsWire.Read(x)))];

        // An export written while hidden targets were still listed (targetAccessible: false) is read as online: without them.
        _references = Lines("tree/references.jsonl").Where(r => !(r.TryGetProperty("targetAccessible", out var ta) && ta.ValueKind == JsonValueKind.False))
            .Select(r => new ArchivedReference(
            r.GetProperty("id").GetGuid(),
            r.GetProperty("parentFolderId").GetGuid(),
            r.GetProperty("targetDocumentId").GetGuid(),
            r.TryGetProperty("createdAt", out var rc) && rc.TryGetDateTimeOffset(out var placed) ? placed : default,
            r.TryGetProperty("targetName", out var tn) && tn.ValueKind == JsonValueKind.String ? tn.GetString() : null,
            r.TryGetProperty("targetIsFolder", out var tf) && tf.ValueKind is JsonValueKind.True or JsonValueKind.False ? tf.GetBoolean() : null)).ToLookup(r => r.ParentFolderId);

        _previews = [];
        foreach (var p in Lines("tree/previews.jsonl"))
        {
            var versionId = p.GetProperty("versionId").GetGuid();
            var preview = new ArchivedPreview(
                p.GetProperty("page").GetInt32(),
                p.TryGetProperty("blobRef", out var pb) ? pb.GetString() ?? string.Empty : string.Empty,
                p.TryGetProperty("fileExtension", out var pf) ? pf.GetString() ?? string.Empty : string.Empty,
                p.TryGetProperty("contentType", out var pc) && pc.ValueKind == JsonValueKind.String ? pc.GetString() : null,
                OfficePreviewSources.ParseOrServer(p.TryGetProperty("source", out var ps) && ps.ValueKind == JsonValueKind.String ? ps.GetString() : null));
            if (!_previews.TryGetValue(versionId, out var rows))
            {
                _previews[versionId] = rows = [];
            }

            rows.Add(preview);
        }

        _chat = Lines("tree/chat.jsonl").Select(m => new ArchivedMessage(
            m.GetProperty("id").GetGuid(),
            m.GetProperty("documentId").GetGuid(),
            m.TryGetProperty("parentMessageId", out var pm) && pm.ValueKind == JsonValueKind.String ? pm.GetGuid() : null,
            m.TryGetProperty("body", out var body) ? body.GetString() ?? string.Empty : string.Empty,
            Who(m),
            m.TryGetProperty("createdAt", out var ca) && ca.TryGetDateTimeOffset(out var posted) ? posted : default,
            // The body's "@[id]" tokens, named from the archive's people (ADR 0347 carries the ids).
            m.TryGetProperty("mentions", out var mentioned) && mentioned.ValueKind == JsonValueKind.Array
                ? [.. mentioned.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String && x.TryGetGuid(out _))
                    .Select(x => (x.GetGuid(), people.GetValueOrDefault(x.GetGuid()) ?? string.Empty))]
                : [],
            m.TryGetProperty("kind", out var kind) && kind.ValueKind == JsonValueKind.Number && kind.TryGetInt32(out var kindValue) ? kindValue : 0,
            m.TryGetProperty("createdByUserId", out var cu) && cu.ValueKind == JsonValueKind.String && cu.TryGetGuid(out var creatorUser) ? creatorUser : null,
            m.TryGetProperty("createdByServiceAccountId", out var cs) && cs.ValueKind == JsonValueKind.String && cs.TryGetGuid(out var creatorService) ? creatorService : null,
            m.TryGetProperty("editedAt", out var ea) && ea.ValueKind == JsonValueKind.String && ea.TryGetDateTimeOffset(out var edited) ? edited : null)).ToLookup(m => m.DocumentId);

        // The annotations, keyed by the version they are pinned to (#2785): plain rows, or the ones a merger opened
        // from the sealed part into the same file (ADR 0931 — kept as they arrived, never re-sealed).
        _annotations = Lines("tree/annotations.jsonl").Select(a => new ArchivedAnnotation(
            a.GetProperty("id").GetGuid(),
            a.TryGetProperty("documentId", out var ad) && ad.ValueKind == JsonValueKind.String ? ad.GetGuid() : Guid.Empty,
            a.GetProperty("documentVersionId").GetGuid(),
            a.GetProperty("pageIndex").GetInt32(),
            a.TryGetProperty("kind", out var kind) && kind.ValueKind == JsonValueKind.Number ? kind.GetInt32() : 0,
            a.GetProperty("positionX").GetDouble(),
            a.GetProperty("positionY").GetDouble(),
            a.TryGetProperty("width", out var aw) && aw.ValueKind == JsonValueKind.Number ? aw.GetDouble() : null,
            a.TryGetProperty("height", out var ah) && ah.ValueKind == JsonValueKind.Number ? ah.GetDouble() : null,
            a.TryGetProperty("points", out var pts) && pts.ValueKind == JsonValueKind.String ? pts.GetString() : null,
            a.TryGetProperty("text", out var at) ? at.GetString() ?? string.Empty : string.Empty,
            a.TryGetProperty("color", out var ac) ? ac.GetString() ?? string.Empty : string.Empty,
            Who(a),
            a.TryGetProperty("createdAt", out var aca) && aca.TryGetDateTimeOffset(out var pinned) ? pinned : default))
            .ToLookup(a => a.VersionId);
    }

    public IArchiveStorage Storage { get; }

    /// <summary>The exported root's name, for the "Offline: …" banner.</summary>
    public string Name { get; }

    /// <summary>The exported root; null for a cache, which spans repositories.</summary>
    public Guid? RootId { get; }

    /// <summary>
    /// What the archive lists as its repositories: an export's root, or for a cache every document whose folder is not
    /// in it (the repositories its documents were kept from).
    /// </summary>
    /// <summary>
    /// The user's personal space among the roots, when the archive knows it (a phone's cache records it): answered
    /// at <c>personalRepository</c> and left out of the repositories, as the server does (core ADR 0689), so the tree
    /// shows it first.
    /// </summary>
    public Guid? PersonalRoot { get; }

    public IEnumerable<ArchivedDocument> Roots()
    {
        if (_rootIds.Count > 0)
        {
            // Every anchor of the archive, in the order the request named them; an anchor inside another's subtree
            // adds nothing new (ADR 1136) and is not listed twice — its contents show beneath the outer root.
            var anchors = _rootIds.Where(_documents.ContainsKey).ToList();
            var anchorSet = anchors.ToHashSet();
            return anchors.Where(id => !HasAncestorAnchor(id, anchorSet)).Select(id => _documents[id]);
        }

        return _documents.Values.Where(d => d.ParentId is not { } parent || !_documents.ContainsKey(parent)).OrderBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase);
    }

    private bool HasAncestorAnchor(Guid id, HashSet<Guid> anchors)
    {
        var cursor = _documents.TryGetValue(id, out var document) ? document.ParentId : null;
        while (cursor is { } parent && _documents.TryGetValue(parent, out var ancestor))
        {
            if (anchors.Contains(parent))
            {
                return true;
            }

            cursor = ancestor.ParentId;
        }

        return false;
    }

    public IEnumerable<ArchivedDocument> AllDocuments() => _documents.Values;

    /// <summary>The kept notifications, newest first, or null when the archive keeps none (an export).</summary>
    public IReadOnlyList<ArchivedNotification>? Notifications => _notifications?.OrderByDescending(n => n.CreatedAt).ToList();

    public DateTimeOffset? ExportedAt { get; }

    /// <summary>Where the copy came from (<c>sync/source.json</c>), or null for an archive that carries none.</summary>
    public SyncSource? Source { get; }

    /// <summary>The caller the export was made for, when the export recorded it.</summary>
    public Guid? CallerUserId => Source?.UserId;

    /// <summary>The index files the model is built from, read once.</summary>
    private static readonly string[] IndexFiles =
        ["manifest.json", "principals/principals.json", "masks/masks.json", "labels/labels.json", "tree/documents.jsonl", "tree/versions.jsonl",
         "tree/index-data.jsonl", "tree/chat.jsonl", "tree/annotations.jsonl", "tree/notifications.jsonl", "tree/references.jsonl", "tree/previews.jsonl",
         "tree/document-tags.jsonl", "sync/capabilities.jsonl", "sync/source.json", "sync/create-kinds.jsonl"];

    public static async Task<OfflineArchive> OpenAsync(IArchiveStorage storage, CancellationToken cancellationToken = default)
    {
        var files = new Dictionary<string, byte[]?>();
        foreach (var path in IndexFiles)
        {
            files[path] = await storage.ReadAsync(path, cancellationToken);
        }

        return new OfflineArchive(storage, files);
    }

    public ArchivedDocument? Document(Guid id) => _documents.GetValueOrDefault(id);

    public IEnumerable<ArchivedDocument> Children(Guid id) => _children[id];

    /// <summary>The references filed in a folder, in the order the server lists them (placed first, then by id).</summary>
    public IReadOnlyList<ArchivedReference> References(Guid folder) => [.. _references[folder].OrderBy(r => r.CreatedAt).ThenBy(r => r.Id)];

    /// <summary>Confirmed versions, newest first.</summary>
    public IReadOnlyList<ArchivedVersion> Versions(Guid id) => [.. _versions[id].OrderByDescending(v => v.Number)];

    /// <summary>Every preview page of the version, in page order; empty when the archive carries no rendition of it.</summary>
    public IReadOnlyList<ArchivedPreview> Previews(Guid versionId) =>
        _previews.TryGetValue(versionId, out var rows) ? [.. rows.OrderBy(p => p.Page)] : [];

    /// <summary>
    /// The version's preview pages of the FIRST source in <paramref name="preference"/> that has any (ADR 1270 §3:
    /// the installed suite and the server sidecar coexist, and the host's ladder picks). Falls back to every row when
    /// none of the preferred sources is present.
    /// </summary>
    public IReadOnlyList<ArchivedPreview> Previews(Guid versionId, IReadOnlyList<OfficePreviewSource> preference)
    {
        ArgumentNullException.ThrowIfNull(preference);
        var all = Previews(versionId);
        foreach (var source in preference)
        {
            var selected = all.Where(p => p.Source == source).ToList();
            if (selected.Count > 0)
            {
                return selected;
            }
        }

        return all;
    }

    /// <summary>
    /// Remembers a preview generated on this device in the live model (ADR 1270): the cache write succeeded, so the
    /// responder picks it up in this session too — no conversion or parse is repeated on the next select.
    /// </summary>
    public void RememberPreview(Guid versionId, ArchivedPreview preview)
    {
        ArgumentNullException.ThrowIfNull(preview);
        if (!_previews.TryGetValue(versionId, out var rows))
        {
            _previews[versionId] = rows = [];
        }

        rows.RemoveAll(p => p.Source == preview.Source);
        rows.Add(preview);
    }

    public bool IsFolder(Guid id) => !_versions[id].Any();

    /// <summary>The type a blob was served as, where the cache recorded one (a strict tenant's envelope); else null.</summary>
    public string? ContentTypeOf(string sha256) =>
        _versions.SelectMany(g => g).FirstOrDefault(v => string.Equals(v.Sha256, sha256, StringComparison.OrdinalIgnoreCase))?.ContentType
        ?? _previews.Values.SelectMany(g => g).FirstOrDefault(p => string.Equals(p.Sha256, sha256, StringComparison.OrdinalIgnoreCase))?.ContentType;

    public IReadOnlyList<ArchivedField> Fields(Guid id) => _fields.GetValueOrDefault(id) ?? [];

    public IReadOnlyList<ArchivedMessage> Chat(Guid id) => [.. _chat[id].OrderBy(m => m.CreatedAt)];

    /// <summary>What the folder admits creating, as the export carried it (empty when the export named none).</summary>
    public IReadOnlyList<ArchivedCreateKind> CreateKinds(Guid folderId) =>
        _createKinds.TryGetValue(folderId, out var kinds) ? kinds : [];

    /// <summary>The fields of a create kind's mask, by its mask version, across every folder's admitted kinds; null when no kind names it.</summary>
    public IReadOnlyList<ArchivedCreateKindField>? CreateKindFields(Guid maskVersionId)
    {
        var matching = _createKinds.Values.SelectMany(kinds => kinds).Where(kind => kind.MaskVersionId == maskVersionId).ToList();
        return matching.Count == 0
            ? null
            : [.. matching.SelectMany(kind => kind.Fields).GroupBy(field => field.Id).Select(group => group.First())];
    }

    /// <summary>A version's sticky notes and markup, in reading order (#2785): by page, then by when they were pinned.</summary>
    public IReadOnlyList<ArchivedAnnotation> Annotations(Guid versionId) =>
        [.. _annotations[versionId].OrderBy(a => a.PageIndex).ThenBy(a => a.CreatedAt)];

    public string MaskName(ArchivedDocument document) =>
        document.MaskVersionId is { } mv ? _maskNames.GetValueOrDefault(mv) ?? string.Empty : string.Empty;

    /// <summary>The mask a document wears, or null when the copy carries no such mask version.</summary>
    public ArchivedMask? MaskOf(Guid documentId) =>
        Document(documentId)?.MaskVersionId is { } mv && _masksByVersion.TryGetValue(mv, out var mask) ? mask : null;

    /// <summary>The mask version id a mask id names in the copy, or null when the copy does not carry that mask.</summary>
    public Guid? MaskVersionIdFor(Guid maskId) =>
        _masksByVersion.Values.FirstOrDefault(m => m.MaskId == maskId)?.MaskVersionId;

    /// <summary>The document's free-form tags in the copy (ADR 1230).</summary>
    public IReadOnlyList<string> Tags(Guid documentId) => [.. _tags[documentId]];

    /// <summary>The caller's capability snapshot for the document (ADR 1230), inherited from its parent for a locally created item, or null when the copy carries none.</summary>
    public SyncCapability? Capability(Guid documentId) => CapabilityOf(documentId, 0);

    private SyncCapability? CapabilityOf(Guid documentId, int depth)
    {
        if (_capabilities.TryGetValue(documentId, out var capability))
        {
            return capability;
        }

        return depth < 64 && Document(documentId)?.ParentId is { } parent ? CapabilityOf(parent, depth + 1) : null;
    }

    /// <summary>The document's label rank, joined by the NAME the row carries, or null when the archive does not say.</summary>
    public int? SensitivityRank(ArchivedDocument document) =>
        document.SensitivityLabel is { } label && _labelRanks.TryGetValue(label, out var rank) ? rank : null;

    private static Dictionary<Guid, string> People(JsonElement? principals)
    {
        var people = new Dictionary<Guid, string>();
        if (principals is not { } p)
        {
            return people;
        }

        if (p.TryGetProperty("users", out var users))
        {
            foreach (var u in users.EnumerateArray())
            {
                people[u.GetProperty("id").GetGuid()] = u.TryGetProperty("displayName", out var d) ? d.GetString() ?? string.Empty : string.Empty;
            }
        }

        if (p.TryGetProperty("serviceAccounts", out var accounts))
        {
            foreach (var s in accounts.EnumerateArray())
            {
                people[s.GetProperty("id").GetGuid()] = s.TryGetProperty("name", out var n) ? n.GetString() ?? string.Empty : string.Empty;
            }
        }

        return people;
    }

    private static IEnumerable<JsonElement> LinesOf(byte[]? bytes)
    {
        if (bytes is null)
        {
            yield break;
        }

        foreach (var line in Encoding.UTF8.GetString(bytes).Split('\n'))
        {
            if (line.Trim() is { Length: > 0 } text)
            {
                yield return JsonDocument.Parse(text).RootElement.Clone();
            }
        }
    }
}

/// <summary>An archive the responder cannot read: no manifest, or a blob that is not what its name says.</summary>
public sealed class OfflineArchiveException(string message) : Exception(message);

/// <summary>
/// The domain's <c>FieldDataType</c> names in declaration order: the archive stores the number, the API answers the
/// name, and this library may not reference the domain. Pinned against the enum by OfflineResponderTests.
/// </summary>
public static class OfflineArchiveFieldTypes
{
    public static readonly string[] Names =
        ["Text", "Number", "Date", "DateTime", "Boolean", "SingleSelect", "MultiSelect", "EmailAddress", "Url", "DocumentReference", "Toggle"];
}
