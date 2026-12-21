using System.Text;
using System.Text.Json;
using Alcifra.ApiClient.Offline;

namespace Alcifra.UnitTests.ApiClient;

// The offline write-back journal's typed v1 format and hash chain (ADR 1230): every operation round-trips with its
// payload, sequence/hash links verify, and tampering or an out-of-order chain is refused by name.
public sealed class SyncJournalTests
{
    private static readonly DateTimeOffset Authored = new(2026, 12, 21, 10, 30, 0, TimeSpan.Zero);

    [Fact]
    public void A_journal_round_trips_every_v1_operation_with_its_typed_payload()
    {
        var folder = Guid.NewGuid();
        var document = Guid.NewGuid();
        var version = Guid.NewGuid();
        var annotation = Guid.NewGuid();
        var message = Guid.NewGuid();
        var field = Guid.NewGuid();
        var target = Guid.NewGuid();
        var reference = Guid.NewGuid();
        var entries = new List<SyncJournalEntry>();

        void Append<T>(SyncOperationKind kind, SyncJournalTarget journalTarget, SyncJournalBase? baseExpectations,
            T payload, IReadOnlyList<long>? dependencies = null) where T : notnull =>
            entries.Add(SyncJournal.Next(entries, Guid.NewGuid(), kind, journalTarget, baseExpectations, payload,
                dependencies, Authored.AddSeconds(entries.Count)));

        Append(SyncOperationKind.NewFolder, new SyncJournalTarget(DocumentId: folder), null, new NewFolderPayload("Contracts"));
        Append(SyncOperationKind.NewDocument, new SyncJournalTarget(DocumentId: document, ParentId: folder), null,
            new NewDocumentPayload("Report", Guid.NewGuid(), new string('a', 64), ".pdf", "first version",
                new DateOnly(2026, 12, 1), new TimeOnly(9, 15)), dependencies: [1]);
        Append(SyncOperationKind.NewVersion, new SyncJournalTarget(DocumentId: document, VersionId: version),
            new SyncJournalBase("\"etag-1\"", version, new string('a', 64)),
            new NewVersionPayload(new string('b', 64), ".pdf", new DateOnly(2026, 12, 2), new TimeOnly(10, 0), "second"));
        Append(SyncOperationKind.AnnotationAdded, new SyncJournalTarget(DocumentId: document, VersionId: version, AnnotationId: annotation),
            null, new AnnotationPayload(0, 0, 0.1, 0.2, null, null, null, "note", "#FFEB3B"));
        Append(SyncOperationKind.AnnotationUpdated, new SyncJournalTarget(DocumentId: document, VersionId: version, AnnotationId: annotation),
            null, new AnnotationPayload(1, 1, 0.3, 0.4, 0.2, 0.1, "0,0 1,1", "moved", "#00FF00"));
        Append(SyncOperationKind.AnnotationDeleted, new SyncJournalTarget(DocumentId: document, VersionId: version, AnnotationId: annotation),
            null, new SyncEmptyPayload());
        Append(SyncOperationKind.ChatMessageAdded, new SyncJournalTarget(DocumentId: document, ChatMessageId: message),
            null, new ChatMessagePayload("Please check", null));
        Append(SyncOperationKind.ChatMessageEdited, new SyncJournalTarget(DocumentId: document, ChatMessageId: message),
            null, new ChatMessagePayload("Please check today", null));
        Append(SyncOperationKind.IndexFieldSet, new SyncJournalTarget(DocumentId: document, FieldDefinitionId: field),
            new SyncJournalBase("\"etag-2\""), new IndexFieldPayload(["one", "two"]));
        Append(SyncOperationKind.TagAdded, new SyncJournalTarget(DocumentId: document), null, new TagPayload("urgent"));
        Append(SyncOperationKind.TagRemoved, new SyncJournalTarget(DocumentId: document), null, new TagPayload("old"));
        Append(SyncOperationKind.ReferenceAdded, new SyncJournalTarget(DocumentId: folder, ReferenceId: reference),
            null, new ReferencePayload(target));
        Append(SyncOperationKind.ReferenceRemoved, new SyncJournalTarget(DocumentId: folder, ReferenceId: reference),
            null, new SyncEmptyPayload());
        Append(SyncOperationKind.Rename, new SyncJournalTarget(DocumentId: document), null, new RenamePayload("Renamed"));
        Append(SyncOperationKind.Move, new SyncJournalTarget(DocumentId: document), null, new MovePayload(folder));
        Append(SyncOperationKind.Delete, new SyncJournalTarget(DocumentId: document), null, new SyncEmptyPayload());

        Assert.Equal(16, entries.Count);
        Assert.Equal(16, entries.Select(e => e.Operation).Distinct().Count());
        Assert.Equal(Enumerable.Range(1, 16).Select(i => (long)i), entries.Select(e => e.Sequence));
        Assert.Null(entries[0].PreviousHash);
        Assert.All(entries, e => Assert.Equal(64, e.Hash!.Length));
        Assert.All(entries.Zip(entries.Skip(1)), pair => Assert.Equal(pair.First.Hash, pair.Second.PreviousHash));
        Assert.Equal([1L], entries[1].Dependencies);
        Assert.All(entries, e => Assert.Equal(TimeSpan.Zero, e.AuthoredAt.Offset));

        var jsonLines = Encoding.UTF8.GetString(SyncJournal.ToBytes(entries));
        Assert.Contains("\"schemaVersion\":1", jsonLines, StringComparison.Ordinal);
        Assert.Contains("\"operation\":\"newDocument\"", jsonLines, StringComparison.Ordinal);
        Assert.Contains("\"operation\":\"indexFieldSet\"", jsonLines, StringComparison.Ordinal);

        var parsed = SyncJournal.Parse(SyncJournal.ToBytes(entries));
        Assert.Equal(entries.Count, parsed.Count);
        Assert.Equal(entries.Select(e => e.Hash), parsed.Select(e => e.Hash));
        Assert.Equal(entries.Select(e => e.Operation), parsed.Select(e => e.Operation));
        Assert.Equal("Report", SyncJournal.PayloadOf<NewDocumentPayload>(parsed[1]).Name);
        Assert.Equal(["one", "two"], SyncJournal.PayloadOf<IndexFieldPayload>(parsed[8]).Values);
        Assert.Equal(target, SyncJournal.PayloadOf<ReferencePayload>(parsed[11]).TargetDocumentId);
        Assert.Equal("\"etag-1\"", parsed[2].Base!.DocumentEtag);
        Assert.Equal(new string('a', 64), parsed[2].Base!.Sha256);
        Assert.Equal(Authored.AddSeconds(1), parsed[1].AuthoredAt);
    }

