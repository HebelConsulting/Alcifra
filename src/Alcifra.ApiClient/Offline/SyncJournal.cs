using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Alcifra.ApiClient.Offline;

/// <summary>The v1 atomic operations an offline overlay journal can carry (ADR 1230).</summary>
[JsonConverter(typeof(JsonStringEnumConverter<SyncOperationKind>))]
public enum SyncOperationKind
{
    [JsonStringEnumMemberName("newDocument")]
    NewDocument,
    [JsonStringEnumMemberName("newFolder")]
    NewFolder,
    [JsonStringEnumMemberName("newVersion")]
    NewVersion,
    [JsonStringEnumMemberName("annotationAdded")]
    AnnotationAdded,
    [JsonStringEnumMemberName("annotationUpdated")]
    AnnotationUpdated,
    [JsonStringEnumMemberName("annotationDeleted")]
    AnnotationDeleted,
    [JsonStringEnumMemberName("chatMessageAdded")]
    ChatMessageAdded,
    [JsonStringEnumMemberName("chatMessageEdited")]
    ChatMessageEdited,
    [JsonStringEnumMemberName("indexFieldSet")]
    IndexFieldSet,
    [JsonStringEnumMemberName("tagAdded")]
    TagAdded,
    [JsonStringEnumMemberName("tagRemoved")]
    TagRemoved,
    [JsonStringEnumMemberName("referenceAdded")]
    ReferenceAdded,
    [JsonStringEnumMemberName("referenceRemoved")]
    ReferenceRemoved,
    [JsonStringEnumMemberName("rename")]
    Rename,
    [JsonStringEnumMemberName("move")]
    Move,
    [JsonStringEnumMemberName("delete")]
    Delete,
}

/// <summary>What a journal entry acts on: the ids the operation names (client-created ids on the road).</summary>
public sealed record SyncJournalTarget(
    Guid? DocumentId = null,
    Guid? ParentId = null,
    Guid? VersionId = null,
    Guid? AnnotationId = null,
    Guid? ChatMessageId = null,
    Guid? FieldDefinitionId = null,
    Guid? ReferenceId = null);

/// <summary>The server state an entry was authored against (ADR 1230): the If-Match ETag and, where relevant, the base version/hash.</summary>
public sealed record SyncJournalBase(
    string? DocumentEtag = null,
    Guid? VersionId = null,
    string? Sha256 = null,
    string? ItemFingerprint = null);

public sealed record NewFolderPayload(string Name, Guid? MaskVersionId = null);

public sealed record NewDocumentPayload(
    string Name,
    Guid? MaskVersionId = null,
    string? Sha256 = null,
    string? FileExtension = null,
    string? Comment = null,
    DateOnly? DocumentDate = null,
    TimeOnly? DocumentTime = null);

public sealed record NewVersionPayload(
    string Sha256,
    string FileExtension,
    DateOnly? DocumentDate = null,
    TimeOnly? DocumentTime = null,
    string? Comment = null);

/// <summary>
/// The text style an offline annotation journal entry or conflict carries. A mutable class with a parameterless
/// constructor so it crosses both JSON and XML surfaces (the Api's resource serializers).
/// </summary>
public sealed class AnnotationTextStylePayload
{
    public AnnotationTextStylePayload()
    {
    }

    public AnnotationTextStylePayload(
        string? FontFamily = null,
        int? FontSizePx = null,
        int? SizeBasis = null,
        bool Bold = false,
        bool Italic = false,
        bool Underline = false,
        bool Strikethrough = false)
    {
        this.FontFamily = FontFamily;
        this.FontSizePx = FontSizePx;
        this.SizeBasis = SizeBasis;
        this.Bold = Bold;
        this.Italic = Italic;
        this.Underline = Underline;
        this.Strikethrough = Strikethrough;
    }

    public string? FontFamily { get; set; }

    public int? FontSizePx { get; set; }

    public int? SizeBasis { get; set; }

    public bool Bold { get; set; }

    public bool Italic { get; set; }

    public bool Underline { get; set; }

    public bool Strikethrough { get; set; }
}

