using Npgsql;
using Alcifra.Infrastructure.Persistence;

namespace Alcifra.UnitTests;

// The pool ceiling that keeps the app's connection pool smaller than the database (#750).
//
// Written because the defect it prevents was invisible for the life of the project: nothing failed, nothing
// warned, and the two numbers that had to be related — Npgsql's default 100 and Postgres's max_connections —
// were set in different places by different people. It surfaced only under sustained load, as 500s.
public class DatabasePoolCeilingTests
{
    private const string Base = "Host=db;Database=simplarchive;Username=app;Password=secret";

    [Fact]
    public void An_unspecified_pool_is_capped_rather_than_left_at_Npgsqls_hundred()
    {
        // THE defect, in one assertion. Npgsql's default is 100 per process; the kiosk's database could serve
        // ~93 in total, so the ceiling exceeded capacity before anyone deployed anything.
        var (connectionString, size, source) = DatabasePoolCeiling.Apply(Base, configured: null);

        Assert.Equal(DatabasePoolCeiling.DefaultMaxPoolSize, size);
        Assert.Equal(PoolCeilingSource.Default, source);
        Assert.Equal(DatabasePoolCeiling.DefaultMaxPoolSize, new NpgsqlConnectionStringBuilder(connectionString).MaxPoolSize);
        Assert.True(size < 100, "the whole point is to be below Npgsql's default");
    }

    [Fact]
    public void The_default_leaves_the_charts_two_replicas_inside_the_smallest_database()
    {
        // The default is only defensible if the SHIPPED configuration fits: the chart runs 2 replicas, and the
        // smallest database this is deployed against (db.t4g.micro, ~112 max_connections) must still have room
        // for the migration Job and OpenBao's own connections.
        const int chartDefaultReplicas = 2;
        const int smallestUsableSlots = 112 - 3; // max_connections − superuser_reserved

        var total = DatabasePoolCeiling.DefaultMaxPoolSize * chartDefaultReplicas;

        Assert.True(total < smallestUsableSlots,
            $"{chartDefaultReplicas} replicas × {DatabasePoolCeiling.DefaultMaxPoolSize} = {total} must fit inside {smallestUsableSlots}");
    }

    [Fact]
    public void The_local_stacks_two_instances_and_a_rolling_replacement_fit_the_200_connection_server()
    {
        // ADR 1248: compose and the kiosk run two instances at 40 and briefly a third pool during a rolling
        // replacement, against a Postgres started with max_connections=200 (197 usable), leaving room for
        // postfix, pgAdmin, OpenBao and the migration step. InstanceParityTests reads the shipped files.
        const int serverMaxConnections = 200;
        const int superuserReserved = 3;
        const int sidecarHeadroom = 20;
        const int pools = 3;

        var demanded = DatabasePoolCeiling.DefaultMaxPoolSize * pools;

        Assert.True(demanded + sidecarHeadroom < serverMaxConnections - superuserReserved,
            $"{pools} pools × {DatabasePoolCeiling.DefaultMaxPoolSize} = {demanded} plus {sidecarHeadroom} sidecar "
            + $"headroom must fit inside {serverMaxConnections - superuserReserved} usable slots");
    }

    [Fact]
    public void A_configured_size_is_used_because_the_installer_has_done_the_arithmetic()
    {
        // A deployment that scales cannot use the default: the installer knows the tier, the instance class and
        // the replica count, so its number wins over ours.
        var (connectionString, size, source) = DatabasePoolCeiling.Apply(Base, configured: 30);

        Assert.Equal(30, size);
        Assert.Equal(PoolCeilingSource.Configuration, source);
        Assert.Equal(30, new NpgsqlConnectionStringBuilder(connectionString).MaxPoolSize);
    }

    [Fact]
    public void An_explicit_keyword_in_the_connection_string_beats_both()
    {
        // The operator being specific about their own database — the knowledge this code does not have. Silently
        // overriding it would be the same mistake in the other direction.
        var (connectionString, size, source) = DatabasePoolCeiling.Apply(
            $"{Base};Maximum Pool Size=250", configured: 30);

        Assert.Equal(250, size);
        Assert.Equal(PoolCeilingSource.ConnectionString, source);
        Assert.Equal(250, new NpgsqlConnectionStringBuilder(connectionString).MaxPoolSize);
    }

    [Fact]
    public void The_rest_of_the_connection_string_survives_untouched()
    {
        // It is rebuilt through a builder, and it carries the credential OpenBao just issued — losing a keyword
        // here would break startup in a way that looks like a secrets problem.
        var (connectionString, _, _) = DatabasePoolCeiling.Apply(
            $"{Base};Include Error Detail=true", configured: 25);

        var builder = new NpgsqlConnectionStringBuilder(connectionString);
        Assert.Equal("db", builder.Host);
        Assert.Equal("simplarchive", builder.Database);
        Assert.Equal("app", builder.Username);
        Assert.Equal("secret", builder.Password);
        Assert.True(builder.IncludeErrorDetail);
    }

    [Fact]
    public void A_nonsense_size_is_refused_rather_than_quietly_applied()
    {
        // A zero pool would hang every request forever, which reads as the database being down.
        Assert.Throws<ArgumentOutOfRangeException>(() => DatabasePoolCeiling.Apply(Base, configured: 0));
    }

    [Fact]
    public void A_configured_minimum_is_kept_and_never_exceeds_the_ceiling()
    {
        // A standing pool (Database:MinPoolSize + DatabasePoolWarmup, #2815): the pruner keeps at least this
        // many connections, and a minimum above the ceiling is clamped to it rather than making Npgsql refuse
        // the connection string at boot.
        var (connectionString, _, _) = DatabasePoolCeiling.Apply(Base, configured: 30, minimumConfigured: 20);
        Assert.Equal(20, new NpgsqlConnectionStringBuilder(connectionString).MinPoolSize);

        var (clamped, _, _) = DatabasePoolCeiling.Apply(Base, configured: 10, minimumConfigured: 50);
        Assert.Equal(10, new NpgsqlConnectionStringBuilder(clamped).MinPoolSize);

        // An explicit keyword in the connection string wins over the configuration key, as it does for the maximum.
        var (explicitMin, _, _) = DatabasePoolCeiling.Apply(
            $"{Base};Minimum Pool Size=7", configured: 30, minimumConfigured: 20);
        Assert.Equal(7, new NpgsqlConnectionStringBuilder(explicitMin).MinPoolSize);
    }
}