    [Fact]
    public void A_changed_payload_breaks_the_hash_chain()
    {
        var entries = new List<SyncJournalEntry>
        {
            SyncJournal.Next([], Guid.NewGuid(), SyncOperationKind.IndexFieldSet,
                new SyncJournalTarget(DocumentId: Guid.NewGuid(), FieldDefinitionId: Guid.NewGuid()), null,
                new IndexFieldPayload(["before"]), authoredAt: Authored),
        };
        var text = Encoding.UTF8.GetString(SyncJournal.ToBytes(entries));
        var tampered = text.Replace("before", "after", StringComparison.Ordinal);

        var exception = Assert.Throws<SyncChainException>(() => SyncJournal.Parse(Encoding.UTF8.GetBytes(tampered)));

        Assert.Contains("does not match its hash", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("previous")]
    [InlineData("sequence")]
    [InlineData("version")]
    public void A_broken_chain_shape_is_refused_by_name(string kind)
    {
        SyncJournalEntry First() => SyncJournal.Next([], Guid.NewGuid(), SyncOperationKind.Rename,
            new SyncJournalTarget(DocumentId: Guid.NewGuid()), null, new RenamePayload("A"), authoredAt: Authored);

        SyncJournalEntry Entry() => SyncJournal.Next([First()], Guid.NewGuid(), SyncOperationKind.Rename,
            new SyncJournalTarget(DocumentId: Guid.NewGuid()), null, new RenamePayload("B"), authoredAt: Authored.AddSeconds(1));

        switch (kind)
        {
            case "previous":
                var entries = new[] { First(), Entry() with { PreviousHash = new string('0', 64) } };
                Assert.Throws<SyncChainException>(() => SyncJournal.Validate(entries));
                break;
            case "sequence":
                Assert.Throws<SyncChainException>(() => SyncJournal.Validate([First(), Entry() with { Sequence = 3 }]));
                break;
            case "version":
                Assert.Throws<SyncFormatException>(() => SyncJournal.Validate([First() with { SchemaVersion = 2 }]));
                break;
        }
    }

    [Fact]
    public void Next_refuses_a_repeated_idempotency_key_and_a_dependency_on_a_later_entry()
    {
        var key = Guid.NewGuid();
        var first = SyncJournal.Next([], key, SyncOperationKind.Rename, new SyncJournalTarget(DocumentId: Guid.NewGuid()),
            null, new RenamePayload("A"), authoredAt: Authored);
        Assert.Throws<SyncChainException>(() => SyncJournal.Next([first], key, SyncOperationKind.Rename,
            new SyncJournalTarget(DocumentId: Guid.NewGuid()), null, new RenamePayload("B")));
        Assert.Throws<SyncChainException>(() => SyncJournal.Next([first], Guid.NewGuid(), SyncOperationKind.Rename,
            new SyncJournalTarget(DocumentId: Guid.NewGuid()), null, new RenamePayload("B"), dependencies: [2]));
    }

    [Fact]
    public void Malformed_json_and_a_non_object_payload_are_format_refusals()
    {
        Assert.Throws<SyncFormatException>(() => SyncJournal.Parse(Encoding.UTF8.GetBytes("{not json")));
        var entry = SyncJournal.Next([], Guid.NewGuid(), SyncOperationKind.Delete, new SyncJournalTarget(DocumentId: Guid.NewGuid()),
            null, new SyncEmptyPayload(), authoredAt: Authored);
        var noObject = entry with { Payload = JsonSerializer.SerializeToElement("text") };
        noObject = noObject with { Hash = SyncJournal.ComputeHash(noObject) };
        Assert.Throws<SyncFormatException>(() => SyncJournal.Validate([noObject]));
        var wrongShape = entry with { Payload = JsonSerializer.SerializeToElement(new { values = "not-an-array" }) };
        Assert.Throws<SyncFormatException>(() => SyncJournal.PayloadOf<IndexFieldPayload>(wrongShape));
    }
}