public sealed record AnnotationPayload(
    int PageIndex,
    int Kind,
    double PositionX,
    double PositionY,
    double? Width,
    double? Height,
    string? Points,
    string Text,
    string Color,
    AnnotationTextStylePayload? TextStyle = null);

public sealed record ChatMessagePayload(string Body, Guid? ParentMessageId = null);

public sealed record IndexFieldPayload(IReadOnlyList<string> Values);

public sealed record TagPayload(string Tag);

public sealed record ReferencePayload(Guid TargetDocumentId);

public sealed record RenamePayload(string Name);

public sealed record MovePayload(Guid ParentId);

/// <summary>A no-argument operation's payload: an empty JSON object (deletions, removals).</summary>
public sealed record SyncEmptyPayload;

/// <summary>
/// One typed, hash-chained overlay-journal entry (ADR 1230, schema version 1). <see cref="Sequence"/> orders
/// application and dependencies; <see cref="AuthoredAt"/> is the device UTC time; <see cref="Hash"/> covers the
/// entry without itself and <see cref="PreviousHash"/> links it to the entry before.
/// </summary>
public sealed record SyncJournalEntry
{
    public int SchemaVersion { get; init; } = SyncJournal.SchemaVersion;

    public long Sequence { get; init; }

    public Guid IdempotencyKey { get; init; }

    public SyncOperationKind Operation { get; init; }

    public SyncJournalTarget Target { get; init; } = new();

    public SyncJournalBase? Base { get; init; }

    public JsonElement? Payload { get; init; }

    public IReadOnlyList<long> Dependencies { get; init; } = [];

    public DateTimeOffset AuthoredAt { get; init; }

    public string? PreviousHash { get; init; }

    public string? Hash { get; init; }
}

/// <summary>Reads, validates and appends the JSON-lines hash chain of <c>sync/journal.jsonl</c> (ADR 1230).</summary>
public static class SyncJournal
{
    public const int SchemaVersion = 1;

    /// <summary>Parses the journal file and verifies its schema, sequence, dependencies and hash chain. A missing or empty file is an empty journal.</summary>
    public static IReadOnlyList<SyncJournalEntry> Parse(byte[]? bytes)
    {
        if (bytes is null || bytes.Length == 0)
        {
            return [];
        }

        var text = Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF');
        var entries = new List<SyncJournalEntry>();
        var number = 0;
        foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            number++;
            SyncJournalEntry? entry;
            try
            {
                entry = JsonSerializer.Deserialize<SyncJournalEntry>(line, SyncJson.Options);
            }
            catch (JsonException exception)
            {
                throw new SyncFormatException($"Journal line {number} is not valid JSON.", exception);
            }

            entries.Add(entry ?? throw new SyncFormatException($"Journal line {number} is empty."));
        }

