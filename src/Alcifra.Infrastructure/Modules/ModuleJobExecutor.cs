using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Alcifra.Application.Abstractions;
using Alcifra.Domain.Modules;
using Alcifra.Infrastructure.Persistence;
using Alcifra.ModuleAbi;

namespace Alcifra.Infrastructure.Modules;

/// <summary>What one run of a module job did, failure included (ABI 2.4, ADR 1117).</summary>
/// <param name="Report">The counts the job answered with — zeros when it threw before answering.</param>
/// <param name="Failure">Null for a completed run; otherwise the timeout or the exception's type and
/// message, truncated.</param>
public sealed record ModuleJobOutcome(ModuleJobReport Report, string? Failure)
{
    public bool Succeeded => Failure is null;
}

/// <summary>
/// Runs ONE module job for ONE tenant (ABI 2.4, ADR 1117): the platform's half of the contract — the
/// timeout, the failure containment and the recorded outcome — around the module's own work.
/// </summary>
/// <remarks>
/// <para>
/// Scoped, one instance per run: the scope's accessors are set for the run's tenant and module, so the
/// facade the job receives acts as the module under exactly the grants the tenant consented to. The run
/// record is written from a FRESH scope, because the run's own context may be mid-transaction or broken
/// after the failure that is being recorded.
/// </para>
/// <para>
/// A timeout cancels the token at the declared deadline and stops WAITING a minute later: the core cannot
/// kill a task that ignores cancellation, so it records the failure, lets the next interval retry, and the
/// claim lease (twice the timeout, at least ten minutes) outlives the orphan — an item acted on late must
/// not be acted on again by the other instance.
/// </para>
/// </remarks>
public sealed class ModuleJobExecutor(
    AlcifraDbContext dbContext,
    CurrentTenantAccessor tenantAccessor,
    ModuleIdentityAccessor identity,
    ICurrentServiceAccountAccessor serviceAccountAccessor,
    IModuleArchiveFacade archive,
    IServiceProvider services,
    IServiceScopeFactory scopeFactory,
    ILogger<ModuleJobExecutor> logger)
{
    /// <summary>How long past the declared timeout the core keeps waiting for a task that ignores its
    /// cancellation token before recording the run as failed and moving on.</summary>
    public static readonly TimeSpan TimeoutGrace = TimeSpan.FromMinutes(1);

    private static readonly TimeSpan MinLease = TimeSpan.FromMinutes(10);
    private const int FailureLength = 1000;

    public async Task<ModuleJobOutcome> ExecuteAsync(
        string moduleId, ModuleJob job, Guid tenantId, CancellationToken cancellationToken)
    {
        tenantAccessor.TenantId = tenantId;
        identity.ModuleId = moduleId;

        // The run's CALLING identity is the module's principal (ADR 0736): a background job has no user, and the
        // facade's writes attribute themselves to the caller — without this a job creating a document through
        // CreateDocumentAsync fails with "requires a calling identity". The tenant was set just above, so the
        // principal is resolved in this run's tenant (each run has its own scope).
        if (serviceAccountAccessor is CurrentServiceAccountAccessor mutablePrincipal)
        {
            mutablePrincipal.ServiceAccountId = (await ModulePrincipal.FindAsync(dbContext, moduleId, cancellationToken))?.Id;
        }

        var lease = TimeSpan.FromTicks(Math.Max(job.Timeout.Ticks * 2, MinLease.Ticks));
        var context = new ModuleJobContext(dbContext, tenantId, moduleId, job.Key, lease, services, archive);
        var startedAt = DateTimeOffset.UtcNow;
        var report = new ModuleJobReport(0, 0, 0);
        string? failure = null;

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(job.Timeout);
        Task<ModuleJobReport>? run = null;
        try
        {
            // INSIDE the guard: a delegate that throws synchronously (before returning a task) is the
            // same failure as one that faults, and must be contained the same way.
            run = job.Run(context, cts.Token);
            report = await run.WaitAsync(job.Timeout + TimeoutGrace, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Host shutdown: the run was cut short by us, not failed by the module — no record.
            throw;
        }
        catch (TimeoutException)
        {
            failure = Truncate($"Timed out after {job.Timeout}.");
            logger.LogError(
                "Module {ModuleId} job {JobKey} for tenant {TenantId} ignored its cancellation at {Timeout} and the core stopped waiting; it may still be running, and the run is recorded as failed.",
                moduleId, job.Key, tenantId, job.Timeout);
            ObserveOrphan(run!);
        }
        catch (OperationCanceledException)
        {
            failure = Truncate($"Timed out after {job.Timeout}.");
            logger.LogError(
                "Module {ModuleId} job {JobKey} for tenant {TenantId} was cancelled at its timeout of {Timeout}.",
                moduleId, job.Key, tenantId, job.Timeout);
        }
        catch (Exception e)
        {
            failure = Truncate($"{e.GetType().Name}: {e.Message}");
            logger.LogError(
                e,
                "Module {ModuleId} job {JobKey} for tenant {TenantId} failed; it retries at its next interval and other jobs are unaffected.",
                moduleId, job.Key, tenantId);
        }

        var outcome = new ModuleJobOutcome(report, failure);
        await RecordAsync(moduleId, job.Key, tenantId, startedAt, DateTimeOffset.UtcNow, outcome);
        return outcome;
    }

    /// <summary>Logs an abandoned task's eventual outcome so an exception is never unobserved.</summary>
    private void ObserveOrphan(Task run) =>
        _ = run.ContinueWith(
            t => logger.LogWarning(
                t.Exception,
                "The abandoned module-job run has now ended, faulted."),
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

    private async Task RecordAsync(
        string moduleId, string jobKey, Guid tenantId, DateTimeOffset startedAt, DateTimeOffset finishedAt,
        ModuleJobOutcome outcome)
    {
        try
        {
            await UpsertInFreshScopeAsync(moduleId, jobKey, tenantId, startedAt, finishedAt, outcome);
        }
        catch (Exception e)
        {
            // Two instances finishing the same instant race the INSERT; the unique key decides and the
            // loser retries as an update.
            logger.LogDebug(e, "Recording the last run of module {ModuleId} job {JobKey} failed once; retrying.", moduleId, jobKey);
            try
            {
                await UpsertInFreshScopeAsync(moduleId, jobKey, tenantId, startedAt, finishedAt, outcome);
            }
            catch (Exception retryFailure)
            {
                logger.LogWarning(
                    retryFailure,
                    "Could not record the last run of module {ModuleId} job {JobKey} for tenant {TenantId}; the run's own log line stands.",
                    moduleId, jobKey, tenantId);
            }
        }
    }

    private async Task UpsertInFreshScopeAsync(
        string moduleId, string jobKey, Guid tenantId, DateTimeOffset startedAt, DateTimeOffset finishedAt,
        ModuleJobOutcome outcome)
    {
        using var scope = scopeFactory.CreateScope();
        scope.ServiceProvider.GetRequiredService<CurrentTenantAccessor>().TenantId = tenantId;
        var db = scope.ServiceProvider.GetRequiredService<AlcifraDbContext>();

        var row = await db.ModuleJobRuns
            .SingleOrDefaultAsync(r => r.ModuleId == moduleId && r.JobKey == jobKey);
        if (row is null)
        {
            row = new ModuleJobRun { Id = Guid.NewGuid(), TenantId = tenantId, ModuleId = moduleId, JobKey = jobKey };
            db.ModuleJobRuns.Add(row);
        }

        row.StartedAt = startedAt;
        row.FinishedAt = finishedAt;
        row.Claimed = outcome.Report.Claimed;
        row.Done = outcome.Report.Done;
        row.Failed = outcome.Report.Failed;
        row.Failure = outcome.Failure;

        await db.SaveChangesAsync();
    }

    private static string Truncate(string text) =>
        text.Length <= FailureLength ? text : text[..FailureLength];
}
