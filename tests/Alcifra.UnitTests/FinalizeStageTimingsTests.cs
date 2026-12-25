using Microsoft.Extensions.Logging;
using Alcifra.Api.Documents;
using Alcifra.Application.Abstractions;

namespace Alcifra.UnitTests;

// #2851: finalization logs one stage breakdown per pass — at Debug normally, at Warning when the total or the
// dominating stage crosses its threshold — so a slow upload in a benchmark or production log names the cost.
public class FinalizeStageTimingsTests
{
    [Fact]
    public void A_fast_pass_logs_every_marked_stage_at_Debug_only()
    {
        var entries = new List<(LogLevel Level, string Message)>();
        var timings = new FinalizeStageTimings(
            new CapturingLogger(entries), Guid.NewGuid(), Guid.NewGuid());

        timings.Mark("hash");
        timings.Mark("version-number");
        timings.Mark("storage-quota");
        timings.Log();

        var entry = Assert.Single(entries);
        Assert.Equal(LogLevel.Debug, entry.Level);
        Assert.Contains("stages: hash=", entry.Message, StringComparison.Ordinal);
        Assert.Contains("version-number=", entry.Message, StringComparison.Ordinal);
        Assert.Contains("storage-quota=", entry.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_slow_pass_carries_the_requests_correlation_id_and_stage_notes()
    {
        var entries = new List<(LogLevel Level, string Message)>();
        using var request = RequestPhaseTrace.BeginScope("bench-correlation-1");
        var timings = new FinalizeStageTimings(
            new CapturingLogger(entries),
            Guid.NewGuid(),
            Guid.NewGuid(),
            slowTotalThreshold: TimeSpan.Zero,
            slowStageThreshold: TimeSpan.Zero);

        timings.Mark("classify-save");
        timings.Note("classify-save", "db=42ms/3 commands");
        timings.Log();

        var entry = Assert.Single(entries);
        Assert.Equal(LogLevel.Warning, entry.Level);
        Assert.Contains("stage notes: classify-save: db=42ms/3 commands", entry.Message, StringComparison.Ordinal);
        Assert.Contains("request bench-correlation-1", entry.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_slow_pass_logs_a_warning_naming_the_dominating_stage()
    {
        var entries = new List<(LogLevel Level, string Message)>();
        var timings = new FinalizeStageTimings(
            new CapturingLogger(entries),
            Guid.NewGuid(),
            Guid.NewGuid(),
            slowTotalThreshold: TimeSpan.Zero,
            slowStageThreshold: TimeSpan.Zero);

        timings.Mark("hash");
        Thread.Sleep(30);
        timings.Mark("storage-quota");
        timings.Log();

        var entry = Assert.Single(entries);
        Assert.Equal(LogLevel.Warning, entry.Level);
        Assert.Contains("dominant stage storage-quota", entry.Message, StringComparison.Ordinal);
        Assert.Contains("stages: hash=", entry.Message, StringComparison.Ordinal);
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
