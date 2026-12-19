using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;

namespace Alcifra.Infrastructure.Persistence;

/// <summary>
/// Logs a slow database command at Warning with its elapsed time (#2853), so a slow endpoint in a benchmark or
/// production log can be attributed to query time rather than connection-pool wait (which
/// <see cref="DatabaseConnectionTimingInterceptor"/> reports). Every command is also recorded at Trace.
/// </summary>
/// <remarks>
/// Only the command text is logged — never parameter values, and never the connection string. The text is
/// whitespace-collapsed and truncated, with parameters still as placeholders in EF's SQL.
/// </remarks>
public sealed class DatabaseCommandTimingInterceptor(DatabaseTimingOptions options, ILogger logger) : DbCommandInterceptor
{
    private const int MaxCommandTextLength = 400;

    public override DbDataReader ReaderExecuted(DbCommand command, CommandExecutedEventData eventData, DbDataReader result)
    {
        Observe(command, eventData.Duration);
        return base.ReaderExecuted(command, eventData, result);
    }

    public override ValueTask<DbDataReader> ReaderExecutedAsync(
        DbCommand command, CommandExecutedEventData eventData, DbDataReader result, CancellationToken cancellationToken = default)
    {
        Observe(command, eventData.Duration);
        return base.ReaderExecutedAsync(command, eventData, result, cancellationToken);
    }

    public override object? ScalarExecuted(DbCommand command, CommandExecutedEventData eventData, object? result)
    {
        Observe(command, eventData.Duration);
        return base.ScalarExecuted(command, eventData, result);
    }

    public override ValueTask<object?> ScalarExecutedAsync(
        DbCommand command, CommandExecutedEventData eventData, object? result, CancellationToken cancellationToken = default)
    {
        Observe(command, eventData.Duration);
        return base.ScalarExecutedAsync(command, eventData, result, cancellationToken);
    }

    public override int NonQueryExecuted(DbCommand command, CommandExecutedEventData eventData, int result)
    {
        Observe(command, eventData.Duration);
        return base.NonQueryExecuted(command, eventData, result);
    }

    public override ValueTask<int> NonQueryExecutedAsync(
        DbCommand command, CommandExecutedEventData eventData, int result, CancellationToken cancellationToken = default)
    {
        Observe(command, eventData.Duration);
        return base.NonQueryExecutedAsync(command, eventData, result, cancellationToken);
    }

    private void Observe(DbCommand command, TimeSpan duration)
    {
        Alcifra.Application.Abstractions.RequestPhaseTrace.Current?.AddDbCommand(duration);
        if (duration >= options.SlowCommandWarning)
        {
            logger.LogWarning(
                "Slow database command took {ElapsedMs} ms (warning from {WarnMs} ms): {CommandText}",
                (long)duration.TotalMilliseconds,
                (long)options.SlowCommandWarning.TotalMilliseconds,
                Describe(command));
            return;
        }

        if (logger.IsEnabled(LogLevel.Trace))
        {
            logger.LogTrace(
                "Database command took {ElapsedMs} ms: {CommandText}",
                duration.TotalMilliseconds,
                Describe(command));
        }
    }

    private static string Describe(DbCommand command)
    {
        var collapsed = string.Join(' ', command.CommandText.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return collapsed.Length <= MaxCommandTextLength
            ? collapsed
            : $"{collapsed[..MaxCommandTextLength]}…";
    }
}
