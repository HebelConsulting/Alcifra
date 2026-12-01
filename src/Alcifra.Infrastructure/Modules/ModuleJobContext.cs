using Microsoft.EntityFrameworkCore;
using Alcifra.Domain.Modules;
using Alcifra.Infrastructure.Persistence;
using Alcifra.ModuleAbi;

namespace Alcifra.Infrastructure.Modules;

/// <summary>
/// A running job's context (ABI 2.4, ADR 1117): the ONE tenant it runs for, the facade acting as its module,
/// and the claim/transaction helpers that make an item's act atomic and single-instance.
/// </summary>
/// <remarks>
/// <para>
/// The claim is a row in <see cref="ModuleJobClaim"/>, keyed by (tenant, module, job, item), and it is its
/// own compare-and-swap two ways: two instances INSERTing the very first claim are decided by the unique
/// key, and a taker of an EXPIRED lease loads the row and saves under the concurrency token it read, so a
/// racing taker's save loses with <c>DbUpdateConcurrencyException</c>. A lost race is a normal answer
/// here, never an error. The claim commits OUTSIDE the item's transaction: it must be visible to the other
/// instance and must survive the crash the lease is there for.
/// </para>
/// <para>
/// The claim's SaveChanges commits the claim and nothing else — the job must not be holding tracked writes
/// on this context when it claims, which is also why the contract says to read items <c>AsNoTracking</c>.
/// </para>
/// </remarks>
public sealed class ModuleJobContext : IModuleJobContext
{
    private readonly AlcifraDbContext _dbContext;
    private readonly string _moduleId;
    private readonly string _jobKey;
    private readonly TimeSpan _lease;
    private readonly IModuleArchiveFacade _archive;
    private readonly Dictionary<string, DateTimeOffset> _held = new(StringComparer.Ordinal);

    public ModuleJobContext(
        AlcifraDbContext dbContext,
        Guid tenantId,
        string moduleId,
        string jobKey,
        TimeSpan lease,
        IServiceProvider services,
        IModuleArchiveFacade archive)
    {
        _dbContext = dbContext;
        _moduleId = moduleId;
        _jobKey = jobKey;
        _lease = lease;
        TenantId = tenantId;
        Services = services;
        _archive = archive;
    }

    public Guid TenantId { get; }

    public IServiceProvider Services { get; }

    public IModuleArchiveFacade Archive => _archive;

    public async Task<bool> TryClaimAsync(string itemKey, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(itemKey);
        if (itemKey.Length > 200)
        {
            throw new ArgumentException("An item key is at most 200 characters.", nameof(itemKey));
        }

        // Already held by THIS run: claiming twice in one run must not let the same item act twice.
        if (_held.ContainsKey(itemKey))
        {
            return true;
        }

        var now = DateTimeOffset.UtcNow;
        var until = now + _lease;

        // The tenant half needs no predicate — ModuleJobClaim is ITenantScoped and the query filter is the
        // boundary.
        var claim = await _dbContext.ModuleJobClaims.SingleOrDefaultAsync(
            c => c.ModuleId == _moduleId && c.JobKey == _jobKey && c.ItemKey == itemKey, cancellationToken);
        if (claim is null)
        {
            var insert = new ModuleJobClaim
            {
                Id = Guid.NewGuid(),
                TenantId = TenantId,
                ModuleId = _moduleId,
                JobKey = _jobKey,
                ItemKey = itemKey,
                ClaimedAt = now,
                ClaimedUntil = until,
            };
            _dbContext.ModuleJobClaims.Add(insert);
            try
            {
                await _dbContext.SaveChangesAsync(cancellationToken);
                _held[itemKey] = until;
                return true;
            }
            catch (DbUpdateException)
            {
                // The unique key refused our INSERT: another instance won the first claim — the normal
                // losing answer. Detach ONLY our claim; the context may carry the job's own tracked work.
                _dbContext.Entry(insert).State = EntityState.Detached;

                // Tell a lost race apart from a real write failure: if no claim row exists now, this was
                // not a race (a foreign-key or connection failure, say) and the item must not silently
                // never run.
                var exists = await _dbContext.ModuleJobClaims.AsNoTracking()
                    .AnyAsync(c => c.ModuleId == _moduleId && c.JobKey == _jobKey && c.ItemKey == itemKey, cancellationToken);
                if (!exists)
                {
                    throw;
                }

                return false;
            }
        }

        if (claim.ClaimedUntil >= now)
        {
            _dbContext.Entry(claim).State = EntityState.Detached;
            return false;
        }

        // The lease lapsed (a crashed instance, or an item abandoned long enough): take it over, and let
        // the concurrency token decide a race with another taker.
        claim.ClaimedAt = now;
        claim.ClaimedUntil = until;
        try
        {
            await _dbContext.SaveChangesAsync(cancellationToken);
            _held[itemKey] = until;
            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            _dbContext.Entry(claim).State = EntityState.Detached;
            return false;
        }
        finally
        {
            // Either way the claim is settled; a later job save must not carry it.
            if (_dbContext.Entry(claim).State == EntityState.Unchanged)
            {
                _dbContext.Entry(claim).State = EntityState.Detached;
            }
        }
    }

    public async Task ReleaseAsync(string itemKey, CancellationToken cancellationToken = default)
    {
        if (!_held.Remove(itemKey, out var until))
        {
            return;
        }

        var claim = await _dbContext.ModuleJobClaims.SingleOrDefaultAsync(
            c => c.ModuleId == _moduleId && c.JobKey == _jobKey && c.ItemKey == itemKey, cancellationToken);
        if (claim is null || claim.ClaimedUntil != until)
        {
            // Released already, or the lease lapsed and another instance legitimately holds it now — its
            // claim must not be deleted by us.
            if (claim is not null)
            {
                _dbContext.Entry(claim).State = EntityState.Detached;
            }

            return;
        }

        _dbContext.ModuleJobClaims.Remove(claim);
        try
        {
            await _dbContext.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            // It was taken over between our read and our delete; that instance owns it now.
            _dbContext.Entry(claim).State = EntityState.Detached;
        }
    }

    public Task InTransactionAsync(Func<Task> body, CancellationToken cancellationToken = default) =>
        _archive.InTransactionAsync(body, cancellationToken);
}
