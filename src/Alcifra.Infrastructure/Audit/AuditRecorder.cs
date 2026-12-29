using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using Alcifra.Application.Abstractions;
using Alcifra.Domain.Audit;
using Alcifra.Infrastructure.Acl;
using Alcifra.Infrastructure.Persistence;
using Alcifra.Infrastructure.Persistence.Configurations;

namespace Alcifra.Infrastructure.Audit;

// See ADR "Audit trail (first slice)". Resolves the current actor + a name snapshot and appends an
// AuditEvent. Registered scoped in AddInfrastructure. If no actor or tenant can be resolved, the call
// does not throw — auditing must never break the action it records — but since #1312 it is a WARNING,
// not a silent no-op: a background worker, a startup seed or a pre-sign-in protocol edge that calls
// RecordAsync here loses its event (use RecordForActorAsync there), and an append-only hash-chained log
// discarding an append quietly is how the EmailAbandoned events were never written in production while
// the code read as though they were.
public class AuditRecorder : IAuditRecorder
{
    private const int MaxAppendAttempts = 8;
    private static readonly string[] TenantFilterOnly = ["TenantFilter"];

    private readonly AlcifraDbContext _dbContext;
    private readonly ICurrentUserAccessor _currentUserAccessor;
    private readonly ICurrentServiceAccountAccessor _currentServiceAccountAccessor;
    private readonly ICurrentPlatformAdministratorAccessor _currentPlatformAdministratorAccessor;
    private readonly ICurrentTenantAccessor _currentTenantAccessor;
    private readonly ICurrentImpersonationAccessor _currentImpersonationAccessor;
    private readonly CurrentSystemActorAccessor _systemActorAccessor;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<AuditRecorder> _logger;

    public AuditRecorder(
        AlcifraDbContext dbContext,
        ICurrentUserAccessor currentUserAccessor,
        ICurrentServiceAccountAccessor currentServiceAccountAccessor,
        ICurrentPlatformAdministratorAccessor currentPlatformAdministratorAccessor,
        ICurrentTenantAccessor currentTenantAccessor,
        ICurrentImpersonationAccessor currentImpersonationAccessor,
        CurrentSystemActorAccessor systemActorAccessor,
        [FromKeyedServices("demo-clock")] TimeProvider timeProvider,
        ILogger<AuditRecorder> logger)
    {
        _logger = logger;
        _systemActorAccessor = systemActorAccessor;
        _dbContext = dbContext;
        _currentUserAccessor = currentUserAccessor;
        _currentServiceAccountAccessor = currentServiceAccountAccessor;
        _currentPlatformAdministratorAccessor = currentPlatformAdministratorAccessor;
        _currentTenantAccessor = currentTenantAccessor;
        _currentImpersonationAccessor = currentImpersonationAccessor;
        _timeProvider = timeProvider;
    }

    public async Task RecordAsync(
        string action,
        string? targetType = null,
        Guid? targetId = null,
        string? targetName = null,
        string? details = null,
        Guid? tenantId = null,
        CancellationToken cancellationToken = default,
        AuditOfflineOrigin? offlineOrigin = null)
    {
        var (actorType, actorId, actorName) = await ResolveActorAsync(cancellationToken);

        if (actorId is not { } resolvedActorId || (tenantId ?? _currentTenantAccessor.TenantId) is not { } effectiveTenant)
        {
            // Loud, not silent (#1312): the guard has TWO clauses, and the EmailAbandoned drop survived two
            // ADRs precisely because a caller that reasoned about the tenant half never learned the actor
            // half also gated. Name the discarded action and the failing half, and name the fix.
            _logger.LogWarning(
                "Audit event {Action} on {TargetType} {TargetId} was DROPPED: {Reason}. A caller with no "
                + "ambient principal (a background worker, a startup seed, a protocol edge before sign-in) "
                + "must use RecordForActorAsync instead.",
                action, targetType, targetId, actorId is null ? "no actor resolvable" : "no tenant resolvable");
            return;
        }

        await AppendAsync(new AuditEvent
        {
            Id = Guid.NewGuid(),
            TenantId = effectiveTenant,
            Timestamp = AuditEventHasher.TruncateToMicroseconds(_timeProvider.GetUtcNow()),
            ActorType = actorType,
            ActorId = resolvedActorId,
            ActorName = actorName ?? "(unknown)",
            Action = action,
            TargetType = targetType,
            TargetId = targetId,
            TargetName = targetName,
            Details = details,
            Origin = offlineOrigin is null ? null : offlineOrigin.OriginKind ?? AuditOrigins.OfflineSync,
            SyncBatchId = offlineOrigin?.BatchId,
            SyncDeviceId = offlineOrigin?.DeviceId,
            SyncDeviceName = offlineOrigin?.DeviceName,
            SyncCertificateThumbprint = offlineOrigin?.CertificateThumbprint,
            Hash = string.Empty, // set by AppendAsync
        }, effectiveTenant, cancellationToken);
    }

