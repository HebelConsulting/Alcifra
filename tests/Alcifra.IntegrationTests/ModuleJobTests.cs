using System.Data.Common;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Alcifra.Application.Abstractions;
using Alcifra.Domain.Modules;
using Alcifra.Domain.Tenants;
using Alcifra.Infrastructure.Modules;
using Alcifra.Infrastructure.Persistence;
using Alcifra.ModuleAbi;

namespace Alcifra.IntegrationTests;

// The module background-job platform (ABI 2.4, ADR 1117, core #2490): claim-before-act across two hosts,
// one transaction per item, failure isolation, the timeout, and the last-run status the module reports from.
public class ModuleJobTests
{
    private const string ModuleId = "job-module";

    private sealed class TestUserAccessor : ICurrentUserAccessor
    {
        public Guid? UserId { get; set; }
    }

    private sealed class TestServiceAccountAccessor : ICurrentServiceAccountAccessor
    {
        public Guid? ServiceAccountId { get; set; }
    }

    private static DbContextOptions<AlcifraDbContext> Options(DbConnection connection) =>
        new DbContextOptionsBuilder<AlcifraDbContext>().UseSqlite(connection).Options;

    /// <summary>
    /// Builds the host services a job run uses: the core context (from <paramref name="contextFactory"/>,
    /// given the scope's tenant accessor), the module accessors the executor sets, the real facade (its
    /// optional collaborators absent — the jobs here need only InTransactionAsync), the executor and the
    /// status reader.
    /// </summary>
    private static ServiceProvider BuildProvider(Func<CurrentTenantAccessor, AlcifraDbContext> contextFactory)
    {
        var services = new ServiceCollection();
        services.AddLogging(builder => builder.SetMinimumLevel(LogLevel.Warning));
        services.AddScoped<CurrentTenantAccessor>();
        services.AddScoped<ICurrentTenantAccessor>(sp => sp.GetRequiredService<CurrentTenantAccessor>());
        services.AddScoped<ModuleIdentityAccessor>();
        services.AddScoped<ICurrentUserAccessor, TestUserAccessor>();
        services.AddScoped<CurrentServiceAccountAccessor>();
        services.AddScoped<ICurrentServiceAccountAccessor>(sp => sp.GetRequiredService<CurrentServiceAccountAccessor>());
        services.AddScoped(sp => contextFactory(sp.GetRequiredService<CurrentTenantAccessor>()));
        services.AddScoped(_ => ModuleReadModelCatalog.Empty);
        services.AddScoped<IModuleArchiveFacade>(sp => new ModuleArchiveFacade(
            sp.GetRequiredService<AlcifraDbContext>(),
            sp.GetRequiredService<ICurrentUserAccessor>(),
            sp.GetRequiredService<ICurrentServiceAccountAccessor>(),
            identity: sp.GetRequiredService<ModuleIdentityAccessor>(),
            readModels: sp.GetRequiredService<ModuleReadModelCatalog>(),
            services: sp));
        services.AddScoped<ModuleJobExecutor>();
        services.AddScoped<IModuleJobStatus, ModuleJobStatusReader>();
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    private static async Task SeedAsync(Func<AlcifraDbContext> newContext, Guid tenantId)
    {
        await using (var setup = newContext())
        {
            await setup.Database.EnsureCreatedAsync();
        }

        await using var seed = newContext();
        seed.Tenants.Add(new Tenant { Id = tenantId, Name = "Tenant", CreatedAt = DateTimeOffset.UtcNow });
        await seed.SaveChangesAsync();
    }

    private static IServiceScope ScopeFor(ServiceProvider provider, Guid tenantId, string moduleId)
    {
        var scope = provider.CreateScope();
        scope.ServiceProvider.GetRequiredService<CurrentTenantAccessor>().TenantId = tenantId;
        scope.ServiceProvider.GetRequiredService<ModuleIdentityAccessor>().ModuleId = moduleId;
        return scope;
    }

    private static ModuleJobContext ContextFor(IServiceScope scope, Guid tenantId, string jobKey) =>
        new(
            scope.ServiceProvider.GetRequiredService<AlcifraDbContext>(),
            tenantId, ModuleId, jobKey, TimeSpan.FromMinutes(10),
            scope.ServiceProvider,
            scope.ServiceProvider.GetRequiredService<IModuleArchiveFacade>());

    [Fact]
    public async Task A_claim_is_won_once_and_lapses_by_lease_or_release()
    {
        using var connection = new SqliteConnection("Filename=:memory:");
        await connection.OpenAsync();
        var tenantId = Guid.NewGuid();
        await SeedAsync(() => new AlcifraDbContext(Options(connection), new CurrentTenantAccessor()), tenantId);
        await using var provider = BuildProvider(accessor => new AlcifraDbContext(Options(connection), accessor));

        using (var firstHost = ScopeFor(provider, tenantId, ModuleId))
        using (var secondHost = ScopeFor(provider, tenantId, ModuleId))
        {
            var first = ContextFor(firstHost, tenantId, "job");
            var second = ContextFor(secondHost, tenantId, "job");

            Assert.True(await first.TryClaimAsync("item-1"));
            Assert.False(await second.TryClaimAsync("item-1"));   // the other instance's live lease wins

            // A released claim is immediately claimable again.
            await first.ReleaseAsync("item-1");
            Assert.True(await second.TryClaimAsync("item-1"));

            // A lapsed lease — the crashed-instance path — is claimable without a release.
            var db = firstHost.ServiceProvider.GetRequiredService<AlcifraDbContext>();
            var lapsed = await db.ModuleJobClaims.SingleAsync(c => c.ItemKey == "item-1");
            lapsed.ClaimedUntil = DateTimeOffset.UtcNow.AddMinutes(-1);
            await db.SaveChangesAsync();
            Assert.True(await first.TryClaimAsync("item-1"));
        }
    }

    [Fact]
    public async Task Two_hosts_claim_before_acting_so_one_item_runs_once()
    {
        // A FILE-backed database, two connections: the only shape in which both INSERTs really race.
        var path = Path.Combine(Path.GetTempPath(), $"module-jobs-{Guid.NewGuid():N}.db");
        var connectionString = $"Data Source={path};Pooling=False;Default Timeout=30";
        var tenantId = Guid.NewGuid();
        await using (var wal = new SqliteConnection(connectionString))
        {
            await wal.OpenAsync();
            await using var pragma = wal.CreateCommand();
            pragma.CommandText = "PRAGMA journal_mode=WAL;";
            await pragma.ExecuteNonQueryAsync();
        }

        try
        {
            await SeedAsync(
                () => new AlcifraDbContext(Options(Open(connectionString)), new CurrentTenantAccessor()), tenantId);
            await using var provider = BuildProvider(accessor => new AlcifraDbContext(Options(Open(connectionString)), accessor));

            var winners = 0;
            var job = new ModuleJob(
                "race", "Race", TimeSpan.FromHours(1), TimeSpan.FromMinutes(1),
                async (context, cancellationToken) =>
                {
                    if (!await context.TryClaimAsync("the-one-item", cancellationToken))
                    {
                        return new ModuleJobReport(0, 0, 0);   // claimed by the other host — do nothing
                    }

                    Interlocked.Increment(ref winners);
                    return new ModuleJobReport(1, 1, 0);
                });

            using var barrier = new Barrier(2);
            async Task<int> HostAsync()
            {
                using var scope = provider.CreateScope();
                scope.ServiceProvider.GetRequiredService<CurrentTenantAccessor>().TenantId = tenantId;
                var executor = scope.ServiceProvider.GetRequiredService<ModuleJobExecutor>();
                barrier.SignalAndWait();
                var outcome = await executor.ExecuteAsync(ModuleId, job, tenantId, CancellationToken.None);
                return outcome.Report.Done;
            }

            var done = await Task.WhenAll(Task.Run(HostAsync), Task.Run(HostAsync));

            Assert.Equal(1, Volatile.Read(ref winners));
            Assert.Equal(1, done.Sum());
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try
            {
                File.Delete(path);
            }
            catch (IOException)
            {
                // A test-local file left behind on a locked handle is harmless.
            }
        }
    }

    [Fact]
    public async Task A_run_is_recorded_and_the_module_reads_it_back_as_its_own_status()
    {
        using var connection = new SqliteConnection("Filename=:memory:");
        await connection.OpenAsync();
        var tenantId = Guid.NewGuid();
        await SeedAsync(() => new AlcifraDbContext(Options(connection), new CurrentTenantAccessor()), tenantId);
        await using var provider = BuildProvider(accessor => new AlcifraDbContext(Options(connection), accessor));

        var job = new ModuleJob(
            "publisher", "Publisher", TimeSpan.FromHours(1), TimeSpan.FromMinutes(1),
            (_, _) => Task.FromResult(new ModuleJobReport(3, 2, 1)));

        using (var host = provider.CreateScope())
        {
            host.ServiceProvider.GetRequiredService<CurrentTenantAccessor>().TenantId = tenantId;
            var executor = host.ServiceProvider.GetRequiredService<ModuleJobExecutor>();
            var outcome = await executor.ExecuteAsync(ModuleId, job, tenantId, CancellationToken.None);
            Assert.True(outcome.Succeeded);
        }

        using (var reader = ScopeFor(provider, tenantId, ModuleId))
        {
            var status = reader.ServiceProvider.GetRequiredService<IModuleJobStatus>();
            var last = await status.LastRunAsync("publisher");
            Assert.NotNull(last);
            Assert.Equal(3, last.Claimed);
            Assert.Equal(2, last.Done);
            Assert.Equal(1, last.Failed);
            Assert.Null(last.Failure);
        }

        // Another module asks for the same key and gets nothing: status is scoped to the calling module.
        using (var stranger = ScopeFor(provider, tenantId, "other-module"))
        {
            Assert.Null(await stranger.ServiceProvider.GetRequiredService<IModuleJobStatus>().LastRunAsync("publisher"));
        }
    }

    [Fact]
    public async Task A_job_acts_as_the_modules_own_principal()
    {
        using var connection = new SqliteConnection("Filename=:memory:");
        await connection.OpenAsync();
        var tenantId = Guid.NewGuid();
        await SeedAsync(() => new AlcifraDbContext(Options(connection), new CurrentTenantAccessor()), tenantId);
        await using var provider = BuildProvider(accessor => new AlcifraDbContext(Options(connection), accessor));

        Guid? principalId;
        using (var seed = provider.CreateScope())
        {
            seed.ServiceProvider.GetRequiredService<CurrentTenantAccessor>().TenantId = tenantId;
            principalId = (await ModulePrincipal.EnsureAsync(
                seed.ServiceProvider.GetRequiredService<AlcifraDbContext>(), ModuleId, "Job Module", tenantId, CancellationToken.None)).Id;
        }

        using var host = provider.CreateScope();
        host.ServiceProvider.GetRequiredService<CurrentTenantAccessor>().TenantId = tenantId;
        var job = new ModuleJob(
            "identity", "Identity", TimeSpan.FromHours(1), TimeSpan.FromMinutes(1),
            (context, _) =>
            {
                var id = context.Services.GetRequiredService<ICurrentServiceAccountAccessor>().ServiceAccountId;
                return Task.FromResult(new ModuleJobReport(1, id == principalId ? 1 : 0, 0));
            });

        var outcome = await host.ServiceProvider.GetRequiredService<ModuleJobExecutor>()
            .ExecuteAsync(ModuleId, job, tenantId, CancellationToken.None);

        Assert.True(outcome.Succeeded);
        Assert.Equal(1, outcome.Report.Done);
    }

    [Fact]
    public async Task A_throwing_job_is_contained_recorded_and_does_not_stop_the_next_job()
    {
        using var connection = new SqliteConnection("Filename=:memory:");
        await connection.OpenAsync();
        var tenantId = Guid.NewGuid();
        await SeedAsync(() => new AlcifraDbContext(Options(connection), new CurrentTenantAccessor()), tenantId);
        await using var provider = BuildProvider(accessor => new AlcifraDbContext(Options(connection), accessor));

        using var host = provider.CreateScope();
        host.ServiceProvider.GetRequiredService<CurrentTenantAccessor>().TenantId = tenantId;
        var executor = host.ServiceProvider.GetRequiredService<ModuleJobExecutor>();

        var throwing = new ModuleJob(
            "broken", "Broken", TimeSpan.FromHours(1), TimeSpan.FromMinutes(1),
            (_, _) => throw new InvalidOperationException("boom"));
        var outcome = await executor.ExecuteAsync(ModuleId, throwing, tenantId, CancellationToken.None);

        Assert.False(outcome.Succeeded);
        Assert.Contains("InvalidOperationException", outcome.Failure);
        Assert.Contains("boom", outcome.Failure);

        // The host — and the next job — are unaffected.
        var fine = new ModuleJob(
            "fine", "Fine", TimeSpan.FromHours(1), TimeSpan.FromMinutes(1),
            (_, _) => Task.FromResult(new ModuleJobReport(1, 1, 0)));
        Assert.True((await executor.ExecuteAsync(ModuleId, fine, tenantId, CancellationToken.None)).Succeeded);

        using var reader = ScopeFor(provider, tenantId, ModuleId);
        var last = await reader.ServiceProvider.GetRequiredService<IModuleJobStatus>().LastRunAsync("broken");
        Assert.NotNull(last);
        Assert.Contains("boom", last!.Failure);
    }

    [Fact]
    public async Task A_hung_job_is_cancelled_at_its_declared_timeout()
    {
        using var connection = new SqliteConnection("Filename=:memory:");
        await connection.OpenAsync();
        var tenantId = Guid.NewGuid();
        await SeedAsync(() => new AlcifraDbContext(Options(connection), new CurrentTenantAccessor()), tenantId);
        await using var provider = BuildProvider(accessor => new AlcifraDbContext(Options(connection), accessor));

        var hung = new ModuleJob(
            "hung", "Hung", TimeSpan.FromHours(1), TimeSpan.FromSeconds(1),
            async (_, cancellationToken) =>
            {
                await Task.Delay(TimeSpan.FromSeconds(30), cancellationToken);
                return new ModuleJobReport(1, 1, 0);
            });

        using var host = provider.CreateScope();
        host.ServiceProvider.GetRequiredService<CurrentTenantAccessor>().TenantId = tenantId;
        var executor = host.ServiceProvider.GetRequiredService<ModuleJobExecutor>();

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var outcome = await executor.ExecuteAsync(ModuleId, hung, tenantId, CancellationToken.None);
        stopwatch.Stop();

        Assert.False(outcome.Succeeded);
        Assert.Contains("Timed out", outcome.Failure);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(10), $"the run should end at its timeout, took {stopwatch.Elapsed}.");
    }

