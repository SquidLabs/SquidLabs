namespace SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Outbox;

/// <summary>
///     Wakes the dispatchers in this process when a save may have written outbox rows, so events are delivered
///     right away instead of at the next poll. Other processes still pick them up at their next poll; call
///     <see cref="Notify" /> from your own trigger (for example Postgres LISTEN/NOTIFY) to wake them sooner.
/// </summary>
public sealed class OutboxSignal
{
    private readonly object _gate = new();
    private TaskCompletionSource _next = NewSource();
    private long _version;

    /// <summary>Increases on every <see cref="Notify" />. Read it before a batch and pass it to <see cref="WaitAsync" />.</summary>
    public long Version => Interlocked.Read(ref _version);

    /// <summary>Wakes every dispatcher waiting in <see cref="WaitAsync" />.</summary>
    public void Notify()
    {
        TaskCompletionSource current;
        lock (_gate)
        {
            _version++;
            current = _next;
            _next = NewSource();
        }

        current.TrySetResult();
    }

    /// <summary>
    ///     Waits until <see cref="Notify" /> is called or <paramref name="timeout" /> passes. Returns at once if
    ///     <see cref="Notify" /> was called since <paramref name="seenVersion" /> was read, so a save that happened
    ///     while the caller was busy is not missed.
    /// </summary>
    public async Task WaitAsync(long seenVersion, TimeSpan timeout, CancellationToken cancellationToken)
    {
        Task signalled;
        lock (_gate)
        {
            if (_version != seenVersion) return;
            signalled = _next.Task;
        }

        try
        {
            await signalled.WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
        }
    }

    private static TaskCompletionSource NewSource() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
