using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Alcifra.Infrastructure.Documents;

// Periodically drains the FinalizeOutbox (ADR 1272): the chat entry a confirmed version owes and the
// subscribers' notification. Off the request path, so the upload does not wait for work it does not render.
// Polls every 5 s like SearchablePdfWorker; the dispatcher claims each row first (ADR 0836), so every app
// instance may run this worker safely.
public sealed class FinalizeOutboxWorker : BackgroundService
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(5);

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<FinalizeOutboxWorker> _logger;

    public FinalizeOutboxWorker(IServiceScopeFactory scopeFactory, ILogger<FinalizeOutboxWorker> logger)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("{Worker} started (poll interval {Interval}).", nameof(FinalizeOutboxWorker), PollInterval);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = _scopeFactory.CreateScope();
                var dispatcher = scope.ServiceProvider.GetRequiredService<FinalizeOutboxDispatcher>();
                var result = await dispatcher.DispatchPendingAsync(stoppingToken);
                if (result.Completed > 0)
                {
                    _logger.LogInformation("Drained {Count} finalize outbox row(s).", result.Completed);
                }

                // A pass that completed rows and failed none may have left a full batch behind; go straight on.
                // A failure waits the poll interval, so a failing row spends its attempts over minutes, not
                // milliseconds.
                if (result.Completed > 0 && result.Failed == 0)
                {
                    continue;
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception e)
            {
                _logger.LogWarning(e, "Finalize outbox sweep failed; will retry next interval.");
            }

            try
            {
                await Task.Delay(PollInterval, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }
}
