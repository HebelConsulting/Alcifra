using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Alcifra.Infrastructure.Persistence;

namespace Alcifra.IntegrationTests;

// #2853: DB timing interceptors log a slow command and a slow connection open at Warning, with elapsed time,
// so a slow request can be separated into query time vs pool wait vs neither. They must never log parameter
// values or the connection string.
public class DatabaseTimingInterceptorTests
{
    [Fact]
    public void Thresholds_default_and_read_the_diagnostics_section()
    {
        var defaults = DatabaseTimingOptions.FromConfiguration(new ConfigurationBuilder().Build());
        Assert.Equal(TimeSpan.FromMilliseconds(200), defaults.SlowCommandWarning);
        Assert.Equal(TimeSpan.FromMilliseconds(100), defaults.SlowConnectionOpenWarning);

        var configured = DatabaseTimingOptions.FromConfiguration(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Diagnostics:SlowDatabaseCommandWarningMs"] = "50",
                ["Diagnostics:SlowDatabaseConnectionWarningMs"] = "25",
            }).Build());
        Assert.Equal(TimeSpan.FromMilliseconds(50), configured.SlowCommandWarning);
        Assert.Equal(TimeSpan.FromMilliseconds(25), configured.SlowConnectionOpenWarning);

        var invalid = DatabaseTimingOptions.FromConfiguration(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Diagnostics:SlowDatabaseCommandWarningMs"] = "0",
                ["Diagnostics:SlowDatabaseConnectionWarningMs"] = "-5",
            }).Build());
        Assert.Equal(TimeSpan.FromMilliseconds(200), invalid.SlowCommandWarning);
        Assert.Equal(TimeSpan.FromMilliseconds(100), invalid.SlowConnectionOpenWarning);
    }

    [Fact]
    public async Task A_slow_command_logs_a_warning_without_parameter_values()
    {
        var entries = new List<(LogLevel Level, string Message)>();
        var logger = new CapturingLogger(entries);
        await using var connection = new SqliteConnection("Filename=:memory:");
        await connection.OpenAsync();
        var timing = new DatabaseTimingOptions(TimeSpan.Zero, TimeSpan.MaxValue);
        var options = new DbContextOptionsBuilder<AlcifraDbContext>()
            .UseSqlite(connection)
            .AddInterceptors(new DatabaseCommandTimingInterceptor(timing, logger))
            .Options;
        await using var context = new AlcifraDbContext(options, new CurrentTenantAccessor());
        await context.Database.EnsureCreatedAsync();

        var parameterValue = "do-not-log-this-value";
        var rows = await context.Database
            .SqlQueryRaw<string>("SELECT {0} AS Value", parameterValue)
            .ToListAsync();
        Assert.Equal([parameterValue], rows);

        var warnings = entries
            .Where(e => e.Level == LogLevel.Warning
                        && e.Message.Contains("Slow database command took", StringComparison.Ordinal))
            .ToList();
        Assert.NotEmpty(warnings);
        Assert.Contains(warnings, w => w.Message.Contains("SELECT", StringComparison.Ordinal));
        Assert.DoesNotContain(entries, e => e.Message.Contains(parameterValue, StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_slow_connection_open_logs_a_warning_without_the_connection_string()
    {
        var entries = new List<(LogLevel Level, string Message)>();
        var logger = new CapturingLogger(entries);
        var timing = new DatabaseTimingOptions(TimeSpan.MaxValue, TimeSpan.Zero);
        await using var connection = new SqliteConnection("Data Source=:memory:");
        var options = new DbContextOptionsBuilder<AlcifraDbContext>()
            .UseSqlite(connection)
            .AddInterceptors(new DatabaseConnectionTimingInterceptor(timing, logger, new DatabasePoolObservation()))
            .Options;
        await using var context = new AlcifraDbContext(options, new CurrentTenantAccessor());
        using var scope = Alcifra.Application.Abstractions.RequestPhaseTrace.BeginScope("corr-456");
        await context.Database.OpenConnectionAsync();
        await context.Database.CloseConnectionAsync();

        var warnings = entries
            .Where(e => e.Level == LogLevel.Warning
                        && e.Message.Contains("Database connection open took", StringComparison.Ordinal))
            .ToList();
        Assert.NotEmpty(warnings);
        Assert.All(warnings, w => Assert.DoesNotContain("Data Source", w.Message, StringComparison.Ordinal));
        Assert.Contains(warnings, w => w.Message.Contains("corr-456", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Commands_and_connection_opens_accumulate_in_the_active_request_phase_trace()
    {
        var logger = new CapturingLogger([]);
        await using var connection = new SqliteConnection("Filename=:memory:");
        var timing = new DatabaseTimingOptions(TimeSpan.MaxValue, TimeSpan.MaxValue);
        var options = new DbContextOptionsBuilder<AlcifraDbContext>()
            .UseSqlite(connection)
            .AddInterceptors(
                new DatabaseCommandTimingInterceptor(timing, logger),
                new DatabaseConnectionTimingInterceptor(timing, logger, new DatabasePoolObservation()))
            .Options;
        await using var context = new AlcifraDbContext(options, new CurrentTenantAccessor());

        using var scope = Alcifra.Application.Abstractions.RequestPhaseTrace.BeginScope();
        await context.Database.OpenConnectionAsync();
        _ = await context.Database.SqlQueryRaw<int>("SELECT 1 AS Value").ToListAsync();
        await context.Database.CloseConnectionAsync();

        Assert.True(scope.Trace.DbCommands > 0);
        Assert.True(scope.Trace.DbMs >= 0);
        Assert.True(scope.Trace.DbConnections > 0);
        Assert.True(scope.Trace.DbConnectionMs >= 0);
    }

    [Fact]
    public async Task Connection_opens_and_closes_move_the_pool_observation()
    {
        // #3003: the sampler's busy/waiting counts are fed by the interceptor that already sees every open — and
        // the peaks must survive until the next snapshot, because a burst can begin and end between two samples.
        var observation = new DatabasePoolObservation();
        await using var connection = new SqliteConnection("Data Source=:memory:");
        var timing = new DatabaseTimingOptions(TimeSpan.MaxValue, TimeSpan.MaxValue);
        var options = new DbContextOptionsBuilder<AlcifraDbContext>()
            .UseSqlite(connection)
            .AddInterceptors(new DatabaseConnectionTimingInterceptor(timing, new CapturingLogger([]), observation))
            .Options;
        await using var context = new AlcifraDbContext(options, new CurrentTenantAccessor());

        await context.Database.OpenConnectionAsync();
        var open = observation.TakeSnapshot();
        Assert.Equal(1, open.Busy);
        Assert.Equal(1, open.BusyMax);
        Assert.Equal(0, open.Waiting);
        Assert.Equal(1, open.WaitingMax); // the open was in flight when this interval began

        await context.Database.CloseConnectionAsync();
        var closed = observation.TakeSnapshot();
        Assert.Equal(0, closed.Busy);
        Assert.Equal(1, closed.BusyMax); // the interval began with one checked out
        var quiet = observation.TakeSnapshot();
        Assert.Equal(0, quiet.Busy);
        Assert.Equal(0, quiet.BusyMax);
    }

    private sealed class CapturingLogger(List<(LogLevel Level, string Message)> entries) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            entries.Add((logLevel, formatter(state, exception)));
    }
}