        Validate(entries);
        return entries;
    }

    /// <summary>Parses one journal entry from a JSON element and verifies its own schema and hash (not its place in a chain).</summary>
    public static SyncJournalEntry ParseEntry(JsonElement element)
    {
        SyncJournalEntry? entry;
        try
        {
            entry = JsonSerializer.Deserialize<SyncJournalEntry>(element.GetRawText(), SyncJson.Options);
        }
        catch (JsonException exception)
        {
            throw new SyncFormatException("A journal entry is not valid JSON.", exception);
        }

        if (entry is null)
        {
            throw new SyncFormatException("A journal entry is empty.");
        }

        ValidateEntry(entry);
        return entry;
    }

    /// <summary>Serializes one entry as its canonical journal line (the hash/digest form both sides use).</summary>
    public static string SerializeEntry(SyncJournalEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return JsonSerializer.Serialize(entry, SyncJson.Options);
    }

    /// <summary>Parses one canonical journal line and validates its own schema and hash.</summary>
    public static SyncJournalEntry ParseLine(string line)
    {
        try
        {
            using var document = JsonDocument.Parse(line);
            return ParseEntry(document.RootElement);
        }
        catch (JsonException exception)
        {
            throw new SyncFormatException("A journal entry is not valid JSON.", exception);
        }
    }

    /// <summary>Serializes entries as JSON lines (LF-terminated), as <c>sync/journal.jsonl</c> stores them.</summary>
    public static byte[] ToBytes(IEnumerable<SyncJournalEntry> entries)
    {
        var builder = new StringBuilder();
        foreach (var entry in entries)
        {
            builder.Append(JsonSerializer.Serialize(entry, SyncJson.Options)).Append('\n');
        }

        return Encoding.UTF8.GetBytes(builder.ToString());
    }

    /// <summary>Adds the next sequence, links it to the previous hash and signs it; validates the resulting chain.</summary>
    public static SyncJournalEntry Next<TPayload>(
        IReadOnlyList<SyncJournalEntry> existing,
        Guid idempotencyKey,
        SyncOperationKind operation,
        SyncJournalTarget target,
        SyncJournalBase? baseExpectations,
        TPayload payload,
        IReadOnlyList<long>? dependencies = null,
        DateTimeOffset? authoredAt = null)
        where TPayload : notnull
    {
        ArgumentNullException.ThrowIfNull(existing);
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(payload);
        Validate(existing);
        if (idempotencyKey == Guid.Empty)
        {
            throw new SyncFormatException("A journal entry needs a non-empty idempotency key.");
        }

        if (existing.Any(e => e.IdempotencyKey == idempotencyKey))
        {
            throw new SyncChainException($"The journal already contains idempotency key {idempotencyKey}.");
        }

        var entry = new SyncJournalEntry
        {
            SchemaVersion = SchemaVersion,
            Sequence = existing.Count == 0 ? 1 : existing[^1].Sequence + 1,
            IdempotencyKey = idempotencyKey,
            Operation = operation,
            Target = target,
            Base = baseExpectations,
            Payload = JsonSerializer.SerializeToElement(payload, SyncJson.Options),
            Dependencies = dependencies?.Distinct().Order().ToList() ?? [],
            AuthoredAt = (authoredAt ?? DateTimeOffset.UtcNow).ToUniversalTime(),
            PreviousHash = existing.Count == 0 ? null : existing[^1].Hash,
        };
        entry = entry with { Hash = ComputeHash(entry) };
        Validate([.. existing, entry]);
        return entry;
    }

    /// <summary>The typed payload of an entry, or a named format refusal when it is absent or a different shape.</summary>
    public static T PayloadOf<T>(SyncJournalEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (entry.Payload is not { } payload)
        {
            throw new SyncFormatException($"Journal entry {entry.Sequence} has no payload.");
        }

        try
        {
            return JsonSerializer.Deserialize<T>(payload, SyncJson.Options)
                ?? throw new SyncFormatException($"Journal entry {entry.Sequence} has an empty payload.");
        }
        catch (JsonException exception)
        {
            throw new SyncFormatException($"Journal entry {entry.Sequence} is not a {typeof(T).Name} payload.", exception);
        }
    }

    /// <summary>
    /// Rebuilds the journal after the entries named by <paramref name="appliedIdempotencyKeys"/> leave it (ADR 1230
    /// slice 3): remaining pending entries are renumbered contiguously from 1, dependencies on applied entries are
    /// dropped and pending dependencies remapped, and the hash chain is recomputed. A dependency that is neither
    /// applied nor pending is a chain error.
    /// </summary>
    public static IReadOnlyList<SyncJournalEntry> Rebuild(
        IReadOnlyList<SyncJournalEntry> original, IReadOnlyCollection<Guid> appliedIdempotencyKeys)
    {
        ArgumentNullException.ThrowIfNull(original);
        ArgumentNullException.ThrowIfNull(appliedIdempotencyKeys);
        Validate(original);
        var applied = appliedIdempotencyKeys.ToHashSet();
        var appliedSequences = original.Where(e => applied.Contains(e.IdempotencyKey)).Select(e => e.Sequence).ToHashSet();
        var pending = original.Where(e => !applied.Contains(e.IdempotencyKey)).ToList();
        var sequenceMap = pending.Select((e, index) => (Old: e.Sequence, New: (long)(index + 1)))
            .ToDictionary(p => p.Old, p => p.New);
        var rebuilt = new List<SyncJournalEntry>(pending.Count);
        foreach (var entry in pending)
        {
            var dependencies = new List<long>();
            foreach (var dependency in entry.Dependencies)
            {
                if (appliedSequences.Contains(dependency))
                {
                    continue;
                }

                if (!sequenceMap.TryGetValue(dependency, out var mapped))
                {
                    throw new SyncChainException(
                        $"Journal entry {entry.Sequence} depends on sequence {dependency}, which is neither applied nor pending.");
                }

                dependencies.Add(mapped);
            }

            var next = entry with
            {
                Sequence = sequenceMap[entry.Sequence],
                Dependencies = dependencies.Distinct().Order().ToList(),
                PreviousHash = rebuilt.Count == 0 ? null : rebuilt[^1].Hash,
                Hash = null,
            };
            rebuilt.Add(next with { Hash = ComputeHash(next) });
        }

        Validate(rebuilt);
        return rebuilt;
    }

    /// <summary>The SHA-256 of the entry's typed JSON without its <see cref="SyncJournalEntry.Hash"/>, lowercase hex.</summary>
    public static string ComputeHash(SyncJournalEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var unsigned = entry with { Hash = null };
        var bytes = JsonSerializer.SerializeToUtf8Bytes(unsigned, SyncJson.Options);
        return Convert.ToHexStringLower(SHA256.HashData(bytes));
    }

    /// <summary>Checks schema version, ordered sequences, idempotency keys, dependencies and the hash chain.</summary>
    public static void Validate(IReadOnlyList<SyncJournalEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var keys = new HashSet<Guid>();
        long expectedSequence = 1;
        string? previousHash = null;
        foreach (var entry in entries)
        {
            if (entry is null)
            {
                throw new SyncFormatException("The journal contains an empty entry.");
            }

            ValidateEntry(entry);
            if (keys.Add(entry.IdempotencyKey) is false)
            {
                throw new SyncChainException($"The journal repeats idempotency key {entry.IdempotencyKey}.");
            }

            if (entry.Sequence != expectedSequence)
            {
                throw new SyncChainException($"Journal sequence {entry.Sequence} is out of order (expected {expectedSequence}).");
            }

            if (previousHash is null)
            {
                if (!string.IsNullOrEmpty(entry.PreviousHash))
                {
                    throw new SyncChainException($"Journal entry {entry.Sequence} must not name a previous hash.");
                }
            }
            else if (!string.Equals(entry.PreviousHash, previousHash, StringComparison.Ordinal))
            {
                throw new SyncChainException($"Journal entry {entry.Sequence} does not chain to the previous entry.");
            }

            previousHash = entry.Hash;
            expectedSequence++;
        }
    }

    /// <summary>Checks one entry's own schema, dependencies and hash, without requiring a sequence of one.</summary>
    public static void ValidateEntry(SyncJournalEntry entry)
    {
        if (entry.SchemaVersion != SchemaVersion)
        {
            throw new SyncFormatException($"Journal entry {entry.Sequence} has unsupported schema version {entry.SchemaVersion}.");
        }

        if (!Enum.IsDefined(entry.Operation))
        {
            throw new SyncFormatException($"Journal entry {entry.Sequence} has an unknown operation.");
        }

        if (entry.IdempotencyKey == Guid.Empty)
        {
            throw new SyncFormatException($"Journal entry {entry.Sequence} has no idempotency key.");
        }

        if (entry.Target is null)
        {
            throw new SyncFormatException($"Journal entry {entry.Sequence} has no target.");
        }

        if (entry.Payload is not { ValueKind: JsonValueKind.Object })
        {
            throw new SyncFormatException($"Journal entry {entry.Sequence} has no payload object.");
        }

        if (entry.Dependencies is null)
        {
            throw new SyncFormatException($"Journal entry {entry.Sequence} has no dependency list.");
        }

        foreach (var dependency in entry.Dependencies)
        {
            if (dependency <= 0 || dependency >= entry.Sequence)
            {
                throw new SyncChainException($"Journal entry {entry.Sequence} depends on sequence {dependency}, which is not an earlier entry.");
            }
        }

        if (string.IsNullOrEmpty(entry.Hash) || !string.Equals(ComputeHash(entry), entry.Hash, StringComparison.OrdinalIgnoreCase))
        {
            throw new SyncChainException($"Journal entry {entry.Sequence} does not match its hash.");
        }
    }
}
