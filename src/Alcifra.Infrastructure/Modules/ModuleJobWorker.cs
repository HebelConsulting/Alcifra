using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Alcifra.Infrastructure.Persistence;
using Alcifra.ModuleAbi;

namespace Alcifra.Infrastructure.Modules;

/// <summary>
/// Hosts the modules' background jobs (ABI 2.4, ADR 1117): once per interval, for every tenant where the
/// module is ACTIVE, on EVERY app instance — the jobs' item claims make the duplication safe by
/// construction, which is what lets the host stay stateless about which instance "owns" a job.
/// </summary>
/// <remarks>
/// <para>
/// Due jobs run as independent tasks, never serially: one long-running job (an upload queue) must not delay
/// every other job on the host by its own duration. A job already in flight is not started twice, and each
/// run is isolated — a throw in one tenant's run is logged and the next tenant still starts. The executor
/// owns the timeout and the recorded outcome; this worker owns only WHEN a run starts.
/// </para>
/// <para>
/// Cadences are clamped to [1 minute, 24 hours] and timeouts to [30 seconds, 1 hour]: a module declaring a
/// sub-minute interval has declared a busy loop, and the clamp bounds the accident rather than trusting it.
/// Lapsed claim rows are purged hourly — a deleted item never returns to release its claim, and this table
/// must not grow by history.
/// </para>
/// </remarks>
public sealed class ModuleJobWorker(
    IServiceScopeFactory scopeFactory,
    IReadOnlyList<ModuleLoader.LoadedModule> modules,
    ILogger<ModuleJobWorker> logger) : BackgroundService
{
    public static readonly TimeSpan MinInterval = TimeSpan.FromMinutes(1);
    public static readonly TimeSpan MaxInterval = TimeSpan.FromHours(24);
    public static readonly TimeSpan MinTimeout = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan MaxTimeout = TimeSpan.FromHours(1);

    /// <summary>Why the first run waits: module jobs sweep, and boot is the busiest moment of an instance's life.</summary>
    public static readonly TimeSpan InitialDelay = TimeSpan.FromMinutes(2);

    private static readonly TimeSpan Tick = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ClaimRetention = TimeSpan.FromDays(7);
    private static readonly TimeSpan PurgeInterval = TimeSpan.FromHours(1);

    private readonly Dictionary<(string ModuleId, string JobKey), DateTimeOffset> _nextDue = [];
    private readonly Dictionary<(string ModuleId, string JobKey), Task> _inFlight = [];
    private readonly object _gate = new();
    private DateTimeOffset _lastPurge = DateTimeOffset.MinValue;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var declared = modules.Sum(m => m.Module.Jobs.Count);
        if (declared == 0)
        {
            return; // the common case: no module on this host contributes background work
        }

        logger.LogInformation(
            "Module job host started: {JobCount} job(s) from {ModuleCount} module(s); first run in {Delay}.",
            declared, modules.Count, InitialDelay);
        try
        {
            await Task.Delay(InitialDelay, stoppingToken);
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await SweepAsync(DateTimeOffset.UtcNow, stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception e)
                {
                    logger.LogWarning(e, "The module-job sweep failed; it retries in {Tick}.", Tick);
                }

                await Task.Delay(Tick, stoppingToken);
            }
        }
        catch (OperationCanceledException)
        {
            // Shutdown.
        }
    }

    /// <summary>Starts every due job; answers how many runs it started. Public so a test can drive one
    /// pass without waiting for the timer.</summary>
    public async Task<int> SweepAsync(DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        if (now - _lastPurge >= PurgeInterval)
        {
            _lastPurge = now;
            await PurgeLapsedClaimsAsync(cancellationToken);
        }

        var activeTenants = await ActiveModuleTenantsAsync(now, cancellationToken);
        var started = 0;
        foreach (var loaded in modules)
        {
            var moduleId = loaded.Module.ModuleId;
            var seenKeys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var job in loaded.Module.Jobs)
            {
                if (!IsValid(moduleId, job, seenKeys))
                {
                    continue;
                }

                var key = (moduleId, job.Key);
                bool inFlight;
                lock (_gate)
                {
                    inFlight = _inFlight.ContainsKey(key)
                        || (_nextDue.TryGetValue(key, out var due) && due > now);
                }

                if (inFlight)
                {
                    continue;
                }

                var tenants = activeTenants.GetValueOrDefault(moduleId) ?? [];

                // The declared values, clamped once: the same numbers decide the next due time and what
                // the executor is told the timeout is.
                var effective = job with
                {
                    Interval = Clamp(job.Interval, MinInterval, MaxInterval),
                    Timeout = Clamp(job.Timeout, MinTimeout, MaxTimeout),
                };
                lock (_gate)
                {
                    _nextDue[key] = now + effective.Interval;

                    // A module with no active tenant has nothing to run: the job still keeps its cadence,
                    // so an activation mid-interval is picked up at the next due time, not immediately.
                    if (tenants.Count > 0)
                    {
                        var run = RunJobAsync(moduleId, effective, tenants, cancellationToken);
                        _inFlight[key] = run;

                        // A run that finished synchronously (an in-memory database, an instantly-answering
                        // job) already removed itself in its own finally — BEFORE this assignment, so the
                        // entry it removed never existed and a completed task would sit here forever,
                        // suppressing every later run of this job. Remove it again; removal is idempotent.
                        if (run.IsCompleted)
                        {
                            _inFlight.Remove(key);
                        }

                        started++;
                    }
                }
            }
        }

        return started;
    }

    private bool IsValid(string moduleId, ModuleJob job, HashSet<string> seenKeys)
    {
        if (string.IsNullOrEmpty(job.Key) || job.Key.Length > 128)
        {
            logger.LogError("Module {ModuleId} declares a job whose key is empty or longer than 128 characters; that job is not run.", moduleId);
            return false;
        }

        if (!seenKeys.Add(job.Key))
        {
            logger.LogError("Module {ModuleId} declares job {JobKey} more than once; the duplicate is not run.", moduleId, job.Key);
            return false;
        }

        if (job.Interval <= TimeSpan.Zero)
        {
            logger.LogError("Module {ModuleId} job {JobKey} declares a non-positive interval; that job is not run.", moduleId, job.Key);
            return false;
        }

        if (job.Timeout <= TimeSpan.Zero)
        {
            logger.LogError("Module {ModuleId} job {JobKey} declares a non-positive timeout; that job is not run.", moduleId, job.Key);
            return false;
        }

        return true;
    }

    private async Task RunJobAsync(
        string moduleId, ModuleJob job, IReadOnlyList<Guid> tenants, CancellationToken cancellationToken)
    {
        try
        {
            foreach (var tenantId in tenants)
            {
                try
                {
                    using var scope = scopeFactory.CreateScope();
                    var executor = scope.ServiceProvider.GetRequiredService<ModuleJobExecutor>();
                    var outcome = await executor.ExecuteAsync(moduleId, job, tenantId, cancellationToken);
                    if (outcome.Succeeded)
                    {
                        logger.LogDebug(
                            "Module {ModuleId} job {JobKey} for tenant {TenantId}: {Claimed} claimed, {Done} done, {Failed} failed.",
                            moduleId, job.Key, tenantId,
                            outcome.Report.Claimed, outcome.Report.Done, outcome.Report.Failed);
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception e)
                {
                    logger.LogError(
                        e,
                        "Module {ModuleId} job {JobKey} for tenant {TenantId} could not be started; the other tenants are unaffected.",
                        moduleId, job.Key, tenantId);
                }
            }
        }
        finally
        {
            lock (_gate)
            {
                _inFlight.Remove((moduleId, job.Key));
            }
        }
    }

    private async Task<Dictionary<string, List<Guid>>> ActiveModuleTenantsAsync(
        DateTimeOffset now, CancellationToken cancellationToken)
    {
        using var scope = scopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<AlcifraDbContext>();
        var activations = await dbContext.ModuleActivations
            .IgnoreQueryFilters(["TenantFilter"])
            .AsNoTracking()
            .ToListAsync(cancellationToken);

        var result = new Dictionary<string, List<Guid>>(StringComparer.Ordinal);
        foreach (var activation in activations.Where(a => ModuleActivationPolicy.IsActive(a, now)))
        {
            if (!result.TryGetValue(activation.ModuleId, out var tenants))
            {
                result[activation.ModuleId] = tenants = [];
            }

            tenants.Add(activation.TenantId);
        }

        return result;
    }

    private async Task PurgeLapsedClaimsAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var scope = scopeFactory.CreateScope();
            var dbContext = scope.ServiceProvider.GetRequiredService<AlcifraDbContext>();
            var cutoff = DateTimeOffset.UtcNow - ClaimRetention;

            // Select first, delete by id: the SQLite provider (which the tests run on) translates a
            // DateTimeOffset comparison in a query but not inside ExecuteDelete/ExecuteUpdate — the same
            // trap the original claim CAS hit. A bounded batch keeps the id list parameter-sized; the next
            // hourly pass continues where this one stopped.
            var lapsed = await dbContext.ModuleJobClaims
                .IgnoreQueryFilters(["TenantFilter"])
                .Where(c => c.ClaimedUntil < cutoff)
                .Select(c => c.Id)
                .Take(500)
                .ToListAsync(cancellationToken);
            if (lapsed.Count == 0)
            {
                return;
            }

            var deleted = await dbContext.ModuleJobClaims
                .IgnoreQueryFilters(["TenantFilter"])
                .Where(c => lapsed.Contains(c.Id))
                .ExecuteDeleteAsync(cancellationToken);
            logger.LogInformation("Purged {Count} lapsed module-job claims.", deleted);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "Purging lapsed module-job claims failed; it retries on the next hourly pass.");
        }
    }

    private static TimeSpan Clamp(TimeSpan value, TimeSpan min, TimeSpan max) =>
        value < min ? min : value > max ? max : value;
}