    [Fact]
    public async Task One_item_commits_in_one_transaction_and_a_throw_rolls_it_back()
    {
        using var connection = new SqliteConnection("Filename=:memory:");
        await connection.OpenAsync();
        var tenantId = Guid.NewGuid();
        await SeedAsync(() => new AlcifraDbContext(Options(connection), new CurrentTenantAccessor()), tenantId);
        await using var provider = BuildProvider(accessor => new AlcifraDbContext(Options(connection), accessor));

        var job = new ModuleJob(
            "txn", "Transaction", TimeSpan.FromHours(1), TimeSpan.FromMinutes(1),
            async (context, cancellationToken) =>
            {
                await context.InTransactionAsync(
                    async () =>
                    {
                        // The module's own write — here a core row standing in for a read-model row — commits
                        // with the facade's document writes, and rolls back with them.
                        var db = context.Services.GetRequiredService<AlcifraDbContext>();
                        db.ModuleJobRuns.Add(new ModuleJobRun
                        {
                            Id = Guid.NewGuid(),
                            TenantId = context.TenantId,
                            ModuleId = ModuleId,
                            JobKey = "marker",
                            StartedAt = DateTimeOffset.UtcNow,
                            FinishedAt = DateTimeOffset.UtcNow,
                        });
                        await db.SaveChangesAsync(cancellationToken);
                        throw new InvalidOperationException("rolled back");
                    },
                    cancellationToken);
                return new ModuleJobReport(1, 1, 0);
            });

        using var host = provider.CreateScope();
        host.ServiceProvider.GetRequiredService<CurrentTenantAccessor>().TenantId = tenantId;
        Assert.False((await host.ServiceProvider.GetRequiredService<ModuleJobExecutor>()
            .ExecuteAsync(ModuleId, job, tenantId, CancellationToken.None)).Succeeded);

        // The marker row was committed inside the item's transaction only — the throw rolled it back.
        using var check = ScopeFor(provider, tenantId, ModuleId);
        var db = check.ServiceProvider.GetRequiredService<AlcifraDbContext>();
        Assert.False(await db.ModuleJobRuns.AnyAsync(r => r.JobKey == "marker"));
    }

