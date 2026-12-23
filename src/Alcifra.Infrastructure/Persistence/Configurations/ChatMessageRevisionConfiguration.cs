using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Alcifra.Domain.Documents;
using Alcifra.Domain.Tenants;

namespace Alcifra.Infrastructure.Persistence.Configurations;

public class ChatMessageRevisionConfiguration : IEntityTypeConfiguration<ChatMessageRevision>
{
    public void Configure(EntityTypeBuilder<ChatMessageRevision> builder)
    {
        builder.HasKey(r => r.Id);
        builder.Property(r => r.Body).IsRequired();

        // A message's revision sequence is unique, and the history read walks it in order.
        builder.HasIndex(r => new { r.ChatMessageId, r.RevisionNumber }).IsUnique();
        builder.HasIndex(r => new { r.TenantId, r.ChatMessageId, r.RevisionNumber });

        // A message's revisions are part of the message; the document-delete cascade already removes the thread.
        builder.HasOne<ChatMessage>()
            .WithMany()
            .HasForeignKey(r => r.ChatMessageId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasOne<Tenant>()
            .WithMany()
            .HasForeignKey(r => r.TenantId)
            .OnDelete(DeleteBehavior.Restrict);
    }
}
