using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Alcifra.Application.Abstractions;
using Alcifra.Domain.Acl;
using Alcifra.Domain.Documents;
using Alcifra.Domain.Groups;
using Alcifra.Domain.Users;
using Alcifra.Infrastructure.Persistence;

namespace Alcifra.UnitTests;

// Tranche 1's read-after-write pins (ADR 1260): every successful write pins its principal, and a
// security-relevant write pins the tenant, so a client reading its own write — or anyone reading after an ACL,
// membership, deactivation or legal-hold change — is routed to the primary while the replica catches up.
public class DatabaseWritePinTests
{
    private sealed class FakeClock(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }

    private static readonly Guid TenantId = Guid.NewGuid();
    private static readonly Guid UserId = Guid.NewGuid();
    private static readonly Guid ServiceAccountId = Guid.NewGuid();

    private static DatabaseChangedEntity Change(
        Type type, EntityState state = EntityState.Modified, Guid? tenantId = null, params string[] modified) =>
        new(type, state, modified.ToHashSet(StringComparer.Ordinal), tenantId ?? TenantId);

    [Theory]
    [InlineData(typeof(AclEntry), EntityState.Added, true)]
    [InlineData(typeof(GroupMembership), EntityState.Deleted, true)]
    [InlineData(typeof(User), EntityState.Modified, true)]
    [InlineData(typeof(ExternalLink), EntityState.Added, true)]
    [InlineData(typeof(Document), EntityState.Deleted, true)]
    public void Permission_and_access_entities_are_security_relevant(Type type, EntityState state, bool expected)
    {
        Assert.Equal(expected, DatabaseWritePinPolicy.RequiresTenantPin([Change(type, state)]));
    }

    [Theory]
    [InlineData(nameof(Document.ParentId), true)]
    [InlineData(nameof(Document.DeletedAt), true)]
    [InlineData(nameof(Document.BreaksInheritance), true)]
    [InlineData(nameof(Document.Name), false)]
    public void Only_a_move_delete_or_inheritance_change_on_a_document_pins_the_tenant(string property, bool expected)
    {
        Assert.Equal(expected, DatabaseWritePinPolicy.RequiresTenantPin([Change(typeof(Document), modified: property)]));
    }

    [Fact]
    public void Adding_an_ordinary_document_or_editing_a_profile_is_not_a_tenant_wide_pin()
    {
        Assert.False(DatabaseWritePinPolicy.RequiresTenantPin([Change(typeof(Document), EntityState.Added)]));
        Assert.False(DatabaseWritePinPolicy.RequiresTenantPin([Change(typeof(Alcifra.Domain.Notifications.Notification), EntityState.Added)]));
    }

    [Fact]
    public async Task A_principal_pin_expires_with_its_window_and_then_the_replica_is_eligible_again()
    {
        var clock = new FakeClock(new DateTimeOffset(2026, 12, 25, 12, 0, 0, TimeSpan.Zero));
        var store = new InMemoryWritePinStore(clock);
        var key = DatabaseWritePinKeys.User(UserId);

        await store.PinPrincipalAsync(TenantId, key, TimeSpan.FromSeconds(2), default);
        Assert.True(await store.IsPrincipalPinnedAsync(TenantId, key, default));

        clock.Advance(TimeSpan.FromSeconds(3));
        Assert.False(await store.IsPrincipalPinnedAsync(TenantId, key, default));
    }

    [Fact]
    public void A_write_pinned_principal_reads_the_primary_while_another_principal_reads_the_replica()
    {
        var pinned = new DatabaseRouteInput("GET", "/api/documents/x/children", true, true, false, true, true, true, false, false);
        var other = pinned with { IsPrincipalPinned = false };

        Assert.Equal(DatabaseTarget.Primary, DatabaseRouteSelector.Select(pinned).Target);
        Assert.Equal(DatabaseRouteReason.PrincipalPinned, DatabaseRouteSelector.Select(pinned).Reason);
        Assert.Equal(DatabaseTarget.Replica, DatabaseRouteSelector.Select(other).Target);
    }

