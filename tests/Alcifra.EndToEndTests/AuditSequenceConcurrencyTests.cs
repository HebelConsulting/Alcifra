using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Alcifra.Application.Abstractions;
using Alcifra.Domain.Audit;
using Alcifra.Infrastructure.Audit;
using Alcifra.Infrastructure.Persistence;

namespace Alcifra.EndToEndTests;

// Issue #2852: the audit chain's per-tenant sequence used to be arbitrated by the unique index plus a retry,
// which produced 46 duplicate-key errors during the 60-user benchmark. On PostgreSQL AuditRecorder now takes a
// per-tenant transaction-scoped advisory lock before reading the tip, so concurrent same-tenant appends queue
// instead of colliding. This test drives that path on the real database with parallel scopes and pins both the
// gap-free chain and the metrics: zero collision retries, zero exhausted retries.
[Collection(E2ECollection.Name)]
[Trait("Area", "e2e-3")]
public class AuditSequenceConcurrencyTests
{
    private const int Workers = 12;
    private const int EventsPerWorker = 10;

    private readonly E2EApiFactory _factory;

    public AuditSequenceConcurrencyTests(E2EApiFactory factory) => _factory = factory;

    [Fact]
    public async Task Concurrent_same_tenant_appends_stay_contiguous_and_valid_without_collisions()
    {
        var (_, _, tenantId) = await _factory.SeedServiceAccountAsync(canManageRepositories: false);

        var baseline = 0;
        using (var scope = _factory.Services.CreateScope())
        {
            scope.ServiceProvider.GetRequiredService<CurrentTenantAccessor>().TenantId = tenantId;
            baseline = await scope.ServiceProvider.GetRequiredService<AlcifraDbContext>().AuditEvents.CountAsync();
        }

        long collisions = 0;
        long exhausted = 0;
        using var listener = new MeterListener();
        listener.SetMeasurementEventCallback<long>((instrument, measurement, tags, state) =>
        {
            if (instrument.Name == AuditChainMetrics.SequenceCollisionsName)
            {
                Interlocked.Add(ref collisions, measurement);
            }
            else if (instrument.Name == AuditChainMetrics.ExhaustedRetriesName)
            {
                Interlocked.Add(ref exhausted, measurement);
            }
        });
        listener.EnableMeasurementEvents(AuditChainMetrics.SequenceCollisions);
        listener.EnableMeasurementEvents(AuditChainMetrics.ExhaustedRetries);
        listener.Start();

        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var errors = new ConcurrentBag<Exception>();
        var actorId = Guid.NewGuid();
        var tasks = Enumerable.Range(0, Workers).Select(worker => Task.Run(async () =>
        {
            await gate.Task;
            try
            {
                for (var i = 0; i < EventsPerWorker; i++)
                {
                    using var scope = _factory.Services.CreateScope();
                    scope.ServiceProvider.GetRequiredService<CurrentTenantAccessor>().TenantId = tenantId;
                    await scope.ServiceProvider.GetRequiredService<IAuditRecorder>().RecordForActorAsync(
                        AuditActorType.System,
                        actorId,
                        $"worker-{worker}",
                        tenantId,
                        "Test.ConcurrentAuditAppend",
                        "Document",
                        Guid.NewGuid(),
                        $"event {worker}-{i}");
                }
            }
            catch (Exception ex)
            {
                errors.Add(ex);
            }
        })).ToArray();

        gate.SetResult();
        await Task.WhenAll(tasks);

        Assert.Empty(errors);

        var expectedTotal = baseline + (Workers * EventsPerWorker);
        using (var scope = _factory.Services.CreateScope())
        {
            scope.ServiceProvider.GetRequiredService<CurrentTenantAccessor>().TenantId = tenantId;
            var db = scope.ServiceProvider.GetRequiredService<AlcifraDbContext>();
            var sequences = await db.AuditEvents.OrderBy(e => e.Sequence).Select(e => e.Sequence).ToListAsync();
            Assert.Equal(expectedTotal, sequences.Count);
            Assert.Equal(Enumerable.Range(0, expectedTotal).Select(i => (long)i), sequences);

            var result = await scope.ServiceProvider.GetRequiredService<IAuditChainVerifier>().VerifyAsync();
            Assert.True(result.Valid, $"audit chain broke at sequence {result.BrokenAtSequence}");
            Assert.Equal(expectedTotal, result.CheckedCount);
            Assert.Null(result.BrokenAtSequence);
        }

        Assert.Equal(0, Interlocked.Read(ref collisions));
        Assert.Equal(0, Interlocked.Read(ref exhausted));
    }
}
