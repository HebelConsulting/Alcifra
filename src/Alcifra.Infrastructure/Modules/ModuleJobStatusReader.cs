using Microsoft.EntityFrameworkCore;
using Alcifra.Infrastructure.Persistence;
using Alcifra.ModuleAbi;

namespace Alcifra.Infrastructure.Modules;

/// <summary>
/// The module-facing answer for "how did my job last run" (ABI 2.4, ADR 1117): reads the recorded last run
/// for the CALLING module — the identity the host sets at every module boundary — and the ambient tenant,
/// which the query filter supplies.
/// </summary>
public sealed class ModuleJobStatusReader(AlcifraDbContext dbContext, ModuleIdentityAccessor identity) : IModuleJobStatus
{
    public async Task<ModuleJobLastRun?> LastRunAsync(string jobKey, CancellationToken cancellationToken = default)
    {
        if (identity.ModuleId is not { } moduleId)
        {
            return null;
        }

        var run = await dbContext.ModuleJobRuns.AsNoTracking()
            .Where(r => r.ModuleId == moduleId && r.JobKey == jobKey)
            .Select(r => new { r.StartedAt, r.FinishedAt, r.Claimed, r.Done, r.Failed, r.Failure })
            .SingleOrDefaultAsync(cancellationToken);

        return run is null
            ? null
            : new ModuleJobLastRun(run.StartedAt, run.FinishedAt, run.Claimed, run.Done, run.Failed, run.Failure);
    }
}