    [Fact]
    public async Task A_security_write_pins_the_tenant_for_every_principal_in_it()
    {
        var clock = new FakeClock(new DateTimeOffset(2026, 12, 25, 12, 0, 0, TimeSpan.Zero));
        var store = new InMemoryWritePinStore(clock);
        var tenant = new CurrentTenantAccessor { TenantId = TenantId };
        var user = new CurrentUserAccessor { UserId = UserId };
        var recorder = Recorder(store, tenant, user, new CurrentServiceAccountAccessor(), new CurrentPlatformAdministratorAccessor());

        var plan = recorder.Prepare([Change(typeof(AclEntry), EntityState.Added)]);
        Assert.NotNull(plan);
        Assert.True(plan!.TenantWide);
        await recorder.RecordAsync(plan);

        Assert.True(await store.IsTenantPinnedAsync(TenantId, default));
        Assert.True(await store.IsPrincipalPinnedAsync(TenantId, DatabaseWritePinKeys.User(UserId), default));
        Assert.False(await store.IsPrincipalPinnedAsync(TenantId, DatabaseWritePinKeys.User(Guid.NewGuid()), default));
    }

    [Fact]
    public async Task An_ordinary_document_edit_pins_only_its_principal()
    {
        var clock = new FakeClock(new DateTimeOffset(2026, 12, 25, 12, 0, 0, TimeSpan.Zero));
        var store = new InMemoryWritePinStore(clock);
        var tenant = new CurrentTenantAccessor { TenantId = TenantId };
        var serviceAccount = new CurrentServiceAccountAccessor { ServiceAccountId = ServiceAccountId };
        var recorder = Recorder(store, tenant, new CurrentUserAccessor(), serviceAccount, new CurrentPlatformAdministratorAccessor());

        var plan = recorder.Prepare([Change(typeof(Document), modified: nameof(Document.Name))]);
        Assert.NotNull(plan);
        Assert.False(plan!.TenantWide);
        await recorder.RecordAsync(plan);

        Assert.True(await store.IsPrincipalPinnedAsync(TenantId, DatabaseWritePinKeys.ServiceAccount(ServiceAccountId), default));
        Assert.False(await store.IsTenantPinnedAsync(TenantId, default));
    }

    [Fact]
    public async Task A_background_security_write_with_no_principal_still_pins_the_tenant()
    {
        var clock = new FakeClock(new DateTimeOffset(2026, 12, 25, 12, 0, 0, TimeSpan.Zero));
        var store = new InMemoryWritePinStore(clock);
        var recorder = Recorder(store, new CurrentTenantAccessor(), new CurrentUserAccessor(),
            new CurrentServiceAccountAccessor(), new CurrentPlatformAdministratorAccessor());

        var plan = recorder.Prepare([Change(typeof(GroupMembership), EntityState.Deleted)]);
        Assert.NotNull(plan);
        Assert.Null(plan!.PrincipalKey);
        Assert.True(plan.TenantWide);
        await recorder.RecordAsync(plan);

        Assert.True(await store.IsTenantPinnedAsync(TenantId, default));
    }

    [Fact]
    public void No_changes_means_no_plan()
    {
        var recorder = Recorder(new InMemoryWritePinStore(TimeProvider.System), new CurrentTenantAccessor { TenantId = TenantId },
            new CurrentUserAccessor { UserId = UserId }, new CurrentServiceAccountAccessor(), new CurrentPlatformAdministratorAccessor());

        Assert.Null(recorder.Prepare([]));
    }

    [Fact]
    public async Task A_pin_store_failure_does_not_fail_the_already_committed_write()
    {
        var tenant = new CurrentTenantAccessor { TenantId = TenantId };
        var recorder = Recorder(new ThrowingStore(), tenant, new CurrentUserAccessor { UserId = UserId },
            new CurrentServiceAccountAccessor(), new CurrentPlatformAdministratorAccessor());

        var plan = recorder.Prepare([Change(typeof(AclEntry), EntityState.Added)]);
        Assert.NotNull(plan);

        // The write itself has committed; the recorder logs the store failure and lets the request finish.
        await recorder.RecordAsync(plan!);
    }

    private sealed class ThrowingStore : IDatabaseWritePinStore
    {
        public Task PinPrincipalAsync(Guid tenantId, string principalKey, TimeSpan window, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Valkey is unavailable");

        public Task PinTenantAsync(Guid tenantId, TimeSpan window, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Valkey is unavailable");

        public Task<bool> IsPrincipalPinnedAsync(Guid tenantId, string principalKey, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Valkey is unavailable");

        public Task<bool> IsTenantPinnedAsync(Guid tenantId, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Valkey is unavailable");
    }

    private static DatabaseWritePinRecorder Recorder(
        IDatabaseWritePinStore store,
        ICurrentTenantAccessor tenant,
        ICurrentUserAccessor user,
        ICurrentServiceAccountAccessor serviceAccount,
        ICurrentPlatformAdministratorAccessor platformAdministrator) =>
        new(store, tenant, user, serviceAccount, platformAdministrator,
            new DatabaseReplicaOptions(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2)),
            NullLogger<DatabaseWritePinRecorder>.Instance);
}