    public async Task RecordForActorAsync(
        AuditActorType actorType,
        Guid actorId,
        string actorName,
        Guid tenantId,
        string action,
        string? targetType = null,
        Guid? targetId = null,
        string? targetName = null,
        string? details = null,
        CancellationToken cancellationToken = default,
        AuditOfflineOrigin? offlineOrigin = null)
    {
        await AppendAsync(new AuditEvent
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            Timestamp = AuditEventHasher.TruncateToMicroseconds(_timeProvider.GetUtcNow()),
            ActorType = actorType,
            ActorId = actorId,
            ActorName = actorName,
            Action = action,
            TargetType = targetType,
            TargetId = targetId,
            TargetName = targetName,
            Details = details,
            Origin = offlineOrigin is null ? null : offlineOrigin.OriginKind ?? AuditOrigins.OfflineSync,
            SyncBatchId = offlineOrigin?.BatchId,
            SyncDeviceId = offlineOrigin?.DeviceId,
            SyncDeviceName = offlineOrigin?.DeviceName,
            SyncCertificateThumbprint = offlineOrigin?.CertificateThumbprint,
            Hash = string.Empty, // set by AppendAsync
        }, tenantId, cancellationToken);
    }

    // Appends the event as the next link in its tenant's hash chain (ADR 0318, 1190): reads the chain tip (its
    // Sequence + Hash) for that tenant — ignoring the tenant query filter, since a record may target a tenant other
    // than the current request context (a platform-admin tenant-create, a login) — then sets Sequence = tip+1 and
    // Hash = SHA-256(tip.Hash + canonical). On PostgreSQL a transaction-scoped advisory lock keyed by the tenant
    // serialises the tip read, hash and insert, so concurrent same-tenant appends queue instead of colliding on the
    // unique (TenantId, Sequence) index. That index stays as the last-resort integrity guard, and the retry loop
    // remains a fallback for providers without the lock (SQLite in tests) or an unexpected race.
    private async Task AppendAsync(AuditEvent auditEvent, Guid tenantId, CancellationToken cancellationToken)
    {
        var isPostgres = _dbContext.Database.IsNpgsql();

        // On PostgreSQL an owned transaction is needed for the transaction-scoped advisory lock: without one
        // SaveChanges' implicit transaction would release the lock before the row commits. Inside a caller's unit
        // of work the lock joins that transaction and is released with it, keeping chain order consistent with
        // what actually commits. A collision inside an ambient transaction must roll back only this attempt's
        // insert, so each attempt runs inside a savepoint there. SQLite has no such lock: its single-writer
        // serialisation plus the unique index and retry loop stay the backstop.
        var ambient = _dbContext.Database.CurrentTransaction;
        var owned = isPostgres && ambient is null
            ? await _dbContext.Database.BeginTransactionAsync(cancellationToken)
            : null;

        try
        {
            for (var attempt = 1; ; attempt++)
            {
                var savepoint = string.Empty;
                if (isPostgres)
                {
                    var active = owned ?? ambient!;
                    if (owned is null)
                    {
                        savepoint = $"alcifra_audit_append_{attempt}";
                        await active.CreateSavepointAsync(savepoint, cancellationToken);
                    }

                    await _dbContext.Database.ExecuteSqlRawAsync(
                        "SELECT pg_advisory_xact_lock({0})", [TenantAuditLockKey(tenantId)], cancellationToken);
                }

                var tip = await _dbContext.AuditEvents
                    .IgnoreQueryFilters(TenantFilterOnly)
                    .Where(e => e.TenantId == tenantId)
                    .OrderByDescending(e => e.Sequence)
                    .Select(e => new { e.Sequence, e.Hash })
                    .FirstOrDefaultAsync(cancellationToken);

                auditEvent.Sequence = tip is null ? 0 : tip.Sequence + 1;
                auditEvent.Hash = AuditEventHasher.ComputeHash(tip?.Hash ?? AuditEventHasher.Genesis, auditEvent);

                _dbContext.AuditEvents.Add(auditEvent);
                try
                {
                    await _dbContext.SaveChangesAsync(cancellationToken);
                    if (owned is not null)
                    {
                        await owned.CommitAsync(cancellationToken);
                        await owned.DisposeAsync();
                        owned = null;
                    }
                    else if (savepoint.Length > 0)
                    {
                        await ambient!.ReleaseSavepointAsync(savepoint, cancellationToken);
                    }

                    return;
                }
                catch (DbUpdateException ex) when (IsSequenceCollision(ex) && attempt < MaxAppendAttempts)
                {
                    // Fallback path — on PostgreSQL the advisory lock should make this unreachable; SQLite (and
                    // any provider without the lock) still arbitrates through the unique index. Detach, clear
                    // the failed attempt's transaction state, and recompute against the new tip; count it so a
                    // regression of the serialisation is visible.
                    AuditChainMetrics.SequenceCollisions.Add(1);
                    _logger.LogWarning(
                        "Audit append for tenant {TenantId} lost sequence {Sequence} to a concurrent append; retrying ({Attempt} of {MaxAttempts})",
                        tenantId, auditEvent.Sequence, attempt, MaxAppendAttempts);

                    _dbContext.Entry(auditEvent).State = EntityState.Detached;
                    if (savepoint.Length > 0)
                    {
                        await ambient!.RollbackToSavepointAsync(savepoint, cancellationToken);
                        await ambient.ReleaseSavepointAsync(savepoint, cancellationToken);
                    }
                    else if (owned is not null)
                    {
                        await owned.RollbackAsync(cancellationToken);
                        await owned.DisposeAsync();
                        owned = await _dbContext.Database.BeginTransactionAsync(cancellationToken);
                    }
                }
                catch (DbUpdateException ex) when (IsSequenceCollision(ex))
                {
                    AuditChainMetrics.ExhaustedRetries.Add(1);
                    _logger.LogError(
                        ex,
                        "Audit append for tenant {TenantId} failed after {MaxAttempts} attempts at sequence {Sequence}; the {Action} event on {TargetType} {TargetId} was NOT recorded",
                        tenantId, MaxAppendAttempts, auditEvent.Sequence, auditEvent.Action, auditEvent.TargetType, auditEvent.TargetId);

                    throw;
                }
                catch (DbUpdateException ex)
                {
                    // A genuine failure, not a lost sequence race: one Error line naming the audit event, then rethrow.
                    _logger.LogError(
                        ex,
                        "Audit append for tenant {TenantId} failed at sequence {Sequence}; the {Action} event on {TargetType} {TargetId} was NOT recorded",
                        tenantId, auditEvent.Sequence, auditEvent.Action, auditEvent.TargetType, auditEvent.TargetId);

                    throw;
                }
            }
        }
        finally
        {
            if (owned is not null)
            {
                await owned.DisposeAsync();
            }
        }
    }

    // A stable key in PostgreSQL's advisory-lock space for one tenant's chain. Collisions across tenants would only
    // over-serialise two unrelated chains, never corrupt one — and are practically impossible with 64 bits.
    private static long TenantAuditLockKey(Guid tenantId)
    {
        Span<byte> bytes = stackalloc byte[16];
        tenantId.TryWriteBytes(bytes);
        return BitConverter.ToInt64(bytes[..8]) ^ BitConverter.ToInt64(bytes[8..]);
    }

    private static bool IsSequenceCollision(DbUpdateException exception)
    {
        for (var ex = exception.InnerException; ex is not null; ex = ex.InnerException)
        {
            if (ex is PostgresException { SqlState: "23505", ConstraintName: AuditEventConfiguration.SequenceIndexName })
            {
                return true;
            }

            if (ex is Microsoft.Data.Sqlite.SqliteException { SqliteErrorCode: 19 } sqlite
                && sqlite.Message.Contains("AuditEvents.TenantId, AuditEvents.Sequence", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    // Name lookups IgnoreQueryFilters — a PlatformAdministrator has no tenant, and even a User/ServiceAccount
    // event may be recorded against a tenant other than the one the filter is set to.
    private async Task<(AuditActorType Type, Guid? Id, string? Name)> ResolveActorAsync(CancellationToken cancellationToken)
    {
        if (_currentUserAccessor.UserId is { } userId)
        {
            // The rights check of the same request already loaded this user's principal facts (#3112); reuse
            // its name snapshot and fall back to the unfiltered lookup when no tenant lookup applies.
            string? name = null;
            if (_currentTenantAccessor.TenantId is not null && _dbContext.MetadataCache is not null)
            {
                try
                {
                    var principal = await PrincipalLookup.GetUserAsync(_dbContext, userId, cancellationToken);
                    if (principal.DisplayName is { Length: > 0 })
                    {
                        name = principal.DisplayName;
                    }
                }
                catch (InvalidOperationException)
                {
                    // No principal row under the ambient tenant: the unfiltered lookup below answers null.
                }
            }

            name ??= await _dbContext.Users.IgnoreQueryFilters()
                .Where(u => u.Id == userId).Select(u => u.DisplayName).SingleOrDefaultAsync(cancellationToken);

            // During impersonation (ADR "User impersonation") the actor is the target user; annotate the name
            // with the acting admin so every impersonated action stays attributable.
            if (_currentImpersonationAccessor.ImpersonatorUserId is { } impersonatorId)
            {
                var impersonator = await _dbContext.Users.IgnoreQueryFilters()
                    .Where(u => u.Id == impersonatorId).Select(u => u.DisplayName).SingleOrDefaultAsync(cancellationToken);
                name = $"{name} (impersonated by {impersonator})";
            }

            return (AuditActorType.User, userId, name);
        }

        if (_currentServiceAccountAccessor.ServiceAccountId is { } serviceAccountId)
        {
            string? name = null;
            if (_currentTenantAccessor.TenantId is not null && _dbContext.MetadataCache is not null)
            {
                try
                {
                    var principal = await PrincipalLookup.GetServiceAccountAsync(_dbContext, serviceAccountId, cancellationToken);
                    if (principal.Name is { Length: > 0 })
                    {
                        name = principal.Name;
                    }
                }
                catch (InvalidOperationException)
                {
                    // No principal row under the ambient tenant: the unfiltered lookup below answers null.
                }
            }

            name ??= await _dbContext.ServiceAccounts.IgnoreQueryFilters()
                .Where(s => s.Id == serviceAccountId).Select(s => s.Name).SingleOrDefaultAsync(cancellationToken);
            return (AuditActorType.ServiceAccount, serviceAccountId, name);
        }

        if (_currentPlatformAdministratorAccessor.PlatformAdministratorId is { } platformAdministratorId)
        {
            var name = await _dbContext.PlatformAdministrators
                .Where(p => p.Id == platformAdministratorId).Select(p => p.Name).SingleOrDefaultAsync(cancellationToken);
            return (AuditActorType.PlatformAdministrator, platformAdministratorId, name);
        }

        // A scope acting for no principal may have declared itself a NAMED system actor (#1329 — the
        // department-mailbox delivery is the founding case): its downstream RecordAsync calls then attribute
        // to System/Guid.Empty with that name instead of warn-dropping. Checked LAST, so any real principal
        // in the scope always wins.
        if (_systemActorAccessor.Name is { Length: > 0 } systemName)
        {
            return (AuditActorType.System, Guid.Empty, systemName);
        }

        return (AuditActorType.User, null, null);
    }
}
