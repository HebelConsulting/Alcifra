using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Alcifra.Infrastructure.Persistence;

namespace Alcifra.Infrastructure.Diagnostics;

/// <summary>
/// Deletes what client diagnostics outlived (#2684, ADR 1146): uploaded entries by ReceivedAt, presence rows by
/// LastSeenAt. Runs in both app instances, so it touches nothing but rows past their age — a pure, idempotent
/// age-delete by one statement per batch, where two instances deleting the same expired rows is the same answer twice
/// (ADR 0836's claim requirement is about WORK that must not be done twice; a delete-where has no such second effect,
/// which is stated in the ADR rather than silently inherited).
/// </summary>
public sealed class ClientDiagnosticsSweep(AlcifraDbContext dbContext, IOptions<ClientDiagnosticsOptions> options, ILogger<ClientDiagnosticsSweep> logger)
{
    private const int BatchSize = 5000;

    public async Task<int> SweepAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        var deleted = 0;

        var entriesBefore = now.AddDays(-options.Value.RetentionDays);
        int batch;
        do
        {
            batch = await dbContext.ClientDiagnosticEntries
                .Where(e => e.ReceivedAt < entriesBefore)
                .Take(BatchSize)
                .ExecuteDeleteAsync(cancellationToken);
            deleted += batch;
        }
        while (batch == BatchSize);

        var presenceBefore = now.AddDays(-options.Value.PresenceRetentionDays);
        do
        {
            batch = await dbContext.ClientInstances
                .Where(i => i.LastSeenAt < presenceBefore)
                .Take(BatchSize)
                .ExecuteDeleteAsync(cancellationToken);
            deleted += batch;
        }
        while (batch == BatchSize);

        if (deleted > 0)
        {
            logger.LogInformation("Client-diagnostics sweep deleted {Count} expired row(s).", deleted);
        }

        return deleted;
    }
}
