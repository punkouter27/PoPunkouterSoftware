namespace PoPunkouterSoftware.Infrastructure;

/// <summary>
/// One factory check soon after a behaviour changes (owner, 2026-12-16: a behaviour added on Home was missing from
/// Next in line until the next 15-minute check). While a check runs, requests wait for it and then make ONE more check,
/// because the running one may have read the behaviours before the change.
/// </summary>
/// <param name="isBusy">True while any check runs (the site's own, or the scheduled task's lock).</param>
/// <param name="start">Starts a check and returns its task, or null when none could start.</param>
public sealed class FactoryCheckQueue(Func<bool> isBusy, Func<Task?> start, TimeProvider clock, TimeSpan? poll = null)
{
    /// <summary>A request still waiting this long (a stuck check) is dropped: the scheduled check picks the change up.</summary>
    public static readonly TimeSpan GiveUpAfter = TimeSpan.FromMinutes(30);

    private readonly TimeSpan _poll = poll ?? TimeSpan.FromSeconds(5);
    private int _pending;
    private int _pumping;

    /// <summary>Asks for a check. The site does not wait; tests await the returned task.</summary>
    public Task RequestAsync()
    {
        Volatile.Write(ref _pending, 1);
        return Interlocked.CompareExchange(ref _pumping, 1, 0) == 0 ? PumpAsync() : Task.CompletedTask;
    }

    private async Task PumpAsync()
    {
        try
        {
            var deadline = clock.GetUtcNow() + GiveUpAfter;
            while (Interlocked.Exchange(ref _pending, 0) == 1)
            {
                while (isBusy())
                {
                    if (clock.GetUtcNow() >= deadline)
                        return;
                    await Task.Delay(_poll, clock).ConfigureAwait(false);
                }

                if (start() is { } run)
                    await run.ConfigureAwait(false);
                else if (isBusy())
                    Volatile.Write(ref _pending, 1); // another check started first: wait for it, then check again
            }
        }
        finally
        {
            Volatile.Write(ref _pumping, 0);
        }

        // A request that arrived after the last loop test but before the pump stopped.
        if (Volatile.Read(ref _pending) == 1)
            await RequestAsync().ConfigureAwait(false);
    }
}