    [Fact]
    public async Task The_worker_runs_a_due_job_once_per_interval_for_an_active_tenant()
    {
        using var connection = new SqliteConnection("Filename=:memory:");
        await connection.OpenAsync();
        var tenantId = Guid.NewGuid();
        await SeedAsync(() => new AlcifraDbContext(Options(connection), new CurrentTenantAccessor()), tenantId);
        await using (var seed = new AlcifraDbContext(Options(connection), new CurrentTenantAccessor { TenantId = tenantId }))
        {
            seed.ModuleActivations.Add(new ModuleActivation
            {
                Id = Guid.NewGuid(),
                TenantId = tenantId,
                ModuleId = ModuleId,
                ActivatedAt = DateTimeOffset.UtcNow,
                // No licence (ABI 1.23): the activation never deactivates by itself.
            });
            await seed.SaveChangesAsync();
        }

        await using var provider = BuildProvider(accessor => new AlcifraDbContext(Options(connection), accessor));

        var runs = 0;
        var module = new StubModule(new ModuleJob(
            "tick", "Tick", TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(1),
            (_, _) =>
            {
                Interlocked.Increment(ref runs);
                return Task.FromResult(new ModuleJobReport(0, 0, 0));
            }));
        var worker = new ModuleJobWorker(
            provider.GetRequiredService<IServiceScopeFactory>(),
            [new ModuleLoader.LoadedModule(module, "stub-module.dll")],
            NullLogger<ModuleJobWorker>.Instance);

        var start = DateTimeOffset.UtcNow;
        Assert.Equal(1, await worker.SweepAsync(start, CancellationToken.None));
        await UntilAsync(() => Volatile.Read(ref runs) == 1);

        // Not due within its interval — and a run that completed before it was recorded "in flight" must
        // not sit there suppressing every later run.
        Assert.Equal(0, await worker.SweepAsync(start.AddMinutes(5), CancellationToken.None));
        Assert.Equal(1, Volatile.Read(ref runs));

        Assert.Equal(1, await worker.SweepAsync(start.AddMinutes(11), CancellationToken.None));
        await UntilAsync(() => Volatile.Read(ref runs) == 2);
    }

    private static async Task UntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("the job did not run within 10 s.");
            }

            await Task.Delay(20);
        }
    }

    private sealed class StubModule(ModuleJob job) : IIndustryModule
    {
        public string ModuleId => ModuleJobTests.ModuleId;

        public string DisplayName => "Stub";

        public int AbiMajorVersion => ModuleAbiVersion.Major;

        public string LicenseVerifyKeyPem => string.Empty;

        public IReadOnlyList<ModuleMaskSeed> Masks => [];

        public IReadOnlyList<ModuleJob> Jobs => [job];

        public void ConfigureServices(IServiceCollection services)
        {
        }
    }

    private static SqliteConnection Open(string connectionString)
    {
        var connection = new SqliteConnection(connectionString);
        connection.Open();
        return connection;
    }
}
