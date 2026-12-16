namespace Alcifra.LoadTest;

/// <summary>
/// Ends the steady state without counting the harness's own shutdown as target failures (#2850).
/// </summary>
/// <remarks>
/// <para>
/// The 2026-12-16 steady60 run counted five failed actions — every one of them started in the last second of
/// steady state and cancelled by the harness at shutdown. They say nothing about the target and inflate the failure
/// count, which could hide a real failure in a later run.
/// </para>
/// <para>
/// Ending a steady state is TWO signals, not one. The <c>scheduling</c> token ends the pauses between actions (so
/// no new action starts) and is not handed to any action; the <c>stopping</c> token reaches the actions and is
/// cancelled only after a short grace period in which the in-flight action may finish normally. Anything the
/// harness then cancels is recorded as "canceled at shutdown" — apart from failures, never as a PASS-shaped
/// healthy sample.
/// </para>
/// </remarks>
public static class SteadyShutdown
{
    /// <summary>
    /// How long in-flight actions may run after steady state ends before the harness cancels them. Longer than the
    /// legitimate steady-state actions of a normal run (the slowest 2026-12-16 p95 was an 11.1 s upload), short
    /// enough that a hung request does not hold the night open.
    /// </summary>
    public static readonly TimeSpan DefaultGrace = TimeSpan.FromSeconds(15);

    /// <summary>Ends the pauses (no new action starts), drains in-flight loops up to <paramref name="grace"/>, then cancels what remains.</summary>
    public static async Task DrainAsync(
        IReadOnlyList<Task> loops,
        CancellationTokenSource scheduling,
        CancellationTokenSource stopping,
        TimeSpan grace,
        Action<string>? progress = null)
    {
        await scheduling.CancelAsync();
        progress?.Invoke($"Steady state ended — draining in-flight actions (up to {grace.TotalSeconds:0.#} s)…");

        var all = Task.WhenAll(loops);
        if (await Task.WhenAny(all, Task.Delay(grace)) != all)
        {
            progress?.Invoke("Grace period elapsed — cancelling actions still in flight (recorded as canceled at shutdown).");
            await stopping.CancelAsync();
        }

        await all;
    }
}
