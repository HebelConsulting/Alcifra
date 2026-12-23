using Alcifra.Domain.Abstractions;

namespace Alcifra.Domain.Documents;

// One immutable text revision of a ChatMessage (#2952, ADR 1251): revision 1 is the original posted body and each
// author edit appends the next. The message's Body is the current (latest) revision; readers see the full history
// through the message's `revisions` rel. Only UserPost messages have revisions; system entries are never edited.
public class ChatMessageRevision : ITenantScoped
{
    public Guid Id { get; set; }

    public Guid TenantId { get; set; }

    public Guid ChatMessageId { get; set; }

    // 1-based; unique per message.
    public int RevisionNumber { get; set; }

    public required string Body { get; set; }

    // When this revision became current: the message's CreatedAt for revision 1, the edit time for later ones.
    public DateTimeOffset CreatedAt { get; set; }
}
