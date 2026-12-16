using Microsoft.Extensions.Configuration;
using Serilog.Events;
using Alcifra.Api.Logging;

namespace Alcifra.UnitTests;

// #2853: the one-per-request summary becomes a Warning (with SlowRequest) above Diagnostics:SlowRequestWarningMs;
// 5xx and exceptions stay Error, and everything else stays the Information summary it was.
public class RequestTimingTests
{
    [Fact]
    public void Threshold_defaults_to_two_seconds_and_honours_a_positive_override()
    {
        Assert.Equal(2000, RequestTiming.SlowRequestWarningMs(new ConfigurationBuilder().Build()));

        var configured = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Diagnostics:SlowRequestWarningMs"] = "350" })
            .Build();
        Assert.Equal(350, RequestTiming.SlowRequestWarningMs(configured));

        var invalid = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Diagnostics:SlowRequestWarningMs"] = "0" })
            .Build();
        Assert.Equal(2000, RequestTiming.SlowRequestWarningMs(invalid));
    }

    [Fact]
    public void Level_is_error_for_5xx_or_exception_warning_when_slow_else_information()
    {
        Assert.Equal(LogEventLevel.Error, RequestTiming.LevelFor(500, 10, null, 2000));
        Assert.Equal(LogEventLevel.Error, RequestTiming.LevelFor(200, 10, new InvalidOperationException("boom"), 2000));
        Assert.Equal(LogEventLevel.Warning, RequestTiming.LevelFor(200, 2000, null, 2000));
        Assert.Equal(LogEventLevel.Warning, RequestTiming.LevelFor(404, 3500, null, 2000));
        Assert.Equal(LogEventLevel.Information, RequestTiming.LevelFor(200, 1999, null, 2000));
        Assert.Equal(LogEventLevel.Information, RequestTiming.LevelFor(404, 10, null, 2000));
    }

    [Fact]
    public void Slow_marker_uses_the_same_boundary_as_the_level()
    {
        Assert.True(RequestTiming.IsSlow(2000, 2000));
        Assert.False(RequestTiming.IsSlow(1999.9, 2000));
    }
}
