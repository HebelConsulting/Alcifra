using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Alcifra.Application.Abstractions;
using Alcifra.Domain.Diagnostics;
using Alcifra.Infrastructure.Persistence;
using Alcifra.Presentation;

namespace Alcifra.Api.Diagnostics;

/// <summary>
/// The client-diagnostics rules in one place (#2684, ADR 1146): the effective level for a caller, the logon presence
/// record, the upload's filtering and caps. The controller binds, authorizes, delegates and shapes; this decides.
/// </summary>
public sealed class ClientDiagnosticsService(
    AlcifraDbContext dbContext,
    ICurrentTenantAccessor currentTenant)
{
    /// <summary>The caller's effective level: their override wins, else the tenant's; Off collects nothing.</summary>
    public async Task<(ClientDiagnosticLevel Level, bool Forced)> EffectiveAsync(Guid userId, CancellationToken cancellationToken)
    {
        var row = await dbContext.Users
            .Where(u => u.Id == userId)
            .Select(u => new { u.ClientDiagnosticsLevelOverride, u.ClientDiagnosticsForced, u.TenantId })
            .Join(dbContext.Tenants, u => u.TenantId, t => t.Id,
                (u, t) => new { u.ClientDiagnosticsLevelOverride, u.ClientDiagnosticsForced, TenantLevel = t.ClientDiagnosticsLevel })
            .SingleAsync(cancellationToken);

        var level = ClientDiagnosticsLevels.FromStored(row.ClientDiagnosticsLevelOverride ?? row.TenantLevel);
        return (level, row.ClientDiagnosticsForced && level != ClientDiagnosticLevel.Off);
    }

    /// <summary>
    /// Records this install's presence from the client's headers, at logon (#2684): whoami is the one call every client
    /// makes, so that is where the server learns the build and OS. Writes only when the row is new, something visible
    /// changed, or the last sighting is stale — a whoami on every screen must not cost a write each time.
    /// </summary>
    public async Task RecordPresenceAsync(Guid userId, IHeaderDictionary headers, CancellationToken cancellationToken)
    {
        if (currentTenant.TenantId is not { } tenantId)
        {
            return;
        }

        var kind = headers[WireNames.ClientKindHeader].ToString().Trim().ToLowerInvariant();
        var version = headers[WireNames.ClientVersionHeader].ToString().Trim();
        var os = headers[WireNames.ClientOperatingSystemHeader].ToString().Trim();
        if (!Guid.TryParse(headers[WireNames.ClientInstanceHeader].ToString(), out var instanceId)
            || kind is not ("mobile" or "desktop" or "web") || version.Length == 0)
        {
            return;   // a client that reports nothing usable is left alone; there is no one to tell
        }

        if (kind.Length > 16 || version.Length > 40 || os.Length > 100)
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        var existing = await dbContext.ClientInstances.SingleOrDefaultAsync(
            i => i.UserId == userId && i.InstanceId == instanceId, cancellationToken);

        if (existing is null)
        {
            dbContext.ClientInstances.Add(new ClientInstance
            {
                Id = Guid.NewGuid(),
                TenantId = tenantId,
                UserId = userId,
                InstanceId = instanceId,
                ClientKind = kind,
                ClientVersion = version,
                OperatingSystem = os.Length == 0 ? null : os,
                FirstSeenAt = now,
                LastSeenAt = now,
            });
            try
            {
                await dbContext.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException)
            {
                // Two requests from one fresh install raced past the read: the other one inserted the row, and the
                // unique index is the arbiter. Presence is a fact, not a command — losing this write changes nothing.
                dbContext.ChangeTracker.Clear();
            }

            return;
        }

        if (existing.ClientKind != kind || existing.ClientVersion != version || existing.OperatingSystem != (os.Length == 0 ? null : os)
            || now - existing.LastSeenAt > TimeSpan.FromHours(1))
        {
            existing.ClientKind = kind;
            existing.ClientVersion = version;
            existing.OperatingSystem = os.Length == 0 ? null : os;
            existing.LastSeenAt = now;
            await dbContext.SaveChangesAsync(cancellationToken);
        }
    }

    /// <summary>
    /// Takes one batch: entries below the caller's effective level are dropped (counted, not refused — the client may
    /// hold older lines than the level now asks for), the per-user cap is enforced by refusing the whole batch, and the
    /// accepted entries are written in ONE save.
    /// </summary>
    public async Task<(int Accepted, int Dropped)> UploadAsync(
        Guid userId, IReadOnlyList<ClientDiagnosticsUpload.Entry> entries, CancellationToken cancellationToken)
    {
        var (level, _) = await EffectiveAsync(userId, cancellationToken);
        if (level == ClientDiagnosticLevel.Off || currentTenant.TenantId is not { } tenantId)
        {
            throw new Errors.Exceptions.Diagnostics.ClientDiagnosticsNotEnabledException();
        }

        var now = DateTimeOffset.UtcNow;
        var accepted = new List<ClientDiagnosticEntry>();
        var dropped = 0;
        foreach (var entry in entries)
        {
            if (!ClientDiagnosticsLevels.IsDefined(entry.Level) || entry.Level == 0 || entry.Level < (int)level
                || entry.InstanceId == Guid.Empty || string.IsNullOrWhiteSpace(entry.Message))
            {
                dropped++;
                continue;
            }

            accepted.Add(new ClientDiagnosticEntry
            {
                Id = Guid.NewGuid(),
                TenantId = tenantId,
                UserId = userId,
                ReceivedAt = now,
                // Normalise to UTC before the write: Npgsql refuses a DateTimeOffset with a non-zero offset for a
                // timestamptz column, and clients send their local offsets (e.g. +01:00) in the ISO timestamp
                // (#2815 benchmark evidence: POST /api/client-diagnostics/entries returned 500 for 9 entries).
                ClientTimestamp = entry.ClientTimestamp == default ? now : entry.ClientTimestamp.ToUniversalTime(),
                Level = entry.Level,
                Category = Truncate(entry.Category, 200) ?? "client",
                Message = Truncate(entry.Message, 4000)!,
                Exception = Truncate(entry.Exception, 2000),
                ClientKind = Truncate(entry.ClientKind?.ToLowerInvariant(), 16) ?? "unknown",
                ClientVersion = Truncate(entry.ClientVersion, 40) ?? string.Empty,
                DeviceLabel = Truncate(entry.DeviceLabel, 100),
                InstanceId = entry.InstanceId,
                CorrelationId = Truncate(entry.CorrelationId, 100),
            });
        }

        if (accepted.Count > 0)
        {
            var stored = await dbContext.ClientDiagnosticEntries.CountAsync(e => e.UserId == userId, cancellationToken);
            if (stored + accepted.Count > ClientDiagnosticsLimits.MaxEntriesPerUser)
            {
                throw new Errors.Exceptions.Diagnostics.ClientDiagnosticsQuotaExceededException(ClientDiagnosticsLimits.MaxEntriesPerUser);
            }

            dbContext.ClientDiagnosticEntries.AddRange(accepted);
            await dbContext.SaveChangesAsync(cancellationToken);
        }

        return (accepted.Count, dropped);
    }

    private static string? Truncate(string? value, int max) =>
        value is null ? null : value.Length <= max ? value : value[..max];
}
