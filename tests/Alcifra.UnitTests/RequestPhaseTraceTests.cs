using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Serilog.AspNetCore;
using Alcifra.Api.Logging;
using Alcifra.Application.Abstractions;

namespace Alcifra.UnitTests;

// #2916 T3: one request summary carries where its time went — DB commands, connection/pool opens, object
// storage, and the finalize stages (including the hash and the search-index enqueue) — instead of only the
// total Elapsed.
public sealed class RequestPhaseTraceTests
{
    [Fact]
    public void A_request_scope_collects_phases_and_the_summary_emits_them_as_properties()
    {
        var options = new RequestLoggingOptions();
        RequestLoggingSetup.Configure(options, new ConfigurationBuilder().Build());
        var http = new DefaultHttpContext();

        using var scope = RequestPhaseTrace.BeginScope();
        var trace = scope.Trace;
        Assert.Same(trace, RequestPhaseTrace.Current);

        trace.AddDbCommand(TimeSpan.FromMilliseconds(12));
        trace.AddDbCommand(TimeSpan.FromMilliseconds(3));
        trace.AddDbConnection(TimeSpan.FromMilliseconds(4));
        using (RequestPhaseTrace.MeasureStorage())
        {
            Thread.SpinWait(100);
        }

        trace.AddFinalize(
            TimeSpan.FromMilliseconds(20),
            [("hash", TimeSpan.FromMilliseconds(5)), ("index-queue", TimeSpan.FromMilliseconds(2))]);

        var properties = options.GetMessageTemplateProperties!(
            http, string.Empty, 100d, StatusCodes.Status200OK).ToList();

        Assert.Equal(15, Number(properties, "DbMs"));
        Assert.Equal(2, Number(properties, "DbCommands"));
        Assert.Equal(4, Number(properties, "DbConnectionMs"));
        Assert.Equal(1, Number(properties, "DbConnections"));
        Assert.Equal(1, Number(properties, "StorageCalls"));
        Assert.True(Number(properties, "StorageMs") >= 0);
        Assert.Equal(20, Number(properties, "FinalizeMs"));
        Assert.Equal(1, Number(properties, "FinalizePasses"));
        Assert.Equal(5, Number(properties, "FinalizeHashMs"));
        Assert.Equal(2, Number(properties, "SearchEnqueueMs"));
        Assert.Contains("hash=5ms", properties.Single(p => p.Name == "FinalizeStages").Value.ToString());
        Assert.True(trace.ThreadPoolThreads >= 1);
        Assert.True(trace.ThreadPoolPendingMax >= 0);
    }

    [Fact]
    public void A_slow_request_carries_the_thread_pool_fields_even_when_the_queue_stayed_empty()
    {
        var options = new RequestLoggingOptions();
        RequestLoggingSetup.Configure(options, new ConfigurationBuilder().Build());
        using var scope = RequestPhaseTrace.BeginScope();

        // Above the 2,000 ms default slow threshold: the pair is present so the night can tell a build that
        // emits it (zero included) from one that predates the trace (2026-12-22 analysis).
        var properties = options.GetMessageTemplateProperties!(
            new DefaultHttpContext(), string.Empty, 3_000d, StatusCodes.Status200OK).ToList();

        Assert.Contains(properties, p => p.Name == "SlowRequest");
        Assert.Contains(properties, p => p.Name == "ThreadPoolPendingMax");
        Assert.True(Number(properties, "ThreadPoolThreads") >= 1);
    }

    [Fact]
    public async Task The_correlation_middleware_opens_and_closes_a_request_phase_trace()
    {
        RequestPhaseTrace? seen = null;
        var middleware = new CorrelationIdMiddleware(async _ =>
        {
            seen = RequestPhaseTrace.Current;
            seen?.AddDbCommand(TimeSpan.FromMilliseconds(5));
        });
        var context = new DefaultHttpContext();
        context.Request.Headers[CorrelationIdMiddleware.HeaderName] = "corr-123";

        await middleware.InvokeAsync(context);

        Assert.NotNull(seen);
        Assert.Equal("corr-123", seen.CorrelationId);
        Assert.Equal(5, seen.DbMs);
        Assert.Null(RequestPhaseTrace.Current);
    }

    [Fact]
    public void Outside_a_request_no_trace_is_current_and_measurements_are_no_ops()
    {
        Assert.Null(RequestPhaseTrace.Current);
        using (RequestPhaseTrace.MeasureStorage())
        {
        }
    }

    [Fact]
    public void A_nested_scope_restores_the_outer_trace()
    {
        using var outer = RequestPhaseTrace.BeginScope();
        using (var inner = RequestPhaseTrace.BeginScope())
        {
            Assert.Same(inner.Trace, RequestPhaseTrace.Current);
            Assert.NotSame(outer.Trace, RequestPhaseTrace.Current);
        }

        Assert.Same(outer.Trace, RequestPhaseTrace.Current);
    }

    private static double Number(IEnumerable<Serilog.Events.LogEventProperty> properties, string name) =>
        Convert.ToDouble(properties.Single(p => p.Name == name).Value is Serilog.Events.ScalarValue { Value: { } value }
            ? value
            : throw new Xunit.Sdk.XunitException($"missing property {name}"));
}
