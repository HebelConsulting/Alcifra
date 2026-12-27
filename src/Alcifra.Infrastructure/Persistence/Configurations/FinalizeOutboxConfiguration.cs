using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Alcifra.Infrastructure.Documents;

namespace Alcifra.Infrastructure.Persistence.Configurations;

// See ADR 1272. The queue of non-security post-commit obligations of a finalized version — drained oldest-first,
// one claim per row (ADR 0836).
public class FinalizeOutboxConfiguration : IEntityTypeConfiguration<FinalizeOutbox>
{
    public void Configure(EntityTypeBuilder<FinalizeOutbox> builder)
    {
        builder.HasKey(o => o.Id);

        // One obligation of each kind per version: a duplicate ENQUEUE (a retried finalize, a second path) cannot
        // insert a second chat entry or a second notification; the claim, not this index, stops a duplicate drain.
        builder.HasIndex(o => new { o.DocumentVersionId, o.Kind }).IsUnique();

        // The worker's exact predicate: State == Pending, oldest first (plus the reclaim of a stale Processing
        // claim). Without it this is a scan of a table that is empty in the steady state but grows while the
        // worker is down — which is precisely when the drain is hot.
        builder.HasIndex(o => new { o.State, o.EnqueuedAt, o.Id });

        // No store default on State — the same trap EmailOutboxState avoids by starting at 1; every row is
        // written by the enqueue with an explicit state. Attempts starts at zero.
        builder.Property(o => o.Attempts).HasDefaultValue(0);

        // No FK on DocumentId/DocumentVersionId and no tenant FK / ITenantScoped filter: the worker reads across
        // every tenant and sets the tenant context per row, and a row must survive independently — see
        // FinalizeOutbox.
    }
}
