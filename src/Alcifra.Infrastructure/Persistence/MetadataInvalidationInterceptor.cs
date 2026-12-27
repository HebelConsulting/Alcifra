using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Alcifra.Application.Abstractions;

namespace Alcifra.Infrastructure.Persistence;

/// <summary>
/// Flushes the <see cref="MetadataInvalidationQueue"/> when a transaction commits (ADR 1273): the cache version
/// bump for a metadata write inside an explicit transaction must happen AFTER the commit, never before.
/// </summary>
public sealed class MetadataInvalidationInterceptor(
    MetadataInvalidationQueue queue,
    ITenantMetadataCache cache) : DbTransactionInterceptor
{
    public override void TransactionCommitted(DbTransaction transaction, TransactionEndEventData eventData)
    {
        InvalidateSynchronously();
        base.TransactionCommitted(transaction, eventData);
    }

    public override async Task TransactionCommittedAsync(
        DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
    {
        await InvalidateAsync();
        await base.TransactionCommittedAsync(transaction, eventData, cancellationToken);
    }

    public override void TransactionRolledBack(DbTransaction transaction, TransactionEndEventData eventData)
    {
        queue.Discard();
        base.TransactionRolledBack(transaction, eventData);
    }

    public override Task TransactionRolledBackAsync(
        DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
    {
        queue.Discard();
        return base.TransactionRolledBackAsync(transaction, eventData, cancellationToken);
    }

    private void InvalidateSynchronously()
    {
        var tenants = queue.Drain();
        if (tenants.Count == 0)
        {
            return;
        }

        try
        {
            cache.InvalidateAsync(tenants, CancellationToken.None).GetAwaiter().GetResult();
        }
        catch (Exception)
        {
            // Best-effort: the cache implementation logs; a cache hiccup must never fail a committed transaction.
        }
    }

    private async Task InvalidateAsync()
    {
        var tenants = queue.Drain();
        if (tenants.Count == 0)
        {
            return;
        }

        try
        {
            await cache.InvalidateAsync(tenants, CancellationToken.None);
        }
        catch (Exception)
        {
            // Best-effort: the cache implementation logs; a cache hiccup must never fail a committed transaction.
        }
    }
}
